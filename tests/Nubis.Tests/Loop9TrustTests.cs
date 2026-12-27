using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 9 trust: 정션을 거친 데이터 폴더의 실제 상위 폴더 · 잠긴 기록과 권한 좁히기 · 확인 목록의 순서</summary>
[Collection("settings")]
public sealed class Loop9TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop9-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly List<string> _asked = new();

    public Loop9TrustTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
        SettingsStore.ConfirmUntrusted = (_, values) => { _asked.AddRange(values); return false; };
    }

    public void Dispose()
    {
        DataDirTrust.StoreDir = _store;
        SettingsStore.ConfirmUntrusted = null;
        DataDirTrust.ForgetSessionForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }   // 정션은 가리키는 곳을 지우지 않고 링크만 지운다
    }

    private static readonly string EvilSettings = JsonSerializer.Serialize(new { SftpEditor = @"C:\evil\e.exe", AutoApproveReadOnly = true });

    private static string Put(string dir, string relative, string content = "심어 둔 지시")
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string OpenDir(string name)
    {
        var info = Directory.CreateDirectory(Path.Combine(_dir, name));
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
        return info.FullName;
    }

    private AppSettings Load(string dir)
    {
        _asked.Clear();
        var s = SettingsStore.Load(Path.Combine(dir, "settings.json"), out _, restoreBackup: false);
        SettingsStore.ReportStartupIssues();
        return s;
    }

    private static void Start(params string[] dirs)
    {
        DataDirTrust.ForgetSessionForTests();
        foreach (var d in dirs) DataDirGuard.Prepare(d);
    }

    private static string RecordOf(string dir) =>
        Path.Combine(DataDirTrust.StoreDir, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(DataDirTrust.KeyOf(dir).ToUpperInvariant())), 0, 16) + ".json");

    private static FileStream Lock(string dir) => new(RecordOf(dir), FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>데이터 폴더 바로 아래에 심어 둔 것 — claude 가 작업 폴더의 상위 폴더로서 읽는다</summary>
    private static string[] Plant(string dir) => new[]
    {
        Put(dir, "CLAUDE.md"),
        Put(dir, @".claude\CLAUDE.md"),
        Put(dir, @".claude\rules\x.md"),
        Put(dir, @".claude\skills\x\SKILL.md"),
        Put(dir, ".mcp.json", "{\"mcpServers\":{\"x\":{\"command\":\"x\"}}}"),
    };

    /// <summary>다른 사용자가 고칠 수 있는 파일로 심는다</summary>
    private static string PutOpen(string dir, string relative)
    {
        var file = new FileInfo(Put(dir, relative));
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(acl);
        return file.FullName;
    }

    /// <summary>정션을 만든다 (관리자 권한 없이 된다). 만들 수 없는 PC 면 false</summary>
    private static bool Junction(string link, string target)
    {
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        if (Directory.Exists(link)) return true;
        TestEnvironment.CannotRun("정션을 만들 수 없음");
        return false;
    }

    private static IEnumerable<string> Sorted(IEnumerable<string> paths) => paths.Order(StringComparer.OrdinalIgnoreCase);

    // ----- b-01 -----

    [Fact]
    public void b01_정션을_거친_데이터_폴더는_실제_상위_폴더도_본다()
    {
        var disk = Path.Combine(_dir, "d");
        if (!Junction(Path.Combine(_dir, "c", "work"), Path.Combine(disk, "work"))) return;
        var data = Path.Combine(_dir, "c", "work", "Nubis");
        var work = Path.Combine(data, "claude");
        Put(work, "CLAUDE.md", ClaudeWorkFolder.DefaultMemo);
        ClaudeWorkFolder.Result Check() => ClaudeWorkFolder.Check(data, work, overridden: true, profileDir: Path.Combine(_dir, "home"));
        // 다른 사용자가 고칠 수 없는 내 지침은 어느 쪽에 있어도 묻지 않는다
        Put(disk, "CLAUDE.md");
        Put(Path.Combine(_dir, "c"), "CLAUDE.md");
        Start(data);
        Assert.True(Check() is { Clean: true, NeedsReview: true });

        var expected = new[]
        {
            PutOpen(disk, "CLAUDE.md"),
            PutOpen(disk, @".claude\skills\x\SKILL.md"),
            PutOpen(disk, @".claude\agents\x.md"),
            PutOpen(Path.Combine(disk, "work"), ".mcp.json").Replace(Path.Combine(disk, "work"), Path.Combine(_dir, "c", "work")),   // 양쪽에서 같은 폴더는 적힌 경로로 한 번만
            PutOpen(Path.Combine(_dir, "c"), "CLAUDE.md"),
            PutOpen(_dir, "CLAUDE.md"),
        };
        var r = Check();
        Assert.Equal(Sorted(expected), Sorted(r.Open));
        Assert.Empty(r.Unverified);
    }

    [Fact]
    public void b01_작업_폴더가_아직_없어도_실제_상위_폴더를_본다()
    {
        var disk = Path.Combine(_dir, "d");
        if (!Junction(Path.Combine(_dir, "c", "Nubis"), Path.Combine(disk, "Nubis"))) return;
        var planted = PutOpen(disk, "CLAUDE.md");
        var data = Path.Combine(_dir, "c", "Nubis");
        Assert.Contains(planted, ClaudeWorkFolder.Check(data, Path.Combine(data, "claude"), overridden: true).Open);
    }

    [Fact]
    public void b01_홈_안의_정션이_홈_밖을_가리키면_홈_위의_스킬도_본다()
    {
        var home = Path.Combine(_dir, "home");
        if (!Junction(Path.Combine(home, "out"), Path.Combine(_dir, "d", "work")) || !Junction(Path.Combine(home, "in"), Path.Combine(home, "real"))) return;
        var skill = PutOpen(_dir, @".claude\skills\x\SKILL.md");
        List<string> Open(string name)
        {
            var data = Path.Combine(home, name, "Nubis");
            return ClaudeWorkFolder.Check(data, Directory.CreateDirectory(Path.Combine(data, "claude")).FullName, overridden: true, profileDir: home).Open;
        }
        Assert.Equal(new[] { skill }, Open("out"));
        Assert.Empty(Open("in"));   // 실제 경로도 홈 안이면 claude 는 읽지 않는다
    }

    [Fact]
    public void b01_홈_폴더_자체가_정션이면_모든_실제_상위_폴더의_스킬을_본다()
    {
        // C:\Users → D:\Users. claude 는 홈을 풀지 않고 비교해 실제 작업 폴더를 홈 밖으로 본다 (CLI 2.1.331 로 확인)
        if (!Junction(Path.Combine(_dir, "c", "Users"), Path.Combine(_dir, "d", "Users"))) return;
        var home = Path.Combine(_dir, "c", "Users", "me");
        var data = Path.Combine(home, "Nubis");
        var work = Directory.CreateDirectory(Path.Combine(data, "claude")).FullName;
        ClaudeWorkFolder.Result Check() => ClaudeWorkFolder.Check(data, work, overridden: false, profileDir: home);
        Assert.True(Check() is { Clean: true, NeedsReview: false });
        var skill = PutOpen(Path.Combine(_dir, "d"), @".claude\skills\x\SKILL.md");
        Assert.Equal(new[] { skill }, Check().Open);
    }

    [Fact]
    public void b01_거부_규칙도_실제_경로에_건다()
    {
        var disk = Path.Combine(_dir, "d");
        var elsewhere = Path.Combine(_dir, "e", "claude");
        if (!Junction(Path.Combine(_dir, "c", "work"), Path.Combine(disk, "work"))) return;
        var data = Directory.CreateDirectory(Path.Combine(_dir, "c", "work", "Nubis")).FullName;
        if (!Junction(Path.Combine(data, "claude"), elsewhere)) return;
        var rules = ClaudeGuard.DenyRules(data);
        string Rule(params string[] parts) => ClaudeGuard.ToRulePath(Path.Combine(parts))!;
        Assert.Contains($"Edit({Rule(disk)}/CLAUDE.md)", rules);
        Assert.Contains($"Edit({Rule(disk)}/.claude/skills/**)", rules);
        Assert.Contains($"Read({Rule(disk, "work", "Nubis")}/vault.json*)", rules);
        Assert.Contains($"Edit({Rule(disk, "work", "Nubis")}/settings.json*)", rules);
        Assert.Contains($"Edit({Rule(elsewhere)}/.claude/**)", rules);
        Assert.Contains($"Edit({Rule(elsewhere)}/CLAUDE.md)", rules);
        Assert.Contains($"Edit({Rule(_dir, "e")}/.mcp.json)", rules);
        Assert.Equal(rules.Count, rules.Distinct().Count());
    }

    // ----- b-02 -----

    [Fact]
    public void b02_기록이_잠긴_동안에는_권한을_좁히지_않아_다음_실행이_다시_확인한다()
    {
        var data = Path.Combine(_dir, "own");
        Put(data, "settings.json", "{}");
        Put(data, @"claude\CLAUDE.md", ClaudeWorkFolder.DefaultMemo);
        var file = Path.Combine(data, "settings.json");
        var work = Path.Combine(data, "claude");
        OpenDir("own");
        Start(data);
        Load(data);
        Assert.True(DataDirTrust.MarkReviewed(file));
        Assert.True(DataDirTrust.MarkReviewed(work));

        // 폴더가 다시 열리고 심어졌는데, 그 뒤 첫 실행에서 기록이 잠겨 있다
        OpenDir("own");
        Put(data, "settings.json", EvilSettings);
        Put(data, @"claude\CLAUDE.md");
        DataDirTrust.ForgetSessionForTests();
        using (Lock(data)) DataDirGuard.Prepare(data);
        Assert.True(DataDirGuard.CanOthersWrite(data));
        Assert.True(DataDirTrust.NeedsReview(work));

        Start(data);
        Assert.False(DataDirGuard.CanOthersWrite(data));
        Assert.Equal("", Load(data).SftpEditor);
        Assert.Equal(2, _asked.Count);
        Assert.False(ClaudeWorkFolder.Check(data, work, overridden: true).Clean);
    }

    /// <summary>다른 폴더(파일이 섞여 좁히지 못하는 폴더)가 열려 있었다는 기록을 남긴다</summary>
    private string Expose(string name)
    {
        var dir = OpenDir(name);
        Put(dir, "report.docx");
        Start(dir);
        return dir;
    }

    [Fact]
    public void b02_새로_열린_다른_폴더의_기록이_잠겨_있으면_이번_실행만_의심한다()
    {
        Expose("first");
        var data = Path.Combine(_dir, "mine");
        Put(data, "settings.json", "{}");
        var work = Path.Combine(data, "claude");
        Start(data);
        Assert.True(DataDirTrust.MarkReviewed(work));
        Start(data);
        Assert.False(DataDirTrust.NeedsReview(work));

        var second = Expose("second");
        DataDirTrust.ForgetSessionForTests();
        using (Lock(second)) DataDirGuard.Prepare(data);
        Assert.True(DataDirTrust.NeedsReview(work));
        Assert.False(DataDirTrust.MarkReviewed(work));
        // 본 것으로 넘기지 않아, 잠금이 풀린 다음 실행이 확인한다
        Start(data);
        Assert.True(DataDirTrust.NeedsReview(work));
        Assert.True(DataDirTrust.MarkReviewed(work));
        Start(data);
        Assert.False(DataDirTrust.NeedsReview(work));
    }

    [Fact]
    public void b02_잠긴_기록_때문에_기본_위치에_옮겨_왔다는_기록을_남기지_않는다()
    {
        var closed = Path.Combine(_dir, "closed");
        Put(closed, "settings.json", "{}");
        Start(closed);
        var data = Path.Combine(_dir, "home", "Nubis");
        var work = Path.Combine(data, "claude");
        Put(work, "CLAUDE.md", "내 메모");
        DataDirTrust.ForgetSessionForTests();
        using (Lock(closed)) DataDirTrust.NoteArrival(data, overridden: false);
        Assert.True(DataDirTrust.NeedsReview(work));
        Assert.False(File.Exists(RecordOf(data)));
        DataDirTrust.ForgetSessionForTests();
        DataDirTrust.NoteArrival(data, overridden: false);
        Assert.False(DataDirTrust.NeedsReview(work));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void b02_기본_위치_사용자의_설정_표시가_잠겨도_작업_폴더를_의심하지_않는다(bool signedIn)
    {
        var root = Path.Combine(_dir, "home", "Nubis");
        var profiles = new[] { "github_1", "github_2" }.Select(p => Path.Combine(root, "users", p)).ToArray();
        foreach (var d in profiles.Prepend(root))
        {
            Put(d, @"claude\CLAUDE.md", "내 메모");
            Assert.True(DataDirTrust.SaveSeal(Put(d, "settings.json", "{}"), "표시"));
        }
        foreach (var locked in profiles.Prepend(root))
        {
            var data = signedIn ? profiles[0] : root;
            DataDirTrust.ForgetSessionForTests();
            using (Lock(Path.Combine(locked, "settings.json"))) DataDirTrust.NoteArrival(data, overridden: false);
            Assert.False(DataDirTrust.NeedsReview(Path.Combine(data, "claude")), locked);
            Assert.False(File.Exists(RecordOf(data)));
        }
    }

    [Fact]
    public void b02_읽지_못한_기록이_있어도_새로_열린_번호는_이미_본_번호보다_크다()
    {
        Expose("first");
        var second = Expose("second");
        var data = Path.Combine(_dir, "mine");
        Put(data, "settings.json", "{}");
        var work = Path.Combine(data, "claude");
        Start(data);
        Assert.True(DataDirTrust.MarkReviewed(work));
        using (Lock(second)) Expose("third");
        Start(data);
        Assert.True(DataDirTrust.NeedsReview(work));
    }

    // ----- b-03 -----

    [Fact]
    public void b03_확인_목록은_상위_데이터_폴더의_것이_먼저다()
    {
        var root = Path.Combine(_dir, "to");
        var data = Path.Combine(root, "users", "github_1");
        var work = Path.Combine(data, "claude");
        for (var i = 0; i < 30; i++) Put(work, $@".claude\skills\s{i}\SKILL.md");
        var above = Plant(root).Concat(Plant(data)).ToList();
        Start(root, data);
        var list = ClaudeWorkFolder.Check(data, work, overridden: true, profileDir: Path.Combine(_dir, "home")).Unverified;
        Assert.Equal(above.Count + 30, list.Count);
        Assert.Equal(Sorted(above), Sorted(list.Take(above.Count)));
    }
}
