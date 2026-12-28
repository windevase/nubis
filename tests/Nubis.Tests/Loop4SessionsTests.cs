using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프4 sess4: 호스트 뒤에 값이 붙은 대괄호 프롬프트 · 끊긴 ssh · 지켜보지 않는 동안 들어간 서버 · 정규식 준비 · 호스트 없는 프롬프트 · /net 홈</summary>
public class Loop4SessionsTests
{
    private const string Home = "/home/u";
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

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
        public bool MaybeBack => (bool)View.GetType().GetProperty("MaybeBack", Any)!.GetValue(View)!;
    }

    /// <summary>전송 중인 패널 — FollowAsync 가 실제로 이동하지 않고 _pendingFollow 에 적어 둔다</summary>
    private static SftpPanel BusyPanel(Tab t, string home = Home)
    {
        var panel = (SftpPanel)RuntimeHelpers.GetUninitializedObject(typeof(SftpPanel));
        Set(panel, "_cwd", home);
        Set(panel, "_home", home);
        Set(panel, "_busy", true);
        var write = typeof(UIElement).GetMethod("WriteFlag", Any)!;
        write.Invoke(panel, [Enum.Parse(write.GetParameters()[0].ParameterType, "IsVisibleCache"), true]);
        Set(t.View, "_sftp", panel);
        Set(t.View, "_watchingPrompt", true);
        return panel;
    }

    // ---------- f-01: "[user@host:값 폴더]$" ----------

    [Theory]
    [InlineData("[oracle@db1:ORCL ~]$ ", "oracle", "db1", Home)]
    [InlineData("[oracle@db1:+ASM1 ~]$ ", "oracle", "db1", Home)]
    [InlineData("[oracle@db1:ORCL /u01/app]$ ", "oracle", "db1", "/u01/app")]
    [InlineData("[u@web:pts/0 ~]$ ", "u", "web", Home)]
    [InlineData("(venv) [me@corp.local@db1:ORCL ~]$ ", "me@corp.local", "db1", Home)]
    [InlineData("[oracle@db1:ORCL ~]$ cd /u01/app\n[oracle@db1:ORCL app]$ ", "oracle", "db1", "/u01/app")]
    [InlineData("[u@web:pts/0 ~]$ cd repo\n[u@web:pts/0 repo (main)]$ ", "u", "web", "/home/u/repo")]
    public void 호스트_뒤에_값이_붙은_대괄호_프롬프트(string screen, string user, string host, string folder)
    {
        Assert.Equal(user, TerminalCwd.PromptUser(screen));
        Assert.Equal(host, TerminalCwd.PromptHost(screen));
        Assert.Equal(folder, TerminalCwd.Resolve(screen, Home, Home));
    }

    [Fact]
    public void 값이_붙은_프롬프트에서_root_로_바꿔도_같은_서버이고_패널이_따라간다()
    {
        var t = new Tab("oracle");
        t.Type("[oracle@db1:ORCL ~]$ ", "cd /u01/app");
        var panel = BusyPanel(t);
        Call(t.View, "OnPromptScreen", "[oracle@db1:ORCL ~]$ cd /u01/app\n[oracle@db1:ORCL app]$ ");
        Assert.Equal("/u01/app", Get<string>(panel, "_pendingFollow"));

        Set(t.View, "_sftp", null);
        t.Type("[oracle@db1:ORCL app]$ ", "sudo su -");
        Assert.False(t.Elsewhere("[root@db1 ~]# "));
        Assert.True(t.Elsewhere("[oracle@db2:ORCL ~]$ "));
        Assert.Equal("db2", t.Other);
    }

    [Theory]
    [InlineData("[root@db:3306 mydb]> ")]            // MySQL 의 [\u@\h:\p \d]>
    [InlineData("[root@db:3306 (none)]> ")]
    [InlineData("[oracle@db1:ORCL ~]$ ls")]
    public void 값이_붙어도_셸_프롬프트가_아니다(string screen) => Assert.Null(TerminalCwd.PromptUser(screen));

    [Fact]
    public void DB_안에서_친_줄로_다른_서버라고_하지_않는다()
    {
        var t = new Tab();
        t.Type("u@web:~$ ", "mysql -h db");
        t.Type("[root@db:3306 mydb]> ", "select 1;");
        Assert.Null(t.Other);
        t.Type("root@localhost mydb> ", "select 1;");
        Assert.Null(t.Other);
    }

    // ---------- f-02: exit 없이 끊긴 ssh ----------

    [Theory]
    [InlineData("u@db:~$ client_loop: send disconnect: Broken pipe\n➜  ~ ", true)]                 // 커서가 있던 프롬프트에 이어서
    [InlineData("u@db:~$ Timeout, server db not responding.\n➜  ~ ", true)]
    [InlineData("[u@db ~]$ client_loop: send disconnect: Connection reset by peer\n$ ", true)]
    [InlineData("└─$ client_loop: send disconnect: Broken pipe\n➜  ~ ", true)]
    [InlineData("line\nclient_loop: send disconnect: Broken pipe\n➜  ~ ", true)]
    [InlineData("packet_write_wait: Connection to 10.0.0.5 port 22: Broken pipe\n$ ", true)]
    [InlineData("Read from remote host db: Connection timed out\n$ ", true)]
    [InlineData("Connection reset by 10.0.0.5 port 22\n$ ", true)]
    [InlineData("Connection closed by 10.0.0.5 port 22\n$ ", true)]
    [InlineData("client_loop: send disconnect: Broken pipe\nu@db:~$ tail -f x\nline", false)]      // db 안에서 간 c 가 끊겼다
    [InlineData("u@db:~$ echo client_loop: send disconnect: Broken pipe\nline", false)]
    [InlineData("Dec 27 10:00:00 db sshd[1]: Connection closed by 10.0.0.9 port 5022\n$ ", false)]
    [InlineData("write error: Broken pipe\n$ ", false)]
    public void 끊긴_문구를_알아본다(string screen, bool expected) => Assert.Equal(expected, SshSessionView.SawConnectionClosed(screen));

    [Fact]
    public void ssh_가_끊긴_뒤에는_그_서버_안이라고_단정하지_않는다()
    {
        var t = new Tab();
        t.Type("➜  ~ ", "ssh db");
        Assert.True(t.Elsewhere("u@db:~$ "));
        Assert.True(t.Elsewhere("u@db:~$ client_loop: send disconnect: Broken pipe\n➜  ~ "));   // 돌아왔다고도 하지 않는다
        Assert.True(t.MaybeBack);
        t.Type("➜  ~ ", "ssh db2");
        Assert.True(t.Elsewhere("u@db2:~$ "));
        Assert.False(t.MaybeBack);
        Assert.Equal("db2", t.Other);
    }

    // ---------- f-03: 프롬프트를 지켜보지 않는 동안 들어간 서버 ----------

    [Theory]
    [InlineData("u@web:~$ ", "u@db:~$ mysql\nmysql> ")]
    [InlineData("u@web:~$ ", "u@db:~$ sudo ls\n[sudo] password for u: ")]
    [InlineData("➜  ~ ", "u@db:~$ mysql\nmysql> ")]          // 로그인한 서버의 이름을 모르지만 ssh 를 쳤다
    public void 다른_서버에서_띄운_프로그램의_화면에서도_그_서버를_안다(string login, string screen)
    {
        var t = new Tab();
        t.Type(login, "ssh db");
        t.Type("u@db:~$ ", "mysql");
        Assert.True(t.Elsewhere(screen));
        Assert.Equal("db", t.Other);
        Assert.False(t.MaybeBack);
    }

    [Fact]
    public void 이_서버에서_친_줄로는_다른_서버가_되지_않는다()
    {
        var t = new Tab();
        t.Type("u@web:~$ ", "sudo -i");
        t.Type("root@web.corp.local:~# ", "mysql");
        Assert.False(t.Elsewhere("root@web.corp.local:~# mysql\nmysql> "));

        t = new Tab();                                       // 이름을 모르고, 떠났을 수 있는 명령도 치지 않았다
        t.Type("$ ", "bash");
        t.Type("u@web:~$ ", "mysql");
        Assert.False(t.Elsewhere("u@web:~$ mysql\nmysql> "));
    }

    [Fact]
    public void Enter_줄로_먼저_알았어도_다음_프롬프트에서_알릴_수_있다()
    {
        var t = new Tab();
        t.Type("u@web:~$ ", "ssh db");
        t.Type("u@db:~$ ", "ls");
        Assert.True(Get<bool>(t.View, "_enteredByLine"));    // 패널을 나중에 열면 CheckOtherHost 가 알린다
        Assert.True(t.Elsewhere("u@db:~$ "));
        Assert.False(Get<bool>(t.View, "_enteredByLine"));
        t.Type("u@db:~$ ", "ls");
        Assert.False(Get<bool>(t.View, "_enteredByLine"));   // 이미 알렸다
    }

    // ---------- f-04: 정규식 준비 ----------

    [Fact]
    public void 준비용_글자가_모든_프롬프트_정규식에_맞는다()
    {
        // 맞지 않는 글자로는 매칭 코드가 만들어지지 않아 첫 프롬프트에서 UI 스레드가 그 시간을 쓴다
        var type = typeof(ShellPrompt);
        var samples = (string[])type.GetField("WarmSamples", Any)!.GetValue(null)!;
        var warmed = (List<Regex>)type.GetField("All", Any)!.GetValue(null)!;
        var fields = type.GetFields(Any).Where(f => f.FieldType == typeof(Regex)).ToList();
        Assert.NotEmpty(fields);
        Assert.All(fields, f =>
        {
            var rx = (Regex)f.GetValue(null)!;
            Assert.Contains(rx, warmed);
            Assert.True(samples.Any(rx.IsMatch), f.Name);
        });
        ShellPrompt.Warm();
    }

    // ---------- f-05: 공백이 있는 호스트 없는 프롬프트 ----------

    [Theory]
    [InlineData("u@web:~/x$ sudo -i\nweb:~ # cd /etc\nweb:/etc # ")]   // SUSE root
    [InlineData("web.corp.local:~ # ")]
    [InlineData("/ # ")]                                               // alpine
    [InlineData("/app $ ")]
    [InlineData("~ $ ")]
    public void 공백이_있는_호스트_없는_프롬프트에서_옛_폴더를_내놓지_않는다(string screen) =>
        Assert.Null(SshSessionView.CwdFromPrompt(screen, Home, "/home/u/x", "/home/u/x"));

    [Theory]
    [InlineData("web:/etc # ls")]
    [InlineData("/dev/sda1 45 %")]
    [InlineData("reading: #")]
    [InlineData("a /etc #")]
    [InlineData("/srv/my app/x #")]
    public void 명령_실행_중으로_보는_줄(string screen) =>
        Assert.Equal("/etc", SshSessionView.CwdFromPrompt(screen, Home, "/etc", "/etc"));

    // ---------- f-06: 홈이 자동 마운트 경로인 서버 ----------

    [Theory]
    [InlineData("/net/fs1/home/u/x", true)]
    [InlineData("/net/fs1", true)]
    [InlineData("/srv/app", true)]
    [InlineData("/net/fs2/home/u", false)]
    [InlineData("/net/fs10/x", false)]
    [InlineData("/net", false)]
    [InlineData("/net/fs1/../fs2/x", false)]
    [InlineData("/net/fs1/net/x", false)]
    [InlineData("//net/fs1/x", false)]
    public void 홈이_있는_자동_마운트_이름_아래는_따라간다(string path, bool follows)
    {
        var t = new Tab();
        var panel = BusyPanel(t, "/net/fs1/home/u");
        Call(t.View, "OnShellCwd", path, "web");
        Assert.Equal(follows ? path : null, Get<string>(panel, "_pendingFollow"));
    }

    [Theory]
    [InlineData("/net/../home/u", "/net/../x")]
    [InlineData("/net", "/net/x")]
    [InlineData("/net/", "/net//x")]
    [InlineData("/", "/net/x")]
    [InlineData("/home/net/u", "/net/u")]
    public void 이름이_없는_홈은_예외가_아니다(string home, string path)
    {
        var t = new Tab();
        var panel = BusyPanel(t, home);
        Call(t.View, "OnShellCwd", path, "web");
        Assert.Null(Get<string>(panel, "_pendingFollow"));
    }

    // ---------- f-07 · f-08 ----------

    [Theory]
    [InlineData("u@web in ~ $ ssh db")]
    [InlineData("u@web in ~/x (main) $ ssh db")]
    [InlineData("u@web in app % ssh db")]
    public void in_이_든_프롬프트에서_친_명령_줄의_호스트(string line) => Assert.Equal("web", TerminalCwd.LeadingPrompt(line)?.Host);

    [Theory]
    [InlineData("root@localhost mydb> ", null)]
    [InlineData("root@localhost ~> ", "localhost")]          // fish
    [InlineData("root@localhost /etc> ", "localhost")]
    [InlineData("root@localhost in ~> ", "localhost")]
    [InlineData("root@localhost app % ", "localhost")]       // macOS zsh
    [InlineData("root@localhost app <main> % ", "localhost")]
    [InlineData("root@web app> ", "web")]
    public void localhost_의_DB_프롬프트는_셸이_아니다(string screen, string? host)
    {
        Assert.Equal(host, TerminalCwd.PromptHost(screen));
        Assert.Equal(host, TerminalCwd.LeadingPrompt(screen + "ls")?.Host);
    }

    // ---------- 루프6 f-01: "[user@host: 폴더]$" ----------

    [Theory]
    [InlineData("[u@web: ~]$ ", "u", "web", Home)]
    [InlineData("[root@web: /etc/nginx]# ", "root", "web", "/etc/nginx")]
    [InlineData("(venv) [me@corp.local@web: ~/x]$ ", "me@corp.local", "web", "/home/u/x")]
    [InlineData("[u@web: ~]$ cd /srv/app\n[u@web: app]$ ", "u", "web", "/srv/app")]
    [InlineData("[u@web: ~]$ cd repo\n[u@web: repo (main)]$ ", "u", "web", "/home/u/repo")]
    public void 호스트_뒤가_콜론과_공백인_대괄호_프롬프트(string screen, string user, string host, string folder)
    {
        Assert.Equal(user, TerminalCwd.PromptUser(screen));
        Assert.Equal(host, TerminalCwd.PromptHost(screen));
        Assert.Equal(folder, TerminalCwd.Resolve(screen, Home, Home));
        Assert.True(TerminalCwd.IsRemoteShellPrompt(screen));
    }

    [Fact]
    public void 콜론과_공백_프롬프트의_다른_서버도_안다()
    {
        var t = new Tab();
        t.Type("[u@web: ~]$ ", "ssh db");
        Assert.True(t.Elsewhere("[u@db: ~]$ "));   // 사용자가 거기서 Enter 를 치기 전에도 — 자동 승인하지 않는다
        Assert.Equal("db", t.Other);
        Assert.False(t.Elsewhere("[u@web: ~]$ "));
    }

    [Theory]
    [InlineData("[root@db: mydb]> ")]
    [InlineData("[root@db: (none)]> ")]
    [InlineData("[u@web: ~]$ ls")]
    public void 콜론과_공백이_있어도_셸_프롬프트가_아니다(string screen) => Assert.Null(TerminalCwd.PromptUser(screen));

    [Theory]
    [InlineData("[u@~web ~]$ ")]
    [InlineData("[postgres@db1:5432 mydb]# ")]
    public void 어느_서버인지_읽지_못하는_프롬프트는_자동_승인하지_않는다(string screen)
    {
        Assert.Null(TerminalCwd.PromptHost(screen));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(screen));
    }

    // ---------- 루프6 f-02: 끝 글자가 호스트에 붙은 프롬프트 ----------

    [Theory]
    [InlineData("root@web# dmesg > x")]
    [InlineData("root@web# env >")]
    [InlineData("SYS@ORCL> spool > x")]
    [InlineData("postgres@mydb=# table > x")]
    [InlineData("u@web$ ls > x")]
    [InlineData("u@web% ~/run > x")]
    public void 끝_글자를_호스트_이름에_넣지_않는다(string line)
    {
        Assert.Null(TerminalCwd.LeadingPrompt(line));
        Assert.Null(TerminalCwd.PromptHost(line[..(line.LastIndexOf('>') + 1)]));
    }

    [Fact]
    public void 폴더_없는_root_프롬프트에서_리다이렉트해도_같은_서버다()
    {
        var t = new Tab();
        t.Type("u@web:~$ ", "sudo -s");
        t.Type("root@web# ", "dmesg > x");
        Assert.Null(t.Other);
        Assert.False(t.Elsewhere("root@web# "));
    }

    // ---------- 루프6 f-03: DB 프롬프트 ----------

    [Theory]
    [InlineData("postgres@localhost mydb=# ")]        // psql 의 %n@%m %/%R%#
    [InlineData("postgres@db1 mydb=> ")]
    [InlineData("postgres@db1 mydb-# ")]
    [InlineData("postgres@db1 mydb=*# ")]
    [InlineData("root@127.0.0.1 mydb> ")]
    [InlineData("[root@localhost mydb]> ")]
    [InlineData("[root@127.0.0.1 (none)]> ")]
    [InlineData("[postgres@localhost:5432 mydb]# ")]
    public void DB_프롬프트를_셸로_읽지_않는다(string screen)
    {
        Assert.Null(TerminalCwd.PromptHost(screen));
        Assert.Null(TerminalCwd.LeadingPrompt(screen + "select 1;"));
        Assert.Null(TerminalCwd.LeadingPrompt(screen + "(select 1) > "));
    }

    [Theory]
    [InlineData("[root@localhost app]# ", "localhost")]
    [InlineData("[root@localhost ~]> ", "localhost")]
    [InlineData("[root@localhost /etc]> ", "localhost")]
    [InlineData("[root@web app]> ", "web")]
    [InlineData("[u@web:12 app]$ ", "web")]           // PS1 의 \l (터미널 번호)
    [InlineData("[u@web:2222 ~]$ ", "web")]
    [InlineData("u@web old- % ", "web")]              // macOS zsh — 끝 글자 앞에 공백이 있다
    [InlineData("root@127.0.0.1 ~> ", "127.0.0.1")]
    public void DB_와_비슷한_셸_프롬프트는_그대로_읽는다(string screen, string host)
    {
        Assert.Equal(host, TerminalCwd.PromptHost(screen));
        Assert.Equal(host, TerminalCwd.LeadingPrompt(screen + "ls")?.Host);
    }
}
