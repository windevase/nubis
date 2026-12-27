using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프16 가져오기 회귀 테스트: 목록에 사설 IP 가 같은 배스천 · 서버가 여럿일 때 다른 지점의 호스트와 짝짓거나 갱신하지 않음, 한쪽만 공인 IP 가 있는 배스천</summary>
public class Loop16ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Unsure = "다른 지점의 것일 수 있습니다", Unclear = "어느 것과 같은지 알 수 없습니다", Keep = "갱신하지 않습니다";

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null, HostEntry? jump = null, string user = "") =>
        new() { Label = label, Address = address, PublicIp = pub, Port = 22, Protocol = Protocol.Ssh, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string name) => plan.Rows.Single(r => r.Source.Name == name);

    private static HostEntry? JumpOf(List<HostEntry> hosts, string name) =>
        hosts.Single(h => h.Label == name).JumpHostId is { } id ? hosts.Single(h => h.Id == id) : null;

    private static string Show(IEnumerable<HostEntry> hosts) => string.Join("\n", hosts.Select(h => $"{h.Id}|{h.Label}|{h.Group}|{h.Username}|{h.JumpHostId}"));

    /// <summary>창의 기본 선택과 MCP 기본 선택으로 갱신까지 켜고 등록한다. 두 결과가 같고, 승인 창에 보인 점프 서버로만 연결되며, 이미 있던 호스트는 하나도 바뀌지 않아야 한다</summary>
    private static ImportApplyResult ApplyKeepingListed(ImportPlan plan, List<HostEntry> hosts)
    {
        var before = Show(hosts);
        var count = hosts.Count;
        var mcp = McpImport.SelectRows(plan.Rows, Array.Empty<string>(), true).Selected;
        var window = plan.Rows.Where(r => r.IsSelected).ToList();
        Assert.Equal(window.Where(r => r.Status == ImportStatus.New), mcp.Where(r => r.Status == ImportStatus.New));
        // Apply 는 미리보기를 만든 바로 그 호스트만 갱신한다 — 복제한 목록에는 미리보기도 다시 만들어야 갱신이 실제로 시도된다
        var copy = hosts.Select(h => h.Clone()).ToList();
        var again = ImportMerge.Plan(plan.Rows.Select(r => r.Origin!), copy, D);
        Assert.Equal(plan.Rows.Select(r => (r.Status, r.IsSelected, r.Message)), again.Rows.Select(r => (r.Status, r.IsSelected, r.Message)));
        ImportMerge.Apply(again, again.Rows.Where(r => r.IsSelected), copy, true);
        Assert.Equal(before, Show(copy.Take(count)));

        var news = mcp.Where(r => r.Status == ImportStatus.New).ToList();
        var shown = McpImport.ApprovalTargets(news);
        var result = ImportMerge.Apply(plan, mcp, hosts, true);
        Assert.Equal(before, Show(hosts.Take(count)));
        for (var i = 0; i < news.Count; i++)
            if (JumpOf(hosts, news[i].Host!.Label) is { } jump) Assert.Contains($"점프 서버 {jump.Label} (", shown[i]);
        return result;
    }

    // ───────── c-01 · e-02 ─────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 사설_IP_가_같은_배스천이_둘이면_이름까지_같은_배스천을_거치는_서버로_본다(bool pusanFirst)
    {
        var (pus, sel) = (Host("pus-bastion", "10.0.0.10"), Host("sel-bastion", "10.0.0.10", "1.1.1.1"));
        var hosts = pusanFirst ? new List<HostEntry> { pus, sel } : new List<HostEntry> { sel, pus };
        hosts.Add(Host("pus-db1", "10.0.0.21", null, pus, "pusan"));
        hosts.Add(Host("sel-db9", "10.0.0.29", null, sel, "seoul"));
        var plan = Plan(hosts, "서버명|사설 IP|점프 서버|사용자", "sel-bastion|10.0.0.10||", "sel-app2|10.0.0.21|sel-bastion|seoul", "sel-db9|10.0.0.29|sel-bastion|seoul");
        Assert.Same(sel, Row(plan, "sel-bastion").Existing);
        Assert.True(Row(plan, "sel-app2") is { Status: ImportStatus.New, IsSelected: true }, Row(plan, "sel-app2").DetailText);
        Assert.Same(hosts[3], Row(plan, "sel-db9").Existing);
        Assert.Equal(1, ApplyKeepingListed(plan, hosts).Added);
        Assert.Same(sel, JumpOf(hosts, "sel-app2"));
    }

    [Fact]
    public void 같은_배스천을_거치는_서버의_이름은_배스천이_둘이어도_전처럼_갱신한다()
    {
        var (pus, sel) = (Host("pus-bastion", "10.0.0.10"), Host("sel-bastion", "10.0.0.10"));
        var hosts = new List<HostEntry> { pus, sel, Host("pus-db1", "10.0.0.21", null, pus), Host("sel-old", "10.0.0.21", null, sel) };
        var plan = Plan(hosts, "서버명|사설 IP|점프 서버", "sel-bastion|10.0.0.10|", "sel-new|10.0.0.21|sel-bastion");
        ImportMerge.Apply(plan, plan.Rows, hosts, true);
        Assert.Equal(new[] { "pus-bastion", "sel-bastion", "pus-db1", "sel-new" }, hosts.Select(h => h.Label));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 적은_배스천_줄이_중복이어도_이름까지_같은_목록의_배스천을_거치는_서버로_본다(bool seoulFirst)
    {
        var hosts = new List<HostEntry> { Host("sel-bastion", "10.0.0.10"), Host("pus-bastion", "10.0.0.10") };
        hosts[0].SharedPublicIp = "1.1.1.1";
        string[] sel = { "sel-bastion|1.1.1.1|10.0.0.10|", "sel-web1|1.1.1.1|10.0.0.11|sel-bastion" }, pus = { "pus-bastion||10.0.0.10|", "pus-web1||10.0.0.11|pus-bastion" };
        var plan = Plan(hosts, new[] { "서버명|공인 IP|사설 IP|점프 서버" }.Concat(seoulFirst ? sel.Concat(pus) : pus.Concat(sel)).ToArray());
        Assert.Equal(ImportStatus.Duplicate, Row(plan, seoulFirst ? "pus-bastion" : "sel-bastion").Status);
        Assert.All(new[] { "pus-web1", "sel-web1" }, n => Assert.Equal(ImportStatus.New, Row(plan, n).Status));
        ApplyKeepingListed(plan, hosts);
        Assert.Same(hosts[1], JumpOf(hosts, "pus-web1"));
        Assert.Same(hosts[0], JumpOf(hosts, "sel-web1"));
    }

    [Theory]
    [InlineData("pus-bastion", "sel-bastion")]
    [InlineData("bastion", "bastion")]
    public void 이름으로도_가릴_수_없으면_짝짓지_않고_확인_필요로_둔다(string first, string second)
    {
        var hosts = new List<HostEntry> { Host(first, "10.0.0.10"), Host(second, "10.0.0.10", "1.1.1.1") };
        ImportPlan Make() => Plan(hosts, "서버명|사설 IP|점프 서버|사용자", "bastion|10.0.0.10||root", "app|10.0.0.31|bastion|", "web|10.0.0.32||");
        var plan = Make();
        var (bastion, app) = (Row(plan, "bastion"), Row(plan, "app"));
        Assert.True(bastion is { Status: ImportStatus.New, Existing: null, NeedsCheck: true, IsSelected: false }, bastion.DetailText);
        Assert.Contains(Unclear, bastion.Message);
        Assert.Contains($"2개('{first}' 등)", bastion.Message);
        Assert.True(app.JumpUnsure && !app.IsSelected, app.DetailText);
        Assert.Contains("목록에 여럿이라", app.Message);
        Assert.Contains("목록에 주소가 같은 호스트가 여럿", McpImport.FormatPreview("표", plan.Rows, Array.Empty<ImportRow>(), Array.Empty<string>(), true));

        // 되풀이해 가져와도 같은 배스천이 늘어나지 않는다
        Assert.Equal(1, ApplyKeepingListed(plan, hosts).Added);
        Assert.Equal(0, ApplyKeepingListed(Make(), hosts).Added);

        // 사용자가 둘 다 고르면 보인 대로 표의 배스천을 거친다
        plan = Make();
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.Status == ImportStatus.New), hosts, true);
        Assert.Same(hosts[3], JumpOf(hosts, "app"));
        Assert.Equal(("bastion", "root"), (hosts[3].Label, hosts[3].Username));
    }

    [Fact]
    public void 미리보기_뒤에_주소가_같은_호스트가_여럿_생기면_추가하지_않는다()
    {
        var hosts = new List<HostEntry>();
        var plan = Plan(hosts, "서버명|사설 IP", "web|10.0.0.5");
        hosts.AddRange(new[] { Host("a", "10.0.0.5"), Host("b", "10.0.0.5") });
        Assert.Equal(0, ImportMerge.Apply(plan, plan.Rows, hosts, true).Added);
        Assert.Equal(new[] { "a", "b" }, hosts.Select(h => h.Label));
    }

    [Fact]
    public void 점프_서버가_어느_지점의_것인지_모르면_이름이_다른_호스트를_갱신하지_않는다()
    {
        var hosts = new List<HostEntry> { Host("sel-bastion", "10.0.0.10"), Host("pus-bastion", "10.0.0.10") };
        hosts.Add(Host("pus-db2", "10.0.0.2", null, hosts[1], "pusan"));
        var plan = Plan(hosts, "서버명|공인 IP|사설 IP|사용자|점프 서버", "pus-bastion||10.0.0.10||", "sel-was3||10.0.0.3|s|10.0.0.10", "sel-bastion||10.0.0.10||",
            "sel-web2||10.0.0.2|s|10.0.0.10", "pus-was3||10.0.0.3|p|10.0.0.10", "sel-db1||10.0.0.1|s|10.0.0.10", "pus-web1|1.1.1.101|10.0.0.1|p|10.0.0.10");
        var row = Row(plan, "sel-web2");
        Assert.Same(hosts[2], row.Existing);
        Assert.Contains(Keep, row.Message);
        ApplyKeepingListed(plan, hosts);
    }

    // ───────── e-01 ─────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void 이름이_다른_배스천의_공인_IP_를_한쪽만_알면_체크를_끄고_목록의_호스트를_바꾸지_않는다(bool listedKnows, bool place)
    {
        var bastion = Host("sel-bastion", "10.0.0.10", listedKnows ? "1.1.1.9" : null, null, "seoul");
        var hosts = new List<HostEntry> { bastion, Host("sel-web1", "10.0.0.11", listedKnows ? "1.1.1.21" : null, bastion, "seoul") };
        string[] table =
        {
            "지점|서버명|사설 IP|공인 IP|점프 서버|사용자", $"부산|pus-bastion|10.0.0.10|{(listedKnows ? "" : "1.1.1.90")}||pusan",
            "부산|pus-web1|10.0.0.11||pus-bastion|pusan", "부산|pus-web2|10.0.0.31||pus-bastion|pusan",
        };
        var plan = Plan(hosts, place ? table : table.Select(l => l[(l.IndexOf('|') + 1)..]).ToArray());
        foreach (var name in new[] { "pus-web1", "pus-web2" })
        {
            var row = Row(plan, name);
            Assert.True(row is { Status: ImportStatus.New, JumpUnsure: true, IsSelected: false }, row.DetailText);
            Assert.Contains(Unsure, row.Message);
            Assert.Contains("목록의 'sel-bastion' 와 이름이 다르고 주소만 같습니다", row.Message);
        }
        Assert.Contains(Keep, Row(plan, "pus-bastion").Message);
        Assert.Equal(0, ApplyKeepingListed(plan, hosts).Added);
    }

    [Fact]
    public void 클라우드_배스천이나_이름이_같은_배스천은_공인_IP_를_한쪽만_알아도_그대로_연결한다()
    {
        var cloud = Host("i-0123", "10.0.0.10", "1.1.1.9");
        (cloud.CloudProfileId, cloud.PrivateIp) = (Guid.NewGuid(), "10.0.0.10");
        foreach (var listed in new[] { cloud, Host("Bastion", "10.0.0.10", "1.1.1.9") })
        {
            var row = Row(Plan(new List<HostEntry> { listed }, "서버명|사설 IP|점프 서버", "bastion|10.0.0.10|", "web1|10.0.0.11|bastion"), "web1");
            Assert.True(row.IsSelected && !row.JumpUnsure && row.JumpLabel == $"{listed.Label} (10.0.0.10)", row.DetailText);
        }
    }

    // ───────── i-02 ─────────

    [Theory]
    [InlineData(false)]   // 이름 · 사설 IP 가 같은 호스트가 목록에 둘
    [InlineData(true)]    // 이름 · 사설 IP 는 같지만 공인 IP 가 다른 호스트
    public void 적은_이름의_배스천이_목록에_여럿이거나_공인_IP_가_다르면_그_호스트로_연결하지_않는다(bool otherPublic)
    {
        var hosts = otherPublic ? new List<HostEntry> { Host("pus-bastion", "10.0.0.10", "2.2.2.9") }
            : new List<HostEntry> { Host("pus-bastion", "10.0.0.10"), Host("pus-bastion", "10.0.0.10") };
        var listed = hosts.ToList();
        var plan = Plan(hosts, "서버명|사설 IP|공인 IP|점프 서버", "sel-bastion|10.0.0.10|1.1.1.9|", "sel-web1|10.0.0.11|1.1.1.21|sel-bastion",
            $"pus-bastion|10.0.0.10|{(otherPublic ? "1.1.1.9" : "")}|", "pus-db1|10.0.0.21||pus-bastion");
        Assert.Equal(ImportStatus.Duplicate, Row(plan, "pus-bastion").Status);
        Assert.Null(Row(plan, "pus-db1").JumpHost);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.Status == ImportStatus.New), hosts, true);
        Assert.DoesNotContain(JumpOf(hosts, "pus-db1"), listed);
    }

    [Fact]
    public void 대신_등록되는_줄이_목록과_이름이_같아도_적은_줄의_이름이_다르고_목록이_공인_IP_를_모르면_체크를_끈다()
    {
        var hosts = new List<HostEntry> { Host("sel-bastion", "10.0.0.10") };
        var plan = Plan(hosts, "서버명|사설 IP|공인 IP|점프 서버", "sel-bastion|10.0.0.10|1.1.1.9|", "pus-bastion|10.0.0.10|1.1.1.9|", "pus-db1|10.0.0.21||pus-bastion");
        var row = Row(plan, "pus-db1");
        Assert.True(row.JumpUnsure && !row.IsSelected, row.DetailText);
        Assert.Contains("목록의 'sel-bastion' 와 이름이 다르고", row.Message);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public void 확인_창은_점프_서버마다_이름을_열_개까지만_적는다(int count)
    {
        var hosts = new List<HostEntry> { Host("bas-a", "10.0.0.10"), Host("bas-b", "10.0.1.10") };
        var lines = new List<string> { "서버명|사설 IP|점프 서버" };
        for (var i = 0; i < count; i++) lines.AddRange(new[] { $"a{i}|10.0.0.{i + 20}|10.0.0.10", $"b{i}|10.0.1.{i + 20}|10.0.1.10" });
        var shown = ImportHostsDialog.JumpRiskLines(Plan(hosts, lines.ToArray()).Rows);
        string Line(string jump, char c) => $"{jump} ← {count}개: {string.Join(", ", Enumerable.Range(0, 10).Select(i => $"{c}{i}"))}{(count > 10 ? " … 외 1개" : "")}";
        Assert.Equal(new[] { Line("bas-a (10.0.0.10)", 'a'), Line("bas-b (10.0.1.10)", 'b') }, shown);
    }
}
