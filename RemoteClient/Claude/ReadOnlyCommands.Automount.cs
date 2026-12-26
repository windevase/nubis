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

    /// <summary>경로를 인자로 받지 않는 명령 — 상대 경로처럼 생긴 낱말(net/x)은 글자나 이름이다. 절대 경로는 이 명령들도 본다</summary>
    private static readonly HashSet<string> ShNoRelativePaths = new(StringComparer.Ordinal) { "echo", "printf", "kubectl", "docker", "podman", "dpkg", "dpkg-query", "apt-cache" };

    /// <summary>인자의 와일드카드를 스스로 파일 이름으로 펼치거나 그럴 수 있는 명령 (journalctl --file=GLOB) — 따옴표 안의 * 도 펼쳐진다고 본다</summary>
    private static readonly HashSet<string> ShSelfGlob = new(StringComparer.Ordinal) { "journalctl", "rpm", "whereis" };

    /// <summary>바로 뒤 값이 이름과 비교하는 패턴인 find 조건 — 그 경로를 열지 않는다 (-samefile · -newer 의 값은 연다)</summary>
    private static readonly HashSet<string> FindNamePatterns = new(StringComparer.Ordinal)
    {
        "-path", "-ipath", "-wholename", "-iwholename", "-name", "-iname", "-regex", "-iregex", "-lname", "-ilname",
    };

    /// <summary>
    /// 이름과 비교만 하는 패턴 자리다: find -path "*/x/*" · du --exclude="*/x/*".
    /// 값을 받는 시작 옵션(GNU -D · BSD -f) 뒤에서는 -path 가 그 옵션의 값이고 다음 낱말이 시작 폴더라 빼지 않는다 (find -D -path /net/x).
    /// 띄어 쓴 du --exclude 값도 같은 이유로 빼지 않는다 (du -d --exclude /net/x)
    /// </summary>
    private static bool IsNamePattern(string cmd, List<string> a, int i) => cmd switch
    {
        "find" => i > 0 && FindNamePatterns.Contains(a[i - 1]) && !(i > 1 && a[i - 2].StartsWith('-') && a[i - 2][^1] is 'D' or 'f'),
        "du" => a[i].StartsWith("--exclude=", StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>한 구간의 인자 중 /net/호스트 에 닿을 수 있는 첫 낱말 (없으면 null)</summary>
    private static string? ShAutomountArg(string cmd, List<string> a, HashSet<string> bareGlobs)
    {
        // sort 는 파일이 아닌 값(-T 폴더 · 묶음 · 약어)도 경로일 수 있고 나머지 값(-k · -t · -S)은 경로처럼 생기지 않는다 → 모든 낱말을 본다
        var files = cmd == "tr" ? new List<string>() : cmd != "sort" && ShReadSpecs.TryGetValue(cmd, out var spec) ? ShReadOperands(spec, a, out _) : null;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var glob = bareGlobs.Contains(x);   // 셸이 펼치면서 그 폴더를 연다 (echo /net/x/*) — 검색어 자리여도 본다
            var isOption = x.StartsWith('-');
            if (!glob && IsNamePattern(cmd, a, i)) continue;
            if (files != null && !glob && !isOption && !files.Contains(x)) continue;   // 검색어 · awk 프로그램 · 문자 집합은 경로가 아니다
            var relative = glob || !ShNoRelativePaths.Contains(cmd);
            var cands = DevCandidates(x);
            // 옵션 글자에 붙여 쓴 값: -fnet/x · -rT/net/x (묶음의 어디부터 값인지 명령마다 달라 첫 / 까지의 모든 자리를 본다)
            if (isOption && x.Length > 2 && x[1] != '-' && x.IndexOf('/') is > 1 and var slash) cands = cands.Concat(Enumerable.Range(2, slash - 1).Select(k => x[k..]));
            // 따옴표 안의 * 는 셸이 펼치지 않는다. ? · [ ] 는 따옴표 안이어도 펼쳐질 수 있다고 본다 (안전한 쪽)
            var literalStar = !glob && !ShSelfGlob.Contains(cmd);
            if (cands.Any(c => ReachesAutomount(c, _shCwd, relative, cd: cmd == "cd", literalStar))) return x;
        }
        return null;
    }

    /// <summary>
    /// 경로가 /net/이름 에 닿을 수 있다. cwd 는 아는 현재 폴더(모르면 null — 상대 경로의 첫 이름이 net 이면 닿을 수 있다고 본다),
    /// relative=false 면 상대 경로는 경로로 보지 않는다. cd 는 /net 자체로 옮기는 것도 포함 (다음 구간의 상대 경로가 호스트 이름이 된다).
    /// literalStar 면 * 를 글자 그대로 본다 (따옴표 안이라 셸이 펼치지 않은 낱말)
    /// </summary>
    internal static bool ReachesAutomount(string raw, string? cwd = null, bool relative = true, bool cd = false, bool literalStar = false)
    {
        var p = ExpandHomeVar(raw);
        var home = p.StartsWith('~');
        if (home) { var s = p.IndexOf('/'); p = s < 0 ? "" : p[(s + 1)..]; cwd = null; }   // 집 폴더가 / 인 계정도 있다 (nobody) → 모르는 폴더 기준과 같다
        var abs = !home && p.StartsWith('/');
        if (!abs && !relative) return false;
        var c = p.Split('/').Where(x => x.Length > 0 && x != ".").ToList();
        if (!abs && cwd != null) { c.InsertRange(0, cwd.Split('/').Where(x => x.Length > 0)); abs = true; }

        bool May(int i, string name) => GlobMayBe(c[i], name, literalStar);
        var inProc = !abs || (c.Count > 0 && (May(0, "proc") || May(0, "dev")));
        var up = false;   // 앞 조각에 .. 이 있을 수 있다
        for (var i = 0; i < c.Count; i++)
        {
            if (May(i, "net") && (cd || i + 1 < c.Count))
            {
                if (i == 0 || up) return true;   // 링크 뒤의 .. 는 글자대로 접히지 않는다 (/var/run/../net = /net) → .. 뒤의 net 은 모두 거부
                // /proc/<pid>/root · cwd · fd/N 은 다른 폴더로 가는 링크다 (/root/net 은 보통 폴더)
                if (inProc && !(abs && i == 1) && (May(i - 1, "root") || May(i - 1, "cwd") || (i >= 2 && May(i - 2, "fd")))) return true;
            }
            up |= May(i, "..");   // 한 조각이 net 과 .. 둘 다일 수 있다 ([[:graph:]]*) → net 을 본 뒤에 따로 센다
        }
        return false;
    }

    private static readonly Regex DigitClassRx = new(@"^(?:[0-9](?:-[0-9])?)+\z", ReadOpts);
    private static readonly Regex AlnumClassRx = new(@"^(?:[A-Za-z0-9](?:-[A-Za-z0-9])?)+\z", ReadOpts);

    /// <summary>
    /// 경로 조각이 이 이름이거나, 와일드카드가 이 이름으로 펼쳐질 수 있다. [n] · [a-z] 는 한 글자(범위의 해석은 로캘마다 달라 영숫자면 아무 영숫자),
    /// 그 안에 [ 가 또 있는 것([[:alpha:]])은 해석이 갈릴 수 있어 무엇이든 될 수 있다고 본다
    /// </summary>
    private static bool GlobMayBe(string part, string name, bool literalStar = false)
    {
        if (part.IndexOfAny(GlobChars) < 0) return part == name;
        if (name == ".." && part[0] is not ('.' or '[')) return false;   // * · ? 는 점으로 시작하는 이름을 건너뛴다
        var sb = new StringBuilder("^");
        for (var i = 0; i < part.Length; i++)
        {
            var end = part[i] == '[' ? part.IndexOf(']', Math.Min(i + 2, part.Length)) : -1;
            if (end > i)
            {
                var body = part[(i + 1)..end];
                if (body.Contains('[')) { sb.Append(".+"); i = part.LastIndexOf(']'); continue; }
                sb.Append(DigitClassRx.IsMatch(body) ? "[0-9]" : AlnumClassRx.IsMatch(body) ? "[A-Za-z0-9]" : ".");
                i = end;
            }
            else sb.Append(part[i] switch { '*' when !literalStar => ".*", '?' => ".", var ch => Regex.Escape(ch.ToString()) });
        }
        return Regex.IsMatch(name, sb.Append(@"\z").ToString(), RegexOptions.CultureInvariant);
    }
}
