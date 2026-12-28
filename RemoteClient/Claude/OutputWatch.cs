using System;
using System.Linq;

namespace Nubis;

/// <summary>
/// wait_for_output 의 pattern 이 새로 나타났는지 판단한다 (화면을 마지막 scan 줄씩 읽어 비교). 시작 때 이미 있던 일치는 세지 않는다
/// </summary>
internal sealed class OutputWatch(string start, string pattern, bool regex, int scan)
{
    private readonly int _baseline = McpHelpers.CountMatches(start, pattern, regex);
    private readonly string[] _start = Lines(start);
    private string _prev = start;
    // 일치 수가 시작보다 줄어든 적이 있는가 — clear 등으로 화면이 지워져 개수 비교만으로는 새 일치를 놓친다
    private bool _erased;

    private static string[] Lines(string s) => s.Replace("\r", "").Split('\n');

    /// <summary>지금 화면에 새 일치가 있는가</summary>
    public bool Seen(string now)
    {
        var prev = _prev;
        _prev = now;
        var count = McpHelpers.CountMatches(now, pattern, regex);
        if (count > _baseline) return true;
        var lines = Lines(now);
        // 창이 꽉 차 오래된 줄이 밀려나면 전체 개수로는 놓치므로 지난번 화면 뒤에 새로 붙은 부분만 따로 센다
        if (lines.Length >= scan) return McpHelpers.CountNewMatches(prev, now, pattern, regex) > 0;
        if (count < _baseline) _erased = true;
        if (!_erased || count == 0) return false;
        // 화면이 지워졌다: 시작보다 짧아졌으면(clear) 처음 달라진 줄부터 모두 새 출력으로 본다 — 같은 명령을 다시 돌리면 같은 자리에 같은 글자가 나올 수 있다.
        // 길이가 그대로면 같은 자리의 같은 줄은 옛 일치다 (한 줄만 지움 · less 를 닫아 돌아온 화면)
        var fresh = lines.Length < _start.Length
            ? lines.Skip(lines.Zip(_start).TakeWhile(p => string.Equals(p.First, p.Second, StringComparison.Ordinal)).Count())
            : lines.Where((l, i) => i >= _start.Length || !string.Equals(l, _start[i], StringComparison.Ordinal));
        return McpHelpers.CountMatches(string.Join("\n", fresh), pattern, regex) > 0;
    }
}
