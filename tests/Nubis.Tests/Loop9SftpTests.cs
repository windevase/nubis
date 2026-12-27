using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프9 SFTP — 서버의 답을 기다리는 중에 취소한 업로드가 빈 파일 · 잘린 원본을 남기지 않는다</summary>
public class Loop9SftpTests
{
    private static readonly byte[] Old = [.. Enumerable.Repeat((byte)'o', 450)];
    private static readonly byte[] New = [.. Enumerable.Range(0, 100_000).Select(i => (byte)i)];

    private static (SftpClient, FakeSftp) Create()
    {
        var (c, s) = FakeSftp.Create();
        c.OperationTimeout = SharedSftpClient.RequestTimeout;
        return (c, s);
    }

    private static Task Upload(SftpClient c, string path, CancellationToken ct, OverwriteTrace? trace = null, Action? onRestoring = null) =>
        SftpPanel.UploadOneAsync(c, () => new MemoryStream(New, writable: false), path, NoProgress<UploadFileProgressReport>.Instance, ct,
            noFollowSymlink: true, trace: trace, onRestoring: onRestoring);

    private static Task McpCreate(SftpClient c, string path, CancellationToken ct) => Task.Run(() =>
    {
        var create = typeof(MainWindow).GetMethod("CreateNewRemoteFile", BindingFlags.Static | BindingFlags.NonPublic, [typeof(SftpClient), typeof(string), typeof(Stream), typeof(CancellationToken)])!;
        try { create.Invoke(null, [c, path, new MemoryStream(New, writable: false), ct]); }
        catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 새_파일을_여는_답을_기다리다_취소해도_빈_파일이_남지_않는다(bool mcp)
    {
        var (c, s) = Create();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.OpenAnswer = () => { asked.SetResult(); return answer.Task; };
        using var cancel = new CancellationTokenSource();
        var run = mcp ? McpCreate(c, "/d/new", cancel.Token) : Upload(c, "/d/new", cancel.Token);
        await asked.Task;
        Assert.Contains("/d/new", s.Files.Keys);   // 서버에는 이미 만들어졌다
        Assert.Equal(SharedSftpClient.RequestTimeout.TotalMilliseconds, s.Timeout);   // 답이 끝내 없으면 이 제한에 끝난다
        cancel.Cancel();
        answer.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(s.Files);
    }

    /// <summary>원본에 바로 쓰는 중 두 번째 조각에서 취소</summary>
    private static async Task<(FakeSftp Server, OverwriteTrace Trace, Exception Error, int Restoring)> CancelHalfway(TimeSpan closeTakes)
    {
        var (c, s) = Create();
        s.Files["/d/a"] = Old;
        s.CloseTakes = closeTakes;
        s.StuckAfterLateClose = true;
        SftpPanel.MarkSwapReplaceUnsupported(c);
        using var cancel = new CancellationTokenSource();
        var writes = 0;
        s.WriteError = () => { if (++writes == 2) cancel.Cancel(); return null!; };
        var trace = new OverwriteTrace { KnownOriginal = Old };
        var restoring = 0;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Upload(c, "/d/a", cancel.Token, trace, () => restoring++));
        Assert.Equal(SharedSftpClient.RequestTimeout.TotalMilliseconds, s.Timeout);
        return (s, trace, error, restoring);
    }

    [Fact]
    public async Task 덮어쓰다_취소했는데_닫기가_늦으면_기다렸다가_되돌린다()
    {
        var (s, trace, error, restoring) = await CancelHalfway(TimeSpan.FromSeconds(150));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(trace.Restored);
        Assert.True(restoring > 0);
        Assert.Equal(Old, s.Files["/d/a"]);
    }

    [Fact]
    public async Task 덮어쓰다_취소했는데_닫기에_끝내_답이_없으면_다시_열지_않고_알린다()
    {
        var (s, trace, error, _) = await CancelHalfway(TimeSpan.FromDays(1));
        var partial = Assert.IsType<SftpPartialOverwriteException>(error);
        Assert.IsAssignableFrom<OperationCanceledException>(partial.InnerException);   // 안내에는 원래 까닭
        Assert.False(trace.Restored);
        Assert.Equal(Old, trace.Original);
        Assert.Equal(1, s.Opens);   // 줄만 선 '잘라 열기'가 나중에 파일을 비우지 않게
    }

    // ---------- 다 보낸 뒤의 화면 안내 ----------

    [Fact]
    public async Task 닫기의_답이_늦으면_마무리_중이라고_한_번_알린다()
    {
        var (c, _) = Create();
        var clock = new Loop7SftpTests.ManualClock();
        var close = new TaskCompletionSource();
        var told = 0;
        var wait = SftpRaw.CloseWrittenAsync(c, () => close.Task, "/d/a", 450, null, CancellationToken.None, clock, () => Interlocked.Increment(ref told));
        Assert.Equal(0, told);   // 바로는 아니다 — 작은 파일마다 문구가 깜빡이지 않게
        for (var i = 0; i < 6000 && Volatile.Read(ref told) == 0; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }
        Assert.Equal(1, told);
        close.SetResult();
        await wait;
        Assert.Equal(1, told);
    }

    [Theory]
    [InlineData("new", false)]     // 새 파일
    [InlineData("old", false)]     // 임시 파일에 올려 바꿔치기
    [InlineData("old", true)]      // 원본에 바로 쓰기
    public async Task 어느_길로_올려도_마무리_안내가_나온다(string name, bool direct)
    {
        var (c, s) = Create();
        s.Files["/d/old"] = Old;
        if (direct) SftpPanel.MarkSwapReplaceUnsupported(c);
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.CloseAnswer = () => told.Task;   // 안내가 나와야 닫기에 답한다
        await Upload(c, "/d/" + name, CancellationToken.None, new OverwriteTrace { OnFinishing = () => told.TrySetResult() });
        Assert.Equal(New, s.Files["/d/" + name]);
    }
}
