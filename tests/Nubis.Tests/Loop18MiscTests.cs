using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프18 misc18: 플러그인 폴더가 꺼진 공유 (b-01) · 큰 node_modules (b-02) · 설정의 env (b-03) · 지키는 테스트가 없던 알림 (i-01 T6·T7)</summary>
[Collection("settings")]
public sealed class Loop18PluginDirTests : IDisposable
{
    private const string Cache = "CLAUDE_CODE_PLUGIN_CACHE_DIR", Seed = "CLAUDE_CODE_PLUGIN_SEED_DIR", Dirs = "CLAUDE_CODE_PLUGIN_DIRS", ConfigDir = "CLAUDE_CONFIG_DIR";
    private static readonly string[] Variables = { Cache, Seed, Dirs, ConfigDir };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop18-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly string?[] _before = Variables.Select(Environment.GetEnvironmentVariable).ToArray();
    private readonly string _share = $@"\\nubis-{Guid.NewGuid():N}.invalid\share";

    public Loop18PluginDirTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
        foreach (var v in Variables) Environment.SetEnvironmentVariable(v, null);
    }

    public void Dispose()
    {
        for (var i = 0; i < Variables.Length; i++) Environment.SetEnvironmentVariable(Variables[i], _before[i]);
        DataDirTrust.StoreDir = _store;
        DataDirTrust.ForgetSessionForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Home => Path.Combine(_dir, "home");
    private string Data => Path.Combine(Home, "Nubis");
    private string Config => Path.Combine(Home, ".claude");
    private string Extra => Path.Combine(_dir, "extra");

    private List<string> Concerns(string? config = null)
    {
        var work = Directory.CreateDirectory(Path.Combine(Data, "claude")).FullName;
        return ClaudeWorkFolder.Check(Data, work, overridden: false, config ?? Config, Home).UserConfig;
    }

    internal static string Put(string path, string text = "{}")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>다른 사용자가 고칠 수 있는 파일</summary>
    internal static string Open(string path, string text = "{}")
    {
        var file = new FileInfo(Put(path, text));
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(acl);
        return file.FullName;
    }

    /// <summary>답하지 않는 공유 흉내. 실제로 열지 않고, 응답을 물은 공유를 모은다</summary>
    internal static void WithDeadShare(Action<List<string>> test)
    {
        var (touch, limit) = (ShareProbe.Touch, ShareProbe.Limit);
        var touched = new List<string>();
        var release = new ManualResetEventSlim();   // 기다리던 스레드가 뒤늦게 볼 수 있어 치우지 않는다
        ShareProbe.Touch = root => { lock (touched) touched.Add(root); release.Wait(); };
        ShareProbe.Limit = TimeSpan.FromMilliseconds(100);
        try { test(touched); }
        finally
        {
            (ShareProbe.Touch, ShareProbe.Limit) = (touch, limit);
            release.Set();
        }
    }

    // ----- b-01 -----

    [Fact]
    public void b01_직접_적은_공유도_답하는지_먼저_묻고_답하지_않으면_열지_않는다() => WithDeadShare(touched =>
    {
        Assert.Equal(_share + @"\p", ClaudeWorkFolder.RealPath(_share + @"\p"));
        Assert.Single(touched);   // 묻지 않고 바로 열면 꺼진 공유에서 20초 넘게 멈춘다
        Assert.StartsWith(_share, touched[0]);
    });

    [Fact]
    public void b01_답하지_않는_공유의_안은_풀지_않고_답하면_푼다()
    {
        // 이 PC 의 관리 공유 — 열면 대소문자가 실제 이름으로 바뀌므로 열었는지 알 수 있다
        var typed = @"\\localhost\" + Path.GetPathRoot(_dir)![..1] + "$" + Directory.CreateDirectory(Path.Combine(_dir, "MixedCase")).FullName[2..].ToUpperInvariant();
        if (!Directory.Exists(typed)) return;   // 관리 공유가 꺼진 PC — 위의 테스트가 같은 조건을 본다
        WithDeadShare(_ => Assert.Equal(typed, ClaudeWorkFolder.RealPath(typed)));
        Assert.EndsWith("MixedCase", ClaudeWorkFolder.RealPath(typed));
    }

    [Fact]
    public void b01_플러그인_폴더가_답하지_않는_공유면_알리고_적힌_경로의_편집은_막는다() => WithDeadShare(touched =>
    {
        Directory.CreateDirectory(Config);
        Environment.SetEnvironmentVariable(Seed, _share + @"\p");
        Assert.Equal(new[] { _share + @"\p" }, Concerns());   // i-01 T7
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(_share)}/p/**)", ClaudeGuard.DenyRules(Data, homeDir: Home));
        Assert.Single(touched);
    });

    [Fact]
    public void b01_설정_폴더가_답하지_않는_공유여도_알리고_편집을_막는다() => WithDeadShare(touched =>
    {
        var config = _share + @"\claude";
        Environment.SetEnvironmentVariable(ConfigDir, config);
        Assert.Equal(new[] { config }, Concerns(config));
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(config)}/settings.json)", ClaudeGuard.DenyRules(Data, homeDir: Home));
        Assert.Single(touched);
    });

    // ----- b-02 -----

    private void Packages(string name, int count)
    {
        for (var i = 0; i < count; i++) Directory.CreateDirectory(Path.Combine(Extra, name, $"p{i}", "lib"));
    }

    [Fact]
    public void b02_플러그인_폴더_바로_아래의_큰_node_modules_가_다른_파일을_가리지_않는다()
    {
        Packages("node_modules", 1100);   // 폴더 2,200개 > 한도 2,000
        var skill = Open(Path.Combine(Extra, @"skills\x\SKILL.md"));
        var inside = Open(Path.Combine(Extra, @"node_modules\p0\index.js"));
        Environment.SetEnvironmentVariable(Dirs, Extra);
        Assert.Equal(new[] { inside, skill }, Concerns().Order());
    }

    [Theory]
    [InlineData(@"hooks\hooks.json")]
    [InlineData(@".claude-plugin\plugin.json")]
    public void b02_이름을_모르는_큰_폴더가_있어도_훅과_플러그인_설정은_먼저_본다(string file)
    {
        Packages("a-data", 2100);
        var open = Open(Path.Combine(Extra, file));
        Environment.SetEnvironmentVariable(Dirs, Extra);
        Assert.Equal(new[] { open }, Concerns());
    }

    // ----- b-03 -----

    private void Settings(object env) => Put(Path.Combine(Config, "settings.json"), JsonSerializer.Serialize(new { env }));

    [Fact]
    public void b03_사용자_설정의_env_로_정한_플러그인_폴더도_알리고_편집을_막는다()
    {
        var moved = Open(Path.Combine(_dir, @"moved\cache\m\p\1\hooks\hooks.json"));
        var extra = Open(Path.Combine(Extra, @"hooks\hooks.json"));
        var fromEnv = Open(Path.Combine(_dir, @"env\hooks\hooks.json"));
        Environment.SetEnvironmentVariable(Dirs, Path.Combine(_dir, "env"));
        Settings(new Dictionary<string, object> { [Cache] = Path.Combine(_dir, "moved"), [Dirs.ToLowerInvariant()] = Path.Combine(_dir, "none") + ";" + Extra, [Seed] = 1, ["OTHER"] = _dir });
        Assert.Equal(new[] { moved, extra, fromEnv }.Order(), Concerns().Order());
        var rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        foreach (var d in new[] { "moved", "extra", "env" }) Assert.Contains($"Edit({ClaudeGuard.ToRulePath(Path.Combine(_dir, d))}/**)", rules);
        Assert.DoesNotContain($"Edit({ClaudeGuard.ToRulePath(_dir)}/**)", rules);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"env\":[]}")]
    [InlineData("{\"env\":{\"CLAUDE_CODE_PLUGIN_DIRS\":\"\\ud800\"}}")]
    public void b03_읽을_수_없는_설정이어도_멈추지_않는다(string text)
    {
        Put(Path.Combine(Config, "settings.json"), text);
        Assert.Empty(ClaudeWorkFolder.EnvPluginDirs(Data, Config).Dirs);
    }

    // ----- i-01 T6 -----

    [Fact]
    public void i01_플러그인_폴더의_링크_너머를_읽을_수_없으면_알리고_자기_폴더_안이면_알리지_않는다()
    {
        Directory.CreateDirectory(Config);
        Directory.CreateDirectory(Extra);
        // 파일을 가리키는 정션은 폴더로 보이지만 열 수 없다 — 권한 거부와 달리 백업 권한이 켜진 관리자도 같다
        string far = Path.Combine(Extra, "far"), near = Path.Combine(Extra, "near");
        if (!Junction(far, Put(Path.Combine(_dir, "far.txt"))) || !Junction(near, Put(Path.Combine(Extra, "near.txt")))) return;
        Assert.ThrowsAny<IOException>(() => Directory.GetFiles(far));
        Environment.SetEnvironmentVariable(Dirs, Extra);
        Assert.Equal(new[] { far }, Concerns());
    }

    private static bool Junction(string link, string target)
    {
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        if (Path.Exists(link) || new DirectoryInfo(link).LinkTarget != null) return true;
        TestEnvironment.CannotRun("정션을 만들 수 없음");
        return false;
    }
}

/// <summary>루프18 misc18: 채널을 열지 못한 run_command · sudo SFTP 확인 명령도 "버려진 작업의 예외" 를 남기지 않음 (f-01 · g-01)</summary>
[Collection("settings")]   // 전역 이벤트를 보므로 혼자 돈다
public class Loop18CommandStartTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private static void Throws(MethodInfo method, params object?[] args) =>
        Assert.IsType<TimeoutException>(Assert.Throws<TargetInvocationException>(() => method.Invoke(null, args)).InnerException);   // 예외는 그대로 나온다

    [Fact]
    public void run_command()
    {
        var exec = typeof(SshExec).GetMethod("ExecCapped", Any)!;
        Assert.Equal(0, Loop17MonitorTests.Unobserved(() =>
        {
            using var cmd = Loop17MonitorTests.Command();
            Throws(exec, cmd, 5, CancellationToken.None);
        }));
    }

    [Theory]
    [InlineData("Run", new[] { "true" })]
    [InlineData("CheckPassword", new[] { "root", "/usr/lib/sftp-server", "x" })]
    public void sudo_SFTP(string name, string[] args)
    {
        var method = typeof(SudoSftp).GetMethod(name, Any)!;
        var session = typeof(BaseClient).GetProperty("Session", Any)!;
        Assert.Equal(0, Loop17MonitorTests.Unobserved(() =>
        {
            using var shell = new SshClient("127.0.0.1", "u", "p");
            session.SetValue(shell, DispatchProxy.Create(session.PropertyType, typeof(Loop17MonitorTests.FakeSsh)));
            Throws(method, [shell, .. args]);
        }));
    }
}
