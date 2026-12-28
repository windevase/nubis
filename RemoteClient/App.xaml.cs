using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace Nubis;

public partial class App : Application
{
    /// <summary>App.Restart 로 띄운 새 프로세스: 이전 프로세스가 끝날 때까지 기다린 뒤 시작</summary>
    private const string WaitPreviousArg = "--wait-previous";

    /// <summary>CloudPaths.Apply 가 덮어쓰는 클라우드 인증 환경변수 목록</summary>
    internal static readonly string[] CloudEnvKeys =
    {
        "AWS_CONFIG_FILE",
        "AWS_SHARED_CREDENTIALS_FILE",
        "GOOGLE_APPLICATION_CREDENTIALS",
        "AZURE_CONFIG_DIR",
        "OCI_CLI_CONFIG_FILE",
    };

    /// <summary>앱 시작 시점(CloudPaths.Apply 전)의 클라우드 인증 환경변수 원본</summary>
    private static Dictionary<string, string?>? _initialCloudEnv;

    /// <summary>자식 프로세스 환경변수를 앱 시작 전 클라우드 인증 환경변수 상태로 복원한다</summary>
    internal static void RestoreInitialCloudEnv(IDictionary<string, string?> env, IReadOnlyDictionary<string, string?>? initial)
    {
        if (initial == null) return;
        foreach (var (k, v) in initial)
        {
            if (v == null) env.Remove(k);
            else env[k] = v;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _initialCloudEnv ??= CloudEnvKeys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        // UI 스레드 밖의 예외: 앱이 바로 끝나거나(스레드) 조용히 묻히므로(버려진 Task) 이유만 error.log 에 남긴다 (화면은 건드리지 않는다)
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => ErrorLog.Write($"처리되지 않은 예외 (앱 종료: {ev.IsTerminating}) {ev.ExceptionObject}");
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, ev) => { ErrorLog.Write($"버려진 작업의 예외 {ev.Exception}"); ev.SetObserved(); };

        TypingActivity.Watch();

        try
        {
            // 같은 데이터 폴더에는 한 인스턴스만 — 두 개가 각자 들고 있는 목록으로 저장하면 서로의 변경을 덮어쓴다.
            // 이미 실행 중이면 명령줄(--connect · --claude)을 그쪽에 넘기고(창을 앞으로) 종료
            var restarted = Array.Exists(e.Args, a => a.Equals(WaitPreviousArg, StringComparison.OrdinalIgnoreCase));
            if (!SingleInstance.TryAcquire(AppPaths.RootDir, restarted ? RestartWaitMs : 0))
            {
                var acquired = false;
                if (restarted)
                {
                    // 다시 시작: 끝나 가는 이전 프로세스에 명령줄을 넘기면 "넘김 성공" 으로 이쪽이 끝나고 곧 이전 것도 끝나 앱이 사라진다.
                    // 그래서 넘기지 않고, 이전 프로세스가 끝나지 않으면 알리고 끝낸다
                    ShowPreviousStillRunning();
                }
                else
                {
                    switch (SingleInstance.Forward(AppPaths.RootDir, Environment.GetCommandLineArgs()))
                    {
                        case ForwardResult.Delivered: break;
                        case ForwardResult.Closing:
                            // 닫히는 중(SFTP 편집분 업로드 대기): 넘기면 함께 사라지므로, 끝나기를 기다렸다가 이쪽이 시작한다.
                            // 설정은 이전 프로세스가 끝난 뒤에 읽는다
                            var wait = SingleInstance.WaitWhileClosing(ms => SingleInstance.TryAcquire(AppPaths.RootDir, ms),
                                () => SingleInstance.Forward(AppPaths.RootDir, Environment.GetCommandLineArgs()), RestartWaitMs);
                            acquired = wait == ClosingWait.Acquired;
                            if (wait == ClosingWait.TimedOut) ShowPreviousStillRunning();
                            break;
                        case ForwardResult.NoResponse:
                            L.Init(SettingsStore.Global.Language);
                            Dialog.Show(L.T("Nubis 가 응답하지 않습니다 (이미 실행 중인 프로세스가 멈췄거나 창 없이 남아 있습니다).\n작업 관리자에서 남아 있는 Nubis.exe 를 끝낸 뒤 다시 실행하세요."),
                                "Nubis", MessageBoxButton.OK, MessageBoxImage.Warning);
                            break;
                        default:
                            L.Init(SettingsStore.Global.Language);
                            Dialog.Show(L.T("Nubis 가 이미 실행 중입니다. 실행 중인 창을 사용하세요."), "Nubis", MessageBoxButton.OK, MessageBoxImage.Information);
                            break;
                    }
                }
                if (!acquired)
                {
                    Shutdown();
                    return;
                }
            }
            SingleInstance.StartServer(AppPaths.RootDir, AcceptForwardedArgs);

            CloudPaths.Apply();   // 사용자가 지정한 클라우드 인증 경로를 환경변수로 적용

            // 화면 언어: 처음 실행이면 고르게 하고(한국어 기본), 앱 전체 문구에 적용 (바꾸면 다시 시작해야 적용)
            LanguageWindow.EnsureChosen();
            L.Init(SettingsStore.Global.Language);
            AppPaths.ReportLegacyLeftovers();   // 예전 폴더에 지우지 못하고 남은 평문 서버·계정 파일 (시작 경고로)
            SettingsStore.ConfirmUntrusted = ConfirmUntrustedSettings;
            if (SettingsStore.ReportStartupIssues()) CloudPaths.Apply();   // 확인받은 클라우드 인증 경로 (위에서는 되돌린 값으로 적용했다)
            AuditLog.WriteFailed += OnAuditWriteFailed;

            // 시작 화면 로그인 (설정한 경우). 로그인에 실패·취소하면 메인 창을 열지 않고 종료
            if (!LoginWindow.EnsureAtStartup(out var signedIn, out var pendingLoginAudit))
            {
                Shutdown();
                return;
            }

            // 계정별 프로필: 로그인한 계정(또는 로그인을 껐을 때 소유자)의 폴더로 데이터 위치를 바꾼다.
            // 소유자가 처음 로그인하면 로그인을 켜기 전 공통 폴더의 데이터를 넘겨받는다.
            var cfg = SettingsStore.Global.Login;
            // 소유자 기능이 생기기 전에 로그인을 설정한 경우: 업그레이드 후 처음 로그인한 계정을 소유자로 (기존 데이터를 넘겨받음)
            if (cfg.Enabled && cfg.OwnerKey.Length == 0 && signedIn != null)
            {
                SettingsStore.UpdateGlobal(s => s.Login.OwnerKey = signedIn);
                cfg = SettingsStore.Global.Login;
            }
            if (Profiles.Choose(cfg, signedIn, Profiles.Exists) is { } key)
            {
                Profiles.ActiveKey = key;
                // 로그인이 꺼진 상태에서 OwnerKey 가 비어 있거나 잘못돼 PreviousOwnerKey 로 들어왔으면 소유자 설정을 복구한다
                if (!cfg.Enabled && !Profiles.IsValidKey(cfg.OwnerKey))
                {
                    SettingsStore.UpdateGlobal(s => { s.Login.OwnerKey = key; s.Login.PreviousOwnerKey = ""; });
                    cfg = SettingsStore.Global.Login;
                }
                var dir = Profiles.Dir(key);
                var owner = string.Equals(key, cfg.OwnerKey, StringComparison.OrdinalIgnoreCase);
                // 예전 소유자 프로필을 옮기지 못했으면 이번 실행은 예전 폴더를 그대로 쓴다 (빈 새 폴더로 시작해 데이터가 가려지지 않게).
                // PreviousOwnerKey 가 남아 있어 다음 실행 때 다시 옮긴다
                if (owner && !Profiles.ClaimOwner(cfg, dir, AppPaths.RootDir, AppPaths.UsersDir))
                    dir = Profiles.DirForRun(cfg, dir, AppPaths.UsersDir, claimed: false);
                AppPaths.UseDataDir(dir);
                SettingsStore.UseProfile(inheritGlobal: owner);
                SettingsStore.ReportStartupIssues();
                // 클라우드 인증 경로는 계정별 설정(CloudPaths)이다 — 위 처음 적용은 공통 설정 기준이라 프로필 설정으로 다시 적용
                // (AWS 자격 체인 · OCI_CLI_CONFIG_FILE 등 환경변수가 다른 프로필 값으로 남지 않게)
                CloudPaths.Apply();
            }
            if (pendingLoginAudit is { } audit)
                AuditLog.Write("login", audit.Targets, audit.Action, audit.Detail);

            // vault.json 을 미리 읽는다 — 처음 쓸 때 읽으면 읽기 실패 경고가 시작 경고 창(메인 창 Loaded)에 실리지 않는다
            try { VaultStore.Preload(); } catch { }
            try { K8sStore.Preload(); } catch { }
            // 지난 실행이 비정상 종료해 남은 복호화 kubeconfig (다른 Nubis 가 쓰는 중인 파일은 열려 있어 남는다).
            // 이번에 쓰는 프로필뿐 아니라 공통 폴더와 모든 계정 프로필 (지난 실행이 다른 계정이었을 수 있다)
            try { SecureTempFile.CleanupStale(SecureTempFile.K8sDir); } catch { }
            try { SecureTempFile.CleanupAllStale(AppPaths.RootDir, AppPaths.UsersDir); } catch { }
            // 지난 실행이 남긴 SFTP 임시 폴더 (편집 7일 · 끌어내기 하루 · 열기 2시간 넘게 손대지 않은 것만) — 백그라운드에서, 시작을 늦추지 않게
            _ = SftpPanel.CleanupTempOnStartup();

            var main = new MainWindow();
            MainWindow = main;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            SettingsStore.SaveBlocked += OnSettingsSaveBlocked;
            main.Loaded += (_, _) => Dispatcher.BeginInvoke(ShowSettingsSaveBlockedToast, DispatcherPriority.ApplicationIdle);
            main.Loaded += (_, _) => Dispatcher.BeginInvoke(() => OnMainReady(main), DispatcherPriority.ApplicationIdle);
            main.Show();
            _startupDone = true;
        }
        catch (Exception ex)
        {
            _startupFailed = true;
            ReportUnhandled(ex);
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AuditLog.Flush();   // 잠겨 있어 못 쓴 감사 기록을 한 번 더
        base.OnExit(e);
    }

    /// <summary>다른 사용자가 바꿨을 수 있는 설정을 보여 주고, 내가 정한 값인지 묻는다 (아니요 · Esc 면 되돌린다)</summary>
    private static bool ConfirmUntrustedSettings(string path, IReadOnlyList<string> values) =>
        Dialog.Show(null, L.T("Nubis 설정 파일을 이 PC 의 다른 사용자가 고칠 수 있었거나 다른 폴더에서 옮겨 왔습니다. 아래 설정은 프로그램을 실행하거나 확인 창을 건너뛰게 하는데, 이 Windows 계정으로 저장한 것인지 확인되지 않습니다.\n\n모두 직접 정한 값이면 '예' 를 눌러 그대로 쓰세요. 모르는 값이 있으면 '아니요' 를 누르세요 — 이 계정으로 마지막에 저장한 값(없으면 기본값)으로 되돌립니다."),
            "Nubis", MessageBoxButton.YesNo, MessageBoxImage.Warning, string.Join("\n", values) + "\n\n" + path) == MessageBoxResult.Yes;

    private static void ShowPreviousStillRunning()
    {
        L.Init(SettingsStore.Global.Language);
        Dialog.Show(L.T("이전 Nubis 가 끝나지 않아 다시 시작하지 못했습니다.\n작업 관리자에서 남아 있는 Nubis.exe 가 끝났는지 확인한 뒤 직접 실행하세요."),
            "Nubis", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>메인 창이 뜬 뒤 한 번: 창이 없던 동안 생긴 알림과, 언어·로그인 화면이 떠 있을 때 다른 실행이 넘긴 명령줄을 처리한다</summary>
    private void OnMainReady(Nubis.MainWindow main)
    {
        if (AuditLog.HasPending) OnAuditWriteFailed(_auditInErrorLog);
        if (DataDirGuard.IsOpenToOthers(AppPaths.DataDir) || DataDirGuard.IsOpenToOthers(AppPaths.RootDir))
            Toast.Show(L.F("이 PC 의 다른 사용자가 데이터 폴더를 고칠 수 있습니다: {0}\n본인만 쓸 수 있는 폴더로 옮기세요.", AppPaths.RootDir), ToastKind.Warning, 10000);
        var waiting = _waitingArgs.ToArray();
        _waitingArgs.Clear();
        foreach (var args in waiting)
            if (main.IsLoaded) main.HandleForwardedArgs(args);
    }

    /// <summary>감사 로그를 쓰지 못함 (어느 스레드든) — 메인 창이 아직 없으면 OnMainReady 가 알린다</summary>
    private void OnAuditWriteFailed(bool inErrorLog) => Dispatcher.BeginInvoke(() =>
    {
        _auditInErrorLog = inErrorLog;
        Toast.Show(inErrorLog
            ? L.T("감사 로그(claude_audit.log)에 쓸 수 없습니다. 이 파일을 연 프로그램을 닫으세요. 그동안의 기록은 error.log 에 남습니다.")
            : L.T("감사 로그(claude_audit.log)에 쓸 수 없고 error.log 에도 남기지 못했습니다. 디스크 공간과 데이터 폴더 권한을 확인하세요."), ToastKind.Error, 12000);
    });

    private bool _auditInErrorLog = true;

    private bool _settingsBlockedToastShown;

    /// <summary>settings.json 이 잠겨 저장이 막혔을 때 (어느 스레드든) — UI 스레드에서 한 번 알린다</summary>
    private void OnSettingsSaveBlocked() => Dispatcher.BeginInvoke(ShowSettingsSaveBlockedToast, DispatcherPriority.ApplicationIdle);

    /// <summary>
    /// 시작 때 settings.json 을 읽지 못해(다른 프로그램이 잠금) 이번 실행 내내 저장이 막혔는데 저장을 시도했으면, 실행당 한 번 알린다.
    /// 보안 설정·언어·로그인은 저장 실패를 따로 알리지만 창 크기·테마 같은 나머지 설정은 조용히 사라진다.
    /// </summary>
    private void ShowSettingsSaveBlockedToast()
    {
        if (_settingsBlockedToastShown || !SettingsStore.SaveBlockedSeen || MainWindow is not { IsLoaded: true }) return;
        _settingsBlockedToastShown = true;
        Toast.Show(L.T("이번 실행에서는 설정이 저장되지 않습니다 (settings.json 을 읽지 못함)"), ToastKind.Warning, 8000);
    }

    /// <summary>재시작한 새 프로세스가 이전 프로세스가 끝나기를 기다리는 최대 시간</summary>
    private const int RestartWaitMs = 60000;

    /// <summary>시작 과정(언어·로그인 창, 메인 창 만들기)이 끝났는지 — 그 전에는 보이는 창이 없어도 응답하는 것으로 본다</summary>
    private volatile bool _startupDone;

    /// <summary>시작 과정에서 예외가 발생해 종료 중인지</summary>
    private volatile bool _startupFailed;

    internal static bool ShouldAcceptForwardedArgs(bool startupDone, bool startupFailed, bool hasVisibleWindow) =>
        !startupFailed && (!startupDone || hasVisibleWindow);

    /// <summary>
    /// 파이프 서버 스레드에서 부른다: UI 스레드가 명령을 받아 처리하기 시작하면 Accepted, 닫히는 중이면 Closing.
    /// UI 스레드가 멈췄거나(4초 안에 실행되지 않음) 시작이 끝났는데 보이는 창이 없으면(창 없이 남은 프로세스) NotHandled —
    /// 새로 띄운 쪽이 "응답하지 않음" 안내를 보여준다. 처리 자체(접속·대화 상자)는 기다리지 않는다.
    /// </summary>
    private ForwardReply AcceptForwardedArgs(string[] args)
    {
        var reply = ForwardReply.NotHandled;
        var ready = new System.Threading.ManualResetEventSlim();   // 시간 초과 뒤 UI 스레드가 Set 할 수 있어 Dispose 하지 않는다
        try
        {
            Dispatcher.InvokeAsync(() =>
            {
                reply = ReplyFor(ShouldAcceptForwardedArgs(_startupDone, _startupFailed, HasVisibleWindow()),
                    MainWindow is Nubis.MainWindow { IsClosingAfterUpload: true });
                ready.Set();
                // 닫히는 중이면 창만 앞으로 (업로드 상태·실패 안내가 보이게) — 기다리는 쪽이 1초마다 다시 물으므로 한 번만
                if (reply == ForwardReply.Accepted || (reply == ForwardReply.Closing && !_shownWhileClosing)) OnForwardedArgs(args);
                _shownWhileClosing = reply == ForwardReply.Closing;
            });
        }
        catch { return ForwardReply.NotHandled; }   // Dispatcher 가 이미 종료됨
        return ready.Wait(4000) ? reply : ForwardReply.NotHandled;
    }

    private bool _shownWhileClosing;

    internal static ForwardReply ReplyFor(bool accept, bool closing) =>
        !accept ? ForwardReply.NotHandled : closing ? ForwardReply.Closing : ForwardReply.Accepted;

    // 메인 창이 뜨기 전에 다른 실행이 넘긴 명령줄 (OnMainReady 가 처리)
    private readonly List<string[]> _waitingArgs = new();

    /// <summary>처리할 것이 있는 명령줄만 둔다. 기다리는 동안 같은 바로 가기를 여러 번 눌러도 한 번만 접속하게 같은 것은 버린다</summary>
    internal static void KeepForLater(List<string[]> waiting, string[] args)
    {
        if (args.Length <= 1 || waiting.Count >= 16 || waiting.Any(w => w.Skip(1).SequenceEqual(args.Skip(1)))) return;
        waiting.Add(args);
    }

    private bool HasVisibleWindow()
    {
        foreach (Window w in Windows)
            if (w.IsVisible) return true;
        return false;
    }

    /// <summary>다른 인스턴스가 넘긴 명령줄: 메인 창이 있으면 앞으로 가져와 처리, 아직 로그인 화면이면 그 창만 앞으로 가져오고 명령줄은 메인 창이 뜬 뒤 처리</summary>
    private void OnForwardedArgs(string[] args)
    {
        if (MainWindow is Nubis.MainWindow main && main.IsLoaded) { main.HandleForwardedArgs(args); return; }
        KeepForLater(_waitingArgs, args);
        foreach (Window w in Windows)
        {
            if (!w.IsVisible) continue;
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            break;
        }
    }

    /// <summary>앱을 다시 시작 (언어·로그인 설정을 바꾼 뒤). 같은 환경변수(NUBIS_DATA_DIR 등)로 새로 띄우고 지금 것은 끈다</summary>
    /// <returns>false = 다시 시작하지 않았다 (SFTP 로 편집 중인 탭이 있어 알렸거나, 저장하지 않은 호스트 편집을 버리지 않기로 함)</returns>
    public static bool Restart()
    {
        if (Current.MainWindow is Nubis.MainWindow main && main.RestartBlockedByEdits()) return false;
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null)
            {
                Dialog.Show(L.T("실행 파일 경로를 확인할 수 없어 다시 시작하지 못했습니다. 직접 닫고 다시 실행하세요."),
                    "Nubis", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            // 새 프로세스는 이 프로세스가 끝나 단일 인스턴스 잠금이 풀릴 때까지 기다렸다가 시작한다
            var psi = new System.Diagnostics.ProcessStartInfo(exe, WaitPreviousArg) { UseShellExecute = false };
            RestoreInitialCloudEnv(psi.Environment, _initialCloudEnv);
            if (System.Diagnostics.Process.Start(psi) == null)
            {
                Dialog.Show(L.T("새 Nubis 프로세스를 시작하지 못했습니다. 직접 닫고 다시 실행하세요."),
                    "Nubis", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }
        catch (Exception ex)
        {
            Dialog.Show(L.F("다시 시작하지 못했습니다: {0}", ex.Message),
                "Nubis", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        if (Current.MainWindow is Nubis.MainWindow mw) mw._restarting = true;
        Current.Shutdown();
        return true;
    }

    private static void ReportUnhandled(Exception ex)
    {
        ErrorLog.Write(ex.ToString());
        ShowErrorOnce(() =>
        {
            // 데이터 폴더가 없으면 저장된 언어도 읽을 수 없다 — Windows 언어로
            if (Unwrap(ex) is DataDirUnavailableException)
                L.Init(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko" ? L.Korean : L.English);
            Dialog.Show(UserMessage(ex), L.T("Nubis 오류"), MessageBoxButton.OK, MessageBoxImage.Error);
        });
    }

    private static bool _errorShown;

    /// <summary>오류 창이 떠 있는 동안 난 다른 오류는 창을 겹쳐 띄우지 않는다 (error.log 에는 모두 남는다). UI 스레드에서만 부른다. 띄웠으면 true</summary>
    internal static bool ShowErrorOnce(Action show)
    {
        if (_errorShown) return false;
        _errorShown = true;
        try { show(); }
        finally { _errorShown = false; }
        return true;
    }

    /// <summary>정적 초기화 실패("The type initializer for … threw an exception")의 진짜 원인</summary>
    private static Exception Unwrap(Exception ex)
    {
        while (ex is TypeInitializationException { InnerException: { } inner }) ex = inner;
        return ex;
    }

    internal static string UserMessage(Exception ex) => Unwrap(ex) switch
    {
        DataDirUnavailableException { InnerException: UnauthorizedAccessException } d => L.F("데이터 폴더를 열 권한이 없습니다: {0}\n({1})\n\n다른 PC 나 다시 설치하기 전의 Windows 에서 쓰던 폴더면, 폴더 속성 → 보안에서 지금 Windows 계정에 '모든 권한' 을 준 뒤 다시 실행하세요.", d.Dir, d.Message.Split('\n')[0].Trim()),
        DataDirUnavailableException d => L.F("데이터 폴더를 열거나 만들 수 없습니다: {0}\n({1})\n\n드라이브가 연결돼 있는지, 환경 변수 NUBIS_DATA_DIR 의 경로가 맞는지 확인한 뒤 다시 실행하세요.", d.Dir, d.Message.Split('\n')[0].Trim()),
        var e => e.Message,
    };

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportUnhandled(e.Exception);
        e.Handled = true;
        if ((!_startupDone || _startupFailed) && !HasVisibleWindow())
        {
            _startupFailed = true;
            Shutdown();
        }
    }
}
