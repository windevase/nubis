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

    private sealed class Entry(ServerWriteGuard guard, object? connection, string remote, bool newFile) : IDisposable
    {
        public readonly object? Connection = connection;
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

    /// <summary>쓰기를 시작한다 — 원본을 건드리기 직전에 부르고, 되돌리기 · 지우기까지 끝난 뒤 Dispose. 앱이 끝나는 중이면 예외 (서버의 파일은 그대로)</summary>
    /// <param name="newFile">없던 파일을 만드는 쓰기 — 끊겨도 잃는 원래 내용은 없다</param>
    public IDisposable Begin(object? connection, string remote, bool newFile = false)
    {
        var e = new Entry(this, connection, remote, newFile);
        lock (_gate)
        {
            if (_stopped) throw new IOException(L.T("앱을 닫는 중이라 서버의 파일에 쓰기를 시작하지 않았습니다. 서버의 파일은 그대로입니다."));
            _active.Add(e);
        }
        return e;
    }

    /// <summary>이제부터 새 쓰기를 시작하지 못하게 한다. 하던 쓰기가 없으면 true — 그때부터는 언제 끝나도 안전하다</summary>
    public bool TryStop()
    {
        lock (_gate) { _stopped = true; return _active.Count == 0; }
    }

    /// <summary>쓰고 있는 서버 파일들</summary>
    public IReadOnlyList<string> Writing { get { lock (_gate) return _active.Select(e => e.Remote).ToList(); } }

    /// <summary>하던 쓰기가 모두 끝날 때까지. 쓰기마다 자기 시간 제한이 있어 끝없이 기다리지는 않는다</summary>
    /// <param name="connection">이 연결의 쓰기만 (null = 모두)</param>
    /// <param name="originalsOnly">원래 있던 파일을 덮어쓰는 것만</param>
    public async Task WhenIdleAsync(object? connection = null, bool originalsOnly = false)
    {
        while (true)
        {
            List<Task> waits;
            lock (_gate)
                waits = _active.Where(e => (connection == null || ReferenceEquals(e.Connection, connection)) && !(originalsOnly && e.NewFile))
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
