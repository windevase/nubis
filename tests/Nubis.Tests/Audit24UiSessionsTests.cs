using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit24 UI · Sessions · RDP · Dialogs 보안 및 안정성 수정 검증</summary>
public class Audit24UiSessionsTests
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
    public void SshSessionView_CanAutoApprovePromptScreen_FailsClosedWhenLoginPromptHostNull()
    {
        const string prompt = "ubuntu@web01:~$ ";
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", null, null, false, "/home/ubuntu"));
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", null, null, false, "/var/log"));
        Assert.True(SshSessionView.CanAutoApprovePromptScreen(prompt, "ubuntu", "web01", null, false, "/home/ubuntu"));
    }

    [Fact]
    public void SshSessionView_ResolvePromptFollowUser_RespectsAllowCaptureLoginHost()
    {
        string? loginHost = null;
        Assert.Null(SshSessionView.ResolvePromptFollowUser("ubuntu@web01:~$ ", "ubuntu", ref loginHost, osc7ForeignHost: false, allowCaptureLoginHost: false));
        Assert.Null(loginHost);

        Assert.Equal("ubuntu", SshSessionView.ResolvePromptFollowUser("ubuntu@web01:~$ ", "ubuntu", ref loginHost, osc7ForeignHost: false, allowCaptureLoginHost: true));
        Assert.Equal("web01", loginHost);

        // Cursor line blank (trailing newline) -> must return null even with matching prompt above
        Assert.Null(SshSessionView.ResolvePromptFollowUser("ubuntu@web01:~$ \n", "ubuntu", ref loginHost, osc7ForeignHost: false, allowCaptureLoginHost: true));
    }

    [Fact]
    public void SshSessionView_SourceContracts_CaptureWindowAndInfoHostCheck()
    {
        var sftpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Sftp.cs"));
        Assert.Contains("private volatile bool _loginPromptCaptureOpen;", sftpSrc);
        Assert.Contains("allowCaptureLoginHost: _loginPromptCaptureOpen", sftpSrc);
        Assert.Contains("if (gen == _gen) _loginPromptCaptureOpen = false;", sftpSrc);

        var sshSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("_loginPromptCaptureOpen = false;", sshSrc);
        Assert.Contains("if (text.Contains('\\r') || text.Contains('\\n')) OnCommandEntered();", sshSrc);

        var connSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Connect.cs"));
        Assert.Contains("_loginPromptCaptureOpen = true;", connSrc);
        Assert.Contains("internal string DialedAddress => _dialedAddress;", connSrc);
        Assert.Contains("ShouldKeepPublicIp(fresh, _host.PublicIp)", connSrc);

        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        Assert.Contains("var promptHost = onCursor && !_osc7ForeignHost ? TerminalCwd.PromptHost(screen) : null;", infoSrc);
        Assert.Contains("if (_loginPromptCaptureOpen && _loginPromptHost == null && MatchingLoginPromptHost(screen, _authUser) is { } matched)", infoSrc);
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_BlanksSgr8HiddenText()
    {
        var hiddenPrompt = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8mubuntu@web01:~$ \x1b[28m"), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", hiddenPrompt);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), hiddenPrompt);

        var combinedHidden = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[1;8mroot@web01:~#\x1b[0m"), new StringBuilder(), 4);
        Assert.DoesNotContain("root@web01", combinedHidden);
        Assert.Equal(new string(' ', "root@web01:~#".Length), combinedHidden);

        // 256-color palette index 8 (bright black) must NOT be treated as SGR 8 conceal
        var color8Visible = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[38;5;8mubuntu@web01:~$ \x1b[0m"), new StringBuilder(), 4);
        Assert.Equal("ubuntu@web01:~$ ", color8Visible);

        var normalVisible = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[32mubuntu@web01:~$ \x1b[m"), new StringBuilder(), 4);
        Assert.Equal("ubuntu@web01:~$ ", normalVisible);

        // Multi-line SGR 8 conceal stays masked across newlines
        var multiLineHidden = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\nubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", multiLineHidden);
        Assert.Equal("\n" + new string(' ', "ubuntu@web01:~$ ".Length), multiLineHidden);

        // Private-parameter SGR (> / < / = / ?) must not reset or set conceal
        var privateResetBypass = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[>0mubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", privateResetBypass);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), privateResetBypass);

        var privateSetIgnored = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[>4;8mvisible"), new StringBuilder(), 4);
        Assert.Equal("visible", privateSetIgnored);

        // Colon-subparameter extended color must NOT consume following SGR 8
        var subparamColorThenConceal = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[38;2:255:0:0;8mubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", subparamColorThenConceal);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), subparamColorThenConceal);

        // Unknown extended-color mode (1) consumes 4 params (matches xterm.js _extractColor), skipping trailing 28
        var unknownExtModeSkips28 = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8;38;1;28mubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", unknownExtModeSkips28);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), unknownExtModeSkips28);

        // SGR 8 with colon subparameter still conceals
        var subparamConceal = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8:1mubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", subparamConceal);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), subparamConceal);

        // 32-parameter cap drops trailing ;28 reset
        var paramCapDrops28 = XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[8;" + string.Join(";", Enumerable.Repeat("1", 31)) + ";28mubuntu@web01:~$ "),
            new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", paramCapDrops28);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), paramCapDrops28);

        // 32-subparameter cap prevents :5 from marking 38 as having a subparam, so 28 is consumed as color mode
        var subparamCapConsumes28 = XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[8" + new string(':', 32) + ";38:5;28mubuntu@web01:~$ "),
            new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", subparamCapConsumes28);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), subparamCapConsumes28);

        // ESC 7 / ESC 8 and CSI s / CSI u save/restore SGR 8 conceal
        var escSaveRestore = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\u001b7\x1b[0m\u001b8ubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", escSaveRestore);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), escSaveRestore);

        var csiSaveRestore = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[s\x1b[0m\x1b[uubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", csiSaveRestore);
        Assert.Equal(new string(' ', "ubuntu@web01:~$ ".Length), csiSaveRestore);

        // Normal un-conceal and save-without-restore remain visible
        var normalReset = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[28mubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.Equal("ubuntu@web01:~$ ", normalReset);

        var savedWithoutRestore = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\u001b7\x1b[0mubuntu@web01:~$ "), new StringBuilder(), 4);
        Assert.Equal("ubuntu@web01:~$ ", savedWithoutRestore);
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_Round3VtStateAndFraming()
    {
        const string prompt = "ubuntu@web01:~$ ";
        var masked = new string(' ', prompt.Length);

        // Save/restore with numeric param on CSI 0 s
        var csi0s = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[0s\x1b[0m\x1b[u" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", csi0s);
        Assert.Equal(masked, csi0s);

        // DEC private mode 1048 save/restore cursor+attr
        var dec1048 = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[?1048h\x1b[0m\x1b[?1048l" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", dec1048);
        Assert.Equal(masked, dec1048);

        // DEC private mode 1049 save/alt-enter and alt-exit/restore
        var dec1049 = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[?1049h\x1b[0m\x1b[?1049l" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", dec1049);
        Assert.Equal(masked, dec1049);

        // DECRST 47/1047 fails closed because xterm.js copies _alt cursor into _normal cursor on exit
        var altSavedIsolation = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\u001b7\x1b[?47h\x1b[0m\u001b7\x1b[?47l\u001b8" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", altSavedIsolation);
        Assert.Equal("", altSavedIsolation);

        // 32-parameter cap on DECSET/DECRST ignores 33rd param 1049l
        var altParamCapPayload = "\x1b[?1049h\x1b[?" + string.Join(";", Enumerable.Repeat("1", 32)) + ";1049l" + prompt;
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder(altParamCapPayload), new StringBuilder()));
        var altParamCapPrompt = XtermView.ReadPendingPromptLines(new StringBuilder(altParamCapPayload), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", altParamCapPrompt);

        // SGR 8 before 256-char prefix slice boundary still masks prompt lines
        var prefixState = XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[8m" + new string('x', 300) + "\r\n\n\n\n\n" + prompt),
            new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", prefixState);
        Assert.Equal("\n\n\n" + masked, prefixState);

        // Embedded C0/DEL inside ESC/CSI sequences
        var c0Bel = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8\x07m\r" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", c0Bel);
        Assert.Equal(masked, c0Bel);

        var c0Del = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8\x7fm\r" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", c0Del);
        Assert.Equal(masked, c0Del);

        var c0Lf = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8\nm\r" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", c0Lf);
        Assert.Equal("\n" + masked, c0Lf);

        var escC0Bel = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b\x07[8m\r" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", escC0Bel);
        Assert.Equal(masked, escC0Bel);

        // Positive reset cases remain visible
        var decstr = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[!p" + prompt), new StringBuilder(), 4);
        Assert.Equal(prompt, decstr);

        var ris = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\u001bc" + prompt), new StringBuilder(), 4);
        Assert.Equal(prompt, ris);

        var normalAltExit = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[?1049hhidden\x1b[?1049l" + prompt), new StringBuilder(), 4);
        Assert.Equal(prompt, normalAltExit);
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_Round4UnifiedVt500()
    {
        const string prompt = "ubuntu@web01:~$ ";
        var masked = new string(' ', prompt.Length);

        // Embedded C0 BEL / CAN inside CSI and OSC
        Assert.Equal(masked, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[0\x07m\x1b[8m\r" + prompt), new StringBuilder(), 4));
        Assert.Equal(masked, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8m\x1b[0\x1b[1\x07\x18m\r" + prompt), new StringBuilder(), 4));
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[32\x07m" + prompt + "\x1b[0m"), new StringBuilder(), 4));
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b]0;foo\x1b\x07\x18" + prompt), new StringBuilder(), 4));

        // Long CSI parameter (>256 chars) is NOT dropped
        Assert.Equal("\n\n\n" + masked, XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[8;" + new string('1', 260) + "m" + new string('x', 300) + "\r\n\n\n\n\n" + prompt),
            new StringBuilder(), 4));

        // C1 CSI inside OSC transitions out of OSC immediately
        Assert.Equal(masked, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b]0;\u009b8m\x07" + prompt), new StringBuilder(), 4));

        // ESC followed by non-ASCII (>= 0xA0) consumes the codepoint without reprocessing
        Assert.Equal("\n\n\n" + masked, XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[8m\u001b가" + new string('가', 300) + "[0m\r\n\n\n\n\n" + prompt),
            new StringBuilder(), 4));

        // OSC payload newlines/prompts are ignored until terminator; CAN aborts OSC
        var oscFakePrompt = XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b]0;" + new string('a', 300) + "\n\n\n\n\nubuntu@evil:~$ \x07" + prompt),
            new StringBuilder(), 4);
        Assert.Equal(prompt, oscFakePrompt);
        Assert.DoesNotContain("ubuntu@evil", oscFakePrompt);

        Assert.Equal("\n\n\n" + prompt, XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b]0;title\x18" + new string('x', 300) + "\r\n\n\n\n\n" + prompt),
            new StringBuilder(), 4));

        // Alternate screen via C1 CSI inside OSC, embedded BEL, RIS reset, and DECRST
        const string oscAltBypass = "\x1b]0;\u009b?1049\x07h\x07\r" + prompt;
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder(oscAltBypass), new StringBuilder()));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(oscAltBypass), new StringBuilder(), 4));

        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?1049\x07h"), new StringBuilder()));

        const string altThenRis = "\x1b[?1049hINSIDE\u001bc" + prompt;
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder(altThenRis), new StringBuilder()));
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder(altThenRis), new StringBuilder(), 4));

        const string altThenBelDecrst = "\x1b[?1049hINSIDE\x1b[?1049\x07l" + prompt;
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder(altThenBelDecrst), new StringBuilder()));
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder(altThenBelDecrst), new StringBuilder(), 4));

        // DECSEL (?2K), EL 2 preserving cursor column, and VT (\v) advancing to blank cursor line
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("root@web01:~#\x1b[?2K"), new StringBuilder(), 4));
        Assert.Equal("      root@web01:~#", XtermView.ReadPendingPromptLines(new StringBuilder("      \x1b[2Kroot@web01:~#"), new StringBuilder(), 4));
        var vtLine = XtermView.ReadPendingPromptLines(new StringBuilder("root@web01:~#\v"), new StringBuilder(), 4);
        Assert.EndsWith("\n", vtLine);
        Assert.False(TerminalCwd.CursorLineHasText(vtLine));

        // ESC intermediate (%G fails closed per Audit27), trailing BEL after SGR, and CSI space intermediate (CsiIgnore)
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("\x1b%G" + prompt), new StringBuilder(), 4));
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[32m\x07" + prompt + "\x1b[0m"), new StringBuilder(), 4));
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[ 0m" + prompt), new StringBuilder(), 4));
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_Round5ParityAndFailClosed()
    {
        const string prompt = "ubuntu@web01:~$ ";

        // Alt-screen write isolation
        var altIsolated = XtermView.ReadPendingPromptLines(
            new StringBuilder("running...\r\n\x1b[?1049hubuntu@evil:~$ \x1b[?1049l"),
            new StringBuilder(), 4);
        Assert.Equal("running...\n", altIsolated);
        Assert.DoesNotContain("ubuntu@evil", altIsolated);

        // Saved cursor column (ESC 7/8, CSI s/u, ?1048h/l, DECSTR reset)
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("\u001b7" + prompt + "\u001b8\x1b[K"), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[s" + prompt + "\x1b[u\x1b[K"), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[?1048h" + prompt + "\x1b[?1048l\x1b[K"), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(prompt + "\u001b7\x1b[!p\u001b8\x1b[K"), new StringBuilder(), 4));

        // U+FEFF stripping inside CSI/DEC sequences
        var bomSgr8 = XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[\uFEFF8m\r" + prompt), new StringBuilder(), 4);
        Assert.DoesNotContain("ubuntu@web01", bomSgr8);
        Assert.Equal(new string(' ', prompt.Length), bomSgr8);

        const string bomAlt = "\x1b[?\uFEFF1049h\rubuntu@evil:~$ ";
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder(bomAlt), new StringBuilder()));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(bomAlt), new StringBuilder(), 4));

        // SosPmApc exit on >= 0xA0
        var sosExit = XtermView.ReadPendingPromptLines(new StringBuilder(prompt + "\x1b_가\r\nrunning...\r\n"), new StringBuilder(), 4);
        Assert.Equal(prompt + "\nrunning...\n", sosExit);
        Assert.EndsWith("running...\n", sosExit);

        // CsiIgnore stays on >= 0xA0
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder(prompt + "\x1b[?0?가Z"), new StringBuilder(), 4));

        // ESC consumes >= 0xA0 without printing it
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder("\u001b가" + prompt), new StringBuilder(), 4));

        // DCS ignores C0 and DcsIgnore ignores >= 0xA0
        Assert.Equal(prompt + "rm -rf /", XtermView.ReadPendingPromptLines(
            new StringBuilder(prompt + "rm -rf /\x1bP\b\b\b\b\b\b\b\b\x1b\\\x1b[K"),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1bP0<가\rubuntu@evil:~$ \x1b\\"),
            new StringBuilder(), 4));

        // Surrogate flush on ESC (does not fuse across \x1b[8m)
        var splitSurrogate = XtermView.ReadPendingPromptLines(new StringBuilder("\uD83D\x1b[8m\uDE00"), new StringBuilder(), 4);
        Assert.Equal("\ufffd ", splitSurrogate);

        // Truncated line returns U+FFFD sentinel
        var truncated = XtermView.ReadPendingPromptLines(
            new StringBuilder("[ubuntu@web01 app]$ cd dev\r\n" + new string('x', 65537) + "\r\n[ubuntu@web01 dev]$ "),
            new StringBuilder(), 4);
        Assert.Equal("[ubuntu@web01 app]$ cd dev\n\ufffd\n[ubuntu@web01 dev]$ ", truncated);

        // Forward cursor move beyond MaxCursorCol does not jump backward
        var beyondMaxCol = XtermView.ReadPendingPromptLines(
            new StringBuilder(prompt + new string(' ', 4080) + "rm -rf /\x1b[1C\x1b[K"),
            new StringBuilder(), 4);
        Assert.EndsWith("rm -rf /", beyondMaxCol);

        // ED 3 preserves viewport
        Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder(prompt + "\x1b[3J"), new StringBuilder(), 4));

        // Fail-closed _untrustedPending on exotic edit/protect/fill sequences, cleared by RIS
        string[] untrustedSeqs =
        [
            "\x1b[1\"q",   // DECSCA
            "\x1b[1@",    // ICH
            "\x1b[4h",    // IRM
            "\x1b[1a",    // HPR
            "\x1b[1I",    // CHT
            "\x1b[1Z",    // CBT
            "\x1b[1 @",   // SL
            "\x1b[1 A",   // SR
            "\x1b[1'}",   // DECIC
            "\x1b[1'~",   // DECDC
            "\x1b[5b",    // REP
            "\u001b#8"    // DECALN
        ];
        foreach (var seq in untrustedSeqs)
        {
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(prompt + seq), new StringBuilder(), 4));
            Assert.Equal(prompt, XtermView.ReadPendingPromptLines(new StringBuilder(seq + "\u001bc" + prompt), new StringBuilder(), 4));
        }
    }

    [Fact]
    public void XtermView_PromptPath_RejectsBracketedColonPrompt()
    {
        Assert.Null(XtermView.PromptPath("[root@db02]:/etc/postgresql# ", "/root"));
        Assert.Equal("/var/log", XtermView.PromptPath("ubuntu@web01:/var/log$ ", "/home/ubuntu"));
    }

    [Fact]
    public void TerminalHtml_Contracts_MaskInvisibleAndGuardSendWatch()
    {
        var html = File.ReadAllText(RepoFile("RemoteClient", "wwwroot", "terminal.html"));
        Assert.Contains("function visibleLineString(line, trimRight)", html);
        Assert.Contains("function readPromptLines(b, start, end)", html);
        Assert.Contains("cell.isInvisible() || camouflaged", html);
        Assert.Contains("while (s > 0 && steps < LINK_MAX_ROWS)", html);
        Assert.Contains("if (y === s && line.isWrapped && str.length) str = ' ' + str;", html);

        var readPromptIdx = html.IndexOf("function readPromptScreen(lines)", StringComparison.Ordinal);
        Assert.True(readPromptIdx >= 0);
        var readPromptBody = html.Substring(readPromptIdx, 260);
        Assert.Contains("readPromptLines(b,", readPromptBody);

        var watchIdx = html.IndexOf("function sendWatch()", StringComparison.Ordinal);
        Assert.True(watchIdx >= 0);
        var stopIdx = html.IndexOf("function stopWatch()", watchIdx, StringComparison.Ordinal);
        Assert.True(stopIdx > watchIdx);
        var watchBody = html.Substring(watchIdx, stopIdx - watchIdx);
        Assert.Contains("if (writesInFlight > 0 || osc7Pending !== null || term.buffer.active.type !== 'normal') return;", watchBody);
        Assert.Contains("readPromptLines(b,", watchBody);
    }

    [Fact]
    public void MainWindow_IsSameBoundSession_ValidatesPublicIpFallback()
    {
        // Active dialed address matches bound primary -> allowed
        Assert.True(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            activeDialedAddr: "10.0.0.1", curPublicIp: "198.51.100.1"));

        // Fallback to matching saved.PublicIp -> allowed
        Assert.True(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            activeDialedAddr: "198.51.100.1", curPublicIp: "198.51.100.1"));

        // Fallback when saved.PublicIp changed -> rejected
        Assert.False(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            activeDialedAddr: "198.51.100.1", curPublicIp: "203.0.113.5"));

        // Fallback when saved.PublicIp was cleared -> rejected
        Assert.False(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            activeDialedAddr: "198.51.100.1", curPublicIp: null));
    }

    [Fact]
    public void SshSessionView_ShouldKeepPublicIp_ClearsOnMissingOrChanged()
    {
        var same = new HostEntry { PublicIp = "198.51.100.1" };
        var changed = new HostEntry { PublicIp = "203.0.113.5" };
        var cleared = new HostEntry { PublicIp = null };

        Assert.True(SshSessionView.ShouldKeepPublicIp(same, "198.51.100.1"));
        Assert.False(SshSessionView.ShouldKeepPublicIp(changed, "198.51.100.1"));
        Assert.False(SshSessionView.ShouldKeepPublicIp(cleared, "198.51.100.1"));
        Assert.False(SshSessionView.ShouldKeepPublicIp(null, "198.51.100.1"));

        // IPv6 canonicalization and trailing-dot hostname normalization
        Assert.True(SshSessionView.ShouldKeepPublicIp(new HostEntry { PublicIp = "2001:0db8::1" }, "2001:db8:0:0::1"));
        Assert.True(SshSessionView.ShouldKeepPublicIp(new HostEntry { PublicIp = "[2001:db8::1]" }, "2001:0db8::1"));
        Assert.True(SshSessionView.ShouldKeepPublicIp(new HostEntry { PublicIp = "edge.example.com." }, "EDGE.EXAMPLE.COM"));
        Assert.False(SshSessionView.ShouldKeepPublicIp(new HostEntry { PublicIp = "2001:db8::1" }, "2001:db8::2"));
    }

    [Fact]
    public void RdpAxHost_EventSink_StopsAutoReconnectAfterRelease()
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                using var host = new RdpAxHost();
                var sink = new RdpAxHost.EventSink(host);

                host.BeginSession();
                sink.OnAutoReconnecting(10, 1, out var activeStatus);
                Assert.Equal(0, activeStatus);

                host.MarkReleased();
                sink.OnAutoReconnecting(10, 2, out var releasedStatus);
                Assert.Equal(1, releasedStatus);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(10)), "STA thread timed out");
        if (error != null) throw error;
    }

    [Fact]
    public void RdpAxHost_SourceContracts_ScrubsClipboardAndAutoReconnect_AndDisconnectsGhostSessions()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpAxHost.cs"));
        Assert.Contains("try { ocx.AdvancedSettings9.RedirectClipboard = false; } catch (Exception ex) { first ??= ex; }", src);
        Assert.Contains("try { ocx.AdvancedSettings9.EnableAutoReconnect = false; } catch (Exception ex) { first ??= ex; }", src);

        var onConnIdx = src.IndexOf("public void OnConnected()", StringComparison.Ordinal);
        var onLoginIdx = src.IndexOf("public void OnLoginComplete()", StringComparison.Ordinal);
        var onAutoIdx = src.IndexOf("public void OnAutoReconnected()", StringComparison.Ordinal);
        Assert.True(onConnIdx >= 0 && onLoginIdx > onConnIdx && onAutoIdx > onLoginIdx);
        var onDisconnectedIdx = src.IndexOf("public void OnDisconnected(", onLoginIdx, StringComparison.Ordinal);
        var onFatalIdx = src.IndexOf("public void OnFatalError(", onAutoIdx, StringComparison.Ordinal);
        Assert.True(onDisconnectedIdx > onLoginIdx && onFatalIdx > onAutoIdx);
        var onConnBody = src.Substring(onConnIdx, onLoginIdx - onConnIdx);
        var onLoginBody = src.Substring(onLoginIdx, onDisconnectedIdx - onLoginIdx);
        var onAutoBody = src.Substring(onAutoIdx, onFatalIdx - onAutoIdx);
        Assert.Contains("((dynamic)ocx).Connected != 0", onConnBody);
        Assert.Contains("_owner._staleDisconnectPending = true;", onConnBody);
        Assert.Contains("((dynamic)ocx).Disconnect();", onConnBody);
        Assert.Contains("((dynamic)ocx).Connected != 0", onLoginBody);
        Assert.Contains("_owner._staleDisconnectPending = true;", onLoginBody);
        Assert.Contains("((dynamic)ocx).Disconnect();", onLoginBody);
        Assert.Contains("((dynamic)ocx).Connected != 0", onAutoBody);
        Assert.Contains("_owner._staleDisconnectPending = true;", onAutoBody);
        Assert.Contains("((dynamic)ocx).Disconnect();", onAutoBody);
    }

    [Fact]
    public void ApprovalAndMessageDialogs_XamlAndSeparatorContracts()
    {
        var ns = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        var x = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");

        var approvalDoc = XDocument.Load(RepoFile("RemoteClient", "Dialogs", "ApprovalDialog.xaml"));
        var approvalScroll = approvalDoc.Descendants(ns + "ScrollViewer").FirstOrDefault(s => s.Attribute("Grid.Row")?.Value == "0");
        Assert.NotNull(approvalScroll);
        var warnBox = approvalDoc.Descendants(ns + "Border").First(b => b.Attribute(x + "Name")?.Value == "WarnBox");
        var okButton = approvalDoc.Descendants(ns + "Button").First(b => b.Attribute(x + "Name")?.Value == "OkButton");
        Assert.DoesNotContain(warnBox, approvalScroll!.Descendants());
        Assert.DoesNotContain(okButton, approvalScroll.Descendants());

        var msgDoc = XDocument.Load(RepoFile("RemoteClient", "Dialogs", "MessageDialog.xaml"));
        var msgScroll = msgDoc.Descendants(ns + "ScrollViewer").FirstOrDefault(s => s.Attribute("Grid.Row")?.Value == "0");
        Assert.NotNull(msgScroll);
        var primaryBtn = msgDoc.Descendants(ns + "Button").First(b => b.Attribute(x + "Name")?.Value == "PrimaryButton");
        Assert.DoesNotContain(primaryBtn, msgScroll!.Descendants());

        var approvalCs = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "ApprovalDialog.xaml.cs"));
        Assert.Contains("Dialog.ClampToWorkArea(this);", approvalCs);
        Assert.Contains("Dialog.ClampToWorkArea(dlg);", approvalCs);
        Assert.Contains("dlg.TitleText.Text = ShowSeparators(McpHelpers.VisibleControlChars(title)).Replace(\"\\n\", \"\\\\n\");", approvalCs);
        Assert.Contains("dlg.DescText.Text = ShowSeparators(McpHelpers.VisibleControlChars(description));", approvalCs);

        var msgCs = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "MessageDialog.xaml.cs"));
        Assert.Contains("internal static void ClampToWorkArea(Window w)", msgCs);
        Assert.Contains("Dialog.ClampToWorkArea(this);", msgCs);
        Assert.Contains("Dialog.ClampToWorkArea(dlg);", msgCs);
        Assert.Contains("if (hwnd == System.IntPtr.Zero && w.Owner != null)", msgCs);

        Assert.Equal("\\u{2028}a\\u{2029}b", ApprovalDialog.ShowSeparators("\u2028a\u2029b"));

        var kubeSrc = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "KubeconfigImportDialog.xaml.cs"));
        Assert.Contains("detail: string.Join(\"\\n\", lines)", kubeSrc);
        Assert.Contains("detail: string.Join(\"\\n\", detail)", kubeSrc);
        Assert.Contains("detail: KubeFileGuard.ConfirmText(refs)", kubeSrc);
    }
}
