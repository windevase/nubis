using System;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit21 UI · Sessions · RDP · HostEditor 보안 및 안정성 수정 검증</summary>
public class Audit21UiSessionsTests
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

    [Theory]
    [InlineData(null, "/dev")]
    [InlineData("/home/ubuntu/dev", "/dev")]
    [InlineData("/tmp/dev", "/dev")]
    public void TerminalCwd_Resolve_AbsoluteCdOverridesMatchingLeaf(string? current, string expected)
    {
        const string screen = "[ec2-user@ip-10-0-0-1 dev]$ cd /dev\n[ec2-user@ip-10-0-0-1 dev]$ ";
        Assert.Equal(expected, TerminalCwd.Resolve(screen, "/home/ubuntu", current));
    }

    [Fact]
    public void TerminalCwd_Resolve_RelativeCdDoesNotDoubleApply_AndFailedCdStaysPut()
    {
        const string cdLogs = "[ec2-user@ip-10-0-0-1 app]$ cd logs\n[ec2-user@ip-10-0-0-1 logs]$ ";
        var first = TerminalCwd.Resolve(cdLogs, "/home/ec2-user", "/home/ec2-user/app");
        Assert.Equal("/home/ec2-user/app/logs", first);
        Assert.Equal(first, TerminalCwd.Resolve(cdLogs, "/home/ec2-user", first));

        const string cdNope = "[ec2-user@ip-10-0-0-1 app]$ cd nope\n-bash: cd: nope: No such file or directory\n[ec2-user@ip-10-0-0-1 app]$ ";
        Assert.Equal("/home/ec2-user/app", TerminalCwd.Resolve(cdNope, "/home/ec2-user", "/home/ec2-user/app"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/home/ubuntu/dev")]
    public void CanAutoApprovePromptScreen_FailsClosedOnCdToDevWithMatchingLeaf(string? knownCwd)
    {
        const string screen = "[ubuntu@web01 dev]$ cd /dev\n[ubuntu@web01 dev]$ ";
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(screen, "ubuntu", "web01", null, false, knownCwd));
    }

    [Fact]
    public void SshSessionView_PassesAuthoritativeOsc7AndClearsStaleOnReject()
    {
        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        Assert.Contains("CanAutoApprovePromptScreen(screen, _authUser, _loginPromptHost, _sftp?.RunAs, _osc7ForeignHost, _lastCwd)", infoSrc);

        var sshSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("if (!accepted) { _lastCwd = null; return; }", sshSrc);
    }

    [Fact]
    public void IsSameSessionTarget_ValidatesMembershipAndEndpoint()
    {
        Assert.True(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1"));
        Assert.True(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "198.51.100.1",
            Protocol.Ssh, 22, "10.0.0.2", "198.51.100.1"));
        Assert.True(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "198.51.100.1",
            Protocol.Ssh, 22, "10.0.0.1", "198.51.100.2"));
        Assert.False(MainWindow.IsSameSessionTarget(
            false, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1"));
        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Rdp, 22, "10.0.0.1", "10.0.0.1"));
        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 2222, "10.0.0.1", "10.0.0.1"));
        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "198.51.100.1",
            Protocol.Ssh, 22, "10.0.0.2", "198.51.100.2"));
    }

    [Fact]
    public void SessionSource_And_Tabs_BindTargetAndJumpId()
    {
        var sourceSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SessionSource.cs"));
        Assert.Contains("Func<HostEntry?> Reload", sourceSrc);
        Assert.Contains("Action<Guid, string, string>? SaveJumpCredentials = null", sourceSrc);

        var connectSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Connect.cs"));
        Assert.Contains("_source?.SaveJumpCredentials?.Invoke(jump.Id, jump.Username, newPassword);", connectSrc);

        var tabsSrc = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Tabs.cs"));
        Assert.Contains("IsSameSessionTarget(", tabsSrc);
        Assert.Contains("x.Id == jumpId && x.Protocol == Protocol.Ssh && !ReferenceEquals(x, saved)", tabsSrc);
        Assert.Contains("if (!IsTargetStillValid(current)) return;", tabsSrc);
        Assert.Contains("current.Updated != expectedUpdated", tabsSrc);
        Assert.Contains("else if (choice == 1)", tabsSrc);
        var c1Idx = tabsSrc.IndexOf("else if (choice == 1)", StringComparison.Ordinal);
        Assert.True(c1Idx >= 0);
        var c1Body = tabsSrc.Substring(c1Idx, 300);
        Assert.Contains("latest.Updated != openedAt", c1Body);
        Assert.Contains("IsTargetStillValid(latest)", c1Body);
    }

    [Fact]
    public void RdpSessionView_GatesCredentialsVerifiedOnShouldSaveOnLogin()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpSessionView.cs"));
        var loginIdx = src.IndexOf("_rdp.LoginComplete +=", StringComparison.Ordinal);
        Assert.True(loginIdx >= 0);
        var block = src.Substring(loginIdx, 350);
        var gateIdx = block.IndexOf("if (ShouldSaveOnLogin(_credSspOff))", StringComparison.Ordinal);
        var verifiedIdx = block.IndexOf("_credentialsVerified = true;", StringComparison.Ordinal);
        var forceIdx = block.IndexOf("_forcePrompt = false;", StringComparison.Ordinal);
        Assert.True(gateIdx >= 0 && verifiedIdx > gateIdx && forceIdx > gateIdx);
    }

    [Theory]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ cd app\n[ec2-user@ip-10-0-0-1 app]$ ", "/home/ec2-user", "/home/ec2-user/app", null)]
    [InlineData("[ec2-user@ip-10-0-0-1 dev]$ cd ../../dev\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ubuntu", "/home/ubuntu/dev", null)]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ cd -- /dev\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ec2-user", "/home/ec2-user/app", "/dev")]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ cd -P /dev\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ec2-user", "/home/ec2-user/app", "/dev")]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ cd $DIR\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ec2-user", "/home/ec2-user/app", null)]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ cd -\n/dev\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ec2-user", "/home/ec2-user/app", null)]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ cd /dev && pwd\n/dev\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ec2-user", "/home/ec2-user/app", null)]
    [InlineData("[ec2-user@ip-10-0-0-1 app]$ pushd /dev\n[ec2-user@ip-10-0-0-1 dev]$ ", "/home/ec2-user", "/home/ec2-user/app", null)]
    public void TerminalCwd_Resolve_Round2EdgeCases(string screen, string home, string? current, string? expected)
    {
        Assert.Equal(expected, TerminalCwd.Resolve(screen, home, current));
    }

    [Theory]
    [InlineData("\x1b[38:2:255:0:0mhello\x1b[0m", "hello")]
    [InlineData("\x1b[4:3munderscore\x1b[0m", "underscore")]
    [InlineData("abcdef\x1b[2D\x1b[1J", "     f")]
    [InlineData("stale\x1b[2:0K", "")]
    [InlineData("abcdef\x1b[1:0GPassword: ", "Password: ")]
    [InlineData("abcdef\x1b[2D\x1b[;K", "abcd")]
    [InlineData("ubuntu@web01:~$ \x1b[1;;HPassword: ", "Password: 01:~$ ")]
    public void XtermView_CollapseCarriageReturns_HandlesColonCsiAndEd1(string input, string expected)
    {
        Assert.Equal(expected, XtermView.CollapseCarriageReturns(input));
    }

    [Fact]
    public void XtermView_IsPendingAlternateScreen_HandlesColonSubparameters()
    {
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?1049:0h"), new StringBuilder()));
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?1049:0h\x1b[?1049:0l"), new StringBuilder()));
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_StripsMultilineOscAndDcsAndColonSgr()
    {
        var raw = "line1\r\n\x1b]0;lineA\nlineB\x07\x1bPfoo\nbar\x1b\\\x1b[38:2:1:2:3mubuntu@web01:~$ \x1b[0m";
        var result = XtermView.ReadPendingPromptLines(new StringBuilder(raw), new StringBuilder(), 4);
        Assert.Equal("line1\nubuntu@web01:~$ ", result);
    }

    [Fact]
    public void TerminalHtml_HasCsp_And_XtermView_HooksFrameNavigationStartingSymmetrically()
    {
        var html = File.ReadAllText(RepoFile("RemoteClient", "wwwroot", "terminal.html"));
        Assert.Contains("http-equiv=\"Content-Security-Policy\"", html);
        Assert.Contains("default-src 'none'", html);
        Assert.Contains("connect-src 'none'", html);
        Assert.Contains("object-src 'none'", html);

        var xtermSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "XtermView.cs"));
        Assert.Contains("core.FrameNavigationStarting += OnNavigationStarting;", xtermSrc);
        Assert.Contains("core.FrameNavigationStarting -= OnNavigationStarting;", xtermSrc);
    }

    [Fact]
    public void LocalTerminalView_IsAtPromptAsync_FlushesGatesAndRechecksAfterAwait()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "LocalTerminalView.cs"));
        var methodIdx = src.IndexOf("public async Task<bool> IsAtPromptAsync()", StringComparison.Ordinal);
        Assert.True(methodIdx >= 0);
        var flushIdx = src.IndexOf("_term.FlushIfUnthrottled();", methodIdx, StringComparison.Ordinal);
        var preIdx = src.IndexOf("if (!_term.IsReady || _term.HasUnrenderedOutput) return false;", methodIdx, StringComparison.Ordinal);
        var readIdx = src.IndexOf("var screen = await _term.ReadPromptScreenAsync(4);", methodIdx, StringComparison.Ordinal);
        var postIdx = src.IndexOf("if (_status != SessionStatus.Connected || !_term.IsReady || _term.HasUnrenderedOutput) return false;", readIdx, StringComparison.Ordinal);
        Assert.True(flushIdx > methodIdx && preIdx > flushIdx && readIdx > preIdx && postIdx > readIdx);
    }

    [Fact]
    public void HostEditor_ValidatesJumpAfterReadd_UsesEffectiveSsh_AndNormalizesUntouchedAddresses()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.HostEditor.cs"));
        var readdIdx = src.IndexOf("var readd = false;", StringComparison.Ordinal);
        var jumpIdx = src.IndexOf("McpHostRules.JumpError(probe, jump)", StringComparison.Ordinal);
        Assert.True(readdIdx >= 0 && jumpIdx > readdIdx);
        Assert.Contains("JumpHostId = readd ? null : editing?.JumpHostId", src);
        Assert.Contains("var effectiveSsh = h.Protocol == Protocol.Ssh;", src);
        Assert.Contains("if (!effectiveSsh) { h.KeyPath = null; h.JumpHostId = null; h.PortForwards = null; }", src);
        Assert.Contains("else { h.RdpDisableNla = false; h.RdpGateway = null; }", src);
        Assert.Contains("var normAddr = PortForwards.NormalizeHost(h.PrimaryAddress);", src);
        Assert.Contains("var normPub = PortForwards.NormalizeHost(h.PublicIp);", src);
    }
}
