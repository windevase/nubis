using System;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit20 Phase 1 (U1–U6) Sessions · Terminal · UI · HostEditor 보안 및 안정성 수정 검증</summary>
public class Audit20UiSessionsTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(Path.Combine(parts) + " not found from " + AppContext.BaseDirectory);
    }

    [Fact]
    public void U1_TerminalHtml_And_SessionSources_FlushOsc7AndGateUnrenderedOutput()
    {
        var html = File.ReadAllText(RepoFile("RemoteClient", "wwwroot", "terminal.html"));
        Assert.Contains("function flushOsc7()", html);
        Assert.Contains("function readPromptScreen(lines)", html);
        Assert.Contains("writesInFlight > 0 || osc7Pending !== null || term.buffer.active.type !== 'normal'", html);
        var flushIdx = html.IndexOf("flushOsc7();", html.IndexOf("case 'out':", StringComparison.Ordinal), StringComparison.Ordinal);
        var ackIdx = html.IndexOf("post({ t: 'ack', n });", html.IndexOf("case 'out':", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(flushIdx >= 0 && ackIdx > flushIdx, "flushOsc7() must be called before ack in case 'out'");

        var xtermSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "XtermView.cs"));
        Assert.Contains("internal bool HasUnrenderedOutput", xtermSrc);
        Assert.Contains("internal void FlushIfUnthrottled()", xtermSrc);
        Assert.Contains("readPromptScreen({lines})", xtermSrc);

        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        Assert.Contains("_term.FlushIfUnthrottled();", infoSrc);
        Assert.Contains("if (!_term.IsReady || _term.HasUnrenderedOutput) return false;", infoSrc);
    }

    [Theory]
    [InlineData("ubuntu@web01:~$ \x1b[02K", "")]
    [InlineData("abc\r\x1b[00K", "")]
    [InlineData("ubuntu@web01:~$ \x1b[02J", "")]
    [InlineData("hello world\x1b[1G\x1b[K", "")]
    [InlineData("0123456789abcdef\x1b[16D\x1b[K", "")]
    [InlineData("ubuntu@web01:~$ \u009b2K", "")]
    [InlineData("\u009d0;title\u009ctext", "text")]
    [InlineData("\x1b]0;title\u009ctext", "text")]
    [InlineData("abcdef\r\x1b[2C\x1b[2P", "abef")]
    [InlineData("abcdef\r\x1b[1C\x1b[3X", "a   ef")]
    [InlineData("abcdef\x1b[1;3HZ", "abZdef")]
    [InlineData("abcdef\x1b[1;2fY", "aYcdef")]
    [InlineData("a\x1b[999999999999999C", "a")]
    public void U2_CollapseCarriageReturns_HandlesLeadingZerosC1AndCursorOps(string input, string expected)
    {
        Assert.Equal(expected, XtermView.CollapseCarriageReturns(input));
    }

    [Fact]
    public void U2_ReadPendingLines_StripsC1CsiOscAndControlStrings()
    {
        var raw = "\u009b31mred\u009b0m \u009d0;win\u009c\u0090ignored-dcs\u009c\u0098ignored-sos\u009c\u009eignored-pm\u009c\u009fignored-apc\u009cok";
        Assert.Equal("red ok", XtermView.ReadPendingLines(new StringBuilder(raw), new StringBuilder(), 4));
        Assert.Equal("red ok", XtermView.ReadPendingPromptLines(new StringBuilder(raw), new StringBuilder(), 4));
    }

    [Fact]
    public void U3_MainWindowTabs_UsesPromptGateAndRevalidatesSharedVault()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Tabs.cs"));
        Assert.Contains("PromptSharedVaultSaveAsync(", src);
        Assert.Contains("await SessionPromptGate.Gate.WaitAsync();", src);
        Assert.Contains("var openedAt = current.Updated;", src);
        Assert.Contains("latest.Updated != openedAt", src);
        Assert.Contains("string.IsNullOrWhiteSpace(v.Username)", src);
        Assert.Contains("keepHostUsername", src);
    }

    [Theory]
    [InlineData(2055, true)]
    [InlineData(2311, true)]
    [InlineData(2567, true)]
    [InlineData(2823, true)]
    [InlineData(3079, true)]
    [InlineData(3335, true)]
    [InlineData(3591, true)]
    [InlineData(3847, true)]
    [InlineData(4615, true)]
    [InlineData(0x0300000D, true)]
    [InlineData(0x03000015, true)]
    [InlineData(0x03000046, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public void U4_RdpSessionView_IsAuthFailureReason_MatchesExpandedCodes(int reason, bool expected)
    {
        Assert.Equal(expected, RdpSessionView.IsAuthFailureReason(reason));
    }

    [Fact]
    public void U4_RdpSessionView_ClearsUnverifiedCredentialsOnDisconnect()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpSessionView.cs"));
        Assert.Contains("_credentialsVerified", src);
        Assert.Contains("if (!_credentialsVerified && (string.IsNullOrWhiteSpace(_host.Username) || string.IsNullOrEmpty(_host.Password)))", src);
    }

    [Theory]
    [InlineData("http://localhost./", true)]
    [InlineData("http://app.localhost/", true)]
    [InlineData("http://sub.localhost./", true)]
    [InlineData("http://[::ffff:127.0.0.2]/", true)]
    [InlineData("http://0.0.0.0/", true)]
    [InlineData("http://[::]/", true)]
    [InlineData("https://example.com/", false)]
    public void U5_XtermView_ShouldConfirmLink_DetectsLocalhostAndAnyAddresses(string uri, bool expected)
    {
        Assert.Equal(expected, XtermView.ShouldConfirmLink(uri, requestedConfirm: false));
    }

    [Fact]
    public void U6_HostEditor_NormalizesAndValidatesHostsGatewayAndJump()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.HostEditor.cs"));
        Assert.Contains("PortForwards.NormalizeHost(EdAddress.Text)", src);
        Assert.Contains("PortForwards.NormalizeHost(EdPublicIp.Text)", src);
        Assert.Contains("McpHostRules.AddressError(\"주소\", address)", src);
        Assert.Contains("McpHostRules.AddressError(\"공인 IP\", publicIp)", src);
        Assert.Contains("ImportMerge.IsValidIpv6WithOptionalZone(address)", src);
        Assert.Contains("ImportMerge.IsValidIpv6WithOptionalZone(publicIp)", src);
        Assert.Contains("McpHostRules.NormalizeGateway(EdGateway.Text, out var gwErr)", src);
        Assert.Contains("McpHostRules.JumpError(probe, jump)", src);
    }

    [Fact]
    public void Review_AnsiStripRegex_NonBacktracking_NoReDoS()
    {
        var hostile = new string('\u0090', 20000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = XtermView.ReadPendingLines(new StringBuilder(hostile), new StringBuilder(), 4);
        sw.Stop();
        Assert.Equal("", result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"ReadPendingLines took {sw.Elapsed}");

        var xtermSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "XtermView.cs"));
        Assert.DoesNotContain("AnsiStripRegex", xtermSrc);
        Assert.Contains("new VtScanner", xtermSrc);
    }

    [Theory]
    [InlineData("\u0090dcs\u009cok", "ok")]
    [InlineData("\u0098sos\u009cok", "ok")]
    [InlineData("\u009epm\u009cok", "ok")]
    [InlineData("\u009fapc\u009cok", "ok")]
    [InlineData("\x1bPdcs\x1b\\ok", "ok")]
    [InlineData("\x1bXsos\x1b\\ok", "ok")]
    [InlineData("\x1b^pm\x1b\\ok", "ok")]
    [InlineData("\x1b_apc\x1b\\ok", "ok")]
    [InlineData("\x1b]0;unterminated\x1b[31mred\x1b[0m", "red")]
    [InlineData("\x1bPdcs\x1b[31mred\x1b[0m", "red")]
    [InlineData("abc\x1b[1 Kdef", "abcdef")]
    [InlineData("abc\x1b[2 Jdef", "abcdef")]
    public void Review_CollapseCarriageReturns_HandlesControlStringsOscAbortAndCsiIntermediate(string input, string expected)
    {
        Assert.Equal(expected, XtermView.CollapseCarriageReturns(input));
    }

    [Theory]
    [InlineData("http://[::ffff:0.0.0.0]/", true)]
    [InlineData("http://[::ffff:127.0.0.2%251]/", true)]
    [InlineData("http://[::1%251]/", true)]
    [InlineData("https://example.com/", false)]
    public void Review_ShouldConfirmLink_HandlesIpv4MappedAnyAndZoneIds(string uri, bool expected)
    {
        Assert.Equal(expected, XtermView.ShouldConfirmLink(uri, requestedConfirm: false));
    }

    [Fact]
    public void Review_SourceGuards_Rdp_Tabs_Info_HostEditor_ReadPrompt()
    {
        var rdpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpSessionView.cs"));
        Assert.Contains("if (_user == null || _password == null || _forcePrompt)", rdpSrc);

        var tabsSrc = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Tabs.cs"));
        Assert.Contains("await Dispatcher.Yield(DispatcherPriority.Normal);", tabsSrc);
        Assert.Contains("if (keepHostUsername) saved.Username = user;", tabsSrc);
        Assert.Contains("if (string.IsNullOrEmpty(password) || v.Password == password)", tabsSrc);

        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        var methodIdx = infoSrc.IndexOf("public async Task<bool> CanAutoApproveAtPromptAsync()", StringComparison.Ordinal);
        var readIdx = infoSrc.IndexOf("var screen = await _term.ReadPromptScreenAsync(4);", methodIdx, StringComparison.Ordinal);
        var recheckIdx = infoSrc.IndexOf("if (_status != SessionStatus.Connected || !_term.IsReady || _term.HasUnrenderedOutput) return false;", readIdx, StringComparison.Ordinal);
        Assert.True(methodIdx >= 0 && readIdx > methodIdx && recheckIdx > readIdx, "Must recheck session/term state after awaiting ReadPromptScreenAsync");

        var editorSrc = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.HostEditor.cs"));
        Assert.Contains("address.Length > McpHostRules.MaxAddressLength", editorSrc);
        Assert.Contains("publicIp.Length > McpHostRules.MaxAddressLength", editorSrc);
    }
}
