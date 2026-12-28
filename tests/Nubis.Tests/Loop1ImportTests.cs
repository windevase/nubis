using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프1 가져오기 회귀 테스트 (표 픽스처는 ImportTableFixtureTests)</summary>
public class Loop1ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static ImportedHost H(string name, string address, string? jump = null, string? group = null, string? user = null, int? port = null, bool defaultGroup = false) =>
        new() { Name = name, Address = address, Port = port, Protocol = Protocol.Ssh, Group = group, Username = user, JumpHost = jump, GroupIsDefault = defaultGroup };

    private static ImportApplyResult Import(IEnumerable<ImportedHost> from, List<HostEntry> into, bool update = false, ImportDefaults? d = null)
    {
        var plan = ImportMerge.Plan(from, into, d ?? D);
        return ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected), into, update);
    }

    private static string AllText(ImportResult r) => string.Join("\n", r.Warnings.Concat(
        r.Hosts.Select(h => string.Join("|", h.Name, h.Address, h.Username, h.Group, h.Note, h.Os, h.JumpHost))));

    // ───────── 표 ─────────

    [Fact]
    public void 행_번호는_제목_줄과_sep_줄을_포함한_원본_기준()   // import-01
    {
        var r = TableImport.Parse("서버 목록\n이름\tIP\na\t10.0.0.1\nb\t\n");
        Assert.Contains(r.Warnings, w => w.EndsWith(": 4"));
        var s = TableImport.Parse("sep=,\nname,ip\na,10.0.0.1\nb,\n");
        Assert.Equal("a", Assert.Single(s.Hosts).Name);
        Assert.Contains(s.Warnings, w => w.EndsWith(": 4"));
    }

    [Fact]
    public void 머리글_위에_데이터가_있어도_말없이_버리지_않는다()   // import-01
    {
        var r = TableImport.Parse("gw\t10.0.0.254\n이름\tIP\t계정\na\t10.0.0.1\tops\n");
        Assert.Equal(new[] { "gw", "a" }, r.Hosts.Select(h => h.Name));
    }

    [Fact]
    public void 머리글_없는_표의_NAT_포트는_1씩_늘어도_포트()   // import-01
    {
        var r = TableImport.Parse("web01\t1.2.3.4\t2201\nweb02\t1.2.3.4\t2202\nweb03\t1.2.3.4\t2203\n");
        Assert.Equal(new int?[] { 2201, 2202, 2203 }, r.Hosts.Select(h => h.Port));
    }

    [Fact]
    public void Host_열만_있으면_주소이고_IP_열이_비면_이름_없는_표에서만_Host_를_쓴다()   // import-02
    {
        Assert.Equal("10.0.0.1", Assert.Single(TableImport.Parse("Name,Host\na,10.0.0.1\n").Hosts).Address);
        var noName = TableImport.Parse("Host,IP\nweb01.corp.local,\nweb02,10.0.0.2\n");
        Assert.Equal(new[] { "web01.corp.local", "10.0.0.2" }, noName.Hosts.Select(h => h.Address));
        Assert.Equal("web02", noName.Hosts[1].Name);
        // IP 열이 통째로 비어 있으면 Host 열이 주소
        Assert.Equal("10.0.0.3", Assert.Single(TableImport.Parse("이름,호스트,공인 IP\nc,10.0.0.3,-\n").Hosts).Address);
    }

    [Fact]
    public void 주소_열이_여럿이면_IP_가_우선이고_사설_공인_순서는_열_순서()   // import-02
    {
        var h = Assert.Single(TableImport.Parse("FQDN,IP\nweb01.corp.local,10.0.0.1\n").Hosts);
        Assert.Equal(("web01.corp.local", "10.0.0.1"), (h.Name, h.Address));
        Assert.Equal("10.0.0.2", Assert.Single(TableImport.Parse("이름,사설 IP,공인 IP\na,10.0.0.2,1.2.3.4\n").Hosts).Address);
    }

    [Theory]   // import-03
    [InlineData("-")]
    [InlineData("--")]
    [InlineData(".")]
    [InlineData("-oProxyCommand")]
    public void 글자가_없거나_하이픈으로_시작하는_주소는_오류(string address)
    {
        Assert.False(ImportMerge.IsValidAddress(address));
        var row = Assert.Single(ImportMerge.Plan(new[] { H("x", address) }, new List<HostEntry>(), D).Rows);
        Assert.Equal(ImportStatus.Invalid, row.Status);
    }

    [Fact]
    public void 그룹_칸이_하이픈이면_위_줄의_그룹으로_채우지_않는다()   // import-03
    {
        var r = TableImport.Parse("그룹\t이름\tIP\n운영\ta\t10.0.0.1\n\tb\t10.0.0.2\n-\tc\t10.0.0.3\n\td\t10.0.0.4\n");
        Assert.Equal(new[] { "운영", "운영", null, null }, r.Hosts.Select(h => h.Group));
    }

    [Theory]   // import-12
    [InlineData("Public IPv4 address")]
    [InlineData("Private IP address")]
    [InlineData("Primary IP Address")]
    [InlineData("IPv4 주소")]
    [InlineData("IP:Port")]
    public void IP_주소_머리글_변형(string header)
    {
        var h = Assert.Single(TableImport.Parse($"Name\t{header}\nweb01\t10.0.0.1:2222\n").Hosts);
        Assert.Equal(("web01", "10.0.0.1", 2222), (h.Name, h.Address, h.Port));
    }

    [Fact]
    public void 가져오지_않은_열을_한_줄로_알린다()   // import-12
    {
        var r = TableImport.Parse("No,이름,IP,랙 위치,MAC Address\n1,a,10.0.0.1,A-3,00:11\n");
        var w = Assert.Single(r.Warnings);
        Assert.Contains("랙 위치, MAC Address", w);
        Assert.DoesNotContain("No", w);
    }

    [Theory]   // import-13
    [InlineData("Win2019", true)]
    [InlineData("WIN 2016", true)]
    [InlineData("win server 2022", true)]
    [InlineData("w2k12", true)]
    [InlineData("윈도우 서버", true)]
    [InlineData("Microsoft Windows 11", true)]
    [InlineData("Darwin 22", false)]
    [InlineData("Ubuntu 22.04", false)]
    [InlineData("", false)]
    public void Windows_판정(string os, bool windows)
    {
        Assert.Equal(windows, ImportMerge.IsWindowsOs(os));
        Assert.Equal(windows ? Protocol.Rdp : Protocol.Ssh, ImportMerge.InferProtocol(new ImportedHost { Address = "a", Os = os }));
    }

    [Theory]   // import-21
    [InlineData("root/P@ssw0rd!", "root", true)]
    [InlineData("root : qwer1234", "root", true)]
    [InlineData("root P@ssw0rd!", "root", true)]
    [InlineData("\"root\nqwer1234\"", "root", true)]
    [InlineData("CORP\\admin", "CORP\\admin", false)]
    [InlineData("NT AUTHORITY\\SYSTEM", "NT AUTHORITY\\SYSTEM", false)]
    [InlineData("svc@corp.example.com", "svc@corp.example.com", false)]
    [InlineData("John Smith", "John Smith", false)]
    public void 사용자_칸에_함께_적은_비밀번호를_버린다(string cell, string user, bool warned)
    {
        var r = TableImport.Parse($"이름\tIP\t계정\na\t10.0.0.1\t{cell}\n");
        Assert.Equal(user, Assert.Single(r.Hosts).Username);
        Assert.Equal(warned, r.Warnings.Any(w => w.Contains("사용자 칸")));
        Assert.DoesNotContain("qwer1234", AllText(r));
        Assert.DoesNotContain("P@ssw0rd", AllText(r));
    }

    [Theory]   // import-22
    [InlineData("P@ss1234\t10.0.0.1")]
    [InlineData("10.0.0.1\tqwer1234")]
    [InlineData("10.0.0.1\t22\troot\tqwer1234")]
    public void 머리글_없는_표의_비밀번호는_이름이_되지_않고_안내한다(string line)
    {
        var r = TableImport.Parse(line + "\n");
        Assert.Equal("10.0.0.1", Assert.Single(r.Hosts).Name);
        Assert.Contains(r.Warnings, w => w.Contains("머리글이 없어"));
        Assert.DoesNotContain("1234", AllText(r));
    }

    [Theory]   // import-22
    [InlineData("web #1")]
    [InlineData("웹서버(운영)")]
    [InlineData("R&D-web")]
    public void 기호가_든_평범한_이름은_그대로(string name) =>
        Assert.Equal(name, Assert.Single(TableImport.Parse($"{name}\t10.0.0.1\n").Hosts).Name);

    [Fact]
    public void 비밀번호_열이_먼저_오는_제목_있는_표()   // import-22
    {
        var r = TableImport.Parse("계정 대장\n비밀번호\tIP\t비고\nP@ss1234\t10.0.0.1\t초기 pw: hello\n");
        Assert.Equal("10.0.0.1", Assert.Single(r.Hosts).Name);
        Assert.DoesNotContain("P@ss1234", AllText(r));
        Assert.DoesNotContain("hello", AllText(r));
        Assert.Equal(2, r.Warnings.Count);
    }

    [Theory]   // import-23
    [InlineData("ssh://ops:S3cret@bastion.example.com", "ops@bastion.example.com", true)]
    [InlineData("ops:S3cret@h1:2222", "ops@h1:2222", true)]
    [InlineData("ops:S3,cret@h1:2222,u2@h2", "ops@h1:2222,u2@h2", true)]
    [InlineData("ops:S3@cret@h1", "ops@h1", true)]
    [InlineData("h1:22,u2@h2", "h1:22,u2@h2", false)]
    [InlineData("ssh://ops@[fe80::1]:22/", "ops@[fe80::1]:22", false)]
    [InlineData("bastion 서버", "bastion 서버", false)]
    [InlineData("fe80::1", "fe80::1", false)]
    public void 점프_표기의_비밀번호를_뗀다(string spec, string expected, bool hadPassword)
    {
        Assert.Equal(expected, ImportMerge.CleanJumpSpec(spec, out var pw));
        Assert.Equal(hadPassword, pw);
    }

    [Fact]
    public void 점프_비밀번호는_미리보기_감사로그_문구에_나오지_않는다()   // import-23
    {
        var table = TableImport.Parse("이름,IP,점프\napp,10.0.0.5,ssh://ops:S3cret@bastion.example.com\n");
        var ssh = SshConfigImport.Parse("Host app\n  HostName 10.0.0.5\n  ProxyJump ssh://ops:S3cret@bastion.example.com\n");
        var ansible = AnsibleInventoryImport.Parse("app ansible_host=10.0.0.5 ansible_ssh_common_args='-J ops:S3cret@bastion.example.com'\n");
        foreach (var r in new[] { table, ssh, ansible })
        {
            Assert.Equal("ops@bastion.example.com", Assert.Single(r.Hosts).JumpHost);
            Assert.Contains(r.Warnings, w => w.Contains("점프 서버 표기"));
            var row = Assert.Single(ImportMerge.Plan(r.Hosts, new List<HostEntry>(), D).Rows);
            Assert.DoesNotContain("S3cret", AllText(r) + row.DetailText + McpImport.JumpExtras(row, translate: false));
        }
    }

    // ───────── 합치기 ─────────

    [Fact]
    public void 파서가_붙인_기본_그룹은_기존_그룹을_바꾸지_않는다()   // import-04
    {
        var ssh = SshConfigImport.Parse("Host web\n  HostName 10.0.0.1\n").Hosts;
        var ans = AnsibleInventoryImport.Parse("web ansible_host=10.0.0.1\n").Hosts;
        foreach (var src in new[] { ssh, ans })
        {
            var old = new HostEntry { Label = "old", Address = "10.0.0.1", Port = 22, Protocol = Protocol.Ssh, Group = "Production" };
            Import(src, new List<HostEntry> { old }, update: true);
            Assert.Equal(("web", "Production"), (old.Label, old.Group));
            // "모두 이 그룹으로" 는 그대로 적용, 새 호스트의 그룹도 지금대로
            Import(src, new List<HostEntry> { old }, update: true, D with { GroupOverride = "x" });
            Assert.Equal("x", old.Group);
            var fresh = new List<HostEntry>();
            Import(src, fresh);
            Assert.Contains(fresh[0].Group, new[] { "SSH config", "ungrouped" });
        }
        var grouped = AnsibleInventoryImport.Parse("[web]\nw1 ansible_host=10.0.0.1\n").Hosts;
        Assert.False(grouped[0].GroupIsDefault);
    }

    [Fact]
    public void 자체_비밀번호나_키가_있는_호스트의_사용자명은_갱신하지_않는다()   // import-05
    {
        HostEntry E() => new() { Label = "a", Address = "10.0.0.1", Port = 22, Protocol = Protocol.Ssh, Username = "root" };
        var pw = E(); pw.ProtectedPassword = "x";
        var key = E(); key.KeyPath = @"C:\keys\id";
        var none = E();
        foreach (var e in new[] { pw, key, none }) Import(new[] { H("a", "10.0.0.1", user: "deploy") }, new List<HostEntry> { e }, update: true);
        Assert.Equal(new[] { "root", "root", "deploy" }, new[] { pw.Username, key.Username, none.Username });
    }

    [Fact]
    public void 이미_있음_줄은_갱신한_뒤의_값을_보인다()   // import-16
    {
        var old = new HostEntry { Label = "old", Address = "10.0.0.1", Port = 22, Protocol = Protocol.Ssh, Group = "Production", Username = "root", ProtectedPassword = "x" };
        var hosts = new List<HostEntry> { old };
        var plan = ImportMerge.Plan(new[] { H("10.0.0.1", "10.0.0.1", user: "deploy") }, hosts, D with { GroupPrefix = "가져옴", SshVaultId = Guid.NewGuid() });
        var row = Assert.Single(plan.Rows);
        Assert.Equal(("old", "Production", "root"), (row.NameText, row.GroupText, row.UserText));
        var r = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal(0, r.Updated);
        Assert.Equal((row.NameText, row.GroupText, row.UserText), (old.Label, old.Group, old.Username));
    }

    [Fact]
    public void 다른_점프_서버_뒤의_같은_사설_IP_는_다른_서버()   // import-07
    {
        var src = new[] { H("a-web", "10.0.0.10", "ba"), H("b-web", "10.0.0.10", "bb"), H("ba", "1.1.1.1"), H("bb", "2.2.2.2"), H("a-web-alias", "10.0.0.10", "ops@1.1.1.1") };
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(src, hosts, D);
        Assert.Equal(new[] { ImportStatus.New, ImportStatus.New, ImportStatus.New, ImportStatus.New, ImportStatus.Duplicate }, plan.Rows.Select(r => r.Status));
        ImportMerge.Apply(plan, plan.Rows, hosts, false);
        ImportMerge.Apply(plan, plan.Rows, hosts, false);   // 같은 계획을 두 번 적용해도 한 번만
        Assert.Equal(4, hosts.Count);
        HostEntry Get(string l) => hosts.Single(h => h.Label == l);
        Assert.Equal(Get("ba").Id, Get("a-web").JumpHostId);
        Assert.Equal(Get("bb").Id, Get("b-web").JumpHostId);

        // 다시 가져오면 각자 자기 호스트와 맞는다
        var again = ImportMerge.Plan(src, hosts, D);
        Assert.Same(Get("a-web"), again.Rows[0].Existing);
        Assert.Same(Get("b-web"), again.Rows[1].Existing);
        Assert.DoesNotContain(again.Rows, r => r.Status == ImportStatus.New);
    }

    [Fact]
    public void 점프_서버가_없거나_이름이_같으면_기존_호스트로_본다()   // import-07
    {
        var bastion = new HostEntry { Label = "old-bastion", Address = "9.9.9.9", Port = 22, Protocol = Protocol.Ssh };
        var direct = new HostEntry { Label = "x", Address = "10.0.0.10", Port = 22, Protocol = Protocol.Ssh };
        var moved = new HostEntry { Label = "db", Address = "10.0.0.11", Port = 22, Protocol = Protocol.Ssh, JumpHostId = bastion.Id };
        var plan = ImportMerge.Plan(new[] { H("web", "10.0.0.10", "ba"), H("db", "10.0.0.11", "ba"), H("ba", "1.1.1.1"), H("z", "10.0.0.11", "nowhere") },
            new List<HostEntry> { bastion, direct, moved }, D);
        Assert.Same(direct, plan.Rows[0].Existing);
        Assert.Same(moved, plan.Rows[1].Existing);
        Assert.Equal(ImportStatus.Duplicate, plan.Rows[3].Status);   // 찾지 못한 점프 서버로는 구별하지 않는다
    }

    [Fact]
    public void 중복_줄의_이름으로_적은_점프_서버도_연결된다()   // import-08
    {
        var hosts = new List<HostEntry>();
        var r = Import(new[] { H("bastion-a", "1.1.1.1"), H("bastion-b", "1.1.1.1"), H("app", "10.0.0.5", "bastion-b") }, hosts);
        Assert.Empty(r.Warnings);
        Assert.Equal(hosts.Single(h => h.Label == "bastion-a").Id, hosts.Single(h => h.Label == "app").JumpHostId);
    }

    [Fact]
    public void 미리보기에_연결될_점프_서버와_주소가_보인다()   // import-26
    {
        var plan = ImportMerge.Plan(new[] { H("app", "10.0.0.5", "bastion"), H("bastion", "6.6.6.6", port: 2200), H("lost", "10.0.0.6", "nowhere") }, new List<HostEntry>(), D);
        Assert.Contains("bastion (6.6.6.6:2200)", plan.Rows[0].DetailText);
        Assert.Contains("6.6.6.6", plan.Rows[0].SearchText);
        Assert.Equal("", plan.Rows[0].Message);
        Assert.Equal("", plan.Rows[1].DetailText);
        Assert.Null(plan.Rows[2].JumpText);
    }

    // ───────── 경로 · Ansible · ssh_config ─────────

    [Fact]
    public void 기준_폴더_자신과_그_아래만_네트워크_경로를_허용한다()   // import-06
    {
        Assert.True(ImportPathGuard.IsSameOrUnder(@"\\srv\share\inv", @"\\srv\share\inv\"));
        Assert.True(ImportPathGuard.IsSameOrUnder(@"\\srv\share\inv\group_vars", @"\\SRV\share\inv"));
        Assert.False(ImportPathGuard.IsSameOrUnder(@"\\srv\share\inventory2", @"\\srv\share\inv"));
        Assert.False(ImportPathGuard.IsSameOrUnder(@"\\evil\share\inv", @"\\srv\share\inv"));
        // 접속하지 않고 적힌 경로만으로 거부되는 것들
        var guard = ImportPathGuard.ForBase(@"C:\inv");
        Assert.NotNull(guard(@"\\198.51.100.10\share\x"));
        Assert.NotNull(guard("//198.51.100.10/share/x"));
        Assert.NotNull(guard(@"\??\UNC\198.51.100.10\share\x"));
        Assert.Null(guard(@"C:\inv\group_vars"));
        Assert.Equal("막음", ImportPathGuard.ForBase(@"C:\inv", _ => "막음")(@"C:\inv\a"));
        Assert.NotNull(ImportPathGuard.ForBase(@"\\srv\share\inv")(@"\\198.51.100.10\share\inv\x"));
    }

    [Fact]
    public void 네트워크_공유의_인벤토리와_ssh_config_도_옆_파일을_읽는다()   // import-06
    {
        var dir = Directory.CreateTempSubdirectory("nubis-imp-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "group_vars"));
            File.WriteAllText(Path.Combine(dir, "hosts"), "[web]\nw1 ansible_host=10.0.0.1\n");
            File.WriteAllText(Path.Combine(dir, "group_vars", "web.yml"), "ansible_user: deploy\nansible_port: 2222\n");
            File.WriteAllText(Path.Combine(dir, "config"), "Include extra*\n");
            File.WriteAllText(Path.Combine(dir, "extra1"), "Host e1\n  HostName 10.0.0.9\n");
            var unc = @"\\localhost\" + dir[0] + "$" + dir[2..];
            if (!Directory.Exists(unc)) { Console.Error.WriteLine("[테스트 건너뜀] 관리 공유(C$)가 꺼져 있음"); return; }   // 러너에 없을 수 있어 필수 모드에서도 실패시키지 않는다

            var r = AnsibleInventoryImport.ParseFile(Path.Combine(unc, "hosts"));
            var h = Assert.Single(r.Hosts);
            Assert.Equal(("deploy", 2222), (h.Username, h.Port));
            Assert.Equal("e1", Assert.Single(SshConfigImport.ParseFile(Path.Combine(unc, "config")).Hosts).Name);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 막힌_변수_폴더와_와일드카드_Include_는_경고를_남긴다()   // import-06
    {
        var dir = Directory.CreateTempSubdirectory("nubis-imp-").FullName;
        try
        {
            var a = AnsibleInventoryImport.Parse("w1\n", dir, p => p.EndsWith("group_vars") ? "차단" : null);
            Assert.Contains(a.Warnings, w => w.Contains("group_vars") && w.Contains("차단"));
            File.WriteAllText(Path.Combine(dir, "x1"), "Host e\n");
            var s = SshConfigImport.Parse("Include x*\n", dir, p => p.EndsWith("x1") ? "차단" : null);
            Assert.Contains(s.Warnings, w => w.Contains("x1") && w.Contains("차단"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ansible_동적_인벤토리_설정은_안내만_한다()   // import-17
    {
        foreach (var text in new[] { "plugin: amazon.aws.aws_ec2\nregions:\n  - ap-northeast-2\n", "---\nplugin: amazon.aws.aws_ec2\nregions: [a]\n" })
        {
            var r = AnsibleInventoryImport.Parse(text);
            Assert.Empty(r.Hosts);
            Assert.Contains("--list", Assert.Single(r.Warnings));
        }
    }

    [Fact]
    public void Ansible_list_JSON_을_읽는다()   // import-17
    {
        const string json = """
            {
              "_meta": { "hostvars": {
                "web1": { "ansible_host": "10.0.0.1", "ansible_user": "ec2-user", "ansible_port": 2222, "ansible_password": "S3cret" },
                "win1": { "ansible_host": "10.0.0.2", "ansible_connection": "winrm" } } },
              "all": { "children": ["ungrouped", "prod", "win"] },
              "prod": { "children": ["web"] },
              "web": { "hosts": ["web1"] },
              "win": ["win1"]
            }
            """;
        var r = AnsibleInventoryImport.Parse(json);
        Assert.Equal(2, r.Hosts.Count);
        var web = r.Hosts.Single(h => h.Name == "web1");
        Assert.Equal(("10.0.0.1", 2222, "ec2-user", "prod / web"), (web.Address, web.Port, web.Username, web.Group));
        var win = r.Hosts.Single(h => h.Name == "win1");
        Assert.Equal(("10.0.0.2", Protocol.Rdp, "win"), (win.Address, win.Protocol, win.Group));
        Assert.DoesNotContain("S3cret", AllText(r));
    }

    [Fact]
    public void group_vars_all_은_인벤토리_안_그룹_변수보다_우선()   // import-20 (Ansible 문서의 변수 우선순위 3 < 4 < 6 < 8 < 9)
    {
        var dir = Directory.CreateTempSubdirectory("nubis-imp-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "group_vars"));
            File.WriteAllText(Path.Combine(dir, "group_vars", "all.yml"), "ansible_user: file_all\nansible_port: 2201\n");
            File.WriteAllText(Path.Combine(dir, "group_vars", "db.yml"), "ansible_user: file_db\n");
            var r = AnsibleInventoryImport.Parse(
                "[web]\nw1\nw2 ansible_user=inline_host\n[db]\nd1\n[extra]\nd1\n[web:vars]\nansible_user=inv_web\n[db:vars]\nansible_port=2299\n[all:vars]\nansible_port=1\n", dir);
            (string?, int?) Of(string n) { var h = r.Hosts.Single(x => x.Name == n); return (h.Username, h.Port); }
            Assert.Equal(("file_all", 2201), Of("w1"));
            Assert.Equal(("inline_host", 2201), Of("w2"));
            Assert.Equal(("file_db", 2201), Of("d1"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]   // import-19
    [InlineData("ssh -W %h:%p bastion", "bastion")]
    [InlineData("ssh -q -p 2222 ops@bastion nc %h %p", "ops@bastion:2222")]
    [InlineData(@"C:\Windows\System32\OpenSSH\ssh.exe -W %h:%p %r@bastion", "bastion")]
    [InlineData("\"ssh -W %h:%p bastion\"", "bastion")]
    [InlineData("ssh -W 10.0.0.9:22 bastion", null)]
    [InlineData("aws ssm start-session --target %h", null)]
    [InlineData("none", null)]
    public void ProxyCommand_의_ssh_점프를_점프_서버로(string command, string? jump)
    {
        var r = SshConfigImport.Parse($"Host app\n  HostName 10.0.0.5\n  ProxyCommand {command}\nHost bastion\n  HostName 1.1.1.1\n");
        Assert.Equal(jump, r.Hosts[0].JumpHost);
        Assert.Equal(jump == null && command != "none", r.Warnings.Any(w => w.Contains("ProxyCommand")));
    }

    // ───────── mRemoteNG ─────────

    [Fact]
    public void mRemoteNG_RD_게이트웨이를_상속까지_풀어_옮긴다()   // import-18
    {
        const string xml = """
            <Connections>
              <Node Name="F" Type="Container" RDGatewayUsageMethod="Always" RDGatewayHostname="gw.corp.com">
                <Node Name="a" Type="Connection" Hostname="10.0.0.1" Protocol="RDP" InheritRDGatewayUsageMethod="true" InheritRDGatewayHostname="true" Descr="메모" />
                <Node Name="s" Type="Connection" Hostname="10.0.0.2" Protocol="SSH2" InheritRDGatewayUsageMethod="true" InheritRDGatewayHostname="true" />
              </Node>
              <Node Name="b" Type="Connection" Hostname="10.0.0.3" Protocol="RDP" RDGatewayUsageMethod="Never" RDGatewayHostname="gw.corp.com" />
              <Node Name="c" Type="Connection" Hostname="10.0.0.4" Protocol="RDP" RDGatewayUsageMethod="Detect" RDGatewayHostname="bad host/x" />
            </Connections>
            """;
        var r = MRemoteNgImport.Parse(xml);
        Assert.Equal(new[] { "gw.corp.com", null, null, null }, r.Hosts.Select(h => h.RdpGateway));
        Assert.Contains("gw.corp.com", r.Hosts[0].Note);
        Assert.Contains("메모", r.Hosts[0].Note);
        Assert.StartsWith("c:", Assert.Single(r.Warnings));
        // 게이트웨이는 등록 전 위험 확인 대상이다 (.rdp 와 같음)
        var plan = ImportMerge.Plan(r.Hosts, new List<HostEntry>(), D);
        Assert.Single(ImportHostsDialog.RdpRiskLines(plan.Rows));
    }

    [Fact]
    public void mRemoteNG_속성이_너무_많으면_바로_거부한다()   // import-25 · sec-input-05
    {
        string Doc(int n)
        {
            var sb = new StringBuilder("<Connections><Node Name=\"a\" Type=\"Connection\" Hostname=\"10.0.0.1\" Protocol=\"RDP\"");
            for (int i = 0; i < n; i++) sb.Append(" x").Append(i).Append("=\"\"");
            return sb.Append("/></Connections>").ToString();
        }
        Assert.Single(MRemoteNgImport.Parse(Doc(500)).Hosts);
        var huge = Doc(200_000);
        var sw = Stopwatch.StartNew();
        var r = MRemoteNgImport.Parse(huge);
        Assert.Empty(r.Hosts);
        Assert.Contains(MRemoteNgImport.MaxAttributes.ToString(), Assert.Single(r.Warnings));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), sw.Elapsed.ToString());   // 고치기 전에는 20초 이상
    }

    // ───────── Active Directory (import-10 · sec-system-03) ─────────

    [Fact]
    public void AD_연결_실패_안내에_확인할_것과_389_지정_방법이_있다()
    {
        foreach (var tls in new[] { true, false })
        {
            var m = ActiveDirectoryImport.ConnectFailureMessage("dc1.corp.com", 636, tls);
            Assert.Contains("dc1.corp.com:636", m);
            Assert.Contains("인증서", m);
            Assert.Contains("dc1.corp.com:389", m);
        }
        Assert.Contains("[fe80::1]:389", ActiveDirectoryImport.ConnectFailureMessage("fe80::1", 636, false));
        Assert.DoesNotContain("LDAPS", ActiveDirectoryImport.ConnectFailureMessage("dc1", 389, false));
        Assert.Contains("389", ActiveDirectoryImport.PlainPortWarning(389));
    }

    [Fact]
    public async System.Threading.Tasks.Task AD_636_에_닿지_않으면_389_로_낮추지_않고_안내한다()
    {
        // 127.0.0.2 는 이 PC 안에서만 — 636 을 듣는 프로그램이 없으므로 바로 거부된다
        var o = new AdImportOptions("corp.example.com", "127.0.0.2", null, null, true, null, true, true, null, false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ActiveDirectoryImport.FetchAsync(o, default));
        Assert.Contains("127.0.0.2:636", ex.Message);
        Assert.Contains("127.0.0.2:389", ex.Message);
    }
}
