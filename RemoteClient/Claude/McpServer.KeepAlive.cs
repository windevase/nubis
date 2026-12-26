using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

public sealed partial class McpServer
{
    /// <summary>도구가 이만큼 걸리면 응답을 열고, 그 뒤로 이 간격마다 연결을 확인한다 (테스트에서 줄인다)</summary>
    internal TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(5);

    private static readonly byte[] KeepAliveByte = { (byte)' ' };

    /// <summary>
    /// 도구가 도는 동안 응답 본문 앞에 공백을 조금씩 보낸다 (JSON 앞의 공백은 뜻이 없다). HttpListener 는 클라이언트가 연결을 끊어도 알려 주지 않아,
    /// 시간 초과·종료로 받을 쪽이 없어진 요청의 승인 창이 그대로 남고 나중에 승인하면 결과를 아무도 받지 못하는 명령이 실행됐다.
    /// 쓰기가 실패하면 클라이언트가 끊긴 것이므로 요청을 취소한다 (승인 창은 거부로 닫힌다). 돌려주는 값은 응답을 이미 열었는가.
    /// </summary>
    private async Task<bool> KeepAliveAsync(HttpListenerResponse res, CancellationTokenSource request, CancellationToken stop)
    {
        var started = false;
        try
        {
            while (true)
            {
                await Task.Delay(KeepAliveInterval, stop);
                if (!started)
                {
                    res.ContentType = "application/json";
                    res.SendChunked = true;
                    started = true;
                }
                await res.OutputStream.WriteAsync(KeepAliveByte, CancellationToken.None);
                await res.OutputStream.FlushAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception)
        {
            try { request.Cancel(); } catch (ObjectDisposedException) { }
        }
        return started;
    }
}
