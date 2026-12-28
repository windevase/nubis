// sh 의 ping · traceroute · tracepath · host · top · vmstat 류 · sleep · free 를 끝나고 상한이 있는 형태로만 허용
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ ping · traceroute · host (끝나고 상한이 있는 형태만, 대상은 NetTargetOk — Egress.cs)

    private static readonly Regex DecimalRx = new(@"^(?:[0-9]+\.?[0-9]*|\.[0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>min 이상 max 이하의 소수 (자릿수 8 이하, 지수 표기 없음)</summary>
    private static bool DecimalAtMost(string s, double max, double min = 0)
    {
        if (s.Length > 8 || !DecimalRx.IsMatch(s)) return false;
        var v = double.Parse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return v >= min && v <= max;
    }

    /// <summary>1 이상의 십진수이고 max 이하</summary>
    private static bool PositiveAtMost(string s, int max) => IntAtMost(s, max) && s.Any(c => c != '0');

    /// <summary>
    /// Linux ping: Windows(PingOk)와 같이 끝나고 상한이 있는 형태만 — -c N(1~10) 필수, -s ≤1500, -i 0.2~10, -w · -W ≤10, 대상 하나.
    /// 허용 플래그 -4 -6 -n -q -v -D -O. -f(flood) · -A(적응형) · -b(브로드캐스트) · -l(preload) · -I · -p · -R 등은 모두 거부
    /// </summary>
    private static bool ShPingOk(List<string> a)
    {
        var counted = false;
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { if (!NetTargetOk(x)) return false; targets++; continue; }
            if (x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("46nqvDO".IndexOf(c) >= 0) continue;
                if ("csiwW".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                var ok = c switch
                {
                    'c' => PositiveAtMost(val, 10),
                    's' => IntAtMost(val, 1500),
                    'i' => DecimalAtMost(val, 10, 0.2),
                    _ => DecimalAtMost(val, 10),   // -w · -W
                };
                if (!ok) return false;
                if (c == 'c') counted = true;
                break;
            }
        }
        return counted && targets == 1;
    }

    /// <summary>
    /// traceroute: -n -4 -6 -I -T -U 와 -m · -f (1~30) · -q (1~10) · -w (≤10) · -p (포트) 만, 대상 하나 (-g 경유지 · -i · -s · -A 등은 거부, 두 번째 위치 인자(패킷 길이)도 거부)
    /// </summary>
    private static bool ShTracerouteOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { if (!NetTargetOk(x)) return false; targets++; continue; }
            if (x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("n46ITU".IndexOf(c) >= 0) continue;
                if ("mfqwp".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                var ok = c switch
                {
                    'm' or 'f' => PositiveAtMost(val, 30),
                    'q' => PositiveAtMost(val, 10),
                    'w' => DecimalAtMost(val, 10),
                    _ => PositiveAtMost(val, 65535),   // -p
                };
                if (!ok) return false;
                break;
            }
        }
        return targets == 1;
    }

    private static readonly Regex TracepathPortRx = new(@"/[0-9]{1,5}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>tracepath: -n -b -4 -6 와 -m (1~30) · -l (≤1500) · -p (포트) 만, 대상 하나</summary>
    private static bool ShTracepathOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { if (!NetTargetOk(TracepathPortRx.Replace(x, ""))) return false; targets++; continue; }
            if (x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("nb46".IndexOf(c) >= 0) continue;
                if ("mlp".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                var ok = c switch { 'm' => PositiveAtMost(val, 30), 'l' => PositiveAtMost(val, 1500), _ => PositiveAtMost(val, 65535) };
                if (!ok) return false;
                break;
            }
        }
        return targets == 1;
    }

    // ================================================================ top · vmstat 류 · sleep · free (끝나는 형태만)

    private static readonly Regex StatValueRx = new(@"^[A-Za-z0-9_,.:/%=+-]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>top -o -%MEM (거꾸로 정렬)</summary>
    private static readonly Regex TopSortRx = new(@"^-%[A-Z]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>sar -s · -e 의 시각. 판에 따라 값이 선택이라 수만 적으면 간격으로 읽혀 끝나지 않을 수 있다</summary>
    private static readonly Regex SarTimeRx = new(@"^[0-9]{1,2}:[0-9]{2}(?::[0-9]{2})?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// top: 배치 모드(-b)이고 반복 횟수(-n N, 1~10)가 있어야 끝난다. 지연(-d)은 ≤10초. 너비(-w)는 수를 적을 때만. 값 받는 옵션 -p -u -U -o -O -e -E 만 더 허용, 긴 옵션 · 위치 인자 거부
    /// </summary>
    private static bool ShTopOk(List<string> a)
    {
        var batch = false;
        var counted = false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-' || x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (c == 'b') { batch = true; continue; }
                if ("cHiSs1".IndexOf(c) >= 0) continue;
                if ("ndpuUoOeEw".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                if (c == 'n') { if (!PositiveAtMost(val, 10)) return false; counted = true; }
                else if (c == 'd') { if (!DecimalAtMost(val, 10)) return false; }
                else if (c == 'w') { if (!PositiveAtMost(val, 999)) return false; }
                else if (!StatValueRx.IsMatch(val) || (val[0] == '-' && !(c == 'o' && TopSortRx.IsMatch(val)))) return false;   // -O 처럼 값을 받는지가 판마다 다른 옵션이 뒤의 옵션을 숨기지 못하게
                break;
            }
        }
        return batch && counted;
    }

    /// <summary>
    /// vmstat · iostat · mpstat · sar · pidstat: "간격 [횟수]" 인자(위치 인자)에서 간격만 주면 끝나지 않는다 → 간격이 있으면 횟수도 있어야 하고 둘 다 1~10.
    /// 값 받는 옵션을 알고 있어야 -P 1 5 처럼 옵션 값이 간격·횟수로 오인되지 않는다 → 명령마다 아는 옵션만 허용하고 나머지는 거부
    /// (sar -f/-o/-g · pidstat -e(프로그램 실행) 등 파일·실행 옵션 포함). iostat 은 간격 앞에 장치 이름을 받는다
    /// </summary>
    private static bool ShStatOk(string cmd, List<string> a)
    {
        string flags, values;
        string[] longs;
        switch (cmd)
        {
            case "vmstat": flags = "adDfmnstwyV"; values = "pS"; longs = new[] { "active", "forks", "slabs", "one-header", "stats", "disk", "disk-sum", "timestamp", "wide", "no-first" }; break;
            case "iostat": flags = "cdhHkmNtVxyzs"; values = "jg"; longs = new[] { "human", "pretty", "compact", "dec" }; break;
            case "mpstat": flags = "AuVnTH"; values = "INPo"; longs = new[] { "dec" }; break;
            case "sar": flags = "AbBdhHpqrStuvwWyzV"; values = "nPIsej"; longs = new[] { "human", "dec", "iface", "dev" }; break;
            default: flags = "dhIlrstuvwRV"; values = "pCGT"; longs = new[] { "human" }; break;   // pidstat
        }
        var positionals = new List<string>();
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { positionals.Add(x); continue; }
            if (x[1] == '-')
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (Array.IndexOf(longs, name) < 0 || (eq >= 0 && !StatValueRx.IsMatch(x[(eq + 1)..]))) return false;
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (flags.IndexOf(c) >= 0) continue;
                if (c == 'p' && cmd == "iostat")
                {
                    // -p [장치|ALL]: 숫자가 아닌 다음 인자만 장치 이름으로 받는다 (숫자는 간격)
                    if (k == x.Length - 1 && i + 1 < a.Count && !a[i + 1].StartsWith('-') && !a[i + 1].All(char.IsAsciiDigit)) { if (!StatValueRx.IsMatch(a[++i])) return false; }
                    else if (k < x.Length - 1 && !StatValueRx.IsMatch(x[(k + 1)..])) return false;
                    break;
                }
                if (values.IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                if (!StatValueRx.IsMatch(val) || val[0] == '-' || (cmd == "sar" && c is 's' or 'e' && !SarTimeRx.IsMatch(val))) return false;
                break;
            }
        }
        var first = positionals.FindIndex(p => p.All(char.IsAsciiDigit));
        if (first < 0) return positionals.Count == 0 || (cmd == "iostat" && positionals.All(p => StatValueRx.IsMatch(p)));   // 간격 없음 = 한 번만 출력
        if (first > 0 && (cmd != "iostat" || !positionals.Take(first).All(p => StatValueRx.IsMatch(p)))) return false;
        // BSD 의 vmstat · iostat 은 -w · -n · -t 등이 값을 받아 간격이 그 값으로 먹히고, 남은 횟수가 간격이 되어 끝나지 않는다 (vmstat -w 1 2)
        if (_notLinux && (cmd is "vmstat" or "iostat") && a.Any(x => x.StartsWith('-'))) return false;
        var nums = positionals.Skip(first).ToList();
        return nums.Count == 2 && nums.All(n => PositiveAtMost(n, 10));
    }

    /// <summary>sleep: 숫자 하나(초, 접미사 s 허용)이고 10초 이하 (infinity · m · h · d 접미사 · 여러 인자 거부)</summary>
    private static bool ShSleepOk(List<string> a) =>
        a.Count == 1 && DecimalAtMost(a[0].EndsWith('s') ? a[0][..^1] : a[0], 10);

    /// <summary>free: -s/--seconds(반복 출력)를 주면 -c/--count(1~10)도 있어야 하고 간격은 ≤10초</summary>
    private static bool ShFreeOk(List<string> a)
    {
        var repeat = false;
        var counted = false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') return false;
            if (x[1] == '-')
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (name is "seconds" or "count")
                {
                    var val = eq >= 0 ? x[(eq + 1)..] : At(a, ++i);
                    if (name == "seconds") { if (!DecimalAtMost(val, 10, 0.1)) return false; repeat = true; }
                    else { if (!PositiveAtMost(val, 10)) return false; counted = true; }
                }
                else if (name is not ("human" or "si" or "kilo" or "mega" or "giga" or "tera" or "peta" or "bytes" or "kibi" or "mebi" or "gibi" or "tebi" or "pebi"
                                      or "lohi" or "total" or "committed" or "wide" or "line")) return false;
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("bkmghltwvV".IndexOf(c) >= 0) continue;
                if (c is not ('s' or 'c')) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                if (c == 's') { if (!DecimalAtMost(val, 10, 0.1)) return false; repeat = true; }
                else { if (!PositiveAtMost(val, 10)) return false; counted = true; }
                break;
            }
        }
        return !repeat || counted;
    }

    /// <summary>host: 두 번째 위치 인자는 질의할 DNS 서버 지정이라 대상은 하나. 옵션은 -a -v -d -r -4 -6 · -t 형식 · -W · -R (≤10)</summary>
    private static bool ShHostOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { if (!NetTargetOk(x)) return false; targets++; continue; }
            if (x is "-a" or "-v" or "-d" or "-r" or "-4" or "-6") continue;
            if (x == "-t") { if (i + 1 >= a.Count || !Regex.IsMatch(a[++i], @"^[A-Za-z0-9]+\z")) return false; continue; }
            if (x is "-W" or "-R") { if (i + 1 >= a.Count || !IntAtMost(a[++i], 10)) return false; continue; }
            return false;
        }
        return targets == 1;
    }

    // ================================================================ seq (결과 개수 상한)

    private static readonly Regex SeqNumRx = new(@"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// seq: 숫자는 십진수 1~3개(지수·16진수·inf·nan 거부), 옵션은 -w · -s 구분자만 (-f 형식 지정 거부). 증분 0 은 끝나지 않으므로 거부,
    /// 결과 개수 (끝-처음)/증분+1 은 100000 이하
    /// </summary>
    private static bool ShSeqOk(List<string> a)
    {
        var nums = new List<double>();
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length <= 12 && SeqNumRx.IsMatch(x)) { nums.Add(double.Parse(x, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)); continue; }
            if (x is "-w" or "--equal-width") continue;
            if (x is "-s" or "--separator") { if (++i >= a.Count) return false; continue; }
            if (x.StartsWith("--separator=", StringComparison.Ordinal) || (x.Length > 2 && x[0] == '-' && x[1] == 's')) continue;
            return false;
        }
        double first = 1, inc = 1, last;
        switch (nums.Count)
        {
            case 1: last = nums[0]; break;
            case 2: first = nums[0]; last = nums[1]; break;
            case 3: first = nums[0]; inc = nums[1]; last = nums[2]; break;
            default: return false;
        }
        if (inc == 0) return false;
        if ((inc > 0 && last < first) || (inc < 0 && last > first)) return true;   // 출력 없음
        return Math.Floor((last - first) / inc + 1e-9) + 1 <= 100000;
    }

    // ================================================================ sysctl · lsb_release

    private static readonly Regex SysctlNameRx = new(@"^[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 커널 매개변수 이름 하나 (점 구분, 두 단계 이상). 비밀 키(net.ipv6.conf.*.stable_secret · net.ipv4.tcp_fastopen_key)와,
    /// 폴더 이름이라 그 키까지 한꺼번에 출력하는 것(net.ipv4 · net.ipv6.conf.eth0)은 거부
    /// </summary>
    private static bool SysctlNameOk(string n)
    {
        if (!SysctlNameRx.IsMatch(n) || n.Contains("secret", StringComparison.Ordinal) || n.Contains("_key", StringComparison.Ordinal)) return false;
        if (n is "net.ipv4" or "net.ipv6" or "net.ipv6.conf") return false;
        if (!n.StartsWith("net.ipv6.conf.", StringComparison.Ordinal)) return true;
        var parts = n.Split('.');
        return parts.Length >= 5 && (parts[^1].Contains('_') || parts[^1].All(char.IsAsciiLetterLower));   // eth0.100(VLAN) 은 폴더
    }

    /// <summary>sysctl: -n · -e 와 이름만 (-w · -p · --system · 이름=값 은 쓰기, -a 는 root 면 위의 비밀 키까지 출력)</summary>
    private static bool ShSysctlOk(List<string> a)
    {
        var names = a.Where(x => x is not ("-n" or "-e")).ToList();
        return names.Count > 0 && names.All(SysctlNameOk);
    }

    private static bool ShLsbReleaseOk(List<string> a) =>
        a.All(x => Regex.IsMatch(x, @"^(?:-[asdicrvh]+|--(?:all|short|description|id|codename|release|version|help))\z", RegexOptions.CultureInvariant));
}
