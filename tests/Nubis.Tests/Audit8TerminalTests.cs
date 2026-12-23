using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8차 터미널 수정: 종료 안내 순서 · 크기 0 맞춤 방지 · 최소화 흐름 제어 · Ctrl+C · 렌더러 멈춤 유예 · OSC 7 제한</summary>
public class Audit8TerminalTests
{
    private static string Html()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RemoteClient", "wwwroot", "terminal.html"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "RemoteClient", "wwwroot", "terminal.html"));
    }

    [Fact]
    public async Task 로컬_터미널은_읽기가_끝난_뒤_종료를_알리고_멈추지_않는다()
    {
        // 헤드리스 테스트 환경의 ConPTY 는 화면 글자를 안 내보내는 경우가 있어 내용은 확인하지 않는다 —
        // Output 전달이 진행 중일 때 Exited 가 먼저 오지 않고(읽기 스레드 종료 대기), 끝나서 Exited 가 오는지만 본다
        var inHandler = 0;
        var atExit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pty = new PseudoConsoleProcess();
        pty.Output += _ =>
        {
            Interlocked.Increment(ref inHandler);
            System.Threading.Thread.Sleep(100);   // 화면이 느려 출력 전달이 늦는 상황
            Interlocked.Decrement(ref inHandler);
        };
        pty.Exited += _ => atExit.TrySetResult(Volatile.Read(ref inHandler));
        pty.Start("cmd.exe /c exit", Environment.CurrentDirectory, 80, 24);
        var done = await Task.WhenAny(atExit.Task, Task.Delay(20000));
        Assert.Same(atExit.Task, done);
        Assert.Equal(0, await atExit.Task);   // 종료 알림 시점에 출력 전달이 진행 중이 아님
    }

    [Theory]
    [InlineData(true, WindowState.Normal, true)]
    [InlineData(true, WindowState.Maximized, true)]
    [InlineData(true, WindowState.Minimized, false)]   // 최소화 중엔 IsVisible 이 true 여도 숨은 탭 기준
    [InlineData(false, WindowState.Normal, false)]
    [InlineData(true, null, true)]                       // 아직 창에 안 붙음
    public void 최소화된_창은_보이지_않는_것으로_본다(bool isVisible, WindowState? state, bool expected) =>
        Assert.Equal(expected, XtermView.EffectiveVisible(isVisible, state));

    [Fact]
    public void 렌더러_멈춤은_8초_유예_뒤에_복구한다() =>
        Assert.Equal(TimeSpan.FromSeconds(8), XtermView.UnresponsiveGrace);

    [Fact]
    public void 터미널_페이지는_영역이_너무_작으면_크기를_맞추지_않는다()
    {
        var html = Html();
        Assert.Contains("el.clientWidth < 40 || el.clientHeight < 20", html);
        Assert.DoesNotContain("fit.fit(); } catch (e) { }\n  new ResizeObserver", html);
        // fit.fit() 호출은 safeFit 안의 한 곳뿐
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, @"fit\.fit\(\)"));
    }

    [Fact]
    public void 선택_즉시_복사가_켜져_있으면_Ctrl_C_는_인터럽트로_보낸다() =>
        Assert.Contains("ev.code === 'KeyC' && !copyOnSelect && term.hasSelection()", Html());

    [Fact]
    public void OSC7_값은_4096자_제한과_초당_4회_제한을_둔다()
    {
        var html = Html();
        Assert.Contains("data.length > 4096", html);
        Assert.Contains("250", html);
        Assert.Contains("osc7Pending", html);
    }
}
