using Xunit;

namespace Nubis.Tests;

/// <summary>루프27 roA27: FreeBSD 의 ps -e(환경 변수), ss 의 TCP-MD5 키, procps 3.3.10 의 BSD N, ps -ef f · ww 되돌림, netstat -4w6 (e-01, e-02, d-01, d-02, j-01)</summary>
public class ReadOnlyLoop52ATests
{
    private static readonly string[] Hosts = { "10.0.0.5", "db.example.com" };
    private static bool Sh(string c, bool linux = true) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, Hosts, linux);

    /// <summary>BSD 의 ps -e 는 "환경 변수도 보임" 이다 — 리눅스로 확인된 서버에서만 자동</summary>
    [Theory]
    [InlineData("ps -e")]
    [InlineData("ps -ef")]
    [InlineData("ps -aef")]
    [InlineData("ps -ef -ww")]
    [InlineData("ps -ef ww")]
    [InlineData("ps -eo pid,args")]
    [InlineData("ps -e -o pid,args")]
    [InlineData("ps -ep 1234")]
    [InlineData("ps -A -e")]
    [InlineData("ps '-e'f")]
    [InlineData("sudo ps -ef")]
    [InlineData("/bin/ps -ef")]
    [InlineData("timeout 5 ps -ef")]
    [InlineData("ps -ef | grep nginx")]
    [InlineData("uptime; ps -ef")]
    public void ps_e_는_리눅스로_확인된_서버에서만_자동(string cmd)
    {
        Assert.False(Sh(cmd, linux: false), cmd);
        Assert.True(Sh(cmd), cmd);
    }

    [Theory]
    [InlineData("ps")]
    [InlineData("ps aux")]
    [InlineData("ps auxww")]
    [InlineData("ps aux | grep nginx")]
    [InlineData("ps -A")]
    [InlineData("ps -Af")]
    [InlineData("ps -ax")]
    [InlineData("ps -Ao pid,etime,args")]
    [InlineData("ps -axo pid,comm")]
    [InlineData("ps axo etime")]
    [InlineData("ps -fp 1234")]
    [InlineData("df -h")]
    [InlineData("netstat -an")]
    public void 리눅스인지_몰라도_뜻이_같은_조회는_자동(string cmd) => Assert.True(Sh(cmd, linux: false), cmd);

    /// <summary>판정이 끝나면 다음 판정에 남지 않는다</summary>
    [Fact]
    public void 리눅스_여부는_다음_판정에_남지_않는다()
    {
        Assert.False(Sh("ps -ef", linux: false));
        Assert.True(ReadOnlyCommands.IsReadOnly("ps -ef", CommandShell.Sh));
    }

    [Theory]
    // 접속해 읽은 배포판이 가장 확실하다
    [InlineData("ubuntu debian", null, true)]
    [InlineData("rocky rhel centos fedora", null, true)]
    [InlineData("ol fedora", null, true)]
    [InlineData("linuxmint ubuntu debian", "Linux/UNIX", true)]
    [InlineData("freebsd", null, false)]
    [InlineData("freebsd", "Ubuntu 22.04", false)]
    [InlineData("ghostbsd freebsd", null, false)]
    [InlineData("midnightbsd", "Ubuntu 22.04", false)]
    [InlineData("pfsense", null, false)]          // 모르는 ID 는 리눅스로 짐작하지 않는다
    // 클라우드 표기: AWS "Linux/UNIX" · Azure "Linux" 는 FreeBSD 에도 붙는다
    [InlineData(null, "Ubuntu 22.04", true)]
    [InlineData(null, "Red Hat Enterprise Linux", true)]
    [InlineData(null, "Amazon Linux 2023", true)]
    [InlineData(null, "TencentOS Server 3.1", true)]
    [InlineData(null, "Oracle Linux", true)]
    [InlineData(null, "Linux/UNIX", false)]
    [InlineData(null, "Linux", false)]
    [InlineData(null, "FreeBSD 14", false)]
    [InlineData(null, "Windows Server 2022", false)]
    [InlineData("", "", false)]
    [InlineData(null, null, false)]
    public void 리눅스로_확인된_서버인가(string? distro, string? cloudOs, bool expected) =>
        Assert.Equal(expected, ServerOsKind.IsConfirmedLinux(distro, cloudOs));

    /// <summary>주소가 바뀐 호스트의 배포판은 열린 탭에 빌려오지 않는다</summary>
    [Fact]
    public void 세션의_배포판은_같은_대상일_때만()
    {
        var h = new HostEntry { Address = "10.0.0.10", Port = 22, OsDistro = "ubuntu debian" };
        Assert.Equal("ubuntu debian", McpHelpers.DistroForSession("10.0.0.10", 22, null, h));
        Assert.Null(McpHelpers.DistroForSession("10.0.0.99", 22, null, h));
        Assert.Null(McpHelpers.DistroForSession("10.0.0.10", 2222, null, h));
        Assert.Null(McpHelpers.DistroForSession("10.0.0.10", 22, null, null));
    }

    /// <summary>root 의 ss -i · -m 은 TCP-MD5 비밀번호(md5keys:)를 찍는다</summary>
    [Theory]
    [InlineData("ss -i")]
    [InlineData("ss -ti")]
    [InlineData("ss -tin")]
    [InlineData("ss -tm")]
    [InlineData("ss -m")]
    [InlineData("ss -tnpi")]
    [InlineData("ss -tn -m")]
    [InlineData("ss --info")]
    [InlineData("ss -t --memory")]
    [InlineData("ss --inf")]
    [InlineData("ss -te")]
    [InlineData("ss --extended")]
    [InlineData("sudo ss -tin")]
    [InlineData("sudo ss -ti dst 10.0.0.5")]
    [InlineData("ss -tin | grep md5")]
    public void ss_연결_속_정보는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ss")]
    [InlineData("ss -s")]
    [InlineData("ss -tn")]
    [InlineData("ss -tln")]
    [InlineData("ss -tulpn")]
    [InlineData("sudo ss -tulpn")]
    [InlineData("ss -ant")]
    [InlineData("ss -o state established")]
    [InlineData("ss -xl")]
    [InlineData("ss -4tn dst 10.0.0.5")]
    [InlineData("ss --tcp --listening --numeric --processes")]
    public void ss_흔한_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>procps 3.3.10 은 BSD 식으로 다시 읽을 때 N 이 다음 낱말을 값으로 삼켜, 첫 해석을 실패시킨 틀린 낱말이 사라진다</summary>
    [Theory]
    [InlineData("ps -eN")]
    [InlineData("ps -eN --sort=bogus 1234")]
    [InlineData("sudo ps -eN --sort=bogus 1234")]
    [InlineData("ps -eNobogus 1234")]
    [InlineData("ps -aeN --sort=x")]
    [InlineData("ps -eN 1,2 1234")]
    [InlineData("ps -e -N --sort=x 1")]
    [InlineData("ps -N -e --sort=x 1")]
    public void ps_e_와_N_은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps -N -p 1")]
    [InlineData("ps -ef --deselect")]
    public void ps_고르기_뒤집기는_e_없이_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>BSD 낱말 f(트리) · w(너비)는 첫 해석을 실패시키지 않는다</summary>
    [Theory]
    [InlineData("ps -ef f")]
    [InlineData("ps -ef w")]
    [InlineData("ps -ef ww")]
    [InlineData("ps -ef fww")]
    [InlineData("ps ww -ef")]
    [InlineData("ps -eo pid,ppid,cmd f")]
    [InlineData("ps -eo pid,cmd ww")]
    [InlineData("ps -eo pid,cmd --sort=pid f")]
    [InlineData("ps -eLf ww")]
    public void ps_e_뒤의_트리_너비는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps -eLf f")]
    [InlineData("ps -eT f")]
    [InlineData("ps -em wf")]
    [InlineData("ps f -eL")]
    [InlineData("ps -aef f")]
    [InlineData("ps -def ww")]
    [InlineData("ps -ef x")]
    [InlineData("ps -ef fx")]
    [InlineData("ps -ef wwe")]
    [InlineData("ps -ef u")]
    [InlineData("ps -ef -o pid f")]
    [InlineData("ps -ef -u nosuchuser f")]
    [InlineData("ps -eN f")]
    public void ps_e_와_부딪치는_BSD_낱말은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    /// <summary>FreeBSD 의 -w 간격은 -4 · -6 뒤에 묶어도 끝나지 않는다</summary>
    [Theory]
    [InlineData("netstat -4w6")]
    [InlineData("netstat -n4w6")]
    [InlineData("netstat -46w6")]
    [InlineData("netstat -6w1")]
    [InlineData("netstat -I=eth0 -4w6")]
    [InlineData("netstat -w4")]
    public void netstat_숫자_뒤에_묶은_간격은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("netstat -4")]
    [InlineData("netstat -n4")]
    [InlineData("netstat -4tln")]
    [InlineData("netstat -w")]
    [InlineData("netstat -tulpn")]
    [InlineData("netstat -rn")]
    public void netstat_흔한_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
