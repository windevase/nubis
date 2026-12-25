using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

namespace Nubis.Tests;

public sealed class Audit17UiSessionsTests
{
    // ---------- U1: RdpSessionView.ClassifySessionEnd ----------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-2055)]
    [InlineData(unchecked((int)0x80004005))]
    [InlineData(int.MinValue)]
    public void U1_FatalError_AlwaysClassifiedAsErrorWithExactCode(int code)
    {
        var info = RdpSessionView.ClassifySessionEnd(code, fatal: true);

        Assert.True(info.IsFatal);
        Assert.False(info.IsNormal);
        Assert.False(info.IsAuthFailure);
        Assert.Equal(code, info.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void U1_NormalDisconnect_ClassifiedAsNormal(int code)
    {
        var info = RdpSessionView.ClassifySessionEnd(code, fatal: false);

        Assert.False(info.IsFatal);
        Assert.True(info.IsNormal);
        Assert.False(info.IsAuthFailure);
        Assert.Equal(code, info.Code);
    }

    [Theory]
    [InlineData(2055)]
    [InlineData(2567)]
    [InlineData(2823)]
    [InlineData(3335)]
    [InlineData(3591)]
    [InlineData(3847)]
    [InlineData(4615)]
    public void U1_AuthFailureDisconnect_ClassifiedAsAuthFailure(int code)
    {
        var info = RdpSessionView.ClassifySessionEnd(code, fatal: false);

        Assert.False(info.IsFatal);
        Assert.False(info.IsNormal);
        Assert.True(info.IsAuthFailure);
        Assert.Equal(code, info.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-2055)]
    public void U1_NonNormalNonAuthDisconnect_ClassifiedAsError(int code)
    {
        var info = RdpSessionView.ClassifySessionEnd(code, fatal: false);

        Assert.False(info.IsFatal);
        Assert.False(info.IsNormal);
        Assert.False(info.IsAuthFailure);
        Assert.Equal(code, info.Code);
    }

    // ---------- U2: RdpAxHost release & EventSink guards ----------

    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void U2_MarkReleased_WhenActive_SetsStaleDisconnectPending() => RunOnSta(() =>
    {
        using var host = new RdpAxHost();
        host.BeginSession();
        Assert.True(host.SessionActive);
        Assert.False(host.StaleDisconnectPending);

        host.MarkReleased();

        Assert.False(host.SessionActive);
        Assert.True(host.StaleDisconnectPending);
    });

    [Fact]
    public void U2_CancelSession_BeforeRelease_DoesNotSetStaleDisconnectPending() => RunOnSta(() =>
    {
        using var host = new RdpAxHost();
        host.BeginSession();
        host.CancelSession();

        host.MarkReleased();

        Assert.False(host.SessionActive);
        Assert.False(host.StaleDisconnectPending);
    });

    [Fact]
    public void U2_EventSink_IgnoresEventsWhenSessionInactive_AndClearsStaleOnDisconnect() => RunOnSta(() =>
    {
        using var host = new RdpAxHost();
        var sink = new RdpAxHost.EventSink(host);
        var events = new List<string>();
        host.Connecting += () => events.Add("Connecting");
        host.Connected += () => events.Add("Connected");
        host.LoginComplete += () => events.Add("LoginComplete");
        host.Disconnected += code => events.Add($"Disconnected:{code}");

        // 활성 세션 반납 후 stale 대기 상태 진입
        host.BeginSession();
        host.MarkReleased();
        Assert.True(host.StaleDisconnectPending);

        // 비활성 상태의 모든 이벤트는 무시되고, OnDisconnected 가 stale 대기를 해제한다
        sink.OnConnecting();
        sink.OnConnected();
        sink.OnLoginComplete();
        Assert.Empty(events);

        sink.OnDisconnected(2);
        Assert.Empty(events);
        Assert.False(host.StaleDisconnectPending);
    });

    [Fact]
    public void U2_EventSink_ForwardsEventsWhenSessionActive() => RunOnSta(() =>
    {
        using var host = new RdpAxHost();
        var sink = new RdpAxHost.EventSink(host);
        var events = new List<string>();
        host.Connecting += () => events.Add("Connecting");
        host.Connected += () => events.Add("Connected");
        host.LoginComplete += () => events.Add("LoginComplete");
        host.Disconnected += code => events.Add($"Disconnected:{code}");

        host.BeginSession();
        sink.OnConnecting();
        sink.OnConnected();
        sink.OnLoginComplete();
        sink.OnDisconnected(1);

        Assert.Equal(new[] { "Connecting", "Connected", "LoginComplete", "Disconnected:1" }, events);
        Assert.False(host.SessionActive);
    });

    // ---------- U3: SshSessionView.DispatchLatestStatus ----------

    [Fact]
    public void U3_DispatchLatestStatus_AlwaysDeliversCurrentStatus()
    {
        var statusLock = new object();
        var status = SessionStatus.Connecting;
        var closed = false;
        var received = new List<SessionStatus>();
        var queue = new List<Action>();

        void Enqueue() => queue.Add(() =>
            SshSessionView.DispatchLatestStatus(statusLock, () => closed, () => status, s => received.Add(s)));

        // Connecting -> Connected -> Disconnected 전환이 UI 콜백 실행 전에 모두 일어남
        Enqueue();
        lock (statusLock) status = SessionStatus.Connected;
        Enqueue();
        lock (statusLock) status = SessionStatus.Disconnected;
        Enqueue();

        foreach (var cb in queue) cb();

        Assert.Equal(new[] { SessionStatus.Disconnected, SessionStatus.Disconnected, SessionStatus.Disconnected }, received);
    }

    [Fact]
    public void U3_DispatchLatestStatus_SkipsWhenClosed()
    {
        var statusLock = new object();
        var status = SessionStatus.Disconnected;
        var closed = true;
        var called = false;

        SshSessionView.DispatchLatestStatus(statusLock, () => closed, () => status, _ => called = true);

        Assert.False(called);
    }

    // ---------- U4: SshSessionView.CanReconnect ----------

    [Theory]
    [InlineData(false, false, SessionStatus.Disconnected, true)]
    [InlineData(true, false, SessionStatus.Disconnected, false)]
    [InlineData(false, true, SessionStatus.Disconnected, false)]
    [InlineData(false, false, SessionStatus.Connecting, false)]
    [InlineData(false, false, SessionStatus.Connected, false)]
    public void U4_CanReconnect_RequiresNotClosedNotConnectingAndDisconnected(
        bool closed, bool connecting, SessionStatus status, bool expected)
    {
        Assert.Equal(expected, SshSessionView.CanReconnect(closed, connecting, status));
    }

    // ---------- U5: XtermView.RunWebInitGuardAsync ----------

    [Fact]
    public async Task U5_RunWebInitGuardAsync_CatchesSynchronousEnvThrow()
    {
        var failed = false;
        var expected = new InvalidOperationException("env create failed");

        var ex = await XtermView.RunWebInitGuardAsync(
            () => throw expected,
            () => false,
            () => failed = true);

        Assert.Same(expected, ex);
        Assert.True(failed);
    }

    [Fact]
    public async Task U5_RunWebInitGuardAsync_CatchesPostEnsureComException()
    {
        var failed = false;
        var expected = new COMException("navigate failed", unchecked((int)0x80004005));

        var ex = await XtermView.RunWebInitGuardAsync(
            async () =>
            {
                await Task.Yield();
                throw expected;
            },
            () => false,
            () => failed = true);

        Assert.Same(expected, ex);
        Assert.True(failed);
    }

    [Fact]
    public async Task U5_RunWebInitGuardAsync_SuppressesExceptionWhenClosed()
    {
        var failed = false;

        var ex = await XtermView.RunWebInitGuardAsync(
            () => throw new ObjectDisposedException("WebView2"),
            () => true,
            () => failed = true);

        Assert.Null(ex);
        Assert.False(failed);
    }

    [Fact]
    public async Task U5_RunWebInitGuardAsync_ReturnsNullOnSuccess()
    {
        var failed = false;
        var completed = false;

        var ex = await XtermView.RunWebInitGuardAsync(
            async () =>
            {
                await Task.Yield();
                completed = true;
            },
            () => false,
            () => failed = true);

        Assert.Null(ex);
        Assert.False(failed);
        Assert.True(completed);
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    public void U5_ShouldInitWeb_GuardsClosedFailedInitializingAndExistingCore(
        bool closed, bool failed, bool initializing, bool hasCore, bool expected)
    {
        Assert.Equal(expected, XtermView.ShouldInitWeb(closed, failed, initializing, hasCore));
    }
}
