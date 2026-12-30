using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Renci.SshNet;

namespace Nubis;

public partial class SftpPanel
{
    // ===================== 파일 작업: 새 폴더 · 이름 변경 · 삭제 · 경로 복사 =====================

    private async void OnNewFolder(object sender, RoutedEventArgs e)
    {
        // 아직 목록을 못 열었으면(연결 실패 등) 현재 폴더가 비어 있어 Combine 이 "/이름" — 루트에 만들게 된다
        var cwd = _cwd;
        if (cwd.Length == 0) return;
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        var name = PromptDialog.Ask(Window.GetWindow(this), L.T("새 폴더"), L.F("{0} 에 만들 폴더 이름", cwd));
        if (string.IsNullOrEmpty(name)) return;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
        {
            if (!_closed) ShowStatus(L.T("세션이나 권한이 바뀌어 새 폴더 만들기를 중단했습니다."), kind: ToastKind.Warning);
            return;
        }
        if (ValidateRemoteName(name) is { } invalid) { Dialog.Show(Window.GetWindow(this)!, invalid, L.T("새 폴더")); return; }
        try
        {
            var path = Combine(cwd, name);
            var created = await WithClientLockAsync(async c =>
            {
                if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                    !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
                    return false;
                await Task.Run(() =>
                {
                    if (SftpRaw.MkDirSupported && path.StartsWith('/')) SftpRaw.CreateDirectory(c, path);
                    else c.CreateDirectory(path);
                });
                return true;
            });
            if (!created)
            {
                if (!_closed) ShowStatus(L.T("세션이나 권한이 바뀌어 새 폴더 만들기를 중단했습니다."), kind: ToastKind.Warning);
                return;
            }
            if (!_closed) await NavigateAsync(cwd, select: path);   // 만든 폴더를 골라 보이게 (수천 개 목록에서 찾지 않아도 되게)
        }
        catch (Exception ex) { if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("새 폴더")); }
    }

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not SftpItem item) return;
        var cwd = _cwd;
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        var name = PromptDialog.Ask(Window.GetWindow(this), L.T("이름 변경"), FormatRemoteDisplay(item.FullName), item.Name);
        if (string.IsNullOrEmpty(name) || name == item.Name) return;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
        {
            if (!_closed) ShowStatus(L.T("세션이나 권한이 바뀌어 이름 변경을 중단했습니다."), kind: ToastKind.Warning);
            return;
        }
        // "/" 가 들어가면 다른 폴더로 옮겨지고, ".." 등은 엉뚱한 경로가 된다
        if (ValidateRemoteName(name) is { } invalid) { Dialog.Show(Window.GetWindow(this)!, invalid, L.T("이름 변경")); return; }
        try
        {
            var newPath = Combine(ParentPath(item.FullName), name);
            // 경로를 그대로 보낸다 — RenameFile 은 REALPATH 로 경로를 풀어, 목록을 읽은 뒤 그 이름이 링크로 바뀌었으면 링크가 가리키는 원본을 옮겨 버린다.
            // 링크 아닌 항목도 SftpRaw 를 쓸 수 있으면 항상 그쪽으로 (못 쓰는 버전의 링크는 SftpRaw 가 거부)
            var renamed = await WithClientLockAsync(async c =>
            {
                if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                    !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
                    return false;
                await Task.Run(() =>
                {
                    if (SftpRaw.UseRawRename(item.IsLink, SftpRaw.Supported)) SftpRaw.Rename(c, item.FullName, newPath);
                    else c.RenameFile(item.FullName, newPath);
                });
                return true;
            });
            if (!renamed)
            {
                if (!_closed) ShowStatus(L.T("세션이나 권한이 바뀌어 이름 변경을 중단했습니다."), kind: ToastKind.Warning);
                return;
            }
            if (!_closed)
            {
                InvalidateCleanEdits(item.FullName, item.IsDir);
                await NavigateAsync(cwd, select: newPath);   // 정렬 위치가 바뀐 항목을 골라 보이게
            }
        }
        catch (Exception ex) { if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("이름 변경")); }
    }

    private bool _preparingDelete;

    internal bool IsTransferBusy => _busy || _preparingDelete;

    internal static bool CanExecuteConfirmedAction(bool closed, int capturedGen, int currentGen, string? capturedRunAs, string? currentRunAs) =>
        !closed && capturedGen == currentGen && string.Equals(capturedRunAs, currentRunAs, StringComparison.Ordinal);

    internal static bool CanExecuteConfirmedAction(bool closed, int capturedGen, int currentGen, string? capturedAuthUser, string? currentAuthUser, string? capturedRunAs, string? currentRunAs) =>
        string.Equals(capturedAuthUser ?? "", currentAuthUser ?? "", StringComparison.Ordinal) &&
        CanExecuteConfirmedAction(closed, capturedGen, currentGen, capturedRunAs, currentRunAs);

    internal static bool CanExecuteConfirmedDelete(bool closed, bool busy, int capturedGen, int currentGen, string? capturedRunAs, string? currentRunAs) =>
        !busy && CanExecuteConfirmedAction(closed, capturedGen, currentGen, capturedRunAs, currentRunAs);

    internal static bool CanExecuteConfirmedDelete(bool closed, bool busy, int capturedGen, int currentGen, string? capturedAuthUser, string? currentAuthUser, string? capturedRunAs, string? currentRunAs) =>
        !busy && CanExecuteConfirmedAction(closed, capturedGen, currentGen, capturedAuthUser, currentAuthUser, capturedRunAs, currentRunAs);

    internal readonly record struct DeleteTarget<T>(T Item, bool IsPlainDir, bool IsLink, string? ExpectedCanon, string? ExpectedParentCanon);

    internal static System.Collections.Generic.List<DeleteTarget<T>> PrepareDeleteTargets<T>(
        System.Collections.Generic.IReadOnlyList<T> items,
        Func<T, string> fullNameOf,
        Func<T, bool> isDirOf,
        Func<string, bool?> lstatIsLink,
        Func<string, string?> canonicalize,
        Func<string, string> parentOf)
    {
        var parentCanons = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        var list = new System.Collections.Generic.List<DeleteTarget<T>>(items.Count);
        foreach (var item in items)
        {
            var fullName = fullNameOf(item);
            if (lstatIsLink(fullName) is not { } isLink) continue;
            var isPlainDir = isDirOf(item) && !isLink;
            if (isPlainDir)
            {
                var canon = canonicalize(fullName)
                    ?? throw new SftpRaw.TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", fullName.Replace('\n', ' ').Replace('\r', ' ')), fullName);
                list.Add(new DeleteTarget<T>(item, true, false, canon, null));
            }
            else
            {
                var parent = parentOf(fullName);
                string? parentCanon = null;
                if (parent != "/")
                {
                    if (!parentCanons.TryGetValue(parent, out parentCanon))
                    {
                        parentCanon = canonicalize(parent)
                            ?? throw new SftpRaw.TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", parent.Replace('\n', ' ').Replace('\r', ' ')), parent);
                        parentCanons[parent] = parentCanon;
                    }
                }
                list.Add(new DeleteTarget<T>(item, false, isLink, null, parentCanon));
            }
        }
        return list;
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        if (items.Count == 0) return;
        if (_busy || _preparingDelete) { ShowBusyHint(); return; }
        // 링크를 따라가지 않는 삭제(LSTAT · REMOVE · RMDIR)를 쓸 수 없는 SSH.NET 이면 하지 않는다 — DeleteFile · DeleteDirectory 는 REALPATH 로 링크를 따라가 원본을 지운다
        if (!SftpRaw.TreeDeleteSupported)
        {
            Dialog.Show(Window.GetWindow(this)!, L.T("이 버전에서는 심볼릭 링크를 안전하게 다룰 수 없어 삭제하지 않았습니다 (링크가 가리키는 원본이 대신 지워지는 것을 막기 위함)."), L.T("삭제"));
            return;
        }
        // 확인 창을 띄우기 전에 각 대상(폴더) 또는 상위 폴더(파일·링크)의 실제 경로를 잡아, 창이 열린 사이 경로가 바뀐 경우 중단한다
        System.Collections.Generic.List<DeleteTarget<SftpItem>> targets;
        var capturedGen = 0;
        string? capturedAuthUser = null;
        string? capturedRunAs = null;
        _preparingDelete = true;
        try
        {
            try
            {
                targets = await WithClientLockAsync(c =>
                {
                    capturedGen = Volatile.Read(ref _sessionGen);
                    capturedAuthUser = _getAuth()?.User;
                    capturedRunAs = _runAs;
                    return Task.Run(() =>
                    {
                        var lstats = new System.Collections.Concurrent.ConcurrentDictionary<string, Renci.SshNet.Sftp.SftpFileAttributes?>(StringComparer.Ordinal);
                        if (items.Count > 1)
                        {
                            Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = 8 }, (i, state) =>
                            {
                                if (_closed) { state.Stop(); return; }
                                lstats[i.FullName] = TryLStatAttributes(c, i.FullName);
                            });
                        }
                        else
                        {
                            lstats[items[0].FullName] = TryLStatAttributes(c, items[0].FullName);
                        }
                        return PrepareDeleteTargets(
                            items,
                            i => i.FullName,
                            i => lstats.TryGetValue(i.FullName, out var a) && a is { IsDirectory: true },
                            path => lstats.TryGetValue(path, out var a) ? a?.IsSymbolicLink : null,
                            path => SftpRaw.TryCanonicalPath(c, path),
                            ParentPath);
                    });
                });
            }
            catch (Exception ex)
            {
                var err = ex is AggregateException agg && agg.Flatten().InnerExceptions.Count > 0 ? agg.Flatten().InnerExceptions[0] : ex;
                if (!_closed) Dialog.Show(Window.GetWindow(this)!, err.Message, L.T("삭제"));
                return;
            }
            if (_closed || _busy || targets.Count == 0) return;
            var dirs = targets.Count(t => t.IsPlainDir);   // 폴더를 가리키는 링크는 링크만 지운다 (안의 내용은 그대로)
            var msg = L.F("{0}개 항목을 서버에서 삭제할까요?", targets.Count) + (dirs > 0 ? L.F("\n(폴더 {0}개는 안의 내용까지 모두 삭제)", dirs) : "") +
                      "\n\n" + string.Join("\n", targets.Take(10).Select(t => FormatRemoteDisplay(t.Item.FullName))) + (targets.Count > 10 ? "\n..." : "");
            if (Dialog.Show(Window.GetWindow(this)!, msg, L.T("삭제 확인"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            if (_closed) return;
            if (_busy) { ShowBusyHint(); return; }   // 확인 창을 띄운 사이 다른 전송이 시작됨
            if (!CanExecuteConfirmedDelete(_closed, _busy, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
            {
                ShowStatus(L.T("세션이나 권한이 바뀌어 삭제를 중단했습니다."), kind: ToastKind.Warning);
                return;
            }
        }
        finally
        {
            _preparingDelete = false;
        }
        await RunTrackedTransferAsync(async () =>
        {
            // 연결을 기다리기 전에 전송 중으로 표시 — 그 사이 다른 작업·사용자 전환이 끼어들지 않게
            var ct = BeginTransfer(L.T("삭제 중..."), 0);
            string? result = null;
            var kind = ToastKind.Info;
            try
            {
                var c = await ClientAsync();
                if (!CanExecuteConfirmedDelete(_closed, busy: false, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||
                    !ClientMatchesIdentity(c, capturedAuthUser, capturedRunAs))
                {
                    result = L.T("세션이나 권한이 바뀌어 삭제를 중단했습니다.");
                    kind = ToastKind.Warning;
                    return;
                }
                await Task.Run(() =>
                {
                    foreach (var (i, isPlainDir, isLink, expCanon, expParentCanon) in targets)
                        SftpRaw.DeleteTree(c, i.FullName, isPlainDir, isLink, ct, expectedCanon: expCanon, expectedParentCanon: expParentCanon);
                }, ct);
                foreach (var t in targets) InvalidateCleanEdits(t.Item.FullName, t.IsPlainDir);
                result = L.F("삭제 완료: {0}개", targets.Count);
                kind = ToastKind.Success;
            }
            // 취소해도 그 전까지 지운 것은 사라졌다 — 말없이 끝내지 않고 알린다
            catch (OperationCanceledException) { result = L.T("삭제를 취소했습니다. 이미 삭제한 항목은 되돌릴 수 없습니다."); }
            catch (Exception ex) { if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("삭제")); }
            finally { EndTransfer(result, kind); }
        });
        if (!_closed) await NavigateAsync(_cwd);
    }

    internal void InvalidateCleanEdits(string path, bool isDir)
    {
        var prefix = path == "/" ? "/" : path + "/";
        foreach (var remote in _edits.Keys.Where(k => k == path || (isDir && k.StartsWith(prefix, StringComparison.Ordinal))).ToList())
        {
            if (_edits.TryGetValue(remote, out var edit) && !edit.Uploading && !edit.Disposed)
            {
                var (exists, locked, hash) = TryHashEditFile(edit.Local);
                if (!exists || (!locked && hash == edit.Hash))
                {
                    edit.Dispose();
                    _edits.Remove(remote);
                }
            }
        }
    }

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        try { Clipboard.SetText(items.Count > 0 ? string.Join("\n", items.Select(i => i.FullName)) : _cwd); } catch { }
    }
}
