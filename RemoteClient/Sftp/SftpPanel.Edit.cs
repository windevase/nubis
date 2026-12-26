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
        public DateTime RemoteMtime { get; set; }
        public long RemoteSize { get; set; }
        public string Hash { get; set; } = "";
        public bool Uploading { get; set; }
        /// <summary>연결이 끊겨 저장분을 올리지 못함 — 다시 연결돼 목록을 읽으면 자동으로 다시 올린다 (<see cref="RetryPendingEdits"/>)</summary>
        public bool WaitingForConnection { get; set; }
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

            var s = new EditSession { Remote = item.FullName, Local = local, OpenedAsLink = openedAsLink, RemoteMtime = attr.LastWriteTimeUtc, RemoteSize = attr.Size, Hash = hash };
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

    private async Task SyncEditAsync(EditSession s)
    {
        if (s.Disposed || !IsTracked(s)) return;
        if (s.Uploading) { s.Debounce?.Start(); return; }
        var name = RemoteName(s.Remote);
        // 읽기부터 업로드 중으로 — 백그라운드에서 읽는 사이 디바운스가 다시 와도 겹쳐 올리지 않게
        s.Uploading = true;
        s.WaitingForConnection = false;
        try
        {
            // 읽기·해시는 백그라운드에서 — 큰 파일을 저장할 때마다 UI 스레드가 멈췄다
            (byte[] Data, string Hash)? read;
            try { read = await Task.Run(() => ReadEditFile(s.Local)); }
            catch (IOException)
            {
                // 편집기가 아직 쓰는 중 → 잠시 뒤 다시. 연속 MaxReadRetries 번 실패하면 알리고 느린 간격(30초)으로만 다시 본다
                // (편집기가 잠금만 풀고 변경 이벤트를 주지 않는 경우도 결국 올라가게. 파일이 바뀌면 감시 이벤트가 빠른 간격으로 되돌린다)
                if (s.Disposed) return;
                if (++s.ReadFailures == MaxReadRetries)
                    ShowStatus(L.F("파일을 읽지 못해 자동 업로드가 늦어지고 있습니다: {0} (30초마다 다시 시도)", name), keepIfBusy: true, kind: ToastKind.Warning);
                if (s.Debounce is { } d)
                {
                    d.Interval = s.ReadFailures >= MaxReadRetries ? EditSlowRetry : EditDebounce;
                    d.Start();
                }
                return;
            }
            s.ReadFailures = 0;
            if (read is not { } r || s.Disposed) return;   // 파일이 지워졌거나 읽는 사이 탭이 닫힘 (Close 가 마지막으로 올린다)
            var (data, hash) = r;
            if (hash == s.Hash) return;   // 내용이 같으면(저장만 누름) 올리지 않음

            // 1) 충돌 확인 — 연결 잠금은 서버에 묻는 동안만 잡는다 (확인 창을 띄운 채로 잡고 있지 않게)
            var (nowIsLink, attr) = await WithClientLockAsync(c => Task.Run(() => ReadEditRemoteState(c, s.Remote, s.OpenedAsLink)));
            var conflict = ClassifyEditRemoteState(
                s.OpenedAsLink,
                nowIsLink,
                remoteMissing: attr == null,
                changedOnServer: attr != null && (attr.LastWriteTimeUtc != s.RemoteMtime || attr.Size != s.RemoteSize));
            if (conflict == EditConflictKind.TurnedIntoSymlink)
                throw new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", s.Remote));
            if (conflict == EditConflictKind.BrokenSymlink)
                throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", s.Remote));
            if (conflict == EditConflictKind.RemoteMissing)
            {
                var msg = s.OpenedAsLink
                    ? L.F("편집을 시작한 뒤 서버의 심볼릭 링크 대상이 사라졌습니다.\n\n{0}\n\n새로 올릴까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", s.Remote)
                    : L.F("편집을 시작한 뒤 서버의 파일이 사라졌습니다.\n\n{0}\n\n다시 올릴까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", s.Remote);
                var answer = Dialog.Show(Window.GetWindow(this)!, msg, L.T("편집 충돌"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (s.Disposed || _closed) return;
                if (answer != MessageBoxResult.Yes)
                {
                    s.Hash = hash;   // 같은 내용으로 다시 묻지 않음
                    ShowStatus(L.F("올리지 않음: {0} (서버 파일이 사라짐)", name), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
            }
            else if (conflict == EditConflictKind.ChangedOnServer)
            {
                var answer = Dialog.Show(Window.GetWindow(this)!,
                    L.F("편집을 시작한 뒤 서버의 파일이 바뀌었습니다.\n\n{0}\n서버: {1:yyyy-MM-dd HH:mm:ss} · {2}\n\n내가 편집한 내용으로 덮어쓸까요? (아니요를 누르면 이번 저장은 올리지 않습니다)",
                        s.Remote, attr!.LastWriteTime, HumanSize(attr.Size)),
                    L.T("편집 충돌"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (s.Disposed || _closed) return;
                if (answer != MessageBoxResult.Yes)
                {
                    s.Hash = hash;   // 같은 내용으로 다시 묻지 않음
                    ShowStatus(L.F("올리지 않음: {0} (서버 파일이 바뀌어 있음)", name), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
            }
            // 2) 임시 이름으로 올린 뒤 바꿔치기 (UploadOneAsync) — 중간에 끊겨도 원래 파일(/etc 설정 등)은 그대로.
            //    올리는 동안 연결 잠금을 잡아, 사용자 전환(RunAsAsync)·재연결·패널 닫기가 쓰는 중인 연결을 닫지 않게 한다
            //    채널이 멈추면 잠금을 영원히 잡고 있지 않게 시간 제한 (2분 + 크기 비례) — 목록·사용자 전환·연결 열기가 막히지 않게
            using var timeout = new CancellationTokenSource(EditUploadTimeout(data.Length));
            uint lostSpecial = 0;   // 원래 파일의 특수 권한(setuid·setgid·sticky)을 새 파일에 못 건 경우
            await WithClientLockAsync(async c =>
            {
                await UploadOneAsync(c, () => new MemoryStream(data, writable: false), s.Remote,
                    NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, timeout.Token,
                    noFollowSymlink: !nowIsLink,
                    onSpecialBitsLost: bits => lostSpecial = bits);
                var a = await Task.Run(() => c.GetAttributes(s.Remote));
                // 기준값은 잠금을 놓기 전에 바꾼다 — 그 사이 탭을 닫으면 Close 가 옛 기준으로 "서버 파일이 바뀜"이라 잘못 판단하지 않게
                s.OpenedAsLink = nowIsLink;
                s.RemoteMtime = a.LastWriteTimeUtc;
                s.RemoteSize = a.Size;
                s.Hash = hash;
                return a;
            });
            ShowStatus(L.F("저장됨 → 서버에 올림: {0}  ({1:HH:mm:ss}, {2})", name, DateTime.Now, HumanSize(data.Length)), kind: ToastKind.Success);
            if (lostSpecial != 0)
                ShowStatus(L.F("{0}: 원래 파일의 특수 권한({1})을 새 파일에 걸지 못했습니다. 필요하면 서버에서 chmod 로 다시 설정하세요.", name, SpecialBitsText(lostSpecial)), keepIfBusy: true, kind: ToastKind.Warning);
            if (ParentPath(s.Remote) == _cwd && !_busy) await NavigateAsync(_cwd);   // 목록의 크기·시각 갱신
        }
        // 연결이 끊긴 동안의 저장 — 다시 연결되면 자동으로 올린다
        catch (Exception ex) when (!_closed && !IsShellOrClientAlive())
        {
            s.WaitingForConnection = true;
            ShowStatus(L.F("연결이 끊겨 올리지 못했습니다: {0} — {1} (다시 연결되면 자동으로 올립니다)", name, ex.Message), keepIfBusy: true, kind: ToastKind.Warning);
        }
        // 실패는 전송 중이어도 버리지 않는다 — 전송이 끝날 때 결과 문구에 붙여 보인다 (저장이 서버에 안 갔는데 모르는 일이 없게)
        catch (OperationCanceledException) when (!_closed) { ShowStatus(L.F("자동 업로드 시간 초과: {0} (다시 저장하면 재시도)", name), keepIfBusy: true, kind: ToastKind.Warning); }
        catch (Exception) when (_closed) { /* 탭이 닫힘 — Close 가 마지막으로 올리고 실패하면 알린다 */ }
        catch (Exception ex) { ShowStatus(L.F("자동 업로드 실패: {0} — {1} (다시 저장하면 재시도)", name, ex.Message), keepIfBusy: true, kind: ToastKind.Error); }
        finally { s.Uploading = false; }
    }

    /// <summary>SFTP 연결이 살아 있는가 — 터미널 연결을 쓰는 패널이면 터미널도 살아 있어야 한다</summary>
    private bool IsShellOrClientAlive()
    {
        try { return _client is { IsConnected: true } && (_getShell == null || _getShell() is { IsConnected: true }); }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// 탭을 닫을 때(연결 잠금을 잡은 백그라운드에서): 저장했지만 아직 올리지 않은 편집을 올린다.
    /// 서버 파일이 바뀌었으면 묻지 못하므로 올리지 않는다. 올리지 못했으면 사용자에게 보일 사유(로컬 파일 위치 포함), 아니면 null
    /// </summary>
    /// <param name="locked">연결 잠금을 잡았음 — 못 잡았으면(다른 업로드가 멈춰 있음) 같은 연결에 겹쳐 쓰지 않고 올리지 못한 것으로 알린다</param>
    /// <param name="ct">닫기 전체 시간 제한 (CloseBudget) — 지나면 남은 것은 올리지 않고 알린다</param>
    private static async Task<string?> FlushEditOnCloseAsync(SftpClient? c, EditSession s, bool locked, CancellationToken ct)
    {
        try
        {
            if (ReadEditFile(s.Local) is not { } read) return null;
            var (data, hash) = read;
            if (hash == s.Hash) return null;   // 이미 올렸거나 바뀐 것 없음
            if (!locked || ct.IsCancellationRequested)
                return L.F("{0}\n→ 시간 안에 올리지 못했습니다. ({1})", s.Remote, s.Local);
            if (c is not { IsConnected: true })
                return L.F("{0}\n→ 연결이 끊겨 올리지 못했습니다. ({1})", s.Remote, s.Local);
            // GetAttributes 는 취소를 모른다(응답 대기 최대 60초) — 기다리기만 멈추고, 연결은 Close 가 곧 닫는다
            var (nowIsLink, attr) = await Task.Run(() => ReadEditRemoteState(c, s.Remote, s.OpenedAsLink)).WaitAsync(ct);
            var conflict = ClassifyEditRemoteState(
                s.OpenedAsLink,
                nowIsLink,
                remoteMissing: attr == null,
                changedOnServer: attr != null && (attr.LastWriteTimeUtc != s.RemoteMtime || attr.Size != s.RemoteSize));
            if (conflict == EditConflictKind.TurnedIntoSymlink)
                return L.F("{0}\n→ 편집 대상이 심볼릭 링크로 바뀌어 올리지 않았습니다. ({1})", s.Remote, s.Local);
            if (conflict == EditConflictKind.BrokenSymlink)
                return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 사라져 올리지 않았습니다. ({1})", s.Remote, s.Local);
            if (conflict == EditConflictKind.RemoteMissing)
                return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 사라져 올리지 않았습니다. ({1})", s.Remote, s.Local);
            if (conflict == EditConflictKind.ChangedOnServer)
                return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 바뀌어 올리지 않았습니다. ({1})", s.Remote, s.Local);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(EditUploadTimeout(data.Length));
            await UploadOneAsync(c, () => new MemoryStream(data, writable: false), s.Remote,
                NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, timeout.Token,
                noFollowSymlink: !nowIsLink);
            s.Hash = hash;
            return null;
        }
        catch (OperationCanceledException) { return L.F("{0}\n→ 시간 안에 올리지 못했습니다. ({1})", s.Remote, s.Local); }
        catch (Exception ex) { return $"{s.Remote}\n→ {ex.Message} ({s.Local})"; }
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
