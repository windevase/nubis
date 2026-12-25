using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 16 (UI · 세션 · RDP) —
/// UI-01: 호스트 대상 변경 판별 및 OS/배포판 캐시 초기화
/// UI-02: XtermView Post/ExecuteScript 예외 안전 래퍼 및 fallback
/// UI-03: KubeconfigImportDialog OkButton 이름 정합성
/// UI-04: ReconnectBatchAsync 순차 재연결 · 취소 시 즉시 중단 · 조건부 건너뛰기
/// </summary>
public class Audit16UiSessionsTests
{
    // ----- UI-01 -----

    [Fact]
    public void HasTargetChanged_ReturnsFalse_WhenOnlyAddressCaseDiffers()
    {
        var jump = Guid.NewGuid();
        var changed = MainWindow.HasTargetChanged(
            Protocol.Ssh, "web01.example.com", "1.2.3.4", true, 22, jump,
            Protocol.Ssh, "WEB01.EXAMPLE.COM", "1.2.3.4", true, 22, jump);

        Assert.False(changed);
    }

    [Theory]
    [InlineData(true, false, false, false, false, false)] // Protocol
    [InlineData(false, true, false, false, false, false)] // Address
    [InlineData(false, false, true, false, false, false)] // PublicIp
    [InlineData(false, false, false, true, false, false)] // UsePublicIp
    [InlineData(false, false, false, false, true, false)] // Port
    [InlineData(false, false, false, false, false, true)] // JumpHostId
    public void HasTargetChanged_DetectsEveryTargetField(
        bool proto, bool addr, bool pub, bool usePub, bool port, bool jump)
    {
        var j1 = Guid.NewGuid();
        var j2 = Guid.NewGuid();

        var changed = MainWindow.HasTargetChanged(
            Protocol.Ssh, "10.0.0.1", "203.0.113.1", false, 22, j1,
            proto ? Protocol.Rdp : Protocol.Ssh,
            addr ? "10.0.0.2" : "10.0.0.1",
            pub ? "203.0.113.2" : "203.0.113.1",
            usePub,
            port ? 2222 : 22,
            jump ? j2 : j1);

        Assert.True(changed);
    }

    [Fact]
    public void ResetDetectedOsOnTargetChange_ClearsDetectedFields_ForNonCloudHost()
    {
        var h = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.1",
            SshBannerOs = "ubuntu",
            OsDistro = "ubuntu",
            Os = "linux",
        };

        h.ResetDetectedOsOnTargetChange();

        Assert.Null(h.SshBannerOs);
        Assert.Null(h.OsDistro);
        Assert.Null(h.Os);
    }

    [Fact]
    public void ResetDetectedOsOnTargetChange_PreservesCloudOs_ForCloudHost()
    {
        var h = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.1",
            CloudProfileId = Guid.NewGuid(),
            CloudInstanceId = "i-1234567890",
            SshBannerOs = "debian",
            OsDistro = "debian",
            Os = "linux",
        };

        h.ResetDetectedOsOnTargetChange();

        Assert.Null(h.SshBannerOs);
        Assert.Null(h.OsDistro);
        Assert.Equal("linux", h.Os);
    }

    [Fact]
    public void SetGroupPublicIpOn_ResetsDetectedOs_OnlyWhenUsePublicIpChanges()
    {
        var changed = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.1",
            PublicIp = "203.0.113.10",
            UsePublicIp = false,
            SshBannerOs = "unix-sh",
            OsDistro = "ubuntu",
            Os = "linux",
        };
        var unchanged = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.2",
            PublicIp = "203.0.113.20",
            UsePublicIp = true,
            SshBannerOs = "unix-sh",
            OsDistro = "debian",
            Os = "linux",
        };

        var count = MainWindow.SetGroupPublicIpOn(new[] { changed, unchanged }, null, true);

        Assert.Equal(2, count);
        Assert.True(changed.UsePublicIp);
        Assert.Null(changed.SshBannerOs);
        Assert.Null(changed.OsDistro);
        Assert.Null(changed.Os);
        Assert.Equal("unix-sh", unchanged.SshBannerOs);
        Assert.Equal("debian", unchanged.OsDistro);
        Assert.Equal("linux", unchanged.Os);
    }

    [Fact]
    public void ShouldApplyBanner_RejectsJumpHostIdChange()
    {
        var jump1 = Guid.NewGuid();
        var jump2 = Guid.NewGuid();
        var h = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.10",
            Port = 22,
            JumpHostId = jump1,
        };
        var gen = SshServerOs.ProbeGeneration(h.Id);

        Assert.True(SshServerOs.ShouldApplyBanner(h, "10.0.0.10", 22, jump1, gen));

        h.JumpHostId = jump2;
        Assert.False(SshServerOs.ShouldApplyBanner(h, "10.0.0.10", 22, jump1, gen));
    }

    // ----- UI-02 -----

    [Fact]
    public void TryPostWebMessage_SwallowsExpectedInteropExceptions()
    {
        Assert.True(XtermView.TryPostWebMessage(() => { }));
        Assert.False(XtermView.TryPostWebMessage(() => throw new ObjectDisposedException("web")));
        Assert.False(XtermView.TryPostWebMessage(() => throw new InvalidOperationException("detached")));
        Assert.False(XtermView.TryPostWebMessage(() => throw new COMException("exited")));
        Assert.Throws<ArgumentException>(() => XtermView.TryPostWebMessage(() => throw new ArgumentException("boom")));
    }

    [Fact]
    public async Task SafeExecuteScriptStringAsync_DeserializesOrFallsBack()
    {
        var ok = await XtermView.SafeExecuteScriptStringAsync(
            () => Task.FromResult(JsonSerializer.Serialize("hello\nworld")),
            () => false,
            () => "fallback");
        Assert.Equal("hello\nworld", ok);

        var fromDisposed = await XtermView.SafeExecuteScriptStringAsync(
            () => Task.FromException<string>(new ObjectDisposedException("web")),
            () => false,
            () => "fallback-disposed");
        Assert.Equal("fallback-disposed", fromDisposed);

        var fromCom = await XtermView.SafeExecuteScriptStringAsync(
            () => Task.FromException<string>(new COMException("com")),
            () => false,
            () => "fallback-com");
        Assert.Equal("fallback-com", fromCom);

        var fromBadJson = await XtermView.SafeExecuteScriptStringAsync(
            () => Task.FromResult("{not-a-string"),
            () => false,
            () => "fallback-json");
        Assert.Equal("fallback-json", fromBadJson);

        var closed = await XtermView.SafeExecuteScriptStringAsync(
            () => Task.FromException<string>(new InvalidOperationException("closed")),
            () => true,
            () => "should-not-use");
        Assert.Equal("", closed);

        var noFallback = await XtermView.SafeExecuteScriptStringAsync(
            () => Task.FromException<string>(new InvalidOperationException("err")),
            () => false);
        Assert.Equal("", noFallback);
    }

    // ----- UI-03 -----

    [Fact]
    public void KubeconfigImportDialog_ReferencesExistingOkButton()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var xaml = File.ReadAllText(Path.Combine(repoRoot, "RemoteClient", "Dialogs", "KubeconfigImportDialog.xaml"));
        var cs = File.ReadAllText(Path.Combine(repoRoot, "RemoteClient", "Dialogs", "KubeconfigImportDialog.xaml.cs"));

        Assert.Contains("x:Name=\"OkButton\"", xaml);
        Assert.Contains("OkButton.IsEnabled = !loading;", cs);
        Assert.DoesNotContain("FindName(\"OkBtn\")", cs);
    }

    // ----- UI-04 -----

    private sealed class FakeSessionView : ISessionView
    {
        public Func<Task>? OnReconnectPrompt { get; init; }
        public bool LastConnectCancelled { get; set; }
        public int Calls { get; private set; }

        public event Action<SessionStatus>? StatusChanged { add { } remove { } }
        public void FocusSession() { }
        public void CloseSession() { }
        public Task<string?> ReadTerminalAsync(int lines) => Task.FromResult<string?>(null);
        public Task<string?> GetSelectionAsync() => Task.FromResult<string?>(null);
        public bool SendText(string text) => false;
        public void Reconnect() { }

        public async Task ReconnectPromptAsync()
        {
            Calls++;
            if (OnReconnectPrompt != null) await OnReconnectPrompt();
        }
    }

    [Fact]
    public async Task ReconnectBatchAsync_StopsAfterFirstCancelledSession()
    {
        var order = new List<int>();
        var s1 = new FakeSessionView { OnReconnectPrompt = () => { order.Add(1); return Task.CompletedTask; } };
        var s2 = new FakeSessionView
        {
            OnReconnectPrompt = () => { order.Add(2); return Task.CompletedTask; },
            LastConnectCancelled = true,
        };
        var s3 = new FakeSessionView { OnReconnectPrompt = () => { order.Add(3); return Task.CompletedTask; } };

        await MainWindow.ReconnectBatchAsync(new ISessionView[] { s1, s2, s3 });

        Assert.Equal(new[] { 1, 2 }, order);
        Assert.Equal(1, s1.Calls);
        Assert.Equal(1, s2.Calls);
        Assert.Equal(0, s3.Calls);
    }

    [Fact]
    public async Task ReconnectBatchAsync_AwaitsSequentially_AndSkipsFilteredSessions()
    {
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var s1 = new FakeSessionView
        {
            OnReconnectPrompt = async () =>
            {
                order.Add("s1-start");
                await firstDone.Task;
                order.Add("s1-end");
            },
        };
        var s2 = new FakeSessionView { OnReconnectPrompt = () => { order.Add("s2"); return Task.CompletedTask; } };
        var s3 = new FakeSessionView { OnReconnectPrompt = () => { order.Add("s3"); return Task.CompletedTask; } };

        var batch = MainWindow.ReconnectBatchAsync(new ISessionView[] { s1, s2, s3 }, i => i != 1);

        Assert.Equal(new[] { "s1-start" }, order);
        Assert.False(batch.IsCompleted);

        firstDone.SetResult();
        await batch;

        Assert.Equal(new[] { "s1-start", "s1-end", "s3" }, order);
        Assert.Equal(1, s1.Calls);
        Assert.Equal(0, s2.Calls);
        Assert.Equal(1, s3.Calls);
    }
}
