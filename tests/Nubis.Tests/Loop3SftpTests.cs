using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프3 SFTP — 앱 종료 중 서버 쓰기 보호 · 되풀이 충돌 질문 · 못 올린 사본 보존 (g-01~g-07 · a-02)</summary>
public class Loop3SftpTests
{
    private static readonly byte[] V1 = [1, 2, 3], V2 = [4, 5, 6, 7];
    private static string H(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    // ---------- g-01: ServerWriteGuard ----------

    [Fact]
    public void 막은_뒤에는_새_쓰기를_시작하지_못하고_하던_쓰기가_끝나야_끝낼_수_있다()
    {
        var g = new ServerWriteGuard();
        var w = g.Begin(null, "/etc/a");
        Assert.False(g.TryStop());
        Assert.Equal(["/etc/a"], g.Writing);
        Assert.Throws<IOException>(() => g.Begin(null, "/etc/b"));
        w.Dispose();
        w.Dispose();
        Assert.True(g.TryStop());
        Assert.Empty(g.Writing);
        Assert.Throws<IOException>(() => g.Begin(null, "/etc/b"));
    }

    [Fact]
    public async Task 연결별로_또는_원본_덮어쓰기만_골라_기다린다()
    {
        var g = new ServerWriteGuard();
        object a = new(), b = new();
        var onA = g.Begin(a, "/a");
        var fresh = g.Begin(b, "/b", newFile: true);
        await g.WhenIdleAsync(b, originalsOnly: true);
        var waitA = g.WhenIdleAsync(a);
        var all = g.WhenIdleAsync();
        Assert.False(waitA.IsCompleted);
        onA.Dispose();
        await waitA;
        await g.WhenIdleAsync(originalsOnly: true);
        Assert.False(all.IsCompleted);
        fresh.Dispose();
        await all;
    }

    [Fact]
    public async Task 닫기를_미룰_수_없으면_부른_스레드를_붙잡고_하던_쓰기를_기다린다()
    {
        var g = new ServerWriteGuard();
        var w = g.Begin(null, "/a");
        Assert.False(g.StopAndWait(TimeSpan.Zero, originalsOnly: false));
        var waiting = Task.Run(() => g.StopAndWait(Timeout.InfiniteTimeSpan, originalsOnly: false));
        w.Dispose();
        Assert.True(await waiting);
    }

    [Fact]
    public async Task 앱이_끝나는_중이면_원본을_건드리지_않는다()
    {
        var g = new ServerWriteGuard();
        g.TryStop();
        var wrote = false;
        var trace = new OverwriteTrace();
        await Assert.ThrowsAsync<IOException>(() => SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(V1),
            t => { t(); wrote = true; return Task.CompletedTask; }, _ => Task.CompletedTask, "/a", null, default, trace, null, g));
        Assert.False(wrote);
        Assert.False(trace.Truncated);
    }

    [Fact]
    public async Task 되돌리기가_끝날_때까지_쓰는_중이다()
    {
        var g = new ServerWriteGuard();
        var restoring = new TaskCompletionSource();
        var during = -1;
        var run = SftpPanel.OverwriteWithRestoreAsync(() => { Assert.Empty(g.Writing); return Task.FromResult<byte[]?>(V1); },
            t => { t(); during = g.Writing.Count; throw new IOException("끊김"); }, _ => restoring.Task, "/a", null, default, null, null, g);
        Assert.Equal(1, during);
        Assert.False(g.TryStop());
        restoring.SetResult();
        await Assert.ThrowsAsync<IOException>(() => run);
        Assert.True(g.TryStop());
    }

    // ---------- g-02 ----------

    [Fact]
    public void 계속_바뀌는_파일은_한_번만_다시_묻는다()
    {
        Assert.False(SftpPanel.MustAskAgain(1, linkChanged: false, contentChanged: false));
        Assert.True(SftpPanel.MustAskAgain(1, linkChanged: false, contentChanged: true));
        Assert.False(SftpPanel.MustAskAgain(2, linkChanged: false, contentChanged: true));
        Assert.True(SftpPanel.MustAskAgain(5, linkChanged: true, contentChanged: true));
    }

    // ---------- g-03 ----------

    [Fact]
    public void 원래대로_되돌려_저장했지만_못_올린_사본은_지우지_않는다()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        var local = Path.Combine(dir, "a.conf");
        File.WriteAllBytes(local, V1);
        var server = new EditServerState(DateTime.UnixEpoch, V1.Length, H(V1));
        Assert.True(SftpPanel.IsPristine(server, local, H(V1)));
        server.Uploaded(DateTime.UnixEpoch, V2.Length, H(V2));   // v2 를 올린 뒤 편집기에서 v1 로 되돌려 저장
        Assert.False(SftpPanel.IsPristine(server, local, H(V1)));
        server.Uploaded(DateTime.UnixEpoch, V1.Length, H(V1));
        Assert.True(SftpPanel.IsPristine(server, local, H(V1)));
        Directory.Delete(dir, true);
    }

    // ---------- g-06 ----------

    [Fact]
    public void 숨긴_패널이나_따라가기를_끈_때는_할_일을_다르게_알린다()
    {
        string T(bool shown, bool follow) => SftpPanel.WaitingForUserText(shown, follow, "a.conf", "root", "거부");
        Assert.Contains("SFTP 패널을 열고", T(false, true));
        Assert.Contains("터미널 폴더 따라가기", T(true, false));
        Assert.Contains("터미널 폴더 따라가기", T(false, false));
        Assert.DoesNotContain("SFTP 패널", T(true, true));
    }
}

/// <summary>실제 주 창을 닫아 본다 — 설정 · 편집 업로드 목록이 프로세스에 하나뿐이라 다른 테스트와 겹치지 않게</summary>
[Collection("settings")]
public class Loop3AppCloseTests
{
    /// <summary>until 이 될 때까지 화면 처리를 돌린다</summary>
    private static void PumpUntil(Func<bool> until)
    {
        for (var i = 0; !until(); i++)
        {
            Assert.True(i < 6000, "기다리던 일이 일어나지 않았습니다");
            UiTestHost.Pump();
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void 이미_닫은_탭의_편집_업로드도_끝난_뒤에_앱을_닫는다() => UiTestHost.Run(_ =>
    {
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SftpPanel.TrackEditFlush(flush.Task);
        var guard = new ServerWriteGuard();
        var main = new MainWindow { ServerWrites = guard };
        var closed = false;
        main.Closed += (_, _) => closed = true;
        main.Close();
        Assert.False(closed);
        Assert.True(main.IsClosingAfterUpload);
        guard.Begin(null, "/a").Dispose();   // 기다리는 동안에는 마지막 업로드가 원본에 쓸 수 있다
        flush.SetResult();
        PumpUntil(() => closed);
        Assert.Throws<IOException>(() => guard.Begin(null, "/a"));
    });

    [Fact]
    public void 원본에_쓰는_중이면_끝난_뒤에_앱을_닫는다() => UiTestHost.Run(_ =>
    {
        var guard = new ServerWriteGuard();
        var writing = guard.Begin(null, "/etc/app.conf");
        var main = new MainWindow { ServerWrites = guard };
        var closed = false;
        main.Closed += (_, _) => closed = true;
        main.Close();
        Assert.False(closed);
        Assert.Throws<IOException>(() => guard.Begin(null, "/b"));
        writing.Dispose();
        PumpUntil(() => closed);
    });

    [Fact]
    public void 다시_시작은_서버에_쓰는_중인_것을_기다렸다_닫는다() => UiTestHost.Run(_ =>
    {
        var guard = new ServerWriteGuard();
        var writing = guard.Begin(null, "/etc/app.conf");
        var main = new MainWindow { ServerWrites = guard };
        main._restarting = true;
        var ended = false;
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(200); Volatile.Write(ref ended, true); writing.Dispose(); });
        main.Close();
        Assert.True(Volatile.Read(ref ended));
    });

    [Fact]
    public void 닫은_탭이_올리는_중이면_다시_시작하지_않는다()
    {
        var told = 0;
        Assert.True(MainWindow.RestartBlocked(0, _ => Assert.Fail("편집 중인 탭은 없다"), () => throw new InvalidOperationException("편집 패널을 닫으면 안 된다"), uploading: true, () => told++));
        Assert.Equal(1, told);
        var editing = 0;
        Assert.True(MainWindow.RestartBlocked(1, n => editing = n, () => true, uploading: true, () => told++));
        Assert.Equal((1, 1), (editing, told));
    }

    [Fact]
    public void 끝난_업로드는_기다릴_목록에서_빠진다()
    {
        var flush = new TaskCompletionSource();
        SftpPanel.TrackEditFlush(flush.Task);
        SftpPanel.TrackEditFlush(Task.CompletedTask);
        Assert.Contains(flush.Task, SftpPanel.PendingEditFlushes());
        flush.SetResult();
        Assert.DoesNotContain(flush.Task, SftpPanel.PendingEditFlushes());
    }
}
