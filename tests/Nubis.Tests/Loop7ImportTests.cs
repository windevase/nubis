using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프7 가져오기 회귀 테스트: 목록의 다른 지점 배스천 · 이름만 같은 배스천 · 바꾼 포트만 적은 표 · 이미 있는 서버의 select</summary>
public class Loop7ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, bool usePublic = false, int port = 22, bool cloud = false) =>
        new() { Label = name, Address = address, PrivateIp = cloud ? address : null, PublicIp = publicIp, UsePublicIp = usePublic, Port = port, Protocol = Protocol.Ssh, CloudProfileId = cloud ? Guid.NewGuid() : null };

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n").Hosts, hosts, D);

    /// <summary>기본으로 체크된 줄만 등록한다</summary>
    private static (ImportPlan Plan, ImportApplyResult Result) Import(List<HostEntry> hosts, params string[] lines)
    {
        var plan = Plan(hosts, lines);
        return (plan, ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, updateExisting: true));
    }

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={h.EffectiveAddress}:{h.Port}").ToArray();

    // ───────── e-01 · e-06 ─────────

    [Theory]
    [InlineData("bastion", false, "bastion")]
    [InlineData("dev-bastion", true, "prod-bastion")]   // 클라우드 호스트는 이름이 달라도 같은 서버로 본다
    [InlineData("bastion", false, "10.0.0.10")]         // 사설 IP 로 적은 점프 서버
    public void 목록의_배스천과_공인_IP_가_다르면_점프_서버를_비우고_알린다(string listed, bool cloud, string jump)
    {
        var hosts = new List<HostEntry> { E(listed, "10.0.0.10", "1.1.1.9", usePublic: true, cloud: cloud) };
        var name = jump == "10.0.0.10" ? "bastion" : jump;
        var (plan, result) = Import(hosts, "서버명 | 사설 IP | 공인 IP | 점프 서버",
            $"{name} | 10.0.0.10 | 2.2.2.9 | ", $"busan-web01 | 10.0.0.1 | 2.2.2.2 | {jump}", $"busan-web02 | 10.0.0.2 | 2.2.2.2 | {jump}");
        Assert.Equal(3, hosts.Count);
        Assert.All(hosts, h => Assert.Null(h.JumpHostId));
        Assert.All(plan.Rows.Skip(1), r => Assert.Null(r.JumpText));
        Assert.All(plan.Rows.Skip(1), r => Assert.Contains("여러 곳", r.Message));
        Assert.Equal(2, result.Warnings.Count(w => w.Contains("여러 곳")));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("찾지 못해"));
    }

    [Fact]
    public void 다른_지점일_수_있는_배스천_뒤의_서버로_목록의_이름을_바꾸지_않는다()
    {
        var bastion = E("bastion", "10.0.0.10", "1.1.1.9");
        var web = E("seoul-web01", "10.0.0.1");
        web.JumpHostId = bastion.Id;
        var hosts = new List<HostEntry> { bastion, web };
        Import(hosts, "서버명 | 사설 IP | 공인 IP | 점프 서버", "bastion | 10.0.0.10 | 2.2.2.9 | ", "busan-web01 | 10.0.0.1 |  | bastion");
        Assert.Equal(new[] { "bastion=10.0.0.10:22", "seoul-web01=10.0.0.1:22", "busan-web01=10.0.0.1:22" }, Show(hosts));
        Assert.Null(hosts[2].JumpHostId);
    }

    [Fact]
    public void 공인_IP_가_같은_목록의_배스천은_연결하고_실제_호스트를_보인다()
    {
        var hosts = new List<HostEntry> { E("dev-bastion", "10.0.0.10", "1.1.1.9", usePublic: true, cloud: true) };
        var (plan, result) = Import(hosts, "서버명 | 사설 IP | 공인 IP | 점프 서버", "my-bastion | 10.0.0.10 | 1.1.1.9 | ", "web01 | 10.0.0.1 |  | my-bastion");
        Assert.Equal(hosts[0].Id, hosts[1].JumpHostId);
        Assert.Contains("dev-bastion (1.1.1.9)", plan.Rows[1].JumpText);
        Assert.Empty(result.Warnings);
    }

    // ───────── e-02 ─────────

    [Theory]
    [InlineData("172.16.1.10", "172.16.2.10")]
    [InlineData("bastion.seoul.example.com", "bastion.busan.example.com")]
    [InlineData("10.0.0.10", "2.2.2.9")]
    public void 이름이_같은_배스천의_주소가_다르면_공인_IP_를_몰라도_비운다(string a, string b)
    {
        const string header = "서버명 | 주소 | 점프 서버";
        var plan = Plan(new List<HostEntry>(), header, $"bastion | {a} | ", "web01 | 192.168.0.1 | bastion", $"bastion | {b} | ", "db01 | 192.168.0.5 | bastion");
        Assert.All(new[] { 1, 3 }, i => Assert.Null(plan.Rows[i].JumpText));
        Assert.All(new[] { 1, 3 }, i => Assert.Contains("여러 곳", plan.Rows[i].Message));

        // 목록에 이미 있는 배스천들도
        plan = Plan(new List<HostEntry> { E("bastion", a), E("bastion", b) }, header, "web01 | 192.168.0.1 | bastion");
        Assert.Null(plan.Rows[0].JumpText);
        Assert.Contains("여러 곳", plan.Rows[0].Message);
    }

    [Fact]
    public void 같은_배스천을_포트별로_적거나_사설_공인_주소로_두_번_등록한_것은_모호하지_않다()
    {
        var plan = Plan(new List<HostEntry>(), "서버명 | 주소 | 포트 | 점프 서버", "bastion | 10.0.0.10 | 22 | ", "bastion | 10.0.0.10 | 2222 | ", "web01 | 10.0.0.1 | 22 | bastion");
        Assert.Contains("bastion (10.0.0.10)", plan.Rows[2].JumpText);
        plan = Plan(new List<HostEntry> { E("bastion", "10.0.0.10", "1.1.1.9", cloud: true), E("bastion", "1.1.1.9") }, "서버명 | 주소 | 점프 서버", "web01 | 10.0.0.1 | bastion");
        Assert.Contains("bastion (10.0.0.10)", plan.Rows[0].JumpText);
    }

    // ───────── e-03 ─────────

    private static readonly string[] CustomPortTable =
    {
        "서버명 | 공인 IP | 사설 IP | SSH 포트", "web01 | 1.1.1.1 | 10.0.0.1 | ", "web02 | 1.1.1.1 | 10.0.0.2 | ", "db01 | 1.1.1.1 | 10.0.0.11 | 2222", "db02 | 1.1.1.1 | 10.0.0.12 | 10022",
    };

    [Fact]
    public void 바꾼_포트만_적은_표는_NAT_표가_아니다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, CustomPortTable);
        Assert.Equal(new[] { "web01=10.0.0.1:22", "web02=10.0.0.2:22", "db01=10.0.0.11:2222", "db02=10.0.0.12:10022" }, Show(hosts));
        Import(hosts, CustomPortTable);
        Assert.Equal(4, hosts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 바꾼_포트가_사설_IP_로_이미_등록된_서버는_그대로_둔다(bool cloud)
    {
        var hosts = new List<HostEntry> { E("db01", "10.0.0.11", port: 2222, cloud: cloud) };
        // web02 를 빼면 포트가 적힌 줄이 절반을 넘는다 — 목록에 있는 db01 만 사설 IP 로 보고 나머지 줄은 표만 보고 정한다
        var (plan, _) = Import(hosts, CustomPortTable.Where(l => !l.StartsWith("web02")).ToArray());
        Assert.Equal(ImportStatus.Existing, plan.Rows[1].Status);
        Assert.Equal(new[] { "db01=10.0.0.11:2222", "web01=10.0.0.1:22", "db02=1.1.1.1:10022" }, Show(hosts));
    }

    // ───────── e-04 · e-05 ─────────

    [Fact]
    public void 이미_등록된_서버를_select_하면_VIP_만_다른_줄을_고르지_않는다()
    {
        var web = E("web01", "10.0.0.1");
        web.SharedPublicIp = "1.1.1.1";
        var plan = Plan(new List<HostEntry> { web }, "서버명 | 사설 IP | 공인 IP",
            "web01 | 10.0.0.1 | 1.1.1.2", "web02 | 10.0.0.2 | 1.1.1.2", "web01 | 10.0.0.1 | 1.1.1.1", "web02 | 10.0.0.2 | 1.1.1.1");
        var (selected, unmatched) = McpImport.SelectRows(plan.Rows, new[] { "web01" }, false);
        Assert.Empty(selected);
        Assert.Equal(new[] { "web01" }, unmatched);
        Assert.Contains("이미 목록에 있음", McpImport.UnmatchedMessage(plan.Rows, unmatched, false));
    }

    [Fact]
    public void 배스천까지_VIP_마다_적은_표는_웹_줄에도_같은_서버일_수_있다고_알린다()
    {
        var plan = Plan(new List<HostEntry>(), "서버명 | 사설 IP | 공인 IP | 점프 서버",
            "bastion | 10.0.0.10 | 1.1.1.1 | ", "web01 | 10.0.0.1 | 1.1.1.1 | bastion", "bastion | 10.0.0.10 | 1.1.1.2 | ", "web01 | 10.0.0.1 | 1.1.1.2 | bastion");
        Assert.DoesNotContain("앞 줄과 이름", plan.Rows[1].Message);
        Assert.Contains("앞 줄과 이름", plan.Rows[3].Message);
        Assert.True(plan.Rows[3].IsSelected);
    }
}
