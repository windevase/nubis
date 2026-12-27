using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프23 misc23: 끝 점 · 공백 이름을 열면 Windows 가 옆의 다른 항목(링크)을 연다 (b-01 · b-02) · 업로드가 파일을 다시 열 때의 네트워크 재검사 (b-03 = g-01)</summary>
[Collection("settings")]
public sealed class Loop23UploadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "loop23-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;
    private string Up => Path.Combine(_dir, "up");

    public Loop23UploadTests() => Directory.CreateDirectory(Up);

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        try { Directory.Delete(@"\\?\" + _dir, recursive: true); } catch { }   // 정션은 따라가지 않고 링크만 지운다
    }

    /// <summary>이름을 적은 그대로 만든다 (끝 점 · 공백 포함)</summary>
    private string Put(string relative, string text = "x")
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(@"\\?\" + path[..path.LastIndexOf('\\')]);
        File.WriteAllText(@"\\?\" + path, text);
        return path;
    }

    private bool Junction(string link, string target)
    {
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) return true;
        TestEnvironment.CannotRun("정션을 만들 수 없음");
        return false;
    }

    private static List<string> McpScan(string local)
    {
        var scan = typeof(MainWindow).GetMethod("ScanUploadLocals", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            var top = ((System.Collections.IEnumerable)scan.Invoke(null, [new[] { local }, Array.Empty<string>(), CancellationToken.None])!).Cast<object>().Single();
            return ((List<(string Path, long Size)>)top.GetType().GetProperty("Files")!.GetValue(top)!).Select(f => f.Path).ToList();
        }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    [Theory]
    [InlineData("d.")]
    [InlineData("d ")]
    public void b01_끝_점_폴더_옆의_링크로_밖의_파일을_올리지_않는다(string odd)
    {
        Put(@"outside\private.txt", "밖");
        Put(@"up\ok.txt");
        Put($@"up\{odd}\inner.txt");
        if (!Junction(Path.Combine(Up, "d"), Path.Combine(_dir, "outside"))) return;

        var plan = SftpPanel.PlanUpload([Up], "/r", CancellationToken.None);
        Assert.Equal(new[] { "/r/up/ok.txt" }, plan.Files.Select(f => f.Remote));
        Assert.Equal(new[] { "/r/up" }, plan.Dirs);
        Assert.Equal(2, plan.Skipped);
        Assert.Equal(new[] { Path.Combine(Up, "ok.txt") }, McpScan(Up));
    }

    [Fact]
    public void b01_점을_뗀_이름의_파일이_대신_올라가지_않는다()
    {
        Put(@"up\f", "AAA");
        Put(@"up\f.", "BBBBB");
        var plan = SftpPanel.PlanUpload([Up], "/r", CancellationToken.None);
        Assert.Equal(("/r/up/f", 3L), plan.Files.Select(f => (f.Remote, f.Size)).Single());
        Assert.Equal(1, plan.Skipped);

        // 직접 고른 것도
        plan = SftpPanel.PlanUpload([Path.Combine(Up, "f."), Path.Combine(Up, "f")], "/r", CancellationToken.None);
        Assert.Equal("/r/f", plan.Files.Single().Remote);
        Assert.Equal(1, plan.Skipped);
    }

    [Fact]
    public void b02_열_수_없는_이름_하나가_전체를_실패시키지_않는다()
    {
        Put(@"up\evil.");
        Put(@"up\ok.txt");
        Assert.Equal(new[] { Path.Combine(Up, "ok.txt") }, McpScan(Up));
    }

    [Fact]
    public void b01_훑은_뒤_네트워크_링크로_바뀐_안쪽_폴더는_크기를_묻기_전에_거부한다()
    {
        Put(@"up\sub\a.txt");
        Assert.Single(McpScan(Up));
        var share = Fake(Path.Combine(Up, "sub"));
        Assert.Contains(share, Assert.Throws<McpToolException>(() => McpScan(Up)).Message);
    }

    [Fact]
    public void b03_파일을_열_때마다_승인하지_않은_네트워크인지_본다()
    {
        var f = Put(@"up\sub\a.txt", "내용");
        using (var s = new StreamReader(McpSftpRules.OpenApprovedUpload(f, []))) Assert.Equal("내용", s.ReadToEnd());
        var share = Fake(Path.Combine(Up, "sub"));
        Assert.Contains(share, Assert.Throws<McpToolException>(() => McpSftpRules.OpenApprovedUpload(f, [])).Message);
        Assert.Contains(share, Assert.Throws<McpToolException>(() => McpSftpRules.OpenApprovedUpload(f, [share + "x"])).Message);
        McpSftpRules.OpenApprovedUpload(f, [share]).Dispose();
    }

    /// <summary>실제 폴더를 네트워크로 가는 링크인 척 바꿔 끼운다 (접속 없음)</summary>
    private string Fake(string path)
    {
        var host = $"nubis-{Guid.NewGuid():N}.invalid";
        NetworkLinkGuard.ReadLink = p => p.Equals(path, StringComparison.OrdinalIgnoreCase) ? $@"\??\UNC\{host}\s" : _readLink(p);
        return $@"\\{host}\s";
    }

    // ----- 같은 모양의 다른 훑기 -----

    [Fact]
    public void b01_가져오기는_점을_뗀_이름의_파일을_대신_읽지_않는다()
    {
        Put(@"conf\a", "Host one\n  HostName 10.0.0.1\n");
        Put(@"conf\b.", "Host two\n  HostName 10.0.0.2\n");
        var read = new List<string>();
        SshConfigImport.Parse("Include conf/*\n", _dir, readFile: p => { read.Add(Path.GetFileName(p)); return File.ReadAllText(p); });
        Assert.Equal(new[] { "a" }, read);

        Put(@"conf\b", "Host three\n  HostName 10.0.0.3\n");
        read.Clear();
        SshConfigImport.Parse("Include conf/*\n", _dir, readFile: p => { read.Add(Path.GetFileName(p)); return File.ReadAllText(p); });
        Assert.Equal(new[] { "a", "b" }, read);

        Put(@"group_vars\web\v", "x: 1\n");
        Put(@"group_vars\web\v.", "x: 2\n");
        read.Clear();
        AnsibleInventoryImport.Parse("[web]\nh1 ansible_host=10.0.0.1\n", _dir, readFile: p => { read.Add(Path.GetFileName(p)); return File.ReadAllText(p); });
        Assert.Equal(new[] { "v" }, read);
    }

    [Fact]
    public void b01_끝_점_이름의_최근_파일도_정리_시각에_들어간다()
    {
        var f = Put(@"up\note.");
        var latest = (DateTime)typeof(SftpPanel).GetMethod("LatestFileWriteUtc", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [Up])!;
        Assert.Equal(File.GetLastWriteTimeUtc(@"\\?\" + f), latest);
    }
}
