using System;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit11RemoteSftpTests
{
    private static readonly string KeyB64 = TestKeys.RsaPublic.Split(' ')[1];
    private static readonly byte[] Key = Convert.FromBase64String(KeyB64);

    private static string Hashed(string token)
    {
        var salt = RandomNumberGenerator.GetBytes(20);
        var mac = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(token));
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(mac)}";
    }

    [Fact]
    public void OpenSshKnownHosts_IPv6_비표준_포트와_대소문자_혼합_해시를_일치시킨다()
    {
        string[] plain = [$"[2001:db8::1]:2222 ssh-rsa {KeyB64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.Match, OpenSshKnownHosts.Check(plain, "2001:db8::1", 2222, Key));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match, OpenSshKnownHosts.Check(plain, "[2001:db8::1]", 2222, Key));

        string[] hashed = [$"{Hashed("[db.local]:2222")} ssh-rsa {KeyB64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.Match, OpenSshKnownHosts.Check(hashed, "DB.Local", 2222, Key));
    }

    [Fact]
    public void WinRm_Envelope_commandId_XML_이스케이프()
    {
        var maliciousId = "abc\"/><rsp:Fake a=\"1&2";
        var escaped = System.Security.SecurityElement.Escape(maliciousId) ?? "";
        var xml = WinRm.Envelope(
            "https://host:5986/wsman",
            "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Receive",
            "shell-1",
            null,
            $"<rsp:Receive><rsp:DesiredStream CommandId=\"{escaped}\">stdout stderr</rsp:DesiredStream></rsp:Receive>");
        var doc = XDocument.Parse(xml);
        Assert.NotNull(doc.Root);
        Assert.DoesNotContain("<rsp:Fake", xml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("COM\u00B2", "_COM\u00B2")]
    [InlineData("LPT\u00B9.txt", "_LPT\u00B9.txt")]
    [InlineData("CONIN$", "_CONIN$")]
    [InlineData("CONOUT$.log", "_CONOUT$.log")]
    public void SafeLocalName_확장_예약_장치_이름을_피한다(string input, string expected)
    {
        Assert.Equal(expected, SftpPanel.SafeLocalName(input));
    }

    [Fact]
    public void SafeLocalName_긴_파일_이름은_230자_이하로_자르고_확장자를_유지한다()
    {
        var longName = new string('a', 250) + ".log";
        var safe = SftpPanel.SafeLocalName(longName);
        Assert.True(safe.Length <= 230, $"Expected <= 230 chars, got {safe.Length}");
        Assert.EndsWith(".log", safe, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("conn.udl", true)]
    [InlineData("dump.printerexport", true)]
    [InlineData("query.iqy", true)]
    [InlineData("macro.xla", true)]
    [InlineData("script.mjs", true)]
    [InlineData("bot.ahk", true)]
    [InlineData("notes.txt", false)]
    public void RiskyExtensions_추가_위험_확장자를_차단한다(string name, bool risky)
    {
        Assert.Equal(risky, SftpPanel.IsRiskyToOpen(name));
    }

    [Theory]
    [InlineData("pw\nline2", true)]
    [InlineData("pw\rline2", true)]
    [InlineData("normal!pw", false)]
    [InlineData("", false)]
    public void SudoSftp_비밀번호_줄바꿈을_감지한다(string pw, bool hasNewline)
    {
        Assert.Equal(hasNewline, SudoSftp.HasNewline(pw));
    }

    [Theory]
    [InlineData("sudo-rs: interactive authentication is required", true)]
    [InlineData("sudo-rs: terminal is required", true)]
    [InlineData("sudo: a password is required", true)]
    [InlineData("permission denied", false)]
    public void SudoSftp_sudo_rs_비밀번호_필요_문구를_인식한다(string stderr, bool expected)
    {
        Assert.Equal(expected, SudoSftp.NeedsPassword(stderr));
    }

    [Theory]
    [InlineData("sudo-rs: authentication failed", true)]
    [InlineData("Sorry, try again.", true)]
    [InlineData("ubuntu is not in the sudoers file.", false)]
    public void SudoSftp_sudo_rs_비밀번호_오류_문구를_인식한다(string stderr, bool expected)
    {
        Assert.Equal(expected, SudoSftp.IsWrongPassword(stderr));
    }

    [Fact]
    public void SshAuth_프롬프트_문자열_제어_및_길이_제한()
    {
        Assert.Equal(16, SshAuth.MaxKbdPrompts);
        var raw = "Enter\u202E \x07OTP: " + new string('x', 600);
        var sanitized = SshAuth.SanitizePromptText(raw, SshAuth.MaxKbdPromptLength);
        Assert.DoesNotContain("\u202E", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("\x07", sanitized, StringComparison.Ordinal);
        Assert.True(sanitized.Length <= SshAuth.MaxKbdPromptLength);
    }

    [Fact]
    public void SftpRaw_OpenCreateNewSupported_및_SharedSftpClient_Supported()
    {
        Assert.True(SharedSftpClient.Supported);
        Assert.True(SftpRaw.OpenCreateNewSupported);
    }

    [Fact]
    public void SftpPanel_ReportUploadProgress_TotalBytesUploaded_전달()
    {
        Assert.NotNull(SftpPanel.UploadProgressSetter);
        Renci.SshNet.UploadFileProgressReport? received = null;
        var progress = new SyncProgress<Renci.SshNet.UploadFileProgressReport>(r => received = r);
        SftpPanel.ReportUploadProgress(progress, 123456UL);
        Assert.True(received.HasValue);
        Assert.Equal(123456UL, received.Value.TotalBytesUploaded);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
