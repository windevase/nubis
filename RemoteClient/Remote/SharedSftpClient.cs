using System;
using System.Reflection;
using System.Security.Cryptography;
using Renci.SshNet;

namespace Nubis;

/// <summary>
/// 터미널의 SSH 연결 위에 SFTP 채널만 하나 더 여는 클라이언트 (OpenSSH ControlMaster 와 같은 방식).
/// 인증을 다시 하지 않으므로 OTP 를 요구하는 서버에서도 SFTP 를 열 때 다시 묻지 않는다.
///
/// SSH.NET 은 세션 공유 API 를 공개하지 않아, BaseClient 의 internal 속성 Session 에 터미널 세션을 리플렉션으로 넣는다.
/// 그러면 Connect 가 새 연결을 만들지 않고 기존 세션에서 SFTP 서브시스템만 연다.
/// 이 클라이언트를 닫을 때는 SFTP 채널만 닫고 세션은 놓아준다 — 세션은 터미널의 것이다.
/// SSH.NET 이 바뀌어 속성을 찾지 못하면 <see cref="Supported"/> 가 false 이고 호출하는 쪽은 별도 연결로 넘어간다.
/// </summary>
public sealed class SharedSftpClient : SftpClient, ISharedConnection
{
    private static readonly PropertyInfo? SessionProperty =
        typeof(BaseClient).GetProperty("Session", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static readonly PropertyInfo? IsConnectedProperty =
        SessionProperty?.PropertyType.GetProperty("IsConnected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    /// <summary>세션 공유가 가능한 SSH.NET 버전인가 (업데이트로 내부 구조가 바뀌었는지 테스트가 확인)</summary>
    public static bool Supported => SessionProperty is { GetMethod: not null, SetMethod: not null };

    /// <summary>sudo 로 바꾼 사용자의 홈 (로그인 계정이면 null). sudo 는 작업 폴더를 바꾸지 않아 WorkingDirectory 는 로그인 계정의 홈이다</summary>
    internal string? RunAsHome { get; set; }

    /// <summary>이 클라이언트를 쓰는 사용자의 홈</summary>
    internal static string HomeOf(SftpClient c) => (c as SharedSftpClient)?.RunAsHome ?? c.WorkingDirectory;

    /// <summary>
    /// 사용자가 준 경로를 그 사용자의 홈 기준으로: 비었으면 홈, 상대 경로면 홈 아래. sudo 로 바꾼 연결은 서버가 상대 경로를
    /// 로그인 계정의 홈에서 풀어 목록(홈)과 읽기가 다른 폴더를 보게 된다. 로그인 계정이면 서버가 푸는 그대로 둔다
    /// </summary>
    internal static string FromHome(SftpClient c, string path) =>
        path.Length == 0 ? HomeOf(c)
        : path.StartsWith('/') || c is not SharedSftpClient { RunAsHome: { } home } ? path
        : SftpPanel.Combine(home, path);

    private readonly object _borrowedSession;
    object ISharedConnection.SharedSession => _borrowedSession;

    /// <summary>이 터미널 연결 위에 연 채널들이 얹혀 있는 세션 — <see cref="ServerWriteGuard"/> 가 채널의 쓰기를 터미널 연결로 찾을 때 쓴다 (모르거나 끊겼으면 null)</summary>
    internal static object? SessionOf(SshClient? shell)
    {
        try { return shell == null ? null : SessionProperty?.GetValue(shell); }
        catch { return null; }
    }

    private SharedSftpClient(ConnectionInfo info, object borrowedSession) : base(info)
    {
        _borrowedSession = borrowedSession;
        // 공유 SFTP 클라이언트가 새 세션으로 폴백해 임의 호스트키를 신뢰하는 일을 원천 차단한다
        HostKeyReceived += (_, e) => e.CanTrust = false;
    }

    /// <summary>SFTP 요청 하나의 응답 대기 상한 (목록 한 묶음 · 파일 한 조각)</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>서버 명령(sudo sftp-server 등)으로 SFTP 를 열지 못함. ServerError 는 명령이 표준 오류로 남긴 글</summary>
    public sealed class ServerCommandException(string message, string? serverError, Exception inner) : Exception(message, inner)
    {
        public string? ServerError { get; } = serverError;
    }

    /// <summary>
    /// 터미널 연결에서 SFTP 채널을 연다. 공유할 수 없으면(지원 안 됨·터미널 연결 끊김) null.
    /// 채널 열기가 실패하면(서버의 세션 수 제한 등) 예외 — 터미널 연결은 그대로 둔다.
    /// </summary>
    /// <param name="serverCommand">"sftp" 서브시스템 대신 실행할 명령 (SSH.NET 포크의 SftpServerCommand, 예: sudo sftp-server)</param>
    /// <param name="preamble">명령이 시작된 뒤 SFTP 보다 먼저 보낼 바이트 (sudo -S 비밀번호 줄)</param>
    public static SharedSftpClient? TryOpen(SshClient? shell, string? serverCommand = null, byte[]? preamble = null)
    {
        if (!Supported || shell is not { IsConnected: true }) return null;
        var session = SessionProperty!.GetValue(shell);
        if (session == null) return null;
        // ConnectionInfo 는 터미널 것을 그대로 쓴다 (공개 생성자는 소유하지 않으므로 닫을 때 해제하지 않음)
        // OperationTimeout: SSH.NET 기본값은 무제한이라, 목록 조회 중에 탭이 닫혀 터미널 세션이 끊기면 요청이 응답을 영원히 기다리며
        // 백그라운드 스레드와 탭 화면 전체를 붙잡았다 (2026-11-15 테스트베드 dotnet-dump gcroot 로 확인). 요청 하나 기준이라 큰 전송엔 영향 없음
        var client = new SharedSftpClient(shell.ConnectionInfo, session)
        {
            SftpServerCommand = serverCommand, SftpServerPreamble = preamble, OperationTimeout = RequestTimeout,
        };
        SessionProperty.SetValue(client, session);
        try
        {
            client.Connect();
            return client;
        }
        catch (Exception ex)
        {
            var serverError = client.SftpServerError;
            client.Release();
            client.Dispose();
            if (serverCommand != null) throw new ServerCommandException(ex.Message, serverError, ex);
            throw;
        }
        finally
        {
            if (preamble != null) CryptographicOperations.ZeroMemory(preamble);
            client.SftpServerPreamble = null;
        }
    }

    protected override void OnConnecting()
    {
        var current = SessionProperty?.GetValue(this);
        if (!ReferenceEquals(current, _borrowedSession) || !IsSessionConnected(_borrowedSession))
        {
            Release();
            throw new Renci.SshNet.Common.SshConnectionException("Shared terminal session disconnected.");
        }
        base.OnConnecting();
    }

    private static bool IsSessionConnected(object session)
    {
        var prop = session.GetType().GetProperty("IsConnected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                   ?? IsConnectedProperty;
        return prop?.GetValue(session) is true;
    }

    protected override void OnConnected()
    {
        try { base.OnConnected(); }
        catch
        {
            // SFTP 채널을 못 열면 BaseClient.Connect 가 세션을 해제하려 한다 — 터미널 세션이므로 먼저 놓아준다
            Release();
            throw;
        }
    }

    protected override void OnDisconnecting()
    {
        // 터미널 세션을 먼저 놓아준다 — BaseClient.OnDisconnecting 이 살아 있는 터미널 Session._isDisconnecting = true 로 만들지 않게
        Release();
        base.OnDisconnecting();
    }

    private void Release()
    {
        if (SessionProperty != null && ReferenceEquals(SessionProperty.GetValue(this), _borrowedSession))
            SessionProperty.SetValue(this, null);
    }
}
