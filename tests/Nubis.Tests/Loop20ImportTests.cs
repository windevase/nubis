using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프20 가져오기 회귀 테스트: 이름 · 주소 칸의 값을 한 곳(ImportMerge.Identity.cs)에서 분류한다 — IP 는 짝짓기에서도 이름이 아니고, 호스트명은 이름이고,
/// 이름으로 적힌 사설 IP 는 주소이고, 포트를 적지 않은 점프 서버는 22번이다. 무작위 표는 정답(어느 지점의 어느 서버인지)을 아는 여러 지점의 표를 만든다
/// </summary>
public class Loop20ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Keep = "갱신하지 않습니다", Several = "여러 곳에 있어 비워 둡니다", Head = "서버명|사설 IP|공인 IP|포트|종류|점프 서버|사용자", Ip = "10.0.0.10";

    private static List<ImportedHost> Table(params string[] lines) =>
        TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts;

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Table(lines.Prepend(Head).ToArray()), hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null, HostEntry? jump = null, string user = "", bool rdp = false, int port = 22, string? shared = null) =>
        new() { Label = label, Address = address, PublicIp = pub, SharedPublicIp = shared, Port = rdp ? 3389 : port, Protocol = rdp ? Protocol.Rdp : Protocol.Ssh, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string user) => plan.Rows.Single(r => r.Source.Username == user);

    /// <summary>기본으로 체크된 줄만 갱신을 켜고 등록한 목록 (원래 목록은 그대로)</summary>
    private static List<HostEntry> Apply(ImportPlan plan, List<HostEntry> hosts)
    {
        var before = hosts.Select(h => (Host: h, h.Label, h.Group, h.Username)).ToList();
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, true);
        var after = hosts.Select(h => h.Clone()).ToList();
        hosts.RemoveRange(before.Count, hosts.Count - before.Count);
        foreach (var (h, label, group, user) in before) (h.Label, h.Group, h.Username) = (label, group, user);
        return after;
    }

    private static string? Via(List<HostEntry> hosts, string user) =>
        hosts.Single(h => h.Username == user).JumpHostId is { } id ? hosts.Single(h => h.Id == id).Username : null;

    // ───────── a-01 · c-01 · e-03: 호스트명은 이름이다 ─────────

    [Theory]
    [InlineData("ssh")]
    [InlineData("ansible")]
    [InlineData("table")]
    [InlineData("noname")]   // 이름 칸이 비어 파서가 주소로 채운 줄
    public void 이름이_곧_호스트명인_서버는_점프_서버를_찾지_못해도_갱신한다(string format)
    {
        var hosts = new List<HostEntry> { Host("web1", "web1", user: "old"), Host("db1.corp.example.com", "db1.corp.example.com", user: "old") };
        var rows = format switch
        {
            "ssh" => SshConfigImport.Parse("Host web1 db1.corp.example.com\n  User new\n  ProxyJump ops@jump.example.com\n").Hosts,
            "ansible" => AnsibleInventoryImport.Parse("web1\nDB1.corp.example.com\n[all:vars]\nansible_user=new\nansible_ssh_common_args='-o ProxyJump=ops@jump.example.com'\n").Hosts,
            "table" => Table(Head, "web1|web1||||jump.example.com|new", " DB1.corp.example.com |db1.corp.example.com||||jump.example.com|new"),
            _ => Table(Head, "|web1||||jump.example.com|new", "|db1.corp.example.com||||jump.example.com|new"),
        };
        var plan = ImportMerge.Plan(rows, hosts, D);
        Assert.Equal(2, plan.Rows.Count);
        Assert.All(plan.Rows, r => { Assert.Equal(ImportStatus.Existing, r.Status); Assert.DoesNotContain(Keep, r.Message); Assert.DoesNotContain("이름이 없", r.Message); });
        Assert.All(Apply(plan, hosts), h => Assert.Equal("new", h.Username));
    }

    [Fact]
    public void 이름이_호스트명인_배스천은_목록이_공인_IP_를_알아도_같은_배스천이다()   // a-01 시나리오 2
    {
        var bastion = Host("bastion.corp.example.com", "bastion.corp.example.com", "1.1.1.1", user: "old");
        var hosts = new List<HostEntry> { bastion, Host("app1.corp.example.com", "app1.corp.example.com", jump: bastion, user: "old") };
        var plan = Plan(hosts, "bastion.corp.example.com|bastion.corp.example.com|||||b", "app1.corp.example.com|app1.corp.example.com||||bastion.corp.example.com|a1",
            "app2.corp.example.com|app2.corp.example.com||||bastion.corp.example.com|a2");
        Assert.All(plan.Rows, r => Assert.True(r.IsSelected, r.Message));
        var after = Apply(plan, hosts);
        Assert.Equal(new[] { "b", "a1", "a2" }, after.Select(h => h.Username));
        Assert.Equal("b", Via(after, "a2"));
    }

    [Fact]
    public void 붙여_둔_이름은_호스트명으로_덮지_않는다()
    {
        var hosts = new List<HostEntry> { Host("운영 웹", "web1.corp.example.com", user: "old") };
        var after = Apply(Plan(hosts, "|web1.corp.example.com|||||new"), hosts);
        Assert.Equal(("운영 웹", "new"), (after[0].Label, after[0].Username));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("10")]
    public void 숫자뿐인_이름은_IP_가_아니라_이름이다(string name)   // i-02 I18 · I19
    {
        var hosts = new List<HostEntry> { Host(name, "10.0.0.21", user: "old"), Host("0" + name, Ip, user: "bas") };
        Assert.Equal("new", Apply(Plan(hosts, $"{name}|10.0.0.21||||nowhere|new"), hosts)[0].Username);
        // 이름으로 적은 점프 서버라 사설 IP 로 적은 것처럼 의심하지 않는다
        hosts[1].Label = name + "0";
        var row = Row(Plan(hosts, $"web|10.0.0.31||||{name}0|w"), "w");
        Assert.True(row.IsSelected && !row.JumpUnsure, row.Message);
        Assert.NotNull(row.JumpHost);
    }

    // ───────── e-01: 짝짓기에서도 IP 는 이름이 아니다 ─────────

    [Theory]
    [InlineData("", "10.0.0.21")]
    [InlineData("10.0.0.21", "10.0.0.21")]
    public void 이름_없는_두_표의_공인_IP_가_다르면_같은_서버로_단정하지_않는다(string name, string label)
    {
        var hosts = new List<HostEntry> { Host(label, "10.0.0.21", "1.1.1.21", user: "a1") };
        var plan = Plan(hosts, $"{name}|10.0.0.21|2.2.2.21||||b1");
        var row = Assert.Single(plan.Rows);
        Assert.Equal((ImportStatus.New, false), (row.Status, row.IsSelected));
        Assert.Contains("둘 다 이름이 없습니다", row.Message);
        Assert.Equal("a1", Assert.Single(Apply(plan, hosts)).Username);
        // 공인 IP 까지 같으면 이름이 없어도 같은 서버다
        Assert.Equal("b1", Assert.Single(Apply(Plan(hosts, $"{name}|10.0.0.21|1.1.1.21||||b1"), hosts)).Username);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Ip)]
    public void 주소가_같은_호스트가_둘이면_라벨이_주소인_쪽을_고르지_않는다(string name)   // e-01 갈래 2 (서울 표 이름 없음 · 부산 이름 있음 · 인천 이름 없음)
    {
        var sel = Host(Ip, Ip, user: "s0");
        var pus = Host("pus-bastion", Ip, shared: "2.2.2.1", user: "p0");
        var hosts = new List<HostEntry> { sel, Host("10.0.0.11", "10.0.0.11", jump: sel, user: "s1"), pus, Host("pus-web1", "10.0.0.11", shared: "2.2.2.1", jump: pus, user: "p1") };
        var plan = Plan(hosts, $"{name}|{Ip}|||||i0", $"|10.0.0.11||||{Ip}|i1", $"|10.0.0.12||||{Ip}|i2");
        Assert.Contains("어느 것과 같은지 알 수 없습니다", Row(plan, "i0").Message);
        Assert.All(plan.Rows, r => Assert.False(r.IsSelected, r.NameText));
        Assert.Equal(new[] { "s0", "s1", "p0", "p1" }, Apply(plan, hosts).Select(h => h.Username));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 이름_없는_호스트는_주소가_같은_줄_가운데_이름_없는_줄이_차지한다(bool reversed)   // 짝짓기 단계 3
    {
        var hosts = new List<HostEntry> { Host("10.0.0.21", "10.0.0.21", user: "old") };
        string[] lines = { "gw1|10.0.1.10|||||g1", "gw2|10.0.2.10|||||g2", "web|10.0.0.21||||gw1|w", "|10.0.0.21||||gw2|n" };
        var plan = Plan(hosts, reversed ? lines.Reverse().ToArray() : lines);
        Assert.Same(hosts[0], Row(plan, "n").Existing);
        Assert.NotEqual(ImportStatus.Existing, Row(plan, "w").Status);
    }

    [Fact]
    public void 이름_없는_배스천이_목록의_여럿과_맞으면_그것을_거치는_서버는_이름이_같아도_갱신하지_않는다()
    {
        var hosts = new List<HostEntry> { Host(Ip, Ip, user: "s"), Host("pus-bastion", Ip, user: "p"), Host("web1", "10.0.0.21", user: "old") };
        string[] lines = { $"|{Ip}|1.1.1.9||||b", $"web1|10.0.0.21||||{Ip}|w" };
        Assert.Equal(new[] { "s", "p", "old" }, Apply(Plan(hosts, lines), hosts).Take(3).Select(h => h.Username));
    }

    // ───────── e-02: 포트를 적지 않은 점프 서버는 22번이다 ─────────

    [Theory]
    [InlineData("1.1.1.1", "", "1.1.1.1")]
    [InlineData("1.1.1.1", "", "ops@1.1.1.1")]
    [InlineData(Ip, "", Ip)]
    [InlineData("nat.example.com", "", "ops@NAT.example.com")]
    public void 포트를_적지_않은_점프_서버는_첫_줄이_아니라_22번_서버다(string address, string pub, string spec)
    {
        var lines = new[] { $"web1|{address}|{pub}|10022|SSH||w", $"bastion|{address}|{pub}|22|SSH||b", $"db1|10.0.0.31||22|SSH|{spec}|d" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            var hosts = new List<HostEntry>();
            Assert.Equal("b", Via(Apply(Plan(hosts, order), hosts), "d"));
        }
        // 두 서버가 이미 목록에 있어도 같다 (사설 IP 로 적은 점프 서버를 목록에서만 찾으면 체크를 끈다)
        var listed = new List<HostEntry> { Host("web1", address, user: "w", port: 10022), Host("bastion", address, user: "b") };
        Assert.Equal("b", Row(Plan(listed, lines[2]), "d").JumpHost?.Username);
        // 포트를 적으면 그 포트다
        Assert.Equal("w", Via(Apply(Plan(new(), lines[0], lines[1], $"db1|10.0.0.31||22|SSH|{spec}:10022|d"), new()), "d"));
    }

    [Fact]
    public void ssh_config_의_ProxyJump_도_포트가_없으면_22번이다()
    {
        var rows = SshConfigImport.Parse("Host web1\n  HostName 1.1.1.1\n  Port 10022\n  User w\nHost bastion\n  HostName 1.1.1.1\n  User b\nHost db1\n  HostName 10.0.0.31\n  User d\n  ProxyJump ops@1.1.1.1\n").Hosts;
        Assert.Equal("b", Via(Apply(ImportMerge.Plan(rows, new List<HostEntry>(), D), new()), "d"));
    }

    [Fact]
    public void 기본_포트의_서버가_없고_포트가_다른_서버가_여럿이면_비운다()
    {
        string[] lines = { "web1|1.1.1.1||10022|SSH||w1", "web2|1.1.1.1||10023|SSH||w2", "db1|10.0.0.31||22|SSH|1.1.1.1|d" };
        Assert.Contains(Several, Row(Plan(new(), lines), "d").Message);
        Assert.Equal("", Row(Plan(new(), lines), "d").JumpLabel);
        // 하나뿐이면 그 서버다
        Assert.Equal("w1", Via(Apply(Plan(new(), lines[0], lines[2]), new()), "d"));
        // 표에는 다른 포트만 있고 목록에 22번이 있으면 목록의 것이다 (공인 IP · 호스트명)
        var hosts = new List<HostEntry> { Host("bastion", "1.1.1.1", user: "b") };
        Assert.Equal("b", Row(Plan(hosts, lines), "d").JumpHost?.Username);
        // 설정의 기본 포트도 기본 포트다
        var plan = ImportMerge.Plan(Table(lines.Prepend(Head).ToArray()), new List<HostEntry>(), new ImportDefaults { SshPort = 10023, RdpPort = 3389 });
        Assert.Equal("w2", Via(Apply(plan, new()), "d"));
    }

    // ───────── j-01: 이름으로 적힌 사설 IP ─────────

    [Fact]
    public void 이름이_사설_IP_인_NAT_배스천과_그_사설_IP_의_다른_지점_배스천은_여러_곳이다()   // R1
    {
        string[] lines = { $"A-bastion|{Ip}|1.1.1.1||||a", $"A-web1|10.0.0.21||||{Ip}|a1", $"{Ip}||1.1.2.1||||b", $"B-web1|10.0.0.31||||{Ip}|b1" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            var plan = Plan(new(), order);
            foreach (var u in new[] { "a1", "b1" }) { Assert.Contains(Several, Row(plan, u).Message); Assert.Equal("", Row(plan, u).JumpLabel); }
        }
        // 목록에 B 의 NAT 배스천과 그것을 거치는 서버가 있어도 같다 (R2)
        var nat = Host(Ip, "1.1.2.1", user: "b");
        var hosts = new List<HostEntry> { nat, Host("B-web1", "10.0.0.31", jump: nat, user: "b1") };
        Assert.Equal("", Row(Plan(hosts, lines[0], lines[1], lines[2], $"B-web3|10.0.0.33||||{Ip}|b3"), "b3").JumpLabel);
        // 이름을 적으면 그 배스천이다
        Assert.Equal("a", Via(Apply(Plan(new(), lines.Select(l => l.Replace($"||||{Ip}|a1", "||||A-bastion|a1")).ToArray()), new()), "a1"));
    }

    [Fact]
    public void 이름이_사설_IP_인_NAT_배스천의_서버로_다른_지점의_서버를_바꾸지_않는다()   // S1
    {
        var gw = Host("B-gw", Ip, "1.1.2.1", user: "b");
        var hosts = new List<HostEntry> { gw, Host("B-web1", "10.0.0.21", jump: gw, user: "eb1") };
        string[] lines = { $"{Ip}||1.1.1.1||||a", $"A-web1|10.0.0.21||||{Ip}|a1", $"B-gw|{Ip}|1.1.2.1||||b" };
        var plan = Plan(hosts, lines);
        // MCP 의 기본 선택도 창과 같다
        Assert.Equal(plan.Rows.Where(r => r.IsSelected && r.Status == ImportStatus.New), McpImport.SelectRows(plan.Rows, Array.Empty<string>(), false).Selected);
        var web = Apply(plan, hosts).Single(h => h.Address == "10.0.0.21");
        Assert.Equal(("B-web1", "eb1"), (web.Label, web.Username));
        // A 의 표만 가져오면 자기 배스천으로 연결된 새 서버다
        Assert.Equal("a", Via(Apply(Plan(hosts, lines[0], lines[1]), hosts), "a1"));
    }

    // ───────── c-02 · e-04 · e-05 · e-06 ─────────

    [Theory]
    [InlineData("nat.example.com")]
    [InlineData("1.1.1.1")]          // i-02 I23
    public void 배스천과_포트만_다른_서버는_다른_지점의_배스천이_아니다(string address)
    {
        var hosts = new List<HostEntry> { Host("bastion", address), Host("other", address, port: 2201), Host("web-old", "10.0.0.21", user: "old") };
        Assert.Equal("web-new", Apply(Plan(hosts, $"bastion|{address}|||||b", "web-new|10.0.0.21||||bastion|w"), hosts)[2].Label);
    }

    [Fact]
    public void RDP_호스트는_다른_지점의_배스천으로_세지_않는다()   // i-02 I24
    {
        var hosts = new List<HostEntry> { Host("bastion", Ip), Host("win", Ip, rdp: true), Host("web-old", "10.0.0.21", user: "old") };
        string[] lines = { $"bastion|{Ip}|||||b", "web-new|10.0.0.21||||bastion|w" };
        Assert.Equal("web-new", Apply(Plan(hosts, lines), hosts)[2].Label);
        // SSH 배스천이 둘이면 어느 지점의 서버인지 모른다
        hosts[1] = Host("other", Ip);
        Assert.Equal("web-old", Apply(Plan(hosts, lines), hosts)[2].Label);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 주소가_같은_배스천이_목록에_둘이면_목록_순서로_서버를_고르지_않는다(bool reversed)   // e-04
    {
        var (a, b) = (Host("bastion-a", Ip), Host("bastion-b", Ip, "2.2.2.9"));
        var hosts = new List<HostEntry> { a, Host("web1", "10.0.0.21", jump: a, user: "la"), b, Host("web1", "10.0.0.21", jump: b, user: "lb") };
        if (reversed) hosts.Reverse();
        var plan = Plan(hosts, $"web1|10.0.0.21||||{Ip}|x");
        Assert.False(Assert.Single(plan.Rows).IsSelected);
        Assert.Equal(new[] { "la", "lb" }, Apply(plan, hosts).Where(h => h.Label == "web1").Select(h => h.Username).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 같은_서버를_두_줄에_적으면_판정이_줄_순서에_달려_있지_않다(bool reversed)   // e-05
    {
        var hosts = new List<HostEntry> { Host("sel-web1", "10.0.0.11", user: "s1") };
        string[] lines = { "pus-web1|10.0.0.11|||||p1", "pus-web1|10.0.0.11||||gw-pus|p1" };
        var after = Apply(Plan(hosts, reversed ? lines.Reverse().ToArray() : lines), hosts);
        Assert.Equal(("sel-web1", "s1"), (Assert.Single(after).Label, after[0].Username));
        // 점프 서버를 적지 않은 표는 전처럼 갱신한다
        Assert.Equal("pus-web1", Apply(Plan(hosts, lines[0], lines[0]), hosts)[0].Label);
    }

    [Fact]
    public void IPv6_는_표기가_달라도_같은_주소다()   // e-06
    {
        var hosts = new List<HostEntry> { Host("gw", "fd00::a", user: "g"), Host("web", "FD00:0:0:0:0:0:0:15", user: "w") };
        var plan = Plan(hosts, "gw|FD00:0:0:0:0:0:0:a|||||g", "web|fd00::15|||||w", "db|fd00::16||||[FD00:0:0:0:0:0:0:A]:22|d");
        Assert.Equal(new[] { ImportStatus.Existing, ImportStatus.Existing, ImportStatus.New }, plan.Rows.Select(r => r.Status));
        Assert.Equal("g", Via(Apply(plan, hosts), "d"));
        Assert.Same(hosts[1], ImportMerge.FindExisting(hosts, Protocol.Ssh, "fd00:0::15", 22));
    }

    // ───────── i-02: 시험이 없던 갈래 ─────────

    [Fact]
    public void 모르는_점프_서버는_여러_단계를_따라_전해진다()   // I29: web-new → gw2 → gw1 → 찾지 못함
    {
        var hosts = new List<HostEntry> { Host("gw1-old", "10.0.0.12"), Host("gw2-old", "10.0.0.13"), Host("web-old", "10.0.0.21") };
        string[] lines = { "web-new|10.0.0.21||||gw2|w", "gw2|10.0.0.13||||gw1|g2", "gw1|10.0.0.12||||nowhere|g1" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
            Assert.Equal(new[] { "gw1-old", "gw2-old", "web-old" }, Apply(Plan(hosts, order), hosts).Select(h => h.Label));
        // 끝의 점프 서버를 적지 않으면 모두 갱신한다
        lines[2] = "gw1|10.0.0.12|||||g1";
        Assert.Equal(new[] { "gw1", "gw2", "web-new" }, Apply(Plan(hosts, lines), hosts).Select(h => h.Label));
    }

    [Fact]
    public void 이름이_주소인_배스천들은_이름이_같은_배스천이_아니다()   // I26
    {
        var hosts = new List<HostEntry> { Host(Ip, Ip), Host(Ip, Ip, port: 2222), Host("web-old", "10.0.0.21") };
        Assert.Equal("web-old", Apply(Plan(hosts, $"|{Ip}|||||b", $"web-new|10.0.0.21||||{Ip}|w"), hosts)[2].Label);
        // 이름이 같으면 같은 배스천을 다른 포트로 한 번 더 등록한 것이다
        hosts[0].Label = hosts[1].Label = "bastion";
        Assert.Equal("web-new", Apply(Plan(hosts, $"bastion|{Ip}|||||b", "web-new|10.0.0.21||||bastion|w"), hosts)[2].Label);
    }

    [Fact]
    public void 라벨이_자기_IP_인_호스트를_포트가_다른_점프_서버로_찾지_않는다()   // I3b
    {
        var hosts = new List<HostEntry> { Host(Ip, Ip, user: "b") };
        Assert.Equal("", Row(Plan(hosts, $"web|10.0.0.21||||{Ip}:2222|w"), "w").JumpLabel);
    }

    // ───────── 무작위 표: 정답을 아는 여러 지점 ─────────

    private sealed class Server
    {
        public string Id = "", Name = "", Lan = "", Pub = "", Via = "", RowName = "", RowLan = "", RowPub = "", Spec = "";
        public int Port = 22;
        public bool Bastion, Rdp, NoLan;
        public string Line => $"{RowName}|{RowLan}|{RowPub}|{(Port == 22 || Rdp ? "" : Port)}|{(Rdp ? "RDP" : "SSH")}|{Spec}|{Id}";
    }

    private sealed record World(List<HostEntry> Hosts, List<Server> Rows)
    {
        public string[] Lines => Rows.Select(r => r.Line).ToArray();
    }

    private static T Pick<T>(Random r, params T[] of) => of[r.Next(of.Length)];

    /// <summary>사설 IP 가 겹치는 지점 1~3곳. 배스천 1~2대(두 단계 점프 포함) · 이름 빈 칸/IP/대소문자·공백 · NAT(공인 IP 하나를 외부 포트로 나눠 씀) · 목록의 라벨이 주소 · 공인 IP 만 아는 호스트 · IPv6 · RDP</summary>
    private static World Make(Random r)
    {
        var (hosts, rows, v6, prefix) = (new List<HostEntry>(), new List<Server>(), r.Next(8) == 0, r.Next(5) != 0);
        var (naming, addressing) = (Pick(r, "name", "blank", "ip", "mix"), Pick(r, "lan", "both", "pub"));
        string Lan(int k) => v6 ? $"fd00::{k:x}" : $"10.0.0.{k}";
        foreach (var x in Enumerable.Range(1, 1 + r.Next(3)))
        {
            var (site, nat, bastions) = ((char)('A' + x - 1), r.Next(2) == 0, 1 + r.Next(4) / 3);
            var here = Enumerable.Range(0, bastions + 3).Select(i => new Server
            {
                Id = $"{site}{i}", Bastion = i < bastions, Name = (prefix ? site + "-" : "") + (i < bastions ? "bastion" : "web") + i, Lan = Lan((i < bastions ? 10 : 20) + i),
                Pub = i < bastions || r.Next(3) == 0 ? v6 ? $"2001:4860:{x}::{(nat ? 1 : 50 + i)}" : $"{x}.{x}.{x}.{(nat ? 1 : 50 + i)}" : "", Port = nat && r.Next(i == 0 ? 3 : 2) == 0 ? 10022 + i : 22, Rdp = i >= bastions && r.Next(5) == 0,
            }).ToList();
            foreach (var s in here.Where(s => !s.Bastion || (s != here[0] && r.Next(3) == 0))) s.Via = s.Bastion ? here[0].Id : here[r.Next(bastions)].Id;
            foreach (var s in here.Where(_ => r.Next(3) != 0))
            {
                var pubOnly = s is { Bastion: true, Rdp: false } && r.Next(4) == 0;
                var jump = s.Rdp ? null : hosts.Find(h => h.Username == s.Via + "-old");
                hosts.Add(Host(r.Next(3) == 0 ? s.Lan : s.Name, pubOnly ? s.Pub : s.Lan, !pubOnly && !nat && r.Next(2) == 0 && s.Pub.Length > 0 ? s.Pub : null, jump, s.Id + "-old", s.Rdp, s.Port, !pubOnly && nat && r.Next(2) == 0 && s.Pub.Length > 0 ? s.Pub : null));
            }
            foreach (var s in here)
            {
                s.NoLan = s.Bastion && addressing == "pub";
                (s.RowLan, s.RowPub) = (s.NoLan ? "" : s.Lan, s.NoLan || addressing == "both" ? s.Pub : "");
                s.RowName = (naming == "mix" ? Pick(r, "name", "blank", "ip", "case") : naming) switch { "blank" => "", "ip" => s.Lan, "case" => $" {s.Name.ToUpperInvariant()} ", _ => s.Name };
                var via = here.Find(b => b.Id == s.Via);
                if (via != null) s.Spec = Pick(r, via.Lan, via.Lan, via.Name, via.Pub);
            }
            rows.AddRange(here.Where(_ => r.Next(6) != 0));
        }
        return new World(hosts, r.Next(3) == 0 ? rows.OrderBy(_ => r.Next()).ToList() : rows);
    }

    private static IEnumerable<World> Worlds(int seed, int count)
    {
        var r = new Random(seed);
        for (var i = 0; i < count; i++) yield return Make(r);
    }

    private static string Show(World w) => string.Join("\n", w.Hosts.Select(h => $"+ {h.Label} {h.Address} {h.PublicIp}{h.SharedPublicIp} :{h.Port} {h.Username} via {w.Hosts.Find(x => x.Id == h.JumpHostId)?.Username}").Concat(w.Lines));

    /// <summary>줄마다의 판정: 상태 · 기본 체크 · 갱신 여부 · 짝지은 호스트 · 연결될 점프 서버 (이름을 어떻게 적었는지는 빼고)</summary>
    private static string[] Verdicts(ImportPlan plan) => plan.Rows.Select(r =>
        $"{r.Source.Username} {r.Status} {(r.IsSelected ? "v" : "-")} {r.Update is { } u && (u.OldUsername != u.NewUsername)} {r.Existing?.Username} → {(r.JumpLabel is null ? "" : r.JumpRow?.Source.Username ?? r.JumpHost?.Username)}").ToArray();

    private static void SameVerdicts(World w, string[] before, string[] lines) =>
        Assert.True(before.SequenceEqual(Verdicts(Plan(w.Hosts, lines))), Show(w) + "\n---\n" + string.Join("\n", lines) + "\n" + string.Join("\n", before.Zip(Verdicts(Plan(w.Hosts, lines)), (a, b) => a == b ? a : a + "   ≠   " + b)));

    [Fact]
    public void 무작위_표_같은_뜻의_다른_표기는_판정이_같다()
    {
        foreach (var w in Worlds(2001, 1500))
        {
            var before = Verdicts(Plan(w.Hosts, w.Lines));
            string Name(Server s) => s.RowName.Trim() is var n && s.NoLan ? n : n.Length == 0 ? s.Lan : n == s.Lan ? "" : n;   // 빈 이름 ↔ 자기 IP
            SameVerdicts(w, before, w.Rows.Select(s => s.Line.Replace(s.RowName + "|" + s.RowLan, Name(s) + "|" + s.RowLan)).ToArray());
            string Long(string a) => a.Replace("fd00::", "FD00:0:0:0:0:0:0:");
            SameVerdicts(w, before, w.Rows.Select(s => $"{s.RowName.ToUpperInvariant()}|{Long(s.RowLan)}|{s.RowPub}|{(s.Port == 22 || s.Rdp ? "" : s.Port)}|{(s.Rdp ? "RDP" : "SSH")}|{(s.Spec.Length == 0 ? "" : "ops@" + Long(s.Spec))}|{s.Id}").ToArray());
        }
    }

    [Fact]
    public void 무작위_표_포트를_적지_않은_점프_서버는_22번_서버가_있으면_그것이고_여러_지점의_것이면_연결하지_않는다()
    {
        var (standard, several) = (0, 0);
        foreach (var w in Worlds(2002, 4000))
        {
            var plan = Plan(w.Hosts, w.Lines);
            var ssh = w.Rows.Where(s => !s.Rdp).ToList();
            foreach (var row in plan.Rows.Where(r => r is { Status: ImportStatus.New, JumpLabel.Length: > 0 }))
            {
                var spec = w.Rows.First(s => s.Id == row.Source.Username).Spec;
                var target = row.JumpRow is { } j ? ssh.First(s => s.Id == j.Source.Username) : null;
                if (target is { NoLan: true, Port: not 22 } && spec == target.Pub)
                {
                    standard++;
                    Assert.False(ssh.Exists(s => s.NoLan && s.Pub == spec && s.Port == 22) || w.Hosts.Exists(h => h.Address == spec && h is { Port: 22, Protocol: Protocol.Ssh }), Show(w) + "\n" + row.NameText);
                }
                // 표의 배스천 둘이 이 사설 IP 를 쓰고(이름으로 적은 것 포함) 공인 IP 가 어긋나면, 지점을 모르는 줄은 연결하지 않는다
                var sites = ssh.Where(s => s.Bastion && s.RowPub.Length > 0 && (s.RowLan == spec || (s.NoLan && s.RowName == spec))).Select(s => s.RowPub).Distinct().Count();
                if (sites > 1 && w.Rows.First(s => s.Id == row.Source.Username).RowPub.Length == 0) Assert.Fail(Show(w) + "\n" + row.NameText + " " + row.Source.Username + " → " + row.JumpLabel + " | " + row.DetailText);
            }
            several += plan.Rows.Count(r => r.Message.Contains(Several));
        }
        Assert.True(standard > 20 && several > 500, $"{standard} {several}");
    }

    [Fact]
    public void 무작위_표_이름을_모르는_줄은_공인_IP_가_다른_호스트를_바꾸지_않는다()
    {
        var seen = 0;
        foreach (var w in Worlds(2003, 3000))
        {
            var plan = Plan(w.Hosts, w.Lines);
            foreach (var r in plan.Rows.Where(r => r.Existing is { PublicIp: not null }))
            {
                var s = w.Rows.First(x => x.Id == r.Source.Username);
                if (s.RowPub.Length == 0 || (s.RowName.Length > 0 && s.RowName != s.Lan)) continue;
                seen++;
                Assert.True(r.Existing!.PublicIp == s.RowPub, Show(w) + "\n" + r.NameText);
            }
            // 미리보기에 보인 갱신 · 연결이 실제와 같다
            var picked = plan.Rows.Where(r => r.IsSelected).ToList();
            var after = w.Hosts;
            Assert.Equal(picked.Count(r => r.Update is { HasChange: true }), ImportMerge.Apply(plan, picked, after, true).Updated);
            foreach (var r in picked.Where(r => r.Status == ImportStatus.New && !r.LosesJump(picked.ToHashSet())))
                Assert.True((r.JumpLabel is { Length: > 0 }) == (after.FindLast(h => h.Username == r.Source.Username)!.JumpHostId != null), Show(w) + "\n" + r.NameText);
        }
        Assert.True(seen > 100, seen.ToString());
    }
}
