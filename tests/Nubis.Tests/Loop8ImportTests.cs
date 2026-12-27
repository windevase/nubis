using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프8 가져오기 회귀 테스트: 일부 서버만 연 NAT 표 · 목록의 한 대 때문에 꺼지던 NAT 판정 · 한 공인 IP 뒤의 이름 같은 배스천</summary>
public class Loop8ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, bool usePublic = false, int port = 22, string? shared = null) =>
        new() { Label = name, Address = address, PublicIp = publicIp, UsePublicIp = usePublic, SharedPublicIp = shared, Port = port, Protocol = Protocol.Ssh };

    private static ImportPlan Import(List<HostEntry> hosts, params string[] lines)
    {
        var plan = ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n").Hosts, hosts, D);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, updateExisting: true);
        return plan;
    }

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={h.EffectiveAddress}:{h.Port}").ToArray();

    // ───────── e-01 ─────────

    [Theory]
    [InlineData("외부 포트")]
    [InlineData("외부 SSH 포트")]
    [InlineData("포트(외부)")]
    [InlineData("공인 포트")]
    [InlineData("NAT 포트")]
    [InlineData("External Port")]
    [InlineData("Public Port")]
    public void 외부_포트_열이면_일부만_열어도_공인_IP_와_포트로_등록한다(string column)
    {
        var table = new[] { $"서버명 | 공인 IP | {column} | 사설 IP", "web01 | 1.1.1.1 | 10122 | 10.0.0.1", "was01 | 1.1.1.1 |  | 10.0.0.3", "was02 | 1.1.1.1 | - | 10.0.0.4", "db01 | 1.1.1.1 |  | 10.0.0.5" };
        var hosts = new List<HostEntry>();
        Import(hosts, table);
        Assert.Equal(new[] { "web01=1.1.1.1:10122", "was01=10.0.0.3:22", "was02=10.0.0.4:22", "db01=10.0.0.5:22" }, Show(hosts));
        Assert.All(Import(hosts, table).Rows, r => Assert.Equal(ImportStatus.Existing, r.Status));
        Assert.Equal(4, hosts.Count);
    }

    [Theory]
    [InlineData("SSH 포트")]
    [InlineData("Alternate Port")]   // "nat" 가 들어 있지만 NAT 이 아니다
    [InlineData("내부/외부 포트")]
    public void 외부_포트인지_모르는_열은_바꾼_포트로_본다(string column)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, $"서버명 | 공인 IP | 사설 IP | {column}", "web01 | 1.1.1.1 | 10.0.0.1 | ", "web02 | 1.1.1.1 | 10.0.0.2 | ", "db01 | 1.1.1.1 | 10.0.0.5 | 2222");
        Assert.Equal(new[] { "web01=10.0.0.1:22", "web02=10.0.0.2:22", "db01=10.0.0.5:2222" }, Show(hosts));
    }

    [Theory]
    [InlineData("서버명 | 공인 IP | 외부 포트 | 사설 IP | 내부 포트", "web01=1.1.1.1:10122", "web01 | 1.1.1.1 | 10122 | 10.0.0.1 | 22", "db01 | 1.1.1.1 |  | 10.0.0.5 | 2022", "db02 | 1.1.1.1 |  | 10.0.0.6 | 2023")]
    [InlineData("서버명 | 공인 IP | 사설 IP | 내부 포트 | 외부 포트", "web01=1.1.1.1:10122", "web01 | 1.1.1.1 | 10.0.0.1 | 22 | 10122", "db01 | 1.1.1.1 | 10.0.0.5 | 2022 | ", "db02 | 1.1.1.1 | 10.0.0.6 | 2023 | ")]
    [InlineData("서버명 | 사설 IP | 공인 IP | 외부 포트 | 내부 포트", "web01=10.0.0.1:22", "web01 | 10.0.0.1 | 1.1.1.1 | 10122 | 22", "db01 | 10.0.0.5 | 1.1.1.1 |  | 2022", "db02 | 10.0.0.6 | 1.1.1.1 |  | 2023")]
    [InlineData("서버명 | 사설 IP | 공인 IP | 외부 포트 | 내부 포트", "web01=1.1.1.1:10122", "web01 | 10.0.0.1 | 1.1.1.1 | 10122 | ", "db01 | 10.0.0.5 | 1.1.1.1 |  | 2022", "db02 | 10.0.0.6 | 1.1.1.1 |  | 2023")]
    public void 외부_내부_포트는_접속_주소에_맞는_쪽을_쓴다(string header, string web, string a, string b, string c)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, header, a, b, c);
        Assert.Equal(new[] { web, "db01=10.0.0.5:2022", "db02=10.0.0.6:2023" }, Show(hosts));
    }

    [Fact]
    public void 외부_포트가_겹치면_사설_IP_에_그_포트를_붙이지_않는다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 외부 포트 | 사설 IP | 내부 포트", "web01 | 1.1.1.1 | 443 | 10.0.0.1 | ", "web02 | 1.1.1.1 | 443 | 10.0.0.2 | 2222", "bastion | 1.1.1.1 | 10022 | 10.0.0.10 | 22");
        Assert.Equal(new[] { "web01=10.0.0.1:22", "web02=10.0.0.2:2222", "bastion=1.1.1.1:10022" }, Show(hosts));
    }

    [Fact]
    public void 공인_IP_칸에_붙여_적은_포트도_외부_포트다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 사설 IP", "web01 | 1.1.1.1:10122 | 10.0.0.1", "db01 | 1.1.1.1 | 10.0.0.5", "db02 | 1.1.1.1 | 10.0.0.6");
        Assert.Equal(new[] { "web01=1.1.1.1:10122", "db01=10.0.0.5:22", "db02=10.0.0.6:22" }, Show(hosts));
    }

    [Fact]
    public void 한_서버를_SSH_줄과_포트가_빈_줄로_나눠_적어도_NAT_표다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 사설 IP | 포트", "app01 | 1.1.1.1 | 10.0.0.1 | 2201", "app01 | 1.1.1.1 | 10.0.0.1 | ", "app02 | 1.1.1.1 | 10.0.0.2 | 2202", "app02 | 1.1.1.1 | 10.0.0.2 | ");
        Assert.Equal(new[] { "app01=1.1.1.1:2201", "app01=10.0.0.1:22", "app02=1.1.1.1:2202", "app02=10.0.0.2:22" }, Show(hosts));
    }

    // ───────── e-02 ─────────

    [Theory]
    [InlineData("포트")]
    [InlineData("외부 포트")]
    public void 한_대가_사설_IP_로_등록돼_있어도_나머지는_NAT_표로_본다(string column)
    {
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.10", port: 10022) };
        var plan = Import(hosts, $"서버명 | 공인 IP | {column} | 사설 IP", "bastion | 1.1.1.1 | 10022 | 10.0.0.10", "web01 | 1.1.1.1 | 10122 | 10.0.0.1", "web02 | 1.1.1.1 | 10222 | 10.0.0.2");
        Assert.Equal(ImportStatus.Existing, plan.Rows[0].Status);
        Assert.Equal(new[] { "bastion=10.0.0.10:10022", "web01=1.1.1.1:10122", "web02=1.1.1.1:10222" }, Show(hosts));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1.1.1.1")]
    public void 다른_지점의_서버와_사설_IP_포트가_겹쳐도_그_주소로_등록하지_않는다(string? seoulPublic)
    {
        var hosts = new List<HostEntry> { E("sel-app01", "10.0.0.1", seoulPublic, port: 2201) };
        Import(hosts, "서버명 | 공인 IP | 사설 IP | 포트", "pus-app01 | 2.2.2.2 | 10.0.0.1 | 2201", "pus-app02 | 2.2.2.2 | 10.0.0.2 | 2202");
        Assert.Equal(new[] { "sel-app01=10.0.0.1:2201", "pus-app01=2.2.2.2:2201", "pus-app02=2.2.2.2:2202" }, Show(hosts));
    }

    // ───────── e-03 · e-04 ─────────

    [Theory]
    [InlineData("22", "22")]
    [InlineData("2201", "2202")]
    public void 한_공인_IP_뒤에_이름이_같은_배스천이_둘이면_비우고_알린다(string portA, string portB)
    {
        var plan = Import(new List<HostEntry>(), "서버명 | 공인 IP | 사설 IP | 포트 | 점프 서버", $"bastion | 1.1.1.1 | 172.16.1.10 | {portA} | ",
            $"bastion | 1.1.1.1 | 172.16.2.10 | {portB} | ", "prd-web01 | 1.1.1.1 | 192.168.0.2 |  | bastion", "prd-db01 |  | 192.168.0.5 |  | bastion");
        Assert.All(plan.Rows.Skip(2), r => Assert.Null(r.JumpText));
        Assert.All(plan.Rows.Skip(2), r => Assert.Contains("여러 곳", r.Message));
    }

    [Fact]
    public void 목록에_있는_이름_같은_배스천도_한_공인_IP_뒤의_다른_서버면_비운다()
    {
        foreach (var hosts in new[]
        {
            new List<HostEntry> { E("bastion", "1.1.1.1", port: 2201), E("bastion", "1.1.1.1", port: 2202) },
            new List<HostEntry> { E("bastion", "172.16.1.10", shared: "1.1.1.1"), E("bastion", "172.16.2.10", shared: "1.1.1.1") },
        })
        {
            var plan = Import(hosts, "서버명 | 사설 IP | 공인 IP | 점프 서버", "web01 | 192.168.0.2 | 1.1.1.1 | bastion");
            Assert.Null(plan.Rows[0].JumpText);
            Assert.Contains("여러 곳", plan.Rows[0].Message);
            Assert.Null(hosts[2].JumpHostId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 같은_배스천이_공인_접속과_사설_접속으로_두_번_있으면_연결한다(bool cloudFirst)
    {
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.10", "1.1.1.9", usePublic: true), E("bastion", "10.0.0.10") };
        if (!cloudFirst) hosts.Reverse();
        Import(hosts, "서버명 | IP | 점프 서버", "web01 | 10.0.0.1 | bastion");
        Assert.Equal(hosts[0].Id, hosts[2].JumpHostId);
    }

    // ───────── e-05 · e-06 ─────────

    [Fact]
    public void 점프_서버를_몰라_새로_등록하는_줄도_주소가_같은_호스트를_알린다()
    {
        var bastion = E("bastion", "10.0.0.10", "1.1.1.9");
        var web = E("web01", "10.0.0.1");
        web.JumpHostId = bastion.Id;
        var plan = Import(new List<HostEntry> { bastion, web }, "서버명 | 사설 IP | 공인 IP | 점프 서버", "bastion | 10.0.0.10 | 3.3.3.9 | ", "web-01 | 10.0.0.1 |  | bastion", "web-02 | 10.0.0.2 |  | bastion");
        Assert.Contains("'web01' 와 사설 IP 는 같지만", plan.Rows[1].Message);
        Assert.DoesNotContain("사설 IP 는 같지만", plan.Rows[2].Message);
    }

    [Fact]
    public void select_에_공인_IP_만_다른_줄이_여럿_맞으면_첫_줄만_고른다()
    {
        var hosts = new List<HostEntry> { E("web01", "10.0.0.1", shared: "1.1.1.9") };
        var plan = ImportMerge.Plan(TableImport.Parse("서버명\t사설 IP\t공인 IP\r\nweb01\t10.0.0.1\t1.1.1.1\r\nweb02\t10.0.0.2\t1.1.1.1\r\nweb01\t10.0.0.1\t1.1.1.2\r\nweb02\t10.0.0.2\t1.1.1.2\r\n").Hosts, hosts, D);
        var (selected, unmatched) = McpImport.SelectRows(plan.Rows, new[] { "web01" }, false);
        Assert.Same(plan.Rows[0], Assert.Single(selected));
        Assert.Empty(unmatched);
    }
}
