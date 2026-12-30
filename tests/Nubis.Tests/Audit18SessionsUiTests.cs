using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit18 Sessions · Terminal · UI · Dialogs 보안 및 안정성 수정 검증</summary>
public class Audit18SessionsUiTests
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
    public void SshSessionView_ResolveTargetPasswordRefresh_PreservesPendingChangeWhileFreshIsOld()
    {
        (string User, string Old, string New)? pending = ("ubuntu", "old-pw", "new-pw");

        // Reload() still returns old password -> preserve pending change, do not overwrite _host
        var (kept, applyOld) = SshSessionView.ResolveTargetPasswordRefresh(pending, "ubuntu", "old-pw");
        Assert.Equal(pending, kept);
        Assert.False(applyOld);

        // Reload() now returns new (or externally edited) password -> clear pending, apply fresh
        var (clearedSaved, applySaved) = SshSessionView.ResolveTargetPasswordRefresh(pending, "ubuntu", "new-pw");
        Assert.Null(clearedSaved);
        Assert.True(applySaved);

        var (clearedOther, applyOther) = SshSessionView.ResolveTargetPasswordRefresh(pending, "ubuntu", "external-pw");
        Assert.Null(clearedOther);
        Assert.True(applyOther);

        // Username changed -> clear pending, apply fresh
        var (clearedUser, applyUser) = SshSessionView.ResolveTargetPasswordRefresh(pending, "admin", "old-pw");
        Assert.Null(clearedUser);
        Assert.True(applyUser);

        // No pending change -> apply fresh
        var (stillNull, applyNone) = SshSessionView.ResolveTargetPasswordRefresh(null, "ubuntu", "old-pw");
        Assert.Null(stillNull);
        Assert.True(applyNone);
    }

    [Fact]
    public void XtermView_PastePolicy_EnforcesBracketedPasteRecheckAndControlStripping()
    {
        // Multi-line + confirm + bracketed + not stripped => no dialog, requireBp = true
        Assert.Equal((false, true), XtermView.PastePolicy("echo 1\recho 2", stripped: false, bracketed: true, confirmMultiline: true));
        // Multi-line + confirm + not bracketed => ask dialog, requireBp = false
        Assert.Equal((true, false), XtermView.PastePolicy("echo 1\recho 2", stripped: false, bracketed: false, confirmMultiline: true));
        // Multi-line + confirm off => no dialog, no requireBp
        Assert.Equal((false, false), XtermView.PastePolicy("echo 1\recho 2", stripped: false, bracketed: true, confirmMultiline: false));
        Assert.Equal((false, false), XtermView.PastePolicy("echo 1\recho 2", stripped: false, bracketed: false, confirmMultiline: false));
        // Single-line => no dialog, no requireBp
        Assert.Equal((false, false), XtermView.PastePolicy("echo 1", stripped: false, bracketed: true, confirmMultiline: true));
        Assert.Equal((false, false), XtermView.PastePolicy("echo 1", stripped: false, bracketed: false, confirmMultiline: true));
        // Stripped control chars => always ask, no requireBp
        Assert.Equal((true, false), XtermView.PastePolicy("echo 1", stripped: true, bracketed: true, confirmMultiline: false));
        Assert.Equal((true, false), XtermView.PastePolicy("echo 1\recho 2", stripped: true, bracketed: true, confirmMultiline: true));
    }

    [Fact]
    public void TerminalHtml_ContainsPasteRecheckAndLowContrastUrlFilter()
    {
        var html = File.ReadAllText(TerminalHtmlPath());
        Assert.Contains("if (m.requireBp && !(term.modes && term.modes.bracketedPasteMode)) { post({ t: 'paste', bp: false, retryId: m.id }); return; }", html);
        Assert.Contains("function isLowContrastCell(cell)", html);
        Assert.Contains("themeRgb = buildThemeRgb(s.theme);", html);
        Assert.Contains("(term.options.minimumContrastRatio === 1) && isLowContrastCell(cell)", html);
        Assert.Contains("ratio < 1.8", html);
        Assert.Contains("cell.isInverse()", html);
        Assert.Contains("drawBoldTextInBrightColors", html);
        Assert.Contains("fgVal += 8;", html);
        Assert.Contains("cell.isDim()", html);
        Assert.Contains("const inv = !!cell.isInverse();", html);
        Assert.Contains("inv ? themeRgb.bg : themeRgb.fg", html);
        Assert.Contains("inv ? themeRgb.fg : themeRgb.bg", html);
        var inverseIdx = html.IndexOf("const inv = !!cell.isInverse();", StringComparison.Ordinal);
        var boldBrightIdx = html.IndexOf("drawBoldTextInBrightColors", StringComparison.Ordinal);
        Assert.True(inverseIdx >= 0 && boldBrightIdx > inverseIdx);
    }

    [Fact]
    public void PaletteIndex_ExactMatchOnNonFirstAddress_OutranksPrefixMatch()
    {
        var prefixOnly = new PaletteItem
        {
            Kind = PaletteKind.Host,
            Title = "host-prefix",
            Addresses = ["10.0.0.10"],
        };
        var exactSecond = new PaletteItem
        {
            Kind = PaletteKind.Host,
            Title = "host-exact-second",
            Addresses = ["10.0.0.10", "10.0.0.1"],
        };
        var exactSecondNoFirstPrefix = new PaletteItem
        {
            Kind = PaletteKind.Host,
            Title = "host-exact-after-other",
            Addresses = ["192.168.1.5", "10.0.0.1"],
        };

        var index = new PaletteIndex([prefixOnly, exactSecond, exactSecondNoFirstPrefix]);
        var results = new List<PaletteItem>();
        index.Search("10.0.0.1", results, 10);

        Assert.Equal(3, results.Count);
        Assert.Equal("host-prefix", results.Last().Title);
        Assert.Contains(results.Take(2), r => r.Title == "host-exact-second");
        Assert.Contains(results.Take(2), r => r.Title == "host-exact-after-other");
    }

    [Fact]
    public void ImportHostsDialog_SafeLocalInitialDir_RejectsUncAndDevicePaths()
    {
        var tempDir = Path.GetTempPath();
        Assert.Equal(tempDir, ImportHostsDialog.SafeLocalInitialDir(tempDir, "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(null, "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir("   ", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(@"\\server\share\dir", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(@"//server/share/dir", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(@"\\?\UNC\server\share", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(@"\\.\pipe\test", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir("  \\\\198.51.100.10\\share", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(@"  \??\UNC\198.51.100.10\share", "fallback"));
        Assert.Equal("fallback", ImportHostsDialog.SafeLocalInitialDir(Path.Combine(tempDir, Guid.NewGuid().ToString("N")), "fallback"));
        Assert.Null(ImportHostsDialog.SafeLocalInitialDir(@"\\server\share\dir"));
    }

    [Fact]
    public void SshSessionView_CanAutoApprovePromptScreen_EnforcesHostUserSudoOsc7AndDev()
    {
        const string prompt = "ubuntu@web01:~$ ";
        Assert.True(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "web01", null, false, "/home/ubuntu"));
        Assert.True(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "WEB01", null, false, null));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", null, null, false, "/var/log"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "other-host", null, false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "root", "web01", null, false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "web01", "root", false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "web01", null, true, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "web01", null, false, "/dev"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "web01", null, false, "/dev/shm"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01:/dev$ ", "ubuntu", "web01", null, false, null));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("ubuntu@web01:/dev$ ", "ubuntu", "web01", null, false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 ~]$ cd /dev\n[ubuntu@web01 dev]$ ", "ubuntu", "web01", null, false, null));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen("[ubuntu@web01 ~]$ cd /dev\n[ubuntu@web01 dev]$ ", "ubuntu", "web01", null, false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, null, "web01", null, false, "/home/ubuntu"));
    }
}
