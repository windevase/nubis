using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Xml;
using Nubis;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

public class Audit16RemoteSftpTests
{
    // ===================== REM-01: WinRM host normalization & URI validation =====================

    [Theory]
    [InlineData("server.local", "server.local")]
    [InlineData("  server.local  ", "server.local")]
    [InlineData("10.0.0.1", "10.0.0.1")]
    [InlineData("::1", "::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("  [fe80::1%12]  ", "fe80::1%12")]
    [InlineData("fe80::1%12", "fe80::1%12")]
    public void WinRm_NormalizeAndValidateHost_AcceptsValid(string input, string expected)
    {
        Assert.Equal(expected, WinRm.NormalizeAndValidateHost(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[127.0.0.1]")]
    [InlineData("[[::1]]")]
    [InlineData("[example.com]")]
    [InlineData("evil.com/path")]
    [InlineData("evil.com\\path")]
    [InlineData("evil.com?a=1")]
    [InlineData("evil.com#frag")]
    [InlineData("user@evil.com")]
    [InlineData("evil.com:8080")]
    [InlineData("evil .com")]
    [InlineData("evil\r\n.com")]
    [InlineData("evil\t.com")]
    [InlineData("evil\0.com")]
    [InlineData("evil[.com")]
    [InlineData("evil].com")]
    public void WinRm_NormalizeAndValidateHost_RejectsInvalid(string input)
    {
        Assert.Throws<WinRmFatalException>(() => WinRm.NormalizeAndValidateHost(input));
    }

    [Fact]
    public void WinRm_BuildEndpointUri_EnforcesExpectedShape()
    {
        var https = WinRm.BuildEndpointUri("https", "server.local", WinRm.HttpsPort);
        Assert.Equal("https", https.Scheme);
        Assert.Equal(WinRm.HttpsPort, https.Port);
        Assert.Equal("/wsman", https.AbsolutePath);
        Assert.Empty(https.UserInfo);
        Assert.Empty(https.Query);
        Assert.Empty(https.Fragment);

        var ipv6 = WinRm.BuildEndpointUri("http", "::1", WinRm.HttpPort);
        Assert.Equal("http://[::1]:5985/wsman", ipv6.AbsoluteUri);

        var scoped = WinRm.BuildEndpointUri("https", "fe80::1%12", WinRm.HttpsPort);
        Assert.Contains("%12", scoped.DnsSafeHost);
    }

    [Fact]
    public void WinRmPolicy_Decide_RejectsBracketedIpv4AndAllowsBracketedPrivateIpv6()
    {
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("[10.0.0.1]"));
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("[127.0.0.1]"));
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("[[::1]]"));
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("[::1]:8080"));
        Assert.Equal(HttpFallback.Allowed, WinRmPolicy.Decide("[::1]"));
        Assert.Equal(HttpFallback.Allowed, WinRmPolicy.Decide("[fc00::1]"));
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("[2001:4860:4860::8888]"));
    }

    // ===================== REM-02: Canonical host tokens =====================

    [Theory]
    [InlineData("Example.COM", "example.com")]
    [InlineData("Example.COM.", "example.com")]
    [InlineData("  [FE80::1]  ", "fe80::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("0:0:0:0:0:0:0:1", "::1")]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1")]
    [InlineData("2024", "2024")]
    [InlineData("10.0.0.5", "10.0.0.5")]
    public void SshAuth_CanonicalHost_NormalizesCaseAndBrackets(string input, string expected)
    {
        Assert.Equal(expected, SshAuth.CanonicalHost(input));
    }

    [Fact]
    public void HostKeyId_And_PinKey_CanonicalizeHost()
    {
        var h = new HostEntry { Address = "  [FE80::1]  ", Port = 2222 };
        Assert.Equal("fe80::1:2222", SshAuth.HostKeyId(h));
        Assert.Equal($"winrm:example.com:{WinRm.HttpsPort}", WinRm.PinKey("  Example.COM  "));
        Assert.Equal($"winrm:::1:{WinRm.HttpsPort}", WinRm.PinKey("[::1]"));
    }

    [Fact]
    public void CheckSiblingKeys_And_WinRmPin_MatchAcrossCaseAndBrackets()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var sibLower = $"audit16-{tag}.example";
        var sibUpper = $"  AUDIT16-{tag.ToUpperInvariant()}.EXAMPLE  ";
        var sshFp = "ssh-ed25519 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var winFp = "x509 SHA256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var sshId = $"{sibLower}:22";
        var winId = WinRm.PinKey(sibLower);

        try
        {
            KnownHostStore.Set(sshId, sshFp);
            var hSsh = new HostEntry { Address = $"other-{tag}.example", Port = 22, PrivateIp = sibUpper };
            var (verdict, id, known) = SshAuth.CheckSiblingKeys(hSsh, sshFp);
            Assert.Equal(SshAuth.SiblingVerdict.Match, verdict);
            Assert.Equal(sshId, id);
            Assert.Equal(sshFp, known);

            KnownHostStore.Set(winId, winFp);
            var hWin = new HostEntry { Address = $"other-{tag}.example", PrivateIp = sibUpper };
            Assert.True(WinRm.AnyHttpsPinned(hWin));
            var mismatch = WinRm.CheckPinOrSibling(hWin, $"other-{tag}.example", "x509 SHA256:CCCC");
            Assert.NotNull(mismatch);
            Assert.Equal(winId, mismatch!.Value.Id);
        }
        finally
        {
            KnownHostStore.Remove(sshId);
            KnownHostStore.Remove(winId);
        }
    }

    // ===================== REM-03: Banner apply guards =====================

    [Fact]
    public void SshServerOs_ShouldApplyBanner_ValidatesGenerationEndpointAndJump()
    {
        var jumpId = Guid.NewGuid();
        var h = new HostEntry { Id = Guid.NewGuid(), Address = "10.0.0.10", Port = 22, JumpHostId = jumpId };
        var gen = SshServerOs.ProbeGeneration(h.Id);

        Assert.True(SshServerOs.ShouldApplyBanner(h, "10.0.0.10", 22, jumpId, gen));
        Assert.False(SshServerOs.ShouldApplyBanner(null, "10.0.0.10", 22, jumpId, gen));
        Assert.False(SshServerOs.ShouldApplyBanner(h, "10.0.0.11", 22, jumpId, gen));
        Assert.False(SshServerOs.ShouldApplyBanner(h, "10.0.0.10", 2222, jumpId, gen));
        Assert.False(SshServerOs.ShouldApplyBanner(h, "10.0.0.10", 22, Guid.NewGuid(), gen));

        SshServerOs.ForgetProbes(h.Id);
        Assert.False(SshServerOs.ShouldApplyBanner(h, "10.0.0.10", 22, jumpId, gen));
    }

    // ===================== REM-04: KbdAuth rounds & remembered answer once =====================

    [Fact]
    public void SshAuth_Answer_EnforcesMaxKbdRounds()
    {
        var method = typeof(SshAuth).GetMethod("Answer", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var state = new KbdAuth.State();
        var args = new AuthenticationPromptEventArgs("user", "", "instr", [new AuthenticationPrompt(0, true, "Choose [1] Push:")]);
        var prompter = new AuthPrompter(_ => ["1"]);

        for (var i = 0; i < SshAuth.MaxKbdRounds; i++)
            method!.Invoke(null, [args, "", state, prompter, null]);

        var tie = Assert.Throws<TargetInvocationException>(() =>
            method!.Invoke(null, [args, "", state, prompter, null]));
        Assert.IsType<SshAuthenticationException>(tie.InnerException);
    }

    [Fact]
    public void SshAuth_Answer_UsesRememberedAnswerOncePerPromptPerExchange()
    {
        var method = typeof(SshAuth).GetMethod("Answer", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var prompt = "Choose [1] Push, or [2] TOTP:";
        var askedCount = 0;
        var prompter = new AuthPrompter(
            _ => { askedCount++; return ["2"]; },
            remembered: new Dictionary<string, string> { [prompt] = "1" });
        var state = new KbdAuth.State();

        var first = new AuthenticationPromptEventArgs("user", "", "", [new AuthenticationPrompt(0, true, prompt)]);
        method!.Invoke(null, [first, "", state, prompter, null]);
        Assert.Equal(0, askedCount);
        Assert.Equal("1", first.Prompts.First().Response);

        var second = new AuthenticationPromptEventArgs("user", "", "", [new AuthenticationPrompt(0, true, prompt)]);
        method!.Invoke(null, [second, "", state, prompter, null]);
        Assert.Equal(1, askedCount);
        Assert.Equal("2", second.Prompts.First().Response);
    }

    // ===================== REM-05: WinRm.ParseSoap DTD prohibition =====================

    [Fact]
    public void WinRm_ParseSoap_ParsesValidSoapAndRejectsDtd()
    {
        var valid = "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body/></s:Envelope>";
        var doc = WinRm.ParseSoap(valid);
        Assert.Equal("Envelope", doc.Root?.Name.LocalName);

        var dtd = "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///c:/windows/win.ini\">]><root>&xxe;</root>";
        Assert.Throws<XmlException>(() => WinRm.ParseSoap(dtd));
    }

    // ===================== REM-06: SshPortForwardSet.Attach =====================

    [Fact]
    public void SshPortForwardSet_Attach_RespectsStillValidAndClosed()
    {
        var set = new SshPortForwardSet([new PortForwardRule { LocalPort = 54321, TargetHost = "127.0.0.1", TargetPort = 80, Enabled = true }]);
        using var dummyClient = new Renci.SshNet.SshClient("127.0.0.1", 1, "u", "p");

        Assert.False(set.Attach(dummyClient, stillValid: () => false));
        Assert.False(set.IsAttached);
        Assert.Equal(ForwardState.Waiting, set.Items[0].State);

        set.Close();
        Assert.False(set.Attach(dummyClient));
        Assert.False(set.IsAttached);
    }

    // ===================== REM-07: CappedProbeOutput (used by SudoSftp) =====================

    [Fact]
    public void CappedProbeOutput_CapsTotalBytesAndCallsOnExceededOnce()
    {
        var cap = new CappedProbeOutput(64 * 1024);
        var data = new byte[128 * 1024];
        Array.Fill(data, (byte)'A');
        using var ms = new MemoryStream(data);
        var hits = 0;

        var kept = cap.Drain(ms, 4096, () => hits++);

        Assert.True(cap.Exceeded);
        Assert.Equal(1, hits);
        Assert.Equal(4096, kept.Length);
        Assert.Equal(new string('A', 4096), Encoding.ASCII.GetString(kept));
    }

    // ===================== SFTP-02: Trusted temp owner =====================

    [Fact]
    public void SftpPanel_IsTrustedTempOwner_ChecksAllowedSids()
    {
        var current = WindowsIdentity.GetCurrent().User!;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

        Assert.True(SftpPanel.IsTrustedTempOwner(current, current));
        Assert.True(SftpPanel.IsTrustedTempOwner(system, current));
        Assert.True(SftpPanel.IsTrustedTempOwner(admins, current));
        Assert.False(SftpPanel.IsTrustedTempOwner(everyone, current));
        Assert.False(SftpPanel.IsTrustedTempOwner(null, current));
    }

    [Fact]
    public void SftpPanel_EnsureProtectedTempRoot_CreatesAndValidatesTempFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nubis-audit16-{Guid.NewGuid():N}");
        var leaf = Path.Combine(root, "sub", "leaf");
        try
        {
            SftpPanel.EnsureProtectedTempRoot(root, leaf);
            Assert.True(Directory.Exists(leaf));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void SftpPanel_IsUnder_HandlesDriveRoot()
    {
        Assert.True(SftpPanel.IsUnder(@"C:\sub\leaf", @"C:\"));
        Assert.False(SftpPanel.IsUnder(@"C:\", @"C:\"));
        Assert.False(SftpPanel.IsUnder(@"C:\Temp\Nubis\sftp\", @"C:\Temp\Nubis\sftp"));
        Assert.False(SftpPanel.IsUnder(@"C:\Temp\Nubis\sftp2", @"C:\Temp\Nubis\sftp"));
    }

    // ===================== SFTP-03: Edit size classification =====================

    [Fact]
    public void SftpPanel_ClassifyEditSize_HandlesAllowConfirmAndReject()
    {
        const long mb50 = 50L * 1024 * 1024;
        Assert.Equal(SftpPanel.EditSizeAction.Allow, SftpPanel.ClassifyEditSize(1024, 2048));
        Assert.Equal(SftpPanel.EditSizeAction.Confirm, SftpPanel.ClassifyEditSize(1024, mb50 + 1));
        Assert.Equal(SftpPanel.EditSizeAction.Allow, SftpPanel.ClassifyEditSize(mb50 + 1, mb50 + 10));
        Assert.Equal(SftpPanel.EditSizeAction.RejectTooLarge, SftpPanel.ClassifyEditSize(1024, (long)Array.MaxLength + 1));
        Assert.Equal(SftpPanel.EditSizeAction.RejectTooLarge, SftpPanel.ClassifyEditSize(mb50 + 1, (long)int.MaxValue + 1));
    }
}
