using System;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Nubis;

/// <summary>
/// 멈춘 SSH 연결의 소켓을 직접 닫는다. 서버가 연결을 살려 둔 채 읽지 않으면 SSH.NET 의 송신은 제한 시간 없이 막히고,
/// Disconnect · Dispose 도 같은 잠금(_socketDisposeLock)을 기다려 함께 멈춘다 — 소켓을 밖에서 닫아야 둘 다 풀린다
/// </summary>
internal static class SshSocket
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly PropertyInfo? SessionProperty = typeof(BaseClient).GetProperty("Session", Any);
    private static readonly FieldInfo? SocketField = typeof(BaseClient).Assembly.GetType("Renci.SshNet.Session")?.GetField("_socket", Any);

    /// <summary>소켓을 찾을 수 있는 SSH.NET 버전인가 (업데이트로 내부 구조가 바뀌었는지 테스트가 확인)</summary>
    public static bool Supported => SessionProperty?.GetMethod != null && SocketField?.FieldType == typeof(Socket);

    /// <summary>연결 닫기(닫기 메시지 송신 · 응답 대기)가 이보다 오래 걸리면 멈춘 것으로 보고 소켓을 닫는다</summary>
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(30);

    private static Socket? Of(BaseClient? client)
    {
        try { return client != null && SessionProperty?.GetValue(client) is { } s && SocketField!.DeclaringType!.IsInstanceOfType(s) ? SocketField.GetValue(s) as Socket : null; }
        catch { return null; }
    }

    /// <summary>소켓을 바로 닫는다 — 막혀 있던 송신 · 응답 대기가 오류로 끝난다. 터미널 연결 위의 채널이면 그 터미널 연결도 끊긴다</summary>
    public static void Abort(BaseClient? client)
    {
        try { Of(client)?.Dispose(); } catch { }
    }

    /// <summary>
    /// 자기 연결로 하는 작업(session_id 없는 Claude 의 SFTP 도구)을 감싼다: ct 가 취소된 뒤에도 작업이 끝나지 않고 서버가 <see cref="ServerWriteGuard.StallLimit"/> 동안
    /// 받지 않으면 소켓을 닫아 끝나게 한다. 나아가는 쓰기 · 되돌리기는 느려도 끝까지 기다린다. 터미널 연결 위의 채널이면 아무것도 하지 않는다 (사용자의 터미널이 끊긴다).
    /// 작업과 연결 닫기까지 끝난 뒤 Dispose
    /// </summary>
    public static IDisposable AbortIfStalledAfter(BaseClient client, CancellationToken ct, ServerWriteGuard? guard = null) => new StallCut(client, ct, guard ?? ServerWriteGuard.App);

    private sealed class StallCut : IDisposable
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _onCancel;

        public StallCut(BaseClient client, CancellationToken ct, ServerWriteGuard guard)
        {
            if (client is ISharedConnection) return;
            var socket = Of(client);   // 닫는 동안 SSH.NET 이 참조를 지우므로 먼저 찾아 둔다
            if (socket != null) _onCancel = ct.Register(() => _ = Task.Run(() => WatchAsync(client, socket, guard)));
        }

        private async Task WatchAsync(BaseClient client, Socket socket, ServerWriteGuard guard)
        {
            while (await guard.WhenIdleOrStalledAsync(client).ConfigureAwait(false))
            {
                // 보호 중인 쓰기는 없다 — 하던 요청 하나와 뒷정리(임시 파일 지우기)가 끝날 시간을 준다
                if (await Task.WhenAny(_done.Task, Task.Delay(guard.StallLimit)).ConfigureAwait(false) == _done.Task) return;
                if (!guard.IsWriting(client)) break;
            }
            if (_done.Task.IsCompleted) return;
            try { socket.Dispose(); } catch { }
        }

        public void Dispose()
        {
            _onCancel.Dispose();
            _done.TrySetResult();
        }
    }

    /// <summary>close(연결 닫기)를 부르고, 오래 막혀 있으면 소켓을 닫아 끝나게 한다. 끊어도 되는 연결에만</summary>
    public static void CloseBounded(BaseClient? client, Action close)
    {
        var socket = Of(client);   // 닫는 동안 SSH.NET 이 참조를 지우므로 먼저 찾아 둔다
        if (socket == null) { close(); return; }
        using var limit = new Timer(_ => { try { socket.Dispose(); } catch { } }, null, CloseLimit, Timeout.InfiniteTimeSpan);
        close();
    }
}
