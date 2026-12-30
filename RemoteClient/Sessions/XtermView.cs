using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Nubis;

/// <summary>
/// WebView2 위의 xterm.js 터미널 화면. 데이터 소스(SSH, 로컬 ConPTY)와 무관한 공통 부분:
/// 테마/글꼴/구문 강조 적용, 복사·붙여넣기, 단축키, 버퍼 읽기(MCP 용).
/// </summary>
public sealed class XtermView : UserControl
{
    private static Task<CoreWebView2Environment>? _env;

    /// <summary>터미널 페이지가 올라가는 가상 호스트 (wwwroot 폴더 매핑)</summary>
    private const string PageHost = "app.local";
    private const string PageUrl = "https://" + PageHost + "/terminal.html";
    /// <summary>렌더러가 이 시간 안에 이만큼 죽으면 다시 불러오기를 멈춘다 (무한 재시작 방지)</summary>
    private const int MaxRecoveries = 3;
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(1);

    private readonly WebView2 _web = new();
    private readonly System.Text.StringBuilder _pending = new();   // 화면 준비 전 출력 (숨은 탭, 렌더러 복구 중)
    private readonly System.Collections.Generic.List<DateTime> _recoveries = new();
    // 읽기 스레드(Write)에서도 읽는다
    private volatile bool _closed;
    private bool _settingsHooked;
    private bool _recovering;   // 렌더러가 죽어 페이지를 다시 불러오는 중 (다음 "ready" 는 복구)
    private bool _failed;       // 복구를 포기함 — 안내 문구만 보임

    public uint Cols { get; private set; } = 120;
    public uint Rows { get; private set; } = 30;
    public bool IsReady { get; private set; }

    /// <summary>터미널 페이지가 처음 준비됨 (Cols/Rows 확정)</summary>
    public event Action? Ready;
    /// <summary>사용자 키 입력 (UTF-16 문자열)</summary>
    public event Action<string>? Input;
    /// <summary>마지막 Input 이벤트가 실제 사용자 입력인지 (xterm.js onUserInput). "u" 가 없거나 false 가 아니면 true (안전 쪽)</summary>
    internal bool LastInputWasUser { get; private set; } = true;
    public event Action<uint, uint>? Resized;
    /// <summary>셸이 OSC 7 로 알려준 현재 폴더 (원격 경로, 호스트 — "file:///path" 처럼 호스트가 없으면 "")</summary>
    public event Action<string, string>? CwdChanged;
    /// <summary>WatchPrompt 이후 출력이 그려질 때마다: Enter 친 줄부터 커서 줄까지의 화면</summary>
    public event Action<string>? PromptScreen;
    /// <summary>화면의 절대 경로를 Ctrl+클릭함 (클릭한 글자 그대로 — 받는 쪽이 TerminalLinks.NormalizeRemotePath 로 정리). PathLinks 가 켜진 터미널만</summary>
    public event Action<string>? PathClicked;
    /// <summary>화면의 "/..." 경로를 Ctrl+클릭할 수 있게 (SSH 탭 — SFTP 패널로 보여 줌). 처음 화면이 준비되기 전에 정한다</summary>
    public bool PathLinks { get; set; }

    /// <summary>지금 커서 줄(Enter 친 명령 줄)부터 출력을 지켜보며 PromptScreen 을 올린다 (ms 동안)</summary>
    public void WatchPrompt(int ms = 10000) => Post(new { t = "watch", ms });
    public void StopWatchPrompt() => Post(new { t = "unwatch" });

    /// <summary>"file://host/home/a%20b" → "/home/a b". 형식이 아니면 null</summary>
    public static string? ParseOsc7(string data) => ParseOsc7(data, out _);

    /// <summary>ParseOsc7 + 호스트 부분 ("file://web01/home" → "web01", "file:///home" → "")</summary>
    public static string? ParseOsc7(string data, out string host)
    {
        host = "";
        if (!data.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = data[7..];
        var slash = rest.IndexOf('/');
        if (slash < 0) return null;
        try
        {
            var rawHost = rest[..slash];
            var path = Uri.UnescapeDataString(rest[slash..]);
            if (!path.StartsWith('/') || path.Any(char.IsControl) || rawHost.Any(char.IsControl)
                || McpHelpers.HasInvisibleChars(path) || McpHelpers.HasInvisibleChars(rawHost))
                return null;
            host = rawHost;
            return path;
        }
        catch { return null; }
    }

    /// <summary>
    /// 안내 문구(서버 배너·오류 메시지 포함)를 터미널에 그대로 쓰기 전에 제어 문자를 뺀다 — 서버가 보낸 배너의
    /// ESC 시퀀스가 화면·제목·링크를 바꾸지 못하게 (OpenSSH 도 배너를 걸러 보여 준다). 줄바꿈은 CRLF 로 맞춘다
    /// </summary>
    public static string SanitizeInfo(string text) =>
        SanitizePaste(text, out _).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

    /// <summary>
    /// 화면 준비 전 모아 둔 출력이 한도를 넘으면 앞부분을 버릴 위치. 줄 경계(다음 \n 뒤)에서 자른다 —
    /// ESC 시퀀스·서로게이트 쌍 중간에서 잘라 첫 줄이 깨지지 않게. 한도 근처에 줄바꿈이 없으면 서로게이트만 피한다
    /// </summary>
    public static int PendingCut(string text, int max)
    {
        if (text.Length <= max) return 0;
        var cut = text.Length - max;
        var nl = text.IndexOf('\n', cut, Math.Min(4096, text.Length - cut));
        if (nl >= 0) return nl + 1;
        if (cut < text.Length && char.IsLowSurrogate(text[cut])) cut++;
        return cut;
    }

    /// <summary>
    /// 프롬프트에서 현재 폴더 읽기 (OSC 7 이 없을 때): "user@host:~/app$ " / "root@web:/etc# " 형식.
    /// ~ 는 home 으로 바꾼다. 경로를 알 수 없는 프롬프트(예: "[user@host app]$")면 null.
    /// </summary>
    public static string? PromptPath(string screen, string home)
    {
        var lines = screen.Replace("\r", "").Split('\n');
        for (var i = lines.Length - 1; i >= 0 && i >= lines.Length - 5; i--)
        {
            var line = lines[i].TrimEnd();
            if (line.Length == 0) continue;
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^(?:\([^)]*\)\s*)?[^@\s\[]+@[^:\s]+:(?<p>~[^\s]*|/[^\s]*)\s*[$#]$");
            if (!m.Success) return null;
            var p = m.Groups["p"].Value;
            if (p == "~") return home;
            if (p.StartsWith("~/")) return home.TrimEnd('/') + p[1..];
            return p;
        }
        return null;
    }

    /// <summary>터미널에 포커스가 있어도 앱이 처리해야 하는 단축키 (nexttab, prevtab, claude, localterm)</summary>
    public static event Action<string>? Hotkey;

    public XtermView()
    {
        var bg = TerminalThemes.Get(SettingsStore.Current.TerminalTheme).BackgroundColor;
        var brush = new SolidColorBrush(bg);
        brush.Freeze();
        Background = brush;
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(bg.R, bg.G, bg.B);
        Content = _web;
        Loaded += async (_, _) => await InitWebAsync();
        // 안 보이는 탭은 브라우저 엔진 메모리 사용을 낮춘다
        IsVisibleChanged += (_, _) => UpdateVisibility();
        // 창이 최소화돼도 WPF 의 IsVisible 은 true 로 남는다 — 소속 창의 StateChanged 도 봐서 숨은 탭 기준으로 흐름 제어를 한다
        // (트리에서 빠지면 Unloaded 에서 풀고, 다시 들어오면 Loaded 에서 단다 — 정적 이벤트가 아니라 창 인스턴스 이벤트)
        Loaded += (_, _) => HookWindow();
        Unloaded += (_, _) => UnhookWindow();
    }

    private Window? _hostWindow;

    private void HookWindow()
    {
        if (_closed) return;
        var w = Window.GetWindow(this);
        if (ReferenceEquals(w, _hostWindow)) { UpdateVisibility(); return; }
        UnhookWindow();
        if (w == null) return;
        _hostWindow = w;
        w.StateChanged += OnHostWindowStateChanged;
        UpdateVisibility();
    }

    private void UnhookWindow()
    {
        if (_hostWindow == null) return;
        _hostWindow.StateChanged -= OnHostWindowStateChanged;
        _hostWindow = null;
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e) => UpdateVisibility();

    /// <summary>실제로 보이는가: 화면에 보이고 소속 창이 최소화되지 않음</summary>
    internal static bool EffectiveVisible(bool isVisible, WindowState? windowState) =>
        isVisible && windowState != WindowState.Minimized;

    private void UpdateVisibility()
    {
        if (_closed) return;   // 닫힌 뒤(탭을 목록에서 뺄 때) — Dispose 된 WebView2 를 건드리지 않는다
        var vis = EffectiveVisible(IsVisible, _hostWindow?.WindowState);
        if (vis == _visible) return;
        // 숨겨지면 멈춰 둔 출력을 그대로 보내고 읽기 스레드를 풀어 준다 (흐름 제어는 보이는 동안만)
        _visible = vis;
        ResetThrottle();
        try
        {
            if (_web.CoreWebView2 != null)
                _web.CoreWebView2.MemoryUsageTargetLevel = vis
                    ? CoreWebView2MemoryUsageTargetLevel.Normal
                    : CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch { }
    }

    internal static bool ShouldInitWeb(bool closed, bool failed, bool initializing, bool hasCore) =>
        !closed && !failed && !initializing && !hasCore;

    private async Task InitWebAsync()
    {
        // _closed 먼저 — Dispose 된 WebView2 의 CoreWebView2 속성은 예외를 낸다
        // 초기화 실패(_failed) 후 다시 Loaded 가 와도 재진입해 정적 _env 를 덮어쓰지 않게 막는다
        // 초기화 중에 Loaded 가 또 오면(탭이 트리에서 빠졌다 다시 들어옴) 처리기를 두 번 달지 않게 — 두 번 달면 키 입력이 두 번 간다
        if (_closed || _failed || _initializing || !ShouldInitWeb(_closed, _failed, _initializing, _web.CoreWebView2 != null)) return;
        _initializing = true;
        try { await InitWebCoreAsync(); }
        finally { _initializing = false; }
    }

    private bool _initializing;

    internal static async Task<Exception?> RunWebInitGuardAsync(
        Func<Task> init,
        Func<bool> isClosed,
        Action onFailure)
    {
        try
        {
            await init();
            return null;
        }
        catch (Exception) when (isClosed())
        {
            // 초기화 중에 탭이 닫혀 WebView2 가 Dispose 됨 — 환경은 멀쩡하므로 버리지 않는다
            // (버리면 다음 탭이 새 환경·브라우저 프로세스를 또 만든다)
            return null;
        }
        catch (Exception ex)
        {
            onFailure();
            return ex;
        }
    }

    private async Task InitWebCoreAsync()
    {
        var ex = await RunWebInitGuardAsync(async () =>
        {
            if (SecureTempFile.HasReparsePoint(AppPaths.WebViewDir))
                throw new IOException("Refusing to use a WebView2 data directory that is or traverses a reparse point.");
            _env ??= CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDir, new CoreWebView2EnvironmentOptions(
                // 터미널 화면은 같은 로컬 페이지라 렌더러 하나를 공유하고, 브라우저 부가 기능(동기화·번역·SmartScreen 등)은 끈다
                "--renderer-process-limit=1 --disable-background-networking --disable-component-update --disable-sync " +
                "--disable-features=msSmartScreenProtection,Translate,SpareRendererForSitePerProcess,AutofillServerCommunication,msEdgeTranslate," +
                // Windows 11 스타일 오버레이 스크롤바는 마우스가 없으면 막대를 완전히 숨긴다 — terminal.html 의 "평소엔 옅게" 스크롤바가
                // 보이지 않아 SSH 탭에 스크롤바가 없는 것처럼 보였다
                "msOverlayScrollbarWinStyle,msOverlayScrollbarWinStyleAnimation" +
                // 글자 위주 화면이라 GPU 없이도 충분 — 기본은 꺼서 GPU 프로세스 메모리 절약 (Settings 에서 켤 수 있음)
                (SettingsStore.Current.TerminalGpu ? "" : " --disable-gpu --disable-gpu-compositing")));
            await _web.EnsureCoreWebView2Async(await _env);
            if (_closed) return;

            var core = _web.CoreWebView2!;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.SetVirtualHostNameToFolderMapping(PageHost,
                Path.Combine(AppContext.BaseDirectory, "wwwroot"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.WebMessageReceived += OnWebMessage;
            core.ProcessFailed += OnProcessFailed;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnNavigationStarting;
            core.Navigate(PageUrl);
        }, () => _closed, () =>
        {
            // 실패한 환경을 붙들고 있으면 앱을 다시 켤 때까지 모든 터미널이 안 열리므로 다음 시도에서 새로 만든다
            _env = null;
            _failed = true;
            _room.Set();
            IsReady = false;
        });

        if (ex != null)
            ShowNotice(L.F("터미널 화면(WebView2)을 초기화하지 못했습니다.\n{0}\n\nMicrosoft Edge WebView2 런타임 설치 여부를 확인한 뒤 탭을 다시 여세요.", ex.Message));
    }

    /// <summary>앱의 터미널 페이지(https://app.local/...)인지. 다른 출처의 메시지·이동은 받지 않는다</summary>
    public static bool IsAppPage(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort
        && string.Equals(u.Host, PageHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>http/https 링크면 정규화한 주소, 아니면 null (javascript:, file: 등은 열지 않는다)</summary>
    public static string? WebLink(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? u.AbsoluteUri : null;

    /// <summary>
    /// 붙여넣을 텍스트에서 터미널 제어 문자를 뺀다: C0(탭·CR·LF 제외, ESC 포함)·DEL·C1(0x80-0x9F).
    /// ESC 가 빠지므로 "\x1b[201~" 로 bracketed paste 를 빠져나가 명령을 실행시킬 수 없다. 뺀 글자가 있으면 removed = true
    /// </summary>
    public static string SanitizePaste(string text, out bool removed)
    {
        removed = false;
        System.Text.StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var control = (c < '\x20' && c != '\t' && c != '\r' && c != '\n') || (c >= '\x7F' && c <= '\x9F');
            if (control)
            {
                sb ??= new System.Text.StringBuilder(text.Length).Append(text, 0, i);
                removed = true;
            }
            else sb?.Append(c);
        }
        return sb?.ToString() ?? text;
    }

    /// <summary>터미널 대신 안내 문구를 보여 준다 (초기화 실패·복구 포기)</summary>
    private void ShowNotice(string text)
    {
        Content = new TextBlock
        {
            Text = text,
            Foreground = (Brush)Application.Current.Resources["SubText"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24),
        };
    }

    /// <summary>
    /// 렌더러(모든 터미널 탭이 하나를 공유)가 죽거나 멈추면 페이지를 다시 불러온다.
    /// 그동안 출력은 화면 준비 전처럼 모아 두고, 다시 "ready" 가 오면 설정을 재적용해 이어서 그린다.
    /// </summary>
    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_closed || _failed) return;
        var now = DateTime.UtcNow;
        switch (e.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                // 잠깐 느려진 것(무거운 출력 처리 등)일 수 있어 바로 다시 불러오지 않는다 — 한 번에 모든 탭이 지워지지 않게.
                // 약 8초 뒤에도 응답이 없을 때만 복구한다 (그 사이 응답하면 취소, 그 사이 렌더러가 죽으면 아래 RenderProcessExited 로 즉시)
                StartUnresponsiveWait();
                return;
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                // 브라우저 프로세스가 죽으면 이 WebView2 는 되살릴 수 없다. 다음에 여는 탭은 새 환경으로 만든다
                _failed = true;
                _room.Set();   // 더 그려지지 않는다 — 출력을 기다리던 읽기 스레드를 풀어 준다
                IsReady = false;
                _env = null;
                ShowNotice(L.T("터미널 화면(WebView2 브라우저 프로세스)이 종료되었습니다.\n탭을 닫고 다시 여세요."));
                return;
            default:
                return;   // GPU·유틸리티 프로세스 등은 WebView2 가 알아서 다시 띄운다
        }

        RecoverRenderer(now);
    }

    /// <summary>렌더러 멈춤 알림 후 복구하기까지 기다리는 시간</summary>
    internal static readonly TimeSpan UnresponsiveGrace = TimeSpan.FromSeconds(8);
    private System.Windows.Threading.DispatcherTimer? _unresponsiveTimer;

    private void StartUnresponsiveWait()
    {
        if (_unresponsiveTimer is { IsEnabled: true }) return;   // 반복되는 멈춤 알림은 한 번만 센다
        _unresponsiveTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = UnresponsiveGrace };
        _unresponsiveTimer.Tick -= OnUnresponsiveTick;
        _unresponsiveTimer.Tick += OnUnresponsiveTick;
        _unresponsiveTimer.Start();
    }

    private void CancelUnresponsiveWait() => _unresponsiveTimer?.Stop();

    private async void OnUnresponsiveTick(object? sender, EventArgs e)
    {
        _unresponsiveTimer?.Stop();
        if (_closed || _failed) return;
        // 아직 멈춰 있나: 렌더러가 스크립트에 응답하는지 확인 (멈춰 있으면 2초 안에 못 돌아온다)
        try
        {
            var core = _web.CoreWebView2;
            if (core == null) return;
            var probe = core.ExecuteScriptAsync("1");
            if (await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(2))) == probe && !_closed) return;   // 응답함 — 복구하지 않는다
        }
        catch { /* 확인 자체가 실패하면 멈춘 것으로 본다 */ }
        if (_closed || _failed) return;
        // 방금 다시 불러오기 시작했으면 넘긴다 (계속 멈춰 있으면 다음 알림에서 다시 시도 → 한도에서 포기)
        var now = DateTime.UtcNow;
        if (_recovering && _recoveries.Count > 0 && now - _recoveries[^1] < TimeSpan.FromSeconds(10)) return;
        RecoverRenderer(now);
    }

    private void RecoverRenderer(DateTime now)
    {
        CancelUnresponsiveWait();
        _recoveries.RemoveAll(t => now - t > RecoveryWindow);
        if (_recoveries.Count >= MaxRecoveries)
        {
            _failed = true;
            _room.Set();
            IsReady = false;
            ShowNotice(L.T("터미널 화면이 계속 비정상 종료되어 다시 불러오기를 멈췄습니다.\n탭을 닫고 다시 여세요."));
            return;
        }
        _recoveries.Add(now);
        IsReady = false;
        _recovering = true;
        try { _web.CoreWebView2?.Navigate(PageUrl); }
        catch
        {
            _failed = true;
            _room.Set();
            ShowNotice(L.T("터미널 화면이 비정상 종료되어 다시 불러오지 못했습니다.\n탭을 닫고 다시 여세요."));
        }
    }

    /// <summary>앱 페이지 밖으로의 이동은 막는다 (파일 끌어 놓기 등으로 다른 페이지가 열리지 않게)</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!IsAppPage(e.Uri)) e.Cancel = true;
    }

    /// <summary>새 창(OSC 8 링크 등)은 앱 안 팝업으로 열지 않고, http/https 만 확인 후 기본 브라우저로 연다</summary>
    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        var uri = e.Uri;
        // WebView2 이벤트 처리 중에 모달 창을 띄우지 않도록 한 박자 늦춘다
        Dispatcher.BeginInvoke(new Action(() => OpenLink(uri)));
    }

    /// <summary>링크 열기 전 사용자 확인이 필요한지 (UserInfo, Punycode/IDN, Loopback/Any 은 항상 확인)</summary>
    internal static bool ShouldConfirmLink(string uri, bool requestedConfirm)
    {
        if (requestedConfirm) return true;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return true;
        var host = u.DnsSafeHost.TrimEnd('.');
        var zoneIdx = host.IndexOf('%');
        var ipHost = zoneIdx >= 0 ? host[..zoneIdx] : host;
        var isLocal = u.IsLoopback
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
        if (!isLocal && System.Net.IPAddress.TryParse(ipHost, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            isLocal = System.Net.IPAddress.IsLoopback(ip)
                || ip.Equals(System.Net.IPAddress.Any)
                || ip.Equals(System.Net.IPAddress.IPv6Any);
        }
        return !string.IsNullOrEmpty(u.UserInfo)
               || !string.Equals(u.Host, u.IdnHost, StringComparison.OrdinalIgnoreCase)
               || u.IdnHost.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)
               || u.IdnHost.Contains(".xn--", StringComparison.OrdinalIgnoreCase)
               || isLocal;
    }

    /// <param name="confirm">
    /// OSC 8 링크는 보이는 글자와 실제 주소가 다를 수 있어 확인을 받는다. 화면 글자에서 찾은 주소(Ctrl+클릭)는 보이는 글자가 곧 주소라 바로 연다
    /// (단 UserInfo·IDN/Punycode·Loopback 은 항상 확인)
    /// </param>
    private void OpenLink(string? uri, bool confirm = true)
    {
        if (_closed || WebLink(uri) is not { } link) return;
        confirm = ShouldConfirmLink(link, confirm);
        var owner = Window.GetWindow(this);
        if (confirm && Dialog.Show(owner, L.T("터미널의 링크를 기본 브라우저로 열까요?\n아래 주소가 맞는지 확인하세요."), L.T("링크 열기"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, link) != MessageBoxResult.Yes)
        {
            FocusTerminal();
            return;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Dialog.Show(owner, L.F("링크를 열지 못했습니다.\n{0}", ex.Message), L.T("링크 열기"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // 앱 페이지가 아닌 곳(혹시 열린 다른 문서)에서 온 메시지는 무시 — 키 입력·붙여넣기로 이어질 수 있다.
        // 닫힌 뒤 늦게 온 메시지도 무시 — 특히 "ready" 가 SettingsStore.Changed 를 다시 구독하면 닫힌 탭이 정적 이벤트에 영영 붙잡힌다
        if (_closed || !IsAppPage(e.Source)) return;
        CancelUnresponsiveWait();   // 페이지가 메시지를 보냈다 = 렌더러가 응답한다
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        switch (m.GetProperty("t").GetString())
        {
            case "ready":
                Cols = m.GetProperty("cols").GetUInt32();
                Rows = m.GetProperty("rows").GetUInt32();
                if (!IsReady && !_failed)
                {
                    IsReady = true;
                    // 새 페이지 — 옛 페이지에 보낸 출력의 그리기 응답은 오지 않는다. 이 탭의 글자 크기 조절도 되돌린다
                    ResetFlow();
                    ApplySettings(includeZoom: true);
                    if (!_settingsHooked)
                    {
                        _settingsHooked = true;
                        SettingsStore.Changed += OnSettingsChanged;
                    }
                    var recovered = _recovering;
                    _recovering = false;
                    var notice = recovered
                        ? "\x1b[33m" + L.T("터미널 화면이 비정상 종료되어 다시 불러왔습니다. 이전 화면 내용은 지워졌습니다.") + "\x1b[0m\r\n"
                        : "";
                    if (_pending.Length > 0 || notice.Length > 0)
                    {
                        // 최대 2MB 누적 출력을 한 번에 PostOut 하지 않고 _outBuf 앞에 넣어 ChunkMax·HighWater 흐름 제어로 나눠 보낸다
                        // (단일 공유 WebView2 렌더러가 2MB 일괄 쓰기로 멈추는 것 방지)
                        var first = notice + _pending.ToString();
                        _pending.Clear();
                        lock (_outLock)
                        {
                            _outBuf.Insert(0, first);
                            _flushQueued = true;
                            UpdateRoomLocked();
                        }
                        FlushOutput();
                    }
                    // 다시 불러온 페이지에도 "다시 연결" 막대를 되살린다
                    if (_reconnectLabel != null) Post(new { t = "offline", label = _reconnectLabel });
                    // 복구면 세션을 다시 시작하지 않고(Ready 는 처음 한 번만) 새 화면 크기만 알린다
                    if (recovered) Resized?.Invoke(Cols, Rows);
                    else Ready?.Invoke();
                }
                break;

            case "link":
            {
                var uri = m.TryGetProperty("d", out var d) ? d.GetString() : null;
                Dispatcher.BeginInvoke(new Action(() => OpenLink(uri)));
                break;
            }

            case "url":
            {
                // 화면 글자 속 주소를 Ctrl+클릭 — 확인 없이 기본 브라우저로 (http/https 만, WebLink 가 다시 확인)
                var uri = m.TryGetProperty("d", out var d) ? d.GetString() : null;
                Dispatcher.BeginInvoke(new Action(() => OpenLink(uri, confirm: false)));
                break;
            }

            case "path":
                if (PathLinks && m.TryGetProperty("d", out var pd) && pd.GetString() is { Length: > 0 and <= 4096 } clicked)
                    Dispatcher.BeginInvoke(new Action(() => { if (!_closed) PathClicked?.Invoke(clicked); }));
                break;

            case "resize":
                Cols = m.GetProperty("cols").GetUInt32();
                Rows = m.GetProperty("rows").GetUInt32();
                Resized?.Invoke(Cols, Rows);
                break;

            case "in":
            {
                var isUser = !m.TryGetProperty("u", out var uProp) || uProp.ValueKind != JsonValueKind.False;
                var text = m.GetProperty("d").GetString() ?? "";
                LastInputWasUser = isUser;
                try { Input?.Invoke(text); }
                finally { LastInputWasUser = true; }
                break;
            }

            case "copy":
                try { Clipboard.SetText(m.GetProperty("d").GetString() ?? ""); } catch { }
                break;

            case "paste":
            {
                // 확인 창(모달)을 WebView2 이벤트 처리 중에 띄우지 않도록 한 박자 늦춘다 (링크 열기와 같은 이유)
                var bracketed = m.TryGetProperty("bp", out var bp) && bp.ValueKind == JsonValueKind.True;
                int? retryId = m.TryGetProperty("retryId", out var rid) && rid.TryGetInt32(out var r) ? r : null;
                Dispatcher.BeginInvoke(new Action(() => PasteFromClipboard(bracketed, retryId)));
                break;
            }

            case "pasteDone":
                if (m.TryGetProperty("id", out var pid) && pid.TryGetInt32(out var doneId) && doneId == _pendingBpPasteId)
                    ClearPendingBpPaste();
                break;

            case "ack":
                // 페이지가 출력 조각을 다 그렸다 (흐름 제어)
                if (m.TryGetProperty("n", out var an) && an.TryGetInt32(out var ackN) && ackN > 0) OnAck(ackN);
                break;

            case "reconnect":
                // 끊김 막대의 "다시 연결" 버튼
                // 다시 연결은 계정 입력 창(모달)을 띄울 수 있다 — WebView2 이벤트 처리 중이 아니라 한 박자 뒤에
                if (_reconnectLabel != null)
                    Dispatcher.BeginInvoke(new Action(() => { if (!_closed && _reconnectLabel != null) ReconnectRequested?.Invoke(); }));
                break;

            case "zoom":
                // 이 탭의 글자 크기 조절(Ctrl+휠 등) — 렌더러 복구로 페이지를 다시 불러와도 유지
                if (m.TryGetProperty("z", out var z) && z.TryGetInt32(out var zv)) _zoom = Math.Clamp(zv, MinZoom, MaxZoom);
                break;

            case "hotkey":
                Hotkey?.Invoke(m.GetProperty("k").GetString() ?? "");
                break;

            case "cwd":
                if (ParseOsc7(m.GetProperty("d").GetString() ?? "", out var osc7Host) is { } cwd) CwdChanged?.Invoke(cwd, osc7Host);
                break;

            case "screen":
                PromptScreen?.Invoke(m.GetProperty("d").GetString() ?? "");
                break;
        }
    }

    private string? _pendingBpPasteText;
    private bool _pendingBpPasteStripped;
    private int _nextPasteId;
    private int _pendingBpPasteId;

    private void ClearPendingBpPaste()
    {
        _pendingBpPasteText = null;
        _pendingBpPasteStripped = false;
        _pendingBpPasteId = 0;
    }

    /// <summary>클립보드 붙여넣기 (UI 스레드). bracketed = 서버가 bracketed paste 를 켬 (줄마다 바로 실행되지 않음)</summary>
    private void PasteFromClipboard(bool bracketed, int? retryId = null)
    {
        if (_closed) { ClearPendingBpPaste(); return; }
        try
        {
            string text;
            bool stripped;
            if (retryId != null)
            {
                // terminal.html 이 bracketed paste 해제 감지로 재확인을 요청한 경우,
                // id 가 일치할 때만 처음 캡처했던 텍스트를 재사용한다 (오래된 재시도는 무시).
                if (retryId != _pendingBpPasteId || _pendingBpPasteText is not { } pendingText) return;
                text = pendingText;
                stripped = _pendingBpPasteStripped;
                ClearPendingBpPaste();
            }
            else
            {
                ClearPendingBpPaste();
                if (!Clipboard.ContainsText()) return;
                // 제어 문자(ESC 등)는 빼고 붙여넣는다 — 남겨 두면 "\x1b[201~" 로 bracketed paste 를 빠져나가 실행될 수 있다
                text = SanitizePaste(Clipboard.GetText(), out stripped).Replace("\r\n", "\r").Replace('\n', '\r');
            }
            if (text.Length == 0) { FocusTerminal(); return; }
            if (bracketed && IsReady)
            {
                bool throttled;
                lock (_outLock) throttled = _throttled;
                if (!throttled) FlushOutput();
                lock (_outLock)
                {
                    if (_outBuf.Length > 0) bracketed = false;
                }
            }
            // 여러 줄은 줄마다 바로 실행될 수 있어 확인 (서버가 bracketed paste 를 켰으면 실행되지 않으므로 묻지 않음).
            // 제어 문자(ESC 등)나 보이지 않는·양방향 문자가 들어 있던 텍스트는 의도적으로 만든 것일 수 있어 설정·bracketed paste 와 관계없이 항상 확인
            var hasInvisible = HasPasteInvisibleChars(text);
            var (ask, requireBracketed) = PastePolicy(text, stripped, bracketed, SettingsStore.Current.ConfirmMultilinePaste, hasInvisible);
            if (ask && !ConfirmPaste(text, stripped, hasInvisible)) { FocusTerminal(); return; }
            if (requireBracketed)
            {
                var id = ++_nextPasteId;
                _pendingBpPasteId = id;
                _pendingBpPasteText = text;
                _pendingBpPasteStripped = stripped;
                if (!Post(new { t = "paste", d = text, requireBp = true, id }))
                    ClearPendingBpPaste();
            }
            else
            {
                Post(new { t = "paste", d = text, requireBp = false, id = 0 });   // 확인 창을 보는 사이 탭이 닫혔으면 Post 가 보내지 않는다
            }
        }
        catch
        {
            ClearPendingBpPaste();
        }
    }

    /// <summary>붙여넣기 텍스트에 유효한 \r·\n·\t 외의 제어 문자·보이지 않는 문자·양방향 문자가 있는지 (이모지 시퀀스 안 ZWJ 제외)</summary>
    internal static bool HasPasteInvisibleChars(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n' or '\t' or >= ' ' and <= '~') continue;
            if (c < 0x20 || c is >= '\x7f' and <= '\x9f' || McpHelpers.IsInvisibleFormatChar(text, i))
                return true;
        }
        return false;
    }

    /// <summary>붙여넣기 미리보기 문자열: 12줄로 자르지 않고 maxChars 까지 모든 줄을 보여 주며, 제어·양방향·줄구분자 문자를 드러낸다</summary>
    internal static string BuildPastePreview(string sanitizedCrText, int maxChars = 65536)
    {
        var trimmed = sanitizedCrText.TrimEnd('\r');
        var escaped = ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(trimmed.Replace('\r', '\n'), showTabs: false));
        if (escaped.Length <= maxChars) return escaped;
        return escaped[..maxChars] + "\n" + L.F("... ({0}자 생략됨)", escaped.Length - maxChars);
    }

    /// <summary>붙여넣기 확인 여부와 terminal.html 에 bracketed paste 재검사를 요구할지 결정</summary>
    internal static (bool Ask, bool RequireBracketed) PastePolicy(string sanitizedCrText, bool stripped, bool bracketed, bool confirmMultiline, bool hasInvisible = false)
    {
        var multi = sanitizedCrText.Contains('\r');
        var requireConfirm = stripped || hasInvisible || HasPasteInvisibleChars(sanitizedCrText);
        var ask = requireConfirm || (!bracketed && confirmMultiline && multi);
        var requireBracketed = confirmMultiline && multi && bracketed && !requireConfirm;
        return (ask, requireBracketed);
    }

    /// <summary>
    /// 여러 줄(마지막 줄바꿈 포함) 붙여넣기 확인. strippedControl 이거나 보이지 않는·양방향 문자가 있으면 한 줄이어도 묻는다.
    /// 붙여넣어도 되면 true
    /// </summary>
    private bool ConfirmPaste(string text, bool strippedControl = false, bool hasInvisible = false)
    {
        var lines = text.TrimEnd('\r').Split('\r');
        var multi = lines.Length > 1 || text.EndsWith('\r');
        hasInvisible = hasInvisible || HasPasteInvisibleChars(text);
        if (!multi && !strippedControl && !hasInvisible) return true;
        var preview = BuildPastePreview(text);
        var message = multi ? L.F("{0}줄을 붙여넣을까요?\n줄마다 Enter 가 들어가 바로 실행될 수 있습니다.", lines.Length) : "";
        var title = L.T("여러 줄 붙여넣기");
        if (strippedControl)
        {
            message = L.T("붙여넣을 텍스트에 터미널 제어 문자(ESC 등)가 들어 있어 제거했습니다.\n제거한 내용으로 붙여넣을까요?")
                + (multi ? "\n\n" + message : "");
            title = L.T("제어 문자가 포함된 붙여넣기");
        }
        if (hasInvisible)
        {
            var invMsg = L.T("붙여넣을 텍스트에 보이지 않는 문자·양방향 제어 문자·특수 줄 구분자가 포함되어 있습니다 (\\u{...} 로 표시됨).\n그대로 붙여넣을까요?");
            message = message.Length > 0 ? invMsg + "\n\n" + message : invMsg;
            if (!strippedControl) title = L.T("보이지 않는 문자가 포함된 붙여넣기");
        }
        return Dialog.Show(Window.GetWindow(this), message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, preview) == MessageBoxResult.Yes;
    }

    private void OnSettingsChanged() => Dispatcher.BeginInvoke(() => { if (!_closed) ApplySettings(); });

    /// <param name="includeZoom">
    /// 페이지를 새로 불러왔을 때만 기억해 둔 글자 크기 조절값을 보낸다 — 설정 변경 때마다 보내면 방금 Ctrl+휠로 바꾼 값(아직 'zoom' 메시지가
    /// 오기 전)을 옛 값으로 되돌릴 수 있다. 페이지는 살아 있는 동안 자기 값을 유지한다
    /// </param>
    private void ApplySettings(bool includeZoom = false)
    {
        var s = SettingsStore.Current;
        var theme = TerminalThemes.Get(s.TerminalTheme);
        var c = theme.BackgroundColor;
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        Background = brush;
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(c.R, c.G, c.B);
        Post(new
        {
            t = "settings", theme = theme.ToXterm(), fontSize = s.FontSize, fontFamily = s.FontFamily, autoContrast = s.AutoContrast,
            hlIp = s.HighlightIp, hlNum = s.HighlightNumbers, hlKeywords = s.HighlightKeywords, smartCopy = s.SmartCopyPaste, copyOnSelect = s.CopyOnSelect,
            zoom = includeZoom ? _zoom : (int?)null,
            // 페이지 크롬(찾기 상자·끊김 카드·스크롤바)용 — 밝은 테마면 스크롤바를 어둡게, 문구는 앱 언어로 (없으면 페이지 기본값)
            light = theme.IsLight,
            pathLinks = PathLinks,
            ui = new
            {
                findPlaceholder = L.T("화면에서 찾기"),
                findPrev = L.T("이전 결과 (Shift+Enter)"),
                findNext = L.T("다음 결과 (Enter)"),
                findClose = L.T("닫기 (Esc)"),
                offline = L.T("세션이 종료되었습니다"),
                reconnectHint = L.T("Enter 키로도 할 수 있습니다"),
                linkOpen = L.T("Ctrl+클릭: 열기 · Ctrl+Shift+클릭: 주소 복사"),
                linkOpenConfirm = L.T("Ctrl+클릭: 열기 (열기 전에 주소 확인)"),
                pathOpen = L.T("Ctrl+클릭: SFTP 패널에서 보기"),
                linkCopied = L.T("주소를 복사했습니다"),
            },
        });
    }

    /// <summary>끊김 막대에 보일 버튼 문구 (보이는 중일 때만, 렌더러 복구 뒤 되살리기용)</summary>
    private string? _reconnectLabel;

    /// <summary>끊김 막대의 버튼을 눌렀다 (UI 스레드)</summary>
    public event Action? ReconnectRequested;

    /// <summary>터미널 아래쪽에 "다시 연결"(로컬은 "다시 시작") 버튼 막대를 보인다 (UI 스레드)</summary>
    public void ShowReconnect(string label)
    {
        _reconnectLabel = label;
        Post(new { t = "offline", label });
    }

    /// <summary>끊김 막대를 숨긴다 (UI 스레드)</summary>
    public void HideReconnect()
    {
        if (_reconnectLabel == null) return;
        _reconnectLabel = null;
        Post(new { t = "online" });
    }

    /// <summary>이 탭의 글자 크기 조절값 (페이지가 알려 줌, 설정 글꼴 크기에 더한다)</summary>
    private int _zoom;

    /// <summary>글자 크기 조절값 범위 (terminal.html 의 setZoom 과 같음)</summary>
    public const int MinZoom = -6, MaxZoom = 24;

    /// <summary>이 탭의 글자 크기 조절값 (0 = 설정 글꼴 크기 그대로)</summary>
    public int Zoom => _zoom;

    /// <summary>
    /// 글자 크기 조절 (Ctrl+= / Ctrl+- / Ctrl+0 과 같은 페이지 함수 setZoom 을 부른다 — MCP set_terminal_zoom). 범위로 자른 값을 돌려준다.
    /// 화면이 아직 준비되지 않았으면 기억해 두었다가 페이지를 불러올 때 적용된다 (ApplySettings includeZoom)
    /// </summary>
    public int SetZoom(int zoom)
    {
        _zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (IsReady) Post(new { t = "setzoom", z = _zoom });
        return _zoom;
    }

    internal static bool TryPostWebMessage(Action send)
    {
        try { send(); return true; }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    internal static async Task<string> SafeExecuteScriptStringAsync(
        Func<Task<string>> execute,
        Func<bool> isClosed,
        Func<string>? fallback = null)
    {
        try
        {
            var json = await execute();
            return JsonSerializer.Deserialize<string>(json) ?? "";
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or System.Runtime.InteropServices.COMException or JsonException)
        {
            if (isClosed() || fallback == null) return "";
            return fallback();
        }
    }

    private bool Post(object msg)
    {
        if (_closed || _failed || !IsReady || _web.CoreWebView2 is not { } core) return false;
        return TryPostWebMessage(() => core.PostWebMessageAsJson(JsonSerializer.Serialize(msg)));
    }

    private readonly System.Text.StringBuilder _outBuf = new();
    private readonly object _outLock = new();
    private bool _flushQueued;

    // ---------- 출력 흐름 제어 ----------
    // 화면(xterm.js)이 그리는 속도보다 출력이 빨리 오면(cat 큰 파일, yes 등) WebView 메시지가 쌓여 화면·앱이 멈추고 Ctrl+C 도 늦게 닿는다.
    // 페이지가 다 그린 조각마다 'ack'(글자 수)를 돌려주고, 아직 안 그려진 글자가 HighWater 를 넘으면 더 보내지 않고 _outBuf 에 모아 둔다.
    // _outBuf 는 HeldMax 를 넘으면 앞부분(이미 스크롤백 밖으로 밀려날 분량)을 버린다. 로컬 터미널은 WaitForRoom 으로 읽기 자체를 멈춘다.

    /// <summary>페이지에 보냈지만 아직 그려지지 않은 글자 수 (_outLock)</summary>
    private int _unacked;
    /// <summary>그리기를 기다리느라 보내기를 멈춘 상태 — ack 가 오면 이어서 보낸다 (_outLock)</summary>
    private bool _throttled;
    /// <summary>출력을 더 받아도 되는가 (로컬 터미널 읽기 스레드가 기다린다). 닫히면 항상 열어 둔다</summary>
    private readonly System.Threading.ManualResetEventSlim _room = new(true);

    /// <summary>화면이 보이는 중 (IsVisible 을 다른 스레드에서도 읽을 수 있게 둔 값)</summary>
    private volatile bool _visible;

    internal const int HighWater = 256 * 1024;
    internal const int LowWater = 64 * 1024;
    /// <summary>
    /// 페이지로 보내는 메시지 한 개의 최대 글자 수. 16K 글자(32KB)면 원문·JSON(ASCII 약 1.3배) 문자열이
    /// 큰 객체 힙(LOH, 85KB) 아래에 머문다 — 64K 일 때 출력이 쏟아지면 gen2 GC 가 수백 번 났다
    /// </summary>
    internal const int ChunkMax = 16 * 1024;
    internal const int HeldMax = 4_000_000;
    /// <summary>
    /// 숨은 탭에서 아직 안 그려진 글자 한도. 숨은 페이지는 브라우저가 타이머를 늦춰(오래 숨으면 1분에 한 번) 그리기가 거의 멈추는데,
    /// 한도 없이 보내면 렌더러의 xterm 쓰기 대기열이 50MB(xterm 이 버리는 한도)까지 탭마다 쌓인다. 넘으면 _outBuf 에 모은다(HeldMax 로 상한)
    /// </summary>
    internal const int HiddenHighWater = 2_000_000;

    /// <summary>지금 더 보내도 되는 글자 수 (_outLock). 보이는 탭은 HighWater, 숨은 탭은 HiddenHighWater 까지</summary>
    internal static int SendBudget(int unacked, bool visible) => Math.Max(0, (visible ? HighWater : HiddenHighWater) - unacked);

    /// <summary>
    /// 화면이 출력을 따라올 때까지 기다린다 (최대 ms). 받아도 되면 true. 백그라운드 읽기 스레드 전용 —
    /// 화면이 닫혔거나 준비 전(모아 두기)이면 바로 true.
    /// </summary>
    public bool WaitForRoom(int ms) => _room.Wait(ms);

    /// <summary>
    /// 문자열 앞에서 최대 max 글자를 떼어 낼 길이. 서로게이트 쌍 가운데서 자르지 않는다
    /// (ESC 시퀀스는 xterm.js 가 이어지는 조각과 이어 해석하므로 중간에서 잘려도 된다)
    /// </summary>
    public static int ChunkLength(System.Text.StringBuilder sb, int max)
    {
        if (sb.Length <= max) return sb.Length;
        var n = max;
        if (n > 0 && char.IsHighSurrogate(sb[n - 1])) n--;
        return n;
    }

    /// <summary>sb 의 pos 부터 최대 max 글자(그러나 남은 avail 글자 이하)를 떼어 낼 길이. 서로게이트 쌍 가운데서 자르지 않는다</summary>
    public static int ChunkLength(System.Text.StringBuilder sb, int pos, int avail, int max)
    {
        if (avail <= max) return avail;
        var n = max;
        if (n > 1 && char.IsHighSurrogate(sb[pos + n - 1])) n--;
        return n;
    }

    /// <summary>받아도 되는지 다시 계산 (_outLock 안에서). 이력(hysteresis)을 둬 자주 열고 닫히지 않게</summary>
    private void UpdateRoomLocked()
    {
        var backlog = (long)_outBuf.Length + _unacked;
        if (_closed || _failed || !_visible || backlog < HighWater) _room.Set();
        else if (backlog > HighWater * 2L) _room.Reset();
    }

    /// <summary>
    /// 터미널에 출력 (어느 스레드에서 불러도 됨).
    /// 출력이 쏟아질 때 조각마다 화면으로 보내지 않도록, UI 스레드가 처리할 때까지 들어온 출력을 묶어서 한 번에 보낸다.
    /// </summary>
    /// <summary>StringBuilder 에서 앞쪽을 잘라 keep 글자만 남길 위치 (LOH 문자열 복사 없이 직접 인덱싱)</summary>
    internal static int PendingCut(System.Text.StringBuilder sb, int keep)
    {
        var cut = sb.Length - keep;
        if (cut <= 0) return 0;
        var limit = Math.Min(sb.Length, cut + 4096);
        for (var i = cut; i < limit; i++)
            if (sb[i] == '\n') return i + 1;
        if (cut < sb.Length && char.IsLowSurrogate(sb[cut])) cut++;
        return cut;
    }

    public void Write(string text)
    {
        if (text.Length == 0 || _closed) return;
        lock (_outLock)
        {
            _outBuf.Append(text);
            if (_outBuf.Length > HeldMax)
            {
                // 화면이 한참 뒤처짐 — 앞부분은 어차피 스크롤백(1만 줄) 밖으로 밀려날 분량이라 버린다 (메모리 상한)
                var cut = PendingCut(_outBuf, HeldMax / 4 * 3);
                _outBuf.Remove(0, cut).Insert(0, "\x1b[0m");
            }
            UpdateRoomLocked();
            if (_flushQueued || _throttled) return;   // 멈춘 동안은 ack 가 이어서 보낸다
            _flushQueued = true;
        }
        Dispatcher.BeginInvoke(FlushOutput, System.Windows.Threading.DispatcherPriority.Background);
    }

    internal bool HasUnrenderedOutput
    {
        get { lock (_outLock) return _outBuf.Length > 0 || _unacked > 0; }
    }

    internal void FlushIfUnthrottled()
    {
        bool canFlush;
        lock (_outLock) canFlush = !_throttled && _outBuf.Length > 0;
        if (canFlush) FlushOutput();
    }

    private void FlushOutput()
    {
        if (_closed)
        {
            // 닫힌 뒤 늦게 온 flush — 모아 둔 출력은 버린다 (닫힌 탭이 잠시라도 MB 단위 버퍼를 들고 있지 않게)
            lock (_outLock) { _outBuf.Clear(); _flushQueued = false; }
            return;
        }
        if (!IsReady)
        {
            string text;
            lock (_outLock)
            {
                text = _outBuf.ToString();
                _outBuf.Clear();
                _flushQueued = false;
                UpdateRoomLocked();
            }
            if (text.Length == 0) return;
            // 탭이 아직 한 번도 보이지 않아 터미널이 준비 전 — 모아 뒀다가 준비되면 출력 (최대 2MB)
            _pending.Append(text);
            if (_pending.Length > PendingMax)
            {
                // 한도의 3/4 까지 줄여 출력이 계속 쏟아질 때 조각마다 2MB 를 복사하지 않게
                var cut = PendingCut(_pending, PendingMax / 4 * 3);
                // 잘린 앞부분이 켜 둔 색·속성이 남지 않게 초기화부터
                _pending.Remove(0, cut).Insert(0, "\x1b[0m");
            }
            return;
        }
        // 화면이 따라오는 만큼만 보낸다. 보낼 분량은 _outBuf 에서 조각(ChunkMax)째로 바로 떼어 내고 앞부분은 한 번만 Remove 한다
        // (큰 _outBuf 앞부분을 조각마다 Remove 하면 남은 MB 를 매번 복사한다 — CPU. 보낼 분량 전체를 문자열 하나로 만들면
        // 256K~2M 글자가 큰 객체 힙(LOH)에 생겨 출력이 쏟아질 때 gen2 GC 가 잦아진다)
        var parts = new System.Collections.Generic.List<string>();
        while (true)
        {
            parts.Clear();
            lock (_outLock)
            {
                _flushQueued = false;
                if (_outBuf.Length == 0) { _throttled = false; UpdateRoomLocked(); return; }
                // 숨은 탭은 한도가 크다 — 숨은 페이지는 그리기 응답이 느려 보이는 탭 기준이면 로컬 탭의 빌드 출력 등이 숨어 있는 동안 막힌다
                var budget = SendBudget(_unacked, _visible);
                if (budget == 0) { _throttled = true; UpdateRoomLocked(); return; }
                var n = ChunkLength(_outBuf, Math.Max(budget, ChunkMax));
                for (var pos = 0; pos < n;)
                {
                    var len = ChunkLength(_outBuf, pos, n - pos, ChunkMax);
                    parts.Add(_outBuf.ToString(pos, len));
                    pos += len;
                }
                _outBuf.Remove(0, n);
                _unacked += n;
                UpdateRoomLocked();
            }
            for (var i = 0; i < parts.Count; i++)
            {
                if (!PostOut(parts[i]))
                {
                    // 보내지 못함(닫힘 등) — 남은 분량은 그리기 응답이 오지 않으므로 세지 않는다
                    var left = 0;
                    for (var j = i; j < parts.Count; j++) left += parts[j].Length;
                    lock (_outLock) { _unacked = Math.Max(0, _unacked - left); UpdateRoomLocked(); }
                    return;
                }
            }
        }
    }

    /// <summary>text 의 pos 부터 최대 max 글자를 떼어 낼 길이. 서로게이트 쌍 가운데서 자르지 않는다</summary>
    internal static int SliceLength(string text, int pos, int max)
    {
        var n = Math.Min(max, text.Length - pos);
        if (n > 1 && pos + n < text.Length && char.IsHighSurrogate(text[pos + n - 1])) n--;
        return n;
    }

    /// <summary>페이지가 출력 조각을 다 그렸다 (UI 스레드)</summary>
    private void OnAck(int n)
    {
        bool resume;
        lock (_outLock)
        {
            _unacked = Math.Max(0, _unacked - n);
            resume = _throttled && _unacked < LowWater;
            if (resume) { _throttled = false; _flushQueued = true; }
            UpdateRoomLocked();
        }
        if (resume) FlushOutput();
    }

    /// <summary>페이지를 새로 불러옴(처음·렌더러 복구) — 그리기 응답을 기다리던 수는 버린다</summary>
    private void ResetFlow()
    {
        ClearPendingBpPaste();
        ResetThrottle(clearUnacked: true);
    }

    /// <summary>멈춰 둔 출력을 다시 보내기 시작한다 (보임 상태 변경·페이지 새로 불러옴)</summary>
    private void ResetThrottle(bool clearUnacked = false)
    {
        bool flush;
        lock (_outLock)
        {
            if (clearUnacked) _unacked = 0;
            flush = _throttled || (_outBuf.Length > 0 && !_flushQueued);
            _throttled = false;
            if (flush) _flushQueued = true;
            UpdateRoomLocked();
        }
        if (flush) Dispatcher.BeginInvoke(FlushOutput, System.Windows.Threading.DispatcherPriority.Background);
    }

    private bool PostOut(string text)
    {
        if (_closed || _web.CoreWebView2 == null) return false;
        try
        {
            _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { t = "out", d = text }));
            return true;
        }
        catch { return false; }
    }

    private const int PendingMax = 2_000_000;

    /// <summary>안내 문구 한 줄 (ANSI 색 코드: 90 회색, 31 빨강, 33 노랑). 서버가 보낸 배너·오류 문구도 오므로 제어 문자는 뺀다</summary>
    public void Info(string text, string color = "90") => Write($"\x1b[{color}m{SanitizeInfo(text)}\x1b[0m\r\n");

    public void FocusTerminal()
    {
        if (_closed) return;
        _web.Focus();
        Post(new { t = "focus" });
    }

    private const int MaxCsiParam = 10000;
    private const int MaxCursorCol = 4096;
    private const int MaxLineCells = 65_536;
    private const int MaxCsiParams = 32;
    private const int MaxCsiSubParams = 32;

    private enum VtState : byte
    {
        Ground,
        Esc,
        EscInter,
        CsiEntry,
        CsiParam,
        CsiInter,
        CsiIgnore,
        Osc,
        DcsEntry,
        DcsParam,
        DcsInter,
        DcsIgnore,
        DcsPass,
        SosPmApc
    }

    private struct VtScanner
    {
        public bool Hidden;
        public bool SavedHidden;
        public bool AltSavedHidden;
        public bool InAlt;
        public readonly bool UntrustedPending => _untrustedPending || _awaitingFullClear;
        public readonly int NewlineCount => _newlineCount;

        private readonly bool _trackLines;
        private readonly int _maxLines;
        private readonly int _startTrackNewline;
        private readonly int _wrapCols;
        private VtState _state;
        private readonly int[] _params;
        private readonly bool[] _hasSub;
        private int _paramCount;
        private bool _paramOverflow;
        private int _subCount;
        private bool _inSub;
        private char _csiPrefix;
        private char _csiInter;
        private bool _hasCsiInter;
        private int _csiInterCount;
        private char _escInter;
        private bool _hasEscInter;
        private int _escInterCount;
        private bool _pendingHighSurrogate;
        private char _highSurrogate;
        private int _pos;
        private int _altPos;
        private int _savedPos;
        private int _altSavedPos;
        private int _savedNewlineCount;
        private int _altSavedNewlineCount;
        private int _clearSeq;
        private int _savedClearSeq;
        private int _altSavedClearSeq;
        private bool _screenBlank;
        private bool _awaitingFullClear;
        private bool _lineHasNonAscii1Cell;
        private bool _lineWrappedRisk;
        private bool _crOverwriteRisk;
        private bool _bareLfColOffset;
        private bool _maxColClamped;
        private bool _noWrap;
        private bool _insertMode;
        private int _nonAsciiCharsetMask;
        private int _gl;
        private bool _activeCharsetNonAscii;
        private bool _savedCharsetNonAscii;
        private bool _altSavedCharsetNonAscii;
        private bool _protectedAttr;
        private bool _untrustedPending;
        private int _newlineCount;
        private int _lineLen;
        private readonly System.Collections.Generic.List<System.Text.Rune>? _cur;
        private bool _curTruncated;
        private string[]? _lines;
        private int _lineHead;
        private int _lineCount;

        private int ActivePos
        {
            readonly get => InAlt ? _altPos : _pos;
            set { if (InAlt) _altPos = value; else _pos = value; }
        }

        private readonly bool TrackingCurrentLine => _trackLines && _cur != null && _newlineCount >= _startTrackNewline;

        public VtScanner(bool trackLines, int maxLines = 1, bool hidden = false, bool savedHidden = false, bool altSavedHidden = false, bool inAlt = false, int startTrackNewline = 0, int cols = 80)
        {
            Hidden = hidden;
            SavedHidden = savedHidden;
            AltSavedHidden = altSavedHidden;
            InAlt = inAlt;
            _trackLines = trackLines;
            _maxLines = Math.Max(1, maxLines);
            _startTrackNewline = Math.Max(0, startTrackNewline);
            _wrapCols = Math.Clamp(cols, 1, MaxCursorCol);
            _state = VtState.Ground;
            _params = new int[MaxCsiParams];
            _hasSub = new bool[MaxCsiParams];
            _params[0] = -1;
            _paramCount = 0;
            _paramOverflow = false;
            _subCount = 0;
            _inSub = false;
            _csiPrefix = '\0';
            _csiInter = '\0';
            _hasCsiInter = false;
            _csiInterCount = 0;
            _escInter = '\0';
            _hasEscInter = false;
            _escInterCount = 0;
            _pendingHighSurrogate = false;
            _highSurrogate = '\0';
            _pos = 0;
            _altPos = 0;
            _savedPos = 0;
            _altSavedPos = 0;
            _savedNewlineCount = 0;
            _altSavedNewlineCount = 0;
            _clearSeq = 0;
            _savedClearSeq = 0;
            _altSavedClearSeq = 0;
            _screenBlank = true;
            _awaitingFullClear = false;
            _lineHasNonAscii1Cell = false;
            _lineWrappedRisk = false;
            _crOverwriteRisk = false;
            _bareLfColOffset = false;
            _maxColClamped = false;
            _noWrap = false;
            _insertMode = false;
            _nonAsciiCharsetMask = 0;
            _gl = 0;
            _activeCharsetNonAscii = false;
            _savedCharsetNonAscii = false;
            _altSavedCharsetNonAscii = false;
            _protectedAttr = false;
            _untrustedPending = false;
            _newlineCount = 0;
            _lineLen = 0;
            _cur = trackLines ? new System.Collections.Generic.List<System.Text.Rune>(128) : null;
            _curTruncated = false;
            _lines = null;
            _lineHead = 0;
            _lineCount = 0;
        }

        private void ConsumeAwaitingFullClear()
        {
            if (_awaitingFullClear && !InAlt)
            {
                _untrustedPending = true;
                _awaitingFullClear = false;
            }
        }

        private void MarkBackwardRisk()
        {
            if (!InAlt && (_lineHasNonAscii1Cell || _lineWrappedRisk))
                _untrustedPending = true;
        }

        private void ConsumeCrOverwriteRisk()
        {
            if (_crOverwriteRisk && !InAlt)
            {
                _untrustedPending = true;
                _crOverwriteRisk = false;
            }
        }

        private void SaveCursor()
        {
            if (InAlt)
            {
                AltSavedHidden = Hidden;
                _altSavedPos = _altPos;
                _altSavedNewlineCount = _newlineCount;
                _altSavedClearSeq = _clearSeq;
                _altSavedCharsetNonAscii = _activeCharsetNonAscii || (_nonAsciiCharsetMask & (1 << _gl)) != 0;
            }
            else
            {
                SavedHidden = Hidden;
                _savedPos = _pos;
                _savedNewlineCount = _newlineCount;
                _savedClearSeq = _clearSeq;
                _savedCharsetNonAscii = _activeCharsetNonAscii || (_nonAsciiCharsetMask & (1 << _gl)) != 0;
            }
        }

        private void RestoreCursor()
        {
            if (InAlt)
            {
                Hidden = AltSavedHidden;
                _altPos = _altSavedPos;
                _activeCharsetNonAscii = _altSavedCharsetNonAscii;
                if (_altSavedCharsetNonAscii) _untrustedPending = true;
                return;
            }
            ConsumeCrOverwriteRisk();
            MarkBackwardRisk();
            if (_newlineCount != _savedNewlineCount || _clearSeq != _savedClearSeq)
                _untrustedPending = true;
            Hidden = SavedHidden;
            _pos = _savedPos;
            _activeCharsetNonAscii = _savedCharsetNonAscii;
            if (_activeCharsetNonAscii)
                _untrustedPending = true;
        }

        private void ResetSeq()
        {
            _paramCount = 0;
            _paramOverflow = false;
            _params[0] = -1;
            _hasSub[0] = false;
            _subCount = 0;
            _inSub = false;
            _csiPrefix = '\0';
            _csiInter = '\0';
            _hasCsiInter = false;
            _csiInterCount = 0;
            _escInter = '\0';
            _hasEscInter = false;
            _escInterCount = 0;
        }

        private void PushCsiParamChar(int c)
        {
            if (c == ';')
            {
                _inSub = false;
                if (_paramCount < MaxCsiParams - 1)
                {
                    _paramCount++;
                    _params[_paramCount] = -1;
                    _hasSub[_paramCount] = false;
                }
                else
                {
                    _paramOverflow = true;
                }
            }
            else if (c == ':')
            {
                _inSub = true;
                if (_subCount < MaxCsiSubParams)
                {
                    _subCount++;
                    if (!_paramOverflow) _hasSub[_paramCount] = true;
                }
            }
            else if (c is >= '0' and <= '9' && !_inSub && !_paramOverflow)
            {
                var prev = _params[_paramCount];
                var digit = c - '0';
                if (prev < 0) _params[_paramCount] = digit;
                else _params[_paramCount] = prev >= MaxCsiParam ? MaxCsiParam : Math.Min(MaxCsiParam, prev * 10 + digit);
            }
        }

        private void WriteRune(System.Text.Rune rune)
        {
            if (InAlt)
            {
                _altPos = Math.Min(MaxLineCells, _altPos + 1);
                return;
            }
            ConsumeAwaitingFullClear();
            ConsumeCrOverwriteRisk();
            _screenBlank = false;
            var effLen = Math.Max(_pos, _lineLen);
            var nonAscii = rune.Value is < 0x20 or > 0x7E;
            var hasNonAscii = _lineHasNonAscii1Cell || nonAscii;
            if (_insertMode || _protectedAttr || _activeCharsetNonAscii || (_nonAsciiCharsetMask & (1 << _gl)) != 0 || _bareLfColOffset || _maxColClamped)
                _untrustedPending = true;
            if (_noWrap && (_lineWrappedRisk || ((_lineHasNonAscii1Cell ? effLen * 2 : effLen) + (nonAscii ? 1 : 0)) >= _wrapCols))
                _untrustedPending = true;
            if (_pos < _lineLen && hasNonAscii)
                _untrustedPending = true;
            if (nonAscii)
                _lineHasNonAscii1Cell = true;
            if (_pos >= MaxLineCells)
            {
                _lineLen = MaxLineCells;
                if ((_lineHasNonAscii1Cell ? _lineLen * 2 : _lineLen) >= _wrapCols) _lineWrappedRisk = true;
                if (TrackingCurrentLine)
                {
                    _cur!.Clear();
                    _curTruncated = true;
                }
                return;
            }
            if (_pos + 1 > _lineLen)
                _lineLen = _pos + 1;
            if ((_lineHasNonAscii1Cell ? _lineLen * 2 : _lineLen) >= _wrapCols) _lineWrappedRisk = true;
            if (!TrackingCurrentLine || _curTruncated)
            {
                _pos++;
                return;
            }
            var outRune = Hidden ? new System.Text.Rune(' ') : rune;
            var space = new System.Text.Rune(' ');
            while (_cur!.Count < _pos) _cur.Add(space);
            if (_pos < _cur.Count) _cur[_pos] = outRune;
            else _cur.Add(outRune);
            _pos++;
        }

        private void ClearStoredLines()
        {
            _lineHead = 0;
            _lineCount = 0;
        }

        private void ClearAllLines(bool resetPos)
        {
            var keepColDesyncRisk = !InAlt && !resetPos && !_awaitingFullClear && (_lineWrappedRisk || _bareLfColOffset || (_lineHasNonAscii1Cell && _pos > 0));
            ClearStoredLines();
            if (_cur != null) _cur.Clear();
            _curTruncated = false;
            _lineLen = 0;
            _lineHasNonAscii1Cell = false;
            _lineWrappedRisk = keepColDesyncRisk;
            _crOverwriteRisk = false;
            _maxColClamped = false;
            _screenBlank = true;
            _awaitingFullClear = false;
            _clearSeq++;
            if (resetPos)
            {
                _pos = 0;
                _bareLfColOffset = false;
            }
        }

        private void NewLine()
        {
            if (InAlt)
            {
                _altPos = 0;
                return;
            }
            if (_pos > 0) _bareLfColOffset = true;
            ConsumeAwaitingFullClear();
            _screenBlank = false;
            if (TrackingCurrentLine)
            {
                if (_maxLines > 1)
                {
                    var cap = _maxLines - 1;
                    _lines ??= new string[cap];
                    var text = CurLineToString();
                    if (_lineCount < cap)
                    {
                        _lines[(_lineHead + _lineCount) % cap] = text;
                        _lineCount++;
                    }
                    else
                    {
                        _lines[_lineHead] = text;
                        _lineHead = (_lineHead + 1) % cap;
                    }
                }
                _cur!.Clear();
                _curTruncated = false;
            }
            _newlineCount++;
            _lineLen = 0;
            _lineHasNonAscii1Cell = false;
            _lineWrappedRisk = _bareLfColOffset;
            _crOverwriteRisk = false;
            _maxColClamped = false;
            _pos = 0;
        }

        private void HandleMotionC0(char c)
        {
            if (!InAlt) ConsumeAwaitingFullClear();
            switch (c)
            {
                case '\r':
                    if (!InAlt)
                    {
                        if (_lineHasNonAscii1Cell || _lineWrappedRisk)
                            _crOverwriteRisk = true;
                        _bareLfColOffset = false;
                        _maxColClamped = false;
                    }
                    ActivePos = 0;
                    break;
                case '\b':
                    ConsumeCrOverwriteRisk();
                    MarkBackwardRisk();
                    if (ActivePos > 0) ActivePos--;
                    break;
                case '\t':
                {
                    ConsumeCrOverwriteRisk();
                    var pos = ActivePos;
                    if (InAlt)
                    {
                        ActivePos = Math.Max(pos, Math.Min(MaxCursorCol, (pos / 8 + 1) * 8));
                        break;
                    }
                    if (_lineHasNonAscii1Cell || _bareLfColOffset)
                    {
                        _untrustedPending = true;
                        break;
                    }
                    var rowStart = pos < _wrapCols ? 0 : ((pos - 1) / _wrapCols) * _wrapCols;
                    var col = pos - rowStart;
                    if (col >= _wrapCols)
                    {
                        _lineWrappedRisk = true;
                        break;
                    }
                    var nextCol = (col / 8 + 1) * 8;
                    if (nextCol >= _wrapCols)
                    {
                        _lineWrappedRisk = true;
                        nextCol = Math.Max(0, _wrapCols - 1);
                    }
                    var rawTarget = rowStart + nextCol;
                    if (rawTarget > MaxCursorCol) _maxColClamped = true;
                    ActivePos = Math.Max(pos, Math.Min(MaxCursorCol, rawTarget));
                    break;
                }
                case '\n':
                case '\v':
                case '\f':
                    NewLine();
                    break;
            }
        }

        private void DispatchSgr(int count)
        {
            if (count == 1 && _params[0] < 0 && !_hasSub[0])
            {
                Hidden = false;
                return;
            }
            var skip = 0;
            var prevVal = -1;
            for (var k = 0; k < count; k++)
            {
                var code = _params[k] >= 0 ? _params[k] : 0;
                var hasSub = _hasSub[k];
                if (skip > 0)
                {
                    skip = hasSub ? 0 : skip - 1;
                }
                else if (prevVal is 38 or 48 or 58)
                {
                    prevVal = -1;
                    if (hasSub) skip = 0;
                    else skip = code == 5 ? 1 : code == 2 ? 3 : code == 0 ? 5 : 4;
                }
                else
                {
                    if (code is 0 or 28) Hidden = false;
                    else if (code == 8) Hidden = true;
                    prevVal = !hasSub && code is 38 or 48 or 58 ? code : -1;
                }
            }
        }

        private void DispatchDecPrivateModes(int count, bool set)
        {
            for (var k = 0; k < count; k++)
            {
                var val = _params[k];
                if (val < 0) continue;
                if (val == 2)
                {
                    _untrustedPending = true;
                    continue;
                }
                if (val == 6 && !InAlt)
                {
                    _untrustedPending = true;
                    continue;
                }
                if (set)
                {
                    if (val == 7)
                    {
                        _noWrap = false;
                    }
                    else if (val == 1048)
                    {
                        SaveCursor();
                    }
                    else if (val == 1049)
                    {
                        SaveCursor();
                        _altPos = _pos;
                        InAlt = true;
                    }
                    else if (val is 47 or 1047)
                    {
                        _altPos = _pos;
                        InAlt = true;
                    }
                }
                else
                {
                    if (val == 7)
                    {
                        _noWrap = true;
                    }
                    else if (val == 1048)
                    {
                        RestoreCursor();
                    }
                    else if (val == 1049)
                    {
                        if (_activeCharsetNonAscii) _untrustedPending = true;
                        InAlt = false;
                        RestoreCursor();
                    }
                    else if (val is 47 or 1047)
                    {
                        if (InAlt) _untrustedPending = true;
                        InAlt = false;
                    }
                }
            }
        }

        private void DispatchCsi(int cmd)
        {
            var count = _paramOverflow ? MaxCsiParams : _paramCount + 1;
            var isEd2 = !_hasCsiInter && cmd == 'J' && _csiPrefix is '\0' or '?' && (_params[0] >= 0 ? _params[0] : 0) == 2;
            if (!isEd2 && !InAlt) ConsumeAwaitingFullClear();

            if (!_hasCsiInter)
            {
                if (_csiPrefix == '\0')
                {
                    if (cmd == 'm') { DispatchSgr(count); return; }
                    if (cmd == 's') { SaveCursor(); return; }
                    if (cmd == 'u') { RestoreCursor(); return; }
                    if (cmd is 'G' or '`')
                    {
                        var n = _params[0] >= 0 ? _params[0] : 1;
                        var target = Math.Min(Math.Max(MaxCursorCol, _lineLen), Math.Max(1, n) - 1);
                        if (!InAlt)
                        {
                            ConsumeCrOverwriteRisk();
                            MarkBackwardRisk();
                            if (target >= _wrapCols)
                            {
                                _lineWrappedRisk = true;
                                target = Math.Max(0, _wrapCols - 1);
                            }
                            if (target == 0) _bareLfColOffset = false;
                        }
                        ActivePos = target;
                        return;
                    }
                    if (cmd == 'D')
                    {
                        var n = _params[0] >= 0 ? _params[0] : 1;
                        ConsumeCrOverwriteRisk();
                        MarkBackwardRisk();
                        ActivePos = Math.Max(0, ActivePos - Math.Max(1, n));
                        return;
                    }
                    if (cmd == 'C')
                    {
                        var n = _params[0] >= 0 ? _params[0] : 1;
                        ConsumeCrOverwriteRisk();
                        var pos = ActivePos;
                        if (InAlt)
                        {
                            ActivePos = Math.Max(pos, Math.Min(MaxCursorCol, pos + Math.Max(1, n)));
                            return;
                        }
                        var rowStart = pos < _wrapCols ? 0 : ((pos - 1) / _wrapCols) * _wrapCols;
                        var col = pos - rowStart;
                        if (_lineHasNonAscii1Cell || _bareLfColOffset || col >= _wrapCols)
                        {
                            _untrustedPending = true;
                            return;
                        }
                        var nextCol = col + Math.Max(1, n);
                        if (nextCol >= _wrapCols)
                        {
                            _lineWrappedRisk = true;
                            nextCol = Math.Max(0, _wrapCols - 1);
                        }
                        var rawTarget = rowStart + nextCol;
                        if (rawTarget > MaxCursorCol) _maxColClamped = true;
                        ActivePos = Math.Max(pos, Math.Min(MaxCursorCol, rawTarget));
                        return;
                    }
                    if (cmd is 'H' or 'f')
                    {
                        var row = _params[0] >= 0 ? Math.Max(1, _params[0]) : 1;
                        var col = count >= 2 && _params[1] >= 0 ? Math.Max(1, _params[1]) : 1;
                        if (!InAlt)
                        {
                            if (row > 1)
                            {
                                _untrustedPending = true;
                                return;
                            }
                            if (!_screenBlank && (_newlineCount > 0 || _lineHasNonAscii1Cell || _lineWrappedRisk))
                            {
                                if (col == 1)
                                {
                                    _awaitingFullClear = true;
                                    _pos = 0;
                                    _bareLfColOffset = false;
                                    return;
                                }
                                _untrustedPending = true;
                                return;
                            }
                        }
                        var target = Math.Min(Math.Max(MaxCursorCol, _lineLen), col - 1);
                        if (!InAlt)
                        {
                            ConsumeCrOverwriteRisk();
                            MarkBackwardRisk();
                            if (target >= _wrapCols)
                            {
                                _lineWrappedRisk = true;
                                target = Math.Max(0, _wrapCols - 1);
                            }
                            if (target == 0) _bareLfColOffset = false;
                        }
                        ActivePos = target;
                        return;
                    }
                    if (cmd == 'h')
                    {
                        for (var k = 0; k < count; k++)
                        {
                            if (_params[k] == 4)
                            {
                                _insertMode = true;
                                if (!InAlt) _untrustedPending = true;
                            }
                            else if (_params[k] == 20)
                            {
                                _untrustedPending = true;
                            }
                        }
                        return;
                    }
                    if (cmd == 'l')
                    {
                        for (var k = 0; k < count; k++)
                        {
                            if (_params[k] == 4)
                                _insertMode = false;
                            else if (_params[k] == 20)
                                _untrustedPending = true;
                        }
                        return;
                    }
                    if (!InAlt)
                    {
                        if (cmd is '@' or 'a' or 'I' or 'Z' or 'b' or 'g'
                            or 'A' or 'B' or 'E' or 'F' or 'd' or 'e' or 'L' or 'M' or 'S' or 'T' or 'r')
                        {
                            _untrustedPending = true;
                            return;
                        }
                    }
                }
                else if (_csiPrefix == '?' && cmd is 'h' or 'l')
                {
                    DispatchDecPrivateModes(count, cmd == 'h');
                    return;
                }

                if (InAlt) return;

                if (cmd == 'K' && _csiPrefix is '\0' or '?')
                {
                    var p = _params[0] >= 0 ? _params[0] : 0;
                    if (p == 0)
                    {
                        ConsumeCrOverwriteRisk();
                        if (_pos < _lineLen) _lineLen = _pos;
                        if (TrackingCurrentLine && _pos < _cur!.Count) _cur.RemoveRange(_pos, _cur.Count - _pos);
                    }
                    else if (p == 1)
                    {
                        ConsumeCrOverwriteRisk();
                        MarkBackwardRisk();
                        if (TrackingCurrentLine)
                        {
                            var end = Math.Min(_pos + 1, _cur!.Count);
                            var space = new System.Text.Rune(' ');
                            for (var k = 0; k < end; k++) _cur[k] = space;
                        }
                    }
                    else if (p == 2)
                    {
                        if (_lineWrappedRisk || _crOverwriteRisk)
                            MarkBackwardRisk();
                        ConsumeCrOverwriteRisk();
                        _lineWrappedRisk = (_lineHasNonAscii1Cell && _pos > 0) || _bareLfColOffset;
                        _maxColClamped = false;
                        _lineLen = 0;
                        _lineHasNonAscii1Cell = false;
                        if (TrackingCurrentLine)
                        {
                            _cur!.Clear();
                            _curTruncated = false;
                        }
                    }
                }
                else if (cmd == 'J' && _csiPrefix is '\0' or '?')
                {
                    var p = _params[0] >= 0 ? _params[0] : 0;
                    if (p == 0)
                    {
                        ConsumeCrOverwriteRisk();
                        if (_pos < _lineLen) _lineLen = _pos;
                        if (TrackingCurrentLine && _pos < _cur!.Count) _cur.RemoveRange(_pos, _cur.Count - _pos);
                    }
                    else if (p == 1)
                    {
                        ConsumeCrOverwriteRisk();
                        MarkBackwardRisk();
                        if (TrackingCurrentLine)
                        {
                            ClearStoredLines();
                            var end = Math.Min(_pos + 1, _cur!.Count);
                            var space = new System.Text.Rune(' ');
                            for (var k = 0; k < end; k++) _cur[k] = space;
                        }
                    }
                    else if (p == 2)
                    {
                        ClearAllLines(resetPos: false);
                    }
                }
                else if (_csiPrefix == '\0')
                {
                    if (cmd == 'P')
                    {
                        ConsumeCrOverwriteRisk();
                        MarkBackwardRisk();
                        var n = _params[0] >= 0 ? _params[0] : 1;
                        if (_pos < _lineLen) _lineLen = Math.Max(_pos, _lineLen - Math.Max(1, n));
                        if (TrackingCurrentLine && _pos < _cur!.Count)
                            _cur.RemoveRange(_pos, Math.Min(Math.Max(1, n), _cur.Count - _pos));
                    }
                    else if (cmd == 'X')
                    {
                        ConsumeCrOverwriteRisk();
                        MarkBackwardRisk();
                        var n = _params[0] >= 0 ? _params[0] : 1;
                        if (TrackingCurrentLine && _pos < _cur!.Count)
                        {
                            var end = Math.Min(_cur.Count, _pos + Math.Max(1, n));
                            var space = new System.Text.Rune(' ');
                            for (var k = _pos; k < end; k++) _cur[k] = space;
                        }
                    }
                }
            }
            else if (_csiInterCount == 1 && _csiPrefix == '\0')
            {
                if (_csiInter == '!' && cmd == 'p')
                {
                    Hidden = false;
                    _noWrap = false;
                    _insertMode = false;
                    _nonAsciiCharsetMask = 0;
                    _gl = 0;
                    _activeCharsetNonAscii = false;
                    _protectedAttr = false;
                    if (InAlt)
                    {
                        AltSavedHidden = false;
                        _altSavedPos = 0;
                        _altSavedNewlineCount = _newlineCount;
                        _altSavedClearSeq = _clearSeq;
                        _altSavedCharsetNonAscii = false;
                    }
                    else
                    {
                        SavedHidden = false;
                        _savedPos = 0;
                        _savedNewlineCount = _newlineCount == 0 && !_lineWrappedRisk ? 0 : -1;
                        _savedClearSeq = _clearSeq;
                        _savedCharsetNonAscii = false;
                    }
                }
                else if (_csiInter == '"' && cmd == 'q')
                {
                    var p = _params[0] >= 0 ? _params[0] : 0;
                    if (p == 1) _protectedAttr = true;
                    else if (p is 0 or 2) _protectedAttr = false;
                    if (!InAlt) _untrustedPending = true;
                }
                else if (!InAlt && _csiInter == ' ' && cmd is '@' or 'A')
                {
                    _untrustedPending = true;
                }
                else if (!InAlt && _csiInter == '\'' && cmd is '}' or '~')
                {
                    _untrustedPending = true;
                }
            }
        }

        public void Feed(ReadOnlySpan<char> span)
        {
            for (var i = 0; i < span.Length; i++)
            {
                var c = span[i];
                if (c == '\uFEFF') continue;
                if (_pendingHighSurrogate)
                {
                    _pendingHighSurrogate = false;
                    if (char.IsLowSurrogate(c))
                    {
                        FeedCodePoint(char.ConvertToUtf32(_highSurrogate, c));
                        continue;
                    }
                    FeedCodePoint(_highSurrogate);
                }
                if (char.IsHighSurrogate(c))
                {
                    _pendingHighSurrogate = true;
                    _highSurrogate = c;
                    continue;
                }
                FeedCodePoint(c);
            }
        }

        private void FeedCodePoint(int cp)
        {
            // Global VT500 transitions (every state)
            if (cp == 0x1B)
            {
                ResetSeq();
                _state = VtState.Esc;
                return;
            }
            if (cp is 0x18 or 0x1A)
            {
                ResetSeq();
                _state = VtState.Ground;
                return;
            }
            if (cp is >= 0x80 and <= 0x9F)
            {
                if (cp == 0x84) { if (!InAlt) ConsumeAwaitingFullClear(); NewLine(); _state = VtState.Ground; }
                else if (cp == 0x85) { if (!InAlt) { ConsumeAwaitingFullClear(); _bareLfColOffset = false; } ActivePos = 0; NewLine(); _state = VtState.Ground; }
                else if (cp is 0x88 or 0x8D or 0x8E or 0x8F) { if (!InAlt) _untrustedPending = true; _state = VtState.Ground; }
                else if (cp == 0x90) { ResetSeq(); _state = VtState.DcsEntry; }
                else if (cp == 0x9B) { ResetSeq(); _state = VtState.CsiEntry; }
                else if (cp == 0x9D) { _state = VtState.Osc; }
                else if (cp is 0x98 or 0x9E or 0x9F) { _state = VtState.SosPmApc; }
                else { _state = VtState.Ground; }
                return;
            }
            if (cp == 0x7F) return;

            if (cp < 0x20)
            {
                if (_state == VtState.Osc)
                {
                    if (cp == 0x07) _state = VtState.Ground;
                    return;
                }
                if (_state is VtState.DcsEntry or VtState.DcsParam or VtState.DcsInter or VtState.DcsIgnore or VtState.DcsPass or VtState.SosPmApc)
                    return;
                if (cp == 0x0E)
                {
                    _gl = 1;
                    _activeCharsetNonAscii = (_nonAsciiCharsetMask & 2) != 0;
                    if (!InAlt) _untrustedPending = true;
                    return;
                }
                if (cp == 0x0F)
                {
                    _gl = 0;
                    _activeCharsetNonAscii = (_nonAsciiCharsetMask & 1) != 0;
                    if (!InAlt && _activeCharsetNonAscii) _untrustedPending = true;
                    return;
                }
                if (cp is '\b' or '\t' or '\n' or '\v' or '\f' or '\r')
                    HandleMotionC0((char)cp);
                return;
            }

            switch (_state)
            {
                case VtState.Ground:
                    WriteRune(System.Text.Rune.TryCreate(cp, out var r) ? r : System.Text.Rune.ReplacementChar);
                    return;

                case VtState.Esc:
                    if (cp is >= ' ' and <= '/')
                    {
                        _escInter = (char)cp;
                        _hasEscInter = true;
                        _escInterCount = 1;
                        _state = VtState.EscInter;
                    }
                    else if (cp == '[') { ResetSeq(); _state = VtState.CsiEntry; }
                    else if (cp == ']') { _state = VtState.Osc; }
                    else if (cp == 'P') { ResetSeq(); _state = VtState.DcsEntry; }
                    else if (cp is 'X' or '^' or '_') { _state = VtState.SosPmApc; }
                    else if (cp == '7')
                    {
                        if (!InAlt) ConsumeAwaitingFullClear();
                        SaveCursor();
                        _state = VtState.Ground;
                    }
                    else if (cp == '8')
                    {
                        if (!InAlt) ConsumeAwaitingFullClear();
                        RestoreCursor();
                        _state = VtState.Ground;
                    }
                    else if (cp == 'c')
                    {
                        Hidden = false;
                        SavedHidden = false;
                        AltSavedHidden = false;
                        InAlt = false;
                        _pos = 0;
                        _altPos = 0;
                        _savedPos = 0;
                        _altSavedPos = 0;
                        _noWrap = false;
                        _insertMode = false;
                        _nonAsciiCharsetMask = 0;
                        _gl = 0;
                        _activeCharsetNonAscii = false;
                        _savedCharsetNonAscii = false;
                        _altSavedCharsetNonAscii = false;
                        _protectedAttr = false;
                        _maxColClamped = false;
                        _untrustedPending = false;
                        ClearAllLines(resetPos: true);
                        _savedNewlineCount = _newlineCount;
                        _altSavedNewlineCount = _newlineCount;
                        _savedClearSeq = _clearSeq;
                        _altSavedClearSeq = _clearSeq;
                        _state = VtState.Ground;
                    }
                    else if (cp == 'D')
                    {
                        if (!InAlt) ConsumeAwaitingFullClear();
                        NewLine();
                        _state = VtState.Ground;
                    }
                    else if (cp == 'E')
                    {
                        if (!InAlt) { ConsumeAwaitingFullClear(); _bareLfColOffset = false; }
                        ActivePos = 0;
                        NewLine();
                        _state = VtState.Ground;
                    }
                    else if (cp is 'N' or 'O')
                    {
                        _untrustedPending = true;
                        _state = VtState.Ground;
                    }
                    else if (cp is 'H' or 'M' or 'n' or 'o' or '|' or '}' or '~')
                    {
                        if (cp == '~') _gl = 1;
                        else if (cp is 'n' or '}') _gl = 2;
                        else if (cp is 'o' or '|') _gl = 3;
                        if (!InAlt) _untrustedPending = true;
                        _state = VtState.Ground;
                    }
                    else if (cp is >= '0' and <= '~')
                    {
                        _state = VtState.Ground;
                    }
                    else if (cp >= 0xA0)
                    {
                        _state = VtState.Ground;
                    }
                    return;

                case VtState.EscInter:
                    if (cp is >= ' ' and <= '/')
                    {
                        if (_escInterCount < 2) _escInterCount++;
                        return;
                    }
                    if (cp is >= '0' and <= '~')
                    {
                        if (!InAlt && _hasEscInter && _escInterCount == 1 && _escInter == '#' && cp == '8')
                            _untrustedPending = true;
                        if (_hasEscInter && _escInterCount == 1 && _escInter == '%' && cp is '@' or 'G')
                            _untrustedPending = true;
                        if (_hasEscInter && _escInterCount == 1 && _escInter is '(' or ')' or '*' or '+' or '-' or '.' or '/')
                        {
                            var slot = _escInter switch
                            {
                                '(' => 0,
                                ')' or '-' => 1,
                                '*' or '.' => 2,
                                _ => 3,
                            };
                            var bit = 1 << slot;
                            if (cp != 'B')
                            {
                                _nonAsciiCharsetMask |= bit;
                                if (slot == _gl) _activeCharsetNonAscii = true;
                                if (!InAlt) _untrustedPending = true;
                            }
                            else if (_escInter != '/')
                            {
                                _nonAsciiCharsetMask &= ~bit;
                                if (slot == _gl) _activeCharsetNonAscii = false;
                            }
                        }
                        _state = VtState.Ground;
                        return;
                    }
                    if (cp >= 0xA0) { _state = VtState.Ground; return; }
                    return;

                case VtState.CsiEntry:
                    if (cp is >= '<' and <= '?')
                    {
                        _csiPrefix = (char)cp;
                        _state = VtState.CsiParam;
                    }
                    else if (cp is >= '0' and <= '9' || cp is ';' or ':')
                    {
                        _state = VtState.CsiParam;
                        PushCsiParamChar(cp);
                    }
                    else if (cp is >= ' ' and <= '/')
                    {
                        _csiInter = (char)cp;
                        _hasCsiInter = true;
                        _csiInterCount = 1;
                        _state = VtState.CsiInter;
                    }
                    else if (cp is >= '@' and <= '~')
                    {
                        DispatchCsi(cp);
                        _state = VtState.Ground;
                    }
                    else if (cp >= 0xA0)
                    {
                        _state = VtState.Ground;
                    }
                    return;

                case VtState.CsiParam:
                    if (cp is >= '0' and <= '9' || cp is ';' or ':')
                    {
                        PushCsiParamChar(cp);
                    }
                    else if (cp is >= '<' and <= '?')
                    {
                        _state = VtState.CsiIgnore;
                    }
                    else if (cp is >= ' ' and <= '/')
                    {
                        _csiInter = (char)cp;
                        _hasCsiInter = true;
                        _csiInterCount = 1;
                        _state = VtState.CsiInter;
                    }
                    else if (cp is >= '@' and <= '~')
                    {
                        DispatchCsi(cp);
                        _state = VtState.Ground;
                    }
                    else if (cp >= 0xA0)
                    {
                        _state = VtState.Ground;
                    }
                    return;

                case VtState.CsiInter:
                    if (cp is >= ' ' and <= '/')
                    {
                        _csiInterCount++;
                    }
                    else if (cp is >= '0' and <= '?')
                    {
                        _state = VtState.CsiIgnore;
                    }
                    else if (cp is >= '@' and <= '~')
                    {
                        DispatchCsi(cp);
                        _state = VtState.Ground;
                    }
                    else if (cp >= 0xA0)
                    {
                        _state = VtState.Ground;
                    }
                    return;

                case VtState.CsiIgnore:
                    if (cp is >= '@' and <= '~') { _state = VtState.Ground; return; }
                    return;

                case VtState.Osc:
                case VtState.DcsPass:
                case VtState.DcsIgnore:
                    return;

                case VtState.SosPmApc:
                    if (cp >= 0xA0) { _state = VtState.Ground; return; }
                    return;

                case VtState.DcsEntry:
                    if (cp is >= ' ' and <= '/') { _state = VtState.DcsInter; return; }
                    if (cp is >= '0' and <= '?') { _state = VtState.DcsParam; return; }
                    if (cp is >= '@' and <= '~') { _state = VtState.DcsPass; return; }
                    if (cp >= 0xA0) { _state = VtState.Ground; return; }
                    return;

                case VtState.DcsParam:
                    if (cp is >= '0' and <= ';') return;
                    if (cp is >= '<' and <= '?') { _state = VtState.DcsIgnore; return; }
                    if (cp is >= ' ' and <= '/') { _state = VtState.DcsInter; return; }
                    if (cp is >= '@' and <= '~') { _state = VtState.DcsPass; return; }
                    if (cp >= 0xA0) { _state = VtState.Ground; return; }
                    return;

                case VtState.DcsInter:
                    if (cp is >= ' ' and <= '/') return;
                    if (cp is >= '0' and <= '?') { _state = VtState.DcsIgnore; return; }
                    if (cp is >= '@' and <= '~') { _state = VtState.DcsPass; return; }
                    if (cp >= 0xA0) { _state = VtState.Ground; return; }
                    return;
            }
        }

        private readonly string CurLineToString()
        {
            if (_curTruncated) return "\ufffd";
            if (_cur == null || _cur.Count == 0) return string.Empty;
            var sb = new System.Text.StringBuilder(_cur.Count);
            Span<char> tmp = stackalloc char[2];
            for (var i = 0; i < _cur.Count; i++)
            {
                var written = _cur[i].EncodeToUtf16(tmp);
                sb.Append(tmp[..written]);
            }
            return sb.ToString();
        }

        public string GetResult()
        {
            if (!_trackLines) return string.Empty;
            var curText = CurLineToString();
            if (_lineCount == 0 || _lines == null) return curText;
            var sb = new System.Text.StringBuilder(curText.Length + _lineCount * 32);
            var cap = _lines.Length;
            for (var i = 0; i < _lineCount; i++)
            {
                sb.Append(_lines[(_lineHead + i) % cap]);
                sb.Append('\n');
            }
            sb.Append(curText);
            return sb.ToString();
        }
    }

    internal static string CollapseCarriageReturns(string line)
    {
        var hidden = false;
        var savedHidden = false;
        return CollapseCarriageReturns(line, ref hidden, ref savedHidden);
    }

    internal static string CollapseCarriageReturns(string line, ref bool hidden)
    {
        var savedHidden = false;
        return CollapseCarriageReturns(line, ref hidden, ref savedHidden);
    }

    internal static string CollapseCarriageReturns(string line, ref bool hidden, ref bool savedHidden)
    {
        var altSavedHidden = false;
        var inAlt = false;
        return CollapseCarriageReturns(line, ref hidden, ref savedHidden, ref altSavedHidden, ref inAlt);
    }

    internal static string CollapseCarriageReturns(string line, ref bool hidden, ref bool savedHidden, ref bool altSavedHidden, ref bool inAlt)
    {
        if (string.IsNullOrEmpty(line)) return line;
        var scanner = new VtScanner(trackLines: true, maxLines: 500, hidden, savedHidden, altSavedHidden, inAlt);
        scanner.Feed(line.AsSpan());
        hidden = scanner.Hidden;
        savedHidden = scanner.SavedHidden;
        altSavedHidden = scanner.AltSavedHidden;
        inAlt = scanner.InAlt;
        return scanner.GetResult();
    }

    /// <summary>
    /// 화면 준비 전 대기 버퍼(pending + outBuf)에서 마지막 N 줄을 VT500 상태 기계로 해석해 돌려준다.
    /// SGR 8 숨김·\r 덮어쓰기·긴 OSC/DCS/APC 건너뛰기를 적용하며, 대체 화면·비신뢰 시퀀스면 빈 문자열을 반환한다.
    /// </summary>
    internal static string ReadPendingLines(System.Text.StringBuilder pending, System.Text.StringBuilder outBuf, int lines, int cols = 80)
    {
        lines = Math.Clamp(lines, 1, 5000);
        if (pending.Length + outBuf.Length == 0) return "";
        var pre = new VtScanner(trackLines: false, maxLines: 1, cols: cols);
        foreach (var chunk in pending.GetChunks())
            pre.Feed(chunk.Span);
        foreach (var chunk in outBuf.GetChunks())
            pre.Feed(chunk.Span);
        if (pre.InAlt || pre.UntrustedPending) return "";
        var startTrackNewline = Math.Max(0, pre.NewlineCount - (lines - 1));
        var scanner = new VtScanner(trackLines: true, maxLines: lines, startTrackNewline: startTrackNewline, cols: cols);
        foreach (var chunk in pending.GetChunks())
            scanner.Feed(chunk.Span);
        foreach (var chunk in outBuf.GetChunks())
            scanner.Feed(chunk.Span);
        if (scanner.InAlt || scanner.UntrustedPending) return "";
        return scanner.GetResult().TrimEnd();
    }

    /// <summary>
    /// 화면 준비 전 대기 버퍼(pending + outBuf)에서 마지막 대체 화면(alternate screen) 전환 시퀀스가
    /// 활성화(h)로 끝나는지 확인한다 (?1049h/l, ?1047h/l, ?47h/l 및 복합 DECSET ?1;1049h 등).
    /// </summary>
    internal static bool IsPendingAlternateScreen(System.Text.StringBuilder pending, System.Text.StringBuilder outBuf)
    {
        if (pending.Length + outBuf.Length == 0) return false;
        var scanner = new VtScanner(trackLines: false);
        foreach (var chunk in pending.GetChunks())
            scanner.Feed(chunk.Span);
        foreach (var chunk in outBuf.GetChunks())
            scanner.Feed(chunk.Span);
        return scanner.InAlt;
    }

    /// <summary>
    /// 프롬프트 감지용 대기 버퍼 읽기: 대체 화면이 켜져 있으면 빈 문자열,
    /// 그렇지 않으면 마지막 N 줄을 VT500 상태 기계로 해석해 "\n" 으로 이어 돌려준다 (끝의 빈 커서 줄 "\n" 을 지우지 않는다).
    /// </summary>
    internal static string ReadPendingPromptLines(System.Text.StringBuilder pending, System.Text.StringBuilder outBuf, int lines, int cols = 80)
    {
        lines = Math.Clamp(lines, 1, 500);
        if (pending.Length + outBuf.Length == 0) return "";
        var pre = new VtScanner(trackLines: false, maxLines: 1, cols: cols);
        foreach (var chunk in pending.GetChunks())
            pre.Feed(chunk.Span);
        foreach (var chunk in outBuf.GetChunks())
            pre.Feed(chunk.Span);
        if (pre.InAlt || pre.UntrustedPending) return "";
        var startTrackNewline = Math.Max(0, pre.NewlineCount - (lines - 1));
        var scanner = new VtScanner(trackLines: true, maxLines: lines, startTrackNewline: startTrackNewline, cols: cols);
        foreach (var chunk in pending.GetChunks())
            scanner.Feed(chunk.Span);
        foreach (var chunk in outBuf.GetChunks())
            scanner.Feed(chunk.Span);
        if (scanner.InAlt || scanner.UntrustedPending) return "";
        return scanner.GetResult();
    }

    /// <summary>
    /// 프롬프트 감지용 현재 화면 마지막 N 줄 (UI 스레드에서 호출).
    /// 대체 화면(vim·less·top 등)에서는 빈 문자열, 일반 화면에서는 끝의 빈 커서 줄을 보존한다.
    /// </summary>
    public Task<string> ReadPromptScreenAsync(int lines = 8)
    {
        if (_closed) return Task.FromResult("");
        lines = Math.Clamp(lines, 1, 500);
        if (_failed || !IsReady || _web.CoreWebView2 is not { } core)
        {
            var cols = Cols > 0 ? (int)Math.Min(Cols, int.MaxValue) : 80;
            lock (_outLock) return Task.FromResult(ReadPendingPromptLines(_pending, _outBuf, lines, cols));
        }
        FlushIfUnthrottled();
        if (HasUnrenderedOutput) return Task.FromResult("");
        return SafeExecuteScriptStringAsync(
            () => core.ExecuteScriptAsync($"readPromptScreen({lines})"),
            () => _closed);
    }

    /// <summary>현재 화면 버퍼의 마지막 N 줄 (UI 스레드에서 호출)</summary>
    public Task<string> ReadBufferAsync(int lines)
    {
        if (_closed) return Task.FromResult("");
        lines = Math.Clamp(lines, 1, 5000);
        if (_failed || !IsReady || _web.CoreWebView2 is not { } core)
        {
            var cols = Cols > 0 ? (int)Math.Min(Cols, int.MaxValue) : 80;
            // 화면 준비 전: 모아 둔 출력(_pending + _outBuf)에서 마지막 N 줄만 추출
            lock (_outLock) return Task.FromResult(ReadPendingLines(_pending, _outBuf, lines, cols));
        }
        return SafeExecuteScriptStringAsync(
            () => core.ExecuteScriptAsync($"readBuffer({lines})"),
            () => _closed,
            () =>
            {
                var cols = Cols > 0 ? (int)Math.Min(Cols, int.MaxValue) : 80;
                lock (_outLock) return ReadPendingLines(_pending, _outBuf, lines, cols);
            });
    }

    /// <summary>터미널에서 드래그로 선택한 텍스트 (UI 스레드에서 호출)</summary>
    public Task<string> GetSelectionAsync()
    {
        if (_closed || _failed || !IsReady || _web.CoreWebView2 is not { } core) return Task.FromResult("");
        return SafeExecuteScriptStringAsync(
            () => core.ExecuteScriptAsync("term.getSelection()"),
            () => _closed);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        ClearPendingBpPaste();
        UnhookWindow();
        if (_unresponsiveTimer != null) { _unresponsiveTimer.Stop(); _unresponsiveTimer.Tick -= OnUnresponsiveTick; _unresponsiveTimer = null; }
        // 화면이 따라오길 기다리던 읽기 스레드를 풀어 준다 (닫힌 뒤 출력은 버려진다)
        _room.Set();
        SettingsStore.Changed -= OnSettingsChanged;
        _settingsHooked = true;   // 닫힌 뒤 "ready" 가 와도 다시 구독하지 않게 (OnWebMessage 도 막지만 한 번 더)
        // CoreWebView2(COM) 쪽 처리기를 먼저 뗀다 — Dispose 뒤에도 COM 객체(RCW)가 종료자 실행 전까지 위임을 들고 있으면
        // 그 위임이 이 화면(→ 세션 탭 전체)을 붙잡는다
        try
        {
            if (_web.CoreWebView2 is { } core)
            {
                core.WebMessageReceived -= OnWebMessage;
                core.ProcessFailed -= OnProcessFailed;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.NavigationStarting -= OnNavigationStarting;
                core.FrameNavigationStarting -= OnNavigationStarting;
            }
        }
        catch { }
        HwndHostRelease.Detach(_web);   // 키보드 입력 사이트 등록을 풀고 트리에서 뺀 뒤 Dispose (안 하면 메인 창이 이 탭을 영구히 붙잡음)
        _web.Dispose();
        // 모아 둔 출력(최대 수 MB)과 이벤트 구독자(세션 탭의 람다)를 놓는다 — 누가 이 화면을 잠시 더 들고 있어도 큰 덩어리는 남지 않게
        lock (_outLock) { _outBuf.Clear(); _outBuf.Capacity = 0; _unacked = 0; }
        _pending.Clear();
        _pending.Capacity = 0;
        Ready = null;
        Input = null;
        Resized = null;
        CwdChanged = null;
        PromptScreen = null;
        ReconnectRequested = null;
        PathClicked = null;
    }
}
