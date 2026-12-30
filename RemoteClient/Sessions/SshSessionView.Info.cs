using System.Collections.Generic;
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
        if (_status != SessionStatus.Connected) return string.Join("\n", lines);

        _term.FlushIfUnthrottled();
        var termReady = _term.IsReady && !_term.HasUnrenderedOutput;
        var screen = termReady ? await _term.ReadPromptScreenAsync(8) : "";
        if (_status != SessionStatus.Connected) return string.Join("\n", lines);
        termReady = termReady && _term.IsReady && !_term.HasUnrenderedOutput;
        if (!termReady) screen = "";
        if (termReady && _loginPromptCaptureOpen && _loginPromptHost == null && MatchingLoginPromptHost(screen, _authUser) is { } matched)
        {
            _loginPromptHost = matched;
            RevalidateOsc7AgainstLoginPrompt();
        }
        var onCursor = TerminalCwd.CursorLineHasText(screen);
        var promptUser = onCursor && !_osc7ForeignHost ? TerminalCwd.PromptUser(screen) : null;
        var promptHost = onCursor && !_osc7ForeignHost ? TerminalCwd.PromptHost(screen) : null;
        var promptHostMatches = !string.IsNullOrEmpty(_loginPromptHost)
            && promptHost != null
            && string.Equals(promptHost, _loginPromptHost, System.StringComparison.OrdinalIgnoreCase);
        var foreignPrompt = _osc7ForeignHost || (onCursor && promptHost != null && !promptHostMatches);
        if (foreignPrompt) promptUser = null;
        lines.Add($"로그인 계정: {_authUser ?? _host.Username}");
        if (promptUser != null && promptUser != _authUser) lines.Add($"현재 셸 사용자: {promptUser} (sudo su - 등으로 전환됨)");

        // 현재 폴더: 셸이 알려준 값(OSC 7) → 프롬프트에서 읽은 값. 홈 폴더를 모르면 ~ 그대로
        var home = _sftp is { IsOpen: true } ? _sftp.Home : null;
        string? cwd;
        string how;
        if (!foreignPrompt && _lastCwd != null) { cwd = _lastCwd; how = "셸이 알려준 값 (OSC 7)"; }
        else if (foreignPrompt) { cwd = null; how = ""; }
        else
        {
            cwd = (onCursor && promptHostMatches ? TerminalCwd.Resolve(screen, home ?? "~", _promptCwd ?? home) : null) ?? _promptCwd;
            how = cwd == null ? "" : "프롬프트에서 읽은 값";
        }
        lines.Add(cwd != null ? $"현재 폴더: {cwd} ({how})" : "현재 폴더: 알 수 없음 (프롬프트에 경로가 없고 셸이 알려주지 않음 — read_terminal 로 화면을 보거나 사용자 승인 후 pwd)");

        var atPrompt = onCursor && (promptUser != null || TerminalCwd.PowerShellCwd(screen) != null);
        lines.Add(atPrompt ? "상태: 셸 프롬프트 (명령 입력 대기)" : "상태: 프롬프트가 보이지 않음 — 명령 실행 중이거나 프로그램(vim·mysql 등)·질문(비밀번호 등) 화면일 수 있음");
        if (_sftp is { IsOpen: true } panel)
            lines.Add($"SFTP 패널: {(panel.RunAs != null ? $"{panel.RunAs} 권한 (sudo)" : "로그인 계정")} · 홈 {panel.Home}");
        return string.Join("\n", lines);
    }

    /// <summary>화면에 셸 프롬프트가 보이는가 (send_to_terminal 의 읽기 전용 자동 승인 조건)</summary>
    public async Task<bool> IsAtPromptAsync()
    {
        if (_status != SessionStatus.Connected) return false;
        _term.FlushIfUnthrottled();
        if (!_term.IsReady || _term.HasUnrenderedOutput) return false;
        var screen = await _term.ReadPromptScreenAsync(4);
        if (_status != SessionStatus.Connected || !_term.IsReady || _term.HasUnrenderedOutput) return false;
        return TerminalCwd.IsRemoteShellPrompt(screen);
    }

    private static bool IsDevPath(string? p)
    {
        if (p == null) return false;
        var norm = p.StartsWith('/') ? TerminalCwd.Combine("/", p, "~") ?? p : p;
        return norm == "/dev" || norm.StartsWith("/dev/", System.StringComparison.Ordinal);
    }

    /// <summary>읽기 전용 명령 자동 승인용 프롬프트 검사 (로그인 호스트 일치 · sudo 전환 없음 · 외부 OSC 7 없음 · /dev 제외)</summary>
    internal static bool CanAutoApprovePromptScreen(string screen, string? authUser, string? loginPromptHost,
        string? sftpRunAs, bool osc7ForeignHost, string? knownCwd)
    {
        if (string.IsNullOrEmpty(authUser) || sftpRunAs != null || osc7ForeignHost) return false;
        var resolvedCwd = TerminalCwd.CursorLineHasText(screen) ? TerminalCwd.Resolve(screen, "~", knownCwd ?? "~") : null;
        if (IsDevPath(knownCwd) || resolvedCwd == null || IsDevPath(resolvedCwd)) return false;
        if (MatchingLoginPromptHost(screen, authUser) is not { } promptHost) return false;
        return loginPromptHost != null && string.Equals(loginPromptHost, promptHost, System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>send_to_terminal 의 읽기 전용 자동 승인 조건 (IsAtPromptAsync 보다 엄격)</summary>
    public async Task<bool> CanAutoApproveAtPromptAsync()
    {
        if (_status != SessionStatus.Connected) return false;
        _term.FlushIfUnthrottled();
        if (!_term.IsReady || _term.HasUnrenderedOutput) return false;
        var screen = await _term.ReadPromptScreenAsync(4);
        if (_status != SessionStatus.Connected || !_term.IsReady || _term.HasUnrenderedOutput) return false;
        if (_loginPromptCaptureOpen && _loginPromptHost == null && MatchingLoginPromptHost(screen, _authUser) is { } matched)
        {
            _loginPromptHost = matched;
            RevalidateOsc7AgainstLoginPrompt();
            if (_osc7ForeignHost) return false;
        }
        return CanAutoApprovePromptScreen(screen, _authUser, _loginPromptHost, _sftp?.RunAs, _osc7ForeignHost, _lastCwd);
    }
}
