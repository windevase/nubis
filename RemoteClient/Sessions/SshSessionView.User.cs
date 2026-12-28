using System.Threading.Tasks;

namespace Nubis;

/// <summary>
/// SSH 탭: 터미널 셸의 사용자(sudo su -)와 SFTP 패널의 사용자. 사용자가 전환 명령을 직접 친 것을 알아보면 패널도 바꾸고(FollowPromptUser),
/// 알아보지 못하면(별칭 · sudo !! · 전환 스크립트) 패널을 바꾸지 않되 그 셸의 ~ 를 패널의 홈으로 풀지 않고 알린다(FollowOtherUser)
/// </summary>
public sealed partial class SshSessionView
{
    private bool _switchingUser;
    /// <summary>패널의 사용자를 바꾸는 동안 온 프롬프트 화면 — 전환이 끝난 뒤 본다</summary>
    private string? _screenWhileSwitching;
    /// <summary>마지막 Enter 뒤에 셸이 OSC 7 로 폴더를 알렸는가 — 아니면 _lastCwd 는 앞 사용자의 셸이 알린 옛 값일 수 있다</summary>
    private bool _cwdSinceEnter;
    /// <summary>패널과 다른 사용자의 셸에 있다</summary>
    private bool _inOtherUser;
    /// <summary>다른 사용자의 셸을 따라 패널을 옮긴 폴더 (절대 경로가 보이는 프롬프트만)</summary>
    private string? _otherUserCwd;
    /// <summary>이미 알린 다른 사용자 — 드나들 때마다 되풀이하지 않는다</summary>
    private string? _notifiedUser;

    private void ResetUserFollow()
    {
        _screenWhileSwitching = null;
        _cwdSinceEnter = false;
        _inOtherUser = false;
        _otherUserCwd = null;
        _notifiedUser = null;
        _pickedFolder = null;
    }

    /// <summary>
    /// 프롬프트의 사용자가 바뀌었으면(sudo su - → root, exit → 로그인 계정) SFTP 도 그 사용자 권한으로 바꾼다.
    /// 바꾸는 중이면 true — 폴더 따라가기는 전환이 끝난 뒤 새 홈 기준으로 한다.
    /// </summary>
    /// <param name="switchTyped">사용자가 사용자 전환 명령을 쳤는가 (UserSwitchWatch) — 아니면 다른 사용자 권한으로 바꾸지 않는다.
    /// 화면의 프롬프트는 서버 출력(tail -f 로 보는 로그 등)이 흉내 낼 수 있다. 로그인 계정으로 돌아가는 것은 언제나 따라간다</param>
    private bool FollowPromptUser(string screen, bool switchTyped)
    {
        if (_sftp == null || _authUser == null || _switchingUser || TerminalCwd.PromptUser(screen) is not { } user) return false;
        // 로그인한 서버의 프롬프트일 때만 — 터미널에서 ssh 로 다른 서버에, docker exec 로 컨테이너에 들어간 프롬프트(root@abc123)를
        // 이 서버의 사용자 전환으로 보고 sudo -u 를 시도하지 않게. 로그인한 서버의 이름을 모르면 따라가지 않는다
        if (_loginHost == null || !TerminalCwd.SameHost(TerminalCwd.PromptHost(screen)!, _loginHost)) return false;
        var want = TerminalCwd.SamePanelUser(user, null, _authUser, _loginUser) ? null : user;
        if (want != null && !switchTyped) return false;
        // 로그인 계정의 프롬프트를 본 적이 있을 때만 — 로그인하자마자 컨테이너 등 다른 셸로 들어가는 서버에서는 전환으로 단정하지 않는다
        if (want != null && !IsLoginAccount(_loginUser, _authUser)) return false;
        if (want == _sftp.RunAs || _sftp.RunAsFailed(want)) return false;
        _userSwitch.Done();
        _ = SwitchSftpUserAsync(want, screen);
        return true;
    }

    private async Task SwitchSftpUserAsync(string? user, string screen)
    {
        _switchingUser = true;
        try
        {
            // 새 셸 — 앞 셸이 OSC 7 로 알려준 폴더는 더 이상 맞지 않는다
            _lastCwd = null;
            _promptCwd = null;
            _lastPromptScreen = null;
            _promptSeq++;
            _pickedFolder = null;
            _inOtherUser = false;
            _otherUserCwd = null;
            if (_sftp is not { } panel || !await panel.RunAsAsync(user)) return;
            // 홈이 바뀌었으니(~ = /root 등) 새 홈 기준으로 프롬프트의 폴더를 다시 계산
            var cwd = await CheckedFolderAsync(screen, panel) is { } checkedFolder
                ? checkedFolder.Folder
                : TerminalCwd.Resolve(screen, panel.Home, panel.Home);
            if (cwd != null) _promptCwd = cwd;
            await panel.FollowAsync(cwd != null && MayAutoFollow(cwd, panel.Home) ? cwd : panel.Home);
        }
        finally
        {
            _switchingUser = false;
            var newer = _screenWhileSwitching;
            _screenWhileSwitching = null;
            if (newer != null && !_closed)
            {
                _lastPromptScreen = null;
                OnPromptScreen(newer);   // 전환하는 동안 온 프롬프트 (이어서 친 cd · exit)
            }
        }
    }

    /// <summary>커서 줄의 프롬프트가 SFTP 패널과 다른 사용자의 것이면 그 사용자. 같거나 알 수 없으면 null</summary>
    private string? OtherShellUser(string screen) =>
        _authUser != null && TerminalCwd.CursorLineHasText(screen) && TerminalCwd.PromptUser(screen) is { } user
        && !TerminalCwd.SamePanelUser(user, _sftp?.RunAs, _authUser, _loginUser) ? user : null;

    /// <summary>
    /// 패널과 다른 사용자의 셸이면 true: 프롬프트의 ~ 는 그 사용자의 홈이라 따라가지 않고 알린다.
    /// 절대 경로가 보이면("root@web:/etc#") 누구의 셸이든 같은 폴더이므로 따라간다
    /// </summary>
    private bool FollowOtherUser(string screen)
    {
        if (_sftp == null || OtherShellUser(screen) is not { } user) return false;
        _inOtherUser = true;
        if (!_cwdSinceEnter) _lastCwd = null;   // 앞 사용자의 셸이 알린 폴더
        NotifyOtherUser(user);
        if (_lastCwd == null && TerminalCwd.AbsoluteFolder(screen) is { } cwd && cwd != _otherUserCwd)
        {
            _otherUserCwd = cwd;
            if (SettingsStore.Current.SftpFollowTerminal && _sftp.IsVisible) _ = AutoFollowAsync(_sftp, cwd);
        }
        return true;
    }

    /// <summary>패널과 같은 사용자의 셸로 돌아왔다. 그사이 패널을 옮겼으면 true</summary>
    private bool LeaveOtherUser()
    {
        if (!_inOtherUser) return false;
        _inOtherUser = false;
        var moved = _otherUserCwd != null || _lastCwd != null;
        _otherUserCwd = null;
        if (!_cwdSinceEnter) _lastCwd = null;   // 다른 사용자의 셸이 알린 폴더
        return moved;
    }

    /// <summary>터미널과 SFTP 패널의 사용자가 다름을 알린다. 누르면 패널도 그 사용자 권한으로 연다</summary>
    /// <param name="always">이미 알린 사용자여도 다시 (사용자가 ~ 경로를 눌러 이유를 알아야 할 때)</param>
    private void NotifyOtherUser(string user, bool always = false)
    {
        if (_closed || _authUser == null || _sftp is not { IsVisible: true } panel) return;
        if (!always && (_notifiedUser == user || !SettingsStore.Current.SftpFollowTerminal)) return;
        if (panel.RunAsFailed(user) && !always) return;   // 전환에 실패한 이유를 이미 알렸다
        _notifiedUser = user;
        // 로그인 계정으로 돌아온 것은 다음 프롬프트에서 스스로 따라가고, 이미 실패한 사용자는 다시 시도하지 않는다
        var canSwitch = !panel.RunAsFailed(user) && !TerminalCwd.SamePanelUser(user, null, _authUser, _loginUser);
        var text = L.F("터미널은 {0}, SFTP 패널은 {1} 계정입니다. 패널은 {0} 의 홈 폴더(~)를 따라가지 않습니다.", ShownName(user), ShownName(panel.RunAs ?? _authUser));
        if (canSwitch) text += "\n" + L.F("여기를 누르면 패널도 {0} 권한(sudo)으로 엽니다.", ShownName(user));
        Toast.Show(text, ToastKind.Warning, 8000, canSwitch ? () => _ = SwitchByClickAsync(user) : null);
    }

    /// <summary>알림을 눌러 패널을 그 사용자 권한으로 — 전환 명령을 친 것과 같은 사용자의 뜻이다</summary>
    private async Task SwitchByClickAsync(string user)
    {
        if (_closed || _status != SessionStatus.Connected) return;
        var gen = _gen;
        var screen = await _term.ReadPromptScreenAsync(8);
        if (_closed || gen != _gen || _switchingUser || _sftp == null || CheckOtherHost(screen)) return;
        // 알림이 떠 있는 동안 셸이 바뀌었으면(exit) 그만둔다
        if (OtherShellUser(screen) != user || _sftp.RunAsFailed(user)) return;
        await SwitchSftpUserAsync(user, screen);
    }
}
