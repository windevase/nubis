using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프3 가져오기 회귀 테스트: 여러 서버가 함께 쓰는 공인 IP · 데이터 줄을 머리글로 오인 · 라벨 뒤 비밀번호 · 두 단 머리글</summary>
public class Loop3ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static HostEntry E(string name, string address, string? publicIp = null, int port = 22) =>
        new() { Label = name, Address = address, PublicIp = publicIp, Port = port, Protocol = Protocol.Ssh };

    private static ImportResult Table(params string[] lines) => TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n");

    private static (ImportPlan Plan, List<HostEntry> Hosts) Import(List<HostEntry> hosts, params string[] lines)
    {
        var plan = ImportMerge.Plan(Table(lines).Hosts, hosts, D);
        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        return (plan, hosts);
    }

    private static string[] NameAddress(ImportResult r) => r.Hosts.Select(h => h.Name + "=" + h.Address).ToArray();

    // ───────── e-01: 여러 서버가 함께 쓰는 공인 IP ─────────

    [Theory]
    [InlineData("서버명 | 사설 IP | 공인 IP", "web01 | 10.0.0.1 | 1.1.1.1", "web02 | 10.0.0.2 | 1.1.1.1")]
    [InlineData("서버명 | 공인 IP | 사설 IP", "web01 | 1.1.1.1 | 10.0.0.1", "web02 | 1.1.1.1 | 10.0.0.2")]   // e-05 (a): 둘째 줄이 "중복" 이 아니다
    [InlineData("Name | Host | Public IP", "web01 | 10.0.0.1 | 1.1.1.1", "web02 | 10.0.0.2 | 1.1.1.1")]
    public void 공유_공인_IP_는_저장하지_않고_사설_IP_로만_접속한다(params string[] lines)
    {
        var (plan, hosts) = Import(new List<HostEntry>(), lines);
        Assert.All(plan.Rows, r => Assert.Equal(ImportStatus.New, r.Status));
        Assert.All(plan.Rows, r => Assert.Contains("1.1.1.1", r.Message));
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, hosts.Select(h => Assert.Single(SshExec.AddressOrder(h))));
        Assert.All(hosts, h => Assert.False(h.HasPublicIp || h.UsePublicIp));
        Assert.All(McpImport.ApprovalTargets(plan.Rows), t => Assert.DoesNotContain("1.1.1.1", t));
        // 다시 가져와도 그대로
        var again = ImportMerge.Plan(Table(lines).Hosts, hosts, D);
        Assert.Equal(new[] { "web01", "web02" }, again.Rows.Select(r => r.Existing?.Label));
    }

    [Fact]
    public void 공유_공인_IP_를_적은_줄이_다른_서버의_이름을_바꾸지_않는다()
    {
        var (_, hosts) = Import(new List<HostEntry>(), "서버명 | 사설 IP | 공인 IP", "web01 | 10.0.0.1 | 1.1.1.1", "web02 | 10.0.0.2 | 1.1.1.1");
        Import(hosts, "서버명 | IP", "nat-gw | 1.1.1.1");
        Assert.Equal(new[] { "web01", "web02", "nat-gw" }, hosts.Select(h => h.Label));

        // 이미 공유 공인 IP 로 저장돼 있던 목록에서도 (직접 입력한 호스트)
        hosts = new List<HostEntry> { E("web01", "10.0.0.1", "1.1.1.1"), E("web02", "10.0.0.2", "1.1.1.1") };
        Import(hosts, "서버명 | IP", "nat-gw | 1.1.1.1");
        Assert.Equal(new[] { "web01", "web02", "nat-gw" }, hosts.Select(h => h.Label));

        // 같은 표에 함께 있을 때도
        hosts = new List<HostEntry> { E("old-web", "10.0.0.1", "1.1.1.1") };
        Import(hosts, "서버명 | 사설 IP | 공인 IP", "nat-gw |  | 1.1.1.1", "web01 | 10.0.0.1 | 1.1.1.1");
        Assert.Equal(new[] { "web01", "nat-gw" }, hosts.Select(h => h.Label));
    }

    [Theory]
    [InlineData("서버명 | 사설 IP | 공인 IP", "web02 | 10.0.0.2 | 1.1.1.1")]
    [InlineData("서버명 | 공인 IP | 사설 IP", "web02 | 1.1.1.1 | 10.0.0.2")]
    public void 목록의_다른_서버가_쓰는_공인_IP_도_저장하지_않는다(params string[] lines)
    {
        var (plan, hosts) = Import(new List<HostEntry> { E("web01", "10.0.0.1", "1.1.1.1") }, lines);
        Assert.Contains("web01", plan.Rows[0].Message);
        Assert.Equal(new[] { "web01=10.0.0.1,1.1.1.1", "web02=10.0.0.2" }, hosts.Select(h => h.Label + "=" + string.Join(",", SshExec.AddressOrder(h))));
    }

    [Fact]
    public void 공유_공인_IP_로_적은_점프_서버는_연결하지_않는다()
    {
        var hosts = new List<HostEntry> { E("web01", "10.0.0.1", "1.1.1.1"), E("web02", "10.0.0.2", "1.1.1.1") };
        var (plan, _) = Import(hosts, "이름 | IP | 점프 서버", "app | 10.0.0.5 | 1.1.1.1");
        Assert.Null(plan.Rows[0].JumpText);
        Assert.Null(hosts.Single(h => h.Label == "app").JumpHostId);
        hosts = new List<HostEntry> { E("web01", "10.0.0.1", "1.1.1.1") };
        Import(hosts, "이름 | 사설 IP | 공인 IP | 점프 서버", "web02 | 10.0.0.2 | 1.1.1.1 | ", "app | 10.0.0.5 |  | 1.1.1.1");
        Assert.All(hosts, h => Assert.Null(h.JumpHostId));
        (plan, hosts) = Import(new List<HostEntry>(), "이름 | 사설 IP | 공인 IP | 점프 서버", "web01 | 10.0.0.1 | 1.1.1.1 | ", "web02 | 10.0.0.2 | 1.1.1.1 | ", "app | 10.0.0.5 |  | 1.1.1.1");
        Assert.All(hosts, h => Assert.Null(h.JumpHostId));
    }

    [Fact]
    public void 한_서버만_쓰는_공인_IP_는_전처럼_저장한다()
    {
        var (_, hosts) = Import(new List<HostEntry>(), "서버명 | 사설 IP | 공인 IP | 포트", "w | 10.0.0.1 | 1.1.1.1 | 22", "w-rdp | 10.0.0.1 | 1.1.1.1 | 3389", "db | 10.0.0.2 | 2.2.2.2 | 22");
        Assert.Equal(new[] { "1.1.1.1", "1.1.1.1", "2.2.2.2" }, hosts.Select(h => h.PublicIp));   // 같은 서버의 SSH · RDP 두 줄은 공유가 아니다
        Assert.All(hosts, h => Assert.False(h.UsePublicIp));
        (_, hosts) = Import(new List<HostEntry>(), "서버명 | 공인 IP | 사설 IP", "w | 1.1.1.1 | 10.0.0.1");
        Assert.Equal(("10.0.0.1", "1.1.1.1", true), (hosts[0].Address, hosts[0].PublicIp, hosts[0].UsePublicIp));
    }

    [Fact]
    public void 포트로_나눠_쓰는_공인_IP_는_그_주소와_포트로만_접속한다()
    {
        string[] nat = { "서버명 | 공인 IP | 사설 IP | 포트", "web01 | 1.1.1.1 | 10.0.0.1 | 2201", "web02 | 1.1.1.1 | 10.0.0.2 | 2202" };
        var (plan, hosts) = Import(new List<HostEntry>(), nat);
        Assert.Equal(new[] { "1.1.1.1:2201", "1.1.1.1:2202" }, hosts.Select(h => Assert.Single(SshExec.AddressOrder(h)) + ":" + h.Port));
        Assert.All(hosts, h => Assert.False(h.HasPublicIp || h.UsePublicIp));
        Assert.Contains("10.0.0.1", plan.Rows[0].Message);
        Assert.Equal(new[] { "web01", "web02" }, ImportMerge.Plan(Table(nat).Hosts, hosts, D).Rows.Select(r => r.Existing?.Label));
        // 사설 IP 가 접속 주소인 표는 공인 IP 로 넘어가지 않는다
        (_, hosts) = Import(new List<HostEntry>(), "서버명 | 사설 IP | 공인 IP | 포트", "web01 | 10.0.0.1 | 1.1.1.1 | 2201", "web02 | 10.0.0.2 | 1.1.1.1 | 2202");
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, hosts.Select(h => Assert.Single(SshExec.AddressOrder(h))));
    }

    [Fact]
    public void 이름_칸이_없는_공유_공인_IP_줄은_사설_IP_가_이름이다()
    {
        var hosts = new List<HostEntry> { E("web01", "10.0.0.1") };
        Import(hosts, "공인 IP | 사설 IP", "1.1.1.1 | 10.0.0.1", "1.1.1.1 | 10.0.0.2");
        Assert.Equal(new[] { "web01", "10.0.0.2" }, hosts.Select(h => h.Label));   // 붙여 둔 이름을 공인 IP 로 덮지 않는다
    }

    // ───────── e-05: 사설 IP 는 같고 공인 IP 가 다른 곳 ─────────

    [Fact]
    public void 공인_IP_가_다르면_사설_IP_가_같아도_다른_서버다()
    {
        string[] sites = { "서버명 | 사설 IP | 공인 IP", "site-a | 10.0.0.1 | 1.1.1.1", "site-b | 10.0.0.1 | 2.2.2.2", "site-b2 | 10.0.0.1 | 2.2.2.2", "site-c | 10.0.0.1 | " };
        var (plan, hosts) = Import(new List<HostEntry>(), sites);
        Assert.Equal(new[] { ImportStatus.New, ImportStatus.New, ImportStatus.Duplicate, ImportStatus.Duplicate }, plan.Rows.Select(r => r.Status));
        Assert.Equal(new[] { "site-a", "site-b" }, hosts.Select(h => h.Label));

        // 순서를 바꾸거나 한 줄만 다시 가져와도 다른 곳의 이름을 바꾸지 않는다
        Import(hosts, sites[0], sites[2], sites[1]);
        Import(hosts, sites[0], sites[2]);
        Assert.Equal(new[] { "site-a=1.1.1.1", "site-b=2.2.2.2" }, hosts.Select(h => h.Label + "=" + h.PublicIp));
        hosts.RemoveAt(1);
        Import(hosts, sites[0], sites[2]);
        Assert.Equal(new[] { "site-a", "site-b" }, hosts.Select(h => h.Label));

        // 이름이 같으면 공인 IP 가 바뀐 같은 서버
        Assert.Same(hosts[0], ImportMerge.Plan(Table(sites[0], "site-a | 10.0.0.1 | 3.3.3.3").Hosts, hosts, D).Rows[0].Existing);
    }

    // ───────── e-06: 점프 서버의 다른 쪽 IP ─────────

    [Theory]
    [InlineData("이름 | 공인 IP | 사설 IP | 점프 서버", "bastion | 1.1.1.1 | 10.0.0.1 | ", "app |  | 10.0.0.5 | 10.0.0.1")]
    [InlineData("이름 | 사설 IP | 공인 IP | 점프 서버", "bastion | 10.0.0.1 | 1.1.1.1 | ", "app | 10.0.0.5 |  | ops@1.1.1.1:22")]
    public void 점프_서버를_고르지_않은_쪽_IP_로_적어도_찾는다(params string[] lines)
    {
        var (plan, hosts) = Import(new List<HostEntry>(), lines);
        Assert.Contains("bastion", plan.Rows[1].JumpText);
        Assert.Equal(hosts.Single(h => h.Label == "bastion").Id, hosts.Single(h => h.Label == "app").JumpHostId);
    }

    [Fact]
    public void 여러_곳이_같은_사설_IP_를_쓰면_점프_서버로_고르지_않는다()
    {
        var (plan, _) = Import(new List<HostEntry>(), "이름 | 공인 IP | 사설 IP | 점프 서버", "ba | 1.1.1.1 | 10.0.0.1 | ", "bb | 2.2.2.2 | 10.0.0.1 | ", "app |  | 10.0.0.5 | 10.0.0.1");
        Assert.Null(plan.Rows[2].JumpText);
    }

    // ───────── e-02: 데이터 줄과 다시 나온 머리글 ─────────

    [Theory]
    [InlineData("서버 | ns01 |  | DNS | root", true)]
    [InlineData("서버 | ns01 |  | DNS | ", true)]
    [InlineData("서버 | ns01 | 미정 | DNS | root", false)]
    [InlineData("서버 | VIP | 미정 |  | ", false)]
    [InlineData("서버 | VIP |  |  | ", true)]
    [InlineData("VM | esx01 |  | Host | admin", true)]
    public void IP_가_빈_데이터_줄은_머리글이_아니다(string line, bool skipped)
    {
        string[] lines = { "구분 | 서버명 | IP | 용도 | 계정", "서버 | web01 | 10.0.0.1 | 웹 | root", line, line, "서버 | db01 | 10.0.0.2 | DB | root" };
        var r = Table(lines);
        Assert.Equal(("db01", "10.0.0.2", "root"), (r.Hosts[^1].Name, r.Hosts[^1].Address, r.Hosts[^1].Username));
        Assert.Equal(skipped ? 2 : 4, r.Hosts.Count);
        Assert.Equal(skipped, r.Warnings.Any(w => w.EndsWith(": 3-4")));
        // 마지막 줄이어도 말없이 사라지지 않는다
        r = Table(lines[..3]);
        Assert.Equal(skipped, r.Warnings.Any(w => w.EndsWith(": 3")));
    }

    [Fact]
    public void 짧은_이름_주소_표의_데이터_줄도_머리글이_아니다()
    {
        Assert.Equal(new[] { "web=web01", "ns=ns01", "hv=esx01", "db=db01" }, NameAddress(
            Table("Name | Host | Type | Role", "web | web01 | VM | app", "ns | ns01 | VM | DNS", "hv | esx01 | server | Host", "db | db01 | VM | database")));
    }

    [Theory]
    [InlineData("호스트명 | IP주소 | 담당부서 | 설치위치 | 도입일", "db01 | 10.0.0.2 | 인프라 | IDC1 | 미정")]      // 자리가 같음, 아는 열은 2/5
    [InlineData("IP주소 | 담당부서 | 호스트명 | 설치위치 | 비고란", "10.0.0.2 | 인프라 | db01 | IDC1 | 없음")]     // 새 열에만 주소가 맞음
    [InlineData("담당자 | 서버명 | IP | 위치 | 층", "홍길동 | db01 | 10.0.0.2 | IDC1 | 삼층")]                     // 같은 이름 둘
    public void 이어_붙인_표의_머리글은_계속_찾는다(string header, string line)
    {
        var r = Table("서버명 | IP | 담당자", "web01 | 10.0.0.1 | 홍길동", header, line);
        Assert.Equal(new[] { "web01=10.0.0.1", "db01=10.0.0.2" }, NameAddress(r));
    }

    // ───────── e-03: 라벨처럼 보이는 계정 이름 ─────────

    [Theory]
    [InlineData("user:qwer1234", "user", true)]
    [InlineData("user:deploy2024", "user", true)]
    [InlineData("user:1234", "user", true)]
    [InlineData("id:pw123!", null, true)]
    [InlineData("account=qwer1234", null, true)]
    [InlineData("ID : qwer1234", null, true)]
    [InlineData("ID : root", "root", false)]
    [InlineData("user: ubuntu", "ubuntu", false)]
    [InlineData("ID: svc_web01", "svc_web01", false)]
    [InlineData("ID: 20231234", "20231234", false)]
    [InlineData("ID: kim@corp.example.com", "kim@corp.example.com", false)]
    [InlineData("ID: CORP\\svc1", "CORP\\svc1", false)]
    [InlineData("계정: 홍길동(관리자)", "홍길동(관리자)", false)]
    public void 라벨_뒤의_비밀번호는_사용자명이_되지_않는다(string cell, string? user, bool warned)
    {
        var r = Table("이름 | IP | 계정", "a | 10.0.0.1 | " + cell);
        Assert.Equal(user, r.Hosts[0].Username);
        Assert.Equal(warned, r.Warnings.Any(w => w.EndsWith(": 2")));
    }

    // ───────── e-04: 두 단 머리글의 내부 · 외부 ─────────

    [Theory]
    [InlineData("서버명 | IP주소 |  | 계정 | ", " | 내부 | 외부 | ID | PW")]
    [InlineData("Name | IP |  | Account | ", " | Private | Public | ID | PW")]
    [InlineData("서버명 | IP |  | 계정 | ", " | 사설 IP | 공인 IP |  | ")]
    [InlineData("서버명 | IP |  | 계정 | ", " | 사설 | 공인 | ID | ")]
    public void 두_단_머리글의_사설_공인_열을_읽는다(string upper, string lower)
    {
        var h = Assert.Single(Table(upper, lower, "web01 | 10.0.0.1 | 1.1.1.1 | root | ").Hosts);
        Assert.Equal(("web01", "10.0.0.1", "1.1.1.1", "root"), (h.Name, h.Address, h.PublicIp, h.Username));
    }

    [Fact]
    public void 첫_데이터_줄의_내부_외부는_머리글이_아니다()
    {
        Assert.Equal(new[] { "web02=10.0.0.2" }, NameAddress(Table("서버명 | IP | 구분", "web01 |  | 내부", "web02 | 10.0.0.2 | 외부")));
        Assert.Contains(Table("서버명 | IP | 구분", "web01 | 내부 | 운영", "web02 | 10.0.0.2 | 개발").Hosts, h => h.Name == "web01");
    }
}
