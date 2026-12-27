using System;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프8 sess8: PowerShell 프롬프트의 끝남 판정 · 치다 만 줄을 프롬프트로 보지 않기</summary>
public class Loop8SessionsTests
{
    // ---------- f-01: 기본 셸이 PowerShell 인 Windows OpenSSH ----------

    [Theory]
    [InlineData(@"PS C:\Users\me> ")]
    [InlineData(@"PS C:\Program Files (x86)> ")]
    [InlineData(@"PS \\srv\share\x> ")]
    [InlineData(@"PS Microsoft::\\srv\share> ")]
    [InlineData(@"(venv) PS C:\work> ")]
    [InlineData(@"(base) PS D:\> ")]
    public void PowerShell_프롬프트로_돌아오면_끝난_것을_안다(string prompt)
    {
        var running = prompt + "ping -n 20 x\nReply from x";
        Assert.True(McpHelpers.RunningCommandFromKnownPrompt(running));   // 프롬프트가 돌아오기를 기다린다
        Assert.False(TerminalCwd.IsCommandDone(running));
        Assert.False(TerminalCwd.IsCommandDone(running + "\n"));
        Assert.True(TerminalCwd.IsCommandDone(running + "\n" + prompt));
        // 끝남 판정에만 쓴다: 읽기 전용 자동 승인(sh 문법 기준)은 켜지지 않는다
        Assert.False(TerminalCwd.IsRemoteShellPrompt(running + "\n" + prompt));
        Assert.False(TerminalCwd.IsPromptLine(prompt));
    }

    [Theory]
    [InlineData(@"PS C:\Users\me> dir")]
    [InlineData(@"PS C:\Users\me> dir > ")]
    [InlineData("PS C:\\Users\\me> \n")]
    [InlineData(">> ")]
    [InlineData(@"C:\Users\me>")]
    [InlineData("mysql> ")]
    public void PowerShell_프롬프트가_아닌_화면(string screen) => Assert.False(TerminalCwd.IsCommandDone(screen));

    /// <summary>자동 승인 조건이 거짓이면 설정을 켜고 읽기 전용 명령이어도 승인 창으로 간다</summary>
    [Fact]
    public void PowerShell_프롬프트에서는_자동_승인하지_않는다()
    {
        bool Auto(string screen) => McpHelpers.CanAutoApproveTerminalInput(true, "hostname", true, TerminalCwd.IsRemoteShellPrompt(screen),
            _ => true, localTerminal: false, windowsHost: false, mustAsk: false);
        Assert.True(Auto("u@web:~$ "));
        Assert.True(TerminalCwd.IsCommandDone(@"PS C:\Users\me> "));
        Assert.False(Auto(@"PS C:\Users\me> "));
        Assert.False(Auto(@"(venv) PS C:\Users\me> "));
    }

    // ---------- f-02: 끝 글자가 > · % 인 셸에 치다 만 줄 ----------

    [Theory]
    [InlineData("u@web:~> ", "grep foo$")]
    [InlineData("u@web:~% ", "grep foo$")]
    [InlineData("u@fbsd:~ % ", "echo #")]
    [InlineData("u@web:~/x ❯ ", "grep foo$")]
    [InlineData("u@web:~ ➜ ", "grep foo$")]
    [InlineData("u@web:~ λ ", "grep foo$")]
    [InlineData("u@web:~ » ", "grep foo$")]
    public void 치다_만_줄은_프롬프트가_아니다(string prompt, string typed)
    {
        Assert.False(TerminalCwd.IsPromptLine(prompt + typed));
        Assert.False(TerminalCwd.IsCommandDone(prompt + typed));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(prompt + typed));
    }

    [Theory]
    [InlineData("u@web:~$ ")]
    [InlineData("root@web:/a>b# ")]
    [InlineData("u@web:~/50%$ ")]
    [InlineData("u@web:~/my dir (main) $ ")]
    [InlineData("root@web(prod):/srv# ")]
    public void 빈_프롬프트는_그대로_알아본다(string prompt) => Assert.True(TerminalCwd.IsCommandDone("out\n" + prompt));
}
