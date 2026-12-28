using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Nubis;

/// <summary>
/// 클러스터 탭: [도구 막대] [리소스 패널] [분할선] [포트 포워딩 목록 / kubectl 터미널(PowerShell, KUBECONFIG = 이 클러스터)].
/// 복호화한 kubeconfig 는 탭이 열려 있는 동안만 현재 사용자 전용 임시 파일로 두고, 탭을 닫으면 지운다.
/// 포트 포워딩(kubectl port-forward)은 이 탭에 딸리며 탭을 닫으면 모두 멈춘다 (K8sForward — 각자 임시 kubeconfig 를 갖는다)
/// </summary>
public sealed class K8sSessionView : UserControl, ISessionView
{
    private readonly K8sCluster _cluster;
    private readonly SecureTempFile _cfg;
    private readonly LocalTerminalView _term;
    private readonly ColumnDefinition _panelColumn = new() { Width = new GridLength(0) };
    private readonly GridSplitter _splitter;
    private readonly PortForwardList _forwards = new();
    private bool _closed;
    private K8sResourcePanel? _panel;
    private double _panelWidth = 460;

    public Guid ClusterId => _cluster.Id;
    public event Action<SessionStatus>? StatusChanged;
    /// <summary>파드 셸 탭 열기 (클러스터, 파드, 컨테이너)</summary>
    public event Action<K8sCluster, K8sItem, string?>? ShellRequested;
    /// <summary>파드 로그 탭 열기 (클러스터, 파드, 컨테이너, 이전 컨테이너)</summary>
    public event Action<K8sCluster, K8sItem, string?, bool>? LogsRequested;

    public K8sSessionView(K8sCluster cluster)
    {
        _cluster = cluster;
        _cfg = SecureTempFile.Create(SecureTempFile.K8sDir, Kubectl.EffectiveKubeconfig(cluster));
        // 임시 kubeconfig 를 만든 뒤 화면·터미널 만들기가 실패하면 파일이 남지 않게 (탭이 열리지 못해 onClosed 가 불리지 않는다)
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _term = new LocalTerminalView(K8sTerminal.ClusterShellCommand, home, L.T("PowerShell 이 종료되었습니다."),
                extraEnv: K8sTerminal.ClusterEnvironment(cluster, _cfg.Path), onClosed: () =>
                {
                    _closed = true;
                    _panel?.Shutdown();
                    _forwards.StopAll();
                    _cfg.Dispose();
                });
            _term.StatusChanged += s => StatusChanged?.Invoke(s);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(_panelColumn);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var strip = BuildToolStrip();
            Grid.SetColumn(strip, 0);
            _splitter = new GridSplitter
            {
                Width = 4, Background = (System.Windows.Media.Brush)Application.Current.Resources["Line"],
                HorizontalAlignment = HorizontalAlignment.Center, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Visibility = Visibility.Collapsed,
            };
            Grid.SetColumn(_splitter, 2);
            // 오른쪽: 포트 포워딩 목록(있을 때만) 위, 터미널 아래
            var right = new Grid();
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(_term, 1);
            right.Children.Add(_forwards);
            right.Children.Add(_term);
            Grid.SetColumn(right, 3);
            grid.Children.Add(strip);
            grid.Children.Add(_splitter);
            grid.Children.Add(right);
            Content = grid;
            // 나란히 보기 등으로 탭이 좁아지면 리소스 패널이 터미널을 다 가리지 않게 절반까지만 (SshSessionView 와 같음)
            SizeChanged += (_, e) => _panelColumn.MaxWidth = SplitLayout.SidePanelMaxWidth(e.NewSize.Width, 300);
            TogglePanel(true);
        }
        catch
        {
            _closed = true;
            // 이미 만든 터미널(PowerShell 프로세스·WebView2)도 닫는다 — 탭이 열리지 못하면 닫힐 기회가 없다
            try { _term?.CloseSession(); } catch { }
            _panel?.Shutdown();
            _forwards.StopAll();
            _cfg.Dispose();
            throw;
        }
    }

    private FrameworkElement BuildToolStrip()
    {
        var res = Application.Current.Resources;
        var button = new Button
        {
            Style = (Style)res["IconButton"],
            Content = "",
            FontSize = 15,
            Width = 30,
            Height = 30,
            Margin = new Thickness(0, 6, 0, 0),
            ToolTip = L.T("리소스 (파드 · 디플로이먼트 · 서비스 · 노드)"),
        };
        System.Windows.Automation.AutomationProperties.SetName(button, L.T("리소스 (파드 · 디플로이먼트 · 서비스 · 노드)"));
        button.Click += (_, _) => TogglePanel();
        var panel = new StackPanel();
        panel.Children.Add(button);
        return new Border
        {
            Width = 36,
            Background = (System.Windows.Media.Brush)res["SidebarBg"],
            BorderBrush = (System.Windows.Media.Brush)res["Line"],
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = panel,
        };
    }

    public void TogglePanel(bool? open = null)
    {
        var isOpen = _panelColumn.Width.Value > 0;
        var want = open ?? !isOpen;
        if (want == isOpen) return;
        if (want)
        {
            if (_panel == null)
            {
                _panel = new K8sResourcePanel(_cluster, _cfg.Path);
                _panel.CloseRequested += () => TogglePanel(false);
                _panel.ShellRequested += (pod, c) => ShellRequested?.Invoke(_cluster, pod, c);
                _panel.LogsRequested += (pod, c, prev) => LogsRequested?.Invoke(_cluster, pod, c, prev);
                _panel.PortForwardRequested += OpenPortForward;
                // describe · YAML 은 오른쪽 터미널에 입력해 실행 (출력을 스크롤·검색·복사할 수 있게)
                _panel.TerminalCommand += cmd => _ = RunInTerminalAsync(cmd);
                Grid.SetColumn(_panel, 1);
                ((Grid)Content).Children.Add(_panel);
            }
            _panel.Visibility = Visibility.Visible;
            _panelColumn.MinWidth = 300;
            _panelColumn.Width = new GridLength(_panelWidth);
            _splitter.Visibility = Visibility.Visible;
        }
        else
        {
            _panelWidth = _panelColumn.ActualWidth > 0 ? _panelColumn.ActualWidth : _panelWidth;
            _panelColumn.MinWidth = 0;
            _panelColumn.Width = new GridLength(0);
            _splitter.Visibility = Visibility.Collapsed;
            if (_panel != null) _panel.Visibility = Visibility.Collapsed;
            _term.FocusSession();
        }
    }

    // ----- 포트 포워딩 -----

    /// <summary>이 탭의 포트 포워딩 (MCP 목록·중지용)</summary>
    public IReadOnlyList<K8sForward> Forwards => _forwards.Rows.OfType<K8sForward>().ToList();

    private void OpenPortForward(K8sItem item)
    {
        if (_closed || K8sPortForwardDialog.Ask(Window.GetWindow(this), item) is not { } c) return;
        try { StartForward(item.Namespace, item.Kind, item.Name, c.Local, c.Remote, c.Port); }
        catch (Exception ex) { Dialog.Show(Window.GetWindow(this), ex.Message, "Kubernetes", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    /// <summary>
    /// 포트 포워딩을 목록에 넣고 시작한다 (UI 스레드). 시작 결과는 행의 상태로 보인다 — 실행 자체가 실패해도 Failed 행으로 남는다.
    /// 이름·포트가 규칙에 맞지 않거나 탭이 닫혔으면 예외
    /// </summary>
    public K8sForward StartForward(string ns, K8sKind kind, string name, int local, int remote, K8sPort? port)
    {
        if (_closed) throw new InvalidOperationException(L.T("클러스터 탭이 닫혔습니다."));
        var f = new K8sForward(_cluster, ns, kind, name, local, remote, K8sPortForward.WebScheme(remote, port));
        f.StateChanged += OnForwardStateChanged;
        _forwards.Rows.Add(f);
        f.Start();
        return f;
    }

    private void OnForwardStateChanged(K8sForward f)
    {
        if (_closed) return;
        if (f.State == PortForwardState.Active) Toast.Show(L.F("포트 포워딩을 열었습니다: {0}", f.Label), ToastKind.Success);
        else if (f.State == PortForwardState.Failed) Toast.Show(L.F("포트 포워딩이 멈췄습니다: {0}", f.Label), ToastKind.Warning, 6000);
    }

    /// <summary>
    /// 패널의 describe · YAML 명령을 터미널에 입력해 실행한다. PowerShell 프롬프트가 보일 때만 보낸다 —
    /// k9s · kubectl logs -f · 파드 셸 · 입력하던 글자가 있을 때 Enter 까지 보내면 그 프로그램에 들어가므로,
    /// 그때는 보내지 않고 명령을 클립보드에 복사해 알린다 (프롬프트를 바꿔 알아보지 못하는 경우에도 붙여 넣어 쓸 수 있게)
    /// </summary>
    private async Task RunInTerminalAsync(string cmd)
    {
        if (_term.Status != SessionStatus.Connected)
        {
            Toast.Show(L.T("kubectl 터미널이 연결되어 있지 않아 명령을 보내지 못했습니다."), ToastKind.Warning);
            return;
        }
        bool atPrompt;
        try { atPrompt = await _term.IsAtPromptAsync(); }
        catch { atPrompt = false; }
        if (atPrompt && _term.SendText(cmd + "\r"))
        {
            _term.FocusSession();
            return;
        }
        var copied = false;
        try { Clipboard.SetText(cmd); copied = true; } catch { }
        Toast.Show(copied
            ? L.T("터미널이 명령을 기다리는 상태가 아니어서(실행 중인 프로그램 · 입력 중인 글자) 보내지 않고 클립보드에 복사했습니다.")
            : L.T("터미널이 명령을 기다리는 상태가 아니어서(실행 중인 프로그램 · 입력 중인 글자) 보내지 않았습니다."), ToastKind.Warning, 6000);
    }

    // ----- ISessionView: 터미널에 맡긴다 -----
    public void FocusSession() => _term.FocusSession();
    public void CloseSession() => _term.CloseSession();
    public Task<string?> ReadTerminalAsync(int lines) => _term.ReadTerminalAsync(lines);
    public Task<string?> GetSelectionAsync() => _term.GetSelectionAsync();
    public bool SendText(string text) => _term.SendText(text);
    public void Reconnect() => _term.Reconnect();
    public Task<bool> IsAtPromptAsync() => _term.IsAtPromptAsync();
    public Task<bool> IsAtIdentifiedPromptAsync() => _term.IsAtIdentifiedPromptAsync();
    public Task<bool> IsAtSecretPromptAsync() => _term.IsAtSecretPromptAsync();
    public int SessionGeneration => _term.SessionGeneration;

    public async Task<string?> GetTerminalInfoAsync()
    {
        var info = await _term.GetTerminalInfoAsync();
        return $"쿠버네티스 클러스터 '{McpHelpers.OneLine(_cluster.Name)}' 의 kubectl 터미널 (PowerShell, KUBECONFIG 가 이 클러스터로 설정됨, 기본 네임스페이스 {_cluster.NamespaceOrDefault})\n{info}";
    }
}

/// <summary>쿠버네티스 탭의 명령줄·환경변수 (화면 무관)</summary>
public static class K8sTerminal
{
    /// <summary>탭 자식 프로세스 환경: KUBECONFIG, 그리고 kubectl 이 PATH 밖에 있으면 그 폴더를 PATH 앞에</summary>
    public static IReadOnlyDictionary<string, string> Environment(string kubeconfigPath)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["KUBECONFIG"] = kubeconfigPath,
            ["KUBERC"] = "off",
        };
        if (Kubectl.LocateCached(SettingsStore.Current.KubectlPath) is { } exe && Path.GetDirectoryName(exe) is { } dir)
        {
            var path = System.Environment.GetEnvironmentVariable("PATH") ?? "";
            if (!path.Split(';').Any(p => string.Equals(RawPath.Trim(p).TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                env["PATH"] = dir + ";" + path;
        }
        return env;
    }

    /// <summary>안내 문구를 담는 자식 프로세스 환경 변수 이름 (스크립트가 $env: 로 읽는다)</summary>
    internal const string BannerVar1 = "NUBIS_K8S_BANNER1", BannerVar2 = "NUBIS_K8S_BANNER2";

    /// <summary>
    /// 클러스터 터미널: PowerShell 에 이 클러스터를 알리는 안내 두 줄을 찍고 대기.
    /// 이름(kubeconfig 에서 온 값)을 스크립트 문자열에 넣지 않는다 — 안내 문구는 환경 변수(ClusterEnvironment)로 넘기고
    /// 스크립트는 고정이다 (유니코드 작은따옴표 등으로 인용을 벗어나 명령이 실행되는 것을 구조적으로 막는다)
    /// </summary>
    public static string ClusterShellCommand()
    {
        var ps = Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var script = $"[Console]::OutputEncoding=[Text.Encoding]::UTF8; Write-Host $env:{BannerVar1} -ForegroundColor Cyan; Write-Host $env:{BannerVar2} -ForegroundColor DarkGray";
        return Quote(ps) + " -NoLogo -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    /// <summary>클러스터 탭 터미널의 환경: Environment + 안내 문구 변수</summary>
    public static IReadOnlyDictionary<string, string> ClusterEnvironment(K8sCluster c, string kubeconfigPath)
    {
        var env = new Dictionary<string, string>(Environment(kubeconfigPath), StringComparer.OrdinalIgnoreCase)
        {
            [BannerVar1] = EnvText(L.F("⎈ {0}  ·  네임스페이스 {1}", c.Name, c.NamespaceOrDefault)),
            [BannerVar2] = EnvText(L.T("이 탭의 kubectl · k9s · helm 은 이 클러스터를 가리킵니다.")),
        };
        return env;
    }

    /// <summary>
    /// 환경 변수 값으로 쓰기 전에 제어 문자(NUL · 줄바꿈 · ESC 등)를 뺀다 — 환경 블록은 NUL 로 항목을 나누므로
    /// 값 안의 NUL 이 다른 변수 설정(PATH 등)이 되지 못하게, 터미널 제어 시퀀스가 화면에 나가지 못하게
    /// </summary>
    internal static string EnvText(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(char.IsControl(ch) ? ' ' : ch);
        return sb.ToString();
    }

    /// <summary>파드 셸: bash 가 있으면 bash, 없으면 sh</summary>
    public static List<string> ShellArgs(K8sCluster c, K8sItem pod, string? container)
    {
        CheckNames(pod, container);
        var a = ContextArgs(c);
        a.AddRange(new[] { "exec", "-it", "-n", pod.Namespace, pod.Name });
        if (!string.IsNullOrEmpty(container)) { a.Add("-c"); a.Add(container); }
        a.AddRange(new[] { "--", "sh", "-c", "command -v bash >/dev/null 2>&1 && exec bash || exec sh" });
        return a;
    }

    public static List<string> LogsArgs(K8sCluster c, K8sItem pod, string? container, bool previous)
    {
        CheckNames(pod, container);
        var a = ContextArgs(c);
        a.AddRange(new[] { "logs", "-f", "--tail=500", "-n", pod.Namespace, pod.Name });
        if (!string.IsNullOrEmpty(container)) { a.Add("-c"); a.Add(container); }
        if (previous) a.Add("--previous");
        return a;
    }

    /// <summary>
    /// 파드 이름·네임스페이스·컨테이너는 클러스터(API 서버)가 준 값이다 — kubectl 인자로 그대로 넘기므로 쿠버네티스 이름이 아니면
    /// (--kubeconfig=\\h\s\c 같은 옵션 모양 포함) 거부한다. ArgumentException
    /// </summary>
    internal static void CheckNames(K8sItem pod, string? container)
    {
        if (!K8sResources.NamesSafe(pod) || (!string.IsNullOrEmpty(container) && !K8sPortForward.IsK8sName(container)))
            throw new ArgumentException(L.T("파드 · 네임스페이스 · 컨테이너 이름이 쿠버네티스 이름 규칙에 맞지 않아 열 수 없습니다."));
    }

    /// <summary>
    /// 리소스 패널 describe · YAML 보기 명령 (PowerShell 프롬프트에 입력): 값은 PowerShell 작은따옴표로 감싼다.
    /// 이름이 쿠버네티스 이름이 아니면 null — 보내지 않는다 (K8sResources.Parse 가 이미 거르지만 이중 방어)
    /// </summary>
    public static string? ItemCommand(K8sItem i, bool yaml)
    {
        if (!K8sResources.NamesSafe(i)) return null;
        var ns = i.Namespace.Length > 0 ? " -n " + PsQuote(i.Namespace) : "";
        return yaml ? $"kubectl get {PsQuote(i.Ref)}{ns} -o yaml" : $"kubectl describe {PsQuote(i.Ref)}{ns}";
    }

    /// <summary>PowerShell 작은따옴표 문자열 (안의 작은따옴표 글자 — ' ‘ ’ ‚ ‛ — 는 두 번) — 터미널에 입력하는 명령의 값에 쓴다</summary>
    internal static string PsQuote(string s) => PowerShellQuote.Single(s);

    private static List<string> ContextArgs(K8sCluster c) =>
        c.ContextName.Length > 0 ? new List<string> { "--context", c.ContextName } : new List<string>();

    /// <summary>CreateProcess 명령줄 (CommandLineToArgvW 규칙으로 인자 하나씩 감싼다)</summary>
    public static string CommandLine(string exe, IEnumerable<string> args) =>
        string.Join(" ", new[] { exe }.Concat(args).Select(Quote));

    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && !arg.Any(ch => char.IsWhiteSpace(ch) || ch == '"')) return arg;
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\') { slashes++; continue; }
            if (ch == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            sb.Append('\\', slashes).Append(ch);
            slashes = 0;
        }
        sb.Append('\\', slashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>파드 셸·로그 탭 (kubectl 을 의사 콘솔로 직접 실행, 닫으면 kubectl 과 하위 프로세스까지 끝내고 임시 kubeconfig 를 지운다)</summary>
    public static LocalTerminalView PodView(K8sCluster c, List<string> args, string exitHint)
    {
        var exe = Kubectl.LocateCached(SettingsStore.Current.KubectlPath)
                  ?? throw new FileNotFoundException(L.T("kubectl 을 찾지 못했습니다. 설치하거나(winget install Kubernetes.kubectl) Kubernetes 페이지에서 경로를 지정하세요."));
        var cfg = SecureTempFile.Create(SecureTempFile.K8sDir, Kubectl.EffectiveKubeconfig(c));
        try
        {
            var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            var isLogs = args.Contains("logs");
            var desc = isLogs
                ? L.F("Kubernetes Pod Logs ({0})", c.Name)
                : L.F("Kubernetes Pod Shell ({0})", c.Name);
            return new LocalTerminalView(() => CommandLine(exe, args), home, exitHint, killTreeOnClose: true,
                extraEnv: Environment(cfg.Path), onClosed: cfg.Dispose, description: desc);
        }
        catch
        {
            cfg.Dispose();   // 탭이 만들어지지 못하면 onClosed 가 불리지 않는다
            throw;
        }
    }
}
