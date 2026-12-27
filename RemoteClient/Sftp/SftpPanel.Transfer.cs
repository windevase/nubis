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
        var ok = !_busy && _cwd.Length > 0 && e.Data.GetDataPresent(DataFormats.FileDrop) && !IsOwnDrag(e.Data);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok)
        {
            DropHintText.Text = L.F("{0} 에 업로드", DropTarget(e));
            DropHint.Visibility = Visibility.Visible;
        }
        else if (_busy && e.Data.GetDataPresent(DataFormats.FileDrop))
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
        if (_busy) { ShowBusyHint(); return; }
        if (_cwd.Length == 0 || IsOwnDrag(e.Data)) return;
        var target = DropTarget(e);
        // 다른 SFTP 패널에서 끌어온 경우 여기서 GetData 가 원본 서버에서 임시 폴더로 받아 온다 (서버 간 복사)
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0) await UploadAsync(paths, target);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            ShowStatus(L.F("업로드 실패: {0}", ex.Message), kind: ToastKind.Error);
        }
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        if (_busy) { ShowBusyHint(); return; }   // 파일을 다 고른 뒤에 말없이 무시되지 않게
        if (_cwd.Length == 0) return;   // 아직 목록을 못 열었음 — 파일을 다 고른 뒤 말없이 무시되지 않게 창을 띄우지 않는다
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.F("{0} 에 업로드할 파일", _cwd) };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        if (_busy) { ShowBusyHint(); return; }   // 고르는 사이 다른 전송이 시작됨
        await UploadAsync(dlg.FileNames, _cwd);
    }

    private async Task UploadAsync(string[] localPaths, string target)
    {
        if (_busy || target.Length == 0) return;
        await RunTrackedTransferAsync(async () =>
        {
        // 준비(폴더 훑기·서버에 같은 이름이 있는지 확인)도 오래 걸릴 수 있어 처음부터 전송 중으로 표시한다 —
        // 화면이 멈춘 것처럼 보이지 않게, 그 사이 두 번째 업로드·사용자 전환이 끼어들지 않게
        var ct = BeginTransfer(L.T("업로드 목록 확인 중..."), 0);
        var tseq = _statusSeq;   // 늦게 도착한 진행 보고가 끝난 뒤의 결과 문구를 덮지 않게
        var uploaded = 0;
        var planned = 0;
        // 중간에 멈춰도 그 전까지 올린 것은 서버에 있다 — 몇 개까지 갔는지 알린다
        string DoneNote() => uploaded > 0 ? " " + L.F("({1}개 중 {0}개는 이미 올렸습니다)", uploaded, planned) : "";
        try
        {
            var c = await ClientAsync();

            // 전송 계획: (로컬 파일, 원격 경로, 크기) + 만들 폴더
            var (files, dirs, unreadable) = await Task.Run(() => PlanUpload(localPaths, target, ct), ct);
            if (DuplicateTargets(files, dirs) is { Count: > 0 } dup)
                throw new InvalidOperationException(L.F("서버에서 이름이 겹치는 파일이 있어 올리지 않았습니다. 나눠서 올리세요: {0}", FirstNames(dup)));
            // 폴더 자리에 있는 링크는 따라가지 않는다 — 그 폴더만 빼고 나머지를 올린다
            var blocked = await Task.Run(() => BlockedUploadDirs(c, dirs, ct), ct);
            (files, dirs) = ExcludeUnder(files, dirs, blocked);
            var skipNote = unreadable > 0 ? L.F("(읽을 수 없는 폴더·파일·링크 {0}개는 건너뜀)", unreadable) : null;

            // 이미 있는 파일 (폴더 안의 파일까지): 덮어쓰기 / 건너뛰기 / 취소.
            // 파일이 많으면 파일마다 묻지 않고 대상 폴더 목록을 한 번씩 읽어 판단한다 (수천 개면 왕복만 수 분 걸렸다)
            var notFiles = new HashSet<string>(StringComparer.Ordinal);   // 목록에서 본 링크·폴더
            var names = files.Count >= RemoteNameCache.BatchThreshold ? new RemoteNameCache(p => ListNames(c, p, notFiles, ct)) : null;
            var (existing, linked) = await Task.Run(() =>
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                var links = new List<string>();
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    bool exists, notFile = false;
                    if (names?.Exists(f.Remote) is { } known) { exists = known; notFile = known && notFiles.Contains(f.Remote); }
                    else if (SftpRaw.LStatSupported && f.Remote.StartsWith('/'))
                    {
                        var a = TryLStatAttributes(c, f.Remote);
                        exists = a != null;
                        notFile = a is { IsSymbolicLink: true } or { IsDirectory: true };
                    }
                    else exists = c.Exists(f.Remote);
                    if (notFile) links.Add(f.Remote);
                    else if (exists) set.Add(f.Remote);
                }
                return (set, links);
            }, ct);
            if (linked.Count > 0)
            {
                var drop = linked.ToHashSet(StringComparer.Ordinal);
                files = files.Where(f => !drop.Contains(f.Remote)).ToList();
                blocked.AddRange(linked);
            }
            var blockedNote = blocked.Count > 0 ? L.F("(서버에 같은 이름의 심볼릭 링크·폴더가 있어 {0}개는 올리지 않음: {1})", blocked.Count, FirstNames(blocked)) : null;
            var choice = -1;
            if (existing.Count > 0)
            {
                choice = Dialog.Choose(Window.GetWindow(this), L.F("서버에 같은 이름의 파일이 {0}개 있습니다.", existing.Count), L.T("업로드"),
                    L.T("덮어쓰기"), L.T("건너뛰기"), L.T("취소"), MessageBoxImage.Question,
                    string.Join("\n", existing.Take(15)) + (existing.Count > 15 ? "\n..." : "") + (blockedNote != null ? "\n\n" + blockedNote : ""));
                if (choice is -1 or 2) { EndTransfer(null); return; }
                if (choice == 1) files = files.Where(f => !existing.Contains(f.Remote)).ToList();
            }
            if (files.Count == 0 && dirs.Count == 0)
            {
                EndTransfer(AppendNotice(blockedNote, skipNote), blockedNote != null ? ToastKind.Warning : ToastKind.Info);
                return;
            }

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
                            throw new IOException(L.F("업로드 대상 폴더 경로가 심볼릭 링크이거나 폴더가 아닙니다: {0}", d));
                        }
                    }
                    else if (names?.Exists(d) ?? c.Exists(d))
                    {
                        continue;
                    }
                    c.CreateDirectory(d);
                    names?.Created(d);
                }
            }, ct);
            planned = files.Count;
            long sent = 0;
            var unopened = new List<string>();   // 열지 못해 건너뛴 로컬 파일
            var meter = new TransferMeter(total);
            var modeNotes = new List<string>();   // 원래 파일의 특수 권한(setuid·setgid·sticky)을 새 파일에 못 건 경우
            for (var n = 0; n < files.Count; n++)
            {
                if (_closed) throw new OperationCanceledException();   // 앞 파일은 멈추면 잘리므로 끝까지 썼다 — 나머지는 시작하지 않는다
                var (local, remote, size) = files[n];
                var label = L.F("업로드 {0}  [{1}/{2}]", Path.GetFileName(local), n + 1, files.Count);
                TransferText.Text = $"{label}  ({meter.Detail(done)})";
                var baseDone = done;
                // 화면 갱신은 0.25초에 한 번만 UI 스레드로 (보고마다 올리면 빠른 전송에서 UI 스레드가 바빠진다)
                var progress = ThrottledProgress<Renci.SshNet.UploadFileProgressReport>.OnDispatcher(Dispatcher, r =>
                {
                    if (tseq != _statusSeq || ct.IsCancellationRequested) return;   // 전송이 이미 끝남 · '취소하는 중'
                    var now = baseDone + (long)r.TotalBytesUploaded;
                    SetProgress(now, total);
                    TransferText.Text = $"{label}  ({meter.Detail(now)})";
                });
                // 승인한 기존 파일만 덮어쓰기를 허용하고, 파일 심볼릭 링크는 따라가지 않는다
                var (knownMissing, allowFallbackOverwrite) = UploadOverwritePolicy(choice, existing.Contains(remote));
                try
                {
                    var index = n;
                    var trace = _uploading = new OverwriteTrace
                    {
                        OnFinishing = () => Dispatcher.BeginInvoke(() =>
                        {
                            if (tseq == _statusSeq && n == index && !ct.IsCancellationRequested) TransferText.Text = L.F("서버가 저장을 마무리하는 중: {0}", Path.GetFileName(remote));
                        }),
                    };
                    await UploadOneAsync(c, () => OpenLocalForUpload(local), remote, progress, ct, trace: trace,
                        onRestoring: () => Dispatcher.BeginInvoke(() => { if (tseq == _statusSeq) TransferText.Text = L.F("원래 내용으로 되돌리는 중: {0}", Path.GetFileName(remote)); }),
                        knownMissing: knownMissing,
                        noFollowSymlink: true,
                        allowFallbackOverwrite: allowFallbackOverwrite,
                        onSpecialBitsLost: bits => { lock (modeNotes) modeNotes.Add(L.F("{0}: 원래 파일의 특수 권한({1})을 새 파일에 걸지 못했습니다. 필요하면 서버에서 chmod 로 다시 설정하세요.", Path.GetFileName(remote), SpecialBitsText(bits))); });
                    uploaded++;
                    sent += size;
                }
                catch (LocalFileUnreadableException ex) { unopened.Add(Path.GetFileName(ex.LocalPath)); }   // 이 파일만 건너뛰고 계속
                finally { _uploading = null; }
                done += size;
                SetProgress(done, total);
            }
            string? modeNote;
            lock (modeNotes) modeNote = modeNotes.Count == 0 ? null : string.Join(" ", modeNotes.Take(3)) + (modeNotes.Count > 3 ? " ..." : "");
            var openNote = unopened.Count == 0 ? null : L.F("(이 PC 에서 열 수 없는 {0}개는 올리지 않음: {1})", unopened.Count, FirstNames(unopened));
            var notes = string.Concat(new[] { skipNote, blockedNote, openNote, modeNote }.Where(x => x != null).Select(x => " " + x));
            if (uploaded == 0 && unopened.Count > 0) { EndTransfer(L.F("업로드 실패: {0}", notes.Trim()), ToastKind.Error); return; }
            EndTransfer(L.F("업로드 완료: {0}개 ({1}) → {2}", uploaded, HumanSize(sent), target) + notes,
                modeNote != null || blockedNote != null || openNote != null ? ToastKind.Warning : ToastKind.Success);
        }
        catch (OperationCanceledException) { EndTransfer(L.T("업로드를 취소했습니다.") + DoneNote()); }
        catch (SftpCreateUnansweredException ex) when (ct.IsCancellationRequested) { EndTransfer(ex.CancelledMessage + DoneNote(), ToastKind.Warning); }
        catch (Exception ex)
        {
            EndTransfer(L.F("업로드 실패: {0}", ex.Message) + DoneNote(), ToastKind.Error);
            if (_closed && ex is SftpPartialOverwriteException or SftpTempKeptException) TellCutOffAfterClose(ex.Message);
        }
        });
        if (!_closed) await NavigateAsync(_cwd);
    }

    /// <summary>지금 올리는 파일의 기록 — 닫을 때 멈춰도 되는지 안다 (UI 스레드에서만)</summary>
    private OverwriteTrace? _uploading;

    /// <summary>
    /// 탭이 닫혀 진행 중인 전송을 멈춘다. 되돌릴 수 없는 덮어쓰기 중인 파일은 멈추지 않고(잘린 채 남는다) 그 파일까지만 끝내게 두고 false.
    /// 사용자가 누른 취소는 여기로 오지 않는다 (<see cref="OnCancelTransfer"/>)
    /// </summary>
    private bool StopTransferForClose()
    {
        if (_cts is not { } cts) return true;
        if (_uploading is { } file) return file.Stop(cts);
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    /// <summary>닫은 탭의 업로드가 서버 파일을 자른 채 끝남 — 상태 줄 · 토스트는 이미 없으므로 창으로 알린다 (앱 종료는 이 창을 닫을 때까지 기다린다)</summary>
    private void TellCutOffAfterClose(string message) =>
        Dispatcher.BeginInvoke(() =>
        {
            try { Dialog.Show(Application.Current?.MainWindow, L.T("탭을 닫을 때 올리던 파일이 중간에 멈췄습니다."), L.T("업로드"), MessageBoxButton.OK, MessageBoxImage.Warning, message); }
            catch (Exception ex) { Debug.WriteLine($"업로드 실패 알림을 띄우지 못함: {ex.Message}"); }
        });

    // ===================== 다운로드 =====================

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        if (items.Count == 0) return;
        if (_busy) { ShowBusyHint(); return; }
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("다운로드할 폴더 선택"), InitialDirectory = downloads };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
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
        if (item.Size > 200L * 1024 * 1024 &&
            Dialog.Show(Window.GetWindow(this)!, L.F("{0} 파일입니다. 받아서 열까요?", HumanSize(item.Size)), L.T("열기"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (_busy) { ShowBusyHint(); return; }
        string dir;
        try
        {
            _ = Task.Run(CleanupOpenTemp);   // 이전에 연 사본 폴더 정리 (새 폴더는 아래에서 만들므로 겹치지 않는다)
            // 주소는 경로에 그대로 쓰지 않는다 (IPv6 의 ':' 등)
            var host = SafeLocalName(_getAuth()?.Host.Address ?? "sftp");
            dir = Path.Combine(OpenTempRoot, host, Guid.NewGuid().ToString("N")[..8]);
            await Task.Run(() => EnsureProtectedTempRoot(dir));
        }
        catch (Exception ex) { ShowStatus(L.F("다운로드 실패: {0}", ex.Message), kind: ToastKind.Error); return; }
        if (_closed || _busy)   // 폴더를 만드는 사이 탭이 닫혔거나 다른 전송이 시작됨
        {
            DeleteTempDirs([dir]);
            if (!_closed) ShowBusyHint();
            return;
        }
        TrackTempDir(dir);   // 패널이 닫힐 때 지운다
        await DownloadAsync(new List<SftpItem> { item }, dir, openWhenDone: true);
    }

    private async Task DownloadAsync(List<SftpItem> items, string localDir, bool openWhenDone)
    {
        if (_busy) return;
        // 선택한 항목끼리(대소문자만 다른 이름·a:b 와 a_b) 또는 이미 있는 파일과 겹치면 "이름 (1)" — 조용히 덮어쓰지 않게
        var targets = UniqueTargets(items.Select(i => (i.Name, i.IsDir)), localDir, p => File.Exists(p) || Directory.Exists(p));
        var plan = items.Zip(targets, (i, t) => (i, t)).ToList();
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
                Process.Start(new ProcessStartInfo(ExplorerPath, $"\"{localDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowStatus(ex.Message, kind: ToastKind.Error); }
    }

    /// <summary>
    /// (원격 항목, 받을 로컬 경로) 목록을 받는다. 폴더는 하위까지. 성공하면 받은 로컬 파일 목록, 실패·취소면 null.
    /// 모든 로컬 경로는 <paramref name="localDir"/> 안이어야 한다.
    /// </summary>
    private Task<List<string>?> DownloadCoreAsync(List<(SftpItem Item, string Local)> plan, string localDir, string destLabel)
    {
        if (_busy) return Task.FromResult<List<string>?>(null);
        return RunTrackedTransferAsync<List<string>?>(async () =>
        {
        // 연결을 기다리기 전에 전송 중으로 표시 — 그 사이 다른 전송이 끼어들어 서로의 상태(_busy·_cts)를 지우지 않게
        var ct = BeginTransfer(L.T("다운로드 목록 확인 중..."), 0);
        var tseq = _statusSeq;   // 늦게 도착한 진행 보고가 끝난 뒤의 결과 문구를 덮지 않게
        var received = new List<string>();
        var planned = 0;
        // 중간에 멈춰도 그 전까지 받은 것은 이 PC 에 있다 — 폴더가 일부만 채워졌음을 알린다
        string DoneNote() => received.Count > 0 ? " " + L.F("({1}개 중 {0}개는 이미 받았습니다 → {2})", received.Count, planned, destLabel) : "";
        try
        {
            var c = await ClientAsync();

            var files = new List<(string Remote, string Local, long Size)>();
            var dirs = new List<string>();
            var skipped = new List<string>();
            var unreadable = new List<(string Path, string Reason)>();   // 권한 없음 등으로 받지 못한 항목 — 그것만 건너뛴다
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
                    try { Plan(c, i.FullName, i.IsDir, local, files, dirs, skipped, unreadable, ct, known.GetValueOrDefault(i.FullName)); }
                    catch (Exception ex) when (IsRemoteItemError(ex)) { unreadable.Add((i.FullName, ex.Message)); }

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
                }
            }, ct);

            var total = files.Sum(f => f.Size);
            if (DownloadGuardStream.FreeSpace(localDir) is { } free && total > free)
                throw new IOException(L.F("이 PC 의 디스크 여유 공간이 부족합니다 (여유 {0}, 받을 파일 {1}).", HumanSize(free), HumanSize(total)));
            long done = 0, got = 0;
            planned = files.Count;
            var meter = new TransferMeter(total);
            for (var n = 0; n < files.Count; n++)
            {
                var (remote, local, size) = files[n];
                var label = L.F("다운로드 {0}  [{1}/{2}]", Path.GetFileName(local), n + 1, files.Count);
                TransferText.Text = $"{label}  ({meter.Detail(done)})";
                var baseDone = done;
                var progress = ThrottledProgress<Renci.SshNet.DownloadFileProgressReport>.OnDispatcher(Dispatcher, r =>
                {
                    if (tseq != _statusSeq || ct.IsCancellationRequested) return;   // 전송이 이미 끝남 · '취소하는 중'
                    var now = baseDone + (long)r.TotalBytesDownloaded;
                    SetProgress(now, total);
                    TransferText.Text = $"{label}  ({meter.Detail(now)})";
                });
                // 받는 중에는 .part 로 쓰고 다 받은 뒤 이름을 바꾼다 (취소·실패 때 반쯤 받은 파일이 남지 않게).
                // .part 이름은 겹치지 않게 — 같은 폴더의 "x.part" 파일을 "x" 받는 중에 덮어쓰지 않게
                var part = $"{local}.{Guid.NewGuid().ToString("N")[..8]}.part";
                try
                {
                    await using (var fs = new DownloadGuardStream(File.Create(part), size, () => DownloadGuardStream.FreeSpace(localDir)))
                        await c.DownloadFileAsync(remote, fs, progress, ct);
                    File.Move(part, local, overwrite: true);
                    // 다른 서버에서 받은 파일 — "인터넷에서 받음" 표시로 실행 파일은 SmartScreen, 문서는 보호된 보기가 적용되게 (탐색기로 끌어낸 파일 포함)
                    MarkFromInternet(local);
                    received.Add(local);
                    got += size;
                }
                catch (Exception ex)
                {
                    try { File.Delete(part); } catch { }
                    if (!IsRemoteItemError(ex)) throw;
                    unreadable.Add((remote, ex.Message));   // 열 수 없는 파일 하나 때문에 나머지를 못 받지 않게
                }
                done += size;
                SetProgress(done, total);
            }

            // 하나도 못 받았으면 실패로 — 어느 것이 왜 안 됐는지 함께
            if (received.Count == 0 && unreadable.Count > 0)
                throw new InvalidOperationException($"{unreadable[0].Path} — {unreadable[0].Reason}" + (unreadable.Count > 1 ? " " + UnreadableNote(unreadable) : ""));
            EndTransfer(L.F("다운로드 완료: {0}개 ({1}) → {2}", received.Count, HumanSize(got), destLabel) +
                        (skipped.Count > 0 ? " " + L.F("(폴더 링크·끊긴 링크·특수 파일 {0}개는 건너뜀)", skipped.Count) : "") +
                        (UnreadableNote(unreadable) is { } note ? " " + note : ""),
                unreadable.Count > 0 || (received.Count == 0 && skipped.Count > 0) ? ToastKind.Warning : ToastKind.Success);   // 고른 것을 하나도 못 받았으면 성공으로 보이지 않게
            return received;
        }
        catch (OperationCanceledException) { EndTransfer(L.T("다운로드를 취소했습니다.") + DoneNote()); }
        catch (Exception ex) { EndTransfer(L.F("다운로드 실패: {0}", ex.Message) + DoneNote(), ToastKind.Error); }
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
