using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프20 misc20: 장치 경로로 가는 링크 (b-01) · 네트워크 드라이브로 적은 플러그인 폴더의 규칙과 시험 공백 (b-02 · i-01) · 확인하지 않은 폴더의 경고 문구 (b-03)</summary>
[Collection("settings")]
public sealed class Loop20TrustTests : IDisposable
{
    private const string Dirs = "CLAUDE_CODE_PLUGIN_DIRS";
    private static readonly string[] Variables = { "CLAUDE_CODE_PLUGIN_CACHE_DIR", "CLAUDE_CODE_PLUGIN_SEED_DIR", Dirs, "CLAUDE_CONFIG_DIR" };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop20-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private readonly string?[] _before = Variables.Select(Environment.GetEnvironmentVariable).ToArray();
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink, _connection = DataDirGuard.ConnectionOf;
    private readonly Func<string, DriveType> _type = DataDirGuard.TypeOf;
    private readonly string _server = $"nubis-{Guid.NewGuid():N}.invalid";

    public Loop20TrustTests()
    {
        Directory.CreateDirectory(Config);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
        foreach (var v in Variables) Environment.SetEnvironmentVariable(v, null);
    }

    public void Dispose()
    {
        for (var i = 0; i < Variables.Length; i++) Environment.SetEnvironmentVariable(Variables[i], _before[i]);
        (NetworkLinkGuard.ReadLink, DataDirGuard.ConnectionOf, DataDirGuard.TypeOf) = (_readLink, _connection, _type);
        DataDirTrust.StoreDir = _store;
        DataDirTrust.ForgetSessionForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Home => Path.Combine(_dir, "home");
    private string Data => Path.Combine(Home, "Nubis");
    private string Config => Path.Combine(Home, ".claude");
    private string Settings => Path.Combine(Config, "settings.json");

    private ClaudeWorkFolder.Result Check()
    {
        var work = Directory.CreateDirectory(Path.Combine(Data, "claude")).FullName;
        return ClaudeWorkFolder.Check(Data, work, overridden: false, Config, Home);
    }

    private void PutEnv(params string[] dirs) =>
        Loop18PluginDirTests.Put(Settings, JsonSerializer.Serialize(new { env = new Dictionary<string, string> { [Dirs] = string.Join(';', dirs) } }));

    // ----- b-01 -----

    /// <summary>링크 대상(NT 표기)과, 같은 곳의 UNC 표기 (SRV 는 서버 이름). 공유인지 알 수 없는 장치면 null</summary>
    public static TheoryData<string, string?> Devices => new()
    {
        { @"\??\UNC\SRV\s", @"\\SRV\s" },
        { @"\??\Global\UNC\SRV\s", @"\\SRV\s" },
        { @"\??\global\unc\SRV\s", @"\\SRV\s" },
        { @"\??\GLOBALROOT\Device\Mup\SRV\s", @"\\SRV\s" },
        { @"\??\GLOBALROOT\??\UNC\SRV\s", @"\\SRV\s" },
        { @"\??\GLOBALROOT\GLOBAL??\UNC\SRV\s", @"\\SRV\s" },
        { @"\??\GLOBALROOT\DosDevices\Global\GLOBALROOT\Device\Mup\SRV\s", @"\\SRV\s" },
        { @"\\?\GLOBALROOT\Device\Mup\SRV\s", @"\\SRV\s" },
        { @"\\.\GLOBALROOT\Device\Mup\SRV\s", @"\\SRV\s" },
        { @"\\.\UNC\SRV\s", @"\\SRV\s" },
        { @"\??\GLOBALROOT\Device\Mup\;LanmanRedirector\SRV\s", null },
        { @"\??\GLOBALROOT\Device\LanmanRedirector\SRV\s", null },
        { @"\??\GLOBALROOT\Device\WebDavRedirector\SRV\s", null },
        { @"\??\GLOBALROOT\??\C:\Windows", null },   // 이 PC 일 수도 있지만 드라이브 경로로 적지 않은 것은 열지 않는다
        { @"\??\Global\C:\Windows", null },
        { @"\??\Mup\SRV\s", null },
        { @"\??\pipe\x", null },
    };

    [Theory]
    [MemberData(nameof(Devices))]
    public void b01_장치_경로로_가는_링크는_네트워크로_본다(string target, string? unc)
    {
        var expected = (unc ?? @"\\" + (target.StartsWith(@"\??\") ? @"?\" + target[4..] : target[2..])) + @"\f";
        Assert.Equal(expected, NetworkLinkGuard.NetworkTarget(@"C:\a\p\f", p => p == @"C:\a\p" ? target : null));
    }

    [Theory]
    [MemberData(nameof(Devices))]
    public void b01_남이_고칠_수_있는_링크면_열지도_묻지도_않는다(string target, string? unc) => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        _ = unc;
        var link = Path.Combine(_dir, "p");
        Loop18PluginDirTests.Put(Path.Combine(link, "hooks", "hooks.json"));
        OpenDir(link);
        NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? target.Replace("SRV", _server) : _readLink(p);
        Assert.False(DataDirGuard.CanEnter(link));
        Assert.False(DataDirGuard.CanEnter(Path.Combine(link, "hooks")));
        PutEnv(link);
        Assert.Equal(new[] { link }, Check().UserConfig);
        Assert.Empty(touched);
    });

    [Fact]
    public void b01_내_링크면_공유의_응답을_묻고_모르는_장치면_묻지_않고_열지_않는다() => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        var link = Directory.CreateDirectory(Path.Combine(_dir, "mine")).FullName;
        void To(string target) => NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? target : _readLink(p);
        To($@"\??\GLOBALROOT\Device\LanmanRedirector\{_server}\s");
        Assert.False(DataDirGuard.CanEnter(link));
        Assert.Empty(touched);
        To($@"\??\GLOBALROOT\Device\Mup\{_server}\s");
        Assert.False(DataDirGuard.CanEnter(link));
        Assert.StartsWith($@"\\{_server}\s", Assert.Single(touched));   // 장치 이름으로 물으면 서버와 상관없이 바로 답이 온다
        To(@"\??\" + _dir);
        Assert.True(DataDirGuard.CanEnter(link));
    });

    [Fact]
    public void b01_직접_적은_장치_경로도_열지_않는다() => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        foreach (var p in new[] { $@"\\?\GLOBALROOT\Device\LanmanRedirector\{_server}\s\p", $@"\\?\Global\UNC\{_server}\s\p" })
        {
            Assert.True(DataDirGuard.OnNetwork(p));
            Assert.False(DataDirGuard.CanEnter(p));
        }
        Assert.StartsWith($@"\\{_server}\s", Assert.Single(touched));
    });

    private const uint Symlink = 0xA000000C, Mount = 0xA0000003;

    /// <summary>REPARSE_DATA_BUFFER 를 만든다 (심볼릭 링크를 만들 권한이 없어도 되게)</summary>
    private static byte[] Buffer(uint tag, string substitute, string print, bool relative = false)
    {
        byte[] s = Encoding.Unicode.GetBytes(substitute), p = Encoding.Unicode.GetBytes(print);
        var head = tag == Symlink ? 20 : 16;
        var b = new byte[head + s.Length + p.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(b, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), (ushort)(b.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), (ushort)p.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), (ushort)s.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), (ushort)p.Length);
        if (relative) b[16] = 1;
        p.CopyTo(b, head);
        s.CopyTo(b, head + p.Length);
        return b;
    }

    [Theory]
    [InlineData(Symlink, @"\??\C:\x", false, @"\??\C:\x")]
    [InlineData(Symlink, @"\??\GLOBALROOT\Device\Mup\s\x", false, @"\??\GLOBALROOT\Device\Mup\s\x")]
    [InlineData(Symlink, @"\Device\Mup\s\x", false, @"\??\GLOBALROOT\Device\Mup\s\x")]
    [InlineData(Symlink, @"GLOBALROOT\x", true, @"GLOBALROOT\x")]   // 정말로 상대 경로인 것
    [InlineData(Mount, @"\??\Volume{0f}\", false, @"\??\Volume{0f}\")]
    [InlineData(0x9000001A, @"\??\C:\x", false, null)]   // OneDrive 파일
    public void b01_링크의_대상은_Windows_가_따라가는_칸에서_읽는다(uint tag, string substitute, bool relative, string? expected) =>
        Assert.Equal(expected, ReparsePoint.Parse(Buffer(tag, substitute, @"C:\보여 주기용", relative)));

    [Fact]
    public void b01_실제_정션의_대상을_읽고_읽을_수_없으면_모르는_곳으로_본다()
    {
        string real = Directory.CreateDirectory(Path.Combine(_dir, "real")).FullName, parent = Directory.CreateDirectory(Path.Combine(_dir, "shut")).FullName, link = Path.Combine(parent, "j");
        static void Run(string program, string args)
        {
            using var p = Process.Start(new ProcessStartInfo(program, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }
        Run("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"");
        Assert.Equal(@"\??\" + real, ReparsePoint.TargetOf(link));
        Assert.Null(ReparsePoint.TargetOf(real));
        Assert.Null(ReparsePoint.TargetOf(Path.Combine(_dir, "none")));

        var me = WindowsIdentity.GetCurrent().User!;
        // Git Bash 에서 띄운 관리자 프로세스는 백업 · 복원 권한이 켜져 있어 거부 규칙을 지나친다
        var enabled = new[] { 17, 18 }.Where(p => RtlAdjustPrivilege(p, false, false, out var on) == 0 && on).ToList();
        Run("icacls.exe", $"\"{link}\" /deny *{me}:(RA,S) /L");   // /L: 가리키는 곳이 아니라 정션 자체에
        try
        {
            Assert.Equal(ReparsePoint.Unknown(link), ReparsePoint.TargetOf(link));   // 링크인 것은 상위 폴더의 목록으로 안다
            Run("icacls.exe", $"\"{parent}\" /deny *{me}:(RD)");
            Assert.Equal(ReparsePoint.Unknown(link), ReparsePoint.TargetOf(link));
            Assert.False(DataDirGuard.CanEnter(link));
        }
        finally
        {
            Run("icacls.exe", $"\"{parent}\" /remove:d *{me}");
            Run("icacls.exe", $"\"{link}\" /remove:d *{me} /L");
            Directory.Delete(link);
            foreach (var p in enabled) RtlAdjustPrivilege(p, true, false, out _);
        }
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int RtlAdjustPrivilege(int privilege, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool enable,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool thread, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] out bool before);

    private static void OpenDir(string dir)
    {
        var info = new DirectoryInfo(dir);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    // ----- b-02 · i-01 -----

    [Fact]
    public void b02_i01_매핑된_드라이브는_Unopened_로_가고_두_표기로_규칙을_건다() => Loop18PluginDirTests.WithDeadShare(touched =>
    {
        const string drive = @"Q:\";
        PutEnv(@"Q:\team\plugins", @"\\?\Q:\other");
        DataDirGuard.TypeOf = r => r.Equals(drive, StringComparison.OrdinalIgnoreCase) ? DriveType.Network : _type(r);
        DataDirGuard.ConnectionOf = d => d == "Q:" ? $@"\\{_server}\s" : null;
        var found = ClaudeWorkFolder.EnvPluginDirs(Data, Config);
        Assert.Empty(found.Dirs);
        Assert.Equal(new[] { @"Q:\team\plugins", @"\\?\Q:\other" }, found.Unopened);
        Assert.Equal(found.Unopened, Check().Unchecked);
        var rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        foreach (var rule in new[] { "//q/team/plugins", "//q/other", $"//{_server}/s/team/plugins", $"//{_server}/s/other" }) Assert.Contains($"Edit({rule}/**)", rules);
        Assert.Empty(touched);

        DataDirGuard.ConnectionOf = _ => null;   // 끊긴 드라이브 — 적힌 표기의 규칙은 남는다
        rules = ClaudeGuard.DenyRules(Data, homeDir: Home);
        Assert.Contains("Edit(//q/team/plugins/**)", rules);
        Assert.DoesNotContain(rules, r => r.Contains(_server));
    });

    [Fact]
    public void b02_이_PC_의_드라이브는_공유_이름이_없다()
    {
        Assert.Null(DataDirGuard.ShareOf(_dir));   // 실제 WNetGetConnection
        Assert.Null(DataDirGuard.ShareOf(@"\\srv\share\x"));
        Assert.Null(DataDirGuard.ShareOf(@"\\?\Volume{0f}\x"));
    }

    // ----- b-03 -----

    [Fact]
    public void b03_확인하지_않은_것뿐이면_다른_사용자가_고칠_수_있다고_하지_않는다()
    {
        PutEnv($@"\\{_server}\s\p");
        var (text, detail) = Check().UserConfigWarning()!.Value;
        Assert.DoesNotContain("다른 사용자가 내 계정의 Claude 설정 폴더를 고칠 수 있습니다", text);
        Assert.Contains("확인하지 않았습니다", text);
        Assert.Contains("환경 변수", text);
        Assert.Equal($@"\\{_server}\s\p", detail);

        PutEnv(Enumerable.Range(0, 65).Select(i => Path.Combine(_dir, $"p{i}")).ToArray());
        (text, detail) = Check().UserConfigWarning()!.Value;
        Assert.Contains("일부만", text);
        Assert.Equal(Settings, detail);
    }

    [Fact]
    public void b03_고칠_수_있는_것이_있으면_그렇게_알리고_확인하지_않은_것은_나눠_보인다()
    {
        PutEnv($@"\\{_server}\s\p");
        Loop18PluginDirTests.Open(Settings, File.ReadAllText(Settings));
        var check = Check();
        Assert.Equal(new[] { $@"\\{_server}\s\p" }, check.Unchecked);
        var (text, detail) = check.UserConfigWarning()!.Value;
        Assert.Contains("고칠 수 있습니다", text);
        var lines = detail.Split('\n');
        Assert.Equal(Settings, lines[0]);
        Assert.Contains("확인하지 못한", lines[2]);
        Assert.Equal($@"\\{_server}\s\p", lines[3]);

        // 확인할 것이 없으면 묻지 않는다
        File.Delete(Settings);
        Assert.Null(Check().UserConfigWarning());
    }
}

/// <summary>루프20 misc20: sudo SFTP — 틀린 비밀번호 다시 보내지 않기 (g-02) · 홈 찾기 (g-03) · 채널 자리 (f-01) · 안내문 (f-02) · 시간 초과 문구 (j-02)</summary>
[Collection("settings")]   // ChannelRetryDelay 를 바꾼다
public sealed class Loop20SudoTests : IDisposable
{
    private const string Path1 = "/usr/lib/openssh/sftp-server";
    private readonly TimeSpan _delay = SudoSftp.ChannelRetryDelay;
    private readonly List<string> _sent = [], _commands = [];
    private readonly object _connection = new();
    private readonly SftpClient _client = new("127.0.0.1", "u", "p");

    public Loop20SudoTests() => SudoSftp.ChannelRetryDelay = TimeSpan.Zero;
    public void Dispose() { SudoSftp.ChannelRetryDelay = _delay; _client.Dispose(); }

    /// <summary>right 만 받는 sudo (NOPASSWD 아님)</summary>
    private SudoSftp.Server Fake(Func<string, (int, string, string)?>? run = null, Func<string, (int, string, string)>? check = null, object? connection = null) => new(
        connection ?? _connection,
        c =>
        {
            lock (_commands) _commands.Add(c);
            if (run?.Invoke(c) is { } special) return special;
            if (c.Contains("NUBIS_SFTP_")) return (0, "\n" + Tag(c, "NUBIS_SFTP_") + Path1 + "\n", "");
            if (c.Contains("NUBIS_HOME_")) return (0, "\n" + Tag(c, "NUBIS_HOME_") + "/srv/deploy\n", "");
            return (1, "", "sudo: a password is required");
        },
        (_, pw) =>
        {
            lock (_sent) _sent.Add(pw);
            return check?.Invoke(pw) ?? (pw == "right" ? (0, "", "") : (1, "", "Sorry, try again.\nsudo: no password was provided"));
        },
        (_, _) => _client);

    private static string Tag(string command, string name) => command[command.IndexOf(name, StringComparison.Ordinal)..].Split('=')[0] + "=";

    private static string Fails(Func<object> open) => Assert.Throws<SudoSftp.SudoException>(() => { open(); }).Message;

    // ----- g-02 -----

    [Fact]
    public void g02_거절된_비밀번호는_같은_연결에서_다시_보내지_않는다()
    {
        var asked = new List<string>();
        string? Panel(string reason)
        {
            asked.Add(reason);
            // 창이 떠 있는 동안 MCP 가 같은 탭을 쓴다
            for (var i = 0; i < 3; i++) Assert.Equal("없음", Fails(() => SudoSftp.OpenOn(Fake(), "deploy", "login", null, _ => throw new SudoSftp.SudoException("없음"))));
            return "right";
        }
        var (_, home, password) = SudoSftp.OpenOn(Fake(), "deploy", "login", null, Panel);
        Assert.Equal(("/srv/deploy", "right"), (home, password));
        Assert.Equal(new[] { "login", "right" }, _sent);
        Assert.Contains("틀렸습니다", Assert.Single(asked));

        // 이미 거절된 것을 다시 입력해도, 다시 묻는 이유는 "틀렸다" 로 남는다
        Assert.Contains("틀렸습니다", Fails(() => SudoSftp.OpenOn(Fake(), "deploy", "login", null, r => { asked.Add(r); return "login"; })));
        Assert.Contains("틀렸습니다", asked[1]);
        Assert.Equal(2, _sent.Count);

        // 다른 사용자(targetpw) · 다시 연결한 뒤에는 한 번 더
        Fails(() => SudoSftp.OpenOn(Fake(), "root", "login", null, _ => null));
        Fails(() => SudoSftp.OpenOn(Fake(connection: new object()), "deploy", "login", null, _ => null));
        Assert.Equal(new[] { "login", "right", "login", "login" }, _sent);
    }

    [Fact]
    public void g02_동시에_불러도_같은_비밀번호를_겹쳐_보내지_않는다()
    {
        var bothFound = new CountdownEvent(2);
        (int, string, string)? Run(string c)
        {
            if (c.Contains("sudo -n")) { bothFound.Signal(); bothFound.Wait(TimeSpan.FromMinutes(1)); }
            return null;
        }
        Parallel.Invoke(Enumerable.Repeat<Action>(() => Fails(() => SudoSftp.OpenOn(Fake(Run), "deploy", "login", null, _ => null)), 2).ToArray());
        Assert.Equal(new[] { "login" }, _sent);
    }

    [Fact]
    public void g02_맞은_비밀번호와_다른_이유의_실패는_기억하지_않는다()
    {
        for (var i = 0; i < 2; i++) Assert.Equal("right", SudoSftp.OpenOn(Fake(), "deploy", "right", null, _ => null).Password);
        for (var i = 0; i < 2; i++) Fails(() => SudoSftp.OpenOn(Fake(check: _ => (1, "", "kk is not in the sudoers file.")), "deploy", "x", null, _ => null));
        Assert.Equal(new[] { "right", "right", "x", "x" }, _sent);
    }

    // ----- f-01 -----

    [Fact]
    public void f01_첫_채널이_열리지_않으면_한_번_더_연다()
    {
        var fail = 1;
        (int, string, string)? Run(string c) => fail-- > 0 ? throw new SshException("Failed to open a channel after 10 attempts.") : null;
        Assert.Same(_client, SudoSftp.OpenOn(Fake(Run), "deploy", "right", null, _ => null).Client);
        Assert.Equal(2, _commands.Count(c => c.Contains("NUBIS_SFTP_")));

        fail = 2;
        Assert.Throws<SshException>(() => SudoSftp.OpenOn(Fake(Run), "deploy", "right", null, _ => null));
        _commands.Clear();
        Assert.Throws<SshConnectionException>(() => SudoSftp.OpenOn(Fake(_ => throw new SshConnectionException("끊김")), "deploy", "right", null, _ => null));
        Assert.Single(_commands);
        Assert.Equal(new[] { "right" }, _sent);   // 비밀번호를 보내는 단계는 되풀이하지 않는다
    }

    // ----- f-02 -----

    [Fact]
    public void f02_표준_출력에_안내문이_섞이면_열지_않고_이유를_알린다()
    {
        const string notice = "Warning: expires in 3 days\n";
        var started = false;
        SudoSftp.Server Watch(SudoSftp.Server s) => s with { Start = (_, _) => { started = true; return _client; } };
        foreach (var server in new[] { Fake(c => c.Contains("sudo -n") ? (0, notice, "") : null), Fake(check: _ => (0, notice, "")) })
        {
            var message = Fails(() => SudoSftp.OpenOn(Watch(server), "deploy", "right", null, _ => null));
            Assert.Contains("안내문", message);
            Assert.DoesNotContain("expires", message);
        }
        Assert.Contains("안내문", Fails(() => SudoSftp.OpenOn(Watch(Fake(check: _ => (0, notice, ""))), "deploy", "", null, _ => "right")));
        Assert.False(started);
    }

    // ----- j-02 -----

    [Fact]
    public void j02_시간_초과_문구에_명령을_보이지_않고_그_비밀번호는_다시_보내지_않는다()
    {
        static SshOperationTimeoutException Late(string command) => new($"Command '{command}' timed out. (CommandTimeout: 00:00:30).");
        var server = Fake(check: _ => throw Late("env LC_ALL=C sudo -k -S"));
        Assert.Equal("서버가 제때 응답하지 않아 sudo 로 SFTP 를 열지 못했습니다.", Fails(() => SudoSftp.OpenOn(server, "deploy", "login", null, _ => null)));
        Fails(() => SudoSftp.OpenOn(server, "deploy", "login", null, _ => null));
        Assert.Equal(new[] { "login" }, _sent);
        _commands.Clear();
        Assert.DoesNotContain("sh -c", Fails(() => SudoSftp.OpenOn(Fake(c => throw Late(c)), "deploy", "login", null, _ => null)));
        Assert.Single(_commands);   // 시간 초과는 다시 해 보지 않는다
    }

    // ----- g-03 -----

    [Fact]
    public void g03_홈을_찾는_명령도_로그인_셸이_무엇이든_sh_로_실행한다()
    {
        const string head = "/bin/sh -c '";
        var command = SudoSftp.HomeCommand("deploy", "T=");
        Assert.StartsWith(head, command);
        Assert.EndsWith("'", command);
        Assert.DoesNotContain("'", command[head.Length..^1].Replace(@"'\''", ""));

        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var sh = Path.Combine(programs, @"Git\usr\bin\sh.exe");
        if (!File.Exists(sh)) { TestEnvironment.CannotRun("sh 없음 (Git for Windows)"); return; }
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop20s-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            string Posix(string p) => "/" + char.ToLowerInvariant(p[0]) + p[2..].Replace('\\', '/');
            File.WriteAllText(Path.Combine(dir, "getent"), "#!/bin/sh\necho \"$2:x:7:7:My Name:/var/lib/my $2:/bin/fish\"\n");
            var script = Path.Combine(dir, "run.sh");
            File.WriteAllText(script, $"PATH={Posix(dir)}:/usr/bin:/bin\nexport PATH\n{command}\n");
            using var p = Process.Start(new ProcessStartInfo(sh) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, ArgumentList = { Posix(script) } })!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal("/var/lib/my deploy", SudoSftp.ParseHomePath(p.ExitCode, output, "deploy", "T="));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }
}

/// <summary>루프20 misc20: sudo 탭의 MCP 홈 (g-01) · 전환 중 다시 연결 (f-03) · 옛 채널을 닫고 나서 열기 (f-01)</summary>
[Collection("settings")]
public class Loop20RunAsTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>로그인 계정의 홈이 /home/kk 인 서버</summary>
    public class HomeSftp : FakeSftp
    {
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name == "get_WorkingDirectory" ? "/home/kk" : base.Invoke(m, a);
    }

    private static SftpClient Shared(string? runAsHome)
    {
        var client = (SharedSftpClient)typeof(SharedSftpClient).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke([new PasswordConnectionInfo("127.0.0.1", "kk", "p"), new object()]);
        var field = typeof(SftpClient).GetField("_sftpSession", Any)!;
        var proxy = (FakeSftp)DispatchProxy.Create(field.FieldType, typeof(HomeSftp));
        foreach (var f in new[] { "/home/kk", "/home/deploy", "/data/deploy", "/data", "/srv/x" }) proxy.Files[f] = [];
        proxy.Links["/home/deploy"] = "/data/deploy";
        field.SetValue(client, proxy);
        client.RunAsHome = runAsHome;
        return client;
    }

    private static string? Guard(SftpClient c, string path)
    {
        var guard = typeof(MainWindow).GetMethod("GuardHomeAndProtected", Any)!;
        try { guard.Invoke(null, [c, path, SftpRaw.LStat(c, path), "지울"]); return null; }
        catch (TargetInvocationException ex) when (ex.InnerException is McpToolException e) { return e.Message; }
    }

    [Theory]
    [InlineData("/home/kk", true, true)]
    [InlineData("/home/deploy", true, false)]
    [InlineData("/data/deploy", true, false)]   // 홈이 링크로 가 있는 곳
    [InlineData("/data", true, false)]
    [InlineData("/srv/x", false, false)]
    public void g01_로그인_계정과_바꾼_사용자의_홈을_모두_지킨다(string path, bool sudo, bool login)
    {
        Assert.Equal(sudo, Guard(Shared("/home/deploy"), path) != null);
        Assert.Equal(login, Guard(Shared(null), path) != null);
    }

    [Fact]
    public void g01_바꾼_사용자의_홈이_없어도_다른_것은_지울_수_있다()
    {
        Assert.Null(Guard(Shared("/home/none"), "/srv/x"));
        Assert.NotNull(Guard(Shared("/home/none"), "/home/kk"));
    }

    [Fact]
    public void g01_연_클라이언트는_바꾼_사용자의_홈을_안다()
    {
        Assert.Equal("/home/deploy", SharedSftpClient.HomeOf(Shared("/home/deploy")));
        Assert.Equal("/home/kk", SharedSftpClient.HomeOf(Shared(null)));
        var client = Shared(null);
        var server = new SudoSftp.Server(new object(), c =>
            c.Contains("NUBIS_SFTP_") ? (0, Tag(c, "NUBIS_SFTP_") + "/usr/lib/sftp-server", "") : c.Contains("NUBIS_HOME_") ? (0, Tag(c, "NUBIS_HOME_") + "/srv/d", "") : (0, "", ""),
            (_, _) => throw new InvalidOperationException(), (_, _) => client);
        SudoSftp.OpenOn(server, "deploy", "", null, _ => null);
        Assert.Equal("/srv/d", SharedSftpClient.HomeOf(client));
        // 경로 없는 sftp_list 가 쓰는 기본 폴더 — 승인 창이 있어야 불리는 코드라 소스로 본다
        if (TestEnvironment.Source("Claude", "MainWindow.McpSftp.cs") is { } source)
            Assert.Equal(4, source.Split("SharedSftpClient.FromHome(c, path)").Length - 1);   // 목록 · 읽기, 실제 경로 승인 앞뒤
    }

    private static string Tag(string command, string name) => command[command.IndexOf(name, StringComparison.Ordinal)..].Split('=')[0] + "=";

    // ----- f-01 · f-03 : 실제 패널 -----

    private sealed class OldChannel(Action closed) : SftpClient("127.0.0.1", "u", "p")
    {
        public override bool IsConnected => true;
        protected override void Dispose(bool disposing)
        {
            Thread.Sleep(300);   // 서버가 채널을 닫는 데 걸리는 시간 — 기다리지 않으면 반드시 이보다 먼저 연다
            closed();
            base.Dispose(disposing);
        }
    }

    /// <summary>터미널 연결이 없어 sudo 도, 점프 서버를 거치는 호스트라 별도 연결도 실패하는 패널</summary>
    private static (bool Ok, SftpPanel Panel) Switch(Action<SftpPanel> opening, SftpClient? old = null)
    {
        (bool, SftpPanel) result = default;
        UiTestHost.Run(_ =>
        {
            var host = new HostEntry { Address = "127.0.0.1", Jump = new HostEntry { Address = "127.0.0.1" } };
            SftpPanel panel = null!;
            panel = new SftpPanel(() => (host, "kk", "")) { SudoLoginPassword = () => { opening(panel); return ""; } };
            typeof(SftpPanel).GetField("_client", Any)!.SetValue(panel, old);
            var t = panel.RunAsAsync("deploy");
            for (var i = 0; !t.IsCompleted; i++) { Assert.True(i < 12_000, "끝나지 않음"); UiTestHost.Pump(); Thread.Sleep(10); }
            result = (t.Result, panel);
        });
        return result;
    }

    [Fact]
    public void f03_옛_연결에서_시작한_전환의_실패를_새_연결에_남기지_않는다()
    {
        var (ok, panel) = Switch(p => p.ResetRunAs());   // 비밀번호를 묻는 사이 터미널이 다시 연결됨
        Assert.False(ok);
        Assert.False(panel.RunAsFailed("deploy"));
        Assert.Null(panel.RunAs);
        (ok, panel) = Switch(_ => { });
        Assert.False(ok);
        Assert.True(panel.RunAsFailed("deploy"));   // 같은 연결이면 전처럼 다시 시도하지 않는다
        Assert.Null(panel.RunAs);
    }

    [Fact]
    public void f01_옛_채널이_닫힌_뒤에_새_채널을_연다()
    {
        var limit = SftpPanel.OldChannelWait;
        SftpPanel.OldChannelWait = TimeSpan.FromMinutes(1);
        try
        {
            var closed = false;
            bool? before = null;
            Switch(_ => before = Volatile.Read(ref closed), new OldChannel(() => Volatile.Write(ref closed, true)));
            Assert.True(before);
        }
        finally { SftpPanel.OldChannelWait = limit; }
    }
}
