using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Nubis;

/// <summary>SSH·SFTP 클라이언트 연결 (백그라운드 스레드에서 부른다)</summary>
internal static class SshConnect
{
    /// <summary>
    /// TCP 연결과 서버 식별 문자열(배너) 받기 전체를 ConnectionInfo.Timeout 안에 끝낸다. SSH.NET 의 Connect() 는 배너를 한 바이트 읽을 때마다
    /// 시간을 새로 재서, 줄을 조금씩 흘려 보내는 서버(tarpit)가 연결을 몇 시간이고 붙잡을 수 있다.
    /// ConnectAsync 의 제한과 ct 는 배너까지만 걸린다 — 그 뒤의 키 교환·인증(OTP 입력 대기 3분 포함)은 Connect() 와 똑같이 단계마다
    /// ConnectionInfo.Timeout 만큼 기다린다.
    /// </summary>
    /// <param name="ct">취소하면 배너를 받기 전까지는 바로 OperationCanceledException 으로 끝난다</param>
    public static void Connect(BaseClient client, CancellationToken ct = default)
    {
        using var cts = new CancellationTokenSource();
        // 취소는 스레드 풀에서 — 취소 버튼(UI 스레드)에서 소켓 정리가 돌지 않게
        using var reg = ct.Register(() => Task.Run(() => { try { cts.Cancel(); } catch { } }));
        client.ConnectAsync(cts.Token).GetAwaiter().GetResult();
    }
}
