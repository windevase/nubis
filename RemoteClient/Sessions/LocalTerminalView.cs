using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Nubis;

/// <summary>로컬 프로세스 터미널 (PowerShell 탭, Claude Code 패널)</summary>
public sealed class LocalTerminalView : UserControl, ISessionView
{
    private readonly XtermView _term = new();
    private readonly Func<string> _commandLine;
    private readonly string _workingDir;
    private readonly string _exitHint;
    private readonly bool _killTreeOnClose;
    private readonly IReadOnlyDictionary<string, string>? _extraEnv;
    private readonly Action? _onClosed;
    private readonly string? _description;
    private PseudoConsoleProcess? _pty;
    private bool _closed;
    private SessionStatus _status = SessionStatus.Connecting;

    public event Action<SessionStatus>? StatusChanged;
    public XtermView Terminal => _term;
    public SessionStatus Status => _status;

    /// <param name="commandLine">실행할 명령줄 (재시작할 때마다 다시 계산)</param>
    /// <param name="killTreeOnClose">닫을 때 하위 프로세스 트리까지 끝낸다 (Claude 패널·쿠버네티스 파드 탭 — PowerShell 탭에서 띄운 GUI 앱은 남긴다)</param>
    /// <param name="extraEnv">자식 프로세스에 더할 환경변수 (쿠버네티스 탭의 KUBECONFIG)</param>
    /// <param name="onClosed">탭을 닫은 뒤 한 번 (임시 kubeconfig 지우기 등)</param>
    /// <param name="description">PowerShell 이 아닌 세션(파드 셸·로그 등)의 설명 (null 이면 로컬 PowerShell)</param>
    public LocalTerminalView(Func<string> commandLine, string workingDir, string? exitHint = null, bool killTreeOnClose = false,
        IReadOnlyDictionary<string, string>? extraEnv = null, Action? onClosed = null, string? description = null)
    {
        _killTreeOnClose = killTreeOnClose;
        _extraEnv = extraEnv;
        _onClosed = onClosed;
        _description = description;
        _commandLine = commandLine;
        _workingDir = workingDir;
        _exitHint = exitHint ?? L.T("프로세스가 종료되었습니다.");
        Content = _term;
        _term.Ready += Start;
        _term.Resized += (c, r) => _pty?.Resize((short)c, (short)r);
        _term.Input += d =>
        {
            if (_status == SessionStatus.Connected) _pty?.Write(d);
            else if (_status == SessionStatus.Disconnected && d.Contains('\r')) Start();
        };
        // 끝나면 터미널 아래쪽 "다시 시작" 버튼으로도 다시 띄울 수 있게
        _term.ReconnectRequested += () => { if (_status == SessionStatus.Disconnected) Start(); };
    }

    private void Start()
    {
        if (_closed) return;
        SessionGeneration++;
        _pty?.Dispose();
        _term.ResetModes();   // 끊긴 뒤 늦게 온 출력이 모드를 다시 켰을 수 있다
        // 화면이 못 따라갈 만큼 출력이 쏟아지면 읽기를 잠시 멈춘다 (XtermView 흐름 제어)
        var pty = new PseudoConsoleProcess { KillTreeOnClose = _killTreeOnClose, OutputGate = _term.WaitForRoom, ExtraEnvironment = _extraEnv };
        pty.Output += _term.Write;
        pty.Exited += code => Dispatcher.BeginInvoke(() =>
        {
            if (_closed || _pty != pty) return;
            SetStatus(SessionStatus.Disconnected);
            _term.ResetModes();   // 비정상 종료한 프로그램이 켜 둔 대체 화면·마우스 추적 등이 다음 셸에 남지 않게
            _term.Write("\r\n");
            _term.Info(L.F("{0} (종료 코드 {1})  Enter 키를 누르면 다시 시작합니다.", _exitHint, code), "33");
        });
        try
        {
            pty.Start(_commandLine(), _workingDir, (short)_term.Cols, (short)_term.Rows);
            _pty = pty;
            SetStatus(SessionStatus.Connected);
            _term.FocusTerminal();
        }
        catch (Exception ex)
        {
            pty.Dispose();
            _term.Info(L.F("실행 실패: {0}", ex.Message), "31");
            SetStatus(SessionStatus.Disconnected);
        }
    }

    private void SetStatus(SessionStatus s)
    {
        _status = s;
        if (s == SessionStatus.Disconnected) _term.ShowReconnect(L.T("다시 시작"));
        else _term.HideReconnect();
        StatusChanged?.Invoke(s);
    }

    public void FocusSession() => _term.FocusTerminal();
    public void Reconnect() { if (_status == SessionStatus.Disconnected) Start(); }
    public async Task<string?> ReadTerminalAsync(int lines) => await _term.ReadBufferAsync(lines);
    public async Task<string?> GetSelectionAsync() => await _term.GetSelectionAsync();

    /// <summary>Claude 의 get_terminal_info: PowerShell 프롬프트("PS C:\path>")에서 현재 폴더를 읽는다 (명령을 보내지 않음)</summary>
    public async Task<string?> GetTerminalInfoAsync()
    {
        if (_description != null)
            return $"{_description} · 연결: {MainWindow.StatusText(_status)}";
        if (_status != SessionStatus.Connected) return $"로컬 PowerShell · 연결: {MainWindow.StatusText(_status)}";
        return PromptInfo(await _term.ReadPromptScreenAsync(4));
    }

    /// <summary>
    /// 화면에서 읽은 폴더와 상태. 상태는 IsAtPromptAsync 와 같은 끝남 판정이다 — HKLM:\ 처럼 폴더가 아닌 위치에서도
    /// wait_for_output 은 끝났다고 하는데 여기서 실행 중이라고 답하지 않게
    /// </summary>
    internal static string PromptInfo(string screen) =>
        "로컬 PowerShell (이 PC)\n" +
        (TerminalCwd.PowerShellCwdAtCursor(screen) is { } cwd ? $"현재 폴더: {cwd} (프롬프트에서 읽은 값)\n" : "현재 폴더: 알 수 없음\n") +
        (TerminalCwd.IsPowerShellPromptLine(screen) ? "상태: 셸 프롬프트 (명령 입력 대기)" : "상태: 프롬프트가 보이지 않음 — 명령 실행 중일 수 있음");

    /// <summary>화면에 PowerShell 프롬프트가 보이는가 (명령이 끝났는지 — HKLM:\ 같은 위치도 포함)</summary>
    public async Task<bool> IsAtPromptAsync() =>
        _description == null && _status == SessionStatus.Connected && TerminalCwd.IsPowerShellPromptLine(await _term.ReadPromptScreenAsync(4));

    /// <summary>send_to_terminal 의 자동 승인 조건에 넘기는 값 — 끝남 판정을 넓혀도 이것은 넓히지 않는다 (로컬 탭은 어차피 늘 승인 창)</summary>
    public async Task<bool> IsAtIdentifiedPromptAsync() =>
        _description == null && _status == SessionStatus.Connected && TerminalCwd.PowerShellCwdAtCursor(await _term.ReadPromptScreenAsync(4)) != null;

    public bool SendText(string text)
    {
        if (_pty == null || _status != SessionStatus.Connected) return false;
        _pty.Write(McpHelpers.ToTerminalNewlines(text));
        return true;
    }

    public int SessionGeneration { get; private set; }

    public async Task<bool> IsAtSecretPromptAsync() =>
        _status == SessionStatus.Connected && McpHelpers.IsSecretPromptLine(await _term.ReadPromptScreenAsync(4));

    public void CloseSession()
    {
        if (_closed) return;
        _closed = true;
        // _term.Close() 를 먼저 호출해 출력 흐름 제어 게이트(_room)를 깨운 뒤 _pty.Dispose() 를 실행한다 (ClosePseudoConsole 교착 방지)
        try { _term.Close(); }
        catch { }
        finally
        {
            try { _pty?.Dispose(); }
            catch { }
            finally { try { _onClosed?.Invoke(); } catch { } }
        }
    }
}
