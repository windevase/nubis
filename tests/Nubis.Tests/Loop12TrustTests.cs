using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 12 trust: 보통 경로로 열리지 않는 이름(끝의 점 · 공백, 장치 이름) · 큰 폴더 안쪽 · 스킬마다 고른 한도 · 끊긴 링크의 거부 규칙 · 꺼진 공유 여러 개</summary>
[Collection("settings")]
public sealed class Loop12TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop12-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly List<string> _links = new();

    public Loop12TrustTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
    }

    public void Dispose()
    {
        DataDirTrust.StoreDir = _store;
        DataDirTrust.ForgetSessionForTests();
        foreach (var link in _links) try { if (File.GetAttributes(link).HasFlag(FileAttributes.Directory)) Directory.Delete(link); else File.Delete(link); } catch { }
        try { Directory.Delete(@"\\?\" + _dir, recursive: true); } catch { }
    }

    private string Home => Path.Combine(_dir, "home");
    private string Config => Path.Combine(Home, ".claude");
    private string Data => Path.Combine(Home, "Nubis");
    private string Work => Path.Combine(Data, "claude");

    private static string Put(string dir, string relative, string content = "내용")
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>파일 · 폴더를 다른 사용자가 고칠 수 있게 연다</summary>
    private static string Open(string path)
    {
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        if (File.Exists(path))
        {
            var acl = new FileInfo(path).GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(acl);
            return path;
        }
        var info = Directory.CreateDirectory(path);
        var dirAcl = info.GetAccessControl();
        dirAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(dirAcl);
        return path;
    }

    /// <summary>정션을 만든다 (대상이 없어도 된다). 만들 수 없는 PC 면 false</summary>
    private bool Junction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!)
            p.WaitForExit();
        if (Directory.Exists(link)) { _links.Insert(0, link); return true; }
        TestEnvironment.CannotRun("정션을 만들 수 없음");
        return false;
    }

    private bool Symlink(string link, string target, bool folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { if (folder) Directory.CreateSymbolicLink(link, target); else File.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 수 없음"); return false; }
        _links.Insert(0, link);
        return true;
    }

    private ClaudeWorkFolder.Result Check(string? config = null) =>
        ClaudeWorkFolder.Check(Data, Work, overridden: false, config, Home);

    private static void Fill(string dir, int files)
    {
        Directory.CreateDirectory(dir);
        for (var i = 0; i < files; i++) File.WriteAllText(Path.Combine(dir, $"f{i}.txt"), "");
    }

    /// <summary>보통 경로로는 만들 수 없는 이름의 파일 (임시 폴더 안에서만)</summary>
    private static string PutRaw(string dir, string relative, string content = "내용") => Put(@"\\?\" + dir, relative, content);

    private static string Plain(string path) => path.Replace(@"\\?\", "");

    // ----- b-01 보통 경로로 열리지 않는 이름 -----

    [Theory]
    [InlineData(@"skills\evil.\SKILL.md")]
    [InlineData(@"skills\evil...\SKILL.md")]
    [InlineData(@"skills\nul\SKILL.md")]
    [InlineData(@"agents\sub \a.md")]
    [InlineData(@"commands\a\sub.\b\c.md")]
    [InlineData(@"rules\a.md.")]
    [InlineData(@"rules\nul")]
    public void b01_열려_있던_폴더의_특이한_이름도_확인할_것으로_나온다(string planted)
    {
        foreach (var inWork in new[] { true, false })   // 작업 폴더 · 그 위의 데이터 폴더
        {
            var data = Open(Path.Combine(_dir, "shared" + inWork, "Nubis"));
            var work = Directory.CreateDirectory(Path.Combine(data, "claude")).FullName;
            var file = PutRaw(inWork ? work : data, @".claude\" + planted);
            if (!inWork) Open(Path.Combine(data, "claude"));
            // 폴더에 Nubis 것이 아닌 .claude 가 있으면 좁히지 않으므로, 사용자가 직접 좁힌 것처럼 다시 만든다
            DataDirTrust.MarkExposed(data);
            Close(data);
            Assert.False(DataDirGuard.CanOthersWrite(data));
            var r = ClaudeWorkFolder.Check(data, work, overridden: true, profileDir: Path.Combine(_dir, "nobody"));
            Assert.Equal(new[] { Plain(file) }, r.Unverified.Select(Plain));
            Assert.Empty(r.Open);
            Assert.False(r.Clean);
        }
    }

    /// <summary>폴더와 이미 있는 하위 항목에서 Users 권한을 뺀다</summary>
    private static void Close(string dir)
    {
        var acl = new DirectoryInfo(dir).GetAccessControl();
        acl.PurgeAccessRules(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
        new DirectoryInfo(dir).SetAccessControl(acl);
        var work = Path.Combine(dir, "claude");
        acl = new DirectoryInfo(work).GetAccessControl();
        acl.PurgeAccessRules(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));
        new DirectoryInfo(work).SetAccessControl(acl);
    }

    [Theory]
    [InlineData("x.")]
    [InlineData("x ")]
    [InlineData("nul")]
    public void b01_특이한_이름은_지금_열려_있을_때만_알린다(string name)
    {
        Directory.CreateDirectory(Work);
        var file = PutRaw(Config, $@"skills\{name}\SKILL.md");
        PutRaw(Config, @"skills\ok\nul", "");   // Git Bash 의 > nul 이 만드는 파일
        Assert.Empty(Check(Config).UserConfig);
        Assert.Empty(Check().Open);
        Open(file);
        Assert.Equal(new[] { Plain(file) }, Check(Config).UserConfig.Select(Plain));
    }

    [Fact]
    public void b01_특이한_이름의_폴더_안_링크와_그런_폴더로_가는_링크도_따라간다()
    {
        Directory.CreateDirectory(Work);
        var shared = Open(Path.Combine(_dir, "shared"));
        var inner = @"\\?\" + Path.Combine(Config, @"skills\a.\inner");
        var target = @"\\?\" + Path.Combine(Home, @"dev\b.");
        PutRaw(Home, @"dev\b.\SKILL.md");
        var toOdd = Path.Combine(Config, @"skills\toOdd");
        if (!Symlink(inner, shared, folder: true) || !Symlink(toOdd, target, folder: true)) return;
        Assert.Equal(new[] { inner }, Check(Config).UserConfig);
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(target)}/**)", ClaudeGuard.DenyRules(Data, homeDir: Home));

        var acl = new DirectoryInfo(target).GetAccessControl();   // 폴더 자신만 (물려주지 않음)
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new DirectoryInfo(target).SetAccessControl(acl);
        Assert.Contains(toOdd, Check(Config).UserConfig);
    }

    [Fact]
    public void b01_긴_경로도_보고_닫혀_있으면_알리지_않는다()
    {
        Directory.CreateDirectory(Work);
        var file = PutRaw(Config, @"skills\x\" + string.Join("\\", Enumerable.Repeat(new string('d', 60), 6)) + @"\run.ps1");
        Assert.Empty(Check(Config).UserConfig);
        Open(file);
        Assert.Equal(new[] { Plain(file) }, Check(Config).UserConfig);
    }

    [Theory]
    [InlineData(@"C:\a\b.md", @"C:\a\b.md")]
    [InlineData(@"C:\a.b\.claude\x y", @"C:\a.b\.claude\x y")]
    [InlineData(@"C:\a.\b", @"\\?\C:\a.\b")]
    [InlineData(@"C:\a\b ", @"\\?\C:\a\b ")]
    [InlineData(@"\\srv\share\b.", @"\\?\UNC\srv\share\b.")]
    [InlineData(@"\\?\C:\a.\b", @"\\?\C:\a.\b")]
    public void b01_보통_이름의_경로는_바꾸지_않는다(string path, string expected) => Assert.Equal(expected, RawPath.Exact(path));

    [Fact]
    public void b01_접두어가_붙은_경로의_링크도_네트워크로_가는지_안다() =>
        Assert.Equal(@"\\evil\s\f", NetworkLinkGuard.NetworkTarget(@"\\?\C:\a.\l\f", p => p == @"\\?\C:\a.\l" ? @"\\evil\s" : null));

    // ----- b-02 · j-02 큰 폴더 안쪽 -----

    [Theory]
    [InlineData(@"node_modules\mypkg")]
    [InlineData(@"node_modules\@me\mypkg")]
    [InlineData(@"venv\Lib")]
    public void b02_큰_폴더_안의_링크는_열린_곳으로_갈_때만_알린다(string at)
    {
        Directory.CreateDirectory(Work);
        var skill = Path.Combine(Config, @"skills\s");
        Put(skill, "SKILL.md");
        Fill(Path.Combine(skill, @"node_modules\lib"), 2100);
        var mine = Directory.CreateDirectory(Path.Combine(Home, @"dev\mypkg")).FullName;
        var link = Path.Combine(skill, at);
        if (!Junction(link, mine) || !Junction(Path.Combine(skill, @"node_modules\gone"), Path.Combine(Home, @"dev\gone"))) return;
        Assert.Empty(Check(Config).UserConfig);   // npm link · 워크스페이스 · 끊긴 링크
        Open(mine);
        Assert.Equal(new[] { link }, Check(Config).UserConfig);
    }

    [Fact]
    public void b02_큰_폴더의_얕은_곳에_따로_열린_실행_파일은_알린다()
    {
        Directory.CreateDirectory(Work);
        var skill = Path.Combine(Config, @"skills\s");
        for (var i = 0; i < 400; i++) Put(skill, $@"node_modules\p{i}\index.js", "");
        Assert.Empty(Check(Config).UserConfig);
        var js = Open(Put(skill, @"node_modules\a\index.js"));
        var bat = Open(Put(skill, @"venv\Scripts\activate.bat"));
        Assert.Equal(new[] { js, bat }, Check(Config).UserConfig.Order());
    }

    [Theory]
    [InlineData(@"skills\venv\SKILL.md")]
    [InlineData(@"skills\node_modules\a\b\c\run.ps1")]
    [InlineData(@"agents\.git\a.md")]
    [InlineData(@"commands\venv\activate.md")]
    public void j02_스킬_명령_자리에_온_이름은_건너뛰지_않는다(string relative)
    {
        Directory.CreateDirectory(Work);
        var file = Put(Config, relative);
        Assert.Empty(Check(Config).UserConfig);
        Open(file);
        Assert.Equal(new[] { file }, Check(Config).UserConfig);
    }

    // ----- b-03 · j-03 한도 -----

    [Theory]
    [InlineData(".md")]
    [InlineData(".txt")]
    public void b03_파일이_많은_스킬이_다른_스킬을_가리지_않는다(string extension)
    {
        Directory.CreateDirectory(Work);
        var docs = Directory.CreateDirectory(Path.Combine(Config, @"skills\aaa\docs")).FullName;
        for (var i = 0; i < 2100; i++) File.WriteAllText(Path.Combine(docs, $"f{i}{extension}"), "");
        var run = Put(Config, @"skills\zzz\scripts\run.ps1");
        var same = Put(Config, @"skills\aaa\scripts\run.ps1");
        Assert.Empty(Check(Config).UserConfig);
        Open(run);
        Open(same);
        Assert.Equal(new[] { same, run }, Check(Config).UserConfig.Order());
    }

    [Fact]
    public void j03_스킬이_많아도_마지막_스킬의_지침까지_본다()
    {
        Directory.CreateDirectory(Work);
        for (var s = 0; s < 50; s++)
        {
            for (var f = 0; f < 45; f++) Put(Config, $@"skills\s{s:00}\a{f}.md", "");
            Put(Config, $@"skills\s{s:00}\SKILL.md", "");
        }
        Assert.Empty(Check(Config).UserConfig);
        var last = Open(Path.Combine(Config, @"skills\s49\SKILL.md"));
        Assert.Equal(new[] { last }, Check(Config).UserConfig);
    }

    // ----- b-04 끊긴 링크의 거부 규칙 -----

    [Fact]
    public void b04_끊긴_링크가_가리키는_자리에도_편집_거부를_건다()
    {
        Directory.CreateDirectory(Data);
        var dev = Directory.CreateDirectory(Path.Combine(Home, "dev")).FullName;
        string first = Path.Combine(Config, @"skills\old"), old = Path.Combine(dev, "old");
        if (!Junction(first, old) || !Junction(Path.Combine(Config, @"skills\twice"), first)) return;
        var rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        Assert.Single(rules, r => r == $"Edit({ClaudeGuard.ToRulePath(old)}/**)");
        Directory.CreateDirectory(old);
        Assert.Equal(rules, ClaudeGuard.DenyRules(Data, homeDir: Home));   // 대상을 만든 뒤와 같다

        if (!Symlink(Path.Combine(Config, @"agents\a.md"), @"..\..\dev\a.md", folder: false)) return;
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(Path.Combine(dev, "a.md"))})", ClaudeGuard.DenyRules(Data, homeDir: Home));
    }

    [Fact]
    public void b04_순환_링크는_그대로_둔다()
    {
        string a = Path.Combine(_dir, "a"), b = Path.Combine(_dir, "b");
        if (!Junction(a, b) || !Junction(b, a)) return;
        Assert.Equal(a, ClaudeWorkFolder.RealPath(a));
        Assert.Equal(Path.Combine(a, "x"), ClaudeWorkFolder.RealPath(Path.Combine(a, "x")));
    }

    // ----- b-05 꺼진 공유 여러 개 -----

    [Fact]
    public void b05_여러_공유의_응답_확인은_한꺼번에_시작한다()
    {
        Directory.CreateDirectory(Work);
        var id = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 4; i++)   // 이 PC 의 없는 공유
            if (!Symlink(Path.Combine(Config, $@"skills\s{i}"), $@"\\localhost\nubis-{id}-{i}\x", folder: true)) return;
        var (touch, limit) = (ShareProbe.Touch, ShareProbe.Limit);
        using var all = new System.Threading.CountdownEvent(4);
        var alone = 0;
        // 넷이 모두 시작해야 답한다. 하나씩 기다리면 첫 확인이 혼자 남는다
        ShareProbe.Touch = _ => { all.Signal(); if (!all.Wait(TimeSpan.FromSeconds(20))) System.Threading.Interlocked.Increment(ref alone); };
        ShareProbe.Limit = TimeSpan.FromMinutes(1);
        try
        {
            Check(Config);
            Assert.True(all.IsSet);
            Assert.Equal(0, alone);
        }
        finally { (ShareProbe.Touch, ShareProbe.Limit) = (touch, limit); }
    }
}
