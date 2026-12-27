using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프23 가져오기 회귀 테스트: 점프 서버 칸에 자기 자신을 적은 배스천이 두 번 나오는 표 · 이름이 다른 줄이 미룬 줄의 호스트를 차지하지 않음 · 함께 적힌 공인 IP 는 자기 자신이 아님 ·
/// 포트만 의심스러운 점프 서버의 안내 · 어느 배스천인지 모르는 줄의 체크 (규칙은 ImportMerge.JumpIdentity.cs 의 표)
/// </summary>
public class Loop23ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Head = "서버명|사설 IP|공인 IP|포트|종류|점프 서버|사용자", Ip = "10.0.0.10", Own = "이 서버 자신이 적혀 있어 무시합니다", Site = "다른 지점의 것일 수";

    private static List<ImportedHost> Table(params string[] lines) =>
        TableImport.Parse(string.Join("\r\n", lines.Prepend(Head).Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts;

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Table(lines), hosts, D);

    private static HostEntry Host(string label, string address, string user, int port = 22, HostEntry? jump = null, string? shared = null) =>
        new() { Label = label, Address = address, Port = port, Protocol = Protocol.Ssh, JumpHostId = jump?.Id, Username = user, SharedPublicIp = shared };

    private static ImportRow Row(ImportPlan plan, string user) => plan.Rows.Single(r => r.Source.Username == user);

    private static string? Via(ImportRow row) => row.JumpLabel is { Length: > 0 } ? row.JumpRow?.Source.Username ?? row.JumpHost?.Username : null;

    /// <summary>기본으로 체크된 줄만 등록한다</summary>
    private static List<HostEntry> Apply(ImportPlan plan, List<HostEntry> hosts)
    {
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, true);
        return hosts;
    }

    /// <summary>같은 표를 세 번 가져온다: 처음에 count 대가 되고, 그 뒤로는 늘지 않는다. 자기와 주소 · 포트가 같은 호스트를 거치는 호스트도 없다</summary>
    private static List<HostEntry> ImportThrice(List<ImportedHost> table, List<HostEntry> hosts, int count)
    {
        for (var i = 0; i < 3; i++)
        {
            Apply(ImportMerge.Plan(table, hosts, D), hosts);
            Assert.Equal(count, hosts.Count);
            Assert.DoesNotContain(hosts, h => hosts.Find(x => x.Id == h.JumpHostId) is { } j && (j.Address, j.Port) == (h.Address, h.Port));
        }
        return hosts;
    }

    private static IEnumerable<string[]> Orders(string[] a) =>
        a.Length <= 1 ? new[] { a } : a.SelectMany((x, i) => Orders(a.Where((_, j) => j != i).ToArray()).Select(rest => rest.Prepend(x).ToArray()));

    // ───────── c-01 · a-01 · e-05 · j-02: 자기 자신을 적은 점프 서버 ─────────

    [Theory]
    [InlineData("bastion", "bastion", "bastion")]
    [InlineData("bastion", "bastion:22", "bastion")]
    [InlineData("bastion", Ip, "bastion")]
    [InlineData("bas-admin", "bastion", "bastion")]
    [InlineData("bas-admin", "bas-admin", "bastion")]
    [InlineData("", "bastion", Ip)]
    public void 자기_자신을_적은_배스천을_두_번_적어도_하나만_등록한다(string secondName, string firstJump, string secondJump)
    {
        string[] lines = { $"bastion|{Ip}||||{firstJump}|b1", $"{secondName}|{Ip}||||{secondJump}|b2", $"web1|10.0.0.21||||{Ip}|w" };
        foreach (var order in Orders(lines))
            foreach (var listed in new[] { false, true })
            {
                var hosts = listed ? new List<HostEntry> { Host("bastion", Ip, "old") } : new List<HostEntry>();
                hosts = ImportThrice(Table(order), hosts, 2);
                Assert.Equal(hosts.Single(h => h.Address == Ip).Id, hosts.Single(h => h.Address != Ip).JumpHostId);
            }
    }

    [Theory]
    [InlineData("bastion")]
    [InlineData("bas")]
    public void ssh_config_의_별칭이_둘인_배스천이_Host_별표의_ProxyJump_를_받아도_하나만_등록한다(string jump)
    {
        var config = SshConfigImport.Parse($"Host bastion bas\n  HostName {Ip}\nHost web1\n  HostName 10.0.0.21\nHost *\n  ProxyJump {jump}\n").Hosts;
        Assert.Equal(3, config.Count);
        var hosts = ImportThrice(config, new(), 2);
        Assert.Equal(hosts[0].Id, hosts[1].JumpHostId);
    }

    [Fact]
    public void 공인_IP_가_다른_두_지점의_배스천은_자기_자신을_적었어도_다른_서버다()
    {
        var hosts = ImportThrice(Table($"bastion|{Ip}|1.1.1.1|||bastion|a", $"bastion2|{Ip}|2.2.2.2|||bastion2|b", $"web|10.0.0.21|2.2.2.2|||{Ip}|w"), new(), 3);
        Assert.Equal(hosts.Single(h => h.Username == "b").Id, hosts.Single(h => h.Username == "w").JumpHostId);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("")]
    public void 한_서버를_두_줄에_적고_한_줄에만_자기_자신을_적으면_하나만_기본으로_등록한다(string name)
    {
        string[] lines = { $"bas|{Ip}|||||b", $"{name}|10.0.0.22||||bas|via", $"{name}|10.0.0.22||||10.0.0.22|own" };
        foreach (var order in Orders(lines))
        {
            var plan = Plan(new(), order);
            var later = plan.Rows.Last(r => r.Source.Username != "b");
            Assert.Equal((ImportStatus.New, false, true), (later.Status, later.IsSelected, later.NeedsCheck));   // 고를 수는 있다
            Assert.Contains("한 줄의 점프 서버 칸에 이 서버 자신이", later.Message);
            ImportThrice(Table(order), new(), 2);
            // 한쪽이 이미 목록에 있으면 순서와 관계없이 남은 줄의 체크를 끈다
            ImportThrice(Table(order), new() { Host(name.Length > 0 ? name : "10.0.0.22", "10.0.0.22", "old") }, 2);
        }
    }

    [Fact]
    public void 점프_서버를_모르는_줄이_자기_자신을_적은_줄의_호스트를_차지하지_않는다()   // j-02
    {
        string[] lines = { $"|10.0.0.22||||{Ip}|a", "|10.0.0.22||||10.0.0.22|b" };
        foreach (var order in Orders(lines))
        {
            var hosts = new List<HostEntry> { Host("B-bastion", Ip, "bb"), Host("A-bastion", Ip, "ab"), Host("10.0.0.22", "10.0.0.22", "b") };
            Assert.Same(hosts[2], Row(Plan(hosts, order), "b").Existing);
            ImportThrice(Table(order), hosts, 3);
        }
    }

    /// <summary>무작위 표(지점 하나 · 배스천 줄이 자신을 적고 두 번 나올 수 있음 · 별칭)를 거듭 가져와도 기본 선택으로 늘지 않고, 목록에 같은 이름 · 주소의 호스트가 둘 생기지 않는다</summary>
    [Fact]
    public void 무작위_표를_다시_가져와도_늘어나지_않는다()
    {
        for (var seed = 0; seed < 1500; seed++)
        {
            var r = new Random(seed);
            string Pick(params string[] of) => of[r.Next(of.Length)];
            var bastion = r.Next(5) == 0 ? "" : "bastion";
            string Jump() => bastion == "" ? Pick(Ip, Ip + ":22") : Pick(Ip, Ip + ":22", "bastion", "bastion:22", "ops@bastion");
            var lines = new List<string> { $"{bastion}|{Ip}||||{Pick("", Jump())}|b1" };
            if (r.Next(2) == 0) lines.Add($"{Pick(bastion, "bas-admin")}|{Ip}||||{Jump()}|b2");
            for (var k = 1; k <= 3; k++)
            {
                lines.Add($"web{k}|10.0.0.2{k}||||{Pick(Jump(), Jump(), $"10.0.0.2{k}")}|w{k}");
                if (r.Next(3) == 0) lines.Add($"web{k}|10.0.0.2{k}||||{Pick(Jump(), $"10.0.0.2{k}", $"web{k}")}|x{k}");
            }
            var table = Table(lines.OrderBy(_ => r.Next()).ToArray());
            var hosts = ImportThrice(table, new(), 4);
            Assert.Equal(hosts.Count, hosts.DistinctBy(h => h.Address).Count());
        }
    }

    // ───────── a-02: "무시" 와 실제 동작 ─────────

    [Theory]
    [InlineData("")]
    [InlineData("new")]
    public void 자기_자신을_적어_목록의_호스트와_맞추지_않은_줄은_알리고_체크를_끈다(string name)
    {
        var bastion = Host("bas", Ip, "b");
        var hosts = new List<HostEntry> { bastion, Host("old", "10.0.0.50", "o", jump: bastion) };
        var row = Plan(hosts, $"{name}|10.0.0.50||||10.0.0.50|n").Rows[0];
        Assert.Equal((ImportStatus.New, false, true), (row.Status, row.IsSelected, row.NeedsCheck));
        Assert.Contains("'old'", row.Message);
        Assert.Empty(McpImport.SelectRows(new[] { row }, Array.Empty<string>(), true).Selected);
        // 그 호스트가 표의 다른 줄이면 서로 다른 서버라 그대로 고른다
        Assert.True(Row(Plan(hosts, "old|10.0.0.50||||bas|o", "new|10.0.0.50||||10.0.0.50|n"), "n").IsSelected);
    }

    // ───────── c-02 · e-01: 이름이 다른 줄과 미룬 줄 ─────────

    [Fact]
    public void 이름이_다른_줄은_점프_서버를_바꾼_이름이_같은_줄의_호스트를_차지하지_않는다()   // c-02
    {
        string[] lines = { $"sel-bastion|{Ip}|||||sb", $"git|{Ip}||2222|||g", $"sel-web1|10.0.0.21||||{Ip}|s-new", "pus-bas2|10.1.0.12|||||pb2", "pus-web1|10.0.0.21||||pus-bas2|p-new" };
        foreach (var order in Orders(lines))
        {
            var pus = Host("pus-bastion", "10.1.0.10", "pb");
            var hosts = new List<HostEntry> { Host("sel-bastion", Ip, "sb"), Host("git", Ip, "g", 2222), pus, Host("pus-web1", "10.0.0.21", "p-old", jump: pus) };
            var plan = Plan(hosts, order);
            Assert.Same(hosts[3], Row(plan, "p-new").Existing);
            Assert.Equal((ImportStatus.New, "sb"), (Row(plan, "s-new").Status, Via(Row(plan, "s-new"))));
            Apply(plan, hosts);
            Assert.Equal(("pus-web1", "p-new"), (hosts[3].Label, hosts[3].Username));
            Assert.Single(hosts, h => h.Label == "pus-web1");
        }
    }

    [Fact]
    public void 이름이_다른_줄이_다른_서버의_이름과_사용자명을_바꾸지_않는다()   // e-01 N2
    {
        string[] lines = { "sel-bas||1.1.1.50||||sb", "sel-web2|10.0.0.22|1.1.1.52|||sel-bas|s-new", "pus-web2|10.0.0.22|2.2.2.52||||p-new" };
        foreach (var order in Orders(lines))
        {
            var sel = Host("sel-bas", Ip, "sb");
            var hosts = new List<HostEntry> { sel, Host("sel-web2", "10.0.0.22", "s-old", jump: sel) };
            Apply(Plan(hosts, order), hosts);
            Assert.Equal(("sel-web2", "s-new"), (hosts[1].Label, hosts[1].Username));
            Assert.Single(hosts, h => h.Label == "sel-web2");
            Assert.Equal("p-new", hosts.Single(h => h.Label == "pus-web2").Username);
        }
    }

    // ───────── e-02: 함께 적힌 공인 IP ─────────

    [Theory]
    [InlineData("2.2.2.1")]
    [InlineData("2.2.2.1:22")]
    public void 함께_적힌_공인_IP_를_점프_서버로_적은_것은_자기_자신이_아니다(string spec)
    {
        var bastion = Host("bastion", Ip, "b");
        var hosts = new List<HostEntry> { bastion, Host("web", "10.0.0.23", "w", jump: bastion) };
        foreach (var name in new[] { "", "web-new" })
        {
            var row = Plan(hosts, $"{name}|10.0.0.23|2.2.2.1|||{spec}|n").Rows[0];
            Assert.Same(hosts[1], row.Existing);
            Assert.False(row.Update!.HasChange);   // 찾지 못한 점프 서버와 같다 — 이름이 다르면 갱신하지 않는다
            Assert.DoesNotContain(Own, row.Message);
        }
        var added = Plan(hosts, $"app|10.0.0.25|2.2.2.1|||{spec}|n").Rows[0];
        Assert.Contains("찾지 못해 비워 둡니다", added.Message);
        Assert.DoesNotContain(Own, added.Message);
        // 공인 IP 하나로 접속하는 줄이 그 주소를 적었으면 자기 자신이다
        Assert.Contains(Own, Plan(new(), $"app||2.2.2.1|||{spec}|n").Rows[0].Message);
    }

    // ───────── a-03: 포트만 의심스러운 점프 서버 ─────────

    [Fact]
    public void 포트만_의심스러우면_다른_지점이라고_하지_않고_확인_창과_승인_창에도_포트를_알린다()
    {
        var plan = Plan(new(), $"bas|{Ip}|||||b", "web|10.0.0.21||||bas:2200|w");
        var row = Row(plan, "w");
        Assert.Equal((false, true), (row.IsSelected, row.JumpUnsure));
        Assert.StartsWith("점프 서버 'bas:2200' 의 포트가", row.Message);
        Assert.DoesNotContain(Site, row.Message);
        Assert.Equal($"bas ({Ip}:22)", row.JumpLabel);

        var all = plan.Rows.ToList();
        Assert.Contains($"점프 서버 bas ({Ip}:22) — 적은 포트와 다를 수 있음", McpImport.ApprovalTargets(all)[1]);
        Assert.Contains("적은 포트와 다를 수 있음", McpImport.AuditTargets(all)[1]);
        Assert.Contains("포트가 적은 것과 다를 수 있는 호스트 1개", McpImport.JumpWarnings(all));
        Assert.DoesNotContain(Site, McpImport.JumpWarnings(all));
        Assert.DoesNotContain(Site, McpImport.FormatPreview("t", plan.Rows, all.Take(1).ToList(), Array.Empty<string>(), true));

        row.IsSelected = true;
        Assert.Contains("포트가 적은 것과 다를 수 있는 줄 1개", ImportHostsDialog.AttentionFor(plan.Rows));
        var text = ImportHostsDialog.JumpRiskText(all)!;
        Assert.Contains("1개는 점프 서버의 포트가 적은 것과 다를 수 있습니다", text);
        Assert.Contains($"bas ({Ip}:22) ← 1개: web", text);
        Assert.DoesNotContain("다른 지점", text);
        Assert.Null(ImportHostsDialog.JumpRiskText(all.Take(1).ToList()));
    }

    [Fact]
    public void 다른_지점의_것일_수_있는_줄은_전처럼_알린다()
    {
        var plan = Plan(new() { Host("sel-bastion", Ip, "sb") }, $"web|10.0.0.21||||{Ip}|w");
        Assert.StartsWith($"점프 서버 '{Ip}' 가 {Site}", plan.Rows[0].Message);
        Assert.Contains(Site, McpImport.JumpWarnings(plan.Rows));
        Assert.Contains("1개는 점프 서버가 " + Site, ImportHostsDialog.JumpRiskText(plan.Rows));
        Assert.DoesNotContain("포트가 적은 것과", ImportHostsDialog.JumpRiskText(plan.Rows));
    }

    // ───────── i-01: 어느 배스천인지 모르는 줄 (crowded) ─────────

    [Fact]
    public void 주소가_같은_줄이_또_있으면_어느_배스천인지_모르는_줄은_체크를_끈다()
    {
        var sel = Host("sel-bastion", Ip, "sb");
        // web9 때문에 1.1.1.1 지점의 서버는 sel-bastion 을 거친다고 믿는다 — 체크를 끄는 까닭은 주소가 같은 줄뿐이다
        var hosts = new List<HostEntry> { sel, Host("pus-bastion", Ip, "pb"), Host("web9", "10.0.0.29", "w9", jump: sel, shared: "1.1.1.1") };
        string[] lines = { $"web-a|10.0.0.21|1.1.1.1|||{Ip}|a", "web-c|10.0.0.23|1.1.1.1||||c" };
        Assert.True(Row(Plan(hosts, lines), "a").IsSelected);
        foreach (var order in Orders(lines.Append("web-b|10.0.0.21|1.1.1.1|||pus-bastion|b").ToArray()))
        {
            var plan = Plan(hosts, order);
            Assert.Equal((ImportStatus.New, false, true), (Row(plan, "a").Status, Row(plan, "a").IsSelected, Row(plan, "a").JumpUnsure));
            Assert.Equal((ImportStatus.New, true), (Row(plan, "b").Status, Row(plan, "b").IsSelected));
        }
    }
}
