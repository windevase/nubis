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

    private static readonly ConditionalWeakTable<SftpClient, object> CloseGates = [];

    /// <summary>
    /// 이 요청에만 긴 응답 제한을 준다. SSH.NET 은 요청을 보내는 순간의 OperationTimeout 으로 재므로 보내는 동안만 바꾼다 —
    /// 제한이 지난 요청의 늦은 응답은 버려져, 나중에 온 거절(할당량 초과)을 알 길이 없다
    /// </summary>
    private static Task RequestWithTimeout(SftpClient client, TimeSpan timeout, Func<Task> request)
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
    /// <param name="ct">취소하면 보통 요청의 제한까지만 기다린다. 그때의 예외는 InnerException 이 <see cref="SftpCloseUnansweredException"/> 이다</param>
    internal static async Task CloseWrittenAsync(SftpClient client, Func<Task> requestClose, string path, long sent, Action? onWaiting, CancellationToken ct, TimeProvider? clock = null)
    {
        var close = RequestWithTimeout(client, CloseWaitMax, requestClose);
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
    /// 닫기에 답하지 않는 서버인가 — 서버는 요청을 차례로 처리하므로 이때 되돌리려고 파일을 다시 열면(잘라 열기)
    /// 그 요청만 뒤에 줄을 섰다가, 다 저장된 파일을 나중에 비워 버린다
    /// </summary>
    internal static bool IsCloseUnanswered(Exception ex) => ex is SftpCloseUnansweredException || ex.InnerException is SftpCloseUnansweredException;
}

/// <summary>내용은 모두 보냈지만 서버가 닫기에 끝내 답하지 않아 저장됐는지 알 수 없다</summary>
public sealed class SftpCloseUnansweredException(string path)
    : SshOperationTimeoutException(L.F("내용은 모두 보냈지만 서버가 저장을 마쳤다고 답하지 않아 확인하지 못했습니다: {0}", path));
