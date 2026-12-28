using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Nubis;

/// <summary>
/// Claude 의 get_terminal_info: 앱이 이미 알고 있는 터미널 상태(현재 폴더·사용자)를 명령 없이 알려준다.
/// 예전에는 "지금 폴더가 어디야" 에 pwd 를 보내고(승인 창) 출력을 기다렸다(몇 초~수십 초).
/// </summary>
public sealed partial class SshSessionView
{
    public async Task<string?> GetTerminalInfoAsync()
    {
        var lines = new List<string>
        {
            $"서버: {_host.DisplayName} ({_host.Address}:{_host.Port})" + (_host.Jump is { } j ? $" · 점프 서버 {j.DisplayName}" : ""),
            $"연결: {MainWindow.StatusText(_status)}",
        };
        if (_status != SessionStatus.Connected) return Finish();

        var screen = await _term.ReadPromptScreenAsync(8);
        var onCursor = TerminalCwd.CursorLineHasText(screen);
        var promptUser = onCursor ? TerminalCwd.PromptUser(screen) : null;
        var (atPrompt, state) = PromptState(screen);
        lines.Add($"로그인 계정: {_authUser ?? _host.Username}");
        // 터미널에서 ssh 로 다른 서버에(docker exec 로 컨테이너에) 들어간 상태 — 보이는 폴더·사용자는 이 탭의 서버 것이 아니다
        if (CheckOtherHost(screen))
        {
            var where = McpHelpers.VisibleControlChars(_otherHost ?? "");
            var seen = MaybeBack
                ? "터미널이 다른 서버·컨테이너에 들어갔다가 나온 것으로 보이지만, 프롬프트에 호스트 이름이 없어 이 탭의 서버인지 확인되지 않음"
                : _loginHost == null
                ? $"터미널이 이 탭의 서버에 있는지 알 수 없음 (프롬프트의 호스트: {where}, 다른 서버·컨테이너일 수 있음)"
                : $"터미널이 이 탭의 서버가 아닌 다른 서버·컨테이너에 있는 것으로 보임 (프롬프트의 호스트: {where}, 로그인 때는 {McpHelpers.VisibleControlChars(_loginHost)})";
            lines.Add($"주의: {seen} — send_to_terminal 은 터미널이 지금 있는 곳에서 실행되고, SFTP 패널·run_command·sftp_* 는 이 탭의 서버를 씀");
            var there = onCursor ? TerminalCwd.Resolve(screen, "~", null) : null;
            lines.Add(there != null ? $"현재 폴더: {there} ({where} 의 폴더, 프롬프트에서 읽은 값)" : MaybeBack ? "현재 폴더: 알 수 없음" : "현재 폴더: 알 수 없음 (다른 서버·컨테이너)");
            if (promptUser != null) lines.Add($"현재 셸 사용자: {promptUser}");
            lines.Add(state);
            return Finish();
        }
        var otherUser = OtherShellUser(screen);   // 셸의 사용자가 SFTP 패널의 사용자와 다름 (SshSessionView.User.cs)
        if (promptUser != null && !TerminalCwd.SamePanelUser(promptUser, null, _authUser ?? "", _loginUser)) lines.Add($"현재 셸 사용자: {promptUser} (sudo su - 등으로 전환됨)");

        // 현재 폴더: 셸이 알려준 값(OSC 7) → 프롬프트에서 읽은 값. 홈 폴더를 모르면 ~ 그대로
        var openPanel = _sftp is { IsOpen: true } ? _sftp : null;
        var home = openPanel?.Home;
        string? cwd;
        string how;
        if (_lastCwd != null && (otherUser == null || _cwdSinceEnter)) { cwd = _lastCwd; how = "셸이 알려준 값 (OSC 7)"; }
        else if (otherUser != null)
        {
            // 패널의 홈·전에 알던 폴더는 이 사용자의 것이 아니다 — ~ 는 풀지 않고 그대로
            cwd = TerminalCwd.Resolve(screen, "~", null);
            how = cwd?.StartsWith('~') == true ? $"프롬프트에서 읽은 값, ~ 는 {otherUser} 의 홈" : "프롬프트에서 읽은 값";
        }
        else if (onCursor && openPanel != null && await CheckedFolderAsync(screen, openPanel) is { } checkedFolder)
        {
            cwd = checkedFolder.Folder;
            how = "프롬프트에서 읽고 서버에서 확인한 값";
        }
        else
        {
            cwd = onCursor ? CwdFromPrompt(screen, home ?? "~", _promptCwd ?? home, _promptCwd) : _promptCwd;
            how = promptUser != null ? "프롬프트에서 읽은 값"
                : atPrompt ? "마지막으로 읽은 값 — 지금 프롬프트에서는 폴더를 읽지 못해 바뀌었을 수 있음"
                : "마지막으로 본 프롬프트의 값 — 지금은 새 프롬프트가 보이지 않아 바뀌었을 수 있음";
        }
        lines.Add(cwd != null ? $"현재 폴더: {cwd} ({how})" : "현재 폴더: 알 수 없음 (프롬프트에 경로가 없고 셸이 알려주지 않음 — read_terminal 로 화면을 보거나 사용자 승인 후 pwd)");

        lines.Add(state);
        if (_sftp is { IsOpen: true } panel)
            lines.Add($"SFTP 패널: {(panel.RunAs != null ? $"{panel.RunAs} 권한 (sudo)" : "로그인 계정")} · 홈 {panel.Home}");
        return Finish();

        string Finish() => string.Join("\n", lines.Select(McpHelpers.OneLine));   // 폴더·사용자 이름은 서버가 보낸 값 — 다른 줄을 꾸미지 못하게
    }

    /// <summary>상태 줄 — 끝남 판정과 같은 답 (자동 승인 조건 <see cref="IsAtIdentifiedPromptAsync"/> 보다 넓다)</summary>
    internal static (bool AtPrompt, string Line) PromptState(string screen) => TerminalCwd.IsShellWaiting(screen)
        ? (true, "상태: 셸 프롬프트 (명령 입력 대기)")
        : (false, "상태: 프롬프트가 보이지 않음 — 명령 실행 중이거나 프로그램(vim·mysql 등)·질문(비밀번호 등) 화면일 수 있음");

    /// <summary>
    /// 터미널이 지금 다른 서버·컨테이너 안에 있으면 그 이름 (한 줄로 정리, 60자까지), 아니면 null — send_to_terminal 의 승인 창·감사 로그용.
    /// Unsure: 들어갔다가 나온 것 같은데 이 탭의 서버인지 확인할 수 없다 (Host 는 null — 옛 이름을 대상으로 적지 않는다)
    /// </summary>
    internal async Task<(string? Host, bool Unsure)> OtherHostStateAsync()
    {
        if (_status != SessionStatus.Connected || !CheckOtherHost(await _term.ReadPromptScreenAsync(8))) return (null, false);
        if (MaybeBack) return (null, true);
        var name = McpHelpers.OneLine(_otherHost);
        return (name.Length > 60 ? name[..60] + "…" : name, false);
    }

    /// <summary>화면에 셸 프롬프트가 보이는가 (명령이 끝났는지 — 호스트를 읽지 못하는 프롬프트와 PowerShell 프롬프트도 포함)</summary>
    public async Task<bool> IsAtPromptAsync() =>
        _status == SessionStatus.Connected && TerminalCwd.IsCommandDone(await _term.ReadPromptScreenAsync(4));

    /// <summary>어느 서버의 것인지 읽히는 셸 프롬프트가 보이는가 (send_to_terminal 의 읽기 전용 자동 승인 조건)</summary>
    public async Task<bool> IsAtIdentifiedPromptAsync() =>
        _status == SessionStatus.Connected && TerminalCwd.IsRemoteShellPrompt(await _term.ReadPromptScreenAsync(4));

    public async Task<bool> IsAtSecretPromptAsync() =>
        _status == SessionStatus.Connected && McpHelpers.IsSecretPromptLine(await _term.ReadPromptScreenAsync(4));
}
