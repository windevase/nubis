using System;
using System.Reflection;
using System.Text;
using Nubis;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit13 Sessions: 대체 화면·빈 커서 줄 프롬프트 감지 및 SshClient.DisposeClient 정리 검증</summary>
public class Audit13SessionsTests
{
    [Fact]
    public void XtermView_ReadPendingPromptLines_PreservesTrailingEmptyCursorLine()
    {
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(), new StringBuilder(), 8));

        // 출력 후 줄바꿈으로 끝난 화면(빈 커서 줄)은 끝의 "\n" 을 지우지 않는다
        var pending = new StringBuilder("echo ok\r\n");
        var outBuf = new StringBuilder("\x1b[32mroot@db:~#\x1b[0m\r\n");
        var screen = XtermView.ReadPendingPromptLines(pending, outBuf, 4);
        Assert.Equal("echo ok\nroot@db:~#\n", screen);
        Assert.False(TerminalCwd.CursorLineHasText(screen));

        // 커서 줄에 프롬프트가 남아 있는 활성 프롬프트
        var active = XtermView.ReadPendingPromptLines(
            new StringBuilder("ok\r\n"),
            new StringBuilder("\x1b[32mubuntu@web01:~/app$\x1b[0m "),
            4);
        Assert.Equal("ok\nubuntu@web01:~/app$ ", active);
        Assert.True(TerminalCwd.CursorLineHasText(active));
    }

    [Theory]
    [InlineData("\x1b[?1049h", true)]
    [InlineData("\x1b[?1049hvim content\x1b[?1049l", false)]
    [InlineData("\x1b[?1047h", true)]
    [InlineData("\x1b[?1047hless output\x1b[?1047l", false)]
    [InlineData("\x1b[?47h", true)]
    [InlineData("\x1b[?47htop output\x1b[?47l", false)]
    [InlineData("\x1b[?1049h\x1b[?1049l\x1b[?47h", true)]
    [InlineData("plain text", false)]
    public void XtermView_IsPendingAlternateScreen_DetectsLastSwitch(string raw, bool expected)
    {
        var actual = XtermView.IsPendingAlternateScreen(new StringBuilder(raw), new StringBuilder());
        Assert.Equal(expected, actual);

        if (expected)
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(raw), new StringBuilder("ubuntu@web:~$"), 8));
    }

    [Fact]
    public void XtermView_IsPendingAlternateScreen_HandlesBoundaryAcrossBuffers()
    {
        // "\x1b[?1049h" 가 pending / outBuf 경계에 걸쳐 있어도 감지한다
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?10"), new StringBuilder("49h")));
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?1049h\x1b[?10"), new StringBuilder("49l")));
        Assert.True(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?4"), new StringBuilder("7h")));
        Assert.False(XtermView.IsPendingAlternateScreen(new StringBuilder("\x1b[?47h\x1b[?4"), new StringBuilder("7l")));
    }

    [Fact]
    public void XtermView_ReadPendingPromptLines_ClampsLinesAndStripsAnsi()
    {
        var outBuf = new StringBuilder("l1\r\nl2\r\nl3\r\n\x1b]0;title\x07l4");
        Assert.Equal("l4", XtermView.ReadPendingPromptLines(new StringBuilder(), outBuf, 0));
        Assert.Equal("l3\nl4", XtermView.ReadPendingPromptLines(new StringBuilder(), outBuf, 2));
        Assert.Equal("l1\nl2\nl3\nl4", XtermView.ReadPendingPromptLines(new StringBuilder(), outBuf, 999));
    }

    [Fact]
    public void TerminalCwd_IsRemoteShellPrompt_RequiresPromptOnCursorLine()
    {
        Assert.True(TerminalCwd.IsRemoteShellPrompt("ubuntu@web01:~$"));
        Assert.True(TerminalCwd.IsRemoteShellPrompt("(venv) [root@db app]#"));
        Assert.True(TerminalCwd.IsRemoteShellPrompt("out\nroot@db:/etc# "));

        // 출력에 프롬프트 문자열이 섞여 있어도 빈 커서 줄이면 false
        Assert.False(TerminalCwd.IsRemoteShellPrompt("ubuntu@web01:~$\n"));
        Assert.False(TerminalCwd.IsRemoteShellPrompt("[root@db app]#\r\n"));
        Assert.False(TerminalCwd.IsRemoteShellPrompt(""));
        Assert.False(TerminalCwd.IsRemoteShellPrompt("running command..."));
    }

    [Fact]
    public void TerminalCwd_PowerShellCwdAtCursor_RequiresPromptOnCursorLine()
    {
        Assert.Equal(@"C:\Users\me", TerminalCwd.PowerShellCwdAtCursor(@"PS C:\Users\me>"));
        Assert.Equal(@"D:\src\nubis", TerminalCwd.PowerShellCwdAtCursor("ok\nPS D:\\src\\nubis> "));

        Assert.Null(TerminalCwd.PowerShellCwdAtCursor("PS C:\\Users\\me>\n"));
        Assert.Null(TerminalCwd.PowerShellCwdAtCursor("PS C:\\Users\\me>\r\n"));
        Assert.Null(TerminalCwd.PowerShellCwdAtCursor(""));
        Assert.Null(TerminalCwd.PowerShellCwdAtCursor("Get-Process"));
    }

    [Fact]
    public void SshSessionView_MatchingLoginPromptHost_RequiresCursorLineText()
    {
        Assert.Equal("web01", SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$", "ubuntu"));
        Assert.Equal("db01", SshSessionView.MatchingLoginPromptHost("[ubuntu@db01 ~]$", "ubuntu"));

        // 빈 커서 줄(명령 출력 뒤)은 로그인 프롬프트로 오탐하지 않는다
        Assert.Null(SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$\n", "ubuntu"));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("[ubuntu@db01 ~]$\r\n", "ubuntu"));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("root@web01:/#", "ubuntu"));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$", null));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$", ""));
    }

    [Fact]
    public void SshSessionView_DisposeSshConnection_DisposesOwnedConnectionInfoIdempotently()
    {
        // null 인자는 예외 없이 무시
        SshSessionView.DisposeSshConnection(null, null, null);

        var host = new HostEntry { Address = "127.0.0.1", Port = 22, Username = "user", Password = "pw" };
        var ci = SshAuth.Build(host, "user", "pw");
        var owned = Assert.IsType<SshAuth.OwnedConnectionInfo>(ci);
        var disposedFlag = typeof(SshAuth.OwnedConnectionInfo).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(disposedFlag);
        Assert.Equal(0, (int)disposedFlag!.GetValue(owned)!);

        var client = new SshClient(ci);
        SshSessionView.DisposeSshConnection(null, client, null);
        Assert.Equal(1, (int)disposedFlag.GetValue(owned)!);

        // 재호출(멱등) 시에도 예외 없이 상태 유지
        SshSessionView.DisposeSshConnection(null, client, null);
        Assert.Equal(1, (int)disposedFlag.GetValue(owned)!);
    }
}
