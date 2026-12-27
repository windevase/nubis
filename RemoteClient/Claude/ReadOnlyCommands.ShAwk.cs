// sh 판정 보조 — awk 프로그램: 토큰으로 나눠 아는 함수 · 문장만 통과시키는 허용 목록과, 토큰 해석이 어긋나도 지키는 위험 낱말 검사
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>awk · gawk · mawk 의 인자 전체. 옵션은 -F 구분자 · -v 변수만 (-f 프로그램 파일, -i/-l 확장, -o/-p/-d 파일 쓰기 등 거부)</summary>
    private static bool ShAwkOk(List<string> a)
    {
        var i = 0;
        while (i < a.Count && a[i].StartsWith('-'))
        {
            var x = a[i];
            if (x is "-F" or "-v") { i += 2; continue; }
            if (x.StartsWith("-F", StringComparison.Ordinal) || (x.StartsWith("-v", StringComparison.Ordinal) && x.Length > 2)) { i++; continue; }
            if (x == "--") { i++; break; }
            return false;
        }
        if (i >= a.Count) return false;
        return !a.Any(AwkRawDanger) && AwkProgramOk(a[i]);
    }

    // ================================================================ 1) 위험 낱말 (문자열 · 정규식 안까지 원문 그대로)

    private static readonly Regex AwkWordRx = new("[A-Za-z0-9_]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>환경 변수 · 명령줄 · 이름으로 변수에 닿는 표</summary>
    private static readonly Regex AwkEnvRx = new(@"(?:ENVIRON|ARGV|ARGC|SYMTAB|FUNCTAB|PROCINFO)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 파이프(|) · 파일 쓰기(&gt;) · 간접 호출과 @load(@) · getline · 네트워크 파일(/inet) · system · 환경 변수가 어디에든 있다.
    /// awk 는 숫자가 끝난 자리에서 새 이름을 시작하므로 1system(…) · .5system(…) · 0xfsystem(…)(16진수)도 system 을 실행한다 —
    /// 정규식 낱말 경계(\b)나 "앞이 글자가 아님" 으로는 놓친다. 숫자로 시작하는 낱말은 그 이름으로 끝나기만 해도 막는다
    /// (글자로 시작하는 filesystem 은 하나의 이름이라 해당 없다)
    /// </summary>
    private static bool AwkRawDanger(string x)
    {
        if (x.IndexOfAny(new[] { '|', '>', '@' }) >= 0 || x.Contains("getline", StringComparison.Ordinal) ||
            x.StartsWith("/inet", StringComparison.Ordinal) || Regex.IsMatch(x, @"/inet[46]?(?:/|\z)", RegexOptions.CultureInvariant)) return true;
        foreach (Match m in AwkWordRx.Matches(x))
        {
            var w = m.Value;
            var env = AwkEnvRx.Match(w);
            if (char.IsAsciiDigit(w[0]) ? w.EndsWith("system", StringComparison.Ordinal) || env.Success : w == "system" || (env.Success && env.Index == 0)) return true;
        }
        return false;
    }

    // ================================================================ 2) 프로그램 허용 목록

    /// <summary>괄호가 붙어도 되는 내장 함수: 값만 계산한다 (system · close · fflush · strftime · systime 등은 없다)</summary>
    private static readonly HashSet<string> AwkFunctions = new(StringComparer.Ordinal)
    {
        "length", "substr", "index", "split", "sub", "gsub", "gensub", "match", "sprintf", "tolower", "toupper",
        "int", "sqrt", "exp", "log", "sin", "cos", "atan2", "rand", "srand", "asort", "asorti", "strtonum",
    };

    /// <summary>괄호가 붙어도 되는 문장 낱말 (print (…) · if (…) · in (…))</summary>
    private static readonly HashSet<string> AwkParenWords = new(StringComparer.Ordinal) { "if", "else", "for", "in", "print", "printf", "exit" };

    /// <summary>괄호 없이도 나오면 안 되는 낱말: 끝나지 않을 수 있는 문장(while · do) · 사용자 함수(재귀) · 허용하지 않은 내장 함수</summary>
    private static readonly HashSet<string> AwkDeniedWords = new(StringComparer.Ordinal)
    {
        "while", "do", "function", "func", "return", "switch", "case", "default", "system", "getline", "close", "fflush",
        "strftime", "systime", "mktime", "bindtextdomain", "dcgettext", "dcngettext", "extension", "stopme", "adump",
    };

    /// <summary>뒤의 / 가 나눗셈이 아니라 정규식의 시작인 낱말 (그 밖의 이름 뒤는 나눗셈)</summary>
    private static readonly HashSet<string> AwkRegexAfter = new(StringComparer.Ordinal) { "print", "printf", "in", "else", "exit", "delete", "next", "nextfile" };

    /// <summary>토큰 종류: i 이름 · n 숫자 · s 문자열 · r 정규식 · o 기호</summary>
    private readonly record struct AwkToken(char Kind, string Text);

    private static readonly Regex AwkNumberRx = new(@"\G(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][-+]?[0-9]+)?", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AwkSymbolRx = new(@"\G(?:\+\+|--|\+=|-=|\*=|/=|%=|\^=|==|!=|<=|&&|[-+*/%^!=<~&,;:?()\[\]{}$])", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>sprintf · printf 의 너비 · 정밀도가 네 자리 이상이거나 인자에서 온다(%*d) — 한 번에 큰 메모리를 잡는다</summary>
    private static readonly Regex AwkWideFormatRx = new(@"%[-+ #0'.]*(?:[0-9]*\.)?(?:\*|[0-9]{4})", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool AwkProgramOk(string prog)
    {
        var t = AwkTokens(prog);
        if (t == null) return false;
        for (var i = 0; i < t.Count; i++)
        {
            if (t[i].Kind == 's' && AwkWideFormatRx.IsMatch(t[i].Text)) return false;
            if (t[i].Kind != 'i') continue;
            var w = t[i].Text;
            if (AwkDeniedWords.Contains(w)) return false;
            if (IsSym(t, i + 1, "(") && !AwkFunctions.Contains(w) && !AwkParenWords.Contains(w)) return false;
            if (w == "for" && !AwkForOk(t, i)) return false;
        }
        return true;
    }

    /// <summary>
    /// awk 프로그램을 토큰으로 나눈다. 구현마다 다르게 읽을 수 있는 자리는 null(승인 창): 숫자에 바로 붙은 글자(1x · 0x1F) · 주석(#) · 역슬래시 ·
    /// 닫히지 않은 문자열과 정규식 · [ ] 안의 / · if (…) 바로 뒤의 /
    /// </summary>
    private static List<AwkToken>? AwkTokens(string p)
    {
        var list = new List<AwkToken>();
        var parens = new Stack<bool>();   // 열린 괄호가 if · for 의 것인가
        var headClosed = false;           // 직전 토큰이 if (…) · for (…) 의 닫는 괄호
        for (var i = 0; i < p.Length;)
        {
            var c = p[i];
            if (c is ' ' or '\t') { i++; continue; }
            var afterHead = headClosed;
            headClosed = false;
            if (c == '"')
            {
                var e = i + 1;
                while (e < p.Length && p[e] != '"') e += p[e] == '\\' ? 2 : 1;
                if (e >= p.Length) return null;
                list.Add(new('s', p[i..(e + 1)]));
                i = e + 1;
                continue;
            }
            if (c == '/' && AwkRegexStart(list))
            {
                var e = AwkRegexEnd(p, i);
                if (e < 0) return null;
                list.Add(new('r', p[i..(e + 1)]));
                i = e + 1;
                continue;
            }
            if (c == '/' && afterHead) return null;   // awk 는 정규식으로, 위 규칙은 나눗셈으로 읽는 자리
            if (char.IsAsciiLetter(c) || c == '_')
            {
                var m = AwkWordRx.Match(p, i);
                list.Add(new('i', m.Value));
                i += m.Length;
                continue;
            }
            var num = AwkNumberRx.Match(p, i);
            if (num.Success)
            {
                i += num.Length;
                if (i < p.Length && (char.IsAsciiLetterOrDigit(p[i]) || p[i] == '_')) return null;
                list.Add(new('n', num.Value));
                continue;
            }
            var sym = AwkSymbolRx.Match(p, i);
            if (!sym.Success) return null;
            if (c == '(') parens.Push(list.Count > 0 && list[^1] is { Kind: 'i', Text: "if" or "for" });
            if (c == ')')
            {
                if (parens.Count == 0) return null;
                headClosed = parens.Pop();
            }
            list.Add(new('o', sym.Value));
            i += sym.Length;
        }
        return parens.Count == 0 ? list : null;
    }

    /// <summary>/ 앞의 토큰이 값의 끝(이름 · 숫자 · 문자열 · 정규식 · ) · ] · ++ · --)이면 나눗셈, 아니면 정규식의 시작</summary>
    private static bool AwkRegexStart(List<AwkToken> t)
    {
        if (t.Count == 0) return true;
        var last = t[^1];
        return last.Kind switch
        {
            'i' => AwkRegexAfter.Contains(last.Text),
            'o' => last.Text is not (")" or "]" or "++" or "--"),
            _ => false,
        };
    }

    /// <summary>정규식을 닫는 / 의 자리. [ ] 안에 / 가 있으면 구현마다 끝을 다르게 보므로 -1</summary>
    private static int AwkRegexEnd(string p, int start)
    {
        var bracket = -1;   // 열린 [ 의 자리
        for (var i = start + 1; i < p.Length; i++)
        {
            if (p[i] == '\\') { i++; continue; }
            if (p[i] == '/') return bracket < 0 ? i : -1;
            if (p[i] == '[' && bracket < 0) { bracket = i; continue; }
            // 여는 [ 나 [^ 바로 뒤의 ] 는 글자다
            if (p[i] == ']' && bracket >= 0 && i != bracket + 1 && !(i == bracket + 2 && p[bracket + 1] == '^')) bracket = -1;
        }
        return -1;
    }

    // ================================================================ 3) for: 끝나는 꼴만

    private static bool IsSym(List<AwkToken> t, int i, string s) => i >= 0 && i < t.Count && t[i].Kind == 'o' && t[i].Text == s;

    /// <summary>경계값: 이름 · 이름[…] · 여섯 자리까지의 정수 · length(…) 를 + - 로 이은 것</summary>
    private static readonly Regex AwkBoundRx = new(
        @"^(?:(?:length \( [^()]*\) |[A-Za-z_]\w* \[ [^\[\]]*\] |[A-Za-z_]\w* |[0-9]{1,6} )(?:[-+] (?=\S)|\z))+(?<![-+] )\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// for (키 in 배열) 이거나 for (i = 시작; i &lt; 끝 [&amp;&amp; 조건]; i++ · ++i · i += 양의 정수) 이고 본문이 i 와 끝 값을 바꾸지 않는다.
    /// 조건이 비었거나 상수인 것(for(;;) · for(;1;)), 늘지 않는 것(i += 0)은 끝나지 않는다
    /// </summary>
    private static bool AwkForOk(List<AwkToken> t, int at)
    {
        if (!IsSym(t, at + 1, "(")) return false;
        var close = AwkMatch(t, at + 1, "(", ")");
        if (close < 0) return false;
        var head = t.GetRange(at + 2, close - at - 2);
        if (head.Count == 3 && head[0].Kind == 'i' && head[1] is { Kind: 'i', Text: "in" } && head[2].Kind == 'i') return true;

        var s1 = head.FindIndex(x => x is { Kind: 'o', Text: ";" });
        var s2 = s1 < 0 ? -1 : head.FindIndex(s1 + 1, x => x is { Kind: 'o', Text: ";" });
        if (s2 < 0 || head.FindIndex(s2 + 1, x => x is { Kind: 'o', Text: ";" }) >= 0) return false;
        var init = head.GetRange(0, s1);
        var cond = head.GetRange(s1 + 1, s2 - s1 - 1);
        var step = head.GetRange(s2 + 1, head.Count - s2 - 1);

        if (init.Count < 3 || init[0].Kind != 'i' || !IsSym(init, 1, "=") || !AwkBoundRx.IsMatch(AwkJoin(init.Skip(2)))) return false;
        var v = init[0].Text;
        if (cond.Count < 3 || cond[0] != new AwkToken('i', v) || !(IsSym(cond, 1, "<") || IsSym(cond, 1, "<="))) return false;
        var and = cond.FindIndex(x => x is { Kind: 'o', Text: "&&" });
        var bound = cond.Skip(2).Take((and < 0 ? cond.Count : and) - 2).ToList();
        if (bound.Any(x => x == new AwkToken('i', v)) || !AwkBoundRx.IsMatch(AwkJoin(bound))) return false;
        // 삼항(i < 1 ? 1 : 1)과 대입은 조건 전체를 참으로 만들 수 있다
        if (and >= 0 && cond.Skip(and).Any(x => x is { Kind: 'o', Text: "?" } || IsAssign(x))) return false;
        var stepText = AwkJoin(step);
        if (stepText != v + " ++ " && stepText != "++ " + v + " " &&
            !(step.Count == 3 && step[0] == new AwkToken('i', v) && IsSym(step, 1, "+=") && Regex.IsMatch(step[2].Text, @"^0*[1-9][0-9]{0,5}\z", RegexOptions.CultureInvariant)))
            return false;

        // 본문이 i · 끝 값을 바꾸거나 칸 수(NF)를 늘리면 끝나지 않을 수 있다
        var watched = bound.Where(x => x.Kind == 'i').Select(x => x.Text).Append(v).ToHashSet(StringComparer.Ordinal);
        var end = AwkStatementEnd(t, close + 1);
        var byFields = watched.Contains("NF");
        for (var i = close + 1; i < end; i++)
        {
            if (byFields && IsSym(t, i, "$") && AwkFieldGrows(t, i, v)) return false;
            if (t[i].Kind != 'i') continue;
            if (t[i].Text is "sub" or "gsub" && IsSym(t, i + 1, "("))
            {
                // sub(/x/, "", i) 는 마지막 인자를, 인자가 둘이면 $0 을 고친다
                var to = AwkMatch(t, i + 1, "(", ")");
                if (to < 0) return false;
                if (watched.Contains(t[to - 1].Text) && !IsSym(t, to - 2, "$")) return false;
                if (byFields && !(IsSym(t, to - 3, ",") && IsSym(t, to - 2, "$") && t[to - 1] == new AwkToken('i', v))) return false;
            }
            if (!watched.Contains(t[i].Text)) continue;
            if (IsSym(t, i - 1, "++") || IsSym(t, i - 1, "--")) return false;
            if (IsSym(t, i - 1, "$")) continue;   // $i = "" 는 칸을 바꾼다
            if (IsAssign(t, i + 1)) return false;
        }
        return true;
    }

    private static bool IsAssign(AwkToken x) => x is { Kind: 'o', Text: "=" or "++" or "--" or "+=" or "-=" or "*=" or "/=" or "%=" or "^=" };
    private static bool IsAssign(List<AwkToken> t, int i) => i >= 0 && i < t.Count && IsAssign(t[i]);

    /// <summary>at 의 $ 가 가리키는 칸에 대입하는데 그 칸이 $i · $NF · 정해진 번호가 아니다 ($0 = $0 " x" · $(NF+1) = 1 · $n = 1 은 NF 를 늘린다)</summary>
    private static bool AwkFieldGrows(List<AwkToken> t, int at, string v)
    {
        var last = IsSym(t, at + 1, "(") ? AwkMatch(t, at + 1, "(", ")") : at + 1;
        if (last < 0 || last >= t.Count) return true;
        if (!IsAssign(t, last + 1) && !IsAssign(t, at - 1)) return false;
        return t[last].Kind switch
        {
            'i' => t[last].Text != v && t[last].Text != "NF",
            'n' => t[last].Text.Trim('0', '.').Length == 0,
            _ => true,
        };
    }

    private static string AwkJoin(IEnumerable<AwkToken> t) => string.Concat(t.Select(x => (x.Kind is 's' or 'r' ? "\"\"" : x.Text) + " "));

    /// <summary>open 이 있는 자리에서 짝이 맞는 close 의 자리 (없으면 -1)</summary>
    private static int AwkMatch(List<AwkToken> t, int at, string open, string close)
    {
        var depth = 0;
        for (var i = at; i < t.Count; i++)
        {
            if (IsSym(t, i, open)) depth++;
            else if (IsSym(t, i, close) && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>at 에서 시작하는 문장이 끝나는 자리. 짝이 맞지 않으면 프로그램 끝까지로 본다 (더 넓게 — 안전한 쪽)</summary>
    private static int AwkStatementEnd(List<AwkToken> t, int at)
    {
        while (at < t.Count && t[at] is { Kind: 'i', Text: "for" or "if" } && IsSym(t, at + 1, "("))
        {
            // if 는 else 가 이어질 수 있어 뒤를 모두 본다
            if (t[at].Text == "if") return t.Count;
            var close = AwkMatch(t, at + 1, "(", ")");
            if (close < 0) return t.Count;
            at = close + 1;
        }
        if (IsSym(t, at, "{"))
        {
            var end = AwkMatch(t, at, "{", "}");
            return end < 0 ? t.Count : end;
        }
        for (var i = at; i < t.Count; i++) if (IsSym(t, i, ";") || IsSym(t, i, "}")) return i;
        return t.Count;
    }
}
