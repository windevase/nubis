using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프7 SFTP — 닫을 때 실패하는 서버 · 느린 회선 · 다른 파일 시스템의 링크 · 멈춘 서버의 취소</summary>
public class Loop7SftpTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly byte[] Old = [.. Enumerable.Repeat((byte)'o', 450)];
    private static readonly byte[] New = [.. Enumerable.Range(0, 100_000).Select(i => (byte)i)];

    private static Task Upload(SftpClient c, string path, OverwriteTrace? trace = null, bool noFollow = true) =>
        SftpPanel.UploadOneAsync(c, () => new MemoryStream(New, writable: false), path, NoProgress<UploadFileProgressReport>.Instance, CancellationToken.None,
            noFollowSymlink: noFollow, trace: trace);

    // ---------- g-01: 쓰기는 받아 두고 닫을 때 실패하는 서버 (NFS 할당량) ----------

    [Fact]
    public async Task 정상_서버에서는_바꿔치기와_새_파일이_그대로_올라간다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        await Upload(c, "/d/a");
        await Upload(c, "/d/new");
        Assert.Equal(New, s.Files["/d/a"]);
        Assert.Equal(New, s.Files["/d/new"]);
        Assert.Equal(["/d/a", "/d/new"], s.Files.Keys.Order());
    }

    [Fact]
    public async Task 임시_파일을_닫다_실패하면_원본을_바꾸지_않고_실패로_알린다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        s.LoseOnClose = _ => true;
        await Assert.ThrowsAsync<SftpException>(() => Upload(c, "/d/a"));
        Assert.Equal(Old, s.Files["/d/a"]);
        Assert.Single(s.Files);   // 임시 파일도 지웠다
    }

    [Fact]
    public async Task 새_파일을_닫다_실패하면_지우고_실패로_알린다()
    {
        var (c, s) = FakeSftp.Create();
        s.LoseOnClose = _ => true;
        await Assert.ThrowsAsync<SftpException>(() => Upload(c, "/d/new"));
        Assert.Empty(s.Files);
    }

    [Fact]
    public async Task 바로_덮어쓴_원본을_닫다_실패하면_되돌린다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        SftpPanel.MarkSwapReplaceUnsupported(c);
        var closes = 0;
        s.LoseOnClose = _ => ++closes == 1;   // 되돌리기는 된다
        var trace = new OverwriteTrace { KnownOriginal = Old };
        await Assert.ThrowsAsync<SftpException>(() => Upload(c, "/d/a", trace));
        Assert.True(trace.Restored);
        Assert.Equal(Old, s.Files["/d/a"]);
    }

    [Fact]
    public async Task 닫기까지_성공으로_답해도_크기가_다르면_원본을_바꾸지_않는다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        s.LoseOnClose = _ => true;
        s.CloseAnswersOk = true;
        var ex = await Assert.ThrowsAsync<IOException>(() => Upload(c, "/d/a"));
        Assert.Contains(New.Length.ToString(), ex.Message);
        Assert.Equal(Old, s.Files["/d/a"]);
        Assert.Single(s.Files);
    }

    [Fact]
    public async Task 쓰다_실패하면_닫기_실패가_아니라_쓰기_실패를_알린다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        s.LoseOnClose = _ => true;
        s.WriteError = () => new SftpPermissionDeniedException("write");
        await Assert.ThrowsAsync<SftpPermissionDeniedException>(() => Upload(c, "/d/a"));
        Assert.Equal(Old, s.Files["/d/a"]);
    }

    // ---------- g-02: 느린 회선 ----------

    [Fact]
    public void 원본에_쓰는_동안은_전체_시간이_아니라_멈춘_시간으로_끊는다()
    {
        var clock = new ManualClock();
        using var limit = new SftpPanel.EditUploadLimit(40L * 1024 * 1024, clock);   // 760초
        limit.Stage(40L * 1024 * 1024);
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(100));   // 모두 2,000초 — 전체 제한보다 훨씬 길다
            limit.Moved();
        }
        Assert.False(limit.Source.IsCancellationRequested);
        clock.Advance(ServerWriteGuard.App.StallLimit + TimeSpan.FromSeconds(1));
        Assert.True(limit.Source.IsCancellationRequested);
    }

    [Fact]
    public async Task 나아감은_원본에_바로_쓸_때만_알린다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        var moved = 0;
        await Upload(c, "/d/a", new OverwriteTrace { OnMoved = () => Interlocked.Increment(ref moved) });
        Assert.Equal(0, moved);   // 임시 파일 — 끊겨도 원본은 그대로라 예전처럼 전체 시간으로 잰다
        SftpPanel.MarkSwapReplaceUnsupported(c);
        await Upload(c, "/d/a", new OverwriteTrace { KnownOriginal = Old, OnMoved = () => Interlocked.Increment(ref moved) });
        Assert.Equal((New.Length + FakeSftp.Chunk - 1) / FakeSftp.Chunk, moved);
    }

    // ---------- g-03: 다른 파일 시스템을 가리키는 링크 ----------

    [Fact]
    public async Task 다른_파일_시스템의_링크를_거듭_저장해도_다른_파일은_계속_바꿔치기한다()
    {
        var (c, s) = FakeSftp.Create();
        foreach (var n in new[] { "1", "2" }) { s.Files["/mnt/" + n] = Old; s.Links["/d/link" + n] = "/mnt/" + n; }
        s.Files["/d/a"] = Old;
        s.RenameError = to => to.StartsWith("/mnt/") ? new SftpException(StatusCode.Failure, "Failure") : null;
        for (var i = 0; i < 3; i++)
            foreach (var n in new[] { "1", "2" })
                await Upload(c, "/d/link" + n, new OverwriteTrace { KnownOriginal = Old }, noFollow: false);
        Assert.Equal(New, s.Files["/mnt/1"]);
        Assert.Equal(4, s.Renames);   // 링크마다 두 번 거절된 뒤로는 그 파일만 바로 덮어쓴다
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(c));
        await Upload(c, "/d/a");
        Assert.Equal(5, s.Renames);
        Assert.Equal(New, s.Files["/d/a"]);
    }

    [Fact]
    public void 같은_파일의_거듭된_실패는_그_파일만_서로_다른_파일의_실패는_연결을_기억한다()
    {
        var failure = new SftpException(StatusCode.Failure, "Failure");
        var one = new object();
        for (var i = 0; i < 3; i++) Assert.False(SftpPanel.RecordSwapFailure(one, failure, "/etc/hosts"));
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(one, "/etc/hosts"));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(one, "/etc/other"));
        SftpPanel.RecordSwapSuccess(one, "/etc/other");   // 다른 파일이 됐다고 이 파일도 되는 것은 아니다
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(one, "/etc/hosts"));

        var two = new object();
        Assert.False(SftpPanel.RecordSwapFailure(two, failure, "/a"));
        Assert.True(SftpPanel.RecordSwapFailure(two, failure, "/b"));
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(two, "/c"));
    }

    // ---------- 9라운드 g-01: 멈춘 서버에서 취소한 Claude 의 자기 연결 ----------

    private sealed class TerminalChannel() : SftpClient("127.0.0.1", "u", "p"), ISharedConnection { public object SharedSession => this; }

    private static Socket FakeSocket(BaseClient client)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var session = Loop4SftpTests.FakeSession(client);
        session.GetType().GetField("_socket", Any)!.SetValue(session, socket);
        return socket;
    }

    [Fact]
    public async Task 취소한_뒤_나아가지_않는_자기_연결은_끊고_터미널_연결은_끊지_않는다()
    {
        long now = 0;
        var g = new ServerWriteGuard { StallLimit = TimeSpan.FromMilliseconds(20), Now = () => Volatile.Read(ref now) };
        var own = new SftpClient("127.0.0.1", "u", "p");
        var shared = new TerminalChannel();
        using var ownSocket = FakeSocket(own);
        using var sharedSocket = FakeSocket(shared);
        using var cancel = new CancellationTokenSource();
        using var w1 = g.Begin(own, "/a");
        using var w2 = g.Begin(shared, "/b");
        using var cutShared = SshSocket.AbortIfStalledAfter(shared, cancel.Token, g);
        using var cutOwn = SshSocket.AbortIfStalledAfter(own, cancel.Token, g);
        cancel.Cancel();
        Assert.False(ownSocket.SafeHandle.IsClosed);   // 시계가 멈춰 있는 동안은 나아가는 쓰기로 본다
        await Closed(ownSocket, () => Interlocked.Add(ref now, 60_000));   // 감시가 언제 시작했든 시계는 그 뒤로도 간다
        Assert.False(sharedSocket.SafeHandle.IsClosed);
    }

    [Fact]
    public async Task 보호_밖에서_멈춘_작업도_취소하면_끊고_끝난_작업의_연결은_건드리지_않는다()
    {
        var g = new ServerWriteGuard { StallLimit = TimeSpan.FromMilliseconds(20) };
        var stuck = new SftpClient("127.0.0.1", "u", "p");
        var done = new SftpClient("127.0.0.1", "u", "p");
        using var stuckSocket = FakeSocket(stuck);
        using var doneSocket = FakeSocket(done);
        using var cancel = new CancellationTokenSource();
        SshSocket.AbortIfStalledAfter(done, cancel.Token, g).Dispose();
        using var cut = SshSocket.AbortIfStalledAfter(stuck, cancel.Token, g);
        cancel.Cancel();
        await Closed(stuckSocket);
        Assert.False(doneSocket.SafeHandle.IsClosed);
    }

    private static async Task Closed(Socket s, Action? tick = null)
    {
        for (var i = 0; i < 6000 && !s.SafeHandle.IsClosed; i++)
        {
            tick?.Invoke();
            await Task.Delay(10);
        }
        Assert.True(s.SafeHandle.IsClosed);
    }

    /// <summary>손으로 돌리는 시계</summary>
    internal sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new ManualTimer(this, callback, state);
            t.Change(dueTime, period);
            lock (_timers) _timers.Add(t);
            return t;
        }
        public void Advance(TimeSpan by)
        {
            _now += by;
            List<ManualTimer> all;
            lock (_timers) all = [.. _timers];
            foreach (var t in all) t.FireIfDue();
        }
        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan? _due;
            public bool Change(TimeSpan dueTime, TimeSpan period) { _due = dueTime < TimeSpan.Zero ? null : clock._now + dueTime; return true; }
            public void FireIfDue() { if (_due <= clock._now) { _due = null; callback(state); } }
            public void Dispose() => _due = null;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }
}

/// <summary>메모리 SFTP 서버 — SSH.NET 의 ISftpSession 자리에 끼운다 (소켓 · 시간 없이 실제 SftpClient 로 돈다)</summary>
public class FakeSftp : DispatchProxy
{
    public const int Chunk = 32_000;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private readonly object _gate = new();
    private readonly Dictionary<int, (string Path, bool Wrote)> _handles = [];
    private readonly Dictionary<string, uint> _modes = [];
    private int _next;

    public Dictionary<string, byte[]> Files { get; } = [];
    public Dictionary<string, string> Links { get; } = [];
    /// <summary>내용을 쓴 파일을 닫을 때 그 내용을 잃는가</summary>
    public Func<string, bool> LoseOnClose { get; set; } = _ => false;
    public bool CloseAnswersOk { get; set; }
    public Func<Exception>? WriteError { get; set; }
    public Func<string, Exception?> RenameError { get; set; } = _ => null;
    public int Renames { get; private set; }
    /// <summary>내용을 쓴 파일을 닫는 데 걸리는 시간 — 그 요청의 응답 제한보다 길면 (기다리지 않고 바로) 시간 초과가 된다</summary>
    public TimeSpan CloseTakes { get; set; }
    /// <summary>닫기가 시간 초과된 뒤로는 다른 요청에도 답하지 않는가</summary>
    public bool StuckAfterLateClose { get; set; }
    /// <summary>열기 요청이 온 횟수 (멈춘 서버에 줄만 선 것도)</summary>
    public int Opens { get; private set; }
    /// <summary>여는 요청의 답을 언제 주는가 — 서버는 받자마자 열고(만들고) 답만 늦는다</summary>
    public Func<Task>? OpenAnswer { get; set; }
    /// <summary>여는 요청(동기)을 서버가 처리한 뒤 답 대신 나는 오류</summary>
    public Func<string, Exception?> OpenError { get; set; } = _ => null;
    /// <summary>닫는 요청(비동기)의 답을 언제 주는가</summary>
    public Func<Task>? CloseAnswer { get; set; }
    /// <summary>지금 요청에 걸리는 응답 제한 (밀리초, 음수 = 없음)</summary>
    public int Timeout { get; private set; } = -1;
    private bool _stuck;

    public static (SftpClient Client, FakeSftp Server) Create()
    {
        var type = typeof(SftpClient).Assembly.GetType("Renci.SshNet.Sftp.ISftpSession", throwOnError: true)!;
        var proxy = DispatchProxy.Create(type, typeof(FakeSftp));
        var client = new SftpClient("127.0.0.1", "u", "p");
        typeof(SftpClient).GetField("_sftpSession", Any)!.SetValue(client, proxy);
        return (client, (FakeSftp)proxy);
    }

    private string Real(string p) => Links.GetValueOrDefault(p, p);

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        lock (_gate)
        {
            if (_stuck && m!.Name.StartsWith("RequestOpen")) Opens++;
            if (_stuck && m!.Name.StartsWith("Request") || _stuck && m!.Name == "GetCanonicalPath") throw new SshOperationTimeoutException("stuck");
            switch (m!.Name)
            {
                case "get_IsOpen": return true;
                case "get_OperationTimeout": return Timeout;
                case "set_OperationTimeout": Timeout = (int)a![0]!; return null;
                case "RequestWrite": Write((byte[])a![0]!, (int)(ulong)a[1]!, (byte[])a[2]!, (int)a[3]!, (int)a[4]!).GetAwaiter().GetResult(); return null;
                case "GetCanonicalPath": return Real((string)a![0]!);
                case "RequestLStat": return Stat((string)a![0]!);
                case "RequestSetStat": _modes[(string)a![0]!] = SftpRaw.ModeOf((SftpFileAttributes)a[1]!) & 0xFFF; return null;
                case "RequestOpen":
                    var opened = Open((string)a![0]!, a[1]!.ToString()!);
                    return OpenError((string)a[0]!) is { } late ? throw late : opened;
                case "RequestOpenAsync":
                    try
                    {
                        var handle = Open((string)a![0]!, a[1]!.ToString()!);
                        return OpenAnswer?.Invoke() is { } answer ? Late(handle, answer, (CancellationToken)a[2]!) : Task.FromResult(handle);
                    }
                    catch (Exception ex) { return Task.FromException<byte[]>(ex); }
                case "CalculateOptimalWriteLength": return (uint)Chunk;
                case "RequestWriteAsync": return Write((byte[])a![0]!, (int)(ulong)a[1]!, (byte[])a[2]!, (int)a[3]!, (int)a[4]!);
                case "RequestClose": if (Close((byte[])a![0]!) is { } e) throw e; return null;
                case "RequestCloseAsync": return Close((byte[])a![0]!) is { } ex2 ? Task.FromException(ex2) : CloseAnswer?.Invoke() ?? Task.CompletedTask;
                case "RequestRemove":
                    if (!Files.Remove((string)a![0]!)) throw new SftpPathNotFoundException("gone");
                    return null;
                case "RequestPosixRename":
                    Renames++;
                    if (RenameError((string)a![1]!) is { } no) throw no;
                    Files.Remove((string)a[0]!, out var data);
                    Files[(string)a[1]!] = data!;
                    return null;
                default:
                    var r = m.ReturnType;
                    return r.IsValueType && r != typeof(void) ? Activator.CreateInstance(r) : null;
            }
        }
    }

    private static async Task<byte[]> Late(byte[] handle, Task answer, CancellationToken ct)
    {
        await answer.WaitAsync(ct);
        return handle;
    }

    private object Stat(string p)
    {
        var link = Links.ContainsKey(p);
        if (!link && !Files.ContainsKey(p)) throw new SftpPathNotFoundException("gone");
        var mode = (link ? 0xA000u : 0x8000u) | _modes.GetValueOrDefault(p, 0x1A4u);
        return Activator.CreateInstance(typeof(SftpFileAttributes), Any, null,
            [DateTime.UnixEpoch, DateTime.UnixEpoch, link ? 0L : Files[p].LongLength, 1000, 1000, mode, null], null)!;
    }

    private byte[] Open(string path, string flags)
    {
        Opens++;
        var p = Real(path);
        var names = flags.Split(", ");
        if (names.Contains("CreateNew") && Files.ContainsKey(p)) throw new SftpException(StatusCode.Failure, "Failure");
        if (!Files.ContainsKey(p) || names.Contains("Truncate")) Files[p] = [];
        _handles[++_next] = (p, false);
        return BitConverter.GetBytes(_next);
    }

    private Task Write(byte[] handle, int at, byte[] data, int from, int count)
    {
        if (WriteError?.Invoke() is { } ex) return Task.FromException(ex);
        var id = BitConverter.ToInt32(handle);
        var p = _handles[id].Path;
        _handles[id] = (p, true);
        var f = Files[p];
        if (f.Length < at + count) Array.Resize(ref f, at + count);
        Array.Copy(data, from, f, at, count);
        Files[p] = f;
        return Task.CompletedTask;
    }

    private Exception? Close(byte[] handle)
    {
        _handles.Remove(BitConverter.ToInt32(handle), out var h);
        if (!h.Wrote) return null;
        var lost = LoseOnClose(h.Path);
        if (lost) Files[h.Path] = [];
        if (Timeout >= 0 && CloseTakes.TotalMilliseconds > Timeout)
        {
            _stuck = StuckAfterLateClose;
            return new SshOperationTimeoutException("close");
        }
        if (!lost) return null;
        return CloseAnswersOk ? null : new SftpException(StatusCode.Failure, "Failure");
    }
}
