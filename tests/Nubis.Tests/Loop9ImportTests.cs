using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프9 가져오기 회귀 테스트: NAT 표의 사설 IP 로 적은 점프 서버 · 내부 포트로 정하는 종류 · 내부 포트로 이미 등록된 서버 · 병합된 공인 IP 칸</summary>
public class Loop9ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, int port = 22, string? shared = null) =>
        new() { Label = name, Address = address, PublicIp = publicIp, SharedPublicIp = shared, Port = port, Protocol = Protocol.Ssh };

    private static ImportPlan Import(List<HostEntry> hosts, params string[] lines) => Import(hosts, out _, lines);

    private static ImportPlan Import(List<HostEntry> hosts, out List<string> warnings, params string[] lines)
    {
        var parsed = TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n");
        warnings = parsed.Warnings;
        var plan = ImportMerge.Plan(parsed.Hosts, hosts, D);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, updateExisting: true);
        return plan;
    }

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}={h.EffectiveAddress}:{h.Port} {h.Protocol}").ToArray();
    private static string? Jump(List<HostEntry> hosts, string name) => hosts.Find(h => h.Id == hosts.Single(x => x.Label == name).JumpHostId)?.Label;

    // ───────── e-01 ─────────

    [Theory]
    [InlineData("외부 포트", "1.1.1.9", "")]
    [InlineData("외부 포트", null, "")]
    [InlineData("포트", "1.1.1.9", "10122")]
    public void NAT_표의_배스천을_사설_IP_로_적어도_다른_지점으로_가지_않는다(string column, string? seoulPublic, string webPort)
    {
        var hosts = new List<HostEntry> { E("sel-bastion", "10.0.0.10", seoulPublic) };
        Import(hosts, $"서버명 | 공인 IP | {column} | 사설 IP | 점프 서버", "pus-bastion | 2.2.2.2 | 10022 | 10.0.0.10 | ",
            $"pus-web01 | 2.2.2.2 | {webPort} | 10.0.0.1 | 10.0.0.10", "pus-web02 | 2.2.2.2 | 10222 | 10.0.0.2 | 10.0.0.10:22");
        Assert.Equal("pus-bastion", Jump(hosts, "pus-web01"));
        Assert.Equal("pus-bastion", Jump(hosts, "pus-web02"));
    }

    [Fact]
    public void 한_표의_두_지점은_각자의_배스천에_연결하고_지점을_모르면_비운다()
    {
        var hosts = new List<HostEntry> { E("etc-bastion", "10.0.0.10", "3.3.3.9") };
        var plan = Import(hosts, "서버명 | 공인 IP | 외부 포트 | 사설 IP | 점프 서버", "sel-bastion | 1.1.1.1 |  | 10.0.0.10 | ", "sel-web | 1.1.1.1 |  | 10.0.0.1 | 10.0.0.10",
            "pus-bastion | 2.2.2.2 | 10022 | 10.0.0.10 | ", "pus-web | 2.2.2.2 |  | 10.0.0.1 | 10.0.0.10", "web09 |  |  | 10.0.0.9 | 10.0.0.10");
        Assert.Equal("sel-bastion", Jump(hosts, "sel-web"));
        Assert.Equal("pus-bastion", Jump(hosts, "pus-web"));
        Assert.Null(Jump(hosts, "web09"));
        Assert.Contains("여러 곳", plan.Rows[4].Message);
    }

    // ───────── e-02 ─────────

    [Theory]
    [InlineData("서버명 | 공인 IP | 사설 IP | 내부 포트 | 외부 포트", false)]
    [InlineData("서버명 | 공인 IP | 사설 IP | RDP 포트 | 외부 포트", false)]
    [InlineData("서버명 | 공인 IP | 외부 포트 | 사설 IP | 내부 포트", true)]
    public void 종류는_외부_포트가_아니라_내부_포트로_추측한다(string header, bool outerFirst)
    {
        string Row(string name, string ip, string inner, string outer) => outerFirst ? $"{name} | 1.1.1.1 | {outer} | {ip} | {inner}" : $"{name} | 1.1.1.1 | {ip} | {inner} | {outer}";
        var hosts = new List<HostEntry>();
        Import(hosts, header, Row("win01", "10.0.0.1", "3389", "13389"), Row("lnx01", "10.0.0.2", "22", "33890"), Row("lnx02", "10.0.0.3", "2022", "3389"));
        Assert.Equal(new[] { "win01=1.1.1.1:13389 Rdp", "lnx01=1.1.1.1:33890 Ssh", "lnx02=1.1.1.1:3389 Ssh" }, Show(hosts));
    }

    // ───────── e-03 ─────────

    [Theory]
    [InlineData("서버명 | 공인 IP | 사설 IP | 내부 포트 | 외부 포트", null)]
    [InlineData("서버명 | 공인 IP | 사설 IP | 내부 포트 | 외부 포트", "1.1.1.1")]
    public void 사설_IP_와_내부_포트로_등록된_서버는_외부_포트로_또_등록하지_않는다(string header, string? shared)
    {
        var hosts = new List<HostEntry> { E("web01", "10.0.0.1", shared: shared), E("web02", "10.0.0.2", port: 2222, shared: shared) };
        var plan = Import(hosts, header, "web01 | 1.1.1.1 | 10.0.0.1 | 22 | 10122", "web02 | 1.1.1.1 | 10.0.0.2 | 2222 | 10222", "web03 | 1.1.1.1 | 10.0.0.3 | 22 | 10322");
        Assert.Equal(new[] { ImportStatus.Existing, ImportStatus.Existing, ImportStatus.New }, plan.Rows.Select(r => r.Status));
        Assert.Equal(new[] { "web01=10.0.0.1:22 Ssh", "web02=10.0.0.2:2222 Ssh", "web03=1.1.1.1:10322 Ssh" }, Show(hosts));
    }

    [Fact]
    public void 공인_IP_를_혼자_쓰는_서버도_내부_포트로_등록돼_있으면_있는_서버다()
    {
        var web = E("web01", "10.0.0.1", "1.1.1.1");
        (web.CloudProfileId, web.PrivateIp) = (Guid.NewGuid(), "10.0.0.1");
        var hosts = new List<HostEntry> { web, E("sel-app", "10.0.0.2") };
        Import(hosts, "서버명 | 공인 IP | 사설 IP | 내부 포트 | 외부 포트", "web01 | 1.1.1.1 | 10.0.0.1 | 22 | 2222", "pus-app | 2.2.2.2 | 10.0.0.2 | 22 | 2222");
        // 공인 IP 를 모르고 이름도 다른 서버(sel-app)는 다른 지점의 서버일 수 있어 맞추지 않는다
        Assert.Equal(new[] { "web01=10.0.0.1:22 Ssh", "sel-app=10.0.0.2:22 Ssh", "pus-app=2.2.2.2:2222 Ssh" }, Show(hosts));
    }

    // ───────── e-04 ─────────

    [Theory]
    [InlineData("서버명 | 공인 IP | 외부 포트 | 사설 IP", "web01 | 1.1.1.1 | 10122 | 10.0.0.1", "web02 |  | 10222 | 10.0.0.2")]
    [InlineData("서버명 | 사설 IP | 공인 IP | 외부 포트", "web01 | 10.0.0.1 | 1.1.1.1 | 10122", "web02 | 10.0.0.2 |  | 10222")]
    [InlineData("서버명 | 사설 IP | NAT IP | NAT 포트", "web01 | 10.0.0.1 | 1.1.1.1 | 10122", "web02 | 10.0.0.2 | 1.1.1.1 | 10222")]
    [InlineData("서버명 | NAT IP | 사설 IP | 내부 포트 | NAT 포트", "web01 | 1.1.1.1 | 10.0.0.1 | 22 | 10122", "web02 | 1.1.1.1 | 10.0.0.2 | 22 | 10222")]
    [InlineData("서버명 | IP | 내부 포트 | 외부 포트", "web01 | 1.1.1.1 | 22 | 10122", "web02 | 1.1.1.1 | 22 | 10222")]
    public void 외부_포트는_공인_IP_에_붙인다(string header, string a, string b)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, header, a, b);
        Assert.Equal(new[] { "web01=1.1.1.1:10122 Ssh", "web02=1.1.1.1:10222 Ssh" }, Show(hosts));
    }

    [Fact]
    public void 공인_IP_를_모르는_줄은_외부_포트를_버리고_알린다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, out var warnings, "서버명 | 공인 IP | 외부 포트 | 사설 IP", "bastion | 1.1.1.1 | 22 | 10.0.0.10", "dup1 |  | 10122 | 10.0.0.1", "dup2 |  | 10122 | 10.0.0.2", "db | - | 10222 | 10.0.0.3", "win |  | 33890 | 10.0.0.4");
        // 겹치는 포트 · "-" 로 적은 줄 뒤는 병합된 칸으로 보지 않는다
        Assert.Equal(new[] { "bastion=1.1.1.1:22 Ssh", "dup1=1.1.1.1:10122 Ssh", "dup2=10.0.0.2:22 Ssh", "db=10.0.0.3:22 Ssh", "win=10.0.0.4:3389 Rdp" }, Show(hosts));
        Assert.Contains(warnings, w => w.Contains("병합된 셀") && w.Contains("1개"));
        Assert.Contains(warnings, w => w.Contains("외부 포트를 쓰지 않고") && w.Contains("(3개): 4-6"));
    }

    [Fact]
    public void IP_열_하나에_사설_IP_면_내부_포트를_쓴다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | IP | 외부 포트 | 내부 포트", "web01 | 10.0.0.1 | 10122 | 22", "vm1 | 192.168.0.10 | 10222 | 22", "vm2 | 192.168.0.10 | 10322 | 22");
        // 한 주소를 외부 포트로 나눠 쓰면(내부망 공유기) 그 포트로 접속한다
        Assert.Equal(new[] { "web01=10.0.0.1:22 Ssh", "vm1=192.168.0.10:10222 Ssh", "vm2=192.168.0.10:10322 Ssh" }, Show(hosts));
    }

    // ───────── e-05 · e-06 · e-07 ─────────

    [Fact]
    public void SSH_포트_열이_있으면_웹_서비스의_외부_포트를_쓰지_않는다()
    {
        var hosts = new List<HostEntry>();
        Import(hosts, "서버명 | 공인 IP | 사설 IP | SSH 포트 | 외부 오픈 포트", "web01 | 1.1.1.1 | 10.0.0.1 | 22 | 443", "web02 | 1.1.1.2 | 10.0.0.2 | 22 | 10222");
        Assert.Equal(new[] { "web01=1.1.1.1:22 Ssh", "web02=1.1.1.2:10222 Ssh" }, Show(hosts));
    }

    [Fact]
    public void 이름이_없는_NAT_줄은_사설_IP_가_이름이고_붙여_둔_이름을_덮지_않는다()
    {
        var table = new[] { "사설 IP | 공인 IP | 외부 포트", "10.0.0.1 | 1.1.1.1 | 10122", "10.0.0.2 | 1.1.1.1 | 10222" };
        var hosts = new List<HostEntry>();
        Import(hosts, table);
        Assert.Equal(new[] { "10.0.0.1=1.1.1.1:10122 Ssh", "10.0.0.2=1.1.1.1:10222 Ssh" }, Show(hosts));
        hosts[0].Label = "my-web";
        Import(hosts, table);
        Assert.Equal(new[] { "my-web", "10.0.0.2" }, hosts.Select(h => h.Label));
    }

    [Theory]
    [InlineData("DNAT 포트")]
    [InlineData("WAN Port")]
    public void DNAT_WAN_포트도_외부_포트다(string column)
    {
        var hosts = new List<HostEntry>();
        Import(hosts, $"서버명 | 공인 IP | {column} | 사설 IP", "web01 | 1.1.1.1 | 10122 | 10.0.0.1", "web02 | 1.1.1.1 |  | 10.0.0.2", "web03 | 1.1.1.1 |  | 10.0.0.3");
        Assert.Equal(new[] { "web01=1.1.1.1:10122 Ssh", "web02=10.0.0.2:22 Ssh", "web03=10.0.0.3:22 Ssh" }, Show(hosts));
    }
}
