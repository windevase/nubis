using System;
using System.Collections.Generic;

namespace Nubis;

/// <summary>
/// 신뢰 점검 한 번 동안 읽은 링크 대상과 권한을 기억한다. 링크마다 경로를 처음부터 다시 풀어, 링크가 많은 폴더(pnpm 의 node_modules)에서 같은 상위 폴더를 수천 번 읽게 된다.
/// 점검이 끝나면 버린다 — 다음 점검은 그때의 상태로 판단한다. 점검한 스레드에서만 보인다
/// </summary>
internal sealed class CheckMemo : IDisposable
{
    [ThreadStatic] private static CheckMemo? _current;

    // 대소문자를 구별하는 폴더(WSL)가 있어 적힌 그대로 비교한다
    private readonly Dictionary<string, string?> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, int Mask), bool> _grants = new();
    private readonly CheckMemo? _outer = _current;

    private CheckMemo() { }

    /// <summary>이 스레드에서 Dispose 할 때까지 기억한다</summary>
    internal static CheckMemo Begin() => _current = new CheckMemo();

    public void Dispose() => _current = _outer;

    internal static string? Link(string path, Func<string, string?> read)
    {
        if (_current is not { } memo) return read(path);
        if (!memo._links.TryGetValue(path, out var target)) memo._links[path] = target = read(path);
        return target;
    }

    internal static bool Grants(string path, int mask, Func<string, int, bool> read)
    {
        if (_current is not { } memo) return read(path, mask);
        if (!memo._grants.TryGetValue((path, mask), out var open)) memo._grants[(path, mask)] = open = read(path, mask);
        return open;
    }
}
