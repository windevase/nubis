using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프9 sess9: 괄호 안의 "% " 가 든 git 꼬리 · 드라이브 · 공급자 경로의 PowerShell 프롬프트</summary>
public class Loop9SessionsTests
{
    // ---------- f-01: 옛 git 의 "(main % u=)" ----------

    [Theory]
    [InlineData("u@web:~/repo (main % u=)$ ")]
    [InlineData("u@web:~/repo (main *% u+1)$ ")]
    [InlineData("u@web:~/repo (main $% u=)$ ")]
    [InlineData("u@web:~/repo (main $ u=)$ ")]
    [InlineData("u@web:~/repo [main % u=] $ ")]
    [InlineData("(venv) root@web:/srv/repo (main % u=)# ")]
    public void 괄호_안의_끝_글자는_치다_만_줄로_보지_않는다(string prompt)
    {
        Assert.True(TerminalCwd.IsCommandDone("u@web:~$ cd repo\n" + prompt));
        // 자동 승인은 그대로 승인 창으로 간다 (호스트를 읽지 못하는 모양)
        Assert.False(TerminalCwd.IsRemoteShellPrompt(prompt));
    }

    [Theory]
    [InlineData("u@web:~> echo (a) $")]
    [InlineData("u@web:~> echo a)$")]
    [InlineData("u@web:~% echo (a % b)$")]
    [InlineData("u@web:~> echo [a > b]$")]
    [InlineData("u@web:~/repo (main % u=)> grep foo$")]
    [InlineData("u@web:~/repo (main % u=)$ echo #")]
    [InlineData("u@web:~/repo (main % u=$")]
    [InlineData("u@web:~/repo (a  b)$")]
    public void 괄호_밖의_끝_글자_뒤는_치다_만_줄이다(string line) => Assert.False(TerminalCwd.IsCommandDone(line));

    // ---------- f-02: 드라이브 · 공급자 경로 ----------

    [Theory]
    [InlineData(@"PS HKLM:\> ")]
    [InlineData(@"PS HKLM:\SOFTWARE\Microsoft> ")]
    [InlineData(@"PS Cert:\LocalMachine> ")]
    [InlineData(@"(venv) PS Env:\> ")]
    [InlineData(@"PS my-drive2:\x> ")]
    [InlineData(@"PS Microsoft.PowerShell.Core\FileSystem::\\srv\share> ")]
    [InlineData(@"PS Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE> ")]
    public void 드라이브와_공급자_경로의_PowerShell_프롬프트(string prompt)
    {
        Assert.True(TerminalCwd.IsCommandDone("PS C:\\> cd x\n" + prompt));
        Assert.False(TerminalCwd.IsCommandDone(prompt + "dir"));
        Assert.False(TerminalCwd.IsCommandDone(prompt + "\n"));
        // 여기서 친 명령도 프롬프트가 돌아오기를 기다린다 (시작 판정과 끝 판정이 같은 모양)
        Assert.True(McpHelpers.RunningCommandFromKnownPrompt(prompt + "ping -n 20 x\nReply from x"));
        // 자동 승인은 켜지지 않는다
        Assert.False(TerminalCwd.IsRemoteShellPrompt(prompt));
        Assert.False(TerminalCwd.IsPromptLine(prompt));
    }

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>로컬 · Kubernetes 탭: 끝남 판정만 넓히고, 자동 승인에 넘기는 값은 전과 같은 좁은 판정이다</summary>
    [Fact]
    public void 로컬_탭은_끝남_판정만_넓힌다()
    {
        var sessions = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "RemoteClient", "Sessions");
        var local = File.ReadAllText(Path.Combine(sessions, "LocalTerminalView.cs"));
        Assert.Matches(@"IsAtPromptAsync\(\) =>[^;]*TerminalCwd\.IsPowerShellPromptLine\(", local);
        Assert.Matches(@"IsAtIdentifiedPromptAsync\(\) =>[^;]*TerminalCwd\.PowerShellCwdAtCursor\(", local);
        Assert.Contains("IsAtIdentifiedPromptAsync() => _term.IsAtIdentifiedPromptAsync()", File.ReadAllText(Path.Combine(sessions, "K8sSessionView.cs")));
    }
}
