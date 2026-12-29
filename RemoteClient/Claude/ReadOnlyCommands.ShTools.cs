// sh(리눅스) 도구별 판정 보조 — systemctl · kubectl · awk · rpm · jq · ps · journalctl
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>systemctl · service 의 유닛(서비스) 이름: 경로 구분자·.. 없이 영숫자 _ . @ - 만, 맨 앞은 . · - 불가 (service 는 /etc/init.d/&lt;이름&gt; 을 실행한다)</summary>
    private static readonly Regex UnitNameRx = new(@"^[A-Za-z0-9_@][A-Za-z0-9_.@-]*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool UnitNameOk(string x) => UnitNameRx.IsMatch(x) && !x.Contains("..", StringComparison.Ordinal);

    private static readonly string[] SystemctlFlags =
    {
        "--no-pager", "--all", "-a", "--full", "-l", "--failed", "--user", "--system", "--no-legend", "--plain", "-q", "--quiet",
        "--type=", "--state=", "--output=",
    };

    private static readonly string[] CtlFlags = { "--no-pager", "--all", "-a", "--full", "-l", "--static", "--transient", "--pretty", "--value", "--no-ask-password" };

    private static readonly string[] IpOptions =
    {
        "-4", "-6", "-s", "-d", "-o", "-j", "-p", "-c", "-h", "-br", "-brief", "-stats", "-statistics", "-details", "-oneline",
        "-json", "-pretty", "-color", "-human",
    };

    private static readonly HashSet<string> IpMutating = new(StringComparer.Ordinal)
    {
        "add", "del", "delete", "set", "flush", "change", "replace", "append", "prepend", "restore", "save", "exec", "deleteall", "update",
    };

    /// <summary>
    /// systemd 도구(systemctl·hostnamectl·timedatectl·localectl·loginctl)의 원격 대상 지정: -H/--host 는 이 서버의 ssh 키로
    /// 다른 서버에 접속하고, -M/--machine 은 다른 컨테이너를 대상으로 한다. getopt 라 하위 명령 뒤에 와도 적용되므로 위치와 관계없이 거부
    /// </summary>
    private static bool SystemdRemote(List<string> a) =>
        a.Any(x => SystemdShortRemote(x) || LongPrefix(x, "host", "machine"));

    /// <summary>짧은 옵션 묶음에 -H/-M 이 있다. -p 는 뒤 글자가 속성 이름(값)이라 거기서 멈춘다 (-pExecMainPID 의 M 은 옵션이 아니다)</summary>
    private static bool SystemdShortRemote(string x)
    {
        if (!IsShortOpt(x)) return false;
        for (var k = 1; k < x.Length; k++)
        {
            if (x[k] is 'H' or 'M') return true;
            if (x[k] == 'p') return false;
        }
        return false;
    }

    /// <summary>
    /// systemctl show: 옵션은 -p/--property(=)/-pX · --value · --no-pager · -l/--full 만 (-P · --prop= · -ap 묶음 · -a 거부).
    /// 속성은 Environment·Exec*·Credential 계열이 비밀값·명령줄을 담으므로 거부하되, ExecMain{PID,Status,Code,StartTimestamp,ExitTimestamp} 는 정확히 일치할 때만 허용.
    /// </summary>
    private static bool SystemctlShowOk(List<string> a, int from)
    {
        var props = new List<string>();
        for (var k = from; k < a.Count; k++)
        {
            var x = a[k];
            if (x is "-p" or "--property") { if (k + 1 >= a.Count || a[k + 1].StartsWith('-')) return false; props.Add(a[++k]); }
            else if (x.StartsWith("--property=", StringComparison.Ordinal)) props.Add(x["--property=".Length..]);
            else if (x.Length > 2 && x[0] == '-' && x[1] == 'p' && x[2] != '-') props.Add(x[2..]);
            else if (x is "--value" or "--no-pager" or "-l" or "--full") continue;
            else if (x.StartsWith('-')) return false;
            else if (!UnitNameOk(x)) return false;
        }
        if (props.Count == 0) return false;
        foreach (var p in props.SelectMany(p => p.Split(',')))
        {
            if (!Regex.IsMatch(p, @"^[A-Za-z][A-Za-z0-9]*\z")) return false;
            if (p.Equals("ExecMainPID", StringComparison.OrdinalIgnoreCase) || p.Equals("ExecMainStatus", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("ExecMainCode", StringComparison.OrdinalIgnoreCase) || p.Equals("ExecMainStartTimestamp", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("ExecMainExitTimestamp", StringComparison.OrdinalIgnoreCase)) continue;
            if (p.Contains("environment", StringComparison.OrdinalIgnoreCase) || p.Contains("exec", StringComparison.OrdinalIgnoreCase) ||
                p.Contains("credential", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return NoMutating(a, from);
    }

    /// <summary>kubectl 의 -o/--output 값 목록 (짧은 옵션 묶음 · -o=값 · --output=값 · 값 분리 포함). 값이 없으면 null</summary>
    private static List<string>? KubectlOutputValues(List<string> a, int from)
    {
        var outs = new List<string>();
        for (var k = from; k < a.Count; k++)
        {
            var x = a[k];
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                if (!LongPrefix(KubectlArgs.LongName(x), "output")) continue;
                var eq = x.IndexOf('=');
                if (eq >= 0) outs.Add(x[(eq + 1)..]);
                else if (k + 1 < a.Count) outs.Add(a[++k]);
                else return null;
            }
            else if (IsShortOpt(x))
            {
                var o = x.IndexOf('o', 1);
                if (o < 0) continue;
                var rest = x[(o + 1)..];
                if (rest.StartsWith('=')) rest = rest[1..];
                if (rest.Length > 0) outs.Add(rest);
                else if (k + 1 < a.Count) outs.Add(a[++k]);
                else return null;
            }
        }
        return outs;
    }

    /// <summary>인자 중 리소스 종류(pods,cm / pod/이름 / deployments.apps 형태 포함)가 목록에 든 것이 있다</summary>
    private static bool KubectlKindIn(IEnumerable<string> args, Func<string, bool> pick) =>
        args.Where(x => !x.StartsWith('-')).Any(x => x.ToLowerInvariant().Split(',').Any(p => pick(p.Split('/', 2)[0].Split('.', 2)[0])));

    /// <summary>awk 프로그램 안의 ENVIRON · ARGV · ARGC (환경 변수·명령줄을 읽는다)</summary>
    private static readonly Regex AwkEnvRx = new(@"\b(?:ENVIRON|ARGV|ARGC|SYMTAB|FUNCTAB|PROCINFO)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// rpm 질의 형식(--qf)·인자 안의 매크로 내장 함수: %{expand:…} · %{getenv:…} · %{uncompress:…} · %{load:…} · %{echo:…} 등은 셸 없이도
    /// 환경 변수를 읽거나 파일을 읽는다. 헤더 태그(%{NAME} · %{INSTALLTIME:date} · %{DIRNAMES})는 이름 뒤가 공백·:·} 인 내장 함수 이름과 정확히 같을 때만 걸린다
    /// </summary>
    private static readonly Regex RpmMacroRx = new(
        @"%[{(]?[?!~]*(?:expand|getenv|lua|load|uncompress|shrink|echo|exists|url2path|u2p|suffix|basename|dirname|dnl|define|global|undefine|trace|verbose|warn|error|sub|len|upper|lower|rep|reverse|gsub|rpmversion|patch|source|S|P|F)(?=[\s:}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>jq 프로그램 안의 env · $ENV (환경 변수) · input_filename · $__loc__ · $__prog_args · import/include/modulemeta (모듈 파일 읽기)</summary>
    private static readonly Regex JqUnsafeRx = new(
        @"(?<![\w.])env(?!\w)|\$\s*ENV|\$\s|input_filename|__loc__|__prog|(?<![\w.])(?:import|include|modulemeta)(?!\w)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>jq: --rawfile · --slurpfile · --argfile · --run-tests · -f/--from-file · -L/--library-path 는 임의 파일을 읽는다. 프로그램에 환경 변수·모듈 접근이 없어야 한다</summary>
    private static bool ShJqOk(List<string> a) =>
        !a.Any(x => LongPrefix(x, "rawfile", "slurpfile", "argfile", "run-tests", "from-file", "library-path", "args", "jsonargs") || ShortHas(x, "fL") || JqUnsafeRx.IsMatch(x));

    private static readonly HashSet<string> PsLongValue = new(StringComparer.Ordinal)
    {
        "user", "User", "group", "Group", "pid", "ppid", "tty", "sid", "format", "sort", "cols", "columns", "lines", "rows", "width",
    };

    /// <summary>ps 출력 형식 지정(-o · -O · --format · BSD o)에 환경 변수 항목(environ · env)이 있다</summary>
    private static bool PsFormatHasEnv(string val) =>
        val.Contains("environ", StringComparison.OrdinalIgnoreCase) ||
        val.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
           .Any(p => p.Split(new[] { '=', ':' }, 2)[0].Trim().Equals("env", StringComparison.OrdinalIgnoreCase));

    private static readonly Regex PsNumericListRx = new(@"^[0-9,\s]+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool PsCouldParseAsBsdEnv(string word, bool allowArgOpts = true, string? nextArg = null)
    {
        var sawEnv = false;
        for (var idx = 0; idx < word.Length; idx++)
        {
            var ch = word[idx];
            if (ch is 'e' or 'E') { sawEnv = true; continue; }
            if ("aAcfghHjlLmMnrsSTuvVwxXZ-".IndexOf(ch) >= 0) continue;
            if (ch is 'o' or 'O')
            {
                var rest = word[(idx + 1)..];
                if (rest.Length == 0) return sawEnv || (nextArg != null && PsFormatHasEnv(nextArg));
                return sawEnv || PsFormatHasEnv(rest);
            }
            if (ch is 'p' or 'q')
            {
                var rest = word[(idx + 1)..];
                return allowArgOpts && sawEnv && (rest.Length == 0 || rest.All(c => char.IsAsciiDigit(c) || c == ','));
            }
            if (char.IsAsciiDigit(ch))
                return sawEnv && word[idx..].All(c => char.IsAsciiDigit(c) || c == ',');
            if (ch is 't' or 'U' or 'k' or 'N')
                return allowArgOpts && sawEnv;
            return false;
        }
        return sawEnv;
    }

    /// <summary>
    /// ps: 환경 변수는 BSD 형식 e (ps e · auxe · ps a ue · ps ax we · ps -A ue · ps x wwe — 값을 받는 옵션의 값이 아닌 '-' 없는 글자 묶음 어디에든)와
    /// -o/-O/--format 의 environ · env 로 나온다. 값을 받는 옵션(-C -u -p …)의 값은 건너뛴다.
    /// procps-ng try_bsd: 폴백(예: ps -auxe · ps -axe · ps -ue · ps -u e · ps -e x)과 비표준 문자(예: ps auxe- · ps e-)도 거부한다
    /// </summary>
    private static bool ShPsOk(List<string> a)
    {
        if (a.Count > 0 && Regex.IsMatch(a[0], @"^[A-Za-z0-9]*[eE][A-Za-z0-9]*$")) return false;
        var hasDashE = false;
        var hasBsdOpt = false;
        var hasUnixSelection = false;
        var hasUnixFormatMod = false;
        var hasCustomFormat = false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (LongPrefix(x, "format"))
                {
                    hasCustomFormat = true;
                    if (PsFormatHasEnv(eq >= 0 ? x[(eq + 1)..] : At(a, i + 1))) return false;
                }
                if (name is "user" or "User" or "group" or "Group" or "pid" or "ppid" or "tty" or "sid")
                    hasUnixSelection = true;
                if (eq < 0 && PsLongValue.Contains(name))
                {
                    if (i + 1 >= a.Count) return false;
                    i++;   // --user root (값은 BSD 글자 묶음이 아니다)
                }
                continue;
            }
            if (IsShortOpt(x))
            {
                for (var k = 1; k < x.Length; k++)
                {
                    var c = x[k];
                    if (c == 'e') { hasDashE = true; continue; }
                    if ("fFlyjcMZ".IndexOf(c) >= 0) { hasUnixFormatMod = true; continue; }
                    if ("AadHTLPmw".IndexOf(c) >= 0) continue;
                    if ("CgGpqstuUoO".IndexOf(c) < 0) return false;
                    var attached = k + 1 < x.Length;
                    if (!attached && i + 1 >= a.Count) return false;
                    var val = attached ? x[(k + 1)..] : a[++i];
                    if (val.Length == 0) return false;
                    if (c is 'p' or 'q' or 's')
                    {
                        hasUnixSelection = true;
                        if (!PsNumericListRx.IsMatch(val)) return false;
                    }
                    else if (c is 'o' or 'O')
                    {
                        hasCustomFormat = true;
                        if (PsFormatHasEnv(val)) return false;
                    }
                    else if (c is 'u' or 'U' or 'g' or 'G' or 't' or 'C')
                    {
                        hasUnixSelection = true;
                        var nextArg = i + 1 < a.Count ? a[i + 1] : null;
                        if (PsCouldParseAsBsdEnv(val, c != 'C', nextArg) || (attached && PsCouldParseAsBsdEnv(x[1..], c != 'C', nextArg))) return false;
                    }
                    break;
                }
                continue;
            }
            // '-' 없는 인자: BSD 글자 묶음(e 포함 거부) · BSD o/O 형식 · 번호 목록
            if (!x.All(c => char.IsAsciiLetterOrDigit(c) || c == ',')) return false;
            var isNumeric = x.Length > 0 && x.All(c => char.IsAsciiDigit(c) || c == ',');
            if (!isNumeric) hasBsdOpt = true;
            if (Regex.IsMatch(x, @"^[A-Za-z0-9]*[eE][A-Za-z0-9]*$") || PsFormatHasEnv(x)) return false;
            var oi = x.IndexOfAny(new[] { 'o', 'O' });
            if (oi >= 0 && x[..oi].All(char.IsAsciiLetterOrDigit))
            {
                if (x[..oi].IndexOfAny(new[] { 'e', 'E' }) >= 0) return false;
                var fmt = oi == x.Length - 1 ? (i + 1 < a.Count ? a[++i] : "") : x[(oi + 1)..];
                if (PsFormatHasEnv(fmt)) return false;
            }
        }
        if (hasDashE && (hasBsdOpt || hasUnixSelection || (hasUnixFormatMod && hasCustomFormat))) return false;
        return true;
    }

    // journalctl 은 조회 옵션 허용 목록 방식 (--cursor-file=경로 는 커서를 파일로 쓰고, --flush·--rotate·--vacuum-*·--sync·
    // --relinquish-var·--setup-keys·--update-catalog 등도 쓰기). 긴 옵션은 정확한 이름만 — 접두어 약어(--cursor-f 등)는 거부
    private static readonly HashSet<string> JournalLongFlags = new(StringComparer.Ordinal)
    {
        "no-pager", "reverse", "catalog", "pager-end", "list-boots", "disk-usage", "utc", "quiet", "dmesg", "all", "full",
        "no-full", "no-hostname", "merge", "system", "user", "fields",
    };

    private static readonly HashSet<string> JournalLongValue = new(StringComparer.Ordinal)
    {
        "unit", "user-unit", "since", "until", "priority", "output", "grep", "identifier", "output-fields", "field", "facility",
    };

    /// <summary>선택 인자 (--lines[=N], --boot[=ID]). 값은 '=' 로만 붙는다고 보고 다음 토큰은 소비하지 않는다</summary>
    private static readonly HashSet<string> JournalLongOptional = new(StringComparer.Ordinal) { "lines", "boot" };

    // -f/--follow 는 끝나지 않는다 → 짧은 옵션 글자·긴 옵션 이름에서 뺀다 (모르는 옵션은 거부)
    private const string JournalShortFlags = "xerqkalmN";
    private const string JournalShortValue = "upogtSUF";

    /// <summary>-o/--output 값: 한 줄 형식과 cat 만 (verbose · export · json 계열은 _CMDLINE · _EXE · 모든 필드를 그대로 낸다)</summary>
    private static readonly HashSet<string> JournalOutputOk = new(StringComparer.Ordinal)
    {
        "short", "short-full", "short-iso", "short-iso-precise", "short-precise", "short-monotonic", "short-unix", "with-unit", "cat",
    };

    /// <summary>옵션 값 검사: 출력 형식은 허용 목록, 필드 이름(-F · --field · --output-fields)에 environ 이 있으면 거부</summary>
    private static bool JournalValueOk(string option, string val) => option switch
    {
        "output" => JournalOutputOk.Contains(val),
        "field" or "output-fields" => !val.Contains("environ", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };

    private static bool JournalArgsOk(List<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            // 일치 조건(FIELD=값, 실행 파일 경로)과 -b -1 · -n -5 같은 음수 값
            if (!x.StartsWith('-') || Regex.IsMatch(x, @"^-\d+$")) continue;
            if (x == "--") return false;
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var name = x[2..];
                var eq = name.IndexOf('=');
                var hasValue = eq >= 0;
                if (hasValue) name = name[..eq];
                if (JournalLongFlags.Contains(name)) { if (hasValue) return false; continue; }
                if (JournalLongOptional.Contains(name)) continue;
                if (JournalLongValue.Contains(name))
                {
                    string val;
                    if (hasValue) val = x[(2 + eq + 1)..];
                    else { if (i + 1 >= a.Count) return false; val = a[++i]; }   // --since today
                    if (!JournalValueOk(name, val)) return false;
                    continue;
                }
                return false;
            }
            // 짧은 옵션 묶음 (-xeu nginx, -n50, -u nginx)
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (JournalShortFlags.IndexOf(c) >= 0) continue;
                if (c is 'n' or 'b') break;   // 선택 인자: 묶음의 나머지가 값 (-n50, -b-1)
                if (JournalShortValue.IndexOf(c) >= 0)
                {
                    string val;
                    if (k == x.Length - 1) { if (i + 1 >= a.Count) return false; val = a[++i]; }   // -u nginx (나머지가 있으면 그게 값: -unginx)
                    else val = x[(k + 1)..];
                    if (!JournalValueOk(c == 'o' ? "output" : c == 'F' ? "field" : "", val)) return false;
                    break;
                }
                return false;
            }
        }
        return true;
    }
}
