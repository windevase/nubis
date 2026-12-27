using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 8 trust: 데이터 폴더 바로 아래에 심어 둔 지침을 폴더째 옮긴 경우 · 기록 파일이 잠겨 읽지 못한 경우</summary>
[Collection("settings")]
public sealed class Loop8TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop8-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly List<string> _asked = new();

    public Loop8TrustTests()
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
        try { Directory.Delete(_dir, recursive: true); } catch { }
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

    private static IEnumerable<string> Sorted(IEnumerable<string> paths) => paths.Order(StringComparer.OrdinalIgnoreCase);

    // ----- b-01 -----

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void b01_옮겨_온_데이터_폴더_바로_아래의_지침도_확인한다(bool signedIn, bool startedEmpty, bool insideHome)
    {
        var home = Path.Combine(_dir, "home");
        var root = Path.Combine(insideHome ? home : _dir, "to");
        var data = signedIn ? Path.Combine(root, "users", "github_1") : root;
        var dirs = signedIn ? new[] { root, data } : new[] { root };
        var work = Path.Combine(data, "claude");
        if (startedEmpty) Start(dirs);
        var expected = dirs.SelectMany(Plant).ToList();
        if (signedIn) expected.Add(Put(root, @"users\CLAUDE.md"));
        Put(work, "CLAUDE.md", ClaudeWorkFolder.DefaultMemo);
        Put(_dir, "CLAUDE.md");   // 데이터 폴더 밖에 사용자가 둔 지침

        Start(dirs);
        ClaudeWorkFolder.Result Check() => ClaudeWorkFolder.Check(data, work, overridden: true, profileDir: home);
        var r = Check();
        Assert.Empty(r.Open);
        Assert.Equal(Sorted(expected), Sorted(r.Unverified));

        // 사용자의 메모가 있어 묻게 되더라도 상위 폴더의 것이 목록에 함께 나온다
        expected.Add(Put(work, "CLAUDE.md", "내 메모"));
        Assert.Equal(Sorted(expected), Sorted(Check().Unverified));

        // 한 번 확인하면 다음 실행에도 되풀이하지 않는다
        Assert.True(ClaudeWorkFolder.Accept(work));
        Start(dirs);
        Assert.True(Check() is { Clean: true, NeedsReview: false });
    }

    [Fact]
    public void b01_기본_위치로_옮겨_온_프로필도_공통_폴더까지_확인한다()
    {
        var from = OpenDir("shared");
        Put(from, "report.docx");
        Start(from);
        var root = Path.Combine(_dir, "home", "Nubis");
        var data = Path.Combine(root, "users", "github_1");
        var expected = Plant(root);
        Directory.CreateDirectory(Path.Combine(data, "claude"));
        DataDirTrust.NoteArrival(root, overridden: false);
        DataDirTrust.NoteArrival(data, overridden: false);
        var r = ClaudeWorkFolder.Check(data, Path.Combine(data, "claude"), overridden: false, profileDir: Path.Combine(_dir, "home"));
        Assert.Equal(Sorted(expected), Sorted(r.Unverified));
    }

    [Fact]
    public void b01_앱이_만든_것뿐이거나_안전한_설정이면_묻지_않는다()
    {
        var root = Path.Combine(_dir, "ok");
        var data = Path.Combine(root, "users", "github_1");
        foreach (var d in new[] { root, data })
        {
            Put(d, "settings.json", "{}");
            Put(d, "hosts.json", "[]");
            Put(d, @"claude\CLAUDE.md", ClaudeWorkFolder.DefaultMemo);
        }
        Put(root, ".mcp.json", "{\"mcpServers\":{}}");
        Directory.CreateDirectory(Path.Combine(root, ".claude", "rules"));
        Plant(_dir);   // 데이터 폴더 밖 (예: 저장소 안에 둔 데이터 폴더)
        Start(root, data);
        Assert.True(ClaudeWorkFolder.Check(data, Path.Combine(data, "claude"), overridden: true, profileDir: Path.Combine(_dir, "home")) is { Clean: true, NeedsReview: true });
    }

    [Fact]
    public void b01_의심할_것이_없는_기본_위치에서는_직접_둔_지침을_묻지_않는다()
    {
        var data = Path.Combine(_dir, "home", "Nubis");
        Plant(data);
        Directory.CreateDirectory(Path.Combine(data, "claude"));
        DataDirTrust.NoteArrival(data, overridden: false);
        Assert.True(ClaudeWorkFolder.Check(data, Path.Combine(data, "claude"), overridden: false, profileDir: Path.Combine(_dir, "home")) is { Clean: true, NeedsReview: false });
    }

    // ----- b-02 -----

    /// <summary>빈 프로필을 켜서 확인까지 남은 뒤, 심어 둔 프로필을 복사해 넣은 상태</summary>
    private (string Root, string Profile) CopiedOverEmptyProfile()
    {
        var root = Path.Combine(_dir, "l8");
        Put(root, "settings.json", "{}");
        Start(root);
        Load(root);
        var profile = Path.Combine(root, "users", "github_1");
        Start(root, profile);
        Load(profile);
        Assert.True(DataDirTrust.MarkReviewed(Path.Combine(profile, "settings.json")));
        Assert.True(DataDirTrust.MarkReviewed(Path.Combine(profile, "claude")));
        Put(profile, "settings.json", EvilSettings);
        Put(profile, @"claude\CLAUDE.md");
        return (root, profile);
    }

    [Theory]
    [InlineData(true)]    // 공통 폴더의 기록이 잠김 — 지울 확인이 있는지 알 수 없다
    [InlineData(false)]   // 프로필 자신의 기록이 잠김 — 비어 있었다는 것을 알 수 없다
    public void b02_기록이_잠겨_읽지_못하면_이번_실행은_의심하고_다음_실행이_다시_지운다(bool lockShared)
    {
        var (root, profile) = CopiedOverEmptyProfile();
        var file = Path.Combine(profile, "settings.json");
        var work = Path.Combine(profile, "claude");
        Start(root);
        using (Lock(lockShared ? root : profile)) DataDirGuard.Prepare(profile);
        Assert.True(DataDirTrust.NeedsReview(file));
        Assert.True(DataDirTrust.NeedsReview(work));
        Assert.False(DataDirTrust.MarkReviewed(work));
        Assert.False(ClaudeWorkFolder.Check(profile, work, overridden: true).Clean);

        // 잠금이 풀린 다음 실행: 남아 있던 확인을 지우고 묻는다. 그 뒤에는 되풀이하지 않는다
        Start(root, profile);
        Assert.Equal("", Load(profile).SftpEditor);
        Assert.Equal(2, _asked.Count);
        Assert.False(ClaudeWorkFolder.Check(profile, work, overridden: true).Clean);
        Assert.True(ClaudeWorkFolder.Accept(work));
        Start(root, profile);
        Load(profile);
        Assert.Empty(_asked);
        Assert.True(ClaudeWorkFolder.Check(profile, work, overridden: true).Clean);
    }

    [Fact]
    public void b02_깨진_공통_기록은_잠긴_것과_달리_확인을_끝낼_수_있다()
    {
        var (root, profile) = CopiedOverEmptyProfile();
        File.WriteAllText(RecordOf(root), "깨짐");
        var work = Path.Combine(profile, "claude");
        Start(root, profile);
        Assert.True(DataDirTrust.NeedsReview(work));
        Assert.True(DataDirTrust.MarkReviewed(work));
        Start(root, profile);
        Assert.False(DataDirTrust.NeedsReview(work));
    }

    [Fact]
    public void b02_공통_기록이_잠긴_동안_다른_계정의_열린_프로필을_본_것으로_넘기지_않는다()
    {
        var root = Path.Combine(_dir, "l8s");
        Put(root, "settings.json", "{}");
        Start(root);
        OpenDir(Path.Combine("l8s", "users", "github_1"));
        Start(root, Path.Combine(root, "users", "github_1"));
        var second = Path.Combine(root, "users", "github_2");
        var file = Put(second, "settings.json", EvilSettings);
        Assert.True(DataDirTrust.MarkReviewed(Path.Combine(root, "settings.json")));
        Start(root);
        using (Lock(root)) DataDirGuard.Prepare(second);
        Start(root, second);
        Assert.Contains(second, DataDirTrust.SuspectsAbove(file));
    }
}
