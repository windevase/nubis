using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프1 SFTP — 덮어쓰기 되돌리기 · 업로드/다운로드 계획 · 다시 열기 판정 (sftp-01~06·13~15·20)</summary>
public class Loop1SftpTransferTests
{
    // ---------- sftp-01: 원래 파일에 바로 덮어쓰다 멈춤 ----------

    private static Task Overwrite(byte[]? original, Func<Action, Task> write, Func<byte[], Task> restore, CancellationToken ct = default, Action? restoring = null) =>
        SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult(original), write, restore, "/srv/a.conf", restoring, ct);

    [Fact]
    public async Task 덮어쓰다_취소하면_원래_내용을_되돌리고_취소로_끝난다()
    {
        byte[]? restored = null;
        var notified = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Overwrite([1, 2, 3],
            truncated => { truncated(); throw new OperationCanceledException(); },
            b => { restored = b; return Task.CompletedTask; }, restoring: () => notified = true));
        Assert.Equal([1, 2, 3], restored);
        Assert.True(notified);
    }

    [Fact]
    public async Task 받아_둔_원래_내용이_없으면_일부만_덮어써졌다고_알린다()
    {
        var inner = new IOException("끊김");
        var ex = await Assert.ThrowsAsync<SftpPartialOverwriteException>(() => Overwrite(null,
            truncated => { truncated(); throw inner; }, _ => throw new InvalidOperationException("부르면 안 됨")));
        Assert.Same(inner, ex.InnerException);
        Assert.Contains("/srv/a.conf", ex.Message);
    }

    [Fact]
    public async Task 되돌리기도_실패하면_일부만_덮어써졌다고_알린다()
    {
        var inner = new OperationCanceledException();
        var ex = await Assert.ThrowsAsync<SftpPartialOverwriteException>(() => Overwrite([1],
            truncated => { truncated(); throw inner; }, _ => throw new SshConnectionException("끊김")));
        Assert.Same(inner, ex.InnerException);
    }

    [Fact]
    public async Task 원본을_건드리기_전의_실패는_되돌리지_않고_그대로_던진다()
    {
        var restored = 0;
        Func<byte[], Task> restore = _ => { restored++; return Task.CompletedTask; };
        await Assert.ThrowsAsync<SftpPermissionDeniedException>(() => Overwrite([1], _ => throw new SftpPermissionDeniedException("no"), restore));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var wrote = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Overwrite([1], _ => { wrote = true; return Task.CompletedTask; }, restore, cts.Token));
        Assert.False(wrote);
        Assert.Equal(0, restored);
    }

    [Fact]
    public async Task 교체_실패_뒤_전송도_원본을_되돌렸으면_임시_파일을_지운다()
    {
        var removed = 0;
        Func<Task> remove = () => { removed++; return Task.CompletedTask; };
        static bool Intact(Exception ex) => ex is not SftpPartialOverwriteException;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            SftpPanel.OverwriteAfterFailedSwapAsync(() => new MemoryStream(), _ => throw new OperationCanceledException(), remove, "/t.tmp", default, Intact));
        Assert.Equal(1, removed);

        var cause = new IOException("끊김");
        var kept = await Assert.ThrowsAsync<SftpTempKeptException>(() =>
            SftpPanel.OverwriteAfterFailedSwapAsync(() => new MemoryStream(), _ => throw new SftpPartialOverwriteException("/a", cause), remove, "/t.tmp", default, Intact));
        Assert.Same(cause, kept.InnerException);
        Assert.Equal(1, removed);   // 올릴 내용의 유일한 완전한 사본이라 남긴다
    }

    [Fact]
    public void 핸들을_닫는_덮어쓰기_쓰기를_쓸_수_있다() => Assert.True(SftpRaw.UploadOverwriteSupported);

    [Fact]
    public async Task 원래_내용_받기는_한도에서_멈춘다()
    {
        using var ms = new MemoryStream();
        var s = new BoundedWriteStream(ms, 10);
        await s.WriteAsync(new byte[10].AsMemory());
        await Assert.ThrowsAsync<IOException>(() => s.WriteAsync(new byte[1].AsMemory()).AsTask());
        Assert.Equal(10, ms.Length);
    }

    // ---------- sftp-02 ----------

    [Theory]
    [InlineData(true, false, false, nameof(SftpPanel.ReopenAction.OpenLocal))]
    [InlineData(true, false, true, nameof(SftpPanel.ReopenAction.OpenLocal))]
    [InlineData(true, true, false, nameof(SftpPanel.ReopenAction.Refresh))]
    [InlineData(true, true, true, nameof(SftpPanel.ReopenAction.Ask))]
    [InlineData(false, false, false, nameof(SftpPanel.ReopenAction.OpenLocal))]
    [InlineData(false, true, true, nameof(SftpPanel.ReopenAction.OpenLocal))]
    public void 다시_열_때_서버에서_바뀌었으면_새로_받는다(bool known, bool changed, bool unsent, string expected) =>
        Assert.Equal(expected, SftpPanel.ClassifyReopen(known, changed, unsent).ToString());

    // ---------- sftp-04 ----------

    private static SftpPanel.PlanEntry Entry(string dir, string name, bool isDir) => new(name, dir + "/" + name, false, isDir, false, false, false, false, null);

    private static void Plan(Exception error, List<string> dirs, List<(string Path, string Reason)>? unreadable) =>
        SftpPanel.PlanCore(d => d == "/r" ? [Entry("/r", "secret", true), Entry("/r", "ok", true)] : d == "/r/secret" ? throw error : [],
            _ => throw new InvalidOperationException(), "/r", true, @"C:\t\r", [], dirs, [], default, unreadable: unreadable);

    [Fact]
    public void 열_수_없는_하위_폴더는_건너뛰고_센다()
    {
        var dirs = new List<string>();
        var unreadable = new List<(string Path, string Reason)>();
        Plan(new SftpPermissionDeniedException("Permission denied"), dirs, unreadable);
        Assert.Equal([@"C:\t\r", @"C:\t\r\ok"], dirs);   // 못 읽은 폴더는 빈 폴더로도 만들지 않는다
        Assert.Equal("/r/secret", Assert.Single(unreadable).Path);
        Assert.Contains("/r/secret", SftpPanel.UnreadableNote(unreadable));
        Assert.Null(SftpPanel.UnreadableNote([]));
    }

    [Fact]
    public void 연결이_끊기면_건너뛰지_않고_멈춘다() =>
        Assert.Throws<SshConnectionException>(() => Plan(new SshConnectionException("끊김"), [], []));

    [Fact]
    public void 항목_하나의_오류만_건너뛸_수_있다()
    {
        Assert.True(SftpPanel.IsRemoteItemError(new SftpPermissionDeniedException("x")));
        Assert.True(SftpPanel.IsRemoteItemError(new SftpPathNotFoundException("x")));
        Assert.True(SftpPanel.IsRemoteItemError(new SftpException(StatusCode.Failure, "Failure")));
        Assert.False(SftpPanel.IsRemoteItemError(new SftpException(StatusCode.ConnectionLost, "x")));
        Assert.False(SftpPanel.IsRemoteItemError(new SshConnectionException("x")));
        Assert.False(SftpPanel.IsRemoteItemError(new SshOperationTimeoutException("x")));
        Assert.False(SftpPanel.IsRemoteItemError(new IOException("디스크 부족")));
    }

    // ---------- sftp-05 · 06 · 14 ----------

    [Fact]
    public void 다른_프로그램이_쓰는_중인_파일도_공유되면_올리고_독점이면_그_파일만_알린다()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".log");
        using (var w = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            w.Write([1, 2, 3]);
            w.Flush();
            using var r = SftpPanel.OpenLocalForUpload(path);
            Assert.Equal(3, r.Length);
        }
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(path, Assert.Throws<SftpPanel.LocalFileUnreadableException>(() => SftpPanel.OpenLocalForUpload(path)).LocalPath);
        File.Delete(path);
        Assert.Throws<SftpPanel.LocalFileUnreadableException>(() => SftpPanel.OpenLocalForUpload(path));
    }

    [Fact]
    public void 서버에서_이름이_겹치는_파일을_찾는다()
    {
        List<(string, string, long)> files = [(@"C:\p\same.txt", "/d/same.txt", 1), (@"C:\q\same.txt", "/d/same.txt", 1), (@"C:\p\Same.txt", "/d/Same.txt", 1), (@"C:\p\x", "/d/x", 1)];
        Assert.Equal(["/d/same.txt", "/d/x"], SftpPanel.DuplicateTargets(files, ["/d/x"]));
        Assert.Empty(SftpPanel.DuplicateTargets(files.Skip(1), ["/d/sub", "/d/sub"]));   // 같은 이름의 폴더 둘은 합쳐진다
    }

    [Fact]
    public void 서버에서_링크인_폴더와_그_안만_계획에서_뺀다()
    {
        List<(string, string, long)> files = [("a", "/d/current/a", 1), ("b", "/d/current/s/b", 1), ("c", "/d/current2/c", 1), ("e", "/d/e", 1)];
        var (f, d) = SftpPanel.ExcludeUnder(files, ["/d/current", "/d/current/s", "/d/current2"], ["/d/current"]);
        Assert.Equal(["/d/current2/c", "/d/e"], f.Select(x => x.Remote));
        Assert.Equal(["/d/current2"], d);
    }

    // ---------- sftp-13 ----------

    [Fact]
    public void 알린_크기를_넘어_커지면_디스크_여유를_보고_멈춘다()
    {
        var checks = 0;
        long free = DownloadGuardStream.Reserve * 2;
        using var s = new DownloadGuardStream(Stream.Null, 10, () => { checks++; return free; });
        var chunk = new byte[1024 * 1024];
        for (var i = 0; i < 15; i++) s.Write(chunk);
        Assert.Equal(0, checks);   // 조금 자라는 로그·크기 0 인 /proc 파일은 묻지 않는다
        for (var i = 0; i < 20; i++) s.Write(chunk);
        Assert.True(checks > 0);   // 여유가 있으면 계속 받는다
        free = DownloadGuardStream.Reserve - 1;
        Assert.Throws<IOException>(() => { for (var i = 0; i < 40; i++) s.Write(chunk); });
    }

    [Fact]
    public void 디스크_여유_공간을_읽는다() => Assert.True(DownloadGuardStream.FreeSpace(Path.GetTempPath()) > 0);

    private static async IAsyncEnumerable<int> Endless(Action onDispose)
    {
        try { for (var i = 0; ; i++) { yield return i; if (i % 1000 == 0) await Task.Yield(); } }
        finally { onDispose(); }
    }

    [Fact]
    public async Task 끝나지_않는_목록은_한도까지만_읽고_정리한다()
    {
        var disposed = 0;
        var (items, truncated) = await SftpPanel.TakeCappedAsync(Endless(() => disposed++), 500, default);
        Assert.True(truncated);
        Assert.Equal(500, items.Count);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => SftpPanel.TakeCappedAsync(Endless(() => disposed++), 500, cts.Token));
        Assert.Equal(2, disposed);   // 열거를 정리해야 서버의 폴더 핸들이 닫힌다
    }

    // ---------- sftp-15 · 별도 연결 실패 안내 ----------

    [Fact]
    public void 이름_작업_실패는_이유와_경로를_알린다()
    {
        Assert.Contains("이미 있습니다", SftpPanel.NameErrorText("/d/x", true, "Failure"));
        var other = SftpPanel.NameErrorText("/d/x", false, "Failure");
        Assert.Contains("/d/x", other);
        Assert.Contains("Failure", other);
    }

    [Fact]
    public void 로그인_뒤의_SFTP_열기_실패를_인증_실패로_알리지_않는다()
    {
        var after = SftpPanel.SeparateFailureText("Subsystem 'sftp' could not be requested.", authenticated: true);
        Assert.DoesNotContain("인증에 실패", after);
        Assert.Contains("Subsystem 'sftp'", after);
        Assert.Contains("인증에 실패", SftpPanel.SeparateFailureText("Permission denied (password).", authenticated: false));
    }
}
