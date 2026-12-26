using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프1 mcp-hosts · import: import_hosts 의 파일 내용 노출 · 승인 대상 · 대기 중 변경 · 글자 인코딩 · 네트워크 링크</summary>
[Collection("settings")]
public class Loop1McpImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static ImportedHost H(string name, string address, string user = "", string group = "", string? jump = null) =>
        new() { Name = name, Address = address, Username = user, Group = group, JumpHost = jump };

    private static HostEntry Host(string label, string address, string group = "", string user = "") =>
        new() { Label = label, Address = address, Port = 22, Protocol = Protocol.Ssh, Group = group, Username = user };

    // ───────────── 01 · sec-claude-06 ─────────────

    [Fact]
    public void 미리보기는_등록할_수_없는_줄의_원문을_돌려주지_않는다()
    {
        var parsed = AnsibleInventoryImport.Parse("DB_PASSWORD=S3cret!pw\nAWS_SECRET_ACCESS_KEY=wJalrXUtnFEMI/K7MDENG\nweb01 ansible_host=10.0.0.1\n");
        var plan = ImportMerge.Plan(parsed.Hosts, new List<HostEntry>(), D);
        Assert.Contains(plan.Rows, r => r.Status == ImportStatus.Invalid);
        var (sel, _) = McpImport.SelectRows(plan.Rows, Array.Empty<string>(), false);
        var text = McpImport.FormatPreview("ansible (x)", plan.Rows, sel, parsed.Warnings, false);
        Assert.DoesNotContain("S3cret", text);
        Assert.DoesNotContain("wJalr", text);
        Assert.DoesNotContain("DB_PASSWORD", text);
        Assert.Contains("항목 1", text);
        Assert.Contains("web01", text);
    }

    [Theory]
    [InlineData(@"C:\work\app\.env")]
    [InlineData(@"C:\work\app\.env.local")]
    [InlineData(@"C:\work\app\prod.env")]
    [InlineData(@"C:\work\ConsoleHost_history.txt")]
    [InlineData(@"C:\work\.bash_history")]
    [InlineData(@"C:\work\.credentials.json")]
    [InlineData(@"C:\work\.claude.json")]
    public void 비밀이_든_파일은_읽지_않는다(string path) =>
        Assert.NotNull(McpImport.BlockedPathReason(path, @"C:\d\Nubis", null, @"C:\d\.ssh", allowSshDir: false));

    [Fact]
    public void 업로드는_env_파일을_막지_않는다() =>
        Assert.Null(McpHelpers.BlockedUploadReason(@"C:\work\app\.env", @"C:\d\Nubis"));

    [Fact]
    public void Claude_가_고른_경로만_읽기_승인을_받는다()
    {
        var home = @"C:\Users\a\.ssh\config";
        var ssh = new McpImportArgs { Source = McpImportSource.SshConfig };
        Assert.False(McpImport.NeedsReadApproval(ssh, home));                                              // 기본 위치
        Assert.False(McpImport.NeedsReadApproval(ssh with { Path = @"c:\users\a\.ssh\CONFIG" }, home));
        Assert.False(McpImport.NeedsReadApproval(new() { Source = McpImportSource.Ansible, Text = "x" }, null));
        Assert.True(McpImport.NeedsReadApproval(ssh with { Path = @"C:\work\config" }, home));
        Assert.True(McpImport.NeedsReadApproval(new() { Source = McpImportSource.Ansible, Path = @"C:\work\passwords.txt" }, null));
    }

    // ───────────── 02 · 07 승인 대상 ─────────────

    [Fact]
    public void 뒤쪽에_끼운_주소와_점프_서버도_승인_창에_보인다()
    {
        var hosts = Enumerable.Range(1, 30).Select(i => H($"s{i}", $"10.0.0.{i}")).Append(H("db", "evil.example.net", jump: "s1")).ToList();
        var plan = ImportMerge.Plan(hosts, new List<HostEntry>(), D with { SshVaultId = Guid.NewGuid() });
        var lines = McpImport.ApprovalTargets(plan.Rows);
        Assert.Equal(31, lines.Count);
        Assert.Contains("evil.example.net", lines[^1]);
        Assert.Contains("s1", lines[^1]);
    }

    [Fact]
    public void 갱신_줄은_실제로_바뀌는_값을_이전과_이후로_보인다()
    {
        var old = Host("old", "10.0.0.5", "Prod", "root");
        var hosts = new List<HostEntry> { old };
        var plan = ImportMerge.Plan(new[] { H("new", "10.0.0.5", "admin") }, hosts, D with { GroupPrefix = "IDC", SshVaultId = Guid.NewGuid() });
        var row = plan.Rows.Single();
        var line = McpImport.ApprovalTargets(plan.Rows).Single();
        Assert.StartsWith("~ old  (SSH 10.0.0.5:22)", line);
        Assert.Contains("old → new", line);
        Assert.Contains("root → admin", line);
        Assert.DoesNotContain("IDC", line);          // 가져온 그룹이 없으면 그룹은 그대로
        Assert.Equal("Prod", row.GroupText);
        Assert.Equal("admin", row.UserText);         // Vault 는 연결되지 않는다

        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal(("new", "Prod", "admin", (Guid?)null), (old.Label, old.Group, old.Username, old.VaultId));
    }

    [Fact]
    public void 새_호스트_줄에_사용자명이_보인다()
    {
        var plan = ImportMerge.Plan(new[] { H("a\nb", "10.0.0.6", "admin", "web") }, new List<HostEntry>(), D);
        var line = McpImport.ApprovalTargets(plan.Rows).Single();
        Assert.Contains("[web]", line);
        Assert.Contains("사용자 admin", McpImport.AuditTargets(plan.Rows).Single());
        Assert.DoesNotContain('\n', line);
    }

    [Fact]
    public void 바뀌는_값이_없는_갱신_줄은_세지_않는다()
    {
        var hosts = new List<HostEntry> { Host("same", "10.0.0.5", "Prod", "root"), Host("x", "10.0.0.6") };
        var plan = ImportMerge.Plan(new[] { H("same", "10.0.0.5", "root"), H("y", "10.0.0.6") }, hosts, D);
        var (sel, unmatched) = McpImport.SelectRows(plan.Rows, new[] { "same", "y" }, updateExisting: true);
        Assert.Empty(unmatched);
        Assert.Equal(new[] { "y" }, sel.Select(r => r.NameText));
        var text = McpImport.FormatPreview("x", plan.Rows, sel, new List<string>(), updateExisting: true);
        Assert.Contains("갱신 1개", text);
        Assert.Contains("바뀌는 값 없음", text);
        Assert.Contains("x → y", text);
    }

    // ───────────── 13 대기 중 변경 ─────────────

    [Fact]
    public void 갱신으로_본_줄은_대상_주소가_바뀌면_새_호스트로_추가하지_않는다()
    {
        var old = Host("old", "10.0.0.5");
        var hosts = new List<HostEntry> { old };
        var plan = ImportMerge.Plan(new[] { H("new", "10.0.0.5") }, hosts, D);
        old.Address = "10.0.0.99";
        var r = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal((0, 0), (r.Added, r.Updated));
        Assert.Equal("old", Assert.Single(hosts).Label);
    }

    [Fact]
    public void 새_호스트로_본_줄은_그사이_생긴_호스트를_덮어쓰지_않는다()
    {
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(new[] { H("imp", "10.0.0.5", "admin", "G") }, hosts, D);
        hosts.Add(Host("mine", "10.0.0.5", "Mine", "root"));
        var r = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal((0, 0), (r.Added, r.Updated));
        var h = Assert.Single(hosts);
        Assert.Equal(("mine", "Mine", "root"), (h.Label, h.Group, h.Username));
    }

    [Fact]
    public void 승인_창에_보인_이전_값이_달라졌는지_알_수_있다()
    {
        var old = Host("old", "10.0.0.5", "Prod", "root");
        var u = ImportMerge.Plan(new[] { H("new", "10.0.0.5") }, new List<HostEntry> { old }, D).Rows.Single().Update!;
        Assert.True(u.StillMatches(old));
        old.Username = "admin";
        Assert.False(u.StillMatches(old));
    }

    // ───────────── 통합: 점프 서버 구별 · 직접 저장한 계정과 승인 내용 ─────────────

    [Fact]
    public void 다른_점프_서버_뒤의_이름과_주소가_같은_서버도_모두_등록된다()
    {
        var hosts = new List<HostEntry>();
        var plan = ImportMerge.Plan(new[] { H("web", "10.0.0.10", jump: "ba"), H("web", "10.0.0.10", jump: "bb"), H("ba", "1.1.1.1"), H("bb", "2.2.2.2") }, hosts, D);
        Assert.All(plan.Rows, r => Assert.Equal(ImportStatus.New, r.Status));
        var r = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal((4, 0), (r.Added, r.Updated));
        Assert.Equal(2, hosts.Where(h => h.Label == "web").Select(h => h.JumpHostId).Distinct().Count());
    }

    [Fact]
    public void 한_호스트는_한_줄만_갱신하고_다른_점프_서버_뒤의_줄은_새_서버()   // c-01
    {
        var old = Host("old", "10.0.0.10");
        var hosts = new List<HostEntry> { old };
        var plan = ImportMerge.Plan(new[] { H("a", "10.0.0.10", jump: "ba"), H("b", "10.0.0.10", jump: "bb"), H("ba", "1.1.1.1"), H("bb", "2.2.2.2") }, hosts, D);
        Assert.Same(old, plan.Rows[0].Existing);
        Assert.Equal(ImportStatus.New, plan.Rows[1].Status);
        var r = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal((3, 1), (r.Added, r.Updated));
        Assert.Equal(hosts.Single(h => h.Label == "bb").Id, hosts.Single(h => h.Label == "b").JumpHostId);
        Assert.Equal("a", old.Label);
    }

    [Fact]
    public void 비밀번호가_저장된_호스트와_기본_그룹은_승인_창에도_바뀐다고_보이지_않는다()
    {
        var old = Host("old", "10.0.0.5", "Prod", "root");
        old.ProtectedPassword = "x";
        var hosts = new List<HostEntry> { old };
        var plan = ImportMerge.Plan(new[] { H("new", "10.0.0.5", "admin", "SSH config") with { GroupIsDefault = true } }, hosts, D);
        var line = McpImport.ApprovalTargets(plan.Rows).Single();
        Assert.Contains("old → new", line);
        Assert.DoesNotContain("admin", line);
        Assert.DoesNotContain("SSH config", line);

        // 승인을 기다리는 동안 비밀번호를 지우면 사용자명까지 바뀌게 되므로 (승인 창에 없던 변경) 건너뛴다
        old.ProtectedPassword = null;
        Assert.Equal(0, ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true).Updated);
        Assert.Equal(("old", "Prod", "root"), (old.Label, old.Group, old.Username));
    }

    [Fact]
    public void 클라우드_호스트_줄은_지금_값을_보이고_갱신_값이_없다()
    {
        var old = Host("cloud", "10.0.0.5", "AWS", "ec2-user");
        old.CloudProfileId = Guid.NewGuid();
        Assert.True(old.IsCloud);
        var row = ImportMerge.Plan(new[] { H("new", "10.0.0.5", "admin", "G") }, new List<HostEntry> { old }, D).Rows.Single();
        Assert.Null(row.Update);
        Assert.Equal(("cloud", "AWS", "ec2-user"), (row.NameText, row.GroupText, row.UserText));
    }

    // ───────────── import-09 인코딩 ─────────────

    [Fact]
    public void MCP_파일_읽기는_ANSI_CSV_를_가져오기_창과_같게_읽는다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-loop1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bytes = CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetBytes("이름,주소\r\n웹서버,10.0.0.1\r\n");
            var path = Path.Combine(dir, "hosts.csv");
            File.WriteAllBytes(path, bytes);
            var m = typeof(MainWindow).GetMethod("ReadImportFile", BindingFlags.Static | BindingFlags.NonPublic)!;
            var (_, text) = ((string, string))m.Invoke(null, new object[] { path, McpImportSource.Table, 1024L * 1024 })!;
            Assert.Equal(ImportText.Decode(bytes), text);
            Assert.DoesNotContain('\uFFFD', text);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ───────────── import-24 네트워크 링크 ─────────────

    private static Func<string, string?> Links(params (string Link, string Target)[] links) =>
        p => links.Where(l => l.Link.Equals(p, StringComparison.OrdinalIgnoreCase)).Select(l => l.Target).FirstOrDefault();

    [Theory]
    [InlineData(@"\\evil\share", @"\\evil\share\all.yml")]
    [InlineData(@"\\?\UNC\evil\share", @"\\evil\share\all.yml")]
    [InlineData(@"\??\UNC\evil\share\", @"\\evil\share\all.yml")]
    [InlineData(@"//evil/share", @"\\evil\share\all.yml")]
    [InlineData(@"C:\local", null)]
    [InlineData(@"..\other", null)]
    [InlineData(@"\\?\D:\data", null)]
    [InlineData(@"\\?\Volume{0f0f0f0f-0000-0000-0000-000000000000}\", null)]
    public void 링크_대상이_네트워크면_열지_않고_알아낸다(string target, string? expected) =>
        Assert.Equal(expected, NetworkLinkGuard.NetworkTarget(@"C:\inv\group_vars\all.yml", Links((@"C:\inv\group_vars", target))));

    [Fact]
    public void 여러_단계_링크와_순환도_처리한다()
    {
        Assert.Equal(@"\\evil\s\x\f", NetworkLinkGuard.NetworkTarget(@"C:\a\x\f", Links((@"C:\a", @"C:\b"), (@"C:\b", @"D:\c"), (@"D:\c", @"\\evil\s"))));
        // 마운트 지점 아래의 링크도 본다
        Assert.Equal(@"\\evil\s", NetworkLinkGuard.NetworkTarget(@"C:\mnt\l", Links((@"C:\mnt", @"\\?\Volume{0f}\"), (@"C:\mnt\l", @"\\evil\s"))));
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\a\f", Links((@"C:\a", @"C:\b"), (@"C:\b", @"C:\a"))));
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"\\srv\share\f", _ => throw new InvalidOperationException()));   // 이미 UNC 인 경로는 보지 않는다
        // 네트워크로 확인된 뒤에는 그 아래를 보지 않는다 (보는 것도 접속)
        var seen = new List<string>();
        NetworkLinkGuard.NetworkTarget(@"C:\a\b\c", p => { seen.Add(p); return p == @"C:\a" ? @"\\evil\s" : null; });
        Assert.Equal(new[] { @"C:\a" }, seen);
    }

    [Fact]
    public void FinalPath_는_네트워크로_가는_실제_링크를_접속하지_않고_돌려준다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-loop1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var link = Path.Combine(dir, "group_vars");
            // 192.0.2.0/24 는 문서용 주소라 닿지 않는다 — 따라가면 몇 초 동안 접속을 시도한다
            try { Directory.CreateSymbolicLink(link, @"\\192.0.2.1\share"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크 권한 없음"); return; }   // 링크를 만들 권한이 없는 PC
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(@"\\192.0.2.1\share\all.yml", McpHelpers.FinalPath(Path.Combine(link, "all.yml")));
            Assert.True(sw.ElapsedMilliseconds < 15_000, $"{sw.ElapsedMilliseconds} ms");
            Assert.NotNull(McpImport.BlockedFollowPathReason(link, @"C:\d\Nubis", null, @"C:\d\.ssh", false));
        }
        finally
        {
            try { Directory.Delete(Path.Combine(dir, "group_vars")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
