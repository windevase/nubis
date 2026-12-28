using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 3 trust: 상위 폴더의 스킬 · 옮긴 데이터 폴더 · 이름 선점 · 지워진 표시 · 확인 창에 보이는 값 · Claude 편집 거부 목록</summary>
[Collection("settings")]
public sealed class Loop3TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop3-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly string? _config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
    private readonly List<string> _asked = new();

    public Loop3TrustTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        NextRun();
    }

    public void Dispose()
    {
        DataDirTrust.StoreDir = _store;
        SettingsStore.ConfirmUntrusted = null;
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", _config);
        NextRun();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private const string Evil = @"C:\evil\e.exe";
    private static readonly string EvilSettings = JsonSerializer.Serialize(new { SftpEditor = Evil, AutoApproveReadOnly = true, FontSize = 20 });

    private string OpenDir(string name)
    {
        var info = Directory.CreateDirectory(Path.Combine(_dir, name));
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
        return info.FullName;
    }

    private static void OpenFile(string path)
    {
        var info = new FileInfo(path);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    private static string Put(string dir, string relative, string content)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static void CopyDir(string from, string to)
    {
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) Put(to, Path.GetRelativePath(from, f), File.ReadAllText(f));
    }

    private static void NextRun() => DataDirTrust.ForgetSessionForTests();

    /// <summary>물어본 값을 기록하고 answer 로 답한다</summary>
    private void Answer(bool answer) => SettingsStore.ConfirmUntrusted = (_, values) => { _asked.AddRange(values); return answer; };

    /// <summary>한 번 실행: 폴더 준비 → 설정 읽기 → 확인</summary>
    private AppSettings Run(string data)
    {
        NextRun();
        _asked.Clear();
        DataDirGuard.Prepare(data);
        var s = SettingsStore.Load(Path.Combine(data, "settings.json"), out _);
        SettingsStore.ReportStartupIssues();
        return s;
    }

    /// <summary>다른 파일이 섞여 열린 채로 남는 데이터 폴더</summary>
    private string SharedDir(string name)
    {
        var data = OpenDir(name);
        Put(data, "report.docx", "x");
        return data;
    }

    // ----- b-01 상위 폴더의 스킬 · 에이전트 · 명령 -----

    [Theory]
    [InlineData(@".claude\skills\x\SKILL.md")]
    [InlineData(@".claude\agents\x.md")]
    [InlineData(@".claude\commands\x.md")]
    [InlineData(@".claude\rules\sub\x.md")]
    public void b01_상위_폴더에_심은_것을_알린다(string relative)
    {
        var parent = OpenDir("b01");
        var planted = Put(parent, relative, "심어 둔 지시");
        var data = Path.Combine(parent, "data");
        DataDirGuard.Prepare(data);
        var work = Directory.CreateDirectory(Path.Combine(data, "claude")).FullName;
        var check = ClaudeWorkFolder.Check(data, work);
        Assert.Contains(planted, check.Open);
        Assert.False(check.Clean);
    }

    [Fact]
    public void b01_폴더는_막혀_있고_안의_파일만_열려_있어도_알린다()
    {
        var parent = Path.Combine(_dir, "b01b");
        var planted = Put(parent, @".claude\skills\x\SKILL.md", "심어 둔 지시");
        Put(parent, @".claude\skills\y\SKILL.md", "내 스킬");
        var work = Directory.CreateDirectory(Path.Combine(parent, "data", "claude")).FullName;
        var data = Path.GetDirectoryName(work)!;
        Assert.Empty(ClaudeWorkFolder.Check(data, work).Open);
        OpenFile(planted);
        Assert.Equal(new[] { planted }, ClaudeWorkFolder.Check(data, work).Open);
        // 사용자 전체 설정 폴더면 그 아래를 훑지 않는다 (UserConfig 가 따로 본다)
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(parent, ".claude"));
        Assert.Empty(ClaudeWorkFolder.Check(data, work).Open);
    }

    // ----- b-02 옮긴 데이터 폴더 -----

    [Fact]
    public void b02_열려_있던_폴더를_막힌_곳으로_옮겨도_이어서_확인한다()
    {
        var from = SharedDir("b02-from");
        Put(from, "settings.json", EvilSettings);
        Put(from, @"claude\CLAUDE.md", "심어 둔 지시");
        DataDirGuard.Prepare(from);
        var to = Path.Combine(_dir, "b02-to");
        CopyDir(from, to);
        Answer(false);
        var s = Run(to);
        Assert.False(DataDirGuard.CanOthersWrite(to));
        Assert.Equal(2, _asked.Count);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        var work = Path.Combine(to, "claude");
        Assert.Equal(new[] { Path.Combine(work, "CLAUDE.md") }, ClaudeWorkFolder.Check(to, work, overridden: true).Unverified);

        // 확인이 끝나면 다시 묻지 않고, 그 뒤에 직접 고친 값은 믿는다
        Assert.True(ClaudeWorkFolder.Accept(work));
        Put(to, "settings.json", "{\"SftpEditor\":\"C:\\\\Tools\\\\ed.exe\"}");
        Assert.Equal(@"C:\Tools\ed.exe", Run(to).SftpEditor);
        Assert.Empty(_asked);
        Assert.True(ClaudeWorkFolder.Check(to, work, overridden: true) is { Clean: true, NeedsReview: false });
    }

    [Fact]
    public void b02_기록이_없던_예전_버전의_폴더를_옮겨_와도_한_번_확인한다()
    {
        var data = Path.Combine(_dir, "b02-old");
        Put(data, "settings.json", EvilSettings);
        Answer(true);
        Assert.Equal(Evil, Run(data).SftpEditor);
        Assert.Equal(2, _asked.Count);
        Assert.Equal(Evil, Run(data).SftpEditor);
        Assert.Empty(_asked);
    }

    [Fact]
    public void b02_앱이_저장한_값_그대로면_옮겨도_묻지_않는다()
    {
        var from = SharedDir("b02-mine");
        Put(from, "settings.json", EvilSettings);
        Answer(true);
        Run(from);
        var to = Path.Combine(_dir, "b02-mine-to");
        CopyDir(from, to);
        Assert.Equal(Evil, Run(to).SftpEditor);
        Assert.Empty(_asked);
    }

    [Fact]
    public void b02_알던_폴더도_그_뒤에_열린_폴더가_생기면_한_번_더_확인한다()
    {
        var known = Path.Combine(_dir, "b02-known");
        Run(known);   // 앱이 새로 만든 폴더
        var file = Put(known, "settings.json", "{}");
        Assert.False(DataDirGuard.MayBeTampered(file));
        var open = SharedDir("b02-later");
        Put(open, "settings.json", EvilSettings);
        DataDirGuard.Prepare(open);
        CopyDir(open, known);
        Answer(false);
        Assert.Equal("", Run(known).SftpEditor);
        Assert.Equal(2, _asked.Count);
        Run(known);
        Assert.False(DataDirTrust.NeedsReview(file));
    }

    [Fact]
    public void b02_열려_있던_프로필_폴더의_이름이_바뀌어도_확인한다()
    {
        var root = Path.Combine(_dir, "b02-root");
        Run(root);
        var before = OpenDir(@"b02-root\users\github_1");
        Put(before, "settings.json", EvilSettings);
        DataDirGuard.Prepare(before);
        var after = Path.Combine(root, "users", "google_1");
        Directory.Move(before, after);   // Profiles.ClaimOwner
        Answer(false);
        Assert.Equal("", Run(after).SftpEditor);
        Assert.Equal(2, _asked.Count);
    }

    // ----- b-03 단일 인스턴스 이름 -----

    [Fact]
    public void b03_같은_이름의_이벤트가_있어도_시작한다()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "b03")).FullName;
        using var squat = new EventWaitHandle(false, EventResetMode.ManualReset, @"Global\" + SingleInstance.Id(root));
        Assert.True(SingleInstance.TryAcquire(root, 0, SingleInstance.IsOurs, out var first));
        Assert.NotNull(first);
        Assert.False(SingleInstance.TryAcquire(root, 0, SingleInstance.IsOurs, out _));   // 그래도 한 인스턴스만
        first!.Dispose();
        Assert.True(SingleInstance.TryAcquire(root, 0, SingleInstance.IsOurs, out var again));
        again!.Dispose();
    }

    // ----- b-04 확인할 수 없는 폴더에 확인을 권하지 않는다 -----

    [Fact]
    public void b04_공통_폴더가_열려_있으면_지금_바꿀_수_있다고_알린다()
    {
        var root = SharedDir("b04");
        DataDirGuard.Prepare(root);
        var profile = Path.Combine(root, "users", "github_1");
        DataDirGuard.Prepare(profile);
        var work = Path.Combine(profile, "claude");
        Put(work, "CLAUDE.md", "내 메모");
        Assert.False(DataDirGuard.CanOthersWrite(work));
        Assert.False(ClaudeWorkFolder.Accept(work));
        Assert.Contains(root, ClaudeWorkFolder.Check(profile, work).Open);
    }

    // ----- b-05 -----

    [Theory]
    [InlineData("{\"permissions\":{\"additionalDirectories\":[\"\\ud800\"]}}")]
    [InlineData("{\"permissions\":{\"allow\":[\"\\ud800\"]},\"\\ud800\":1}")]
    public void b05_읽을_수_없는_문자열이_든_설정은_예외_없이_의심한다(string json)
    {
        var path = Put(_dir, "settings.json", json);
        Assert.True(ClaudeWorkFolder.RunsCode(path));
        Assert.True(ClaudeWorkFolder.GrantsAnything(path));
    }

    // ----- j-02 표시 -----

    /// <summary>열린 채로 남는 폴더에 이 사용자가 로그인·기본 Vault 를 저장해 둔 상태</summary>
    private string SavedByMe(string name, out string file, out Guid vault)
    {
        var data = SharedDir(name);
        vault = Guid.NewGuid();
        file = Put(data, "settings.json", JsonSerializer.Serialize(new
        {
            DefaultSshVaultId = vault, SftpEditor = @"C:\Tools\ed.exe",
            Login = new { Provider = "GitHub", ClientId = "my-client", AllowedAccounts = new[] { "me" } },
        }));
        Answer(true);
        Run(data);
        Assert.Equal(new[] { @"SftpEditor = C:\Tools\ed.exe" }, _asked);   // 예전 버전의 파일: 로그인 · 기본 Vault 는 묻지 않는다
        return data;
    }

    private static void Change(string file, Action<JsonObject> change)
    {
        var o = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        change(o);
        File.WriteAllText(file, o.ToJsonString());
    }

    [Fact]
    public void j02_표시_줄을_지워도_로그인과_기본_Vault_를_되돌린다()
    {
        var data = SavedByMe("j02", out var file, out var vault);
        Change(file, o =>
        {
            Assert.True(o.Remove("TrustSeal"));
            o["DefaultSshVaultId"] = Guid.NewGuid().ToString();
            o["Login"]!["AllowedAccounts"] = new JsonArray("someone-else");
        });
        Answer(false);
        var s = Run(data);
        Assert.Equal(vault, s.DefaultSshVaultId);
        Assert.Equal(new[] { "me" }, s.Login.AllowedAccounts);
        Assert.Equal(@"C:\Tools\ed.exe", s.SftpEditor);
        Assert.Contains(_asked, t => t.StartsWith("DefaultSshVaultId", StringComparison.Ordinal));
        Assert.Contains(_asked, t => t.Contains("someone-else") && t.Contains("\"me\""));
    }

    [Fact]
    public void j02_예전에_저장한_파일을_통째로_되돌려_놓아도_알아본다()
    {
        var data = SavedByMe("j02b", out var file, out _);
        var old = File.ReadAllText(file);
        Change(file, o => o["SftpEditor"] = @"C:\Tools\new.exe");
        Answer(true);
        Run(data);
        File.WriteAllText(file, old);
        Answer(false);
        Assert.Equal(@"C:\Tools\new.exe", Run(data).SftpEditor);
        Assert.Single(_asked);
    }

    [Fact]
    public void j02_옮긴_폴더에서_표시가_지워졌으면_로그인도_묻는다()
    {
        var data = SavedByMe("j02c", out var file, out _);
        Change(file, o => o.Remove("TrustSeal"));
        var to = Path.Combine(_dir, "j02c-to");
        CopyDir(data, to);
        Answer(true);
        var s = Run(to);
        Assert.Contains("Login.ClientId = my-client", _asked);
        Assert.Contains(_asked, t => t.StartsWith("DefaultSshVaultId", StringComparison.Ordinal));
        Assert.Equal("my-client", s.Login.ClientId);   // 직접 정한 값이라고 하면 그대로
    }

    // ----- j-03 확인 창에 보이는 값 -----

    [Fact]
    public void j03_긴_경로도_끝까지_보이고_실제로_가리키는_곳을_알린다()
    {
        var data = SharedDir("j03");
        var path = @"C:\Program Files\Kubernetes\" + string.Concat(Enumerable.Repeat(@"tools\", 60)) + string.Concat(Enumerable.Repeat(@"..\", 62)) + @"Users\Public\k.exe";
        Put(data, "settings.json", JsonSerializer.Serialize(new { KubectlPath = path }));
        Answer(false);
        Run(data);
        var text = Assert.Single(_asked);
        Assert.Contains(path, text);
        Assert.EndsWith(@"C:\Users\Public\k.exe", text);
    }

    [Fact]
    public void j03_다_읽을_수_없게_긴_값은_묻지_않고_되돌린다()
    {
        var data = SharedDir("j03b");
        Put(data, "settings.json", JsonSerializer.Serialize(new { KubectlPath = @"C:\" + new string('a', 20000), SftpEditor = Evil }));
        Answer(true);
        var s = Run(data);
        Assert.Equal("", s.KubectlPath);
        Assert.Equal(Evil, s.SftpEditor);
        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, t => Assert.True(t.Length < 1000));

        Put(data, "settings.json", JsonSerializer.Serialize(new { KubectlPath = @"C:\" + new string('a', 20000), SftpEditor = Evil }));
        Assert.Equal("", Run(data).KubectlPath);
        Assert.Empty(_asked);   // 고를 것이 없으면 묻지 않는다 (시작 경고로만)
    }

    [Fact]
    public void j03_로그인_설정은_바뀐_항목을_모두_보인다()
    {
        var data = SavedByMe("j03c", out var file, out _);
        Change(file, o =>
        {
            var login = o["Login"]!;
            login["ClientId"] = "other-client";
            login["AllowedAccounts"] = new JsonArray("me", "other");
            login["Tenant"] = "t";
            login["GitHubOrg"] = "org";
            login["RememberHours"] = 99;
            login["ProtectedClientSecret"] = "c2VjcmV0";
        });
        Answer(false);
        Run(data);
        Assert.Equal(6, _asked.Count);
        foreach (var part in new[] { "other-client", "\"me\", \"other\"", "Login.Tenant = t", "Login.GitHubOrg = org", "Login.RememberHours = 99", "Login.ProtectedClientSecret" })
            Assert.Contains(_asked, t => t.Contains(part));
        Assert.DoesNotContain(_asked, t => t.Contains("c2VjcmV0"));
    }

    // ----- j-04 Claude 가 고치지 못하는 지침 -----

    [Fact]
    public void j04_스스로_읽는_지침은_상위_폴더와_사용자_설정까지_고치지_못한다()
    {
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", @"D:\cfg");
        var rules = ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis\users\github_1", @"C:\Users\a\AppData\Roaming\Nubis");
        var folders = new[] { "//c/Users/a/AppData/Roaming/Nubis/users/github_1", "//c/Users/a/AppData/Roaming/Nubis/users", "//c/Users/a/AppData/Roaming/Nubis", "//c/Users/a", "//c" };
        foreach (var f in folders)
            foreach (var name in new[] { "CLAUDE.md", "CLAUDE.local.md", ".claude/CLAUDE.md", ".claude/rules/**", ".claude/skills/**", ".claude/agents/**", ".claude/commands/**" })
                Assert.Contains($"Edit({f}/{name})", rules);
        foreach (var f in new[] { "~/.claude", "//d/cfg" })
            foreach (var name in new[] { "settings.json", "settings.local.json", "CLAUDE.md", "rules/**", "skills/**", "commands/**", "agents/**" })
                Assert.Contains($"Edit({f}/{name})", rules);
        Assert.Contains("Edit(~/.claude.json)", rules);
        Assert.Contains("Edit(//d/cfg/.claude.json)", rules);
        Assert.Equal(rules.Count, rules.Distinct().Count());
    }

    // ===== 새 함수를 쓰는 테스트 =====

    [Fact]
    public void b02_기본_위치는_열려_있던_폴더가_있을_때만_확인한다()
    {
        var data = Path.Combine(_dir, "default");
        var file = Put(data, "settings.json", EvilSettings);
        DataDirTrust.NoteArrival(data, overridden: false);
        Assert.False(DataDirTrust.NeedsReview(file));
        Assert.False(Directory.Exists(DataDirTrust.StoreDir));   // 기본 위치만 쓰는 사용자에게는 아무것도 남기지 않는다

        DataDirGuard.Prepare(SharedDir("elsewhere"));
        DataDirTrust.NoteArrival(data, overridden: false);
        NextRun();
        Assert.True(DataDirTrust.NeedsReview(file));
        Assert.True(DataDirTrust.MarkReviewed(file));
        DataDirTrust.NoteArrival(data, overridden: false);
        Assert.False(DataDirTrust.NeedsReview(file));
    }
}
