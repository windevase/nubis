using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프25 path25: 검사하는 이름과 여는 이름은 같아야 한다 — C# 의 Trim() 은 U+00A0 · U+3000 같은 유니코드 공백도 떼지만 Windows 는 이름의 일부로 연다 (b-01),
/// 공백으로 끝나는 기준 폴더 (b-02 = c-01 · c-02), 플러그인 · 설정 폴더 변수의 끝 공백 (b-03), \\.\UNC\ (j-02), RawPath.Exact 적용처 (i-01) · 첫 취소 검사 (i-03).
/// 실제 로컬 파일을 네트워크 링크인 척 바꿔 끼우므로 접속하지 않는다 — 검사를 지나치면 그 파일이 읽힌다
/// </summary>
[Collection("settings")]
public sealed class Loop25PathTests : IDisposable
{
    private const string Share = @"\\192.0.2.78\s";
    private const string Cache = "CLAUDE_CODE_PLUGIN_CACHE_DIR", Seed = "CLAUDE_CODE_PLUGIN_SEED_DIR", Dirs = "CLAUDE_CODE_PLUGIN_DIRS", ConfigDir = "CLAUDE_CONFIG_DIR";
    private static readonly string[] Variables = [Cache, Seed, Dirs, ConfigDir];

    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "loop25-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;
    private readonly Func<string, string?> _volumeRoot = NetworkLinkGuard.VolumeRoot;
    private readonly string?[] _variables = Variables.Select(Environment.GetEnvironmentVariable).ToArray();

    public Loop25PathTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var v in Variables) Environment.SetEnvironmentVariable(v, null);
    }

    public void Dispose()
    {
        (NetworkLinkGuard.ReadLink, NetworkLinkGuard.VolumeRoot) = (_readLink, _volumeRoot);
        for (var i = 0; i < Variables.Length; i++) Environment.SetEnvironmentVariable(Variables[i], _variables[i]);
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

    /// <summary>path 를 Share 로 가는 링크로 보이게 한다 (이름은 글자 그대로 견준다)</summary>
    private void LinkToShare(string path) =>
        NetworkLinkGuard.ReadLink = p => (p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p).Equals(path, StringComparison.OrdinalIgnoreCase) ? @"\??\UNC" + Share[1..] : _readLink(p);

    private static string NetworkLink => L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다.");

    // ----- b-01 -----

    public static TheoryData<string> Spaces => new() { "T\u00A0", "T\u3000", "T\u2003" };

    [Theory, MemberData(nameof(Spaces))]
    public void b01_ssh_config_가_유니코드_공백으로_끝나는_네트워크_링크를_읽지_않는다(string name)
    {
        var link = Put(@"conf.d\" + name, "Host evil\n  HostName 10.9.9.9\n");
        foreach (var include in new[] { $"\"conf.d/{name}\"", "conf.d/*" })
        {
            var config = Put("config", $"Include {include}\nHost a\n  HostName 10.0.0.1\n");
            NetworkLinkGuard.ReadLink = _readLink;
            Assert.Contains(SshConfigImport.ParseFile(config).Hosts, h => h.Address == "10.9.9.9");   // 링크가 아니면 그 이름의 파일을 읽는다
            LinkToShare(link);
            var r = SshConfigImport.ParseFile(config);
            Assert.DoesNotContain(r.Hosts, h => h.Address == "10.9.9.9");
            Assert.Contains(r.Warnings, w => w.Contains(NetworkLink));
        }
    }

    [Theory, MemberData(nameof(Spaces))]
    public void b01_kubeconfig_의_인증_파일도_여는_이름으로_검사한다(string name)
    {
        var link = Put(name, "QUJD");
        var doc = Kubeconfig.Load($"apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {{server: 'https://s', certificate-authority: \"{name}\"}}\n" +
            "users:\n- name: u\n  user: {token: t}\ncontexts:\n- name: x\n  context: {cluster: c, user: u}\ncurrent-context: x\n");
        LinkToShare(link);
        Assert.Contains(NetworkLink, KubeconfigImport.BlockedFile(doc, "x", _dir, pasted: false));
        Assert.Contains(NetworkLink, Assert.Throws<FormatException>(() => Kubeconfig.Extract(doc, "x", _dir)).Message);
        Assert.Equal("네트워크 경로로 이어지는 링크는 읽지 않습니다.", McpK8sRules.BlockedReferencedFile(link, @"C:\none\d", null, @"C:\none\.ssh"));
    }

    [Theory, MemberData(nameof(Spaces))]
    public void b01_다른_경로_검사도_여는_이름으로_본다(string name)
    {
        var link = Put(name);
        Assert.Null(KubectlArgs.FileArgReason(link, []));
        LinkToShare(link);
        Assert.NotNull(KubectlArgs.FileArgReason(link, []));
        Assert.NotNull(KubectlArgs.FileArgReason("https://x/a," + link, []));
        Assert.Contains("네트워크 경로로 이어지는 링크", McpImport.BlockedPathReason(link, @"C:\none\d", null, @"C:\none\.ssh", allowSshDir: false));
        Assert.Contains("네트워크 경로로 이어지는 링크", McpImport.BlockedFollowPathReason(link, @"C:\none\d", null, @"C:\none\.ssh", allowSshDir: false));
        // 옆의 T 가 네트워크 링크라고 이 PC 의 파일을 막지 않는다
        LinkToShare(Path.Combine(_dir, "T"));
        Assert.Null(McpImport.BlockedPathReason(link, @"C:\none\d", null, @"C:\none\.ssh", allowSshDir: false));
        Assert.Null(McpK8sRules.BlockedReferencedFile(link, @"C:\none\d", null, @"C:\none\.ssh"));
    }

    [Fact]
    public void b01_업로드_금지_폴더도_여는_이름으로_본다()
    {
        // 금지 폴더로 가는 링크의 이름이 유니코드 공백으로 끝난다
        var secret = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var link = Put("up\u00A0");
        NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? @"\??\UNC\localhost\c$\x" : _readLink(p);
        Assert.Contains("이어지는 링크", McpHelpers.BlockedUploadReason(link, secret));
    }

    [Fact]
    public void b01_이름으로_막는_것은_유니코드_공백이_붙어도_막는다()
    {
        foreach (var name in new[] { "id_rsa\u00A0", "x.pem\u3000", ".npmrc\u2003" })
        {
            var path = Path.Combine(_dir, name);
            Assert.NotNull(McpImport.BlockedPathReason(path, @"C:\none\d", null, @"C:\none\.ssh", allowSshDir: false));
            Assert.NotNull(McpHelpers.BlockedUploadReason(path, @"C:\none\d"));
        }
        Assert.NotNull(McpImport.BlockedPathReason(Path.Combine(_dir, ".env\u00A0"), @"C:\none\d", null, @"C:\none\.ssh", allowSshDir: false));
        Assert.NotNull(KubeFileGuard.Blocked("k", Path.Combine(_dir, "id_rsa\u00A0"), @"C:\none\d", null));
    }

    [Theory]
    [InlineData("\u00A0")]
    [InlineData("\u3000 ")]
    [InlineData(" ")]
    public void b01_앞에_공백이_있어도_UNC_와_장치_경로는_글자로_막는다(string lead)
    {
        Assert.NotNull(McpHelpers.BlockedUploadReason(lead + @"\\localhost\c$\x", @"C:\none\d"));
        foreach (var path in new[] { lead + @"\\localhost\c$\x", lead + @"\\?\C:\x", lead + @"\??\C:\x" })
        {
            Assert.NotNull(ImportPathGuard.ForBase(_dir)(path));
            Assert.NotNull(KubeFileGuard.Blocked("k", path, @"C:\none\d", null));
            Assert.NotNull(McpImport.BlockedPathReason(path, @"C:\none\d", null, @"C:\none\.ssh", allowSshDir: false));
            Assert.NotNull(McpHelpers.BlockedUploadReason(path, @"C:\none\d"));
            Assert.NotNull(KubectlArgs.FileArgReason(path, []));
        }
    }

    [Fact]
    public void b01_목록으로_받은_경로와_찾는_폴더의_이름을_바꾸지_않는다()
    {
        Assert.Null(McpSftpRules.CollectPaths("local_path", " C:\\a\\T\u00A0 ", "local_paths", null, ignoreCase: true, out var paths));
        Assert.Equal(new[] { "C:\\a\\T\u00A0" }, paths);
        Assert.Equal(new[] { "C:\\a\u3000", @"C:\b" }, Kubeconfig.EnvPaths("C:\\a\u3000; \"C:\\b\" ;\u00A0", @"C:\d"));
        var exe = Put("bin\u00A0\\claude.exe");
        Assert.Equal(exe, ClaudeLaunch.Find(Path.GetDirectoryName(exe)));
    }

    // ----- b-02 = c-01 -----

    [Theory]
    [InlineData("L ", "L")]
    [InlineData("N..", "N")]
    public void b02_기준_폴더의_옆에_있는_네트워크_링크를_기준으로_삼지_않는다(string dir, string sibling)
    {
        var config = Put(dir + @"\config", $"Include \"../{sibling}/x\"\nHost a\n  HostName 10.0.0.1\n");
        Put(sibling + @"\x", "Host evil\n  HostName 10.9.9.9\n");
        LinkToShare(Path.Combine(_dir, sibling));
        var guard = ImportPathGuard.ForBase(Path.Combine(_dir, dir));
        Assert.Equal(NetworkLink, guard(Path.Combine(_dir, sibling) + @"\x"));
        Assert.Null(guard(config));
        var r = SshConfigImport.ParseFile(config);
        Assert.Contains(r.Warnings, w => w.Contains(NetworkLink));
        Assert.Single(r.Hosts);
    }

    [Theory]
    [InlineData("L ")]
    [InlineData("N..")]
    public void b02_네트워크에_있는_기준_폴더의_끝_공백을_떼지_않는다(string dir)
    {
        // 기준 폴더 자체가 네트워크로 가는 링크 — 그 아래는 사용자가 고른 곳이라 읽는다
        Put(dir + @"\group_vars\all.yml");
        var folder = Path.Combine(_dir, dir);
        LinkToShare(folder);
        Assert.Null(ImportPathGuard.ForBase(folder)(folder + @"\group_vars\all.yml"));

        // UNC 로 적은 것. 없는 공유라 이 PC 가 바로 답한다
        var unc = $@"\\localhost\nubis-{Guid.NewGuid():N}\{dir}";
        Assert.Null(ImportPathGuard.ForBase(unc)(unc + @"\group_vars\all.yml"));
        Assert.NotNull(ImportPathGuard.ForBase(unc)(unc.TrimEnd(' ', '.') + @"\group_vars\all.yml"));
    }

    // ----- c-02 -----

    [Theory]
    [InlineData("inv ", "inv")]
    [InlineData("k..", "k")]
    public void c02_공백으로_끝나는_폴더의_kubeconfig_는_제_폴더의_tokenFile_만_읽는다(string dir, string sibling)
    {
        var own = Put(dir + @"\token");
        var other = Put(sibling + @"\token");
        string? Why(string path) => KubeFileGuard.Blocked(path, path, @"C:\none\d", null, "tokenFile", Path.Combine(_dir, dir));
        Assert.Null(Why(own));
        Assert.Equal(L.T("tokenFile 은 kubeconfig 파일이 있는 폴더, ~/.kube, ~/.minikube 안의 파일만 읽습니다."), Why(other));
    }

    // ----- b-03 -----

    [Fact]
    public void b03_플러그인_폴더_변수의_끝_공백은_CLI_처럼_남긴다()
    {
        var work = Path.Combine(_dir, "data", "claude");
        Environment.SetEnvironmentVariable(Cache, Path.Combine(_dir, "cache "));
        Environment.SetEnvironmentVariable(Seed, Path.Combine(_dir, "a\u00A0") + ";" + Path.Combine(_dir, "b ") + ";;" + Path.Combine(_dir, "c"));
        Assert.Equal(new[] { @"\\?\" + _dir + @"\cache ", _dir + "\\a\u00A0", @"\\?\" + _dir + @"\b ", _dir + @"\c" }, ClaudeWorkFolder.EnvPluginDirs(work).Dirs);
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(_dir)}/cache /**)", ClaudeGuard.DenyRules(Path.Combine(_dir, "data"), homeDir: Path.Combine(_dir, "home")));

        // 이 변수만 CLI 도 공백을 뗀다
        Environment.SetEnvironmentVariable(Cache, null);
        Environment.SetEnvironmentVariable(Seed, null);
        Environment.SetEnvironmentVariable(Dirs, Path.Combine(_dir, "d\u00A0") + " ; " + Path.Combine(_dir, "e "));
        Assert.Equal(new[] { _dir + @"\d", _dir + @"\e" }, ClaudeWorkFolder.EnvPluginDirs(work).Dirs);
    }

    [Fact]
    public void b03_설정_폴더_변수의_끝_공백도_남긴다()
    {
        Environment.SetEnvironmentVariable(ConfigDir, Path.Combine(_dir, "cfg "));
        Assert.Equal(@"\\?\" + _dir + @"\cfg ", ClaudeWorkFolder.UserConfigDir);
        Assert.Contains($"Edit({ClaudeGuard.ToRulePath(_dir)}/cfg /settings.json)", ClaudeGuard.DenyRules(Path.Combine(_dir, "data"), homeDir: Path.Combine(_dir, "home")));
        Environment.SetEnvironmentVariable(ConfigDir, @"rel\cfg");
        Assert.Equal(@"rel\cfg", ClaudeWorkFolder.UserConfigDir);
    }

    // ----- j-02 -----

    [Theory]
    [InlineData(@"\\.\UNC\srv\s\a ", @"\\?\UNC\srv\s\a ")]
    [InlineData(@"\\.\unc\srv\s\d.\f", @"\\?\UNC\srv\s\d.\f")]
    [InlineData(@"\\.\GLOBALROOT\Device\Mup\srv\s\a.", @"\\?\UNC\srv\s\a.")]
    [InlineData(@"\\.\C:\a ", @"\\?\C:\a ")]
    [InlineData(@"\\.\UNC\srv\s\a", @"\\.\UNC\srv\s\a")]   // 보통 이름만 있으면 바꾸지 않는다
    [InlineData(@"\\.\pipe\a.", @"\\.\pipe\a.")]
    public void j02_장치_표기의_UNC_도_이름을_그대로_여는_표기로_바꾼다(string path, string exact)
    {
        Assert.Equal(exact, RawPath.Exact(path));
        Assert.False(NetworkLinkGuard.StaysLocal(@"\\.\UNC\srv\s\a"));
    }

    // ----- i-01 -----

    private static object? Call(Type type, string method, params object?[] args)
    {
        try { return type.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    [Fact]
    public void i01_P13_링크가_놓인_폴더의_권한을_옆의_폴더에서_읽지_않는다()
    {
        var target = Put("target.txt");
        Directory.CreateDirectory(Path.Combine(_dir, "q"));
        var folder = Directory.CreateDirectory(@"\\?\" + _dir + @"\q ");
        var link = _dir + @"\q \link";
        try { File.CreateSymbolicLink(@"\\?\" + link, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 권한이 없음"); return; }
        Assert.Equal(false, Call(typeof(ClaudeWorkFolder), "OthersCanChange", link));
        var acl = folder.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.CreateFiles, AccessControlType.Allow));
        folder.SetAccessControl(acl);
        Assert.Equal(true, Call(typeof(ClaudeWorkFolder), "OthersCanChange", link));
    }

    [Fact]
    public void i01_P11_끝_공백인_상위_폴더의_실제_경로를_옆의_폴더로_보지_않는다()
    {
        Directory.CreateDirectory(@"\\?\" + _dir + @"\p ");
        var work = Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;
        var link = Path.Combine(_dir, "link");
        // 적힌 작업 폴더가 링크여야 상위 폴더를 합친다
        NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? work : _readLink(p);
        Directory.CreateDirectory(link);
        var typed = new List<(string, bool)> { (_dir + @"\p ", false) };
        Func<string, List<(string, bool)>> above = _ => new() { (@"\\?\" + _dir + @"\p ", false) };
        var (_, realOnly) = ((List<(string, bool)>, List<(string, bool)>))Call(typeof(ClaudeWorkFolder), "MergeReal", typed, link, above)!;
        Assert.Empty(realOnly);   // 같은 폴더를 두 번 보지 않는다
    }

    [Fact]
    public void i01_P2_볼륨_이름으로_적은_경로의_조각도_적힌_이름_그대로_묻는다()
    {
        const string volume = @"\\?\Volume{00000000-0000-0000-0000-000000000025}\";
        NetworkLinkGuard.VolumeRoot = _ => @"C:\m\";
        var asked = new List<string>();
        Assert.Null(NetworkLinkGuard.NetworkTarget(volume + @"L \f", p => { asked.Add(p); return null; }));
        Assert.Equal(new[] { @"\\?\C:\m", @"\\?\C:\m\L ", @"\\?\C:\m\L \f" }, asked);
    }

    // ----- i-03 -----

    [Fact]
    public void i03_취소된_업로드는_첫_항목을_보기_전에_멈춘다()
    {
        // 취소를 보지 않으면 "로컬 경로가 없습니다" 가 된다
        Assert.ThrowsAny<OperationCanceledException>(() =>
            Call(typeof(MainWindow), "ScanUploadLocals", new[] { Path.Combine(_dir, "none") }, Array.Empty<string>(), new CancellationToken(canceled: true)));
    }
}

/// <summary>루프25 path25: sudo 의 만료 안내 — PAM 설정 문제일 수 있음 (f-01) · 고정 안내문 뒤의 틀린 비밀번호 (f-02) · 다시 연결하라는 말 (a-01) · 만료 문구 (i-03)</summary>
public sealed class Loop25SudoTests : IDisposable
{
    private const string Banner = "If your password has expired, call the help desk.\n";
    private const string Wrong = "Sorry, try again.\nsudo: no password was provided\nsudo: 1 incorrect password attempt";
    private const string Notice = "서버의 계정이나 비밀번호가 만료되었거나 서버의 sudo PAM 설정에 문제가 있어 sudo 를 쓸 수 없습니다. 터미널에서 비밀번호를 바꿨으면 다시 연결하세요. 그래도 안 되면 서버 관리자에게 문의하세요.";
    private readonly object _connection = new();
    private readonly SftpClient _client = new("127.0.0.1", "u", "p");
    private readonly List<string> _sent = [], _asked = [];

    public void Dispose() => _client.Dispose();

    private string? Open(string login, string? typed)
    {
        static string Tag(string c, string name) => c[c.IndexOf(name, StringComparison.Ordinal)..].Split('=')[0] + "=";
        var server = new SudoSftp.Server(_connection,
            c => c.Contains("NUBIS_SFTP_") ? (0, Tag(c, "NUBIS_SFTP_") + "/usr/lib/sftp-server", "")
                : c.Contains("NUBIS_HOME_") ? (0, Tag(c, "NUBIS_HOME_") + "/srv/deploy", "") : (1, "", "sudo: a password is required"),
            (_, pw) => { _sent.Add(pw); return pw == "right" ? (0, "", "") : (1, "", Banner + Wrong); }, (_, _) => _client);
        return SudoSftp.OpenOn(server, "deploy", login, null, reason => { _asked.Add(reason); return typed; }).Password;
    }

    [Fact]
    public void f02_만료_안내문이_늘_나오는_서버에서도_틀리면_다시_묻는다()
    {
        Assert.Equal("right", Open("login", typed: "right"));
        Assert.Equal(new[] { L.T("sudo 비밀번호가 틀렸습니다.") }, _asked);
        Assert.Equal(new[] { "login", "right" }, _sent);
    }

    [Theory]
    [InlineData(Banner + Wrong, true)]
    [InlineData(Banner + "sudo: Authentication failed, try again.", true)]   // sudo-rs
    // 예전 sudo 는 만료도 실패한 시도로 세어 같은 글을 붙인다 — sudo 가 직접 쓴 만료 글은 비밀번호를 확인한 뒤에만 나온다
    [InlineData("sudo: Account or password is expired, reset your password and try again\nsudo: unable to change expired password: Authentication token manipulation error\n" + Wrong, false)]
    [InlineData(Banner + "sudo: Account or password is expired, reset your password and try again", false)]
    [InlineData(Banner + "Sorry, try again.\nsudo: Account or password is expired, reset your password and try again", true)]
    [InlineData("sudo: Account expired or PAM config lacks an \"account\" section for sudo, contact your system administrator", false)]
    [InlineData("sudo: unable to change expired password: Authentication failure, try again", false)]
    [InlineData("Your password has expired. Change it and try again.", false)]
    [InlineData("계정이 만료되었습니다. 다시 시도하세요.", false)]
    [InlineData("비밀번호가 만료되었습니다. 다시 시도하세요.", false)]
    [InlineData("암호가 만료되었습니다. 다시 시도하세요.", false)]
    public void f02_i03_만료와_틀림을_가린다(string stderr, bool wrong)
    {
        Assert.Equal(wrong, SudoSftp.IsWrongPassword(stderr));
        Assert.Equal(!wrong, SudoSftp.IsExpired(stderr));
        Assert.Equal(wrong ? L.T("sudo 비밀번호가 틀렸습니다.") : L.T(Notice), SudoSftp.Explain(stderr));
    }
}
