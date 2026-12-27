using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

// 다 쓴 파일 닫기 — 서버가 거절한 것(실패)과 아직 답하지 않은 것(더 기다린다)을 가린다
public static partial class SftpRaw
{
    /// <summary>
    /// 다 쓴 파일의 닫기 응답을 기다리는 한도. 느린 NFS · EFS 위의 서버는 밀린 쓰기를 닫을 때 한꺼번에 내보내므로
    /// 다른 요청의 제한(<see cref="SharedSftpClient.RequestTimeout"/>)으로 끊으면 잘 저장되는 파일이 실패가 된다
    /// </summary>
    internal static readonly TimeSpan CloseWaitMax = TimeSpan.FromMinutes(15);

    /// <summary>
    /// 되돌리려고 원본을 다시 여는 요청의 응답 제한. 서버는 답하기 전에 이미 파일을 비웠을 수 있어 보통 제한(<see cref="SharedSftpClient.RequestTimeout"/>)보다 오래 기다린다.
    /// <see cref="ServerWriteGuard.StallLimit"/> 보다는 짧게 — 닫는 탭 · 앱이 멈춘 쓰기로 보고 연결을 끊기 전에 이 요청이 먼저 끝난다
    /// </summary>
    internal static TimeSpan RestoreOpenWait => ServerWriteGuard.App.StallLimit - TimeSpan.FromSeconds(10);

    /// <summary>다 쓴 뒤 닫기의 답이 이보다 늦으면 화면에 알린다 (보통은 바로 와서 문구가 깜빡이기만 한다)</summary>
    private static readonly TimeSpan SlowCloseNotice = TimeSpan.FromSeconds(1);

    private static readonly ConditionalWeakTable<SftpClient, object> CloseGates = [];

    /// <summary>
    /// 이 요청에만 긴 응답 제한을 준다. SSH.NET 은 요청을 보내는 순간의 OperationTimeout 으로 재므로 보내는 동안만 바꾼다 —
    /// 제한이 지난 요청의 늦은 응답은 버려져, 나중에 온 거절(할당량 초과)을 알 길이 없다
    /// </summary>
    private static T RequestWithTimeout<T>(SftpClient client, TimeSpan timeout, Func<T> request) where T : Task
    {
        lock (CloseGates.GetValue(client, _ => new object()))   // 겹치면 서로의 긴 값을 원래 값으로 알고 되돌린다
        {
            var before = client.OperationTimeout;
            client.OperationTimeout = timeout;
            try { return request(); }
            finally { client.OperationTimeout = before; }
        }
    }

    /// <summary>
    /// 다 쓴 파일을 닫고 서버의 답을 기다린다. 서버가 거절하거나 연결이 끊기면 그 예외.
    /// <see cref="CloseWaitMax"/> 까지 답이 없으면 저장된 크기를 올린 양과 견줘 같으면 성공, 다르면 <see cref="IOException"/>,
    /// 크기도 알 수 없으면 <see cref="SftpCloseUnansweredException"/>
    /// </summary>
    /// <param name="onWaiting">보통 요청의 제한만큼 기다릴 때마다 — 멈춘 시간으로 재는 부르는 쪽의 제한이 이 기다림을 끊지 않게</param>
    /// <param name="onSlow">답이 바로 오지 않을 때 한 번 (화면 안내)</param>
    /// <param name="ct">취소하면 보통 요청의 제한까지만 기다린다. 그때의 예외는 InnerException 이 <see cref="SftpCloseUnansweredException"/> 이다</param>
    internal static async Task CloseWrittenAsync(SftpClient client, Func<Task> requestClose, string path, long sent, Action? onWaiting, CancellationToken ct, TimeProvider? clock = null, Action? onSlow = null)
    {
        var close = RequestWithTimeout(client, CloseWaitMax, requestClose);
        if (onSlow != null && !close.IsCompleted)
        {
            using var notice = new CancellationTokenSource();
            await Task.WhenAny(close, Task.Delay(SlowCloseNotice, clock ?? TimeProvider.System, notice.Token)).ConfigureAwait(false);
            notice.Cancel();
            if (!close.IsCompleted) onSlow();
        }
        for (var first = true; !close.IsCompleted; first = false)
        {
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(first ? CancellationToken.None : ct);
            await Task.WhenAny(close, Task.Delay(SharedSftpClient.RequestTimeout, clock ?? TimeProvider.System, tick.Token)).ConfigureAwait(false);
            tick.Cancel();
            if (close.IsCompleted) break;
            if (ct.IsCancellationRequested)
            {
                _ = close.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw new OperationCanceledException(null, new SftpCloseUnansweredException(path), ct);
            }
            onWaiting?.Invoke();
        }
        try { await close.ConfigureAwait(false); }
        catch (SshOperationTimeoutException)
        {
            long size;
            try { size = await Task.Run(() => client.GetAttributes(path).Size, CancellationToken.None).ConfigureAwait(false); }
            catch (SshOperationTimeoutException) { throw new SftpCloseUnansweredException(path); }
            if (size < 0) throw;   // 크기를 알려 주지 않는 서버
            if (size != sent)
                throw new IOException(L.F("서버가 저장을 마쳤다고 답하지 않았고, 저장된 크기도 올린 크기와 다릅니다: {0} ({1} / {2} 바이트). 서버의 디스크 공간이나 할당량을 확인하세요.", path, size, sent));
        }
    }

    /// <summary>
    /// 쓰다 멈춘 파일을 닫는다. 닫기의 실패는 버린다 — 부르는 쪽은 멈춘 까닭(cause)을 던진다.
    /// 되돌릴 쓰기(beforeRestore 가 있음)면 답을 <see cref="CloseWaitMax"/> 까지 기다린다: 서버는 요청을 차례로 처리하므로 답이 오기 전에 되돌리려고 다시 열면
    /// 그 '잘라 열기'가 줄만 서 있다가 시간 초과로 끝난 뒤 처리돼, 되돌리지도 못한 파일을 비운다. 끝내 답이 없으면 되돌리지 말라고 <see cref="SftpStoppedCloseUnansweredException"/>
    /// </summary>
    internal static async Task CloseStoppedAsync(SftpClient client, Func<Task> requestClose, string path, Exception cause, Action? beforeRestore, ServerWriteGuard? guard = null)
    {
        guard ??= ServerWriteGuard.App;
        if (beforeRestore != null)
        {
            beforeRestore();
            guard.Moved(client);   // 쓰기의 답을 기다린 시간에 닫기를 기다리는 시간이 더해져, 닫는 탭이 되돌리기 전에 연결을 끊지 않게
        }
        try { await (beforeRestore != null ? RequestWithTimeout(client, CloseWaitMax, requestClose) : requestClose()).ConfigureAwait(false); }
        catch (SshOperationTimeoutException) when (beforeRestore != null) { throw new SftpStoppedCloseUnansweredException(path, cause); }
        catch { }
        guard.Moved(client);   // 이어질 되돌리기 · 지우기가 닫기를 기다린 시간 때문에 끊기지 않게
    }

    /// <summary>
    /// 닫기에 답하지 않는 서버인가 — 서버는 요청을 차례로 처리하므로 이때 되돌리려고 파일을 다시 열면(잘라 열기)
    /// 그 요청만 뒤에 줄을 섰다가, 다 저장된 파일을 나중에 비워 버린다
    /// </summary>
    internal static bool IsCloseUnanswered(Exception ex) => ex is SftpCloseUnansweredException || ex.InnerException is SftpCloseUnansweredException;
}

/// <summary>쓰다 멈춘 파일의 닫기에 서버가 끝내 답하지 않았다 — 되돌리려고 다시 열면 안 된다. InnerException 은 멈춘 까닭 (화면에는 그것을 보인다)</summary>
internal sealed class SftpStoppedCloseUnansweredException(string path, Exception cause) : IOException($"close unanswered: {path}", cause);

/// <summary>내용은 모두 보냈지만 서버가 닫기에 끝내 답하지 않아 저장됐는지 알 수 없다</summary>
public sealed class SftpCloseUnansweredException(string path)
    : SshOperationTimeoutException(L.F("내용은 모두 보냈지만 서버가 저장을 마쳤다고 답하지 않아 확인하지 못했습니다: {0}", path));

/// <summary>
/// 새 파일을 만들라는 요청에 서버가 제때 답하지 않았다 — 빈 파일이 남았을 수 있다. 같은 이름이 이미 있다는 거절이 늦은 것일 수도 있어
/// (그러면 남의 파일) 지우지 않고 알리기만 한다
/// </summary>
public sealed class SftpCreateUnansweredException : SshOperationTimeoutException
{
    public SftpCreateUnansweredException(string path)
        : this(L.F("서버가 새 파일을 만들라는 요청에 제때 답하지 않아 올리지 못했습니다: {0} — 서버에 빈 파일이 남았을 수 있으니 확인하세요.", path),
            L.F("업로드를 취소했습니다. 서버가 새 파일을 만들라는 요청에 제때 답하지 않아 빈 파일이 남았을 수 있으니 확인하세요: {0}", path)) { }

    private SftpCreateUnansweredException(string message, string cancelled) : base(message) => CancelledMessage = cancelled;

    /// <summary>있는 파일을 바꿔치기할 임시 파일(temp)을 만들라는 요청에 답이 없었다 — 원래 파일(remote)은 건드리지 않았다</summary>
    internal static SftpCreateUnansweredException ForTemp(string remote, string temp) => new(
        L.F("서버가 임시 파일을 만들라는 요청에 제때 답하지 않아 올리지 못했습니다: {0} (원래 파일은 그대로입니다) — 서버에 빈 임시 파일이 남았을 수 있으니 확인하세요: {1}", remote, temp),
        L.F("업로드를 취소했습니다. 원래 파일은 그대로입니다. 서버가 임시 파일을 만들라는 요청에 제때 답하지 않아 빈 임시 파일이 남았을 수 있으니 확인하세요: {0}", temp));

    /// <summary>사용자가 취소한 뒤 이렇게 끝났을 때의 결과 문구 — 실패가 아니라 취소다</summary>
    public string CancelledMessage { get; }
}
