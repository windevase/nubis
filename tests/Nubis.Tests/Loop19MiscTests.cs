using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프19 misc19: 사용자 설정의 env 에 적힌 공유를 경고 전에 열지 않음 (b-01) · 공유 응답을 한꺼번에 확인 (b-02) · 신뢰 점검의 시험 공백 (i-02 G3·G5·G7·G13)</summary>
[Collection("settings")]
public sealed class Loop19PluginDirTests : IDisposable
{
    private const string Cache = "CLAUDE_CODE_PLUGIN_CACHE_DIR", Seed = "CLAUDE_CODE_PLUGIN_SEED_DIR", Dirs = "CLAUDE_CODE_PLUGIN_DIRS", ConfigDir = "CLAUDE_CONFIG_DIR";
    private static readonly string[] Variables = { Cache, Seed, Dirs, ConfigDir };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop19-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly string?[] _before = Variables.Select(Environment.GetEnvironmentVariable).ToArray();
    private readonly string _server = $"nubis-{Guid.NewGuid():N}.invalid";

    public Loop19PluginDirTests()
    {
        Directory.CreateDirectory(Config);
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
    private string Settings => Path.Combine(Config, "settings.json");

    private List<string> Concerns()
    {
        var work = Directory.CreateDirectory(Path.Combine(Data, "claude")).FullName;
        return ClaudeWorkFolder.Check(Data, work, overridden: false, Config, Home).UserConfig;
    }

    private static string Env(string name, IEnumerable<string> dirs) =>
        JsonSerializer.Serialize(new { env = new Dictionary<string, string> { [name] = string.Join(';', dirs) } });

    /// <summary>이 PC 의 관리 공유로 적은 경로 (실제로 열린다). 공유가 꺼진 PC 면 null</summary>
    private static string? Shared(string local)
    {
        var path = @"\\localhost\" + local[..1] + "$" + local[2..];
        if (Path.Exists(path)) return path;
        TestEnvironment.CannotRun("관리 공유를 열 수 없음");
        return null;
    }

    // ----- b-01 -----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // 지금은 닫혀 있어도 예전에 고쳐 뒀을 수 있다
    public void b01_사용자_설정에_적힌_공유는_점검도_규칙도_열지_않고_알린다(bool othersCanChange) => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        string share = $@"\\{_server}\s\p", slashes = $"//{_server}/t/p", unc = $@"\\?\UNC\{_server}\u\p", device = $@"\\.\UNC\{_server}\v\p";
        var text = Env(Dirs, new[] { share, slashes, unc, device });
        if (othersCanChange) Loop18PluginDirTests.Open(Settings, text); else Loop18PluginDirTests.Put(Settings, text);

        var expected = new[] { share, $@"\\{_server}\t\p", unc, device }.Concat(othersCanChange ? new[] { Settings } : Array.Empty<string>());
        Assert.Equal(expected.Order(), Concerns().Order());
        var rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        foreach (var name in new[] { "s", "t", "u" }) Assert.Contains($"Edit(//{_server}/{name}/p/**)", rules);
        Assert.Empty(touched);
    });

    [Fact]
    public void b01_환경_변수로도_정한_공유는_전처럼_응답을_묻고_본다() => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        var share = $@"\\{_server}\s\p";
        Environment.SetEnvironmentVariable(Seed, share);
        Loop18PluginDirTests.Put(Settings, Env(Dirs, new[] { share }));
        Assert.Equal(new[] { share }, Concerns());
        Assert.Single(touched);
    });

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public void b01_설정에_적은_폴더가_너무_많으면_앞의_것만_보고_설정_파일을_알린다(int count, bool reported)
    {
        var dirs = Enumerable.Range(0, count).Select(i => Path.Combine(_dir, $"p{i}")).ToList();
        Loop18PluginDirTests.Put(Settings, Env(Dirs, dirs));
        Assert.Equal(reported ? new[] { Settings } : Array.Empty<string>(), Concerns());
        var rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        Assert.Equal(64, dirs.Count(d => rules.Contains($"Edit({ClaudeGuard.ToRulePath(d)}/**)")));
    }

    // ----- b-02 -----

    [Fact]
    public void b02_규칙을_만들_때도_모든_공유의_응답을_한꺼번에_묻는다()
    {
        // 없는 공유라 열려고 해도 이 PC 가 바로 답한다
        var shares = Enumerable.Range(0, 4).Select(i => $@"\\localhost\nubis-{Guid.NewGuid():N}\p").ToList();
        Environment.SetEnvironmentVariable(Seed, string.Join(';', shares.Take(3)));
        Environment.SetEnvironmentVariable(ConfigDir, shares[3]);
        var (touch, limit) = (ShareProbe.Touch, ShareProbe.Limit);
        var all = new CountdownEvent(shares.Count);
        var together = true;
        // 하나씩 물으면 첫 공유의 답을 기다리는 동안 나머지가 시작되지 않는다. 기다림은 실패할 때만 끝까지 간다
        ShareProbe.Touch = _ => { all.Signal(); if (!all.Wait(TimeSpan.FromSeconds(20))) together = false; };
        ShareProbe.Limit = TimeSpan.FromMinutes(2);
        try { ClaudeGuard.DenyRules(Data, homeDir: Home); }
        finally { (ShareProbe.Touch, ShareProbe.Limit) = (touch, limit); }
        Assert.True(all.IsSet);
        Assert.True(together);
    }

    // ----- i-02 -----

    [Fact]
    public void i02_G3_설정_폴더의_공유가_답하지_않으면_설정_파일을_읽지_않는다()
    {
        var local = Path.Combine(_dir, "moved");
        Loop18PluginDirTests.Put(Settings, Env(Dirs, new[] { local }));
        if (Shared(Config) is not { } config) return;
        Loop18PluginDirTests.WithDeadShare(_ => Assert.Empty(ClaudeWorkFolder.EnvPluginDirs(Data, config).Dirs));
        Assert.Equal(new[] { local }, ClaudeWorkFolder.EnvPluginDirs(Data, config).Dirs);
    }

    [Fact]
    public void i02_G7_플러그인_폴더의_링크가_답하지_않는_공유로_가면_그_안의_훅은_열지_않는다()
    {
        string real = Path.Combine(_dir, "real"), extra = Directory.CreateDirectory(Path.Combine(_dir, "extra")).FullName, link = Path.Combine(extra, "hooks");
        Loop18PluginDirTests.Open(Path.Combine(real, "hooks.json"));
        if (Shared(real) is not { } share) return;
        try { Directory.CreateSymbolicLink(link, share); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크 권한 없음"); return; }
        Environment.SetEnvironmentVariable(Dirs, extra);
        Loop18PluginDirTests.WithDeadShare(_ => Assert.Equal(new[] { link }, Concerns()));   // 열었으면 hooks.json 도 나온다
    }

    [Fact]
    public void i02_G5_캐시_폴더_변수는_세미콜론으로_나누지_않는다()
    {
        Environment.SetEnvironmentVariable(Cache, Path.Combine(_dir, "a;b"));
        Environment.SetEnvironmentVariable(Seed, Path.Combine(_dir, "c") + ";" + Path.Combine(_dir, "d"));
        Assert.Equal(new[] { "a;b", "c", "d" }, ClaudeWorkFolder.EnvPluginDirs(Data).Dirs.Select(Path.GetFileName));
    }

    [Fact]
    public void i02_G13_1MB_를_넘는_설정_파일은_읽지_않는다()
    {
        var text = Env(Dirs, new[] { Path.Combine(_dir, "x") });
        Loop18PluginDirTests.Put(Settings, text.PadRight(1024 * 1024));
        Assert.Single(ClaudeWorkFolder.EnvPluginDirs(Data, Config).Dirs);
        Loop18PluginDirTests.Put(Settings, text.PadRight(1024 * 1024 + 1));
        Assert.Empty(ClaudeWorkFolder.EnvPluginDirs(Data, Config).Dirs);
    }
}

/// <summary>루프19 misc19: 서버 모니터의 상태 명령도 채널을 열지 못했을 때 "버려진 작업의 예외" 를 남기지 않음 (i-02 H4)</summary>
[Collection("settings")]   // 전역 이벤트를 보므로 혼자 돈다
public class Loop19MonitorTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>연결은 살아 있고 채널만 열리지 않는 세션</summary>
    public class ConnectedSsh : Loop17MonitorTests.FakeSsh
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == "get_IsConnected" ? true : base.Invoke(method, args);
    }

    [Fact]
    public void i02_H4_서버_모니터()
    {
        var probe = typeof(SshSessionView).GetMethod("ProbeCoreAsync", Any)!;
        var session = typeof(BaseClient).GetProperty("Session", Any)!;
        Assert.Equal(0, Loop17MonitorTests.Unobserved(() =>
        {
            using var shell = new SshClient("127.0.0.1", "u", "p");
            session.SetValue(shell, DispatchProxy.Create(session.PropertyType, typeof(ConnectedSsh)));
            var (sample, error) = ((Task<(ServerSample? Sample, string? Error)>)probe.Invoke(null, [shell, CancellationToken.None])!).GetAwaiter().GetResult();
            Assert.Null(sample);
            Assert.Contains("채널 열기 시간 초과", error);   // 명령을 시작하는 곳까지 갔다
        }));
    }
}

/// <summary>루프19 misc19: sftp-server 를 찾는 명령의 인용이 깨져 sudo 사용자로 SFTP 를 열지 못하던 문제 (f-01). 서버로 나가는 글자를 실제 sh 로 실행한다</summary>
public sealed class Loop19SudoSftpTests : IDisposable
{
    private const string Tag = "NUBIS_SFTP_AB=";
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop19s-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void f01_명령은_sh_의_인자_하나로_인용된다()
    {
        foreach (var command in new[] { SudoSftp.FindServerCommand(), SudoSftp.FindServerCommand(Tag) })
        {
            const string head = "/bin/sh -c '";
            Assert.StartsWith(head, command);
            Assert.EndsWith("'", command);
            // 인용 안의 작은따옴표는 모두 '\'' 여야 한다 — 이것을 빼고 남은 것이 있으면 인용이 중간에 닫힌다
            Assert.DoesNotContain("'", command[head.Length..^1].Replace(@"'\''", ""));
            Assert.Contains(@"awk '\''$1==""Subsystem"" && $2==""sftp"" {print $3; exit}'\'' /etc/ssh/sshd_config", command);
        }
    }

    [Fact]
    public void f01_sshd_설정의_경로를_찾고_없으면_실패한다()
    {
        if (Sh() is not { } sh) return;
        var server = Path.Combine(_dir, "my-sftp-server");
        File.WriteAllText(server, "#!/bin/sh\n");
        var config = Path.Combine(_dir, "sshd_config");
        File.WriteAllText(config, $"Port 22\n#Subsystem sftp /no\nSubsystem\tsftp  {Posix(server)} -f AUTH\n");
        // 이 PC 의 설정 · 기본 위치 대신 시험용으로
        var command = SudoSftp.FindServerCommand(Tag).Replace("/etc/ssh/sshd_config", Posix(config)).Replace(" /usr/lib", " /nubis-none/lib");
        var (exit, output) = Run(sh, command);
        Assert.Equal(Posix(server), SudoSftp.ParseServerPath(exit, output, Tag));

        File.WriteAllText(config, "Subsystem sftp internal-sftp\n");
        (exit, output) = Run(sh, command);
        Assert.Equal(1, exit);
        Assert.Null(SudoSftp.ParseServerPath(exit, output, Tag));
    }

    private static string Posix(string path) => "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');

    /// <summary>Git for Windows 에 든 sh</summary>
    private static string? Sh()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var found = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(d => d.TrimEnd('\\').EndsWith(@"Git\cmd", StringComparison.OrdinalIgnoreCase)).Select(d => Path.Combine(d, @"..\usr\bin\sh.exe"))
            .Prepend(Path.Combine(programs, @"Git\usr\bin\sh.exe")).FirstOrDefault(File.Exists);
        if (found == null) TestEnvironment.CannotRun("sh 없음 (Git for Windows)");
        return found;
    }

    /// <summary>서버의 로그인 셸처럼 명령 글자를 그대로 해석한다 (파일로 넘겨 Windows 명령줄 인용을 거치지 않는다)</summary>
    private (int Exit, string Output) Run(string sh, string command)
    {
        var script = Path.Combine(_dir, "run.sh");
        File.WriteAllText(script, command + "\n");
        var start = new ProcessStartInfo(sh) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { Posix(script) } };
        start.Environment["PATH"] = Path.GetDirectoryName(Path.GetFullPath(sh)) + ";" + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }
}
