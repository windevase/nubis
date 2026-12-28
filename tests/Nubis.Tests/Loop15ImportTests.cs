using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프15 가져오기 회귀 테스트: 점프 서버로 적은 줄이 중복이라 이름이 다른 줄이 대신 등록될 때, 다른 지점의 배스천으로 조용히 연결하지 않음</summary>
public class Loop15ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Unsure = "다른 지점의 것일 수 있습니다";

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null) => new() { Label = label, Address = address, PublicIp = pub, Port = 22, Protocol = Protocol.Ssh };

    private static ImportRow Row(ImportPlan plan, string name) => plan.Rows.Single(r => r.Source.Name == name);

    /// <summary>등록한 뒤 이 이름의 호스트가 거치는 점프 서버 이름 (없으면 null)</summary>
    private static string? JumpOf(List<HostEntry> hosts, string name)
    {
        var id = hosts.Single(h => h.Label == name).JumpHostId;
        return id == null ? null : hosts.Single(h => h.Id == id).Label;
    }

    /// <summary>기본 체크된 줄(MCP 기본 선택과 같음)을 등록하고, 승인 창에 보인 점프 서버와 결과가 같은지 확인한다</summary>
    private static ImportApplyResult ApplyDefault(ImportPlan plan, List<HostEntry> hosts)
    {
        var rows = McpImport.SelectRows(plan.Rows, Array.Empty<string>(), false).Selected;
        Assert.Equal(plan.Rows.Where(r => r.IsSelected && r.Status == ImportStatus.New), rows.Where(r => r.Status == ImportStatus.New));
        var shown = rows.Zip(McpImport.ApprovalTargets(rows)).Where(x => x.First.Status == ImportStatus.New).ToList();
        var result = ImportMerge.Apply(plan, rows, hosts, false);
        foreach (var (row, text) in shown)
            if (JumpOf(hosts, row.Host!.Label) is { } jump) Assert.Contains($"점프 서버 {jump} (", text);
            else Assert.True(!text.Contains("점프 서버 ") || text.Contains("점프 서버 없이"), text);
        return result;
    }

    // ───────── e-01 ─────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 점프로_적은_배스천이_목록에_이름까지_같게_있으면_표에서_중복이어도_그_배스천을_거친다(bool place)
    {
        var hosts = new List<HostEntry> { Host("pus-bastion", "10.0.0.10") };
        var id = hosts[0].Id;
        string[] table =
        {
            "지점|서버명|공인 IP|사설 IP|점프 서버", "서울|sel-bastion|1.1.1.1|10.0.0.10|", "서울|sel-web1|1.1.1.1|10.0.0.11|sel-bastion",
            "부산|pus-bastion||10.0.0.10|", "부산|pus-db1||10.0.0.21|pus-bastion",
        };
        var plan = Plan(hosts, place ? table : table.Select(l => l[(l.IndexOf('|') + 1)..]).ToArray());
        Assert.Equal(ImportStatus.Duplicate, Row(plan, "pus-bastion").Status);
        Assert.Equal("pus-bastion (10.0.0.10)", Row(plan, "pus-db1").JumpLabel);
        Assert.True(Row(plan, "pus-db1").IsSelected);

        // 서울 배스천을 함께 고르지 않아도 목록의 배스천을 거친다
        var only = hosts.ToList();
        ImportMerge.Apply(plan, McpImport.SelectRows(plan.Rows, new[] { "pus-db1" }, false).Selected, only, false);
        Assert.Equal("pus-bastion", JumpOf(only, "pus-db1"));

        ApplyDefault(plan, hosts);
        Assert.Equal(id, hosts.Single(h => h.Label == "pus-db1").JumpHostId);
        Assert.Equal("sel-bastion", JumpOf(hosts, "sel-web1"));
    }

    [Fact]
    public void 목록의_같은_이름_배스천이_점프_서버를_거치면_한_단계_규칙으로_비운다고_보인다()
    {
        var hosts = new List<HostEntry> { Host("gw", "10.9.0.1"), Host("pus-bastion", "10.0.0.10") };
        hosts[1].JumpHostId = hosts[0].Id;
        var plan = Plan(hosts, "서버명|공인 IP|사설 IP|점프 서버", "sel-bastion|1.1.1.1|10.0.0.10|", "sel-web1|1.1.1.1|10.0.0.11|sel-bastion", "pus-bastion||10.0.0.10|", "pus-db1||10.0.0.21|pus-bastion");
        Assert.Contains("한 단계만", Row(plan, "pus-db1").Message);
        ApplyDefault(plan, hosts);
        Assert.Null(JumpOf(hosts, "pus-db1"));
    }

    // ───────── e-02 ─────────

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void 사설_IP_가_같은_두_배스천_가운데_한쪽의_공인_IP_가_비어_있으면_줄_순서와_관계없이_체크를_끈다(bool listed, bool blankFirst)
    {
        var hosts = listed ? new List<HostEntry> { Host("pus-bastion", "10.0.0.10") } : new List<HostEntry>();
        string[] pus = { "pus-bastion|10.0.0.10||", "pus-web01|10.0.0.31||pus-bastion" }, sel = { "sel-bastion|10.0.0.10|1.1.1.9|", "sel-web01|10.0.0.11|1.1.1.21|sel-bastion" };
        var plan = Plan(hosts, new[] { "서버명|사설 IP|공인 IP|점프 서버" }.Concat(blankFirst ? pus.Concat(sel) : sel.Concat(pus)).ToArray());
        // 이름이 다른 배스천을 거치게 되는 줄: 목록에 pus-bastion 이 있으면 언제나 서울 줄, 없으면 뒤에 나온 배스천의 줄
        var wrong = Row(plan, listed || blankFirst ? "sel-web01" : "pus-web01");
        var right = Row(plan, listed || blankFirst ? "pus-web01" : "sel-web01");
        Assert.True(wrong.JumpUnsure && !wrong.IsSelected, wrong.DetailText);
        Assert.Contains(Unsure, wrong.Message);
        Assert.Contains("이름이 다르고 주소만 같습니다", wrong.Message);
        // e-03: 목록과 이름까지 같은 배스천을 적은 줄은 틀린 이유로 꺼지지 않는다
        Assert.True(right.IsSelected && !right.JumpUnsure, right.DetailText);
        Assert.DoesNotContain("이름이 다르고", right.Message);

        ApplyDefault(plan, hosts);
        Assert.DoesNotContain(hosts, h => h.Label == wrong.Source.Name);
        Assert.Equal(right.Source.Name.StartsWith("pus") ? "pus-bastion" : "sel-bastion", JumpOf(hosts, right.Source.Name));
    }

    [Fact]
    public void 이름_칸이_없는_배스천_줄이_대신_등록되면_연결하되_체크를_끄고_이름이_없다고_알린다()   // 루프19: 이름을 모르는 것은 같은 서버라는 근거가 아니다
    {
        var plan = Plan(new List<HostEntry>(), "서버명|사설 IP|공인 IP|점프 서버", "|10.0.0.10|1.1.1.9|", "bastion|10.0.0.10||", "web01|10.0.0.11|1.1.1.21|bastion");
        var row = Row(plan, "web01");
        Assert.True(!row.IsSelected && row.JumpLabel is { Length: > 0 }, row.DetailText);
        Assert.Contains("이름이 없는 줄이 있습니다", row.Message);
        Assert.DoesNotContain("이름이 다르고", row.Message);
    }

    // ───────── e-04 ─────────

    [Fact]
    public void 점프_서버가_자기_자신으로_풀리면_비워_둔다고_보인다()
    {
        var hosts = new List<HostEntry> { Host("sel-bas", "10.0.0.13") };
        var plan = Plan(hosts, "서버명|사설 IP|공인 IP|점프 서버|고객사", "app|10.0.0.12||sel-bas|A", "web|10.0.0.11|||B", "sel-bas|10.0.0.12|2.2.2.9||B");
        var row = Row(plan, "app");
        Assert.DoesNotContain(Unsure, row.Message);
        Assert.Contains("비워 둡니다", row.Message);
        ApplyDefault(plan, hosts);
        Assert.Null(JumpOf(hosts, "app"));
    }

    // ───────── e-05 ─────────

    [Fact]
    public void 미리보기_뒤에_주소가_같은_다른_이름의_호스트가_생기면_점프_서버를_비우고_알린다()
    {
        ImportPlan Make() => Plan(new List<HostEntry>(), "서버명|사설 IP|공인 IP|점프 서버", "sel-bastion|10.0.0.10|1.1.1.9|", "sel-web|10.0.0.11|1.1.1.21|sel-bastion");
        var plan = Make();
        Assert.Equal("sel-bastion (10.0.0.10)", Row(plan, "sel-web").JumpLabel);
        var hosts = new List<HostEntry> { Host("pus-bastion", "10.0.0.10") };
        var result = ImportMerge.Apply(plan, plan.Rows, hosts, false);
        Assert.Null(JumpOf(hosts, "sel-web"));
        Assert.Contains("미리보기 뒤에", Assert.Single(result.Warnings));

        // 그사이 생긴 것이 보인 것과 이름까지 같은 배스천이면 그대로 연결한다
        plan = Make();
        hosts = new List<HostEntry> { Host("sel-bastion", "10.0.0.10") };
        Assert.Empty(ImportMerge.Apply(plan, plan.Rows, hosts, false).Warnings);
        Assert.Equal("sel-bastion", JumpOf(hosts, "sel-web"));
    }
}
