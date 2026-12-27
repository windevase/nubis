using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프6 가져오기 회귀 테스트: 지점이 다른 점프 서버 · 포트가 일부 빈 NAT 표 · 공인 IP 만 다른 같은 서버 · 공유 공인 IP 유지</summary>
public class Loop6ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, int port = 22) =>
        new() { Label = name, Address = address, PublicIp = publicIp, Port = port, Protocol = Protocol.Ssh };

    private static ImportResult Table(params string[] lines) => TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n");

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Table(lines).Hosts, hosts, D);

    /// <summary>기본으로 체크된 줄만 등록한다 (가져오기 창에서 그대로 가져오기를 누른 것과 같음)</summary>
    private static ImportPlan Import(List<HostEntry> hosts, params string[] lines)
    {
        var plan = Plan(hosts, lines);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected), hosts, updateExisting: false);
        return plan;
    }

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={h.EffectiveAddress}:{h.Port}").ToArray();

    // ───────── e-01 ─────────

    [Theory]
    [InlineData("서버명 | 공인 IP | 사설 IP | 점프 서버", "{0} | {1} | {2} | {3}")]
    [InlineData("서버명 | 사설 IP | 공인 IP | 점프 서버", "{0} | {2} | {1} | {3}")]
    public void 배스천의_공인_IP_가_서로_달라도_다른_지점의_점프_서버로_연결하지_않는다(string header, string row)
    {
        const string jump = "10.0.0.10";
        string Row(string n, string pub, string priv, string j) => string.Format(row, n, pub, priv, j);
        var hosts = new List<HostEntry>();
        var plan = Plan(hosts, header,
            Row("a-bastion", "1.1.1.9", "10.0.0.10", ""), Row("a-web1", "1.1.1.1", "10.0.0.1", jump), Row("a-web2", "1.1.1.1", "10.0.0.2", jump),
            Row("b-bastion", "2.2.2.9", "10.0.0.10", ""), Row("b-web1", "2.2.2.2", "10.0.0.1", jump), Row("b-web2", "2.2.2.2", "10.0.0.2", jump));
        ImportMerge.Apply(plan, plan.Rows, hosts, false);
        Assert.Equal(6, hosts.Count);
        Assert.All(hosts, h => Assert.Null(h.JumpHostId));
        Assert.All(new[] { 1, 2, 4, 5 }, i => Assert.Contains("비워 둡니다", plan.Rows[i].Message));
    }

    [Theory]
    [InlineData("1.1.1.9 | 10.0.0.10", "2.2.2.9 | 10.0.0.10")]
    [InlineData("1.1.1.9 | 10.1.0.10", "2.2.2.9 | 10.2.0.10")]   // 배스천의 사설 IP 는 겹치지 않음
    [InlineData("1.1.1.9 | ", "2.2.2.9 | ")]                     // 배스천은 공인 IP 만 적음
    public void 이름이_같은_배스천이_여러_지점에_있으면_비운다(string a, string b)
    {
        string[] webs = { "web01 | 1.1.1.1 | 10.0.0.1 | bastion", "web02 | 1.1.1.1 | 10.0.0.2 | bastion", "db01 | 2.2.2.2 | 10.0.0.1 | bastion", "db02 | 2.2.2.2 | 10.0.0.2 | bastion" };
        const string header = "서버명 | 공인 IP | 사설 IP | 점프 서버";
        var plan = Plan(new List<HostEntry>(), new[] { header, $"bastion | {a} | ", $"bastion | {b} | " }.Concat(webs).ToArray());
        Assert.All(plan.Rows.Skip(2), r => Assert.Null(r.JumpText));
        Assert.All(plan.Rows.Skip(2), r => Assert.Contains("여러 곳", r.Message));

        // 배스천이 목록에 이미 있어도
        HostEntry Bastion(string s) => s.Split(" | ") is var p && p[1].Length > 0 ? E("bastion", p[1], p[0]) : E("bastion", p[0]);
        plan = Plan(new List<HostEntry> { Bastion(a), Bastion(b) }, new[] { header }.Concat(webs).ToArray());
        Assert.All(plan.Rows, r => Assert.Null(r.JumpText));
    }

    [Fact]
    public void 점프_서버가_한_곳에만_있으면_그대로_연결한다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 사설 IP | 점프 서버", "bastion | 1.1.1.9 | 10.0.0.10 | ", "web01 | 1.1.1.1 | 10.0.0.1 | bastion", "web02 | 1.1.1.1 | 10.0.0.2 | 10.0.0.10");
        Assert.Equal(new[] { (Guid?)null, hosts[0].Id, hosts[0].Id }, hosts.Select(h => h.JumpHostId));
    }

    // ───────── e-02 ─────────

    [Theory]
    [InlineData("미개통")]
    [InlineData("")]
    [InlineData("-")]
    public void NAT_표에서_포트가_빈_줄만_사설_IP_로_등록한다(string blank)
    {
        string[] lines = { "서버명 | 공인 IP | 사설 IP | SSH 포트", "app01 | 1.1.1.1 | 10.0.0.1 | 10122", "app02 | 1.1.1.1 | 10.0.0.2 | 10222", "app06 | 1.1.1.1 | 10.0.0.6 | " + blank };
        var hosts = new List<HostEntry>();
        Import(hosts, lines);
        Assert.Equal(new[] { "app01=1.1.1.1:10122", "app02=1.1.1.1:10222", "app06=10.0.0.6:22" }, Show(hosts));
        // 다시 가져와도(한 줄만이어도) 자기 호스트와 맞는다
        Assert.All(Plan(hosts, lines).Rows, r => Assert.Equal(ImportStatus.Existing, r.Status));
        Assert.All(lines.Skip(1), l => Assert.Equal(ImportStatus.Existing, Plan(hosts, lines[0], l).Rows[0].Status));
    }

    [Fact]
    public void NAT_표를_등록한_뒤_포트가_빈_서버를_더해도_다시_등록하지_않는다()
    {
        string[] lines = { "서버명 | 공인 IP | 사설 IP | 포트", "web01 | 1.1.1.1 | 10.0.0.1 | 2201", "web02 | 1.1.1.1 | 10.0.0.2 | 2202" };
        var hosts = new List<HostEntry>();
        Import(hosts, lines);
        Import(hosts, lines.Append("web03 | 1.1.1.1 | 10.0.0.3 | ").ToArray());
        Assert.Equal(new[] { "web01=1.1.1.1:2201", "web02=1.1.1.1:2202", "web03=10.0.0.3:22" }, Show(hosts));
    }

    [Fact]
    public void NAT_표에서_포트가_겹친_줄만_사설_IP_로_등록한다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 사설 IP | 포트", "gw | 1.1.1.1 | 10.0.0.9 | 22", "a | 1.1.1.1 | 10.0.0.1 | 2201", "b | 1.1.1.1 | 10.0.0.2 | 2202", "c | 1.1.1.1 | 10.0.0.3 | 2202", "d | 1.1.1.1 | 10.0.0.4 | 2204");
        Assert.Equal(new[] { "gw=1.1.1.1:22", "a=1.1.1.1:2201", "b=10.0.0.2:2202", "c=10.0.0.3:2202", "d=1.1.1.1:2204" }, Show(hosts));
    }

    [Fact]
    public void 포트_없는_표를_먼저_가져왔어도_NAT_표는_공인_IP_와_포트로()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 사설 IP", "a | 1.1.1.1 | 10.0.0.1", "b | 1.1.1.1 | 10.0.0.2");
        Import(hosts, "서버명 | 공인 IP | 사설 IP | 포트", "a | 1.1.1.1 | 10.0.0.1 | 2201", "b | 1.1.1.1 | 10.0.0.2 | 2202");
        Assert.Equal(new[] { "a=1.1.1.1:2201", "b=1.1.1.1:2202" }, Show(hosts.Skip(2)));
    }

    // ───────── e-03 · e-04 ─────────

    private static readonly string[] VipTable =
    {
        "서비스 | 서버명 | 사설 IP | 공인 IP", "웹 | web01 | 10.0.0.1 | 1.1.1.1", "웹 | web02 | 10.0.0.2 | 1.1.1.1", "API | web01 | 10.0.0.1 | 1.1.1.2", "API | web02 | 10.0.0.2 | 1.1.1.2",
    };

    [Fact]
    public void VIP_만_다른_같은_서버는_기본으로_한_번만_등록한다()
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, VipTable);
        Assert.Equal(new[] { "web01=10.0.0.1:22", "web02=10.0.0.2:22" }, Show(hosts));
        Assert.Equal(new[] { true, true, false, false }, plan.Rows.Select(r => r.IsSelected));
        Assert.All(plan.Rows.Skip(2), r => Assert.Contains("앞 줄과 이름", r.Message));
        plan.Rows[2].IsSelected = true;   // 다른 서버면 고를 수 있다
        Assert.True(plan.Rows[2].IsSelected);
        // 다시 가져와도 늘지 않는다
        Import(hosts, VipTable);
        Assert.Equal(2, hosts.Count);
    }

    [Fact]
    public void MCP_기본_선택과_select_도_VIP_만_다른_줄을_빼고_미리보기에_수를_보인다()
    {
        var plan = Plan(new List<HostEntry>(), VipTable);
        var (all, _) = McpImport.SelectRows(plan.Rows, Array.Empty<string>(), false);
        Assert.Equal(plan.Rows.Take(2), all);
        var (one, unmatched) = McpImport.SelectRows(plan.Rows, new[] { "web01" }, false);
        Assert.Same(plan.Rows[0], Assert.Single(one));
        Assert.Empty(unmatched);
        Assert.Contains("뺀 New 2개", McpImport.FormatPreview("표", plan.Rows, all, Array.Empty<string>(), false));

        // 목록의 호스트와만 같은 줄은 select 로 고를 수 있다
        plan = Plan(new List<HostEntry> { E("web01", "10.0.0.1", "1.1.1.1") }, "서버명 | 사설 IP | 공인 IP", "web01 | 10.0.0.1 | 2.2.2.2", "web02 | 10.0.0.2 | 2.2.2.2");
        Assert.False(plan.Rows[0].IsSelected);
        Assert.Contains("이름·사설 IP 가 같고", plan.Rows[0].Message);
        Assert.Same(plan.Rows[0], Assert.Single(McpImport.SelectRows(plan.Rows, new[] { "web01" }, false).Selected));
    }

    [Fact]
    public void 이름까지_같아도_고른_줄의_점프_서버가_되는_줄은_체크를_유지한다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "이름 | 공인 IP | 사설 IP | 점프 서버",
            "bastion | 1.1.1.1 | 10.0.0.1 | ", "web | 1.1.1.1 | 10.0.0.2 | bastion", "bastion | 2.2.2.2 | 10.0.0.1 | ", "web | 2.2.2.2 | 10.0.0.2 | bastion");
        Assert.Equal(new[] { null, hosts[0].Id, (Guid?)null, hosts[2].Id }, hosts.Select(h => h.JumpHostId));
    }

    [Fact]
    public void 미리보기를_다시_만들_때_이어_줄_원래_항목을_기억한다()
    {
        var source = Table(VipTable).Hosts;
        Assert.All(new[] { ImportMerge.Plan(source, new List<HostEntry>(), D), ImportMerge.Plan(source, new List<HostEntry>(), D with { GroupPrefix = "x" }) },
            p => Assert.All(p.Rows.Select((r, i) => (r, i)), x => Assert.Same(source[x.i], x.r.Origin)));
    }

    // ───────── e-05 · e-06 ─────────

    [Fact]
    public void IP_로_시작하는_다른_장비의_열은_주소가_아니다()
    {
        var h = Assert.Single(Table("Name | IP | IPSec External | User", "web01 | 10.0.0.1 | 9.9.9.9 | root").Hosts);
        Assert.Equal(("10.0.0.1", (string?)null), (h.Address, h.PublicIp));
        h = Assert.Single(Table("Name | IP Address Internal | IPv4 (External) | User", "web01 | 10.0.0.1 | 1.1.1.1 | root").Hosts);
        Assert.Equal(("10.0.0.1", "1.1.1.1"), (h.Address, h.PublicIp));
    }

    [Theory]
    [InlineData("서버 이름 | 공인 IP | 비공인 IP")]
    [InlineData("서버 이름 | IP(공인) | IP(비공인)")]
    public void 비공인_IP_는_사설_IP_다(string header)
    {
        var h = Assert.Single(Table(header, "web01 | 1.1.1.1 | 10.0.0.1").Hosts);
        Assert.Equal(("1.1.1.1", "10.0.0.1"), (h.Address, h.PrivateIp));
    }

    // ───────── e-07 ─────────

    [Fact]
    public void 포트나_점프_서버만_바꾸면_공유_공인_IP_를_남긴다()
    {
        HostEntry Shared() => new() { Label = "web", Address = "10.0.0.1", SharedPublicIp = "1.1.1.1", OsDistro = "ubuntu", Protocol = Protocol.Ssh };

        var h = Shared();
        h.JumpHostId = Guid.NewGuid();
        h.ResetDetectedOsOnTargetChange("10.0.0.1", "");
        Assert.Equal(("1.1.1.1", (string?)null), (h.SharedPublicIp, h.OsDistro));
        h.ResetDetectedOsOnTargetChange("10.0.0.9", null);
        Assert.Null(h.SharedPublicIp);

        h = Shared();
        h.PublicIp = "3.3.3.3";
        h.ResetDetectedOsOnTargetChange("10.0.0.1", null);
        Assert.Null(h.SharedPublicIp);

        var (src, copy) = (Shared(), Shared());
        copy.Port = 2222;
        MainWindow.ClearStaleOsOnDuplicate(src, copy);
        Assert.Equal(("1.1.1.1", (string?)null), (copy.SharedPublicIp, copy.OsDistro));
        copy.Address = "10.0.0.2";
        MainWindow.ClearStaleOsOnDuplicate(src, copy);
        Assert.Null(copy.SharedPublicIp);
    }
}
