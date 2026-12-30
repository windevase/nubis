using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using Renci.SshNet;

namespace Nubis;

/// <summary>
/// SFTP 패널의 사용자 전환 — 터미널이 sudo su - 등으로 다른 사용자가 되면 SFTP 도 그 사용자 권한으로 (SudoSftp).
/// 실패한 사용자는 이 패널에서 다시 시도하지 않는다 (sudo 실패 누적·비밀번호 창 반복 방지).
/// </summary>
public partial class SftpPanel
{
    /// <summary>SFTP 를 여는 사용자 (null 이면 로그인 계정)</summary>
    private volatile string? _runAs;
    /// <summary>확인된 sudo 비밀번호 — 같은 패널에서 다시 열 때 묻지 않게 (메모리에만)</summary>
    private volatile string? _sudoPassword;
    private string? _sudoLoginPasswordUsed;
    private readonly HashSet<string> _runAsFailed = [];
    /// <summary>전송 중이라 상태줄에 못 띄운 알림 — 전송이 끝날 때 결과 문구에 붙인다</summary>
    private string? _pendingNotice;

    /// <summary>전송 결과 문구에 미뤄 둔 알림을 붙인다 (둘 다 없으면 null)</summary>
    public static string? AppendNotice(string? result, string? notice) =>
        string.IsNullOrEmpty(notice) ? result
        : string.IsNullOrEmpty(result) ? notice
        : result + "\n" + notice;

    /// <summary>지금 SFTP 를 여는 사용자 (null 이면 로그인 계정)</summary>
    public string? RunAs => _runAs;

    /// <summary>이 사용자로 전환을 시도했다가 실패한 적이 있음</summary>
    public bool RunAsFailed(string? user) => user != null && _runAsFailed.Contains(user);

    /// <summary>
    /// SFTP 를 user 권한으로 다시 연다 (null 이면 로그인 계정). 전송 중이면 바꾸지 않는다.
    /// 성공하면 Home 이 그 사용자의 홈이 된다. 실패하면 사유를 상태줄에 보이고 false.
    /// </summary>
    public async Task<bool> RunAsAsync(string? user)
    {
        if (user == _runAs) return true;
        if (RunAsFailed(user) || IsTransferBusy) return false;
        var gen = System.Threading.Volatile.Read(ref _sessionGen);
        // 진행 중인 연결 열기·목록 읽기가 끝난 뒤에 바꾼다 (쓰는 중인 연결을 닫지 않게, 연결을 두 번 열지 않게)
        await _clientLock.WaitAsync();
        try
        {
            if (_closed || gen != System.Threading.Volatile.Read(ref _sessionGen)) return false;
            if (user == _runAs) return true;   // 기다리는 동안 이미 바뀜
            if (RunAsFailed(user) || IsTransferBusy) return false;
            try
            {
                await ClientCoreAsync(useTargetRunAs: true, targetRunAs: user);
                if (_closed || gen != System.Threading.Volatile.Read(ref _sessionGen)) return false;
                UpdateRunAsBadge();
                if (_runAs != user) return false;   // 전환 실패 → 로그인 계정으로 유지/되돌림
                if (user != null) ShowStatus(L.F("터미널을 따라 SFTP 를 {0} 권한으로 엽니다.", user));
                return true;
            }
            catch (Exception ex)
            {
                if (_closed || gen != System.Threading.Volatile.Read(ref _sessionGen)) return false;
                // 어떤 실패든 기록한다 — 다음 프롬프트마다 다시 시도해 sudo 에 비밀번호를 거듭 보내지 않게 (실패 누적·faillock)
                if (user != null && ex is not OperationCanceledException) _runAsFailed.Add(user);
                UpdateRunAsBadge();
                if (IsOpen) ShowStatus(ex.Message, kind: ToastKind.Warning); else ShowMessage(ex.Message);
                return false;
            }
        }
        finally { _clientLock.Release(); }
    }

    /// <summary>ClientAsync 에서: 다른 사용자 권한이면 sudo 로 연다. 실패하면 로그인 계정으로 되돌리고 null (RunAsAsync 에서 호출 시 예외)</summary>
    private async Task<SftpClient?> OpenRunAsAsync((HostEntry Host, string User, string Password) auth, string? targetRunAs, bool throwOnFailure)
    {
        if (targetRunAs is not { } user) return null;
        if (user == auth.User)
        {
            if (!throwOnFailure)
            {
                _runAs = null;
                UpdateRunAsBadge();
            }
            return null;
        }
        var gen = System.Threading.Volatile.Read(ref _sessionGen);
        var shell = _getShell?.Invoke();
        var loginPassword = SudoLoginPassword?.Invoke() ?? auth.Password;
        if (_sudoLoginPasswordUsed != null && !string.Equals(_sudoLoginPasswordUsed, loginPassword, StringComparison.Ordinal))
            _sudoPassword = null;
        var cachedPassword = _sudoPassword;
        try
        {
            var (client, home, password) = await Task.Run(() =>
                SudoSftp.Open(shell, user, loginPassword, cachedPassword, reason => PromptOnUiIfActive(gen, () => AskSudoPassword(auth, user, reason))));
            if (_closed || gen != System.Threading.Volatile.Read(ref _sessionGen))
            {
                DisposeLater(client);
                return null;
            }
            if (password != null)
            {
                _sudoPassword = password;
                _sudoLoginPasswordUsed = loginPassword;
            }
            _home = home;
            return client;
        }
        catch (Exception ex)
        {
            if (_closed || gen != System.Threading.Volatile.Read(ref _sessionGen))
                return null;
            if (cachedPassword != null)
            {
                _sudoPassword = null;
                _sudoLoginPasswordUsed = null;
            }
            // sudo 거부뿐 아니라 시간 초과·SSH 오류 등 모든 실패를 기록 — 터미널이 다시 연결될 때(ResetRunAs)까지 다시 시도하지 않는다
            // (다시 시도하면 로그인 비밀번호를 sudo -S 로 또 보내 sudo 실패가 쌓인다)
            _runAsFailed.Add(user);
            if (throwOnFailure) throw;
            _runAs = null;
            UpdateRunAsBadge();
            // 전송·편집 열기 중이면(BeginTransfer 가 연결보다 먼저) 전송 결과 문구에 붙여 보인다 (keepIfBusy → EndTransfer)
            var notice = L.F("SFTP 를 {0} 권한으로 열지 못해 {1} 로 엽니다 — {2}", user, auth.User, ex.Message);
            ShowStatus(notice, keepIfBusy: true, kind: ToastKind.Warning);
            return null;
        }
    }

    private string? AskSudoPassword((HostEntry Host, string User, string Password) auth, string user, string reason)
    {
        var instruction = L.F("터미널이 {0} 로 전환되어 SFTP 도 {0} 권한으로 엽니다.", user);
        if (reason.Length > 0) instruction += "\n" + reason;
        var answers = AuthPromptDialog.Ask(Window.GetWindow(this), $"{auth.User}@{auth.Host.DisplayName} ({auth.Host.Address})",
            new AuthPromptRequest(L.T("sudo 비밀번호"), instruction, [new AuthPromptField(L.F("[sudo] {0} 의 비밀번호", auth.User), true)]));
        return answers is { Length: > 0 } ? answers[0] : null;
    }

    /// <summary>터미널이 다시 연결됨 — 새 셸은 로그인 계정이므로 다음 연결부터 로그인 계정으로, 실패 기록(별도 연결 인증 실패 포함)도 지운다</summary>
    public void ResetRunAs() => Dispatcher.Invoke(() =>
    {
        var wasRunAs = _runAs != null;
        var gen = System.Threading.Interlocked.Increment(ref _sessionGen);
        _runAs = null;
        _sudoPassword = null;
        _sudoLoginPasswordUsed = null;
        _runAsFailed.Clear();
        _separateAuthFailed = null;
        _followFailed = null;
        UpdateRunAsBadge();
        // 끊긴 옛 연결, sudo 전환 중이던 연결, 또는 새 터미널 세션과 다른 세션 위에 열린 채널은 바로 놓는다.
        var old = _client;
        if (old == null)
        {
            _home = "/";
            return;
        }
        bool alive;
        try { alive = old.IsConnected; } catch { alive = false; }
        if (wasRunAs || old is not SharedSftpClient shared || !shared.UsesSessionOf(_getShell?.Invoke()) || !alive)
        {
            System.Threading.Volatile.Write(ref _retiringClient, old);
            bool transferIdle;
            lock (_transferLock) transferIdle = _activeTransfer.IsCompleted;
            if (transferIdle && _clientLock.Wait(0))
            {
                var detached = false;
                try
                {
                    if (!_closed && ReferenceEquals(_client, old))
                    {
                        _client = null;
                        _home = "/";
                        detached = true;
                    }
                    System.Threading.Interlocked.CompareExchange(ref _retiringClient, null, old);
                }
                finally { _clientLock.Release(); }
                if (detached) DisposeLater(old);
            }
            else
            {
                _ = RetireStaleClientAsync(old, gen);
            }
        }
    });

    private async Task RetireStaleClientAsync(SftpClient old, int gen)
    {
        var detached = false;
        try
        {
            if (_closed)
            {
                System.Threading.Interlocked.CompareExchange(ref _retiringClient, null, old);
                return;
            }
            await _clientLock.WaitAsync();
            try
            {
                if (!_closed && ReferenceEquals(_client, old))
                {
                    _client = null;
                    _home = "/";
                    detached = true;
                }
                System.Threading.Interlocked.CompareExchange(ref _retiringClient, null, old);
            }
            finally { _clientLock.Release(); }
            if (!detached) return;
            Task transfer;
            lock (_transferLock) transfer = _activeTransfer;
            try
            {
                if (!transfer.IsCompleted) await transfer;
            }
            catch { }
            finally { DisposeLater(old); }
        }
        catch { }
    }

    private void UpdateRunAsBadge()
    {
        RunAsBadge.Visibility = _runAs != null ? Visibility.Visible : Visibility.Collapsed;
        RunAsText.Text = _runAs != null ? L.F("{0} 권한으로 열림 (sudo)", _runAs) : "";
    }
}
