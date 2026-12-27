using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프10 가져오기 회귀 테스트: 다른 지점의 배스천에 연결하지 않기 · 지점을 모르는 목록의 서버 · 외부 포트 80/443 · 병합이 아닌 빈 공인 IP 칸 · 두 번 가져오기</summary>
public class Loop10ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, int port = 22, string? shared = null) =>
        new() { Label = name, Address = address, PublicIp = publicIp, SharedPublicIp = shared, Port = port, Protocol = Protocol.Ssh };

    private static ImportPlan Import(List<HostEntry> hosts, params string[] lines) => Import(hosts, out _, lines);

    private static ImportPlan Import(List<HostEntry> hosts, out List<string> warnings, params string[] lines)
    {
        var parsed = TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n");
        warnings = parsed.Warnings;
        var plan = ImportMerge.Plan(parsed.Hosts, hosts, D);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, updateExisting: true);
        return plan;
    }

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={h.EffectiveAddress}:{h.Port} {h.Protocol}").ToArray();
    private static HostEntry? JumpHost(List<HostEntry> hosts, string name) => hosts.Find(h => h.Id == hosts.Single(x => x.Label == name).JumpHostId);
    private static string? Jump(List<HostEntry> hosts, string name) => JumpHost(hosts, name)?.Label;

    // ───────── e-01: 다른 지점의 배스천 ─────────

    [Theory]
    [InlineData("10.0.0.10", "pus-bastion")]   // 사설 IP 로 적은 점프 서버 (M06)
    [InlineData("bastion", "bastion")]         // 두 지점의 이름이 같음 (J06)
    public void 목록에_같은_지점의_배스천이_있으면_표의_다른_지점_배스천보다_먼저다(string spec, string pusanName)
    {
        var seoul = E(spec == "bastion" ? "bastion" : "sel-bastion", "10.0.0.10", shared: "1.1.1.1");
        var hosts = new List<HostEntry> { seoul };
        Import(hosts, "서버명|공인 IP|사설 IP|내부 포트|외부 포트|점프 서버", $"sel-web01|1.1.1.1|10.0.0.1|22||{spec}", $"{pusanName}|2.2.2.2|10.0.0.10|22|10022|", $"pus-web01|2.2.2.2|10.0.0.1|22||{spec}");
        Assert.Same(seoul, JumpHost(hosts, "sel-web01"));
        Assert.Equal("2.2.2.2", JumpHost(hosts, "pus-web01")?.EffectiveAddress);
    }

    [Theory]
    [InlineData("자기 공인 IP", "10.0.0.10", "1.1.1.1", null)]   // J16
    [InlineData("NAT 아님", "10.0.0.10", null, "1.1.1.1")]       // J05
    public void NAT_가_아닌_표도_같은_지점의_목록_배스천을_고른다(string _, string address, string? publicIp, string? shared)
    {
        var seoul = E("sel-bastion", address, publicIp, shared: shared);
        var hosts = new List<HostEntry> { seoul };
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "pus-bastion|2.2.2.2|10.0.0.10|", "sel-web01|1.1.1.1|10.0.0.1|10.0.0.10");
        Assert.Same(seoul, JumpHost(hosts, "sel-web01"));
    }

    [Theory]
    [InlineData(false)]   // 표에 서울 배스천 줄이 빠짐 (J04)
    [InlineData(true)]    // 서울 배스천이 공인 IP 와 외부 포트로만 등록돼 사설 IP 를 모름 (J02)
    public void 같은_지점의_배스천을_모르면_다른_지점에_연결하지_않고_알린다(bool listed)
    {
        var hosts = new List<HostEntry>();
        if (listed) hosts.Add(E("sel-bastion", "1.1.1.1", port: 10022));
        var plan = Import(hosts, "서버명|공인 IP|외부 포트|사설 IP|점프 서버", "pus-bastion|2.2.2.2|10022|10.0.0.10|", "pus-web01|2.2.2.2||10.0.0.1|10.0.0.10",
            "sel-web01|1.1.1.1||10.0.0.1|10.0.0.10", "sel-web02|1.1.1.1||10.0.0.2|10.0.0.10");
        Assert.Equal("pus-bastion", Jump(hosts, "pus-web01"));
        Assert.Null(hosts.Single(h => h.Label == "sel-web01").JumpHostId);
        Assert.Null(hosts.Single(h => h.Label == "sel-web02").JumpHostId);
        Assert.All(plan.Rows.Skip(2), r => Assert.Contains("여러 곳", r.Message));
    }

    [Fact]
    public void 그_지점의_같은_사설_IP_가_윈도우면_다른_지점의_배스천에_연결하지_않는다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|외부 포트|사설 IP|내부 포트|점프 서버", "win|2.2.2.2|13389|10.0.0.10|3389|", "bas|1.1.1.1|10022|10.0.0.10|22|", "web01|1.1.1.1||10.0.0.1|22|10.0.0.10", "web02|2.2.2.2||10.0.0.2|22|10.0.0.10");
        Assert.Equal("bas", Jump(hosts, "web01"));
        Assert.Null(hosts.Single(h => h.Label == "web02").JumpHostId);
    }

    [Fact]
    public void 공인_IP_를_모르는_줄은_같은_점프를_적은_줄의_지점이_어긋나면_함께_비운다()
    {
        var hosts = new List<HostEntry>();
        // 병합된 칸이라 web2 도 web1 의 지점(1.1.1.1)일 수 있다
        Import(hosts, "서버명|사설 IP|공인 IP|내부 포트|외부 포트|점프 서버", "web1|10.0.0.1|1.1.1.1|22|10122|10.0.0.10", "web2|10.0.0.2||22||10.0.0.10", "bastion|10.0.0.10|2.2.2.2|22|10022|", "web4|10.0.0.4|2.2.2.2|22|10422|10.0.0.10");
        Assert.Null(hosts.Single(h => h.Label == "web1").JumpHostId);
        Assert.Null(hosts.Single(h => h.Label == "web2").JumpHostId);
        Assert.Equal("bastion", Jump(hosts, "web4"));
    }

    [Theory]
    [InlineData("10.0.0.10")]
    [InlineData("bastion")]
    public void 배스천이_자기_공인_IP_를_가진_한_지점의_표는_계속_연결한다(string spec)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "bastion|1.1.1.9|10.0.0.10|", $"web01|1.1.1.1|10.0.0.1|{spec}", $"web02|1.1.1.1|10.0.0.2|{spec}");
        Assert.Equal("bastion", Jump(hosts, "web01"));
        Assert.Equal("bastion", Jump(hosts, "web02"));
    }

    // ───────── e-02 · e-05: 지점을 모르는 목록의 서버 ─────────

    [Fact]
    public void 이름이_같은_두_지점의_배스천을_지점을_모르는_목록의_하나로_합치지_않는다()
    {
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.10") };
        Import(hosts, "서버명|공인 IP|사설 IP|내부 포트|외부 포트|점프 서버", "bastion|1.1.1.1|10.0.0.10|22|10022|", "web01|1.1.1.1|10.0.0.1|22||bastion", "bastion|2.2.2.2|10.0.0.10|22|10022|", "web11|2.2.2.2|10.0.0.1|22||bastion");
        Assert.Equal("1.1.1.1:10022", $"{JumpHost(hosts, "web01")?.EffectiveAddress}:{JumpHost(hosts, "web01")?.Port}");
        Assert.Equal("2.2.2.2:10022", $"{JumpHost(hosts, "web11")?.EffectiveAddress}:{JumpHost(hosts, "web11")?.Port}");
    }

    [Fact]
    public void 두_지점의_같은_이름_서버는_모두_외부_포트로_등록한다()
    {
        var hosts = new List<HostEntry> { E("web01", "10.0.0.1") };
        Import(hosts, "서버명|공인 IP|사설 IP|내부 포트|외부 포트", "web01|1.1.1.1|10.0.0.1|22|10122", "web02|1.1.1.1|10.0.0.2|22|10222", "web01|2.2.2.2|10.0.0.1|22|10122", "web02|2.2.2.2|10.0.0.2|22|10222");
        Assert.Equal(new[] { "web01=10.0.0.1:22 Ssh", "web01=1.1.1.1:10122 Ssh", "web02=1.1.1.1:10222 Ssh", "web01=2.2.2.2:10122 Ssh", "web02=2.2.2.2:10222 Ssh" }, Show(hosts));
    }

    [Fact]
    public void 바꾼_주소가_다른_줄과_겹치면_외부_포트로_두고_두_번_가져와도_늘지_않는다()
    {
        var table = new[] { "서버명|공인 IP|사설 IP|내부 포트|외부 포트", "sel-web1||10.0.0.1|22|", "sel-web2||10.0.0.2|22|", "pus-web1|2.2.2.2|10.0.0.1|22|10122", "pus-web2|2.2.2.2|10.0.0.2|22|10222" };
        var hosts = new List<HostEntry> { E("pus-web1", "10.0.0.1") };
        Import(hosts, table);
        var first = Show(hosts);
        Assert.Contains("pus-web1=2.2.2.2:10122 Ssh", first);
        Import(hosts, table);
        Assert.Equal(first, Show(hosts));
    }

    // ───────── e-03 · e-08: 외부 포트 열의 이름 ─────────

    [Theory]
    [InlineData("SSH 내부 포트|SSH 외부 포트", "22|443", "22|10122", "a=1.1.1.1:443 Ssh", "b=1.1.1.1:10122 Ssh")]
    [InlineData("RDP 외부 포트|RDP 내부 포트", "443|3389", "13389|3389", "a=1.1.1.1:443 Rdp", "b=1.1.1.1:13389 Rdp")]
    public void 외부_포트_열이_SSH_RDP_면_443_도_쓴다(string columns, string a, string b, string first, string second)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, $"서버명|공인 IP|사설 IP|{columns}", $"a|1.1.1.1|10.0.0.10|{a}", $"b|1.1.1.1|10.0.0.1|{b}");
        Assert.Equal(new[] { first, second }, Show(hosts));
    }

    [Fact]
    public void 웹_서비스의_포트로_보고_버리면_줄_번호와_함께_알린다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, out var warnings, "서버명|공인 IP|사설 IP|SSH 포트|외부 오픈 포트", "web01|1.1.1.1|10.0.0.1|22|443", "web02|1.1.1.2|10.0.0.2|22|10222");
        Assert.Equal(new[] { "web01=1.1.1.1:22 Ssh", "web02=1.1.1.2:10222 Ssh" }, Show(hosts));
        Assert.Contains(warnings, w => w.Contains("443") && w.Contains("2"));
    }

    [Fact]
    public void 내부_포트_열이_없으면_외부_포트_열_이름의_RDP_SSH_로_종류를_정한다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|외부 SSH 포트|외부 RDP 포트", "web01|1.1.1.1|10.0.0.1|10122|", "win01|1.1.1.1|10.0.0.2||13389");
        Assert.Equal(new[] { "web01=1.1.1.1:10122 Ssh", "win01=1.1.1.1:13389 Rdp" }, Show(hosts));
    }

    // ───────── e-04: 병합이 아닌 빈 공인 IP 칸 ─────────

    [Fact]
    public void 줄마다_적은_공인_IP_는_빈칸에_채우지_않는다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|외부 포트|사설 IP", "web01|1.1.1.1|10122|10.0.0.1", "web02|1.1.1.1|10222|10.0.0.2", "web11||10322|10.1.0.1");
        Assert.Equal("web11=10.1.0.1:22 Ssh", Show(hosts)[2]);
    }

    [Fact]
    public void 그룹이_바뀐_줄부터는_병합된_공인_IP_를_채우지_않고_채운_줄_번호를_알린다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, out var warnings, "구분|서버명|공인 IP|외부 포트|사설 IP", "서울|web01|1.1.1.1|10122|10.0.0.1", "|web02||10222|10.0.0.2", "부산|web11||20122|10.1.0.1", "|web12||20222|10.1.0.2");
        Assert.Equal(new[] { "web01=1.1.1.1:10122 Ssh", "web02=1.1.1.1:10222 Ssh", "web11=10.1.0.1:22 Ssh", "web12=10.1.0.2:22 Ssh" }, Show(hosts));
        Assert.Contains(warnings, w => w.Contains("병합된 셀") && w.Contains("(1개, 병합된 셀): 3"));
    }

    // ───────── e-06 · e-07: 이미 등록된 서버 ─────────

    [Fact]
    public void 사설_IP_로_등록된_배스천도_공인_IP_와_외부_포트로_적은_점프로_찾는다()
    {
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.10", shared: "1.1.1.1") };
        Import(hosts, "서버명|공인 IP|사설 IP|내부 포트|외부 포트|점프 서버", "bastion|1.1.1.1|10.0.0.10|22|10022|", "web01|1.1.1.1|10.0.0.1|22||1.1.1.1:10022");
        Assert.Equal(2, hosts.Count);
        Assert.Equal("bastion", Jump(hosts, "web01"));
    }

    [Fact]
    public void 사설_IP_가_앞인_표도_공인_IP_와_외부_포트로_등록된_서버를_찾는다()
    {
        var hosts = new List<HostEntry> { E("web01", "1.1.1.1", port: 10122), E("web02", "1.1.1.1", port: 10222) };
        Import(hosts, "서버명|사설 IP|내부 포트|공인 IP|외부 포트", "web01|10.0.0.1|22|1.1.1.1|10122", "web02|10.0.0.2|22|1.1.1.1|10222");
        Assert.Equal(new[] { "web01=1.1.1.1:10122 Ssh", "web02=1.1.1.1:10222 Ssh" }, Show(hosts));
    }

    [Fact]
    public void 외부_포트가_빈_자기_공인_IP_줄도_사설_IP_로_등록된_서버를_찾는다()
    {
        var hosts = new List<HostEntry> { E("web01", "10.0.0.1") };
        Import(hosts, "서버명|공인 IP|사설 IP|내부 포트|외부 포트", "web01|1.1.1.1|10.0.0.1|22|");
        Assert.Single(hosts);
    }

    [Fact]
    public void 외부_포트를_새로_연_표를_다시_가져와도_늘지_않는다()
    {
        const string header = "서버명|공인 IP|외부 포트|사설 IP";
        var hosts = new List<HostEntry>();
        Import(hosts, header, "web01|1.1.1.1||10.0.0.1", "web02|1.1.1.1|10222|10.0.0.2");
        Import(hosts, header, "web01|1.1.1.1|10122|10.0.0.1", "web02|1.1.1.1|10222|10.0.0.2");
        Assert.Equal(new[] { "web01=10.0.0.1:22 Ssh", "web02=1.1.1.1:10222 Ssh" }, Show(hosts));
    }
}
