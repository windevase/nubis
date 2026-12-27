using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프17 low17: 글자 묶음 안의 \c] (d-01) · docker 템플릿으로 늘리는 출력 (d-02)</summary>
public class Loop17ReadOnlyTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    [Theory]
    [InlineData(@"jq '.msg|gsub(""[\\c]]*"";"""")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[^\\c]]*"";"""")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[a\\C-]]*"";"""")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[\\M-]]*"";"""")' /var/log/app.log")]
    public void 묶음_안의_제어_문자_이스케이프는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData(@"jq '.msg|gsub(""[\\s,]+"";"" "")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[^\\w.-]"";""_"")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[\\[\\]]"";"""")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[\\\\/]"";""_"")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[\\r\\n\\t]+"";"" "")' /var/log/app.log")]
    [InlineData(@"jq '.msg|gsub(""[\\x00-\\x1f]"";"""")' /var/log/app.log")]
    public void 묶음_안의_흔한_이스케이프는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps --format '{{pad .Names 999999999 1}}'")]
    [InlineData("docker images --format='{{pad .Tag 999999999 1}}'")]
    [InlineData("podman ps --format '{{ .Names | pad 1 999999999 }}'")]
    [InlineData("docker ps --format '{{- pad .Names 1 9}}'")]
    [InlineData("docker ps --format '{{$a:=\"xxxx\"}}{{$a =print $a $a}}{{$a}}'")]
    [InlineData("docker ps --format '{{$a := .Names}}{{$a}}'")]
    [InlineData("docker ps --format '{{with print . .}}{{with print . .}}{{.}}{{end}}{{end}}'")]
    [InlineData("docker ps --format '{{print . . | printf \"%[1]s%[1]s\" | printf \"%[1]s%[1]s\"}}'")]
    [InlineData("docker ps --format '{{print (print . .) (print . .)}}'")]
    [InlineData("docker ps --format '{{json (json (json .))}}'")]
    [InlineData("docker ps --format '{{define \"a\"}}{{template \"a\"}}{{template \"a\"}}{{end}}{{template \"a\"}}'")]
    [InlineData("docker info --format '{{range .MemTotal}}x{{end}}'")]
    [InlineData("docker info --format '{{range 999999999}}x{{end}}'")]
    [InlineData("podman ps --format '{{with .Created}}{{range .}}x{{end}}{{end}}'")]
    [InlineData("docker network inspect -f '{{range .Containers}}{{json $}}{{end}}' web")]
    [InlineData("docker ps --format '{{printf \"%*d\" 999999 1}}'")]
    [InlineData("docker ps --format '{{printf \"\\x25999999d\" 1}}'")]
    [InlineData("docker ps --format '{{\"}}\"}}{{pad .Names 999999999 1}}'")]
    [InlineData("docker ps --format '{{.Names'")]
    public void 출력을_늘리는_docker_템플릿은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps --format '{{.Names}}'")]
    [InlineData("docker ps -a --format 'table {{.Names}}\\t{{.Status}}\\t{{.Ports}}'")]
    [InlineData("docker ps --format \"{{.ID}}: {{.Image}}\"")]
    [InlineData("docker ps --format '{{json .}}'")]
    [InlineData("docker ps --format json")]
    [InlineData("docker ps --format '{{.Label \"com.docker.compose.project\"}} {{upper .Names}}'")]
    [InlineData("docker ps --format '{{printf \"%-30s\" .Names}} {{ slice .ID 0 4 }}'")]
    [InlineData("docker ps --format '{{.Names | printf \"%-30s\"}}'")]
    [InlineData("docker ps --format '{{if eq .State \"running\"}}{{.Names}}{{else}}-{{end}}'")]
    [InlineData("docker images --format '{{.Repository}}:{{.Tag}} {{.Size}}'")]
    [InlineData("docker stats --no-stream --format 'table {{.Name}}\\t{{.CPUPerc}}\\t{{.MemUsage}}'")]
    [InlineData("docker version --format '{{.Server.Version}}'")]
    [InlineData("docker info -f '{{.LoggingDriver}} {{json .Swarm}}'")]
    [InlineData("docker system df --format '{{.Type}} {{.Size}}'")]
    [InlineData("docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}}{{end}}' bridge")]
    [InlineData("docker network inspect -f '{{(index .IPAM.Config 0).Subnet}}' bridge")]
    [InlineData("docker network inspect -f '{{range $k, $v := .Containers}}{{$v.Name}} {{$v.IPv4Address}}{{println}}{{end}}' web")]
    [InlineData("docker network inspect -f '{{- range .Containers -}}{{.Name}}{{\"\\n\"}}{{- end -}}' web")]
    [InlineData("podman ps --format '{{range .}}{{.Names}}{{end}}'")]
    public void 흔한_docker_템플릿은_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}

/// <summary>루프17 low17: 환경 변수로 옮긴 플러그인 폴더도 점검하고 고치지 못하게 함 (b-01)</summary>
[Collection("settings")]
public sealed class Loop17PluginDirTests : IDisposable
{
    private static readonly string[] Variables = { "CLAUDE_CODE_PLUGIN_CACHE_DIR", "CLAUDE_CODE_PLUGIN_SEED_DIR", "CLAUDE_CODE_PLUGIN_DIRS" };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop17-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly string?[] _before = Variables.Select(Environment.GetEnvironmentVariable).ToArray();

    public Loop17PluginDirTests()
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

    private static string Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        var file = new FileInfo(path);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(acl);
        return file.FullName;
    }

    private string Data => Path.Combine(_dir, "home", "Nubis");
    private string Config => Path.Combine(_dir, "home", ".claude");
    private List<string> Concerns()
    {
        var work = Directory.CreateDirectory(Path.Combine(Data, "claude")).FullName;
        return ClaudeWorkFolder.Check(Data, work, overridden: false, Config, Path.Combine(_dir, "home")).UserConfig;
    }

    [Fact]
    public void 옮긴_플러그인_폴더의_열린_훅을_알리고_기본_위치도_계속_본다()
    {
        var usual = Open(Path.Combine(Config, @"plugins\cache\m\p\1\hooks\hooks.json"));
        var moved = Open(Path.Combine(_dir, @"moved\cache\m\p\1\hooks\hooks.json"));
        var seed = Open(Path.Combine(_dir, @"seed\marketplaces\m\hooks.json"));
        var extra = Open(Path.Combine(_dir, @"extra\hooks\hooks.json"));
        Environment.SetEnvironmentVariable(Variables[0], Path.Combine(_dir, "moved") + "\\");
        Environment.SetEnvironmentVariable(Variables[1], Path.Combine(_dir, "none") + ";;" + Path.Combine(_dir, "seed"));
        Environment.SetEnvironmentVariable(Variables[2], Path.Combine(_dir, "extra"));
        Assert.Equal(new[] { usual, moved, seed, extra }.Order(), Concerns().Order());
    }

    [Fact]
    public void 다른_사용자가_고칠_수_없는_폴더면_알리지_않는다()
    {
        Directory.CreateDirectory(Config);
        Directory.CreateDirectory(Path.Combine(_dir, "moved", "cache"));
        Environment.SetEnvironmentVariable(Variables[0], Path.Combine(_dir, "moved"));
        Assert.Empty(Concerns());
    }

    [Fact]
    public void 옮긴_플러그인_폴더의_편집을_막는다()
    {
        Environment.SetEnvironmentVariable(Variables[0], @"D:\claude-plugins\");
        Environment.SetEnvironmentVariable(Variables[1], @"E:\seed;~\more;rel");
        var rules = ClaudeGuard.DenyRules(Data);
        var home = ClaudeGuard.ToRulePath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        foreach (var dir in new[] { "//d/claude-plugins", "//e/seed", home + "/more", ClaudeGuard.ToRulePath(Data) + "/claude/rel" })
            Assert.Contains($"Edit({dir}/**)", rules);
        Assert.Equal(rules.Count, rules.Distinct().Count());
    }

    [Fact]
    public void 드라이브_전체나_경로가_아닌_값은_규칙을_만들지_않는다()
    {
        var before = ClaudeGuard.DenyRules(Data);
        Environment.SetEnvironmentVariable(Variables[0], @"D:\");
        Environment.SetEnvironmentVariable(Variables[1], @"\\.\pipe\x; ;");
        Assert.Equal(before, ClaudeGuard.DenyRules(Data));
    }
}

/// <summary>루프17 low17: 채널을 여는 중 실패한 상태 명령이 "버려진 작업의 예외" 를 남기지 않음 (f-01). 실제 SshCommand 를 가짜 세션으로 돌린다</summary>
[Collection("settings")]   // 전역 이벤트를 보므로 혼자 돈다
public class Loop17MonitorTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>SSH.NET 의 내부 세션 · 채널 흉내: 채널은 열리지 않는다</summary>
    public class FakeSsh : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "Open") throw new TimeoutException("채널 열기 시간 초과");
            if (method.Name == "CreateChannelSession") return Create(method.ReturnType, typeof(FakeSsh));
            return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    internal static SshCommand Command()
    {
        var ctor = typeof(SshCommand).GetConstructors(Any).Single();
        return (SshCommand)ctor.Invoke([DispatchProxy.Create(ctor.GetParameters()[0].ParameterType, typeof(FakeSsh)), "true", Encoding.UTF8]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fail(Func<SshCommand, Task> start)
    {
        using var cmd = Command();
        Assert.Throws<TimeoutException>(() => { _ = start(cmd); });   // 예외는 그대로 나온다
    }

    private static int Unobserved(Func<SshCommand, Task> start) => Unobserved(() => Fail(start));

    /// <summary>fail 을 다섯 번 부른 뒤 아무도 보지 않은 SshCommand 예외의 수</summary>
    internal static int Unobserved(Action fail)
    {
        var count = 0;
        void Seen(object? s, UnobservedTaskExceptionEventArgs e)
        {
            if (!e.Exception.ToString().Contains(typeof(SshCommand).FullName!)) return;
            Interlocked.Increment(ref count);
            e.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += Seen;
        try
        {
            // 다른 스레드에서 — 이 스레드의 스택에 남은 참조가 수거를 막지 않게
            var t = new Thread(() => { for (var i = 0; i < 5; i++) fail(); });
            t.Start();
            t.Join();
            for (var i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        }
        finally { TaskScheduler.UnobservedTaskException -= Seen; }
        return count;
    }

    [Fact]
    public void 채널을_열지_못한_명령은_버려진_예외를_남기지_않는다()
    {
        Assert.NotEqual(0, Unobserved(c => c.ExecuteAsync()));   // SSH.NET 이 스스로 고치면 여기서 알게 된다 — 그때는 SshCommandStart 를 지운다
        Assert.Equal(0, Unobserved(SshCommandStart.Run));
    }
}
