using System;

namespace Nubis;

/// <summary>SSH 탭: 로그인 중 서버가 요구해 바꾼 비밀번호의 저장·재사용 (대상 서버·점프 서버)</summary>
public sealed partial class SshSessionView
{
    /// <summary>
    /// 대상 서버의 요구로 비밀번호를 바꿈 (UI 스레드, 로그인 직후). 이 호스트에 저장된 비밀번호를 쓰던 경우면 새 값으로 저장하고, 이 탭의 다음 연결도 새 값을 쓴다.
    /// 단 저장된 비밀번호가 SSH 키의 암호로 쓰이던 값이면 덮어쓰지 않는다 (키를 열 수 없게 됨 — 이 탭의 재연결·SFTP 도 키 암호를 그대로 쓴다)
    /// </summary>
    /// <returns>앞으로 쓸 비밀번호와, 아직 저장하지 않아 로그인 완료 때 저장할지 (여기서 저장했으면 false)</returns>
    private (string Password, bool Save) OnPasswordChanged(string user, string password, string newPassword, bool passwordIsKeyPassphrase, bool save)
    {
        var change = SshAuth.AfterPasswordChange(password, newPassword, passwordIsKeyPassphrase, _saveCredentials != null, _host.Password, save);
        _term.Info(L.T("비밀번호를 변경했습니다."), "32");
        if (change.KeptKeyPassphrase)
            _term.Info(L.T("저장된 비밀번호가 SSH 키 암호로 쓰이고 있어 새 서버 비밀번호는 저장하지 않았습니다. 서버 비밀번호를 저장하려면 호스트·Vault 에 키 암호를 따로 저장하세요."), "33");
        _authUser = user;
        _authPassword = change.Password;
        _authPasswordIsKeyPassphrase = passwordIsKeyPassphrase;
        _askCredentials = false;
        if (!change.Save) return (change.Password, false);
        _host.Username = user;
        _host.Password = change.Password;
        _saveCredentials?.Invoke(user, change.Password);
        return (change.Password, false);
    }

    /// <summary>이 탭에서 점프 서버 비밀번호를 바꿈 (점프 서버 Id · 사용자명 · 옛 · 새 비밀번호). 저장값이 옛 값이면 다음 연결에 새 값을 쓴다</summary>
    private (Guid Id, string User, string Old, string New)? _jumpPasswordChange;

    /// <summary>
    /// 점프 서버가 요구해 비밀번호를 바꿈 (UI 스레드). 저장된 비밀번호로 로그인하던 경우만 새 값으로 저장한다 —
    /// 대상 서버와 같은 기준 (점프 서버 호스트 또는 그 Vault 계정, SessionSource.SaveJumpCredentials).
    /// </summary>
    /// <param name="passwordIsKeyPassphrase">점프 서버에 저장된 비밀번호가 SSH 키 암호로 쓰였다 — 새 서버 비밀번호로 덮어쓰지 않는다</param>
    private void OnJumpPasswordChanged(HostEntry jump, string newPassword, bool passwordIsKeyPassphrase = false)
    {
        _term.Info(L.T("점프 서버 비밀번호를 변경했습니다."), "32");
        if (passwordIsKeyPassphrase)
        {
            _term.Info(L.T("점프 서버에 저장된 비밀번호가 SSH 키 암호로 쓰이고 있어 새 서버 비밀번호는 저장하지 않았습니다. 서버 비밀번호를 저장하려면 호스트·Vault 에 키 암호를 따로 저장하세요."), "33");
            return;
        }
        var old = jump.Password;
        if (string.IsNullOrEmpty(old) || old == newPassword) return;
        _jumpPasswordChange = (jump.Id, jump.Username, old, newPassword);
        jump.Password = newPassword;   // 접속용 사본 — 이 탭의 다음 연결(Reload 없는 빠른 접속 포함)도 새 값으로
        _source?.SaveJumpCredentials?.Invoke(jump.Username, newPassword);
    }
}
