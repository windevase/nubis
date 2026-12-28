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
    private string? _runAs;
    /// <summary>확인된 sudo 비밀번호 — 같은 패널에서 다시 열 때 묻지 않게 (메모리에만)</summary>
    private string? _sudoPassword;
    private string? _sudoLoginPasswordUsed;
    private readonly HashSet<string> _runAsFailed = [];
    /// <summary>터미널이 다시 연결된 횟수 — 그 전에 시작한 전환의 결과를 새 연결의 것으로 남기지 않게</summary>
    private int _connection;
    /// <summary>사용자를 바꿀 때 옛 채널이 닫히기를 기다리는 한도 — 서버가 세션 수를 빠듯하게 제한하면(MaxSessions 2) 자리가 나야 새 채널을 연다</summary>
    internal static TimeSpan OldChannelWait = TimeSpan.FromSeconds(2);
    /// <summary>sudo 로 여는 동작 (테스트에서 바꿔 끼움)</summary>
    internal Func<SshClient?, string, string, string?, Func<string, string?>, (SftpClient Client, string Home, string? Password)> OpenSudo { get; set; } = SudoSftp.Open;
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
        if (RunAsFailed(user) || _busy) return false;
        // 진행 중인 연결 열기·목록 읽기가 끝난 뒤에 바꾼다 (쓰는 중인 연결을 닫지 않게, 연결을 두 번 열지 않게)
        await _clientLock.WaitAsync();
        try
        {
            if (_closed) return false;
            if (user == _runAs) return true;   // 기다리는 동안 이미 바뀜
            if (RunAsFailed(user) || _busy) return false;
            var previous = _runAs;
            _runAs = user;
            _followFailed = null;   // 다른 사용자 권한이면 같은 폴더도 열릴 수 있다
            var old = _client;
            _client = null;
            var connection = _connection;
            await Task.WhenAny(DisposeLater(old), Task.Delay(OldChannelWait));
            try
            {
                await ClientCoreAsync();
                if (_runAs != user) return false;   // 전환 실패 → OpenRunAsAsync 가 로그인 계정으로 되돌림
                UpdateRunAsBadge();
                if (user != null) ShowStatus(L.F("터미널을 따라 SFTP 를 {0} 권한으로 엽니다.", user));
                RetryPendingEdits();   // 이 사용자 권한으로 연 파일의 미뤄 둔 저장분
                return true;
            }
            catch (Exception ex)
            {
                // 어떤 실패든 기록한다 — 다음 프롬프트마다 다시 시도해 sudo 에 비밀번호를 거듭 보내지 않게 (실패 누적·faillock)
                if (connection == _connection)   // 그 사이 다시 연결됐으면 새 연결의 기록(ResetRunAs)을 건드리지 않는다
                {
                    if (user != null && ex is not OperationCanceledException) _runAsFailed.Add(user);
                    _runAs = previous;
                }
                UpdateRunAsBadge();
                if (FileList.Items.Count > 0) ShowStatus(ex.Message, keepIfBusy: true, kind: ToastKind.Warning);   // 보이는 목록 위에 겹치지 않게
                else ShowMessage(ex.Message);
                return false;
            }
        }
        finally { _clientLock.Release(); }
    }

    /// <summary>ClientAsync 에서: 다른 사용자 권한이면 sudo 로 연다. 실패하면 로그인 계정으로 되돌리고 null</summary>
    private async Task<SftpClient?> OpenRunAsAsync((HostEntry Host, string User, string Password) auth)
    {
        if (_runAs is not { } user) return null;
        if (user == auth.User) { _runAs = null; return null; }
        var connection = _connection;
        var shell = _getShell?.Invoke();
        var loginPassword = SudoLoginPassword?.Invoke() ?? auth.Password;
        if (_sudoLoginPasswordUsed != null && !string.Equals(_sudoLoginPasswordUsed, loginPassword, StringComparison.Ordinal))
            _sudoPassword = null;
        try
        {
            var (client, home, password) = await Task.Run(() =>
                OpenSudo(shell, user, loginPassword, _sudoPassword, reason => Dispatcher.Invoke(() => AskSudoPassword(auth, user, reason))));
            if (connection != _connection)
            {
                _ = DisposeLater(client);   // 옛 연결 위에 열렸다 — 새 셸은 로그인 계정이다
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
            if (connection != _connection) return null;   // 옛 연결에서의 실패 (비밀번호 창이 떠 있는 동안 다시 연결됨) — 새 연결에서는 다시 해 볼 수 있다
            // sudo 거부뿐 아니라 시간 초과·SSH 오류 등 모든 실패를 기록 — 터미널이 다시 연결될 때(ResetRunAs)까지 다시 시도하지 않는다
            // (다시 시도하면 로그인 비밀번호를 sudo -S 로 또 보내 sudo 실패가 쌓인다)
            _runAsFailed.Add(user);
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
        _connection++;
        _runAs = null;
        _sudoPassword = null;
        _sudoLoginPasswordUsed = null;
        _runAsFailed.Clear();
        _separateFailed = null;
        _followFailed = null;
        UpdateRunAsBadge();
        // 끊긴 옛 연결 위의 채널은 바로 놓는다 — 패널이 숨겨져 있어 새로 고치지 않으면 다음에 쓸 때까지
        // 닫힌 옛 SSH 세션(버퍼·소켓 개체 등)을 _client 가 붙잡고 있었다. 새 세션 위에 이미 연 것은 그대로 둔다.
        // 옛 연결은 서버에 쓰던 것이 끝날 때까지 살아 있을 수 있다 — 거기에 연 채널(sudo 권한일 수도 있음)을 계속 쓰지 않게 연결까지 견준다
        var old = _client;
        bool alive;
        try
        {
            alive = old == null || (old.IsConnected &&
                (old is not ISharedConnection s || ReferenceEquals(s.SharedSession, SharedSftpClient.SessionOf(_getShell?.Invoke()))));
        }
        catch { alive = false; }
        if (!alive)
        {
            _client = null;
            _ = DisposeLater(old);
        }
    });

    private void UpdateRunAsBadge()
    {
        RunAsBadge.Visibility = _runAs != null ? Visibility.Visible : Visibility.Collapsed;
        RunAsText.Text = _runAs != null ? L.F("{0} 권한으로 열림 (sudo)", _runAs) : "";
    }
}
