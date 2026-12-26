using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프4 가져오기 회귀 테스트: NAT 포트 표 판단은 표 전체로 · 공유 공인 IP 로 다른 지점 구별 · 두 단 머리글의 나머지 경우</summary>
public class Loop4ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, int port = 22) =>
        new() { Label = name, Address = address, PublicIp = publicIp, Port = port, Protocol = Protocol.Ssh };

    private static ImportResult Table(params string[] lines) => TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n");

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Table(lines).Hosts, hosts, D);

    private static (ImportPlan Plan, List<HostEntry> Hosts) Import(List<HostEntry> hosts, params string[] lines)
    {
        var plan = Plan(hosts, lines);
        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        return (plan, hosts);
    }

    /// <summary>"이름=접속 순서:포트"</summary>
    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={string.Join(">", SshExec.AddressOrder(h))}:{h.Port}").ToArray();

    private static string? JumpOf(List<HostEntry> hosts, string label) =>
        hosts.Find(h => h.Id == hosts.Single(x => x.Label == label).JumpHostId)?.Label;

    // ───────── e-01: 포트로 나눠 쓰는 공인 IP 인지는 표 전체로 ─────────

    [Theory]
    [InlineData("OS", "Linux", "Linux", "Windows Server 2019", "22,22,3389")]
    [InlineData("OS", "Windows", "Windows", "Linux", "3389,3389,22")]
    [InlineData("포트", "22", "22", "3389", "22,22,3389")]
    [InlineData("포트", "22", "22", "10022", "22,22,10022")]
    [InlineData("포트", "2201", "2202", "", "2201,2202,22")]          // 포트를 적지 않은 줄이 있으면 NAT 포트 표가 아니다
    public void 한_서버만_종류나_포트가_달라도_사설_IP_를_버리지_않는다(string column, string a, string b, string c, string ports)
    {
        string[] lines = { "서버명 | 공인 IP | 사설 IP | " + column, "a | 1.1.1.1 | 10.0.0.1 | " + a, "b | 1.1.1.1 | 10.0.0.2 | " + b, "c | 1.1.1.1 | 10.0.0.3 | " + c };
        var (plan, hosts) = Import(new List<HostEntry>(), lines);
        var p = ports.Split(',');
        Assert.Equal(new[] { "a=10.0.0.1:" + p[0], "b=10.0.0.2:" + p[1], "c=10.0.0.3:" + p[2] }, Show(hosts));
        Assert.All(plan.Rows, r => Assert.DoesNotContain("포트로 나눠", r.Message));
    }

    [Theory]
    [InlineData("OS", "Linux", "Windows")]
    [InlineData("포트", "22", "3389")]   // 기본 포트를 그대로 적은 표
    public void 기본_포트로만_갈린_두_서버는_사설_IP_로_등록한다(string column, string a, string b)
    {
        var (_, hosts) = Import(new List<HostEntry>(), "서버명 | 공인 IP | 사설 IP | " + column, "a | 1.1.1.1 | 10.0.0.1 | " + a, "b | 1.1.1.1 | 10.0.0.2 | " + b);
        Assert.Equal(new[] { "a=10.0.0.1:22", "b=10.0.0.2:3389" }, Show(hosts));
    }

    [Fact]
    public void 목록의_서버와_종류만_다른_줄도_사설_IP_를_버리지_않는다()
    {
        var (_, hosts) = Import(new List<HostEntry> { E("web01", "10.0.0.1", "1.1.1.1") }, "서버명 | 공인 IP | 사설 IP | OS", "win01 | 1.1.1.1 | 10.0.0.3 | Windows");
        Assert.Equal("win01=10.0.0.3:3389", Show(hosts)[1]);
    }

    [Fact]
    public void 줄마다_다른_포트를_적은_NAT_표는_그대로_공인_IP_와_포트로()
    {
        // 사설 IP 가 없는 줄(NAT 장비 자신)은 포트를 적지 않아도 된다
        var (_, hosts) = Import(new List<HostEntry>(), "서버명 | 공인 IP | 사설 IP | 포트", "gw | 1.1.1.1 |  | ", "a | 1.1.1.1 | 10.0.0.1 | 2201", "b | 1.1.1.1 | 10.0.0.2 | 2202");
        Assert.Equal(new[] { "gw=1.1.1.1:22", "a=1.1.1.1:2201", "b=1.1.1.1:2202" }, Show(hosts));
    }

    // ───────── e-02: 공유 공인 IP 로 어느 지점의 서버인지 구별 ─────────

    [Theory]
    [InlineData("이름 | 공인 IP | 사설 IP | 점프 서버", "2.2.2.2 | 10.0.0.1", "2.2.2.2 | 10.0.0.2", " | 10.0.0.3", "1.1.1.1")]
    [InlineData("이름 | 사설 IP | 공인 IP | 점프 서버", "10.0.0.1 | 2.2.2.2", "10.0.0.2 | 2.2.2.2", "10.0.0.3 | ", "1.1.1.1")]
    [InlineData("이름 | 공인 IP | 사설 IP | 점프 서버", "2.2.2.2 | 10.0.0.1", "2.2.2.2 | 10.0.0.2", " | 10.0.0.3", null)]   // 목록의 호스트가 어느 지점인지 모름
    public void 다른_지점의_점프_서버로_연결하지_않는다(string header, string bastion, string web, string db, string? listPublicIp)
    {
        string[] lines = { header, "b-bastion | " + bastion + " | ", "b-web | " + web + " | b-bastion", "b-db | " + db + " | b-bastion" };
        var (plan, hosts) = Import(new List<HostEntry> { E("a-bastion", "10.0.0.1", listPublicIp) }, lines);
        Assert.Equal(ImportStatus.New, plan.Rows[0].Status);
        Assert.Contains("a-bastion", plan.Rows[0].Message);
        Assert.Equal(new[] { "a-bastion", "b-bastion", "b-web", "b-db" }, hosts.Select(h => h.Label));
        Assert.Equal(("b-bastion", "b-bastion"), (JumpOf(hosts, "b-web"), JumpOf(hosts, "b-db")));
        Assert.All(hosts.Skip(1), h => Assert.DoesNotContain("2.2.2.2", SshExec.AddressOrder(h)));   // 구별에만 쓰고 접속에는 쓰지 않는다
        // 다시 가져와도 그대로
        Assert.Equal(new[] { "b-bastion", "b-web", "b-db" }, Plan(hosts, lines).Rows.Select(r => r.Existing?.Label));
    }

    [Fact]
    public void 이름이_같은_점프_서버도_지점이_다르면_새로_등록한다()
    {
        var hosts = new List<HostEntry> { E("bastion", "10.0.0.1", "1.1.1.1") };
        Import(hosts, "이름 | 공인 IP | 사설 IP | 점프 서버", "bastion | 2.2.2.2 | 10.0.0.1 | ", "b-web | 2.2.2.2 | 10.0.0.2 | bastion");
        Assert.Equal(3, hosts.Count);
        Assert.Equal(hosts[1].Id, hosts[2].JumpHostId);
    }

    [Fact]
    public void 다른_지점_표를_가져와도_목록의_이름을_바꾸지_않는다()
    {
        var hosts = new List<HostEntry> { E("a-web01", "192.168.0.10", "1.1.1.1"), E("aws-web02", "192.168.0.11", "1.1.1.2") };
        hosts[1].CloudProfileId = Guid.NewGuid();
        Import(hosts, "서버명 | 공인 IP | 사설 IP", "b-web01 | 2.2.2.2 | 192.168.0.10", "b-web02 | 2.2.2.2 | 192.168.0.11");
        Assert.Equal(new[] { "a-web01", "aws-web02", "b-web01", "b-web02" }, hosts.Select(h => h.Label));
    }

    [Theory]
    [InlineData("서버명 | 공인 IP | 사설 IP", "{0} | {1} | {2}")]
    [InlineData("서버명 | 사설 IP | 공인 IP", "{0} | {2} | {1}")]
    public void 한_표의_두_지점은_모두_등록하고_다시_가져와도_구별한다(string header, string row)
    {
        string Row(string n, string pub, string priv) => string.Format(row, n, pub, priv);
        string[] lines = { header, Row("a1", "1.1.1.1", "10.0.0.1"), Row("a2", "1.1.1.1", "10.0.0.2"), Row("b1", "2.2.2.2", "10.0.0.1"), Row("b2", "2.2.2.2", "10.0.0.2") };
        var (_, hosts) = Import(new List<HostEntry>(), lines);
        Assert.Equal(new[] { "a1", "a2", "b1", "b2" }, hosts.Select(h => h.Label));

        // 저장했다 읽고 앱에서 이름을 바꾼 뒤에도 자기 지점의 호스트와 맞는다 (순서를 바꾸거나 한 줄만 가져와도)
        hosts = JsonSerializer.Deserialize<List<HostEntry>>(JsonSerializer.Serialize(hosts))!;
        hosts.ForEach(h => h.Label = "내 " + h.Label);
        Assert.Equal(new[] { "내 b2", "내 b1", "내 a2", "내 a1" }, Plan(hosts, lines[0], lines[4], lines[3], lines[2], lines[1]).Rows.Select(r => r.Existing?.Label));
        Assert.Equal("내 b1", Plan(hosts, lines[0], lines[3]).Rows[0].Existing?.Label);

        // 셋째 지점은 어느 쪽과도 다르다
        Assert.All(Plan(hosts, header, Row("c1", "3.3.3.3", "10.0.0.1"), Row("c2", "3.3.3.3", "10.0.0.2")).Rows, r => Assert.Equal(ImportStatus.New, r.Status));

        // 주소를 바꾼 호스트에는 예전 지점 정보가 남지 않는다
        hosts[2].Address = "10.0.0.9";
        hosts[2].ResetDetectedOsOnTargetChange();
        Assert.Same(hosts[2], Plan(hosts, "서버명 | 사설 IP | 공인 IP", "x | 10.0.0.9 | 9.9.9.9").Rows[0].Existing);
    }

    [Fact]
    public void 점프_서버를_겹치는_이름이나_주소로_적으면_같은_지점의_것만_고른다()
    {
        var (plan, hosts) = Import(new List<HostEntry>(), "이름 | 공인 IP | 사설 IP | 점프 서버",
            "bastion | 1.1.1.1 | 10.0.0.1 | ", "a-web | 1.1.1.1 | 10.0.0.2 | 10.0.0.1",
            "bastion | 2.2.2.2 | 10.0.0.1 | ", "b-web | 2.2.2.2 | 10.0.0.2 | 10.0.0.1", "b-app | 2.2.2.2 | 10.0.0.4 | bastion",
            "x |  | 10.0.0.8 | 10.0.0.1", "y |  | 10.0.0.9 | bastion");
        Assert.Equal(new[] { null, hosts[0].Id, null, hosts[2].Id, hosts[2].Id, (Guid?)null, null }, hosts.Select(h => h.JumpHostId));
        Assert.All(plan.Rows.Skip(5), r => Assert.Contains("여러 곳", r.Message));

        // 목록에 등록된 뒤에 따로 가져온 줄도
        plan = Plan(hosts, "이름 | IP | 점프 서버", "z | 10.0.0.10 | 10.0.0.1");
        Assert.Null(plan.Rows[0].JumpText);
        Assert.Contains("여러 곳", plan.Rows[0].Message);
    }

    [Fact]
    public void 구별할_수_없는_목록의_호스트는_이름이_같을_때만_맞춘다()
    {
        string[] lines = { "서버명 | 사설 IP | 공인 IP", "web01 | 10.0.0.1 | 1.1.1.1", "web02 | 10.0.0.2 | 1.1.1.1" };
        var rows = Plan(new List<HostEntry> { E("web01", "10.0.0.1"), E("other", "10.0.0.2") }, lines).Rows;
        Assert.Equal(new[] { ImportStatus.Existing, ImportStatus.New }, rows.Select(r => r.Status));
        Assert.Contains("other", rows[1].Message);
    }

    // ───────── e-03: 두 단 머리글 ─────────

    [Theory]
    [InlineData("Name | IP |  | Account")]
    [InlineData("Server Name | IP Address |  | Login")]
    public void 영어_Internal_External_두_단_머리글(string upper)
    {
        var h = Assert.Single(Table(upper, " | Internal | External | ID", "web01 | 10.0.0.1 | 1.1.1.1 | root").Hosts);
        Assert.Equal(("web01", "10.0.0.1", "1.1.1.1", "root"), (h.Name, h.Address, h.PublicIp, h.Username));
    }

    [Theory]
    [InlineData("서버명 | IP |  | 계정", " | 사설 | 공인 | ID", true)]
    [InlineData("서버명 | IP |  | 계정", " | 사설 | 공인 | ID", false)]
    [InlineData("Name | IP |  | Account", " | Internal | External | ID", true)]
    public void 이어_붙인_둘째_표의_두_단_머리글(string upper, string lower, bool firstIsTwoTier)
    {
        var first = firstIsTwoTier ? new[] { upper, lower, "web01 | 10.0.0.1 | 1.1.1.1 | root" } : new[] { "서버명 | IP | 계정", "web01 | 10.0.0.1 | root" };
        var r = Table(first.Concat(new[] { upper, lower, "web02 | 10.0.0.2 | 1.1.1.2 | admin" }).ToArray());
        Assert.Equal(2, r.Hosts.Count);
        Assert.Equal(("web02", "10.0.0.2", "1.1.1.2", "admin"), (r.Hosts[1].Name, r.Hosts[1].Address, r.Hosts[1].PublicIp, r.Hosts[1].Username));
        Assert.Empty(r.Warnings);
    }
}
