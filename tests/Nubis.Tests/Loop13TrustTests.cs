using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 13 trust: 디스크에 따라 바뀌지 않는 이름 판정 · 폴더가 겹겹이 많은 스킬과 고른 한도 · 큰 폴더의 링크를 볼 때 같은 경로를 다시 읽지 않음 · 테스트 폴더의 권한</summary>
[Collection("settings")]
public sealed class Loop13TrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop13-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;
    private readonly List<string> _links = new();

    public Loop13TrustTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
    }

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        DataDirTrust.StoreDir = _store;
        DataDirTrust.ForgetSessionForTests();
        foreach (var link in _links) try { Directory.Delete(link); } catch { }
        try { Directory.Delete(@"\\?\" + _dir, recursive: true); } catch { }
    }

    private string Home => Path.Combine(_dir, "home");
    private string Config => Path.Combine(Home, ".claude");
    private string Data => Path.Combine(Home, "Nubis");
    private string Work => Path.Combine(Data, "claude");

    private static string Put(string dir, string relative)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "내용");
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

    private bool Symlink(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 수 없음"); return false; }
        _links.Insert(0, link);
        return true;
    }

    private List<string> UserConfig() => ClaudeWorkFolder.Check(Data, Work, overridden: false, Config, Home).UserConfig;

    // ----- b-01 이름 판정 -----

    [Theory]
    [InlineData("ABCDEF~1.")]
    [InlineData("SKILLS~1 ")]
    public void b01_짧은_이름처럼_생긴_이름도_디스크와_상관없이_특이한_이름이다(string name)
    {
        var probe = Path.Combine(_dir, "x");
        Assert.True(RawPath.IsOddName(name, probe));
        // 누구나 만들 수 있는 폴더: 짧은 이름이 점 · 공백을 뗀 이름과 같아 .NET 의 GetFullPath 가 뗀 것을 다시 붙인다
        Directory.CreateDirectory(@"\\?\" + Path.Combine(probe, name));
        if (Path.GetFullPath(Path.Combine(probe, name)) != Path.Combine(probe, name)) { TestEnvironment.CannotRun("이 볼륨은 8.3 이름을 만들지 않음"); return; }
        Assert.True(RawPath.IsOddName(name, probe));
    }

    [Theory]
    [InlineData("nul", true)]
    [InlineData("a.", true)]
    [InlineData("a ", true)]
    [InlineData("...", true)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    [InlineData(" a", false)]
    [InlineData("a.b", false)]
    [InlineData("PROGRA~1", false)]   // 디스크를 보면 C:\ 에서는 다른 이름으로 바뀐다
    public void b01_이름_판정(string name, bool odd) => Assert.Equal(odd, RawPath.IsOddName(name, @"C:"));

    // ----- b-02 고른 한도 -----

    /// <summary>순서 값이 작은 폴더가 깊이마다 몇 배로 늘어나는 저장소 모양 (폴더마다 하위 폴더 3개)</summary>
    private static void Repo(string dir, int cost)
    {
        Directory.CreateDirectory(dir);
        for (var i = 1; i <= 3 && cost + i <= 13; i++) Repo(Path.Combine(dir, "d" + i), cost + i);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void b02_폴더가_겹겹이_많은_스킬이_다른_스킬을_가리지_않는다(bool userConfig)
    {
        Directory.CreateDirectory(Work);
        var skills = Path.Combine(userConfig ? Config : Path.Combine(Work, ".claude"), "skills");
        Repo(Path.Combine(skills, "repo"), 0);
        var scripts = Enumerable.Range(0, 20).Select(i => Put(skills, $@"zzz\scripts\s{i:00}.ps1")).ToList();
        List<string> Found() => userConfig ? UserConfig() : ClaudeWorkFolder.Check(Data, Work, overridden: false, profileDir: Home).Open;
        Assert.Empty(Found());
        scripts.ForEach(s => Open(s));
        Assert.Equal(scripts, Found().Order());
    }

    // ----- b-03 큰 폴더의 링크 -----

    [Fact]
    public void b03_큰_폴더의_링크가_많아도_같은_경로를_다시_읽지_않는다()
    {
        Directory.CreateDirectory(Work);
        var targets = new List<string>();
        for (var i = 0; i < 80; i++)
        {
            targets.Add(Directory.CreateDirectory(Path.Combine(Home, $@"store\p{i}")).FullName);
            if (!Symlink(Path.Combine(Config, $@"skills\s\node_modules\p{i}"), targets[i])) return;
        }
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        NetworkLinkGuard.ReadLink = p => { reads[p] = reads.GetValueOrDefault(p) + 1; return _readLink(p); };
        Assert.Empty(UserConfig());
        Assert.True(reads.Count > 80);
        Assert.Equal(1, reads.Values.Max());

        Open(targets[79]);   // 기억은 한 번의 점검 동안만 남는다
        Assert.Equal(new[] { Path.Combine(Config, @"skills\s\node_modules\p79") }, UserConfig());
    }

    // ----- i-01 테스트 폴더의 권한 -----

    [Fact]
    public void i01_열린_임시_폴더_아래에_만들어도_테스트_폴더는_닫혀_있다()
    {
        var made = Path.Combine(Open(Path.Combine(_dir, "open")), "a");
        TestDataDir.CreatePrivate(made);
        Assert.False(DataDirGuard.CanOthersWrite(made));
        Assert.False(DataDirGuard.CanOthersWrite(Put(made, @"b\c.txt")));
        Assert.False(DataDirGuard.CanOthersWrite(Path.GetTempPath()));
    }
}
