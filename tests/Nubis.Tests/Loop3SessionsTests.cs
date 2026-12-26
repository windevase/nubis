using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프3 sess3: 프롬프트 정규식의 지수 시간 · 다른 서버에서 돌아온 뒤의 상태 · 도메인 계정 · 폴더 이름만 보이는 프롬프트 · 자동 마운트 경로 따라가기</summary>
public class Loop3SessionsTests
{
    private const string Home = "/home/u";

    // ---------- f-01: 서버가 보낸 한 줄로 UI 스레드가 멈추지 않게 ----------

    public static TheoryData<string, string> 되짚기를_부르는_줄()
    {
        var data = new TheoryData<string, string>();
        foreach (var head in new[] { "a@b x", "[a@b x]", "[a@b:~/x]", "a@b:x", "[a@b:x x]", "a@localhost x" })
            foreach (var unit in new[] { " on a", " <>", " ✗", " (a)", "()", " \uE0A0", " git:", " *(a)" })
                data.Add(head, unit);
        return data;
    }

    [Theory]
    [MemberData(nameof(되짚기를_부르는_줄))]
    public void 꼬리가_되풀이되는_줄에서_정규식이_시간_한도에_닿지_않는다(string head, string unit)
    {
        // Parse 는 한도(500ms)를 넘으면 예외다. 선형이면 1ms 안팎, 되짚으면 n=20 에서도 몇 분 걸린다
        var tail = string.Concat(Enumerable.Repeat(unit, 200));
        foreach (var end in new[] { "", " !", " $ !" })
        {
            var line = head + tail;
            line = line[..Math.Min(line.Length, 1000)] + end;
            Assert.Null(Record.Exception(() => ShellPrompt.Parse(line)));
            Assert.Null(Record.Exception(() => ShellPrompt.Parse(line + "\n❯")));
        }
        Assert.Equal("a", ShellPrompt.Parse(head + string.Concat(Enumerable.Repeat(" (a)", 200)) + " $")?.User);
    }

    // ---------- f-02: 다른 서버에서 돌아옴 ----------

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static void Set(object o, string field, object? value) => o.GetType().GetField(field, Any)!.SetValue(o, value);
    private static T? Get<T>(object o, string field) => (T?)o.GetType().GetField(field, Any)!.GetValue(o);
    private static object? Call(object o, string method, params object?[] args) => o.GetType().GetMethod(method, Any)!.Invoke(o, args);

    /// <summary>화면·연결 없이 따라가기 상태만 있는 SSH 탭</summary>
    private sealed class Tab
    {
        public readonly SshSessionView View = (SshSessionView)RuntimeHelpers.GetUninitializedObject(typeof(SshSessionView));
        private readonly UserSwitchWatch _watch = new();

        public Tab(string user = "u")
        {
            Set(View, "_userSwitch", _watch);
            Set(View, "_authUser", user);
        }

        /// <summary>프롬프트가 있는 줄에서 명령을 치고 Enter (SshSessionView.OnInput 과 같은 순서)</summary>
        public void Type(string prompt, string command)
        {
            Call(View, "NoteEnterLine", prompt + command);
            _watch.Input(command);
            _watch.Input("\r", prompt + command);
            Call(View, "LearnLoginHost", prompt + command);
            Set(View, "_commandEntered", true);
        }

        public bool Elsewhere(string screen) => (bool)Call(View, "CheckOtherHost", screen)!;
        public string? Other => Get<string>(View, "_otherHost");
        public string? LoginHost => Get<string>(View, "_loginHost");
        public string? LoginUser => Get<string>(View, "_loginUser");
        public bool MaybeBack => (bool)View.GetType().GetProperty("MaybeBack", Any)!.GetValue(View)!;
    }

    [Theory]
    [InlineData("➜  ~ ")]
    [InlineData("bash-5.1$ ")]
    [InlineData("$ ")]
    public void 호스트가_안_보이는_서버로_돌아오면_옛_호스트라고_단정하지_않는다(string login)
    {
        var t = new Tab();
        t.Type(login, "ssh db");
        Assert.True(t.Elsewhere("u@db:~$ "));
        Assert.Equal("db", t.Other);
        Assert.False(t.MaybeBack);

        t.Type("u@db:~$ ", "tail -f x");
        Assert.True(t.Elsewhere("u@db:~$ tail -f x\nline"));
        Assert.False(t.MaybeBack);                         // 아직 db 안

        t.Type("u@db:~$ ", "exit");
        Assert.True(t.Elsewhere("u@db:~$ exit\nlogout\nConnection to db closed.\n" + login));   // 폴더·사용자는 따라가지 않는다
        Assert.True(t.MaybeBack);
        t.Type(login, "cd app");
        Assert.True(t.Elsewhere(login));
        Assert.True(t.MaybeBack);

        t.Type(login, "ssh db2");                          // 다시 들어가면 이름을 안다
        Assert.True(t.Elsewhere("u@db2:~$ "));
        Assert.Equal("db2", t.Other);
        Assert.False(t.MaybeBack);
    }

    [Fact]
    public void 다른_서버_안에서_프로그램만_끝냈으면_그_서버로_본다()
    {
        var t = new Tab();
        t.Type("➜  ~ ", "ssh db");
        Assert.True(t.Elsewhere("u@db:~$ "));
        t.Type("mysql> ", "exit");
        Assert.True(t.Elsewhere("mysql> exit\nBye\nu@db:~$ "));
        Assert.False(t.MaybeBack);

        t.Type("mysql> ", "exit");                         // 프롬프트를 지켜보지 않는 동안(패널 닫힘) 돌아온 프롬프트 — 다음 Enter 줄로 안다
        t.Type("u@db:~$ ", "tail -f x");
        Assert.True(t.Elsewhere("u@db:~$ tail -f x\nline"));
        Assert.False(t.MaybeBack);
        Assert.Equal("db", t.Other);
    }

    [Fact]
    public void 지켜보지_않는_동안_돌아온_것도_Enter_줄로_안다()
    {
        var t = new Tab();
        t.Type("u@web:~$ ", "ssh db");
        Assert.True(t.Elsewhere("u@db:~$ "));
        t.Type("u@db:~$ ", "exit");
        t.Type("u@web:~$ ", "tail -f x");
        Assert.False(t.Elsewhere("u@web:~$ tail -f x\nline"));
        Assert.Null(t.Other);
    }

    [Theory]
    [InlineData("client_loop: x\nConnection to db closed by remote host.\nConnection to db closed.\n➜  ~ ", true)]
    [InlineData("Shared connection to db closed.\n$ ", true)]
    [InlineData("u@db:~$ ssh c\nConnection to c closed.\nu@db:~$ tail -f x\nline", false)]   // db 로 돌아옴
    [InlineData("the Connection to db closed.\n$ ", false)]
    public void 연결이_끝난_문구를_알아본다(string screen, bool expected) => Assert.Equal(expected, SshSessionView.SawConnectionClosed(screen));

    [Fact]
    public void 폴더_이름만_보이는_로그인_서버로_돌아온_것을_안다()
    {
        var t = new Tab();
        t.Type("u@web:~$ ", "ssh db");
        Assert.True(t.Elsewhere("u@db:~$ "));
        t.Type("u@db:~$ ", "exit");
        Assert.False(t.Elsewhere("logout\nConnection to db closed.\nu@web:nginx$ "));
        Assert.Null(t.Other);
    }

    // ---------- f-03: AD 에 가입한 서버 ----------

    [Theory]
    [InlineData("me@corp.local@web:~$ ")]
    [InlineData("[me@corp.local@web ~]$ ")]
    [InlineData("me@corp.local@web ~ % ")]
    [InlineData("┌──(me@corp.local㉿web)-[~]\n└─$ ")]
    [InlineData("┌─[me@corp.local@web]─[~]\n└──╼ $ ")]
    public void 도메인_계정의_프롬프트(string screen)
    {
        Assert.Equal("me@corp.local", TerminalCwd.PromptUser(screen));
        Assert.Equal("web", TerminalCwd.PromptHost(screen));
        Assert.Equal(Home, TerminalCwd.Resolve(screen, Home, Home));
    }

    [Theory]
    [InlineData("me")]
    [InlineData("CORP\\me")]
    [InlineData("me@corp.local")]
    public void 도메인_계정에서_root_로_바꿔도_같은_서버다(string authUser)
    {
        var t = new Tab(authUser);
        t.Type("[me@corp.local@web ~]$ ", "sudo -i");
        Assert.Equal("web", t.LoginHost);
        Assert.False(t.Elsewhere("[root@web ~]# "));
        Assert.True(SshSessionView.IsLoginAccount(t.LoginUser, authUser));
        Assert.True(TerminalCwd.SamePanelUser("me@corp.local", null, authUser, t.LoginUser));
    }

    [Theory]
    [InlineData("me@corp.local", "me", true)]
    [InlineData("me@corp.local", "CORP\\me", true)]
    [InlineData("CORP\\me", "me@corp.local", true)]
    [InlineData("me@CORP.LOCAL", "me@corp.local", true)]
    [InlineData("me@corp.local", "me@other.local", false)]
    [InlineData("CORP\\me", "OTHER\\me", false)]
    [InlineData("root@corp.local", "me@corp.local", false)]
    [InlineData("root", "me", false)]
    [InlineData("Me", "me", false)]
    public void 같은_계정의_여러_모양(string promptUser, string authUser, bool expected) =>
        Assert.Equal(expected, SshSessionView.IsLoginAccount(promptUser, authUser));

    [Theory]
    [InlineData("u@web:/mnt/a@b:/c$ ", "u", "web", "/mnt/a@b:/c")]
    [InlineData("u@web:/srv/app@2$ ", "u", "web", "/srv/app@2")]
    public void 폴더에_든_골뱅이는_사용자가_아니다(string screen, string user, string host, string folder)
    {
        Assert.Equal(user, TerminalCwd.PromptUser(screen));
        Assert.Equal(host, TerminalCwd.PromptHost(screen));
        Assert.Equal(folder, TerminalCwd.Resolve(screen, Home, Home));
    }

    // ---------- f-04: "user@host:폴더$" ----------

    [Theory]
    [InlineData("u@web:~$ cd /etc/nginx\nu@web:nginx$ ", "/home/u", "/etc/nginx")]
    [InlineData("u@web:nginx$ cd conf.d\nu@web:conf.d$ ", "/etc/nginx", "/etc/nginx/conf.d")]
    [InlineData("(venv) u@web:nginx$ cd ..\n(venv) u@web:etc$ ", "/etc/nginx", "/etc")]
    [InlineData("u@web:repo (main)$ cd src\nu@web:src (main)$ ", "/home/u/repo", "/home/u/repo/src")]
    [InlineData("root@web:nginx# ls\nroot@web:nginx# ", "/etc/nginx", "/etc/nginx")]
    [InlineData("u@web:nginx$ cd -\nu@web:tmp$ ", "/etc/nginx", null)]
    [InlineData("u@web:nginx %", "/etc/nginx", "/etc/nginx")]
    public void 폴더_이름만_보이는_콜론_프롬프트는_cd_로_계산한다(string screen, string current, string? expected) =>
        Assert.Equal(expected, TerminalCwd.Resolve(screen, Home, current));

    [Theory]
    [InlineData("u@web:nginx$ ")]            // 프롬프트는 보이는데 cd 를 못 봄 → 옛 폴더를 지금 폴더라고 하지 않는다
    [InlineData("➜  nginx ")]                // bash 로그인 뒤 zsh
    [InlineData("➜  nginx git:(main) ✗ ")]
    [InlineData("sh-5.1$ ")]
    [InlineData("❯ ")]
    public void 폴더를_모르는_프롬프트에서_옛_폴더를_내놓지_않는다(string screen) =>
        Assert.Null(SshSessionView.CwdFromPrompt(screen, Home, Home, Home));

    [Theory]
    [InlineData("building...")]
    [InlineData("downloading 45%")]
    [InlineData("45%")]
    [InlineData("u@web:/etc$ vim ngi")]
    public void 명령_실행_중이면_전에_알던_폴더(string screen) =>
        Assert.Equal("/etc", SshSessionView.CwdFromPrompt(screen, Home, "/etc", "/etc"));

    [Theory]
    [InlineData("root@localhost:mydb> ")]
    [InlineData("postgres@localhost:mydb=# ")]
    [InlineData("postgres@localhost:mydb-# ")]
    [InlineData("postgres@localhost:mydb=*# ")]
    [InlineData("postgres@localhost:5432/mydb=# ")]
    [InlineData("root@localhost [(none)]> ")]     // f-06
    [InlineData("root@localhost [mydb]> ")]
    [InlineData("u@web:file.tar 45%")]
    [InlineData("scp x me@b:/tmp")]
    public void DB_프롬프트와_진행률은_셸_프롬프트가_아니다(string screen) => Assert.Null(TerminalCwd.PromptUser(screen));

    [Fact]
    public void 폴더_이름만_보이는_프롬프트로_자동_승인을_넓히지_않는다() =>
        Assert.False(TerminalCwd.IsRemoteShellPrompt("u@web:nginx$ "));

    // ---------- f-07 ----------

    [Theory]
    [InlineData("root in /srv/app on \uE0A0 main\n❯ ", null)]
    [InlineData("root in app on \uE0A0 main\n❯ ", null)]
    [InlineData("web in ~/repo on main\n❯ ", null)]
    [InlineData("u in web in ~/repo on main\n❯ ", "web")]
    [InlineData("u in 🌐 web in repo\n❯ ", "web")]
    public void starship_의_폴더를_호스트로_읽지_않는다(string screen, string? host) => Assert.Equal(host, TerminalCwd.PromptHost(screen));

    // ---------- f-05: 첫 프롬프트 전에 로그인 스크립트가 묻는 서버 ----------

    [Fact]
    public void 로그인_스크립트의_질문에_답한_것은_떠난_것이_아니다()
    {
        var t = new Tab("ubuntu");
        t.Type("Select account: ", "1");
        var w = Get<UserSwitchWatch>(t.View, "_userSwitch")!;
        w.Input("secret");
        w.Input("\r", "Enter passphrase for key '/home/ubuntu/.ssh/id_rsa':");
        Assert.False(w.MayHaveLeft);
        Assert.False(t.Elsewhere("ubuntu@web:~$ "));
        Assert.Equal("web", t.LoginHost);
        Assert.Equal("ubuntu", t.LoginUser);
    }

    [Theory]
    [InlineData("db", "db")]                          // 프롬프트가 오기 전에 미리 친 별칭
    [InlineData("db", "➜  ~ db")]
    [InlineData("db", "$ db")]
    [InlineData("db", null)]
    [InlineData("ssh db", "Command: ssh db")]
    [InlineData("sudo docker exec -it a sh", "run: sudo docker exec -it a sh")]
    public void 질문이_분명하지_않으면_떠났을_수_있다(string typed, string? enterLine)
    {
        var w = new UserSwitchWatch();
        w.Input(typed);
        w.Input("\r", enterLine);
        Assert.True(w.MayHaveLeft);
    }

    [Fact]
    public void 셸을_쓴_뒤의_질문은_예외가_아니다()
    {
        var w = new UserSwitchWatch();
        w.Input("ls");
        w.Input("\r", "$ ls");
        w.Input("db");
        w.Input("\r", "Host: db");
        Assert.True(w.MayHaveLeft);

        w = new UserSwitchWatch();
        w.Input("1\rdb\r", "Select account: 1");         // 붙여 넣은 둘째 줄이 무엇에 답한 것인지 모른다
        Assert.True(w.MayHaveLeft);
    }

    // ---------- f-09 · j-01: 패널 따라가기 ----------

    /// <summary>전송 중인 패널 — FollowAsync 가 실제로 이동하지 않고 _pendingFollow 에 적어 둔다</summary>
    private static SftpPanel BusyPanel(Tab t)
    {
        var panel = (SftpPanel)RuntimeHelpers.GetUninitializedObject(typeof(SftpPanel));
        Set(panel, "_cwd", Home);
        Set(panel, "_home", Home);
        Set(panel, "_busy", true);
        var write = typeof(UIElement).GetMethod("WriteFlag", Any)!;
        write.Invoke(panel, [Enum.Parse(write.GetParameters()[0].ParameterType, "IsVisibleCache"), true]);
        Assert.True(panel.IsVisible);
        Set(t.View, "_sftp", panel);
        Set(t.View, "_watchingPrompt", true);
        return panel;
    }

    [Theory]
    [InlineData("/srv/app", true)]
    [InlineData("/srv/net/x", true)]
    [InlineData("/net/abcd.example/x", false)]
    [InlineData("/net", false)]
    [InlineData("/var/run/../net/abcd.example", false)]
    [InlineData("/proc/self/root/net/abcd.example", false)]
    [InlineData("//files/share", false)]
    public void 셸이_알린_자동_마운트_경로로는_스스로_따라가지_않는다(string path, bool follows)
    {
        var t = new Tab();
        var panel = BusyPanel(t);
        Call(t.View, "OnShellCwd", path, "web");                       // OSC 7
        Assert.Equal(follows ? path : null, Get<string>(panel, "_pendingFollow"));
        Assert.Equal(path, Get<string>(t.View, "_lastCwd"));            // 폴더 자체는 안다 (get_terminal_info)
    }

    [Theory]
    [InlineData("u@web:/srv/app$ ", "/srv/app")]
    [InlineData("u@web:/net/abcd.example/x$ ", null)]
    [InlineData("root@web:/etc/nginx# ", "/etc/nginx")]                 // 다른 사용자의 셸 (FollowOtherUser)
    [InlineData("root@web:/net/abcd.example/x# ", null)]
    public void 프롬프트의_자동_마운트_경로로도_따라가지_않는다(string screen, string? followed)
    {
        var t = new Tab();
        Set(t.View, "_loginHost", "web");
        Set(t.View, "_loginUser", "u");
        Set(t.View, "_notifiedUser", "root");
        var panel = BusyPanel(t);
        Call(t.View, "OnPromptScreen", screen);
        Assert.Equal(followed, Get<string>(panel, "_pendingFollow"));
    }

    [Fact]
    public async Task 자동_마운트_경로의_후보는_서버에_묻지도_않는다()
    {
        var t = new Tab();
        var panel = BusyPanel(t);
        Set(panel, "_clientLock", new SemaphoreSlim(0, 1));   // 물으러 가면 여기서 기다린다
        var asked = (Task)Call(t.View, "CheckedFolderAsync", "u@web:/net/abcd.example/x (main)$ ", panel)!;
        Assert.True(asked.IsCompleted);
        await asked;
        Assert.False(((Task)Call(t.View, "CheckedFolderAsync", "u@web:/srv/x (main)$ ", panel)!).IsCompleted);
    }

    [Fact]
    public void 다음_명령을_치는_것은_새_프롬프트가_아니다()
    {
        var t = new Tab();
        BusyPanel(t);
        Set(t.View, "_loginHost", "web");
        Set(t.View, "_loginUser", "u");
        Call(t.View, "OnPromptScreen", "u@web:/srv/a$ ");
        var seq = Get<int>(t.View, "_promptSeq");
        Call(t.View, "OnPromptScreen", "u@web:/srv/a$ git st");         // 서버에 묻는 동안 다음 명령을 침 → 묻던 것을 버리지 않는다
        Assert.Equal(seq, Get<int>(t.View, "_promptSeq"));
        Call(t.View, "OnPromptScreen", "u@web:/srv/a$ cd b\nu@web:/srv/a/b$ ");
        Assert.Equal(seq + 1, Get<int>(t.View, "_promptSeq"));
    }
}
