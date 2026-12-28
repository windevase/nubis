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
        try { attr = await ReadStateForReopenAsync(s); }
        catch (TimeoutException) { problem = L.T("다른 작업이 연결을 쓰고 있거나 서버의 응답이 늦습니다"); }
        catch (Exception ex) { problem = ex.Message; }
        // 읽는 중이라 못 읽으면(편집기가 쓰는 중) 올리지 않은 저장분이 있는 것으로 본다
        var unsent = await Task.Run(() =>
        {
            try { return ReadEditFile(s.Local) is { } read && s.Server.Unsent(read.Hash); }
            catch { return true; }
        });
        if (_closed || s.Disposed || !_edits.ContainsValue(s)) return true;   // 기다리는 사이 닫혔거나 다른 요청이 새로 받았음
        var action = s.Uploading ? ReopenAction.OpenLocal
            : ClassifyReopen(attr != null, attr != null && s.Server.ChangedOnServer(attr.LastWriteTimeUtc, attr.Size), unsent);
        if (action == ReopenAction.Ask)
        {
            var answer = Dialog.Show(Window.GetWindow(this)!, s.Server.Damaged
                ? L.F("앞선 업로드가 중간에 멈춰 서버의 파일이 잘려 있을 수 있습니다. 이 PC 에는 편집하던 사본이 있습니다.\n\n{0}\n\n그래도 서버의 내용을 받아 열까요? (아니요를 누르면 편집하던 사본을 엽니다. 어느 쪽이든 편집하던 사본은 지우지 않습니다)", s.Remote)
                : L.F("서버의 파일이 바뀌었는데, 이 PC 에는 아직 올리지 않은 편집 내용이 있습니다.\n\n{0}\n\n서버의 새 내용을 받아 열까요? (아니요를 누르면 편집하던 사본을 엽니다. 어느 쪽이든 편집하던 사본은 지우지 않습니다)", s.Remote),
                L.T("편집"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (_closed || s.Disposed || !_edits.ContainsValue(s)) return true;
            action = answer == MessageBoxResult.Yes ? ReopenAction.Refresh : ReopenAction.OpenLocal;
        }
        if (action == ReopenAction.Refresh) return false;
        OpenInEditor(s.Local);
        if (problem != null) ShowStatus(L.F("서버의 지금 내용을 확인하지 못해 전에 받은 사본을 엽니다: {0} ({1})", name, problem), kind: ToastKind.Warning);
        return true;
    }

    /// <summary>다시 열기 전에 서버를 확인하며 기다리는 시간 — 큰 업로드가 연결을 잡고 있거나 서버가 느리면 받아 둔 사본을 바로 연다</summary>
    private static readonly TimeSpan ReopenCheckWait = TimeSpan.FromSeconds(3);

    /// <summary>다시 열 파일의 서버 쪽 속성 (없으면 null). 연결을 못 잡거나 응답이 늦으면 TimeoutException</summary>
    private async Task<SftpFileAttributes?> ReadStateForReopenAsync(EditSession s)
    {
        if (!await _clientLock.WaitAsync(ReopenCheckWait)) throw new TimeoutException();
        try
        {
            var c = await ClientCoreAsync();   // 연결 열기는 기다린다 (비밀번호·OTP 창이 뜰 수 있다)
            var read = Task.Run(() => ReadEditRemoteState(c, s.Remote, s.OpenedAsLink));
            _ = read.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);   // 늦게 끝난 실패는 관찰만
            return (await read.WaitAsync(ReopenCheckWait)).Attr;
        }
        finally { _clientLock.Release(); }
    }

    /// <summary>같은 파일의 옛 사본 중 저장한 적 없는 것을 남겨 두는 최대 개수</summary>
    internal const int MaxRetiredPerFile = 3;

    /// <summary>
    /// 자라는 로그를 거듭 열 때마다 전체 사본 · 감시 · 잠금 핸들이 쌓이지 않게, 한 번도 저장하지 않은 옛 사본을 오래된 것부터 정리한다.
    /// 저장한 적이 있거나 올리지 않은 내용이 있는 사본은 남긴다. 예외를 던지지 않는다
    /// </summary>
    private async Task TrimRetiredEditsAsync(string remote)
    {
        try
        {
            var old = _retiredEdits.Where(s => s.Remote == remote).ToList();
            var excess = old.Count - MaxRetiredPerFile;
            foreach (var s in old)
            {
                if (excess <= 0) return;
                if (s.Uploading || !await Task.Run(() => IsPristine(s))) continue;
                if (s.Uploading || !_retiredEdits.Remove(s)) continue;   // 보는 사이 저장했거나 탭이 닫힘
                s.Dispose();
                await Task.Run(() => DeletePristine(s));
                excess--;
            }
        }
        catch (Exception ex) { Debug.WriteLine($"옛 편집 사본 정리 실패: {ex.Message}"); }
    }

    /// <summary>받은 그대로이고 그 내용이 서버에도 있는가 — 저장해 올린 뒤 원래 내용으로 되돌려 저장했는데 못 올린 사본은 내용이 같아도 아니다</summary>
    internal static bool IsPristine(EditServerState server, string local, string openedHash) => !server.Unsent(openedHash) && IsPristineCopy(local, openedHash);
    private static bool IsPristine(EditSession s) => IsPristine(s.Server, s.Local, s.OpenedHash);

    /// <summary>받은 그대로인 사본의 폴더를 지운다 — 지우기 직전에 한 번 더 본다 (세션은 정리된 뒤여야 한다)</summary>
    private static void DeletePristine(EditSession s)
    {
        if (IsPristine(s) && Path.GetDirectoryName(s.Local) is { } dir && IsEditTempDir(dir)) DeleteTempDirs([dir]);
    }

    /// <summary>편집 사본이 받은 그대로인가 — 내용이 같고, 폴더에 편집기가 남긴 다른 파일(복구 · 백업 파일)도 없을 때만. 못 읽으면 false</summary>
    internal static bool IsPristineCopy(string local, string openedHash)
    {
        try
        {
            var name = Path.GetFileName(local);
            return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(local)!)
                       .All(f => Path.GetFileName(f) is var n && (n == EditLockName || string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) &&
                   HashFile(local) == openedHash;
        }
        catch { return false; }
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

    private static bool IsPending(EditSession s, string? runAs) =>
        !s.Disposed && (s.WaitingForConnection || (s.WaitingForUser != null && s.WaitingForUser == runAs));

    /// <summary>
    /// 연결이 끊겨(또는 그 권한이 아니어서) 올리지 못한 저장분을 다시 올린다 — 연결이 살아 있음을 확인한 뒤, 그 사용자로 전환된 뒤에 부른다.
    /// 충돌 확인은 평소 저장과 같다
    /// </summary>
    private void RetryPendingEdits()
    {
        foreach (var s in _edits.Values.Concat(_retiredEdits).Where(s => IsPending(s, _runAs)).ToList())
        {
            s.WaitingForConnection = false;
            s.WaitingForUser = null;
            s.Retrying = true;
            if (s.Debounce is not { } d) continue;
            d.Stop();
            d.Interval = EditDebounce;
            d.Start();
        }
    }

    /// <summary>
    /// 터미널이 다시 연결됐는데 패널이 숨겨져 있을 때: 끊긴 동안 저장한 편집이 있으면 연결을 열어 올린다.
    /// 없으면 아무것도 하지 않는다 — 숨긴 패널 때문에 채널이나 별도 로그인(OTP)을 열지 않게
    /// </summary>
    public async Task ResumePendingEditsAsync()
    {
        if (_closed || !_edits.Values.Concat(_retiredEdits).Any(s => IsPending(s, _runAs))) return;
        try { await ClientAsync(); }
        catch (Exception ex) { Debug.WriteLine($"편집 저장분을 올릴 연결을 열지 못함: {ex.Message}"); }   // 아래 재시도가 같은 이유를 상태 줄 · 토스트로 알린다
        if (!_closed) RetryPendingEdits();
    }
}
