using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

/// <summary>
/// 지금 멈추면 서버의 파일이 반쯤 쓰인 채 남는 쓰기(원본에 바로 덮어쓰기와 그 되돌리기 · 새 파일 만들기)를 센다 (UI · 연결 독립).
/// 앱이 끝나는 길은 모두 <see cref="TryStop"/> 이 true 가 된 뒤(새 쓰기는 막혔고 하던 쓰기는 끝남)에만 프로세스를 끝낸다 —
/// 기다릴 수 없으면 쓰기를 시작하지 않는다. 임시 이름으로 올려 바꿔치기하는 저장은 원본이 그대로라 세지 않는다
/// </summary>
internal sealed class ServerWriteGuard
{
    /// <summary>앱 전체에서 하나 — 한 번 막으면 되돌리지 않는다 (앱이 끝나는 중). 테스트는 따로 만든 것을 넘긴다</summary>
    public static ServerWriteGuard App { get; } = new();

    /// <summary>
    /// 연결을 닫을 때 하던 쓰기를 기다리는 한도 — 쓰기가 이만큼 한 조각도 나아가지 않으면 그만 기다린다 (전체 시간이 아니다: 느려도 나아가는 쓰기는 끝까지 기다린다).
    /// 요청 하나의 응답 제한(<see cref="SharedSftpClient.RequestTimeout"/>)보다 길어야 한다
    /// </summary>
    internal TimeSpan StallLimit { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>지금 시각 (밀리초, 테스트만 바꾼다)</summary>
    internal Func<long> Now { get; init; } = () => Environment.TickCount64;

    private sealed class Entry(ServerWriteGuard guard, object? connection, string remote, bool newFile) : IDisposable
    {
        public readonly object? Connection = connection;
        /// <summary>쓰기가 얹혀 있는 터미널 연결 (자기 연결이면 null)</summary>
        public readonly object? Shared = (connection as ISharedConnection)?.SharedSession;
        public long Moved = guard.Now();
        public bool On(object c) => ReferenceEquals(Connection, c) || ReferenceEquals(Shared, c);
        public readonly string Remote = remote;
        public readonly bool NewFile = newFile;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose()
        {
            lock (guard._gate) guard._active.Remove(this);
            Done.TrySetResult();
        }
    }

    private readonly object _gate = new();
    private readonly List<Entry> _active = [];
    private bool _stopped;
    /// <summary>닫는 중인 연결 — 이 위에서는 새 쓰기를 시작하지 않는다</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> _closing = [];

    /// <summary>쓰기를 시작한다 — 원본을 건드리기 직전에 부르고, 되돌리기 · 지우기까지 끝난 뒤 Dispose. 앱이 끝나는 중이면 예외 (서버의 파일은 그대로)</summary>
    /// <param name="connection">쓰는 SFTP 연결 — 터미널 연결 위의 채널(<see cref="ISharedConnection"/>)이면 그 터미널 연결의 쓰기로도 센다</param>
    /// <param name="newFile">없던 파일을 만드는 쓰기 — 끊겨도 잃는 원래 내용은 없다</param>
    public IDisposable Begin(object? connection, string remote, bool newFile = false)
    {
        var e = new Entry(this, connection, remote, newFile);
        lock (_gate)
        {
            if (_stopped) throw new IOException(L.T("앱을 닫는 중이라 서버의 파일에 쓰기를 시작하지 않았습니다. 서버의 파일은 그대로입니다."));
            if ((connection != null && _closing.TryGetValue(connection, out _)) || (e.Shared != null && _closing.TryGetValue(e.Shared, out _)))
                throw new IOException(L.T("탭의 연결을 닫는 중이라 서버의 파일에 쓰기를 시작하지 않았습니다. 서버의 파일은 그대로입니다."));
            _active.Add(e);
        }
        return e;
    }

    /// <summary>이 연결의 쓰기가 나아갔다 (한 조각을 서버가 받음) — <see cref="FinishAsync"/> 가 멈춘 쓰기와 느린 쓰기를 가린다</summary>
    public void Moved(object connection)
    {
        lock (_gate)
            foreach (var e in _active)
                if (ReferenceEquals(e.Connection, connection)) e.Moved = Now();
    }

    /// <summary>
    /// 연결을 닫기 직전에 부른다: 그 연결에서 새 쓰기를 시작하지 못하게 하고, 하던 쓰기(되돌리기 · 지우기까지)가 끝나길 기다린다.
    /// true = 모두 끝남. false = <see cref="StallLimit"/> 동안 나아가지 않음(서버가 연결을 살려 둔 채 읽지 않는 경우 등) — 더 기다려도 되돌릴 수 없다
    /// </summary>
    /// <param name="connection">SFTP 연결, 또는 그 채널들이 얹혀 있는 터미널 연결 (<see cref="SharedSftpClient.SessionOf"/>)</param>
    public Task<bool> FinishAsync(object connection)
    {
        lock (_gate) _closing.AddOrUpdate(connection, connection);
        return WhenIdleOrStalledAsync(connection);
    }

    /// <summary>이 연결에서 하던 쓰기가 끝나길 기다린다 (새 쓰기는 막지 않는다). <see cref="StallLimit"/> 동안 나아가지 않으면 false</summary>
    public async Task<bool> WhenIdleOrStalledAsync(object connection)
    {
        var from = Now();
        while (true)
        {
            List<Task> waits;
            long moved;
            lock (_gate)
            {
                var on = _active.Where(e => e.On(connection)).ToList();
                if (on.Count == 0) return true;
                waits = on.Select(e => (Task)e.Done.Task).ToList();
                moved = on.Max(e => e.Moved);
            }
            var left = StallLimit - TimeSpan.FromMilliseconds(Now() - Math.Max(from, moved));
            if (left <= TimeSpan.Zero) return false;
            await Task.WhenAny(Task.WhenAll(waits), Task.Delay(left)).ConfigureAwait(false);
        }
    }

    /// <summary>이제부터 새 쓰기를 시작하지 못하게 한다. 하던 쓰기가 없으면 true — 그때부터는 언제 끝나도 안전하다</summary>
    public bool TryStop()
    {
        lock (_gate) { _stopped = true; return _active.Count == 0; }
    }

    /// <summary>이 연결에서 하던 쓰기가 있는가</summary>
    public bool IsWriting(object connection) { lock (_gate) return _active.Any(e => e.On(connection)); }

    /// <summary>쓰고 있는 서버 파일들</summary>
    public IReadOnlyList<string> Writing { get { lock (_gate) return _active.Select(e => e.Remote).ToList(); } }

    /// <summary>하던 쓰기가 모두 끝날 때까지 — 한도는 부르는 쪽이 둔다</summary>
    /// <param name="connection">이 연결의 쓰기만 (null = 모두)</param>
    /// <param name="originalsOnly">원래 있던 파일을 덮어쓰는 것만</param>
    public async Task WhenIdleAsync(object? connection = null, bool originalsOnly = false)
    {
        while (true)
        {
            List<Task> waits;
            lock (_gate)
                waits = _active.Where(e => (connection == null || e.On(connection)) && !(originalsOnly && e.NewFile))
                    .Select(e => (Task)e.Done.Task).ToList();
            if (waits.Count == 0) return;
            await Task.WhenAll(waits).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 닫기를 미룰 수 없을 때(Windows 로그오프 · 다시 시작): 새 쓰기를 막고, 하던 쓰기는 부른 스레드를 붙잡고 최대 max 기다린다.
    /// 쓰기는 UI 스레드 없이 끝까지 돈다 (<see cref="SftpPanel.UploadOneAsync"/>). 모두 끝났으면 true
    /// </summary>
    public bool StopAndWait(TimeSpan max, bool originalsOnly)
    {
        if (TryStop()) return true;
        return Task.Run(() => WhenIdleAsync(originalsOnly: originalsOnly)).Wait(max);
    }
}

/// <summary>다른 연결 위에 채널만 연 SFTP 연결 — 그 연결이 닫히면 이것의 쓰기도 끊긴다</summary>
internal interface ISharedConnection
{
    /// <summary>얹혀 있는 연결 (비교용)</summary>
    object SharedSession { get; }
}
