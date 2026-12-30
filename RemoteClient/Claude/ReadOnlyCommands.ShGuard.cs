// sh 판정 보조 (8차 5회) — 구간 구분자 · cd 신뢰 · /dev 대상 · 표준 입력 대기 · 리디렉션 낱말 · file · findmnt · kubectl describe 허용 목록
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ $HOME

    /// <summary>$HOME · ${HOME} 로 시작하는 경로(바로 뒤가 끝이거나 /)를 ~ 로 바꾼다. $HOMEX 같은 다른 변수는 그대로 둔다</summary>
    internal static string ExpandHomeVar(string p)
    {
        var len = p.StartsWith("${HOME}", StringComparison.Ordinal) ? 7 : p.StartsWith("$HOME", StringComparison.Ordinal) ? 5 : 0;
        if (len == 0) return p;
        var rest = p[len..];
        return rest.Length == 0 || rest[0] == '/' ? "~" + rest : p;
    }

    // ================================================================ 구간 나누기 (구분자 기록)

    /// <summary>
    /// SplitSegments 와 같은 규칙(따옴표 안 구분자 무시)으로 sh 명령을 구간으로 나누되, 각 구간 앞의 구분자("" 처음 · "&amp;&amp;" · "||" · ";" · "|")를 함께 돌려준다.
    /// 빈 구간이 끼어 구분자가 겹치면(문법 오류) ";" 로 본다 — 신뢰하지 않는 쪽
    /// </summary>
    private static List<(string Text, string Sep)> SplitShSegments(string s)
    {
        var parts = new List<(string, string)>();
        var sb = new StringBuilder();
        var sep = "";
        char quote = '\0';
        void Cut(string next)
        {
            var t = sb.ToString().Trim();
            sb.Clear();
            if (t.Length > 0) { parts.Add((t, sep)); sep = next; }
            else sep = ";";
        }
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (BothQuotes.IndexOf(c) >= 0) { quote = c; sb.Append(c); continue; }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two == "&&") { Cut("&&"); i++; continue; }
            if (two == "||") { Cut("||"); i++; continue; }
            if (c == '|') { Cut("|"); continue; }
            if (c is ';' or '\n') { Cut(";"); continue; }
            sb.Append(c);
        }
        var last = sb.ToString().Trim();
        if (last.Length > 0) parts.Add((last, sep));
        return parts;
    }

    // ================================================================ 리디렉션 낱말

    private static readonly Regex RedirWordRx = new(@"^(?:(?:[0-9]|&)?>>?/dev/null|2>&1|1>&2)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RedirOpRx = new(@"^(?:[0-9]|&)?>>?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 따옴표 밖 공백 구분 토큰 중 '>' 를 포함하는 모든 토큰이 독립된 RedirWordRx 이거나
    /// 독립된 RedirOpRx 다음 토큰이 정확히 "/dev/null" 인지 확인한다 (붙여 쓴 리디렉션·변형 거부).
    /// </summary>
    private static bool ShRedirectTokensOk(string seg)
    {
        var bareTokens = StripQuoted(seg).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < bareTokens.Length; i++)
        {
            var tok = bareTokens[i];
            if (!tok.Contains('>')) continue;
            if (RedirWordRx.IsMatch(tok)) continue;
            if (RedirOpRx.IsMatch(tok) && i + 1 < bareTokens.Length && bareTokens[i + 1] == "/dev/null") { i++; continue; }
            return false;
        }
        return true;
    }

    /// <summary>
    /// 버리는 리디렉션(2&gt;&amp;1 · 2&gt;/dev/null · &gt;/dev/null · &gt; /dev/null)은 인자가 아니다 — CheckSh 가 따로 허용하므로 인자 검사에서 뺀다
    /// (systemctl status nginx 2&gt;&amp;1 · hostname 2&gt;/dev/null 이 유닛 이름·알 수 없는 인자로 오인되지 않게)
    /// </summary>
    private static List<string> StripRedirectWords(List<(string Text, bool Quoted)> args)
    {
        var res = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var x = args[i];
            if (!x.Quoted && RedirWordRx.IsMatch(x.Text)) continue;
            if (!x.Quoted && RedirOpRx.IsMatch(x.Text) && i + 1 < args.Count && !args[i + 1].Quoted && args[i + 1].Text == "/dev/null") { i++; continue; }
            res.Add(x.Text);
        }
        return res;
    }

    // ================================================================ /dev 아래 대상 (메타 명령도 거부)

    [ThreadStatic] private static bool _shInDev;

    private static readonly HashSet<string> ShDevMeta = new(StringComparer.Ordinal)
    {
        "ls", "ll", "stat", "du", "find", "file", "wc", "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "lsof", "df",
    };

    /// <summary>프로세스의 root · cwd · fd 는 /dev 의 장치로 이어질 수 있다 (/proc/self/root/dev/zero · /proc/self/fd/0)</summary>
    private static readonly Regex ProcLinkRx = new(@"^/proc/[^/]+/(?:root|cwd|exe|fd|task|map_files)(?:/|$)", ReadOpts);

    private static bool UnderDev(string n) => n.StartsWith("/dev/", StringComparison.Ordinal);

    /// <summary>cd 의 대상이 /dev 이거나 그 아래로 이어질 수 있다 (이후의 상대 경로가 장치가 될 수 있음)</summary>
    private static bool ShCdReachesDev(string raw)
    {
        var n = LinuxResolve(raw, _shCwd);
        if (n.Length == 0) return raw.Contains("dev", StringComparison.OrdinalIgnoreCase) || raw.Contains("..", StringComparison.Ordinal);   // $변수가 든 경로
        if (n.StartsWith('/')) return n == "/dev" || UnderDev(n) || ProcLinkRx.IsMatch(n);
        // 현재 폴더를 모르는 상태의 상대 경로: .. 로 올라가거나 dev 라는 이름이면 /dev 에 닿을 수 있다
        return n.StartsWith("..", StringComparison.Ordinal) || n.Split('/').Any(c => c.Equals("dev", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>낱말에서 경로일 수 있는 부분: 일반 낱말 · &lt; 를 뗀 것 · --옵션=값 의 값 · -f/경로 (붙여 쓴 절대 경로). -la 같은 옵션 낱말 자체는 경로가 아니다</summary>
    private static IEnumerable<string> DevCandidates(string x)
    {
        if (!x.StartsWith('-')) { yield return x; if (x.StartsWith('<')) yield return x.TrimStart('<'); yield break; }
        if (x.StartsWith("--", StringComparison.Ordinal)) { var eq = x.IndexOf('='); if (eq > 0) yield return x[(eq + 1)..]; yield break; }
        if (x.Length > 2 && x[2] == '/') yield return x[2..];
    }

    /// <summary>
    /// 이름·크기·해시만 보는 메타 명령이라도 대상이 /dev 아래(/dev/null 제외)면 거부한다: wc · md5sum 은 /dev/zero 를 끝없이 읽고 /dev/watchdog · /dev/ttyS0 은 열기만 해도 부작용이 있다.
    /// 정규화한 경로로 보므로 /dev/shm/../zero · /dev/zer[o] · /dev/z* 도 걸린다. 폴더 자체(/dev)는 허용
    /// </summary>
    private static bool ShDevPathsOk(string cmd, List<string> a, out string why)
    {
        why = "";
        if (!ShDevMeta.Contains(cmd)) return true;
        foreach (var x in a)
        {
            foreach (var cand in DevCandidates(x))
            {
                if (cand.Length == 0 || cand == "-") continue;
                var n = LinuxResolve(cand, _shCwd);
                bool bad;
                if (n.Length == 0) bad = cand.Contains('$') && (cand.Contains("..", StringComparison.Ordinal) || cand.Contains("dev", StringComparison.OrdinalIgnoreCase));
                else if (n.StartsWith('/')) bad = (UnderDev(n) && n != "/dev/null") || ProcLinkRx.IsMatch(n);
                else bad = (n.StartsWith("..", StringComparison.Ordinal) && n.Split('/').Any(c => c is "dev" or "proc")) || (!x.StartsWith('-') && _shInDev);   // /dev 안으로 cd 한 뒤의 상대 경로 (cwd 를 모를 때)
                if (bad) { why = $"/dev 아래 장치(끝나지 않거나 열면 부작용이 있는 대상): {x}"; return false; }
            }
        }
        return true;
    }

    // ================================================================ 표준 입력을 기다리는 명령

    private static readonly HashSet<string> ShStdinFilters = new(StringComparer.Ordinal)
    {
        "cat", "tac", "head", "tail", "grep", "egrep", "fgrep", "zgrep", "zcat", "bzcat", "xzcat", "wc", "cut", "tr", "column", "nl", "rev",
        "fold", "sort", "uniq", "awk", "gawk", "mawk", "jq", "base64", "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "numfmt",
        "diff", "cmp",
    };

    /// <summary>awk 프로그램이 BEGIN { … } 하나뿐이다 (입력을 읽지 않고 끝난다)</summary>
    private static bool AwkBeginOnly(List<string> a)
    {
        string? prog = null;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x == "--")
            {
                if (i + 1 < a.Count) prog = a[i + 1];
                break;
            }
            if (x is "-F" or "-v") { i++; continue; }
            if (x.Length > 1 && x[0] == '-') continue;
            prog = x;
            break;
        }
        if (prog == null) return false;
        var m = Regex.Match(prog, @"^\s*BEGIN\s*\{");
        if (!m.Success) return false;
        var depth = 0;
        var inStr = false;
        for (var k = m.Index + m.Length - 1; k < prog.Length; k++)
        {
            var c = prog[k];
            if (inStr)
            {
                if (c == '\\') { k++; continue; }
                if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c is '#' or '/') return false;   // 주석·정규식 리터럴은 fail-closed
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return prog[(k + 1)..].Trim(' ', '\t', ';').Length == 0;   // 뒤에 다른 규칙(END · 패턴)이 있다
        }
        return false;
    }

    /// <summary>
    /// 파이프의 첫 구간(앞이 | 가 아닌 구간)에서 파일 인자가 없는 필터 명령은 표준 입력(터미널)을 기다리며 끝나지 않는다 (cat · grep x · wc -l · tail -n 5 …).
    /// awk 는 BEGIN 만 있으면 · jq 는 -n 이면 입력을 읽지 않는다. 파일 인자 '-' 는 표준 입력이다
    /// </summary>
    private static bool ShWaitsStdin(string cmd, List<string> a)
    {
        if (!ShStdinFilters.Contains(cmd)) return false;
        if (cmd == "tr") return true;   // tr 은 파일을 받지 않는다
        if (cmd == "jq")
        {
            if (!TryParseJqArgs(a, out var nullInput, out var filter, out var jqFiles)) return true;
            if (jqFiles.Contains("-")) return true;
            if (nullInput && (filter == null || !JqStdinBuiltinRx.IsMatch(filter))) return false;
            return jqFiles.Count == 0;
        }
        var stdinOnlySpecs = new Dictionary<string, ReadSpec>(StringComparer.Ordinal)
        {
            ["wc"] = new() { LongValue = S("total"), LongPath = S("files0-from"), LongFlag = S("bytes chars lines max-line-length words") },
            ["numfmt"] = new()
            {
                ShortValue = "d",
                LongValue = S("delimiters field format from from-unit grouping header padding round suffix to to-unit invalid"),
                LongFlag = S("debug zero-terminated"),
            },
            ["cksum"] = new()
            {
                ShortValue = "al",
                LongValue = S("algorithm length"),
                LongFlag = S("tag untagged text binary base64 raw zero strict quiet status warn help version"),
            },
        };
        List<string> operands;
        if (ShReadSpecs.TryGetValue(cmd, out var sp) || stdinOnlySpecs.TryGetValue(cmd, out sp))
        {
            if (ShReadOperands(sp, a, out _, out operands).Contains(AmbiguousOptionMarker)) return true;
        }
        else
            operands = a.Where(x => !x.StartsWith('-') || x == "-").ToList();
        if (cmd is "awk" or "gawk" or "mawk" && operands.Count == 0 && AwkBeginOnly(a)) return false;
        if (cmd == "diff") return operands.Contains("-");
        if (cmd == "cmp") return operands.Count < 2 || operands.Contains("-");
        return operands.Count == 0 || operands.Contains("-");
    }

    // ================================================================ file · findmnt

    private static readonly HashSet<string> FileLongOk = new(StringComparer.Ordinal)
    {
        "--mime", "--mime-type", "--mime-encoding", "--brief", "--dereference", "--no-dereference", "--uncompress", "--special-files", "--keep-going",
    };

    /// <summary>
    /// file: 옵션 허용 목록 (-b -i -L -h -z -s -k 와 위의 긴 옵션 정확한 이름). -m/--magic-file/-M 은 지정한 파일을 매직 파일로 읽고,
    /// -f/--files-from 은 파일 목록을 읽고, -C 는 컴파일 파일을 쓴다. '-' 는 표준 입력
    /// </summary>
    private static bool ShFileOk(List<string> a)
    {
        foreach (var x in a)
        {
            if (x == "-") return false;
            if (x.Length < 2 || x[0] != '-') continue;
            if (x[1] == '-') { if (!FileLongOk.Contains(x)) return false; continue; }
            if (x.Skip(1).Any(c => "biLhzsk".IndexOf(c) < 0)) return false;
        }
        return true;
    }

    private static readonly HashSet<string> FindmntLongFlag = new(StringComparer.Ordinal)
    {
        "all", "ascii", "bytes", "nocanonicalize", "canonicalize", "df", "evaluate", "first-only", "invert", "json", "list", "noheadings",
        "output-all", "pairs", "raw", "submounts", "uniq", "notruncate", "nofsroot", "shadowed", "kernel", "real", "pseudo",
    };

    private static readonly HashSet<string> FindmntLongValue = new(StringComparer.Ordinal)
    {
        "direction", "options", "output", "source", "target", "types", "task",
    };

    /// <summary>
    /// findmnt: 옵션 허용 목록. -p/--poll 은 마운트 변경을 끝없이 지켜보고, -F/--tab-file · -s/--fstab · -m/--mtab 는 지정/기본 파일을 읽으며
    /// -x/--verify · -w/--timeout 등은 쓰지 않는다. 긴 옵션은 정확한 이름만
    /// </summary>
    private static bool ShFindmntOk(List<string> a)
    {
        const string flags = "AabCcDefiJlnPrRUuvyk";
        const string values = "dOoSTtN";
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') continue;
            if (x[1] == '-')
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (FindmntLongFlag.Contains(name)) { if (eq >= 0) return false; continue; }
                if (!FindmntLongValue.Contains(name)) return false;
                if (eq < 0) { if (i + 1 >= a.Count) return false; i++; }
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (flags.IndexOf(c) >= 0) continue;
                if (values.IndexOf(c) < 0) return false;
                if (k == x.Length - 1) { if (i + 1 >= a.Count) return false; i++; }   // 나머지가 없으면 다음 낱말이 값 (있으면 그게 값)
                break;
            }
        }
        return true;
    }

    // ================================================================ kubectl describe (허용 목록)

    /// <summary>describe 가 환경 변수·ConfigMap 값을 내지 않는 리소스 종류 (이름 · 단수/복수 · 약칭)</summary>
    private static readonly HashSet<string> KubectlDescribeKinds = new(StringComparer.Ordinal)
    {
        "node", "nodes", "no", "namespace", "namespaces", "ns", "service", "services", "svc", "ingress", "ingresses", "ing",
        "persistentvolume", "persistentvolumes", "pv", "persistentvolumeclaim", "persistentvolumeclaims", "pvc",
        "storageclass", "storageclasses", "sc", "endpoints", "ep", "event", "events", "ev",
        "networkpolicy", "networkpolicies", "netpol", "resourcequota", "resourcequotas", "quota", "limitrange", "limitranges", "limits",
        "poddisruptionbudget", "poddisruptionbudgets", "pdb", "horizontalpodautoscaler", "horizontalpodautoscalers", "hpa",
        "priorityclass", "priorityclasses", "pc",
    };

    private static readonly HashSet<string> KubectlDescribeValueOpts = new(StringComparer.Ordinal)
    {
        "-n", "--namespace", "-l", "--selector", "--context", "--cluster", "--user", "--chunk-size", "--field-selector", "--request-timeout", "-v", "--v",
    };

    private static bool KubectlDescribeKindOk(string kind) => KubectlDescribeKinds.Contains(kind.Split('.', 2)[0].ToLowerInvariant());

    /// <summary>
    /// kubectl describe 는 허용한 리소스 종류만: 첫 위치 인자가 종류(쉼표 목록 · 종류.그룹)이거나, 모든 위치 인자가 종류/이름 꼴. 이름에는 , · / 가 없어야 한다
    /// </summary>
    private static bool KubectlDescribeOk(List<string> a, int from)
    {
        var pos = new List<string>();
        var endOpts = false;
        for (var k = from; k < a.Count; k++)
        {
            var x = a[k];
            if (endOpts) { pos.Add(x); continue; }
            if (x == "--") { endOpts = true; continue; }
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var nm = KubectlArgs.LongName(x);
                var eq = nm.IndexOf('=');
                var hasEq = eq >= 0;
                var optName = hasEq ? nm[..eq] : nm;
                if (optName is "--all-namespaces" or "--recursive" or "--show-events")
                {
                    if (hasEq)
                    {
                        var val = nm[(eq + 1)..];
                        if (!val.Equals("true", StringComparison.OrdinalIgnoreCase) && !val.Equals("false", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    continue;
                }
                if (KubectlDescribeValueOpts.Contains(optName))
                {
                    if (!hasEq)
                    {
                        if (k + 1 >= a.Count) return false;
                        k++;
                    }
                    continue;
                }
                return false;
            }
            if (x.Length >= 2 && x[0] == '-' && x[1] != '-')
            {
                for (var m = 1; m < x.Length; m++)
                {
                    var c = x[m];
                    if (c is 'A' or 'R') continue;
                    if (c is 'n' or 'l' or 'v')
                    {
                        if (m + 1 >= x.Length)
                        {
                            if (k + 1 >= a.Count) return false;
                            k++;
                        }
                        break;
                    }
                    return false;
                }
                continue;
            }
            pos.Add(x);
        }
        if (pos.Count == 0) return false;
        if (pos[0].Contains('/')) return pos.All(p => p.Split('/').Length == 2 && p.Split('/')[1].Length > 0 && !p.Contains(',') && KubectlDescribeKindOk(p.Split('/')[0]));
        var kinds = pos[0].Split(',');
        if (!kinds.All(k => k.Length > 0 && KubectlDescribeKindOk(k))) return false;
        return pos.Skip(1).All(n => !n.Contains(',') && !n.Contains('/'));
    }
}
