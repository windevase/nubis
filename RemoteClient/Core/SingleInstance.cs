using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace Nubis;

/// <summary>
/// 데이터 폴더(AppPaths.RootDir)당 한 인스턴스: 이름 있는 Mutex(폴더 경로 해시) + 명령줄을 넘기는 이름 있는 파이프.
/// NUBIS_DATA_DIR 로 다른 폴더를 쓰는 테스트 인스턴스는 이름이 달라 같이 뜬다. 계정별 프로필은 RootDir 아래라 함께 잠긴다.
/// 파이프는 같은 Windows 사용자만 연결할 수 있다 (CurrentUserOnly).
/// </summary>
internal static class SingleInstance
{
    private static IDisposable? _held;   // 프로세스가 끝날 때까지 잡고 있는다 (끝나면 OS 가 풀어 준다)

    /// <summary>다른 사용자가 뮤텍스 이름을 먼저 차지했을 때만 대신 쓰는, 데이터 폴더 안의 잠금 파일</summary>
    internal const string LockFileName = ".nubis.lock";
    private const int MaxMessage = 64 * 1024;

    /// <summary>폴더 경로 → 이름 (대소문자·끝 구분자 무시)</summary>
    internal static string Id(string rootDir)
    {
        var norm = Path.GetFullPath(rootDir).TrimEnd('\\', '/').ToUpperInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(norm));
        return "Nubis-" + Convert.ToHexString(hash, 0, 12);
    }

    /// <summary>
    /// 이 프로세스가 그 폴더의 주인이 되면 true. waitMs 동안 이전 인스턴스가 끝나기를 기다린다 (재시작).
    /// Global\ 이름: 같은 Windows 사용자가 콘솔과 RDP 등 다른 세션에서 같은 폴더로 두 개를 띄우지 못하게 (파이프 이름도 세션 구분이 없다).
    /// 뮤텍스는 일반 사용자도 Global\ 에 만들 수 있지만, 막힌 환경이면 Local\ 로 물러선다.
    /// </summary>
    public static bool TryAcquire(string rootDir, int waitMs)
    {
        if (!TryAcquire(rootDir, waitMs, IsOurs, out var held)) return false;
        _held = held;
        return true;
    }

    /// <summary>
    /// 이름은 폴더 경로에서 계산할 수 있어, 같은 PC 의 다른 사용자가 그 이름의 뮤텍스를 먼저 만들어 쥐고 앱이 시작되지 못하게 할 수 있다.
    /// 그래서 소유자가 우리(현재 사용자 · 관리자)가 아닌 뮤텍스와 그 이름의 다른 개체(이벤트 등)는 무시하고 데이터 폴더 안의 잠금 파일로 한 인스턴스를 지킨다.
    /// </summary>
    internal static bool TryAcquire(string rootDir, int waitMs, Func<Mutex, bool> isOurs, out IDisposable? held)
    {
        held = null;
        var deadline = Environment.TickCount64 + waitMs;
        Mutex m;
        try
        {
            try { m = new Mutex(false, @"Global\" + Id(rootDir)); }
            catch (UnauthorizedAccessException) { m = new Mutex(false, @"Local\" + Id(rootDir)); }
        }
        // 같은 이름의 이벤트·세마포어 등 다른 종류의 개체가 있다 — 우리는 뮤텍스만 만들므로 남이 차지한 것이다
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            return TryLockFile(rootDir, deadline, keep: true, out held);
        }
        if (!isOurs(m))
        {
            m.Dispose();
            return TryLockFile(rootDir, deadline, keep: true, out held);
        }
        bool owned;
        try { owned = m.WaitOne(waitMs); }
        catch (AbandonedMutexException) { owned = true; }   // 이전 인스턴스가 비정상 종료 — 잠금은 넘겨받음
        if (!owned) { m.Dispose(); return false; }
        // 남의 뮤텍스 때문에 잠금 파일로 시작한 인스턴스가 아직 떠 있을 수 있다
        if (File.Exists(Path.Combine(rootDir, LockFileName)) && !TryLockFile(rootDir, deadline, keep: false, out _))
        {
            m.ReleaseMutex();
            m.Dispose();
            return false;
        }
        held = m;
        return true;
    }

    /// <summary>
    /// 우리(현재 사용자 · 관리자 권한으로 실행한 나)가 만든 뮤텍스인가. 소유자는 언제나 자기 뮤텍스의 소유자를 읽을 수 있으므로,
    /// 접근 거부로 읽지 못하면 다른 사용자가 읽지 못하게 만들어 둔 것이다
    /// </summary>
    internal static bool IsOurs(Mutex m)
    {
        try { return m.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || DataDirGuard.IsTrusted(owner); }
        catch (UnauthorizedAccessException) { return false; }
        catch { return true; }   // 그 밖의 이유로 확인할 수 없으면 예전처럼 뮤텍스를 따른다
    }

    /// <summary>다른 프로세스가 잠금 파일을 쥐고 있으면 deadline 까지 기다리고, 그래도 쥐고 있으면 false. 파일을 만들 수 없는 폴더면 잠금 없이 true</summary>
    private static bool TryLockFile(string rootDir, long deadline, bool keep, out IDisposable? held)
    {
        held = null;
        while (true)
        {
            try
            {
                // 닫히면(비정상 종료 포함) OS 가 지운다
                var fs = new FileStream(Path.Combine(rootDir, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                if (keep) held = fs;
                else fs.Dispose();
                return true;
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))   // ERROR_SHARING_VIOLATION
            {
                if (Environment.TickCount64 >= deadline) return false;
                Thread.Sleep(100);
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// 실행 중인 인스턴스가 닫히는 중일 때: 잠금을 짧게 기다리고, 그래도 얻지 못하면 명령줄을 다시 넘겨 본다 —
    /// 함께 기다리던 다른 실행이 먼저 시작했으면 그쪽이 받는다 (잠금만 끝까지 기다리면 명령줄이 사라지고 틀린 안내가 뜬다)
    /// </summary>
    internal static ClosingWait WaitWhileClosing(Func<int, bool> tryAcquire, Func<ForwardResult> forward, int totalMs, int stepMs = 1000)
    {
        var deadline = Environment.TickCount64 + totalMs;
        while (true)
        {
            if (tryAcquire(stepMs)) return ClosingWait.Acquired;
            if (forward() == ForwardResult.Delivered) return ClosingWait.Delivered;
            if (Environment.TickCount64 >= deadline) return ClosingWait.TimedOut;
        }
    }

    /// <summary>받는 쪽이 처리를 시작했다고 알릴 때까지 기다리는 시간</summary>
    private const int AckTimeoutMs = 5000;

    /// <summary>
    /// 실행 중인 인스턴스에 명령줄을 넘긴다. 형식: 길이(4바이트, little-endian) + UTF-8 본문('\0' 구분) → 받는 쪽이 응답 1바이트(<see cref="ForwardReply"/>).
    /// 응답이 없거나 0 이면 NoResponse (멈췄거나 창 없이 남은 프로세스) — 조용히 "성공" 으로 끝나지 않게.
    /// </summary>
    public static ForwardResult Forward(string rootDir, string[] args)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join('\0', args));
        if (bytes.Length > MaxMessage) return ForwardResult.NoServer;
        System.IO.Pipes.NamedPipeClientStream client;
        try
        {
            client = new System.IO.Pipes.NamedPipeClientStream(".", Id(rootDir) + "-args", System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.PipeOptions.CurrentUserOnly | System.IO.Pipes.PipeOptions.Asynchronous);
        }
        catch { return ForwardResult.NoServer; }
        using (client)
        {
            // 파이프가 없을 때도 시간 초과로 끝나 "없음" 과 "바쁨" 을 구분할 수 없다 — 둘 다 NoServer (실행 중 안내).
            // 멈춘 프로세스도 파이프 스레드는 살아 있어 연결은 되므로, 그 경우는 아래 응답 대기에서 NoResponse 가 된다
            try { client.Connect(3000); }
            catch { return ForwardResult.NoServer; }
            try
            {
                // 받는 쪽이 창을 앞으로 가져올 수 있게 (백그라운드 프로세스는 포그라운드를 가져올 수 없다)
                AllowSetForegroundWindow(-1);
                using var cts = new CancellationTokenSource(AckTimeoutMs);
                client.WriteAsync(BitConverter.GetBytes(bytes.Length), cts.Token).AsTask().GetAwaiter().GetResult();
                client.WriteAsync(bytes, cts.Token).AsTask().GetAwaiter().GetResult();
                client.FlushAsync(cts.Token).GetAwaiter().GetResult();
                var ack = new byte[1];
                var n = client.ReadAsync(ack, cts.Token).AsTask().GetAwaiter().GetResult();
                return n != 1 ? ForwardResult.NoResponse : (ForwardReply)ack[0] switch
                {
                    ForwardReply.Accepted => ForwardResult.Delivered,
                    ForwardReply.Closing => ForwardResult.Closing,
                    _ => ForwardResult.NoResponse,
                };
            }
            catch { return ForwardResult.NoResponse; }
        }
    }

    /// <summary>받는 쪽: 연결한 클라이언트가 명령줄을 다 보낼 때까지 기다리는 최대 시간</summary>
    private const int ReadTimeoutMs = 5000;

    /// <summary>count 바이트를 다 읽으면 true. 시간 초과·연결 끊김이면 false (연결만 하고 보내지 않는 클라이언트가 서버를 붙잡지 못하게)</summary>
    private static bool ReadExactly(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        var read = 0;
        try
        {
            while (read < count)
            {
                var n = s.ReadAsync(buf.AsMemory(read, count - read), ct).AsTask().GetAwaiter().GetResult();
                if (n <= 0) return false;
                read += n;
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return false; }
        return true;
    }

    /// <summary>
    /// 다른 인스턴스가 넘긴 명령줄을 받는다 (백그라운드 스레드에서 onArgs 호출).
    /// onArgs 의 결과를 응답 바이트로 돌려준다.
    /// </summary>
    public static void StartServer(string rootDir, Func<string[], ForwardReply> onArgs)
    {
        var name = Id(rootDir) + "-args";
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte,
                        System.IO.Pipes.PipeOptions.CurrentUserOnly | System.IO.Pipes.PipeOptions.Asynchronous);   // 읽기 시간 제한(취소)을 쓰려고 비동기 핸들
                    server.WaitForConnection();
                    using var readCts = new CancellationTokenSource(ReadTimeoutMs);
                    var head = new byte[4];
                    if (!ReadExactly(server, head, 4, readCts.Token)) continue;
                    var len = BitConverter.ToInt32(head, 0);
                    if (len < 0 || len > MaxMessage) continue;
                    var body = new byte[len];
                    if (!ReadExactly(server, body, len, readCts.Token)) continue;
                    var text = System.Text.Encoding.UTF8.GetString(body);
                    var reply = ForwardReply.NotHandled;
                    try { reply = onArgs(text.Length == 0 ? Array.Empty<string>() : text.Split('\0')); } catch { }
                    server.WriteByte((byte)reply);
                    server.Flush();
                    try { server.WaitForPipeDrain(); } catch { }
                }
                catch
                {
                    Thread.Sleep(1000);   // 파이프를 만들 수 없는 상태에서 헛돌지 않게
                }
            }
        })
        { IsBackground = true, Name = "Nubis single instance" };
        thread.Start();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}

/// <summary>SingleInstance.Forward 결과</summary>
internal enum ForwardResult
{
    /// <summary>실행 중인 인스턴스가 받아서 처리하기 시작함</summary>
    Delivered,
    /// <summary>파이프에 연결하지 못함 (받는 쪽이 아직 서버를 열지 않았거나 없음)</summary>
    NoServer,
    /// <summary>연결은 됐지만(또는 잠금은 잡혀 있는데) 응답이 없음 — 멈췄거나 창 없이 남은 프로세스</summary>
    NoResponse,
    /// <summary>실행 중인 인스턴스가 마지막 업로드를 기다리며 닫히는 중 — 끝나면 이쪽이 새로 시작한다</summary>
    Closing,
}

/// <summary>SingleInstance.WaitWhileClosing 결과: 잠금을 얻음 · 먼저 시작한 다른 실행이 명령줄을 받음 · 시간 초과</summary>
internal enum ClosingWait { Acquired, Delivered, TimedOut }

/// <summary>명령줄을 받은 쪽이 돌려주는 응답 바이트</summary>
internal enum ForwardReply : byte
{
    /// <summary>처리할 수 없음 (UI 가 멈췄거나 창 없이 남은 프로세스)</summary>
    NotHandled = 0,
    Accepted = 1,
    Closing = 2,
}
