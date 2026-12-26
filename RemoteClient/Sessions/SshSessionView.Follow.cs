using System;
using System.Linq;
using System.Text.RegularExpressions;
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
    /// <summary>다른 서버에 있는 동안 화면에서 "Connection to … closed." 를 봤다 (그 뒤로 호스트가 보이는 프롬프트는 아직)</summary>
    private bool _closedSeen;
    /// <summary>프롬프트를 지켜보지 않는 동안 Enter 줄로 다른 서버에 들어간 것을 알았다 — 다음에 프롬프트를 볼 때 알린다</summary>
    private bool _enteredByLine;
    /// <summary>
    /// 다른 서버(_otherHost)에 들어갔다가 나온 것 같은데 프롬프트에 호스트가 보이지 않아(oh-my-zsh 기본 테마 · "$") 지금 어디인지 모른다 —
    /// 폴더·사용자는 계속 따라가지 않되, 옛 호스트 안에 있다고 단정하지 않는다
    /// </summary>
    private bool MaybeBack => _otherHost != null && (_userSwitch.ExitTyped || _closedSeen);
    private readonly UserSwitchWatch _userSwitch = new();

    private void ResetFollowState()
    {
        _osc7Host = null;
        _loginHost = null;
        _loginUser = null;
        _commandEntered = false;
        _otherHost = null;
        _closedSeen = false;
        _enteredByLine = false;
        _promptSeq++;   // 앞 연결의 프롬프트로 서버에 묻던 것은 버린다
        ResetUserFollow();
        _userSwitch.Reset();
    }

    /// <summary>
    /// Enter 를 친 줄에 호스트가 보이면 지금 어디인지 안다 — 프롬프트를 지켜보지 않을 때(패널이 닫힘)도 옛 판단이 남지 않고,
    /// 다른 서버에서 띄운 프로그램(mysql · 비밀번호 질문)의 화면에서도 그 서버를 안다. 로그인한 서버의 이름을 모르면
    /// CheckOtherHost 처럼 떠났을 수 있을 때만 다른 서버로 본다
    /// </summary>
    private void NoteEnterLine(string? enterLine)
    {
        if (enterLine == null || TerminalCwd.LeadingPrompt(enterLine) is not { } p) return;
        _userSwitch.AtKnownPrompt();
        _closedSeen = false;
        var other = _loginHost != null ? !TerminalCwd.SameHost(p.Host, _loginHost) : _otherHost != null || _userSwitch.MayHaveLeft;
        if (other && _otherHost == null) _enteredByLine = true;
        _otherHost = other ? p.Host : null;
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
        _ = Task.Run(ShellPrompt.Warm);   // 첫 프롬프트를 기다리는 동안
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
        if (_loginUser == null && _authUser != null && TerminalCwd.PromptUser(screen) is { } u && IsLoginAccount(u, _authUser)
            && TerminalCwd.PromptHost(screen) is { } h && TerminalCwd.SameHost(h, _loginHost)) _loginUser = u;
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

    /// <summary>
    /// 프롬프트에 보인 이름이 로그인 계정인가 — 도메인 계정은 로그인 이름과 셸의 이름이 me · CORP\me · me@corp.local 중 서로 다른 모양일 수 있다.
    /// 둘 다 같은 모양의 도메인이 붙었으면 도메인도 같아야 한다
    /// </summary>
    internal static bool IsLoginAccount(string? promptUser, string authUser)
    {
        if (promptUser is not { Length: > 0 }) return false;
        if (promptUser == authUser) return true;
        var (a, b) = (SplitAccount(promptUser), SplitAccount(authUser));
        if (a.Domain == null && b.Domain == null || a.Name.Length == 0) return false;
        return string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
            && (a.Form != b.Form || string.Equals(a.Domain, b.Domain, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"CORP\me" · "me@corp.local" → 이름 · 도메인 · 모양('\\' · '@'). 도메인이 없으면 null</summary>
    private static (string Name, string? Domain, char Form) SplitAccount(string account)
    {
        if (account.IndexOf('\\') is >= 0 and var i) return (account[(i + 1)..], account[..i], '\\');
        return account.IndexOf('@') is > 0 and var j ? (account[..j], account[(j + 1)..], '@') : (account, null, ' ');
    }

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
        if (SettingsStore.Current.SftpFollowTerminal && _sftp is { IsVisible: true }) _ = AutoFollowAsync(_sftp, cwd);
    }

    /// <summary>
    /// 패널이 스스로 따라가도 되는 폴더인가. autofs 의 /net/이름 · 네트워크 경로(//서버/공유)는 열어 보기만 해도 서버가 그 이름의 다른 서버로 접속한다 —
    /// 폴더는 서버 출력(OSC 7 · 프롬프트)이 정하므로 자동 승인된 printf 하나로도 그 접속을 일으킬 수 있다. 사용자가 패널에서 직접 가는 것은 막지 않는다
    /// </summary>
    /// <param name="home">패널의 홈 폴더 — 홈이 /net/이름 아래인 서버는 로그인할 때 이미 그 이름에 접속했으므로 같은 이름 아래는 따라간다</param>
    internal static bool MayAutoFollow(string path, string home)
    {
        if (McpSftpRules.LooksLikeNetworkPath(path)) return false;
        if (AutomountRoot(home) is { } root && (path == root || path.StartsWith(root + "/", StringComparison.Ordinal)) && !path.Split('/').Contains(".."))
            path = path[root.Length..];   // 그 아래에 또 있는 net 은 아래에서 그대로 본다
        return !ReadOnlyCommands.ReachesAutomount(path, cd: true);
    }

    /// <summary>"/net/fs1/home/u" → "/net/fs1". 그런 홈이 아니면 null</summary>
    private static string? AutomountRoot(string home) =>
        home.Split('/') is ["", "net", { Length: > 0 } name, ..] && name is not ("." or "..") ? "/net/" + name : null;

    /// <summary>터미널을 따라 패널을 옮긴다 — 모든 자동 이동은 이것을 거친다</summary>
    private static Task AutoFollowAsync(SftpPanel panel, string path) =>
        MayAutoFollow(path, panel.Home) ? panel.FollowAsync(path) : Task.CompletedTask;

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
    /// 프롬프트가 보이지 않으면(명령 실행 중 등) 마지막 판단을 그대로 둔다 — 그 서버에서 나왔을 수 있으면 MaybeBack
    /// </summary>
    private bool CheckOtherHost(string screen)
    {
        if (!TerminalCwd.CursorLineHasText(screen) || TerminalCwd.PromptHost(screen) == null)
        {
            if (_otherHost != null && SawConnectionClosed(screen)) _closedSeen = true;
            return _otherHost != null;
        }
        _userSwitch.AtKnownPrompt();
        _closedSeen = false;
        LearnLoginHostFromPrompt(screen);
        var other = TerminalCwd.OtherHost(screen, _loginHost, _userSwitch.MayHaveLeft);
        var entered = other != null && (_otherHost == null || _enteredByLine);
        _enteredByLine = false;
        _otherHost = other;
        if (other == null) return false;
        _lastCwd = null;   // 다른 서버가 알린 폴더일 수 있다. 돌아오면 이 서버의 셸이 다시 알려 주거나 프롬프트로 읽는다
        if (entered && SettingsStore.Current.SftpFollowTerminal && _sftp is { IsVisible: true }) ShowOtherHostNotice(other);
        return true;
    }

    /// <summary>ssh 가 끝나거나(exit) 끊기며(오래 두어 Broken pipe · Timeout) 남기는 문구</summary>
    private const string ClosedText =
        @"(?:(?:Shared connection|Connection) to \S+ closed(?: by remote host)?\.?" +
        @"|(?:client_loop|(?:ssh_)?packet_write_(?:wait|poll)|Read from remote host \S+): \S.*|Write failed: Broken pipe" +
        @"|Timeout, server \S+ not responding\.?|Connection (?:reset|closed) by (?:user \S+ )?\S+ port \d+)$";
    /// <summary>끊긴 문구가 줄 맨 앞이나, 두 줄 프롬프트의 커서 줄("└─$ ") · 호스트 없는 프롬프트("$ ") 바로 뒤에 있다</summary>
    private static readonly Regex ConnectionClosed =
        new(@"^(?:(?:[└╰][─\-╼>]*\s*)?[$#%❯➜λ»]\s+)?" + ClosedText, RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>끊긴 문구가 커서가 기다리던 프롬프트에 이어서 나왔다 ("u@db:~$ client_loop: send disconnect: Broken pipe")</summary>
    private static readonly Regex ClosedAtPrompt = new(@"[$#%>❯➜λ»]\s*" + ClosedText, RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>ssh 가 끝나며 남긴 "Connection to db closed." 나 끊긴 문구가 보이고, 그 아래에 호스트가 보이는 프롬프트가 없는가</summary>
    internal static bool SawConnectionClosed(string screen)
    {
        foreach (var raw in screen.Replace("\r", "").Split('\n').Reverse())
        {
            var line = raw.TrimEnd();
            if (TerminalCwd.LeadingPrompt(line) != null) return ClosedAtPrompt.IsMatch(line);
            if (ConnectionClosed.IsMatch(line)) return true;
        }
        return false;
    }

    /// <summary>터미널이 이 서버로 돌아왔는지 모름을 알린다 (사용자가 경로를 눌러 이 서버에서 열 때)</summary>
    private void ShowMaybeBackNotice() =>
        Toast.Show(L.F("터미널이 이 서버로 돌아왔는지 알 수 없습니다(프롬프트에 호스트 이름이 없음). 패널의 파일은 {0} 의 것입니다.", _host.DisplayName),
            ToastKind.Warning, 6000);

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
