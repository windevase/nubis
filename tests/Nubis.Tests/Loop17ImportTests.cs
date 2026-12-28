using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프17 가져오기 회귀 테스트: 점프 서버가 다른 지점의 것일 수 있으면 "이미 있음" 줄도 갱신하지 않고, 같은 표를 다시 가져와도 판정이 풀리지 않는다</summary>
public class Loop17ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Unsure = "다른 지점의 것일 수 있습니다", Keep = "갱신하지 않습니다";

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null, HostEntry? jump = null, string user = "") =>
        new() { Label = label, Address = address, PublicIp = pub, Port = 22, Protocol = Protocol.Ssh, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string name) => plan.Rows.Single(r => r.Source.Name == name);

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}|{h.Group}|{h.Username}|{h.JumpHostId}").ToArray();

    /// <summary>갱신을 켜고 창의 기본 선택 · MCP 기본 선택 · 모든 줄로 등록해도 이미 있던 호스트가 하나도 바뀌지 않아야 한다. MCP 승인 줄에도 갱신이 보이지 않는다</summary>
    private static void AssertListedKept(List<HostEntry> hosts, params string[] lines)
    {
        foreach (var select in new Func<ImportPlan, IEnumerable<ImportRow>>[]
                 { p => p.Rows.Where(r => r.IsSelected), p => McpImport.SelectRows(p.Rows, Array.Empty<string>(), true).Selected, p => p.Rows.Where(r => r.IsSelectable) })
        {
            var list = hosts.Select(h => h.Clone()).ToList();
            var before = Show(list);
            var plan = Plan(list, lines);   // 등록할 바로 그 목록으로 만든다 (다른 목록이면 갱신이 시도되지 않는다)
            var result = ImportMerge.Apply(plan, select(plan).ToList(), list, true);
            Assert.Equal(before, Show(list.Take(before.Length)));
            Assert.Equal(0, result.Updated);
        }
        var shown = Plan(hosts, lines);
        Assert.DoesNotContain(McpImport.SelectRows(shown.Rows, Array.Empty<string>(), true).Selected, r => r.Status == ImportStatus.Existing);
    }

    // ───────── c-01 · j-01: 배스천 줄 없이 점프 서버를 사설 IP 로 적은 표 ─────────

    [Theory]
    [InlineData(null, false, "10.0.0.10")]
    [InlineData("1.1.1.9", false, "10.0.0.10")]
    [InlineData(null, true, "10.0.0.10")]
    [InlineData(null, true, "ops@10.0.0.10:22")]
    public void 점프_서버가_어느_지점의_것인지_확실하지_않으면_이름이_다른_이미_있는_호스트를_갱신하지_않는다(string? bastionPublic, bool twoBastions, string spec)
    {
        var sel = Host("sel-bastion", "10.0.0.10", bastionPublic);
        var hosts = new List<HostEntry> { sel, Host("sel-db1", "10.0.0.21", null, sel, "seoul") };
        if (twoBastions) hosts.Add(Host("pus-bastion", "10.0.0.10"));
        string[] table = { "서버명|사설 IP|점프 서버|사용자", $"pus-db1|10.0.0.21|{spec}|pusan", $"pus-db2|10.0.0.22|{spec}|pusan" };
        var plan = Plan(hosts, table);
        Assert.True(Row(plan, "pus-db2") is { Status: ImportStatus.New, JumpUnsure: true, IsSelected: false });
        Assert.Same(hosts[1], Row(plan, "pus-db1").Existing);
        Assert.Contains(Keep, Row(plan, "pus-db1").Message);
        AssertListedKept(hosts, table);
        AssertListedKept(hosts, table[0], table[1]);   // 새 서버 줄이 없어도 같다
    }

    [Fact]
    public void 이름이_같은_호스트와_배스천_줄이_있는_한_지점_표는_전처럼_갱신한다()
    {
        var bastion = Host("bastion", "10.0.0.10");
        var hosts = new List<HostEntry> { bastion, Host("db1", "10.0.0.21", null, bastion, "old") };
        var plan = Plan(hosts, "서버명|사설 IP|점프 서버|사용자", "db1|10.0.0.21|10.0.0.10|new");
        Assert.Equal(1, ImportMerge.Apply(plan, plan.Rows, hosts, true).Updated);
        plan = Plan(hosts, "서버명|사설 IP|점프 서버|사용자", "bastion|10.0.0.10||", "db-renamed|10.0.0.21|bastion|new2");
        Assert.Equal(1, ImportMerge.Apply(plan, plan.Rows, hosts, true).Updated);
        Assert.Equal(("db-renamed", "new2"), (hosts[1].Label, hosts[1].Username));
    }

    // ───────── c-02 · e-02: 표의 서버가 모두 "이미 있음" ─────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 표의_서버가_모두_이미_있어도_다른_지점일_수_있는_배스천과_그_뒤의_서버를_갱신하지_않는다(bool withNewRow)
    {
        var hosts = new List<HostEntry>
        {
            Host("sel-bastion", "10.0.0.10", "1.1.1.9", null, "seoul"), Host("sel-web1", "10.0.0.11", null, null, "seoul"), Host("sel-db1", "10.0.0.12", null, null, "seoul"),
        };
        var table = new List<string> { "서버명|사설 IP|점프 서버|사용자", "pus-bastion|10.0.0.10||pusan", "pus-web1|10.0.0.11|pus-bastion|pusan", "pus-db1|10.0.0.12|pus-bastion|pusan" };
        if (withNewRow) table.Add("pus-app9|10.0.0.99|pus-bastion|pusan");
        var plan = Plan(hosts, table.ToArray());
        Assert.All(new[] { "pus-bastion", "pus-web1", "pus-db1" }, n => Assert.Contains(Keep, Row(plan, n).Message));
        AssertListedKept(hosts, table.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 다른_지점일_수_있는_배스천을_거치는_줄은_이름이_같아도_사용자명을_바꾸지_않는다(bool withNewRow)
    {
        var sel = Host("sel-bastion", "10.0.0.10", "1.1.1.9");
        var hosts = new List<HostEntry> { sel, Host("db1", "10.0.0.21", null, sel, "seoul") };
        var table = new List<string> { "서버명|사설 IP|점프 서버|사용자", "pus-bastion|10.0.0.10||pusan", "db1|10.0.0.21|pus-bastion|pusan" };
        if (withNewRow) table.Add("db2|10.0.0.22|pus-bastion|pusan");
        Assert.Contains("점프 서버가 다른 지점의 것일 수 있으므로 갱신하지 않습니다", Row(Plan(hosts, table.ToArray()), "db1").Message);
        AssertListedKept(hosts, table.ToArray());
    }

    [Fact]
    public void 배스천_줄만_있는_표는_이름이_바뀐_것으로_보고_전처럼_갱신한다()
    {
        var hosts = new List<HostEntry> { Host("old-bastion", "10.0.0.10", "1.1.1.9") };
        var plan = Plan(hosts, "서버명|사설 IP", "new-bastion|10.0.0.10");
        Assert.Equal(1, ImportMerge.Apply(plan, plan.Rows, hosts, true).Updated);
    }

    // ───────── e-01: 같은 표를 다시 가져옴 ─────────

    [Theory]
    [InlineData("10.0.0.10", false, "")]    // 한쪽만 주소로 적음
    [InlineData("bastion-a", false, "")]    // 모두 이름으로 적음
    [InlineData("bastion-a", true, "")]     // 공인 IP 가 있는 셋째 지점이 앞에
    [InlineData("bastion-a", false, "고객사")]
    public void 확인_필요로_꺼진_줄은_같은_표를_다시_가져와도_꺼진_채로_남는다(string specA, bool third, string place)
    {
        var table = new List<string> { "서버명|공인 IP|사설 IP|점프 서버" };
        if (third) table.AddRange(new[] { "bastion-c|1.1.1.169|10.0.0.10|", "web1-c|1.1.1.170|10.0.0.1|bastion-c" });
        // 고객사 열이 있는 표는 사설 IP 가 겹치지 않아도 고객사가 배스천과 다르다
        table.AddRange(new[] { "bastion-a||10.0.0.10|", $"db1-a|1.1.1.2|10.0.0.{(place.Length > 0 ? 7 : 1)}|{specA}", "bastion-b||10.0.0.10|", "was1-b|1.1.1.81|10.0.0.1|bastion-b", "db3-b||10.0.0.3|bastion-b" });
        var lines = place.Length == 0 ? table.ToArray() : table.Select((l, i) => (i == 0 ? place : l.Split('|')[0][^1..]) + "|" + l).ToArray();
        var hosts = new List<HostEntry>();
        for (var round = 0; round < 3; round++)
        {
            var plan = Plan(hosts, lines);
            foreach (var name in new[] { "was1-b", "db3-b" })
                Assert.True(Row(plan, name) is { Status: ImportStatus.New, IsSelected: false } r && r.Message.Contains(Unsure), $"{round}: {name} {Row(plan, name).DetailText}");
            var added = ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected), hosts, true).Added;
            Assert.Equal(round == 0, added > 0);
        }
        Assert.DoesNotContain(hosts, h => h.Label.EndsWith("-b", StringComparison.Ordinal));
    }

    [Fact]
    public void 목록에_따로_있는_두_배스천은_이름으로_가려_저마다_연결한다()
    {
        var hosts = new List<HostEntry> { Host("bastion-a", "10.0.0.10"), Host("bastion-b", "10.0.0.10") };
        var plan = Plan(hosts, "서버명|공인 IP|사설 IP|점프 서버", "bastion-a||10.0.0.10|", "db1-a|1.1.1.2|10.0.0.1|bastion-a", "bastion-b||10.0.0.10|", "was1-b|1.1.1.81|10.0.0.1|bastion-b");
        Assert.True(Row(plan, "db1-a") is { IsSelected: true, JumpLabel: "bastion-a (10.0.0.10)" }, Row(plan, "db1-a").DetailText);
        Assert.True(Row(plan, "was1-b") is { IsSelected: true, JumpLabel: "bastion-b (10.0.0.10)" }, Row(plan, "was1-b").DetailText);
    }

    // ───────── j-02 · j-03 ─────────

    [Fact]
    public void 배스천이_어느_것인지_모르면_그_뒤의_서버를_이름이_다른_호스트에_갱신하지_않는다()
    {
        var a = Host("bastion", "10.0.0.10");
        var hosts = new List<HostEntry> { a, Host("A-old3", "10.0.0.23", null, a, "a3"), Host("bastion", "10.0.0.10"), Host("B-web3", "10.0.0.23", null, null, "b3") };
        string[] table = { "서버명|사설 IP|점프 서버|사용자", "bastion|10.0.0.10||", "A-web3|10.0.0.23|bastion|a3new" };
        Assert.Contains(Keep, Row(Plan(hosts, table), "A-web3").Message);
        AssertListedKept(hosts, table);
    }

    [Fact]
    public void 중복으로_빠진_배스천_줄의_주소를_목록의_여러_배스천이_쓰면_체크를_끄고_알린다()
    {
        var hosts = new List<HostEntry> { Host("B-bastion", "10.0.0.10"), Host("A-bastion", "10.0.0.10") };
        var plan = Plan(hosts, "서버명|사설 IP|점프 서버", "A-bastion|10.0.0.10|", "B-bastion|10.0.0.10|", "B-web1|10.0.0.21|B-bastion", "C-bastion|10.0.0.10|", "C-web1|10.0.0.31|C-bastion");
        Assert.Equal(ImportStatus.Duplicate, Row(plan, "C-bastion").Status);
        Assert.True(Row(plan, "B-web1") is { IsSelected: true, JumpLabel: "B-bastion (10.0.0.10)" }, Row(plan, "B-web1").DetailText);
        var row = Row(plan, "C-web1");
        Assert.True(row is { Status: ImportStatus.New, JumpUnsure: true, IsSelected: false }, row.DetailText);
        Assert.Contains("표의 'C-bastion' 줄과 주소가 같은 호스트가 목록에 여럿이라", row.Message);
    }
}
