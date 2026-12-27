using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Renci.SshNet;

namespace Nubis;

/// <summary>
/// SSH 탭: 실시간 서버 모니터 (CPU · 메모리 · 네트워크). 도구 막대 버튼으로 탭마다 켜고 끈다 (기본 꺼짐, 저장하지 않음).
/// 탭의 SSH 연결 위에 exec 채널로 고정된 읽기 전용 명령(<see cref="ServerStats.LinuxCommand"/>)을 2초마다 실행한다 — 다시 인증하지 않는다 (OTP 서버도).
/// 탭이 보일 때만(고른 탭 · 나란히 보기의 다른 쪽) 읽고, 숨겨지거나 끊기면 멈추고 다시 보이거나 다시 연결되면 이어 간다.
/// 값은 화면에 보일 마지막 값과 스파크라인용 최근 몇 개만 메모리에 둔다 — 기록·저장하지 않는다.
/// 읽기 · 계산은 백그라운드, 화면 갱신은 UI 스레드 (루프 자체가 UI 스레드에서 돌고 명령 실행만 <see cref="ProbeServerAsync"/> 가 백그라운드로 넘긴다)
/// </summary>
public sealed partial class SshSessionView
{
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(2);
    /// <summary>읽기에 실패하면 (제한 셸 · /proc 없음 · 채널 수 제한) 이 간격으로 천천히 다시 시도 — 연속 <see cref="ServerStats.MaxConsecutiveFailures"/> 번이면 멈춘다</summary>
    private static readonly TimeSpan MonitorRetryInterval = TimeSpan.FromSeconds(10);

    private Button? _monButton;
    private ServerMonitorBar? _monBar;
    private bool _monOn;
    /// <summary>루프 세대 — 멈추면 올려 진행 중이던 루프가 결과를 버리고 끝나게 한다</summary>
    private int _monRun;
    private bool _monLoopActive;
    private CancellationTokenSource? _monCts;
    /// <summary>앞 샘플과 그것을 읽은 연결 (다시 연결되면 새 연결이라 차이를 계산하지 않는다)</summary>
    private ServerSample? _monPrev;
    private long _monPrevAt;
    private SshClient? _monClient;
    private ServerStats? _monLast;
    private DateTime _monLastAt;
    private string? _monError;
    /// <summary>연속으로 읽지 못한 횟수 (성공 · 새 연결 · 다시 시도에서 0)</summary>
    private int _monFailures;
    /// <summary>
    /// 연속 실패 · 지원하지 않는 서버라 읽기를 멈춘 상태 — 탭을 숨겼다 보이는 것만으로는 다시 시작하지 않는다.
    /// 띠의 "다시 시도" · 모니터 껐다 켜기 · 연결이 끊겼다 다시 연결됨에서 풀린다
    /// </summary>
    private bool _monGaveUp;
    /// <summary>멈춘 이유가 일시적인 읽기 실패라 "다시 시도" 를 보일 수 있다 (지원하지 않는 서버는 아님)</summary>
    private bool _monRetryable;
    /// <summary>
    /// 실행 중인 상태 명령 (없으면 null) — 탭을 빠르게 숨겼다 보이거나(탭 전환 · capture_screen · 나란히 보기) 껐다 켜도
    /// 느린 서버에 exec 채널이 겹겹이 쌓이지 않게 한 번에 하나만 (sshd MaxSessions 를 다 써 SFTP·run_command·포워딩 채널이 막히지 않게)
    /// </summary>
    private Task? _monProbe;
    /// <summary>마지막 상태 명령을 시작한 시각 (Stopwatch) — 다시 시작해도 MonitorInterval 보다 자주 읽지 않게</summary>
    private long _monProbeAt;
    /// <summary>모니터가 이미 기다려 준 SFTP 패널 여는 작업 (같은 작업을 거듭 기다리지 않게)</summary>
    private Task? _monWaitedOpening;

    /// <summary>모니터 켜짐 (도구 막대 버튼 · 띠의 닫기)</summary>
    public bool MonitorOn => _monOn;

    private FrameworkElement BuildMonitorButton()
    {
        _monButton = new Button
        {
            Style = (Style)Application.Current.Resources["IconButton"],
            Content = "",
            FontSize = 15,
            Width = 30,
            Height = 30,
            Margin = new Thickness(0, 4, 0, 0),
            ToolTip = L.T("서버 모니터 (CPU · 메모리 · 네트워크)"),
        };
        _monButton.Click += (_, _) => ToggleMonitor();
        return _monButton;
    }

    /// <summary>터미널 열: [모니터 띠(접힘)] 위 [터미널]</summary>
    private FrameworkElement BuildTerminalArea()
    {
        var area = new Grid();
        area.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        area.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_term, 1);
        area.Children.Add(_term);
        IsVisibleChanged += (_, _) => UpdateMonitorRunning();
        StatusChanged += _ => UpdateMonitorRunning();
        return area;
    }

    public void ToggleMonitor(bool? on = null)
    {
        var want = on ?? !_monOn;
        if (want == _monOn) return;
        _monOn = want;
        if (want)
        {
            if (_monBar == null)
            {
                _monBar = new ServerMonitorBar();
                _monBar.CloseRequested += () => ToggleMonitor(false);
                _monBar.RetryRequested += RetryMonitor;
                Grid.SetRow(_monBar, 0);
                ((Grid)_term.Parent).Children.Add(_monBar);
            }
            _monGaveUp = false;
            _monFailures = 0;
            _monBar.Reset();
            _monBar.ShowStatus(L.T("읽는 중…"));   // 껐다 켤 때 앞의 오류·상태 글이 남지 않게
            _monBar.Visibility = Visibility.Visible;
            _monButton!.Foreground = (Brush)Application.Current.Resources["AccentText"];
            _monButton.ToolTip = L.T("서버 모니터 끄기");
        }
        else
        {
            if (_monBar != null) _monBar.Visibility = Visibility.Collapsed;
            _monButton!.ClearValue(ForegroundProperty);
            _monButton.ToolTip = L.T("서버 모니터 (CPU · 메모리 · 네트워크)");
            _monPrev = null;
            _monLast = null;
            _monError = null;
            _monGaveUp = false;
            _monFailures = 0;
        }
        UpdateMonitorRunning();
    }

    /// <summary>띠의 "다시 시도" — 연속 실패로 멈춘 읽기를 처음부터 다시 시작 (UI 스레드)</summary>
    private void RetryMonitor()
    {
        if (!_monOn || !_monGaveUp || !_monRetryable) return;
        _monGaveUp = false;
        _monFailures = 0;
        _monError = null;
        _monBar?.ShowStatus(L.T("읽는 중…"));
        UpdateMonitorRunning();
    }

    /// <summary>켜져 있고 · 탭이 보이고 · 연결됨이면 읽기 루프를 돌리고, 아니면 멈춘다 (UI 스레드)</summary>
    private void UpdateMonitorRunning()
    {
        var active = _monOn && !_closed && IsVisible && _status == SessionStatus.Connected;
        // 연결이 끊기면 멈춘 상태를 푼다 — 다시 연결되면 새 서버·새 연결이라 처음부터 읽어 본다
        if (_status != SessionStatus.Connected) _monGaveUp = false;
        var want = active && !_monGaveUp;
        if (active && _monGaveUp && !_monLoopActive && _monError != null && _monBar != null)
            _monBar.ShowStatus(_monError, error: true, retry: _monRetryable);   // 숨겼다 다시 보임 — 멈춘 이유를 다시 보인다
        else if (want && !_monLoopActive)
        {
            _monLoopActive = true;
            // 다시 시작(다시 보임 · 다시 연결): 오류가 아니면 "일시 정지 · 연결되지 않음" 글을 지운다
            if (_monBar != null && _monError == null) _monBar.ShowStatus(_monLast != null ? null : L.T("읽는 중…"));
            var cts = new CancellationTokenSource();
            _monCts = cts;
            _ = MonitorLoopAsync(++_monRun, cts.Token);
        }
        else if (!want && _monLoopActive)
            StopMonitorLoop();
        if (!active && _monOn && _monBar != null && !_closed)
            _monBar.ShowStatus(_status != SessionStatus.Connected ? L.T("연결되지 않음") : L.T("일시 정지 (탭이 보이지 않음)"));
    }

    private void StopMonitorLoop()
    {
        _monRun++;
        _monLoopActive = false;
        // 다시 보일 때 첫 CPU·네트워크 값이 숨어 있던 동안의 평균이 되지 않게 차이 기준을 비운다 (재개 첫 샘플은 메모리만)
        _monPrev = null;
        var cts = _monCts;
        _monCts = null;
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
    }

    private async Task MonitorLoopAsync(int run, CancellationToken ct)
    {
        try
        {
            while (run == _monRun && !ct.IsCancellationRequested)
            {
                var delay = MonitorInterval;
                // 창을 최소화하면 보이지 않지만 IsVisible 은 그대로다 — 읽지 않고 기다린다 (차이 기준도 비운다: 복원 뒤 첫 값이 최소화 동안의 평균이 되지 않게)
                // 연결 직후엔 로그인 계정 대입이 상태 알림보다 조금 늦을 수 있어 SharedConnection 이 잠깐 비어 있다 — 그때는 기다린다
                if (Window.GetWindow(this) is { WindowState: WindowState.Minimized }) _monPrev = null;
                else if (SharedConnection is { } conn)
                {
                    var client = conn.Client;
                    if (!ReferenceEquals(client, _monClient))
                    {
                        _monClient = client;
                        _monPrev = null;
                        _monLast = null;   // 앞 연결의 값을 새 연결의 값처럼 보고하지 않게 (get_server_stats)
                        _monFailures = 0;
                        _monBar?.Reset();
                    }
                    // 배너가 OpenSSH · Dropbear 가 아니면 (Windows · 네트워크 장비 · 기타) 상태 명령을 보내지 않는다 — 두 번째 채널을 견디지 못하는 장비가 있다
                    var support = ServerStats.MonitorSupport(client.ConnectionInfo?.ServerVersion);
                    if (support != ServerStats.MonitorSupportKind.Supported)
                    {
                        // Windows OpenSSH: PowerShell 을 2초마다 띄우면 그 자체가 서버 CPU 를 눈에 띄게 써 값이 왜곡된다 — 이번엔 지원하지 않는다
                        _monError = support == ServerStats.MonitorSupportKind.Windows
                            ? L.T("Windows 서버는 아직 지원하지 않습니다 (Linux 만)")
                            : L.T("지원하지 않는 서버입니다 (OpenSSH · Dropbear 가 아닌 SSH 서버)");
                        _monLast = null;
                        _monGaveUp = true;
                        _monRetryable = false;
                        _monBar?.ShowStatus(_monError, error: true);
                        return;
                    }
                    // SFTP 패널이 채널을 여는 중이면(접속 · 다시 연결 직후, 패널을 막 연 때) 패널이 먼저 열게 기다린다 —
                    // 세션 수 제한(MaxSessions)이 작은 서버에서 이 명령 채널 때문에 패널이 별도 연결(OTP 재입력)로 밀려나지 않게
                    // 같은 여는 작업은 한 번만(최대 ChannelGate.TransientWait) — OTP 창 · 느린 목록이 모니터를 오래 막지 않게
                    // 기다림이 끝난 뒤에만 기록한다 — 숨김으로 취소된 대기는 다시 보일 때 다시 기다린다
                    if (_sftpOpening is { IsCompleted: false } opening && !ReferenceEquals(opening, _monWaitedOpening))
                    {
                        await ChannelGate.WaitPendingAsync([opening], ChannelGate.TransientWait, ct);
                        _monWaitedOpening = opening;
                        continue;
                    }
                    // 앞 루프(멈춘 뒤 결과를 버리는 중)의 명령이 아직 돌고 있으면 끝나길 기다린다 — 한 번에 하나만
                    if (_monProbe is { IsCompleted: false } pending)
                    {
                        try { await pending.WaitAsync(ct); } catch (OperationCanceledException) { return; }
                        continue;
                    }
                    // 다시 시작해도 간격을 지킨다 (빠른 탭 전환마다 바로 읽지 않게)
                    var wait = MonitorInterval - Stopwatch.GetElapsedTime(_monProbeAt);
                    if (_monProbeAt != 0 && wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, ct);
                        continue;
                    }
                    _monProbeAt = Stopwatch.GetTimestamp();
                    var probe = ProbeServerAsync(client, ct);
                    _monProbe = probe;
                    var (sample, error) = await probe;
                    if (run != _monRun || ct.IsCancellationRequested || !ReferenceEquals(client, _monClient)) return;
                    // 명령 중에 연결이 끊겼거나 다시 연결 중이면(상태는 바뀌었지만 알림이 아직) 성공·실패 모두 버린다 —
                    // 앞 연결의 값을 지금 값처럼 보이지도, 오류로 보이지도 않고 상태 알림(연결되지 않음)에 맡긴다
                    if (!ReferenceEquals(SharedConnection?.Client, client)) continue;
                    var now = Stopwatch.GetTimestamp();
                    if (sample != null)
                    {
                        var stats = ServerStats.Compute(_monPrev, sample, Stopwatch.GetElapsedTime(_monPrevAt, now).TotalSeconds);
                        _monPrev = sample;
                        _monPrevAt = now;
                        _monLast = stats;
                        _monLastAt = DateTime.Now;
                        _monError = null;
                        _monFailures = 0;
                        _monBar?.Show(stats);
                        _monBar?.ShowStatus(null);
                    }
                    else
                    {
                        _monPrev = null;
                        _monLast = null;
                        _monError = error;
                        _monBar?.Reset();
                        delay = MonitorRetryInterval;
                        // 연속 실패가 한도에 닿으면 멈추고 "다시 시도" 를 보인다 (제한 셸 · /proc 없음 · 채널 수 제한에서 10초마다 계속 두드리지 않게)
                        if (++_monFailures >= ServerStats.MaxConsecutiveFailures)
                        {
                            _monGaveUp = true;
                            _monRetryable = true;
                            _monBar?.ShowStatus(error, error: true, retry: true);
                            return;
                        }
                        _monBar?.ShowStatus(error, error: true);
                    }
                }
                await Task.Delay(delay, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Debug.WriteLine("서버 모니터: " + ex); }
        finally
        {
            // 이 루프가 아직 현재 세대면(스스로 끝남: 끊김 · Windows) 다음 UpdateMonitorRunning 이 새로 시작할 수 있게
            if (run == _monRun) { _monLoopActive = false; _monCts?.Dispose(); _monCts = null; }
        }
    }

    /// <summary>
    /// 상태 명령을 백그라운드에서 한 번 실행한다 — 부른 스레드(UI)를 막지 않는다. SSH.NET 의 ExecuteAsync 는 채널 열기 · 실행 요청의 서버 응답을
    /// 동기로 기다린 뒤에야 Task 를 돌려주므로(응답 없는 서버면 ConnectionInfo.Timeout 15초까지) 바로 부르면 앱 창 전체가 멈춘다
    /// </summary>
    private static Task<(ServerSample? Sample, string? Error)> ProbeServerAsync(SshClient client, CancellationToken ct) =>
        Task.Run(() => ProbeCoreAsync(client, ct), CancellationToken.None);

    /// <summary>
    /// 탭의 SSH 연결에서 상태 명령을 한 번 실행 (백그라운드). 실패는 화면에 보일 짧은 사유로 돌려준다.
    /// 출력은 흘려 읽으며 합계가 <see cref="ServerStats.MaxOutputChars"/> 를 넘으면 명령을 바로 취소한다 (다 받은 뒤 검사하면 메모리가 이미 찼다)
    /// </summary>
    private static async Task<(ServerSample? Sample, string? Error)> ProbeCoreAsync(SshClient client, CancellationToken ct)
    {
        try
        {
            // 백그라운드로 넘어오는 사이 탭이 닫히거나 숨겨지거나 끊겼으면 보내지 않는다 (취소된 결과는 루프가 버린다)
            if (ct.IsCancellationRequested) return (null, null);
            if (!client.IsConnected) return (null, L.T("연결되지 않음"));
            using var cmd = client.CreateCommand(ServerStats.LinuxCommand);
            cmd.CommandTimeout = TimeSpan.FromSeconds(10);
            var cap = new CappedProbeOutput(ServerStats.MaxOutputChars);
            void Cancel() { try { cmd.CancelAsync(); } catch { } }
            var exec = StartCommand(cmd);
            var outTask = Task.Run(() => cap.Drain(cmd.OutputStream, ServerStats.MaxOutputChars, Cancel));
            var errTask = Task.Run(() => cap.Drain(cmd.ExtendedOutputStream, 4096, Cancel));
            try
            {
                await exec.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cap.Exceeded) { }
            finally
            {
                // 명령이 끝나면(어떤 경로든) SSH.NET 이 출력 스트림을 닫아 읽기가 끝난다. 혹시 닫히지 않은 경로가 있어도 읽기 작업이 남지 않게 여기서도 닫는다
                try { cmd.OutputStream.Dispose(); cmd.ExtendedOutputStream.Dispose(); } catch { }
                try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            }
            if (cap.Exceeded) return (null, L.T("서버 응답이 너무 커서 무시했습니다"));
            var output = Encoding.UTF8.GetString(outTask.IsCompletedSuccessfully ? await outTask.ConfigureAwait(false) : []);
            if (ServerStats.Parse(output) is { } sample) return (sample, null);
            var err = FirstLine(Encoding.UTF8.GetString(errTask.IsCompletedSuccessfully ? await errTask.ConfigureAwait(false) : []));
            return (null, err != null ? L.F("서버 상태를 읽지 못했습니다: {0}", err) : L.T("이 서버에서 /proc 을 읽지 못했습니다 (Linux 서버만 지원)"));
        }
        catch (Exception ex)
        {
            return (null, L.F("서버 상태를 읽지 못했습니다: {0}", FirstLine(ex.Message) ?? ex.GetType().Name));
        }
    }

    /// <summary>SshCommand 가 안에 들고 있는 작업 (SSH.NET 내부 필드 — 이름이 바뀌면 null 이고 로그만 한 줄 남는다)</summary>
    private static readonly System.Reflection.FieldInfo? CommandTaskField =
        typeof(SshCommand).GetField("_tcs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    /// <summary>
    /// ExecuteAsync 를 부른다. 채널을 여는 중 탭이 닫히거나 응답이 없으면 Task 를 돌려주지 못하고 던지는데, 안에 만들어 둔 작업은 남아 cmd 를 해제할 때
    /// ObjectDisposedException 으로 끝난다 — 아무도 보지 않아 오류 로그에 "버려진 작업의 예외" 로 남으므로 여기서 본 것으로 한다 (예외는 그대로 던진다)
    /// </summary>
    internal static Task StartCommand(SshCommand cmd)
    {
        try { return cmd.ExecuteAsync(); }
        catch
        {
            if (CommandTaskField?.GetValue(cmd) is TaskCompletionSource<object> abandoned)
                _ = abandoned.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }

    private static string? FirstLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var line = s.Trim().Split('\n')[0].Trim();
        return line.Length > 120 ? line[..120] + "…" : line;
    }

    /// <summary>탭 닫기: 루프를 멈춘다 (실행 중이던 명령은 시간 제한 안에 끝나고 결과는 버려진다)</summary>
    private void CloseMonitor()
    {
        _monOn = false;
        StopMonitorLoop();
        _monPrev = null;
        _monClient = null;
    }

    /// <summary>Claude get_server_stats — 모니터가 이미 읽어 둔 값만 돌려준다 (이 도구 때문에 서버에 명령을 보내지 않는다)</summary>
    public string GetServerStatsText()
    {
        var head = $"서버: {_host.DisplayName} ({_host.Address}:{_host.Port}) · 연결: {MainWindow.StatusText(_status)}";
        if (!_monOn)
            return head + "\n서버 모니터가 꺼져 있어 값이 없습니다. 사용자가 SSH 탭 왼쪽 도구 막대의 '서버 모니터' 버튼을 켜면 2초마다 읽습니다 " +
                   "(이 도구는 서버에 명령을 보내지 않음 — 켜 달라고 안내하거나, 사용자 승인을 받아 run_command 로 확인).";
        if (_monError != null) return head + "\n서버 모니터 오류: " + _monError;
        if (_monLast == null) return head + "\n서버 모니터가 켜져 있지만 아직 값이 없습니다 (2초 뒤 다시 확인).";
        var age = (DateTime.Now - _monLastAt).TotalSeconds;
        var paused = !_monLoopActive || Window.GetWindow(this) is { WindowState: WindowState.Minimized }
            ? " — 모니터 일시 정지 중(탭이 보이지 않음 · 창 최소화 · 연결 끊김)이라 최신 값이 아님" : "";
        return head + $"\n{_monLast.Describe()}\n측정: {age:0}초 전{paused}. CPU · 네트워크는 2초 간격 두 샘플의 차이, 메모리는 캐시·버퍼를 뺀 사용량.";
    }
}
