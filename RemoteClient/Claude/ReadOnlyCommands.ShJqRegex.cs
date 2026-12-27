// sh 판정 보조 — jq 의 정규식 함수(test · match · capture · scan · split · splits · sub · gsub): 되풀이해도 끝나고 결과가 입력에 비례하는 꼴만 받는다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    private sealed partial class JqSimpleProgram
    {
        private static readonly HashSet<string> RegexFunctions = new(StringComparer.Ordinal) { "test", "match", "capture", "scan", "split", "splits", "sub", "gsub" };

        private static readonly Regex FlagsRx = new(@"^[ginsx]*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>정규식에서 받지 않는 것: (?: · (?&lt;이름&gt; · (?i 밖의 (? (앞보기 · 뒤보기 · 조건), 묶음 다시 부르기 \g, 글자를 숨기는 JSON 의 \u</summary>
        private static readonly Regex RegexUnsafeRx = new(@"\(\?(?!:|<[A-Za-z_]|i[:)])|\\[gu]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>정규식의 되풀이 횟수 {n} · {n,} · {n,m}</summary>
        private static readonly Regex IntervalRx = new(@"\G\{(?<min>[0-9]{1,3})(?:,(?<max>[0-9]{0,3}))?\}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>글자 묶음 안의 [:이름:]</summary>
        private static readonly Regex PosixClassRx = new(
            @"\G\[:\^?(?:alnum|alpha|ascii|blank|cntrl|digit|graph|lower|print|punct|space|upper|word|xdigit):\]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>글자 묶음 안의 \x1f</summary>
        private static readonly Regex HexEscapeRx = new(@"\G\\x[0-9A-Fa-f]{2}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// 정규식 함수: 정규식과 옵션은 글자 그대로만. 바꿀 글자는 값 하나만 (옛 jq 는 여러 값이면 일치마다 곱해진다).
        /// 일치마다 붙는 바꿀 글자의 길이와, 결과로 나오는 묶음의 수를 배수에 곱한다
        /// </summary>
        private bool RegexCall(string name)
        {
            if (!Is(_k + 1, "(")) return false;
            _k += 2;
            if (!Plain(out var regex) || RegexUnsafeRx.IsMatch(regex)) return false;
            var groups = regex.Count(c => c == '(');
            _growth *= name switch { "scan" => groups + 1, "match" => Math.Max(1, groups), "capture" => Math.Max(1, groups / 4.0), _ => 1 };
            var text = new List<(Kind Kind, string Text)>();   // 바꿀 글자
            if (name is "sub" or "gsub")
            {
                if (!Is(_k++, ";")) return false;
                var from = _k;
                if (!Expr(out var inner, true, ";", ")") || inner) return false;
                text = _t.GetRange(from, _k - from);
                if (text.Any(t => t is { Kind: Kind.Op, Text: "," })) return false;
                _growth *= Math.Max(1, text.Where(t => t.Kind == Kind.Literal).Sum(t => t.Text.Length));
            }
            var flags = "";
            if (Is(_k, ";")) { _k++; if (!Plain(out flags) || !FlagsRx.IsMatch(flags)) return false; }
            // x 는 정규식의 공백을 지워 " " 가 빈 자리에 맞게 된다
            if ((name == "gsub" || (name == "sub" && flags.Contains('g'))) && (flags.Contains('x') || !NeverEmpty(regex) || !text.All(Countable))) return false;
            return Is(_k, ")");
        }

        /// <summary>되풀이해 붙여도 길이를 셀 수 있는 토큰: 문자열 · 묶음의 값 · 길이가 그대로인 함수. . 은 묶음 전체의 객체라 받지 않는다</summary>
        private static bool Countable((Kind Kind, string Text) t) => t.Kind switch
        {
            Kind.Number => false,
            Kind.Word => t.Text is "ascii_downcase" or "ascii_upcase",
            Kind.Op => t.Text is "+" or "//" or "|" or "?" or "(" or ")",
            _ => true,
        };

        /// <summary>
        /// 정규식(JSON 문자열의 안쪽 글자)이 빈 자리에 맞을 수 없다: | 로 나뉜 갈래마다 꼭 한 글자는 먹는다. jq 1.6 까지 gsub(" *";"") 는 끝나지 않는다.
        /// * · ? · {0 이 붙은 것은 없는 셈 치고, 모르는 꼴은 빈 자리에 맞는다고 본다
        /// </summary>
        private static bool NeverEmpty(string json)
        {
            if (!Regex.IsMatch(json, @"^(?:[^\\]|\\[\\""/nrt])*\z")) return false;
            var r = Regex.Replace(json, @"\\(.)", m => m.Groups[1].Value switch { "n" => "\n", "r" => "\r", "t" => "\t", var c => c });
            var i = 0;
            return Branches(0, out var eats) && eats && i == r.Length;

            bool Branches(int depth, out bool all)
            {
                all = true;
                bool eats = false, last = false;   // 앞의 조각들이 먹는가 · 바로 앞 조각이 먹는가 (수량자가 붙을 수 있다)
                if (depth > 8) return false;
                for (; i < r.Length && r[i] != ')'; i++)
                {
                    switch (r[i])
                    {
                        case '|':
                            all &= eats || last;
                            eats = last = false;
                            break;
                        case '^':
                        case '$':
                            eats |= last;
                            last = false;
                            break;
                        case '+':
                            break;
                        case '*':
                        case '?':
                            last = false;
                            break;
                        case '{':
                            var times = IntervalRx.Match(r, i);   // 횟수가 아닌 { 는 글자다. 건너뛰면 그 안의 | 를 놓친다 (xa{|b*|})
                            if (!times.Success) return false;
                            var (min, max) = (int.Parse(times.Groups["min"].Value), times.Groups["max"].Value);
                            if (min == 0 || (max.Length > 0 && int.Parse(max) < min)) last = false;   // {2,0} 은 {0,2} 로 읽힐 수 있다
                            i += times.Length - 1;
                            break;
                        case '[':
                            eats |= last;
                            i++;
                            if (i < r.Length && r[i] == '^') i++;
                            for (var from = i; i < r.Length && (r[i] != ']' || i == from); i++)
                            {
                                if (PosixClassRx.Match(r, i) is { Success: true } posix) { i += posix.Length - 1; continue; }
                                if (r[i] is '[' or '&') return false;
                                if (r[i] != '\\') continue;
                                // \c] 는 제어 문자 하나라 ] 까지 먹는다 — 한 글자(\x 는 두 자리)로 끝나는 것이 분명한 이스케이프만 받는다
                                if (HexEscapeRx.Match(r, i) is { Success: true } hex) { i += hex.Length - 1; continue; }
                                if (++i >= r.Length || !("dDwWsSntrhHfvae".Contains(r[i]) || (char.IsAscii(r[i]) && !char.IsAsciiLetterOrDigit(r[i])))) return false;
                            }
                            if (i >= r.Length) return false;
                            last = true;
                            break;
                        case '(':
                            eats |= last;
                            i++;
                            if (string.CompareOrdinal(r, i, "?i)", 0, 3) == 0) { i += 2; last = false; break; }   // (?i) 는 아무것도 먹지 않는다
                            if (i < r.Length && r[i] == '?')
                            {
                                i = r.IndexOfAny(new[] { ':', '>', ')' }, i);
                                if (i < 0 || r[i] == ')') return false;
                                i++;
                            }
                            if (!Branches(depth + 1, out last) || i >= r.Length) return false;
                            break;
                        case '\\':
                            eats |= last;
                            if (++i >= r.Length) return false;
                            last = "dDwWsSntrhH".Contains(r[i]) || !char.IsAsciiLetterOrDigit(r[i]);
                            if (!last && r[i] is not ('b' or 'B' or 'A' or 'z' or 'Z')) return false;
                            break;
                        default:
                            eats |= last;
                            last = true;
                            break;
                    }
                }
                all &= eats || last;
                return true;
            }
        }
    }
}
