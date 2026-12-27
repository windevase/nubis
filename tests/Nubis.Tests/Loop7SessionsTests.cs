using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프7 sess7: 끝남 판정과 자동 승인 판정 나누기 · "[user@host:경로]$" · 세 자리 터미널 번호</summary>
public class Loop7SessionsTests
{
    // ---------- f-01: 호스트를 읽지 못하는 프롬프트도 명령이 끝난 것은 안다 ----------

    [Theory]
    [InlineData("root@web(prod):~# ")]
    [InlineData("[root@web(prod) ~]# ")]
    [InlineData("oracle@db1[ORCL]:/u01$ ")]
    [InlineData("u@web[prod]:~$ ")]
    [InlineData("root@(none):/# ")]
    [InlineData("[u@web:8080 app]$ ")]
    [InlineData("[postgres@localhost:5432 mydb]# ")]
    public void 호스트를_읽지_못해도_끝난_것은_알고_자동_승인은_하지_않는다(string prompt)
    {
        Assert.True(McpHelpers.RunningCommandFromKnownPrompt(prompt + "sleep 5\nout"));   // 프롬프트가 돌아오기를 기다린다
        Assert.True(TerminalCwd.IsPromptLine(prompt + "sleep 5\nout\n" + prompt));
        Assert.Null(TerminalCwd.PromptHost(prompt));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(prompt));
    }

    /// <summary>명령을 친 줄로 알아보는 프롬프트는 돌아왔을 때도 알아봐야 한다 — 어긋나면 wait_for_output 이 제한 시간까지 기다린다</summary>
    [Fact]
    public void 기다리기_시작하는_프롬프트는_끝난_것도_알아본다()
    {
        string[] hosts = ["web", "web.corp.local", "10.0.0.5", "web(prod)", "web[prod]", "(none)", "db1:ORCL", "db1:5432", "web:123", "web:"];
        string[] folders = ["~", "/", "/etc", "~/x", "app", "~/my dir", "~/x (main)"];
        var shapes = from h in hosts from f in folders from e in "$#" from pre in new[] { "", "(venv) " }
                     from line in new[] { $"{pre}u@{h}:{f}{e}", $"{pre}[u@{h} {f}]{e}", $"{pre}[u@{h}:{f}]{e}" }
                     select line;
        Assert.DoesNotContain(shapes, p => McpHelpers.HasPromptCommandLine(p + " sleep 5") && !TerminalCwd.IsPromptLine(p + " "));
    }

    [Theory]
    [InlineData("")]
    [InlineData("root@web(prod):~# \n")]
    [InlineData("root@web(prod):~# sleep 5")]
    [InlineData("[u@web:~]$ sleep 5")]
    [InlineData("mysql> ")]
    public void 프롬프트로_돌아오지_않은_화면(string screen) => Assert.False(TerminalCwd.IsPromptLine(screen));

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>send_to_terminal: 자동 승인에는 어느 서버인지 읽히는 프롬프트만, 끝남 판정에는 모든 프롬프트를 넘긴다</summary>
    [Fact]
    public void 자동_승인에는_호스트가_읽히는_프롬프트만_넘긴다()
    {
        var app = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "RemoteClient");
        var tool = File.ReadAllText(Path.Combine(app, "Claude", "MainWindow.McpTerminal.cs"));
        Assert.Matches(@"var identifiedPrompt = await tab\.Session\.IsAtIdentifiedPromptAsync\(\);", tool);
        Assert.Matches(@"CanAutoApproveTerminalInput\([^;]*?\bidentifiedPrompt, t =>", tool);
        var ssh = File.ReadAllText(Path.Combine(app, "Sessions", "SshSessionView.Info.cs"));
        Assert.Matches(@"IsAtPromptAsync\(\) =>[^;]*TerminalCwd\.IsCommandDone\(", ssh);
        Assert.Matches(@"IsAtIdentifiedPromptAsync\(\) =>[^;]*TerminalCwd\.IsRemoteShellPrompt\(", ssh);
    }

    // ---------- f-02: "[user@host:경로]$" ----------

    [Theory]
    [InlineData("[u@web:~]$ ", "web")]
    [InlineData("[root@web:/etc]# ", "web")]
    [InlineData("(venv) [me@corp.local@web:~/my dir]$ ", "web")]
    public void 대괄호_안에_콜론과_경로가_있는_프롬프트(string prompt, string host)
    {
        Assert.True(TerminalCwd.IsRemoteShellPrompt(prompt));
        Assert.True(TerminalCwd.IsPromptLine(prompt));
        Assert.True(McpHelpers.RunningCommandFromKnownPrompt(prompt + "sleep 5; ls"));
        // 다른 서버에서 같은 모양이 보이면 다른 서버로 안다 (자동 승인하지 않는다)
        Assert.Null(TerminalCwd.OtherHost(prompt, host, true));
        Assert.Equal(host, TerminalCwd.OtherHost(prompt, "bastion", false));
        Assert.Equal(host, TerminalCwd.OtherHost(prompt, null, true));
    }

    [Theory]
    [InlineData("[root@db:/mydb]> ")]
    [InlineData("[postgres@db1:mydb]# ")]
    [InlineData("[postgres@db1:5432/mydb]# ")]
    [InlineData("[postgres@db1:~]=# ")]
    [InlineData("[postgres@[local:/tmp]]# ")]
    [InlineData("[u@web:~] $ ")]
    [InlineData("[u@web:~]$ ls [ab]$")]
    [InlineData("[u@web:~]$ echo #")]
    public void 대괄호_콜론_모양을_넓게_보지_않는다(string screen)
    {
        Assert.False(TerminalCwd.IsPromptLine(screen));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(screen));
    }

    // ---------- f-03: 터미널 번호가 세 자리 ----------

    [Theory]
    [InlineData("[u@web:100 app]$ ")]
    [InlineData("[root@web:999 app]# ")]
    public void 세_자리_터미널_번호는_DB_포트가_아니다(string prompt)
    {
        Assert.Equal("web", TerminalCwd.PromptHost(prompt));
        Assert.Equal("web", TerminalCwd.LeadingPrompt(prompt + "ls")?.Host);
        Assert.True(TerminalCwd.IsRemoteShellPrompt(prompt));
    }

    [Theory]
    [InlineData("[postgres@db1:5432 mydb]# ")]
    [InlineData("[postgres@db1:15432 mydb]# ")]
    [InlineData("[root@db1:3306 mydb]> ")]
    [InlineData("[root@db1:330 mydb]> ")]
    public void 포트가_붙은_DB_프롬프트는_여전히_자동_승인하지_않는다(string prompt)
    {
        Assert.Null(TerminalCwd.PromptHost(prompt));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(prompt));
    }
}
