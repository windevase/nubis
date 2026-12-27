using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

/// <summary>
/// 네트워크 공유(UNC · 네트워크 드라이브)가 제때 답하는지. 꺼진 서버나 VPN 밖의 공유는 여는 데 수십 초가 걸려 화면이 멈추므로, 링크를 따라 네트워크로 나가기 전에
/// 따로 띄운 스레드로 한 번 열어 보고 한도 안에 답하지 않으면 열지 않는다. 답했으면 "없음 · 접근 거부" 여도 true (여는 쪽이 곧바로 같은 답을 받는다)
/// </summary>
internal static class ShareProbe
{
    /// <summary>답을 기다리는 시간. 답하지 않는 공유 하나에 한 번만 기다린다</summary>
    internal static TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <summary>공유를 여는 동작 (테스트에서 바꿔 끼움)</summary>
    internal static Action<string> Touch = root => Directory.Exists(root);

    private static readonly Dictionary<string, (Task Task, long Started)> Probes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>답을 기다리지 않고 확인만 시작한다 — 여러 공유를 한꺼번에 시작해 두면 모두 꺼져 있어도 기다리는 시간은 하나와 같다</summary>
    internal static void Start(string path) => Probe(path);

    internal static bool Responds(string path)
    {
        var probe = Probe(path);
        var left = Limit - TimeSpan.FromMilliseconds(Environment.TickCount64 - probe.Started);
        return probe.Task.Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    private static (Task Task, long Started) Probe(string path)
    {
        var root = Path.GetPathRoot(path) is { Length: > 0 } r ? r : path;
        (Task Task, long Started) probe;
        lock (Probes)
            // 앞서 답하지 않은 확인이 아직 끝나지 않았으면 새로 띄우지 않는다 — 남은 시간(없으면 0)만 기다린다. 방금 답한 것도 다시 묻지 않는다
            if (!Probes.TryGetValue(root, out probe) || (probe.Task.IsCompleted && Environment.TickCount64 - probe.Started > Limit.TotalMilliseconds))
            {
                var touch = Touch;
                Probes[root] = probe = (Task.Factory.StartNew(() => { try { touch(root); } catch { } }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default),
                    Environment.TickCount64);
            }
        return probe;
    }
}
