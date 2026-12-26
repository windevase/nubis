using System;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프1 sessions: 터미널 모드 초기화 · 숨은 글자 · 다른 서버 따라가기 방지 · 사용자 전환 판정 · RDP 포커스 · 인증 창 입력 잠금</summary>
public class Loop1SessionsTests
{
    private static string Html()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RemoteClient", "wwwroot", "terminal.html"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "RemoteClient", "wwwroot", "terminal.html"));
    }

    // ---------- sessions-01: 터미널 모드 초기화 ----------

    [Theory]
    [InlineData("\x1b[?1049l")]   // 대체 화면
    [InlineData("\x1b[?1000l")]
    [InlineData("\x1b[?1002l")]
    [InlineData("\x1b[?1003l")]   // 마우스 추적
    [InlineData("\x1b[?1006l")]
    [InlineData("\x1b[?2004l")]   // 브래킷 붙여넣기
    [InlineData("\x1b[?1l")]
    [InlineData("\x1b[?25h")]
    [InlineData("\x1b[!p")]
    public void 모드_초기화는_앞_프로그램이_켠_모드를_모두_끈다(string seq) => Assert.Contains(seq, XtermView.ModeReset);

    [Fact]
    public void 모드_초기화는_커서를_저장한_뒤_대체_화면을_나가고_커서를_옮기는_시퀀스를_쓰지_않는다()
    {
        // 일반 화면에서 ?1049l 만 보내면 옛 저장 위치로 커서가 간다 → ESC 7 이 바로 앞에 있어야 한다. CSI r · ?6l 은 커서를 맨 위로 옮긴다
        Assert.Contains("\x1b" + "7\x1b[?1049l", XtermView.ModeReset);
        Assert.DoesNotContain("\x1b[r", XtermView.ModeReset);
        Assert.DoesNotContain("\x1b[?6l", XtermView.ModeReset);
        Assert.StartsWith("\x18", XtermView.ModeReset);   // 잘린 시퀀스부터 끝낸다
    }

    [Fact]
    public void 화면_준비_전에도_초기화_뒤에는_프롬프트를_읽고_시퀀스_찌꺼기가_없다()
    {
        var sb = new StringBuilder("\x1b[?1049h\x1b[?1003hvim").Append(XtermView.ModeReset).Append("\r\nubuntu@web:~$ ");
        Assert.False(XtermView.IsPendingAlternateScreen(sb, new StringBuilder()));
        Assert.EndsWith("vim\nubuntu@web:~$ ", XtermView.ReadPendingPromptLines(sb, new StringBuilder(), 8));
        Assert.Equal("vim\nubuntu@web:~$", XtermView.ReadPendingLines(sb, new StringBuilder(), 8));
    }

    // ---------- sessions-11 ----------

    [Theory]
    [InlineData("\x1b[?1049;1006h", true)]
    [InlineData("\x1b[?1049h\x1b[?25l\x1b[?1l\x1b[31mx", true)]
    [InlineData("\x1b[?1049h\x1b[?2004;1049l", false)]
    [InlineData("\x1b[?11049h", false)]
    [InlineData("\x1b[1049h", false)]
    [InlineData("?1049h", false)]
    [InlineData("\x1b[?1049", false)]
    public void 대체_화면_전환을_번호로_정확히_읽는다(string raw, bool expected)
    {
        Assert.Equal(expected, XtermView.IsPendingAlternateScreen(new StringBuilder(raw), new StringBuilder()));
        for (var i = 0; i <= raw.Length; i++)   // 두 버퍼·조각 경계 어디에서 갈려도 같다
            Assert.Equal(expected, XtermView.IsPendingAlternateScreen(new StringBuilder(raw[..i]), new StringBuilder(raw[i..])));
    }

    [Fact]
    public void 대기_버퍼가_커도_대체_화면_판정이_느려지지_않는다()
    {
        var sb = new StringBuilder("\x1b[?1049h");
        for (var i = 0; i < 240_000; i++) sb.Append("\x1b[32mline of output that is fifty characters!\x1b[0m\r\n");   // 약 1200만 자, 여러 조각 — 예전 구현은 이 크기에서 수십 초
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(XtermView.IsPendingAlternateScreen(sb, new StringBuilder("tail")));
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"{sw.ElapsedMilliseconds}ms");   // 예전: 200만 자에서 약 660ms (조각 수의 제곱 — 6배 크기면 수십 배)
    }

    // ---------- sessions-04: 숨은 글자 ----------

    [Theory]
    [InlineData("a \x1b[8mrm -rf\x1b[0m b", "a [숨은 글자 5자] b")]
    [InlineData("a \x1b[1;8mHID\x1b[28m b", "a [숨은 글자 3자] b")]
    [InlineData("\x1b[38;5;8mgray\x1b[0m", "gray")]                 // 색 번호 8 은 숨김이 아니다
    [InlineData("\x1b[38;2;8;8;8mrgb\x1b[0m", "rgb")]
    [InlineData("\x1b[8m\x1b[31mX\x1b[0m\r\nok", "[숨은 글자 1자]\nok")]
    [InlineData("\x1b[8mA\r\nB\x1b[m c", "[숨은 글자 1자]\n[숨은 글자 1자] c")]
    public void 화면_준비_전_출력의_숨은_글자는_표시만_남긴다(string raw, string expected) =>
        Assert.Equal(expected, XtermView.ReadPendingLines(new StringBuilder(raw), new StringBuilder(), 10));

    [Fact]
    public void 프롬프트_읽기에서는_숨은_글자가_공백이다() =>
        Assert.Equal("   ubuntu@web:~$ ", XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[8mabc\x1b[0mubuntu@web:~$ "), new StringBuilder(), 4));

    [Fact]
    public void 터미널_페이지는_읽기_복사_링크에_같은_숨은_글자_판정을_쓴다()
    {
        var html = Html();
        // term.getSelection() 원문은 selectionText 안에서만 쓴다 (복사·찾기·get_selection 은 selectionText)
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, @"term\.getSelection\(\)"));
        Assert.Contains("const ch = hiddenCell(cell) ? ' '", html);
        Assert.Contains("visibleText(line, !(next && next.isWrapped), 0, line.length, mark)", html);
    }

    [Fact]
    public void 터미널_페이지의_읽기_휠_찾기_수정이_남아_있다()
    {
        var html = Html().Replace("\r\n", "\n");
        Assert.Contains("if (b.type === 'alternate') {", html);                          // sessions-03
        Assert.Contains("}, { passive: false, capture: true });", html);                 // sessions-06
        Assert.Contains("term.registerMarker(h.y - (b.baseY + b.cursorY))", html);       // sessions-07
        Assert.Contains("more = !!(next && next.isWrapped);", html);                     // sessions-08
        Assert.Contains("post({ t: 'in', d, line:", html);                               // sessions-13
    }

    // ---------- sessions-05: 다른 서버 ----------

    [Theory]
    [InlineData("web01", "web01", true)]
    [InlineData("WEB01", "web01", true)]
    [InlineData("web01", "web01.corp.local", true)]
    [InlineData("web01.a.com", "web01.b.com", false)]
    [InlineData("10.0.0.1", "10.0.0.2", false)]
    [InlineData("web01", "db01", false)]
    public void 짧은_이름과_FQDN_은_같은_서버로_본다(string a, string b, bool expected) => Assert.Equal(expected, TerminalCwd.SameHost(a, b));

    [Theory]
    [InlineData("me@a:~$ ssh b\nme@b:/etc/nginx$ ", "a", "b")]
    [InlineData("me@a:~$ docker exec -it x bash\nroot@3f2a:/# ", "a", "3f2a")]
    [InlineData("me@a:~$ cd /etc\nme@a:/etc$ ", "a", null)]
    [InlineData("me@a:~$ sudo su -\n[root@a ~]# ", "a.corp", null)]
    [InlineData("me@b:/etc$ ", null, null)]          // 로그인한 서버 이름을 모르면 판단하지 않는다
    [InlineData("me@b:/etc$\n", "a", null)]          // 출력 줄의 프롬프트 모양 글자
    public void 다른_서버의_프롬프트를_알아본다(string screen, string? login, string? expected) =>
        Assert.Equal(expected, TerminalCwd.OtherHost(screen, login));

    [Theory]
    [InlineData("web01", "web01", false, true)]
    [InlineData("ip-10-0-0-1", "prod", false, true)]     // 사용자 정의 프롬프트 이름 — 명령을 치기 전이면 로그인 셸이 보낸 것
    [InlineData("db01", "web01", true, false)]           // ssh 로 들어간 뒤 처음 온 OSC 7
    [InlineData("web01.corp", "web01", true, true)]
    [InlineData("db01", null, true, true)]               // 모르면 예전처럼
    public void 처음_온_OSC7_호스트를_로그인_서버로_기억할지(string host, string? login, bool entered, bool expected) =>
        Assert.Equal(expected, SshSessionView.IsLoginOsc7Host(host, login, entered));

    [Theory]
    [InlineData("ubuntu@a:~$ ssh b", "ubuntu", "a")]
    [InlineData("(venv) me@a:/data/My Files$ ls", "me", "a")]
    [InlineData("[root@db ~]# ", "root", "db")]
    [InlineData("tail: file truncated", null, null)]
    [InlineData("scp x me@b:/tmp", null, null)]
    public void 명령을_친_줄의_프롬프트를_읽는다(string line, string? user, string? host)
    {
        var p = TerminalCwd.LeadingPrompt(line);
        Assert.Equal(user, p?.User);
        Assert.Equal(host, p?.Host);
    }

    [Theory]
    [InlineData("ubuntu@a:~$ ssh b\nubuntu@b:~$ ", "a")]      // 계정 이름이 같아도 명령을 친 줄의 서버
    [InlineData("[ubuntu@a ~]$ ssh b\n[ubuntu@b ~]$ ", "a")]
    [InlineData("root@a:~# ls\nubuntu@b:~$ ", null)]
    [InlineData("ls\nubuntu@a:~$ ", "a")]
    public void 로그인_서버_이름은_명령을_친_줄에서_먼저_읽는다(string screen, string? expected) =>
        Assert.Equal(expected, SshSessionView.LoginHostFromScreen(screen, "ubuntu"));

    // ---------- sessions-09: 공백이 든 폴더 ----------

    [Theory]
    [InlineData("u@h:/data/My Files$ ", "/data/My Files")]
    [InlineData("(venv) root@h:/srv/a b c# ", "/srv/a b c")]
    [InlineData("u@h:~/My Docs$", "/home/u/My Docs")]
    [InlineData("u@h:~$ echo $", null)]                 // 명령을 입력 중
    [InlineData("u@h:/etc# grep x y #", null)]
    [InlineData("u@h:/data/My Files$ rm -rf $", null)]
    [InlineData("u@h:/a  12:00  $", null)]              // 표 같은 출력
    [InlineData("root@h:/x password: ", null)]
    public void 공백이_든_폴더의_프롬프트를_읽는다(string screen, string? expected)
    {
        Assert.Equal(expected, TerminalCwd.Resolve(screen, "/home/u", "/data"));
        Assert.Equal(expected != null, TerminalCwd.IsRemoteShellPrompt(screen));
    }

    [Theory]
    [InlineData("[u@h app]$ cd -\n/tmp\n[u@h tmp]$ ", null)]     // 프롬프트는 보이는데 폴더를 모름 → 옛 값을 지금 폴더라고 하지 않는다
    [InlineData("[u@h app]$ make\nbuilding...", "/home/u/app")]   // 명령 실행 중 → 전에 알던 값
    [InlineData("u@h:/etc$ ", "/etc")]
    public void 알_수_없는_폴더를_옛_값으로_보고하지_않는다(string screen, string? expected) =>
        Assert.Equal(expected, SshSessionView.CwdFromPrompt(screen, "/home/u", "/home/u/app", "/home/u/app"));

    // ---------- sessions-13: 사용자 전환 ----------

    [Theory]
    [InlineData("sudo su -", true)]
    [InlineData("sudo -i", true)]
    [InlineData("sudo -iu deploy", true)]
    [InlineData("sudo -u deploy -s", true)]
    [InlineData("sudo -E bash", true)]
    [InlineData("sudo /bin/bash -l", true)]
    [InlineData("cd /srv && sudo su - deploy", true)]
    [InlineData("su", true)]
    [InlineData("su - deploy", true)]
    [InlineData("exec sudo -s", true)]
    [InlineData("doas -s", true)]
    [InlineData("exit", true)]
    [InlineData("logout", true)]
    [InlineData("sudo tail -f /var/log/nginx/access.log", false)]
    [InlineData("tail -f app.log", false)]
    [InlineData("sudo -u www-data tail -f x", false)]
    [InlineData("sudo -p sis ls", false)]
    [InlineData("sudo -i tail -f x", false)]
    [InlineData("sudo bash deploy.sh", false)]
    [InlineData("sudo bash -c 'tail -f x'", false)]
    [InlineData("su - deploy -c 'tail -f x'", false)]
    [InlineData("grep sudo su.txt", false)]
    [InlineData("", false)]
    [InlineData("sudo", false)]
    public void 사용자를_바꾸는_명령만_알아본다(string line, bool expected) =>
        Assert.Equal(expected, UserSwitchWatch.IsSwitchCommand(line));

    private static UserSwitchWatch Typed(params string[] keys)
    {
        var w = new UserSwitchWatch();
        foreach (var k in keys) w.Input(k);
        return w;
    }

    [Fact]
    public void 전환_명령을_친_뒤에만_따라간다()
    {
        Assert.False(Typed("tail -f app.log", "\r").Armed);
        Assert.False(Typed("tail -f app.log", "\r", "\r", "\r").Ever);
        Assert.True(Typed("s", "u", "d", "o", " ", "s", "u", "\r").Armed);
        Assert.True(Typed("sudo su -", "\r", "wrong", "\r", "right", "\r").Armed);          // sudo 비밀번호 입력도 Enter 다
        Assert.False(Typed("sudo su -", "\r", "pw", "\r", "ls", "\r", "tail -f x", "\r").Armed);
        Assert.True(Typed("sudo su x", "\x7f", "-", "\r").Armed);
        Assert.False(Typed("sudo su -", "\x15", "ls", "\r").Armed);                          // Ctrl+U 로 지움
        Assert.True(Typed("\x04").Armed);                                                     // Ctrl+D
        Assert.False(Typed("ls", "\x04").Armed);

        var done = Typed("sudo su -", "\r");
        done.Done();
        Assert.False(done.Armed);
        Assert.True(done.Ever);
        done.Reset();
        Assert.False(done.Ever);
    }

    [Fact]
    public void 방향키로_불러온_명령은_화면의_커서_줄로_판단한다()
    {
        var w = new UserSwitchWatch();
        w.Input("\x1b[A");
        w.Input("\r", "ubuntu@web:~$ sudo su -");
        Assert.True(w.Armed);

        w = new UserSwitchWatch();
        w.Input("\x1b[A");
        w.Input("\r", "ubuntu@web:~$ tail -f app.log");
        Assert.False(w.Armed);

        // 그냥 Enter 만 친 경우(tail -f 중)에는 서버가 그린 커서 줄을 믿지 않는다
        w = new UserSwitchWatch();
        w.Input("\r", "root@web:~# sudo su -");
        Assert.False(w.Armed);
    }

    // ---------- sessions-12 ----------

    [Fact]
    public void 포워딩_연결_수와_오류_문구가_바뀌어도_행을_다시_만들지_않는다()
    {
        var f = new ActiveForward(1, new PortForwardRule { LocalPort = 15432, TargetHost = "db", TargetPort = 5432, Name = "pg" }, temporary: false) { State = ForwardState.Open };
        var shape = PortForwardWindow.RowShape(f);
        f.Connections = 7;
        f.Error = "refused";
        Assert.Equal(shape, PortForwardWindow.RowShape(f));
        f.State = ForwardState.Failed;
        Assert.NotEqual(shape, PortForwardWindow.RowShape(f));   // 열림 전용 버튼(복사·브라우저)이 바뀐다
        f.State = ForwardState.Open;
        f.Enabled = false;
        Assert.NotEqual(shape, PortForwardWindow.RowShape(f));
    }

    // ---------- sessions-02: RDP 포커스 ----------

    [Theory]
    [InlineData(1, true, false, true)]     // 메인 창 자체 = 연결 중 갈 곳 잃은 포커스 (카드 더블클릭 · "다시 연결")
    [InlineData(1, true, true, false)]     // 검색창·버튼 등 WPF 요소에 포커스
    [InlineData(0, false, false, true)]    // 포커스 없음
    [InlineData(0, false, true, false)]
    [InlineData(2, true, false, false)]    // 보이는 다른 HWND (Claude 패널 WebView2)
    [InlineData(2, false, false, true)]    // 접힌 원격 화면·숨은 탭에 남은 포커스
    public void 연결_완료_때_포커스_주인이_없는지(int focus, bool visible, bool wpfOwner, bool expected) =>
        Assert.Equal(expected, RdpSessionView.NoFocusOwner(new IntPtr(focus), new IntPtr(1), visible, wpfOwner));

    // ---------- 인증 창의 답 (닫힐 때 비운 칸을 읽지 않기) ----------

    [Theory]
    [InlineData("CredentialDialog.xaml.cs", "_password = PassBox.Password;")]
    [InlineData("AuthPromptDialog.xaml.cs", "_answers = _inputs.Select(ValueOf).ToArray();")]
    public void 비밀번호_창은_닫기_전에_값을_꺼낸다(string file, string capture)
    {
        // Closed 처리기가 비밀번호 칸을 비우는데 그것은 ShowDialog 가 돌아오기 전이다 — 0.8.4 부터 입력한 비밀번호·OTP 가 늘 빈 값으로 나갔다
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RemoteClient", "Dialogs", file))) dir = dir.Parent;
        var src = File.ReadAllText(Path.Combine(dir!.FullName, "RemoteClient", "Dialogs", file)).Replace("\r\n", "\n");
        Assert.Contains(capture + "\n        DialogResult = true;", src);
        var afterShow = src[src.IndexOf("ShowDialog()", StringComparison.Ordinal)..];
        afterShow = afterShow[..afterShow.IndexOf("\n    }\n", StringComparison.Ordinal)];
        Assert.DoesNotContain("PassBox.Password", afterShow);
        Assert.DoesNotContain("ValueOf", afterShow);
    }

    // ---------- ui-05: 인증 창 입력 잠금 ----------

    [Fact]
    public void 치던_입력이_멈출_때까지_키를_버린다()
    {
        var g = new TypingGuard(1000);
        Assert.True(g.OnKey(1100));
        Assert.True(g.OnKey(1700));                         // 앞 키에서 600ms — 아직 치는 중
        Assert.False(g.TrySettle(2399));
        Assert.True(g.OnKey(2399));                         // 버린 키도 시간을 다시 잰다
        Assert.False(g.TrySettle(3098));
        Assert.True(g.Locked);
        Assert.True(g.TrySettle(3099));
        Assert.False(g.Locked);
        Assert.False(g.OnKey(3100));                        // 풀린 뒤에는 막지 않는다
    }
}
