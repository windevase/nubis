using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nubis;

// 앱 닫기 — 확인 창 · 세션 정리 · SFTP 편집 마지막 업로드와 서버 쓰기가 끝나길 기다리기
public partial class MainWindow
{
    /// <summary>앱을 닫을 때 SFTP 편집 마지막 업로드를 기다리는 최대 시간</summary>
    internal static readonly TimeSpan AppCloseFlushWait = TimeSpan.FromSeconds(10);
    /// <summary>앱을 닫을 때 서버의 원본에 쓰는 중인 것을 기다리는 최대 시간 — 지나면 그래도 끝낼지 묻는다 (로그오프 · 다시 시작에서는 묻지 못하고 끝낸다)</summary>
    internal static readonly TimeSpan ServerWriteWait = TimeSpan.FromMinutes(2);
    /// <summary>앱을 닫을 때 받아 연 SFTP 사본 삭제를 기다리는 최대 시간 (평소 / 로그오프·다시 시작)</summary>
    internal static readonly TimeSpan TempCleanupWait = TimeSpan.FromSeconds(2), TempCleanupWaitOnExit = TimeSpan.FromSeconds(1);
    /// <summary>지금 끝내면 서버 파일이 잘리는 쓰기들 (테스트만 바꿔 끼운다)</summary>
    internal ServerWriteGuard ServerWrites { get; init; } = ServerWriteGuard.App;
    private bool _appCloseWaiting, _appCloseDone, _sessionEnding;
    internal bool _restarting;

    /// <summary>닫기를 눌러 마지막 업로드를 기다리는 중 — 이때 다시 실행한 Nubis 는 넘기지 않고 끝나기를 기다렸다 시작한다</summary>
    internal bool IsClosingAfterUpload => _appCloseWaiting;

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_appCloseDone) return;   // 업로드 대기를 마치고 다시 닫는 중 — 확인 · 정리는 이미 했다
        if (_appCloseWaiting) { e.Cancel = true; return; }   // 대기 중에 닫기를 또 누름
        // 디바운스로 미뤄 둔 호스트 · 프로필 저장을 확인 창보다 먼저 쓴다 — Windows 종료 · 로그오프 때 확인 창에서 멈춘 채 강제 종료돼도 남게
        FlushPendingHostSave();
        // 재시작(App.Restart) 중에는 종료 확인 창을 띄우지 않고 정리(SaveWindowState·Flush·CloseSession·ShutdownClaude)만 실행한다.
        // Windows 로그오프 · 종료 중에도 — 이때 닫기는 취소할 수 없고, 확인 창에서 멈추면 정리 전에 강제 종료된다
        if (!_restarting && !_sessionEnding)
        {
            // 저장하지 않은 호스트 편집 (Windows 종료 · 로그오프 때는 묻지 않는다 — 확인 창에서 멈추면 강제 종료된다)
            if (!_sessionEnding && !ConfirmDiscardEditor()) { e.Cancel = true; return; }
            // SFTP 로 편집 중인 파일이 있으면 설정과 상관없이 묻는다 (닫은 뒤 저장분은 올라가지 않음) — 이 확인이 세션 확인을 대신한다
            if (ConfirmCloseWithSftpEdits(_tabs, closingApp: true) is { } ok)
            {
                if (!ok) { e.Cancel = true; return; }
            }
            // 로컬 PowerShell 은 세지 않고, 탭 닫기 확인을 끈 설정(ConfirmCloseTab)도 따른다. 클러스터 탭의 실행 중인 포트 포워딩도 알린다
            else if (SettingsStore.Current.ConfirmCloseTab &&
                CloseAppPrompt(LiveRemoteSessionCount(_tabs.Select(t => (t.Protocol, t.Status))),
                    _tabs.Select(t => t.View).OfType<K8sSessionView>().Sum(v => v.Forwards.Count(f => f.IsRunning))) is { } prompt &&
                Dialog.Show(this, prompt, "Nubis", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        SaveWindowState();
        FlushPendingHostSave();   // 디바운스로 미뤄 둔 호스트 · 프로필 저장을 닫기 전에 즉시 쓴다
        ShutdownSplitView();   // 나란히 보기 포커스 훅 해제 (MainWindow.SplitView.cs)
        Toast.Stop();
        // 닫기를 미룰 수 없으면 서버의 원본에 바로 쓰기를 새로 시작하지 못하게 한 뒤 닫는다 — 쓰는 도중에 프로세스가 끝나면 서버 파일이 잘린다
        var now = _sessionEnding || _restarting;
        if (now) ServerWrites.TryStop();
        foreach (var t in _tabs.ToList())
            try { _ = t.Session.CloseSessionAsync(); } catch { }
        // 편집 중이던 SFTP 의 마지막 업로드 — 방금 닫은 탭과, 앞서 닫았는데 아직 올리는 중인 탭
        var flushing = SftpPanel.PendingEditFlushes();
        ShutdownClaude();
        // 포트 포워딩을 멈추며 맡긴 kubectl 종료 · 임시 kubeconfig 삭제가 끝나기를 잠깐 기다린다 (백그라운드 정리가 끝나기 전에 앱이 끝나면 복호화한 파일이 남는다)
        try { K8sForward.WaitForPendingCleanups(2500); } catch { }
        // SFTP 로 받아 연 사본(sudo 로 읽은 파일 포함)의 삭제 — 끝나기 전에 프로세스가 끝나면 이 PC 에 남는다
        var tempCleanup = SftpPanel.PendingTempCleanupTask();
        // Windows 로그오프 · 종료 · 다시 시작에서는 닫기를 미룰 수 없다 (닫기를 막으면 강제 종료됨) — 삭제만 잠깐 기다린다
        if (now)
        {
            FinishServerWritesNow();
            try { tempCleanup?.Wait(TempCleanupWaitOnExit); } catch { }
            return;
        }
        // 올릴 편집이 없어도, 취소한 전송이 서버 파일의 원래 내용을 되돌리는 중일 수 있다
        var writing = flushing.Count == 0 && !ServerWrites.TryStop();
        if (flushing.Count == 0 && tempCleanup == null && !writing) return;
        // 정리 Task 는 백그라운드에서 돌고 UI 스레드를 막지 않는다 — 닫기를 잠시 미루고 끝나면(최대 10초) 다시 닫는다
        e.Cancel = true;
        _ = flushing.Count > 0 || writing ? WaitFlushThenCloseAsync(flushing) : WaitTempCleanupThenCloseAsync(tempCleanup!);
    }

    /// <summary>받아 연 SFTP 사본의 삭제를 짧게(최대 <see cref="TempCleanupWait"/>) 기다린 뒤 닫는다 — 알림 없이</summary>
    private async Task WaitTempCleanupThenCloseAsync(Task cleanup)
    {
        _appCloseWaiting = true;
        try
        {
            IsEnabled = false;
            await WaitForFlushAsync([cleanup], TempCleanupWait);
            await Task.Yield();   // 이미 끝난 Task 면 여기까지 동기로 온다 — 닫는 처리(Closing) 안에서 Close 를 다시 부르지 않게
        }
        catch { }
        finally
        {
            _appCloseDone = true;
            Close();
        }
    }

    private async Task WaitFlushThenCloseAsync(List<Task> flushing)
    {
        _appCloseWaiting = true;
        try
        {
            IsEnabled = false;   // 기다리는 동안 새 작업을 시작하지 못하게
            var done = false;
            var gaveUp = false;
            try
            {
                var flush = WaitForFlushAsync(flushing, AppCloseFlushWait);
                // 보통은 곧 끝난다 — 오래 걸릴 때만 알린다
                if (await Task.WhenAny(flush, Task.Delay(500)) != flush) ShowClosingNotice(L.T("SFTP 로 편집한 파일을 서버에 올리는 중입니다…"));
                done = await flush;
                // 여기서 끝나면 서버 파일이 잘리는 쓰기는 끝까지 기다린다 (새로 시작하는 것은 막는다 — 그 편집은 패널이 못 올렸다고 알린다)
                gaveUp = !await FinishServerWritesAsync();
                if (!done && !gaveUp) done = await WaitForFlushAsync(flushing, TimeSpan.FromSeconds(3));   // 쓰기가 막 끝난 편집의 마무리
            }
            catch { }
            // 업로드 실패는 SFTP 패널이 알림 창으로 알린다 — 그 창을 사용자가 닫기 전에 주 창을 닫으면 알림이 함께 사라진다
            await Task.Delay(150);
            while (OwnedWindows.OfType<MessageDialog>().Any()) await Task.Delay(200);
            // 실패 창을 읽는 동안 10초가 지났어도 그 사이 나머지가 끝났으면 시간 초과로 알리지 않는다
            done = done || flushing.All(t => t.IsCompleted);
            if (!done && !gaveUp)
                Dialog.Show(this, L.T("SFTP 로 편집한 파일을 시간 안에 서버에 올리지 못했습니다. 편집한 파일은 이 PC 의 임시 폴더에 7일 동안 남아 있습니다."),
                    L.T("편집 업로드"), MessageBoxButton.OK, MessageBoxImage.Warning,
                    SftpPanel.EditTempRoot);
            if (SftpPanel.PendingTempCleanupTask() is { } cleanup) await WaitForFlushAsync([cleanup], TempCleanupWait);
        }
        catch { }
        finally
        {
            // 무엇이 실패해도 닫기는 끝낸다 — 창이 비활성인 채 닫기만 막히는 상태로 남지 않게
            _appCloseDone = true;
            Close();
        }
    }

    /// <summary>
    /// 새 서버 쓰기를 막고, 하던 쓰기(원본에 바로 덮어쓰기 · 되돌리기)가 끝나길 기다린다. <see cref="ServerWriteWait"/> 마다 그래도 끝낼지 묻는다.
    /// true = 모두 끝남, false = 사용자가 잘린 채 남을 수 있음을 알고도 끝내기로 함
    /// </summary>
    private async Task<bool> FinishServerWritesAsync()
    {
        var guard = ServerWrites;
        if (guard.TryStop()) return true;
        ShowClosingNotice(L.T("서버의 파일에 쓰는 중입니다. 지금 끝내면 파일이 잘리므로 끝날 때까지 기다립니다…"));
        while (!await WaitForFlushAsync([guard.WhenIdleAsync()], ServerWriteWait))
        {
            var answer = Dialog.Show(this, L.T("서버의 파일에 쓰는 일이 끝나지 않습니다. 지금 끝내면 아래 파일이 잘린 채 서버에 남을 수 있습니다.\n\n그래도 Nubis 를 닫을까요? (아니요를 누르면 더 기다립니다)"),
                L.T("편집 업로드"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                string.Join("\n", guard.Writing) + "\n\n" + L.F("이 PC 에서 편집한 사본: {0}", SftpPanel.EditTempRoot));
            if (answer == MessageBoxResult.Yes) return guard.TryStop();
        }
        return true;
    }

    /// <summary>
    /// 닫기를 미룰 수 없을 때(Windows 로그오프 · 종료, 다시 시작): 서버 파일이 잘리는 쓰기를 새로 시작하지 못하게 하고, 하던 것은 UI 스레드를 붙잡고 기다린다.
    /// 그동안 Windows 는 종료 화면에 이유를 보이고, 사용자가 원하면 강제로 끝낼 수 있다
    /// </summary>
    private void FinishServerWritesNow()
    {
        var guard = ServerWrites;
        // 로그오프 때는 없던 파일을 새로 올리는 것까지 기다리지 않는다 — 잃는 원래 내용이 없다
        if (guard.StopAndWait(TimeSpan.Zero, _sessionEnding)) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        try
        {
            if (hwnd != IntPtr.Zero) ShutdownBlockReasonCreate(hwnd, L.T("서버의 파일에 쓰는 중입니다. 지금 끝내면 파일이 잘립니다."));
            guard.StopAndWait(ServerWriteWait, _sessionEnding);
        }
        catch { }
        finally
        {
            try { if (hwnd != IntPtr.Zero) ShutdownBlockReasonDestroy(hwnd); } catch { }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string reason);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

    private TextBlock? _closingNotice;

    /// <summary>닫기를 기다리는 동안의 안내. 토스트(새 창)를 쓰지 않고(<see cref="Toast.Stop"/>) 터미널 · RDP 에 가려지지 않는 제목 표시줄 위에 그린다</summary>
    private void ShowClosingNotice(string text)
    {
        if (_closingNotice != null) { _closingNotice.Text = text; return; }
        _closingNotice = new TextBlock { Text = text, Foreground = (Brush)FindResource("Text"), VerticalAlignment = VerticalAlignment.Center };
        var box = new Border
        {
            Background = (Brush)FindResource("OverlayRaisedBg"), BorderBrush = (Brush)FindResource("StrokeStrong"), BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)FindResource("RadiusLg"), Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _closingNotice,
        };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_closingNotice, System.Windows.Automation.AutomationLiveSetting.Polite);
        Panel.SetZIndex(box, 1);
        RootGrid.Children.Add(box);   // 0행 = 제목 표시줄
    }

    /// <summary>tasks 가 모두 끝나길 최대 max 기다린다. 다 끝났으면 true (실패한 Task 도 끝난 것으로 본다), 시간이 지났으면 false</summary>
    internal static async Task<bool> WaitForFlushAsync(IEnumerable<Task> tasks, TimeSpan max)
    {
        var all = Task.WhenAll(tasks);
        var winner = await Task.WhenAny(all, Task.Delay(max));
        return ReferenceEquals(winner, all);
    }
}
