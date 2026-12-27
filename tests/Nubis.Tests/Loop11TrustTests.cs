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

/// <summary>루프 11 trust: 스킬을 링크로 둔 정상 사용자에게 경고하지 않기 (끊긴 링크 · 큰 폴더 · 응답 없는 공유) · 스킬 안쪽 링크의 거부 규칙</summary>
[Collection("settings")]
public sealed class Loop11TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop11-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly List<string> _links = new();

    public Loop11TrustTests()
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
        try { Directory.Delete(_dir, recursive: true); } catch { }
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

    // ----- b-01 끊긴 링크 -----

    [Fact]
    public void b01_대상을_지운_스킬_링크는_상위_폴더가_닫혀_있으면_알리지_않는다()
    {
        Directory.CreateDirectory(Work);
        var dev = Directory.CreateDirectory(Path.Combine(Home, "dev")).FullName;
        if (!Junction(Path.Combine(Config, @"skills\old"), Path.Combine(dev, "old")) ||
            !Junction(Path.Combine(Config, @"skills\deep"), Path.Combine(dev, @"no\such\skill")) ||
            !Junction(Path.Combine(Config, "commands"), Path.Combine(dev, "commands")) ||
            !Junction(Path.Combine(Work, @".claude\skills\old"), Path.Combine(dev, "old"))) return;
        var r = Check(Config);
        Assert.Empty(r.UserConfig);
        Assert.Empty(r.Open);
        Assert.True(r.Clean);
    }

    [Fact]
    public void b01_끊긴_심볼릭_링크도_같다()
    {
        Directory.CreateDirectory(Work);
        if (!Symlink(Path.Combine(Config, @"agents\a.md"), @"..\..\dev\a.md", folder: false) ||
            !Symlink(Path.Combine(Config, @"skills\b"), @"..\..\dev\b", folder: true)) return;
        Assert.Empty(Check(Config).UserConfig);
    }

    [Fact]
    public void b01_끊긴_링크가_상위_폴더의_스킬에_있어도_알리지_않는다()
    {
        Directory.CreateDirectory(Work);
        if (!Junction(Path.Combine(Home, @".claude\skills\old"), Path.Combine(Home, "gone"))) return;
        Assert.Empty(Check().Open);   // 이 홈은 CLAUDE 설정 폴더로 넘기지 않아 상위 폴더로 본다
    }

    [Fact]
    public void b01_끊긴_링크의_자리를_다른_사용자가_만들_수_있으면_알린다()
    {
        Directory.CreateDirectory(Work);
        var shared = Open(Path.Combine(_dir, "shared"));
        var link = Path.Combine(Config, @"skills\team");
        if (!Junction(link, Path.Combine(shared, @"a\team")) || !Junction(Path.Combine(Config, @"skills\twice"), link)) return;
        Assert.Equal(new[] { link, Path.Combine(Config, @"skills\twice") }, Check(Config).UserConfig.Order());
    }

    [Fact]
    public void b01_끊긴_링크를_다른_사용자가_바꿀_수_있으면_알린다()
    {
        Directory.CreateDirectory(Work);
        var link = Path.Combine(Config, @"skills\old");
        if (!Junction(link, Path.Combine(Home, "gone"))) return;
        var acl = new DirectoryInfo(link).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new DirectoryInfo(link).SetAccessControl(acl);
        Assert.Equal(new[] { link }, Check(Config).UserConfig);
    }

    [Fact]
    public void b01_빠진_드라이브로_가는_링크는_알리지_않는다()
    {
        var used = Environment.GetLogicalDrives().Select(d => char.ToUpperInvariant(d[0])).ToHashSet();
        if (Enumerable.Range('D', 23).Select(c => (char)c).LastOrDefault(c => !used.Contains(c)) is not (not '\0' and var free)) return;
        Directory.CreateDirectory(Work);
        if (!Symlink(Path.Combine(Config, @"skills\usb"), $@"{free}:\skills\usb", folder: true)) return;   // 정션은 없는 드라이브로 만들 수 없다
        Assert.Empty(Check(Config).UserConfig);
    }

    [Fact]
    public void b01_순환_링크는_믿지_않는다()
    {
        string a = Path.Combine(_dir, "a"), b = Path.Combine(_dir, "b");
        if (!Junction(a, b) || !Junction(b, a)) return;
        Assert.True(DataDirGuard.CanOthersWrite(a));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void b01_볼륨_이름으로_가는_링크도_가리키는_곳의_권한을_본다(bool junction)
    {
        var name = new System.Text.StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(Path.GetPathRoot(_dir)!, name, 64)) { TestEnvironment.CannotRun("볼륨 이름을 얻을 수 없음"); return; }
        string Target(string dir) => name + dir[Path.GetPathRoot(dir)!.Length..];
        bool Link(string n, string target) => junction ? Junction(Path.Combine(_dir, n), target) : Symlink(Path.Combine(_dir, n), target, folder: true);
        var shared = Open(Path.Combine(_dir, "shared"));
        var mine = Directory.CreateDirectory(Path.Combine(_dir, "mine")).FullName;
        if (!Link("toShared", Target(shared)) || !Link("toMine", Target(mine))) return;
        Assert.True(DataDirGuard.CanOthersWrite(Path.Combine(_dir, "toShared")));
        Assert.False(DataDirGuard.CanOthersWrite(Path.Combine(_dir, "toMine")));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string root, System.Text.StringBuilder name, uint size);

    // ----- b-02 큰 폴더 -----

    [Theory]
    [InlineData(@"dev\pptx\node_modules\lib")]   // 건너뛰는 폴더
    [InlineData(@"dev\pptx\data")]               // 이름을 모르는 큰 폴더
    public void b02_링크한_스킬에_파일이_많아도_닫혀_있으면_알리지_않는다(string big)
    {
        Directory.CreateDirectory(Work);
        var skill = Path.Combine(Home, @"dev\pptx");
        Put(skill, "SKILL.md");
        Fill(Path.Combine(Home, big), 2100);
        if (!Junction(Path.Combine(Config, @"skills\pptx"), skill)) return;
        Assert.Empty(Check(Config).UserConfig);
        Assert.Empty(Check().Open);   // 상위 폴더로 볼 때도
    }

    [Fact]
    public void b02_파일이_많아도_열린_지침_스크립트_폴더는_찾는다()
    {
        Directory.CreateDirectory(Work);
        var skill = Path.Combine(Home, @"dev\pptx");
        Fill(Path.Combine(skill, "data"), 2100);
        Fill(Path.Combine(skill, @"node_modules\lib"), 2100);
        var expected = new[]
        {
            Open(Put(skill, "SKILL.md")),
            Open(Put(skill, @"data\zz-run.ps1")),       // 한도를 넘는 폴더에서도 실행 파일을 먼저 본다
            Open(Path.Combine(skill, "zz-last")),        // 한도를 다 쓴 뒤의 폴더도 폴더 자신의 권한은 본다
        }.Select(p => p.Replace(skill, Path.Combine(Config, @"skills\pptx"))).ToList();
        if (!Junction(Path.Combine(Config, @"skills\pptx"), skill)) return;
        Assert.Equal(expected.Order(), Check(Config).UserConfig.Order());

        Open(Path.Combine(skill, "node_modules"));   // 안을 보지 않는 폴더도 자신의 권한은 본다
        Assert.Contains(Path.Combine(Config, @"skills\pptx\node_modules"), Check(Config).UserConfig);
    }

    [Fact]
    public void b02_옮겨_온_데이터_폴더의_확인_목록에는_건너뛰는_폴더의_지침도_나온다()
    {
        var planted = Put(Work, @".claude\rules\node_modules\evil.md");
        Put(Data, @".claude\skills\x\SKILL.md");
        Fill(Path.Combine(Data, @".claude\skills\x\data"), 2100);
        var r = ClaudeWorkFolder.Check(Data, Work, overridden: true, profileDir: Path.Combine(_dir, "nobody"));
        Assert.Contains(planted, r.Unverified);
        Assert.Contains(Path.Combine(Data, @".claude\skills"), r.Unverified);   // 다 보지 못한 폴더는 확인할 것으로 남는다
        Assert.Empty(r.Open);
    }

    // ----- b-03 답하지 않는 공유 -----

    /// <summary>공유를 여는 동작을 바꿔 끼우고 연 경로를 모은다. wait = 끝날 때까지 답하지 않는 공유</summary>
    private static void WithShare(bool answers, Action<List<string>> test)
    {
        var (touch, limit) = (ShareProbe.Touch, ShareProbe.Limit);
        var touched = new List<string>();
        using var release = new System.Threading.ManualResetEventSlim(answers);
        ShareProbe.Touch = root => { lock (touched) touched.Add(root); release.Wait(); };
        ShareProbe.Limit = answers ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(100);
        try { test(touched); }
        finally
        {
            (ShareProbe.Touch, ShareProbe.Limit) = (touch, limit);
            release.Set();
            System.Threading.Thread.Sleep(50);   // 기다리던 스레드가 release 를 놓은 뒤에 치운다
        }
    }

    [Fact]
    public void b03_답하지_않는_공유로_가는_링크는_한_번만_기다리고_열지_않는다()
    {
        Directory.CreateDirectory(Work);
        var share = $@"\\nubis-{Guid.NewGuid():N}.invalid\share";
        string[] links = { Path.Combine(Config, @"skills\a"), Path.Combine(Config, @"skills\b") };
        if (!links.All(l => Symlink(l, share + @"\" + Path.GetFileName(l), folder: true))) return;
        WithShare(answers: false, touched =>
        {
            Assert.Equal(links, Check(Config).UserConfig.Order());
            Assert.Contains($"Edit({ClaudeGuard.ToRulePath(share + @"\a")}/**)", ClaudeGuard.DenyRules(Data, homeDir: Home));
            Check(Config);
            Assert.Single(touched);
            Assert.StartsWith(share, touched[0]);
        });
    }

    [Fact]
    public void b03_설정_폴더_자체가_답하지_않는_공유면_안을_열지_않고_알린다()
    {
        Directory.CreateDirectory(Work);
        if (!Symlink(Config, $@"\\nubis-{Guid.NewGuid():N}.invalid\share\claude", folder: true)) return;
        WithShare(answers: false, touched =>
        {
            Assert.Equal(new[] { Config }, Check(Config).UserConfig);
            Assert.Contains(Config, Check().Open);
            Assert.Single(touched);
        });
    }

    [Fact]
    public void b03_남이_바꿀_수_있는_링크를_따라_공유를_열지_않는다()
    {
        Directory.CreateDirectory(Work);
        var link = Path.Combine(Config, "skills");
        if (!Symlink(link, $@"\\nubis-{Guid.NewGuid():N}.invalid\share\x", folder: true)) return;
        var acl = new DirectoryInfo(link).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new DirectoryInfo(link).SetAccessControl(acl);
        WithShare(answers: true, touched =>
        {
            Assert.Equal(new[] { link }, Check(Config).UserConfig);
            ClaudeGuard.DenyRules(Data, homeDir: Home);
            Assert.Empty(touched);
        });
    }

    // ----- b-04 스킬 하나만 링크 -----

    [Fact]
    public void b04_폴더_안쪽_링크의_실제_경로에도_편집_거부를_건다()
    {
        Directory.CreateDirectory(Data);
        string x = Directory.CreateDirectory(Path.Combine(Home, @"dev\x")).FullName, y = Directory.CreateDirectory(Path.Combine(Home, @"dev\y")).FullName;
        if (!Junction(Path.Combine(Config, @"skills\x"), x) || !Junction(Path.Combine(Work, @".claude\skills\y"), y)) return;
        Put(Config, @"skills\own\SKILL.md");
        var rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(x)}/**)", rules);
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(y)}/**)", rules);
        Assert.DoesNotContain(rules, r => r.Contains("/own"));   // 링크가 아닌 것은 이미 막혀 있다
        Assert.Equal(rules.Count, rules.Distinct().Count());

        var agent = Put(Path.Combine(Home, "dev"), "a.md");
        if (!Symlink(Path.Combine(Config, @"agents\a.md"), agent, folder: false)) return;
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(agent)})", ClaudeGuard.DenyRules(Data, homeDir: Home));
    }
}
