using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Nubis;

public partial class SftpPanel
{
    // ===================== 편집 (저장하면 서버에 자동 업로드) =====================
    // 임시 폴더로 받아 편집기로 열고, 파일이 저장될 때마다(내용이 바뀌었을 때만) 같은 원격 경로로 다시 올린다.
    // 편집하는 동안 서버 쪽 파일이 바뀌었으면(수정 시각·크기) 덮어쓰기 전에 묻는다.

    internal const long EditConfirmBytes = 50L * 1024 * 1024;

    internal enum EditSizeAction
    {
        Allow,
        Confirm,
        RejectTooLarge,
    }

    internal static EditSizeAction ClassifyEditSize(long listedSize, long resolvedSize)
    {
        if (resolvedSize > int.MaxValue || resolvedSize > Array.MaxLength)
            return EditSizeAction.RejectTooLarge;
        if (listedSize <= EditConfirmBytes && resolvedSize > EditConfirmBytes)
            return EditSizeAction.Confirm;
        return EditSizeAction.Allow;
    }

    internal enum EditConflictKind
    {
        None,
        TurnedIntoSymlink,
        BrokenSymlink,
        RemoteMissing,
        ChangedOnServer,
    }

    internal static EditConflictKind ClassifyEditRemoteState(bool openedAsLink, bool nowIsLink, bool remoteMissing, bool changedOnServer)
    {
        if (!openedAsLink && nowIsLink) return EditConflictKind.TurnedIntoSymlink;
        if (openedAsLink && nowIsLink && remoteMissing) return EditConflictKind.BrokenSymlink;
        if (remoteMissing) return EditConflictKind.RemoteMissing;
        if (changedOnServer) return EditConflictKind.ChangedOnServer;
        return EditConflictKind.None;
    }

    private sealed class EditSession : IDisposable
    {
        public required string Remote { get; init; }
        public required string Local { get; init; }
        public bool OpenedAsLink { get; set; }
        /// <summary>서버에 어떤 상태로 있다고 알고 있는가 (충돌 판단 기준)</summary>
        public required EditServerState Server { get; init; }
        /// <summary>받았을 때의 내용 — 한 번도 저장하지 않은 옛 사본인지 볼 때</summary>
        public required string OpenedHash { get; init; }
        /// <summary>어느 사용자 권한(sudo)으로 열었는가 (null = 로그인 계정)</summary>
        public string? RunAs { get; init; }
        public bool Uploading { get; set; }
        /// <summary>연결이 끊겨 저장분을 올리지 못함 — 다시 연결되면 자동으로 다시 올린다 (<see cref="RetryPendingEdits"/>)</summary>
        public bool WaitingForConnection { get; set; }
        /// <summary>이 사용자로 전환하면 다시 올린다 — 그 권한으로 연 파일을 지금 계정으로는 못 올렸음</summary>
        public string? WaitingForUser { get; set; }
        /// <summary>끊겨서 미뤘던 것을 다시 올리는 중 — 패널이 숨겨져 있어도 올라갔음을 토스트로 알린다</summary>
        public bool Retrying { get; set; }
        /// <summary>터미널은 살아 있는데 SFTP 만 끊겨 새 채널로 다시 올려 보는 중 — 한 번만 (다시 저장하거나 올라가면 false 로)</summary>
        public bool ChannelRetried { get; set; }
        /// <summary>읽기(IOException) 연속 실패 횟수 — MaxReadRetries 부터는 느린 간격으로 재시도, 감시 이벤트가 오면 0 으로</summary>
        public int ReadFailures { get; set; }
        public FileSystemWatcher? Watcher { get; set; }
        public DispatcherTimer? Debounce { get; set; }
        /// <summary>정리됨 — 감시 스레드에서 정리 직전에 올린 Poke 가 디바운스 타이머를 다시 켜지 않게 (켜진 DispatcherTimer 는 Dispatcher 가 붙잡는다)</summary>
        public volatile bool Disposed;
        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            Debounce?.Stop();
            if (Watcher != null) { Watcher.EnableRaisingEvents = false; Watcher.Dispose(); }
            ReleaseEditDir(Path.GetDirectoryName(Local));
        }
    }

    /// <summary>편집 파일 읽기가 IOException 으로 연속 실패해도 다시 시도하는 최대 횟수 (800ms 간격)</summary>
    private const int MaxReadRetries = 5;
    private static readonly TimeSpan EditDebounce = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan EditSlowRetry = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, EditSession> _edits = new(StringComparer.Ordinal);

    /// <summary>편집 중인 파일 수</summary>
    public int EditingCount => _edits.Count;

    private async Task EditFileAsync(SftpItem item)
    {
        if (_edits.TryGetValue(item.FullName, out var existing))
        {
            if (File.Exists(existing.Local))
            {
                // 이미 편집 중이면 받은 파일을 다시 연다. 서버에서 바뀌었으면 아래에서 새 폴더에 새로 받는다 (옛 사본은 그대로 둔다)
                if (await ReopenExistingAsync(existing)) return;
            }
            else
            {
                // 임시 파일이 지워짐 → 옛 감시·디바운스를 정리하고 새로 받는다 (감시가 새지 않게)
                existing.Dispose();
                _edits.Remove(item.FullName);
            }
        }
        if (item.IsSpecial) { ShowStatus(L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", item.Name)); return; }
        if (_busy) { ShowBusyHint(); return; }
        if (ClassifyEditSize(0, item.Size) == EditSizeAction.RejectTooLarge)
        {
            ShowStatus(L.T("파일이 너무 커서(2GB 초과) 받아서 편집할 수 없습니다."), kind: ToastKind.Error);
            return;
        }
        if (item.Size > EditConfirmBytes &&
            Dialog.Show(Window.GetWindow(this)!, L.F("{0} 파일입니다. 받아서 편집할까요?", HumanSize(item.Size)), L.T("편집"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_busy) { ShowBusyHint(); return; }   // 확인 창을 띄운 사이 다른 전송이 시작됨
        await RunTrackedTransferAsync(async () =>
        {
        // 연결을 기다리기 전에 전송 중으로 표시 — 그 사이 다른 작업·사용자 전환이 끼어들지 않게
        var ct = BeginTransfer(L.F("편집용으로 받는 중: {0}", item.Name), item.Size);
        string? dir = null;
        try
        {
            var c = await ClientAsync();
            var runAs = _runAs;
            // 충돌 확인 기준(시각·크기)은 받기 "전"에 잡는다 — 받는 동안 서버 파일이 바뀌면 첫 저장 때 충돌로 묻게
            // (받은 뒤에 잡으면 받은 내용보다 새 서버 파일을 기준으로 삼아, 그 변경을 말없이 덮어쓴다)
            var openedAsLink = await Task.Run(() => SftpRaw.LStatSupported && item.FullName.StartsWith('/') ? TryLStatAttributes(c, item.FullName)?.IsSymbolicLink == true : item.IsLink, ct);
            var attr = await Task.Run(() => c.GetAttributes(item.FullName), ct);
            // 목록을 읽은 뒤 바뀌었거나 링크 대상이 장치 파일인 경우 — /dev/zero 등은 끝없이 받게 된다
            if (attr.IsDirectory || IsSpecialFile(attr.IsSocket, attr.IsNamedPipe, attr.IsCharacterDevice, attr.IsBlockDevice))
                throw new InvalidOperationException(L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", item.Name));
            var sizeAction = ClassifyEditSize(item.Size, attr.Size);
            if (sizeAction == EditSizeAction.RejectTooLarge)
                throw new InvalidOperationException(L.T("파일이 너무 커서(2GB 초과) 받아서 편집할 수 없습니다."));
            if (sizeAction == EditSizeAction.Confirm)
            {
                if (_closed || ct.IsCancellationRequested) throw new OperationCanceledException();
                var ok = await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed || ct.IsCancellationRequested) return false;
                    return Dialog.Show(Window.GetWindow(this)!, L.F("{0} 파일입니다. 받아서 편집할까요?", HumanSize(attr.Size)), L.T("편집"),
                        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                });
                if (!ok) throw new OperationCanceledException();
            }
            await Task.Run(CleanupEditTemp);   // 임시 폴더가 많으면 디스크를 오래 훑는다 — UI 스레드에서 돌리지 않는다
            var host = SafeLocalName(_getAuth()?.Host.DisplayName ?? "sftp");
            dir = Path.Combine(EditTempRoot, host, Guid.NewGuid().ToString("N")[..8]);
            await Task.Run(() => EnsureProtectedTempRoot(dir));
            var local = Path.Combine(dir, SafeLocalName(item.Name));

            // 받는 중에는 .part 로 — 취소·실패 때 반쯤 받은 파일이 편집 파일로 남지 않게
            var tseq = _statusSeq;   // 받기가 끝난 뒤 늦게 도착한 진행 보고는 버린다
            var progress = ThrottledProgress<Renci.SshNet.DownloadFileProgressReport>.OnDispatcher(Dispatcher, r =>
            {
                if (tseq == _statusSeq) SetProgress((long)r.TotalBytesDownloaded, attr.Size);
            });
            var part = local + ".part";
            await using (var fs = new DownloadGuardStream(File.Create(part), attr.Size, () => DownloadGuardStream.FreeSpace(dir)))
                await c.DownloadFileAsync(item.FullName, fs, progress, ct);
            // 해시는 백그라운드에서 — 큰 파일(수십 MB)이면 UI 스레드가 멈췄다
            var hash = await Task.Run(() => HashFile(part));
            // 받는 사이 탭이 닫힘(Close 가 _edits 를 비운 뒤) — 여기서 세션을 만들면 감시가 새고(ActiveEditDirs 영구 보유),
            // 닫힌 탭의 파일이 편집기로 열려 저장해도 아무 데도 올라가지 않는다
            if (_closed) throw new OperationCanceledException();
            File.Move(part, local);
            MarkFromInternet(local);

            var s = new EditSession { Remote = item.FullName, Local = local, OpenedAsLink = openedAsLink, OpenedHash = hash, RunAs = runAs,
                Server = new EditServerState(attr.LastWriteTimeUtc, attr.Size, hash) };
            HoldEditDir(dir);
            // 감시를 걸다 실패하면(감시 한도 등) 만든 감시·디바운스와 ActiveEditDirs 보유를 바로 놓는다 — _edits 에 안 들어가 아무도 정리하지 않게 되므로
            try { Watch(s); }
            catch { s.Dispose(); throw; }
            var refreshed = _edits.TryGetValue(item.FullName, out var older);
            if (refreshed) _retiredEdits.Add(older!);
            _edits[item.FullName] = s;
            TrackTempDir(dir);
            EndTransfer(refreshed
                ? L.F("서버에서 바뀐 내용을 새로 받아 엽니다: {0} — 전에 연 편집기 창은 옛 내용입니다", item.Name)
                : L.F("편집 중: {0} — 저장하면 서버에 자동으로 올립니다", item.Name));
            OpenInEditor(local);
            if (refreshed) _ = TrimRetiredEditsAsync(item.FullName);
        }
        catch (OperationCanceledException) { DeleteTempDirs([dir]); EndTransfer(L.T("편집 열기를 취소했습니다.")); }
        catch (Exception ex) { DeleteTempDirs([dir]); EndTransfer(L.F("편집 열기 실패: {0}", ex.Message), ToastKind.Error); }
        });
    }

    private void Watch(EditSession s)
    {
        var debounce = new DispatcherTimer { Interval = EditDebounce };
        debounce.Tick += async (_, _) => { debounce.Stop(); if (!s.Disposed) await SyncEditAsync(s); };
        s.Debounce = debounce;
        // 편집기에 따라 직접 쓰거나(VS Code·메모장) 임시 파일로 쓴 뒤 이름을 바꾼다 → 폴더 전체를 보고 이름으로 거른다
        var name = Path.GetFileName(s.Local);
        var w = new FileSystemWatcher(Path.GetDirectoryName(s.Local)!)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        s.Watcher = w;   // 아래에서 실패해도 s.Dispose 가 감시를 닫게 먼저 넣는다
        // 저장 한 번에 이벤트가 여러 개(Changed×2·Renamed 등) 온다 — UI 스레드에는 한 번만 올린다 (이벤트 폭주 때 UI 스레드를 깨우지 않게)
        var queued = 0;
        void Poke(string? changed)
        {
            if (s.Disposed || !string.Equals(changed, name, StringComparison.OrdinalIgnoreCase)) return;
            if (Interlocked.Exchange(ref queued, 1) == 1) return;
            Dispatcher.BeginInvoke(() =>
            {
                Volatile.Write(ref queued, 0);
                if (s.Disposed) return;   // 정리된 뒤 도착 — 타이머를 다시 켜지 않는다
                s.ReadFailures = 0;       // 파일이 다시 바뀜 — 읽기 재시도 횟수를 새로 센다
                s.ChannelRetried = false;
                debounce.Stop();
                debounce.Interval = EditDebounce;   // 느린 재시도 중이었으면 빠른 간격으로 되돌린다
                debounce.Start();
            });
        }
        w.Changed += (_, e) => Poke(e.Name);
        w.Created += (_, e) => Poke(e.Name);
        w.Renamed += (_, e) => Poke(e.Name);
        // 감시가 깨지면(폴더가 지워짐·감시 버퍼 넘침 등) 이후 저장은 서버에 올라가지 않는다 — 조용히 넘기지 않고 알린다
        var errorShown = 0;
        w.Error += (_, e) =>
        {
            if (s.Disposed || Interlocked.Exchange(ref errorShown, 1) == 1) return;
            var reason = e.GetException().Message;
            Dispatcher.BeginInvoke(() =>
            {
                if (s.Disposed || _closed) return;
                ShowStatus(L.F("편집 중인 파일 감시가 중단되어 저장해도 서버에 올라가지 않을 수 있습니다 ({0}): {1}\n파일을 다시 열어 편집하세요.", reason, RemoteName(s.Remote)),
                    keepIfBusy: true, kind: ToastKind.Error);
            });
        };
        w.EnableRaisingEvents = true;
    }

    /// <summary>속성 읽기 — 없으면 null. Exists + GetAttributes 를 따로 부르면 서버 왕복이 두 배라 한 번에</summary>
    private static SftpFileAttributes? TryGetAttributes(SftpClient c, string path)
    {
        try { return c.GetAttributes(path); }
        catch (Renci.SshNet.Common.SftpPathNotFoundException) { return null; }
    }

    /// <summary>편집 자동 업로드의 시간 제한 — 2분 + 64KB/s 로 올리는 데 걸리는 시간 (큰 파일도 느린 회선에서 잘리지 않게)</summary>
    public static TimeSpan EditUploadTimeout(long bytes) =>
        TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(Math.Max(0, bytes) / (64 * 1024));

    /// <summary>
    /// 편집 저장 하나의 시간 제한. 단계(임시 파일 올리기 · 원래 내용 받기 · 원본에 쓰기)마다 크기에 비례해 새로 재고(<see cref="EditUploadTimeout"/>),
    /// 원본에 바로 쓰는 동안은 한 조각이 나아갈 때마다 <see cref="ServerWriteGuard.StallLimit"/> 으로 다시 잰다 —
    /// 느린 회선에서 잘 올라가던 것을 전체 시간으로 끊으면 서버의 파일이 잘린 채 남는다
    /// </summary>
    internal sealed class EditUploadLimit(long bytes, TimeProvider? clock = null) : IDisposable
    {
        public CancellationTokenSource Source { get; } = new(EditUploadTimeout(bytes), clock ?? TimeProvider.System);
        public void Stage(long bytes) => Source.CancelAfter(EditUploadTimeout(bytes));
        public void Moved() => Source.CancelAfter(ServerWriteGuard.App.StallLimit);
        public void Dispose() => Source.Dispose();
    }

    /// <summary>연결 잠금(_clientLock)을 잡고 연결을 얻어 작업한다 — 그동안 사용자 전환·패널 닫기가 이 연결을 닫지 않는다</summary>
    private async Task<T> WithClientLockAsync<T>(Func<SftpClient, Task<T>> work)
    {
        await _clientLock.WaitAsync();
        try { return await work(await ClientCoreAsync()); }
        finally { _clientLock.Release(); }
    }

    private static string RemoteName(string remote)
    {
        var p = remote.TrimEnd('/');
        return p[(p.LastIndexOf('/') + 1)..];
    }

    /// <summary>편집 파일 내용과 SHA-256 (파일이 없으면 null). 편집기가 쓰는 중이면 IOException — 백그라운드 스레드에서 부른다</summary>
    private static (byte[] Data, string Hash)? ReadEditFile(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] data;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan))
        {
            // 파일 크기만큼 배열을 한 번만 만든다 (MemoryStream + ToArray 는 크기의 3배 넘게 LOH 에 잡았다)
            var len = fs.Length;
            if (len > int.MaxValue || len > Array.MaxLength)
                throw new InvalidOperationException(L.T("파일이 너무 커서(2GB 초과) 자동으로 올릴 수 없습니다."));
            data = new byte[len];
            var got = 0;
            while (got < data.Length)
            {
                var n = fs.Read(data, got, data.Length - got);
                if (n <= 0) break;
                got += n;
            }
            if (got < data.Length) Array.Resize(ref data, got);   // 읽는 사이 파일이 줄어듦 → 실제로 읽은 만큼
            else if (fs.ReadByte() >= 0) throw new IOException(L.T("읽는 사이 파일이 커졌습니다."));   // 아직 쓰는 중 → 재시도 사유
        }
        return (data, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)));
    }

    private static string HashFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
    }
}
