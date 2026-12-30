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
        TargetPathChanged,
        RemoteMissing,
        ChangedOnServer,
    }

    internal static EditConflictKind ClassifyEditCanonicalState(
        string? expectedCanon,
        string? actualCanon,
        string? expectedParentCanon,
        string? actualParentCanon,
        bool remoteMissing)
    {
        if (!remoteMissing && expectedCanon != null && !string.Equals(expectedCanon, actualCanon, StringComparison.Ordinal))
            return EditConflictKind.TargetPathChanged;
        if (expectedParentCanon != null && !string.Equals(expectedParentCanon, actualParentCanon, StringComparison.Ordinal))
            return EditConflictKind.TargetPathChanged;
        return EditConflictKind.None;
    }

    internal static bool ShouldAbortCanonicalRecheck(
        bool nowIsLink,
        bool remoteMissing,
        string? expectedCanon,
        string? actualCanon,
        string? expectedParentCanon,
        string? actualParentCanon)
    {
        if (expectedParentCanon != null && !string.Equals(expectedParentCanon, actualParentCanon, StringComparison.Ordinal))
            return true;
        if (nowIsLink)
            return expectedCanon is { Length: > 0 } targetCanon && !string.Equals(actualCanon, targetCanon, StringComparison.Ordinal);
        if (!remoteMissing && expectedCanon != null && !string.Equals(expectedCanon, actualCanon, StringComparison.Ordinal))
            return true;
        return false;
    }

    internal sealed class LimitedEditWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _written;

        public LimitedEditWriteStream(Stream inner, long maxBytes)
        {
            ArgumentNullException.ThrowIfNull(inner);
            ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        private void TrackWrite(int count)
        {
            if (count < 0 || _written > _maxBytes - count)
                throw new InvalidOperationException(L.T("파일이 너무 커서(2GB 초과) 받아서 편집할 수 없습니다."));
            _written += count;
        }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            TrackWrite(count);
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            TrackWrite(buffer.Length);
            _inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            TrackWrite(count);
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            TrackWrite(buffer.Length);
            return _inner.WriteAsync(buffer, cancellationToken);
        }
    }

    internal static bool HasEditMetadataChanged(
        DateTime expectedMtime,
        long expectedSize,
        int expectedUid,
        int expectedGid,
        uint expectedMode,
        DateTime actualMtime,
        long actualSize,
        int actualUid,
        int actualGid,
        uint actualMode) =>
        expectedMtime != actualMtime ||
        expectedSize != actualSize ||
        expectedUid != actualUid ||
        expectedGid != actualGid ||
        (expectedMode & ModeAllMask) != (actualMode & ModeAllMask);

    internal static EditConflictKind ClassifyEditRemoteState(bool openedAsLink, bool nowIsLink, bool remoteMissing, bool changedOnServer)
    {
        if (!openedAsLink && nowIsLink) return EditConflictKind.TurnedIntoSymlink;
        if (openedAsLink && nowIsLink && remoteMissing) return EditConflictKind.BrokenSymlink;
        if (remoteMissing) return EditConflictKind.RemoteMissing;
        if (changedOnServer) return EditConflictKind.ChangedOnServer;
        return EditConflictKind.None;
    }

    internal static bool HasEditPrivilegeChanged(string? openedAuthUser, string? openedRunAs, string? currentAuthUser, string? currentRunAs) =>
        !string.Equals(openedAuthUser ?? "", currentAuthUser ?? "", StringComparison.Ordinal) ||
        !string.Equals(openedRunAs, currentRunAs, StringComparison.Ordinal);

    internal static string FormatEditIdentity(string? authUser, string? runAs) =>
        !string.IsNullOrEmpty(runAs)
            ? (string.IsNullOrEmpty(authUser) ? runAs : $"{runAs} (sudo from {authUser})")
            : (string.IsNullOrEmpty(authUser) ? "?" : authUser);

    private sealed class EditSession : IDisposable
    {
        public required string Remote { get; init; }
        public required string Local { get; init; }
        public bool OpenedAsLink { get; set; }
        public string? OpenedAuthUser { get; set; }
        public string? OpenedRunAs { get; set; }
        public string? ExpectedCanon { get; set; }
        public string? ExpectedParentCanon { get; set; }
        public DateTime RemoteMtime { get; set; }
        public long RemoteSize { get; set; }
        public int RemoteUserId { get; set; }
        public int RemoteGroupId { get; set; }
        public uint RemoteMode { get; set; }
        public string Hash { get; set; } = "";
        public string? DeclinedHash { get; set; }
        public bool Uploading { get; set; }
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
    internal static string EditTempRoot => Path.Combine(Path.GetTempPath(), "Nubis", "sftp-edit");

    /// <summary>
    /// 이 프로세스의 모든 패널(탭)이 지금 편집 중인 임시 폴더 — CleanupEditTemp 가 다른 탭의 편집 폴더를 지우지 않게.
    /// (패널마다 자기 _edits 만 보면 하루 넘게 열어 둔 다른 탭의 편집 파일이 지워졌다)
    /// </summary>
    /// <remarks>
    /// 값은 폴더 안 잠금 파일(<see cref="EditLockName"/>)의 열린 핸들 — 편집 임시 폴더(%TEMP%\Nubis\sftp-edit)는 모든 Nubis 인스턴스
    /// (NUBIS_DATA_DIR 로 따로 띄운 것 포함)가 공유하므로, 프로세스 안의 이 집합만으로는 다른 인스턴스의 정리가 이쪽 편집 폴더를 지운다.
    /// 핸들을 FileShare.None 으로 편집이 끝날 때까지 열어 두면 다른 인스턴스는 열 수 없어(<see cref="IsEditDirLocked"/>) 건너뛴다.
    /// 프로세스가 죽으면 OS 가 핸들을 닫으므로 잠금이 남지 않는다
    /// </remarks>
    private static readonly Dictionary<string, FileStream?> ActiveEditDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>편집 폴더마다 편집하는 동안 열어 두는 잠금 파일 이름</summary>
    internal const string EditLockName = ".nubis-lock";

    internal static void HoldEditDir(string dir)
    {
        var full = Path.GetFullPath(dir);
        lock (ActiveEditDirs)
        {
            if (ActiveEditDirs.ContainsKey(full)) return;
            FileStream? handle = null;
            // 잠금 파일을 못 만들어도(권한 등) 이 프로세스 안의 보호(ActiveEditDirs)는 유지한다 — 편집 자체는 막지 않는다
            try { handle = new FileStream(Path.Combine(full, EditLockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
            catch { }
            ActiveEditDirs[full] = handle;
        }
    }

    internal static void ReleaseEditDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        FileStream? handle;
        lock (ActiveEditDirs)
        {
            var full = Path.GetFullPath(dir);
            if (!ActiveEditDirs.Remove(full, out handle)) return;
        }
        try { handle?.Dispose(); } catch { }   // 핸들을 놓는다 (누수 방지) — 잠금 파일은 폴더와 함께 정리될 때 지워진다
    }

    internal static bool IsEditDirHeld(string dir) { lock (ActiveEditDirs) return ActiveEditDirs.ContainsKey(Path.GetFullPath(dir)); }

    /// <summary>
    /// 다른 Nubis 인스턴스가 이 편집 폴더를 쓰는 중인가 — 잠금 파일이 있는데 독점으로 열 수 없으면 true.
    /// 잠금 파일이 없으면(이전 버전이 만든 폴더·편집이 끝난 폴더) false. 열 수 없는 이유가 공유 위반이 아니어도(권한 등) 안전하게 true
    /// </summary>
    internal static bool IsEditDirLocked(string dir)
    {
        var path = Path.Combine(dir, EditLockName);
        try
        {
            if (!File.Exists(path)) return false;
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return true; }
    }

    /// <summary>편집 중인 파일 수</summary>
    public int EditingCount => _edits.Count;

    internal static bool ShouldReopenCachedEdit(
        bool fileExists,
        bool uploading,
        string localHash,
        string syncedHash,
        DateTime itemModifiedUtc,
        long itemSize,
        bool itemIsLink,
        DateTime sessionMtimeUtc,
        long sessionSize,
        bool sessionOpenedAsLink)
    {
        if (!fileExists) return false;
        if (uploading || !string.Equals(localHash, syncedHash, StringComparison.Ordinal))
            return true;
        return itemModifiedUtc == sessionMtimeUtc &&
               itemSize == sessionSize &&
               itemIsLink == sessionOpenedAsLink;
    }

    private async Task EditFileAsync(SftpItem item)
    {
        if (_edits.TryGetValue(item.FullName, out var existing))
        {
            if (!existing.Disposed)
            {
                bool exists, locked;
                string? localHash;
                if (existing.Uploading)
                {
                    exists = true;
                    locked = true;
                    localHash = existing.Hash;
                }
                else
                {
                    (exists, locked, localHash) = await Task.Run(() => TryHashEditFile(existing.Local));
                    if (_closed) return;
                }
                if (exists && !existing.Disposed)
                {
                    if (locked || ShouldReopenCachedEdit(
                        fileExists: true,
                        uploading: existing.Uploading,
                        localHash: localHash ?? "",
                        syncedHash: existing.Hash,
                        itemModifiedUtc: item.Modified.ToUniversalTime(),
                        itemSize: item.Size,
                        itemIsLink: item.IsLink,
                        sessionMtimeUtc: existing.RemoteMtime,
                        sessionSize: existing.RemoteSize,
                        sessionOpenedAsLink: existing.OpenedAsLink))
                    {
                        OpenInEditor(existing.Local);
                        return;
                    }
                }
            }
            // 임시 파일이 지워졌거나 서버 메타데이터가 바뀌어 깨끗한 캐시 사본이 오래됨 → 정리하고 새로 받는다
            existing.Dispose();
            if (_edits.TryGetValue(item.FullName, out var cur) && ReferenceEquals(cur, existing))
                _edits.Remove(item.FullName);
        }
        if (item.IsSpecial) { ShowStatus(L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", item.Name)); return; }
        if (IsTransferBusy) { ShowBusyHint(); return; }
        if (ClassifyEditSize(0, item.Size) == EditSizeAction.RejectTooLarge)
        {
            ShowStatus(L.T("파일이 너무 커서(2GB 초과) 받아서 편집할 수 없습니다."), kind: ToastKind.Error);
            return;
        }
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        if (item.Size > EditConfirmBytes &&
            Dialog.Show(Window.GetWindow(this)!, L.F("{0} 파일입니다. 받아서 편집할까요?", HumanSize(item.Size)), L.T("편집"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
        {
            if (!_closed) ShowStatus(L.T("세션이나 권한이 바뀌어 편집 열기를 중단했습니다."), kind: ToastKind.Warning);
            return;
        }
        if (IsTransferBusy) { ShowBusyHint(); return; }   // 확인 창을 띄운 사이 다른 전송이 시작됨
        await RunTrackedTransferAsync(async () =>
        {
        // 연결을 기다리기 전에 전송 중으로 표시 — 그 사이 다른 작업·사용자 전환이 끼어들지 않게
        var ct = BeginTransfer(L.F("편집용으로 받는 중: {0}", item.Name), item.Size);
        string? dir = null;
        try
        {
            var c = await ClientAsync();
            if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
            {
                EndTransfer(_closed ? null : L.T("세션이나 권한이 바뀌어 편집 열기를 중단했습니다."), ToastKind.Warning);
                return;
            }
            var innerGen = Volatile.Read(ref _sessionGen);
            var innerAuthUser = _getAuth()?.User;
            var innerRunAs = _runAs;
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
                var initialOpenedAsLink = openedAsLink;
                if (_closed || ct.IsCancellationRequested) throw new OperationCanceledException();
                var ok = await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed || ct.IsCancellationRequested) return false;
                    return Dialog.Show(Window.GetWindow(this)!, L.F("{0} 파일입니다. 받아서 편집할까요?", HumanSize(attr.Size)), L.T("편집"),
                        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                });
                if (!ok || _closed) throw new OperationCanceledException();
                if (!CanExecuteConfirmedAction(_closed, innerGen, Volatile.Read(ref _sessionGen), innerAuthUser, _getAuth()?.User, innerRunAs, _runAs) ||
                    !ReferenceEquals(_client, c) || !ClientMatchesIdentity(c, innerAuthUser, innerRunAs))
                    throw new IOException(L.T("세션이나 권한이 바뀌어 편집 열기를 중단했습니다."));
                openedAsLink = await Task.Run(() => SftpRaw.LStatSupported && item.FullName.StartsWith('/') ? TryLStatAttributes(c, item.FullName)?.IsSymbolicLink == true : item.IsLink, ct);
                if (openedAsLink != initialOpenedAsLink)
                    throw new IOException(L.F("편집 대상의 링크 상태가 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(item.FullName)));
                attr = await Task.Run(() => c.GetAttributes(item.FullName), ct);
                if (attr.IsDirectory || IsSpecialFile(attr.IsSocket, attr.IsNamedPipe, attr.IsCharacterDevice, attr.IsBlockDevice))
                    throw new InvalidOperationException(L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", item.Name));
                if (ClassifyEditSize(item.Size, attr.Size) == EditSizeAction.RejectTooLarge)
                    throw new InvalidOperationException(L.T("파일이 너무 커서(2GB 초과) 받아서 편집할 수 없습니다."));
            }
            var (expectedCanon, expectedParentCanon) = await Task.Run(() =>
            {
                var canon = SftpRaw.TryCanonicalPath(c, item.FullName);
                var p = ParentPath(item.FullName);
                var parentCanon = p != "/" ? SftpRaw.TryCanonicalPath(c, p) : null;
                return (canon, parentCanon);
            }, ct);
            if (expectedCanon == null)
                throw new IOException(L.T("실제 경로를 확인할 수 없습니다."));
            await Task.Run(CleanupEditTemp);   // 임시 폴더가 많으면 디스크를 오래 훑는다 — UI 스레드에서 돌리지 않는다
            var host = SafeLocalName(_getAuth()?.Host.DisplayName ?? "sftp");
            var candidateDir = Path.Combine(EditTempRoot, host, Guid.NewGuid().ToString("N")[..8]);
            EnsureProtectedTempRoot(candidateDir);
            dir = candidateDir;
            var local = Path.Combine(dir, SafeLocalName(item.Name));

            // 받는 중에는 .part 로 — 취소·실패 때 반쯤 받은 파일이 편집 파일로 남지 않게
            var tseq = _statusSeq;   // 받기가 끝난 뒤 늦게 도착한 진행 보고는 버린다
            var progress = ThrottledProgress<Renci.SshNet.DownloadFileProgressReport>.OnDispatcher(Dispatcher, r =>
            {
                if (tseq == _statusSeq) SetProgress((long)r.TotalBytesDownloaded, attr.Size);
            });
            var part = local + ".part";
            await using (var fs = File.Create(part))
            await using (var limited = new LimitedEditWriteStream(fs, Math.Min((long)int.MaxValue, Array.MaxLength)))
                await c.DownloadFileAsync(item.FullName, limited, progress, ct);
            // 해시는 백그라운드에서 — 큰 파일(수십 MB)이면 UI 스레드가 멈췄다
            var hash = await Task.Run(() => HashFile(part));
            // 받는 사이 탭이 닫힘(Close 가 _edits 를 비운 뒤) — 여기서 세션을 만들면 감시가 새고(ActiveEditDirs 영구 보유),
            // 닫힌 탭의 파일이 편집기로 열려 저장해도 아무 데도 올라가지 않는다
            if (_closed) throw new OperationCanceledException();
            File.Move(part, local);
            MarkFromInternet(local);

            var clientIdentity = GetClientIdentity(c);
            var s = new EditSession
            {
                Remote = item.FullName,
                Local = local,
                OpenedAsLink = openedAsLink,
                OpenedAuthUser = clientIdentity?.AuthUser ?? capturedAuthUser,
                OpenedRunAs = clientIdentity != null ? clientIdentity.RunAs : capturedRunAs,
                ExpectedCanon = expectedCanon,
                ExpectedParentCanon = expectedParentCanon,
                RemoteMtime = attr.LastWriteTimeUtc,
                RemoteSize = attr.Size,
                RemoteUserId = attr.UserId,
                RemoteGroupId = attr.GroupId,
                RemoteMode = SftpRaw.ModeOf(attr) & ModeAllMask,
                Hash = hash,
            };
            HoldEditDir(dir);
            // 감시를 걸다 실패하면(감시 한도 등) 만든 감시·디바운스와 ActiveEditDirs 보유를 바로 놓는다 — _edits 에 안 들어가 아무도 정리하지 않게 되므로
            try { Watch(s); }
            catch { s.Dispose(); throw; }
            _edits[item.FullName] = s;
            TrackTempDir(dir);
            EndTransfer(L.F("편집 중: {0} — 저장하면 서버에 자동으로 올립니다", item.Name));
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
                ShowStatus(L.F("편집 중인 파일 감시가 중단되어 저장해도 서버에 올라가지 않을 수 있습니다 ({0}): {1}\n파일을 다시 열어 편집하세요.", reason, FormatRemoteDisplay(RemoteName(s.Remote))),
                    keepIfBusy: true, kind: ToastKind.Error);
            });
        };
        w.EnableRaisingEvents = true;
    }

    private async Task SyncEditAsync(EditSession s, bool manual = false)
    {
        if (s.Disposed || !_edits.ContainsValue(s)) return;
        if (s.Uploading) { s.Debounce?.Start(); return; }
        var name = RemoteName(s.Remote);
        // 읽기부터 업로드 중으로 — 백그라운드에서 읽는 사이 디바운스가 다시 와도 겹쳐 올리지 않게
        s.Uploading = true;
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
                    ShowStatus(L.F("파일을 읽지 못해 자동 업로드가 늦어지고 있습니다: {0} (30초마다 다시 시도)", FormatRemoteDisplay(name)), keepIfBusy: true, kind: ToastKind.Warning);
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
            if (hash == s.Hash) { s.DeclinedHash = null; return; }   // 내용이 같으면(저장만 누름) 올리지 않음
            if (!manual && hash == s.DeclinedHash) return;   // 충돌에서 아니요를 누른 같은 내용으로 반복 프롬프트하지 않음
            if (hash != s.DeclinedHash) s.DeclinedHash = null;

            // 1) 충돌 확인 — 연결 잠금은 서버에 묻는 동안만 잡는다 (확인 창을 띄운 채로 잡고 있지 않게)
            var capturedGen = 0;
            string? capturedAuthUser = null;
            string? capturedRunAs = null;
            SftpClient? capturedClient = null;
            var (nowIsLink, attr, actualCanon, actualParentCanon) = await WithClientLockAsync(c =>
            {
                capturedGen = Volatile.Read(ref _sessionGen);
                capturedAuthUser = _getAuth()?.User;
                capturedRunAs = _runAs;
                capturedClient = c;
                return Task.Run(() =>
                {
                    var hasLStat = SftpRaw.LStatSupported && s.Remote.StartsWith('/');
                    var lstat = hasLStat ? TryLStatAttributes(c, s.Remote) : null;
                    var isLink = lstat is { IsSymbolicLink: true };
                    if (!s.OpenedAsLink && isLink) return (true, (SftpFileAttributes?)null, (string?)null, (string?)null);
                    var p = ParentPath(s.Remote);
                    var parentCanon = p != "/" ? SftpRaw.TryCanonicalPath(c, p) : null;
                    if (hasLStat && lstat == null) return (false, (SftpFileAttributes?)null, (string?)null, parentCanon);
                    if (hasLStat && !isLink)
                    {
                        var canon = SftpRaw.TryCanonicalPath(c, s.Remote);
                        return (false, lstat, canon, parentCanon);
                    }
                    var target = TryGetAttributes(c, s.Remote);
                    if (target is { IsSymbolicLink: true }) return (true, (SftpFileAttributes?)null, (string?)null, parentCanon);
                    var targetCanon = target != null ? SftpRaw.TryCanonicalPath(c, s.Remote) : null;
                    return (isLink, target, targetCanon, parentCanon);
                });
            });
            if (IsNonUploadableTarget(attr))
                throw new IOException(attr!.IsDirectory
                    ? L.F("업로드 대상이 폴더여서 중단했습니다: {0}", FormatRemoteDisplay(s.Remote))
                    : L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", FormatRemoteDisplay(s.Remote)));
            var ownerOrModeChanged = attr != null && (
                attr.UserId != s.RemoteUserId ||
                attr.GroupId != s.RemoteGroupId ||
                (SftpRaw.ModeOf(attr) & ModeAllMask) != (s.RemoteMode & ModeAllMask));
            var conflict = ClassifyEditRemoteState(
                s.OpenedAsLink,
                nowIsLink,
                remoteMissing: attr == null,
                changedOnServer: attr != null && HasEditMetadataChanged(
                    s.RemoteMtime, s.RemoteSize, s.RemoteUserId, s.RemoteGroupId, s.RemoteMode,
                    attr.LastWriteTimeUtc, attr.Size, attr.UserId, attr.GroupId, SftpRaw.ModeOf(attr) & ModeAllMask));
            if (conflict == EditConflictKind.TurnedIntoSymlink)
                throw new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(s.Remote)));
            if (ClassifyEditCanonicalState(s.ExpectedCanon, actualCanon, s.ExpectedParentCanon, actualParentCanon, remoteMissing: attr == null) == EditConflictKind.TargetPathChanged)
                throw new IOException(L.F("편집 대상의 실제 경로가 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(s.Remote)));
            if (conflict == EditConflictKind.BrokenSymlink)
                throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(s.Remote)));
            var privilegeChanged = HasEditPrivilegeChanged(s.OpenedAuthUser, s.OpenedRunAs, capturedAuthUser, capturedRunAs);
            if (privilegeChanged)
            {
                var openedId = FormatEditIdentity(s.OpenedAuthUser, s.OpenedRunAs);
                var currentId = FormatEditIdentity(capturedAuthUser, capturedRunAs);
                var msg = L.F("편집을 열었을 때({0})와 현재 SFTP 권한({1})이 달라졌습니다.\n\n{2}\n\n현재 권한({1})으로 서버에 올릴까요? (아니요를 누르면 로컬 편집본은 그대로 두고 올리지 않습니다)",
                    openedId, currentId, FormatRemoteDisplay(s.Remote));
                var answer = Dialog.Show(Window.GetWindow(this)!, msg, L.T("편집 권한 변경"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (s.Disposed || _closed) return;
                if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
                {
                    ShowStatus(L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
                if (answer != MessageBoxResult.Yes)
                {
                    ShowStatus(L.F("올리지 않음: {0} (권한이 바뀌어 로컬 편집본을 그대로 둠)", FormatRemoteDisplay(name)), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
            }
            if (conflict == EditConflictKind.RemoteMissing)
            {
                var msg = s.OpenedAsLink
                    ? L.F("편집을 시작한 뒤 서버의 심볼릭 링크 대상이 사라졌습니다.\n\n{0}\n\n새로 올릴까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", FormatRemoteDisplay(s.Remote))
                    : L.F("편집을 시작한 뒤 서버의 파일이 사라졌습니다.\n\n{0}\n\n다시 올릴까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", FormatRemoteDisplay(s.Remote));
                var answer = Dialog.Show(Window.GetWindow(this)!, msg, L.T("편집 충돌"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (s.Disposed || _closed) return;
                if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
                {
                    ShowStatus(L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
                if (answer != MessageBoxResult.Yes)
                {
                    s.DeclinedHash = hash;   // 같은 내용으로 다시 묻지 않음 (수동 저장·닫기 경고를 위해 s.Hash 는 유지)
                    ShowStatus(L.F("올리지 않음: {0} (서버 파일이 사라짐)", FormatRemoteDisplay(name)), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
            }
            else if (conflict == EditConflictKind.ChangedOnServer)
            {
                var curMode = SftpRaw.ModeOf(attr!) & ModeAllMask;
                var msg = ownerOrModeChanged
                    ? L.F("편집을 시작한 뒤 서버의 파일(소유자·그룹·권한 포함)이 바뀌었습니다.\n\n{0}\n서버: {1:yyyy-MM-dd HH:mm:ss} · {2} · UID {3}/GID {4} · 권한 {5}\n\n내가 편집한 내용으로 덮어쓸까요? (아니요를 누르면 이번 저장은 올리지 않습니다)",
                        FormatRemoteDisplay(s.Remote), attr!.LastWriteTime, HumanSize(attr.Size), attr.UserId, attr.GroupId, Convert.ToString(curMode, 8).PadLeft(4, '0'))
                    : L.F("편집을 시작한 뒤 서버의 파일이 바뀌었습니다.\n\n{0}\n서버: {1:yyyy-MM-dd HH:mm:ss} · {2}\n\n내가 편집한 내용으로 덮어쓸까요? (아니요를 누르면 이번 저장은 올리지 않습니다)",
                        FormatRemoteDisplay(s.Remote), attr!.LastWriteTime, HumanSize(attr.Size));
                var answer = Dialog.Show(Window.GetWindow(this)!, msg, L.T("편집 충돌"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (s.Disposed || _closed) return;
                if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
                {
                    ShowStatus(L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
                if (answer != MessageBoxResult.Yes)
                {
                    s.DeclinedHash = hash;   // 같은 내용으로 다시 묻지 않음 (수동 저장·닫기 경고를 위해 s.Hash 는 유지)
                    ShowStatus(L.F("올리지 않음: {0} (서버 파일이 바뀌어 있음)", FormatRemoteDisplay(name)), keepIfBusy: true, kind: ToastKind.Warning);
                    return;
                }
            }
            // 2) 임시 이름으로 올린 뒤 바꿔치기 (UploadOneAsync) — 중간에 끊겨도 원래 파일(/etc 설정 등)은 그대로.
            //    올리는 동안 연결 잠금을 잡아, 사용자 전환(RunAsAsync)·재연결·패널 닫기가 쓰는 중인 연결을 닫지 않게 한다
            //    채널이 멈추면 잠금을 영원히 잡고 있지 않게 시간 제한 (2분 + 크기 비례) — 목록·사용자 전환·연결 열기가 막히지 않게
            using var timeout = new CancellationTokenSource(EditUploadTimeout(data.Length));
            uint lostSpecial = 0;   // 원래 파일의 특수 권한(setuid·setgid·sticky)을 새 파일에 못 건 경우
            var uploaded = await WithClientLockAsync(async c =>
            {
                if (s.Disposed || !CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                    !ReferenceEquals(capturedClient, c) || !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
                    return false;
                var uploadPath = s.Remote;
                var uploadNoFollow = !nowIsLink;
                var isRemoteMissing = conflict == EditConflictKind.RemoteMissing;
                var (recheckIsLink, recheckAttr, recheckCanon, recheckParentCanon) = await Task.Run(() =>
                {
                    var p = ParentPath(s.Remote);
                    var curParentCanon = p != "/" ? SftpRaw.TryCanonicalPath(c, p) : null;
                    var hasLStat = SftpRaw.LStatSupported && s.Remote.StartsWith('/');
                    var lstat = hasLStat ? TryLStatAttributes(c, s.Remote) : null;
                    var curIsLink = nowIsLink;
                    if (!nowIsLink && hasLStat && lstat is { IsSymbolicLink: true })
                        curIsLink = true;
                    SftpFileAttributes? curAttr = null;
                    string? curCanon = null;
                    if (nowIsLink)
                    {
                        curAttr = TryGetAttributes(c, s.Remote);
                        curCanon = SftpRaw.TryCanonicalPath(c, s.Remote);
                    }
                    else if (hasLStat)
                    {
                        curAttr = lstat;
                        if (curAttr != null) curCanon = SftpRaw.TryCanonicalPath(c, s.Remote);
                    }
                    else
                    {
                        curAttr = TryGetAttributes(c, s.Remote);
                        if (curAttr != null) curCanon = SftpRaw.TryCanonicalPath(c, s.Remote);
                    }
                    return (curIsLink, curAttr, curCanon, curParentCanon);
                }, timeout.Token);
                if (!nowIsLink && recheckIsLink)
                    throw new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(s.Remote)));
                if (isRemoteMissing && (recheckAttr != null || recheckIsLink))
                    throw new IOException(L.T("확인하는 사이 서버에 파일이 새로 생겨 중단했습니다."));
                if (!isRemoteMissing && (recheckAttr == null || attr == null || HasEditMetadataChanged(
                    attr.LastWriteTimeUtc, attr.Size, attr.UserId, attr.GroupId, SftpRaw.ModeOf(attr) & ModeAllMask,
                    recheckAttr.LastWriteTimeUtc, recheckAttr.Size, recheckAttr.UserId, recheckAttr.GroupId, SftpRaw.ModeOf(recheckAttr) & ModeAllMask)))
                    throw new IOException(L.T("확인하는 사이 서버의 파일(내용·소유자·권한)이 바뀌어 중단했습니다."));
                if (ShouldAbortCanonicalRecheck(nowIsLink, isRemoteMissing && recheckCanon == null, s.ExpectedCanon, recheckCanon, s.ExpectedParentCanon, recheckParentCanon))
                    throw new IOException(L.F("편집 대상의 실제 경로가 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(s.Remote)));
                if (nowIsLink && s.ExpectedCanon is { Length: > 0 } targetCanon)
                {
                    uploadPath = targetCanon;
                    uploadNoFollow = true;
                }
                await UploadOneAsync(c, () => new MemoryStream(data, writable: false), uploadPath,
                    NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, timeout.Token,
                    knownMissing: isRemoteMissing,
                    noFollowSymlink: uploadNoFollow,
                    allowFallbackOverwrite: !isRemoteMissing,
                    onSpecialBitsLost: bits => lostSpecial = bits);
                var (a, updatedCanon, updatedParentCanon) = await Task.Run(() =>
                {
                    var attrs = c.GetAttributes(s.Remote);
                    var canon = SftpRaw.TryCanonicalPath(c, s.Remote);
                    var p = ParentPath(s.Remote);
                    var parentCanon = p != "/" ? SftpRaw.TryCanonicalPath(c, p) : null;
                    return (attrs, canon, parentCanon);
                });
                // 기준값은 잠금을 놓기 전에 바꾼다 — 그 사이 탭을 닫으면 Close 가 옛 기준으로 "서버 파일이 바뀜"이라 잘못 판단하지 않게
                s.OpenedAsLink = nowIsLink;
                s.OpenedAuthUser = capturedAuthUser;
                s.OpenedRunAs = capturedRunAs;
                s.RemoteMtime = a.LastWriteTimeUtc;
                s.RemoteSize = a.Size;
                s.RemoteUserId = a.UserId;
                s.RemoteGroupId = a.GroupId;
                s.RemoteMode = SftpRaw.ModeOf(a) & ModeAllMask;
                if (updatedCanon != null) s.ExpectedCanon = updatedCanon;
                if (updatedParentCanon != null) s.ExpectedParentCanon = updatedParentCanon;
                s.Hash = hash;
                s.DeclinedHash = null;
                return true;
            });
            if (!uploaded)
            {
                if (!s.Disposed && !_closed)
                    ShowStatus(L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), keepIfBusy: true, kind: ToastKind.Warning);
                return;
            }
            ShowStatus(L.F("저장됨 → 서버에 올림: {0}  ({1:HH:mm:ss}, {2})", FormatRemoteDisplay(name), DateTime.Now, HumanSize(data.Length)), kind: ToastKind.Success);
            if (lostSpecial != 0)
                ShowStatus(L.F("{0}: 원래 파일의 특수 권한({1})을 새 파일에 걸지 못했습니다. 필요하면 서버에서 chmod 로 다시 설정하세요.", FormatRemoteDisplay(name), SpecialBitsText(lostSpecial)), keepIfBusy: true, kind: ToastKind.Warning);
            if (ParentPath(s.Remote) == _cwd && !_busy) await NavigateAsync(_cwd);   // 목록의 크기·시각 갱신
        }
        // 실패는 전송 중이어도 버리지 않는다 — 전송이 끝날 때 결과 문구에 붙여 보인다 (저장이 서버에 안 갔는데 모르는 일이 없게)
        catch (OperationCanceledException) when (!_closed) { ShowStatus(L.F("자동 업로드 시간 초과: {0} (다시 저장하면 재시도)", FormatRemoteDisplay(name)), keepIfBusy: true, kind: ToastKind.Warning); }
        catch (Exception) when (_closed) { /* 탭이 닫힘 — Close 가 마지막으로 올리고 실패하면 알린다 */ }
        catch (Exception ex) { ShowStatus(L.F("자동 업로드 실패: {0} — {1} (다시 저장하면 재시도)", FormatRemoteDisplay(name), ex.Message), keepIfBusy: true, kind: ToastKind.Error); }
        finally { s.Uploading = false; }
    }

    /// <summary>
    /// 탭을 닫을 때(연결 잠금을 잡은 백그라운드에서): 저장했지만 아직 올리지 않은 편집을 올린다.
    /// 서버 파일이 바뀌었으면 묻지 못하므로 올리지 않는다. 올리지 못했으면 사용자에게 보일 사유(로컬 파일 위치 포함), 아니면 null
    /// </summary>
    /// <param name="locked">연결 잠금을 잡았음 — 못 잡았으면(다른 업로드가 멈춰 있음) 같은 연결에 겹쳐 쓰지 않고 올리지 못한 것으로 알린다</param>
    /// <param name="ct">닫기 전체 시간 제한 (CloseBudget) — 지나면 남은 것은 올리지 않고 알린다</param>
    private static async Task<string?> FlushEditOnCloseAsync(SftpClient? c, EditSession s, bool locked, CancellationToken ct, string? effectiveAuthUser, string? effectiveRunAs)
    {
        var displayRemote = FormatRemoteDisplay(s.Remote);
        try
        {
            if (ReadEditFile(s.Local) is not { } read) return null;
            var (data, hash) = read;
            if (hash == s.Hash) return null;   // 이미 올렸거나 바뀐 것 없음
            if (!locked || ct.IsCancellationRequested)
                return L.F("{0}\n→ 시간 안에 올리지 못했습니다. ({1})", displayRemote, s.Local);
            if (HasEditPrivilegeChanged(s.OpenedAuthUser, s.OpenedRunAs, effectiveAuthUser, effectiveRunAs))
                return L.F("{0}\n→ 편집을 열었을 때({1})와 현재 SFTP 권한({2})이 달라 닫을 때 올리지 않았습니다. 로컬 파일은 그대로 남아 있습니다. ({3})",
                    displayRemote, FormatEditIdentity(s.OpenedAuthUser, s.OpenedRunAs), FormatEditIdentity(effectiveAuthUser, effectiveRunAs), s.Local);
            if (c is not { IsConnected: true })
                return L.F("{0}\n→ 연결이 끊겨 올리지 못했습니다. ({1})", displayRemote, s.Local);
            // GetAttributes 는 취소를 모른다(응답 대기 최대 60초) — 기다리기만 멈추고, 연결은 Close 가 곧 닫는다
            var (nowIsLink, attr, actualCanon, actualParentCanon) = await Task.Run(() =>
            {
                var hasLStat = SftpRaw.LStatSupported && s.Remote.StartsWith('/');
                var lstat = hasLStat ? TryLStatAttributes(c, s.Remote) : null;
                var isLink = lstat is { IsSymbolicLink: true };
                if (!s.OpenedAsLink && isLink) return (true, (SftpFileAttributes?)null, (string?)null, (string?)null);
                var p = ParentPath(s.Remote);
                var parentCanon = p != "/" ? SftpRaw.TryCanonicalPath(c, p) : null;
                if (hasLStat && lstat == null) return (false, (SftpFileAttributes?)null, (string?)null, parentCanon);
                if (hasLStat && !isLink)
                {
                    var canon = SftpRaw.TryCanonicalPath(c, s.Remote);
                    return (false, lstat, canon, parentCanon);
                }
                var target = TryGetAttributes(c, s.Remote);
                if (target is { IsSymbolicLink: true }) return (true, (SftpFileAttributes?)null, (string?)null, parentCanon);
                var targetCanon = target != null ? SftpRaw.TryCanonicalPath(c, s.Remote) : null;
                return (isLink, target, targetCanon, parentCanon);
            }).WaitAsync(ct);
            if (IsNonUploadableTarget(attr))
                return $"{displayRemote}\n→ {(attr!.IsDirectory
                    ? L.F("업로드 대상이 폴더여서 중단했습니다: {0}", displayRemote)
                    : L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", displayRemote))} ({s.Local})";
            var conflict = ClassifyEditRemoteState(
                s.OpenedAsLink,
                nowIsLink,
                remoteMissing: attr == null,
                changedOnServer: attr != null && HasEditMetadataChanged(
                    s.RemoteMtime, s.RemoteSize, s.RemoteUserId, s.RemoteGroupId, s.RemoteMode,
                    attr.LastWriteTimeUtc, attr.Size, attr.UserId, attr.GroupId, SftpRaw.ModeOf(attr) & ModeAllMask));
            if (conflict == EditConflictKind.TurnedIntoSymlink)
                return L.F("{0}\n→ 편집 대상이 심볼릭 링크로 바뀌어 올리지 않았습니다. ({1})", displayRemote, s.Local);
            if (ClassifyEditCanonicalState(s.ExpectedCanon, actualCanon, s.ExpectedParentCanon, actualParentCanon, remoteMissing: attr == null) == EditConflictKind.TargetPathChanged)
                return L.F("{0}\n→ 편집 대상의 실제 경로가 바뀌어 올리지 않았습니다. ({1})", displayRemote, s.Local);
            if (conflict == EditConflictKind.BrokenSymlink)
                return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 사라져 올리지 않았습니다. ({1})", displayRemote, s.Local);
            if (conflict == EditConflictKind.RemoteMissing)
                return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 사라져 올리지 않았습니다. ({1})", displayRemote, s.Local);
            if (conflict == EditConflictKind.ChangedOnServer)
                return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 바뀌어 올리지 않았습니다. ({1})", displayRemote, s.Local);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(EditUploadTimeout(data.Length));
            var uploadPath = s.Remote;
            var uploadNoFollow = !nowIsLink;
            var (recheckIsLink, recheckCanon, recheckParentCanon) = await Task.Run(() =>
            {
                var p = ParentPath(s.Remote);
                var curParentCanon = p != "/" ? SftpRaw.TryCanonicalPath(c, p) : null;
                var hasLStat = SftpRaw.LStatSupported && s.Remote.StartsWith('/');
                var curIsLink = nowIsLink;
                if (!nowIsLink && hasLStat && TryLStatAttributes(c, s.Remote) is { IsSymbolicLink: true })
                    curIsLink = true;
                var curCanon = SftpRaw.TryCanonicalPath(c, s.Remote);
                return (curIsLink, curCanon, curParentCanon);
            }).WaitAsync(timeout.Token);
            if (!nowIsLink && recheckIsLink)
                return L.F("{0}\n→ 편집 대상이 심볼릭 링크로 바뀌어 올리지 않았습니다. ({1})", displayRemote, s.Local);
            if (ShouldAbortCanonicalRecheck(nowIsLink, remoteMissing: false, s.ExpectedCanon, recheckCanon, s.ExpectedParentCanon, recheckParentCanon))
                return L.F("{0}\n→ 편집 대상의 실제 경로가 바뀌어 올리지 않았습니다. ({1})", displayRemote, s.Local);
            if (nowIsLink && s.ExpectedCanon is { Length: > 0 } targetCanon)
            {
                uploadPath = targetCanon;
                uploadNoFollow = true;
            }
            await UploadOneAsync(c, () => new MemoryStream(data, writable: false), uploadPath,
                NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, timeout.Token,
                noFollowSymlink: uploadNoFollow);
            s.Hash = hash;
            return null;
        }
        catch (OperationCanceledException) { return L.F("{0}\n→ 시간 안에 올리지 못했습니다. ({1})", displayRemote, s.Local); }
        catch (Exception ex) { return $"{displayRemote}\n→ {ex.Message} ({s.Local})"; }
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

    /// <summary>
    /// 편집 임시 파일의 존재/잠금 여부와 스트리밍 SHA-256 해시를 반환한다 (전체 내용을 메모리에 올리지 않음).
    /// 파일이 없으면 (false, false, null), 잠겨 있거나 접근할 수 없으면 (true, true, null).
    /// </summary>
    internal static (bool Exists, bool Locked, string? Hash) TryHashEditFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
            return (true, false, hash);
        }
        catch (FileNotFoundException) { return (false, false, null); }
        catch (DirectoryNotFoundException) { return (false, false, null); }
        catch (IOException) { return (true, true, null); }
        catch (UnauthorizedAccessException) { return (true, true, null); }
    }

    /// <summary>
    /// 설정의 편집기로 연다 (비우면 Windows 기본 프로그램, 연결된 프로그램이 없으면 메모장).
    /// 실행될 수 있는 형식(.bat·.exe·.hta·.js 등)은 기본 프로그램으로 열지 않고 메모장으로 — 원격 파일이 이 PC 에서 실행되지 않게
    /// </summary>
    private void OpenInEditor(string local)
    {
        var editor = SettingsStore.Current.SftpEditor.Trim().Trim('"');
        try
        {
            if (editor.Length > 0) Process.Start(new ProcessStartInfo(editor, $"\"{local}\"") { UseShellExecute = true });
            else if (IsRiskyToOpen(local))
            {
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{local}\"") { UseShellExecute = true });
                ShowStatus(L.F("실행될 수 있는 형식이라 메모장으로 엽니다: {0}", Path.GetFileName(local)));
            }
            else Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{local}\"") { UseShellExecute = true }); }
            catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
        }
        catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
    }

    /// <summary>임시 폴더로 받은 파일을 기본 프로그램으로 열기. 실행될 수 있는 형식은 실행하지 않고 탐색기에서 선택만 한다</summary>
    private void OpenDownloaded(string local)
    {
        MarkFromInternet(local);
        try
        {
            if (IsRiskyToOpen(local))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{local}\"") { UseShellExecute = true });
                ShowStatus(L.F("실행될 수 있는 형식이라 열지 않고 폴더만 엽니다: {0}", Path.GetFileName(local)));
            }
            else Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 연결된 프로그램이 없음 → 메모장
            try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{local}\"") { UseShellExecute = true }); }
            catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
        }
        catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
    }

    /// <summary>
    /// 더블클릭(기본 프로그램)으로 열면 실행되는 형식인가 — 실행 파일·스크립트·바로 가기·설치 파일·도움말 등.
    /// 끝의 점·공백은 Windows 가 무시하므로 떼고 본다
    /// </summary>
    public static bool IsRiskyToOpen(string path)
    {
        var ext = Path.GetExtension(path.TrimEnd('.', ' ')).ToLowerInvariant();
        return ext.Length > 0 && RiskyExtensions.Contains(ext);
    }

    private static readonly HashSet<string> RiskyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".cpl", ".dll", ".ocx", ".sys", ".drv",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".ps1xml", ".psc1", ".vb", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".wsc", ".hta",
        ".msi", ".msp", ".mst", ".msc", ".msix", ".msixbundle", ".appx", ".appxbundle", ".application", ".appref-ms", ".xbap", ".vsto",
        ".lnk", ".url", ".website", ".scf", ".shb", ".shs", ".settingcontent-ms", ".library-ms", ".search-ms", ".searchconnector-ms",
        ".reg", ".inf", ".chm", ".hlp", ".jar", ".gadget", ".diagcab", ".xll", ".iso", ".img", ".vhd", ".vhdx",
        ".py", ".pyw", ".pyz", ".sh", ".bash", ".pl", ".rb", ".theme", ".themepack",
        // 빠져 있던 것: 원격 데스크톱 연결 파일(임의 서버로 드라이브 공유 연결)·Windows Sandbox 설정·MSH/PS2 스크립트·
        // 스크립틀릿·앱 설치 파일·Access DB(매크로)·바이트코드 등
        ".rdp", ".wsb", ".ws", ".sct", ".msh", ".msh1", ".msh2", ".mshxml", ".msh1xml", ".msh2xml", ".ps2", ".ps2xml", ".psc2",
        ".appinstaller", ".jnlp", ".ade", ".adp", ".mda", ".mdb", ".mde", ".accde", ".ins", ".isp", ".job", ".pyc", ".pyo", ".mof",
        ".mht", ".mhtml",
        ".udl", ".printerexport", ".iqy", ".dqy", ".oqy", ".rqy", ".xla", ".xlam", ".ppa", ".ppam", ".slk", ".cdxml", ".mjs", ".cjs", ".ahk", ".au3",
        ".deskthemepack", ".msrcincident", ".diagpkg", ".wll", ".accda", ".accdr", ".accdt", ".accdu",
    };

    /// <summary>%TEMP%\Nubis 폴더를 현재 사용자 + SYSTEM 전용 DACL 로 보호하고, 루트부터 leafDir 까지 모든 경로 구간이 재분석 지점이 아닌지 확인하며 생성한다</summary>
    internal static void EnsureProtectedTempRoot(string leafDir) =>
        EnsureProtectedTempRoot(Path.Combine(Path.GetTempPath(), "Nubis"), leafDir);

    internal static bool IsTrustedTempOwner(
        System.Security.Principal.SecurityIdentifier? owner,
        System.Security.Principal.SecurityIdentifier? currentUser)
    {
        if (owner == null) return false;
        if (currentUser != null && owner.Equals(currentUser)) return true;
        return owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid)
            || owner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid);
    }

    private static void EnsureTrustedTempOwner(string path)
    {
        if (!IsNtfsDrive(path) || !Directory.Exists(path)) return;
        try
        {
            var owner = new DirectoryInfo(path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Owner)
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier))
                as System.Security.Principal.SecurityIdentifier;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var currentUser = identity.User;
            if (!IsTrustedTempOwner(owner, currentUser))
                throw new IOException(L.T("임시 폴더의 소유자가 신뢰할 수 없는 계정이라 중단했습니다."));
        }
        catch (PlatformNotSupportedException) { }
        catch (IOException) { throw; }
        catch (Exception ex)
        {
            throw new IOException(L.F("임시 폴더 소유자를 확인하지 못했습니다: {0}", ex.Message), ex);
        }
    }

    internal static void EnsureProtectedTempRoot(string root, string leafDir)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullLeaf = Path.TrimEndingDirectorySeparator(Path.GetFullPath(leafDir));
        if (!string.Equals(fullLeaf, fullRoot, StringComparison.OrdinalIgnoreCase) && !IsUnder(fullLeaf, fullRoot))
            throw new IOException(L.T("임시 편집 경로가 허용된 폴더 범위를 벗어났습니다."));
        EnsureNotReparsePoint(fullRoot);

        System.Security.AccessControl.DirectorySecurity? sec = null;
        try
        {
            sec = new System.Security.AccessControl.DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var flags = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var user = identity.User;
            if (user != null)
                sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(user,
                    System.Security.AccessControl.FileSystemRights.FullControl, flags,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
                System.Security.AccessControl.FileSystemRights.FullControl, flags,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        }
        catch (PlatformNotSupportedException) { sec = null; }

        if (!Directory.Exists(fullRoot))
        {
            var pathRoot = Path.GetPathRoot(fullRoot);
            if (!string.IsNullOrEmpty(pathRoot))
            {
                var rest = fullRoot.Length > pathRoot.Length ? fullRoot[pathRoot.Length..] : "";
                var parts = rest.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                var curParent = pathRoot;
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    curParent = Path.Combine(curParent, parts[i]);
                    EnsureNotReparsePoint(curParent);
                    if (!Directory.Exists(curParent))
                        Directory.CreateDirectory(curParent);
                    EnsureNotReparsePoint(curParent);
                }
            }
            EnsureNotReparsePoint(fullRoot);
            try
            {
                if (sec != null && IsNtfsDrive(fullRoot))
                    FileSystemAclExtensions.Create(new DirectoryInfo(fullRoot), sec);
                else
                    Directory.CreateDirectory(fullRoot);
            }
            catch (PlatformNotSupportedException) { Directory.CreateDirectory(fullRoot); }
            catch (Exception ex) when (IsNtfsDrive(fullRoot))
            {
                throw new IOException(L.F("임시 폴더 권한을 보호하지 못했습니다: {0}", ex.Message), ex);
            }
            EnsureNotReparsePoint(fullRoot);
            EnsureTrustedTempOwner(fullRoot);
            if (sec != null && IsNtfsDrive(fullRoot))
            {
                try
                {
                    var di = new DirectoryInfo(fullRoot);
                    if (!di.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access).AreAccessRulesProtected)
                        di.SetAccessControl(sec);
                }
                catch (PlatformNotSupportedException) { }
                catch (Exception ex) when (IsNtfsDrive(fullRoot))
                {
                    throw new IOException(L.F("임시 폴더 권한을 보호하지 못했습니다: {0}", ex.Message), ex);
                }
            }
        }
        else
        {
            EnsureNotReparsePoint(fullRoot);
            EnsureTrustedTempOwner(fullRoot);
            try
            {
                if (sec != null)
                    new DirectoryInfo(fullRoot).SetAccessControl(sec);
            }
            catch (PlatformNotSupportedException) { }
            catch (Exception ex) when (IsNtfsDrive(fullRoot))
            {
                throw new IOException(L.F("임시 폴더 권한을 보호하지 못했습니다: {0}", ex.Message), ex);
            }
            catch { }
        }

        if (string.Equals(fullLeaf, fullRoot, StringComparison.OrdinalIgnoreCase))
            return;

        var rel = Path.GetRelativePath(fullRoot, fullLeaf);
        var cur = fullRoot;
        foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            EnsureNotReparsePoint(cur);
            if (!Directory.Exists(cur))
                Directory.CreateDirectory(cur);
            EnsureNotReparsePoint(cur);
            EnsureTrustedTempOwner(cur);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (SecureTempFile.HasReparsePoint(path))
            throw new IOException(L.T("임시 폴더가 심볼릭 링크/정션으로 바뀌어 있어 중단했습니다."));
    }

    private static bool IsNtfsDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            return string.Equals(new DriveInfo(root).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>받은 파일에 "인터넷에서 받음" 표시(Zone.Identifier, ZoneId=3) — Office 보호된 보기·SmartScreen 이 적용되게. 실패해도 무시</summary>
    private static void MarkFromInternet(string local)
    {
        try { File.WriteAllText(local + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch { /* FAT 등 대체 스트림이 없는 드라이브 */ }
    }

    // ===================== 패널 임시 폴더 (원격 파일 내용이 들어 있음) =====================

    private readonly List<string> _tempDirs = [];

    /// <summary>패널이 닫힐 때 지울 임시 폴더 (열기·끌어내기용으로 받은 파일 — sudo 로 읽은 파일 포함). 편집용은 닫을 때 남긴다 (IsEditTempDir)</summary>
    private void TrackTempDir(string dir) { lock (_tempDirs) _tempDirs.Add(dir); }

    private List<string> TakePanelTempDirs()
    {
        lock (_tempDirs)
        {
            var list = _tempDirs.ToList();
            _tempDirs.Clear();
            return list;
        }
    }

    /// <summary>편집용 임시 폴더(EditTempRoot 아래)인가 — 패널을 닫아도 지우지 않는다</summary>
    private static bool IsEditTempDir(string dir) => IsUnder(dir, EditTempRoot);

    /// <summary>dir 이 root 폴더 아래인가 (대소문자 무시, 경로 구분자 기준 — "sftp-edit2" 같은 이름은 아래로 보지 않음)</summary>
    public static bool IsUnder(string dir, string root)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (string.Equals(fullDir, trimmed, StringComparison.OrdinalIgnoreCase)) return false;
        var r = trimmed.EndsWith(Path.DirectorySeparatorChar) ? trimmed : trimmed + Path.DirectorySeparatorChar;
        return fullDir.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteTempDirs(IEnumerable<string?> dirs)
    {
        foreach (var d in dirs)
            if (!string.IsNullOrEmpty(d)) ForceDeleteDir(d);
    }

    /// <summary>임시 폴더가 존재하고 재분석 지점(심볼릭 링크·정션)이 아니며 소유자가 신뢰할 수 있는 계정인가</summary>
    internal static bool IsSafeTempDir(string path)
    {
        try
        {
            if (SecureTempFile.HasReparsePoint(path)) return false;
            if (!Directory.Exists(path)) return false;
            if (!IsNtfsDrive(path)) return true;
            var owner = new DirectoryInfo(path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Owner)
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier))
                as System.Security.Principal.SecurityIdentifier;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return IsTrustedTempOwner(owner, identity.User);
        }
        catch (PlatformNotSupportedException) { return true; }
        catch { return false; }
    }

    internal static bool IsSafeTempTree(string root)
    {
        if (SecureTempFile.HasReparsePoint(root)) return false;
        var nubisRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Nubis")));
        if (IsUnder(root, nubisRoot) && !IsSafeTempDir(nubisRoot)) return false;
        return IsSafeTempDir(root);
    }

    /// <summary>폴더 삭제 — 읽기 전용 사본(읽기 전용 속성)이 있으면 속성을 풀고 다시. 재분석 지점은 따라가지 않고 링크만 제거</summary>
    internal static void ForceDeleteDir(string d)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(d));
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || SecureTempFile.HasReparsePoint(parent)) return;
            if (!Directory.Exists(full)) return;
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(full, false);
                return;
            }
            Directory.Delete(full, true);
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(d));
                var parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent) || SecureTempFile.HasReparsePoint(parent)) return;
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(full, false);
                    return;
                }
                var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var f in Directory.EnumerateFiles(full, "*", opts))
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                Directory.Delete(full, true);
            }
            catch { }
        }
        catch { }
    }

    private static string OpenTempRoot => Path.Combine(Path.GetTempPath(), "Nubis", "sftp");

    /// <summary>
    /// 열기 사본 폴더를 정리 대상으로 보는 나이 — 이보다 오래 손대지 않은 폴더.
    /// 잠그지 않는 뷰어(메모장 등)로 열어 둔 사본이 금방 사라지지 않게 넉넉히 둔다
    /// </summary>
    public static readonly TimeSpan OpenCopyMaxAge = TimeSpan.FromHours(2);

    /// <summary>
    /// 열기 사본 폴더가 정리 대상인가 — root 아래(root 자신 제외)이고, 폴더·안의 파일 중 가장 늦은 쓰기 시각이 maxAge 보다 오래됨.
    /// (받는 중인 파일은 시각이 계속 갱신되므로 지워지지 않는다)
    /// </summary>
    public static bool IsStaleOpenCopy(string dir, string root, DateTime latestWriteUtc, DateTime nowUtc, TimeSpan maxAge)
    {
        if (!IsUnder(dir, root)) return false;
        return latestWriteUtc < nowUtc - maxAge;
    }

    /// <summary>OpenCopyMaxAge(2시간) 넘게 지난 열기용 임시 폴더 정리 (&lt;루트&gt;\&lt;호스트&gt;\&lt;임의 이름&gt;) — 다른 프로그램이 열고 있어 지우지 못하면 조용히 건너뜀</summary>
    private static void CleanupOpenTemp()
    {
        try
        {
            if (!IsSafeTempTree(OpenTempRoot)) return;
            var now = DateTime.UtcNow;
            foreach (var hostDir in Directory.GetDirectories(OpenTempRoot))
            {
                if (!IsSafeTempDir(hostDir)) continue;
                foreach (var d in Directory.GetDirectories(hostDir))
                {
                    if (!IsSafeTempDir(d)) continue;
                    var latest = LatestFileWriteUtc(d);
                    var dirTime = Directory.GetLastWriteTimeUtc(d);
                    if (IsStaleOpenCopy(d, OpenTempRoot, dirTime > latest ? dirTime : latest, now, OpenCopyMaxAge))
                        ForceDeleteDir(d);   // 읽기 전용 사본이 들어 있다
                }
                try { if (Directory.GetLastWriteTimeUtc(hostDir) < now - OpenCopyMaxAge && !Directory.EnumerateFileSystemEntries(hostDir).Any()) Directory.Delete(hostDir); } catch { }
            }
        }
        catch { }
    }

    /// <summary>VS Code 실행 파일 (설치돼 있지 않으면 null)</summary>
    public static string? FindVsCode()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// 7일 지난 편집 임시 폴더 정리. 이 프로세스의 어느 탭이든 편집 중인 폴더(ActiveEditDirs)와
    /// 7일 안에 저장된 파일이 있는 폴더(다른 Nubis 창·편집기에 열린 채 저장한 것 — 파일을 직접 쓰면 폴더 시각은 안 바뀐다)는 남긴다
    /// </summary>
    /// <summary>
    /// 앱 시작 때 한 번 백그라운드로 편집 임시 폴더를 정리한다 (편집을 안 하고 오래 두면 다음 편집까지 7일 지난 폴더가 쌓여 있음).
    /// 시작을 막지 않게 바로 돌아오고, 끝나는 Task 를 돌려준다 (실패는 삼킴). App 시작 코드에서 부른다
    /// </summary>
    public static Task CleanupTempOnStartup() => Task.Run(() =>
    {
        CleanupEditTemp();
        CleanupOpenTemp();
        CleanupDragTemp();
    });

    /// <summary>편집 임시 폴더를 남기는 기간 — 탭을 닫을 때 서버에 올리지 못한 편집본이 유일한 사본일 수 있어 넉넉히 둔다</summary>
    internal static readonly TimeSpan EditTempMaxAge = TimeSpan.FromDays(7);

    private static void CleanupEditTemp() => CleanupEditTemp(EditTempRoot, DateTime.UtcNow - EditTempMaxAge);

    /// <summary>
    /// root\&lt;호스트&gt;\&lt;임의 이름&gt; 중 cutoff 보다 오래된 편집 폴더를 지운다. 이 프로세스가 편집 중이거나(ActiveEditDirs)
    /// 다른 인스턴스가 잠금 파일을 열어 둔 폴더는 오래돼 보여도 건너뛴다
    /// </summary>
    internal static void CleanupEditTemp(string root, DateTime cutoff)
    {
        try
        {
            if (!IsSafeTempTree(root)) return;
            foreach (var hostDir in Directory.GetDirectories(root))
            {
                if (!IsSafeTempDir(hostDir)) continue;
                foreach (var d in Directory.GetDirectories(hostDir))
                    if (IsSafeTempDir(d) && !IsEditDirHeld(d) && Directory.GetLastWriteTimeUtc(d) < cutoff && LatestFileWriteUtc(d) < cutoff && !IsEditDirLocked(d))
                        ForceDeleteDir(d);
            }
        }
        catch { }
    }

    private static DateTime LatestFileWriteUtc(string dir)
    {
        try
        {
            if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                return DateTime.MaxValue;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(dir, "*", opts)
                .Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        }
        catch { return DateTime.MaxValue; }   // 못 읽으면 지우지 않는다
    }

    /// <summary>
    /// 아래 상태 줄에 잠깐 알림. 전송 중이면 기본은 버리고(진행 표시를 가리지 않게),
    /// keepIfBusy 면 전송이 끝날 때 결과 문구에 붙인다 (자동 업로드 실패처럼 놓치면 안 되는 알림)
    /// </summary>
    /// <param name="kind">알림 종류 — 상태 줄 아이콘. 경고 · 실패는 토스트로도 띄운다 (편집기에서 저장하느라 패널을 안 보고 있을 때도 알게)</param>
    private async void ShowStatus(string text, bool keepIfBusy = false, ToastKind kind = ToastKind.Info)
    {
        var toast = (kind is ToastKind.Error or ToastKind.Warning) && !_closed;
        if (_busy)
        {
            if (keepIfBusy && !(_pendingNotice?.Contains(text, StringComparison.Ordinal) ?? false))
                _pendingNotice = AppendNotice(_pendingNotice, text);
            if (toast && keepIfBusy) Toast.Show(text, kind, 6000);   // 상태 줄은 진행 표시 중 — 토스트로는 바로 알린다
            return;
        }
        var seq = ++_statusSeq;
        TransferBar.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Collapsed;
        // 알림에는 진행 막대를 보이지 않는다 (가득 찬 막대가 전송 완료처럼 보이지 않게)
        TransferProgress.Visibility = Visibility.Collapsed;
        TransferProgress.IsIndeterminate = false;
        TransferProgress.Value = 1;
        SetStatusIcon(kind);
        if (toast) Toast.Show(text, kind, 6000);
        TransferText.Text = text;
        TransferText.ToolTip = text;
        await Task.Delay(7000);
        if (!_busy && seq == _statusSeq) TransferBar.Visibility = Visibility.Collapsed;
    }
}
