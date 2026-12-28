using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프11 SFTP — 되돌리기의 첫 답이 요청 제한 안팎으로 늦은 서버, 교체용 임시 파일을 만드는 답이 없는 서버</summary>
public class Loop11SftpTests
{
    private static readonly byte[] Old = [.. Enumerable.Repeat((byte)'o', 450)];
    private static readonly byte[] New = [.. Enumerable.Range(0, 100_000).Select(i => (byte)i)];

    [Fact]
    public async Task 되돌리기의_첫_쓰기_답이_요청_제한만큼_늦어도_뒤가_잘리지_않는다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = New;
        var clock = new Loop7SftpTests.ManualClock();
        var writes = 0;
        s.WriteError = () => { if (++writes == 1) clock.Advance(SharedSftpClient.RequestTimeout); return null!; };
        var original = new byte[FakeSftp.Chunk * (SftpRaw.MaxConcurrentWrites + 8)];   // 한 번에 보내는 양보다 크다
        await SftpPanel.RestoreOriginalAsync(c, original, "/d/a", clock);
        Assert.Equal(original.Length, s.Files["/d/a"].Length);
    }

    [Fact]
    public async Task 되돌리려고_여는_답은_보통_요청보다_오래_기다리되_연결을_끊기_전에_끝난다()
    {
        var (c, s) = FakeSftp.Create();
        c.OperationTimeout = SharedSftpClient.RequestTimeout;
        s.Files["/d/a"] = Old;
        SftpPanel.MarkSwapReplaceUnsupported(c);
        var opens = new System.Collections.Generic.List<TimeSpan>();
        s.OpenAnswer = () => { opens.Add(TimeSpan.FromMilliseconds(s.Timeout)); return Task.CompletedTask; };
        var writes = 0;
        s.WriteError = () => ++writes == 2 ? new SshException("no space") : null!;
        var trace = new OverwriteTrace { KnownOriginal = Old };
        await Assert.ThrowsAsync<SshException>(() => Upload(c, trace));
        Assert.Equal(Old, s.Files["/d/a"]);
        Assert.Equal(2, opens.Count);
        Assert.Equal(SharedSftpClient.RequestTimeout, opens[0]);
        Assert.True(opens[1] > SharedSftpClient.RequestTimeout && opens[1] < ServerWriteGuard.App.StallLimit, $"{opens[1]}");
        Assert.Equal(SharedSftpClient.RequestTimeout, c.OperationTimeout);
    }

    [Fact]
    public async Task 교체용_임시_파일을_만드는_답이_없으면_지우지_않고_그_경로를_알린다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        s.OpenError = p => p.EndsWith(".nubis-upload") ? new SshOperationTimeoutException("open") : null;
        var ex = await Assert.ThrowsAsync<SftpCreateUnansweredException>(() => Upload(c, null));
        var temp = Assert.Single(s.Files.Keys, k => k != "/d/a");
        Assert.Contains(temp, ex.Message);
        Assert.Contains("/d/a ", ex.Message);
        Assert.Contains(temp, ex.CancelledMessage);
        Assert.Equal(Old, s.Files["/d/a"]);
    }

    private static Task Upload(SftpClient c, OverwriteTrace? trace) =>
        SftpPanel.UploadOneAsync(c, () => new MemoryStream(New, writable: false), "/d/a", NoProgress<UploadFileProgressReport>.Instance, CancellationToken.None, noFollowSymlink: true, trace: trace);
}
