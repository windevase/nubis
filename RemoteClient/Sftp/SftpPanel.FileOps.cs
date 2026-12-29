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
        var name = PromptDialog.Ask(Window.GetWindow(this), L.T("새 폴더"), L.F("{0} 에 만들 폴더 이름", cwd));
        if (string.IsNullOrEmpty(name)) return;
        if (ValidateRemoteName(name) is { } invalid) { Dialog.Show(Window.GetWindow(this)!, invalid, L.T("새 폴더")); return; }
        try
        {
            var path = Combine(cwd, name);
            await WithClientLockAsync(c => Task.Run(() => { c.CreateDirectory(path); return true; }));
            if (!_closed) await NavigateAsync(cwd, select: path);   // 만든 폴더를 골라 보이게 (수천 개 목록에서 찾지 않아도 되게)
        }
        catch (Exception ex) { if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("새 폴더")); }
    }

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not SftpItem item) return;
        var cwd = _cwd;
        var name = PromptDialog.Ask(Window.GetWindow(this), L.T("이름 변경"), item.FullName, item.Name);
        if (string.IsNullOrEmpty(name) || name == item.Name) return;
        // "/" 가 들어가면 다른 폴더로 옮겨지고, ".." 등은 엉뚱한 경로가 된다
        if (ValidateRemoteName(name) is { } invalid) { Dialog.Show(Window.GetWindow(this)!, invalid, L.T("이름 변경")); return; }
        try
        {
            var newPath = Combine(ParentPath(item.FullName), name);
            // 경로를 그대로 보낸다 — RenameFile 은 REALPATH 로 경로를 풀어, 목록을 읽은 뒤 그 이름이 링크로 바뀌었으면 링크가 가리키는 원본을 옮겨 버린다.
            // 링크 아닌 항목도 SftpRaw 를 쓸 수 있으면 항상 그쪽으로 (못 쓰는 버전의 링크는 SftpRaw 가 거부)
            await WithClientLockAsync(c => Task.Run(() =>
            {
                if (SftpRaw.UseRawRename(item.IsLink, SftpRaw.Supported)) SftpRaw.Rename(c, item.FullName, newPath);
                else c.RenameFile(item.FullName, newPath);
                return true;
            }));
            if (!_closed) await NavigateAsync(cwd, select: newPath);   // 정렬 위치가 바뀐 항목을 골라 보이게
        }
        catch (Exception ex) { if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("이름 변경")); }
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        if (items.Count == 0) return;
        if (_busy) { ShowBusyHint(); return; }
        // 링크를 따라가지 않는 삭제(LSTAT · REMOVE · RMDIR)를 쓸 수 없는 SSH.NET 이면 하지 않는다 — DeleteFile · DeleteDirectory 는 REALPATH 로 링크를 따라가 원본을 지운다
        if (!SftpRaw.TreeDeleteSupported)
        {
            Dialog.Show(Window.GetWindow(this)!, L.T("이 버전에서는 심볼릭 링크를 안전하게 다룰 수 없어 삭제하지 않았습니다 (링크가 가리키는 원본이 대신 지워지는 것을 막기 위함)."), L.T("삭제"));
            return;
        }
        // 확인 창을 띄우기 전에 각 대상(폴더) 또는 상위 폴더(파일·링크)의 실제 경로를 잡아, 창이 열린 사이 경로가 바뀐 경우 중단한다
        System.Collections.Generic.List<(SftpItem Item, bool IsPlainDir, bool IsLink, string? ExpectedCanon, string? ExpectedParentCanon)> targets;
        try
        {
            targets = await WithClientLockAsync(c => Task.Run(() =>
            {
                var list = new System.Collections.Generic.List<(SftpItem Item, bool IsPlainDir, bool IsLink, string? ExpectedCanon, string? ExpectedParentCanon)>(items.Count);
                foreach (var i in items)
                {
                    var lstat = TryLStatAttributes(c, i.FullName);
                    if (lstat == null) continue;
                    var isPlainDir = lstat is { IsDirectory: true, IsSymbolicLink: false };
                    if (isPlainDir)
                    {
                        var canon = SftpRaw.TryCanonicalPath(c, i.FullName)
                            ?? throw new SftpRaw.TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", i.FullName.Replace('\n', ' ').Replace('\r', ' ')), i.FullName);
                        list.Add((i, true, false, canon, null));
                    }
                    else
                    {
                        var parent = ParentPath(i.FullName);
                        string? parentCanon = null;
                        if (parent != "/")
                        {
                            parentCanon = SftpRaw.TryCanonicalPath(c, parent)
                                ?? throw new SftpRaw.TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", parent.Replace('\n', ' ').Replace('\r', ' ')), parent);
                        }
                        list.Add((i, false, lstat.IsSymbolicLink, null, parentCanon));
                    }
                }
                return list;
            }));
        }
        catch (Exception ex)
        {
            if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("삭제"));
            return;
        }
        if (_closed || _busy || targets.Count == 0) return;
        var dirs = targets.Count(t => t.IsPlainDir);   // 폴더를 가리키는 링크는 링크만 지운다 (안의 내용은 그대로)
        var msg = L.F("{0}개 항목을 서버에서 삭제할까요?", targets.Count) + (dirs > 0 ? L.F("\n(폴더 {0}개는 안의 내용까지 모두 삭제)", dirs) : "") +
                  "\n\n" + string.Join("\n", targets.Take(10).Select(t => t.Item.FullName)) + (targets.Count > 10 ? "\n..." : "");
        if (Dialog.Show(Window.GetWindow(this)!, msg, L.T("삭제 확인"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (_busy) { ShowBusyHint(); return; }   // 확인 창을 띄운 사이 다른 전송이 시작됨
        await RunTrackedTransferAsync(async () =>
        {
            // 연결을 기다리기 전에 전송 중으로 표시 — 그 사이 다른 작업·사용자 전환이 끼어들지 않게
            var ct = BeginTransfer(L.T("삭제 중..."), 0);
            string? result = null;
            var kind = ToastKind.Info;
            try
            {
                var c = await ClientAsync();
                await Task.Run(() =>
                {
                    foreach (var (i, isPlainDir, isLink, expCanon, expParentCanon) in targets)
                        SftpRaw.DeleteTree(c, i.FullName, isPlainDir, isLink, ct, expectedCanon: expCanon, expectedParentCanon: expParentCanon);
                }, ct);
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

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        try { Clipboard.SetText(items.Count > 0 ? string.Join("\n", items.Select(i => i.FullName)) : _cwd); } catch { }
    }
}
