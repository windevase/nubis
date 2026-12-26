using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Nubis;

// 이미 연 파일 다시 열기(서버에서 바뀌었으면 새로 받기) · 끊긴 동안 저장한 편집을 재연결 뒤 다시 올리기
public partial class SftpPanel
{
    /// <summary>
    /// 서버에서 파일이 바뀌어 새 사본으로 다시 연 뒤의 옛 사본. 편집기에 옛 내용이 아직 열려 있을 수 있어 계속 지켜본다 —
    /// 거기서 저장하면 옛 기준(시각·크기)과 달라 덮어쓰기 전에 묻는다 (감시를 끊으면 저장이 조용히 사라지고, 기준을 새로 잡으면 새 내용을 말없이 덮는다)
    /// </summary>
    private readonly List<EditSession> _retiredEdits = [];

    private bool IsTracked(EditSession s) => _retiredEdits.Contains(s) || _edits.ContainsValue(s);

    /// <summary>이미 연 파일을 다시 열 때 할 일</summary>
    internal enum ReopenAction
    {
        /// <summary>받아 둔 사본을 그대로 연다</summary>
        OpenLocal,
        /// <summary>서버에서 바뀌었고 이 PC 에 올리지 않은 저장분이 없음 — 새로 받는다</summary>
        Refresh,
        /// <summary>서버에서도 바뀌고 이 PC 에도 올리지 않은 저장분이 있음 — 어느 쪽을 열지 묻는다</summary>
        Ask,
    }

    /// <param name="remoteKnown">서버의 지금 상태를 읽었는가 (연결이 끊겼거나 파일이 없으면 false — 받아 둔 사본이라도 연다)</param>
    internal static ReopenAction ClassifyReopen(bool remoteKnown, bool changedOnServer, bool localUnsent) =>
        !remoteKnown || !changedOnServer ? ReopenAction.OpenLocal : localUnsent ? ReopenAction.Ask : ReopenAction.Refresh;

    /// <summary>
    /// 이미 편집 중인 파일을 다시 연다. 서버의 파일이 그 뒤 바뀌었으면 옛 사본을 보이지 않고 새로 받게 false 를 돌려준다.
    /// true 면 처리 끝 (사본을 열었거나, 확인하는 사이 상태가 바뀜)
    /// </summary>
    private async Task<bool> ReopenExistingAsync(EditSession s)
    {
        if (s.Uploading) { OpenInEditor(s.Local); return true; }
        var name = RemoteName(s.Remote);
        SftpFileAttributes? attr = null;
        string? problem = null;
        try { (_, attr) = await WithClientLockAsync(c => Task.Run(() => ReadEditRemoteState(c, s.Remote, s.OpenedAsLink))); }
        catch (Exception ex) { problem = ex.Message; }
        // 읽는 중이라 못 읽으면(편집기가 쓰는 중) 올리지 않은 저장분이 있는 것으로 본다
        var unsent = await Task.Run(() =>
        {
            try { return ReadEditFile(s.Local) is { } read && read.Hash != s.Hash; }
            catch { return true; }
        });
        if (_closed || s.Disposed || !_edits.ContainsValue(s)) return true;   // 기다리는 사이 닫혔거나 다른 요청이 새로 받았음
        var action = s.Uploading ? ReopenAction.OpenLocal
            : ClassifyReopen(attr != null, attr != null && (attr.LastWriteTimeUtc != s.RemoteMtime || attr.Size != s.RemoteSize), unsent);
        if (action == ReopenAction.Ask)
        {
            var answer = Dialog.Show(Window.GetWindow(this)!,
                L.F("서버의 파일이 바뀌었는데, 이 PC 에는 아직 올리지 않은 편집 내용이 있습니다.\n\n{0}\n\n서버의 새 내용을 받아 열까요? (아니요를 누르면 편집하던 사본을 엽니다. 어느 쪽이든 편집하던 사본은 지우지 않습니다)", s.Remote),
                L.T("편집"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (_closed || s.Disposed || !_edits.ContainsValue(s)) return true;
            action = answer == MessageBoxResult.Yes ? ReopenAction.Refresh : ReopenAction.OpenLocal;
        }
        if (action == ReopenAction.Refresh) return false;
        OpenInEditor(s.Local);
        if (problem != null) ShowStatus(L.F("서버의 지금 내용을 확인하지 못해 전에 받은 사본을 엽니다: {0} ({1})", name, problem), kind: ToastKind.Warning);
        return true;
    }

    /// <summary>
    /// 편집한 원격 경로의 지금 상태: 링크인지, 쓸 대상의 속성(없거나 새로 링크로 바뀌었으면 null). 백그라운드 스레드에서
    /// </summary>
    private static (bool IsLink, SftpFileAttributes? Attr) ReadEditRemoteState(SftpClient c, string remote, bool openedAsLink)
    {
        var hasLStat = SftpRaw.LStatSupported && remote.StartsWith('/');
        var lstat = hasLStat ? TryLStatAttributes(c, remote) : null;
        var isLink = lstat is { IsSymbolicLink: true };
        if (!openedAsLink && isLink) return (true, null);
        if (hasLStat && lstat == null) return (false, null);
        if (hasLStat && !isLink) return (false, lstat);
        var target = TryGetAttributes(c, remote);
        if (target is { IsSymbolicLink: true }) return (true, null);
        return (isLink, target);
    }

    /// <summary>연결이 끊겨 올리지 못한 저장분을 다시 올린다 (목록을 읽어 연결이 살아 있음을 확인한 뒤). 충돌 확인은 평소 저장과 같다</summary>
    private void RetryPendingEdits()
    {
        foreach (var s in _edits.Values.Concat(_retiredEdits).Where(s => s.WaitingForConnection && !s.Disposed).ToList())
        {
            s.WaitingForConnection = false;
            if (s.Debounce is not { } d) continue;
            d.Stop();
            d.Interval = EditDebounce;
            d.Start();
        }
    }
}
