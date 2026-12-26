using System;
using System.Threading.Tasks;

namespace Nubis;

/// <summary>
/// SSH 탭: 터미널이 지금 어느 서버에 있는지. 터미널에서 ssh 로 다른 서버에(또는 docker exec 로 컨테이너에) 들어가면 프롬프트·OSC 7 의 폴더는
/// 이 탭의 서버 것이 아니다 — SFTP 패널이 같은 경로의 엉뚱한 폴더로 따라가 다른 서버의 파일을 편집·삭제하지 않게 한다
/// </summary>
public sealed partial class SshSessionView
{
    /// <summary>로그인 뒤 첫 프롬프트의 호스트 — 계정이 로그인 계정과 달라 보여도(도메인 계정 등) 기억한다. 명령을 치기 전 화면에서만 읽는다</summary>
    private string? _firstPromptHost;
    /// <summary>이 로그인에서 Enter 를 친 적이 있다 — 그 뒤 처음 온 호스트 이름은 ssh 로 들어간 다른 서버의 것일 수 있다</summary>
    private bool _commandEntered;
    /// <summary>마지막으로 본 프롬프트가 다른 서버·컨테이너의 것이었으면 그 호스트</summary>
    private string? _otherHost;
    private readonly UserSwitchWatch _userSwitch = new();

    /// <summary>이 탭이 로그인한 서버의 프롬프트 호스트 이름 (아직 모르면 null)</summary>
    private string? LoginHost => _loginPromptHost ?? _firstPromptHost;

    private void ResetFollowState()
    {
        _osc7Host = null;
        _firstPromptHost = null;
        _commandEntered = false;
        _otherHost = null;
        _userSwitch.Reset();
    }

    /// <summary>
    /// 로그인 뒤 처음 친 명령 줄의 프롬프트는 이 서버의 것이다 — 화면을 주기적으로 읽기(CaptureLoginPromptHostAsync) 전에
    /// 바로 명령을 친 경우에도 서버 이름을 놓치지 않게
    /// </summary>
    private void LearnLoginHost(string? enterLine)
    {
        if (_commandEntered || enterLine == null || TerminalCwd.LeadingPrompt(enterLine) is not { } p) return;
        _firstPromptHost ??= p.Host;
        if (p.User == _authUser) _loginPromptHost ??= p.Host;
    }

    /// <summary>
    /// 처음 온 OSC 7 의 호스트를 이 서버의 것으로 기억해도 되는가. 로그인 셸이 OSC 7 을 보낸다면 첫 프롬프트부터 보낸다 —
    /// 명령을 친 뒤에야 처음 왔고 로그인 프롬프트의 호스트와도 다르면 ssh 로 들어간 다른 서버의 것이다
    /// </summary>
    internal static bool IsLoginOsc7Host(string host, string? loginHost, bool commandEntered) =>
        !commandEntered || loginHost == null || TerminalCwd.SameHost(host, loginHost);

    /// <summary>셸이 OSC 7 로 현재 폴더를 알림</summary>
    private void OnShellCwd(string cwd, string host)
    {
        // 터미널 안에서 ssh 로 다른 서버에 들어가면 그 서버의 OSC 7 이 온다 — 이 서버의 경로가 아니므로 따라가지 않는다
        if (host.Length > 0)
        {
            if (_osc7Host == null && IsLoginOsc7Host(host, LoginHost, _commandEntered)) _osc7Host = host;
            if (!string.Equals(host, _osc7Host, StringComparison.OrdinalIgnoreCase)) return;
            _otherHost = null;   // 이 서버의 셸이 알렸다 = 돌아왔다
        }
        else if (_commandEntered && LoginHost != null)
        {
            // 호스트가 없는 OSC 7 ("file:///path") — 바로 뒤에 그려질 프롬프트로 어느 서버인지 확인한 뒤 따라간다
            _ = FollowHostlessCwdAsync(cwd, _gen);
            return;
        }
        ApplyShellCwd(cwd);
    }

    private void ApplyShellCwd(string cwd)
    {
        _lastCwd = cwd;
        if (SettingsStore.Current.SftpFollowTerminal && _sftp is { IsVisible: true }) _ = _sftp.FollowAsync(cwd);
    }

    private async Task FollowHostlessCwdAsync(string cwd, int gen)
    {
        await Task.Delay(200);
        if (_closed || gen != _gen) return;
        var screen = await _term.ReadPromptScreenAsync(8);
        if (_closed || gen != _gen || CheckOtherHost(screen)) return;
        ApplyShellCwd(cwd);
    }

    /// <summary>
    /// 커서 줄의 프롬프트가 다른 서버·컨테이너의 것인지 보고 상태를 갱신한다. 다른 곳이면 true — 폴더·사용자를 따라가지 않는다.
    /// 프롬프트가 보이지 않으면(명령 실행 중 등) 마지막 판단을 그대로 둔다
    /// </summary>
    private bool CheckOtherHost(string screen)
    {
        if (!TerminalCwd.CursorLineHasText(screen) || TerminalCwd.PromptHost(screen) == null) return _otherHost != null;
        var other = TerminalCwd.OtherHost(screen, LoginHost);
        var entered = other != null && _otherHost == null;
        _otherHost = other;
        if (other == null) return false;
        _lastCwd = null;   // 다른 서버가 알린 폴더일 수 있다. 돌아오면 이 서버의 셸이 다시 알려 주거나 프롬프트로 읽는다
        if (entered && SettingsStore.Current.SftpFollowTerminal && _sftp is { IsVisible: true }) ShowOtherHostNotice(other);
        return true;
    }

    /// <summary>터미널과 SFTP 패널이 서로 다른 서버를 보고 있음을 알린다 (호스트 이름은 서버가 보낸 글자라 제어 문자를 드러내고 줄인다)</summary>
    private void ShowOtherHostNotice(string other)
    {
        var name = McpHelpers.VisibleControlChars(other);
        if (name.Length > 60) name = name[..60] + "…";
        Toast.Show(L.F("터미널이 다른 서버({0})에 있어 SFTP 패널은 따라가지 않습니다. 패널의 파일은 {1} 의 것입니다.", name, _host.DisplayName), ToastKind.Warning, 6000);
    }
}
