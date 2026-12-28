// sh 판정 보조 — 셸 내장 명령(test · [ · printf · ulimit)의 인자 허용 목록과 lspci
// 셸 내장 명령은 따옴표로 감싼 글자도 셸이 다시 해석한다: bash 의 test -v 'a[$(명령)]' 은 배열 첨자를 산술식으로 풀며 그 안의 명령을 실행한다.
// CheckSh 는 작은따옴표 안의 $( · 백틱을 글자로 보므로, 이런 명령은 인자 모양을 여기서 좁힌다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ test · [

    /// <summary>피연산자 하나를 받는 시험. -v · -R(변수 이름 — 첨자를 평가한다) · -o 옵션 · -a 파일은 뺐다</summary>
    private static readonly HashSet<string> TestUnary = new(StringComparer.Ordinal)
    {
        "-e", "-f", "-d", "-r", "-w", "-x", "-s", "-L", "-h", "-b", "-c", "-p", "-S", "-g", "-u", "-k", "-O", "-G", "-N", "-n", "-z",
    };

    private static readonly HashSet<string> TestTextOps = new(StringComparer.Ordinal) { "=", "==", "!=", "-nt", "-ot", "-ef" };
    private static readonly HashSet<string> TestNumberOps = new(StringComparer.Ordinal) { "-eq", "-ne", "-lt", "-le", "-gt", "-ge" };

    /// <summary>정수만 — ksh · zsh 의 [ 와 bash 의 [[ 는 -eq 의 피연산자를 산술식으로 푼다</summary>
    private static readonly Regex TestNumberRx = new(@"^-?[0-9]{1,18}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>경로 · 이름에 쓰는 글자만 ($ · 백틱 · [ · ( · 와일드카드 없음). 맨 앞의 - 는 연산자와 헷갈려 받지 않는다</summary>
    private static readonly Regex TestOperandRx = new(@"^[A-Za-z0-9_./~:@%+,= -]*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>"$HOME" · "$USER" (CheckSh 가 큰따옴표 안에서 허용하는 두 변수)</summary>
    private static readonly Regex HomeUserVarRx = new(@"\$(?:HOME|USER)(?!\w)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool TestOperandOk(string x) =>
        !x.StartsWith('-') && !TestTextOps.Contains(x) && TestOperandRx.IsMatch(HomeUserVarRx.Replace(x, "h"));

    /// <summary>
    /// test · [ 의 인자 전체가 "시험 [-a|-o 시험]…" 꼴이고, 시험은 -f 경로 · 값 = 값 · 정수 -eq 정수 · 값 하나 중 하나다.
    /// 이 밖의 낱말(-v · -R · -t · 괄호 · 펼쳐질 와일드카드)이 하나라도 있으면 false
    /// </summary>
    private static bool ShTestOk(string cmd, List<string> a)
    {
        var end = a.Count;
        if (cmd == "[") { if (end == 0 || a[^1] != "]") return false; end--; }
        if (end == 0) return true;   // test · [ ] 는 거짓을 돌려줄 뿐이다
        for (var i = 0; ;)
        {
            if (i + 2 < end && TestNumberOps.Contains(a[i + 1]))
            {
                if (!TestNumberRx.IsMatch(a[i]) || !TestNumberRx.IsMatch(a[i + 2])) return false;
                i += 3;
            }
            else if (i + 2 < end && TestTextOps.Contains(a[i + 1]))
            {
                if (!TestOperandOk(a[i]) || !TestOperandOk(a[i + 2])) return false;
                i += 3;
            }
            else if (i + 1 < end && TestUnary.Contains(a[i]))
            {
                if (!TestOperandOk(a[i + 1])) return false;
                i += 2;
            }
            else
            {
                if (i >= end || !TestOperandOk(a[i])) return false;
                i++;
            }
            if (i == end) return true;
            if (a[i] is not ("-a" or "-o")) return false;
            i++;
        }
    }

    // ================================================================ printf

    /// <summary>글자로만 쓰는 변환(%s %b %c %q %%). 너비 · 정밀도는 세 자리까지 — %999999999d 는 한 번에 1GB 를 만든다</summary>
    private static readonly Regex PrintfTextRx = new(@"%(?:%|[-+ #0]*[0-9]{0,3}(?:\.[0-9]{1,3})?[sbcq])", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>수로 쓰는 변환(%d %i %u %o %x %X %f %e %g …)</summary>
    private static readonly Regex PrintfNumberRx = new(@"%[-+ #0']*[0-9]{0,3}(?:\.[0-9]{1,3})?[diouxXfFeEgG]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>형식 안에서 이스케이프로 만든 %(\x25 · \45 · \045 · \u0025). bash · dash 는 글자로 찍지만, 이스케이프를 먼저 푸는 셸에서는 뒤의 n 과 만나 %n 이 된다</summary>
    private static readonly Regex PrintfEscapedPercentRx = new(@"\\(?:0*45|[xuU]\{?0*25)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PrintfNumberArgRx = new(@"^[-+]?[0-9]+(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// printf: -v 변수 · %n(그 이름의 변수에 쓴다 — printf '%n' PATH 는 셸의 PATH 를 바꾼다) · 모르는 변환(%*d · %(…)T)은 거부.
    /// ksh · zsh 는 수 변환의 인자를 산술식으로 풀므로(첨자 속 명령 실행 · 변수 대입) 그때는 수만 받고, 인자의 $ · 백틱은 "$HOME" · "$USER" 말고는 거부
    /// </summary>
    private static bool ShPrintfOk(List<string> a)
    {
        if (a.Count > 0 && a[0] == "--") a = a.Skip(1).ToList();   // printf -- '--- 구분선 ---\n'
        else if (a.Count > 0 && a[0].StartsWith('-')) return false;
        if (a.Count == 0) return true;
        if (PrintfEscapedPercentRx.IsMatch(a[0])) return false;
        var text = PrintfTextRx.Replace(a[0], "");
        var rest = PrintfNumberRx.Replace(text, "");
        if (rest.Contains('%')) return false;
        var args = a.Skip(1).ToList();
        if (text != rest && !args.All(x => PrintfNumberArgRx.IsMatch(x))) return false;
        return !args.Any(x => HomeUserVarRx.Replace(x, "").IndexOfAny(new[] { '$', '`' }) >= 0);
    }

    // ================================================================ 출력 너비

    /// <summary>% 형식의 네 자리 이상 너비 · 정밀도 (date +%999999999Y · stat -c '%999999999n' · find -printf · rpm --qf)</summary>
    private static readonly Regex WideFormatRx = new(@"%[^A-Za-z%]*[0-9]{4}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>칸 이름 뒤에 적는 너비: ps -o comm:9999 · dpkg-query -f '${Package;-9999}'</summary>
    private static readonly Regex WideColumnRx = new(@"[:;]-?[0-9]{4}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>세 자리 이하 십진수가 아닌 dpkg-query 너비. dpkg 는 strtol(…, 0) 으로 읽어 16진수 · 앞 공백 · + 도 수로 받는다 (${Package;0x3B9ACA00})</summary>
    private static readonly Regex DpkgOddWidthRx = new(@"\$\{[^};]*;(?!-?[0-9]{1,3}\})", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SmallWidthRx = new(@"^[-+]?[0-9]{1,3}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 출력 형식 · 너비 옵션이 세 자리까지다. 그보다 크면 한 줄이 몇 GB 가 될 수 있다. printf · awk 는 각자의 형식 검사가 본다.
    /// 경로 · 필터의 %20 뒤 연도(app%202024.log)나 jq 의 나머지(% 1000)는 너비가 아니므로 형식을 받는 자리만 본다. docker 는 {{ }} 안, jq 는 strftime 이 있을 때만
    /// </summary>
    private static bool ShWidthOk(string cmd, List<string> a) => cmd switch
    {
        "date" or "rpm" => !a.Any(x => WideFormatRx.IsMatch(x)),
        "stat" => OptionValues(a, "c", "", "format", "printf").All(NotWide),
        "find" => !a.Where((x, i) => At(a, i - 1) == "-printf").Any(x => WideFormatRx.IsMatch(x)),
        "ls" or "ll" or "du" => OptionValues(a, "", "", "time-style").All(NotWide),
        "docker" or "podman" => a.All(x => !x.Contains("{{", StringComparison.Ordinal) || (NotWide(x) && DockerTemplateOk(x))),
        "jq" => !a.Any(x => x.Contains("strf", StringComparison.Ordinal) && WideFormatRx.IsMatch(x)),
        "ps" => !a.Any(x => WideColumnRx.IsMatch(x)),
        "dpkg-query" => !a.Any(x => WideColumnRx.IsMatch(x) || DpkgOddWidthRx.IsMatch(x)),
        "numfmt" => !a.Any(x => WideFormatRx.IsMatch(x)) && OptionValues(a, "", "", "padding").All(Small),
        "nl" => OptionValues(a, "w", ShReadSpecs["nl"].ShortValue, "number-width").All(Small),
        "diff" => OptionValues(a, "W", "", "width", "tabsize").All(Small) && OptionValues(a, "", "", DiffFormats).All(NotWide),
        _ => true,
    };

    /// <summary>diff 의 줄 · 묶음 형식 (%999999999dn). 약어(--line · --old-g)는 OptionValues 가 접두로 본다</summary>
    private static readonly string[] DiffFormats = S(
        "line-format old-line-format new-line-format unchanged-line-format old-group-format new-group-format unchanged-group-format changed-group-format");

    private static bool Small(string value) => SmallWidthRx.IsMatch(value);

    private static bool NotWide(string value) => !WideFormatRx.IsMatch(value);

    /// <summary>
    /// 적은 옵션의 값들 (붙여 쓴 값 · = · 다음 낱말). 묶음 안의 글자는 값인지 몰라도 옵션으로 보되(안전한 쪽), stops 의 글자를 만나면 나머지는 그 옵션의 값이다 (nl -bpwarn)
    /// </summary>
    private static IEnumerable<string> OptionValues(List<string> a, string letters, string stops, params string[] names)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (LongPrefix(x, names)) yield return x.IndexOf('=') is var eq and >= 0 ? x[(eq + 1)..] : At(a, i + 1);
            else if (IsShortOpt(x) && x.IndexOfAny((letters + stops).ToCharArray(), 1) is var k and > 0 && letters.Contains(x[k])) yield return k + 1 < x.Length ? x[(k + 1)..] : At(a, i + 1);
        }
    }

    // ================================================================ ulimit · lspci

    /// <summary>
    /// ulimit: 값 없는 조회만. bash 는 붙여 쓴 값(-s1024 · -c0 · -cunlimited)도 받아 한도를 바꾸므로 한도 글자는 하나만, 그 앞에 -H · -S 만 (-Hn).
    /// -a 는 값을 받지 않아 뒤에도 H · S 를 붙일 수 있다 (-aH)
    /// </summary>
    private static readonly Regex UlimitQueryRx = new(@"^-(?:[HS]*[A-Za-z]|[HS]*a[HS]*)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool ShUlimitOk(List<string> a) => a.All(x => UlimitQueryRx.IsMatch(x));

    /// <summary>
    /// lspci: 보기 옵션(-v -k -n -t -m -D)과 고르기(-s 자리 · -d 제조사:장치)만. -q/-Q 는 모르는 장치를 DNS 로 묻고 -O net.domain= 은 그 도메인을,
    /// net.cache_name= 은 쓸 파일을 정한다. -i · -p · -F 는 파일을 읽고 -H · -A · -M · -xxx 는 하드웨어를 직접 건드린다
    /// </summary>
    private static bool ShLspciOk(List<string> a)
    {
        if (a.Count == 1 && a[0] == "--version") return true;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (!IsShortOpt(x)) return false;
            for (var k = 1; k < x.Length; k++)
            {
                if ("vkntmD".IndexOf(x[k]) >= 0) continue;
                if (x[k] is not ('s' or 'd')) return false;
                var val = k + 1 < x.Length ? x[(k + 1)..] : At(a, ++i);
                if (!Regex.IsMatch(val, @"^[0-9A-Fa-f:.*]+\z", RegexOptions.CultureInvariant)) return false;
                break;
            }
        }
        return true;
    }

    // ================================================================ kubectl 로그 수준

    /// <summary>
    /// kubectl -v/--v: 8 이상은 API 응답 본문(파드 환경 변수 값 등)을 stderr 로 낸다 → 0~6 한 자리 숫자만. 파일별로 수준을 올리는 --vmodule 도 거부.
    /// 값 옵션의 값인지 따지지 않고 옵션 모양의 낱말을 모두 본다 (안전한 쪽)
    /// </summary>
    private static bool KubectlVerbosityOk(List<string> a)
    {
        static bool Level(string v) => v.Length == 1 && v[0] is >= '0' and <= '6';
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = x.IndexOf('=');
                var name = KubectlArgs.LongName(eq < 0 ? x : x[..eq]);
                if (name == "--vmodule" || (name == "--v" && !Level(eq < 0 ? At(a, i + 1) : x[(eq + 1)..]))) return false;
                continue;
            }
            if (!IsShortOpt(x)) continue;
            for (var k = 1; k < x.Length; k++)
            {
                if (x[k] == 'v')
                {
                    var rest = x[(k + 1)..];
                    if (rest.StartsWith('=')) rest = rest[1..];
                    else if (rest.Length == 0) rest = At(a, i + 1);
                    if (!Level(rest)) return false;
                    break;
                }
                // 값을 받는 글자(-lapp=v8 · -nv8 · -o · -c · -L)나 -x=값 이면 나머지는 값이다
                if ("nlocL".IndexOf(x[k]) >= 0 || (k + 1 < x.Length && x[k + 1] == '=')) break;
            }
        }
        return true;
    }

    // ================================================================ 끝나지 않거나 메모리를 크게 잡는 jq 프로그램 (배수를 세는 문법 검사는 .ShJq, awk 는 .ShAwk)

    /// <summary>끝나지 않을 수 있는 jq 함수: def(재귀) · repeat · while · until · range · 인자 있는 recurse. 필드 이름(.while)은 해당 없다</summary>
    private static readonly Regex JqEndlessRx = new(@"(?<![\w.$])(?:def|repeat|while|until|range)(?!\w)|(?<![\w.$])recurse\s*\(", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>combinations(수) · 빈 자리에 맞는 gsub("";…) · gsub("^";…) (jq 1.6 까지 끝나지 않는다)</summary>
    private static readonly Regex JqHugeCallRx = new(@"(?<![\w.$])(?:combinations\s*\(|gsub\s*\(\s*""[\^$]*"")", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>문자열에 바로 붙은 곱셈("x" * 1000000000 — 그만큼 되풀이한다)과 아주 큰 수(아홉 자리 이상 · 1e9)를 곱하는 것. 수끼리의 .a * 100 은 해당 없다</summary>
    private static readonly Regex JqHugeRepeatRx = new(@"""[\s)]*\*|\*[\s(]*""|\*[\s(]*(?:[0-9]{9}|[0-9.]+[eE])|(?:[0-9]{9}|[0-9][eE]\+?[0-9]+)[\s)]*\*", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex JqStringRx = new(@"""(?:[^""\\]|\\.)*""", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool JqHuge(string x) =>
        JqHugeCallRx.IsMatch(x) ||
        JqHugeRepeatRx.IsMatch(JqStringRx.Replace(x, "\"\"")) ||               // 문자열 안의 * 는 글자다 (test("^a.*"))
        (x.Contains("\\(", StringComparison.Ordinal) && JqHugeRepeatRx.IsMatch(x));   // "\(…)" 안은 다시 식이라 원문도 본다
}
