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
            await WithClientLockAsync(c => Task.Run(() => { ExplainNameError(c, path, () => c.CreateDirectory(path)); return true; }));
            if (!_closed) await NavigateAsync(cwd, select: path);   // 만든 폴더를 골라 보이게 (수천 개 목록에서 찾지 않아도 되게)
        }
        catch (Exception ex) { if (!_closed) Dialog.Show(Window.GetWindow(this)!, ex.Message, L.T("새 폴더")); }
    }

    /// <summary>
    /// 이름을 만들거나 바꾸는 작업 — 서버는 "이미 있음"도 "Failure" 한 단어로만 알리므로, 실패하면 그 이름이 있는지 보고 이유와 경로를 붙인다
    /// </summary>
    private static void ExplainNameError(SftpClient c, string path, Action work)
    {
        try { work(); }
        catch (Renci.SshNet.Common.SftpException ex)
        {
            var exists = false;
            if (IsRemoteItemError(ex))
                try { exists = SftpRaw.LStatSupported && path.StartsWith('/') ? TryLStatAttributes(c, path) != null : c.Exists(path); } catch { }
            throw new System.IO.IOException(NameErrorText(path, exists, ex.Message), ex);
        }
    }

    internal static string NameErrorText(string path, bool exists, string reason) =>
        exists ? L.F("같은 이름이 이미 있습니다: {0}", path) : $"{path}\n{reason}";

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not SftpItem item) return;
        var cwd = _cwd;
        var name = PromptDialog.Ask(Window.GetWindow(this), L.T("이름 변경"), item.FullName, item.Name, fileName: !item.IsDir);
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
                ExplainNameError(c, newPath, () =>
                {
                    if (SftpRaw.UseRawRename(item.IsLink, SftpRaw.Supported)) SftpRaw.Rename(c, item.FullName, newPath);
                    else c.RenameFile(item.FullName, newPath);
                });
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
        var dirs = items.Count(i => i.IsDir && !i.IsLink);   // 폴더를 가리키는 링크는 링크만 지운다 (안의 내용은 그대로)
        var msg = L.F("{0}개 항목을 서버에서 삭제할까요?", items.Count) + (dirs > 0 ? L.F("\n(폴더 {0}개는 안의 내용까지 모두 삭제)", dirs) : "") +
                  "\n\n" + string.Join("\n", items.Take(10).Select(i => i.FullName)) + (items.Count > 10 ? "\n..." : "");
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
                    foreach (var i in items)
                        try { SftpRaw.DeleteTree(c, i.FullName, i.IsDir && !i.IsLink, i.IsLink, ct); }
                        catch (Renci.SshNet.Common.SftpException ex) { throw new System.IO.IOException($"{i.FullName}\n{ex.Message}", ex); }   // 어느 항목인지
                }, ct);
                result = L.F("삭제 완료: {0}개", items.Count);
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
