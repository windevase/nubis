using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Nubis;

// 탭이 닫힐 때의 정리 — 마지막 편집 업로드 · 연결 · 임시 폴더
public partial class SftpPanel
{
    /// <summary>
    /// 탭이 닫힘. 돌려주는 Task 는 편집 자동 업로드(진행 중 + 저장했지만 아직 안 올린 것)를 마치고 SFTP 연결을 닫은 뒤 끝난다 —
    /// 터미널 연결 위의 SFTP 채널이면 부르는 쪽은 이 Task 가 끝난 뒤에 SSH 연결을 닫아야 마지막 업로드가 잘리지 않는다.
    /// </summary>
    public Task Close()
    {
        // 두 번 불려도(탭 닫기 + 창 닫기 등) 같은 정리를 기다리게 — 두 번째가 바로 끝나 SSH 연결을 먼저 닫지 않게
        if (_closeTask != null) return _closeTask;
        _closed = true;   // 지금 연결 중인 ClientCoreAsync 는 연결이 끝나면 스스로 닫는다
        // 여기서 예외가 나가면 부르는 쪽(CloseSession)의 SSH 정리가 통째로 빠진다 — 동기 부분은 무엇도 던지지 않게
        List<EditSession> sessions = [];
        List<EditSession> retired = [];
        var uploading = false;
        List<string> temps = [];
        Window? owner = null;
        SftpClient? c = null;
        SshClient? shell = null;
        string? runAs = null;
        (HostEntry Host, string User, string Password)? auth = null;
        var loginPw = "";
        string? sudoPw = null;
        var finishing = false;   // 멈추면 서버 파일이 잘린 채 남는 업로드 — 그 파일까지는 끝까지 쓴다
        try
        {
            shell = _getShell?.Invoke();
            runAs = _runAs;
            auth = _getAuth();
            loginPw = SudoLoginPassword?.Invoke() ?? auth?.Password ?? "";
            sudoPw = _sudoPassword;
            _sudoPassword = null;
            _sudoLoginPasswordUsed = null;
            sessions = _edits.Values.Concat(_retiredEdits).ToList();
            uploading = sessions.Any(ed => ed.Uploading);
            foreach (var ed in sessions)
                try { ed.Dispose(); } catch { }   // 감시·디바운스 중지 (대기 중이던 저장은 아래에서 마지막으로 올린다)
            retired = [.. _retiredEdits];
            _edits.Clear();
            _retiredEdits.Clear();
            _navCts?.Cancel();
            finishing = !StopTransferForClose();
            c = _client;
            _client = null;
            // 편집용 임시 폴더는 지우지 않는다 — 메모장·VS Code 는 파일을 잠그지 않아, 편집기에 열린 채 저장하지 않은 내용이
            // 파일을 잃는다. 7일 지난 것은 CleanupEditTemp 가 정리한다. 열기·끌어내기용 임시 폴더만 지운다
            temps = TakePanelTempDirs().Where(d => !IsEditTempDir(d)).ToList();
            owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
            // 목록(폴더가 크면 수만 개)·전송 대기 상태를 놓는다 — 닫는 동안(최대 CloseBudget) 또는 외부(탐색기의 끌기 개체 등)가
            // 패널을 잠시 더 붙잡아도 항목 목록까지 남지 않게
            _pendingFollow = null;
            _allItems = [];
            FileList.ItemsSource = null;
        }
        catch (Exception ex) { Debug.WriteLine($"SFTP 패널 닫기 준비 실패: {ex.Message}"); }

        var dispatcher = Dispatcher;
        Task activeTransfer;
        lock (_transferLock) activeTransfer = _activeTransfer;
        // 편집 자동 업로드는 _clientLock 을 잡고 한다 — 올리는 중이면 끝난 뒤에 연결을 닫는다 (서버 파일이 반쯤 쓰인 채 남지 않게).
        // 저장했지만 디바운스(0.8초)를 기다리던 편집도 연결을 닫기 전에 올린다.
        // 진행 중인 전송도 연결·임시 폴더를 정리하기 전에 기다린다 (CloseBudget 안에서).
        // 잠금 대기 + 마지막 업로드 전체를 CloseBudget(2분) 안에 끝낸다 — 부르는 쪽은 이 Task 뒤에 SSH 연결을 닫으므로
        // 멈춘 채널 때문에 닫은 탭의 연결이 끝없이 남지 않게. 시간 안에 못 올린 것은 로컬 파일 위치와 함께 알린다
        // 임시 폴더 삭제가 끝나기 전에 앱이 꺼지지 않게 따로 알린다 (MainWindow 의 종료가 짧게 기다린다)
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (temps.Count > 0 || !activeTransfer.IsCompleted) TrackTempCleanup(cleaned.Task);
        void DeletePanelTemps()
        {
            temps.AddRange(TakePanelTempDirs().Where(d => !IsEditTempDir(d)));
            DeleteTempDirs(temps.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        // 앱 종료가 기다릴 것: 마지막 업로드 + 못 올렸다는 알림을 사용자가 닫을 때까지 (업로드만 기다리면 바로 실패한 편집의 알림이 뜨기 전에 앱이 끝난다)
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (sessions.Count > 0) TrackEditFlush(told.Task);
        _closeTask = Task.Run(async () =>
        {
            var failures = new List<string>();
            var locked = false;
            using var budget = new CancellationTokenSource(CloseBudget);
            try
            {
                // 끝까지 쓰는 업로드(오래 걸릴 수 있다)는 아래 편집 업로드의 시간을 쓰지 않게 맨 끝에서 기다린다 — 같은 연결에서 함께 올려도 된다
                if (!activeTransfer.IsCompleted && !finishing)
                {
                    try { await activeTransfer.WaitAsync(budget.Token); }
                    catch (OperationCanceledException) { }
                    catch { }
                }
                // 받아 둔 사본(sudo 로 읽은 파일 포함)은 편집 업로드·연결 닫기(최대 2분)를 기다리지 않고 먼저 지운다
                try { DeletePanelTemps(); } catch { }
                if (activeTransfer.IsCompleted || finishing) cleaned.TrySetResult();
                if (uploading || sessions.Count > 0)
                {
                    try { locked = await _clientLock.WaitAsync(Timeout.InfiniteTimeSpan, budget.Token); }
                    catch (OperationCanceledException)
                    {
                        // 원본에 바로 쓰는 중인 업로드가 잠금을 쥐고 있음 — 연결을 닫으면 서버 파일이 잘리므로 그것만은 끝까지 기다린다 (나아가지 않으면 끊는다)
                        if (c != null && !await ServerWriteGuard.App.WhenIdleOrStalledAsync(c)) SshSocket.Abort(c);
                        locked = await _clientLock.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                SftpClient? reopened = null;
                try
                {
                    if (locked && c is not { IsConnected: true } && shell is { IsConnected: true } && !budget.IsCancellationRequested)
                    {
                        var hasDirty = sessions.Any(s =>
                        {
                            try { return ReadEditFile(s.Local) is { } read && s.Server.NeedsUpload(read.Hash); }
                            catch { return false; }
                        });
                        try
                        {
                            reopened = TryReopenClientForClose(c, hasDirty, shell is { IsConnected: true }, () =>
                            {
                                var nc = runAs != null && auth != null
                                    ? SudoSftp.Open(shell, runAs, loginPw, sudoPw, _ => null).Client
                                    : SharedSftpClient.TryOpen(shell);
                                if (nc != null) nc.OperationTimeout = SftpOperationTimeout;
                                return nc;
                            });
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"SFTP 패널 닫기 중 편집 업로드용 재연결 실패: {ex.Message}");
                        }
                        finally
                        {
                            loginPw = "";
                            sudoPw = null;
                        }
                    }
                    var flushClient = locked ? (reopened ?? c) : null;
                    foreach (var s in sessions)
                        if (await FlushEditOnCloseAsync(flushClient, s, locked, budget.Token) is { } err) { failures.Add(err); retired.Remove(s); }   // 이 PC 에 남아 있다고 알릴 사본은 지우지 않는다
                }
                finally
                {
                    SshAuth.DisposeClient(reopened);
                }
            }
            catch (Exception ex) { Debug.WriteLine($"SFTP 패널 닫기 중 편집 업로드 실패: {ex.Message}"); }
            finally
            {
                if (c != null)
                {
                    // 끝까지 쓰는 업로드나, 취소한 전송이 원래 내용을 되돌리는 것이 끝난 뒤에 닫는다. 서버가 멈춰 나아가지 않으면 기다려도 소용없고
                    // 막힌 송신 때문에 닫기도 멈추므로 소켓을 끊는다
                    if (!await ServerWriteGuard.App.FinishAsync(c)) SshSocket.Abort(c);
                    if (finishing) try { await activeTransfer.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }   // 서버의 임시 파일 지우기까지
                    SshSocket.CloseBounded(c, () => SshAuth.DisposeClient(c));
                }
                if (locked) try { _clientLock.Release(); } catch { }
            }
            // 서버의 새 내용으로 다시 연 뒤의 옛 사본 중 한 번도 저장하지 않은 것 — 자라는 로그를 여러 번 열면 전체 사본이 7일씩 쌓였다
            foreach (var s in retired) DeletePristine(s);
            try { DeletePanelTemps(); } catch { }   // 위에서 못 지웠거나(전송이 아직 쓰던 중) 그 뒤 생긴 것
            cleaned.TrySetResult();
            if (failures.Count == 0) told.TrySetResult();
            else
            {
                try
                {
                    _ = dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            // 탭이 있던 창이 이미 닫혔으면 주 창을 주인으로 (닫힌 창을 주인으로 쓰면 예외)
                            var o = owner is { IsLoaded: true } ? owner : Application.Current?.MainWindow;
                            Dialog.Show(o, L.T("탭을 닫으면서 저장한 편집 내용을 서버에 올리지 못했습니다. 편집한 파일은 이 PC 에 남아 있습니다."),
                                L.T("편집 업로드"), MessageBoxButton.OK, MessageBoxImage.Warning, string.Join("\n\n", failures));
                        }
                        catch (Exception ex) { Debug.WriteLine($"편집 업로드 실패 알림을 띄우지 못함: {ex.Message}"); }
                        finally { told.TrySetResult(); }
                    });
                }
                catch { told.TrySetResult(); /* 앱 종료 중 — Dispatcher 가 이미 멈춤 */ }
            }
        });
        return _closeTask;
    }

    private Task? _closeTask;

    private static readonly List<Task> EditFlushes = [];

    /// <summary>편집 중이던 패널의 마지막 업로드(와 실패 알림) — 탭을 닫고 곧바로 앱을 닫아도 앱 종료가 기다리게</summary>
    internal static void TrackEditFlush(Task flush)
    {
        lock (EditFlushes)
        {
            EditFlushes.RemoveAll(t => t.IsCompleted);
            if (!flush.IsCompleted) EditFlushes.Add(flush);
        }
    }

    /// <summary>아직 끝나지 않은 편집 마지막 업로드들 (이미 닫은 탭의 것도)</summary>
    internal static List<Task> PendingEditFlushes()
    {
        lock (EditFlushes)
        {
            EditFlushes.RemoveAll(t => t.IsCompleted);
            return [.. EditFlushes];
        }
    }

    /// <summary>
    /// 닫을 때 기존 SFTP 클라이언트가 끊겼거나 비어 있고 저장된 미업로드 편집본이 있으면,
    /// 살아 있는 터미널 연결 위에서 비대화형으로 새 클라이언트를 열어 올릴 수 있게 한다.
    /// </summary>
    internal static SftpClient? TryReopenClientForClose(
        SftpClient? existing,
        bool hasDirtyEdits,
        bool shellConnected,
        Func<SftpClient?> reopen)
    {
        if (existing is { IsConnected: true } || !hasDirtyEdits || !shellConnected) return null;
        return reopen();
    }

    /// <summary>
    /// 탭을 닫을 때 연결 잠금 대기 + 마지막 편집 업로드에 쓰는 전체 시간 (SshSessionView 는 이 안에 SSH 연결을 닫는다).
    /// 서버의 원본에 바로 쓰는 중이었으면 그 쓰기나 되돌리기가 끝날 때까지 더 걸릴 수 있다 — 나아가지 않으면 그만둔다 (<see cref="ServerWriteGuard.FinishAsync"/>)
    /// </summary>
    public static readonly TimeSpan CloseBudget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 탭을 닫기 전에 사용자에게 물을 문구 — 편집 중인 파일이 없으면 null.
    /// (탭을 닫으면 저장해 둔 내용은 마지막으로 올리지만, 편집기에서 아직 저장하지 않은 내용은 더 이상 올라가지 않는다)
    /// </summary>
    public string? CloseConfirmMessage() =>
        _closed || _edits.Count == 0 ? null
        : L.F("SFTP 패널에서 편집 중인 파일이 {0}개 있습니다.\n탭을 닫으면 저장해 둔 내용은 서버에 올리지만, 그 뒤 편집기에서 저장하는 내용은 더 이상 올라가지 않습니다.\n\n탭을 닫을까요?", _edits.Count)
          + "\n\n" + string.Join("\n", _edits.Keys.Take(10)) + (_edits.Count > 10 ? "\n..." : "");
}
