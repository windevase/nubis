using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프22 misc22: 계정 잠금 안내는 표준 출력으로 온다 (f-01) · 잠긴 동안 자동으로 되풀이해 보내지 않는다 (j-03)</summary>
public sealed class Loop22SudoTests : IDisposable
{
    // pam_faillock 의 안내(PAM_TEXT_INFO)는 tty 없는 sudo 가 표준 출력에, "try again" 은 표준 오류에 쓴다
    private const string Lock = "The account is locked due to 3 failed logins.\n(10 minutes left to unlock)\n";
    private const string Wrong = "Sorry, try again.\nsudo: no password was provided";
    private readonly object _connection = new();
    private readonly SftpClient _client = new("127.0.0.1", "u", "p");
    private readonly List<string> _sent = [], _asked = [];
    private (string Output, string Error)? _locked;

    public void Dispose() => _client.Dispose();

    private string? Open(string login, string? cached = null, string? typed = null)
    {
        static string Tag(string c, string name) => c[c.IndexOf(name, StringComparison.Ordinal)..].Split('=')[0] + "=";
        var server = new SudoSftp.Server(_connection,
            c => c.Contains("NUBIS_SFTP_") ? (0, Tag(c, "NUBIS_SFTP_") + "/usr/lib/sftp-server", "")
                : c.Contains("NUBIS_HOME_") ? (0, Tag(c, "NUBIS_HOME_") + "/srv/deploy", "") : (1, "", "sudo: a password is required"),
            (_, pw) =>
            {
                _sent.Add(pw);
                return _locked is { } l ? (1, l.Output, l.Error) : pw == "right" ? (0, "", "") : (1, "", Wrong);
            }, (_, _) => _client);
        return SudoSftp.OpenOn(server, "deploy", login, cached, reason => { _asked.Add(reason); return typed; }).Password;
    }

    private string Fails(string login, string? cached = null, string? typed = null) => Assert.Throws<SudoSftp.SudoException>(() => { Open(login, cached, typed); }).Message;

    [Theory]
    [InlineData(Lock, Wrong)]
    [InlineData("Account temporary locked (580 seconds left)\n", Wrong)]   // pam_tally2
    [InlineData("Account locked due to 4 failed logins\n", "sudo: PAM authentication error: Permission denied")]
    [InlineData("", Lock + Wrong)]
    [InlineData("", "Your account has been locked. Please contact your System administrator\n" + Wrong)]   // Samba pam_winbind (루프23 f-01)
    [InlineData("", "Your account is currently locked out\n" + Wrong)]
    public void 잠긴_동안에는_한_번만_보내고_풀린_뒤_직접_입력하면_보낸다(string output, string error)
    {
        _locked = (output, error);
        Assert.Contains("잠가", Fails("right", "other"));
        Assert.Equal(new[] { "other" }, _sent);   // 다른 후보로 넘어가지 않는다
        Assert.Contains("잠가", Fails("right"));
        for (var i = 0; i < 3; i++) Assert.Contains("취소", Fails("right", "other"));   // 누가 다시 불러도 자동으로는 보내지 않는다
        Assert.Equal(new[] { "other", "right" }, _sent);
        Assert.All(_asked, a => Assert.Equal("", a));   // 틀렸다고 하지 않는다

        Assert.Contains("잠가", Fails("", typed: "right"));
        _locked = null;
        Assert.Equal("right", Open("right", typed: "right"));
        Assert.Equal("right", Open("right"));   // 통과한 뒤로는 자동으로도
        Assert.Equal(5, _sent.Count);
    }

    [Fact]
    public void 통과한_적_있는_비밀번호는_잠겼다_풀리면_자동으로_다시_쓴다()
    {
        Open("right");
        _locked = (Lock, Wrong);
        Assert.Contains("잠가", Fails("", "right"));
        _locked = null;
        Assert.Equal("right", Open("", "right"));
        Assert.Empty(_asked);
    }

    [Fact]
    public void 잠금과_상관없는_실패와_안내는_전과_같다()
    {
        _locked = ("Your account will be locked after 3 failed logins\n", Wrong);
        Assert.Contains("틀렸습니다", Fails("bad", typed: "bad"));
        Assert.Single(_sent);
        Assert.Contains("sudo 권한이 없습니다", SudoSftp.Explain("kk is not in the sudoers file.", Lock));
    }
}

/// <summary>루프22 misc22: sftp_upload 의 네트워크 링크 (g-01 · b-01) · 경로 정리의 호출 지점 (i-01) · 링크 한도 (i-02). 접속은 하지 않는다 — 실제 로컬 폴더를 네트워크로 가는 링크인 척 바꿔 끼운다</summary>
[Collection("settings")]
public sealed class Loop22PathTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "loop22-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _share = $@"\\nubis-{Guid.NewGuid():N}.invalid\s";
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;

    public Loop22PathTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Link(string path, string target) =>
        NetworkLinkGuard.ReadLink = p => p.Equals(path, StringComparison.OrdinalIgnoreCase) ? target.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + target[2..] : target : _readLink(p);

    private string Put(string relative)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    // ----- g-01 · b-01 -----

    private static void Scan(string local, params string[] approved)
    {
        var scan = typeof(MainWindow).GetMethod("ScanUploadLocals", BindingFlags.Static | BindingFlags.NonPublic)!;
        var args = scan.GetParameters().Length == 2 ? new object[] { new[] { local }, CancellationToken.None } : new object[] { new[] { local }, approved, CancellationToken.None };
        try { scan.Invoke(null, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    [Theory]
    [InlineData(@"link\f.txt")]
    [InlineData(@"link\sub")]
    [InlineData("link")]
    public void g01_네트워크로_가는_링크_아래는_승인_없이_열지_않는다(string relative)
    {
        Put(@"link\f.txt");
        Put(@"link\sub\g.txt");
        var local = Path.Combine(_dir, relative);
        Scan(local);   // 링크가 아닐 때
        Link(Path.Combine(_dir, "link"), _share);
        Assert.Contains(_share, Assert.Throws<McpToolException>(() => Scan(local)).Message);
        Assert.Contains(_share, Assert.Throws<McpToolException>(() => Scan(local, @"\\other\s", _share + "x")).Message);
        Scan(local, _share + relative["link".Length..]);   // 승인한 경로
    }

    [Fact]
    public void g01_승인_창에_보일_실제_네트워크_경로를_열지_않고_구한다()
    {
        var f = Put(@"link\f.txt");
        Assert.Null(McpSftpRules.UploadNetworkTarget(f));
        Link(Path.Combine(_dir, "link"), _share);
        Assert.Equal(_share + @"\f.txt", McpSftpRules.UploadNetworkTarget(f));
        Assert.Equal(_share + @"\a~b", McpSftpRules.UploadNetworkTarget(Path.Combine(_dir, "link", "a~b").Replace('\\', '/')));
        Assert.Equal(_share + @"\a~b", McpSftpRules.UploadNetworkTarget(_share.Replace('\\', '/') + "/x/../a~b"));
        Assert.Null(McpSftpRules.UploadNetworkTarget(@"link\f.txt"));   // 상대 경로는 따로 거부한다
        Assert.Null(McpSftpRules.UploadNetworkTarget("C:\\a\0"));

        Link(Path.Combine(_dir, "link"), ReparsePoint.Unknown(Path.Combine(_dir, "link")));
        Assert.True(NetworkLinkGuard.IsDevice(McpSftpRules.UploadNetworkTarget(f)!));
    }

    [Fact]
    public void g01_승인_뒤_파일을_열기_직전에도_다시_본다()
    {
        // 승인 창과 실제 서버가 있어야 불리는 코드라 소스로 본다
        if (TestEnvironment.Source("Claude", "MainWindow.McpSftpUpload.cs") is not { } source) return;
        Assert.DoesNotContain("OpenUploadFile(", source);   // 두 번 여는 곳 모두 다시 보는 도우미로 (Loop23UploadTests)
        Assert.Equal(3, source.Split("OpenApprovedUpload(localFile, approvedNetworks)").Length);
        Assert.Contains("UnapprovedNetworkReason(t.Local, approvedNetworks) ??", source);
    }

    // ----- i-01 -----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetShortPathNameW(string path, StringBuilder shortPath, int size);

    /// <summary>실제 폴더 LongFolderName 의 짧은 이름 (8.3 이름을 만들지 않는 드라이브면 null). 경로에서 이것이 긴 이름으로 바뀌면 디스크(네트워크)를 본 것이다</summary>
    private string? ShortName()
    {
        var full = Directory.CreateDirectory(Path.Combine(_dir, "LongFolderName")).FullName;
        var buffer = new StringBuilder(1024);
        var name = GetShortPathNameW(full, buffer, buffer.Capacity) > 0 ? Path.GetFileName(buffer.ToString()) : "";
        if (name.Contains('~')) return name;
        TestEnvironment.CannotRun("8.3 짧은 이름을 만들지 않는 드라이브");
        return null;
    }

    [Fact]
    public void i01_가져오기_검사는_네트워크_모양의_경로를_글자로만_비교한다()
    {
        if (ShortName() is not { } name) return;
        // \\.\C:\ 는 글자로는 UNC 와 같은 모양이지만 이 PC 를 연다 — 접속 없이 짧은 이름이 풀리는지 볼 수 있다
        var check = ImportPathGuard.ForBase($@"\\.\{_dir}\LongFolderName");
        // 글자 비교에서 막힌 이유여야 한다 (여는 단계까지 가면 "네트워크 경로로 이어지는 링크" 가 된다)
        Assert.Equal(L.T("네트워크·장치 경로는 따라 읽지 않습니다."), check($@"\\.\{_dir}\{name}\x"));
    }

    [Fact]
    public void i01_exec_명령은_링크인지_보기_전에_짧은_이름을_풀지_않는다()
    {
        if (ShortName() is not { } name) return;
        var link = Path.Combine(_dir, name, "link");
        var seen = new List<string>();
        NetworkLinkGuard.ReadLink = p => { seen.Add(p); return p.Equals(link, StringComparison.OrdinalIgnoreCase) ? @"\??\UNC\" + _share[2..] : null; };
        Assert.False(Kubectl.CommandExists(Path.Combine(link, "plugin.exe")));
        Assert.Equal(link, seen.Last());
        Assert.DoesNotContain(seen, p => p.Contains("LongFolderName", StringComparison.OrdinalIgnoreCase));
    }

    // ----- i-02 -----

    [Fact]
    public void i02_Windows_의_한도보다_긴_링크_사슬도_끝까지_보고_끝나지_않는_것은_멈춘다()
    {
        // C:\l0 → C:\l1 → … → 공유
        string? Chain(string p) => p.StartsWith(@"C:\l", StringComparison.Ordinal) && int.TryParse(p[4..], out var n) ? n < 200 ? $@"\??\C:\l{n + 1}" : @"\??\UNC\srv\s" : null;
        Assert.Equal(@"\\srv\s\f", NetworkLinkGuard.NetworkTarget(@"C:\l0\f", Chain));

        var asked = 0;
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\l0", p => { Assert.True(++asked < 100_000, "멈추지 않음"); return $@"\??\C:\l{asked}"; }));
    }
}
