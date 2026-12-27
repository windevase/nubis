using System.IO;
using System.Runtime.CompilerServices;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프10 sess10: get_terminal_info 의 상태 줄 · git 꼬리가 바뀐 뒤의 wait_for_output</summary>
public class Loop10SessionsTests
{
    private const string Waiting = "상태: 셸 프롬프트 (명령 입력 대기)";

    // ---------- f-01: 상태 줄은 끝남 판정과 같은 답 ----------

    [Theory]
    [InlineData(@"PS HKLM:\> ")]
    [InlineData(@"PS Cert:\LocalMachine> ")]
    [InlineData(@"PS Microsoft.PowerShell.Core\FileSystem::\\srv\share> ")]
    public void 폴더가_아닌_위치에서도_프롬프트라고_답한다(string prompt)
    {
        var info = LocalTerminalView.PromptInfo("PS C:\\> cd x\n" + prompt);
        Assert.Contains(Waiting, info);
        Assert.Contains("현재 폴더: 알 수 없음", info);
        Assert.True(TerminalCwd.IsShellWaiting(prompt));
        // 자동 승인에 넘기는 값은 그대로 좁다
        Assert.Null(TerminalCwd.PowerShellCwdAtCursor(prompt));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(prompt));
    }

    [Fact]
    public void 폴더가_보이면_그대로_알려_준다()
    {
        var info = LocalTerminalView.PromptInfo("ok\nPS C:\\work> ");
        Assert.Contains(@"현재 폴더: C:\work (프롬프트에서 읽은 값)", info);
        Assert.Contains(Waiting, info);
    }

    [Theory]
    [InlineData("PS HKLM:\\> dir")]
    [InlineData("PS HKLM:\\> \n")]
    [InlineData("PS C:\\> ping x\nReply")]
    [InlineData("")]
    public void 실행_중이거나_입력_중이면_프롬프트가_아니다(string screen)
    {
        Assert.DoesNotContain(Waiting, LocalTerminalView.PromptInfo(screen));
        Assert.False(TerminalCwd.IsShellWaiting(screen));
    }

    [Theory]
    [InlineData("u@web:~/repo (main % u=)$ ", true)]
    [InlineData("root@web(prod):~# ", true)]
    [InlineData("u@web ~/x (main)> ", true)]          // fish: 끝남 판정은 모르지만 전부터 프롬프트로 답했다
    [InlineData("u@web:~/repo (main % u=)$ make", false)]
    [InlineData("u@web:~$ \n", false)]
    public void SSH_상태_줄(string screen, bool expected) => Assert.Equal(expected, TerminalCwd.IsShellWaiting(screen));

    private static string Here([CallerFilePath] string path = "") => path;

    [Fact]
    public void SSH_탭은_상태_줄만_넓힌다()
    {
        var info = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        Assert.Contains("var atPrompt = TerminalCwd.IsShellWaiting(screen);", info);
        Assert.Matches(@"IsAtIdentifiedPromptAsync\(\) =>[^;]*TerminalCwd\.IsRemoteShellPrompt\(", info);
    }

    // ---------- f-02: 명령이 git 꼬리를 바꿔도 앞 명령의 출력을 이번 결과로 보지 않는다 ----------

    [Theory]
    [InlineData("u@web:~$ cd repo\nu@web:~/repo (main)$ make\nERROR x\nu@web:~/repo (main)$ touch a\nu@web:~/repo (main *)$")]
    [InlineData("u@web:~/repo (main)$ make\nERROR x\nu@web:~/repo (main *)$ git commit -am x\n1 file changed\nu@web:~/repo (main)$")]   // 꼬리가 되돌아옴
    [InlineData("u@web:~$ cd repo\nu@web:~/repo (main)$ make\nERROR x\nu@web:~/repo (main)$ touch a\nu@web:~/repo (main % u=)$")]
    public void 꼬리가_바뀌면_앞_명령의_출력은_세지_않는다(string screen) =>
        Assert.False(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    [Theory]
    [InlineData("u@web:~$ cd repo\nu@web:~/repo (main)$ make\nERROR x\nu@web:~/repo (main *)$")]
    [InlineData("u@web:~/repo (main)$ make\nERROR x\nu@web:~/repo (main *)$")]                                    // 전에는 명령 줄을 못 찾아 끝까지 기다렸다
    [InlineData("u@web:~/repo (main)$ make\nERROR x\nu@web:~/repo (main *)$\nu@web:~/repo (main *)$")]            // Enter 만 친 줄은 명령이 아니다
    [InlineData("u@web:~$ make\nERROR x\nroot@db:~# cat log\nok\nu@web:~$")]                                      // 출력에 섞인 다른 호스트의 프롬프트
    [InlineData("PS C:\\work> npm ci\nERROR x\nPS C:\\work>")]
    public void 마지막_명령의_출력은_그대로_찾는다(string screen) =>
        Assert.True(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    [Fact]
    public void 지금_프롬프트_줄의_패턴도_그대로_찾는다() =>
        Assert.True(McpHelpers.AlreadyPresentAtPrompt("u@web:~/repo (main)$ touch a\nu@web:~/repo (main *)$", "$ ", false, atPrompt: true));
}
