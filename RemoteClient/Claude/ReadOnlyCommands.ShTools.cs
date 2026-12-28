// sh(리눅스) 도구별 판정 보조 — systemctl · kubectl · rpm · jq · ps · journalctl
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

    /// <summary>systemctl 조회의 유닛 이름 또는 * 패턴 (list-units 'php*'). 따옴표 없는 * 는 CheckSh 가 먼저 거부한다</summary>
    private static bool UnitPatternOk(string x) => UnitNameOk(x.Replace('*', 'x'));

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

    private const string LsofFlags = "abChHlnNOPQRtUvVwXME", LsofPlusFlags = "awME";
    private const string LsofCounts = "LoS";   // 수만 값으로 받고, 수가 끝난 자리부터 다시 옵션으로 읽는다

    private static Regex LsofRx(string p) => new("^(?:" + p + ")\\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>- 옵션의 값 모양. LsofNeedsValue 밖의 것은 값이 없어도 된다</summary>
    private static readonly Dictionary<char, Regex> LsofValues = new()
    {
        ['c'] = LsofRx("[^-+].*"), ['d'] = LsofRx("[A-Za-z0-9^][A-Za-z0-9^,-]*"), ['p'] = LsofRx("[0-9^][0-9^,]*"), ['u'] = LsofRx("[A-Za-z0-9_^][A-Za-z0-9_^,.@$-]*"),
        ['e'] = LsofRx("/.*"), ['F'] = LsofRx("[A-Za-z0-9]+"), ['f'] = LsofRx("[cCfFgGnN]+"), ['g'] = LsofRx("[0-9^][0-9^,]*"), ['i'] = LsofRx(@"[A-Za-z0-9@:][A-Za-z0-9_@:.,\[\]*-]*"),
        ['K'] = LsofRx("i"), ['L'] = LsofRx("[0-9]+"), ['o'] = LsofRx("[0-9]+"), ['S'] = LsofRx("[0-9]+"), ['s'] = LsofRx("[A-Za-z]+:[A-Za-z0-9_^,:-]+"),
        ['T'] = LsofRx("[fqsw]+"), ['x'] = LsofRx("[fl]+"), ['Z'] = LsofRx("[A-Za-z0-9_^*][A-Za-z0-9_^*:.,-]*"),
    };

    private static readonly Dictionary<char, Regex> LsofPlusValues = new()
    {
        ['D'] = LsofRx("[^-+].*"), ['d'] = LsofRx("[^-+].*"), ['c'] = LsofRx("[0-9]{1,4}"), ['L'] = LsofRx("[0-9]+"), ['f'] = LsofRx("[cCfFgGnN]+"),
    };

    private const string LsofNeedsValue = "cdpue", LsofPlusNeedsValue = "Ddc";

    /// <summary>
    /// lsof: 옵션 허용 목록. getopt 가 아니라 자기 해석기를 쓴다: 같은 글자라도 + 와 - 의 뜻이 다르고(-d 번호 · +d 폴더), 값이 생략될 수 있는 옵션은
    /// 다음 낱말이 - · + 로 시작하지 않으면 값으로 가져간다. 수를 받는 옵션은 수 뒤의 글자를 다시 옵션으로 읽으므로(+L 1m = +L1 +m) 수로 시작하는 낱말은 끝까지 수여야 한다.
    /// 값 없는 -o 뒤에는 다른 옵션을 묶을 수 있다(-op 1 = -o -p 1). 여기 없는 것: +m 파일(마운트 목록으로 읽어 줄을 오류로 출력) · -m · -k · -A(파일 읽기) · -D(장치 캐시 쓰기) · ±r(끝나지 않음)
    /// </summary>
    private static bool ShLsofOk(List<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] is not ('-' or '+')) continue;
            var (flags, values, needs) = x[0] == '+' ? (LsofPlusFlags, LsofPlusValues, LsofPlusNeedsValue) : (LsofFlags, LsofValues, LsofNeedsValue);
            for (var k = 1; k < x.Length; k++)
            {
                if (flags.Contains(x[k])) continue;
                if (!values.TryGetValue(x[k], out var shape)) return false;
                if (x[0] == '-' && x[k] == 'o' && k + 1 < x.Length && !char.IsAsciiDigit(x[k + 1])) continue;
                if (k + 1 < x.Length) { if (!shape.IsMatch(x[(k + 1)..])) return false; break; }
                var next = At(a, i + 1);
                if (needs.Contains(x[k])) { if (!shape.IsMatch(next) || next[0] is '-' or '+') return false; i++; }
                else if (next.Length > 0 && next[0] is not ('-' or '+') && (!LsofCounts.Contains(x[k]) || char.IsAsciiDigit(next[0])))
                {
                    if (!shape.IsMatch(next)) return false;
                    i++;
                }
            }
        }
        return ShLsofTargetsOk(a);
    }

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

    /// <summary>systemctl status 의 -o/--output 은 저널 줄의 형식이다 → journalctl 과 같은 한 줄 형식만 (verbose · json 은 명령줄까지 낸다). list-* 의 json 은 유닛 표라 괜찮다</summary>
    private static bool SystemctlOutputOk(List<string> a, string sub) =>
        sub != "status" || OptionValues(a, "o", "tnp", "output").All(JournalOutputOk.Contains);

    /// <summary>loginctl session-status · user-status · seat-status 도 저널 줄을 보여 준다 → 같은 한 줄 형식만. -j · --json 도 판에 따라 그 형식이 될 수 있어 거부. list-* 는 표라 괜찮다</summary>
    private static bool LoginctlOutputOk(List<string> a, string sub) =>
        !sub.EndsWith("-status", StringComparison.Ordinal) ||
        (OptionValues(a, "o", "pn", "output").All(JournalOutputOk.Contains) && !a.Any(x => ShortHas(x, "j") || LongPrefix(x, "json")));

    /// <summary>
    /// systemctl show 로 자동 승인하는 속성: 상태 · 시각 · 자원 · 의존 관계뿐이다. 비밀값이나 명령줄을 담는 것은 넣지 않는다 —
    /// Environment* · Exec* · *Credential*, 마운트의 Options(마운트되지 않았으면 fstab 의 password= 가 그대로 나온다) · What(주소에 계정이 들 수 있다), StatusText(서비스가 적는 글)
    /// </summary>
    private static readonly HashSet<string> ShowProperties = new(S(
        "Id Names Description LoadState ActiveState SubState UnitFileState UnitFilePreset Result Type Restart RestartUSec NRestarts NeedDaemonReload " +
        "MainPID ControlPID ExecMainPID ExecMainStatus ExecMainCode ExecMainStartTimestamp ExecMainStartTimestampMonotonic ExecMainExitTimestamp ExecMainExitTimestampMonotonic " +
        "ActiveEnterTimestamp ActiveEnterTimestampMonotonic ActiveExitTimestamp ActiveExitTimestampMonotonic InactiveEnterTimestamp InactiveEnterTimestampMonotonic " +
        "InactiveExitTimestamp InactiveExitTimestampMonotonic StateChangeTimestamp StateChangeTimestampMonotonic ConditionResult ConditionTimestamp AssertResult AssertTimestamp " +
        "TimeoutStartUSec TimeoutStopUSec RuntimeMaxUSec WatchdogUSec WatchdogTimestamp StartLimitBurst StartLimitIntervalUSec OOMPolicy OOMScoreAdjust " +
        "MemoryCurrent MemoryPeak MemorySwapCurrent MemoryAvailable MemoryAccounting MemoryMin MemoryLow MemoryHigh MemoryMax MemorySwapMax MemoryLimit " +
        "CPUUsageNSec CPUAccounting CPUWeight CPUShares CPUQuotaPerSecUSec TasksCurrent TasksAccounting TasksMax IOReadBytes IOWriteBytes IPIngressBytes IPEgressBytes " +
        "LimitNOFILE LimitNOFILESoft LimitNPROC LimitNPROCSoft LimitCORE LimitCORESoft LimitMEMLOCK LimitMEMLOCKSoft Nice " +
        "User Group UID GID DynamicUser WorkingDirectory Slice ControlGroup KillMode KillSignal FragmentPath SourcePath DropInPaths Where " +
        "Requires Requisite Wants BindsTo PartOf RequiredBy WantedBy BoundBy Conflicts Before After Triggers TriggeredBy " +
        "Unit NextElapseUSecRealtime NextElapseUSecMonotonic LastTriggerUSec LastTriggerUSecMonotonic Persistent Listen NAccepted NConnections"), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// systemctl show: 옵션은 -p/--property(=)/-pX · --value · --no-pager · -l/--full 만 (-P · --prop= · -ap 묶음 · -a 거부).
    /// 속성은 ShowProperties 의 이름만 (대소문자 무시)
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
            if (!ShowProperties.Contains(p)) return false;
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
                // 값을 받는 글자(-nproduction · -lapp=foo · -c · -L · -v)나 -x=값 을 만나면 그 뒤는 값이라 o 가 있어도 -o 가 아니다
                var o = 1;
                while (o < x.Length && x[o] != 'o')
                    o = "nlcLv".IndexOf(x[o]) >= 0 || (o + 1 < x.Length && x[o + 1] == '=') ? x.Length : o + 1;
                if (o >= x.Length) continue;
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
        !a.Any(x => LongPrefix(x, "rawfile", "slurpfile", "argfile", "run-tests", "from-file", "library-path", "args", "jsonargs") || ShortHas(x, "fL") || JqUnsafeRx.IsMatch(x) || JqEndlessRx.IsMatch(x) || JqHuge(x)) && JqSimple(a);

    /// <summary>jq 의 값 없는 짧은 옵션. -f · -L 은 파일을 읽어 ShJqOk 가 막는다</summary>
    private static readonly Regex JqShortRx = new(@"^-[nRsrjaSCMcehV]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// jq 인자를 옵션 · 프로그램(첫 위치 인자) · 파일로 나눈다. jq 는 - 다음이 영문자나 - 일 때만 옵션으로 읽고 '-(0),.' · '-1,.' 은 프로그램으로 읽는다 —
    /// 그것을 옵션으로 보면 진짜 파일이 프로그램 자리로 밀려 허용 위치 검사를 받지 않는다. 그래서 아는 옵션이 아닌 - 인자가 하나라도 있으면 false
    /// (판마다 뜻이 다른 -- 도). 위치 인자가 없으면 program 은 null: 파이프 뒤의 jq 는 . 으로 돈다
    /// </summary>
    private static bool JqSplit(List<string> a, out string? program)
    {
        program = null;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length > 1 && x[0] == '-')
            {
                if (x == "--indent") { if (++i >= a.Count || a[i].Length != 1 || !char.IsAsciiDigit(a[i][0])) return false; }
                else if (!JqShortRx.IsMatch(x) && !(x.StartsWith("--", StringComparison.Ordinal) && ShReadSpecs["jq"].LongFlag.Contains(x[2..]))) return false;
            }
            else if (program == null) program = x;
            else if (x.Contains('*')) return false;
        }
        return true;
    }

    /// <summary>프로그램 자리가 분명하고, 프로그램이 좁은 문법 안이다</summary>
    private static bool JqSimple(List<string> a) => JqSplit(a, out var program) && (program == null || new JqSimpleProgram(program).Ok());

    /// <summary>input · inputs 는 -n 이어도 입력을 읽는다 (파일이 없으면 표준 입력을 기다린다)</summary>
    private static readonly Regex JqInputRx = new(@"(?<![\w.$])inputs?(?!\w)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>ps 출력 형식 지정(-o · -O · --format · BSD o)에 환경 변수 항목(environ · env)이 있다</summary>
    private static bool PsFormatHasEnv(string val) =>
        val.Contains("environ", StringComparison.OrdinalIgnoreCase) ||
        val.Split(',', ' ').Any(p => p.Split('=', 2)[0].Trim().Equals("env", StringComparison.OrdinalIgnoreCase));

    /// <summary>netstat -I · -A 의 값: 인터페이스 · 주소군 이름. 간격은 atoi 로 읽으므로 +5 · " 5" 도 간격이다</summary>
    private static readonly Regex NetstatNameRx = new(@"^=?[A-Za-z][A-Za-z0-9_.:,@-]*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const string PsBsdFlags = "aHSTVLXZMcfghjlmnrsuvwx", PsValueUnix = "CgGpqstuUoO", PsValueBsd = "oOpqktU";

    /// <summary>-e 와 같이 써도 첫 해석이 실패하지 않는 짧은 · 긴 옵션 (서로 부딪치는 조합은 PsRereadSafe 가 본다). N 은 없다: procps 3.3.10 의 BSD 식 N 은 값을 받아 틀린 낱말을 삼킨다</summary>
    private const string PsSureFlags = "AadefFlLTmHwcjMZPy";
    private static readonly HashSet<string> PsSureLong = new(StringComparer.Ordinal) { "forest", "deselect", "cumulative" };
    private static readonly HashSet<string> PsHeadings = new(StringComparer.Ordinal)
    {
        "headers", "headings", "no-headers", "no-heading", "no-headings", "no-header", "noheader", "noheaders", "noheading", "noheadings",
    };

    /// <summary>번호는 strtoul(…, 0) 으로 읽는다: 0 과 08 은 오류다</summary>
    private static readonly Regex PsPidsRx = new(@"^[1-9][0-9]{0,8}(?:,[1-9][0-9]{0,8})*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsNamesRx = new(@"^[A-Za-z0-9_.-]+(?:,[A-Za-z0-9_.-]+)*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsSpecRx = new(@"^[A-Za-z0-9_%:=,+~. -]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsSureUserRx = new(@"^(?:root|0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>ps 의 옵션 하나: 짧은 옵션은 글자, 긴 옵션은 이름, 뒤에 적은 번호는 "" · 값 (없으면 null)</summary>
    private readonly record struct PsOpt(string Name, string? Value);

    /// <summary>
    /// ps: 환경 변수는 BSD 형식 e (ps e · auxe · a ue · e1234 · axeopid,args — 값을 받는 글자나 숫자가 나오기 전 어디에든)와 -o/-O/--format 의 environ · env 로 나온다.
    /// '-' 를 붙인 -e 는 모든 프로세스지만, 첫 해석(UNIX 식)이 오류로 끝나면 procps 는 같은 낱말을 BSD 식으로 다시 읽어 환경 변수 표시로 바꾼다
    /// (-efx · -auxe · -ef -o pid,args · -ef -u 없는계정) → '-' 낱말에 e 가 있으면 첫 해석이 실패할 수 없는 꼴만 받는다.
    /// BSD 의 ps 는 -e 가 처음부터 환경 변수 표시다 (배너의 OpenSSH 로는 구별되지 않는다) → 리눅스로 확인된 서버에서만 받는다
    /// </summary>
    private static bool ShPsOk(List<string> a)
    {
        var opts = new List<PsOpt>();
        var reread = false;   // BSD 식으로 다시 읽으면 e 가 켜지는 낱말이 있다
        var bsd = false;     // '-' 없는 BSD 낱말이 있다
        var sureBsd = true;  // 그 낱말이 모두 f(트리) · w(너비)뿐이다 — 첫 해석을 실패시키지 않는다
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (name.Length == 0) return false;
                string? val = null;
                if (eq >= 0) val = x[(eq + 1)..];
                else if (Array.IndexOf(ShOptions["ps"].LongValues, name) >= 0) { if (++i >= a.Count) return false; val = a[i]; }
                if (LongPrefix(x, "format") && PsFormatHasEnv(val ?? "")) return false;
                opts.Add(new(name, val));
                continue;
            }
            if (IsShortOpt(x))
            {
                reread |= x.Skip(1).TakeWhile(c => PsValueBsd.IndexOf(c) < 0 && !char.IsAsciiDigit(c)).Contains('e');
                for (var k = 1; k < x.Length; k++)
                {
                    if (PsValueUnix.IndexOf(x[k]) < 0) { opts.Add(new(x[k].ToString(), null)); continue; }
                    var glued = k + 1 < x.Length;
                    if (!glued && ++i >= a.Count) return false;
                    var val = glued ? x[(k + 1)..] : a[i];
                    if (!glued && val.Length > 1 && val[0] == '-') return false;   // 다시 읽을 때 값이 아니라 옵션이 될 수 있다
                    if (x[k] is 'o' or 'O' && PsFormatHasEnv(val)) return false;
                    opts.Add(new(x[k].ToString(), val));
                    break;
                }
                continue;
            }
            if (PsPidsRx.IsMatch(x)) { opts.Add(new("", x)); continue; }
            bsd = true;
            if (x.Any(c => c is not ('f' or 'w'))) sureBsd = false;
            else if (x.Contains('f')) opts.Add(new("forest", null));
            if (!PsBsdWordOk(a, ref i)) return false;
        }
        return !reread || (!_notLinux && sureBsd && PsRereadSafe(opts, bsd));
    }

    /// <summary>'-' 없는 BSD 글자 묶음: 아는 글자만(e 는 환경 변수라 없다), 값을 받는 글자나 숫자부터는 나머지(없으면 다음 낱말)가 값이다</summary>
    private static bool PsBsdWordOk(List<string> a, ref int i)
    {
        var x = a[i];
        var k = 0;
        while (k < x.Length && PsBsdFlags.IndexOf(x[k]) >= 0) k++;
        if (k == x.Length) return true;
        if (k > 0 && char.IsAsciiDigit(x[k])) return PsPidsRx.IsMatch(x[k..]);
        if (PsValueBsd.IndexOf(x[k]) < 0) return false;
        var format = x[k] is 'o' or 'O';
        if (k + 1 < x.Length) return !(format && PsFormatHasEnv(x[(k + 1)..]));
        if (++i >= a.Count) return x[k] == 't';   // t 만 적으면 지금 터미널
        // 떼어 쓴 값이 글자 묶음처럼 보이면 값으로 읽지 않는 ps 에서 e 가 켜진다 (ps axo etime 처럼 형식 이름은 어디서나 값이다)
        return format ? !PsFormatHasEnv(a[i]) && a[i] != "e" : !Regex.IsMatch(a[i], @"^[A-Za-z]*e[A-Za-z]*\z");
    }

    /// <summary>
    /// 첫 해석이 실패할 수 없는 옵션 조합이다 (procps parser.c · sortformat.c 의 오류 조건). 형식 · 정렬 이름이 틀린 것은 다시 읽어도 똑같이 틀리므로 보지 않는다
    /// (다시 읽을 때 틀린 낱말을 값으로 삼키는 글자가 없을 때만 맞는 말이다 — PsSureFlags 의 N).
    /// 모르는 옵션 · 서버에 있는지 알 수 없는 이름(계정 · 터미널)은 거부
    /// </summary>
    private static bool PsRereadSafe(List<PsOpt> opts, bool bsdWord)
    {
        foreach (var (name, value) in opts)
        {
            var ok = name switch
            {
                "o" or "format" or "sort" => value != null && PsSpecRx.IsMatch(value),
                "" or "p" or "pid" or "ppid" => value != null && PsPidsRx.IsMatch(value),
                "C" => value != null && PsNamesRx.IsMatch(value),   // 없는 이름이어도 오류가 아니다
                "u" or "U" or "user" or "User" => value != null && PsSureUserRx.IsMatch(value),
                "cols" or "columns" or "width" or "rows" or "lines" => value != null && Regex.IsMatch(value, @"^[1-9][0-9]{0,8}\z"),
                _ => value == null && (name.Length == 1 ? PsSureFlags.Contains(name[0]) : PsSureLong.Contains(name) || PsHeadings.Contains(name)),
            };
            if (!ok) return false;
        }
        bool Has(params string[] names) => opts.Any(o => names.Contains(o.Name));
        // 정해진 출력 꼴과 -o 는 같이 쓸 수 없다 · -y 는 -l 이 있어야 한다
        if (Has("o", "format") && Has("f", "F", "l", "j", "c", "y", "M", "Z", "P")) return false;
        if (Has("y") && !Has("l")) return false;
        // 스레드 표시는 하나만, 트리와 같이 쓸 수 없다
        var threads = opts.Where(o => o.Name is "L" or "T" or "m").Select(o => o.Name).Distinct().Count();
        if (threads > 1 || (threads == 1 && Has("H", "forest"))) return false;
        // 뒤에 적은 번호 · BSD 낱말은 기본 고르기를 BSD 식으로 바꿔 -a · -d 와 부딪친다
        if ((bsdWord || Has("")) && Has("a", "d")) return false;
        return opts.Count(o => o.Name == "sort") <= 1 && opts.Count(o => PsHeadings.Contains(o.Name)) <= 1;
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

    /// <summary>textValues 를 주면 파일이 아닌 값(-g 검색어 · -t 식별자 · -u 유닛)이 든 낱말의 자리를 담는다 — 붙여 쓴 값(-g값 · --grep=값)은 그 낱말</summary>
    private static bool JournalArgsOk(List<string> a, HashSet<int>? textValues = null)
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
                    if (name is "grep" or "identifier" or "unit") textValues?.Add(i);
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
                    if (c is 'g' or 't' or 'u') textValues?.Add(i);
                    break;
                }
                return false;
            }
        }
        return true;
    }
}
