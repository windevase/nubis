using System;
using System.Threading.Tasks;

namespace Nubis;

/// <summary>
/// SSH 탭: 터미널이 지금 어느 서버에 있는지. 터미널에서 ssh 로 다른 서버에(또는 docker exec 로 컨테이너에) 들어가면 프롬프트·OSC 7 의 폴더는
/// 이 탭의 서버 것이 아니다 — SFTP 패널이 같은 경로의 엉뚱한 폴더로 따라가 다른 서버의 파일을 편집·삭제하지 않게 한다
/// </summary>
public sealed partial class SshSessionView
{
    /// <summary>
    /// 이 탭이 로그인한 서버의 프롬프트 호스트 이름 (아직 모르면 null). 로그인마다 한 번만 정하고 바꾸지 않는다 —
    /// 그 뒤에 보이는 다른 이름은 다른 서버다. 다른 서버로 갔을 수 있는 명령(ssh·모르는 별칭)을 친 뒤에는 배우지 않는다
    /// </summary>
    private string? _loginHost;
    /// <summary>명령을 치기 전 첫 프롬프트에 보인 사용자 — 로그인 계정과 달라 보여도(도메인 계정 등) 같은 계정이다</summary>
    private string? _loginUser;
    /// <summary>이 로그인에서 Enter 를 친 적이 있다</summary>
    private bool _commandEntered;
    /// <summary>마지막으로 본 프롬프트가 다른 서버·컨테이너의 것이었으면 그 호스트</summary>
    private string? _otherHost;
    private readonly UserSwitchWatch _userSwitch = new();

    private void ResetFollowState()
    {
        _osc7Host = null;
        _loginHost = null;
        _loginUser = null;
        _commandEntered = false;
        _otherHost = null;
        ResetUserFollow();
        _userSwitch.Reset();
    }

    /// <summary>
    /// 로그인 뒤 처음 친 명령 줄의 프롬프트는 이 서버의 것이다 — 화면을 주기적으로 읽기(CaptureLoginHostAsync) 전에
    /// 바로 명령을 친 경우에도 서버 이름을 놓치지 않게
    /// </summary>
    private void LearnLoginHost(string? enterLine)
    {
        if (_commandEntered || _loginHost != null || enterLine == null || TerminalCwd.LeadingPrompt(enterLine) is not { } p) return;
        _loginHost = p.Host;
        _loginUser = LoginPromptUser(p.User, _authUser);
    }

    /// <summary>연결 직후 첫 프롬프트가 그려지길 기다려 그 호스트 이름을 기억한다 (최대 약 15초)</summary>
    private async Task CaptureLoginHostAsync(int gen)
    {
        for (var i = 0; i < 30 && _loginHost == null; i++)
        {
            await Task.Delay(500);
            if (_closed || gen != _gen || _status != SessionStatus.Connected) return;
            string screen;
            try { screen = await _term.ReadPromptScreenAsync(4); }
            catch { return; }
            if (_closed || gen != _gen || _commandEntered) return;   // 명령을 친 뒤에는 LearnLoginHost · CheckOtherHost 가 판단한다
            LearnLoginHostFromPrompt(screen);
        }
    }

    /// <summary>커서 줄의 프롬프트에서 이 서버의 이름을 기억한다 — 아직 모르고, 다른 서버로 갔을 수 있는 명령을 치지 않았을 때만</summary>
    private void LearnLoginHostFromPrompt(string screen)
    {
        if (_loginHost == null)
        {
            if (LoginHostFromScreen(screen, _userSwitch.MayHaveLeft) is not { } host) return;
            _loginHost = host;
            if (!_commandEntered) _loginUser = LoginPromptUser(TerminalCwd.PromptUser(screen)!, _authUser);
        }
        if (_loginUser == null && _authUser != null && TerminalCwd.PromptUser(screen) == _authUser
            && TerminalCwd.PromptHost(screen) is { } h && TerminalCwd.SameHost(h, _loginHost)) _loginUser = _authUser;
    }

    /// <summary>
    /// 새 프롬프트가 로그인한 서버의 것이라고 믿어도 되면 그 호스트. 미리 친 명령(cd·ls) 뒤에 첫 프롬프트가 온 경우는 믿지만,
    /// ssh 나 무엇을 하는지 모르는 명령(별칭)을 친 뒤라면 계정 이름이 같아도 다른 서버일 수 있어 null
    /// </summary>
    internal static string? LoginHostFromScreen(string screen, bool mayHaveLeft) =>
        !mayHaveLeft && TerminalCwd.CursorLineHasText(screen) ? TerminalCwd.PromptHost(screen) : null;

    /// <summary>
    /// 첫 프롬프트의 사용자를 로그인 계정과 같은 계정으로 볼 이름. 로그인 스크립트가 바로 root 셸을 여는 서버에서
    /// root 를 로그인 계정으로 여기지 않는다
    /// </summary>
    internal static string? LoginPromptUser(string promptUser, string? authUser) =>
        promptUser == "root" && authUser != "root" ? null : promptUser;

    /// <summary>프롬프트에 보인 이름이 로그인 계정인가 — 도메인 계정(CORP\me · me@corp)은 셸에 "me" 로 보일 수 있다</summary>
    internal static bool IsLoginAccount(string? promptUser, string authUser) =>
        promptUser is { Length: > 0 } u && (u == authUser
            || authUser.EndsWith("\\" + u, StringComparison.OrdinalIgnoreCase) || authUser.StartsWith(u + "@", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 처음 온 OSC 7 의 호스트를 이 서버의 것으로 기억해도 되는가. 로그인 셸이 OSC 7 을 보낸다면 첫 프롬프트부터 보낸다 —
    /// 명령을 친 뒤에야 처음 왔고 로그인 프롬프트의 호스트와도 다르면(이름을 모르면, 다른 서버로 갔을 수 있는 명령을 쳤으면) 다른 서버의 것이다
    /// </summary>
    internal static bool IsLoginOsc7Host(string host, string? loginHost, bool commandEntered, bool mayHaveLeft) =>
        !commandEntered || (loginHost == null ? !mayHaveLeft : TerminalCwd.SameHost(host, loginHost));

    /// <summary>셸이 OSC 7 로 현재 폴더를 알림</summary>
    private void OnShellCwd(string cwd, string host)
    {
        // 터미널 안에서 ssh 로 다른 서버에 들어가면 그 서버의 OSC 7 이 온다 — 이 서버의 경로가 아니므로 따라가지 않는다
        if (host.Length > 0)
        {
            if (_osc7Host == null && IsLoginOsc7Host(host, _loginHost, _commandEntered, _userSwitch.MayHaveLeft)) _osc7Host = host;
            if (_osc7Host == null || !TerminalCwd.SameHost(host, _osc7Host)) return;
            _otherHost = null;   // 이 서버의 셸이 알렸다 = 돌아왔다
        }
        else if (_commandEntered)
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
        _cwdSinceEnter = true;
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
        LearnLoginHostFromPrompt(screen);
        var other = TerminalCwd.OtherHost(screen, _loginHost, _userSwitch.MayHaveLeft);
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
        var name = ShownName(other);
        Toast.Show(_loginHost == null
            ? L.F("터미널이 이 서버에 있는지 알 수 없어(프롬프트의 호스트: {0}) SFTP 패널은 따라가지 않습니다. 패널의 파일은 {1} 의 것입니다.", name, _host.DisplayName)
            : L.F("터미널이 다른 서버에 있는 것으로 보여(프롬프트의 호스트가 {0}) SFTP 패널은 따라가지 않습니다. 패널의 파일은 {1} 의 것입니다.", name, _host.DisplayName),
            ToastKind.Warning, 6000);
    }

    /// <summary>서버가 보낸 이름을 알림에 보일 때 — 제어 문자를 드러내고 줄인다</summary>
    private static string ShownName(string raw)
    {
        var name = McpHelpers.VisibleControlChars(raw);
        return name.Length > 60 ? name[..60] + "…" : name;
    }
}
