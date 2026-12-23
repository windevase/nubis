using System;
using System.Threading.Tasks;
using System.Windows;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit8TabsTests
{
    // ---- 빠른 접속 포트: 전각 숫자는 포트가 아니다 ----

    [Theory]
    [InlineData("host:２２")]      // 전각 숫자 — \d 는 받아서 int.Parse 가 예외를 냈다
    [InlineData("host:٢٢")]       // 아랍-인도 숫자
    public void QuickRegex_RejectsNonAsciiDigitPort(string text) =>
        Assert.DoesNotMatch(MainWindow.QuickRegex, text);

    [Theory]
    [InlineData("host:22", 22)]
    [InlineData("ssh root@10.0.0.1:2222", 2222)]
    [InlineData("rdp host:3389", 3389)]
    [InlineData("host", null)]
    public void ParseQuickPort_ReadsAsciiPort(string text, int? expected)
    {
        var m = MainWindow.QuickRegex.Match(text);
        Assert.True(m.Success);
        Assert.Equal(expected, MainWindow.ParseQuickPort(m));
    }

    [Fact]
    public void ParseQuickPort_OutOfRange_StillParsesAndMakeQuickHostFallsBack()
    {
        var m = MainWindow.QuickRegex.Match("host:99999");
        Assert.Equal(99999, MainWindow.ParseQuickPort(m));
        Assert.Equal(HostEntry.PreferredPort(Protocol.Ssh), MainWindow.MakeQuickHost(Protocol.Ssh, "host", "", 99999).Port);
    }

    // ---- 탭 닫기 확인 문구 ----

    [Fact]
    public void CloseTabsPrompt_NothingToWarn_IsNull()
    {
        Assert.Null(MainWindow.CloseTabsPrompt(1, "a", 0, 0));
        Assert.Null(MainWindow.CloseTabsPrompt(3, "a", 0, 0));
    }

    [Fact]
    public void CloseTabsPrompt_KeepsExistingSessionMessages()
    {
        Assert.Equal(L.F("'{0}' 연결을 끊고 탭을 닫을까요?", "srv"), MainWindow.CloseTabsPrompt(1, "srv", 1, 0));
        Assert.Equal(L.F("연결 중인 세션 {0}개를 끊고 탭 {1}개를 닫을까요?", 2, 3), MainWindow.CloseTabsPrompt(3, "srv", 2, 0));
    }

    [Fact]
    public void CloseTabsPrompt_IncludesK8sForwards()
    {
        Assert.Equal(L.F("실행 중인 쿠버네티스 포트 포워딩 {0}개가 멈춥니다. 탭 {1}개를 닫을까요?", 2, 1), MainWindow.CloseTabsPrompt(1, "c", 0, 2));
        Assert.Equal(L.F("연결 중인 세션 {0}개가 끊기고 쿠버네티스 포트 포워딩 {1}개가 멈춥니다. 탭 {2}개를 닫을까요?", 1, 2, 2), MainWindow.CloseTabsPrompt(2, "c", 1, 2));
    }

    // ---- 앱 종료: 편집 업로드 정리 기다리기 ----

    [Fact]
    public async Task WaitForFlush_ReturnsTrue_WhenAllFinishInTime()
    {
        var tcs = new TaskCompletionSource();
        var wait = MainWindow.WaitForFlushAsync(new[] { tcs.Task, Task.CompletedTask }, TimeSpan.FromSeconds(5));
        Assert.False(wait.IsCompleted);
        tcs.SetResult();
        Assert.True(await wait);
    }

    [Fact]
    public async Task WaitForFlush_ReturnsFalse_OnTimeout() =>
        Assert.False(await MainWindow.WaitForFlushAsync(new[] { new TaskCompletionSource().Task }, TimeSpan.FromMilliseconds(50)));

    [Fact]
    public async Task WaitForFlush_FaultedTask_CountsAsFinishedAndDoesNotThrow() =>
        Assert.True(await MainWindow.WaitForFlushAsync(new[] { Task.FromException(new InvalidOperationException()) }, TimeSpan.FromSeconds(5)));

    [Fact]
    public async Task CloseSessionAsync_DefaultCallsCloseSession()
    {
        var v = new FakeView();
        ISessionView s = v;
        await s.CloseSessionAsync();
        Assert.Equal(1, v.Closed);
    }

    private sealed class FakeView : ISessionView
    {
        public int Closed;
        public event Action<SessionStatus>? StatusChanged { add { } remove { } }
        public void FocusSession() { }
        public void CloseSession() => Closed++;
        public Task<string?> ReadTerminalAsync(int lines) => Task.FromResult<string?>(null);
        public Task<string?> GetSelectionAsync() => Task.FromResult<string?>(null);
        public bool SendText(string text) => false;
        public void Reconnect() { }
    }

    // ---- 포트 포워딩 창 ----

    [Fact]
    public void ClampToArea_UsesTheGivenMonitorArea()
    {
        // 두 번째 모니터(주 모니터 오른쪽, 작업 영역 1920..3840 x 0..1040)
        var area = new Rect(1920, 0, 1920, 1040);
        Assert.Equal((3840 - 480 - 8, 1040 - 300 - 8), PortForwardWindow.ClampToArea(3700, 900, 480, 300, area));
        // 영역 안이면 그대로
        Assert.Equal((2000.0, 100.0), PortForwardWindow.ClampToArea(2000, 100, 480, 300, area));
        // 창이 영역보다 커도 위 · 왼쪽 가장자리 밖으로 나가지 않는다
        Assert.Equal((1920.0, 0.0), PortForwardWindow.ClampToArea(2000, 100, 5000, 5000, area));
    }

    [Fact]
    public void IsReopenClick_OnlySameViewWithinGuard()
    {
        Assert.True(PortForwardWindow.IsReopenClick(true, 1000, 1100));
        Assert.True(PortForwardWindow.IsReopenClick(true, 1000, 1500));   // 버튼을 오래 눌렀다 떼도 (600ms 안)
        Assert.False(PortForwardWindow.IsReopenClick(true, 1000, 1600));   // 600ms 이상
        Assert.False(PortForwardWindow.IsReopenClick(false, 1000, 1100));   // 다른 탭
        Assert.False(PortForwardWindow.IsReopenClick(true, 1000, 900));   // 시계가 되감김
    }
}
