using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 4 trust: 비어 있는 채로 먼저 켠 폴더 · 업그레이드한 계정별 프로필 · 상위 폴더의 .claude · .mcp.json</summary>
[Collection("settings")]
public sealed class Loop4TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop4-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly List<string> _asked = new();

    public Loop4TrustTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
    }

    public void Dispose()
    {
        DataDirTrust.StoreDir = _store;
        SettingsStore.ConfirmUntrusted = null;
        DataDirTrust.ForgetSessionForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly string EvilSettings = JsonSerializer.Serialize(new { SftpEditor = @"C:\evil\e.exe", AutoApproveReadOnly = true });

    private string OpenDir(string name)
    {
        var info = Directory.CreateDirectory(Path.Combine(_dir, name));
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
        return info.FullName;
    }

    private static string Put(string dir, string relative, string content, bool open = false)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (!open) return path;
        var info = new FileInfo(path);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify, AccessControlType.Allow));
        info.SetAccessControl(acl);
        return path;
    }

    private void Answer(bool answer) => SettingsStore.ConfirmUntrusted = (_, values) => { _asked.AddRange(values); return answer; };

    /// <summary>한 번 실행: 공통 폴더, 그리고 로그인한 계정의 프로필 폴더를 차례로 준비 → 읽기 → 확인. 마지막 폴더의 설정을 돌려준다</summary>
    private AppSettings Run(params string[] dirs)
    {
        DataDirTrust.ForgetSessionForTests();
        _asked.Clear();
        AppSettings? s = null;
        foreach (var dir in dirs)
        {
            DataDirGuard.Prepare(dir);
            s = SettingsStore.Load(Path.Combine(dir, "settings.json"), out _, restoreBackup: dir != dirs[0]);
            SettingsStore.ReportStartupIssues();
        }
        return s!;
    }

    /// <summary>다른 파일이 섞여 계속 열려 있는 데이터 폴더에 다른 사용자가 심어 둔 것</summary>
    private string Planted()
    {
        var from = OpenDir("shared");
        Put(from, "report.docx", "x");
        DataDirGuard.Prepare(from);
        return from;
    }

    private static void CopyPlanted(string to)
    {
        Put(to, "settings.json", EvilSettings);
        Put(to, @"claude\CLAUDE.md", "심어 둔 지시");
    }

    // ----- b-01 비어 있는 채로 먼저 켠 폴더 -----

    [Theory]
    [InlineData(false)]   // 앱이 만든 폴더
    [InlineData(true)]    // 사용자가 D:\ 아래에 만들어 둔 빈 폴더
    public void b01_빈_폴더로_먼저_켠_뒤에_복사해_넣어도_확인한다(bool madeByUser)
    {
        Planted();
        var to = madeByUser ? OpenDir("to") : Path.Combine(_dir, "to");
        Answer(false);
        Run(to);
        Assert.Empty(_asked);
        CopyPlanted(to);
        var s = Run(to);
        Assert.Equal(2, _asked.Count);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        var work = Path.Combine(to, "claude");
        Assert.Equal(new[] { Path.Combine(work, "CLAUDE.md") }, ClaudeWorkFolder.Check(to, work, overridden: true).Unverified);
        Run(to);
        Assert.Empty(_asked);
    }

    [Fact]
    public void j04_열린_기록이_없어도_빈_폴더로_먼저_켠_뒤에_복사해_넣으면_확인한다()
    {
        var to = Path.Combine(_dir, "to");
        Answer(false);
        Run(to);
        Run(to);   // 비어 있는 채로 몇 번을 켜도 같다
        Assert.Empty(_asked);
        CopyPlanted(to);
        var s = Run(to);
        Assert.Equal(2, _asked.Count);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        Run(to);
        Assert.Empty(_asked);
    }

    [Fact]
    public void j04_빈_폴더로_시작해_앱이_만든_것뿐이면_묻지_않는다()
    {
        var to = Path.Combine(_dir, "to");
        var profile = Path.Combine(to, "users", "github_1");
        Answer(false);
        Run(to, profile);
        foreach (var dir in new[] { to, profile })
        {
            var mine = new AppSettings { SftpEditor = @"C:\Tools\ed.exe" };
            mine.TrustSeal = SettingsSeal.Create(mine);
            Assert.True(DataDirTrust.SaveSeal(Path.Combine(dir, "settings.json"), mine.TrustSeal!));
            Put(dir, "settings.json", JsonSerializer.Serialize(mine));
        }
        Assert.Equal(@"C:\Tools\ed.exe", Run(to, profile).SftpEditor);
        Assert.Empty(_asked);
        Assert.Equal(@"C:\Tools\ed.exe", Run(to, profile).SftpEditor);
        Assert.Empty(_asked);
        Assert.False(DataDirTrust.NeedsReview(Path.Combine(to, "settings.json")));
    }

    [Theory]
    [InlineData("new", false)]        // 빈 폴더로 시작해 쓰던 공통 폴더
    [InlineData("new", true)]
    [InlineData("content", false)]    // 내용이 있는 채로 처음 본 공통 폴더
    [InlineData("content", true)]
    [InlineData("narrowed", false)]   // 열려 있다가 앱이 권한을 좁힌 공통 폴더
    [InlineData("narrowed", true)]
    public void 루프7_b01_빈_프로필을_먼저_켠_뒤에_복사해_넣어도_확인한다(string shared, bool openedPanel)
    {
        var data = shared == "narrowed" ? OpenDir("l7") : Path.Combine(_dir, "l7");
        if (shared == "new") Run(data);
        Put(data, "settings.json", "{}");
        Answer(false);
        Run(data);
        var profile = Path.Combine(data, "users", "github_1");
        var work = Path.Combine(profile, "claude");
        Run(data, profile);
        if (openedPanel) Assert.True(DataDirTrust.MarkReviewed(work));
        Assert.Empty(_asked);

        CopyPlanted(profile);
        var s = Run(data, profile);
        Assert.Equal(2, _asked.Count);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        Assert.Equal(new[] { Path.Combine(work, "CLAUDE.md") }, ClaudeWorkFolder.Check(profile, work, overridden: true).Unverified);
        Run(data, profile);   // 한 번 확인하면 되풀이하지 않는다
        Assert.Empty(_asked);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("content")]
    [InlineData("narrowed")]
    public void 루프7_b01_빈_프로필에서_앱이_저장한_것과_다른_계정의_확인은_그대로다(string shared)
    {
        var data = shared == "narrowed" ? OpenDir("l7n") : Path.Combine(_dir, "l7n");
        if (shared == "new") Run(data);
        Put(data, "settings.json", "{}");
        Answer(false);
        Run(data);
        var first = Path.Combine(data, "users", "github_1");
        var second = Path.Combine(data, "users", "github_12");   // 앞부분이 같은 이름
        foreach (var dir in new[] { second, first })
        {
            Run(data, dir);
            Save(dir, new AppSettings { SftpEditor = @"C:\Tools\ed.exe", AutoApproveReadOnly = true });
            Put(dir, @"claude\CLAUDE.md", ClaudeWorkFolder.DefaultMemo);
        }
        Run(data, second);
        Assert.False(DataDirTrust.NeedsReview(Path.Combine(second, "settings.json")));
        for (var i = 0; i < 2; i++)
        {
            foreach (var dir in new[] { first, second })
            {
                var s = Run(data, dir);
                Assert.Empty(_asked);
                Assert.Equal(@"C:\Tools\ed.exe", s.SftpEditor);
                Assert.True(s.AutoApproveReadOnly);
                Assert.True(ClaudeWorkFolder.Check(dir, Path.Combine(dir, "claude"), overridden: true).Clean);
                Assert.False(DataDirTrust.NeedsReview(Path.Combine(second, "settings.json")));
            }
        }
    }

    [Fact]
    public void b01_알던_폴더를_비우고_켠_뒤에_복사해_넣어도_확인한다()
    {
        Planted();
        var to = Path.Combine(_dir, "to");
        var file = Put(to, "settings.json", "{}");
        Run(to);
        Assert.False(DataDirTrust.NeedsReview(file));
        foreach (var f in Directory.GetFiles(to)) File.Delete(f);
        Run(to);
        CopyPlanted(to);
        Answer(false);
        Assert.Equal("", Run(to).SftpEditor);
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public void b01_기본_위치도_확인하고_앱이_만든_것뿐이면_묻지_않는다()
    {
        Planted();
        var data = Path.Combine(_dir, "default");
        DataDirTrust.NoteArrival(data, overridden: false);
        var mine = new AppSettings { SftpEditor = @"C:\Tools\ed.exe" };
        mine.TrustSeal = SettingsSeal.Create(mine);
        var file = Put(data, "settings.json", JsonSerializer.Serialize(mine));
        var work = Path.Combine(data, "claude");
        Put(work, "CLAUDE.md", ClaudeWorkFolder.DefaultMemo);

        DataDirTrust.NoteArrival(data, overridden: false);
        Assert.True(DataDirTrust.NeedsReview(file));
        Assert.Empty(SettingsSeal.ResetUntrusted(mine, out _, file));
        Assert.True(ClaudeWorkFolder.Check(data, work, overridden: false) is { Clean: true, NeedsReview: true });
        Assert.True(DataDirTrust.MarkReviewed(file));
        DataDirTrust.NoteArrival(data, overridden: false);
        Assert.False(DataDirTrust.NeedsReview(file));
    }

    // ----- b-02 업그레이드한 계정별 프로필 -----

    [Fact]
    public void b02_나중에_로그인한_계정의_예전_설정도_기본_Vault_를_묻지_않는다()
    {
        var data = Path.Combine(_dir, "b02");
        var vault = Guid.NewGuid();
        var old = JsonSerializer.Serialize(new { DefaultSshVaultId = vault });
        Put(data, "settings.json", JsonSerializer.Serialize(new { Login = new { Provider = "GitHub", ClientId = "my-client" } }));
        var first = Path.Combine(data, "users", "github_1");
        var second = Path.Combine(data, "users", "github_2");
        Put(first, "settings.json", old);
        Put(second, "settings.json", old);
        Answer(false);
        Assert.Equal(vault, Run(data, first).DefaultSshVaultId);
        Assert.Empty(_asked);
        Assert.Equal(vault, Run(data, second).DefaultSshVaultId);
        Assert.Empty(_asked);
    }

    /// <summary>이 버전이 저장한 것처럼 설정 표시를 남긴다</summary>
    private static void Save(string dir, AppSettings s)
    {
        s.TrustSeal = SettingsSeal.Create(s);
        SettingsSeal.Remember(Put(dir, "settings.json", JsonSerializer.Serialize(s)), s);
    }

    [Fact]
    public void 루프6_b01_계속_열려_있는_폴더의_다른_계정_프로필은_옮겨_온_것이_아니다()
    {
        var data = OpenDir("l6");
        Put(data, "report.docx", "x");
        Put(data, "settings.json", "{}");
        var vault = Guid.NewGuid();
        var old = JsonSerializer.Serialize(new { DefaultSshVaultId = vault });
        var first = Path.Combine(data, "users", "github_1");
        var second = Path.Combine(data, "users", "github_2");
        Put(first, "settings.json", old);
        Put(second, "settings.json", old);
        Answer(false);
        Assert.Equal(vault, Run(data, first).DefaultSshVaultId);
        Save(first, new AppSettings { DefaultSshVaultId = vault });
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(vault, Run(data, second).DefaultSshVaultId);
            Assert.Empty(_asked);
            Assert.Equal(vault, Run(data, first).DefaultSshVaultId);
            Assert.Empty(_asked);
        }
        // 실행 경로 설정의 의심은 공통 폴더의 기록으로 계속 남는다
        Assert.True(DataDirTrust.NeedsReview(Path.Combine(second, "settings.json")));
        Put(second, "settings.json", EvilSettings);
        Assert.Equal("", Run(data, second).SftpEditor);
        Assert.Equal(2, _asked.Count);
    }

    [Theory]
    [InlineData(false)]   // 공통 폴더 밖의 열린 폴더에서 프로필로 복사
    [InlineData(true)]    // 공통 폴더는 닫혀 있고 다른 계정의 프로필만 열려 있었다
    public void 루프6_b01_다른_열린_폴더에서_온_프로필은_계속_확인한다(bool fromSibling)
    {
        var data = Path.Combine(_dir, "l6b");
        Put(data, "settings.json", "{}");
        var first = Path.Combine(data, "users", "github_1");
        var second = Path.Combine(data, "users", "github_2");
        Put(first, "settings.json", "{}");
        Run(data, first);
        Save(first, new AppSettings());
        if (fromSibling)
        {
            OpenDir(Path.Combine("l6b", "users", "github_1"));
            Run(data, first);
        }
        else Planted();
        Put(second, "settings.json", JsonSerializer.Serialize(new { DefaultSshVaultId = Guid.NewGuid() }));
        Answer(false);
        Assert.Null(Run(data, second).DefaultSshVaultId);
        Assert.Single(_asked);
    }

    [Fact]
    public void b02_기본_Vault_는_계정_이름과_함께_묻는다()
    {
        var data = OpenDir("b02b");
        Put(data, "report.docx", "x");
        Guid mine = Guid.NewGuid(), other = Guid.NewGuid();
        SafeFile.WriteProtected(Path.Combine(data, VaultStore.FileName),
            JsonSerializer.Serialize(new[] { new VaultEntry { Id = mine, Name = "내 계정" }, new VaultEntry { Id = other, Name = "운영\n계정" } }));
        var file = Put(data, "settings.json", JsonSerializer.Serialize(new { DefaultSshVaultId = mine }));
        Answer(true);
        Run(data);
        // 표시는 저장할 때 남는다 — 이 사용자가 저장한 것처럼
        var saved = new AppSettings { DefaultSshVaultId = mine };
        saved.TrustSeal = SettingsSeal.Create(saved);
        SettingsSeal.Remember(file, saved);
        var o = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        o["DefaultSshVaultId"] = other.ToString();
        File.WriteAllText(file, o.ToJsonString());
        Run(data);
        var text = Assert.Single(_asked);
        Assert.Contains($"운영\\n계정 ({other})", text);   // 줄바꿈은 글자로 — 한 줄에 보인다
        Assert.Contains($"내 계정 ({mine})", text);
    }

    // ----- b-03 · b-04 상위 폴더 -----

    [Fact]
    public void b03_홈_안이면_홈_위의_스킬_에이전트_명령은_보지_않는다()
    {
        var home = Path.Combine(_dir, "home");
        var data = Path.Combine(home, "AppData", "Nubis");
        var work = Directory.CreateDirectory(Path.Combine(data, "claude")).FullName;
        foreach (var d in new[] { "skills", "agents", "commands" }) Put(_dir, $@".claude\{d}\x.md", "x", open: true);
        Assert.True(ClaudeWorkFolder.Check(data, work, profileDir: home).Clean);
        // 홈 밖에서 시작하면 읽는다
        Assert.Equal(3, ClaudeWorkFolder.Check(data, work, overridden: false, profileDir: Path.Combine(_dir, "hom")).Open.Count);
        // 홈과 그 아래, 그리고 홈 위에서도 읽는 지침 · MCP 서버는 계속 본다
        var expected = new[]
        {
            Put(home, @".claude\skills\x\SKILL.md", "x", open: true),
            Put(home, @"AppData\.claude\commands\x.md", "x", open: true),
            Put(_dir, "CLAUDE.md", "x", open: true),
            Put(_dir, @".claude\rules\x.md", "x", open: true),
            Put(_dir, ".mcp.json", "{}", open: true),
        };
        Assert.Equal(expected.Order(), ClaudeWorkFolder.Check(data, work, profileDir: home).Open.Order());
    }

    [Fact]
    public void b04_상위_폴더의_mcp_json_을_알리고_고치지_못하게_한다()
    {
        var work = Directory.CreateDirectory(Path.Combine(_dir, "data", "claude")).FullName;
        var planted = Put(_dir, ".mcp.json", "{\"mcpServers\":{\"x\":{\"command\":\"x\"}}}", open: true);
        Assert.Equal(new[] { planted }, ClaudeWorkFolder.Check(Path.GetDirectoryName(work)!, work).Open);

        var rules = ClaudeGuard.DenyRules(@"D:\Nubis\users\github_1", @"D:\Nubis");
        foreach (var f in new[] { "//d", "//d/Nubis", "//d/Nubis/users", "//d/Nubis/users/github_1", "//d/Nubis/users/github_1/claude" })
            Assert.Contains($"Edit({f}/.mcp.json)", rules);
        Assert.Equal(rules.Count, rules.Distinct().Count());
    }
}
