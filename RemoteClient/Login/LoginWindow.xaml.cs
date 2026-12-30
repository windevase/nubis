using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace Nubis;

/// <summary>
/// 앱 시작 로그인 화면 (Device Flow). 시작할 때는 로그인에 성공해 허용된 계정이어야 메인 창이 열린다.
/// Settings 의 "테스트 로그인" 에서도 같은 창을 쓴다 (설정을 저장하기 전에 실제로 들어갈 수 있는지 확인).
/// </summary>
public partial class LoginWindow : Window
{
    private readonly LoginConfig _cfg;
    private readonly bool _test;
    private CancellationTokenSource? _cts;
    private DeviceCodeInfo? _code;
    private readonly LoginState? _state;

    /// <summary>허용된 계정으로 로그인했으면 그 계정</summary>
    public LoginIdentity? Result { get; private set; }
    /// <summary>Result 가 GitHub Organization 멤버 확인으로 허용됐는지</summary>
    public bool ResultOrgMember { get; private set; }

    private LoginWindow(LoginConfig cfg, bool test)
    {
        InitializeComponent();
        _cfg = cfg;
        _test = test;
        _state = test ? null : LoginState.Load();
        var name = LoginConfig.ProviderLabel(cfg.Provider);
        SubTitle.Text = test ? L.T("로그인 설정 테스트") : "Cloud & AI Remote";
        TitleText.Text = test ? L.F("{0} 로그인 테스트", name) : L.F("{0} 로그인이 필요합니다", name);
        InfoText.Text = (test ? L.T("이 설정으로 실제로 들어갈 수 있는지 확인합니다. 성공해야 설정이 저장됩니다.\n") : "") +
                        L.F("허용된 계정으로 로그인하면 Nubis 가 열립니다. 비밀번호는 브라우저({0})에서만 입력하며, Nubis 는 받지 않습니다.", name);
        LoginButton.Content = L.F("{0}로 로그인", cfg.Provider == LoginProviderKind.Microsoft ? "Microsoft" : name);
        CancelButton.Content = test ? L.T("취소") : L.T("종료");
        // 아이콘만 있는 복사 버튼 — 화면 낭독기가 읽을 이름 (툴팁과 같은 문구)
        System.Windows.Automation.AutomationProperties.SetName(CopyCodeButton, L.T("코드 복사"));
        SourceInitialized += (_, _) => Dialog.ClampToWorkArea(this);
        Loaded += (_, _) => { Dialog.ClampToWorkArea(this); LoginButton.Focus(); };   // Tab 시작점 · Enter = 로그인
        Closed += (_, _) =>
        {
            CancelLogin();
            _copiedTimer?.Stop();   // 닫힌 창을 1.5초 뒤 타이머가 다시 건드리지 않게
        };
    }

    /// <summary>들어온 계정의 프로필 이름 (로그인·오프라인 허용으로 들어왔을 때)</summary>
    private string? _profileKey;
    private (string[] Targets, string Action, string Detail)? _pendingAudit;

    /// <summary>
    /// 앱 시작: 로그인이 필요 없거나(사용 안 함·유지 시간 안) 허용된 계정으로 로그인하면 true.
    /// profileKey = 들어온 계정의 프로필 이름 (로그인을 쓰지 않으면 null)
    /// </summary>
    public static bool EnsureAtStartup(out string? profileKey) => EnsureAtStartup(out profileKey, out _);

    /// <summary>앱 시작 로그인. pendingAudit 은 프로필 폴더 전환(AppPaths.UseDataDir) 뒤에 기록한다</summary>
    internal static bool EnsureAtStartup(out string? profileKey, out (string[] Targets, string Action, string Detail)? pendingAudit)
    {
        profileKey = null;
        pendingAudit = null;
        var cfg = SettingsStore.Global.Login;
        if (!cfg.Enabled) return true;
        var state = LoginState.Load();
        // 유지 시간 안이어도 지금 허용되지 않는 계정(목록에서 지웠거나, Organization 확인 기록이 없거나 Organization 을 바꿈)이면 다시 로그인
        if (state != null && state.CanEnterWithout(cfg, TimeSpan.FromHours(cfg.RememberHours), DateTime.UtcNow))
        {
            profileKey = state.ProfileKey;
            return true;
        }
        var w = new LoginWindow(cfg, test: false);
        var ok = w.ShowDialog() == true;
        profileKey = w._profileKey;
        pendingAudit = w._pendingAudit;
        return ok && profileKey != null;
    }

    /// <summary>
    /// Settings 의 테스트 로그인: 허용된 계정으로 로그인하면 그 계정, 아니면 null.
    /// login.json 은 쓰지 않는다 — 설정을 실제로 저장할 때 호출하는 쪽이 LoginState.Save(who, cfg, orgMember) 로 기록한다.
    /// </summary>
    public static LoginIdentity? Test(Window owner, LoginConfig cfg, out bool orgMember)
    {
        var w = new LoginWindow(cfg, test: true) { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var ok = w.ShowDialog() == true && w.Result != null;
        orgMember = ok && w.ResultOrgMember;
        return ok ? w.Result : null;
    }

    private void ShowError(string? text)
    {
        ErrorText.Text = text ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        Dialog.ClampToWorkArea(this);
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        OfflineButton.Visibility = Visibility.Collapsed;
        LoginButton.IsEnabled = false;
        CancelButton.Content = L.T("취소");   // 코드를 받기 전에도 누르면 로그인만 취소된다 (OnCancel)
        CancelLogin();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var flow = new DeviceFlow(_cfg);
        try
        {
            _code = await flow.StartAsync(ct);
            CodeBox.Text = _code.UserCode;
            UrlText.Text = _code.VerificationUri;
            CodePanel.Visibility = Visibility.Visible;
            LoginButton.Visibility = Visibility.Collapsed;
            Dialog.ClampToWorkArea(this);
            CancelButton.Content = L.T("취소");
            // 로그인 버튼이 꺼지고 사라지면 키보드 포커스가 갈 곳이 없다 — 코드 복사 버튼으로 (취소 버튼에 있으면 그대로)
            if (!CancelButton.IsKeyboardFocused) CopyCodeButton.Focus();
            try { Clipboard.SetText(_code.UserCode); } catch { }
            OpenBrowser();

            var (who, orgMember) = await flow.WaitAsync(_code, ct);
            if (!_cfg.IsAllowed(who, orgMember))
                throw new LoginException(L.F("허용되지 않은 계정입니다: {0}", who.Account) +
                                         (_cfg.GitHubOrg.Trim().Length > 0 && _cfg.Provider == LoginProviderKind.GitHub ? L.F(" (Organization '{0}' 멤버가 아님)", _cfg.GitHubOrg) : ""));
            Result = who;
            ResultOrgMember = orgMember;
            _profileKey = who.ProfileKey;
            // Organization 멤버로 허용된 기록도 남긴다 — 로그인 유지·오프라인 허용 기간 안에서는 다시 확인하지 않고 인정.
            // 테스트 로그인은 기록하지 않는다 (설정을 저장하지 않으면 다른 계정의 기록으로 다음 실행 때 로그인 화면 없이 들어가게 됨).
            // 테스트 결과는 Settings 가 설정을 실제로 저장할 때 기록한다.
            if (!_test)
            {
                try { LoginState.Save(who, _cfg, orgMember); } catch { }
                _pendingAudit = (new[] { $"{LoginConfig.ProviderLabel(who.Provider)} {who.Account}" }, "앱 시작 로그인", "성공");
            }
            else
            {
                AuditLog.Write("login", new[] { $"{LoginConfig.ProviderLabel(who.Provider)} {who.Account}" }, "테스트 로그인", "성공");
            }
            DialogResult = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ResetToStart(null); }
        catch (LoginException ex) { Fail(ex.Message); }
        catch (HttpRequestException ex) { Fail(L.F("로그인 서버에 연결할 수 없습니다: {0}", ex.Message), offline: true); }
        catch (TaskCanceledException) { Fail(L.T("로그인 서버 응답이 없습니다 (시간 초과)."), offline: true); }
        catch (Exception ex) { Fail(L.F("로그인 실패: {0}", ex.Message)); }
    }

    /// <summary>
    /// 진행 중인 로그인을 취소하고 토큰 소스를 정리한다 (다시 로그인 · 창 닫기). 취소한 뒤 Dispose 하므로
    /// 아직 끝나지 않은 대기(폴링 지연 등)는 취소된 토큰을 보고 끝난다
    /// </summary>
    private void CancelLogin()
    {
        var old = _cts;
        _cts = null;
        if (old == null) return;
        try { old.Cancel(); } catch (AggregateException) { /* 등록된 콜백의 예외 — 취소는 됨 */ }
        old.Dispose();
    }

    private void Fail(string message, bool offline = false)
    {
        AuditLog.Write("login", new[] { LoginConfig.ProviderLabel(_cfg.Provider) }, _test ? "테스트 로그인" : "앱 시작 로그인", "실패: " + message);
        ResetToStart(message);
        // 인터넷이 안 될 때: 최근 로그인 기록이 허용 기간 안이면 들어갈 수 있게 (테스트 로그인에는 없음)
        // 지금 허용 목록에 있는 계정, 마지막 온라인 로그인 때 같은 Organization 멤버로 확인된 계정, 또는 소유자만
        if (offline && !_test && _cfg.OfflineDays > 0 && _state != null &&
            _state.Within(_cfg, TimeSpan.FromDays(_cfg.OfflineDays), DateTime.UtcNow))
        {
            if (_state.StillAllowed(_cfg, offline: true))
            {
                OfflineButton.Content = L.F("오프라인으로 들어가기 (마지막 로그인 {0:MM-dd HH:mm}, {1})", _state.LastSuccessUtc.ToLocalTime(), _state.Account);
                OfflineButton.Visibility = Visibility.Visible;
                Dialog.ClampToWorkArea(this);
            }
            else ShowError(message + "\n" + L.T("오프라인 허용은 허용 계정 목록에 있거나, 이전 온라인 로그인에서 같은 Organization 멤버로 확인된 계정, 또는 소유자만 쓸 수 있습니다."));
        }
    }

    private void ResetToStart(string? error)
    {
        CodePanel.Visibility = Visibility.Collapsed;
        LoginButton.Visibility = Visibility.Visible;
        LoginButton.IsEnabled = true;
        Dialog.ClampToWorkArea(this);
        // 코드 칸(복사 버튼 등)에 있던 포커스가 접히며 사라지지 않게 로그인 버튼으로 (취소 버튼에 있으면 그대로)
        if (!CancelButton.IsKeyboardFocused) LoginButton.Focus();
        CancelButton.Content = _test ? L.T("취소") : L.T("종료");
        ShowError(error);
    }

    private void OnOffline(object sender, RoutedEventArgs e)
    {
        if (_state == null || !_state.CanEnterWithout(_cfg, TimeSpan.FromDays(_cfg.OfflineDays), DateTime.UtcNow, offline: true)) return;
        _pendingAudit = (new[] { $"{LoginConfig.ProviderLabel(_cfg.Provider)} {_state?.Account}" }, "앱 시작 로그인", "오프라인 허용으로 진입");
        _profileKey = _state?.ProfileKey;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        // 진행 중이면 취소만 — 코드가 오기 전(로그인 버튼이 꺼진 채 서버 응답 대기)도 진행 중이다.
        // 그때 Esc · 버튼이 창을 닫으면 앱 시작 로그인에서는 앱이 그대로 종료됐다
        if (CodePanel.Visibility == Visibility.Visible || !LoginButton.IsEnabled) { _cts?.Cancel(); return; }
        DialogResult = false;
    }

    /// <summary>
    /// Esc = 취소/종료 버튼과 같다 (진행 중이면 로그인만 취소, 아니면 창 닫기).
    /// 버튼의 IsCancel 은 쓰지 않는다 — 진행 중에 누르면 취소만 해야 하는데 IsCancel 은 창을 바로 닫는다
    /// </summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        OnCancel(CancelButton, e);
    }

    private void OnCopyCode(object sender, RoutedEventArgs e)
    {
        try { if (_code != null) Clipboard.SetText(_code.UserCode); } catch { return; }
        // 복사됐음을 잠깐 보여 준다: 복사 아이콘 → 확인 표시(강조색) 1.5초
        _copiedTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _copiedTimer.Stop();
        _copiedTimer.Tick -= OnCopiedTimer;
        _copiedTimer.Tick += OnCopiedTimer;
        CopyCodeButton.Content = "";
        CopyCodeButton.Foreground = (System.Windows.Media.Brush)FindResource("AccentText");
        _copiedTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _copiedTimer;

    private void OnCopiedTimer(object? sender, EventArgs e)
    {
        _copiedTimer?.Stop();
        CopyCodeButton.Content = "";
        CopyCodeButton.ClearValue(ForegroundProperty);
    }

    private void OnOpenBrowser(object sender, RoutedEventArgs e) => OpenBrowser();

    private void OpenBrowser()
    {
        if (_code == null) return;
        // 로그인 제공자 주소만 연다 (응답에 다른 주소가 와도 열지 않음)
        if (!Uri.TryCreate(_code.VerificationUri, UriKind.Absolute, out var u) || !IsTrustedLoginUrl(u))
        {
            ShowError(L.F("브라우저에서 직접 여세요: {0}", _code.VerificationUri));
            return;
        }
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch { ShowError(L.F("브라우저를 열지 못했습니다. 직접 여세요: {0}", u.AbsoluteUri)); }
    }

    /// <summary>https 이고 로그인 제공자 도메인(또는 그 하위 도메인)인지</summary>
    public static bool IsTrustedLoginUrl(Uri u)
    {
        if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || !string.IsNullOrEmpty(u.UserInfo)) return false;
        foreach (var d in new[] { "github.com", "google.com", "microsoft.com", "microsoftonline.com" })
            if (u.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.TextBox) DragMove();
    }
}
