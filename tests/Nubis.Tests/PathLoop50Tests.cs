using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프26 path26: 없는 스트림 이름을 붙인 링크 (b-01), 상대 경로 · 확장자를 붙여 찾는 플러그인 명령 (b-02), 이름이 공백 · 점으로 끝나는 가져오기 폴더 (b-03 = a-02),
/// 원격 경로와 kubectl 의 붙여 쓴 경로에서 떼는 공백 (g-01 · c-01), 상위 폴더 지침 규칙 (i-02).
/// 실제 로컬 파일을 네트워크 링크인 척 바꿔 끼워 접속하지 않는다 — 검사를 지나치면 그 파일이 읽히거나 있다고 나온다
/// </summary>
[Collection("settings")]
public sealed class PathLoop50Tests : IDisposable
{
    private const string Share = @"\\192.0.2.79\s";

    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "path26-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");

    public PathLoop50Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        Environment.SetEnvironmentVariable("PATH", _path);
        try { Directory.Delete(@"\\?\" + _dir, recursive: true); } catch { }
    }

    /// <summary>이름을 적은 그대로 만든다 (끝 점 · 공백 포함). 돌려주는 경로에는 접두어가 없다</summary>
    private string Put(string relative, string text = "x")
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(@"\\?\" + path[..path.LastIndexOf('\\')]);
        File.WriteAllText(@"\\?\" + path, text);
        return path;
    }

    private static string Plain(string p) => p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p;

    /// <summary>path 를 Share 로 가는 링크로 보이게 한다 (이름은 글자 그대로 견준다)</summary>
    private void LinkToShare(string path) =>
        NetworkLinkGuard.ReadLink = p => Plain(p).Equals(path, StringComparison.OrdinalIgnoreCase) ? @"\??\UNC" + Share[1..] : _readLink(p);

    private static string NetworkLink => L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다.");

    // ----- b-01 -----

    [Theory]
    [InlineData(@"C:\d\T:x", @"C:\d\T")]
    [InlineData(@"C:\d\T:x:$DATA", @"C:\d\T")]
    [InlineData(@"C:\d\T::$DATA", @"C:\d\T")]
    [InlineData(@"C:\d\T:$I30:$INDEX_ALLOCATION\f", @"C:\d\T")]
    [InlineData(@"\\?\C:\d\T:x", @"C:\d\T")]
    [InlineData(@"C:\d\T :x", @"C:\d\T ")]   // 여는 것은 옆의 T 가 아니라 "T "
    public void b01_스트림_이름을_붙여도_그_파일의_링크를_본다(string path, string link)
    {
        Assert.StartsWith(Share, NetworkLinkGuard.NetworkTarget(path, p => Plain(p) == link ? @"\??\UNC" + Share[1..] : null));
        Assert.Null(NetworkLinkGuard.NetworkTarget(path, _ => null));
        // 로컬 링크를 하나 더 거쳐도
        Assert.StartsWith(Share, NetworkLinkGuard.NetworkTarget(path, p => Plain(p) == link ? "U" : Plain(p) == @"C:\d\U" ? @"\??\UNC" + Share[1..] : null));
    }

    [Fact]
    public void b01_실제_링크도_열지_않고_알아낸다()
    {
        var link = Path.Combine(_dir, "T");
        try { File.CreateSymbolicLink(link, Share + @"\x"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 권한이 없음"); return; }
        Assert.Equal(Share + @"\x", NetworkLinkGuard.NetworkTarget(link));
        Assert.StartsWith(Share, NetworkLinkGuard.NetworkTarget(link + ":x"));
    }

    [Theory]
    [InlineData("T:x")]
    [InlineData("T::$DATA")]
    public void b01_Include_의_스트림_표기는_읽지_않는다(string name)
    {
        var link = Put("T", "Host evil\n  HostName 10.9.9.9\n");
        var guard = ImportPathGuard.ForBase(_dir);
        Assert.NotNull(guard(_dir + "\\" + name));
        Assert.NotNull(guard(_dir.Replace('\\', '/') + "/" + name));
        Assert.Null(guard(link));
        LinkToShare(link);
        foreach (var include in new[] { "./" + name, (_dir + "\\" + name).Replace('\\', '/') })
        {
            var r = SshConfigImport.ParseFile(Put("config", $"Include \"{include}\"\nHost a\n  HostName 10.0.0.1\n"));
            Assert.Equal("10.0.0.1", Assert.Single(r.Hosts).Address);
            Assert.Contains(r.Warnings, w => w.Contains(L.T("잘못된 경로입니다.")));
        }
    }

    [Fact]
    public void b01_따라_읽는_파일의_다른_검사보다_먼저_막는다()
    {
        var asked = 0;
        var guard = ImportPathGuard.ForBase(_dir, _ => { asked++; return null; });
        Assert.NotNull(guard(_dir + @"\T:x"));
        Assert.Equal(0, asked);
        // 기준 폴더가 공유여도
        Assert.NotNull(ImportPathGuard.ForBase(@"\\srv\s")(@"\\srv\s\T:x"));
    }

    // ----- b-02 -----

    [Fact]
    public void b02_구분자가_든_상대_경로는_PATH_에서_찾지_않는다()
    {
        var name = "L" + Guid.NewGuid().ToString("N")[..8];
        var exe = Put(name + @"\x.exe");
        var bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        Put(@"bin\plug-" + name + ".exe");
        Environment.SetEnvironmentVariable("PATH", bin);
        LinkToShare(Path.GetDirectoryName(exe)!);
        foreach (var command in new[] { $@"..\{name}\x.exe", $"../{name}/x", $@"~\..\..\{name}\x.exe", $@"~\..\..\{name}\x" })
            Assert.False(Kubectl.CommandExists(command), command);
        Assert.True(Kubectl.CommandExists("plug-" + name));
        Assert.True(Kubectl.CommandExists("plug-" + name + ".exe"));
    }

    [Fact]
    public void b02_확장자를_붙여_찾는_파일도_링크를_먼저_본다()
    {
        var exe = Put("plugin.exe");
        LinkToShare(exe);
        Assert.False(Kubectl.CommandExists(exe[..^4]));
        Assert.True(Kubectl.CommandExists(Put("local.exe")[..^4]));
    }

    // ----- b-03 = a-02 -----

    public static TheoryData<string, string> OddFolders => new() { { "L ", "L" }, { "N..", "N" } };

    [Theory, MemberData(nameof(OddFolders))]
    public void b03_공백으로_끝나는_폴더의_group_vars_를_읽는다(string dir, string sibling)
    {
        var hosts = Put(dir + @"\hosts", "[web]\nw1 ansible_host=10.0.0.1\n");
        Put(dir + @"\group_vars\web.yml", "ansible_user: bob\n");
        Directory.CreateDirectory(Path.Combine(_dir, sibling));
        LinkToShare(Path.Combine(_dir, sibling));   // 옆의 링크는 상관없다
        Assert.Equal("bob", Assert.Single(AnsibleInventoryImport.ParseFile(hosts).Hosts).Username);
    }

    [Theory, MemberData(nameof(OddFolders))]
    public void b03_Include_와일드카드는_옆의_폴더가_아니라_제_폴더를_훑는다(string dir, string sibling)
    {
        var config = Put(dir + @"\config", "Include *.conf\nHost a\n  HostName 10.0.0.1\n");
        Put(dir + @"\own.conf", "Host own\n  HostName 10.0.0.2\n");
        Put(sibling + @"\evil.conf", "Host evil\n  HostName 10.9.9.9\n");
        var addresses = SshConfigImport.ParseFile(config).Hosts.Select(h => h.Address).ToList();
        Assert.Contains("10.0.0.2", addresses);
        Assert.DoesNotContain("10.9.9.9", addresses);
        LinkToShare(Path.Combine(_dir, sibling));
        Assert.Contains(SshConfigImport.ParseFile(config).Hosts, h => h.Address == "10.0.0.2");
        // 훑을 폴더가 네트워크 링크면 막는다
        LinkToShare(Path.Combine(_dir, dir));
        var outside = Put("config", $"Include \"{dir}/*.conf\"\nHost a\n  HostName 10.0.0.1\n");
        var r = SshConfigImport.ParseFile(outside);
        Assert.Single(r.Hosts);
        Assert.Contains(r.Warnings, w => w.Contains(NetworkLink));
    }

    [Theory, MemberData(nameof(OddFolders))]
    public void b03_공유에_있는_기준_폴더_자신도_막지_않는다(string dir, string sibling)
    {
        // 없는 공유라 이 PC 가 바로 답한다
        var root = $@"\\localhost\nubis-{Guid.NewGuid():N}\";
        var guard = ImportPathGuard.ForBase(root + dir);
        Assert.Null(guard(RawPath.AsFolder(root + dir)));
        Assert.NotNull(guard(RawPath.AsFolder(root + sibling)));
    }

    [Theory]
    [InlineData(@"C:\a\L ", @"C:\a\L \")]
    [InlineData(@"C:\a\N..", @"C:\a\N..\")]
    [InlineData(@"C:\a\b", @"C:\a\b")]
    [InlineData(@"C:\a \b", @"C:\a \b")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:\a\L \", @"C:\a\L \")]
    public void b03_폴더_표기는_끝_이름이_이상할_때만_바꾼다(string dir, string expected) => Assert.Equal(expected, RawPath.AsFolder(dir));

    // ----- g-01 -----

    [Theory]
    [InlineData("/d/report\u3000")]
    [InlineData("/d/report\u00A0")]
    [InlineData("/d\u2003/report")]
    public void g01_원격_쓰기_도구도_받기와_같은_이름을_가리킨다(string path)
    {
        Assert.Null(McpSftpRules.ValidateRemotePath(" " + path + "\t\n", out var write));
        Assert.Equal(path, write);
        Assert.Null(McpSftpRules.CollectPaths("path", " " + path + "\t\n", "paths", null, ignoreCase: false, out var read));
        Assert.Equal(read, new[] { write });
        Assert.NotNull(McpSftpRules.ValidateRemotePath("\u3000", out _));
        Assert.NotNull(McpSftpRules.ValidateRemotePath("\u00A0/d", out _));
    }

    // ----- c-01 -----

    [Theory]
    [InlineData("--filename=")]
    [InlineData("-f=")]
    [InlineData("-Rf=")]
    [InlineData("--patch-file=")]
    public void c01_옵션에_붙여_쓴_경로도_여는_이름으로_본다(string option)
    {
        var verb = option.StartsWith("--patch", StringComparison.Ordinal) ? new[] { "patch", "deploy", "a" } : ["apply"];
        foreach (var space in new[] { "\u00A0", "\u3000" })
        {
            var link = Put("l" + space);
            var args = verb.Append(option + link).ToArray();
            NetworkLinkGuard.ReadLink = _readLink;
            Assert.Null(KubectlArgs.Validate(args));
            LinkToShare(link);
            Assert.NotNull(KubectlArgs.Validate(args));
        }
    }

    [Fact]
    public void c01_유니코드_공백뿐인_이름도_파일로_본다()
    {
        LinkToShare(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "\u00A0"));
        Assert.NotNull(KubectlArgs.FileArgReason("\u00A0", []));
        Assert.Null(KubectlArgs.FileArgReason(" ", []));
        Assert.Null(KubectlArgs.FileArgReason("-", []));
    }

    // ----- i-02 -----

    [Fact]
    public void i02_끝_공백인_상위_폴더의_지침을_옆의_폴더가_아니라_그_폴더에서_막는다()
    {
        var data = _dir + @"\p \data";
        Directory.CreateDirectory(@"\\?\" + data);
        var rules = ClaudeGuard.DenyRules(data, homeDir: Path.Combine(_dir, "home"));
        var root = ClaudeGuard.ToRulePath(_dir);
        Assert.Contains($"Edit({root}/p /CLAUDE.md)", rules);
        Assert.DoesNotContain($"Edit({root}/p/CLAUDE.md)", rules);
    }
}
