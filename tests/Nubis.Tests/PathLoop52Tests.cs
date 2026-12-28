using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프27 path27: 드라이브 루트로 가는 정션 + 스트림 표기 (b-01 = c-01), 한 글자 이름의 스트림으로 가는 상대 링크 (b-02), kubectl 파일 인자의 와일드카드 · URL 흉내 (c-02),
/// 비밀번호를 보내기 전의 sudo -n 실패 (f-01 · f-02). 네트워크 링크는 바꿔 끼운 것이거나 192.0.2.x 로 가며, 검사 함수의 반환값만 본다
/// </summary>
[Collection("settings")]
public sealed class PathLoop52Tests : IDisposable
{
    private const string Share = @"\\192.0.2.127\s", NtShare = @"\??\UNC\192.0.2.127\s";

    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "path27-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;

    public PathLoop52Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Plain(string p) => p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p;

    /// <summary>links 에 적은 경로만 링크다 (전체 경로를 글자 그대로 견준다)</summary>
    private static Func<string, string?> Links(params (string Path, string Target)[] links) =>
        p => links.FirstOrDefault(l => l.Path.Equals(Plain(p), StringComparison.OrdinalIgnoreCase)).Target;

    // ----- b-01 = c-01 -----

    [Theory]
    [InlineData(@"C:\d\J\a\L\x.exe")]
    [InlineData(@"C:\d\J::$INDEX_ALLOCATION\a\L\x.exe")]
    [InlineData(@"C:\d\J:$I30:$INDEX_ALLOCATION\a\L\x.exe")]
    [InlineData(@"\\?\C:\d\J::$INDEX_ALLOCATION\a\L\x.exe")]
    [InlineData(@"C:\d\J::$INDEX_ALLOCATION\a\L::$INDEX_ALLOCATION\x.exe")]
    [InlineData(@"C:\d\J::$INDEX_ALLOCATION\d\J::$INDEX_ALLOCATION\a\L\x.exe")]
    public void b01_드라이브_루트로_가는_정션을_스트림_표기로_지나도_뒤의_링크를_본다(string path)
    {
        foreach (var root in new[] { @"\??\C:\", @"\??\C:" + @"\\" })
            Assert.Equal(Share + @"\x.exe", NetworkLinkGuard.NetworkTarget(path, Links((@"C:\d\J", root), (@"C:\a\L", NtShare))));
        Assert.Null(NetworkLinkGuard.NetworkTarget(path, Links((@"C:\d\J", @"\??\C:\"))));
    }

    [Fact]
    public void b01_링크를_푼_경로는_드라이브_절대_경로다()
    {
        foreach (var path in new[] { @"C:\d\J:x", @"C:\d\J::$INDEX_ALLOCATION\a" })
        {
            var seen = new System.Collections.Generic.List<string>();
            NetworkLinkGuard.NetworkTarget(path, Links((@"C:\d\J", @"\??\C:\")), enter: p => { seen.Add(p); return true; });
            Assert.Equal(path.EndsWith('a') ? @"C:\a" : @"C:\", seen[^1]);
        }
    }

    [Fact]
    public void b01_정션을_스트림_표기로_지난_뒤의_상대_링크도_제자리에서_푼다()
    {
        // 상대 링크는 정션을 거쳐 적은 경로(C:\d\J\a)가 기준이다
        var links = Links((@"C:\d\J", @"\??\C:\"), (@"C:\a\R", @"..\..\N"), (@"C:\d\N", NtShare));
        var symlink = NetworkLinkGuard.IsSymlink;
        try
        {
            NetworkLinkGuard.IsSymlink = _ => false;
            Assert.StartsWith(Share, NetworkLinkGuard.NetworkTarget(@"C:\d\J::$INDEX_ALLOCATION\a\R\f", links));
        }
        finally { NetworkLinkGuard.IsSymlink = symlink; }
    }

    [Fact]
    public void b01_플러그인_확인은_스트림_표기를_열지_않는다()
    {
        var exe = Path.Combine(_dir, "plug.exe");
        File.WriteAllText(exe, "x");
        Assert.True(Kubectl.CommandExists(exe));
        Assert.True(Kubectl.CommandExists(exe[..^4]));
        foreach (var command in new[] { exe + "::$DATA", Path.GetDirectoryName(exe) + @"::$INDEX_ALLOCATION\plug.exe", Path.GetDirectoryName(exe) + @":$I30:$INDEX_ALLOCATION\plug" })
            Assert.False(Kubectl.CommandExists(command), command);
    }

    [Fact]
    public void b01_실제_정션과_링크도_알아낸다()
    {
        var (junction, link) = (Path.Combine(_dir, "J"), Path.Combine(_dir, "L"));
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{Path.GetPathRoot(_dir)}\"") { CreateNoWindow = true, UseShellExecute = false };
        using (var p = System.Diagnostics.Process.Start(psi)!) p.WaitForExit();
        if (!Directory.Exists(junction)) { TestEnvironment.CannotRun("정션을 만들 수 없음"); return; }
        try
        {
            try { Directory.CreateSymbolicLink(link, Share); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TestEnvironment.CannotRun("심볼릭 링크를 만들 권한이 없음"); return; }
            foreach (var stream in new[] { "", "::$INDEX_ALLOCATION", ":$I30:$INDEX_ALLOCATION" })
                Assert.Equal(Share + @"\x.exe", NetworkLinkGuard.NetworkTarget(junction + stream + @"\" + link[3..] + @"\x.exe"));
        }
        finally { Directory.Delete(junction); }   // 정션만 지운다
    }

    // ----- b-02 -----

    [Theory]
    [InlineData("T:x", "")]
    [InlineData("T::$DATA", "")]
    [InlineData(@"T::$INDEX_ALLOCATION", @"\f")]
    [InlineData(@"T::$INDEX_ALLOCATION\g", "")]
    [InlineData("T:x ", "")]
    [InlineData(@".\T:x", "")]
    public void b02_상대_링크의_한_글자_이름은_드라이브가_아니다(string target, string rest)
    {
        foreach (var dir in new[] { @"C:\d", @"C:\d " })   // 끝 공백인 폴더는 \\?\ 로 묻는다
        {
            Assert.StartsWith(Share, NetworkLinkGuard.NetworkTarget(dir + @"\A" + rest, Links((dir + @"\A", target), (dir + @"\T", NtShare))));
            Assert.Null(NetworkLinkGuard.NetworkTarget(dir + @"\A" + rest, Links((dir + @"\A", target))));
        }
    }

    [Theory]
    [InlineData(@"\??\C:\e")]
    [InlineData(@"C:\e")]
    [InlineData("C:/e")]
    public void b02_절대_대상은_그대로_드라이브_경로다(string target)
    {
        var seen = "";
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\d\A\f", Links((@"C:\d\A", target)), enter: p => { seen = p; return true; }));
        Assert.Equal(@"C:\e\f", seen);
    }

    [Fact]
    public void b02_가져오기와_kubeconfig_검사도_막는다()
    {
        var a = Path.Combine(_dir, "A");
        File.WriteAllText(a, "x");
        NetworkLinkGuard.ReadLink = Links((a, "T:x"), (Path.Combine(_dir, "T"), NtShare));
        Assert.NotNull(ImportPathGuard.ForBase(_dir)(a));
        Assert.StartsWith(Share, McpHelpers.FinalPath(a));
        Assert.False(Kubectl.CommandExists(a));
    }

    // ----- c-02 -----

    [Theory]
    [InlineData(@".[k]ube\config")]
    [InlineData(@".kub[a-z]\config")]
    [InlineData(".[a]ws/credentials")]
    [InlineData(@".kub*\config")]
    [InlineData(@".kub?\config")]
    [InlineData("HTTP://127.0.0.1/../../.kube/config")]   // kubectl 은 소문자만 URL 로 본다
    public void c02_kubectl_이_펼치거나_파일로_여는_표기는_받지_않는다(string path)
    {
        foreach (var file in new[] { path, "a.yaml," + path })
        {
            foreach (var args in new string[][] { ["-f", file], ["-f" + file], ["-f=" + file], ["-Rf", file], ["--filename", file], ["--filename=" + file] })
                Assert.NotNull(KubectlArgs.Validate(["label", "--local", "a=b", "-o", "yaml", .. args]));
        }
        Assert.NotNull(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file=" + path]));
        Assert.NotNull(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file", path]));
    }

    [Theory]
    [InlineData("http://127.0.0.1/../../.kube/config")]
    [InlineData("x,/../.kube/config")]
    public void c02_patch_file_은_URL_도_목록도_아니다(string path) =>
        Assert.NotNull(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file=" + path]));

    [Fact]
    public void c02_보통_파일과_URL_은_그대로_받는다()
    {
        foreach (var file in new[] { "deploy.yaml", "a.yaml,b.yaml", Path.Combine(_dir, "a (1).yaml"), "https://example.com/a.yaml?x=[1]", "-" })
            Assert.Null(KubectlArgs.Validate(["apply", "-f", file]));
        Assert.Null(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file", "p.yaml"]));
        Assert.Null(KubectlArgs.Validate(["get", "pods", "-o", "jsonpath={.items[*].metadata.name}"]));
    }

    // ----- f-01 · f-02 -----

    /// <summary>sudo -n 이 probe 로 실패하는 서버. 돌려주는 것은 (오류, 비밀번호를 보낸 횟수, 물은 횟수)</summary>
    private static (string Error, int Sent, int Asked) Open(string probe, string check)
    {
        var (sent, asked) = (0, 0);
        var server = new SudoSftp.Server(new object(),
            c => c.Contains("sudo -n") ? (1, "", probe) : (0, "\n" + System.Text.RegularExpressions.Regex.Match(c, "NUBIS_[A-Z]+_[0-9A-F]+=").Value + "/usr/lib/sftp-server\n", ""),
            (_, _) => { sent++; return (1, "", check); },
            (_, _) => throw new InvalidOperationException());
        var error = Assert.Throws<SudoSftp.SudoException>(() => SudoSftp.OpenOn(server, "deploy", "login", null, _ => { asked++; return null; })).Message;
        return (error, sent, asked);
    }

    private const string OneTry = "sudo: maximum 1 incorrect authentication attempts";

    [Fact]
    public void f01_비밀번호를_보내기_전의_실패는_틀렸다고_하지_않는다()
    {
        var (error, sent, asked) = Open(OneTry, "");
        Assert.Contains(OneTry, error);
        Assert.Equal((0, 0), (sent, asked));
        // 보낸 뒤의 같은 글은 틀린 비밀번호다
        Assert.Equal(L.T("sudo 비밀번호가 틀렸습니다."), SudoSftp.Explain(OneTry));
        Assert.Equal((1, 1), Open("sudo: interactive authentication is required", OneTry) is var r ? (r.Sent, r.Asked) : default);
    }

    [Fact]
    public void f02_sudo_rs_의_다른_글도_비밀번호가_필요한_것으로_본다()
    {
        Assert.True(SudoSftp.NeedsPassword("sudo: Interaction is required"));
        Assert.Equal((1, 1), Open("sudo: Interaction is required", OneTry) is var r ? (r.Sent, r.Asked) : default);
    }
}
