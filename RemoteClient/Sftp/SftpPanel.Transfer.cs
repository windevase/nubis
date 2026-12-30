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
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Nubis;

public partial class SftpPanel
{
    // ===================== 업로드 =====================

    /// <summary>놓을 위치: 폴더 행 위면 그 폴더, 아니면 현재 폴더</summary>
    private string DropTarget(DragEventArgs e) =>
        (e.OriginalSource as FrameworkElement)?.DataContext is SftpItem { IsDir: true } dir ? dir.FullName : _cwd;

    /// <summary>이 패널에서 끌어낸 항목을 같은 패널에 다시 놓는 경우 (받았다가 그대로 다시 올리게 되므로 막는다)</summary>
    private bool IsOwnDrag(IDataObject data)
    {
        try
        {
            return data.GetDataPresent(SftpDragData.SourceFormat) && data.GetData(SftpDragData.SourceFormat) as string == _panelId;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var ok = !IsTransferBusy && _cwd.Length > 0 && e.Data.GetDataPresent(DataFormats.FileDrop) && !IsOwnDrag(e.Data);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok)
        {
            DropHintText.Text = L.F("{0} 에 업로드", FormatRemoteDisplay(DropTarget(e)));
            DropHint.Visibility = Visibility.Visible;
        }
        else if (IsTransferBusy && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DropHintText.Text = L.T("다른 전송이 진행 중입니다. 끝난 뒤 다시 놓아 주세요.");
            DropHint.Visibility = Visibility.Visible;
        }
        else DropHint.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (IsTransferBusy) { ShowBusyHint(); return; }
        if (_cwd.Length == 0 || IsOwnDrag(e.Data)) return;
        var target = DropTarget(e);
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        // 다른 SFTP 패널에서 끌어온 경우 여기서 GetData 가 원본 서버에서 임시 폴더로 받아 온다 (서버 간 복사)
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            {
                if (IsTransferBusy || !CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
                {
                    if (!_closed) ShowStatus(L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), kind: ToastKind.Warning);
                    return;
                }
                await UploadAsync(paths, target);
            }
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            ShowStatus(L.F("업로드 실패: {0}", ex.Message), kind: ToastKind.Error);
        }
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        if (IsTransferBusy) { ShowBusyHint(); return; }   // 파일을 다 고른 뒤에 말없이 무시되지 않게
        if (_cwd.Length == 0) return;   // 아직 목록을 못 열었음 — 파일을 다 고른 뒤 말없이 무시되지 않게 창을 띄우지 않는다
        var target = _cwd;
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.F("{0} 에 업로드할 파일", target) };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
            !string.Equals(_cwd, target, StringComparison.Ordinal)) return;
        if (IsTransferBusy) { ShowBusyHint(); return; }   // 고르는 사이 다른 전송이 시작됨
        await UploadAsync(dlg.FileNames, target);
    }

    private async Task UploadAsync(string[] localPaths, string target)
    {
        if (IsTransferBusy || target.Length == 0) return;
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        await RunTrackedTransferAsync(async () =>
        {
        // 준비(폴더 훑기·서버에 같은 이름이 있는지 확인)도 오래 걸릴 수 있어 처음부터 전송 중으로 표시한다 —
        // 화면이 멈춘 것처럼 보이지 않게, 그 사이 두 번째 업로드·사용자 전환이 끼어들지 않게
        var ct = BeginTransfer(L.T("업로드 목록 확인 중..."), 0);
        var tseq = _statusSeq;   // 늦게 도착한 진행 보고가 끝난 뒤의 결과 문구를 덮지 않게
        try
        {
            var c = await ClientAsync();
            if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                !ReferenceEquals(_client, c) || !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
            {
                EndTransfer(_closed ? null : L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), ToastKind.Warning);
                return;
            }

            // 전송 계획: (로컬 파일, 원격 경로, 크기) + 만들 폴더
            var (files, dirs, unreadable) = await Task.Run(() => PlanUpload(localPaths, target, ct), ct);
            var skipNote = unreadable > 0 ? L.F("(읽을 수 없는 폴더·파일·링크 {0}개는 건너뜀)", unreadable) : null;

            // 이미 있는 파일 (폴더 안의 파일까지): 덮어쓰기 / 건너뛰기 / 취소.
            // 파일이 많으면 파일마다 묻지 않고 대상 폴더 목록을 한 번씩 읽어 판단한다 (수천 개면 왕복만 수 분 걸렸다)
            var names = files.Count >= RemoteNameCache.BatchThreshold ? new RemoteNameCache(p => ListNames(c, p)) : null;
            var existing = await Task.Run(() =>
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var exists = names?.Exists(f.Remote) ?? (SftpRaw.LStatSupported && f.Remote.StartsWith('/') ? TryLStatAttributes(c, f.Remote) != null : c.Exists(f.Remote));
                    if (exists) set.Add(f.Remote);
                }
                return set;
            }, ct);
            var choice = -1;
            if (existing.Count > 0)
            {
                choice = Dialog.Choose(Window.GetWindow(this), L.F("서버에 같은 이름의 파일이 {0}개 있습니다.", existing.Count), L.T("업로드"),
                    L.T("덮어쓰기"), L.T("건너뛰기"), L.T("취소"), MessageBoxImage.Question,
                    string.Join("\n", existing.Take(15).Select(FormatRemoteDisplay)) + (existing.Count > 15 ? "\n..." : ""));
                if (choice is -1 or 2) { EndTransfer(null); return; }
                if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                    !ReferenceEquals(_client, c) || !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
                {
                    EndTransfer(L.T("세션이나 권한이 바뀌어 업로드를 중단했습니다."), ToastKind.Warning);
                    return;
                }
                if (choice == 1) files = files.Where(f => !existing.Contains(f.Remote)).ToList();
            }
            if (files.Count == 0 && dirs.Count == 0) { EndTransfer(skipNote); return; }

            var total = files.Sum(f => f.Size);
            long done = 0;
            TransferText.Text = L.F("업로드 준비 ({0}개, {1})", files.Count, HumanSize(total));
            TransferProgress.IsIndeterminate = total == 0;
            TransferProgress.Value = 0;
            await Task.Run(() =>
            {
                foreach (var d in dirs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (SftpRaw.LStatSupported && d.StartsWith('/'))
                    {
                        var now = TryLStatAttributes(c, d);
                        if (now != null)
                        {
                            if (now.IsDirectory && !now.IsSymbolicLink) continue;
                            throw new IOException(L.F("업로드 대상 폴더 경로가 심볼릭 링크이거나 폴더가 아닙니다: {0}", FormatRemoteDisplay(d)));
                        }
                    }
                    else if (names?.Exists(d) ?? c.Exists(d))
                    {
                        continue;
                    }
                    if (SftpRaw.MkDirSupported && d.StartsWith('/')) SftpRaw.CreateDirectory(c, d);
                    else c.CreateDirectory(d);
                    names?.Created(d);
                }
            }, ct);
            var meter = new TransferMeter(total);
            var modeNotes = new List<string>();   // 원래 파일의 특수 권한(setuid·setgid·sticky)을 새 파일에 못 건 경우
            for (var n = 0; n < files.Count; n++)
            {
                var (local, remote, size, selectedRoot) = files[n];
                var label = L.F("업로드 {0}  [{1}/{2}]", Path.GetFileName(local), n + 1, files.Count);
                TransferText.Text = $"{label}  ({meter.Detail(done)})";
                var baseDone = done;
                // 화면 갱신은 0.25초에 한 번만 UI 스레드로 (보고마다 올리면 빠른 전송에서 UI 스레드가 바빠진다)
                var progress = ThrottledProgress<Renci.SshNet.UploadFileProgressReport>.OnDispatcher(Dispatcher, r =>
                {
                    if (tseq != _statusSeq) return;   // 전송이 이미 끝남
                    var now = baseDone + (long)r.TotalBytesUploaded;
                    SetProgress(now, total);
                    TransferText.Text = $"{label}  ({meter.Detail(now)})";
                });
                // 승인한 기존 파일만 덮어쓰기를 허용하고, 파일 심볼릭 링크는 따라가지 않는다
                var (knownMissing, allowFallbackOverwrite) = UploadOverwritePolicy(choice, existing.Contains(remote));
                await UploadOneAsync(c, () => OpenLocalUploadStream(local, selectedRoot), remote, progress, ct,
                    knownMissing: knownMissing,
                    noFollowSymlink: true,
                    allowFallbackOverwrite: allowFallbackOverwrite,
                    onSpecialBitsLost: bits => { lock (modeNotes) modeNotes.Add(L.F("{0}: 원래 파일의 특수 권한({1})을 새 파일에 걸지 못했습니다. 필요하면 서버에서 chmod 로 다시 설정하세요.", FormatRemoteDisplay(Path.GetFileName(remote)), SpecialBitsText(bits))); });
                InvalidateCleanEdits(remote, isDir: false);
                done += size;
                SetProgress(done, total);
            }
            string? modeNote;
            lock (modeNotes) modeNote = modeNotes.Count == 0 ? null : string.Join(" ", modeNotes.Take(3)) + (modeNotes.Count > 3 ? " ..." : "");
            EndTransfer(L.F("업로드 완료: {0}개 ({1}) → {2}", files.Count, HumanSize(total), FormatRemoteDisplay(target)) + (skipNote != null ? " " + skipNote : "") + (modeNote != null ? " " + modeNote : ""),
                modeNote != null ? ToastKind.Warning : ToastKind.Success);
        }
        catch (OperationCanceledException) { EndTransfer(L.T("업로드를 취소했습니다.")); }
        catch (Exception ex) { EndTransfer(L.F("업로드 실패: {0}", ex.Message), ToastKind.Error); }
        });
        if (!_closed) await NavigateAsync(_cwd);
    }

    /// <summary>업로드 덮어쓰기 정책: 사용자가 덮어쓰기(choice==0)를 승인하고 사전에 존재하던 파일만 fallback 덮어쓰기를 허용한다</summary>
    internal static (bool KnownMissing, bool AllowFallbackOverwrite) UploadOverwritePolicy(int choice, bool existedBefore)
    {
        var approvedOverwrite = choice == 0 && existedBefore;
        return (!approvedOverwrite, approvedOverwrite);
    }

    /// <summary>
    /// 업로드 계획: 올릴 파일(로컬, 원격 경로, 크기)과 만들 폴더. 폴더는 하위까지 훑는다 (백그라운드 스레드에서).
    /// 폴더 안에서 읽을 수 없는 하위 폴더·파일과 링크(정션·심볼릭 링크) 폴더는 건너뛰고 개수를 Skipped 로 — 하나 때문에 전체가 실패하지 않게
    /// </summary>
    internal static (List<(string Local, string Remote, long Size, string Root)> Files, List<string> Dirs, int Skipped) PlanUpload(string[] localPaths, string target, CancellationToken ct)
    {
        var files = new List<(string Local, string Remote, long Size, string Root)>();
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddUniqueRemote(string remote)
        {
            if (!seen.Add(remote))
                throw new InvalidOperationException(L.F("업로드 대상 경로가 중복되어 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        }
        var skipped = 0;
        foreach (var p in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            var name = Path.GetFileName(full);
            // 드라이브 루트(C:\)는 이름이 비어 대상 폴더에 드라이브 전체가 풀려 올라간다 — 받지 않는다
            if (string.IsNullOrEmpty(name))
                throw new InvalidOperationException(L.F("드라이브 전체는 업로드할 수 없습니다: {0}", p));
            if (ValidateRemoteName(name) is { } bad)
                throw new InvalidOperationException(bad);
            if (IsLocalLink(new DirectoryInfo(full)) || IsLocalLink(new FileInfo(full)))
            {
                skipped++;
                continue;
            }
            if (Directory.Exists(full))
            {
                var root = Combine(target, name);
                AddUniqueRemote(root);
                dirs.Add(root);
                var scan = ScanLocalFolder(full, ct);
                foreach (var d in scan.Dirs)
                {
                    var remoteDir = Combine(root, d);
                    AddUniqueRemote(remoteDir);
                    dirs.Add(remoteDir);
                }
                foreach (var f in scan.Files)
                {
                    var remoteFile = Combine(root, f.Rel);
                    AddUniqueRemote(remoteFile);
                    files.Add((f.Local, remoteFile, f.Size, full));
                }
                skipped += scan.Skipped;
            }
            else if (File.Exists(full))
            {
                var remoteFile = Combine(target, name);
                AddUniqueRemote(remoteFile);
                files.Add((full, remoteFile, new FileInfo(full).Length, full));
            }
        }
        return (files, dirs, skipped);
    }

    internal static FileStream OpenLocalUploadStream(string local, string selectedRoot)
    {
        var fullLocal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(Path.GetFullPath(local)));
        var fullRoot = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(Path.GetFullPath(selectedRoot)));
        var isRootFile = string.Equals(fullLocal, fullRoot, StringComparison.OrdinalIgnoreCase);
        if (!isRootFile && !IsUnder(fullLocal, fullRoot))
            throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));

        if (!McpHelpers.TryOpenNonLinkPath(fullRoot, requireDirectory: !isRootFile, out var rootFinalRaw, out var rootIsLink) ||
            rootIsLink || string.IsNullOrEmpty(rootFinalRaw))
            throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));

        if (isRootFile)
        {
            if (Directory.Exists(fullLocal))
                throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));
        }
        else
        {
            var rel = Path.GetRelativePath(fullRoot, fullLocal);
            var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var cur = fullRoot;
            for (var i = 0; i < parts.Length; i++)
            {
                cur = Path.Combine(cur, parts[i]);
                FileSystemInfo info = i < parts.Length - 1 ? new DirectoryInfo(cur) : new FileInfo(cur);
                if (IsLocalLink(info))
                    throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));
            }
        }

        var rootFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(rootFinalRaw));
        var expectedFinal = isRootFile
            ? rootFinal
            : Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(Path.GetFullPath(Path.Combine(rootFinal, Path.GetRelativePath(fullRoot, fullLocal)))));

        // FILE_FLAG_OPEN_REPARSE_POINT 를 쓰지 않는다 — OneDrive 클라우드 파일(target == null)이 정상적으로 내려받아지게
        var fs = new FileStream(fullLocal, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if ((File.GetAttributes(fs.SafeFileHandle) & FileAttributes.Directory) != 0)
                throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));
            var actualFinalRaw = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
            if (actualFinalRaw == null)
                throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));
            var actualFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(actualFinalRaw));
            if (!string.Equals(actualFinal, expectedFinal, StringComparison.OrdinalIgnoreCase))
                throw new IOException(L.F("업로드 도중 로컬 경로가 심볼릭 링크/정션으로 바뀌어 중단했습니다: {0}", local));
            return fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>정션·심볼릭 링크(파일·폴더)인가 — 핸들에 FILE_FLAG_OPEN_REPARSE_POINT 로 FSCTL_GET_REPARSE_POINT 를 읽어 \??\Volume{GUID}\ 마운트 포인트까지 잡고, OneDrive 클라우드 파일(target == null)은 링크가 아니다</summary>
    internal static bool IsLocalLink(FileSystemInfo e)
    {
        FileAttributes attr;
        try { attr = e.Attributes; }
        catch { return false; }
        if (attr == (FileAttributes)(-1) || (attr & FileAttributes.ReparsePoint) == 0) return false;
        return !McpHelpers.TryOpenNonLinkPath(e.FullName, requireDirectory: false, out _, out _);
    }

    /// <summary>훑기 한도에 이르렀는가 — 파일과 폴더를 합쳐 센다 (이미 모은 개수가 한도 이상이면 하나 더 담을 수 없다)</summary>
    internal static bool LocalScanLimitHit(int files, int dirs, int max) => (long)files + dirs >= max;

    /// <summary>ScanLocalFolder 가 파일·폴더 수 한도(maxFiles)를 넘어 멈췄다</summary>
    public sealed class LocalScanLimitException : Exception;

    /// <summary>
    /// 로컬 폴더를 하위까지 훑는다. Dirs·Files 의 Rel 은 root 기준 "/" 구분 상대 경로 (폴더는 부모가 먼저).
    /// 숨김·시스템 파일도 포함한다. 열 수 없는 하위 폴더(권한 없음)·크기를 못 읽는 파일·링크(정션·심볼릭 링크 폴더·파일 — 순환·밖으로 나감)는
    /// 건너뛰고 Skipped 로 센다. root 자체를 못 열면 예외 (사용자가 고른 폴더라 조용히 비우지 않는다).
    /// maxFiles 를 넘는 파일·폴더(합계)를 찾으면 더 훑지 않고 <see cref="LocalScanLimitException"/> (MCP 업로드가 수십만 개를 끝까지 세지 않게)
    /// </summary>
    public static (List<string> Dirs, List<(string Local, string Rel, long Size)> Files, int Skipped) ScanLocalFolder(string root, CancellationToken ct = default,
        int maxFiles = int.MaxValue)
    {
        var dirs = new List<string>();
        var files = new List<(string Local, string Rel, long Size)>();
        var skipped = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        string Rel(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts).ToList(); }
            catch (Exception ex) when (dir != root && ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                skipped++;   // 열 수 없는 하위 폴더 — 원격에 빈 폴더도 만들지 않는다
                continue;
            }
            if (dir != root)
            {
                if (LocalScanLimitHit(files.Count, dirs.Count, maxFiles)) throw new LocalScanLimitException();   // 폴더도 한도에 포함
                dirs.Add(Rel(dir));
            }
            var subdirs = new List<string>();
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (e is DirectoryInfo d)
                    {
                        // 정션·심볼릭 링크 폴더는 따라가지 않는다 (OneDrive 클라우드 파일 같은 다른 재분석 지점은 LinkTarget 이 null 이라 그대로 훑는다)
                        if (IsLocalLink(d)) { skipped++; continue; }
                        subdirs.Add(d.FullName);
                    }
                    else if (e is FileInfo f)
                    {
                        // 파일 심볼릭 링크는 따라가지 않는다 (폴더 링크와 같은 이유 — 링크가 가리키는 밖의 파일(비밀 키 등)이 원격에 올라가지 않게). 건너뛴 수에 포함
                        if (IsLocalLink(f)) { skipped++; continue; }
                        if (LocalScanLimitHit(files.Count, dirs.Count, maxFiles)) throw new LocalScanLimitException();
                        files.Add((f.FullName, Rel(f.FullName), f.Length));
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { skipped++; }
            }
            // 이름순으로 훑게 (스택이라 거꾸로 넣는다)
            subdirs.Sort(StringComparer.OrdinalIgnoreCase);
            for (var i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
        return (dirs, files, skipped);
    }

    // ===================== 다운로드 =====================

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        if (items.Count == 0) return;
        if (IsTransferBusy) { ShowBusyHint(); return; }
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("다운로드할 폴더 선택"), InitialDirectory = downloads };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs)) return;
        if (IsTransferBusy) { ShowBusyHint(); return; }
        await DownloadAsync(items, dlg.FolderName, openWhenDone: false);
    }

    private async void OnOpenItem(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not SftpItem item) return;
        if (item.IsDir) await NavigateAsync(item.FullName);
        else await EditFileAsync(item);
    }

    private async void OnOpenCopy(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not SftpItem { IsDir: false } item) return;
        if (item.IsSpecial) { ShowStatus(L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", item.Name)); return; }
        await OpenFileAsync(item);
    }

    /// <summary>임시 폴더로 받아 기본 프로그램으로 열기 (로그·설정 파일 확인용)</summary>
    private async Task OpenFileAsync(SftpItem item)
    {
        if (IsTransferBusy) { ShowBusyHint(); return; }
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        if (item.Size > 200L * 1024 * 1024 &&
            Dialog.Show(Window.GetWindow(this)!, L.F("{0} 파일입니다. 받아서 열까요?", HumanSize(item.Size)), L.T("열기"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs)) return;
        if (IsTransferBusy) { ShowBusyHint(); return; }
        string dir;
        try
        {
            await Task.Run(CleanupOpenTemp);   // 이전에 연 사본 폴더 정리 (새 폴더를 만들기 전에 끝내 경쟁을 막는다)
            // 주소는 경로에 그대로 쓰지 않는다 (IPv6 의 ':' 등)
            var host = SafeLocalName(_getAuth()?.Host.Address ?? "sftp");
            dir = Path.Combine(OpenTempRoot, host, Guid.NewGuid().ToString("N")[..8]);
            EnsureProtectedTempRoot(dir);
        }
        catch (Exception ex) { ShowStatus(L.F("다운로드 실패: {0}", ex.Message), kind: ToastKind.Error); return; }
        TrackTempDir(dir);   // 패널이 닫힐 때 지운다
        await DownloadAsync(new List<SftpItem> { item }, dir, openWhenDone: true);
    }

    private async Task DownloadAsync(List<SftpItem> items, string localDir, bool openWhenDone)
    {
        if (IsTransferBusy) return;
        List<(SftpItem, string)> plan;
        try
        {
            // 선택한 항목끼리(대소문자만 다른 이름·a:b 와 a_b) 또는 이미 있는 파일과 겹치면 "이름 (1)" — 조용히 덮어쓰지 않게
            var targets = UniqueTargets(items.Select(i => (i.Name, i.IsDir)), localDir, LocalEntryExists);
            plan = items.Zip(targets, (i, t) => (i, t)).ToList();
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, kind: ToastKind.Error);
            return;
        }
        var files = await DownloadCoreAsync(plan, localDir, localDir);
        // 받는 사이 탭이 닫혔으면 열지 않는다 (Close 가 임시 폴더를 지우는 중 — 닫은 탭의 파일이 뒤늦게 열리지 않게)
        if (files == null || _closed) return;
        try
        {
            if (openWhenDone && files.Count == 1)
            {
                // "읽기 전용 사본" — 편집기에서 고쳐 저장해도 서버에 올라가지 않으므로 저장부터 막아 착각하지 않게
                try { File.SetAttributes(files[0], File.GetAttributes(files[0]) | FileAttributes.ReadOnly); } catch { }
                OpenDownloaded(files[0]);
            }
            else if (SettingsStore.Current.SftpOpenFolderAfterDownload)
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{localDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowStatus(ex.Message, kind: ToastKind.Error); }
    }

    /// <summary>다운로드 대상 폴더가 링크/정션이 아니며 rootFinal 안에 포함되는지 확인한다</summary>
    internal static string VerifyDownloadDirectoryContained(string dir, string rootFinal)
    {
        if (!McpHelpers.TryOpenNonLinkPath(dir, requireDirectory: true, out var dirFinalRaw, out _) ||
            string.IsNullOrEmpty(dirFinalRaw))
            throw new IOException(L.T("다운로드 대상 폴더가 심볼릭 링크/정션이거나 접근할 수 없어 중단했습니다."));
        var rootTrimmed = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(rootFinal));
        var rootPrefix = Path.EndsInDirectorySeparator(rootTrimmed)
            ? rootTrimmed
            : rootTrimmed + Path.DirectorySeparatorChar;
        var dirFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(dirFinalRaw));
        if (!string.Equals(dirFinal, rootTrimmed, StringComparison.OrdinalIgnoreCase) &&
            !dirFinal.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException(L.T("다운로드 대상 폴더가 심볼릭 링크/정션으로 바뀌어 허용된 범위를 벗어났습니다."));
        return dirFinal;
    }

    /// <summary>임시(.part) 파일을 기존 파일·링크를 덮어쓰지 않고 고유한 최종 경로로 이동하고 실제 저장된 경로를 돌려준다</summary>
    internal static string MovePartToUniqueDestination(string part, string local)
    {
        const int maxAttempts = 1000;
        for (var i = 0; i < maxAttempts; i++)
        {
            var dest = UniquePath(local, isDir: false);
            try
            {
                File.Move(part, dest, overwrite: false);
                return dest;
            }
            catch (IOException) when (LocalEntryExists(dest))
            {
                // 동시 생성·링크 충돌 — 새 번호로 다시 시도
            }
        }
        throw new IOException(L.T("겹치지 않는 다운로드 파일 이름을 만들지 못했습니다."));
    }

    /// <summary>
    /// (원격 항목, 받을 로컬 경로) 목록을 받는다. 폴더는 하위까지. 성공하면 받은 로컬 파일 목록, 실패·취소면 null.
    /// 모든 로컬 경로는 <paramref name="localDir"/> 안이어야 한다.
    /// </summary>
    private Task<List<string>?> DownloadCoreAsync(List<(SftpItem Item, string Local)> plan, string localDir, string destLabel,
        int? expectedGen = null, string? expectedAuthUser = null, string? expectedRunAs = null)
    {
        if (IsTransferBusy) return Task.FromResult<List<string>?>(null);
        var capturedGen = expectedGen ?? Volatile.Read(ref _sessionGen);
        var capturedAuthUser = expectedGen.HasValue ? expectedAuthUser : _getAuth()?.User;
        var capturedRunAs = expectedGen.HasValue ? expectedRunAs : _runAs;
        return RunTrackedTransferAsync<List<string>?>(async () =>
        {
        // 연결을 기다리기 전에 전송 중으로 표시 — 그 사이 다른 전송이 끼어들어 서로의 상태(_busy·_cts)를 지우지 않게
        var ct = BeginTransfer(L.T("다운로드 목록 확인 중..."), 0);
        var tseq = _statusSeq;   // 늦게 도착한 진행 보고가 끝난 뒤의 결과 문구를 덮지 않게
        try
        {
            var c = await ClientAsync();
            if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                !ReferenceEquals(_client, c) || !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
            {
                EndTransfer(_closed ? null : L.T("세션이나 권한이 바뀌어 다운로드를 중단했습니다."), ToastKind.Warning);
                return null;
            }

            if (!McpHelpers.TryOpenNonLinkPath(localDir, requireDirectory: true, out var rootFinalRaw, out _) ||
                string.IsNullOrEmpty(rootFinalRaw))
                throw new IOException(L.T("다운로드 대상 폴더가 심볼릭 링크/정션이거나 접근할 수 없어 중단했습니다."));
            var rootFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(rootFinalRaw)) + Path.DirectorySeparatorChar;

            var files = new List<(string Remote, string Local, long Size)>();
            var dirs = new List<string>();
            var skipped = new List<string>();
            await Task.Run(() =>
            {
                // 직접 고른 파일의 속성 확인은 병렬로 — 하나씩 물으면 수천 개를 골랐을 때(Ctrl+A) 받기 전 왕복만 수 분 걸렸다.
                // 못 읽은 것은 Plan 이 다시 물어 원래 오류(없음·권한)를 보인다
                var known = new System.Collections.Concurrent.ConcurrentDictionary<string, SftpFileAttributes>(StringComparer.Ordinal);
                var top = plan.Where(p => !p.Item.IsDir).Select(p => p.Item.FullName).ToList();
                if (top.Count > 1)
                    Parallel.ForEach(top, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, f =>
                    {
                        try { known[f] = c.GetAttributes(f); } catch { }
                    });
                foreach (var (i, local) in plan)
                    Plan(c, i.FullName, i.IsDir, local, files, dirs, skipped, ct, known.GetValueOrDefault(i.FullName), allowRootSymlink: i.IsLink);

                // 원격 이름에서 만든 경로가 선택한 폴더 밖으로 나가지 않는지 확인
                var root = Path.GetFullPath(localDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (files.Any(f => !Path.GetFullPath(f.Local).StartsWith(root, StringComparison.OrdinalIgnoreCase)) ||
                    dirs.Any(d => !Path.GetFullPath(d).StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(L.T("허용되지 않는 파일 이름이 있어 다운로드를 중단했습니다."));
                // 폴더 만들기도 여기서 — 하위 폴더가 수천 개면 UI 스레드가 멈췄다
                foreach (var d in dirs)
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(d);
                    VerifyDownloadDirectoryContained(d, rootFinal);
                }
            }, ct);

            var total = files.Sum(f => f.Size);
            long done = 0;
            var savedFiles = new List<string>(files.Count);
            var meter = new TransferMeter(total);
            for (var n = 0; n < files.Count; n++)
            {
                var (remote, local, size) = files[n];
                var label = L.F("다운로드 {0}  [{1}/{2}]", Path.GetFileName(local), n + 1, files.Count);
                TransferText.Text = $"{label}  ({meter.Detail(done)})";
                var baseDone = done;
                var progress = ThrottledProgress<Renci.SshNet.DownloadFileProgressReport>.OnDispatcher(Dispatcher, r =>
                {
                    if (tseq != _statusSeq) return;   // 전송이 이미 끝남
                    var now = baseDone + (long)r.TotalBytesDownloaded;
                    SetProgress(now, total);
                    TransferText.Text = $"{label}  ({meter.Detail(now)})";
                });
                // 받는 중에는 .part 로 쓰고 다 받은 뒤 이름을 바꾼다 (취소·실패 때 반쯤 받은 파일이 남지 않게).
                // .part 이름은 겹치지 않게 — 같은 폴더의 "x.part" 파일을 "x" 받는 중에 덮어쓰지 않게
                VerifyDownloadDirectoryContained(Path.GetDirectoryName(local)!, rootFinal);
                var part = $"{local}.{Guid.NewGuid().ToString("N")[..8]}.part";
                var partCreated = false;
                try
                {
                    await using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        partCreated = true;
                        await c.DownloadFileAsync(remote, fs, progress, ct);
                    }
                    var dest = MovePartToUniqueDestination(part, local);
                    partCreated = false;
                    // 다른 서버에서 받은 파일 — "인터넷에서 받음" 표시로 실행 파일은 SmartScreen, 문서는 보호된 보기가 적용되게 (탐색기로 끌어낸 파일 포함)
                    MarkFromInternet(dest);
                    savedFiles.Add(dest);
                }
                catch
                {
                    if (partCreated) try { File.Delete(part); } catch { }
                    throw;
                }
                done += size;
                SetProgress(done, total);
            }

            EndTransfer(L.F("다운로드 완료: {0}개 ({1}) → {2}", savedFiles.Count, HumanSize(total), destLabel) +
                        (skipped.Count > 0 ? " " + L.F("(폴더 링크·끊긴 링크·특수 파일 {0}개는 건너뜀)", skipped.Count) : ""), ToastKind.Success);
            return savedFiles;
        }
        catch (OperationCanceledException) { EndTransfer(L.T("다운로드를 취소했습니다.")); }
        catch (Exception ex) { EndTransfer(L.F("다운로드 실패: {0}", ex.Message), ToastKind.Error); }
        return null;
        });
    }

    /// <summary>안내를 띄우기 전 문구 — 안내가 떠 있는 동안 또 누르면 안내 문구를 "원래 문구"로 잡아 그대로 남는 일이 없게</summary>
    private string? _busyHintBefore;
    private int _busyHintSeq;

    private async void ShowBusyHint()
    {
        var hint = L.T("다른 전송이 진행 중입니다. 끝난 뒤 다시 시도하세요.");
        TransferBar.Visibility = Visibility.Visible;
        if (TransferText.Text != hint) _busyHintBefore = TransferText.Text;
        TransferText.Text = hint;
        var seq = ++_busyHintSeq;
        await Task.Delay(2500);
        if (seq != _busyHintSeq) return;   // 더 나중에 누른 안내가 되돌린다
        if (_busy && TransferText.Text == hint && _busyHintBefore != null) TransferText.Text = _busyHintBefore;
        _busyHintBefore = null;
    }
}
