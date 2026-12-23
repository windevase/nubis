// sh 의 ping · traceroute · tracepath · host 를 끝나고 상한이 있는 형태로만 허용
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ ping · traceroute · host (끝나고 상한이 있는 형태만)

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
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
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
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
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

    /// <summary>tracepath: -n -b -4 -6 와 -m (1~30) · -l (≤1500) · -p (포트) 만, 대상 하나</summary>
    private static bool ShTracepathOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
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

    /// <summary>host: 두 번째 위치 인자는 질의할 DNS 서버 지정이라 대상은 하나. 옵션은 -a -v -d -r -4 -6 · -t 형식 · -W · -R (≤10)</summary>
    private static bool ShHostOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
            if (x is "-a" or "-v" or "-d" or "-r" or "-4" or "-6") continue;
            if (x == "-t") { if (i + 1 >= a.Count || !Regex.IsMatch(a[++i], @"^[A-Za-z0-9]+\z")) return false; continue; }
            if (x is "-W" or "-R") { if (i + 1 >= a.Count || !IntAtMost(a[++i], 10)) return false; continue; }
            return false;
        }
        return targets == 1;
    }
}
