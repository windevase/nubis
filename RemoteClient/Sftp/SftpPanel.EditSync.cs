using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Nubis;

// 편집 저장분을 서버에 올리기 — 저장할 때(SyncEditAsync) · 탭을 닫을 때(FlushEditOnCloseAsync)
public partial class SftpPanel
{
    private async Task SyncEditAsync(EditSession s)
    {
        if (s.Disposed || !IsTracked(s)) return;
        // 같은 원격 파일의 다른 사본(다시 열기 전의 옛 사본)이 올리는 중이거나 충돌 창을 띄워 두었으면 차례를 기다린다 — 서로 덮지 않게
        if (s.Uploading || _edits.Values.Concat(_retiredEdits).Any(o => o != s && o.Uploading && o.Remote == s.Remote))
        {
            s.Debounce?.Start();
            return;
        }
        var name = RemoteName(s.Remote);
        // 읽기부터 업로드 중으로 — 백그라운드에서 읽는 사이 디바운스가 다시 와도 겹쳐 올리지 않게
        s.Uploading = true;
        s.WaitingForConnection = false;
        s.WaitingForUser = null;
        var retried = s.Retrying;
        s.Retrying = false;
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
                s.Retrying = retried;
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
            if (!s.Server.NeedsUpload(hash)) return;   // 내용이 같으면(저장만 누름) 올리지 않음

            uint lostSpecial = 0;   // 원래 파일의 특수 권한(setuid·setgid·sticky)을 새 파일에 못 건 경우
            var asked = 0;
            while (true)
            {
                // 1) 충돌 확인 — 연결 잠금은 서버에 묻는 동안만 잡는다 (확인 창을 띄운 채로 잡고 있지 않게)
                var look = await WithClientLockAsync(c => LookAtRemoteAsync(c, s, data, hash, CancellationToken.None));
                if (look.SameAsLocal) break;   // 앞 업로드가 끝까지 올라갔는데 결과만 못 들은 경우 — 다시 올리지 않는다
                if (look.Conflict == EditConflictKind.TurnedIntoSymlink)
                    throw new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", s.Remote));
                if (look.Conflict == EditConflictKind.BrokenSymlink)
                    throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", s.Remote));
                var ask = look.Conflict != EditConflictKind.None;
                if (ask)
                {
                    var answer = Dialog.Show(Window.GetWindow(this)!, (++asked > 1 ? L.T("확인하는 사이 서버의 파일이 또 바뀌었습니다. 이번에 '예' 를 누르면 그 뒤에 더 바뀌어도 다시 묻지 않고 덮어씁니다.") + "\n\n" : "") + ConflictQuestion(s, look), L.T("편집 충돌"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (s.Disposed || _closed) return;
                    if (answer != MessageBoxResult.Yes)
                    {
                        s.Server.Decline(hash);   // 같은 내용으로 다시 묻지 않음
                        ShowStatus(look.Conflict == EditConflictKind.RemoteMissing ? L.F("올리지 않음: {0} (서버 파일이 사라짐)", name)
                            : s.Server.Damaged ? L.F("올리지 않음: {0} (서버 파일이 잘려 있을 수 있음 — 이 PC 의 사본: {1})", name, s.Local)
                            : L.F("올리지 않음: {0} (서버 파일이 바뀌어 있음)", name), keepIfBusy: true, kind: ToastKind.Warning);
                        return;
                    }
                }
                // 2) 임시 이름으로 올린 뒤 바꿔치기 (UploadOneAsync) — 중간에 끊겨도 원래 파일(/etc 설정 등)은 그대로.
                //    올리는 동안 연결 잠금을 잡아, 사용자 전환(RunAsAsync)·재연결·패널 닫기가 쓰는 중인 연결을 닫지 않게 한다
                var sent = await WithClientLockAsync(async c =>
                {
                    // 확인 창을 띄워 둔 사이 서버 파일이 또 바뀌었으면(다른 사본이 올라감 등) 사용자가 본 것과 다르다 — 처음부터 다시 본다
                    if (ask)
                    {
                        var (link, now) = await Task.Run(() => ReadEditRemoteState(c, s.Remote, s.OpenedAsLink));
                        if (MustAskAgain(asked, link != look.IsLink, now?.LastWriteTimeUtc != look.Attr?.LastWriteTimeUtc || now?.Size != look.Attr?.Size)) return false;
                    }
                    await UploadEditAsync(c, s, data, hash, look, ask, bits => lostSpecial = bits, CancellationToken.None, text => ShowEditWaiting(s, text));
                    return true;
                });
                if (sent) break;
            }
            s.ChannelRetried = false;
            var done = L.F("저장됨 → 서버에 올림: {0}  ({1:HH:mm:ss}, {2})", name, DateTime.Now, HumanSize(data.Length));
            ShowStatus(done, kind: ToastKind.Success);
            if (retried && !IsVisible) Toast.Show(done, ToastKind.Success);   // 숨긴 패널의 상태 줄은 보이지 않는다
            if (lostSpecial != 0)
                ShowStatus(L.F("{0}: 원래 파일의 특수 권한({1})을 새 파일에 걸지 못했습니다. 필요하면 서버에서 chmod 로 다시 설정하세요.", name, SpecialBitsText(lostSpecial)), keepIfBusy: true, kind: ToastKind.Warning);
            // 목록의 크기·시각 갱신 — 올리는 동안 사용자가 다른 폴더로 가는 중이면 그 이동을 버리지 않게 그만둔다
            if (ParentPath(s.Remote) == _cwd && !_busy && _navTarget == null) await NavigateAsync(_cwd);
        }
        // 연결이 끊긴 동안의 저장 — 다시 연결되면 자동으로 올린다
        catch (Exception ex) when (!_closed && !IsShellOrClientAlive())
        {
            // 터미널은 그대로인데 SFTP 쪽만 끊김 — 터미널이 다시 연결될 일이 없으므로 기다리지 않고 새 채널로 한 번 바로 다시 올린다
            var terminalAlive = IsTerminalAlive();
            if (terminalAlive && !s.ChannelRetried && s.Debounce is { } again && !s.Disposed)
            {
                s.ChannelRetried = s.Retrying = true;
                again.Interval = EditDebounce;
                again.Start();
                ShowStatus(WithDamagedNote(s, ex, L.F("SFTP 연결이 끊겨 다시 열어 올립니다: {0}", name)));
                return;
            }
            s.WaitingForConnection = true;
            ShowStatus(WithDamagedNote(s, ex, terminalAlive
                ? L.F("SFTP 연결이 끊겨 올리지 못했습니다: {0} — {1} (SFTP 패널을 새로 고치거나 다시 저장하면 올립니다)", name, ex.Message)
                : L.F("연결이 끊겨 올리지 못했습니다: {0} — {1} (다시 연결되면 자동으로 올립니다)", name, ex.Message)), keepIfBusy: true, kind: ToastKind.Warning);
        }
        // sudo 권한으로 연 파일을 지금은 다른 계정으로 열고 있음(다시 연결된 뒤의 로그인 계정 등) — 그 사용자로 다시 전환하면 올린다
        catch (SftpPermissionDeniedException ex) when (!_closed && s.RunAs is { } user && user != _runAs)
        {
            s.WaitingForUser = user;
            ShowStatus(WithDamagedNote(s, ex, WaitingForUserText(Visibility == Visibility.Visible, SettingsStore.Current.SftpFollowTerminal, name, user, ex.Message)),
                keepIfBusy: true, kind: ToastKind.Warning);
        }
        // 실패는 전송 중이어도 버리지 않는다 — 전송이 끝날 때 결과 문구에 붙여 보인다 (저장이 서버에 안 갔는데 모르는 일이 없게)
        catch (OperationCanceledException ex) when (!_closed)
        {
            ShowStatus(WithDamagedNote(s, ex, L.F("자동 업로드 시간 초과: {0} (다시 저장하면 재시도)", name)), keepIfBusy: true, kind: ToastKind.Warning);
        }
        catch (Exception) when (_closed) { /* 탭이 닫힘 — Close 가 마지막으로 올리고 실패하면 알린다 */ }
        catch (Exception ex)
        {
            ShowStatus(WithDamagedNote(s, ex, L.F("자동 업로드 실패: {0} — {1} (다시 저장하면 재시도)", name, ex.Message)), keepIfBusy: true, kind: ToastKind.Error);
        }
        finally { s.Uploading = false; }
    }

    /// <summary>
    /// 덮어쓰기로 답한 뒤 서버 파일이 또 바뀌었을 때 다시 물을 것인가. 바뀐 것은 한 번만 다시 묻는다 —
    /// 계속 바뀌는 파일(자라는 로그 등)에서 '예' 를 몇 번 눌러도 올라가지 않는 일이 없게. 링크로 바뀐 것은 언제나 다시 본다
    /// </summary>
    /// <param name="asked">지금까지 물은 횟수</param>
    internal static bool MustAskAgain(int asked, bool linkChanged, bool contentChanged) => linkChanged || (contentChanged && asked < 2);

    /// <summary>다른 사용자 권한으로 연 파일을 못 올렸을 때 — 패널이 숨겨졌거나 따라가기가 꺼져 있으면 터미널만 전환해서는 올라가지 않으므로 할 일을 다르게 알린다</summary>
    internal static string WaitingForUserText(bool panelShown, bool follow, string name, string user, string reason) =>
        !follow ? L.F("{0} 은(는) {1} 권한으로 연 파일이라 지금 계정으로는 올리지 못했습니다: {2} (SFTP 패널을 연 채 Settings 에서 '터미널 폴더 따라가기' 를 켜고 터미널을 {1} 로 전환하면 올립니다)", name, user, reason)
        : !panelShown ? L.F("{0} 은(는) {1} 권한으로 연 파일이라 지금 계정으로는 올리지 못했습니다: {2} (SFTP 패널을 열고 터미널을 {1} 로 전환하면 올립니다)", name, user, reason)
        : L.F("{0} 은(는) {1} 권한으로 연 파일이라 지금 계정으로는 올리지 못했습니다: {2} (터미널을 {1} 로 전환하면 자동으로 올립니다)", name, user, reason);

    /// <summary>덮어쓰기 전에 물을 문구</summary>
    private static string ConflictQuestion(EditSession s, RemoteLook look)
    {
        if (look.Conflict == EditConflictKind.RemoteMissing)
            return s.OpenedAsLink
                ? L.F("편집을 시작한 뒤 서버의 심볼릭 링크 대상이 사라졌습니다.\n\n{0}\n\n새로 올릴까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", s.Remote)
                : L.F("편집을 시작한 뒤 서버의 파일이 사라졌습니다.\n\n{0}\n\n다시 올릴까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", s.Remote);
        var (time, size) = (look.Attr!.LastWriteTime, HumanSize(look.Attr.Size));
        return s.Server.Damaged
            ? L.F("앞선 업로드가 중간에 멈춰 서버의 파일이 잘려 있을 수 있습니다. (그 뒤 다른 사람이 고쳤을 수도 있습니다)\n\n{0}\n서버: {1:yyyy-MM-dd HH:mm:ss} · {2}\n\n내가 편집한 내용으로 다시 올릴까요? (아니요를 누르면 서버의 파일은 지금 상태로 남습니다)", s.Remote, time, size)
            : L.F("편집을 시작한 뒤 서버의 파일이 바뀌었습니다.\n\n{0}\n서버: {1:yyyy-MM-dd HH:mm:ss} · {2}\n\n내가 편집한 내용으로 덮어쓸까요? (아니요를 누르면 이번 저장은 올리지 않습니다)", s.Remote, time, size);
    }

    /// <summary>서버의 파일이 잘려 있을 수 있으면 그 사실과 이 PC 의 사본 위치를 붙인다</summary>
    private static string WithDamagedNote(EditSession s, Exception? ex, string text) =>
        !s.Server.Damaged ? text
        : text + "\n" + (ex is SftpPartialOverwriteException or SftpTempKeptException
            ? L.F("이 PC 의 사본을 지우지 마세요: {0}", s.Local)   // 잘렸을 수 있다는 말은 예외 문구에 이미 있다
            : L.F("앞선 업로드가 중간에 멈춰 서버의 파일이 잘려 있을 수 있습니다. 이 PC 의 사본을 지우지 마세요: {0}", s.Local));

    /// <param name="Attr">쓸 대상의 지금 속성 (없으면 null)</param>
    /// <param name="Conflict">덮어쓰기 전에 묻거나 멈춰야 하는 이유. 내가 올리다 멈춘 흔적이면 None</param>
    /// <param name="SameAsLocal">서버의 내용이 이미 올리려는 것과 같음 — 기준값을 맞춰 두었으니 올리지 않아도 된다</param>
    private readonly record struct RemoteLook(bool IsLink, SftpFileAttributes? Attr, EditConflictKind Conflict, bool SameAsLocal = false);

    /// <summary>올리기 전에 서버의 파일을 본다 — 연 뒤로 바뀌었으면, 내가 올리다 멈춘 흔적인지 내용으로 가린다</summary>
    private static async Task<RemoteLook> LookAtRemoteAsync(SftpClient c, EditSession s, byte[] data, string hash, CancellationToken ct)
    {
        // GetAttributes 는 취소를 모른다(응답 대기 최대 60초) — 기다리기만 멈춘다
        var (isLink, attr) = await Task.Run(() => ReadEditRemoteState(c, s.Remote, s.OpenedAsLink)).WaitAsync(ct);
        var conflict = ClassifyEditRemoteState(
            s.OpenedAsLink,
            isLink,
            remoteMissing: attr == null,
            changedOnServer: attr != null && s.Server.ChangedOnServer(attr.LastWriteTimeUtc, attr.Size));
        if (conflict == EditConflictKind.ChangedOnServer && s.Server.WorthComparing(attr!.Size, data.Length) &&
            !attr.IsDirectory && !IsSpecialFile(attr.IsSocket, attr.IsNamedPipe, attr.IsCharacterDevice, attr.IsBlockDevice))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(EditUploadTimeout(attr.Size));
            // 못 읽으면(쓰기 권한만 있는 파일 등) 가릴 수 없으니 묻는다
            if (await ReadOriginalAsync(c, s.Remote, attr.Size, limit.Token) is { } remote)
                switch (await Task.Run(() => s.Server.Judge(remote, data)))
                {
                    case EditServerState.Origin.Mine: return new(isLink, attr, EditConflictKind.None);
                    case EditServerState.Origin.SameAsLocal:
                        s.OpenedAsLink = isLink;
                        s.Server.Uploaded(attr.LastWriteTimeUtc, attr.Size, hash);
                        return new(isLink, attr, EditConflictKind.None, SameAsLocal: true);
                }
        }
        return new(isLink, attr, conflict);
    }

    /// <summary>편집 저장이 서버의 답을 기다리는 중임을 상태 줄에 (전송 중이면 그 표시를 가리지 않는다) — 이어지는 결과 문구가 덮을 때까지 남는다</summary>
    private void ShowEditWaiting(EditSession s, string text) =>
        Dispatcher.BeginInvoke(() => { if (s.Uploading && !s.Disposed && !_closed) ShowStatus(text, untilReplaced: true); });

    /// <summary>
    /// 편집한 내용을 올리고 충돌 판단 기준을 맞춘다 (연결 잠금을 잡은 상태에서 — 잠금을 놓기 전에 기준값까지 바꿔야,
    /// 그 사이 탭을 닫아도 Close 가 옛 기준으로 "서버 파일이 바뀜"이라 잘못 판단하지 않는다)
    /// </summary>
    /// <param name="approved">서버의 파일이 바뀌었는데 사용자가 덮어쓰기로 함</param>
    /// <param name="onWaiting">서버의 답을 오래 기다리게 됐을 때 보일 문구 (마무리 · 되돌리기 — 길면 15분). 백그라운드 스레드에서 불린다</param>
    private static async Task UploadEditAsync(SftpClient c, EditSession s, byte[] data, string hash, RemoteLook look, bool approved, Action<uint>? onSpecialBitsLost, CancellationToken ct,
        Action<string>? onWaiting = null)
    {
        // 채널이 멈추면 잠금을 영원히 잡고 있지 않게 시간 제한 — 전송 단계마다 새로 잰다
        // (원래 내용 받기 · 두 번째 전송이 한 제한을 나눠 쓰면 느린 회선에서 큰 파일이 늘 시간 초과로 끝난다)
        using var limit = new EditUploadLimit(data.Length);
        var timeout = limit.Source;
        var trace = new OverwriteTrace
        {
            KnownOriginal = s.Server.Damaged && !approved ? s.Server.Original : null,
            OnStage = limit.Stage,
            OnMoved = limit.Moved,
            OnFinishing = () => onWaiting?.Invoke(L.F("서버가 저장을 마무리하는 중: {0}", RemoteName(s.Remote))),
        };
        // 탭 닫기의 시간 제한(ct)이 지나면 멈춘다 — 다만 원본을 이미 자른 뒤면 끝까지 쓴다 (timeout 은 그대로 걸린다).
        // 멈추면 되돌리는 데 그만큼 더 걸리고 저장분도 못 올라가며, 되돌릴 내용이 없으면 잘린 채 남는다
        using var stop = ct.Register(() => { if (!trace.Truncated) trace.Stop(timeout); });
        try
        {
            await UploadOneAsync(c, () => new MemoryStream(data, writable: false), s.Remote,
                NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, timeout.Token,
                noFollowSymlink: !look.IsLink,
                onSpecialBitsLost: onSpecialBitsLost, trace: trace,
                onRestoring: () => onWaiting?.Invoke(L.F("원래 내용으로 되돌리는 중: {0}", RemoteName(s.Remote))));
        }
        catch (Exception ex)
        {
            if (ex is not SftpPermissionDeniedException || trace.Truncated) s.Server.Failed(data, hash, trace, approved);
            if (trace.Restored)
                try
                {
                    // 되돌렸어도 수정 시각은 바뀌었다 — 다음 저장 때 남이 고친 것으로 보지 않게
                    var (at, originalHash) = await Task.Run(() => (c.GetAttributes(s.Remote),
                        trace.Original is { } o ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(o)) : null));
                    s.Server.Restored(at.LastWriteTimeUtc, at.Size, originalHash);
                }
                catch { /* 그사이 끊김 — 다음에 내용으로 가린다 (EditServerState.Judge) */ }
            throw;
        }
        s.OpenedAsLink = look.IsLink;
        try
        {
            var a = await Task.Run(() => c.GetAttributes(s.Remote));
            s.Server.Uploaded(a.LastWriteTimeUtc, a.Size, hash);
        }
        catch { s.Server.UploadedUnseen(data, hash); }   // 올리기는 끝났다 — 다음 저장 때 내용으로 가린다
    }

    /// <summary>터미널(SSH) 연결이 살아 있는가 — 터미널 없는 패널이면 false</summary>
    private bool IsTerminalAlive()
    {
        try { return _getShell?.Invoke() is { IsConnected: true }; }
        catch (ObjectDisposedException) { return false; }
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
            if (ReadEditFile(s.Local) is not { } read)
                return s.Server.Damaged ? L.F("{0}\n→ 앞선 업로드가 중간에 멈춰 서버의 파일이 잘려 있을 수 있는데, 이 PC 의 사본도 없어졌습니다. ({1})", s.Remote, s.Local) : null;
            var (data, hash) = read;
            if (!s.Server.NeedsUpload(hash))   // 이미 올렸거나 · 바뀐 것 없거나 · 올리지 않기로 함
                return s.Server.Damaged ? WithDamagedNote(s, null, L.F("{0}\n→ 올리지 않기로 한 저장분입니다.", s.Remote)) : null;
            if (!locked || ct.IsCancellationRequested)
                return WithDamagedNote(s, null, L.F("{0}\n→ 시간 안에 올리지 못했습니다. ({1})", s.Remote, s.Local));
            if (c is not { IsConnected: true })
                return WithDamagedNote(s, null, L.F("{0}\n→ 연결이 끊겨 올리지 못했습니다. ({1})", s.Remote, s.Local));
            var look = await LookAtRemoteAsync(c, s, data, hash, ct);
            if (look.SameAsLocal) return null;
            switch (look.Conflict)
            {
                case EditConflictKind.TurnedIntoSymlink:
                    return WithDamagedNote(s, null, L.F("{0}\n→ 편집 대상이 심볼릭 링크로 바뀌어 올리지 않았습니다. ({1})", s.Remote, s.Local));
                case EditConflictKind.BrokenSymlink or EditConflictKind.RemoteMissing:
                    return L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 사라져 올리지 않았습니다. ({1})", s.Remote, s.Local);
                case EditConflictKind.ChangedOnServer:
                    return WithDamagedNote(s, null, L.F("{0}\n→ 편집을 시작한 뒤 서버 파일이 바뀌어 올리지 않았습니다. ({1})", s.Remote, s.Local));
            }
            await UploadEditAsync(c, s, data, hash, look, approved: false, null, ct);
            return null;
        }
        catch (OperationCanceledException ex) { return WithDamagedNote(s, ex, L.F("{0}\n→ 시간 안에 올리지 못했습니다. ({1})", s.Remote, s.Local)); }
        catch (Exception ex) { return WithDamagedNote(s, ex, $"{s.Remote}\n→ {ex.Message} ({s.Local})"); }
    }
}
