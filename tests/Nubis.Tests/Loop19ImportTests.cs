using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프19 가져오기 회귀 테스트: 다른 지점임이 분명한 배스천(e-01), 이름이 IP 뿐인 배스천(j-01), 갱신을 막은 이유 문구.
/// 무작위 표는 Loop18ImportTests 가 만들지 않던 꼴(배스천 이름이 비었거나 IP · 목록의 라벨이 주소 · 목록과 표의 공인 IP 가 다름)을 만든다
/// </summary>
public class Loop19ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Keep = "갱신하지 않습니다", Head = "서버명|사설 IP|공인 IP|종류|점프 서버|사용자", Ip = "10.0.0.10";

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null, HostEntry? jump = null, string user = "", bool rdp = false, int port = 22, string? shared = null) =>
        new() { Label = label, Address = address, PublicIp = pub, SharedPublicIp = shared, Port = rdp ? 3389 : port, Protocol = rdp ? Protocol.Rdp : Protocol.Ssh, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string user) => plan.Rows.Single(r => r.Source.Username == user);

    private static List<HostEntry> Copy(IEnumerable<HostEntry> hosts) => hosts.Select(h => h.Clone()).ToList();

    /// <summary>갱신을 켜고 고를 수 있는 줄을 모두 등록했을 때 바뀐 기존 호스트의 이름들</summary>
    private static string[] Changed(List<HostEntry> hosts, params string[] lines)
    {
        var list = Copy(hosts);
        var plan = Plan(list, lines);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelectable).ToList(), list, true);
        return hosts.Where((h, i) => (h.Label, h.Group, h.Username) != (list[i].Label, list[i].Group, list[i].Username)).Select(h => h.Label).ToArray();
    }

    // ───────── e-01: 표의 배스천이 다른 지점의 것임이 분명함 ─────────

    [Theory]
    [InlineData("pus-bastion", false)]
    [InlineData(Ip, false)]
    [InlineData("2.2.2.9", false)]
    [InlineData("pus-bastion", true)]    // 목록의 SSH 서버가 sel-bastion 을 거침 — RDP 는 점프 서버를 갖지 않는다
    public void 다른_지점임이_분명한_배스천을_거친다고_적은_줄은_다른_지점의_서버를_바꾸지_않는다(string spec, bool linked)
    {
        var sel = Host("sel-bastion", Ip, "1.1.1.9", null, "seoul");
        var hosts = new List<HostEntry> { sel, Host("sel-web1", "10.0.0.11", null, linked ? sel : null, "seoul"), Host("sel-win1", "10.0.0.20", null, null, "seoul", rdp: true) };
        string[] servers = { $"pus-web1|10.0.0.11||SSH|{spec}|web", $"pus-win1|10.0.0.20||RDP|{spec}|win" };
        Assert.Empty(Changed(hosts, servers.Prepend($"pus-bastion|{Ip}|2.2.2.9|SSH||bas").Prepend(Head).ToArray()));
        // 두 배스천이 이미 목록에 있고 서버 줄만 가져와도 같다
        hosts.Add(Host("pus-bastion", Ip, "2.2.2.9", null, "bas"));
        Assert.Empty(Changed(hosts, servers.Prepend(Head).ToArray()));
        // 배스천의 공인 IP 를 적거나 배스천 줄을 넣는다고 막힌 갱신이 풀리지 않는다
        foreach (var bastion in new[] { $"pus-bastion|{Ip}||SSH||bas", $"pus-bastion|{Ip}|2.2.2.9|SSH||bas" })
            Assert.Empty(Changed(hosts, servers.Prepend(bastion).Prepend(Head).ToArray()));
    }

    [Fact]
    public void 외부_포트로_등록한_배스천도_사설_IP_가_같은_목록의_배스천과_견준다()
    {
        var hosts = new List<HostEntry> { Host("sel-bastion", Ip, "1.1.1.9", null, "seoul"), Host("sel-web1", "10.0.0.11", null, null, "seoul") };
        Assert.Empty(Changed(hosts, "서버명|사설 IP|공인 IP|외부 포트|점프 서버|사용자", $"pus-bastion|{Ip}|2.2.2.9|10022||bas", "pus-web1|10.0.0.11|||2.2.2.9:10022|web"));
        hosts[0].Port = 2222;   // 목록의 배스천이 다른 포트
        Assert.Empty(Changed(hosts, Head, $"pus-bastion|{Ip}|2.2.2.9|SSH||bas", "pus-web1|10.0.0.11||SSH|pus-bastion|web"));
    }

    [Fact]
    public void 점프_서버_줄_자신이_어느_지점의_것인지_모르면_그것을_거친다고_적은_줄도_모른다()
    {
        var hosts = new List<HostEntry> { Host("sel-bastion", Ip, "1.1.1.9", null, "seoul"), Host("sel-web1", "10.0.0.11", null, null, "seoul") };
        Assert.Empty(Changed(hosts, Head, $"pus-bastion|{Ip}||SSH||bas", "pus-mid|10.0.0.5||SSH|pus-bastion|mid", "pus-web1|10.0.0.11||SSH|pus-mid|web"));
        // 이름이 같은 점프 서버는 같은 서버다
        hosts.Add(Host("mid", "10.0.0.5", null, null, "seoul"));
        Assert.Contains("sel-web1", Changed(hosts, Head, "mid|10.0.0.5||SSH|gw-x|mid", "web-new|10.0.0.11||SSH|mid|web"));
    }

    [Fact]
    public void 목록에서_그_배스천을_거치는_서버와_배스천이_하나뿐인_목록은_이름이_달라도_갱신한다()
    {
        var (sel, pus) = (Host("sel-bastion", Ip, "1.1.1.9", null, "s"), Host("pus-bastion", Ip, "2.2.2.9", null, "p"));
        var hosts = new List<HostEntry> { sel, pus, Host("pus-old", "10.0.0.11", null, pus, "old") };
        Assert.Equal(new[] { "pus-old" }, Changed(hosts, Head, "pus-web1|10.0.0.11||SSH|pus-bastion|new"));
        hosts = new List<HostEntry> { sel, Host("old", "10.0.0.11", null, null, "old"), Host("win", "10.0.0.20", null, null, "old", rdp: true) };
        Assert.Equal(new[] { "old", "win" }, Changed(hosts, Head, $"sel-bastion|{Ip}|1.1.1.9|SSH||s", "web1|10.0.0.11||SSH|sel-bastion|new", "win-new|10.0.0.20||RDP|sel-bastion|new"));
        // 같은 배스천을 다른 포트로 한 번 더 등록한 것은 다른 지점의 근거가 아니다
        hosts.Add(Host("sel-bastion", Ip, null, null, "s", port: 2222));
        Assert.Equal(new[] { "old", "win" }, Changed(hosts, Head, $"sel-bastion|{Ip}|1.1.1.9|SSH||s", "web1|10.0.0.11||SSH|sel-bastion|new", "win-new|10.0.0.20||RDP|sel-bastion|new"));
    }

    // ───────── j-01: 이름이 IP 뿐인 배스천 ─────────

    [Theory]
    [InlineData(Ip, true)]
    [InlineData(Ip, false)]
    [InlineData("ops@10.0.0.10:22", true)]
    public void 목록의_배스천_라벨이_주소여도_사설_IP_로_적은_점프_서버는_다른_지점의_것인지_본다(string spec, bool web)
    {
        foreach (var label in new[] { "A-bastion", Ip, Ip + ":22" })
        {
            var a = Host(label, Ip, "1.1.1.1", null, "a");
            var hosts = new List<HostEntry> { a };
            if (web) hosts.Add(Host("A-web1", "10.0.0.21", null, a, "a1"));
            string[] table = { Head, $"B-web1|10.0.0.21||SSH|{spec}|b1", $"B-web2|10.0.0.22||SSH|{spec}|b2" };
            Assert.Empty(Changed(hosts, table));
            Assert.True(Row(Plan(hosts, table), "b2") is { Status: ImportStatus.New, IsSelected: false, JumpUnsure: true }, label + Row(Plan(hosts, table), "b2").DetailText);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(Ip)]
    [InlineData("B-bastion")]
    public void 이름이_없는_배스천_줄도_이름이_있는_줄과_같이_여러_곳으로_본다(string name)
    {
        string[] table = { Head, $"bastion-a|{Ip}|1.1.1.1|SSH||a", $"web-a1|10.0.0.21||SSH|{Ip}|a1", $"{name}|{Ip}||SSH||b", $"web-b2|10.0.0.22||SSH|{Ip}|b2" };
        foreach (var lines in new[] { table, new[] { Head }.Concat(table.Skip(1).Reverse()).ToArray() })
            Assert.All(new[] { "a1", "b2" }, u => Assert.True(Row(Plan(new(), lines), u) is { JumpAmbiguous: true, JumpLabel: "" }, Row(Plan(new(), lines), u).DetailText));

        // 표 + 목록: 이름 없는 줄은 목록의 A-bastion 이라는 근거가 아니다
        var a = Host("A-bastion", Ip, "1.1.1.1", null, "a");
        var hosts = new List<HostEntry> { a, Host("A-web1", "10.0.0.21", null, a, "a1") };
        table = new[] { Head, $"B-bastion2|{Ip}|1.1.2.1|SSH||b", $"B-web1|10.0.0.21||SSH|{Ip}|b1", $"B-web2|10.0.0.22||SSH|{Ip}|b2", $"{name}|{Ip}||SSH||x" };
        Assert.DoesNotContain("A-web1", Changed(hosts, table));
        Assert.False(Row(Plan(hosts, table), "b2") is { IsSelected: true, JumpLabel.Length: > 0 }, Row(Plan(hosts, table), "b2").DetailText);
        table = new[] { Head, $"{name}|{Ip}||SSH||x", $"B-web1|10.0.0.21||SSH|{Ip}|b1", $"B-web2|10.0.0.22||SSH|{Ip}|b2" };
        Assert.Empty(Changed(hosts, table));
        Assert.False(Row(Plan(hosts, table), "b2").IsSelected);
        if (name != "B-bastion") Assert.Contains("이름이 없고 목록의 'A-bastion'", Row(Plan(hosts, table), "b2").Message);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("", "1.1.1.1")]
    [InlineData(Ip, "1.1.1.1")]
    public void 이름_없는_배스천_하나뿐인_한_지점의_표는_전처럼_연결하고_다시_가져와도_같다(string name, string pub)
    {
        var hosts = new List<HostEntry>();
        string[] table = { Head, $"{name}|{Ip}|{pub}|SSH||a", $"web1|10.0.0.21||SSH|{Ip}|a1", $"|10.0.0.22||SSH|ops@{Ip}:22|a2" };
        var plan = Plan(hosts, table);
        Assert.All(plan.Rows, r => Assert.True(r.IsSelected, r.DetailText));
        ImportMerge.Apply(plan, plan.Rows, hosts, false);
        Assert.Equal(2, hosts.Count(h => h.JumpHostId == hosts[0].Id));
        Assert.All(Plan(hosts, table).Rows, r => Assert.True(r.Status == ImportStatus.Existing && !r.Message.Contains(Keep), r.DetailText));
        Assert.True(Row(Plan(hosts, table.Append($"web3|10.0.0.23||SSH|{Ip}|a3").ToArray()), "a3") is { IsSelected: true, JumpLabel.Length: > 0 });
    }

    [Fact]
    public void 이름이_다른_서버의_IP_인_줄은_주소로_찾은_서버가_먼저다()
    {
        // 사설 IP 를 모르는 NAT 줄의 이름이 그 사설 IP — 주소로 찾지 못할 때만 이 이름으로 찾는다
        string[] table = { "서버명|IP|포트|점프 서버|사용자", $"{Ip}|1.1.1.1|10022||a", $"web1|10.0.0.21||{Ip}|a1" };
        Assert.Contains("1.1.1.1", Row(Plan(new(), table), "a1").JumpLabel);
        Assert.Contains("bastion", Row(Plan(new(), table.Append($"bastion|{Ip}|||b").ToArray()), "a1").JumpLabel);
        // 이름으로 찾아도 사설 IP 로 적은 것이다: 거칠 서버의 사설 IP 가 두 지점에서 겹치면 비운다
        var two = Plan(new(), "서버명|공인 IP|사설 IP|외부 포트|점프 서버|사용자", $"{Ip}|1.1.1.1||10022||a", $"s-web|5.5.5.1|10.0.0.21||{Ip}|s", $"p-web|6.6.6.1|10.0.0.21||{Ip}|p");
        Assert.All(new[] { "s", "p" }, u => Assert.True(Row(two, u).JumpAmbiguous, Row(two, u).DetailText));
        // 목록도 같다: 주소로 찾은 배스천이 먼저이고, 이름으로 찾으면 확인 필요다
        var hosts = new List<HostEntry> { Host(Ip, "1.1.1.1", port: 10022) };
        string[] web = { Head, $"web1|10.0.0.21||SSH|{Ip}|a1" };
        Assert.True(Row(Plan(hosts, web), "a1") is { JumpUnsure: true, IsSelected: false } r && r.JumpLabel!.Contains("1.1.1.1"), Row(Plan(hosts, web), "a1").DetailText);
        hosts.Add(Host("bastion", Ip));
        Assert.Contains("bastion", Row(Plan(hosts, web), "a1").JumpLabel);
        // 적은 포트가 다르면 이름이 있는 배스천과 같이 찾지 못한 것이다
        foreach (var name in new[] { "", Ip, "bastion" })
            Assert.Contains("찾지 못해", Row(Plan(new(), Head, $"{name}|{Ip}||SSH||a", $"web1|10.0.0.21||SSH|{Ip}:2222|a1"), "a1").Message);
        foreach (var label in new[] { Ip, "bastion" })
            Assert.Contains("찾지 못해", Row(Plan(new List<HostEntry> { Host(label, Ip) }, Head, $"web1|10.0.0.21||SSH|{Ip}:2222|a1"), "a1").Message);
        // 숫자뿐인 이름은 IP 가 아니다
        Assert.True(Row(Plan(new List<HostEntry> { Host("7", "10.0.0.7") }, Head, "web1|10.0.0.21||SSH|7|a1"), "a1") is { IsSelected: true, JumpUnsure: false, JumpLabel.Length: > 0 });
    }

    // ───────── 문구 (a-01 · a-02 · c-01 · c-02 · e-02 · j-02) ─────────

    [Fact]
    public void 갱신을_막은_이유를_사실대로_알린다()
    {
        var hosts = new List<HostEntry> { Host("web", "10.0.0.11", null, null, "old"), Host("win", "10.0.0.20", null, null, "old", rdp: true), Host("db", "db.corp.example.com", null, null, "old") };
        // 이름 열이 없는 표
        var plan = Plan(hosts, "IP|종류|점프 서버|사용자", "10.0.0.11|SSH|gw-x|s", "10.0.0.20|RDP|gw-x|r");
        Assert.All(plan.Rows, r => Assert.True(r.Message.Contains(Keep) && r.Message.Contains("이름이 없고") && !r.Message.Contains("이름이 다르고") && r.Message.Contains("'gw-x' 를 찾지 못"), r.Message));
        // RDP 줄: 점프 서버 때문에 막았으면 무시한다고 하지 않는다
        plan = Plan(hosts, Head, "win-new|10.0.0.20||RDP|gw-x|r");
        Assert.True(Row(plan, "r").Message is var m && m.Contains("'win-new' 는 이름이 다르고") && m.Contains("'gw-x' 를 찾지 못") && !m.Contains("무시합니다"), Row(plan, "r").Message);
        plan = Plan(hosts, Head, "win|10.0.0.20||RDP|gw-x|r");
        Assert.True(Row(plan, "r").Message.Contains("무시합니다") && Row(plan, "r").Update is { HasChange: true });
        // 찾았지만 어느 지점의 것인지 모름
        hosts.Add(Host("sel-bastion", Ip, "1.1.1.9"));
        plan = Plan(hosts, Head, $"pus-bastion|{Ip}|2.2.2.9|SSH||b", "web-new|10.0.0.11||SSH|pus-bastion|s", "win-new|10.0.0.20||RDP|pus-bastion|r");
        Assert.All(new[] { "s", "r" }, u => Assert.Contains("'pus-bastion' 가 이 서버와 같은 지점의 것인지 확인할 수 없습니다", Row(plan, u).Message));
        Assert.DoesNotContain("무시합니다", Row(plan, "r").Message);
    }

    [Fact]
    public void 공인_IP_까지_같으면_이름이_없거나_달라도_같은_서버다()
    {
        // j-02: 이름이 다른 배스천 줄 때문에 의심받은 배스천이라도 공인 IP 까지 같은 이름 없는 줄은 막지 않는다
        var c = Host("C-bastion", Ip, "1.1.3.1", null, "old");
        var plan = Plan(new List<HostEntry> { c }, Head, $"B-bastion|{Ip}||SSH||b", $"B-web|10.0.0.21||SSH|B-bastion|b1", $"|{Ip}|1.1.3.1|SSH||new");
        var row = Row(plan, "new");
        Assert.True(row.Status != ImportStatus.Existing || !row.Message.Contains("이름이"), row.DetailText);
        // c-01: 공인 IP 로 등록한 서버
        Assert.Equal(new[] { "api-old" }, Changed(new List<HostEntry> { Host("api-old", "8.8.4.4", null, null, "old") }, "서버명|IP|종류|점프 서버|사용자", "api-new|8.8.4.4|SSH|gw.example.com|new"));
        // 이름 칸에 자기 공인 IP 를 적은 줄은 붙여 둔 이름을 바꾸지 않는다
        var hosts = new List<HostEntry> { Host("web", "10.0.0.11", "1.1.1.1", null, "old") };
        Assert.Equal(("web", "new"), Row(Plan(hosts, Head, "1.1.1.1|10.0.0.11|1.1.1.1|SSH||new"), "new").Update is { } u ? (u.NewLabel, u.NewUsername) : default);
    }

    // ───────── i-01 · i-02: 변이 시험에서 지키는 테스트가 없던 곳 ─────────

    [Fact]
    public void RDP_줄이_다른_지점의_것으로_적은_점프_서버는_SSH_줄의_연결을_바꾸지_않는다()   // D1
    {
        string[] ssh = { $"bastion|{Ip}|1.1.1.1|SSH||a", $"web1|10.0.0.11|1.1.1.1|SSH|{Ip}|a1", $"web2|10.0.0.12||SSH|{Ip}|a2" };
        string Show(params string[] rdp) => string.Join("\n", Plan(new(), ssh.Concat(rdp).Prepend(Head).ToArray()).Rows.Take(3).Select(r => $"{r.Status}|{r.IsSelected}|{r.JumpLabel}|{r.JumpAmbiguous}|{r.JumpUnsure}"));
        // 배스천 이름으로 적은 RDP 줄은 SSH 로 읽었다면 같은 배스천을 거치는 서버로 보여 판정을 바꾼다
        string[] rows = { $"win1|10.0.1.21|1.1.1.7|RDP|{Ip}|r1", $"win2|10.0.1.22|1.1.1.7|RDP|{Ip}|r2" };
        Assert.Equal(Show(rows.Select(r => r.Replace(Ip, "")).ToArray()), Show(rows));
        Assert.NotEqual(Show(rows), Show(rows.Select(r => r.Replace("RDP", "SSH")).ToArray()));   // 같은 줄이 SSH 면 달라지는 표
    }

    [Fact]
    public void 창의_합계는_고른_줄만_센다()   // E6
    {
        var hosts = new List<HostEntry> { Host("app1", "10.0.0.12", null, null, "old"), Host("app2", "10.0.0.13", null, null, "old") };
        var plan = Plan(hosts, Head, "app1|10.0.0.12||SSH||new", "app2|10.0.0.13||SSH||new", "n1|10.0.0.14||SSH||x", "n2|10.0.0.15||SSH||y");
        Assert.Equal(("새 호스트 2개 추가 · 이미 있는 호스트 2개 갱신", true), ImportHostsDialog.SummaryFor(plan.Rows, true));
        (Row(plan, "x").IsSelected, plan.Rows[0].IsSelected) = (false, false);
        Assert.Equal(("새 호스트 1개 추가 · 이미 있는 호스트 1개 갱신", true), ImportHostsDialog.SummaryFor(plan.Rows, true));
        foreach (var r in plan.Rows) r.IsSelected = false;
        Assert.False(ImportHostsDialog.SummaryFor(plan.Rows, true).Item2);
    }

    // ───────── 무작위 표 ─────────

    private sealed record Line(string Name, string Address, string Public, bool Rdp, string Spec, string User)
    {
        public string Text => string.Join("|", Name, Address, Public, Rdp ? "RDP" : "SSH", Spec, User);
        /// <summary>이름을 아는 줄인가 (비었거나 자기 주소면 모름)</summary>
        public bool Named => Name.Length > 0 && Name != Address && Name != Public;
    }

    private sealed record World(List<HostEntry> Hosts, List<Line> Lines)
    {
        public string[] Table => Lines.Select(l => l.Text).Prepend(Head).ToArray();
        public World With(IEnumerable<Line> lines) => this with { Lines = lines.ToList() };
        public override string ToString() => string.Join("\n", Hosts.Select(h => $"+ {h.Label} {h.Address} pub={h.PublicIp} {h.Protocol} u={h.Username} via={Hosts.Find(x => x.Id == h.JumpHostId)?.Username}")) + "\n" + string.Join("\n", Table);
    }

    /// <summary>
    /// 지점마다 사설 IP 가 같고, 배스천의 이름이 있거나 없거나 IP 이고, 목록의 라벨이 이름이거나 주소이고, 공인 IP 를 목록과 표가 따로따로 알거나 모르거나
    /// 서로 다르게(회선을 바꿈) 알며, 서버 줄에 RDP 와 이름 없는 줄이 섞인 세계. 사용자명의 첫 글자가 진짜 지점이다
    /// </summary>
    private static World Make(Random r)
    {
        var (hosts, lines) = (new List<HostEntry>(), new List<Line>());
        foreach (var site in "ABC".Take(1 + r.Next(3)))
        {
            var pub = r.Next(3) != 0 ? $"{site - 'A' + 1}.1.1.1" : null;
            HostEntry? bastion = null;
            if (r.Next(4) != 0)
                hosts.Add(bastion = Host(r.Next(6) switch { 0 => site + "-gw", 1 or 2 => Ip, _ => site + "-bastion" }, Ip, r.Next(3) == 0 ? null : r.Next(6) == 0 ? $"{site - 'A' + 1}.1.1.77" : pub, null, site + "0"));
            var inTable = r.Next(3) != 0;
            if (inTable && r.Next(4) != 0)
                lines.Add(new Line(r.Next(4) switch { 0 => "", 1 => Ip, _ => site + "-bastion" }, Ip, r.Next(2) == 0 ? pub ?? "" : "", false, "", site + "t"));
            for (var k = 1; k <= 4; k++)
            {
                var (rdp, address) = (k >= 3 && r.Next(2) == 0, "10.0.0.2" + k);
                var name = r.Next(5) switch { 0 => "web" + k, _ => $"{site}-web{k}" };
                if (r.Next(2) == 0) hosts.Add(Host(r.Next(6) switch { 0 => $"{site}-old{k}", 1 => address, _ => name }, address, null, rdp || r.Next(4) == 0 ? null : bastion, site + "old" + k, rdp));
                if (!inTable || r.Next(3) == 0) continue;
                var spec = r.Next(8) switch { 0 or 1 or 2 => Ip, 3 => "ops@10.0.0.10:22", 4 => "", 5 => site + "-nowhere", _ => site + "-bastion" };
                lines.Add(new Line(r.Next(7) == 0 ? "" : name, address, "", rdp, spec, site + "new" + k));
            }
        }
        if (r.Next(3) == 0) hosts = hosts.OrderBy(_ => r.Next()).ToList();
        if (r.Next(3) == 0) lines = lines.OrderBy(_ => r.Next()).ToList();
        return new World(hosts, lines);
    }

    private static IEnumerable<World> Worlds(int seed, int count)
    {
        var r = new Random(seed);
        return Enumerable.Range(0, count).Select(_ => Make(r)).Where(w => w.Lines.Count > 0);
    }

    private static bool SameName(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static string Target(Line line) => line.Spec[(line.Spec.IndexOf('@') + 1)..].Replace(":22", "");

    /// <summary>표의 배스천 줄(b)과 목록의 배스천(h)이 같은 것이라고 할 수 없는가. conflict = 공인 IP 를 둘 다 알고 다른 것도 셈</summary>
    private static bool MaybeOther(Line b, HostEntry h, bool conflict)
    {
        if (b.Public.Length > 0 && h.HasPublicIp) return conflict && b.Public != h.PublicIp;
        return b.Public.Length > 0 != h.HasPublicIp && !(b.Named && SameName(b.Name, h.Label));
    }

    /// <summary>제품 코드와 따로, 적힌 것만으로 본 "이 줄의 점프 서버가 어느 지점의 것인지 모른다"</summary>
    private static bool IsDoubtful(World w, Line line, bool conflict)
    {
        if (line.Spec.Length == 0) return false;
        var bastions = w.Lines.Where(l => l.Address == Ip).ToList();
        var listed = w.Hosts.Where(h => h.Address == Ip).ToList();
        if (Target(line) == Ip) return bastions.Count == 0 || (listed.Count == 1 && bastions.Exists(b => MaybeOther(b, listed[0], conflict)));
        if (bastions.Find(b => SameName(b.Name, Target(line))) is { } named) return listed.Count == 1 && bastions.Count == 1 && MaybeOther(named, listed[0], conflict);
        return !listed.Exists(h => SameName(h.Label, Target(line)));
    }

    [Fact]
    public void 무작위_표_점프_서버의_지점을_모르는_줄은_이름이_확인되지_않은_호스트를_바꾸지_않고_기본으로_연결되지_않는다()
    {
        int doubtful = 0, clear = 0, linked = 0;
        foreach (var w in Worlds(19, 6000))
        {
            var plan = Plan(w.Hosts, w.Table);
            Assert.Equal(w.Lines.Count, plan.Rows.Count);
            for (var i = 0; i < w.Lines.Count; i++)
            {
                var (row, line) = (plan.Rows[i], w.Lines[i]);
                var changes = row.Update is { HasChange: true } && !(line.Named && SameName(row.Existing!.Label, line.Name));
                var links = row is { Status: ImportStatus.New, IsSelected: true, JumpLabel.Length: > 0 };
                if (IsDoubtful(w, line, conflict: true)) { doubtful++; Assert.False(changes, $"{line.Text}\n{row.DetailText}\n{w}"); }
                else if (changes) clear++;
                if (IsDoubtful(w, line, conflict: false)) Assert.False(links, $"{line.Text}\n{row.DetailText}\n{w}");
                else if (links) linked++;
                if (line.Rdp) Assert.Null(row.JumpTarget);
            }
        }
        Assert.True(doubtful > 2000 && clear > 300 && linked > 300, $"{doubtful} {clear} {linked}");   // 막히는 줄과 정상 갱신 · 연결이 모두 충분히 나왔는지
    }

    [Fact]
    public void 무작위_표_배스천의_이름을_지워도_막힌_갱신과_연결이_풀리지_않는다()
    {
        var blocked = 0;
        foreach (var w in Worlds(1902, 6000))
        {
            // 점프 서버를 이름으로 적은 줄은 이름을 지우면 뜻이 달라지므로 주소로 적은 줄만 있는 표로 본다
            var lines = w.Lines.Select(l => Target(l).Length == 0 || Target(l) == Ip ? l : l with { Spec = Ip }).ToList();
            var named = new World(w.Hosts.Select(h => { var c = h.Clone(); if (h.Address == Ip) c.Label = h.Username[0] + "-bastion"; return c; }).ToList(),
                lines.Select(l => l.Address == Ip ? l with { Name = l.User[0] + "-bastion" } : l).ToList());
            if (named.Hosts.Count(h => h.Address == Ip) > 1) continue;   // 목록에 배스천이 둘 이상이면 이름이 짝을 고른다
            foreach (var erased in new[] { "", Ip })
            {
                var bare = new World(named.Hosts.Select(h => { var c = h.Clone(); if (h.Address == Ip && erased.Length > 0) c.Label = Ip; return c; }).ToList(),
                    named.Lines.Select(l => l.Address == Ip ? l with { Name = erased } : l).ToList());
                var (a, b) = (Plan(named.Hosts, named.Table), Plan(bare.Hosts, bare.Table));
                for (var i = 0; i < lines.Count; i++)
                {
                    if (lines[i].Address == Ip) continue;
                    var (x, y) = (a.Rows[i], b.Rows[i]);
                    if (x is { Status: ImportStatus.Existing } && x.Message.Contains(Keep)) { blocked++; Assert.False(y.Update is { HasChange: true }, $"{lines[i].Text}\n{y.DetailText}\n{named}\n→\n{bare}"); }
                    // 공인 IP 가 목록과 다른 배스천 줄은 이름이 없으면 새 배스천으로 등록되고 그것에 연결된다 — 목록의 배스천에 연결되는 것만 본다
                    if (y.JumpRow is not { Status: ImportStatus.New, Source.PublicIp: not null } && (x is { Status: ImportStatus.New, IsSelected: false } || x.JumpAmbiguous))
                        Assert.False(y is { Status: ImportStatus.New, IsSelected: true, JumpLabel.Length: > 0 }, $"{lines[i].Text}\n{x.DetailText}\n{y.DetailText}\n{named}\n→\n{bare}");
                }
            }
        }
        Assert.True(blocked > 1000, blocked.ToString());
    }

    [Fact]
    public void 무작위_표_보인_갱신과_실제가_같고_같은_표를_다시_가져와도_꺼진_줄이_켜지지_않는다()
    {
        foreach (var w in Worlds(1903, 4000))
        {
            var list = Copy(w.Hosts);
            var plan = Plan(list, w.Table);
            var shown = plan.Rows.Where(r => r.IsSelected && r.Update is { HasChange: true }).Select(r => r.Existing!.Id).ToHashSet();
            var before = list.Select(h => (h.Id, h.Label, h.Username, h.JumpHostId)).ToList();
            Assert.Equal(shown.Count, ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), list, true).Updated);
            Assert.All(before.Zip(list), x => Assert.True(x.First.JumpHostId == x.Second.JumpHostId && (shown.Contains(x.First.Id) || (x.First.Label, x.First.Username) == (x.Second.Label, x.Second.Username)), w.ToString()));

            var hosts = Copy(w.Hosts);
            var first = Plan(hosts, w.Table);
            var off = first.Rows.Select(r => r is { Status: ImportStatus.New, IsSelected: false }).ToList();
            ImportMerge.Apply(first, first.Rows.Where(r => r.IsSelected).ToList(), hosts, false);
            var again = Plan(hosts, w.Table);
            for (var i = 0; i < off.Count; i++)
                Assert.False(off[i] && again.Rows[i] is { Status: ImportStatus.New, IsSelected: true }, $"{w.Lines[i].Text}\n{first.Rows[i].DetailText}\n{again.Rows[i].DetailText}\n{w}");
        }
    }
}
