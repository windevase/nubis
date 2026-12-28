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
/// 루프24 path24: 경로 가운데의 끝 공백 · 점 두 개 이름은 Windows 가 그대로 지나간다 — 조각을 잘라 물을 때 옆의 다른 항목을 보면 안 된다 (b-01 · b-02 = g-01),
/// sftp_upload 검사의 취소 (c-02) · 첫 네트워크 검사 (i-03). 네트워크 링크의 대상은 닿지 않는 주소(192.0.2.0/24)이고, 고친 코드는 접속하지 않는다
/// </summary>
[Collection("settings")]
public sealed class Loop24PathTests : IDisposable
{
    private const string Share = @"\\192.0.2.77\s";
    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "loop24-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;

    public Loop24PathTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        try { Directory.Delete(@"\\?\" + _dir, recursive: true); } catch { }   // 링크는 따라가지 않고 링크만 지운다
    }

    /// <summary>이름을 적은 그대로 만든다 (끝 점 · 공백 포함). 돌려주는 경로에는 접두어가 없다</summary>
    private string Put(string relative, string text = "x")
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(@"\\?\" + path[..path.LastIndexOf('\\')]);
        File.WriteAllText(@"\\?\" + path, text);
        return path;
    }

    private bool Symlink(string name)
    {
        try { Directory.CreateSymbolicLink(@"\\?\" + Path.Combine(_dir, name), Share); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 권한이 없음"); return false; }
    }

    // ----- b-01 -----

    [Theory]
    [InlineData("L ")]
    [InlineData("N..")]
    public void b01_가운데의_끝_공백_점_이름이_네트워크_링크면_접속하지_않고_안다(string name)
    {
        if (!Symlink(name)) return;
        var f = Path.Combine(_dir, name) + @"\f.txt";
        Assert.Equal(Share + @"\f.txt", McpSftpRules.UploadNetworkTarget(f));
        Assert.Equal(Share + @"\f.txt", NetworkLinkGuard.NetworkTarget(@"\\.\" + f));
        Assert.Contains("승인받지 않은", Assert.Throws<McpToolException>(() => McpSftpRules.OpenApprovedUpload(f, [])).Message);
        Assert.Equal(Share + @"\f.txt", McpHelpers.FinalPath(f));
        Assert.Equal(Share + @"\f.txt", ClaudeWorkFolder.RealPath(f));

        Put("config", $"Include \"{name}/x\"\nHost a\n  HostName 10.0.0.1\n");
        Assert.Contains(SshConfigImport.ParseFile(Path.Combine(_dir, "config")).Warnings, w => w.Contains(L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다.")));

        var plan = SftpPanel.PlanUpload([f], "/r", CancellationToken.None);
        Assert.Empty(plan.Files);
        Assert.Equal(1, plan.Skipped);
    }

    [Fact]
    public void b01_조각은_적힌_이름_그대로_묻는다()
    {
        var asked = new List<string>();
        string? Links(string p)
        {
            asked.Add(p);
            return p switch { @"\\?\C:\x\L \r" => ".", @"\\?\C:\x\L \s" => @"\??\UNC\srv\s", _ => null };
        }
        Assert.Equal(@"\\srv\s\f", NetworkLinkGuard.NetworkTarget(@"C:\x\L \r\s\f", Links));   // 상대 링크의 기준 폴더도 끝 공백을 잃지 않는다
        Assert.Equal(new[] { @"\\?\C:\x", @"\\?\C:\x\L ", @"\\?\C:\x\L \r", @"\\?\C:\x", @"\\?\C:\x\L ", @"\\?\C:\x\L \s" }, asked);

        asked.Clear();
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\x\M.\y ", Links));   // Windows 가 떼는 것은 떼고
        Assert.Equal(new[] { @"C:\x", @"C:\x\M", @"C:\x\M\y" }, asked);
    }

    [Fact]
    public void b01_옆에_있는_링크를_대신_보지_않는다()
    {
        var f = Put(@"L \f.txt");
        Directory.CreateDirectory(Path.Combine(_dir, "L"));
        var link = Path.Combine(_dir, "L");
        NetworkLinkGuard.ReadLink = p => Path.GetFullPath(p).Equals(link, StringComparison.OrdinalIgnoreCase) ? @"\??\UNC\192.0.2.77\s" : _readLink(p);
        Assert.Null(McpSftpRules.UploadNetworkTarget(f));
        Assert.Equal(Share + @"\f.txt", McpSftpRules.UploadNetworkTarget(link + @"\f.txt"));
        Assert.Equal(@"\\?\" + _dir + @"\L ", ClaudeGuard.ExistingParent(_dir + @"\L \none\x", out var below));
        Assert.Equal(@"none\x", below);
    }

    [Fact]
    public void b01_상위_폴더의_권한도_끝_공백까지_같은_폴더에서_읽는다()
    {
        var f = Put(@"p \f.txt");
        Directory.CreateDirectory(Path.Combine(_dir, "p"));
        Assert.Empty(DataDirGuard.OpenPaths(f));
        var info = new DirectoryInfo(@"\\?\" + _dir + @"\p ");
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.CreateFiles, AccessControlType.Allow));
        info.SetAccessControl(acl);
        Assert.Equal(new[] { info.FullName }, DataDirGuard.OpenPaths(f));
    }

    // ----- b-02 = g-01 -----

    [Theory]
    [InlineData("p ")]
    [InlineData("r..")]
    public void b02_상위_폴더_이름이_공백으로_끝나도_안의_파일과_폴더를_올린다(string parent)
    {
        Put(@"p\f.txt", "옆의 다른 파일");
        Put(@"r\f.txt", "옆의 다른 파일");
        var f = Put($@"{parent}\f.txt", "AB");
        Put($@"{parent}\sub\g.txt", "CDE");
        var plan = SftpPanel.PlanUpload([f, Path.Combine(_dir, parent) + @"\sub"], "/r", CancellationToken.None);
        Assert.Equal(new[] { ("/r/f.txt", 2L), ("/r/sub/g.txt", 3L) }, plan.Files.Select(x => (x.Remote, x.Size)));
        Assert.Equal(0, plan.Skipped);
        using var s = new StreamReader(SftpPanel.OpenLocalForUpload(plan.Files[0].Local));
        Assert.Equal("AB", s.ReadToEnd());
    }

    [Theory]
    [InlineData(@"e.\x.txt")]   // 가운데에서도 점 하나는 떨어진다
    [InlineData(@"d ")]
    [InlineData(@"d \")]
    [InlineData(@"p \f.")]
    public void b02_다른_것을_열게_되는_경로는_계속_건너뛴다(string relative)
    {
        foreach (var name in new[] { @"e\x.txt", @"e.\x.txt", @"d\y", @"d \y", @"p \f", @"p \f." }) Put(name);
        var plan = SftpPanel.PlanUpload([Path.Combine(_dir, relative)], "/r", CancellationToken.None);
        Assert.Empty(plan.Files);
        Assert.Equal(1, plan.Skipped);
    }

    // ----- c-02 · i-03 -----

    private static void McpScan(string local, CancellationToken ct = default)
    {
        try { typeof(MainWindow).GetMethod("ScanUploadLocals", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new[] { local }, Array.Empty<string>(), ct]); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    [Fact]
    public void c02_파일마다_하는_검사도_취소하면_멈춘다()
    {
        for (var i = 0; i < 5; i++) Put($@"up\f{i}.txt");
        using var cancel = new CancellationTokenSource();
        var seen = new HashSet<string>();
        NetworkLinkGuard.ReadLink = p =>
        {
            if (p.EndsWith(".txt", StringComparison.Ordinal)) { seen.Add(p); cancel.Cancel(); }
            return _readLink(p);
        };
        Assert.ThrowsAny<OperationCanceledException>(() => McpScan(Path.Combine(_dir, "up"), cancel.Token));
        Assert.Single(seen);
    }

    [Fact]
    public void i03_네트워크로_가는지는_있는지_묻기_전에_본다()
    {
        // 있는지 먼저 물으면(= 접속하면) "로컬 경로가 없습니다" 가 된다
        var link = Path.Combine(_dir, "gone");
        NetworkLinkGuard.ReadLink = p => p.Equals(link, StringComparison.OrdinalIgnoreCase) ? @"\??\UNC\192.0.2.77\s" : _readLink(p);
        Assert.Contains("승인받지 않은 네트워크", Assert.Throws<McpToolException>(() => McpScan(link)).Message);
    }
}

/// <summary>루프24 path24: sudo 의 만료 안내에도 "try again" 이 있다 — 맞는 비밀번호를 틀린 것으로 굳히지 않는다 (f-01)</summary>
public sealed class Loop24SudoTests : IDisposable
{
    private const string Expired = "sudo: Account or password is expired, reset your password and try again\nsudo: unable to change expired password: Authentication token manipulation error";
    private readonly object _connection = new();
    private readonly SftpClient _client = new("127.0.0.1", "u", "p");
    private readonly List<string> _sent = [], _asked = [];
    private string? _error = Expired;

    public void Dispose() => _client.Dispose();

    private string? Open(string login, string? typed = null)
    {
        static string Tag(string c, string name) => c[c.IndexOf(name, StringComparison.Ordinal)..].Split('=')[0] + "=";
        var server = new SudoSftp.Server(_connection,
            c => c.Contains("NUBIS_SFTP_") ? (0, Tag(c, "NUBIS_SFTP_") + "/usr/lib/sftp-server", "")
                : c.Contains("NUBIS_HOME_") ? (0, Tag(c, "NUBIS_HOME_") + "/srv/deploy", "") : (1, "", "sudo: a password is required"),
            (_, pw) => { _sent.Add(pw); return _error is { } e ? (1, "", e) : (0, "", ""); }, (_, _) => _client);
        return SudoSftp.OpenOn(server, "deploy", login, null, reason => { _asked.Add(reason); return typed; }).Password;
    }

    [Fact]
    public void f01_만료되면_알리고_푼_뒤에는_같은_비밀번호를_다시_받는다()
    {
        Assert.Contains(L.T("서버의 계정이나 비밀번호가 만료되었거나 서버의 sudo PAM 설정에 문제가 있어 sudo 를 쓸 수 없습니다. 터미널에서 비밀번호를 바꿨으면 다시 연결하세요. 그래도 안 되면 서버 관리자에게 문의하세요."),
            Assert.Throws<SudoSftp.SudoException>(() => { Open("right"); }).Message);
        Assert.Empty(_asked);   // 틀렸다며 다시 묻지 않는다
        Assert.Throws<SudoSftp.SudoException>(() => { Open("right"); });
        Assert.Equal(new[] { "right" }, _sent);   // 자동으로는 되풀이하지 않는다
        Assert.Equal(new[] { "" }, _asked);

        _error = null;
        Assert.Equal("right", Open("right", typed: "right"));
        Assert.Equal(2, _sent.Count);
    }

    [Theory]
    [InlineData(Expired, false)]
    [InlineData("sudo: Password expired, contact your system administrator", false)]
    [InlineData("Sorry, try again.\nsudo: Account or password is expired, reset your password and try again", true)]   // 틀렸다는 글이 먼저
    [InlineData("Warning: your password will expire in 3 days\nSorry, try again.", true)]
    public void f01_만료_안내는_틀린_비밀번호가_아니다(string stderr, bool wrong)
    {
        Assert.Equal(wrong, SudoSftp.IsWrongPassword(stderr));
        Assert.Equal(!wrong, SudoSftp.Explain(stderr).Contains(L.T("서버의 계정이나 비밀번호가 만료되었거나 서버의 sudo PAM 설정에 문제가 있어 sudo 를 쓸 수 없습니다. 터미널에서 비밀번호를 바꿨으면 다시 연결하세요. 그래도 안 되면 서버 관리자에게 문의하세요.")));
    }
}
