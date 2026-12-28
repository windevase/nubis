// sh 판정 보조 — ps: 첫 해석이 실패할 수 없는 꼴만
// procps 는 낱말을 UNIX 식으로 읽다가 오류가 나면 같은 낱말을 BSD 식으로 처음부터 다시 읽고, 그때 '-' 낱말의 e 는 "환경 변수도 보임" 이 된다.
// 어떤 낱말이 실패를 부르고 다시 읽을 때 누구의 값으로 먹히는지는 판마다 다르다 (3.3.10 의 BSD 식 N 은 값을 받는다: ps -N --sort -e 1234).
// 위험한 꼴을 나열하면 계속 빠지므로, e 가 있든 없든 실패할 수 없음을 아는 꼴만 받는다. 있는지 알 수 없는 이름(계정 · 터미널)과 모르는 칸 이름은 승인 창으로
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>'-' 뒤의 값 없는 글자. x 는 없다: ps -ax · -aux 는 첫 해석이 언제나 실패해 BSD 식으로 읽힌다 (같은 조회는 ps ax · ps aux)</summary>
    private const string PsDashFlags = "AadefFlLTmHwcjMZPyN";

    /// <summary>'-' 뒤의 값을 받는 글자. -t(터미널) · -g · -G · -s · -q · -O 는 없다</summary>
    private const string PsDashValues = "opCuU";

    /// <summary>'-' 없는 BSD 낱말의 값 없는 글자. e(환경 변수) · 값을 받는 k t U q O · 판마다 뜻이 다른 m M N L T V 는 없다</summary>
    private const string PsBsdFlags = "axuwfljsvrcnShgHZ";

    private static readonly HashSet<string> PsLongFlags = new(StringComparer.Ordinal) { "forest", "deselect", "cumulative" };
    private static readonly HashSet<string> PsLongValues = new(StringComparer.Ordinal)
    {
        "sort", "format", "pid", "ppid", "user", "User", "cols", "columns", "width", "rows", "lines",
    };
    private static readonly HashSet<string> PsHeadings = new(StringComparer.Ordinal)
    {
        "headers", "headings", "no-headers", "no-heading", "no-headings", "no-header", "noheader", "noheaders", "noheading", "noheadings",
    };

    /// <summary>출력하거나 정렬할 수 있는 칸: procps 가 아는 이름 가운데 흔한 것 (environ 은 환경 변수라 없다)</summary>
    private static readonly HashSet<string> PsColumns = new(S(
        "%cpu %mem args blocked bsdstart bsdtime c caught cgroup class cls cmd comm command cp cputime cputimes egid egroup etime etimes euid euser f fgid fgroup flag flags " +
        "fname fuid fuser gid group ignored label lstart lwp maj_flt majflt min_flt minflt ni nice nlwp nwchan oom_score pagein pcpu pending pgid pgrp pid pmem policy ppid pri priority psr " +
        "rgid rgroup rss rssize rsz rtprio ruid ruser s sched sess session sgid sgroup sid size spid start start_time stat state stime suid suser sz thcount tid time tname " +
        "tpgid tt tty ucmd ucomm uid uname unit user vsize vsz wchan"), StringComparer.Ordinal);

    private static readonly Regex PsColumnRx = new(@"^(?<name>[a-z%_]+)(?::[1-9][0-9]{0,2})?(?:=[A-Za-z0-9_%./-]*)?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>번호는 strtoul(…, 0) 으로 읽는다: 0 과 08 은 오류다</summary>
    private static readonly Regex PsPidsRx = new(@"^[1-9][0-9]{0,8}(?:,[1-9][0-9]{0,8})*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsNumberRx = new(@"^[1-9][0-9]{0,8}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsNamesRx = new(@"^[A-Za-z0-9_.][A-Za-z0-9_.-]*(?:,[A-Za-z0-9_.-]+)*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsSureUserRx = new(@"^(?:root|0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool PsFormatOk(string value) =>
        value.Split(',', ' ').All(c => PsColumnRx.Match(c) is { Success: true } m && PsColumns.Contains(m.Groups["name"].Value));

    /// <summary>
    /// 떼어 쓴 정렬 값(--sort -rss)은 다시 읽힐 때 옵션이 될 수 있다 → 환경 변수 표시인 e 가 없거나, % 로 시작해 BSD 해석이 오류로 끝나는 것만
    /// (parse_bsd_option 의 default 갈래). 값을 삼키게 하는 -N 과 같이 쓰는 것은 ShPsOk 가 거부한다
    /// </summary>
    private static bool PsLooseSortOk(string value) => value.StartsWith("-%", StringComparison.Ordinal) || !value.Contains('e');

    private static bool PsSortOk(string value) => value.Split(',').All(c => PsColumns.Contains(c.Length > 0 && c[0] is '+' or '-' ? c[1..] : c));

    /// <summary>값이 어느 서버에서나 맞는 값이다. 이름은 짧은 옵션의 글자나 긴 옵션의 이름</summary>
    private static bool PsValueOk(string name, string value) => name switch
    {
        "o" or "format" => PsFormatOk(value),
        "sort" => PsSortOk(value),
        "p" or "pid" or "ppid" => PsPidsRx.IsMatch(value),
        // 없는 이름이어도 오류가 아니다. 다시 읽힐 때 N 으로 끝난 낱말은 다음 낱말을 삼켜, 그 판이 모르는 칸(-ocputimes)을 없애고 해석을 성공시킨다
        "C" => PsNamesRx.IsMatch(value) && !value.EndsWith('N'),
        "u" or "U" or "user" or "User" => PsSureUserRx.IsMatch(value),
        "cols" or "columns" or "width" or "rows" or "lines" => PsNumberRx.IsMatch(value),
        _ => false,
    };

    /// <summary>
    /// ps: 환경 변수는 BSD 낱말의 e (ps e · auxe) · environ 칸 · 다시 읽힌 -e 로 나온다 → 낱말마다 아는 글자와 어디서나 맞는 값만 받고, 조합은 PsRereadSafe 가 본다.
    /// 값을 받는 옵션 바로 뒤의 낱말은 언제나 그 값이고, - 로 시작하면 거부한다 (정렬 값만 PsLooseSortOk).
    /// BSD 의 ps 는 -e 가 처음부터 환경 변수 표시다 (배너의 OpenSSH 로는 구별되지 않는다) → 리눅스로 확인된 서버에서만 받는다
    /// </summary>
    private static bool ShPsOk(List<string> a)
    {
        if (a.Count == 1 && a[0] is "-V" or "--version" or "--help") return true;
        var opts = new List<string>();   // '-' 옵션은 글자, 긴 옵션은 이름, BSD 글자는 앞에 ' ' 를 붙인다
        var looseSort = false;   // --sort -값
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (PsNumberRx.IsMatch(x))
            {
                // 뒤에 적은 번호: 그 뒤는 끝까지 번호로 읽는다
                if (!a.Skip(i).All(PsNumberRx.IsMatch)) return false;
                opts.Add(" 1");
                break;
            }
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (PsLongValues.Contains(name))
                {
                    var value = eq >= 0 ? x[(eq + 1)..] : At(a, ++i);
                    if (eq < 0 && value.StartsWith('-'))
                    {
                        if (name != "sort" || !PsLooseSortOk(value)) return false;
                        looseSort = true;
                    }
                    if (!PsValueOk(name, value)) return false;
                }
                else if (eq >= 0 || !(PsLongFlags.Contains(name) || PsHeadings.Contains(name))) return false;
                opts.Add(name);
                continue;
            }
            var dash = IsShortOpt(x);
            // BSD 의 -C 는 값을 받지 않는다: -Ce 의 e 도 환경 변수 표시다
            if (dash && _notLinux && x.Skip(1).TakeWhile(c => c is not ('o' or 'p')).Contains('e')) return false;
            var (flags, values) = dash ? (PsDashFlags, PsDashValues) : (PsBsdFlags, "op");
            for (var k = dash ? 1 : 0; k < x.Length; k++)
            {
                var c = x[k].ToString();
                if (flags.Contains(x[k])) { opts.Add(dash ? c : " " + c); continue; }
                if (!values.Contains(x[k])) return false;
                var glued = k + 1 < x.Length;
                var value = glued ? x[(k + 1)..] : At(a, ++i);
                if ((!glued && value.StartsWith('-')) || !PsValueOk(c, value)) return false;
                opts.Add(dash ? c : " " + c);
                break;
            }
            if (!dash) opts.Add(" ");
        }
        return !(looseSort && opts.Contains("N")) && PsRereadSafe(opts);
    }

    /// <summary>첫 해석이 실패할 수 없는 옵션 조합이다 (procps parser.c · sortformat.c · select.c 의 오류 조건)</summary>
    private static bool PsRereadSafe(List<string> opts)
    {
        bool Has(params string[] names) => opts.Any(names.Contains);
        int Kinds(params string[] names) => names.Count(opts.Contains);
        if (Has("e"))
        {
            // -N 이 있으면 다시 읽을 때 뒤 낱말이 먹히고, 트리 · 너비 밖의 BSD 낱말은 -e 와 뜻이 섞인다
            if (_notLinux || Has("N") || opts.Any(o => o.Length == 2 && o[0] == ' ' && o is not (" f" or " w" or " 1"))) return false;
        }
        // 출력 꼴은 하나만: BSD 꼴끼리, BSD 꼴과 UNIX 꼴, 정해진 꼴과 -o 는 부딪친다. -y 는 -l 이 있어야 한다
        var bsdFormats = Kinds(" u", " l", " j", " s", " v");
        var unixFormats = Kinds("f", "F", "l", "j", "c", "y", "M", "Z", "P");
        if (bsdFormats > 1 || (bsdFormats == 1 && unixFormats > 0) || (Has("o", " o", "format") && (bsdFormats + unixFormats > 0 || Has(" Z")))) return false;
        if (Has("y") && !Has("l")) return false;
        // 스레드 표시는 하나만, 트리와 같이 쓸 수 없다
        var threads = Kinds("L", "T", "m", " H");
        if (threads > 1 || (threads == 1 && Has("H", "forest", " f"))) return false;
        // 뒤에 적은 번호 · BSD 낱말은 기본 고르기를 BSD 식으로 바꿔 -a · -d 와 부딪친다
        if (Has(" ", " 1") && Has("a", "d")) return false;
        return opts.Count(o => o == "sort") <= 1 && opts.Count(o => o == " h" || PsHeadings.Contains(o)) <= 1;
    }
}
