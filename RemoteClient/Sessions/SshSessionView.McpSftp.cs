using System;
using System.Threading;
using Renci.SshNet;

namespace Nubis;

public sealed partial class SshSessionView
{
    /// <summary>이 SSH 탭이 실제로 연결된 대상(주소·포트·점프 호스트·초기 배너 OS·초기 OS)</summary>
    internal (string Address, int Port, Guid? JumpHostId, string? InitialBannerOs, string? InitialOs) ConnectedEndpoint =>
        (_host.Address, _host.Port, _host.JumpHostId, _host.SshBannerOs, _host.Os);

    /// <summary>이 탭의 접속 호스트 사본 (저장된 호스트가 다른 대상으로 편집됐을 때 사용)</summary>
    internal HostEntry SnapshotHost() => _host.Clone();

    internal static bool CanOpenMcpSftp(
        bool closed,
        int capturedGen,
        int currentGen,
        bool sameClient,
        string? capturedUser,
        string? currentUser,
        string? capturedRunAs,
        string? currentRunAs) =>
        !closed &&
        capturedGen == currentGen &&
        sameClient &&
        string.Equals(capturedUser, currentUser, StringComparison.Ordinal) &&
        string.Equals(capturedRunAs, currentRunAs, StringComparison.Ordinal);

    /// <summary>
    /// MCP SFTP 도구용 (UI 스레드에서 호출): 이 탭의 로그인된 SSH 연결 위에 SFTP 채널을 여는 함수.
    /// 다시 인증하지 않으므로 OTP 서버에서도 묻지 않는다. 탭의 SFTP 패널이 sudo 로 다른 사용자가 돼 있으면(RunAs) 같은 권한으로 연다.
    /// 연결된 상태가 아니면 null. Open 은 백그라운드 스레드에서 부르고, 돌려받은 클라이언트는 부른 쪽이 Dispose 한다
    /// (터미널 세션은 닫지 않고 SFTP 채널만 닫힌다). 비밀번호는 함수 안에만 들어 있고 밖으로 내보내지 않는다
    /// </summary>
    internal (string User, string? RunAs, Func<SftpClient> Open)? McpSftpAccess()
    {
        if (SharedConnection is not { } conn) return null;
        var shell = conn.Client;
        var capturedGen = _gen;
        var capturedUser = conn.User;
        var capturedRunAs = Volatile.Read(ref _sftp)?.RunAs;
        void EnsureUnchanged()
        {
            var curConn = SharedConnection;
            var curRunAs = Volatile.Read(ref _sftp)?.RunAs;
            if (!CanOpenMcpSftp(
                    _closed,
                    capturedGen,
                    _gen,
                    curConn != null && ReferenceEquals(curConn.Value.Client, shell),
                    capturedUser,
                    curConn?.User,
                    capturedRunAs,
                    curRunAs))
                throw new InvalidOperationException("승인을 기다리는 사이 탭의 연결이나 권한(sudo) 상태가 바뀌어 실행하지 않았습니다.");
        }
        if (capturedRunAs == null)
            return (capturedUser, null, () =>
            {
                EnsureUnchanged();
                return SharedSftpClient.TryOpen(shell)
                    ?? throw new InvalidOperationException("탭의 SSH 연결을 공유할 수 없습니다 (연결이 끊겼거나 이 SSH.NET 버전이 지원하지 않음). session_id 없이 다시 시도하세요.");
            });
        var login = SudoLoginPassword;   // 키 암호로 쓴 비밀번호는 sudo 비밀번호가 아니다 — 빈 값 (MCP 경로는 입력 창이 없어 NOPASSWD·확인된 비밀번호만)
        var cached = Volatile.Read(ref _sftp)?.CachedSudoPassword;
        // 비밀번호 입력 창은 띄우지 않는다 (MCP 경로) — 패널이 이미 확인한 비밀번호(또는 NOPASSWD)로만 연다
        return (capturedUser, capturedRunAs, () =>
        {
            EnsureUnchanged();
            return SudoSftp.Open(shell, capturedRunAs, login, cached, _ => null).Client;
        });
    }
}
