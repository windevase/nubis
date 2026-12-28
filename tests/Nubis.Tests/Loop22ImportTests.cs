using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프22 가져오기 회귀 테스트: 어느 배스천인지 모르는 점프 서버의 중복 판정 · 이름이 같은 두 지점의 서버와 줄 순서 · 이름에 붙여 적은 포트 ·
/// ssh_config 별칭 · 자기 주소를 적은 점프 서버 (규칙은 ImportMerge.JumpPlan.cs 머리말)
/// </summary>
public class Loop22ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Head = "서버명|사설 IP|공인 IP|포트|종류|점프 서버|사용자", Ip = "10.0.0.10", Gw = "gw.corp.example.com";

    private static List<ImportedHost> Table(params string[] lines) =>
        TableImport.Parse(string.Join("\r\n", lines.Prepend(Head).Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts;

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Table(lines), hosts, D);

    private static HostEntry Host(string label, string address, string user, int port = 22, HostEntry? jump = null) =>
        new() { Label = label, Address = address, Port = port, Protocol = Protocol.Ssh, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string user) => plan.Rows.Single(r => r.Source.Username == user);

    /// <summary>고른 줄(없으면 기본으로 체크된 줄)만 갱신을 켜고 등록한다. 미리보기에 보인 추가 · 갱신 수와 같아야 한다</summary>
    private static List<HostEntry> Apply(ImportPlan plan, List<HostEntry> hosts, Func<ImportRow, bool>? pick = null)
    {
        var picked = plan.Rows.Where(pick ?? (r => r.IsSelected)).ToList();
        var result = ImportMerge.Apply(plan, picked, hosts, true);
        Assert.Equal((picked.Count(r => r.Status == ImportStatus.New), picked.Count(r => r.Update is { HasChange: true })), (result.Added, result.Updated));
        return hosts;
    }

    private static string? Via(ImportRow row) => row.JumpLabel is { Length: > 0 } ? row.JumpRow?.Source.Username ?? row.JumpHost?.Username : null;

    private static string? ViaOf(List<HostEntry> hosts, string user) => hosts.Find(h => h.Id == hosts.Single(x => x.Username == user).JumpHostId)?.Username;

    // ───────── c-01: 어느 배스천인지 모르는 점프 서버와 앞 줄의 중복 ─────────

    [Theory]
    [InlineData(2222, Ip + ":2222", Ip, "pb")]
    [InlineData(2222, "sel-bastion", Ip, "pb")]
    [InlineData(22, "sel-bastion", Ip, "sb")]   // 포트까지 같으면 목록의 첫 배스천 — 어느 것인지 모른다고 알린다
    [InlineData(22, "pus-bastion", Ip, "sb")]
    public void 점프_서버를_다르게_적은_다른_이름의_서버는_앞_줄과_중복이_아니다(int selPort, string first, string second, string via)
    {
        string[] lines = { $"web-a|10.0.0.21||||{first}|a", $"web-b|10.0.0.21||||{second}|b" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            var hosts = new List<HostEntry> { Host("sel-bastion", Ip, "sb", selPort), Host("pus-bastion", Ip, "pb") };
            var plan = Plan(hosts, order);
            Assert.All(plan.Rows, r => Assert.Equal(ImportStatus.New, r.Status));
            Assert.Equal((false, true), (Row(plan, "b").IsSelected, Row(plan, "b").NeedsCheck));
            Apply(plan, hosts, _ => true);
            Assert.Equal(via, ViaOf(hosts, "b"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 두_서버가_이미_있으면_둘_다_자기_줄로_갱신한다(bool reversed)
    {
        var (sel, pus) = (Host("sel-bastion", Ip, "sb", 2222), Host("pus-bastion", Ip, "pb"));
        var hosts = new List<HostEntry> { sel, pus, Host("sel-web1", "10.0.0.21", "s", jump: sel), Host("pus-web1", "10.0.0.21", "p", jump: pus) };
        string[] lines = { $"sel-web1|10.0.0.21||||{Ip}:2222|s2", $"pus-web1|10.0.0.21||||{Ip}|p2" };
        Apply(Plan(hosts, reversed ? lines.Reverse().ToArray() : lines), hosts);
        Assert.Equal(new[] { "sb", "pb", "s2", "p2" }, hosts.Select(h => h.Username));
    }

    [Theory]
    [InlineData("")]
    [InlineData("web")]
    public void 같은_서버를_두_번_적은_표는_하나만_기본으로_등록한다(string name)
    {
        string[] lines = { $"{name}|10.0.0.21||||sel-bastion|a", $"{name}|10.0.0.21||||{Ip}|b" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            var hosts = new List<HostEntry> { Host("sel-bastion", Ip, "sb"), Host("pus-bastion", Ip, "pb") };
            Assert.Single(Apply(Plan(hosts, order), hosts), h => h.Address == "10.0.0.21");
            Assert.Single(Apply(Plan(hosts, order), hosts), h => h.Address == "10.0.0.21");
        }
        // 같은 표기를 두 번 적었으면 전처럼 중복이다
        var both = Plan(new() { Host("sel-bastion", Ip, "sb"), Host("pus-bastion", Ip, "pb") }, $"x|10.0.0.21||||{Ip}|a", $"y|10.0.0.21||||{Ip}|b");
        Assert.Equal(ImportStatus.Duplicate, Row(both, "b").Status);
    }

    // ───────── e-01: 이름이 같은 두 지점의 서버와 줄 순서 ─────────

    [Theory]
    [InlineData("web1", Ip + ":2222")]
    [InlineData("web1", "pus-bastion")]
    [InlineData("", Ip + ":2222")]
    public void 서버_이름이_지점마다_같아도_줄_순서와_관계없이_제_지점의_호스트와_맞는다(string selName, string pusJump)
    {
        string[] lines = { $"pus-bastion|{Ip}||2222|||pb", $"web1|10.0.0.21||||{pusJump}|p-new", $"sel-bastion|{Ip}||22|||sb", $"{selName}|10.0.0.21||||{Ip}|s-new" };
        foreach (var order in Permutations(lines))
        {
            var sel = Host("sel-bastion", Ip, "sb");
            var hosts = new List<HostEntry> { sel, Host("web1", "10.0.0.21", "s-old", jump: sel) };
            var plan = Plan(hosts, order);
            Assert.Equal((ImportStatus.New, "pb"), (Row(plan, "p-new").Status, Via(Row(plan, "p-new"))));
            Assert.Equal(ImportStatus.Existing, Row(plan, "s-new").Status);
            Apply(plan, hosts);
            Assert.Equal(4, hosts.Count);
            Assert.Equal(selName.Length > 0 ? "s-new" : "s-old", hosts[1].Username);   // 이름이 없으면 어느 지점의 것인지 몰라 갱신하지 않는다
            Assert.Equal("pb", ViaOf(hosts, "p-new"));
        }
    }

    [Fact]
    public void 점프_서버가_다른_이름이_같은_줄은_주소만_같은_다른_호스트를_차지하지_않는다()
    {
        var sel = Host("sel-bastion", Ip, "sb");
        string[] lines = { "new-bastion|10.0.0.11|||||nb", "web1|10.0.0.21||||new-bastion|n" };
        // 점프 서버를 바꾼 같은 서버 (전과 같다)
        var hosts = new List<HostEntry> { sel, Host("db", "10.0.0.21", "d"), Host("web1", "10.0.0.21", "w", jump: sel) };
        Assert.Same(hosts[2], Row(Plan(hosts, lines), "n").Existing);
        // 이름이 같은 호스트가 둘이면 어느 것인지 모른다 (전과 같다)
        hosts[1].Label = "web1";
        Assert.True(Row(Plan(hosts, lines), "n").MatchUnclear);
    }

    [Fact]
    public void 이름이_같은_호스트를_다른_줄이_차지하면_점프_서버_없는_호스트를_본다()
    {
        var a = Host("bas1", "10.0.0.11", "a1");
        var hosts = new List<HostEntry> { a, Host("web3", "10.0.0.23", "a3", jump: a), Host("10.0.0.23", "10.0.0.23", "b3") };
        string[] lines = { $"bas0|{Ip}|||||b0", "bas1|10.0.0.11|||||a1", $"web3|10.0.0.23||||{Ip}|b3n", "web3|10.0.0.23||||bas1|a3n" };
        foreach (var order in Permutations(lines))
        {
            var plan = Plan(hosts, order);
            Assert.Same(hosts[1], Row(plan, "a3n").Existing);
            Assert.Same(hosts[2], Row(plan, "b3n").Existing);
        }
    }

    [Fact]
    public void RDP_줄은_점프_서버의_포트를_의심해_체크를_끄지_않는다()
    {
        var plan = Plan(new() { Host("bastion", Ip, "b") }, $"gitlab|{Ip}||2222|||g", $"win|10.0.0.31|||RDP|{Ip}|w");
        Assert.True(Row(plan, "w").IsSelected);
        Assert.DoesNotContain("다른 지점의 것일 수", Row(plan, "w").Message);
    }

    private static IEnumerable<string[]> Permutations(string[] a) =>
        a.Length <= 1 ? new[] { a } : a.SelectMany((x, i) => Permutations(a.Where((_, j) => j != i).ToArray()).Select(rest => rest.Prepend(x).ToArray()));

    // ───────── a-01 · e-02: 적은 포트와 다른 서버 ─────────

    [Theory]
    [InlineData("bas:2222", "b2222", true)]
    [InlineData("ops@bas:2222", "b2222", true)]
    [InlineData("bas:22", "b22", true)]
    [InlineData("bas:2200", "b22", false)]   // 그 포트의 서버가 없다
    public void 이름에_붙여_적은_포트의_서버로_연결한다(string spec, string expected, bool selected)
    {
        string[] lines = { $"bas|{Ip}||22|||b22", $"bas|{Ip}||2222|||b2222" };
        var web = $"app|10.0.0.50||||{spec}|w";
        var row = Row(Plan(new(), lines.Append(web).ToArray()), "w");
        Assert.Equal((expected, selected, !selected), (Via(row), row.IsSelected, row.JumpUnsure));
        Assert.Equal(!selected, row.Message.Contains("포트가 다른 것이 있습니다"));
        // 두 서버가 이미 목록에 있어도 같은 서버다
        row = Row(Plan(Apply(Plan(new(), lines), new()), web), "w");
        Assert.Equal((expected, !selected), (Via(row), row.JumpUnsure));
        // 표에는 22번뿐이고 적은 포트의 서버가 목록에 있으면 그것이다 (확인 필요)
        if (spec.EndsWith(":2222"))
        {
            row = Row(Plan(new() { Host("bas", Ip, "b2222", 2222) }, lines[0], web), "w");
            Assert.Equal((expected, true), (Via(row), row.JumpUnsure));
        }
    }

    [Fact]
    public void 외부_포트로_등록하는_배스천은_이름에_어느_포트를_붙여도_그_서버다()
    {
        var bastion = new ImportedHost { Name = "bas", Address = "1.1.1.1", PrivateIp = Ip, Port = 10022, PublicPort = true, PrivatePort = 22, Protocol = Protocol.Ssh, Username = "b" };
        foreach (var spec in new[] { "bas", "bas:22", "bas:10022" })
        {
            var web = new ImportedHost { Name = "web", Address = "10.0.0.21", Protocol = Protocol.Ssh, JumpHost = spec, Username = "w" };
            var row = Row(ImportMerge.Plan(new[] { bastion, web }, new List<HostEntry>(), D), "w");
            Assert.Equal(("b", true), (Via(row), row.IsSelected));
        }
    }

    [Fact]
    public void 표의_배스천과_포트가_다른_목록의_서버로_연결할_때는_체크를_끈다()   // e-02
    {
        var hosts = new List<HostEntry> { Host("old-gw", Gw, "old") };
        var row = Row(Plan(hosts, $"{Gw}|{Gw}||2222|||g", $"web|10.0.0.31||||{Gw}|w"), "w");
        Assert.Equal(("old", false, true), (Via(row), row.IsSelected, row.JumpUnsure));
        Assert.Contains("표에 주소가 같고 포트가 다른", row.Message);
        row = Row(Plan(hosts, $"{Gw}|{Gw}||2222|||g", $"web|10.0.0.31||||{Gw}:2222|w"), "w");
        Assert.Equal(("g", true), (Via(row), row.IsSelected));
    }

    // ───────── c-02 · e-04: ssh_config 의 별칭 ─────────

    [Fact]
    public void ssh_config_의_점프_서버는_다른_항목의_HostName_과_같아도_별칭의_서버다()
    {
        var config = SshConfigImport.Parse($"Host {Gw}\n  HostName 1.1.1.1\n  Port 2222\nHost git\n  HostName {Gw}\nHost web\n  HostName 10.0.0.5\n  ProxyJump {Gw}\n").Hosts;
        var hosts = new List<HostEntry>();
        for (var round = 0; round < 2; round++)
        {
            var plan = ImportMerge.Plan(config, hosts, D);
            if (round == 0) Assert.Equal((Gw, true), (plan.Rows[2].JumpRow?.Source.Name, plan.Rows[2].IsSelected));
            else Assert.All(plan.Rows, r => Assert.Equal(ImportStatus.Existing, r.Status));
            Apply(plan, hosts);
            Assert.Equal((3, "1.1.1.1"), (hosts.Count, hosts.Find(h => h.Id == hosts[2].JumpHostId)?.Address));
        }
    }

    // ───────── j-01 · j-02: 자기 주소를 적은 점프 서버 ─────────

    [Fact]
    public void 자기_주소를_적은_줄은_주소가_같은_다른_줄을_점프_서버로_쓰지_않는다()
    {
        var plan = Plan(new() { Host("10.0.0.22", "10.0.0.22", "old") }, "10.0.0.22|10.0.0.22|||SSH|10.0.0.10:22|a", $"bas|{Ip}|||SSH||c", "B-web2|10.0.0.22|||SSH|10.0.0.22|b");
        Assert.Null(Via(Row(plan, "b")));
        Assert.DoesNotContain(plan.Rows, r => r.Message.Contains("한 단계만"));
        // 이름으로 자신을 적어도 같다
        plan = Plan(new(), "web|10.0.0.30||||app|a", "app|10.0.0.30||||app|b");
        Assert.Null(Via(Row(plan, "b")));
    }

    [Theory]
    [InlineData("10.0.0.22")]
    [InlineData("10.0.0.22:22")]
    [InlineData("ops@10.0.0.22")]
    [InlineData("web2")]
    public void 자기_자신을_적은_점프_서버는_무시한다고_알린다(string spec)
    {
        foreach (var hosts in new[] { new List<HostEntry>(), new List<HostEntry> { Host("web2", "10.0.0.22", "old") } })
        {
            var row = Assert.Single(Plan(hosts, $"web2|10.0.0.22||||{spec}|n").Rows);
            Assert.Contains("이 서버 자신이 적혀 있어 무시합니다", row.Message);
            Assert.DoesNotContain("찾지 못해", row.Message);
            Assert.True(row.IsSelected);
            Assert.Null(Via(row));
        }
    }

    [Fact]
    public void 자기_주소를_적은_이름이_다른_줄은_배스천을_거치는_호스트를_바꾸지_않는다()
    {
        var bastion = Host("A-bastion", Ip, "b");
        var hosts = new List<HostEntry> { bastion, Host("A-web2", "10.0.0.22", "a", jump: bastion) };
        var plan = Plan(hosts, "B-web2|10.0.0.22||||10.0.0.22|n");
        Assert.Empty(ImportMerge.Apply(plan, plan.Rows, hosts, true).Warnings);
        Assert.Equal(new[] { "A-bastion/b", "A-web2/a", "B-web2/n" }, hosts.Select(h => h.Label + "/" + h.Username));
        Assert.Null(hosts[2].JumpHostId);
        Assert.Equal(ImportStatus.Existing, Plan(hosts, "B-web2|10.0.0.22||||10.0.0.22|n").Rows[0].Status);
    }

    [Fact]
    public void 자기와_포트가_다른_같은_주소는_자기_자신이_아니다()
    {
        var row = Row(Plan(new(), $"bastion|{Ip}|||||b", $"git|{Ip}||2222||{Ip}|g"), "g");
        Assert.Equal("b", Via(row));
        Assert.DoesNotContain("무시합니다", row.Message);
    }

    // ───────── e-03: 갱신을 막은 이유 ─────────

    [Fact]
    public void 포트를_나눠_쓰는_배스천_때문에_갱신하지_않으면_고치는_방법을_알린다()
    {
        var bastion = Host("bastion", Ip, "b");
        var hosts = new List<HostEntry> { Host("gitlab", Ip, "g", 2222), bastion, Host("web", "10.0.0.21", "w", jump: bastion) };
        string[] Lines(string jump) => new[] { $"gitlab|{Ip}||2222|||g", $"bastion|{Ip}|||||b", $"web-new|10.0.0.21||||{jump}|n" };
        var row = Row(Plan(hosts, Lines(Ip)), "n");
        Assert.Equal(false, row.Update?.HasChange);
        Assert.Contains("이름으로 적거나 포트까지 적으면", row.Message);
        foreach (var jump in new[] { Ip + ":22", "bastion" }) Assert.Equal(true, Row(Plan(hosts, Lines(jump)), "n").Update?.HasChange);
    }
}
