using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프11 가져오기 회귀 테스트: 역할 그룹에 걸친 병합 공인 IP · 점프 서버마다 따로 보는 지점 판정 · 지점별로 나눠 가져온 표</summary>
public class Loop11ImportTests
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

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={h.EffectiveAddress}:{h.Port}").ToArray();
    private static string?[] Jumps(List<HostEntry> hosts, string name) => hosts.Where(h => h.Label == name).Select(h => hosts.Find(x => x.Id == h.JumpHostId)?.Label).ToArray();

    private static void AssertJump(List<HostEntry> hosts, string? jump, params string[] names)
    {
        foreach (var n in names)
        {
            Assert.NotEmpty(Jumps(hosts, n));
            Assert.All(Jumps(hosts, n), j => Assert.Equal(jump, j));
        }
    }

    // ───────── e-01: 역할 그룹에 걸친 병합 공인 IP ─────────

    [Fact]
    public void 역할_그룹이_바뀌어도_같은_대역이면_병합된_공인_IP_를_채우고_다시_가져와도_늘지_않는다()
    {
        var table = new[] { "구분|서버명|공인 IP|외부 포트|사설 IP|내부 포트", "WEB|web01|1.1.1.1|10122|10.0.0.1|22", "|web02||10222|10.0.0.2|22", "WAS|was01||10322|10.0.0.3|22", "DB|db01||10522|10.0.0.5|22" };
        var expected = new[] { "web01=1.1.1.1:10122", "web02=1.1.1.1:10222", "was01=1.1.1.1:10322", "db01=1.1.1.1:10522" };
        var hosts = new List<HostEntry>();
        Import(hosts, table);
        Assert.Equal(expected, Show(hosts));
        Import(hosts, table);
        Assert.Equal(expected, Show(hosts));
    }

    [Theory]
    [InlineData("WEB", "DB 서버", true)]     // 역할마다 서브넷을 나눈 한 지점
    [InlineData("본사", "지사", false)]      // 이름만으로는 지점일 수 있다
    public void 서브넷이_다른_그룹은_역할일_때만_이어서_채운다(string first, string second, bool filled)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "구분|서버명|공인 IP|외부 포트|사설 IP", $"{first}|a|1.1.1.1|10122|10.0.1.1", $"{second}|b||10222|10.0.2.1");
        Assert.Equal(filled ? "b=1.1.1.1:10222" : "b=10.0.2.1:22", Show(hosts)[1]);
    }

    [Fact]
    public void 첫_줄에만_공인_IP_를_따로_적은_표의_병합된_칸도_채운다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|외부 포트|사설 IP", "bastion|1.1.1.1|10022|10.0.0.10", "web01|1.1.1.1|10122|10.0.0.1", "web02||10222|10.0.0.2", "web03||10322|10.0.0.3");
        Assert.Equal(new[] { "bastion=1.1.1.1:10022", "web01=1.1.1.1:10122", "web02=1.1.1.1:10222", "web03=1.1.1.1:10322" }, Show(hosts));
    }

    [Fact]
    public void 묶음의_뒤쪽_줄이라도_사설_IP_가_겹치면_그_묶음은_채우지_않고_버린_외부_포트를_알린다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, out var warnings, "구분|서버명|공인 IP|외부 포트|사설 IP|내부 포트", "서울|s1|1.1.1.1|10122|10.0.0.1|22", "|s2||10222|10.0.0.2|22", "부산|p3||20322|10.0.0.3|22", "|p1||20122|10.0.0.1|22");
        Assert.Equal(new[] { "s1=1.1.1.1:10122", "s2=1.1.1.1:10222", "p3=10.0.0.3:22", "p1=10.0.0.1:22" }, Show(hosts));
        Assert.Contains(warnings, w => w.Contains("외부 포트를 쓰지 않고") && w.Contains("(2개): 4-5"));
    }

    // ───────── e-02 · e-05: 무관한 겹침이 표 전체의 점프를 비우지 않기 ─────────

    [Fact]
    public void 한_서버를_서비스별_공인_IP_로_두_번_적어도_점프를_유지한다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "bastion|1.1.1.9|10.0.0.10|", "web01|1.1.1.1|10.0.0.1|10.0.0.10", "web01|1.1.1.2|10.0.0.1|10.0.0.10", "db01||10.0.0.5|10.0.0.10", "db02||10.0.0.6|10.0.0.10");
        AssertJump(hosts, "bastion", "web01", "db01", "db02");
    }

    [Fact]
    public void 한쪽의_공인_IP_를_모르는_겹침은_그_줄들만_비운다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "bastion|1.1.1.9|10.0.0.10|", "홈페이지|1.1.1.1|10.0.0.1|10.0.0.10", "관리자페이지||10.0.0.1|10.0.0.10", "API|1.1.1.2|10.0.0.2|10.0.0.10", "DB||10.0.0.5|10.0.0.10");
        AssertJump(hosts, null, "홈페이지");
        AssertJump(hosts, "bastion", "API", "DB");
    }

    [Fact]
    public void 다른_배스천을_거치는_서버끼리는_사설_IP_가_겹쳐도_된다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "sel-bas|1.1.1.9|10.0.0.10|", "sel-web|1.1.1.1|10.0.0.1|10.0.0.10", "sel-db|1.1.1.1|192.168.0.5|10.0.0.10",
            "pus-bas|2.2.2.9|10.9.0.10|", "pus-web|2.2.2.2|10.9.0.1|10.9.0.10", "pus-db|2.2.2.2|192.168.0.5|10.9.0.10");
        AssertJump(hosts, "sel-bas", "sel-web", "sel-db");
        AssertJump(hosts, "pus-bas", "pus-web", "pus-db");
    }

    [Fact]
    public void 배스천과_공인_대역이_같은_NAT_가_둘이면_한_지점으로_본다()
    {
        var hosts = new List<HostEntry>();
        var table = new[] { "서버명|공인 IP|사설 IP|점프 서버", "bastion|1.1.1.9|10.0.0.10|", "a1|1.1.1.1|10.0.1.1|10.0.0.10", "a2|1.1.1.1|10.0.1.2|10.0.0.10", "c1|1.1.1.2|10.0.2.1|10.0.0.10", "c2|1.1.1.2|10.0.2.2|10.0.0.10" };
        // 두 지점일 수도 있어 체크는 꺼 두지만(Loop12), 고르면 그대로 연결한다
        var plan = ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", table.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);
        ImportMerge.Apply(plan, plan.Rows.ToList(), hosts, updateExisting: true);
        AssertJump(hosts, "bastion", "a1", "a2", "c1", "c2");
    }

    [Fact]
    public void 이름으로_적은_점프는_같은_서버를_VIP_로_한_번_더_적은_줄에도_연결한다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "bastion|1.1.1.1|10.0.0.10|", "web01|1.1.1.1|10.0.0.1|bastion", "web01|1.1.1.7|10.0.0.1|bastion");
        AssertJump(hosts, "bastion", "web01");
    }

    [Theory]
    [InlineData("2.2.2.1", "web01")]     // 이름이 같아도 공인 대역이 다르면 다른 지점일 수 있다
    [InlineData("1.1.1.2", "other01")]   // 대역이 같아도 이름이 다르면 다른 서버다
    public void 어느_지점인지_모르는_겹침은_계속_비운다(string publicIp, string name)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "bastion|1.1.1.9|10.0.0.10|", "web01|1.1.1.1|10.0.0.1|10.0.0.10", $"{name}|{publicIp}|10.0.0.1|10.0.0.10", "db01||10.0.0.5|10.0.0.10");
        AssertJump(hosts, null, "web01", "db01");
    }

    [Fact]
    public void 공인_IP_를_모르는_줄은_표에_두_지점이_섞여_있으면_비운다()
    {
        var hosts = new List<HostEntry>();
        // 겹치는 짝(10.0.0.1)은 점프 서버를 거치지 않거나 자기 지점의 배스천을 거치지만, 표에 두 망이 있다는 것은 알 수 있다
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "sel-app|1.1.1.1|10.0.0.1|", "sel-web2|1.1.1.1|10.0.0.2|", "sel-web3||10.0.0.3|10.0.0.10", "pus-bastion|2.2.2.2|10.0.0.10|", "pus-web1|2.2.2.2|10.0.0.1|10.0.0.10");
        AssertJump(hosts, null, "sel-web3");
        AssertJump(hosts, "pus-bastion", "pus-web1");
    }

    // ───────── e-03 · j-01: 지점별로 나눠 가져온 표 ─────────

    [Theory]
    [InlineData("10.0.0.10", "1.1.1.1", 2)]   // D04 · j-01 의 1
    [InlineData("10.0.0.10", "1.1.1.1", 1)]   // 부산 줄이 하나뿐이라 공인 IP 를 혼자 씀 (j-01 의 1g)
    [InlineData("10.0.0.10", "1.1.1.9", 2)]   // 서울 배스천이 자기 공인 IP 를 가짐 (D01)
    [InlineData("sel-bastion", "1.1.1.1", 2)] // 이름으로 적음 (H03)
    public void 서울_표를_가져온_뒤_배스천_줄이_없는_부산_표는_서울_배스천에_연결하지_않고_알린다(string spec, string bastionIp, int count)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", $"sel-bastion|{bastionIp}|10.0.0.10|", $"sel-web01|1.1.1.1|10.0.0.1|{spec}", $"sel-web02|1.1.1.1|10.0.0.2|{spec}");
        AssertJump(hosts, "sel-bastion", "sel-web01", "sel-web02");
        var plan = Import(hosts, new[] { "서버명|공인 IP|사설 IP|점프 서버", $"pus-web01|2.2.2.2|10.0.0.1|{spec}", $"pus-web02|2.2.2.2|10.0.0.2|{spec}" }.Take(count + 1).ToArray());
        Assert.Equal(3 + count, hosts.Count);
        Assert.All(hosts.Skip(3), h => Assert.Null(h.JumpHostId));
        Assert.All(plan.Rows, r => Assert.Contains("여러 곳", r.Message));
        AssertJump(hosts, "sel-bastion", "sel-web01", "sel-web02");
    }

    [Fact]
    public void 부산_표에_배스천_줄이_있거나_같은_지점의_표면_계속_연결한다()
    {
        var hosts = new List<HostEntry> { E("sel-bastion", "10.0.0.10", shared: "1.1.1.1"), E("sel-web01", "10.0.0.1", shared: "1.1.1.1") };
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "pus-bastion|2.2.2.2|10.0.0.10|", "pus-web01|2.2.2.2|10.0.0.1|10.0.0.10");
        AssertJump(hosts, "pus-bastion", "pus-web01");
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "sel-web03|1.1.1.1|10.0.0.3|10.0.0.10", "sel-web04|1.1.1.1|10.0.0.4|10.0.0.10");
        AssertJump(hosts, "sel-bastion", "sel-web03", "sel-web04");
    }

    [Theory]
    [InlineData("1.1.1.9", null)]    // 목록의 배스천이 공인 IP 를 혼자 씀 (J16)
    [InlineData(null, "1.1.1.1")]    // NAT 뒤의 배스천과 같은 대역의 공인 IP 를 따로 받은 서버
    public void 지점이_하나뿐이면_체크했을_때_목록의_배스천에_연결한다(string? publicIp, string? shared)
    {
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.10", publicIp, shared: shared) };
        // 배스천을 목록에서 사설 IP 로만 찾았으므로 체크는 꺼져 있다 (루프13 e-02) — 사용자가 고르면 연결한다
        var plan = Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "web01|1.1.1.21|10.0.0.1|10.0.0.10", "web02|1.1.1.22|10.0.0.2|10.0.0.10");
        Assert.Single(hosts);
        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        AssertJump(hosts, "bastion", "web01", "web02");
    }

    [Fact]
    public void 무관한_지점의_목록_호스트는_새_표의_점프를_비우지_않는다()
    {
        var hosts = new List<HostEntry> { E("pus-web01", "10.0.0.1", shared: "2.2.2.2"), E("pus-web02", "10.0.0.2", shared: "2.2.2.2") };
        Import(hosts, "서버명|공인 IP|사설 IP|점프 서버", "sel-bastion|1.1.1.9|10.0.0.10|", "sel-web01|1.1.1.1|10.0.0.1|10.0.0.10", "sel-web02|1.1.1.1|10.0.0.2|10.0.0.10");
        AssertJump(hosts, "sel-bastion", "sel-web01", "sel-web02");
    }

    // ───────── e-04 · e-06 ─────────

    [Fact]
    public void 이름이_한_지점에만_있으면_지점을_모르는_목록의_서버와_맞춘다()
    {
        var hosts = new List<HostEntry> { E("pus-bastion", "10.0.0.10"), E("pus-web01", "10.0.0.1") };
        Import(hosts, "서버명|공인 IP|사설 IP|내부 포트|외부 포트|점프 서버", "sel-bastion|1.1.1.1|10.0.0.10|22|10022|", "sel-web01|1.1.1.1|10.0.0.1|22|10122|sel-bastion",
            "pus-bastion|2.2.2.2|10.0.0.10|22|10022|", "pus-web01|2.2.2.2|10.0.0.1|22|10122|pus-bastion");
        Assert.Equal(new[] { "pus-bastion=10.0.0.10:22", "pus-web01=10.0.0.1:22", "sel-bastion=1.1.1.1:10022", "sel-web01=1.1.1.1:10122" }, Show(hosts));
        AssertJump(hosts, "sel-bastion", "sel-web01");
    }
}
