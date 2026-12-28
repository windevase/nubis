using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프4 SFTP — 탭 · 앱을 닫아도 서버 파일을 쓰다 자르지 않는다 (g-01 · g-02 · g-03 · j-02)</summary>
public class Loop4SftpTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly byte[] V1 = [1, 2, 3];

    /// <summary>터미널 연결 위에 연 SFTP 채널 흉내</summary>
    private sealed class Channel(object session) : ISharedConnection { public object SharedSession => session; }

    // ---------- g-01: 되돌릴 수 없는 덮어쓰기 ----------

    [Fact]
    public async Task 되돌릴_내용이_없으면_원본을_자른_뒤에는_닫기로_멈추지_않는다()
    {
        var trace = new OverwriteTrace();
        using var file = new CancellationTokenSource();
        var stopped = true;
        await SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(null),
            cut => { cut(); stopped = trace.Stop(file); file.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            _ => Task.CompletedTask, "/big", null, file.Token, trace, null, new ServerWriteGuard());
        Assert.False(stopped);
        Assert.False(file.IsCancellationRequested);
    }

    [Fact]
    public async Task 여는_요청의_응답을_기다리는_사이에_닫아도_멈추지_않는다()
    {
        var trace = new OverwriteTrace();
        using var file = new CancellationTokenSource();
        await SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(null),
            cut => { trace.Stop(file); cut(); file.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            _ => Task.CompletedTask, "/big", null, file.Token, trace, null, new ServerWriteGuard());
        Assert.False(file.IsCancellationRequested);
    }

    [Fact]
    public async Task 원본을_건드리기_전에_닫으면_쓰지_않고_되돌릴_수_있으면_멈추고_되돌린다()
    {
        var wrote = false;
        var early = new OverwriteTrace();
        using var a = new CancellationTokenSource();
        Assert.True(early.Stop(a));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(null),
            _ => { wrote = true; return Task.CompletedTask; }, _ => Task.CompletedTask, "/big", null, default, early, null, new ServerWriteGuard()));
        Assert.False(wrote);

        var small = new OverwriteTrace();
        using var b = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(V1),
            cut => { cut(); Assert.True(small.Stop(b)); b.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            _ => Task.CompletedTask, "/small", null, b.Token, small, null, new ServerWriteGuard()));
        Assert.True(small.Restored);
    }

    // ---------- g-02: 터미널 연결 위의 채널 ----------

    [Fact]
    public async Task 터미널_연결을_닫기_전에_그_위의_채널이_쓰던_것을_기다리고_새_쓰기는_막는다()
    {
        var g = new ServerWriteGuard();
        object session = new();
        var write = g.Begin(new Channel(session), "/etc/a");
        using var other = g.Begin(new Channel(new object()), "/etc/other");
        var finish = g.FinishAsync(session);
        Assert.False(finish.IsCompleted);
        Assert.Throws<IOException>(() => g.Begin(new Channel(session), "/etc/b"));
        g.Begin(new Channel(new object()), "/etc/c").Dispose();   // 다른 탭의 쓰기는 막지 않는다
        write.Dispose();
        Assert.True(await finish);
        Assert.Equal(["/etc/other"], g.Writing);
    }

    [Fact]
    public async Task SSH_연결은_그_위에서_쓰던_것이_끝난_뒤에_닫는다()
    {
        var client = new SshClient("127.0.0.1", "u", "p");
        var session = FakeSession(client);
        var write = ServerWriteGuard.App.Begin(new Channel(session), "/etc/a");
        var close = SshSessionView.CloseSshConnection(null, client, null, null);
        Assert.False(close.IsCompleted);
        _ = client.IsConnected;   // 아직 닫지 않았다 (닫았으면 ObjectDisposedException)
        write.Dispose();
        await close;
        Assert.Throws<ObjectDisposedException>(() => client.IsConnected);
    }

    // ---------- g-03 ----------

    [Fact]
    public async Task Claude_의_새_파일_만들기도_쓰기_보호_안에서_한다()
    {
        using var c = new SftpClient("127.0.0.1", "u", "p");
        await ServerWriteGuard.App.FinishAsync(c);
        var create = typeof(MainWindow).GetMethod("CreateNewRemoteFile", Any, [typeof(SftpClient), typeof(string), typeof(Stream), typeof(CancellationToken)])!;
        var ex = Assert.Throws<TargetInvocationException>(() => create.Invoke(null, [c, "/a", new MemoryStream(V1), CancellationToken.None]));
        Assert.IsType<IOException>(ex.InnerException);   // 보호를 거치지 않으면 "연결 안 됨" 예외가 난다
    }

    // ---------- j-02: 멈춘 서버 ----------

    [Fact]
    public async Task 나아가지_않는_쓰기는_한도까지만_기다린다()
    {
        long now = 0;
        var g = new ServerWriteGuard { StallLimit = TimeSpan.FromMilliseconds(20), Now = () => Volatile.Read(ref now) };
        object c = new();
        using var stuck = g.Begin(c, "/a");
        var finish = g.FinishAsync(c);
        Assert.False(finish.IsCompleted);   // 시계가 멈춰 있는 동안은 한도에 이르지 않는다
        Volatile.Write(ref now, 3_600_000);
        Assert.False(await finish);
        Assert.Single(g.Writing);   // 쓰기 자체는 아직 끝나지 않았다 — 앱 종료는 계속 이것을 본다
    }

    [Fact]
    public void 멈춘_연결은_소켓을_직접_닫는다()
    {
        Assert.True(SshSocket.Supported);
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Connect(listener.LocalEndPoint!);
        var client = new SshClient("127.0.0.1", "u", "p");
        var session = FakeSession(client);
        session.GetType().GetField("_socket", Any)!.SetValue(session, socket);
        SshSocket.Abort(client);
        Assert.True(socket.SafeHandle.IsClosed);
        SshSocket.Abort(null);
        var closed = false;
        SshSocket.CloseBounded(null, () => closed = true);
        Assert.True(closed);
    }

    /// <summary>연결하지 않은 세션 개체를 클라이언트에 넣는다 — 리플렉션으로 찾는 자리가 맞는지도 함께 본다</summary>
    internal static object FakeSession(BaseClient client)
    {
        var services = typeof(BaseClient).GetField("_serviceFactory", Any)!.GetValue(client)!;
        var sockets = services.GetType().GetMethod("CreateSocketFactory", Any)!.Invoke(services, null);
        var session = Activator.CreateInstance(typeof(BaseClient).Assembly.GetType("Renci.SshNet.Session", throwOnError: true)!, Any, null, [client.ConnectionInfo, services, sockets], null)!;
        typeof(BaseClient).GetProperty("Session", Any)!.SetValue(client, session);
        if (client is SshClient shell) Assert.Same(session, SharedSftpClient.SessionOf(shell));
        return session;
    }
}

/// <summary>실제 패널을 닫아 본다</summary>
[Collection("settings")]
public class Loop4PanelCloseTests
{
    private static bool CancelledByClose(Action<OverwriteTrace>? prepare)
    {
        var cancelled = false;
        UiTestHost.Run(_ =>
        {
            var panel = new SftpPanel(() => null);
            using var cts = new CancellationTokenSource();
            Set(panel, "_cts", cts);
            if (prepare != null)
            {
                var trace = new OverwriteTrace();
                prepare(trace);
                Set(panel, "_uploading", trace);
            }
            var closing = panel.Close();
            cancelled = cts.IsCancellationRequested;
            Assert.True(closing.Wait(TimeSpan.FromSeconds(60)));
        });
        return cancelled;
    }

    private static void Set(SftpPanel p, string field, object value) =>
        typeof(SftpPanel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p, value);

    [Fact]
    public void 탭을_닫으면_전송을_멈추되_되돌릴_수_없는_덮어쓰기는_끝까지_쓴다()
    {
        Assert.True(CancelledByClose(null));          // 목록 확인 · 다운로드
        Assert.True(CancelledByClose(_ => { }));      // 새 파일 · 되돌릴 수 있는 덮어쓰기
        Assert.False(CancelledByClose(t => t.EnterNoReturn()));
    }
}
