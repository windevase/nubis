using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 실제로 쓰이는 프롬프트 형식 모음 (ShellPrompt). 화면 글자는 terminal.html 이 앱에 보내는 모양이다 (줄 끝 공백은 잘림, 마지막 줄 = 커서 줄).
/// 홈은 /home/u. folder 는 서버에 묻지 않고 정할 수 있는 폴더 (모르면 null)
/// </summary>
public class PromptFixtureTests
{
    private const string Home = "/home/u";

    [Theory]
    // bash
    [InlineData("u@web:~/app$", "u", "web", "/home/u/app")]                       // Debian · Ubuntu
    [InlineData("root@web:/etc/nginx#", "root", "web", "/etc/nginx")]
    [InlineData("[u@web ~]$", "u", "web", "/home/u")]                             // RHEL · Amazon Linux
    [InlineData("[root@web ~]#", "root", "web", "/home/u")]                       // ~ 를 누구의 홈으로 풀지는 부르는 쪽이 정한다 (OtherShellUser)
    [InlineData("[u@web:/srv/app]$", "u", "web", "/srv/app")]
    [InlineData("[u@web /srv/app]$", "u", "web", "/srv/app")]                     // PS1 의 \w
    [InlineData("u@web:~/bin>", "u", "web", "/home/u/bin")]                       // SUSE
    [InlineData("u@web:~/bin%", "u", "web", "/home/u/bin")]                       // tcsh
    [InlineData("u@web:~/.../logs/nginx$", "u", "web", null)]                     // PROMPT_DIRTRIM — 줄여 그린 경로
    [InlineData("u@웹서버:~/자료$", "u", "웹서버", "/home/u/자료")]
    [InlineData("u@web.corp.local:/var/log$", "u", "web.corp.local", "/var/log")]
    [InlineData("u@web:/data/My Files$", "u", "web", "/data/My Files")]
    // git 브랜치 — 폴더 이름과 구별할 수 없으면 null (서버에 묻는다)
    [InlineData("u@web:~/repo (main)$", "u", "web", null)]
    [InlineData("u@web:~/repo (main *+)$", "u", "web", null)]
    [InlineData("u@web:~/repo(main)$", "u", "web", null)]
    [InlineData("u@web:~/repo [main]$", "u", "web", null)]
    [InlineData("u@web:~/repo git:(main) ✗ $", "u", "web", null)]
    [InlineData("u@web:/data/Report (copy)$", "u", "web", null)]
    [InlineData("u@web:~ (main)$", "u", "web", "/home/u")]                        // "~ (main)" 은 경로일 수 없다
    [InlineData("[u@web ~ (main)]$", "u", "web", "/home/u")]
    // venv · conda · 시각
    [InlineData("(venv) u@web:/srv/app$", "u", "web", "/srv/app")]
    [InlineData("(base) (venv) u@web:~$", "u", "web", "/home/u")]
    [InlineData("(venv) [root@web /]#", "root", "web", "/")]
    [InlineData("u@web:~ 12:30:01$", "u", "web", "/home/u")]
    [InlineData("[12:30:01] u@web:~/x$", "u", "web", "/home/u/x")]
    // zsh · fish — 폴더를 줄여 그리므로 ~ 와 / 만
    [InlineData("u@web app %", "u", "web", null)]
    [InlineData("u@web ~ %", "u", "web", "/home/u")]
    [InlineData("u@web:~/app ❯", "u", "web", "/home/u/app")]
    [InlineData("u@web ~/r/app (main)>", "u", "web", null)]
    [InlineData("u@web ~>", "u", "web", "/home/u")]
    // 두 줄
    [InlineData("┌──(u㉿web)-[~/x]\n└─$", "u", "web", "/home/u/x")]               // Kali
    [InlineData("┌──(venv)(root㉿web)-[/etc]\n└─#", "root", "web", "/etc")]
    [InlineData("┌──(u㉿web)-[~/…/b/c/d]\n└─$", "u", "web", null)]
    [InlineData("┌─[u@web]─[~/x]\n└──╼ $", "u", "web", "/home/u/x")]              // Parrot
    [InlineData("╭─u@web ~/x ‹main›\n╰─$", "u", "web", null)]                     // oh-my-zsh bira
    [InlineData("u@web:~/repo (main)\n$", "u", "web", null)]
    [InlineData("u@web:/srv/app\n$", "u", "web", "/srv/app")]
    [InlineData("u in 🌐 web in ~/repo on \uE0A0 main\n❯", "u", "web", null)]     // starship (ssh)
    [InlineData(" u@web \uE0B0 ~ \uE0B1 repo \uE0B0 \uE0A0 main \uE0B0", "u", "web", null)]   // powerline (agnoster)
    // 사용자·호스트가 보이지 않는 프롬프트
    [InlineData("➜  repo git:(main) ✗", null, null, null)]
    [InlineData("~/repo on \uE0A0 main\n❯", null, null, null)]
    [InlineData("web:~ #", null, null, null)]
    [InlineData("bash-5.1$", null, null, null)]
    // 프롬프트가 아님
    [InlineData("u@web:~/repo (main)$ git push", null, null, null)]               // 명령을 입력 중
    [InlineData("u@web app % ls >", null, null, null)]
    [InlineData("u@web:~> cat x >", null, null, null)]
    [InlineData("u@web:~$ cat <<X\n>", null, null, null)]                         // 이어 쓰기 표시
    [InlineData("u@web:~$ docker exec -it x sh\n#", null, null, null)]            // 컨테이너의 sh — 윗줄의 호스트가 아니다
    [InlineData("[u@web app]$ docker exec -it x sh\n#", null, null, null)]
    [InlineData("u@web:/x 45%", null, null, null)]                                // 진행률
    [InlineData("u@web's password:", null, null, null)]
    [InlineData("u@web:/a  12:00  $", null, null, null)]
    public void 프롬프트_형식별로_사용자_호스트_폴더를_읽는다(string screen, string? user, string? host, string? folder)
    {
        screen += " ";
        Assert.Equal(user, TerminalCwd.PromptUser(screen));
        Assert.Equal(host, TerminalCwd.PromptHost(screen));
        Assert.Equal(folder, TerminalCwd.Resolve(screen, Home, Home));
    }

    // ---------- e-02: 폴더와 꼬리를 구별할 수 없을 때 서버에 물어 고르기 ----------

    [Theory]
    [InlineData("u@web:~/repo (main)$ ", "/home/u/repo", "/home/u/repo")]
    [InlineData("u@web:~/repo(main)$ ", "/home/u/repo", "/home/u/repo")]
    [InlineData("u@web:~/repo [main] ✗ $ ", "/home/u/repo", "/home/u/repo")]
    [InlineData("u@web:~/repo git:(feature/x)$ ", "/home/u/repo", "/home/u/repo")]
    [InlineData("u@web:~/My Files (main)$ ", "/home/u/My Files", "/home/u/My Files")]
    [InlineData("u@web:~/repo 12:30:01$ ", "/home/u/repo", "/home/u/repo")]
    [InlineData("u@web:~/repo main$ ", "/home/u/repo", "/home/u/repo")]                                       // 괄호 없는 브랜치
    [InlineData("u@web:/data/Report (copy)$ ", "/data/Report (copy)", "/data/Report (copy)")]                  // 진짜 폴더 이름
    [InlineData("u@web:/data/Report (copy)$ ", "/data/Report (copy)|/data/Report", null)]                      // 둘 다 있으면 모른다
    [InlineData("u@web:/data/My Files$ ", "/data/My Files|/data/My", "/data/My Files")]                        // 꼬리 모양이 아니면 보이는 그대로
    [InlineData("u@web:~/repo (main)$ ", "", null)]
    public void 구별할_수_없는_폴더는_서버에_있는_것으로_고른다(string screen, string existing, string? expected)
    {
        var c = TerminalCwd.Ambiguous(screen, Home);
        Assert.NotNull(c);
        var dirs = existing.Split('|');
        Assert.Equal(expected, c.Pick(c.Paths.Select(p => dirs.Contains(p)).ToArray()));
    }

    [Theory]
    [InlineData("u@web:~/repo$ ")]
    [InlineData("u@web:~ (main)$ ")]
    [InlineData("[u@web repo (main)]$ ")]     // 이름만 보이는 프롬프트는 cd 로 계산한다
    [InlineData("➜  repo git:(main) ")]
    public void 물어볼_것이_없는_프롬프트(string screen) => Assert.Null(TerminalCwd.Ambiguous(screen, Home));

    [Theory]
    [InlineData("[u@web ~]$ cd repo\n[u@web repo (main)]$ ", "/home/u", "/home/u/repo")]
    [InlineData("[u@web repo (main)]$ ls\n[u@web repo (main)]$ ", "/home/u/repo", "/home/u/repo")]
    [InlineData("[u@web repo (main)]$ cd src\n[u@web src (main)]$ ", "/home/u/repo", "/home/u/repo/src")]
    [InlineData("[u@web repo]$ cd 'repo (x)'\n[u@web repo (x)]$ ", "/home/u/repo", "/home/u/repo/repo (x)")]
    [InlineData("[u@web ~]$ cd -\n[u@web repo (main)]$ ", "/home/u", null)]
    public void 이름만_보이는_프롬프트의_git_꼬리(string screen, string current, string? expected) =>
        Assert.Equal(expected, TerminalCwd.Resolve(screen, Home, current));

    [Fact]
    public void 매우_긴_줄은_프롬프트로_보지_않는다()
    {
        Assert.Null(TerminalCwd.PromptUser("u@web:~/" + new string('(', 200_000) + "$ "));
        Assert.Null(TerminalCwd.LeadingPrompt(new string('(', 200_000)));
    }

    // 자동 승인 조건은 예전 형식(sh 계열 한 줄 프롬프트)에서 넓히지 않는다
    [Theory]
    [InlineData("u@web:~/repo (main)$ ", true)]
    [InlineData("[root@web app]# ", true)]
    [InlineData("u@web ~> ", false)]
    [InlineData("u@web app % ", false)]
    [InlineData("u@web:~> ", false)]
    [InlineData("┌──(u㉿web)-[~]\n└─$ ", false)]
    public void 자동_승인용_프롬프트_판정은_넓히지_않는다(string screen, bool expected) =>
        Assert.Equal(expected, TerminalCwd.IsRemoteShellPrompt(screen));

    // ---------- e-03: 알아보지 못한 사용자 전환 ----------

    [Theory]
    [InlineData("root", null, false)]        // 별칭으로 root 가 됐는데 패널은 로그인 계정 → ~ 를 풀지 않는다
    [InlineData("root", "root", true)]
    [InlineData("ubuntu", "root", false)]
    [InlineData("ubuntu", null, true)]
    [InlineData("prod", null, true)]         // 로그인 직후 프롬프트에 보인 이름
    public void 패널과_셸의_사용자가_같은지(string promptUser, string? runAs, bool expected) =>
        Assert.Equal(expected, TerminalCwd.SamePanelUser(promptUser, runAs, "ubuntu", "prod"));

    [Theory]
    [InlineData("root@web:/etc/nginx# ", "/etc/nginx")]
    [InlineData("root@web:~# ", null)]
    [InlineData("root@web:~/x# ", null)]
    [InlineData("[root@web nginx]# ", null)]
    [InlineData("root@web:/srv/repo (main)# ", null)]
    public void 다른_사용자의_셸은_절대_경로만_따라간다(string screen, string? expected) =>
        Assert.Equal(expected, TerminalCwd.AbsoluteFolder(screen));

    [Fact]
    public void 로그인하자마자_열린_root_셸을_로그인_계정으로_여기지_않는다()
    {
        Assert.Null(SshSessionView.LoginPromptUser("root", "ubuntu"));
        Assert.Equal("root", SshSessionView.LoginPromptUser("root", "root"));
        Assert.Equal("me", SshSessionView.LoginPromptUser("me", "CORP\\me"));
    }

    // ---------- e-04: 로그인한 서버의 이름 ----------

    [Theory]
    [InlineData("ssh db", true)]
    [InlineData("docker exec -it app bash", true)]
    [InlineData("db", true)]                          // 별칭일 수 있다
    [InlineData("cd /srv && ssh db", true)]
    [InlineData("bash -c 'ssh db'", true)]
    [InlineData("ls", false)]
    [InlineData("cd /srv; ls -al | grep x", false)]
    [InlineData("", false)]
    [InlineData("sudo -i", false)]
    [InlineData("exec zsh", false)]
    [InlineData("bash -l", false)]
    public void 다른_서버로_갔을_수_있는_명령(string line, bool left)
    {
        var w = new UserSwitchWatch();
        w.Input(line);
        Assert.False(w.MayHaveLeft);   // Enter 를 쳐야 실행된다
        w.Input("\r");
        Assert.Equal(left, w.MayHaveLeft);
        w.Reset();
        Assert.False(w.MayHaveLeft);
    }

    [Fact]
    public void 무엇을_실행했는지_모르면_갔을_수_있다고_본다()
    {
        var w = new UserSwitchWatch();
        w.Input("\x1b[A");
        w.Input("\r");                                    // 방향키로 불러온 명령인데 화면의 줄을 모름
        Assert.True(w.MayHaveLeft);

        w = new UserSwitchWatch();
        w.Input("\x1b[A");
        w.Input("\r", "➜  ~ ssh db");
        Assert.True(w.MayHaveLeft);
    }

    [Theory]
    // 로그인 서버의 프롬프트에 이름이 보이지 않음(oh-my-zsh·starship) → 같은 계정으로 들어간 db 를 로그인 서버로 기억하지 않는다
    [InlineData("➜  ~ ssh db\nWelcome\nubuntu@db:~$ ", true, null)]
    [InlineData("└─$ ssh db\nubuntu@db:~$ ", true, null)]
    // 첫 프롬프트가 오기 전에 미리 친 명령
    [InlineData("ls\nubuntu@a:~$ ", false, "a")]
    [InlineData("┌──(ubuntu㉿a)-[~]\n└─$ ", false, "a")]
    public void 로그인_서버_이름은_떠났을_수_있으면_배우지_않는다(string screen, bool mayHaveLeft, string? expected) =>
        Assert.Equal(expected, SshSessionView.LoginHostFromScreen(screen, mayHaveLeft));

    [Theory]
    [InlineData("ubuntu@db:/etc/nginx$ ", null, true, "db")]        // 이름을 모르고 떠났을 수 있음 → 따라가지 않는다
    [InlineData("ubuntu@db:/etc/nginx$ ", null, false, null)]
    [InlineData("ubuntu@db:~$ ", "kali", true, "db")]
    [InlineData("┌──(ubuntu㉿kali)-[~]\n└─$ ", "kali", true, null)]  // exit 로 돌아옴
    [InlineData("[root@a ~]# ", "a.corp", true, null)]
    [InlineData("ubuntu@db:~$\n", null, true, null)]                 // 커서 줄이 비어 있음
    public void 로그인_서버의_이름을_몰라도_다른_서버를_가린다(string screen, string? login, bool mayHaveLeft, string? expected) =>
        Assert.Equal(expected, TerminalCwd.OtherHost(screen, login, mayHaveLeft));

    [Theory]
    [InlineData("db", null, true, true, false)]
    [InlineData("a", null, true, false, true)]
    [InlineData("a", null, false, false, true)]
    [InlineData("a.corp", "a", true, true, true)]
    public void 이름을_모를_때_처음_온_OSC7_호스트(string host, string? login, bool entered, bool mayHaveLeft, bool expected) =>
        Assert.Equal(expected, SshSessionView.IsLoginOsc7Host(host, login, entered, mayHaveLeft));

    [Theory]
    [InlineData("u@web app % ssh db", "web")]
    [InlineData("u@web ~/r/app (main)> ssh db", "web")]
    [InlineData("u@web:~> ssh db", "web")]
    [InlineData("[u@web:/srv]$ ssh db", "web")]
    [InlineData("u@web:~/repo (main)$ ssh db", "web")]
    [InlineData("(base) (venv) u@web:~$ ssh db", "web")]
    [InlineData("└─$ ssh db", null)]
    public void 명령을_친_줄의_여러_프롬프트에서_호스트를_읽는다(string line, string? expected) =>
        Assert.Equal(expected, TerminalCwd.LeadingPrompt(line)?.Host);
}
