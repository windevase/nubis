using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프8 SFTP — 닫기의 답이 늦는 서버(느린 NFS · EFS)와 닫기를 거절하는 서버를 가린다</summary>
public class Loop8SftpTests
{
    private static readonly byte[] Old = [.. Enumerable.Repeat((byte)'o', 450)];
    private static readonly byte[] New = [.. Enumerable.Range(0, 100_000).Select(i => (byte)i)];
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(75), Never = TimeSpan.FromDays(1);

    private static (SftpClient, FakeSftp) Create(TimeSpan closeTakes)
    {
        var (c, s) = FakeSftp.Create();
        c.OperationTimeout = SharedSftpClient.RequestTimeout;
        s.CloseTakes = closeTakes;
        s.Files["/d/a"] = Old;
        return (c, s);
    }

    private static Task Upload(SftpClient c, string path, OverwriteTrace? trace = null) =>
        SftpPanel.UploadOneAsync(c, () => new MemoryStream(New, writable: false), path, NoProgress<UploadFileProgressReport>.Instance, CancellationToken.None,
            noFollowSymlink: true, trace: trace);

    private static void McpCreate(SftpClient c, string path)
    {
        var create = typeof(MainWindow).GetMethod("CreateNewRemoteFile", BindingFlags.Static | BindingFlags.NonPublic, [typeof(SftpClient), typeof(string), typeof(Stream), typeof(CancellationToken)])!;
        try { create.Invoke(null, [c, path, new MemoryStream(New, writable: false), CancellationToken.None]); }
        catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); }
    }

    [Theory]
    [InlineData(false)]   // 늦게 답함
    [InlineData(true)]    // 끝내 답하지 않지만 크기가 같음
    public async Task 닫기가_늦어도_다_저장됐으면_성공이다(bool never)
    {
        var (c, s) = Create(never ? Never : Slow);
        await Upload(c, "/d/new");
        await Upload(c, "/d/a");
        Assert.Equal(1, s.Renames);
        s.Files["/d/b"] = Old;
        SftpPanel.MarkSwapReplaceUnsupported(c);
        var trace = new OverwriteTrace { KnownOriginal = Old };
        await Upload(c, "/d/b", trace);
        Assert.False(trace.Restored);
        McpCreate(c, "/d/mcp");
        Assert.Equal(["/d/a", "/d/b", "/d/mcp", "/d/new"], s.Files.Keys.Order());
        Assert.All(s.Files.Values, f => Assert.Equal(New, f));
        Assert.Equal(SharedSftpClient.RequestTimeout.TotalMilliseconds, s.Timeout);   // 다른 요청의 제한은 그대로
    }

    [Fact]
    public async Task 늦게_온_거절도_실패로_보고_원본을_지킨다()
    {
        var (c, s) = Create(Slow);
        s.LoseOnClose = _ => true;
        await Assert.ThrowsAsync<SftpException>(() => Upload(c, "/d/a"));
        await Assert.ThrowsAsync<SftpException>(() => Upload(c, "/d/new"));
        Assert.Throws<SftpException>(() => McpCreate(c, "/d/mcp"));
        Assert.Equal(Old, Assert.Single(s.Files).Value);
    }

    [Fact]
    public async Task 답이_없고_크기가_다르면_실패로_보고_원본을_지킨다()
    {
        var (c, s) = Create(Never);
        s.LoseOnClose = _ => true;
        await Assert.ThrowsAsync<IOException>(() => Upload(c, "/d/a"));
        await Assert.ThrowsAsync<IOException>(() => Upload(c, "/d/new"));
        Assert.Throws<IOException>(() => McpCreate(c, "/d/mcp"));
        Assert.Equal(Old, Assert.Single(s.Files).Value);
    }

    [Fact]
    public async Task 멈춘_서버의_원본은_되돌리려고_다시_열지_않고_알린다()
    {
        var (c, s) = Create(Never);
        s.StuckAfterLateClose = true;
        SftpPanel.MarkSwapReplaceUnsupported(c);
        var trace = new OverwriteTrace { KnownOriginal = Old };
        var ex = await Assert.ThrowsAsync<SftpPartialOverwriteException>(() => Upload(c, "/d/a", trace));
        Assert.IsType<SftpCloseUnansweredException>(ex.InnerException);
        Assert.Equal(1, s.Opens);   // 잘라 여는 요청이 줄을 서면 다 저장된 파일이 나중에 비워진다
        Assert.Equal(New, s.Files["/d/a"]);
    }

    // ---------- 기다리는 동안 ----------

    private static async Task Until(Func<bool> done, Loop7SftpTests.ManualClock clock)
    {
        for (var i = 0; i < 6000 && !done(); i++)
        {
            clock.Advance(SharedSftpClient.RequestTimeout);
            await Task.Delay(10);
        }
        Assert.True(done());
    }

    [Fact]
    public async Task 기다리는_동안_부르는_쪽의_멈춘_시간_제한을_다시_잰다()
    {
        var (c, _) = Create(default);
        var clock = new Loop7SftpTests.ManualClock();
        var close = new TaskCompletionSource();
        var waited = 0;
        var wait = SftpRaw.CloseWrittenAsync(c, () => close.Task, "/d/a", 450, () => Interlocked.Increment(ref waited), CancellationToken.None, clock);
        Assert.Equal(0, waited);
        await Until(() => Volatile.Read(ref waited) >= 3, clock);
        Assert.False(wait.IsCompleted);
        close.SetResult();
        await wait;
        Assert.True(SharedSftpClient.RequestTimeout < ServerWriteGuard.App.StallLimit);
    }

    [Fact]
    public async Task 취소하면_보통_요청의_제한까지만_기다린다()
    {
        var (c, _) = Create(default);
        var clock = new Loop7SftpTests.ManualClock();
        var close = new TaskCompletionSource();
        using var cancel = new CancellationTokenSource();
        var wait = SftpRaw.CloseWrittenAsync(c, () => close.Task, "/d/a", 450, null, cancel.Token, clock);
        cancel.Cancel();
        Assert.False(wait.IsCompleted);
        await Until(() => wait.IsCompleted, clock);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.True(SftpRaw.IsCloseUnanswered(ex));
    }

    [Fact]
    public async Task 오래_기다리던_중에_취소하면_바로_그만둔다()
    {
        var (c, _) = Create(default);
        var clock = new Loop7SftpTests.ManualClock();
        var waited = 0;
        using var cancel = new CancellationTokenSource();
        var wait = SftpRaw.CloseWrittenAsync(c, () => new TaskCompletionSource().Task, "/d/a", 450, () => Interlocked.Increment(ref waited), cancel.Token, clock);
        await Until(() => Volatile.Read(ref waited) > 0, clock);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);   // 시계는 더 가지 않는다
    }
}
