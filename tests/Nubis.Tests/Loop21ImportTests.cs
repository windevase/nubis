using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프21 가져오기 회귀 테스트: 사설 IP 가 같고 포트만 다른 두 배스천 · 호스트명으로 적은 점프 서버의 포트 · 여러 곳인 점프 서버가 가리키는 배스천의 갱신 ·
/// 이름 없는 표를 다시 가져올 때의 중복 등록 (규칙은 ImportMerge.JumpPlan.cs 머리말)
/// </summary>
public class Loop21ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Head = "서버명|사설 IP|공인 IP|포트|종류|점프 서버|사용자", Ip = "10.0.0.10", Gw = "gw.corp.example.com";

    private static List<ImportedHost> Table(params string[] lines) =>
        TableImport.Parse(string.Join("\r\n", lines.Prepend(Head).Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts;

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Table(lines), hosts, D);

    private static HostEntry Host(string label, string address, string user, int port = 22, HostEntry? jump = null, string? pub = null) =>
        new() { Label = label, Address = address, PublicIp = pub, Port = port, Protocol = Protocol.Ssh, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string user) => plan.Rows.Single(r => r.Source.Username == user);

    /// <summary>기본으로 체크된 줄만 갱신을 켜고 등록한다. 미리보기에 보인 추가 · 갱신 수와 같아야 한다</summary>
    private static List<HostEntry> Apply(ImportPlan plan, List<HostEntry> hosts)
    {
        var picked = plan.Rows.Where(r => r.IsSelected).ToList();
        var result = ImportMerge.Apply(plan, picked, hosts, true);
        Assert.Equal((picked.Count(r => r.Status == ImportStatus.New), picked.Count(r => r.Update is { HasChange: true })), (result.Added, result.Updated));
        return hosts;
    }

    /// <summary>연결될 점프 서버의 사용자 (연결하지 않으면 null)</summary>
    private static string? Via(ImportRow row) => row.JumpLabel is { Length: > 0 } ? row.JumpRow?.Source.Username ?? row.JumpHost?.Username : null;

    // ───────── c-01: 사설 IP 가 같고 포트만 다른 두 배스천 ─────────

    private static List<HostEntry> TwoSites(string selWeb, string pusWeb, bool reversed)
    {
        var (sel, pus) = (Host("sel-bastion", Ip, "sb", 2222), Host("pus-bastion", Ip, "pb"));
        var hosts = new List<HostEntry> { sel, Host(selWeb, "10.0.0.21", "sel", jump: sel), pus, Host(pusWeb, "10.0.0.21", "pus", jump: pus) };
        if (reversed) hosts.Reverse();
        return hosts;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 포트만_다른_두_지점의_배스천을_한_표로_다시_가져와도_다른_지점의_서버를_바꾸지_않는다(bool reversed)   // 시나리오 A
    {
        var hosts = TwoSites("sel-web1", "pus-web1", reversed);
        Apply(Plan(hosts, $"sel-bastion|{Ip}||2222|||sb2", $"sel-web1|10.0.0.21||||{Ip}|s-new", $"pus-bastion|{Ip}|||||pb2", $"pus-web1|10.0.0.21||||{Ip}|p-new"), hosts);
        Assert.Equal(4, hosts.Count);
        Assert.Equal("s-new", hosts.Single(h => h.Label == "sel-web1").Username);
        Assert.NotEqual("s-new", hosts.Single(h => h.Label == "pus-web1").Username);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 포트를_적지_않은_점프_서버로_포트만_다른_지점의_이름이_같은_서버를_고르지_않는다(bool reversed)   // 시나리오 B
    {
        var hosts = TwoSites("web1", "web1", reversed);
        var plan = Plan(hosts, $"web1|10.0.0.21||||{Ip}|new");
        Assert.False(Assert.Single(plan.Rows).IsSelected);
        Assert.Contains("어느 것과 같은지 알 수 없습니다", plan.Rows[0].Message);
        Assert.DoesNotContain(Apply(plan, hosts), h => h.Username == "new");
        // 포트를 적으면 그 지점의 서버다
        Apply(Plan(hosts, $"web1|10.0.0.21||||{Ip}:2222|new"), hosts);
        Assert.Equal("sb", hosts.Single(h => h.Id == hosts.Single(x => x.Username == "new").JumpHostId).Username);
    }

    [Fact]
    public void 포트만_다른_배스천이_또_있으면_이름이_다른_서버를_갱신하지_않는다()
    {
        var hosts = TwoSites("sel-web1", "pus-web1", false);
        hosts.RemoveAt(1);   // 서울 서버는 아직 없음
        Apply(Plan(hosts, $"sel-web1|10.0.0.21||||{Ip}|new"), hosts);
        Assert.Equal("pus", hosts.Single(h => h.Label == "pus-web1").Username);
    }

    [Fact]
    public void 한_서버의_포트를_나눠_쓰는_한_지점의_표는_다시_가져와도_그대로다()
    {
        string[] lines = { $"gitlab|{Ip}||2222|||g", $"bastion|{Ip}|||||b", $"web|10.0.0.21||||{Ip}|w", $"|10.0.0.22||||{Ip}|n" };
        var hosts = Apply(Plan(new(), lines), new List<HostEntry>());
        Assert.All(new[] { "w", "n" }, u => Assert.Equal("b", hosts.Single(h => h.Id == hosts.Single(x => x.Username == u).JumpHostId).Username));
        Assert.All(Plan(hosts, lines).Rows, r => Assert.Equal(ImportStatus.Existing, r.Status));
        lines[2] = lines[2].Replace("|w", "|w2");
        Assert.Equal("w2", Apply(Plan(hosts, lines), hosts).Single(h => h.Label == "web").Username);
    }

    // ───────── c-02 · e-04: 이름 없는 표를 다시 가져오기 ─────────

    [Theory]
    [InlineData(Ip, "1.1.1.1", Ip)]                      // 앱에서 배스천의 주소를 공인 IP 로 고침
    [InlineData("1.1.1.1", Ip, "1.1.1.1")]               // 표에서 공인 IP 로 바꿈
    [InlineData("bas0.a.example.com", Ip, Ip)]           // 표에서 호스트명으로 바꿈 (e-04)
    public void 이름_없는_표의_배스천_주소가_바뀌면_있던_서버를_새_호스트로_체크하지_않는다(string written, string listed, string label)
    {
        var bastion = Host(label, listed, "b");
        var hosts = new List<HostEntry> { bastion, Host("10.0.0.21", "10.0.0.21", "o1", jump: bastion), Host("10.0.0.22", "10.0.0.22", "o2", jump: bastion) };
        var (lan, pub) = written.StartsWith("1.") ? ("", written) : (written, "");
        var plan = Plan(hosts, $"|{lan}|{pub}||||b", $"|10.0.0.21||||{written}|n1", $"|10.0.0.22||||{written}|n2", $"|10.0.0.23||||{written}|n3");
        foreach (var u in new[] { "n1", "n2" })
        {
            Assert.Equal((ImportStatus.New, false, true), (Row(plan, u).Status, Row(plan, u).IsSelected, Row(plan, u).NeedsCheck));
            Assert.Contains("둘 다 이름이 없습니다", Row(plan, u).Message);
            Assert.Equal("b", Via(Row(plan, u)));   // 다른 서버라서 고르면 적은 점프 서버로 연결한다
        }
        Assert.True(Row(plan, "n3").IsSelected);
        // MCP 의 기본 선택도 같다
        Assert.DoesNotContain(McpImport.SelectRows(plan.Rows, Array.Empty<string>(), false).Selected, r => r.Source.Username is "n1" or "n2");
        Assert.Single(Apply(plan, hosts), h => h.Address == "10.0.0.21");
    }

    [Fact]
    public void 표의_다른_줄과_맞은_호스트는_이름_없는_줄의_같은_서버로_보지_않는다()
    {
        var bastion = Host("gw1", "10.0.1.10", "g1");
        var hosts = new List<HostEntry> { bastion, Host("10.0.0.21", "10.0.0.21", "a", jump: bastion) };
        var plan = Plan(hosts, "gw1|10.0.1.10|||||g1", "gw2|10.0.2.10|||||g2", "|10.0.0.21||||gw1|a", "|10.0.0.21||||gw2|b");
        Assert.Equal(ImportStatus.Existing, Row(plan, "a").Status);
        Assert.True(Row(plan, "b").IsSelected, Row(plan, "b").Message);
    }

    // ───────── e-01 · j-01: 호스트명으로 적은 점프 서버의 포트 ─────────

    [Theory]
    [InlineData("", "", Gw + ":22", "p22")]
    [InlineData("", "", "ops@" + Gw + ":22", "p22")]
    [InlineData("", "", Gw, "p22")]
    [InlineData("", "", Gw + ":10022", "p10022")]
    [InlineData("", "bastion", Gw, "p22")]
    [InlineData("", "bastion", Gw + ":22", "p22")]
    [InlineData("db", "", Gw + ":10022", "p10022")]
    [InlineData(Gw, "bastion", "ops@GW.corp.example.com:22", "p22")]
    [InlineData("", "bastion", "bastion", "p22")]
    public void 호스트명으로_적은_점프_서버도_적은_포트의_서버다(string name10022, string name22, string spec, string expected)
    {
        string[] lines = { $"{name10022}|{Gw}||10022|||p10022", $"{name22}|{Gw}||22|||p22" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            var web = $"web|10.0.0.31||||{spec}|w";
            var row = Row(Plan(new(), order.Append(web).ToArray()), "w");
            Assert.True(row.IsSelected, row.Message);
            Assert.Equal(expected, Via(row));
            // 두 서버가 이미 목록에 있어도 같다
            Assert.Equal(expected, Via(Row(Plan(Apply(Plan(new(), order), new()), web), "w")));
        }
    }

    [Fact]
    public void 호스트명으로_적은_점프_서버의_포트가_없거나_여럿이면_비운다()
    {
        string[] lines = { $"|{Gw}||10022|||a", $"|{Gw}||10023|||b" };
        var row = Row(Plan(new(), lines.Append($"web|10.0.0.31||||{Gw}|w").ToArray()), "w");
        Assert.Contains("여러 곳에 있어 비워 둡니다", row.Message);
        Assert.Null(Via(row));
        row = Row(Plan(new(), lines[0], $"web|10.0.0.31||||{Gw}:22|w"), "w");
        Assert.Contains("찾지 못해 비워 둡니다", row.Message);
        Assert.Equal("a", Via(Row(Plan(new(), lines[0], $"web|10.0.0.31||||{Gw}|w"), "w")));
    }

    [Fact]
    public void 이름이_다른_서버의_호스트명이면_어느_것인지_몰라_비운다()
    {
        string[] lines = { $"{Gw}|10.0.0.9|||||a", $"|{Gw}|||||b" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            Assert.Null(Via(Row(Plan(new(), order.Append($"web|10.0.0.31||||{Gw}|w").ToArray()), "w")));
            Assert.Null(Via(Row(Plan(Apply(Plan(new(), order), new()), $"web|10.0.0.31||||{Gw}|w"), "w")));
        }
    }

    [Fact]
    public void 인벤토리와_ssh_config_의_호스트명_점프_서버도_적은_포트의_서버다()
    {
        string? Jump(List<ImportedHost> rows, string name)
        {
            var row = ImportMerge.Plan(rows, new List<HostEntry>(), D).Rows.Single(r => r.Source.Name == name);
            return row.JumpRow?.Source.Name;
        }
        var ansible = AnsibleInventoryImport.Parse($"{Gw} ansible_port=10022\nbastion ansible_host={Gw}\nweb ansible_host=10.0.0.31 ansible_ssh_common_args='-J ops@{Gw}:22'\n").Hosts;
        Assert.Equal("bastion", Jump(ansible, "web"));

        string Config(string jump) => $"Host {Gw}\n  Port 10022\nHost bastion\n  HostName {Gw}\nHost web\n  HostName 10.0.0.31\n  ProxyJump {jump}\n";
        Assert.Equal("bastion", Jump(SshConfigImport.Parse(Config($"ops@{Gw}:22")).Hosts, "web"));
        // 포트를 적지 않으면 OpenSSH 는 그 별칭의 Host 블록에 있는 Port 를 쓴다
        Assert.Equal(Gw, Jump(SshConfigImport.Parse(Config($"ops@{Gw}")).Hosts, "web"));
        Assert.Equal($"ops@{Gw}:10022", SshConfigImport.Parse(Config($"ops@{Gw}")).Hosts[2].JumpHost);
        Assert.Equal("bastion", SshConfigImport.Parse(Config("bastion")).Hosts[2].JumpHost);
    }

    [Fact]
    public void 호스트명과_포트로_점프_서버를_적은_이름_없는_서버를_다시_가져와도_이미_있음이다()   // e-01 의 번짐
    {
        string[] lines = { $"bas0|{Gw}||10022|||b0", $"|{Gw}||10023|||b1", $"|10.0.0.24||||{Gw}:10023|w" };
        var hosts = Apply(Plan(new(), lines), new List<HostEntry>());
        Assert.All(Plan(hosts, lines).Rows, r => Assert.Equal(ImportStatus.Existing, r.Status));
    }

    // ───────── e-02: 점프 서버가 여러 곳이어도 다른 지점의 배스천을 바꾸지 않는다 ─────────

    [Theory]
    [InlineData("B-bas", null)]                                // Z0
    [InlineData("B-bas", Ip + "||1.1.1.50||||a")]              // Z1: A 지점의 NAT 줄
    [InlineData("", Ip + "||1.1.1.50||||a")]                   // Z1n
    [InlineData("B-bas", "C-bas|" + Ip + "|3.3.3.50||||c")]    // Z2
    public void 점프_서버가_여러_곳이어도_다른_지점일_수_있는_배스천을_갱신하지_않는다(string name, string? other)
    {
        var lines = new[] { other, $"{name}|{Ip}|2.2.2.50||||b", $"B-web|10.0.0.23||||{Ip}|b3" }.OfType<string>().ToArray();
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
        {
            var a = Host("A-bas", Ip, "old");
            var hosts = new List<HostEntry> { a, Host("A-web1", "10.0.0.21", "a1", jump: a) };
            Apply(Plan(hosts, order), hosts);
            Assert.Equal(("A-bas", "old"), (a.Label, a.Username));
        }
        // 이름까지 같은 줄은 전처럼 갱신한다
        var own = new List<HostEntry> { Host("B-bas", Ip, "old") };
        if (name.Length > 0) Assert.Equal("b", Apply(Plan(own, lines), own)[0].Username);
    }

    [Fact]
    public void 포트만_다른_배스천이_있어_연결할_곳을_골랐어도_다른_배스천을_갱신하지_않는다()
    {
        var a = Host("A-bas", Ip, "old", 2222);
        var hosts = new List<HostEntry> { a };
        Apply(Plan(hosts, $"B-bas|{Ip}|2.2.2.50|2222|||b", $"C-bas|{Ip}|||||c", $"web|10.0.0.23||||{Ip}|w"), hosts);
        Assert.Equal(("A-bas", "old"), (a.Label, a.Username));
    }

    // ───────── e-03 · j-02 · c-03 · j-03 (low) ─────────

    [Theory]
    [InlineData(Ip, 22)]
    [InlineData("fd00::a", 22)]
    [InlineData(Ip, 10022)]
    [InlineData("1.1.1.1", 10022)]
    [InlineData(Gw, 10022)]
    public void 표에_다른_포트의_서버뿐이고_목록에_또_있으면_연결하되_체크를_끈다(string address, int listedPort)
    {
        var hosts = new List<HostEntry> { Host("bastion", address, "b", listedPort) };
        var plan = Plan(hosts, $"gitlab|{address}||2222|||g", $"db|10.0.0.31||||{address}|d");
        Assert.Equal((false, true, "g"), (Row(plan, "d").IsSelected, Row(plan, "d").JumpUnsure, Via(Row(plan, "d"))));
        Assert.Contains("포트를 적으면", Row(plan, "d").Message);
        // 포트를 적었거나 목록의 것이 표의 그 서버면 묻지 않는다
        Assert.True(Row(Plan(hosts, $"gitlab|{address}||2222|||g", $"db|10.0.0.31||||{(address.Contains(':') ? $"[{address}]" : address)}:2222|d"), "d").IsSelected);
        hosts[0].Port = 2222;
        hosts[0].Label = "gitlab";
        Assert.True(Row(Plan(hosts, $"gitlab|{address}||2222|||g", $"db|10.0.0.31||||{address}|d"), "d").IsSelected);
    }

    [Theory]
    [InlineData(Ip)]
    [InlineData("1.1.1.1")]
    public void 포트를_비운_배스천과_점프_서버는_같은_기본_포트를_쓴다(string address)   // c-03
    {
        string[] lines = { $"bastion|{address}|||||b", $"git|{address}||22|||g", $"web|10.0.0.21||||{address}|w" };
        foreach (var order in new[] { lines, lines.Reverse().ToArray() })
            Assert.Equal("b", Via(Row(ImportMerge.Plan(Table(order), new List<HostEntry>(), new ImportDefaults { SshPort = 2222, RdpPort = 3389 }), "w")));
    }

    [Fact]
    public void 점프_서버_칸에_자기_주소를_적은_줄은_가져올_때마다_늘어나지_않는다()   // j-03
    {
        string[] lines = { "|10.0.0.21||||10.0.0.21|w", "web2|10.0.0.22||||web2|w2" };
        var hosts = Apply(Plan(new(), lines), new List<HostEntry>());
        Assert.All(hosts, h => Assert.Null(h.JumpHostId));
        Assert.All(Plan(hosts, lines).Rows, r => Assert.Equal(ImportStatus.Existing, r.Status));
        Assert.Equal(2, Apply(Plan(hosts, lines), hosts).Count);
    }
}
