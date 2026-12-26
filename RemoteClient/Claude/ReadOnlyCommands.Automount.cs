// sh: autofs 의 /net/호스트 (-hosts 맵)에 닿는 경로 판정 — 열어 보기만 해도 그 이름을 DNS 로 풀고 NFS 로 접속한다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // 이름 조회 대상 규칙(Egress.cs)과 같은 이유로 /net/<이름> 은 자동 승인하지 않는다. 앞부분 글자만 보면 와일드카드(/n?t) · 심볼릭 링크(/proc/self/root/net) ·
    // 링크를 거친 ..(/var/run/../net) · 모르는 현재 폴더(cd /; ls net/x)로 지나가므로, 닿을 수 있으면 거부한다. 서버에만 있는 다른 링크는 문자열로 알 수 없다

    /// <summary>파일이 아닌 낱말이 거의 없어 상대 경로도 /net 으로 이어지는지 보는 명령 (내용을 읽는 명령은 파일 인자만 따로 본다)</summary>
    private static bool TakesPathArgs(string cmd) => cmd is "cd" or "findmnt" || (ShMetaOnly.Contains(cmd) && cmd is not ("echo" or "printf"));

    /// <summary>한 구간의 인자 중 /net/호스트 에 닿을 수 있는 첫 낱말 (없으면 null)</summary>
    private static string? ShAutomountArg(string cmd, List<string> a, HashSet<string> bareGlobs)
    {
        var files = cmd == "tr" ? new List<string>() : ShReadSpecs.TryGetValue(cmd, out var spec) ? ShReadOperands(spec, a, out _) : null;
        foreach (var x in a)
        {
            var glob = bareGlobs.Contains(x);   // 셸이 펼치면서 그 폴더를 연다 (echo /net/x/*) — 검색어 자리여도 본다
            var isOption = x.StartsWith('-');
            if (files != null && !glob && !isOption && !files.Contains(x)) continue;   // 검색어 · awk 프로그램 · 문자 집합은 경로가 아니다
            var relative = glob || files != null || TakesPathArgs(cmd);
            var cands = DevCandidates(x);
            if (isOption && x.Length > 2 && x[1] != '-' && x[2] != '/' && x.Contains('/')) cands = cands.Append(x[2..]);   // -fnet/x
            if (cands.Any(c => ReachesAutomount(c, _shCwd, relative, cd: cmd == "cd"))) return x;
        }
        return null;
    }

    /// <summary>
    /// 경로가 /net/이름 에 닿을 수 있다. cwd 는 아는 현재 폴더(모르면 null — 상대 경로의 첫 이름이 net 이면 닿을 수 있다고 본다),
    /// relative=false 면 상대 경로는 경로로 보지 않는다. cd 는 /net 자체로 옮기는 것도 포함 (다음 구간의 상대 경로가 호스트 이름이 된다)
    /// </summary>
    internal static bool ReachesAutomount(string raw, string? cwd = null, bool relative = true, bool cd = false)
    {
        var p = ExpandHomeVar(raw);
        var home = p.StartsWith('~');
        if (home) { var s = p.IndexOf('/'); p = s < 0 ? "" : p[(s + 1)..]; cwd = null; }   // 집 폴더가 / 인 계정도 있다 (nobody) → 모르는 폴더 기준과 같다
        var abs = !home && p.StartsWith('/');
        if (!abs && !relative) return false;
        var c = p.Split('/').Where(x => x.Length > 0 && x != ".").ToList();
        if (!abs && cwd != null) { c.InsertRange(0, cwd.Split('/').Where(x => x.Length > 0)); abs = true; }

        var inProc = !abs || (c.Count > 0 && (GlobMayBe(c[0], "proc") || GlobMayBe(c[0], "dev")));
        var up = false;
        for (var i = 0; i < c.Count; i++)
        {
            if (GlobMayBe(c[i], "..")) { up = true; continue; }
            if (!GlobMayBe(c[i], "net") || (!cd && i + 1 >= c.Count)) continue;
            if (i == 0 || up) return true;   // 링크 뒤의 .. 는 글자대로 접히지 않는다 (/var/run/../net = /net) → .. 뒤의 net 은 모두 거부
            // /proc/<pid>/root · cwd · fd/N 은 다른 폴더로 가는 링크다 (/root/net 은 보통 폴더)
            if (inProc && !(abs && i == 1) && (GlobMayBe(c[i - 1], "root") || GlobMayBe(c[i - 1], "cwd") || (i >= 2 && GlobMayBe(c[i - 2], "fd")))) return true;
        }
        return false;
    }

    /// <summary>경로 조각이 이 이름이거나, 와일드카드가 이 이름으로 펼쳐질 수 있다. [ … ] 는 해석이 갈릴 수 있어([[:alpha:]]) 무엇이든 될 수 있다고 본다</summary>
    private static bool GlobMayBe(string part, string name)
    {
        if (part.IndexOfAny(GlobChars) < 0) return part == name;
        if (name == ".." && part[0] is not ('.' or '[')) return false;   // * · ? 는 점으로 시작하는 이름을 건너뛴다
        var sb = new StringBuilder("^");
        for (var i = 0; i < part.Length; i++)
        {
            var end = part[i] == '[' ? part.LastIndexOf(']') : -1;
            if (end > i) { sb.Append(".+"); i = end; }
            else sb.Append(part[i] switch { '*' => ".*", '?' => ".", var ch => Regex.Escape(ch.ToString()) });
        }
        return Regex.IsMatch(name, sb.Append(@"\z").ToString(), RegexOptions.CultureInvariant);
    }
}
