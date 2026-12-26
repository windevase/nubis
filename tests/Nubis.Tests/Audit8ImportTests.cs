using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>가져오기 전수 검수(8차) 수정분: 깊은 중첩 · 점프 체인 · 제어 문자 · glob 한도 · 색인 · YAML 병합 · 패턴 한도 · 표 머리글</summary>
public class Audit8ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    // ───────── 1. 깊은 중첩 ─────────

    private static string DeepContainers(int depth, bool withHost)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\"?><Connections Name=\"c\" Export=\"false\" ConfVersion=\"2.6\">");
        for (int i = 0; i < depth; i++) sb.Append("<Node Name=\"f").Append(i).Append("\" Type=\"Container\">");
        if (withHost) sb.Append("<Node Name=\"leaf\" Type=\"Connection\" Hostname=\"10.0.0.1\" Protocol=\"SSH2\" Port=\"22\" />");
        for (int i = 0; i < depth; i++) sb.Append("</Node>");
        sb.Append("</Connections>");
        return sb.ToString();
    }

    [Fact]
    public void mRemoteNG_폴더를_3000단_겹쳐도_죽지_않고_경고한다()
    {
        var r = MRemoteNgImport.Parse(DeepContainers(3000, withHost: true));
        Assert.Empty(r.Hosts);
        Assert.Contains(r.Warnings, w => w.Contains("중첩"));
    }

    [Fact]
    public void mRemoteNG_한도_안의_깊은_폴더는_그대로_읽고_순서를_지킨다()
    {
        var r = MRemoteNgImport.Parse(DeepContainers(40, withHost: true));
        var h = Assert.Single(r.Hosts);
        Assert.Equal("10.0.0.1", h.Address);
        Assert.StartsWith("f0 / f1 / f2", h.Group);
        Assert.Equal(40, h.Group!.Split(" / ").Length);

        // 폴더 안 연결 순서 = 문서 순서 (반복문으로 바꿔도 같아야 함)
        var xml = "<Connections><Node Name=\"A\" Type=\"Container\">" +
                  "<Node Name=\"a1\" Type=\"Connection\" Hostname=\"1.1.1.1\" Protocol=\"SSH2\"/>" +
                  "<Node Name=\"B\" Type=\"Container\"><Node Name=\"b1\" Type=\"Connection\" Hostname=\"2.2.2.2\" Protocol=\"SSH2\"/></Node>" +
                  "<Node Name=\"a2\" Type=\"Connection\" Hostname=\"3.3.3.3\" Protocol=\"SSH2\"/></Node>" +
                  "<Node Name=\"top\" Type=\"Connection\" Hostname=\"4.4.4.4\" Protocol=\"SSH2\"/></Connections>";
        var order = MRemoteNgImport.Parse(xml).Hosts.Select(x => x.Name).ToArray();
        Assert.Equal(new[] { "a1", "b1", "a2", "top" }, order);
    }

    [Fact]
    public void Ansible_YAML_흐름_대괄호_6000단도_죽지_않고_경고한다()
    {
        var yaml = "all:\n  vars:\n    x: " + new string('[', 6000) + new string(']', 6000) + "\n";
        var r = AnsibleInventoryImport.Parse(yaml);
        Assert.Empty(r.Hosts);
        Assert.Contains(r.Warnings, w => w.Contains("YAML"));
    }

    [Fact]
    public void Ansible_YAML_블록_들여쓰기_수백단도_경고한다()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 300; i++) sb.Append(new string(' ', i)).Append("k").Append(i).Append(":\n");
        var r = AnsibleInventoryImport.Parse(sb.ToString());
        Assert.Contains(r.Warnings, w => w.Contains("YAML"));
    }

    [Fact]
    public void Ansible_YAML_보통_깊이는_영향이_없다()
    {
        var yaml = "all:\n  children:\n    web:\n      hosts:\n        w1:\n          ansible_host: 10.0.0.5\n          ansible_user: ops\n";
        var r = AnsibleInventoryImport.Parse(yaml);
        var h = Assert.Single(r.Hosts);
        Assert.Equal("10.0.0.5", h.Address);
    }

    // ───────── 2. 점프 체인 ─────────

    private static ImportedHost J(string name, string addr, string? jump = null) =>
        new() { Name = name, Address = addr, Protocol = Protocol.Ssh, JumpHost = jump };

    [Fact]
    public void 점프_서버가_또_점프를_거치면_뒤쪽_점프를_비운다()
    {
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(new[] { J("internal", "10.0.0.1", "bastion"), J("bastion", "10.0.0.2", "outer"), J("outer", "10.0.0.3") }, hosts, D);
        var res = ImportMerge.Apply(plan, plan.Rows, hosts, false);

        var internalH = hosts.First(h => h.Label == "internal");
        var bastion = hosts.First(h => h.Label == "bastion");
        Assert.Equal(bastion.Id, internalH.JumpHostId);
        Assert.Null(bastion.JumpHostId);
        Assert.Contains(res.Warnings, w => w.Contains("bastion") && w.Contains("한 단계"));
        AssertOneLevel(hosts);
    }

    [Fact]
    public void 점프_서버_순환_A_B는_한쪽만_남는다()
    {
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(new[] { J("A", "10.0.0.1", "B"), J("B", "10.0.0.2", "A") }, hosts, D);
        var res = ImportMerge.Apply(plan, plan.Rows, hosts, false);
        Assert.Equal(1, hosts.Count(h => h.JumpHostId != null));
        Assert.NotEmpty(res.Warnings);
        AssertOneLevel(hosts);
    }

    [Fact]
    public void 기존_호스트가_이미_점프를_거치면_그_호스트는_점프_서버로_못_쓴다()
    {
        var outer = new HostEntry { Label = "outer", Address = "10.9.0.1", Port = 22, Protocol = Protocol.Ssh };
        var mid = new HostEntry { Label = "mid", Address = "10.9.0.2", Port = 22, Protocol = Protocol.Ssh, JumpHostId = outer.Id };
        var hosts = new List<HostEntry> { outer, mid };
        var plan = ImportMerge.Plan(new[] { J("new", "10.0.0.7", "mid") }, hosts, D);
        // 미리보기에도 안내
        Assert.Contains("한 단계", Assert.Single(plan.Rows).Message);
        var res = ImportMerge.Apply(plan, plan.Rows, hosts, false);
        Assert.Null(hosts.First(h => h.Label == "new").JumpHostId);
        Assert.NotEmpty(res.Warnings);
        AssertOneLevel(hosts);
    }

    [Fact]
    public void 정상적인_한_단계_점프는_그대로_연결된다()
    {
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(new[] { J("a", "10.0.0.1", "gw"), J("b", "10.0.0.2", "gw"), J("gw", "10.0.0.3") }, hosts, D);
        var res = ImportMerge.Apply(plan, plan.Rows, hosts, false);
        var gw = hosts.First(h => h.Label == "gw");
        Assert.Equal(gw.Id, hosts.First(h => h.Label == "a").JumpHostId);
        Assert.Equal(gw.Id, hosts.First(h => h.Label == "b").JumpHostId);
        Assert.Empty(res.Warnings);
    }

    private static void AssertOneLevel(List<HostEntry> hosts)
    {
        foreach (var h in hosts.Where(x => x.JumpHostId != null))
        {
            var jump = hosts.First(x => x.Id == h.JumpHostId);
            Assert.Null(jump.JumpHostId);
        }
    }

    // ───────── 3. 제어 · 양방향 문자 ─────────

    [Fact]
    public void mRemoteNG_이름의_줄바꿈과_양방향_문자는_지워진다()
    {
        var xml = "<Connections><Node Name=\"a&#10;+ fake (SSH 10.9.9.9:22)&#x202E;\" Type=\"Connection\" Hostname=\"10.0.0.1\" Protocol=\"SSH2\" Username=\"ro&#13;ot&#x200B;\"/></Connections>";
        var r = MRemoteNgImport.Parse(xml);
        var plan = ImportMerge.Plan(r.Hosts, new List<HostEntry>(), D);
        var row = Assert.Single(plan.Rows);
        Assert.DoesNotContain('\n', row.Host!.Label);
        Assert.DoesNotContain('\u202E', row.Host.Label);
        Assert.Equal("ro ot", row.Host.Username);   // 제어 문자는 공백, 보이지 않는 서식 문자(ZWSP)는 삭제
        Assert.Contains("제어 문자", row.Message);

        var targets = McpImport.ApprovalTargets(new[] { row });
        var line = Assert.Single(targets);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\u202E', line);
    }

    [Fact]
    public void 승인_표시는_남은_제어_문자를_눈에_보이게_바꾼다()
    {
        // Host 가 없는(오류) 줄이 아니어도 ApprovalTargets 는 한 번 더 걸러 준다 — 직접 만든 줄로 확인
        var src = new ImportedHost { Name = "x\ny\u202Ez", Address = "10.0.0.1", Protocol = Protocol.Ssh, Group = "g\nh" };
        var host = new HostEntry { Label = "x\ny\u202Ez", Address = "10.0.0.1", Port = 22, Protocol = Protocol.Ssh, Group = "g\u202Eh" };
        var row = new ImportRow(src, ImportStatus.New, host, null, "");
        var line = Assert.Single(McpImport.ApprovalTargets(new[] { row }));
        Assert.Contains("\\u{202E}", line);
        Assert.DoesNotContain('\u202E', line);
    }

    [Fact]
    public void 오류_줄의_이름도_표시에서는_제어_문자가_없다()
    {
        var plan = ImportMerge.Plan(new[] { new ImportedHost { Name = "a\nb\u202E", Address = "bad host" } }, new List<HostEntry>(), D);
        var row = Assert.Single(plan.Rows);
        Assert.Equal(ImportStatus.Invalid, row.Status);
        Assert.DoesNotContain('\n', row.NameText);
        Assert.DoesNotContain('\u202E', row.NameText);
    }

    [Fact]
    public void 기존_호스트_갱신에도_정리한_이름이_들어간다()
    {
        var old = new HostEntry { Label = "old", Address = "10.0.0.1", Port = 22, Protocol = Protocol.Ssh };
        var hosts = new List<HostEntry> { old };
        var plan = ImportMerge.Plan(new[] { new ImportedHost { Name = "new\nname\u202E", Address = "10.0.0.1", Username = "u\u200Bser" } }, hosts, D);
        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal("new name", old.Label);
        Assert.Equal("user", old.Username);
    }

    [Fact]
    public void CleanText_걸리는_게_없으면_같은_문자열이다()
    {
        var s = "web-01 (운영)";
        Assert.Same(s, ImportMerge.CleanText(s));
        Assert.Equal("a b", ImportMerge.CleanText("a\r\n\tb"));
        Assert.Equal("ab", ImportMerge.CleanText("a\u200Fb"));
    }

    // ───────── 4 · 7. ssh_config Include ─────────

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "nubis-audit8-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Include_glob_항목_수_한도를_넘으면_경고하고_멈춘다()
    {
        var dir = TempDir();
        try
        {
            for (int i = 0; i < 60; i++) File.WriteAllText(Path.Combine(dir, $"f{i}.conf"), $"Host h{i}\n  HostName 10.0.0.{i}\n");
            SshConfigImport.TestGlobEntryLimit = 20;
            var r = SshConfigImport.Parse("Include conf*", dir);
            Assert.Empty(r.Hosts);
            Assert.Contains(r.Warnings, w => w.Contains("한도"));
        }
        finally { SshConfigImport.TestGlobEntryLimit = null; Directory.Delete(dir, true); }
    }

    [Fact]
    public void Include_glob_한도_안이면_그대로_읽는다()
    {
        var dir = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.conf"), "Host h1\n  HostName 10.0.0.1\n");
            File.WriteAllText(Path.Combine(dir, "b.conf"), "Host h2\n  HostName 10.0.0.2\n");
            var r = SshConfigImport.Parse("Include *.conf", dir);
            Assert.Equal(2, r.Hosts.Count);
            Assert.Empty(r.Warnings);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string TempPath() => Path.GetTempPath();

    [Theory]
    // 설정 파일 안의 표기 — 역슬래시는 OpenSSH 규칙대로 두 개가 하나로 읽히므로 UNC 는 네 개로 쓴다
    [InlineData(@"\\\\attacker\\share\\x")]
    [InlineData(@"//attacker/share/x")]
    [InlineData(@"\\\\?\\C:\\Windows\\win.ini")]
    [InlineData(@"\\\\.\\pipe\\x")]
    public void 화면에서_고른_ssh_config의_UNC_장치_Include는_건너뛴다(string include)
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "config");
            File.WriteAllText(file, "Include " + include + "\nHost ok\n  HostName 10.0.0.1\n");
            var r = SshConfigImport.ParseFile(file);
            Assert.Single(r.Hosts);
            Assert.Contains(r.Warnings, w => w.Contains("건너뛰었습니다") && w.Contains("네트워크"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Parse_텍스트의_UNC_Include도_기본으로_건너뛴다()
    {
        var r = SshConfigImport.Parse(@"Include \\\\attacker\\share\\*" + "\nHost ok\n  HostName 10.0.0.1\n", TempPath());
        Assert.Single(r.Hosts);
        Assert.Contains(r.Warnings, w => w.Contains("네트워크"));
    }

    // ───────── 5. SelectRows 색인 ─────────

    [Fact]
    public void SelectRows_수천_줄도_빠르고_결과가_같다()
    {
        var rows = Enumerable.Range(0, 5000).Select(i =>
        {
            var h = new ImportedHost { Name = "srv" + i, Address = "10.1." + (i / 250) + "." + (i % 250 + 1), Protocol = Protocol.Ssh };
            var host = ImportMerge.ToHostEntry(h, D);
            return new ImportRow(h, ImportStatus.New, host, null, "");
        }).ToList();
        var select = Enumerable.Range(0, 5000).Select(i => i % 2 == 0 ? "SRV" + i : rows[i].AddressText + ":22").Concat(new[] { "nope" }).ToList();

        var sw = Stopwatch.StartNew();
        var (selected, unmatched) = McpImport.SelectRows(rows, select, updateExisting: false);
        sw.Stop();

        Assert.Equal(5000, selected.Count);
        Assert.Equal(new[] { "nope" }, unmatched);
        Assert.Equal(rows, selected);              // 원래 순서
        Assert.True(sw.ElapsedMilliseconds < 15000, $"{sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void SelectRows_이름_주소_주소포트를_대소문자_무시로_맞춘다()
    {
        var h1 = new ImportedHost { Name = "Web", Address = "10.0.0.1", Protocol = Protocol.Ssh };
        var h2 = new ImportedHost { Name = "db", Address = "db.example.com", Port = 2222, Protocol = Protocol.Ssh };
        var rows = new[] { h1, h2 }.Select(h => new ImportRow(h, ImportStatus.New, ImportMerge.ToHostEntry(h, D), null, "")).ToList();
        var (sel, un) = McpImport.SelectRows(rows, new[] { "WEB", "DB.EXAMPLE.COM:2222" }, false);
        Assert.Equal(2, sel.Count);
        Assert.Empty(un);
        var (sel2, un2) = McpImport.SelectRows(rows, new[] { "10.0.0.1" }, false);
        Assert.Single(sel2);
        Assert.Empty(un2);
    }

    // ───────── 6. YAML 병합 키 ─────────

    [Fact]
    public void Ansible_YAML_병합_키의_변수를_먼저_읽고_명시_키가_덮어쓴다()
    {
        var yaml = """
            all:
              vars:
                base: &base
                  ansible_user: ops
                  ansible_port: 2200
              hosts:
                a:
                  ansible_host: 10.0.0.1
                  <<: *base
                b:
                  ansible_host: 10.0.0.2
                  ansible_user: root
                  <<: *base
            """;
        var r = AnsibleInventoryImport.Parse(yaml);
        var a = r.Hosts.Single(h => h.Name == "a");
        var b = r.Hosts.Single(h => h.Name == "b");
        Assert.Equal("ops", a.Username);
        Assert.Equal(2200, a.Port);
        Assert.Equal("root", b.Username);          // 명시 키 우선
        Assert.Equal(2200, b.Port);
    }

    [Fact]
    public void Ansible_YAML_병합_키_목록은_앞쪽_매핑이_우선이다()
    {
        var yaml = """
            x: &x
              ansible_user: first
            y: &y
              ansible_user: second
              ansible_port: 2201
            all:
              hosts:
                a:
                  ansible_host: 10.0.0.1
                  <<: [*x, *y]
            """;
        var r = AnsibleInventoryImport.Parse(yaml);
        var a = Assert.Single(r.Hosts);
        Assert.Equal("first", a.Username);
        Assert.Equal(2201, a.Port);
    }

    // ───────── 8. ssh_config Resolve 색인 ─────────

    [Fact]
    public void ssh_config_첫_값이_이긴다_색인을_써도_파일_순서가_같다()
    {
        var text = """
            Host web*
              User wild
              Port 2200
            Host web1 db1
              User exact
              HostName 10.0.0.1
            Host WEB1
              Port 2300
              HostName ignored
            Host *
              User star
              HostName 9.9.9.9
            """;
        var r = SshConfigImport.Parse(text, TempPath());
        var web1 = r.Hosts.Single(h => h.Name == "web1");
        Assert.Equal("wild", web1.Username);          // web* 가 앞
        Assert.Equal(2200, web1.Port);
        Assert.Equal("10.0.0.1", web1.Address);       // web1 블록이 WEB1 보다 앞
        var db1 = r.Hosts.Single(h => h.Name == "db1");
        Assert.Equal("exact", db1.Username);
        Assert.Equal("10.0.0.1", db1.Address);
        Assert.Null(db1.Port);
    }

    [Fact]
    public void ssh_config_별칭_블록_수천_개도_빠르다()
    {
        var sb = new StringBuilder("Host *\n  User star\n");
        for (int i = 0; i < 4000; i++) sb.Append("Host h").Append(i).Append("\n  HostName 10.0.").Append(i / 250).Append('.').Append(i % 250).Append('\n');
        var sw = Stopwatch.StartNew();
        var r = SshConfigImport.Parse(sb.ToString(), TempPath());
        sw.Stop();
        Assert.Equal(4000, r.Hosts.Count);
        Assert.All(r.Hosts, h => Assert.Equal("star", h.Username));
        Assert.True(sw.ElapsedMilliseconds < 15000, $"{sw.ElapsedMilliseconds}ms");
    }

    // ───────── 9. 패턴 확장 한도 ─────────

    [Fact]
    public void Ansible_범위_패턴_전체_펼침_횟수가_한도를_넘으면_경고하고_건너뛴다()
    {
        var sb = new StringBuilder("[web]\n");
        for (int i = 0; i < 60; i++) sb.Append("a[1:2000]\n");        // 같은 이름 2000개를 60번 — 호스트는 2000개지만 펼침은 12만 번
        var r = AnsibleInventoryImport.Parse(sb.ToString());
        Assert.Equal(2000, r.Hosts.Count);
        Assert.Contains(r.Warnings, w => w.Contains("범위 패턴"));
    }

    [Fact]
    public void Ansible_호스트_한도에_닿은_뒤_새_범위는_건너뛴다()
    {
        var sb = new StringBuilder("[web]\n");
        sb.AppendLine("a[1:5000]");
        for (int i = 0; i < 100; i++) sb.Append("b").Append(i).Append("x[1:5000]\n");
        var r = AnsibleInventoryImport.Parse(sb.ToString());
        Assert.Equal(AnsibleInventoryImport.MaxHosts, r.Hosts.Count);
        Assert.Contains(r.Warnings, w => w.Contains("5000"));
    }

    [Fact]
    public void Ansible_호스트_한도_뒤에도_이미_있는_호스트는_다른_그룹에_추가된다()
    {
        var r = AnsibleInventoryImport.Parse($"[top]\nh[1:{AnsibleInventoryImport.MaxHosts}]\n[top:children]\nsub\n[sub]\nh[1:3]\nnewcomer[1:3]\n");
        Assert.Equal(AnsibleInventoryImport.MaxHosts, r.Hosts.Count);
        Assert.Equal("top / sub", r.Hosts.First(x => x.Name == "h2").Group);
        Assert.DoesNotContain(r.Hosts, x => x.Name.StartsWith("newcomer"));
    }

    [Fact]
    public void 미리보기_점프_안내는_Apply_와_같은_순서로_먼저_연결된_쪽이_남는다()
    {
        // internal→bastion 먼저, bastion→outer 나중: Apply 는 internal 의 점프가 남고 bastion 의 점프가 비워진다
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(new[] { J("internal", "10.0.0.1", "bastion"), J("bastion", "10.0.0.2", "outer"), J("outer", "10.0.0.3") }, hosts, D);
        Assert.Equal("", plan.Rows[0].Message ?? "");
        Assert.Contains("bastion", plan.Rows[1].Message);
        Assert.Contains("한 단계", plan.Rows[1].Message);
        // 반대 순서: bastion→outer 가 먼저면 internal 의 점프가 비워진다
        var plan2 = ImportMerge.Plan(new[] { J("bastion", "10.0.0.2", "outer"), J("internal", "10.0.0.1", "bastion"), J("outer", "10.0.0.3") }, new List<HostEntry>(), D);
        Assert.Equal("", plan2.Rows[0].Message ?? "");
        Assert.Contains("internal", plan2.Rows[1].Message);
    }

    [Fact]
    public void Ansible_한도_안의_범위는_그대로_펼친다()
    {
        var r = AnsibleInventoryImport.Parse("[web]\nweb[01:03].example.com\nlb\n");
        Assert.Equal(new[] { "web01.example.com", "web02.example.com", "web03.example.com", "lb" }, r.Hosts.Select(h => h.Name).ToArray());
    }

    // ───────── 10. 표 머리글 ─────────

    [Theory]
    [InlineData("Relationship")]
    [InlineData("Support")]
    [InlineData("Transport")]
    [InlineData("Membership")]
    [InlineData("Passport")]
    public void 표_머리글_접미사가_낱말_끝일_뿐이면_열로_보지_않는다(string header)
    {
        var text = "Name\tAddress\t" + header + "\nweb01\t10.0.0.1\tx\n";
        var h = Assert.Single(TableImport.Parse(text).Hosts);
        Assert.Equal("10.0.0.1", h.Address);
        Assert.Null(h.Port);
        Assert.Null(h.Username);
    }

    [Fact]
    public void 표_머리글_Relationship이_IP_열로_덮지_않는다()
    {
        // 주소 열 뒤에 Relationship 이 와도 주소는 Address 열 값
        var h = Assert.Single(TableImport.Parse("Name\tAddress\tRelationship\nweb01\t10.0.0.1\t10.9.9.9\n").Hosts);
        Assert.Equal("10.0.0.1", h.Address);
    }

    [Theory]
    [InlineData("서버 IP", "10.0.0.1", "addr")]
    [InlineData("관리 IP", "10.0.0.1", "addr")]
    [InlineData("SSH 포트", "2222", "port")]
    [InlineData("접속 계정", "ops", "user")]
    [InlineData("Server Port", "2222", "port")]
    [InlineData("포트(SSH)", "2222", "port")]
    [InlineData("Port Number", "2222", "port")]
    [InlineData("DB IP", "10.0.0.1", "addr")]
    [InlineData("WAS IP", "10.0.0.1", "addr")]
    [InlineData("WEB IP", "10.0.0.1", "addr")]
    [InlineData("웹서버 IP", "10.0.0.1", "addr")]
    [InlineData("고정 IP", "10.0.0.1", "addr")]
    [InlineData("서비스 IP", "10.0.0.1", "addr")]
    [InlineData("EIP", "10.0.0.1", "addr")]
    [InlineData("VIP", "10.0.0.1", "addr")]
    [InlineData("NAT IP", "10.0.0.1", "addr")]
    [InlineData("사용자 계정", "ops", "user")]
    public void 표_머리글_흔한_변형은_계속_인식한다(string header, string value, string kind)
    {
        string text = kind == "addr"
            ? $"Name\t{header}\nweb01\t{value}\n"
            : $"Name\tAddress\t{header}\nweb01\t10.0.0.1\t{value}\n";
        var h = Assert.Single(TableImport.Parse(text).Hosts);
        Assert.Equal("10.0.0.1", kind == "addr" ? h.Address : h.Address);
        if (kind == "port") Assert.Equal(2222, h.Port);
        if (kind == "user") Assert.Equal("ops", h.Username);
    }
}
