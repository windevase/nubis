using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>8차 검수 SFTP 2 — 교체 업로드 기억 조건 · 두 번째 전송 감싸기 · 트리 삭제 재확인 · 로컬 훑기 한도 · MCP 문구</summary>
public class Audit8Sftp2Tests
{
    // ---- 1: 교체 실패 종류별 기억 ----

    [Fact]
    public void 서버가_posix_rename_을_못_한다는_실패만_연결에_기억한다()
    {
        Assert.True(SftpPanel.IsSwapUnsupportedError(new NotSupportedException("Posix rename extension is not supported")));
        Assert.True(SftpPanel.IsSwapUnsupportedError(new SshException("Operation unsupported")));
        Assert.True(SftpPanel.IsSwapUnsupportedError(new SshException("Unsupported operation")));
        // 그 파일만의 문제 · 일시 오류는 기억하지 않는다
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SftpPermissionDeniedException("denied")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SftpPathNotFoundException("gone")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SshException("Failure")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SshConnectionException("closed")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SshOperationTimeoutException("timeout")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new IOException("disk")));
    }

    [Fact]
    public void 기억은_연결_객체별이다()
    {
        var a = new object();
        var b = new object();
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(a));
        SftpPanel.MarkSwapReplaceUnsupported(a);
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(a));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(b));
    }

    // ---- 3: raw posix-rename ----

    [Fact]
    public void SSH_NET_에_PosixRename_리플렉션_대상이_있다() => Assert.True(SftpRaw.PosixRenameSupported);

    // ---- 4: 두 번째 전송 감싸기 ----

    private sealed class Probe
    {
        public int Opened, Uploaded, Removed;
        public Func<Task> Remove => () => { Removed++; return Task.CompletedTask; };
    }

    [Fact]
    public async Task 이미_취소됐으면_임시_파일을_지우고_원래_예외를_그대로_던진다()
    {
        var p = new Probe();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SftpPanel.OverwriteAfterFailedSwapAsync(() => { p.Opened++; return new MemoryStream(); }, _ => { p.Uploaded++; return Task.CompletedTask; }, p.Remove, "/t.tmp", cts.Token));
        Assert.Equal((0, 0, 1), (p.Opened, p.Uploaded, p.Removed));
    }

    [Fact]
    public async Task 다시_열기가_거부되면_감싸지_않고_임시_파일을_지운다()
    {
        var p = new Probe();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SftpPanel.OverwriteAfterFailedSwapAsync(() => throw new InvalidOperationException("로컬 파일이 바뀌었습니다"), _ => { p.Uploaded++; return Task.CompletedTask; }, p.Remove, "/t.tmp", default));
        Assert.Equal("로컬 파일이 바뀌었습니다", ex.Message);
        Assert.Equal((0, 1), (p.Uploaded, p.Removed));
    }

    [Fact]
    public async Task 전송을_시작한_뒤의_실패는_임시_파일을_남기고_원래_예외를_안에_담는다()
    {
        var p = new Probe();
        var inner = new IOException("끊김");
        var ex = await Assert.ThrowsAsync<SftpTempKeptException>(() =>
            SftpPanel.OverwriteAfterFailedSwapAsync(() => { p.Opened++; return new MemoryStream(); }, _ => throw inner, p.Remove, "/t.tmp", default));
        Assert.Same(inner, ex.InnerException);
        Assert.Equal("/t.tmp", ex.TempPath);
        Assert.Equal((1, 0), (p.Opened, p.Removed));

        // 전송 도중 취소도 원본이 일부 덮어써졌을 수 있다
        var cancel = new OperationCanceledException();
        var ex2 = await Assert.ThrowsAsync<SftpTempKeptException>(() =>
            SftpPanel.OverwriteAfterFailedSwapAsync(() => new MemoryStream(), _ => throw cancel, p.Remove, "/t.tmp", default));
        Assert.Same(cancel, ex2.InnerException);
    }

    [Fact]
    public async Task 두_번째_전송이_성공하면_임시_파일을_지운다()
    {
        var p = new Probe();
        await SftpPanel.OverwriteAfterFailedSwapAsync(() => new MemoryStream(), _ => { p.Uploaded++; return Task.CompletedTask; }, p.Remove, "/t.tmp", default);
        Assert.Equal((1, 1), (p.Uploaded, p.Removed));
    }

    // ---- 2: 트리 삭제 재확인 ----

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, true, false)]   // 없어짐
    [InlineData(true, true, true, false)]     // 링크로 바뀜
    [InlineData(true, false, false, false)]   // 파일로 바뀜
    [InlineData(true, true, false, false)]
    public void 링크가_아닌_폴더일_때만_계속_지운다(bool exists, bool isLink, bool isDir, bool expected) =>
        Assert.Equal(expected, SftpRaw.IsPlainDirectory(exists, isLink, isDir));

    [Fact]
    public void 폴더_다시_확인은_50개마다()
    {
        Assert.False(SftpRaw.RecheckDue(0));
        Assert.False(SftpRaw.RecheckDue(49));
        Assert.True(SftpRaw.RecheckDue(50));
        Assert.False(SftpRaw.RecheckDue(51));
        Assert.True(SftpRaw.RecheckDue(100));
    }

    [Fact]
    public void 목록_항목은_기대한_폴더_바로_아래여야_한다()
    {
        Assert.True(SftpRaw.ListingEntryMatches("/data/app", "/data/app/a.txt", "a.txt"));
        Assert.True(SftpRaw.ListingEntryMatches("/", "/a.txt", "a.txt"));
        // 링크 너머(/etc)를 연 목록
        Assert.False(SftpRaw.ListingEntryMatches("/data/app", "/etc/a.txt", "a.txt"));
        Assert.False(SftpRaw.ListingEntryMatches("/data/app", "/data/app/sub/a.txt", "a.txt"));
    }

    // ---- 5: MCP 문구 ----

    [Fact]
    public void UnsafeNameException_은_원래_이름을_들고_있고_MCP_문구는_번역하지_않고_제어_문자를_드러낸다()
    {
        var ex = Assert.Throws<SftpRaw.UnsafeNameException>(() => SftpRaw.ChildPath("/a", "x/y\u202Ez"));
        Assert.Equal("x/y\u202Ez", ex.Name);
        var msg = McpSftpRules.UnsafeNameMessage(ex.Name);
        Assert.StartsWith("서버가 '/' 가 든 이름을 돌려줘 중단했습니다: ", msg);
        Assert.DoesNotContain('\u202E', msg);
        Assert.Contains("\\u{202E}", msg);
        Assert.DoesNotContain('\u202E', McpSftpRules.TreeChangedMessage("/a/b\u202Ec"));
        Assert.Contains("/a/b", McpSftpRules.TreeChangedMessage("/a/b"));
    }

    // ---- 6: 로컬 훑기 한도 · 파일 링크 ----

    [Theory]
    [InlineData(0, 0, 1, false)]
    [InlineData(1, 0, 1, true)]
    [InlineData(0, 1, 1, true)]
    [InlineData(3, 2, 5, true)]
    [InlineData(3, 1, 5, false)]
    public void 훑기_한도는_파일과_폴더를_합쳐_센다(int files, int dirs, int max, bool hit) =>
        Assert.Equal(hit, SftpPanel.LocalScanLimitHit(files, dirs, max));

    [Fact]
    public void 폴더만_많아도_한도에서_멈춘다()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit8b-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 5; i++) Directory.CreateDirectory(Path.Combine(root, $"d{i}"));
            File.WriteAllText(Path.Combine(root, "f.txt"), "x");
            Assert.Equal(5, SftpPanel.ScanLocalFolder(root, default, 6).Dirs.Count);
            Assert.Throws<SftpPanel.LocalScanLimitException>(() => SftpPanel.ScanLocalFolder(root, default, 5));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void 파일_심볼릭_링크는_건너뛰고_건너뛴_수에_넣는다()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit8c-" + Guid.NewGuid().ToString("N")[..8]);
        var outside = Path.Combine(Path.GetTempPath(), "nubis-audit8c-out-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(root, "a.txt"), "a");
            var secret = Path.Combine(outside, "secret.txt");
            File.WriteAllText(secret, "s");
            try { File.CreateSymbolicLink(Path.Combine(root, "link.txt"), secret); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { TestEnvironment.CannotRun("심볼릭 링크 권한 없음"); return; }
            Assert.True(SftpPanel.IsLocalLink(new FileInfo(Path.Combine(root, "link.txt"))));
            Assert.False(SftpPanel.IsLocalLink(new FileInfo(Path.Combine(root, "a.txt"))));
            var scan = SftpPanel.ScanLocalFolder(root);
            Assert.Equal(new[] { "a.txt" }, scan.Files.Select(f => f.Rel).ToArray());
            Assert.Equal(1, scan.Skipped);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }
}
