using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프21 path21: ~ 가 든 경로를 정리하다 네트워크를 여는 것 (b-01 · b-02), 볼륨 이름으로 가는 링크 안의 링크 (b-03), 정션 아래의 상대 링크.
/// 접속은 하지 않는다 — 실제 로컬 폴더를 네트워크인 척 바꿔 끼우고, 짧은 이름이 긴 이름으로 바뀌었는지(= 디스크를 봤는지)로 확인한다
/// </summary>
[Collection("settings")]
public sealed class Loop21PathTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "loop21-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _server = $"nubis-{Guid.NewGuid():N}.invalid";
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;
    private readonly Func<string, DriveType> _type = DataDirGuard.TypeOf;
    private readonly string? _pluginDirs = Environment.GetEnvironmentVariable(PluginDirs);
    private const string PluginDirs = "CLAUDE_CODE_PLUGIN_DIRS";

    public Loop21PathTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable(PluginDirs, null);
    }

    public void Dispose()
    {
        (NetworkLinkGuard.ReadLink, DataDirGuard.TypeOf) = (_readLink, _type);
        Environment.SetEnvironmentVariable(PluginDirs, _pluginDirs);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ----- b-01 -----

    /// <summary>실제 폴더 LongFolderName 과, 그 짧은 이름으로 적은 경로 (8.3 이름을 만들지 않는 드라이브면 null)</summary>
    private (string Long, string Short)? ShortNamed(string parent)
    {
        var full = Directory.CreateDirectory(Path.Combine(parent, "LongFolderName")).FullName;
        var buffer = new StringBuilder(1024);
        var name = GetShortPathNameW(full, buffer, buffer.Capacity) > 0 ? Path.GetFileName(buffer.ToString()) : "";
        if (name.Contains('~')) return (full, Path.Combine(parent, name));
        TestEnvironment.CannotRun("8.3 짧은 이름을 만들지 않는 드라이브");
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetShortPathNameW(string path, StringBuilder shortPath, int size);

    [Fact]
    public void b01_이_PC_의_짧은_이름은_긴_이름으로_풀고_네트워크_드라이브면_그대로_둔다()
    {
        if (ShortNamed(_dir) is not { } names) return;
        Assert.Equal(names.Long, DataDirTrust.KeyOf(names.Short));   // 이미 확인한 폴더의 기록을 잃지 않게
        Assert.Equal(Path.Combine(names.Long, "none", "x"), DataDirTrust.KeyOf(Path.Combine(names.Short, "none", "x")));

        DataDirGuard.TypeOf = _ => DriveType.Network;
        Assert.Equal(names.Short, DataDirTrust.KeyOf(names.Short));
        Assert.Equal("//" + char.ToLowerInvariant(names.Short[0]) + names.Short[2..].Replace('\\', '/'), ClaudeGuard.ToRulePath(names.Short));
    }

    [Fact]
    public void b01_네트워크로_가는_링크_아래의_짧은_이름은_풀지_않는다()
    {
        var link = Path.Combine(_dir, "link");
        if (ShortNamed(link) is not { } names) return;
        NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? $@"\??\UNC\{_server}\s" : _readLink(p);
        Assert.Equal(names.Short, DataDirTrust.KeyOf(names.Short));
        Assert.Equal($@"\\{_server}\s\{Path.GetFileName(names.Short)}", McpHelpers.FinalPath(names.Short));

        var config = Path.Combine(_dir, ".claude");
        Loop18PluginDirTests.Put(Path.Combine(config, "settings.json"), JsonSerializer.Serialize(new { env = new Dictionary<string, string> { [PluginDirs] = names.Short } }));
        Assert.Equal(new[] { names.Short }, ClaudeWorkFolder.EnvPluginDirs(_dir, config).Dirs);
    }

    [Fact]
    public void b01_바뀐_설정을_보여_줄_때도_네트워크의_이름을_풀지_않는다()
    {
        if (ShortNamed(_dir) is not { } names) return;
        string Shown() => SettingsSeal.ResetUntrusted(new AppSettings { KubectlPath = Path.Combine(names.Short, "k.exe") }, out _).Single(c => c.Name == "KubectlPath").Value;
        Assert.EndsWith("→  " + Path.Combine(names.Long, "k.exe"), Shown());
        DataDirGuard.TypeOf = _ => DriveType.Network;
        Assert.Equal(Path.Combine(names.Short, "k.exe"), Shown());
    }

    // ----- b-02 -----

    [Fact]
    public void b02_네트워크_경로는_정리하기_전에_글자로_막는다()
    {
        // 정리(Path.GetFullPath)하면 예외가 나는 경로 — 정리가 먼저면 이유 없이 지나간다
        var check = ImportPathGuard.ForBase(@"C:\inv");
        foreach (var p in new[] { $"//{_server}/s/a~b/\0", $@"\\{_server}\s\a~b\" + "\0", $@"/\{_server}\s\" + "\0" }) Assert.NotNull(check(p));
        Assert.NotNull(check($"//{_server}/s/a~b/x"));
    }

    [Fact]
    public void b02_기준_폴더가_공유면_그_아래만_읽는다()
    {
        var check = ImportPathGuard.ForBase($@"\\{_server}\s\a~b");
        Assert.NotNull(check($@"\\{_server}\s\a~b\..\other"));
        Assert.NotNull(check($@"\\other-{_server}\s\a~b\x"));
    }

    [Fact]
    public void b02_네트워크로_가는_링크면_exec_명령이_있는지_보지_않는다()
    {
        var link = Path.Combine(_dir, "bin");
        var exe = Loop18PluginDirTests.Put(Path.Combine(link, "plugin.exe"));
        var other = Loop18PluginDirTests.Put(Path.Combine(_dir, "here", "plugin.exe"));
        NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? $@"\??\UNC\{_server}\s" : _readLink(p);
        Assert.False(Kubectl.CommandExists(exe));
        Assert.True(Kubectl.CommandExists(other));
        Assert.True(Kubectl.CommandExists(other[..^4]));
    }

    // ----- b-03 -----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, int size);

    /// <summary>임시 폴더가 있는 드라이브의 볼륨 이름 (\\?\Volume{…}\)</summary>
    private string Volume
    {
        get
        {
            var name = new StringBuilder(64);
            Assert.True(GetVolumeNameForVolumeMountPointW(Path.GetPathRoot(_dir)!, name, name.Capacity));
            return name.ToString();
        }
    }

    [Fact]
    public void b03_볼륨_이름으로_가는_링크의_대상_안에_있는_링크도_본다()
    {
        var root = Path.GetPathRoot(_dir)!;
        string? Links(string p) => p.Equals(@"C:\a\p", StringComparison.OrdinalIgnoreCase) ? @"\??\" + Volume[4..] + @"x\q" : p.Equals(root + @"x\q", StringComparison.OrdinalIgnoreCase) ? @"\??\UNC\srv\s" : null;
        Assert.Equal(@"\\srv\s\f", NetworkLinkGuard.NetworkTarget(@"C:\a\p\f", Links));
        Assert.Equal(@"\\srv\s", NetworkLinkGuard.NetworkTarget(Volume + @"x\q", Links));   // 직접 적은 것도
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\a\p\f", p => p == @"C:\a\p" ? @"\??\" + Volume[4..] + "x" : null));
    }

    [Fact]
    public void b03_실제_정션이_볼륨을_거쳐_네트워크로_가면_열지_않는다() => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        var inner = Path.Combine(_dir, "real", "q");
        Loop18PluginDirTests.Put(Path.Combine(inner, "f.json"));
        string through = Path.Combine(_dir, "through"), local = Path.Combine(_dir, "local");
        Junction(through, Volume + inner[3..]);
        Junction(local, Volume + Path.Combine(_dir, "real")[3..]);
        Assert.Equal(Path.Combine(inner, "f.json"), McpHelpers.FinalPath(Path.Combine(through, "f.json")));
        Assert.True(DataDirGuard.CanEnter(through));
        Assert.False(DataDirGuard.CanOthersWrite(local));   // 이 PC 의 볼륨으로 가는 링크를 열린 것으로 보지 않는다

        NetworkLinkGuard.ReadLink = p => p.Equals(inner, StringComparison.OrdinalIgnoreCase) ? $@"\??\UNC\{_server}\s" : _readLink(p);
        Assert.Equal($@"\\{_server}\s\f.json", McpHelpers.FinalPath(Path.Combine(through, "f.json")));
        Assert.Empty(touched);
        Assert.False(DataDirGuard.CanEnter(through));
        Assert.StartsWith($@"\\{_server}\s", Assert.Single(touched));
        Assert.True(DataDirGuard.CanEnter(local));
    });

    private static void Junction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    // ----- 정션 아래의 상대 링크 -----

    [Fact]
    public void 정션_아래의_상대_링크는_정션을_거쳐_적은_경로를_기준으로_본다()
    {
        // Windows 는 C:\x\j\q 를 C:\x\evil 로 연다 (C:\deep\a\evil 이 아니라)
        var links = new Dictionary<string, string> { [@"C:\x\j"] = @"\??\C:\deep\a\b", [@"C:\deep\a\b\q"] = @"..\evil", [@"C:\x\evil"] = @"\??\UNC\srv\s" };
        Assert.Equal(@"\\srv\s\f", NetworkLinkGuard.NetworkTarget(@"C:\x\j\q\f", p => links.GetValueOrDefault(p)));
    }

    [Fact]
    public void 링크를_푼_경로가_Windows_가_여는_경로와_같다()
    {
        string At(string path) => Path.Combine(_dir, path);
        void Symbolic(string link, string target)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(link))!);
            Directory.CreateSymbolicLink(At(link), target);
        }
        try { Symbolic("probe", _dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크 권한 없음"); return; }

        // 어느 쪽을 기준으로 풀어도 열리게, 후보가 되는 자리마다 폴더를 둔다
        foreach (var d in new[] { "", @"o\", @"o\z\", @"d1\", @"d1\d2\", @"d1\d2\r\", @"t\", @"x\", @"real\" })
            foreach (var n in new[] { @"evil\sub", "up" }) Directory.CreateDirectory(At(d + n));
        Directory.CreateDirectory(At(@"d1\d2\r\m"));
        Directory.CreateDirectory(At(@"t\b"));
        Junction(At("k"), At(@"d1\d2\r"));
        Junction(At(@"o\z\j2"), At(@"k\m"));
        Symbolic(@"o\s", At("k"));
        Symbolic(@"d1\d2\r\abs", At(@"d1\d2\r\m"));
        Symbolic(@"d1\d2\r\m\q", @"..\..\evil");
        Symbolic(@"t\b\q", @"..\evil");
        Symbolic(@"t\evil\sub\r", @"..\up");
        Junction(At(@"x\j"), At(@"t\b\q"));
        Junction(At(@"x\js"), At(@"t\b\q\sub"));
        Directory.CreateDirectory(At(@"real\sub"));
        Symbolic(@"t\a", At("real"));
        Symbolic(@"real\sub\r", @"..\up");
        Junction(At(@"x\ja"), At(@"t\a\sub"));
        Junction(At(@"x\jv"), Volume + At(@"d1\d2\r\m")[3..]);
        Symbolic(@"x\sv", Volume + At(@"d1\d2\r\m")[3..]);
        foreach (var typed in new[] { @"k\m\q", @"o\z\j2\q", @"o\s\m\q", @"k\abs\q", @"x\j", @"x\js", @"x\js\r", @"x\ja\r", @"x\jv\q", @"x\sv\q" })
        {
            var last = "";
            Assert.Null(NetworkLinkGuard.NetworkTarget(At(typed), enter: p => { last = p; return true; }));
            Assert.Equal((typed, McpHelpers.FinalPath(At(typed))), (typed, last));
        }
    }
}
