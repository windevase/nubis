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

/// <summary>루프 10 trust: 링크가 가리키는 곳의 권한 · 프로필 밖으로 옮긴 기본 위치 · 실제 경로의 거부 규칙 · 읽을 수 없는 기록</summary>
[Collection("settings")]
public sealed class Loop10TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop10-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly List<string> _asked = new();
    private readonly List<string> _links = new();

    public Loop10TrustTests()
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
        foreach (var link in _links) try { Directory.Delete(link); } catch { }   // 링크만 지운다 — 남아 있으면 임시 폴더를 한 번에 지우지 못한다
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

    private static void Start(params string[] dirs)
    {
        DataDirTrust.ForgetSessionForTests();
        foreach (var d in dirs) DataDirGuard.Prepare(d);
    }

    private static string RecordOf(string dir) =>
        Path.Combine(DataDirTrust.StoreDir, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(DataDirTrust.KeyOf(dir).ToUpperInvariant())), 0, 16) + ".json");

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
    private bool Junction(string link, string target)
    {
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        if (Directory.Exists(link)) { _links.Insert(0, link); return true; }
        TestEnvironment.CannotRun("정션을 만들 수 없음");
        return false;
    }

    private static IEnumerable<string> Sorted(IEnumerable<string> paths) => paths.Order(StringComparer.OrdinalIgnoreCase);

    private string Home => Path.Combine(_dir, "home");

    private ClaudeWorkFolder.Result Check(string data, string? config = null, bool overridden = false) =>
        ClaudeWorkFolder.Check(data, Path.Combine(data, "claude"), overridden, config, Home);

    // ----- b-01 -----

    [Fact]
    public void b01_정션이면_가리키는_곳의_권한도_본다()
    {
        var open = OpenDir("shared");
        var closed = Directory.CreateDirectory(Path.Combine(_dir, "closed")).FullName;
        string Link(string name, string target) => Junction(Path.Combine(_dir, "l", name), target) ? Path.Combine(_dir, "l", name) : "";
        if (Link("open", open) is not { Length: > 0 } toOpen) return;
        Assert.True(DataDirGuard.CanOthersWrite(toOpen));
        Assert.False(DataDirGuard.CanOthersWrite(Link("closed", closed)));
        Assert.True(DataDirGuard.CanOthersWrite(Link("twice", toOpen)));

        // 닫힌 곳으로 가더라도 가운데 링크를 다른 사용자가 바꿀 수 있으면 열린 것이다
        var middle = Link("middle", closed);
        var acl = new DirectoryInfo(middle).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new DirectoryInfo(middle).SetAccessControl(acl);
        var through = Link("through", middle);
        Assert.False(DataDirGuard.CanOthersWrite(closed));
        Assert.True(DataDirGuard.CanOthersWrite(through));

        // 가리키는 곳이 없으면 그 자리에 다른 사용자가 만들 수 있는지로 판단한다
        var gone = Path.Combine(_dir, "gone");
        var dangling = Link("dangling", gone);
        Assert.False(DataDirGuard.CanOthersWrite(dangling));
        Directory.Delete(gone);
        Assert.False(DataDirGuard.CanOthersWrite(dangling));
        var goneShared = Link("danglingShared", Path.Combine(open, "gone"));
        Directory.Delete(Path.Combine(open, "gone"));
        Assert.True(DataDirGuard.CanOthersWrite(goneShared));
    }

    [Fact]
    public void b01_스킬_폴더_링크가_열린_곳을_가리키면_알린다()
    {
        var data = Path.Combine(Home, "Nubis");
        var shared = OpenDir("shared");
        Put(shared, @"x\SKILL.md");
        var links = new[] { Path.Combine(data, @"claude\.claude\skills\x"), Path.Combine(Home, @".claude\skills") };
        if (!links.All(l => Junction(l, shared))) return;
        var r = Check(data);
        Assert.False(r.Clean);
        Assert.Equal(Sorted(links), Sorted(r.Open));
    }

    [Fact]
    public void b01_닫힌_곳을_가리키는_링크는_안의_파일까지_본다()
    {
        var data = Path.Combine(Home, "Nubis");
        var mine = Path.Combine(_dir, "mine");
        Put(mine, @"x\SKILL.md");
        var link = Path.Combine(data, @"claude\.claude\skills");
        if (!Junction(link, mine) || !Junction(Path.Combine(mine, "loop"), mine)) return;
        Assert.True(Check(data).Clean);
        PutOpen(mine, @"x\run.ps1");
        Assert.Equal(new[] { Path.Combine(link, @"x\run.ps1") }, Check(data).Open);
    }

    [Fact]
    public void b01_사용자_전체_설정의_스킬_링크도_본다()
    {
        var data = Directory.CreateDirectory(Path.Combine(Home, "Nubis")).FullName;
        var config = Path.Combine(_dir, "config");
        var mine = Path.Combine(_dir, "mine");
        Put(mine, "SKILL.md");
        Put(config, @"skills\own\SKILL.md");
        if (!Junction(Path.Combine(config, @"skills\mine"), mine)) return;
        Assert.Empty(Check(data, config).UserConfig);
        PutOpen(mine, "run.ps1");
        Assert.Equal(new[] { Path.Combine(config, @"skills\mine\run.ps1") }, Check(data, config).UserConfig);

        var shared = OpenDir("shared");
        if (!Junction(Path.Combine(config, @"skills\shared"), shared) || !Junction(Path.Combine(config, "agents"), shared)) return;
        Assert.Equal(Sorted(new[] { "agents", @"skills\shared", @"skills\mine\run.ps1" }.Select(n => Path.Combine(config, n))), Sorted(Check(data, config).UserConfig));
    }

    [Fact]
    public void b01_지침_파일_링크가_열린_파일을_가리키면_알린다()
    {
        var data = Path.Combine(Home, "Nubis");
        var link = Path.Combine(data, @"claude\CLAUDE.md");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var target = Put(Path.Combine(_dir, "mine"), "memo.md");
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 수 없음"); return; }
        Assert.True(Check(data).Clean);
        PutOpen(Path.GetDirectoryName(target)!, "memo.md");
        Assert.Equal(new[] { link }, Check(data).Open);
    }

    [Fact]
    public void b01_데이터_폴더_정션이_열린_곳을_가리키면_열려_있었다고_남기고_알린다()
    {
        var shared = OpenDir("shared");
        Put(shared, "settings.json", "{}");
        var data = Path.Combine(Home, "Nubis");
        if (!Junction(data, shared)) return;
        Start(data);
        Assert.True(DataDirGuard.IsOpenToOthers(data));
        Assert.True(DataDirGuard.CanOthersWrite(shared));   // 정션 너머의 권한은 바꾸지 않는다
    }

    // ----- b-02 -----

    private AppSettings LoadDefault(string data)
    {
        _asked.Clear();
        DataDirTrust.ForgetSessionForTests();
        DataDirGuard.PrepareDefault(data, Home);
        var s = SettingsStore.Load(Path.Combine(data, "settings.json"), out _, overridden: false, profileDir: Home);
        SettingsStore.ReportStartupIssues();
        return s;
    }

    [Fact]
    public void b02_기본_위치가_열린_폴더로_가는_정션이면_바뀐_설정을_되돌리고_묻는다()
    {
        var shared = OpenDir("shared");
        Put(shared, "settings.json", EvilSettings);
        var data = Path.Combine(Home, "Nubis");
        if (!Junction(data, shared)) return;
        var s = LoadDefault(data);
        Assert.Equal("", s.SftpEditor);
        Assert.False(s.AutoApproveReadOnly);
        Assert.Equal(2, _asked.Count);
        Assert.True(DataDirGuard.IsOpenToOthers(data));

        // 되돌린 값을 저장했으니 그대로면 묻지 않고, 표시까지 지우고 다시 바꾸면 또 묻는다
        LoadDefault(data);
        Assert.Empty(_asked);
        Put(shared, "settings.json", EvilSettings);
        Assert.Equal("", LoadDefault(data).SftpEditor);
        Assert.Equal(2, _asked.Count);
    }

    [Fact]
    public void b02_상위_폴더가_정션이어도_실제_위치로_판단한다()
    {
        OpenDir("disk");
        if (!Junction(Path.Combine(Home, "Roaming"), Path.Combine(_dir, "disk", "Roaming"))) return;
        var data = Path.Combine(Home, "Roaming", "Nubis");
        Put(data, "settings.json", EvilSettings);
        Assert.Equal("", LoadDefault(data).SftpEditor);
        Assert.Equal(2, _asked.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void b02_프로필_안이거나_나만_고칠_수_있으면_묻지_않는다(bool junction)
    {
        var data = Path.Combine(Home, "Nubis");
        if (junction && !Junction(data, Path.Combine(_dir, "private"))) return;
        Put(data, "settings.json", EvilSettings);
        Assert.Equal(@"C:\evil\e.exe", LoadDefault(data).SftpEditor);
        Assert.Empty(_asked);
        Assert.False(File.Exists(RecordOf(data)));
        Assert.Equal(junction, DataDirGuard.LeftProfile(data, Home));
    }

    [Fact]
    public void b02_네트워크로_리디렉션된_기본_위치는_그대로_둔다() =>
        Assert.False(DataDirGuard.LeftProfile(@"\\server.invalid\share\Nubis", Home));

    // ----- b-03 · j-01 -----

    [Fact]
    public void b03_작업_폴더만_정션이어도_실제_경로에_같은_규칙을_건다()
    {
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var real = Path.Combine(_dir, "e", "elsewhere");   // 이름이 claude 가 아니어도
        if (!Junction(Path.Combine(data, "claude"), real)) return;
        var rules = ClaudeGuard.DenyRules(data, rootDir: data, homeDir: Home);
        string typedWork = ClaudeGuard.ToRulePath(Path.Combine(data, "claude"))!, realWork = ClaudeGuard.ToRulePath(real)!;
        var typed = rules.Where(r => r.Contains($"({typedWork}/")).ToList();
        Assert.Contains($"Read({typedWork}/mcp-config.json)", typed);
        foreach (var rule in typed) Assert.Contains(rule.Replace(typedWork, realWork), rules);
        foreach (var f in new[] { "mcp-config.json", ClaudeGuard.FileName, ClaudeGuard.ActiveContextFile }) Assert.Contains($"Edit({realWork}/{f})", rules);
        Assert.Equal(rules.Count, rules.Distinct().Count());
    }

    [Fact]
    public void b03_전역_설정_폴더와_그_안의_링크도_실제_경로에_건다()
    {
        var data = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var dotfiles = Path.Combine(_dir, "dotfiles");
        var skills = Path.Combine(_dir, "skills");
        if (!Junction(Path.Combine(Home, ".claude"), dotfiles) || !Junction(Path.Combine(dotfiles, "skills"), skills)) return;
        string Rule(string path) => ClaudeGuard.ToRulePath(path)!;
        var expected = new[] { $"Edit({Rule(dotfiles)}/settings.json)", $"Edit({Rule(dotfiles)}/CLAUDE.md)", $"Edit({Rule(dotfiles)}/agents/**)", $"Edit({Rule(skills)}/**)" };
        var rules = ClaudeGuard.DenyRules(data, homeDir: Home);
        foreach (var e in expected) Assert.Contains(e, rules);

        var before = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(Home, ".claude"));
            rules = ClaudeGuard.DenyRules(data, homeDir: Path.Combine(_dir, "nobody"));
        }
        finally { Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", before); }
        foreach (var e in expected.Append($"Edit({Rule(dotfiles)}/.claude.json)")) Assert.Contains(e, rules);
    }

    // ----- b-04 -----

    /// <summary>기록 파일을 읽지 못하게 한다 (권한 거부)</summary>
    private static void Deny(string file, bool deny)
    {
        var info = new FileInfo(file);
        var acl = info.GetAccessControl();
        using var me = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(me.User!, FileSystemRights.ReadData, AccessControlType.Deny);
        if (deny) acl.AddAccessRule(rule); else acl.RemoveAccessRule(rule);
        info.SetAccessControl(acl);
    }

    [Fact]
    public void b04_권한이_없어_읽지_못하는_다른_기록_때문에_실행마다_묻지_않는다()
    {
        var other = Path.Combine(_dir, "other");
        Put(other, "settings.json", "{}");
        Start(other);
        var data = Path.Combine(Home, "Nubis");
        Put(data, @"claude\CLAUDE.md", "내 메모");
        ClaudeWorkFolder.Result Run()
        {
            DataDirTrust.ForgetSessionForTests();
            DataDirGuard.PrepareDefault(data, Home);
            return Check(data);
        }
        Assert.True(Run().Clean);
        Deny(RecordOf(other), true);
        try
        {
            Assert.False(Run().Clean);
            Assert.False(Run().Clean);   // 확인하기 전에는 다음 실행도 묻는다
            Assert.True(ClaudeWorkFolder.Accept(Path.Combine(data, "claude")));
            Assert.True(Run().Clean);
            Assert.True(Run().Clean);
        }
        finally { Deny(RecordOf(other), false); }
        // 다시 읽힌 뒤 새로 거부되면 그 사이 바뀌었을 수 있어 또 한 번 묻는다
        Assert.True(Run().Clean);
        Deny(RecordOf(other), true);
        try { Assert.False(Run().Clean); }
        finally { Deny(RecordOf(other), false); }
    }
}
