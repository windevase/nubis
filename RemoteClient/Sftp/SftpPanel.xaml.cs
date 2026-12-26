using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Nubis;

public sealed class SftpItem
{
    // 행 아이콘 · 이름 색 (기본값은 디자인 토큰과 같은 값 — 앱 리소스가 없는 테스트에서도 쓰이게). EnsureStatics 가 토큰 값으로 맞춘다
    private static Brush DirBrush = Frozen(Color.FromRgb(0xF5, 0xB7, 0x40));    // Warning (노랑 폴더)
    private static Brush FileBrush = Frozen(Color.FromRgb(0xA0, 0xA6, 0xB4));   // TextSecondary
    private static Brush LinkBrush = Frozen(Color.FromRgb(0x5B, 0x93, 0xFF));   // Info (파랑 링크)
    private static Brush NameDefaultBrush = Frozen(Color.FromRgb(0xED, 0xEF, 0xF4));   // TextPrimary
    private static Brush HiddenNameBrush = Frozen(Color.FromRgb(0x71, 0x77, 0x89));    // TextTertiary (숨김 파일)
    private static bool _themed;
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    /// <summary>
    /// 붓(정적 필드)을 UI 스레드에서 먼저 만든다 — 항목은 백그라운드에서 만들므로, 그쪽에서 처음 만들면 SolidColorBrush 가
    /// 스레드 풀 스레드에 Dispatcher(숨은 메시지 창 포함)를 새로 만들어 남긴다.
    /// 색은 앱 리소스(Tokens.xaml)에서 한 번 읽어 고정(Freeze)한 사본을 쓴다 — 행마다 리소스를 찾지 않게
    /// </summary>
    internal static void EnsureStatics()
    {
        if (_themed) return;
        _themed = true;
        DirBrush = Themed("Warning", DirBrush);
        FileBrush = Themed("TextSecondary", FileBrush);
        LinkBrush = Themed("Info", LinkBrush);
        NameDefaultBrush = Themed("TextPrimary", NameDefaultBrush);
        HiddenNameBrush = Themed("TextTertiary", HiddenNameBrush);
    }

    private static Brush Themed(string key, Brush fallback) =>
        Application.Current?.TryFindResource(key) is SolidColorBrush b ? Frozen(b.Color) : fallback;

    public required string Name { get; init; }
    public required string FullName { get; init; }
    public bool IsDir { get; init; }
    public bool IsLink { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Perms { get; init; } = "";
    /// <summary>소켓·FIFO·장치 파일 (링크면 가리키는 대상 기준) — 열기·편집·다운로드하지 않는다 (/dev/zero 처럼 끝없이 읽히거나 멈춤)</summary>
    public bool IsSpecial { get; init; }

    public string Glyph => IsDir ? "" : IsLink ? "" : "";
    public Brush GlyphBrush => IsDir ? DirBrush : IsLink ? LinkBrush : FileBrush;
    /// <summary>이름 글자색 — 숨김 파일(점으로 시작)은 흐리게</summary>
    public Brush NameBrush => SftpPanel.IsHiddenName(Name) ? HiddenNameBrush : NameDefaultBrush;
    public string SizeText => IsDir ? "" : SftpPanel.HumanSize(Size);
    public string ModifiedText => Modified == default ? "" : Modified.ToString("yyyy-MM-dd HH:mm");
    public string ToolTipText => $"{FullName}\n{Perms}  {(IsDir ? L.T("폴더") : SftpPanel.HumanSize(Size))}";
}

/// <summary>
/// SSH 탭 왼쪽의 SFTP 파일 패널. 터미널의 SSH 연결 위에 SFTP 채널을 열고(다시 인증하지 않음),
/// 그럴 수 없으면 터미널이 로그인한 계정으로 별도 SFTP 연결을 연다.
/// 업로드: 탐색기에서 끌어다 놓기(폴더 행 위에 놓으면 그 폴더로) / 버튼,
/// 다운로드: 탐색기로 끌어내기 / 버튼(폴더 선택), 파일 더블클릭: 임시 폴더로 받아 열기.
/// </summary>
public partial class SftpPanel : UserControl
{
    private readonly Func<(HostEntry Host, string User, string Password)?> _getAuth;
    private readonly Func<Task<string?>>? _getTerminalCwd;
    private readonly Func<SshClient?>? _getShell;
    private SftpClient? _client;
    private string _cwd = "";
    private string _home = "/";
    private CancellationTokenSource? _cts;
    private bool _busy;
    private readonly object _transferLock = new();
    private Task _activeTransfer = Task.CompletedTask;

    private async Task<T> RunTrackedTransferAsync<T>(Func<Task<T>> work)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_transferLock)
        {
            var prev = _activeTransfer;
            _activeTransfer = prev.IsCompleted ? tcs.Task : Task.WhenAll(prev, tcs.Task);
        }
        try { return await work(); }
        finally { tcs.TrySetResult(); }
    }

    private Task RunTrackedTransferAsync(Func<Task> work) =>
        RunTrackedTransferAsync(async () => { await work(); return true; });

    public event Action? CloseRequested;

    /// <param name="getAuth">터미널이 로그인에 성공한 호스트·계정 (아직이면 null)</param>
    /// <param name="getTerminalCwd">터미널의 현재 폴더 (모르면 null)</param>
    /// <param name="getShell">터미널의 SSH 연결 — 이 위에 SFTP 채널을 연다</param>
    public SftpPanel(Func<(HostEntry, string, string)?> getAuth, Func<Task<string?>>? getTerminalCwd = null, Func<SshClient?>? getShell = null)
    {
        InitializeComponent();
        SftpItem.EnsureStatics();
        _getAuth = getAuth;
        _getTerminalCwd = getTerminalCwd;
        _getShell = getShell;
    }

    /// <summary>
    /// 같은 터미널 연결에서 잠깐 쓰는 채널(서버 모니터 명령 · OS 배포판 읽기) — 터미널 연결 위에 채널을 못 열었을 때
    /// 이것들이 돌고 있었으면 끝나길 기다렸다 한 번 더 연다 (<see cref="ChannelGate"/>)
    /// </summary>
    public Func<IEnumerable<Task?>>? TransientChannels { get; set; }

    /// <summary>
    /// 사용자 전환(sudo)에서 먼저 시도할 "로그인 비밀번호". 터미널이 저장된 비밀번호를 SSH 키의 암호로 썼다면 그 값은 서버(sudo) 비밀번호가 아니므로
    /// 빈 문자열을 돌려준다 (비밀번호 입력 창으로 묻는다). 지정하지 않으면(null) getAuth 의 비밀번호
    /// </summary>
    public Func<string>? SudoLoginPassword { get; set; }

    /// <summary>같은 서버의 원래 주소들 (원래 Address · PrivateIp · PublicIp) — 탭이 접속 주소를 바꿨어도 별도 연결의 호스트키를 다른 주소에 저장된 값과 비교한다</summary>
    public Func<IEnumerable<string?>>? SiblingAddresses { get; set; }

    /// <summary>원격 홈 폴더 (연결 전이면 "/")</summary>
    public string Home => _home;
    /// <summary>연결해서 목록을 한 번 이상 열었음 (Home 이 실제 값)</summary>
    public bool IsOpen => _cwd.Length > 0;

    /// <summary>터미널이 cd 한 폴더로 따라가기 (전송 중이거나 이미 그 폴더로 가는 중이면 무시)</summary>
    public async Task FollowAsync(string path)
    {
        if (_cwd.Length == 0) return;
        // 이미 있는(가는 중인) 폴더 — 터미널이 다른 폴더로 옮겼으니 실패 기억도 지운다 (권한을 고친 뒤 그 폴더로 다시 가면 따라가게)
        if (path == (_navTarget ?? _cwd)) { _pendingFollow = null; _followFailed = null; return; }
        // 직전에 따라가다 열지 못한 폴더 — 프롬프트마다 오는 OSC 7 이 같은 실패 목록 읽기를 반복하지 않게
        if (!ShouldFollow(path, _navTarget ?? _cwd, _followFailed)) return;
        // 전송 중에는 바로 가지 않고 기억해 뒀다가 전송이 끝나면 간다 (EndTransfer) — 전송 중 cd 가 무시돼 패널이 옛 폴더에 남지 않게
        if (_busy) { _pendingFollow = path; return; }
        await NavigateAsync(path, fromFollow: true);
    }

    /// <summary>따라가기로 열다 실패한 마지막 폴더 — 같은 폴더로 연달아 따라가지 않는다. 다른 폴더·이동 성공·직접 이동·연결 재생성 때 지운다</summary>
    private string? _followFailed;

    /// <summary>따라가기 대상을 시도할지 (직전에 따라가다 실패한 폴더와 같으면 false). UI 독립 판정</summary>
    internal static bool ShouldFollow(string path, string? current, string? failed) =>
        path.Length > 0 && path != current && path != failed;

    /// <summary>전송 중에 터미널이 이동한 폴더 — 전송이 끝나면 그리로 간다 (사용자가 직접 이동하면 버린다)</summary>
    private string? _pendingFollow;

    private async void OnTerminalCwd(object sender, RoutedEventArgs e)
    {
        try
        {
            var p = _getTerminalCwd == null ? null : await _getTerminalCwd();
            if (string.IsNullOrEmpty(p))
            {
                ShowStatus(L.T("터미널 현재 폴더를 알 수 없습니다. 프롬프트에서 경로를 읽을 수 없고, 셸이 현재 폴더를 알려주지 않습니다(OSC 7)."));
                return;
            }
            if (!_closed) await NavigateAsync(p);
        }
        catch (Exception ex)
        {
            if (!_closed) ShowStatus(L.F("열 수 없습니다: {0}", ex.Message), kind: ToastKind.Error);
        }
    }

    // ===================== 연결 / 탐색 =====================

    public async Task OpenAsync()
    {
        if (_cwd.Length > 0) return;
        try
        {
            await ClientAsync();
            await NavigateAsync(_home);
        }
        catch (Exception ex) { ShowMessage(ex.Message); }
    }

    /// <summary>터미널이 다시 연결된 뒤: 열려 있으면 지금 폴더 목록을 새 연결로 다시 읽고, 아직 못 열었으면 연다</summary>
    public Task RefreshAsync() => _cwd.Length > 0 ? NavigateAsync(_cwd) : OpenAsync();

    // SFTP 연결 열기는 한 번에 하나만 — 동시에 부른 쪽마다 연결을 열면 sudo 비밀번호 창이 두 번 뜨고 채널이 샌다.
    // 목록 읽기(NavigateAsync)도 같은 잠금 안에서 해, 사용자 전환(RunAsAsync)이 쓰는 중인 연결을 닫지 않게 한다
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    /// <summary>패널이 닫힘 (탭 닫힘) — 이후 연 연결은 바로 닫는다</summary>
    private bool _closed;
    /// <summary>
    /// 별도 연결이 다시 시도하면 안 되는 이유로 실패함 (사용자에게 보일 문구) — 인증 거부·취소, 또는 비밀번호·OTP 를 보낸 뒤의 실패.
    /// 터미널이 다시 연결될 때(ResetRunAs)까지 다시 시도하지 않는다 (OTP 창 반복·계정 잠금 방지)
    /// </summary>
    private string? _separateFailed;

    /// <summary>
    /// 별도 연결 실패 안내. SftpClient 는 로그인에 성공한 뒤 SFTP 서브시스템까지 여는데, 그 단계의 실패(SFTP 를 지원하지 않는 서버 등)를
    /// 인증 실패로 알리면 멀쩡한 계정을 의심하게 된다
    /// </summary>
    /// <param name="authenticated">실패했을 때 서버가 이미 로그인을 받아들였는가</param>
    internal static string SeparateFailureText(string reason, bool authenticated) =>
        authenticated ? L.F("로그인은 됐지만 서버에서 SFTP 를 열지 못했습니다: {0}", reason)
                      : L.F("별도 SFTP 연결의 인증에 실패했습니다: {0}", reason);

    private async Task<SftpClient> ClientAsync()
    {
        if (_client is { IsConnected: true } ready) return ready;
        await _clientLock.WaitAsync();
        try { return await ClientCoreAsync(); }
        finally { _clientLock.Release(); }
    }

    /// <summary>연결을 연다 — _clientLock 을 잡은 상태에서만 호출</summary>
    private async Task<SftpClient> ClientCoreAsync()
    {
        if (_closed) throw new OperationCanceledException();
        if (_client is { IsConnected: true } ready) return ready;   // 기다리는 동안 다른 쪽이 열었음
        var auth = _getAuth() ?? throw new InvalidOperationException(L.T("터미널 로그인이 끝난 뒤 사용할 수 있습니다.\n잠시 후 새로고침을 누르세요."));
        // 터미널이 끊겨 있거나 다시 연결하는 중이면 기다린다 — 그 사이 새로고침·편집 저장이 별도 로그인(OTP 창)을 띄우지 않게
        if (_getShell != null && _getShell() is not { IsConnected: true })
            throw new InvalidOperationException(L.T("터미널 연결을 기다리는 중입니다. 터미널이 다시 연결된 뒤 새로고침을 누르세요."));
        var old = _client;   // 터미널이 재연결돼 이미 끊긴 채널일 수 있다
        _client = null;
        DisposeLater(old);

        var client = await OpenClientAsync(auth);
        if (_closed)
        {
            // 연결하는 동안 패널이 닫힘 — Close 가 놓친 연결이므로 여기서 닫는다
            DisposeLater(client);
            throw new OperationCanceledException();
        }
        _client = client;
        return client;
    }

    /// <summary>SFTP 요청 하나의 응답 대기 한도 — 터미널 공유·sudo·별도 연결 모두 같은 값</summary>
    private static readonly TimeSpan SftpOperationTimeout = TimeSpan.FromSeconds(60);

    private async Task<SftpClient> OpenClientAsync((HostEntry Host, string User, string Password) auth)
    {
        // 0) 터미널이 다른 사용자로 전환돼 있으면 그 권한으로 (sudo, SftpPanel.RunAs.cs)
        if (await OpenRunAsAsync(auth) is { } runAs)
        {
            runAs.OperationTimeout = SftpOperationTimeout;   // 멈춘 채널에서 무한정 기다리지 않게 (별도 연결과 같은 값)
            return runAs;
        }

        // 1) 터미널 연결 위에 SFTP 채널 — 인증을 다시 하지 않는다 (OTP 서버에서 두 번 묻지 않게)
        var shell = _getShell?.Invoke();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // 시도를 시작할 때 돌던 잠깐 쓰는 채널 — 실패 직후 그것이 끝나 버려도(채널이 막 비었음) 한 번 더 열어 본다
            var busyAtStart = ChannelGate.Pending(TransientChannels?.Invoke());
            try
            {
                if (await Task.Run(() => SharedSftpClient.TryOpen(shell)) is { } shared)
                {
                    shared.OperationTimeout = SftpOperationTimeout;
                    _home = shared.WorkingDirectory;
                    return shared;
                }
                break;   // 공유할 수 없음 (지원 안 됨 · 끊김)
            }
            catch (Exception ex)
            {
                // 서버의 세션 수 제한(MaxSessions) 등. 같은 연결에서 잠깐 쓰는 채널(서버 모니터 · OS 읽기)이 그 순간 자리를 차지했으면
                // 끝나길 기다렸다 한 번 더 — 그래도 안 되면 별도 연결로 넘어간다 (채널 열기만 다시 하고 인증은 다시 하지 않는다)
                Debug.WriteLine($"SFTP 채널을 터미널 연결에서 열지 못함: {ex.Message}");
                if (attempt > 0 || shell is not { IsConnected: true } ||
                    !await ChannelGate.WaitBeforeRetryAsync(busyAtStart, TransientChannels?.Invoke(), ChannelGate.TransientWait)) break;
                if (_closed) throw new OperationCanceledException();   // 기다리는 동안 패널(탭)이 닫힘 — 별도 연결로 넘어가지 않는다
            }
        }

        // 2) 별도 연결 — 서버가 OTP 등을 요구하면 다시 묻는다.
        //    점프 서버를 거치는 호스트는 터미널 연결 공유로만 (점프 서버를 건너뛰고 직접 붙지 않게)
        if (auth.Host.Jump != null)
            throw new InvalidOperationException(L.T("점프 서버를 거치는 호스트는 터미널 연결 위에서만 SFTP 를 열 수 있습니다. 터미널이 연결된 뒤 새로고침을 누르세요."));
        // 앞서 인증이 거부·취소됐거나 비밀번호·OTP 를 보낸 뒤 실패했으면 다시 묻지 않는다
        if (_separateFailed != null)
            throw new InvalidOperationException(_separateFailed + "\n" + L.T("터미널이 다시 연결될 때까지 다시 시도하지 않습니다."));
        var target = $"SFTP · {auth.User}@{auth.Host.DisplayName} ({auth.Host.Address})";
        var prompter = new AuthPrompter(req => Dispatcher.Invoke(() => AuthPromptDialog.Ask(Window.GetWindow(this), target, req)));
        var buildInfo = new AuthBuildInfo();
        var connInfo = SshAuth.Build(auth.Host, auth.User, auth.Password, prompter: prompter, info: buildInfo, originalAddresses: SiblingAddresses?.Invoke());
        var client = new SftpClient(connInfo)
        {
            // 끊긴 연결을 알아채고, 응답 없는 서버에서 무한정 멈추지 않게
            KeepAliveInterval = TimeSpan.FromSeconds(30),
            OperationTimeout = SftpOperationTimeout,
        };
        string? keyError = null;
        // 탭이 접속 주소를 공인 IP 로 바꿨을 수 있어, 원래 주소(사설 등)에 저장된 호스트키도 같은 서버의 다른 주소로 비교한다
        client.HostKeyReceived += (_, e) => e.CanTrust = (keyError = SshAuth.VerifyAcceptNew(auth.Host, e, SiblingAddresses?.Invoke())) == null;
        prompter.Attach(client);
        try
        {
            // Detach 는 Dispose 보다 먼저 — 닫힌 클라이언트의 ConnectionInfo 를 건드리면 ObjectDisposedException 이 진짜 오류(호스트 키·인증)를 가린다
            try { await Task.Run(() => SshConnect.Connect(client)); }
            finally { try { prompter.Detach(client); } catch { } }
        }
        catch when (keyError != null) { SshAuth.DisposeClient(client); throw new InvalidOperationException(keyError); }
        // 인증 실패·취소, 그리고 비밀번호·OTP 답을 보낸 뒤의 끊김·시간 초과·시도 횟수 초과 — 다시 시도하면 비밀번호와 새 Push·OTP 가 또 나간다
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshAuthenticationException || prompter.Cancelled || SshFailure.IsPermanent(ex, prompter.AuthStarted))
        {
            SshAuth.DisposeClient(client);
            // 로그인은 됐는데 그 뒤(SFTP 서브시스템 열기)에 실패한 것은 인증 실패가 아니다 — 다시 시도하지 않는 것은 같다 (OTP 를 또 묻게 됨)
            var loggedIn = connInfo.IsAuthenticated && ex is not Renci.SshNet.Common.SshAuthenticationException;
            _separateFailed = SeparateFailureText(ex.Message, loggedIn);
            var notice = !loggedIn && buildInfo.PasswordUsedAsKeyPassphrase ? "\n" + SshAuth.PasswordUsedAsKeyPassphraseNotice() : "";
            throw new InvalidOperationException(_separateFailed + "\n" + L.T("터미널이 다시 연결될 때까지 다시 시도하지 않습니다.") + notice, ex);
        }
        // 키로만 로그인해 다시 시도해도 되는 경우 — 그래도 로그인 뒤의 실패임을 알린다
        catch (Exception ex) when (connInfo.IsAuthenticated)
        {
            SshAuth.DisposeClient(client);
            throw new InvalidOperationException(SeparateFailureText(ex.Message, authenticated: true), ex);
        }
        catch { SshAuth.DisposeClient(client); throw; }
        _home = client.WorkingDirectory;
        return client;
    }

    /// <summary>연결 닫기는 UI 스레드를 막지 않게 백그라운드에서</summary>
    private static void DisposeLater(SftpClient? c)
    {
        if (c == null) return;
        Task.Run(() => SshAuth.DisposeClient(c));
    }

    // 이동 요청 번호 — 빠르게 연달아 이동하면(터미널에서 cd 를 이어서 친 경우) 마지막 요청의 목록만 화면에 반영
    private int _navSeq;
    private string? _navTarget;
    /// <summary>진행 중인 목록 읽기 — 더 나중 이동이 들어오거나 탭이 닫히면 멈춘다 (큰 폴더 때문에 다음 이동이 연결 잠금을 기다리지 않게)</summary>
    private CancellationTokenSource? _navCts;

    /// <param name="select">목록을 연 뒤 이 경로의 항목을 골라 보이게 (방금 만든 폴더·이름을 바꾼 항목)</param>
    private async Task NavigateAsync(string path, string? select = null, bool fromFollow = false)
    {
        var seq = ++_navSeq;
        _navTarget = path;
        if (!fromFollow) _followFailed = null;   // 사용자가 직접 이동·새로 고침 — 막지 않고 기억도 지운다
        _pendingFollow = null;   // 직접 이동했거나 따라가는 중 — 전송 중 기억해 둔 터미널 폴더는 버린다
        var nav = new CancellationTokenSource();
        _navCts?.Cancel();
        _navCts = nav;
        try
        {
            List<ISftpFile> files = [];
            var truncated = false;
            var linkTarget = new System.Collections.Concurrent.ConcurrentDictionary<string, SftpFileAttributes>();
            // 목록을 읽는 동안 연결을 잡아 둔다 — 사용자 전환(RunAsAsync)이 쓰는 중인 연결을 닫지 않게
            await _clientLock.WaitAsync();
            try
            {
                if (seq != _navSeq) return;   // 기다리는 동안 더 나중 이동이 들어옴
                var c = await ClientCoreAsync();
                path = NormalizeNavigateTarget(path, _cwd, _home);
                _navTarget = path;
                (files, truncated) = await Task.Run(() => ListCappedAsync(c, path, nav.Token));
                if (seq != _navSeq) return;
                // 심볼릭 링크가 폴더인지는 링크마다 서버에 물어야 한다 — 차례로 물으면 /etc·/usr/lib 처럼 링크가 많은 폴더가 느려 병렬로
                await Task.Run(() => Parallel.ForEach(files.Where(f => f.IsSymbolicLink), new ParallelOptions { MaxDegreeOfParallelism = 8 }, (f, state) =>
                {
                    // 더 나중 이동이 들어왔거나 탭이 닫힘 — 남은 링크는 묻지 않는다. 링크가 수천 개인 폴더(/usr/lib/x86_64-linux-gnu 등)에서
                    // 쓸모없어진 목록 때문에 연결 잠금을 수십 초 잡아 다음 이동·전송이 기다리지 않게
                    if (Volatile.Read(ref _navSeq) != seq || _closed) { state.Stop(); return; }
                    try { linkTarget[f.FullName] = c.GetAttributes(f.FullName); } catch { }
                }));
            }
            finally { _clientLock.Release(); }
            if (seq != _navSeq || _closed) return;
            // 항목 만들기는 백그라운드에서 — 수만 개짜리 폴더(/usr/lib 등)에서 UI 스레드를 잡지 않게 (SftpItem 의 붓은 고정(Freeze)돼 스레드와 무관)
            var items = await Task.Run(() => files.Select(f =>
            {
                var logicalPath = Combine(path, f.Name);
                var t = f.IsSymbolicLink && linkTarget.TryGetValue(f.FullName, out var a) ? a : null;
                return new SftpItem
                {
                    Name = f.Name, FullName = logicalPath, IsLink = f.IsSymbolicLink,
                    IsDir = t?.IsDirectory ?? f.IsDirectory,
                    IsSpecial = t != null
                        ? IsSpecialFile(t.IsSocket, t.IsNamedPipe, t.IsCharacterDevice, t.IsBlockDevice)
                        : !f.IsSymbolicLink && IsSpecialFile(f.IsSocket, f.IsNamedPipe, f.IsCharacterDevice, f.IsBlockDevice),
                    // 파일을 가리키는 링크는 링크 길이(몇 바이트)가 아니라 대상의 크기 — 크기 정렬·큰 파일 확인이 맞게
                    Size = t is { IsDirectory: false } ? t.Size : f.Length, Modified = f.LastWriteTime, Perms = Perms(f),
                };
            }).ToList());
            if (seq != _navSeq || _closed) return;   // 만드는 동안 더 나중 이동이 들어왔거나 탭이 닫힘

            _navTarget = null;
            _followFailed = null;
            var sameFolder = path == _cwd;
            _cwd = path;
            PathBox.Text = path;
            SetItems(items, keepSelection: sameFolder, select);   // 정렬·숨김 파일 표시 (SftpPanel.List.cs)
            if (truncated) ShowStatus(L.F("항목이 너무 많아 처음 {0}개만 표시합니다: {1}", MaxListEntries, path), kind: ToastKind.Warning);
            RetryPendingEdits();   // 연결이 살아 있음을 확인 — 끊긴 동안 못 올린 편집 저장분을 다시 올린다
        }
        catch (Exception ex)
        {
            if (seq != _navSeq || _closed) return;   // 더 나중 이동이 진행 중이거나 탭이 닫힘
            _navTarget = null;
            if (fromFollow) _followFailed = path;
            PathBox.Text = _cwd;
            // 보이는 목록 위에 겹치지 않게 상태 줄로. 터미널을 따라가다 실패한 것은 사용자가 누른 것이 아니므로 토스트 없이
            if (FileList.Items.Count > 0) ShowStatus(L.F("열 수 없습니다: {0}", ex.Message.Contains(path, StringComparison.Ordinal) ? ex.Message : $"{path} — {ex.Message}"), keepIfBusy: true, kind: fromFollow ? ToastKind.Info : ToastKind.Warning);
            else ShowMessage(L.F("열 수 없습니다: {0}", ex.Message));
        }
    }

    // 목록 자리 안내 아이콘 (Segoe Fluent Icons)
    internal const string GlyphError = "";        // Warning
    internal const string GlyphEmptyFolder = "";  // Folder
    internal const string GlyphHiddenOnly = "";   // Hide

    /// <summary>목록 자리 가운데 안내 (null = 숨김). glyph = 위에 보일 아이콘 (기본: 경고)</summary>
    private void ShowMessage(string? text, string glyph = GlyphError)
    {
        MessageText.Text = text ?? "";
        MessageIcon.Text = glyph;
        MessagePanel.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string Perms(ISftpFile f) =>
        (f.IsDirectory ? "d" : f.IsSymbolicLink ? "l" : "-") +
        (f.OwnerCanRead ? "r" : "-") + (f.OwnerCanWrite ? "w" : "-") + (f.OwnerCanExecute ? "x" : "-") +
        (f.GroupCanRead ? "r" : "-") + (f.GroupCanWrite ? "w" : "-") + (f.GroupCanExecute ? "x" : "-") +
        (f.OthersCanRead ? "r" : "-") + (f.OthersCanWrite ? "w" : "-") + (f.OthersCanExecute ? "x" : "-");

    /// <summary>이동 대상 경로를 절대 경로로 정규화한다 (빈 값·상대 경로는 _cwd/_home 기준으로 보정, 항상 '/' 로 시작)</summary>
    internal static string NormalizeNavigateTarget(string path, string cwd, string home)
    {
        var safeHome = string.IsNullOrWhiteSpace(home) ? "/" : (home.StartsWith('/') ? home : ResolvePathInput(home, "", "/"));
        var given = path ?? "";
        if (string.IsNullOrWhiteSpace(given)) return safeHome;
        // 절대 경로는 목록·터미널에서 온 정확한 값이다 — 이름 끝의 공백도 이름이므로 떼지 않는다 (경로 칸 입력은 OnPathKeyDown 이 이미 다듬음)
        var resolved = ResolvePathInput(given, cwd, safeHome, trim: !given.StartsWith('/'));
        return resolved.StartsWith('/') ? resolved : safeHome;
    }

    public static string Combine(string dir, string name) => dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public static string ParentPath(string path)
    {
        var p = path.TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    public static string HumanSize(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{b / 1024.0 / 1024:0.#} MB",
        _ => $"{b / 1024.0 / 1024 / 1024:0.##} GB",
    };

    private List<SftpItem> Selected() => FileList.SelectedItems.Cast<SftpItem>().ToList();

    // ===================== 툴바 / 키보드 =====================

    private async void OnUp(object sender, RoutedEventArgs e) => await NavigateAsync(ParentPath(_cwd));
    private async void OnHome(object sender, RoutedEventArgs e) => await NavigateAsync(_home);
    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private async void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // 입력을 버리고 지금 폴더로 되돌린 뒤 목록으로 — 고치다 만 경로가 칸에 남지 않게
            PathBox.Text = _navTarget ?? _cwd;
            e.Handled = true;
            FocusListRow();
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        // ~ · ~/x · 상대 경로(현재 폴더 기준) · . / .. 를 절대 경로로 바꿔서 간다
        var p = PathBox.Text.Trim();
        if (p.Length > 0) await NavigateAsync(ResolvePathInput(p, _cwd, _home));
    }

    private async void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not SftpItem item) return;
        if (item.IsDir) await NavigateAsync(item.FullName);
        else await EditFileAsync(item);
    }

    private async void OnListKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when FileList.SelectedItem is SftpItem item:
                if (item.IsDir) await NavigateAsync(item.FullName); else await EditFileAsync(item);
                break;
            case Key.Back:
                if (_cwd.Length == 0) await RefreshAsync();
                else await NavigateAsync(ParentPath(_cwd));
                break;
            case Key.F5: await RefreshAsync(); break;
            case Key.Delete: OnDelete(sender, e); break;
            case Key.F2: OnRename(sender, e); break;
            case Key.H when Keyboard.Modifiers == ModifierKeys.Control: ToggleHidden(); break;
            default: return;
        }
        e.Handled = true;
    }
}
