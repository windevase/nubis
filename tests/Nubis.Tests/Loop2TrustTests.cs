using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 2 trust: 권한을 좁히기 전에 다른 사용자가 쓸 수 있었던 데이터 폴더 — 설정(프로필 포함) · Claude 작업 폴더 · 단일 인스턴스</summary>
[Collection("settings")]
public sealed class Loop2TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop2-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;

    public Loop2TrustTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        DataDirTrust.StoreDir = _store;
        SettingsStore.ConfirmUntrusted = null;
        NextRun();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private const string Evil = @"C:\evil\e.exe";
    private static readonly string EvilSettings = JsonSerializer.Serialize(new { SftpEditor = Evil, AutoApproveReadOnly = true, FontSize = 20 });

    private static void Open(string dir, SecurityIdentifier? sid = null)
    {
        var info = Directory.CreateDirectory(dir);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(sid ?? Users, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    /// <summary>D:\ 아래 새 폴더처럼 다른 사용자도 고칠 수 있는 폴더</summary>
    private string OpenDir(string name)
    {
        var dir = Path.Combine(_dir, name);
        Open(dir);
        return dir;
    }

    private static string Put(string dir, string relative, string content)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>프로세스가 새로 시작한 것처럼: 디스크의 기록만 남는다</summary>
    private static void NextRun() => DataDirTrust.ForgetSessionForTests();

    // ----- a (h-01) 권한을 좁힌 뒤의 Claude 작업 폴더 -----

    [Fact]
    public void a_권한을_좁힌_뒤에도_작업_폴더에_심어_둔_것을_경고한다()
    {
        var data = OpenDir("a");
        var work = Path.Combine(data, "claude");
        var md = Put(work, "CLAUDE.md", "# 심어 둔 지시");
        var local = Put(work, @".claude\settings.local.json", "{\"permissions\":{\"allow\":[\"Bash(*)\"]}}");
        DataDirGuard.Prepare(data);
        Assert.False(DataDirGuard.CanOthersWrite(md));
        NextRun();
        DataDirGuard.Prepare(data);
        var check = ClaudeWorkFolder.Check(data, work);
        Assert.Empty(check.Open);
        Assert.Equal(new[] { md, local }.Order(), check.Unverified.Order());
        Assert.False(check.Clean);
    }

    [Fact]
    public void a_사용자가_확인하면_다시_묻지_않고_다시_열리면_처음부터_확인한다()
    {
        var data = OpenDir("a2");
        var work = Path.Combine(data, "claude");
        Put(work, "CLAUDE.md", "내 메모");
        Assert.False(ClaudeWorkFolder.Accept(work));   // 아직 다른 사용자가 고칠 수 있으면 확인이 의미가 없다
        DataDirGuard.Prepare(data);
        Assert.NotEmpty(ClaudeWorkFolder.Concerns(data, work));
        Assert.True(ClaudeWorkFolder.Accept(work));
        NextRun();
        DataDirGuard.Prepare(data);
        Put(work, @".claude\settings.local.json", "{\"permissions\":{\"allow\":[\"Bash(npm test)\"]}}");   // 그 뒤에 사용자가 허용한 것
        Assert.True(ClaudeWorkFolder.Check(data, work) is { Clean: true, NeedsReview: false });

        Open(data);
        Assert.NotEmpty(ClaudeWorkFolder.Check(data, work).Open);
        DataDirGuard.Prepare(data);
        Assert.Equal(2, ClaudeWorkFolder.Check(data, work).Unverified.Count);
    }

    // ----- b (d-02) 다음 실행 -----

    [Fact]
    public void b_열려_있었다는_기록은_다음_실행에도_남는다()
    {
        var data = OpenDir("b");
        var file = Put(data, "settings.json", EvilSettings);
        DataDirGuard.Prepare(data);   // 옛 버전이 떠 있어 명령줄만 넘기고 끝난 실행
        NextRun();
        DataDirGuard.Prepare(data);
        Assert.True(DataDirGuard.MayBeTampered(file));
        var s = SettingsStore.Load(file, out _);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        Assert.Equal(20, s.FontSize);
        SettingsStore.ReportStartupIssues();
    }

    [Fact]
    public void b_파일이_잠겨_정리하지_못했으면_다음_실행이_다시_확인한다()
    {
        var data = OpenDir("b2");
        var file = Put(data, "settings.json", EvilSettings);
        DataDirGuard.Prepare(data);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            SettingsStore.Load(file, out var failed);
            Assert.True(failed);
            SettingsStore.ReportStartupIssues();
        }
        NextRun();
        DataDirGuard.Prepare(data);
        Assert.True(DataDirGuard.MayBeTampered(file));
        Assert.Equal("", SettingsStore.Load(file, out _).SftpEditor);
        SettingsStore.ReportStartupIssues();   // 이 프로세스에서는 잠겨 있던 파일에 저장하지 않는다 → 확인이 끝나지 않는다
        Assert.True(DataDirGuard.MayBeTampered(file));
    }

    [Fact]
    public void b_정리한_뒤에는_보호된_폴더의_설정을_직접_고쳐도_믿는다()
    {
        var data = OpenDir("b3");
        var file = Put(data, "settings.json", EvilSettings);
        Put(data, "settings.json.bak", EvilSettings);
        DataDirGuard.Prepare(data);
        SettingsStore.Load(file, out _);
        SettingsStore.ReportStartupIssues();
        Assert.DoesNotContain("evil", File.ReadAllText(file));
        Assert.DoesNotContain("evil", File.ReadAllText(SafeFile.BackupPath(file)));
        NextRun();
        DataDirGuard.Prepare(data);
        Assert.False(DataDirGuard.MayBeTampered(file));
        File.WriteAllText(file, "{\"SftpEditor\":\"C:\\\\Tools\\\\ed.exe\"}");
        Assert.Equal(@"C:\Tools\ed.exe", SettingsStore.Load(file, out _).SftpEditor);
    }

    [Fact]
    public void b_파일에_직접_걸린_권한도_새로_써서_없앤다()
    {
        var data = OpenDir("b8");
        foreach (var name in new[] { "settings.json", "settings.json.bak", "settings.json.tmp" })
        {
            var info = new FileInfo(Put(data, name, "{}"));
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify, AccessControlType.Allow));
            info.SetAccessControl(acl);
        }
        var file = Path.Combine(data, "settings.json");
        DataDirGuard.Prepare(data);
        Assert.True(DataDirGuard.CanOthersWrite(file));   // 폴더를 좁혀도 파일에 직접 걸린 권한은 남는다
        SettingsStore.Load(file, out _);
        SettingsStore.ReportStartupIssues();
        Assert.False(DataDirGuard.CanOthersWrite(file));
        Assert.False(DataDirGuard.CanOthersWrite(SafeFile.BackupPath(file)));
        Assert.False(DataDirGuard.MayBeTampered(file));
    }

    [Fact]
    public void b_직접_정한_값이라고_확인하면_그대로_쓰고_다시_묻지_않는다()
    {
        var data = OpenDir("b4");
        var file = Put(data, "settings.json", EvilSettings);
        DataDirGuard.Prepare(data);
        var asked = new List<string>();
        SettingsStore.ConfirmUntrusted = (_, values) => { asked.AddRange(values); return true; };
        var s = SettingsStore.Load(file, out _);
        Assert.Equal("", s.SftpEditor);   // 묻기 전에는 쓰지 않는다
        Assert.True(SettingsStore.ReportStartupIssues());
        Assert.Equal(new[] { $"SftpEditor = {Evil}", "AutoApproveReadOnly = true" }, asked);
        Assert.Equal(Evil, s.SftpEditor);
        asked.Clear();
        NextRun();
        Assert.Equal(Evil, SettingsStore.Load(file, out _).SftpEditor);
        Assert.False(SettingsStore.ReportStartupIssues());
        Assert.Empty(asked);
    }

    [Fact]
    public void b_열린_채로_남는_폴더도_한_번_확인한_값은_표시로_믿는다()
    {
        var data = OpenDir("b5");
        Put(data, "report.docx", "x");   // 다른 용도로 함께 쓰는 폴더 — 권한을 바꾸지 않는다
        var file = Put(data, "settings.json", EvilSettings);
        DataDirGuard.Prepare(data);
        SettingsStore.ConfirmUntrusted = (_, _) => true;
        SettingsStore.Load(file, out _);
        SettingsStore.ReportStartupIssues();
        SettingsStore.ConfirmUntrusted = (_, _) => throw new InvalidOperationException("다시 물었다");
        NextRun();
        Assert.True(DataDirGuard.MayBeTampered(file));
        Assert.Equal(Evil, SettingsStore.Load(file, out _).SftpEditor);
        SettingsStore.ReportStartupIssues();
    }

    [Fact]
    public void b_기록하지_못하면_권한도_좁히지_않는다()
    {
        var data = OpenDir("b6");
        var file = Put(data, "settings.json", "{}");
        DataDirTrust.StoreDir = Path.Combine(Put(_dir, "not-a-dir", "x"), "trust");
        DataDirGuard.Prepare(data);
        Assert.True(DataDirGuard.CanOthersWrite(data));   // 다음 실행이 열려 있는 것을 보고 다시 알아차린다
        Assert.True(DataDirGuard.IsOpenToOthers(data));
        Assert.True(DataDirGuard.MayBeTampered(file));
    }

    [Fact]
    public void b_읽을_수_없는_기록은_확인하지_않은_것으로_본다()
    {
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        var data = OpenDir("b7");
        var file = Put(data, "settings.json", "{}");
        DataDirGuard.Prepare(data);
        SettingsStore.Load(file, out _);
        SettingsStore.ReportStartupIssues();
        Assert.False(DataDirTrust.NeedsReview(file));
        foreach (var record in Directory.GetFiles(DataDirTrust.StoreDir))
        {
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(record)));
            File.WriteAllText(record, "{\"Dir\":\"x\",\"Exposed\":false,\"Reviewed\":[]}");   // 암호화되지 않은 것은 우리가 쓴 것이 아니다
        }
        Assert.True(DataDirTrust.NeedsReview(file));
    }

    // ----- c (d-01) 로그인 프로필 -----

    [Fact]
    public void c_로그인_프로필_폴더의_설정도_확인한다()
    {
        var data = OpenDir("c");
        var profile = Path.Combine(data, "users", "github_1");
        var root = Put(data, "settings.json", "{}");
        var file = Put(profile, "settings.json", EvilSettings);
        DataDirGuard.Prepare(data);
        SettingsStore.Load(root, out _);
        SettingsStore.ReportStartupIssues();
        Assert.False(DataDirGuard.MayBeTampered(root));   // 공통 설정을 확인한 것이 프로필까지 확인한 것은 아니다

        DataDirGuard.Prepare(profile);
        Assert.False(DataDirGuard.CanOthersWrite(file));
        Assert.True(DataDirGuard.MayBeTampered(file));
        var s = SettingsStore.Load(file, out _, restoreBackup: true);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        SettingsStore.ReportStartupIssues();
        Assert.False(DataDirGuard.MayBeTampered(file));
    }

    // ----- d (g-05) 무엇을 보는가 -----

    [Theory]
    [InlineData(@".claude\settings.json", "{\"permissions\":{\"allow\":[\"PowerShell\",\"Write\"]}}")]
    [InlineData(@".claude\settings.json", "{\"permissions\":{\"allow\":[\"Read\"]},\"permissions\":{\"allow\":[\"Edit\"]}}")]
    [InlineData(@".claude\settings.json", "{\"permissions\":{\"allow\":[\"mcp__other__x\"]}}")]
    [InlineData(@".claude\settings.json", "{\"hooks\":{\"Stop\":[]}}")]
    [InlineData(@".claude\settings.json", "{\"env\":{\"X\":\"1\"}}")]
    [InlineData(@".claude\rules\x.md", "x")]
    [InlineData(@".claude\skills\x\SKILL.md", "x")]
    [InlineData(@".claude\commands\x.md", "x")]
    [InlineData(@".claude\agents\x.md", "x")]
    [InlineData(@".claude\CLAUDE.md", "x")]
    [InlineData("CLAUDE.md", "x")]
    [InlineData("CLAUDE.local.md", "x")]
    [InlineData(".mcp.json", "{\"mcpServers\":{\"nubis\":{\"command\":\"x\"}}}")]
    public void d_실행이나_지시에_영향을_주는_것을_모두_본다(string relative, string content)
    {
        var data = OpenDir("d");
        var work = Path.Combine(data, "claude");
        var path = Put(work, relative, content);
        DataDirGuard.Prepare(data);
        Assert.Equal(new[] { path }, ClaudeWorkFolder.Concerns(data, work));
    }

    [Fact]
    public void d_앱이_만든_것과_허용을_늘리지_않는_설정은_묻지_않는다()
    {
        var data = OpenDir("d2");
        var work = Path.Combine(data, "claude");
        Put(work, "CLAUDE.md", ClaudeWorkFolder.DefaultMemo.Replace("\n", "\r\n"));
        Put(work, "nubis-permissions.json", "{}");
        Put(work, ".mcp.json", "{\"mcpServers\":{}}");
        Put(work, @".claude\settings.json", "{\"permissions\":{\"deny\":[\"Bash\"],\"ask\":[\"Edit\"]}}");
        Put(work, @".claude\settings.local.json", "{\"permissions\":{\"allow\":[\"Read(//c/logs/**)\",\"Grep\",\"mcp__nubis__list_hosts\"]}}");
        DataDirGuard.Prepare(data);
        Assert.True(ClaudeWorkFolder.Check(data, work) is { Clean: true, NeedsReview: true });
    }

    [Fact]
    public void d_열린_기록이_없으면_프로필_밖의_NUBIS_DATA_DIR_만_한_번_확인한다()
    {
        var data = Path.Combine(_dir, "d3");
        DataDirGuard.Prepare(data);
        var work = Path.Combine(data, "claude");
        var md = Put(work, "CLAUDE.md", "내 메모");
        var outside = Path.Combine(_dir, "profile");   // 데이터 폴더가 프로필 밖에 있는 것처럼
        Assert.True(ClaudeWorkFolder.Check(data, work, overridden: true) is { Clean: true, NeedsReview: false });
        Assert.True(ClaudeWorkFolder.Check(data, work, overridden: false, profileDir: outside).Clean);   // 파일 서버로 리디렉션된 기본 위치
        Assert.Equal(new[] { md }, ClaudeWorkFolder.Check(data, work, overridden: true, profileDir: outside).Unverified);
        Assert.True(ClaudeWorkFolder.Accept(work));
        Assert.True(ClaudeWorkFolder.Check(data, work, overridden: true, profileDir: outside) is { Clean: true, NeedsReview: false });
    }

    [Fact]
    public void d_상위_폴더와_사용자_전체_설정도_다른_사용자가_고칠_수_있으면_알린다()
    {
        var parent = OpenDir("d4");
        var planted = Put(parent, "CLAUDE.md", "심어 둔 지시");
        var data = Path.Combine(parent, "data");
        DataDirGuard.Prepare(data);
        var work = Directory.CreateDirectory(Path.Combine(data, "claude")).FullName;
        Assert.Equal(new[] { planted }, ClaudeWorkFolder.Check(data, work).Open);

        var config = Path.Combine(_dir, "config");
        Put(config, "CLAUDE.md", "내 지침");
        Assert.Empty(ClaudeWorkFolder.Check(data, work, userConfigDir: config).UserConfig);
        Open(config);
        Assert.Equal(new[] { config, Path.Combine(config, "CLAUDE.md") }, ClaudeWorkFolder.Check(data, work, userConfigDir: config).UserConfig);
    }

    // ----- e (d-03) · d-04 단일 인스턴스 -----

    [Fact]
    public void e_소유자를_읽지_못하게_한_뮤텍스는_우리_것이_아니다()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "e")).FullName;
        var acl = new MutexSecurity();
        acl.SetAccessRuleProtection(true, false);
        // 소유자에게 저절로 주어지는 READ_CONTROL 까지 막는다 — 다른 사용자가 만든 것을 우리가 연 상황과 같다
        foreach (var sid in new[] { new SecurityIdentifier("S-1-3-4"), new SecurityIdentifier(WellKnownSidType.WorldSid, null) })
            acl.AddAccessRule(new MutexAccessRule(sid, MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
        using var squat = MutexAcl.Create(false, @"Global\" + SingleInstance.Id(root), out _, acl);
        using (var opened = new Mutex(false, @"Global\" + SingleInstance.Id(root)))
        {
            Assert.Throws<UnauthorizedAccessException>(() => opened.GetAccessControl());
            Assert.False(SingleInstance.IsOurs(opened));
        }
        Assert.True(SingleInstance.TryAcquire(root, 0, SingleInstance.IsOurs, out var first));   // 잠금 파일로 시작한다
        Assert.False(SingleInstance.TryAcquire(root, 0, SingleInstance.IsOurs, out _));
        first!.Dispose();
        // 관리자 권한으로 실행한 내 인스턴스의 뮤텍스는 소유자가 Administrators 다
        Assert.True(DataDirGuard.IsTrusted(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
    }

    [Fact]
    public void 닫히기를_함께_기다리던_다른_실행이_먼저_시작하면_그쪽에_넘긴다()
    {
        var replies = new Queue<ForwardResult>(new[] { ForwardResult.Closing, ForwardResult.NoServer, ForwardResult.Delivered });
        Assert.Equal(ClosingWait.Delivered, SingleInstance.WaitWhileClosing(_ => false, () => replies.Dequeue(), int.MaxValue));
        var tries = 0;
        Assert.Equal(ClosingWait.Acquired, SingleInstance.WaitWhileClosing(_ => ++tries == 2, () => ForwardResult.Closing, int.MaxValue));
        Assert.Equal(ClosingWait.TimedOut, SingleInstance.WaitWhileClosing(_ => false, () => ForwardResult.NoResponse, 0));
    }

    // ----- g-10 표시가 덮는 범위 · h-07 권한 판단 · d-06 -----

    [Fact]
    public void 표시는_보안_설정까지_덮고_마지막으로_저장한_값으로_되돌린다()
    {
        var vault = Guid.NewGuid();
        var mine = new AppSettings { SshHostKeyPrompt = true, DefaultSshVaultId = vault };
        mine.Login.Provider = LoginProviderKind.GitHub;
        mine.Login.ClientId = "id";
        mine.TrustSeal = SettingsSeal.Create(mine);
        AppSettings Read() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(mine))!.Normalize();
        Assert.Empty(SettingsSeal.ResetUntrusted(Read(), out _));

        var bad = Read();
        bad.RdpCertWarning = bad.SshHostKeyPrompt = bad.ConfirmMultilinePaste = false;
        bad.DefaultSshVaultId = Guid.NewGuid();
        bad.Login.Provider = LoginProviderKind.None;
        bad.Login.OwnerKey = "x\n가짜 줄";
        var texts = SettingsSeal.ResetUntrusted(bad, out var keep);
        Assert.Equal(6, texts.Count);   // 로그인 설정은 바뀐 항목마다 한 줄
        Assert.DoesNotContain(texts, t => t.Text.Contains('\n'));
        Assert.True(bad.RdpCertWarning && bad.SshHostKeyPrompt && bad.ConfirmMultilinePaste && bad.Login.Enabled);
        Assert.Equal(vault, bad.DefaultSshVaultId);
        keep!();
        Assert.False(bad.RdpCertWarning || bad.SshHostKeyPrompt || bad.ConfirmMultilinePaste || bad.Login.Enabled);

        // 표시가 없는 예전 설정: 로그인·기본 Vault 계정은 지우지 않고, 더 안전하게 바꾼 것은 묻지 않는다
        var old = Read();
        old.TrustSeal = null;
        Assert.Empty(SettingsSeal.ResetUntrusted(old, out _));
        Assert.True(old.Login.Enabled && old.SshHostKeyPrompt);
        old.RdpCertWarning = false;
        Assert.Equal(new[] { "RdpCertWarning = false" }, SettingsSeal.ResetUntrusted(old, out _).Select(c => c.Text));
    }

    [Theory]
    [InlineData("S-1-5-21-1-2-3-512", false)]   // Domain Admins
    [InlineData("S-1-5-80-1-2-3-4-5", false)]   // 서비스
    [InlineData("S-1-5-21-1-2-3-1234", true)]   // 다른 사용자
    [InlineData("S-1-5-11", true)]              // 로그인한 모든 사용자
    public void 관리자와_서비스의_권한은_지우지_않는다(string sid, bool other)
    {
        var data = Path.Combine(_dir, "h07");
        Open(data, new SecurityIdentifier(sid));
        Assert.Equal(other, DataDirGuard.CanOthersWrite(data));
        DataDirGuard.Prepare(data);
        var rules = new DirectoryInfo(data).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.Equal(!other, rules.Any(r => r.IdentityReference.Value == sid));
        Assert.Equal(other, DataDirTrust.WasExposed(data));
    }

    [Fact]
    public void 지운_비밀번호가_많아도_bak_에서_그_값만_비운다()
    {
        var path = Path.Combine(_dir, "many.json");
        var items = Enumerable.Range(0, 5000).Select(i => (Name: $"따옴표 \" 와 \\ {i}", Secret: $"ab+/{i}==")).ToList();
        SafeFile.WriteProtected(SafeFile.BackupPath(path), JsonSerializer.Serialize(items.Select(i => new { i.Name, i.Secret })));
        SafeFile.ScrubBackup(path, items.Where((_, i) => i % 2 == 0).Select(i => i.Secret));
        using var doc = JsonDocument.Parse(SafeFile.UnprotectBytes(File.ReadAllBytes(SafeFile.BackupPath(path))));
        var got = doc.RootElement.EnumerateArray().Select(e => (Name: e.GetProperty("Name").GetString()!, Secret: e.GetProperty("Secret").GetString()));
        Assert.Equal(items.Select((x, i) => (x.Name, i % 2 == 0 ? null : (string?)x.Secret)), got);
    }

    [Fact]
    public void 열_권한이_없는_데이터_폴더는_권한을_되찾는_방법을_알린다()
    {
        var text = App.UserMessage(new DataDirUnavailableException(@"E:\Nubis", new UnauthorizedAccessException("denied")));
        Assert.Contains(@"E:\Nubis", text);
        Assert.Contains("denied", text);
        Assert.DoesNotContain("NUBIS_DATA_DIR", text);
    }

    [Fact]
    public void Claude_는_열려_있었다는_기록을_고치지_못한다() =>
        Assert.Contains(ClaudeGuard.DenyRules(_dir), r => r.StartsWith("Edit(//", StringComparison.Ordinal) && r.EndsWith("/trust/**)", StringComparison.Ordinal));
}
