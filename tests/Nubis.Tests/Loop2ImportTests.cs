using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프2 가져오기 회귀 테스트 (표 113종 비교는 ImportTableSetTests)</summary>
public class Loop2ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static ImportedHost H(string name, string address, string? jump = null, int? port = null) =>
        new() { Name = name, Address = address, Port = port, Protocol = Protocol.Ssh, JumpHost = jump };

    private static HostEntry E(string name, string address, HostEntry? jump = null) =>
        new() { Label = name, Address = address, Port = 22, Protocol = Protocol.Ssh, JumpHostId = jump?.Id };

    private static ImportResult Table(params string[] lines) => TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace(" | ", "\t"))) + "\r\n");

    private static string[] NameAddress(ImportResult r) => r.Hosts.Select(h => h.Name + "=" + h.Address).ToArray();

    // ───────── c-01: 겹치는 사설 IP 갱신 ─────────

    [Fact]
    public void 다른_점프_서버_뒤의_줄이_기존_호스트의_이름을_바꾸지_않는다()
    {
        var (ba, bb, web) = (E("ba", "1.1.1.1"), E("bb", "2.2.2.2"), E("a-web", "10.0.0.10"));
        var hosts = new List<HostEntry> { ba, bb, web };
        // 줄 순서와 무관하게 이름이 같은 줄이 그 호스트를 갖는다
        foreach (var src in new[] { new[] { H("a-web", "10.0.0.10", "ba"), H("b-web", "10.0.0.10", "bb") }, new[] { H("b-web", "10.0.0.10", "bb"), H("a-web", "10.0.0.10", "ba") } })
        {
            var into = hosts.ToList();
            var plan = ImportMerge.Plan(src, into, D);
            Assert.Same(web, plan.Rows.Single(r => r.Source.Name == "a-web").Existing);
            Assert.Equal(ImportStatus.New, plan.Rows.Single(r => r.Source.Name == "b-web").Status);
            var r = ImportMerge.Apply(plan, plan.Rows, into, updateExisting: true);
            Assert.Equal((1, 0), (r.Added, r.Updated));
            Assert.Equal("a-web", web.Label);
            Assert.Equal(bb.Id, into.Single(h => h.Label == "b-web").JumpHostId);
        }
    }

    [Fact]
    public void 점프_설정이_비워진_호스트도_다시_가져오면_이름으로_맞는다()
    {
        var src = new[] { H("corp", "9.9.9.9"), H("ja", "1.1.1.1", "corp"), H("jb", "2.2.2.2", "corp"), H("a-web", "10.0.0.10", "ja"), H("b-web", "10.0.0.10", "jb") };
        var hosts = new List<HostEntry>();
        var first = ImportMerge.Plan(src, hosts, D);
        ImportMerge.Apply(first, first.Rows, hosts, true);
        var again = ImportMerge.Plan(src, hosts, D);
        Assert.All(again.Rows, r => Assert.Equal(r.Source.Name, r.Existing?.Label));
        Assert.Equal((0, 0), ImportMerge.Apply(again, again.Rows, hosts, true) is var r2 ? (r2.Added, r2.Updated) : default);
        Assert.Equal(src.Select(s => s.Name), hosts.Select(h => h.Label));
    }

    [Fact]
    public void 점프_열이_없는_표는_이름이_같은_호스트를_갱신한다()
    {
        var (ba, bb) = (E("ba", "1.1.1.1"), E("bb", "2.2.2.2"));
        var (a, b) = (E("a-web", "10.0.0.10", ba), E("b-web", "10.0.0.10", bb));
        var hosts = new List<HostEntry> { ba, bb, a, b };
        var plan = ImportMerge.Plan(new[] { H("b-web", "10.0.0.10") }, hosts, D);
        Assert.Same(b, plan.Rows[0].Existing);
        Assert.False(plan.Rows[0].Update!.HasChange);
        // 이름이 다르면 어느 지점의 호스트인지 몰라 짝짓지 않는다 (첫 호스트를 고르면 다른 지점의 호스트가 갱신된다)
        var row = ImportMerge.Plan(new[] { H("x", "10.0.0.10") }, hosts, D).Rows[0];
        Assert.True(row is { Status: ImportStatus.New, Existing: null, IsSelected: false }, row.DetailText);
    }

    [Fact]
    public void 같은_서버를_사설과_공인_주소로_적은_두_줄은_새_호스트가_되지_않는다()
    {
        var e = E("web", "10.0.0.5");
        e.PublicIp = "1.2.3.4";
        var plan = ImportMerge.Plan(new[] { H("web", "10.0.0.5"), H("web-pub", "1.2.3.4") }, new List<HostEntry> { e }, D);
        Assert.Equal(new[] { ImportStatus.Existing, ImportStatus.Duplicate }, plan.Rows.Select(r => r.Status));
        e.CloudProfileId = Guid.NewGuid();
        plan = ImportMerge.Plan(new[] { H("web", "10.0.0.5"), H("web-pub", "1.2.3.4") }, new List<HostEntry> { e }, D);
        Assert.All(plan.Rows, r => Assert.Same(e, r.Existing));
    }

    // ───────── c-07: 보이는 점프 서버로만 연결 ─────────

    [Fact]
    public void 점프_서버_줄을_고르지_않으면_같은_이름의_다른_서버로_연결하지_않는다()
    {
        var other = E("bastion", "9.9.9.9");
        var hosts = new List<HostEntry> { other };
        var plan = ImportMerge.Plan(new[] { H("bastion", "2.2.2.2"), H("app", "10.0.0.5", "bastion") }, hosts, D);
        var app = plan.Rows[1];
        Assert.Contains("bastion (2.2.2.2)", McpImport.ApprovalTargets(new[] { app }).Single());
        Assert.Contains("bastion (2.2.2.2)", McpImport.AuditTargets(new[] { app }).Single());
        var r = ImportMerge.Apply(plan, new[] { app }, hosts, false);
        Assert.Null(hosts.Single(h => h.Label == "app").JumpHostId);
        Assert.Contains("bastion", Assert.Single(r.Warnings));

        hosts = new List<HostEntry> { other };
        plan = ImportMerge.Plan(new[] { H("bastion", "2.2.2.2"), H("app", "10.0.0.5", "bastion") }, hosts, D);
        Assert.Empty(ImportMerge.Apply(plan, plan.Rows, hosts, false).Warnings);
        Assert.Equal("2.2.2.2", hosts.Single(h => h.Id == hosts.Single(x => x.Label == "app").JumpHostId).Address);
    }

    [Fact]
    public void 연결되지_않을_점프_서버는_승인_창에_나오지_않는다()
    {
        var plan = ImportMerge.Plan(new[] { H("app", "10.0.0.5", "nowhere") }, new List<HostEntry>(), D);
        Assert.DoesNotContain("nowhere", McpImport.ApprovalTargets(plan.Rows).Single());
        Assert.False(McpImport.AnyJumpHost(plan.Rows));
        // 주소가 잘못돼 등록되지 않는 줄도 점프 서버가 아니다
        var bad = ImportMerge.Plan(new[] { H("bastion", "10.6.0.999"), H("app", "10.0.0.5", "bastion") }, new List<HostEntry>(), D);
        Assert.Null(bad.Rows[1].JumpText);
        Assert.Contains("bastion", bad.Rows[1].Message);
        // 이미 있는 점프 서버가 또 점프를 거치면 비워진다고 미리 알린다
        var outer = E("outer", "8.8.4.4");
        var plan2 = ImportMerge.Plan(new[] { H("mid", "7.7.7.7"), H("app", "10.0.0.5", "mid") }, new List<HostEntry> { outer, E("mid", "7.7.7.7", outer) }, D);
        Assert.Null(plan2.Rows[1].JumpText);
        Assert.NotEqual("", plan2.Rows[1].Message);
    }

    // ───────── c-02 · i-02: Host · 사설 · 공인 IP 열 ─────────

    [Fact]
    public void Host_가_접속_주소이고_공인_IP_열은_따로_담는다()
    {
        var r = Table("Name | Host | Public IP", "web | 10.1.0.1 | 1.1.1.1", "db | 10.1.0.2 | -");
        Assert.Equal(new[] { "web=10.1.0.1", "db=10.1.0.2" }, NameAddress(r));
        Assert.Equal(new[] { "1.1.1.1", null }, r.Hosts.Select(h => h.PublicIp));
        Assert.Empty(r.Warnings);
        Assert.Equal(new[] { "10.0.0.1=10.0.0.1", "10.0.0.2=10.0.0.2" }, NameAddress(Table("Hostname | Public IP", "10.0.0.1 | 1.1.1.1", "10.0.0.2 | ")));
        // 사설 IP 열이 있으면 그것이 주소
        Assert.Equal(new[] { "web=10.1.0.1" }, NameAddress(Table("Name | Host | Private IP | Public IP", "web | 10.9.9.9 | 10.1.0.1 | 1.1.1.1")));
    }

    [Fact]
    public void ESXi_서버_주소로는_등록하지_않는다()
    {
        // 꺼진 VM 하나만 다른 ESXi 에 있는 vCenter 표
        Assert.Equal(new[] { "a=10.1.0.11" }, NameAddress(Table("Name | State | Host | IP Address", "a | On | esxi1.corp.local | 10.1.0.11", "b | Off | esxi2.corp.local | ")));
        // 여러 줄이 같은 Host 를 쓰면 (포트까지 같을 때) 상위 서버다
        Assert.Equal(new[] { "a=1.1.1.1" }, NameAddress(Table("이름 | 호스트 | 공인 IP", "a | 10.0.0.250 | 1.1.1.1", "b | 10.0.0.250 | -")));
        Assert.Equal(new int?[] { 2201, 2202 }, Table("이름 | 호스트 | 공인 IP | 포트", "a | 1.2.3.4 |  | 2201", "b | 1.2.3.4 |  | 2202").Hosts.Select(h => h.Port));
    }

    [Fact]
    public void DNS_게이트웨이_열은_서버_주소가_아니다()
    {
        Assert.Equal(new[] { "b=10.0.0.2" }, NameAddress(Table("이름 | Gateway IP | IP | DNS", "a | 10.0.0.254 |  | 8.8.8.8", "b | 10.0.0.254 | 10.0.0.2 | 8.8.8.8")));
        Assert.Empty(Table("이름 | DNS", "a | 8.8.8.8", "b | 8.8.8.8").Hosts);
        Assert.Equal(new[] { "a=a.example.com", "b=b.example.com" }, NameAddress(Table("이름 | DNS", "a | a.example.com", "b | b.example.com")));
    }

    [Fact]
    public void 사설과_공인_IP_가_둘_다_있으면_고르지_않은_쪽도_등록하고_보인다()
    {
        var r = Table("이름 | 공인 IP | 사설 IP | 포트", "db | 203.0.113.7 | 10.1.0.6 | 22");
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(r.Hosts, hosts, D);
        var row = Assert.Single(plan.Rows);
        Assert.Equal("203.0.113.7", row.AddressText);
        Assert.Contains("10.1.0.6", row.DetailText);
        Assert.Contains("10.1.0.6", McpImport.ApprovalTargets(plan.Rows).Single());
        Assert.Contains("사설 10.1.0.6", McpImport.AuditTargets(plan.Rows).Single());
        ImportMerge.Apply(plan, plan.Rows, hosts, false);
        var h = Assert.Single(hosts);
        // 호스트 편집기와 같은 모양: Address = 사설, 공인 IP 로 접속
        Assert.Equal(("10.1.0.6", "203.0.113.7", true, "203.0.113.7"), (h.Address, h.PublicIp, h.UsePublicIp, h.EffectiveAddress));
        Assert.Same(h, ImportMerge.Plan(r.Hosts, hosts, D).Rows[0].Existing);
        // 전 버전에서 공인 IP 만으로 등록한 호스트와도 맞는다
        var old = E("db", "203.0.113.7");
        Assert.Same(old, ImportMerge.Plan(r.Hosts, new List<HostEntry> { old }, D).Rows[0].Existing);

        var priv = Assert.Single(Table("이름 | 사설 IP | 공인 IP", "db | 10.1.0.6 | 203.0.113.7").Hosts);
        var e = ImportMerge.ToHostEntry(priv, D);
        Assert.Equal(("10.1.0.6", "203.0.113.7", false), (e.Address, e.PublicIp, e.UsePublicIp));
    }

    [Fact]
    public void 짝지을_수_없는_주소_열은_쓰지_않았다고_알린다()
    {
        var r = Table("이름 | VIP | Real IP", "a | 10.0.0.100 | 10.0.0.1");
        Assert.Null(r.Hosts[0].PublicIp ?? r.Hosts[0].PrivateIp);
        Assert.Contains(r.Warnings, w => w.EndsWith(": Real IP"));
        Assert.Contains(Table("web01 | 1.1.1.1 | 10.0.0.1").Warnings, w => w.EndsWith(": 1"));
        // 잘못된 사설 IP 도 말없이 버리지 않는다
        Assert.Contains(Table("이름 | 사설 IP | 공인 IP", "a | 10.0.0.999 | 1.1.1.1").Warnings, w => w.EndsWith(": 사설 IP"));
    }

    // ───────── c-03: 한 번에 붙인 표 여러 개 ─────────

    [Fact]
    public void 이어_붙인_표를_각자의_머리글로_읽는다()
    {
        Assert.Equal(new[] { "a=a.example.com", "b=web-b", "c=c.example.com" }, NameAddress(
            Table("이름 | 주소", "a | a.example.com", "b | web-b", "", "주소 | 이름 | 포트", "c.example.com | c | 22")));
        var r = Table("그룹 | 이름 | IP", "운영 | a | 10.0.0.1", "서버명 | 계정 | 비밀번호 | IP", "b | root | qwer1234 | 10.0.0.2");
        Assert.Equal(new[] { "a=10.0.0.1", "b=10.0.0.2" }, NameAddress(r));
        Assert.Equal(new[] { "운영", null }, r.Hosts.Select(h => h.Group));
        Assert.Single(r.Warnings);   // 비밀번호 열 안내
    }

    [Fact]
    public void 머리글_위의_주소_줄은_읽고_제목_줄은_넘긴다()
    {
        Assert.Equal(new[] { "web01=10.1.4.1", "web02=web02.example.com", "c=10.1.4.3" }, NameAddress(
            Table("web01 | 10.1.4.1:2222", "web02 | web02.example.com", "이름 | IP | 포트", "c | 10.1.4.3 | 22")));
        Assert.Equal(new[] { "a=10.0.0.1" }, NameAddress(Table("담당 | kim@example.com | 문서 | servers.xlsx", "대역 | 10.0.0.0/24", "이름 | IP", "a | 10.0.0.1")));
    }

    // ───────── c-04: 머리글 없는 표 ─────────

    [Theory]
    [InlineData("10.0.8.1 | web01")]
    [InlineData("10.0.8.1 web01")]
    public void 버린_이름은_줄_번호와_이유를_알린다(string line)
    {
        var r = Table("web00 | 10.0.8.0", line);
        Assert.Equal("10.0.8.1", r.Hosts[1].Name);
        Assert.Contains("(1개): 2.", Assert.Single(r.Warnings));
        Assert.DoesNotContain("web01", r.Warnings[0]);
    }

    [Theory]
    [InlineData("web02 | 2222 | 10.0.55.2", 2222)]
    [InlineData("web02 | 22 | 10.0.55.2", 22)]
    [InlineData("2024 | web02 | 10.0.55.2", null)]
    [InlineData("web02 | 101 | 10.0.55.2", null)]
    [InlineData("web02 | 2222 | 10.0.55.2 | 22", 22)]
    public void 이름과_주소_사이의_포트를_읽는다(string line, int? port) => Assert.Equal(port, Assert.Single(Table(line).Hosts).Port);

    [Theory]
    [InlineData("R&D01", true)]
    [InlineData("web=1", true)]
    [InlineData("Web'01", true)]
    [InlineData("app*old", true)]
    [InlineData("web+api1", true)]
    [InlineData("test/web01", true)]
    [InlineData("oracle 19c", true)]
    [InlineData("qwer1234*", false)]
    [InlineData("Welcome+1234", false)]
    [InlineData("root/qwer1234", false)]   // c-05
    [InlineData("root:qwer1234", false)]
    [InlineData("root,qwer1234", false)]
    [InlineData("root qwer1234", false)]
    [InlineData("qwer1234", false)]
    [InlineData("Passw0rd", false)]
    public void 앞_칸이_이름인지_비밀번호인지(string cell, bool isName) =>
        Assert.Equal(isName ? cell : "10.0.0.1", Assert.Single(Table(cell + " | 10.0.0.1").Hosts).Name);

    // ───────── c-05 · c-06: 사용자 · 메모 칸 ─────────

    [Theory]
    [InlineData("root qwer1234", "root", true)]
    [InlineData("root(qwer1234)", "root", true)]
    [InlineData("root=qwer1234", "root", true)]
    [InlineData("root ㅣ qwer1234", "root", true)]
    [InlineData("ID:root PW:qwer1234", "root", true)]
    [InlineData("ID : root / PW : qwer1234", "root", true)]
    [InlineData("ID/PW : root/qwer1234", "root", true)]
    [InlineData("계정: root", "root", false)]
    [InlineData("ID/PW 별도", null, false)]
    [InlineData("corp/admin", null, true)]
    [InlineData("홍길동(관리자)", "홍길동(관리자)", false)]
    [InlineData("user", "user", false)]
    [InlineData("login01", "login01", false)]
    public void 사용자_칸(string cell, string? user, bool warned)
    {
        var r = Table("이름 | IP | 계정", "a | 10.0.0.1 | " + cell);
        Assert.Equal(user, r.Hosts[0].Username);
        Assert.Equal(warned, r.Warnings.Count > 0);
        Assert.DoesNotContain("qwer1234", string.Join("\n", r.Warnings));
    }

    [Theory]
    [InlineData("PW는 qwer1234", false)]
    [InlineData("비번 qwer1234", false)]
    [InlineData("비번 1234", false)]
    [InlineData("root/qwer1234!", false)]
    [InlineData("비밀번호: 별도 (qwer1234)", false)]
    [InlineData("password: vault 참고", true)]
    [InlineData("비밀번호 : 별도 문의", true)]
    [InlineData("암호=AES256 적용", true)]
    [InlineData("https://wiki/pass=1", true)]
    [InlineData("비밀번호 변경일: 2026-01-01", true)]
    [InlineData("pw 변경 필요", true)]
    public void 메모_칸(string note, bool kept)
    {
        var r = Table("이름 | IP | 비고", "a | 10.0.0.1 | " + note);
        Assert.Equal(kept ? note : null, r.Hosts[0].Note);
        if (kept) Assert.Empty(r.Warnings);
        else Assert.EndsWith(": 2", Assert.Single(r.Warnings));
    }

    // ───────── c-10 · i-03 · c-09 ─────────

    [Fact]
    public void 두_단_머리글과_괄호_머리글()
    {
        var h = Assert.Single(Table("서버 | 네트워크 |  | 접속 | ", " | IP | Port | ID | PW", "web01 | 10.0.0.1 | 22 | root | qwer1234").Hosts);
        Assert.Equal(("web01", "10.0.0.1", 22, "root"), (h.Name, h.Address, h.Port, h.Username));
        h = Assert.Single(Table("서버명(Server Name) | IP Address(주소) | 계정(ID) | 계정(PW)", "web01 | 10.0.0.1 | root | qwer1234").Hosts);
        Assert.Equal(("web01", "10.0.0.1", "root"), (h.Name, h.Address, h.Username));
        Assert.Contains(Table("이름 | IP | ID", "a | 10.0.0.1 | root").Warnings, w => w.EndsWith(": ID"));
        Assert.Empty(Table("이름 | IP | ID", "a | 10.0.0.1 | 1001").Warnings);
    }

    [Theory]
    [InlineData("10.6.0.999", false)]
    [InlineData("10.6.0", false)]
    [InlineData("10.6.0.1.5", false)]
    [InlineData("10.6..1", false)]
    [InlineData("10.6.0.99", true)]
    [InlineData("10.example.com", true)]
    [InlineData("1.2.3.4a", true)]
    [InlineData("fe80::1", true)]
    public void 숫자_주소는_올바른_IPv4_여야_한다(string address, bool ok)
    {
        Assert.Equal(ok, ImportMerge.IsValidAddress(address));
        var row = Assert.Single(ImportMerge.Plan(Table("이름 | IP", "a | " + address).Hosts, new List<HostEntry>(), D).Rows);
        Assert.Equal((ok ? ImportStatus.New : ImportStatus.Invalid, ok), (row.Status, row.IsSelected));
    }

    [Theory]
    [InlineData("dc1.corp.example.com", false)]
    [InlineData("dc1.corp.example.com:636", false)]
    [InlineData("[fe80::1]:3269", false)]
    [InlineData(null, false)]
    [InlineData("dc1.corp.example.com:389", true)]
    [InlineData("[fe80::1]:389", true)]
    public void 인증서로_확인하지_않는_포트는_승인_창에서_미리_알린다(string? server, bool warned) =>
        Assert.Equal(warned, ActiveDirectoryImport.PlainPortNotice(server, "corp.example.com") != null);

    [Fact]
    public void 도메인에_적은_포트도_승인_창에서_알린다() => Assert.Contains("389", ActiveDirectoryImport.PlainPortNotice(null, "corp.example.com:389"));
}
