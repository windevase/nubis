using System;
using System.IO;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit19 Sessions · Terminal · UI · Dialogs 보안 및 안정성 수정 검증</summary>
public class Audit19UiSessionsTests
{
    private static string TerminalHtmlPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "RemoteClient", "wwwroot", "terminal.html");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("terminal.html not found from " + AppContext.BaseDirectory);
    }

    [Fact]
    public void DetachFromCloudCore_DoesNotLeakProfileDefaultPasswordWhenHostHasOwnAuth()
    {
        var profile = new CloudProfile
        {
            Id = Guid.NewGuid(),
            Name = "prod",
            DefaultUsername = "ec2-user",
            ProtectedDefaultPassword = "enc-default-password",
        };

        var withKey = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.10",
            KeyPath = @"C:\keys\id_ed25519",
            CloudProfileId = profile.Id,
        };
        MainWindow.DetachFromCloudCore(withKey, profile);
        Assert.Equal("ec2-user", withKey.Username);
        Assert.Null(withKey.ProtectedPassword);

        var withVault = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.11",
            VaultId = Guid.NewGuid(),
            CloudProfileId = profile.Id,
        };
        MainWindow.DetachFromCloudCore(withVault, profile);
        Assert.Null(withVault.ProtectedPassword);

        var withoutOwnAuth = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.12",
            Username = "   ",
            CloudProfileId = profile.Id,
        };
        MainWindow.DetachFromCloudCore(withoutOwnAuth, profile);
        Assert.Equal("ec2-user", withoutOwnAuth.Username);
        Assert.Equal("enc-default-password", withoutOwnAuth.ProtectedPassword);
    }

    [Fact]
    public void TerminalHtml_ContainsWriteSerializationAndPerCellLowercase()
    {
        var html = File.ReadAllText(TerminalHtmlPath());
        Assert.Contains("let writesInFlight = 0;", html);
        Assert.Contains("function runPaste(m)", html);
        Assert.Contains("if (m.requireBp && !(term.modes && term.modes.bracketedPasteMode)) { post({ t: 'paste', bp: false, retryId: m.id }); return; }", html);
        Assert.Contains("if (m.requireBp) post({ t: 'pasteDone', id: m.id });", html);
        Assert.Contains("++writesInFlight;", html);
        Assert.Contains("writesInFlight = Math.max(0, writesInFlight - 1);", html);
        Assert.Contains("if (m.requireBp && writesInFlight > 0) term.write('', () => runPaste(m));", html);
        Assert.Contains("const ch = (cell.getChars() || ' ').toLowerCase();", html);
        Assert.Contains("const s = c.s;", html);
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_CollapsesCarriageReturnOverwrites()
    {
        Assert.Equal("$ untu@web01:~", XtermView.ReadPendingPromptLines(new StringBuilder("ubuntu@web01:~\r$ "), new StringBuilder(), 4));
        Assert.Equal("ubuntu@web01:~$ ", XtermView.ReadPendingPromptLines(new StringBuilder("ubuntu@web01:~$ \rubuntu@web01:~$ "), new StringBuilder(), 4));
        Assert.Equal("foo", XtermView.ReadPendingPromptLines(new StringBuilder("foo\r"), new StringBuilder(), 4));
    }

    [Theory]
    [InlineData("\x1b[?1;1049h", true)]
    [InlineData("\x1b[?1;1049h\x1b[?1;1049l", false)]
    [InlineData("\x1b[?1047;25h", true)]
    [InlineData("\x1b[?1047;25h\x1b[?1;47l", false)]
    [InlineData("\x1b[?1;47h", true)]
    [InlineData("\x1b[?1049hhtop", true)]
    [InlineData("\x1b[?1049hless", true)]
    [InlineData("\x1b[?1049h\x1b[?1049lls", false)]
    public void XtermView_IsPendingAlternateScreen_HandlesCompoundDecset(string raw, bool expected)
    {
        Assert.Equal(expected, XtermView.IsPendingAlternateScreen(new StringBuilder(raw), new StringBuilder()));
    }

    [Fact]
    public void SshSessionView_AcceptOsc7_RejectsForeignAndHostlessAfterHostBearing()
    {
        string? osc7Host = null;
        var foreign = false;

        // Host-less before any host-bearing OSC 7 is accepted
        Assert.True(SshSessionView.AcceptOsc7("", ref osc7Host, ref foreign));
        Assert.Null(osc7Host);
        Assert.False(foreign);

        // First host-bearing OSC 7 locks host
        Assert.True(SshSessionView.AcceptOsc7("web01", ref osc7Host, ref foreign));
        Assert.Equal("web01", osc7Host);
        Assert.False(foreign);

        // Matching host (case-insensitive) is accepted
        Assert.True(SshSessionView.AcceptOsc7("WEB01", ref osc7Host, ref foreign));

        // Host-less after host-bearing OSC 7 is rejected without setting foreign
        Assert.False(SshSessionView.AcceptOsc7("", ref osc7Host, ref foreign));
        Assert.False(foreign);

        // Different host sets foreign and blocks all subsequent OSC 7 (even original host or empty)
        Assert.False(SshSessionView.AcceptOsc7("db01", ref osc7Host, ref foreign));
        Assert.True(foreign);
        Assert.False(SshSessionView.AcceptOsc7("web01", ref osc7Host, ref foreign));
        Assert.False(SshSessionView.AcceptOsc7("", ref osc7Host, ref foreign));
    }

    [Fact]
    public void TerminalCwd_And_CanAutoApprovePromptScreen_HandleBracketAbsolutePathsAndFailClosed()
    {
        Assert.Equal("/dev", TerminalCwd.Resolve("[ubuntu@web01 /dev]$ ", "/home/ubuntu", null));
        Assert.Equal("/dev/shm", TerminalCwd.Resolve("[ubuntu@web01 /dev/shm]$ ", "/home/ubuntu", null));
        Assert.Equal("/home/ubuntu/sub", TerminalCwd.Resolve("[ubuntu@web01 ~/sub]$ ", "/home/ubuntu", null));

        // Direct absolute bracket prompt under /dev must be denied regardless of knownCwd
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 /dev]$ ", "ubuntu", "web01", null, false, null));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 /dev]$ ", "ubuntu", "web01", null, false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 /dev/shm]$ ", "ubuntu", "web01", null, false, "/home/ubuntu"));

        // Unresolvable bracket prompt ("shm" with null/stale knownCwd) must fail closed
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 shm]$ ", "ubuntu", "web01", null, false, null));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 shm]$ ", "ubuntu", "web01", null, false, "/home/ubuntu"));
    }

    [Fact]
    public void SshSessionView_ChainedPasswordChanges_PreserveBaselineOldPassword()
    {
        var first = SshSessionView.NextTargetPasswordChange(null, "ubuntu", "pw1", "pw2");
        Assert.Equal(("ubuntu", "pw1", "pw2"), first);

        var second = SshSessionView.NextTargetPasswordChange(first, "ubuntu", "pw2", "pw3");
        Assert.Equal(("ubuntu", "pw1", "pw3"), second);

        var (kept, applyOld) = SshSessionView.ResolveTargetPasswordRefresh(second, "ubuntu", "pw1");
        Assert.Equal(second, kept);
        Assert.False(applyOld);

        // Non-chained password change resets baseline
        var reset = SshSessionView.NextTargetPasswordChange(second, "ubuntu", "external", "pw4");
        Assert.Equal(("ubuntu", "external", "pw4"), reset);

        // Jump chained rotation
        var jumpId = Guid.NewGuid();
        var j1 = SshSessionView.NextJumpPasswordChange(null, jumpId, "ec2-user", "j1", "j2");
        var j2 = SshSessionView.NextJumpPasswordChange(j1, jumpId, "ec2-user", "j2", "j3");
        Assert.Equal((jumpId, "ec2-user", "j1", "j3"), j2);
    }

    [Fact]
    public void ImportHostsDialog_SafeLocalInitialDir_NormalizesRelativeAndForwardSlashes()
    {
        var dot = ImportHostsDialog.SafeLocalInitialDir(".", "fallback");
        Assert.NotNull(dot);
        Assert.Equal(Path.GetFullPath("."), dot);

        var tempWithForwardSlashes = Path.GetTempPath().Replace('\\', '/');
        var normalized = ImportHostsDialog.SafeLocalInitialDir(tempWithForwardSlashes, "fallback");
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()), normalized);
    }

    [Fact]
    public void MainWindow_ResolveQuickConnectTarget_MatchesPublicIpWithUsePublic()
    {
        var rdp = new HostEntry
        {
            Label = "win-app",
            Protocol = Protocol.Rdp,
            Address = "10.0.1.20",
            PrivateIp = "10.0.1.20",
            PublicIp = "203.0.113.20",
        };
        var other = new HostEntry
        {
            Label = "win-db",
            Protocol = Protocol.Rdp,
            Address = "10.0.1.21",
        };

        var (hitPub, usePub) = MainWindow.ResolveQuickConnectTarget([rdp, other], "203.0.113.20");
        Assert.Same(rdp, hitPub);
        Assert.True(usePub);

        var (hitAddr, usePubAddr) = MainWindow.ResolveQuickConnectTarget([rdp, other], "10.0.1.20");
        Assert.Same(rdp, hitAddr);
        Assert.Null(usePubAddr);

        var (hitName, usePubName) = MainWindow.ResolveQuickConnectTarget([rdp, other], "WIN-APP");
        Assert.Same(rdp, hitName);
        Assert.Null(usePubName);

        var (miss, usePubMiss) = MainWindow.ResolveQuickConnectTarget([rdp, other], "10.0.1.2");
        Assert.Null(miss);
        Assert.Null(usePubMiss);
    }

    [Fact]
    public void XtermView_IsPendingAlternateScreen_HandlesLeadingZerosEmptyParamsC1CsiAndNoRedos()
    {
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?01049h"), new StringBuilder()));
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?;1049h"), new StringBuilder()));
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\u009b?1049h"), new StringBuilder()));
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder("\u009b?1049l"), new StringBuilder()));
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?01049h\x1b[?;1049l"), new StringBuilder()));
        // Boundary split across pending and outBuf
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?10"), new StringBuilder("49h")));
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\u009b?"), new StringBuilder("47h")));

        // 50 KB repeated "1049;" ReDoS guard — must finish well under 100 ms
        var bomb = new StringBuilder(52000);
        while (bomb.Length < 50000) bomb.Append("1049;");
        bomb.Append('h');
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(XtermView.IsPendingAlternateScreen(bomb, new StringBuilder()));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 100, $"IsPendingAlternateScreen took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_HandlesEraseBackspaceAndSurrogatePairs()
    {
        Assert.Equal("user@host:~$ ", XtermView.ReadPendingPromptLines(new StringBuilder("junk text\ruser@host:~$ \x1b[K"), new StringBuilder(), 4));
        Assert.Equal("user@host:~$ ", XtermView.ReadPendingPromptLines(new StringBuilder("user@host:~$ garbage\ruser@host:~$ \x1b[0K"), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("ubuntu@web01:~$ \x1b[2K"), new StringBuilder(), 4));
        Assert.Equal("abX", XtermView.ReadPendingPromptLines(new StringBuilder("abc\bX"), new StringBuilder(), 4));
        // Wide/non-ASCII glyph with backward cursor motion/erase fails closed ("") so cell-width mismatch cannot spoof prompts
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("a😀\r😀!"), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("😀\rX"), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("a😀b\b\x1b[K"), new StringBuilder(), 4));
    }

    [Fact]
    public void TerminalCwd_Combine_And_IsDevPath_NormalizeTildeAndDevAliases()
    {
        Assert.Equal("~/sub", TerminalCwd.Combine("~", "sub", "~"));
        Assert.Equal("~", TerminalCwd.Combine("~", ".", "~"));
        Assert.Equal("~", TerminalCwd.Combine("~/sub", "..", "~"));
        Assert.Null(TerminalCwd.Combine("~", "../etc", "~"));
        Assert.Equal("/home/ubuntu/sub", TerminalCwd.Combine("/home/ubuntu", "~/sub", "/home/ubuntu"));

        // //dev and /tmp/../dev must be denied as /dev paths
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01://dev$ ", "ubuntu", "web01", null, false, null));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01:~$ ", "ubuntu", "web01", null, false, "//dev"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01:~$ ", "ubuntu", "web01", null, false, "/tmp/../dev"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01:~$ ", "ubuntu", "web01", null, false, "/tmp/../dev/null"));
        Assert.True(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01:~$ ", "ubuntu", "web01", null, false, "/tmp/dev"));
    }

    [Fact]
    public void MainWindow_ResolveQuickConnectTarget_UsePublicIpTrue_TypingPrivateIpUsesFalse()
    {
        var host = new HostEntry
        {
            Label = "web-pub",
            Protocol = Protocol.Ssh,
            Address = "10.0.2.10",
            PrivateIp = "10.0.2.10",
            PublicIp = "203.0.113.10",
            UsePublicIp = true,
        };

        // Typing private IP when UsePublicIp is true should explicitly request viaPublic = false
        var (hitPriv, usePubPriv) = MainWindow.ResolveQuickConnectTarget([host], "10.0.2.10");
        Assert.Same(host, hitPriv);
        Assert.False(usePubPriv);

        // Typing public IP (which is EffectiveAddress) keeps default (null)
        var (hitPub, usePubPub) = MainWindow.ResolveQuickConnectTarget([host], "203.0.113.10");
        Assert.Same(host, hitPub);
        Assert.Null(usePubPub);
    }

    [Fact]
    public void DetachFromCloudCore_EmptyUsernameVault_CopiesProfileDefaultUsername()
    {
        var vaultId = Guid.NewGuid();
        var entry = new VaultEntry { Id = vaultId, Name = "key-only-empty-user-" + vaultId.ToString("N")[..6], Username = "" };
        var profile = new CloudProfile
        {
            Id = Guid.NewGuid(),
            Name = "prod",
            DefaultUsername = "ec2-user",
            SshVaultId = vaultId,
        };
        var host = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.50",
            Username = "",
            CloudProfileId = profile.Id,
        };
        try
        {
            VaultStore.Upsert(entry);
            MainWindow.DetachFromCloudCore(host, profile);
            Assert.Equal(vaultId, host.VaultId);
            Assert.Equal("ec2-user", host.Username);
        }
        finally
        {
            VaultStore.Remove(vaultId);
        }
    }

    [Fact]
    public void ImportHostsDialog_SafeLocalInitialDir_And_SshSessionSources_HaveHardeningGuards()
    {
        var root = Path.GetFullPath(AppContext.BaseDirectory);
        var dir = new DirectoryInfo(root);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RemoteClient", "Dialogs", "ImportHostsDialog.Rdp.cs")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var rdpSrc = File.ReadAllText(Path.Combine(dir!.FullName, "RemoteClient", "Dialogs", "ImportHostsDialog.Rdp.cs"));
        Assert.Contains("HasReparsePointSegment(root, full)", rdpSrc);
        Assert.Contains("FileAttributes.ReparsePoint", rdpSrc);
        Assert.Contains("File.GetAttributes(", rdpSrc);

        var sshSrc = File.ReadAllText(Path.Combine(dir.FullName, "RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("if (_status != SessionStatus.Connected) return;", sshSrc);

        var sshConnSrc = File.ReadAllText(Path.Combine(dir.FullName, "RemoteClient", "Sessions", "SshSessionView.Connect.cs"));
        Assert.Contains("_lastCwd = null;", sshConnSrc);
        var trySetIdx = sshConnSrc.IndexOf("if (!TrySetConnected()) return;", StringComparison.Ordinal);
        Assert.True(trySetIdx >= 0);
        var afterTrySet = sshConnSrc.Substring(trySetIdx, 400);
        Assert.Contains("_osc7Host = null;", afterTrySet);
        Assert.Contains("_osc7ForeignHost = false;", afterTrySet);

        var hostKeySrc = File.ReadAllText(Path.Combine(dir.FullName, "RemoteClient", "Sessions", "SshSessionView.HostKey.cs"));
        Assert.Contains("(!KnownHostStore.IsRejected(known) || openSsh == OpenSshKnownHosts.Verdict.Match)", hostKeySrc);
        Assert.Contains("if (openSsh == OpenSshKnownHosts.Verdict.Match) openSsh = OpenSshKnownHosts.Verdict.Unknown;", hostKeySrc);

        var xtermSrc = File.ReadAllText(Path.Combine(dir.FullName, "RemoteClient", "Sessions", "XtermView.cs"));
        Assert.DoesNotContain("AltScreenRegex", xtermSrc);
        Assert.Contains("case \"pasteDone\":", xtermSrc);
        Assert.Contains("_pendingBpPasteId", xtermSrc);
        Assert.Contains("_nextPasteId", xtermSrc);
    }
}
