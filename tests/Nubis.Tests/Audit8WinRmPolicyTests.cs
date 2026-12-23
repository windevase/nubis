using System.Net;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8: WinRM 5985(HTTP) 자동 폴백은 사설/루프백/링크로컬 주소에서만</summary>
public class Audit8WinRmPolicyTests
{
    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("10.255.255.255", true)]
    [InlineData("9.255.255.255", false)]
    [InlineData("11.0.0.0", false)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.16.0.0", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.0", false)]
    [InlineData("192.167.255.255", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("192.169.0.0", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.64.0.0", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.128.0.0", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.255.255.255", true)]
    [InlineData("128.0.0.1", false)]
    [InlineData("169.254.1.1", true)]
    [InlineData("169.253.1.1", false)]
    [InlineData("169.255.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("203.0.113.5", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", true)]
    [InlineData("::", false)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fbff::1", false)]
    [InlineData("fe00::1", false)]
    [InlineData("fe80::1", true)]
    [InlineData("febf::1", true)]
    [InlineData("fec0::1", false)]
    [InlineData("2001:4860:4860::8888", false)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("::ffff:172.32.0.1", false)]
    public void 사설_루프백_링크로컬_판별(string ip, bool expected) =>
        Assert.Equal(expected, WinRmPolicy.IsPrivateOrLocal(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("10.1.2.3", 3389, HttpFallback.Allowed)]
    [InlineData("203.0.113.5", 3389, HttpFallback.Denied)]
    [InlineData("172.32.0.1", 3389, HttpFallback.Denied)]
    [InlineData("::1", 3389, HttpFallback.Allowed)]
    [InlineData("[fe80::1]", 3389, HttpFallback.Allowed)]
    [InlineData("fe80::1%12", 3389, HttpFallback.Allowed)]
    [InlineData("2001:db8::1", 3389, HttpFallback.Denied)]
    [InlineData("[2001:db8::1]", 3389, HttpFallback.Denied)]
    [InlineData("::ffff:10.0.0.1", 3389, HttpFallback.Allowed)]
    [InlineData("win01.example.com", 3389, HttpFallback.CheckEndpoint)]
    [InlineData("localhost", 3389, HttpFallback.CheckEndpoint)]
    [InlineData("", 3389, HttpFallback.CheckEndpoint)]
    public void 주소로_폴백_허용_결정(string addr, int hostPort, HttpFallback expected) =>
        Assert.Equal(expected, WinRmPolicy.Decide(addr, hostPort));

    [Theory]
    [InlineData("203.0.113.5")]
    [InlineData("2001:db8::1")]
    [InlineData("win01.example.com")]
    public void 호스트_포트를_5985로_지정하면_공인이어도_허용(string addr) =>
        Assert.Equal(HttpFallback.Allowed, WinRmPolicy.Decide(addr, WinRm.HttpPort));

    [Fact]
    public void 호스트_포트_5986이나_일반_포트는_명시_지정으로_보지_않는다()
    {
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("203.0.113.5", WinRm.HttpsPort));
        Assert.Equal(HttpFallback.Denied, WinRmPolicy.Decide("203.0.113.5", 3389));
    }

    [Fact]
    public void 연결된_원격_IP_확인_사설은_통과_공인과_알_수_없음은_정책_예외()
    {
        WinRmPolicy.EnsureRemoteAllowed(IPAddress.Parse("10.0.0.5"));
        WinRmPolicy.EnsureRemoteAllowed(IPAddress.Parse("::ffff:192.168.0.5"));
        var ex = Assert.Throws<WinRmHttpPolicyException>(() => WinRmPolicy.EnsureRemoteAllowed(IPAddress.Parse("203.0.113.5")));
        Assert.Contains("5985", ex.Message);
        Assert.Contains("5986", ex.Message);
        Assert.Throws<WinRmHttpPolicyException>(() => WinRmPolicy.EnsureRemoteAllowed(null));
    }

    [Fact]
    public void 정책_예외는_치명_오류가_아니라_다음_주소로_넘어간다() =>
        Assert.False(WinRm.StopRetrying(new WinRmHttpPolicyException("x"), false, System.Threading.CancellationToken.None));
}
