using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8: WinRM 셸 삭제 재시도 · Receive 대기 시간 · HTTPS 핀 저장 시점, 서버 모니터 출력 상한 · 지원 서버 · 가상 NIC 제외</summary>
[Collection("settings")]
public class Audit8WinRmMonitorTests
{
    [Theory]
    [InlineData(100.0, 20)]
    [InlineData(20.0, 20)]
    [InlineData(19.2, 20)]   // 올림
    [InlineData(5.0, 5)]
    [InlineData(0.3, 1)]
    [InlineData(0.0, 1)]
    [InlineData(-3.0, 1)]
    public void Receive_대기_시간은_남은_시간과_20초_중_작은_값(double remainingSec, int expected) =>
        Assert.Equal(expected, WinRm.ReceiveWaitSec(TimeSpan.FromSeconds(remainingSec)));

    [Fact]
    public void Envelope_OperationTimeout_기본_20초_지정하면_그_값()
    {
        var def = WinRm.Envelope("http://h:5985/wsman", "act", "S1", null, "");
        Assert.Contains("<w:OperationTimeout>PT20S</w:OperationTimeout>", def);
        var short5 = WinRm.Envelope("http://h:5985/wsman", "act", "S1", null, "", 5);
        Assert.Contains("<w:OperationTimeout>PT5S</w:OperationTimeout>", short5);
        XDocument.Parse(short5);   // 올바른 XML
    }

    [Fact]
    public async Task 셸_삭제가_401이면_새로_인증하고_한_번_더()
    {
        var sends = 0;
        var renews = 0;
        var ok = await WinRm.DeleteWithRenewAsync(
            _ => ++sends == 1 ? throw new WinRmAuthException("401") : Task.CompletedTask,
            _ => { renews++; return Task.FromResult(true); },
            TimeSpan.FromSeconds(5));
        Assert.True(ok);
        Assert.Equal(2, sends);
        Assert.Equal(1, renews);
    }

    [Fact]
    public async Task 셸_삭제가_연결_오류여도_한_번_더()
    {
        var sends = 0;
        var ok = await WinRm.DeleteWithRenewAsync(
            _ => ++sends == 1 ? throw new System.Net.Http.HttpRequestException("reset") : Task.CompletedTask,
            _ => Task.FromResult(true), TimeSpan.FromSeconds(5));
        Assert.True(ok);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task 첫_시도가_성공하면_갱신하지_않는다()
    {
        var renews = 0;
        var ok = await WinRm.DeleteWithRenewAsync(_ => Task.CompletedTask, _ => { renews++; return Task.FromResult(true); }, TimeSpan.FromSeconds(5));
        Assert.True(ok);
        Assert.Equal(0, renews);
    }

    [Fact]
    public async Task 두_번_다_실패하면_false_예외는_던지지_않는다()
    {
        var sends = 0;
        var ok = await WinRm.DeleteWithRenewAsync(
            _ => { sends++; throw new WinRmAuthException("401"); },
            _ => Task.FromResult(true), TimeSpan.FromSeconds(5));
        Assert.False(ok);
        Assert.Equal(2, sends);
        // 새 인증 자체가 실패해도 마찬가지
        ok = await WinRm.DeleteWithRenewAsync(
            _ => throw new InvalidOperationException("x"),
            _ => throw new WinRmAuthException("renew 401"), TimeSpan.FromSeconds(5));
        Assert.False(ok);
    }

    [Fact]
    public async Task WS_Man_오류는_다시_시도하지_않는다()
    {
        var sends = 0;
        var fault = XElement.Parse("<s:Fault xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Reason><s:Text>gone</s:Text></s:Reason></s:Fault>");
        var ok = await WinRm.DeleteWithRenewAsync(
            _ => { sends++; throw new WinRmFaultException(fault); },
            _ => Task.FromResult(true), TimeSpan.FromSeconds(5));
        Assert.False(ok);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task 시도_제한_시간이_지나면_다음_시도로()
    {
        var sends = 0;
        var ok = await WinRm.DeleteWithRenewAsync(
            async ct => { if (++sends == 1) await Task.Delay(Timeout.Infinite, ct); },
            _ => Task.FromResult(true), TimeSpan.FromMilliseconds(100));
        Assert.True(ok);
        Assert.Equal(2, sends);
    }

    [Fact]
    public void HTTPS_핀은_확인_뒤에만_저장되고_먼저_저장된_값은_덮어쓰지_않는다()
    {
        var addr = "10.254." + Random.Shared.Next(1, 250) + "." + Random.Shared.Next(1, 250);
        var id = $"winrm:{addr}:{WinRm.HttpsPort}";
        try
        {
            Assert.False(WinRm.HttpsPinned(addr));   // 저장 전에는 5985 폴백이 막히지 않는다
            WinRm.CommitPin(id, "x509 SHA256:AAAA");
            Assert.True(WinRm.HttpsPinned(addr));    // 저장 뒤에는 다운그레이드 방지
            WinRm.CommitPin(id, "x509 SHA256:BBBB");
            Assert.Equal("x509 SHA256:AAAA", KnownHostStore.Get(id));
        }
        finally { KnownHostStore.Remove(id); }
    }

    [Fact]
    public void eth0_와_eni_는_eth0_만_센다()
    {
        const string head = "Inter-|   Receive |  Transmit\n face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed\n";
        static string Out(double up, long ethRx, long ethTx, long eniRx, long eniTx) =>
            $"==> /proc/uptime <==\n{up.ToString(System.Globalization.CultureInfo.InvariantCulture)} 1.0\n" +
            "==> /proc/net/dev <==\n" + head +
            $"  eth0: {ethRx} 1 0 0 0 0 0 0 {ethTx} 1 0 0 0 0 0 0\n" +
            $"eni1234abcd: {eniRx} 1 0 0 0 0 0 0 {eniTx} 1 0 0 0 0 0 0\n" +
            $"azv1a2b3c: {eniRx} 1 0 0 0 0 0 0 {eniTx} 1 0 0 0 0 0 0\n";
        var a = ServerStats.Parse(Out(100, 0, 0, 0, 0))!;
        var b = ServerStats.Parse(Out(102, 2_000_000, 200_000, 2_000_000, 200_000))!;
        var s = ServerStats.Compute(a, b, 2);
        Assert.Equal(1_000_000, s.RxPerSec!.Value, 3);
        Assert.Equal(100_000, s.TxPerSec!.Value, 3);
    }

    [Theory]
    [InlineData("eni0a1b2c3d4e5", true)]
    [InlineData("azv8f3a1c", true)]
    [InlineData("gke1234abcd", true)]
    [InlineData("podman0", true)]
    [InlineData("nodelocaldns", true)]
    [InlineData("eth0", false)]
    [InlineData("ens5", false)]
    [InlineData("eno1", false)]
    [InlineData("enp3s0", false)]
    public void 가상_인터페이스_제외(string name, bool excluded) =>
        Assert.Equal(excluded, ServerStats.IsExcludedInterface(name));

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3", ServerStats.MonitorSupportKind.Supported)]
    [InlineData("SSH-2.0-dropbear_2022.83", ServerStats.MonitorSupportKind.Supported)]
    [InlineData("SSH-2.0-OpenSSH_for_Windows_9.5", ServerStats.MonitorSupportKind.Windows)]
    [InlineData("SSH-2.0-Cisco-1.25", ServerStats.MonitorSupportKind.Unsupported)]
    [InlineData("SSH-2.0-HUAWEI-1.5", ServerStats.MonitorSupportKind.Unsupported)]
    [InlineData("SSH-2.0-libssh_0.9", ServerStats.MonitorSupportKind.Unsupported)]
    [InlineData(null, ServerStats.MonitorSupportKind.Unsupported)]
    public void 모니터_지원_서버는_OpenSSH_Dropbear_만(string? banner, ServerStats.MonitorSupportKind expected) =>
        Assert.Equal(expected, ServerStats.MonitorSupport(banner));

    [Fact]
    public void 출력_상한을_넘으면_읽기를_멈추고_한_번만_알린다()
    {
        var cap = new CappedProbeOutput(1024 * 1024);
        using var big = new MemoryStream(new byte[4 * 1024 * 1024]);
        var exceeded = 0;
        var kept = cap.Drain(big, 1024 * 1024, () => exceeded++);
        Assert.True(cap.Exceeded);
        Assert.Equal(1, exceeded);
        Assert.True(kept.Length <= 1024 * 1024);
        Assert.True(big.Position < 1024 * 1024 + 64 * 1024, $"한도를 넘은 뒤에도 계속 읽었다: {big.Position}");
    }

    [Fact]
    public void 출력이_한도_안이면_그대로_돌려주고_넘었다고_하지_않는다()
    {
        var cap = new CappedProbeOutput(1024 * 1024);
        var data = Enumerable.Range(0, 50_000).Select(i => (byte)(i % 251)).ToArray();
        using var ms = new MemoryStream(data);
        var kept = cap.Drain(ms, 1024 * 1024, () => Assert.Fail("넘지 않았다"));
        Assert.False(cap.Exceeded);
        Assert.Equal(data, kept);
    }

    [Fact]
    public void stdout_와_stderr_합계로_센다_stderr_는_일부만_보관()
    {
        var cap = new CappedProbeOutput(100_000);
        var exceeded = 0;
        using var o = new MemoryStream(new byte[60_000]);
        using var e = new MemoryStream(new byte[60_000]);
        var outKept = cap.Drain(o, 100_000, () => exceeded++);
        var errKept = cap.Drain(e, 4096, () => exceeded++);
        Assert.Equal(60_000, outKept.Length);
        Assert.True(cap.Exceeded);
        Assert.Equal(1, exceeded);
        Assert.True(errKept.Length <= 4096);
    }

    [Fact]
    public void 연속_실패_한도는_3회()
    {
        Assert.Equal(3, ServerStats.MaxConsecutiveFailures);
    }
}
