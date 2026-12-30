using System;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit25 UI · Sessions · Xterm · terminal.html · RDP · AuthDialog 보안 및 회귀 검증</summary>
public class Audit25UiSessionsTests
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

    // ---------- FINDING-1: VtScanner 2D / alt-cursor / charset / cell-width / wrap ----------

    [Fact]
    public void VtScanner_Rejects2dCursorRegionAndScrollSequences()
    {
        string[] hostile =
        [
            "Password: \nubuntu@evil:~$ \x1b[1A",            // CUU
            "Password: \x1b[2;1Hubuntu@evil:~$ \x1b[1;11H",  // CUP row > 1
            "ubuntu@evil:~$ \x1b[L",                         // IL
            "ubuntu@evil:~$ \x1b[M",                         // DL
            "ubuntu@evil:~$ \x1b[1B",                        // CUD
            "ubuntu@evil:~$ \x1b[1E",                        // CNL
            "ubuntu@evil:~$ \x1b[1F",                        // CPL
            "ubuntu@evil:~$ \x1b[2d",                        // VPA
            "ubuntu@evil:~$ \x1b[2e",                        // VPR
            "ubuntu@evil:~$ \x1b[1S",                        // SU
            "ubuntu@evil:~$ \x1b[1T",                        // SD
            "ubuntu@evil:~$ \x1b[1;24r",                     // DECSTBM
            "ubuntu@evil:~$ \x1b[?6h",                       // DECOM set
            "ubuntu@evil:~$ \x1b[?6l",                       // DECOM reset
            "Password: \n\u001bMubuntu@evil:~$ ",            // RI
            "Password: \n\x1b[Hubuntu@evil:~$ ",             // CUP 1;1 without ED 2
            "Password: \n\x1b[H",                            // CUP 1;1 dangling at EOF
        ];
        foreach (var seq in hostile)
        {
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(seq), new StringBuilder(), 4));
            Assert.Equal("", XtermView.ReadPendingLines(new StringBuilder(seq), new StringBuilder(), 4));
        }

        // Valid full-clear idiom and RIS recovery remain readable
        Assert.Equal("ubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[H\x1b[2Jubuntu@host:~$ "), new StringBuilder(), 4));
        Assert.Equal("ubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("Password: \n\x1b[H\x1b[2Jubuntu@host:~$ "), new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_IsolatesAltScreenCursorPos()
    {
        // ?1049h/l saves and restores normal-screen cursor position (_pos = 10 after "Password: ")
        var res1049 = XtermView.ReadPendingPromptLines(
            new StringBuilder("Password: \x1b[?1049h\r\x1b[?1049lubuntu@host:~$ "),
            new StringBuilder(), 4);
        Assert.Equal("Password: ubuntu@host:~$ ", res1049);

        // ?47l, ?1047l, and cross-mode ?1049h..?47l fail closed because xterm.js copies _alt.(x,y) into _normal.(x,y)
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("Password: \x1b[?47h\r\x1b[?47lubuntu@evil:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("Password: \x1b[?1047h\r\x1b[?1047lubuntu@evil:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("Password: \x1b[?1049h\r\x1b[?47lubuntu@evil:~$ "),
            new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_RejectsNonAsciiCharsetsAndShiftControls()
    {
        string[] hostile =
        [
            "\x1b(0ubuntu@evil:~$ ",
            "\x1b)0ubuntu@evil:~$ ",
            "\x1b*0ubuntu@evil:~$ ",
            "\x1b+0ubuntu@evil:~$ ",
            "\x1b-0ubuntu@evil:~$ ",
            "\x1b.0ubuntu@evil:~$ ",
            "\x0Eubuntu@evil:~$ ",   // SO
            "\x1bnubuntu@evil:~$ ",  // LS2
            "\x1boubuntu@evil:~$ ",  // LS3
            "\x1bNubuntu@evil:~$ ",  // SS2
            "\x1bOubuntu@evil:~$ ",  // SS3
            "\x1b|ubuntu@evil:~$ ",  // LS3R
            "\x1b}ubuntu@evil:~$ ",  // LS2R
            "\x1b~ubuntu@evil:~$ ",  // LS1R
        ];
        foreach (var seq in hostile)
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(seq), new StringBuilder(), 4));

        // ASCII designation ESC ( B remains valid
        Assert.Equal("ubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("\x1b(Bubuntu@host:~$ "), new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_RejectsSavedCursorRestoreAcrossNewlineOrClear()
    {
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("a\u001b7\n\u001b8ubuntu@evil:~$ "), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("a\x1b[s\x1b[2J\x1b[uubuntu@evil:~$ "), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("a\x1b[?1048h\n\x1b[?1048lubuntu@evil:~$ "), new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_RejectsBackwardMotionAfterNonAsciiOrWrapColRisk()
    {
        // Combining mark + backspace/CR/CUB
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("a\u0301\bubuntu@evil:~$ "), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("한글\rubuntu@evil:~$ "), new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("한글\x1b[1D\x1b[K"), new StringBuilder(), 4));

        // Wrap-col risk with cols: 120
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder(new string('x', 121) + "\rubuntu@evil:~$ \x1b[K"),
            new StringBuilder(), 4, cols: 120));

        // Valid wide/Hangul prompt WITHOUT backward motion or mid-line erase still works
        Assert.Equal("user@host:~/문서$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("user@host:~/문서$ "), new StringBuilder(), 4, cols: 120));
    }

    // ---------- FINDING-4: ReadPendingLines routed through VtScanner ----------

    [Fact]
    public void ReadPendingLines_MasksSgr8HandlesCrAndLongOscDcsWithoutLeak()
    {
        var sgr8 = XtermView.ReadPendingLines(
            new StringBuilder("visible \x1b[8msecret\x1b[0m end"), new StringBuilder(), 4);
        Assert.DoesNotContain("secret", sgr8);
        Assert.Contains("visible", sgr8);
        Assert.Contains("end", sgr8);

        var cr = XtermView.ReadPendingLines(
            new StringBuilder("fake-output\rreal-line"), new StringBuilder(), 4);
        Assert.Equal("real-lineut", cr);
        var crErase = XtermView.ReadPendingLines(
            new StringBuilder("fake-output\rreal-line\x1b[K"), new StringBuilder(), 4);
        Assert.Equal("real-line", crErase);

        // >256-char OSC payload must NOT leak tail
        var longOsc = "\x1b]0;" + new string('a', 400) + "INJECTED\x07safe-line";
        var oscRes = XtermView.ReadPendingLines(new StringBuilder(longOsc), new StringBuilder(), 4);
        Assert.Equal("safe-line", oscRes);
        Assert.DoesNotContain("INJECTED", oscRes);

        // >256-char DCS payload must NOT leak tail
        var longDcs = "\x1bP" + new string('b', 400) + "DCS_LEAK\x1b\\clean";
        var dcsRes = XtermView.ReadPendingLines(new StringBuilder(longDcs), new StringBuilder(), 4);
        Assert.Equal("clean", dcsRes);
        Assert.DoesNotContain("DCS_LEAK", dcsRes);
    }

    // ---------- FINDING-2 & FINDING-1 & REM-SFTP-05: SshSessionView / XtermView contracts ----------

    [Fact]
    public void XtermView_And_SshSessionView_PreserveCaptureWindowOnAutoReplies()
    {
        var xtermSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "XtermView.cs"));
        Assert.Contains("internal bool LastInputWasUser", xtermSrc);
        Assert.Contains("uProp.ValueKind != JsonValueKind.False", xtermSrc);

        var sshSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("public long ConnectionGeneration => _gen;", sshSrc);
        Assert.Contains("var isUserInput = _term.LastInputWasUser;", sshSrc);
        Assert.Contains("if (isUserInput) _loginPromptCaptureOpen = false;", sshSrc);
        Assert.Contains("if (isUserInput && d.Contains('\\r')) OnCommandEntered();", sshSrc);

        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        var isAtIdx = infoSrc.IndexOf("public async Task<bool> IsAtPromptAsync()", StringComparison.Ordinal);
        Assert.True(isAtIdx >= 0);
        var isAtBody = infoSrc.Substring(isAtIdx, 360);
        Assert.Contains("if (!_term.IsReady || _term.HasUnrenderedOutput) return false;", isAtBody);

        var sftpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Sftp.cs"));
        Assert.Contains("if (_closed || _status != SessionStatus.Connected || _osc7ForeignHost || _sftp == null || _authUser == null) return false;", sftpSrc);
        Assert.Contains("var gen = _gen;", sftpSrc);
        Assert.Contains("if (_closed || gen != _gen || _status != SessionStatus.Connected) return;", sftpSrc);
    }

    // ---------- FINDING-2, FINDING-3, FINDING-4: terminal.html contracts ----------

    [Fact]
    public void TerminalHtml_TracksUserInputUsesLiveThemeColorsAndMasksReadLines()
    {
        var html = File.ReadAllText(RepoFile("RemoteClient", "wwwroot", "terminal.html"));

        // onUserInput gate
        Assert.Contains("term._core.coreService.onUserInput", html);
        Assert.Contains("post({ t: 'in', d, u })", html);

        // Dynamic OSC 4/10/11 via _themeService.colors
        Assert.Contains("_themeService.colors", html);
        Assert.Contains("c.rgba >>> 24", html);
        Assert.Contains("cs.ansi[idx]", html);

        // Fast path for default fg/bg contrast
        Assert.Contains("if (isDefFg && isDefBg && !inv && !dim)", html);

        // readLines uses visibleLineString and unwinds isWrapped
        var rlIdx = html.IndexOf("function readLines(b, start, end)", StringComparison.Ordinal);
        Assert.True(rlIdx >= 0);
        var rlBody = html.Substring(rlIdx, 600);
        Assert.Contains("while (s > 0 && steps < LINK_MAX_ROWS)", rlBody);
        Assert.Contains("visibleLineString(line,", rlBody);
        Assert.DoesNotContain("translateToString", rlBody);
    }

    // ---------- FINDING-5: RdpSessionView & IsSameSessionTarget ----------

    [Fact]
    public void MainWindow_IsSameSessionTarget_RejectsRdpDisableNlaChange()
    {
        Assert.True(MainWindow.IsSameSessionTarget(
            true, Protocol.Rdp, 3389, "10.0.0.1", "10.0.0.1",
            Protocol.Rdp, 3389, "10.0.0.1", "10.0.0.1",
            boundRdpDisableNla: false, curRdpDisableNla: false));
        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Rdp, 3389, "10.0.0.1", "10.0.0.1",
            Protocol.Rdp, 3389, "10.0.0.1", "10.0.0.1",
            boundRdpDisableNla: false, curRdpDisableNla: true));

        Assert.False(MainWindow.IsSameBoundSession(
            true, Protocol.Rdp, 3389, "10.0.0.1", "10.0.0.1",
            Protocol.Rdp, 3389, "10.0.0.1", "10.0.0.1",
            boundRdpDisableNla: true, curRdpDisableNla: false));

        var rdpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpSessionView.cs"));
        Assert.Contains("reconnect.Click += (_, _) => Reconnect();", rdpSrc);
        Assert.Contains("_rdp.SessionActive || _status == SessionStatus.Connected", rdpSrc);
        Assert.Contains("_host.RdpDisableNla = fresh.RdpDisableNla;", rdpSrc);
    }

    // ---------- FINDING-6: AuthPromptDialog / CredentialDialog / SshAuth.SanitizePromptText ----------

    [Fact]
    public void SshAuth_SanitizePromptText_HandlesLineSeparatorsBidiAndZeroWidth()
    {
        // U+2028 / U+2029 become space when allowNewline=false, newline when true
        Assert.Equal("hello world", SshAuth.SanitizePromptText("hello\u2028world", 100, allowNewline: false));
        Assert.Equal("hello world", SshAuth.SanitizePromptText("hello\u2029world", 100, allowNewline: false));
        Assert.Equal("hello\nworld", SshAuth.SanitizePromptText("hello\u2028world", 100, allowNewline: true));
        Assert.Equal("hello\nworld", SshAuth.SanitizePromptText("hello\u2029world", 100, allowNewline: true));

        // Bidi override U+202E and zero-width U+200B / U+FEFF stripped
        Assert.Equal("OTP code:", SshAuth.SanitizePromptText("OTP\u202E\u200B\uFEFF code:", 100, allowNewline: false));
        Assert.Equal("OTP code:", SshAuth.SanitizePromptText("OTP\u202E\u200B\uFEFF code:", 100, allowNewline: true));
    }

    [Fact]
    public void AuthAndCredentialDialogs_ClampToWorkAreaAndEscapeTargets()
    {
        var xaml = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "AuthPromptDialog.xaml"));
        Assert.Contains("<RowDefinition Height=\"*\"/>", xaml);
        Assert.Contains("<ScrollViewer Grid.Row=\"0\"", xaml);

        var authCs = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "AuthPromptDialog.xaml.cs"));
        Assert.Contains("Dialog.ClampToWorkArea(this)", authCs);
        Assert.Contains("Dialog.ClampToWorkArea(dlg)", authCs);
        Assert.Contains("ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(req.Title))", authCs);
        Assert.Contains("ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(target))", authCs);

        var credCs = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "CredentialDialog.xaml.cs"));
        Assert.Contains("Dialog.ClampToWorkArea(this)", credCs);
        Assert.Contains("Dialog.ClampToWorkArea(dlg)", credCs);
        Assert.Contains("ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(target))", credCs);
    }

    // ---------- Phase 3 B.2 / B.3 / B.4 regressions ----------

    [Fact]
    public void VtScanner_Phase3_B2_AltNelDecrst1049BareLfG3TabAndC1()
    {
        // (1) ?47l copies _alt.(x,y) to _normal.(x,y) in xterm.js -> fail-closed "";
        //     C1 NEL (0x85) inside ?1049h/l alt-screen must NOT reset normal-screen _pos
        var altNel47 = XtermView.ReadPendingPromptLines(
            new StringBuilder("Password: \x1b[?47h\u0085\x1b[?47lubuntu@evil:~$ "),
            new StringBuilder(), 4);
        Assert.Equal("", altNel47);
        var altNel1049 = XtermView.ReadPendingPromptLines(
            new StringBuilder("Password: \x1b[?1049h\u0085\x1b[?1049lubuntu@evil:~$ "),
            new StringBuilder(), 4);
        Assert.Equal("Password: ubuntu@evil:~$ ", altNel1049);

        // (2) DECRST 1049 vertical restore mismatch after ESC 7 + newline
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("a\u001b7\n\x1b[?1049lubuntu@evil:~$ "),
            new StringBuilder(), 4));

        // (3) Bare-LF with column offset sets _lineWrappedRisk -> following CR fails closed
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("                    \nSecret token: \ralice@prod:~$ "),
            new StringBuilder(), 4));
        // CRLF resets column before NewLine -> does NOT set _lineWrappedRisk
        Assert.Equal("                    \nalice@prod:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder("                    \r\nSecret token: \ralice@prod:~$ "),
            new StringBuilder(), 4));

        // (4) Charset G3 (ESC / A) and C1 RI/SS2/SS3 (0x8D/0x8E/0x8F)
        // (5) Tab-stop mutations (CSI 3g, ESC H, C1 HTS 0x88)
        string[] hostile =
        [
            "\x1b/Aubuntu@evil:~$ ",
            "\u008Dubuntu@evil:~$ ",
            "\u008Eubuntu@evil:~$ ",
            "\u008Fubuntu@evil:~$ ",
            "\x1b[3gubuntu@evil:~$ ",
            "\x1bHubuntu@evil:~$ ",
            "\u0088ubuntu@evil:~$ ",
        ];
        foreach (var seq in hostile)
        {
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(seq), new StringBuilder(), 4));
            Assert.Equal("", XtermView.ReadPendingLines(new StringBuilder(seq), new StringBuilder(), 4));
        }

        // Balanced ?1049h/l remains readable
        Assert.Equal("ubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[?1049hhidden\x1b[?1049lubuntu@host:~$ "), new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_DeferredCrOverwriteRisk_And_BareLfEl2()
    {
        // (1) Non-ASCII line ending with CRLF followed by normal prompt remains readable
        const string nonAsciiCrlf = "Connecting to web (이 호스트에 저장된 계정)\r\nubuntu@host:~$ ";
        Assert.Equal("Connecting to web (이 호스트에 저장된 계정)\nubuntu@host:~$",
            XtermView.ReadPendingLines(new StringBuilder(nonAsciiCrlf), new StringBuilder(), 4));
        Assert.Equal("Connecting to web (이 호스트에 저장된 계정)\nubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder(nonAsciiCrlf), new StringBuilder(), 4));

        // (2) Non-ASCII line with CR overwrite fails closed
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("가나다\rubuntu@evil:~$ "), new StringBuilder(), 4));

        // (3) >= cols line with CR overwrite fails closed
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder(new string('x', 121) + "\rubuntu@evil:~$ "), new StringBuilder(), 4, cols: 120));

        // (4) >= cols line ending with CRLF remains readable
        Assert.Equal(new string('x', 121) + "\nubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder(new string('x', 121) + "\r\nubuntu@host:~$ "), new StringBuilder(), 4, cols: 120));

        // (5) Double bare-LF with CR overwrite fails closed
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("                    \n\nSecret token: \ralice@prod:~$ "), new StringBuilder(), 4));

        // (6) Double bare-LF with no backward motion remains readable
        Assert.Equal("                    \n\nubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder("                    \n\nubuntu@host:~$ "), new StringBuilder(), 4));

        // (7) EL 2 after soft-wrap fails closed
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder(new string('x', 121) + "\r\x1b[2Kubuntu@evil:~$ "), new StringBuilder(), 4, cols: 120));

        // (8) EL 2 on a clean normal line remains readable
        Assert.Equal("ok", XtermView.ReadPendingPromptLines(
            new StringBuilder("junk\x1b[2K\rok"), new StringBuilder(), 4));
        Assert.Equal("ubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[2Kubuntu@host:~$ "), new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_FinalSignoff_RestoreDecstrMidLineEd2CupNoWrap()
    {
        // P1-1: RestoreCursor & DECSTR
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\u001b7" + new string('x', 121) + "\u001b8ubuntu@evil:~$ \x1b[K"),
            new StringBuilder(), 4, cols: 120));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("                    \n\u001b7\r\u001b8\nSecret: \rubuntu@evil:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("Banner\r\nPassword: \x1b[!p\u001b8ubuntu@evil:~$ "),
            new StringBuilder(), 4));

        // P1-2: WriteRune mid-line non-ASCII overwrite
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("                        Password:\r(a" + new string('\u0301', 15) + ") ubuntu@host:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("(             ) a@b:~$ \r(비밀번호를입력하세욥: "),
            new StringBuilder(), 4));

        // P1-3: ClearAllLines(resetPos: false) preserves desync risk
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("가나다라마바사아자\x1b[2JPassword:\rubuntu@host:~$    "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("                  \n\x1b[2JPassword:\rubuntu@host:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("ubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder("가나다\x1b[H\x1b[2Jubuntu@host:~$ "),
            new StringBuilder(), 4));

        // P1-4: CSI G, CSI H/f, DECAWM CSI ? 7 l/h
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("                         \n(Enter password:\x1b[17G) a@b:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("(" + new string('x', 119) + "Enter root password:\x1b[1;141H) ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 120));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l(Enter root password: " + new string(' ', 58) + ") ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 80));
        Assert.Equal("ok", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l\x1b[?7hok"),
            new StringBuilder(), 4));
    }

    [Fact]
    public void VtScanner_P1A_To_P1D_ExploitRepros()
    {
        // P1-A: DECAWM ?7l inside alt-screen persists globally across ?1049l
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?1049h\x1b[?7l\x1b[?1049l(Enter root password: " + new string(' ', 58) + ") ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 80));

        // P1-B1: WriteRune worst-case 2-cell bound under DECAWM ?7l
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l" + new string('\u3000', 30) + "Enter root password: ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 80));

        // P1-B2: EL 2 preserves non-ASCII column desync risk
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("가나다라마바사아자\x1b[2KPassword:\rubuntu@host:~$    "),
            new StringBuilder(), 4));

        // P1-C: ED 2 after soft-wrap + CR preserves desync risk; CUP 1;1 + ED 2 remains valid
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder(new string('x', 121) + "\r\x1b[2JEnter root password:\x1b[Hubuntu@evil:~$      "),
            new StringBuilder(), 4, cols: 120));
        Assert.Equal("ubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder(new string('x', 121) + "\r\x1b[H\x1b[2Jubuntu@host:~$ "),
            new StringBuilder(), 4, cols: 120));

        // P1-D: Horizontal jumps past _wrapCols (CSI G, CSI H, CSI C) mark _lineWrappedRisk
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[105G\x1b[79Dubuntu@evil:~$ \rEnter root password: "),
            new StringBuilder(), 4, cols: 80));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[1;105H\x1b[79Dubuntu@evil:~$ \rEnter root password: "),
            new StringBuilder(), 4, cols: 80));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[104C\x1b[79Dubuntu@evil:~$ \rEnter root password: "),
            new StringBuilder(), 4, cols: 80));
    }

    [Fact]
    public void VtScanner_GlobalAltModesAndNoWrapEffLen()
    {
        // P1-1: WriteRune _noWrap check uses effLen and _lineWrappedRisk
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l" + new string(' ', 58) + "\n(Enter root password:) ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 80));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l" + new string('가', 29) + "\x1b[2K(Enter root password:) ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 80));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l\x1b[80G한\r\n"),
            new StringBuilder(), 4, cols: 80));

        // P1-2: Global xterm.js modes mutated inside alt-screen
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?1049h\x1b[4h\x1b[?1049l  Enter PASS:\rubuntu@evil:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?47h\x1b(0\x1b[?47lubuntu@evil:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?1049h\x1b(0\x1b[?1049l\x0fubuntu@evil:~$ "),
            new StringBuilder(), 4));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?47h\x1b[1\"q\x1b[?47l                    (Enter root password:)\x1b[?2K\rubuntu@evil:~$ "),
            new StringBuilder(), 4));
        // ESC -/./'/', ESC ~/}/|, SO/SI inside CSI, multi-intermediate ESC ( <space> B
        string[] charsetBypasses =
        [
            "\x1b[?47h\x1b-0\x0e\x1b[?47lubuntu@evil:~$ ",
            "\x1b[?47h\x1b.0\x1bn\x1b[?47lubuntu@evil:~$ ",
            "\x1b[?47h\x1b+0\x1bo\x1b.B\x1b[?47lubuntu@evil:~$ ",
            "\x1b[?47h\x1b+0\x1bo\x1b/B\x1b[?47lubuntu@evil:~$ ",
            "\x1b[?47h\x1b)0\x1b~\x1b[?47lubuntu@evil:~$ ",
            "\x1b[?47h\x1b)0\x1b[\x0e?47lubuntu@evil:~$ ",
            "\x1b[?1049h\x1b(0\x0e\x1b[?1049l\x1b[\x0fmubuntu@evil:~$ ",
            "\x1b[?47h\x1b(0\x1b( B\x1b[?47lubuntu@evil:~$ ",
        ];
        foreach (var seq in charsetBypasses)
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(seq), new StringBuilder(), 4));

        // Clean alt-screen TUI restoring ASCII charset still works
        Assert.Equal("ubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?1049h\x1b(0box\x1b(B\x1b[?1049lubuntu@host:~$ "),
            new StringBuilder(), 4));

        // P2-1: cols clamped to MaxCursorCol without throwing or bypassing clamping
        Assert.Equal("ubuntu@host:~$ ", XtermView.ReadPendingPromptLines(
            new StringBuilder("ubuntu@host:~$ "),
            new StringBuilder(), 4, cols: 10000));
        Assert.Equal("", XtermView.ReadPendingPromptLines(
            new StringBuilder("\x1b[?7l" + new string('x', 4096) + "ubuntu@evil:~$ "),
            new StringBuilder(), 4, cols: 10000));
    }

    [Fact]
    public void SshSessionView_Phase3_B3_And_B4_Contracts()
    {
        var sshSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("private volatile SshClient? _client;", sshSrc);
        Assert.Contains("private volatile SessionStatus _status = SessionStatus.Connecting;", sshSrc);
        Assert.Contains("private volatile string? _authUser;", sshSrc);
        Assert.Contains("_client is { IsConnected: true } c && _authUser is { } u ? (c, u) : null;", sshSrc);

        var sftpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Sftp.cs"));
        Assert.Contains("System.Threading.Volatile.Write(ref _sftp, panel);", sftpSrc);

        var openIdx = sftpSrc.IndexOf("private async System.Threading.Tasks.Task OpenSftpAsync(SftpPanel panel)", StringComparison.Ordinal);
        Assert.True(openIdx >= 0);
        var openBody = sftpSrc.Substring(openIdx, 1200);
        Assert.Contains("_term.FlushIfUnthrottled();", openBody);
        Assert.Contains("if (!_term.IsReady || _term.HasUnrenderedOutput) return;", openBody);
        Assert.Contains("if (_closed || gen != _gen || _status != SessionStatus.Connected || !_term.IsReady || _term.HasUnrenderedOutput) return;", openBody);

        var cwdIdx = sftpSrc.IndexOf("private async System.Threading.Tasks.Task<string?> TerminalCwdAsync()", StringComparison.Ordinal);
        Assert.True(cwdIdx >= 0);
        var cwdBody = sftpSrc.Substring(cwdIdx, 800);
        Assert.Contains("_term.FlushIfUnthrottled();", cwdBody);
        Assert.Contains("if (!_term.IsReady || _term.HasUnrenderedOutput) return _promptCwd;", cwdBody);
    }
}
