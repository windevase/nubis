using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프12 가져오기 회귀 테스트: 다른 지점의 점프 서버로 연결하지 않기 (공인 대역이 같은 두 지점 · 다른 배스천을 거치는 표) · 근거가 약하면 체크를 끄고 알림 · 역할 그룹의 병합 공인 IP</summary>
public class Loop12ImportTests
{
    private const string Head = "서버명|공인 IP|사설 IP|점프 서버";
    private const string Unsure = "다른 지점의 것일 수 있습니다", Empty = "여러 곳";
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, string? shared = null, HostEntry? jump = null) =>
        new() { Label = name, Address = address, PublicIp = publicIp, SharedPublicIp = shared, Protocol = Protocol.Ssh, Port = 22, JumpHostId = jump?.Id };

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    /// <summary>all = 새 줄을 모두 체크하고 등록 (사용자가 꺼진 줄까지 고른 경우), 아니면 기본으로 체크된 줄만</summary>
    private static ImportPlan Import(List<HostEntry> hosts, bool all, params string[] lines)
    {
        var plan = Plan(hosts, lines);
        ImportMerge.Apply(plan, plan.Rows.Where(r => all ? r.Status == ImportStatus.New : r.IsSelected).ToList(), hosts, updateExisting: true);
        return plan;
    }

    /// <summary>표에서 등록한 호스트 → "이름>점프 서버" (등록한 순서)</summary>
    private static string[] Jumps(IEnumerable<HostEntry> hosts, List<HostEntry> all) => hosts.Select(h => $"{h.Label}>{all.Find(x => x.Id == h.JumpHostId)?.Label}").ToArray();
    private static string[] Jumps(List<HostEntry> hosts) => Jumps(hosts, hosts);

    // ───────── e-01: 거칠 줄의 공인 대역이 배스천과 다르면 다른 배스천을 거치는 표의 서버도 본다 ─────────

    [Theory]
    [InlineData("2.2.2.10", "2.2.2.9", "10.0.0.11")]    // N01 배스천이 둘인 부산, 배스천 줄이 없는 서울
    [InlineData("2.2.2.2", "2.2.2.9", "10.0.0.11")]     // N02 부산 웹이 NAT 뒤
    [InlineData("2.2.2.10", "2.2.2.9", "pus-bas2")]     // N03 부산은 이름으로 적음
    public void 배스천_줄이_없는_지점은_다른_배스천을_거치는_서버와_겹쳐도_비운다(string web, string bastion, string via)
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, false, Head, $"pus-bas1|{bastion}|10.0.0.10|", "pus-bas2|2.2.2.8|10.0.0.11|", $"pus-web1|{web}|10.0.0.1|{via}", $"pus-web2|{web}|10.0.0.2|{via}",
            "sel-web1|1.1.1.1|10.0.0.1|10.0.0.10", "sel-web2|1.1.1.1|10.0.0.2|10.0.0.10");
        Assert.Equal(new[] { "sel-web1>", "sel-web2>" }, Jumps(hosts.Skip(4), hosts));
        Assert.All(plan.Rows.Skip(4), r => Assert.Contains(Empty, r.Message));
        Assert.Equal(new[] { "pus-web1>pus-bas2", "pus-web2>pus-bas2" }, Jumps(hosts.Skip(2).Take(2), hosts));
    }

    // ───────── e-02: 공인 대역 · 이름 · 사설 IP 가 같은 두 고객 ─────────

    private static readonly string[] TwoCustomers =
    {
        "가나|web01|1.1.1.11|10.0.0.11|10.0.0.10", "가나|db01||10.0.0.21|10.0.0.10",
        "다라|bastion|1.1.1.29|10.0.0.10|", "다라|web01|1.1.1.21|10.0.0.11|10.0.0.10", "다라|db01||10.0.0.21|10.0.0.10",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 고객사_열이_있으면_이름까지_같은_다른_고객의_배스천에_연결하지_않는다(bool all)
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, all, TwoCustomers.Prepend("고객사|" + Head).ToArray());
        Assert.DoesNotContain("web01>bastion", Jumps(hosts.Take(1), hosts));
        Assert.Contains(Empty, plan.Rows[0].Message);
        Assert.Contains(Empty, plan.Rows[1].Message);
        Assert.Null(plan.Rows[0].Host!.JumpHostId);
    }

    [Fact]
    public void 겹치지_않아도_고객사가_배스천과_다르면_체크를_끄고_알린다()
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, false, "고객사|" + Head, "가나|a-web|1.1.1.11|10.0.0.11|10.0.0.10", "다라|bastion|1.1.1.29|10.0.0.10|", "다라|b-web|1.1.1.21|10.0.0.12|10.0.0.10");
        Assert.Equal(new[] { false, true, true }, plan.Rows.Select(r => r.IsSelected));
        Assert.Contains(Unsure, plan.Rows[0].Message);
        Assert.Equal(new[] { "bastion>", "b-web>bastion" }, Jumps(hosts));
    }

    [Fact]
    public void 여러_고객이_함께_쓰는_배스천은_고객사_값이_달라도_그대로_연결한다()
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, false, "고객사|" + Head, "공통|bastion|1.1.1.9|10.0.0.10|", "가나|a-web|1.1.1.11|10.0.0.11|10.0.0.10", "다라|b-web|1.1.1.21|10.0.0.12|10.0.0.10");
        Assert.All(plan.Rows, r => Assert.True(r.IsSelected && !r.JumpUnsure));
        Assert.Equal(new[] { "bastion>", "a-web>bastion", "b-web>bastion" }, Jumps(hosts));
    }

    [Fact]
    public void 떨어져_있는_같은_이름의_서버는_VIP_로_보지_않는다()
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, true, Head, "web01|1.1.1.11|10.0.0.11|10.0.0.10", "db01||10.0.0.21|10.0.0.10", "bastion|1.1.1.29|10.0.0.10|", "web01|1.1.1.21|10.0.0.11|10.0.0.10");
        Assert.Contains(Empty, plan.Rows[0].Message);
        Assert.Null(plan.Rows[0].Host!.JumpHostId);
    }

    // ───────── e-03: 배스천 줄이 있는 표는 목록의 무관한 호스트 때문에 비우지 않는다 ─────────

    [Fact]
    public void 같은_대역의_목록_호스트가_이름이_달라도_배스천_줄이_있는_표는_연결한다()
    {
        // R06: 손으로 등록한 웹(VIP) + 배스천
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.10", "1.1.1.9"), E("홈페이지", "10.0.0.1", "1.1.1.1") };
        Import(hosts, false, Head, "bastion|1.1.1.9|10.0.0.10|", "web01|1.1.1.2|10.0.0.1|10.0.0.10", "db01||10.0.0.5|10.0.0.10");
        Assert.Equal(new[] { "web01>bastion", "db01>bastion" }, Jumps(hosts.Skip(2), hosts));
    }

    [Fact]
    public void 다른_고객이_등록된_뒤에도_서버를_더해_다시_가져온_표는_처음과_같이_연결한다()
    {
        // R01
        var hosts = new List<HostEntry> { E("b-bastion", "10.0.0.10", "1.1.1.109"), E("b-web01", "10.0.0.1", "1.1.1.111") };
        var table = new[] { Head, "a-bastion|1.1.1.9|10.0.0.10|", "a-web01|1.1.1.11|10.0.0.1|10.0.0.10", "a-db01||10.0.0.5|10.0.0.10" };
        Import(hosts, false, table);
        Import(hosts, false, table.Append("a-db02||10.0.0.6|10.0.0.10").ToArray());
        Assert.Equal(new[] { "a-bastion>", "a-web01>a-bastion", "a-db01>a-bastion", "a-db02>a-bastion" }, Jumps(hosts.Skip(2), hosts));
    }

    // ───────── e-04: 역할 낱말이 여럿이거나 환경 이름인 그룹 ─────────

    [Theory]
    [InlineData("WEB/WAS", "DB", true)]
    [InlineData("WEB(운영)", "DB(운영)", true)]
    [InlineData("Front", "Backend", true)]
    [InlineData("운영", "개발", true)]
    [InlineData("WEB(서울)", "WEB(부산)", false)]   // 지점이 적혀 있으면 채우지 않는다
    public void 역할_그룹이면_서브넷이_달라도_병합된_공인_IP_를_채운다(string first, string second, bool filled)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, false, "구분|서버명|공인 IP|외부 포트|사설 IP", $"{first}|a|1.1.1.1|10122|10.0.1.1", $"{second}|b||10222|10.0.2.1");
        Assert.Equal(filled ? "1.1.1.1:10222" : "10.0.2.1:22", $"{hosts[1].EffectiveAddress}:{hosts[1].Port}");
    }

    // ───────── j-01: "다른 서버일 때만 등록" 이라 체크를 끈 줄을 고르면 점프 서버도 다른 지점의 것이다 ─────────

    [Theory]
    [InlineData("1.1.1.5", "10.0.0.10")]    // G1 배스천이 공인 IP 를 혼자 씀
    [InlineData("1.1.1.5", "bas")]          // G6
    [InlineData("1.1.1.77", "bas")]         // G7 배스천이 NAT 뒤에 있음
    [InlineData("1.1.1.77", "10.0.0.10")]
    public void 같은_대역의_다른_NAT_에_있는_같은_이름_서버를_체크해도_이_구역의_배스천에_연결하지_않는다(string bastion, string spec)
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, true, Head, $"bas|{bastion}|10.0.0.10|", $"web|1.1.1.77|10.0.0.1|{spec}", $"db|1.1.1.77|10.0.0.2|{spec}", $"web|1.1.1.88|10.0.0.1|{spec}", $"db|1.1.1.88|10.0.0.2|{spec}");
        Assert.Equal(new[] { "web>", "db>" }, Jumps(hosts.Skip(3), hosts));
        Assert.All(plan.Rows.Skip(3), r => Assert.True(!r.IsSelected && r.Message.Contains(Empty)));
        if (bastion == "1.1.1.77") Assert.Equal(new[] { "web>bas", "db>bas" }, Jumps(hosts.Skip(1).Take(2), hosts));   // 공인 IP 까지 같은 줄은 그대로
    }

    [Theory]
    [InlineData("10.0.0.10")]
    [InlineData("bas")]
    public void 목록에_있는_구역과_이름_사설_IP_가_같은_다른_NAT_의_줄도_비운다(string spec)
    {
        // G5
        var bas = E("bas", "10.0.0.10", "1.1.1.5");
        var hosts = new List<HostEntry> { bas, E("web", "10.0.0.1", shared: "1.1.1.77", jump: bas), E("db", "10.0.0.2", shared: "1.1.1.77", jump: bas) };
        var plan = Import(hosts, true, Head, $"web|1.1.1.88|10.0.0.1|{spec}", $"db|1.1.1.88|10.0.0.2|{spec}");
        Assert.Equal(new[] { "web>", "db>" }, Jumps(hosts.Skip(3), hosts));
        Assert.All(plan.Rows, r => Assert.Contains(Empty, r.Message));
    }

    // ───────── 근거가 약하면 연결하되 체크를 끄고 알린다 · 한 지점의 표는 그대로 ─────────

    private static readonly string[] TwoNats = { Head, "bas|1.1.1.5|10.0.0.10|", "x-web|1.1.1.77|10.0.0.1|10.0.0.10", "x-db|1.1.1.77|10.0.0.2|10.0.0.10", "y-web|1.1.1.88|10.0.0.3|10.0.0.10", "y-db|1.1.1.88|10.0.0.4|10.0.0.10" };

    [Fact]
    public void 같은_대역의_NAT_가_둘이면_연결은_하되_체크를_끄고_같은_줄에_알린다()
    {
        var plan = Plan(new List<HostEntry>(), TwoNats);   // G3
        Assert.True(plan.Rows[0].IsSelected);
        Assert.All(plan.Rows.Skip(1), r => Assert.True(!r.IsSelected && r.Message.StartsWith("점프 서버", StringComparison.Ordinal) && r.Message.Contains(Unsure)));
        var hosts = new List<HostEntry>();
        Import(hosts, true, TwoNats);
        Assert.Equal(new[] { "bas>", "x-web>bas", "x-db>bas", "y-web>bas", "y-db>bas" }, Jumps(hosts));
    }

    [Fact]
    public void 이름으로_적은_배스천을_거치는_두_대역의_NAT_가_겹치면_체크를_끈다()
    {
        // B05: 배스천 줄이 없는 서울이 이름이 같은 부산 배스천에 연결됐다
        var plan = Plan(new List<HostEntry>(), Head, "web01|1.1.1.1|10.0.0.1|bastion", "web02|1.1.1.1|10.0.0.2|bastion", "bastion|2.2.2.9|10.0.0.10|", "web01|2.2.2.2|10.0.0.1|bastion", "web02|2.2.2.2|10.0.0.2|bastion");
        Assert.Equal(new[] { false, false, true, false, false }, plan.Rows.Select(r => r.IsSelected));
        Assert.All(plan.Rows.Take(2), r => Assert.Contains(Unsure, r.Message));
    }

    [Theory]
    [InlineData("10.0.0.10", "1.1.1.9")]
    [InlineData("10.0.0.10", "1.1.1.1")]
    [InlineData("bastion", "1.1.1.9")]
    public void 한_지점뿐인_정상_표는_모두_체크하고_연결한다(string spec, string bastion)
    {
        var hosts = new List<HostEntry>();
        var plan = Import(hosts, false, Head, $"bastion|{bastion}|10.0.0.10|", $"web01|1.1.1.1|10.0.0.1|{spec}", $"web02|1.1.1.1|10.0.0.2|{spec}", $"api01|1.1.1.21|10.0.0.3|{spec}", $"db01||10.0.0.5|{spec}");
        Assert.All(plan.Rows, r => Assert.True(r.IsSelected && !r.Message.Contains(Unsure) && !r.Message.Contains(Empty)));
        Assert.Equal(new[] { "bastion>", "web01>bastion", "web02>bastion", "api01>bastion", "db01>bastion" }, Jumps(hosts));
    }

    [Fact]
    public void MCP_기본_선택은_점프_서버가_의심스러운_줄을_빼고_직접_고르면_승인_창에_알린다()
    {
        var plan = Plan(new List<HostEntry>(), TwoNats);
        var (all, _) = McpImport.SelectRows(plan.Rows, Array.Empty<string>(), false);
        Assert.Same(plan.Rows[0], Assert.Single(all));
        Assert.Contains("뺀 New 4개", McpImport.FormatPreview("표", plan.Rows, all, Array.Empty<string>(), false));
        var (one, unmatched) = McpImport.SelectRows(plan.Rows, new[] { "bas", "x-web" }, false);   // 점프 서버 줄도 함께 골라야 연결된다 (Loop13ImportTests)
        Assert.Equal(plan.Rows.Take(2), one);
        Assert.Empty(unmatched);
        Assert.Contains("다른 지점의 것일 수 있음", McpImport.ApprovalTargets(one)[1]);
    }
}
