using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Nubis;

public partial class MainWindow : Window
{
    private readonly List<HostEntry> _hosts;
    private readonly List<CloudProfile> _profiles;
    private readonly List<CloudSection> _sections;
    private readonly ObservableCollection<SessionTab> _tabs = new();
    private readonly HashSet<string> _collapsedLocal = new();
    private readonly HashSet<string> _expandedCloud = new();
    private HostEntry? _editing;

    // 포트는 [0-9] — \d 는 전각 숫자(２２)도 받아 int.Parse 가 예외를 낸다
    internal static readonly Regex QuickRegex = new(
        @"^(?:(?<proto>ssh|rdp)\s+)?(?:(?<user>[^@\s]+)@)?" +
        // IPv6 는 [주소] · [주소]:포트 · 주소만 (콜론 2개 이상 — "host:22" 와 구별). 올바른 주소인지는 MatchQuick 이 확인한다
        @"(?:\[(?<host>" + V6 + @")\](?::(?<port>[0-9]{1,5}))?|(?<host>" + V6 + @")|(?<host>[A-Za-z0-9._\-]+)(?::(?<port>[0-9]{1,5}))?)$",
        RegexOptions.IgnoreCase);

    private const string V6 = @"[0-9A-Fa-f]*:[0-9A-Fa-f]*:[0-9A-Fa-f:.]*(?:%[A-Za-z0-9._\-]+)?";

    /// <summary>빠른 접속 형식(QuickRegex)이면 그 결과, 아니면 null. IPv6 모양이면 실제 주소인지까지 확인한다 ("1:2:3" 같은 값 거부)</summary>
    internal static Match? MatchQuick(string text)
    {
        var m = QuickRegex.Match(text);
        if (!m.Success) return null;
        var host = m.Groups["host"].Value;
        return !host.Contains(':') || System.Net.IPAddress.TryParse(host, out _) ? m : null;
    }

    public MainWindow()
    {
        InitializeComponent();
        _hosts = HostStore.Load();
        // SSH 접속 때 배너로 판별한 서버 OS 를 저장된 호스트에 기억 (읽기 전용 자동 승인 판단에 씀)
        SshServerOs.Detected += (id, kind, address, port, jumpHostId, generation) => Dispatcher.BeginInvoke(() =>
        {
            var h = _hosts.FirstOrDefault(x => x.Id == id);
            if (!SshServerOs.ShouldApplyBanner(h, address, port, jumpHostId, generation)) return;
            if (h!.SshBannerOs == kind) return;
            h.SshBannerOs = kind;   // Windows 로고는 HostEntry 가 화면에 알린다. 알 수 없는 배너(null)면 예전 판정을 지운다 — 자동 승인은 알려진 sh 일 때만
            SaveHostsSoon();   // 접속할 때마다 오는 자동 판별 — 디바운스 (종료 때는 FlushPendingHostSave 가 씀)
        });
        // 접속해 알아낸 Linux 배포판 (OS 로고). 판별하는 사이에 주소를 바꿨거나 저장된 배포판을 지웠으면(OS 재설치) 버린다 — 다른 서버 · 옛 OS 의 값일 수 있음
        SshServerOs.DistroDetected += (id, address, port, distro, fromOsRelease, generation) => Dispatcher.BeginInvoke(() =>
        {
            var h = _hosts.FirstOrDefault(x => x.Id == id);
            if (!SshServerOs.ShouldApplyDistro(h, address, port, distro, fromOsRelease, generation)) return;
            h!.OsDistro = distro;
            SaveHostsSoon();
        });
        _profiles = CloudStore.Load();
        HostEntry.ProfileResolver = id => id == null ? null : _profiles.FirstOrDefault(p => p.Id == id);
        _sections = CloudProviders.All.Select(pr => new CloudSection
        {
            Provider = pr.Kind,
            Profiles = new ObservableCollection<CloudProfile>(
                _profiles.Where(p => p.Provider == pr.Kind).OrderBy(p => p.GroupName, StringComparer.CurrentCultureIgnoreCase)),
        }).ToList();
        CloudSections.ItemsSource = _sections;
        UpdateProfileCounts();
        TabsList.ItemsSource = _tabs;
        // 지난번 화면 상태: 그룹 접힘, Claude 패널 폭, 창 위치·크기
        var st = SettingsStore.Current;
        foreach (var k in st.CollapsedGroups) _collapsedLocal.Add(k);
        foreach (var k in st.ExpandedCloudGroups) _expandedCloud.Add(k);
        if (st.ClaudePanelWidth is >= 320 and <= 3000) _claudeWidth = st.ClaudePanelWidth;
        RestoreWindowBounds(st);
        FooterText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}";
        FooterText.ToolTip = L.F("데이터 폴더: {0}", AppPaths.DataDir);

        // Windows 11: Mica 배경 + 기본 캡션 버튼 (실패하면 단색 배경 · 직접 만든 버튼 그대로)
        SourceInitialized += (_, _) => { if (WindowBackdrop.Apply(this, nativeCaptionButtons: true)) UseNativeCaptionButtons(); };
        Toast.Attach(this, RootGrid);

        StateChanged += (_, _) => ApplyWindowState();
        // 저장된 최대화 상태로 시작하면 StateChanged 가 오지 않을 수 있다 — 여백·최대화 버튼 모양을 지금 맞춘다
        ApplyWindowState();
        Closing += OnWindowClosing;
        // Closing 에서 이미 썼으므로 보통은 할 일이 없다 — Closing 중 예외 등으로 건너뛴 경우의 안전망
        Closed += (_, _) => { try { FlushPendingHostSave(); } catch { } };
        // Windows 로그오프 · 종료: 창 Closing 이 실행된다는 보장이 없어 여기서도 쓴다
        if (Application.Current != null) Application.Current.SessionEnding += (_, _) => { _sessionEnding = true; try { FlushPendingHostSave(); } catch { } };
        PreviewKeyDown += OnWindowKeyDown;

        RefreshHosts();
        SelectHome();
        // known_hosts.json 을 미리 읽어 본다 — 손상됐으면 첫 접속 때가 아니라 시작할 때 아래 경고에 함께 보이게
        try { KnownHostStore.Load(); } catch { }
        Loaded += (_, _) =>
        {
            // 설정 파일을 읽지 못한 경우 (원본은 .corrupt 사본으로 보관됨)
            if (SafeFile.LoadWarnings.Count > 0)
            {
                string[] warnings;
                lock (SafeFile.LoadWarnings) warnings = SafeFile.LoadWarnings.ToArray();
                Dialog.Show(this, string.Join("\n\n", warnings), L.T("데이터 파일을 읽지 못했습니다"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            // --connect 연결이 예상 밖 예외로 실패해도 아래 시작 작업(온보딩·자동 동기화·업데이트 확인)은 건너뛰지 않는다
            // (Vault 를 읽지 못한 경우는 Connect 가 알리고 null 로 돌아오므로 여기까지 오지 않는다)
            try { ConnectFromArgs(Environment.GetCommandLineArgs()); }
            catch (Exception ex) { Toast.Show(L.F("시작 때 연결하지 못했습니다: {0}", ex.Message), ToastKind.Error, 8000); }
            ShowOnboardingIfFirstRun();
            StartCloudAutoSync(startup: true);
            StartUpdateCheck();
        };
        Activated += (_, _) => RecheckUpdateIfDue();   // 며칠씩 켜 두어도 하루 한 번은 확인하게
        XtermView.Hotkey += OnTerminalHotkey;
    }

    /// <summary>RemoteClient.exe --connect "호스트이름" [--connect ...] : 시작하면서 저장된 호스트로 바로 연결</summary>
    /// <param name="args">args[0] 은 실행 파일 경로 (Environment.GetCommandLineArgs 형식)</param>
    private void ConnectFromArgs(string[] args)
    {
        // --claude : 시작하면서 Claude 패널 열기
        if (args.Any(a => a.Equals("--claude", StringComparison.OrdinalIgnoreCase))) ToggleClaude(true);
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (!args[i].Equals("--connect", StringComparison.OrdinalIgnoreCase)) continue;
            var key = args[i + 1];
            var h = _hosts.FirstOrDefault(x => x.Id.ToString().Equals(key, StringComparison.OrdinalIgnoreCase))
                    ?? _hosts.FirstOrDefault(x => x.DisplayName.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (h != null) Connect(h);
            else Dialog.Show(this, L.F("'{0}' 호스트를 찾을 수 없습니다.", key), "Nubis");
        }
    }

    /// <summary>이미 실행 중일 때 다시 실행한 Nubis 가 넘긴 명령줄: 창을 앞으로 가져오고 --connect · --claude 처리</summary>
    internal void HandleForwardedArgs(string[] args)
    {
        // 최소화돼 있으면 이전 상태(최대화 포함)로 되돌린다
        Dialog.RestoreIfMinimized(this);
        Activate();
        // 다른 창 뒤에 있으면 앞으로 (Activate 만으로는 작업 표시줄만 깜빡일 수 있다)
        Topmost = true;
        Topmost = false;
        // 종료 중(편집 업로드 대기)에는 새 탭을 열지 않는다 — 곧 정리 없이 프로세스와 함께 끊긴다
        if (args.Length > 1 && !_appCloseWaiting) ConnectFromArgs(args);
    }

    // =================== 사이드바 ===================

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (HostsPage == null || SettingsPage == null || SettingsView == null || CloudPage == null || VaultPage == null || K8sPage == null) return;   // InitializeComponent 중
        var known = NavKnown.IsChecked == true;
        var settings = NavSettings.IsChecked == true;
        var cloud = NavCloud.IsChecked == true;
        var vault = NavVault.IsChecked == true;
        var k8s = NavK8s.IsChecked == true;
        var leavingHosts = known || settings || cloud || vault || k8s;
        if (leavingHosts && _editorOpen)
        {
            TryCloseEditor();
            if (_editorOpen) { NavHosts.IsChecked = true; return; }
        }
        if (!settings && SettingsPage.Visibility == Visibility.Visible)
            CommitSettingsInputs(interactive: true);
        HostsPage.Visibility = !leavingHosts ? Visibility.Visible : Visibility.Collapsed;
        K8sPage.Visibility = k8s ? Visibility.Visible : Visibility.Collapsed;
        if (k8s) RefreshK8s();
        KnownPage.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
        CloudPage.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = SettingsPage.Visibility;   // 고정 머리글(제목 · 섹션 바로가기)과 스크롤 영역을 함께
        VaultPage.Visibility = vault ? Visibility.Visible : Visibility.Collapsed;
        if (known) RefreshKnownHosts();
        if (settings) RefreshSettingsPage(reloadLogin: true);
        if (vault) RefreshVault();
    }

    // =================== 창 ===================

    /// <summary>최소화하기 직전이 최대화였는지 — 최소화한 채 닫아도 다음 실행 때 최대화로 연다</summary>
    private bool _maximizedBeforeMinimize;

    private void ApplyWindowState()
    {
        if (WindowState != WindowState.Minimized) _maximizedBeforeMinimize = WindowState == WindowState.Maximized;
        // 아이콘만 있는 버튼 — 툴팁과 화면 읽기 프로그램용 이름
        var tip = WindowState == WindowState.Maximized ? L.T("이전 크기로") : L.T("최대화");
        MaxButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(MaxButton, tip);
        if (WindowState == WindowState.Maximized)
        {
            // WindowChrome 최대화 시 화면 밖으로 넘치는 테두리만큼 안쪽 여백
            var t = SystemParameters.WindowResizeBorderThickness;
            RootGrid.Margin = new Thickness(t.Left + 4, t.Top + 4, t.Right + 4, t.Bottom + 4);
            MaxButton.Content = "";
        }
        else
        {
            RootGrid.Margin = new Thickness(0);
            MaxButton.Content = "";
        }
    }

    /// <summary>Mica 를 켜면 유리 프레임 위에 DWM 이 기본 캡션 버튼을 그린다 — 직접 만든 버튼은 숨기고 그 폭만큼 오른쪽 자리를 비운다</summary>
    private FrameworkElement? _captionSpacer;

    private void UseNativeCaptionButtons()
    {
        if (MaxButton.Parent is not Panel bar) return;
        foreach (var b in bar.Children.OfType<Button>().Where(b => b.Style == (Style)FindResource("TitleButton")).ToList())
            b.Visibility = Visibility.Collapsed;
        _captionSpacer = new FrameworkElement { Width = 138 };   // 실제 폭은 창이 뜬 뒤 DWM 에 물어 맞춘다 (100% 기준 기본값)
        bar.Children.Add(_captionSpacer);
        void Fit() { if (_captionSpacer != null && WindowBackdrop.CaptionButtonsWidth(this) is { } w) _captionSpacer.Width = Math.Ceiling(w) + 4; }
        Loaded += (_, _) => Fit();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Fit, DispatcherPriority.Loaded);
        // 최대화/복원 때 캡션 버튼 영역이 달라질 수 있다 (최대화 시 테두리 · 버튼 높이)
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) Dispatcher.BeginInvoke(Fit, DispatcherPriority.Loaded); };
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    /// <summary>앱을 닫을 때 SFTP 편집 마지막 업로드를 기다리는 최대 시간</summary>
    internal static readonly TimeSpan AppCloseFlushWait = TimeSpan.FromSeconds(10);
    /// <summary>앱을 닫을 때 받아 연 SFTP 사본 삭제를 기다리는 최대 시간 (평소 / 로그오프·다시 시작)</summary>
    internal static readonly TimeSpan TempCleanupWait = TimeSpan.FromSeconds(2), TempCleanupWaitOnExit = TimeSpan.FromSeconds(1);
    private bool _appCloseWaiting, _appCloseDone, _sessionEnding;
    internal bool _restarting;

    /// <summary>닫기를 눌러 마지막 업로드를 기다리는 중 — 이때 다시 실행한 Nubis 는 넘기지 않고 끝나기를 기다렸다 시작한다</summary>
    internal bool IsClosingAfterUpload => _appCloseWaiting;

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_appCloseDone) return;   // 업로드 대기를 마치고 다시 닫는 중 — 확인 · 정리는 이미 했다
        if (_appCloseWaiting) { e.Cancel = true; return; }   // 대기 중에 닫기를 또 누름
        // 디바운스로 미뤄 둔 호스트 · 프로필 저장을 확인 창보다 먼저 쓴다 — Windows 종료 · 로그오프 때 확인 창에서 멈춘 채 강제 종료돼도 남게
        FlushPendingHostSave();
        // 재시작(App.Restart) 중에는 종료 확인 창을 띄우지 않고 정리(SaveWindowState·Flush·CloseSession·ShutdownClaude)만 실행한다.
        // Windows 로그오프 · 종료 중에도 — 이때 닫기는 취소할 수 없고, 확인 창에서 멈추면 정리 전에 강제 종료된다
        if (!_restarting && !_sessionEnding)
        {
            // 저장하지 않은 호스트 편집 (Windows 종료 · 로그오프 때는 묻지 않는다 — 확인 창에서 멈추면 강제 종료된다)
            if (!_sessionEnding && !ConfirmDiscardEditor()) { e.Cancel = true; return; }
            // SFTP 로 편집 중인 파일이 있으면 설정과 상관없이 묻는다 (닫은 뒤 저장분은 올라가지 않음) — 이 확인이 세션 확인을 대신한다
            if (ConfirmCloseWithSftpEdits(_tabs, closingApp: true) is { } ok)
            {
                if (!ok) { e.Cancel = true; return; }
            }
            // 로컬 PowerShell 은 세지 않고, 탭 닫기 확인을 끈 설정(ConfirmCloseTab)도 따른다. 클러스터 탭의 실행 중인 포트 포워딩도 알린다
            else if (SettingsStore.Current.ConfirmCloseTab &&
                CloseAppPrompt(LiveRemoteSessionCount(_tabs.Select(t => (t.Protocol, t.Status))),
                    _tabs.Select(t => t.View).OfType<K8sSessionView>().Sum(v => v.Forwards.Count(f => f.IsRunning))) is { } prompt &&
                Dialog.Show(this, prompt, "Nubis", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        SaveWindowState();
        FlushPendingHostSave();   // 디바운스로 미뤄 둔 호스트 · 프로필 저장을 닫기 전에 즉시 쓴다
        ShutdownSplitView();   // 나란히 보기 포커스 훅 해제 (MainWindow.SplitView.cs)
        Toast.Stop();
        // 편집 중이던 SFTP 가 있는 탭만 정리 Task 를 모은다 (편집 목록은 닫으면 비워지므로 닫기 전에 센다)
        var flushing = new List<Task>();
        foreach (var t in _tabs.ToList())
        {
            try
            {
                var editing = SftpEditingCount(t) > 0;
                var closed = t.Session.CloseSessionAsync();
                if (editing) flushing.Add(closed);
            }
            catch { }
        }
        ShutdownClaude();
        // 포트 포워딩을 멈추며 맡긴 kubectl 종료 · 임시 kubeconfig 삭제가 끝나기를 잠깐 기다린다 (백그라운드 정리가 끝나기 전에 앱이 끝나면 복호화한 파일이 남는다)
        try { K8sForward.WaitForPendingCleanups(2500); } catch { }
        // SFTP 로 받아 연 사본(sudo 로 읽은 파일 포함)의 삭제 — 끝나기 전에 프로세스가 끝나면 이 PC 에 남는다
        var tempCleanup = SftpPanel.PendingTempCleanupTask();
        // Windows 로그오프 · 종료 · 다시 시작에서는 닫기를 미룰 수 없다 (닫기를 막으면 강제 종료됨) — 삭제만 잠깐 기다린다
        if (_sessionEnding || _restarting)
        {
            try { tempCleanup?.Wait(TempCleanupWaitOnExit); } catch { }
            return;
        }
        if (flushing.Count == 0 && tempCleanup == null) return;
        // 정리 Task 는 백그라운드에서 돌고 UI 스레드를 막지 않는다 — 닫기를 잠시 미루고 끝나면(최대 10초) 다시 닫는다
        e.Cancel = true;
        _ = flushing.Count > 0 ? WaitFlushThenCloseAsync(flushing) : WaitTempCleanupThenCloseAsync(tempCleanup!);
    }

    /// <summary>받아 연 SFTP 사본의 삭제를 짧게(최대 <see cref="TempCleanupWait"/>) 기다린 뒤 닫는다 — 알림 없이</summary>
    private async Task WaitTempCleanupThenCloseAsync(Task cleanup)
    {
        _appCloseWaiting = true;
        try
        {
            IsEnabled = false;
            await WaitForFlushAsync([cleanup], TempCleanupWait);
            await Task.Yield();   // 이미 끝난 Task 면 여기까지 동기로 온다 — 닫는 처리(Closing) 안에서 Close 를 다시 부르지 않게
        }
        catch { }
        finally
        {
            _appCloseDone = true;
            Close();
        }
    }

    private async Task WaitFlushThenCloseAsync(List<Task> flushing)
    {
        _appCloseWaiting = true;
        try
        {
            IsEnabled = false;   // 기다리는 동안 새 작업을 시작하지 못하게
            var done = false;
            try
            {
                var flush = WaitForFlushAsync(flushing, AppCloseFlushWait);
                // 보통은 곧 끝난다 — 오래 걸릴 때만 알린다
                if (await Task.WhenAny(flush, Task.Delay(500)) != flush) ShowClosingNotice(L.T("SFTP 로 편집한 파일을 서버에 올리는 중입니다…"));
                done = await flush;
            }
            catch { }
            // 업로드 실패는 SFTP 패널이 알림 창으로 알린다 — 그 창을 사용자가 닫기 전에 주 창을 닫으면 알림이 함께 사라진다
            await Task.Delay(150);
            while (OwnedWindows.OfType<MessageDialog>().Any()) await Task.Delay(200);
            // 실패 창을 읽는 동안 10초가 지났어도 그 사이 나머지가 끝났으면 시간 초과로 알리지 않는다
            done = done || flushing.All(t => t.IsCompleted);
            if (!done)
                Dialog.Show(this, L.T("SFTP 로 편집한 파일을 시간 안에 서버에 올리지 못했습니다. 편집한 파일은 이 PC 의 임시 폴더에 7일 동안 남아 있습니다."),
                    L.T("편집 업로드"), MessageBoxButton.OK, MessageBoxImage.Warning,
                    SftpPanel.EditTempRoot);
            if (SftpPanel.PendingTempCleanupTask() is { } cleanup) await WaitForFlushAsync([cleanup], TempCleanupWait);
        }
        catch { }
        finally
        {
            // 무엇이 실패해도 닫기는 끝낸다 — 창이 비활성인 채 닫기만 막히는 상태로 남지 않게
            _appCloseDone = true;
            Close();
        }
    }

    /// <summary>닫기를 기다리는 동안의 안내. 토스트(새 창)를 쓰지 않고(<see cref="Toast.Stop"/>) 터미널 · RDP 에 가려지지 않는 제목 표시줄 위에 그린다</summary>
    private void ShowClosingNotice(string text)
    {
        var box = new Border
        {
            Background = (Brush)FindResource("OverlayRaisedBg"), BorderBrush = (Brush)FindResource("StrokeStrong"), BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)FindResource("RadiusLg"), Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 4, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock { Text = text, Foreground = (Brush)FindResource("Text"), VerticalAlignment = VerticalAlignment.Center },
        };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(box.Child, System.Windows.Automation.AutomationLiveSetting.Polite);
        Panel.SetZIndex(box, 1);
        RootGrid.Children.Add(box);   // 0행 = 제목 표시줄
    }

    /// <summary>tasks 가 모두 끝나길 최대 max 기다린다. 다 끝났으면 true (실패한 Task 도 끝난 것으로 본다), 시간이 지났으면 false</summary>
    internal static async Task<bool> WaitForFlushAsync(IEnumerable<Task> tasks, TimeSpan max)
    {
        var all = Task.WhenAll(tasks);
        var winner = await Task.WhenAny(all, Task.Delay(max));
        return ReferenceEquals(winner, all);
    }

    /// <summary>저장된 창 위치가 지금 화면 안에 있으면 그대로 연다 (모니터를 뺐으면 기본 위치)</summary>
    private void RestoreWindowBounds(AppSettings st)
    {
        if (st.WindowBounds is not { Length: 4 } b || b[2] < MinWidth || b[3] < MinHeight) return;
        var r = new Rect(b[0], b[1], b[2], b[3]);
        // 제목 표시줄이 실제 모니터 작업 영역 안에 있어야 끌어 옮길 수 있다
        // (가상 화면 사각형만 보면 크기가 다른 모니터 사이의 빈 공간에 창이 열릴 수 있다)
        if (!TitleBarOnSomeMonitor(new Rect(r.X + 40, r.Y, Math.Max(1, r.Width - 80), 40))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (r.X, r.Y, r.Width, r.Height);
        if (st.WindowMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>제목 표시줄(DIP)이 어느 모니터의 작업 영역과 충분히(가로 100 · 세로 20 DIP 이상) 겹치는지</summary>
    private static bool TitleBarOnSomeMonitor(Rect titleDip)
    {
        try
        {
            // WinForms Screen 은 물리 픽셀 — 시스템 DPI 배율(가상 화면 픽셀 ÷ DIP)로 DIP 로 바꿔 비교
            var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            var scale = SystemParameters.VirtualScreenWidth > 0 ? vs.Width / SystemParameters.VirtualScreenWidth : 1.0;
            if (scale <= 0 || double.IsNaN(scale)) scale = 1.0;
            foreach (var sc in System.Windows.Forms.Screen.AllScreens)
            {
                var wa = sc.WorkingArea;
                var area = new Rect(wa.X / scale, wa.Y / scale, wa.Width / scale, wa.Height / scale);
                var hit = Rect.Intersect(area, titleDip);
                if (!hit.IsEmpty && hit.Width >= Math.Min(100, titleDip.Width) && hit.Height >= 20) return true;
            }
            return false;
        }
        catch
        {
            // 모니터 정보를 못 읽으면 예전처럼 가상 화면 기준
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            return screen.IntersectsWith(titleDip);
        }
    }

    private void SaveWindowState()
    {
        CommitSettingsInputs(interactive: !_sessionEnding && !_restarting);
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        var claude = ClaudeColumn.ActualWidth > 0 ? ClaudeColumn.ActualWidth : _claudeWidth;
        // 최소화한 채 닫으면 WindowState 는 Minimized — 최소화 직전 상태(최대화 여부)를 저장
        var maximized = WindowState == WindowState.Maximized || (WindowState == WindowState.Minimized && _maximizedBeforeMinimize);
        SettingsStore.UpdateState(s =>
        {
            if (!r.IsEmpty && r.Width > 0) s.WindowBounds = new[] { r.X, r.Y, r.Width, r.Height };
            s.WindowMaximized = maximized;
            s.ClaudePanelWidth = Math.Round(claude);
        });
    }
}
