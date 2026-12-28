// sh 판정 보조 — awk 프로그램: 구현마다 다르게 읽을 자리가 없는 아주 좁은 문법만 자동 승인하고, 그와 따로 위험 낱말을 원문에서 막는다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>
    /// awk · gawk · mawk 의 인자 전체. 옵션은 -F 구분자 · -v 변수만 (-f 프로그램 파일, -i/-l 확장, -o/-p/-d 파일 쓰기 등 거부).
    /// 프로그램 뒤의 이름=값 은 파일이 아니라 대입이라 거부한다 (NF=999999999 는 칸을 그만큼 만든다).
    /// 프로그램 뒤의 - 로 시작하는 인자도 거부한다: BusyBox 1.27 까지는 거기서도 옵션을 읽어 -f파일 을 프로그램으로 실행한다
    /// </summary>
    private static bool ShAwkOk(List<string> a)
    {
        var i = 0;
        while (i < a.Count && a[i].StartsWith('-'))
        {
            var x = a[i];
            if (x == "--") { i++; break; }
            if (x.Length < 2 || x[1] is not ('F' or 'v')) return false;
            var value = x.Length > 2 ? x[2..] : At(a, ++i);
            if (x[1] == 'F' ? value.Contains('{') : !AwkVarOptionRx.IsMatch(value)) return false;
            i++;
        }
        if (i >= a.Count) return false;
        return !a.Any(AwkRawDanger) && !a.Skip(i + 1).Any(x => (x.Length > 1 && x[0] == '-') || AwkOperandAssignRx.IsMatch(x)) && new AwkSimpleProgram(a[i]).Ok();
    }

    /// <summary>-v 로 넣을 수 있는 변수: 소문자나 _ 로 시작하는 사용자 변수와 구분자 (NF · RS 등 내장 변수는 아니다)</summary>
    private static readonly Regex AwkVarOptionRx = new(@"^(?:[a-z_][A-Za-z0-9_]*|O?FS)=", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AwkOperandAssignRx = new(@"^[A-Za-z_][A-Za-z0-9_:]*=", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // ================================================================ 1) 위험 낱말 (문자열 · 정규식 안까지 원문 그대로)

    private static readonly Regex AwkWordRx = new("[A-Za-z0-9_]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>환경 변수 · 명령줄 · 이름으로 변수에 닿는 표</summary>
    private static readonly Regex AwkEnvRx = new(@"(?:ENVIRON|ARGV|ARGC|SYMTAB|FUNCTAB|PROCINFO)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 숫자나 소수점에 이어진 위험한 이름: 1.e3system(…) · 1.xsystem(…) · $1.xENVIRON[…] 은 낱말로 나누면 e3system · xsystem 이라 놓치지만
    /// awk 는 수를 읽은 뒤 system 을 새 이름으로 읽는다. 검색어 /file.system/ 도 걸리지만 드물다
    /// </summary>
    private static readonly Regex AwkAfterNumberRx = new(
        @"(?:\.|(?<![A-Za-z0-9_])[0-9])[A-Za-z0-9_.]*(?:system|ENVIRON|ARGV|ARGC|SYMTAB|FUNCTAB|PROCINFO)(?![A-Za-z0-9_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 파이프(|) · 파일 쓰기(&gt;) · 간접 호출과 @load(@) · getline · 네트워크 파일(/inet) · system · 환경 변수가 어디에든 있다.
    /// awk 는 숫자가 끝난 자리에서 새 이름을 시작하므로 1system(…) · .5system(…) · 0xfsystem(…)(16진수)도 system 을 실행한다 —
    /// 정규식 낱말 경계(\b)나 "앞이 글자가 아님" 으로는 놓친다. 숫자로 시작하는 낱말은 그 이름으로 끝나기만 해도 막는다
    /// (글자로 시작하는 filesystem 은 하나의 이름이라 해당 없다)
    /// </summary>
    private static bool AwkRawDanger(string x)
    {
        if (x.IndexOfAny(new[] { '|', '>', '@' }) >= 0 || x.Contains("getline", StringComparison.Ordinal) ||
            x.StartsWith("/inet", StringComparison.Ordinal) || Regex.IsMatch(x, @"/inet[46]?(?:/|\z)", RegexOptions.CultureInvariant) || AwkAfterNumberRx.IsMatch(x)) return true;
        foreach (Match m in AwkWordRx.Matches(x))
        {
            var w = m.Value;
            var env = AwkEnvRx.Match(w);
            if (char.IsAsciiDigit(w[0]) ? w.EndsWith("system", StringComparison.Ordinal) || env.Success : w == "system" || (env.Success && env.Index == 0)) return true;
        }
        return false;
    }

    // ================================================================ 2) 프로그램 허용 문법

    /// <summary>sprintf · printf 의 너비 · 정밀도가 네 자리 이상이거나 인자에서 온다(%*d) — 한 번에 큰 메모리를 잡는다</summary>
    private static readonly Regex AwkWideFormatRx = new(@"%[-+ #0'.]*(?:[0-9]*\.)?(?:\*|[0-9]{4})", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// printf 형식에 쓸 수 있는 %: %% 와 [부호 하나][너비 1~3자리][.정밀도 0~3자리]변환. 위치 지정(%1$999999d) · 인자 너비(%1*d) · 길이 글자(%l999999d) ·
    /// 숫자 뒤의 두 번째 플래그(%5 999999d)는 gawk 가 뒤의 수를 다시 너비로 읽으므로, 막을 꼴을 늘리지 않고 이 꼴만 받는다
    /// </summary>
    private static readonly Regex AwkFormatRx = new(@"^(?:[^%]|%%|%[-+ 0]?(?:[1-9][0-9]{0,2})?(?:\.[0-9]{0,3})?[disfFeEgGcxXou])*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 자동 승인하는 awk 프로그램의 전부. 여기 없는 것은 모두 승인 창이다 — 토큰만 나눠 아는 낱말인지 보던 방식은 gawk · mawk 가
    /// 같은 / 를 정규식 또는 나눗셈으로 다르게 읽는 자리마다 코드가 문자열로 숨었다 (1 /="/ … · length /"/ … · [[:alpha:]/]).
    /// <code>
    /// 프로그램  규칙 { [;] 규칙 }          규칙  BEGIN 동작 | END 동작 | 조건 [동작] | 동작      동작  { 문장 ; 문장 … }
    /// 조건      항 { &amp;&amp; 항 }             항    [!]/정규식/ | [!]이름[키]++ | 값 [~ !~ /정규식/ | == != &lt; &lt;= 값]
    /// 문장      print [출력, …] | printf "형식"[, 출력 …] | next | exit | 이름[[키]] (++ | += 식 | = 값) | FS·OFS = "…"
    ///           | for (이름 in 이름) print…    (중괄호로 싸도 되지만 문장은 하나)
    /// 출력      값을 이어 붙인 것 (이웃한 둘 중 하나는 문자열)        값  "문자열" | 식 (+ - * / % 와 괄호)
    /// 식의 끝   $번호 · $NF · $(NF-n) · 수 · 이름 · 이름[키] · length(…) · int(…) · tolower(…) · toupper(…) · substr(…)
    /// </code>
    /// 지킬 것: / 는 정규식만 올 수 있는 자리(규칙의 처음 · ! · ~ · &amp;&amp; 뒤)이거나 완성된 피연산자 바로 뒤(나눗셈)에만 온다. /= 와 ++ 뒤의 / ,
    /// 괄호 없는 length 는 없다. 문자열을 이어 붙여 변수에 담을 수 없고(s = s s), 도는 문장은 배열을 한 번 훑는 for-in 뿐이다
    /// </summary>
    private sealed class AwkSimpleProgram
    {
        /// <summary>변수 이름으로 쓸 수 없는 낱말: 문장 · 내장 함수 (모르는 확장 함수는 뒤에 괄호가 올 수 없어 부를 수 없다)</summary>
        private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
        {
            "if", "else", "for", "in", "while", "do", "break", "continue", "next", "nextfile", "exit", "return", "delete", "function", "func",
            "switch", "case", "default", "print", "printf", "getline", "system", "close", "fflush", "length", "substr", "index", "split", "patsplit",
            "sub", "gsub", "gensub", "match", "sprintf", "tolower", "toupper", "int", "sqrt", "exp", "log", "sin", "cos", "atan2", "rand", "srand",
            "asort", "asorti", "strtonum", "strftime", "systime", "mktime", "bindtextdomain", "dcgettext", "dcngettext", "extension", "include",
            "load", "namespace", "and", "or", "xor", "compl", "lshift", "rshift", "isarray", "typeof", "mkbool", "stopme", "adump",
        };

        /// <summary>읽기만 하는 내장 변수</summary>
        private static readonly HashSet<string> ReadVars = new(StringComparer.Ordinal) { "NR", "NF", "FNR", "FILENAME" };

        private static readonly Regex WordRx = new(@"\G[A-Za-z_][A-Za-z0-9_]*", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        /// <summary>수 바로 뒤에 글자 · 점이 붙으면 구현마다 다르게 끊는다 (1x · 1.e3x · 0x1F)</summary>
        private static readonly Regex NumberRx = new(@"\G[0-9]{1,9}(?:\.[0-9]{1,9})?(?![A-Za-z0-9_.])", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex FieldRx = new(@"\G\$(?:[0-9]{1,3}(?![A-Za-z0-9_.])|NF(?![A-Za-z0-9_.])|\( *NF *- *[0-9]{1,2} *\))", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex StringRx = new(@"\G""(?:[^""\\]|\\[nt""])*""", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        /// <summary>정규식: 따옴표 · / · 중괄호가 없고, 역슬래시는 기호 하나를 글자로 만들 때만, [ ] 안은 글자 · 숫자 · 몇 가지 기호만 ([[:alpha:]] 처럼 겹친 것은 끝을 다르게 센다)</summary>
        private static readonly Regex RegexRx = new(@"\G/(?:[A-Za-z0-9_ .^$*+?():,;=%<&!~'#-]|\\[.()$*+?]|\[\^?[A-Za-z0-9_ ][A-Za-z0-9_ .:,=%-]*\])+/", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private const int MaxDepth = 8;
        private readonly string _p;
        private int _i;
        private int _depth;

        private int _rules;
        private bool _reads;

        public AwkSimpleProgram(string program) => _p = program;

        /// <summary>문법에 맞고 규칙이 BEGIN 하나뿐이라 입력을 읽지 않는다</summary>
        public bool OnlyBegin() => Ok() && _rules == 1 && !_reads;

        public bool Ok()
        {
            Space();
            if (_i >= _p.Length) return false;
            while (_i < _p.Length)
            {
                if (!Rule(out var action)) return false;
                Space();
                if (_i >= _p.Length) return true;
                if (!Sym(";") && !action) return false;   // 동작이 없는 규칙 뒤에는 ; 가 있어야 다음 규칙이다
                while (Sym(";")) { }
                Space();
            }
            return true;
        }

        // ---------------------------------------------------------------- 읽기 도우미

        private void Space() { while (_i < _p.Length && (_p[_i] is ' ' or '\t')) _i++; }

        private bool Peek(string s) { Space(); return string.CompareOrdinal(_p, _i, s, 0, s.Length) == 0; }

        private bool Sym(string s) { if (!Peek(s)) return false; _i += s.Length; return true; }

        private bool Take(Regex rx)
        {
            Space();
            var m = rx.Match(_p, _i);
            if (!m.Success) return false;
            _i += m.Length;
            return true;
        }

        private string PeekWord() { Space(); return WordRx.Match(_p, _i).Value; }

        private bool Word(string w) { if (PeekWord() != w) return false; _i += w.Length; return true; }

        /// <summary>사용자 변수 이름 (대문자로 시작하는 이름은 내장 변수일 수 있어 뺀다)</summary>
        private bool Name()
        {
            var w = PeekWord();
            if (w.Length == 0 || char.IsAsciiLetterUpper(w[0]) || Reserved.Contains(w)) return false;
            _i += w.Length;
            return true;
        }

        private bool Str()
        {
            Space();
            var at = _i;
            return Take(StringRx) && !AwkWideFormatRx.IsMatch(_p[at.._i]);
        }

        // ---------------------------------------------------------------- 규칙 · 조건

        private bool Rule(out bool action)
        {
            action = true;
            _rules++;
            if (Word("BEGIN")) return Action();
            _reads = true;
            if (Word("END") || Peek("{")) return Action();
            if (!Term()) return false;
            while (Sym("&&")) if (!Term()) return false;
            action = Peek("{");
            return !action || Action();
        }

        private bool Term()
        {
            if (Sym("!"))
            {
                if (Peek("/")) return Take(RegexRx);
                return Name() && Key() && Sym("++");   // !seen[$1]++
            }
            if (Peek("/")) return Take(RegexRx);
            if (!Value()) return false;
            if (Sym("!~") || Sym("~")) return Take(RegexRx);
            if (Sym("==") || Sym("!=") || Sym("<=") || Sym("<")) return Value();
            return true;
        }

        // ---------------------------------------------------------------- 문장

        private bool Action()
        {
            if (!Sym("{")) return false;
            while (true)
            {
                while (Sym(";")) { }
                if (Sym("}")) return true;
                if (!Statement()) return false;
                if (!Peek(";") && !Peek("}")) return false;
            }
        }

        private bool Statement()
        {
            if (Word("next") || Word("exit")) return true;
            if (PeekWord() is "print" or "printf") return Print();
            if (Word("for"))
            {
                if (!(Sym("(") && Name() && Word("in") && Name() && Sym(")"))) return false;
                if (!Sym("{")) return Print();
                if (!Print()) return false;
                Sym(";");
                return Sym("}");
            }
            if (Word("FS") || Word("OFS")) return !Peek("==") && Sym("=") && Str();
            if (!Name() || (Peek("[") && !Key())) return false;
            if (Sym("++")) return true;
            if (Sym("+=")) return Sum();
            return !Peek("==") && Sym("=") && Value();
        }

        private bool Print()
        {
            if (Word("printf"))
            {
                // 형식은 문자열 하나로만: 자료에서 오거나 이어 붙인 형식은 너비를 알 수 없다
                var paren = Sym("(");
                Space();
                var at = _i;
                if (!Str() || !AwkFormatRx.IsMatch(_p[at.._i])) return false;
                while (Sym(",")) if (!Output()) return false;
                return !paren || Sym(")");
            }
            if (!Word("print")) return false;
            if (Peek(";") || Peek("}")) return true;
            do { if (!Output()) return false; } while (Sym(","));
            return true;
        }

        /// <summary>이어 붙인 값. 이웃한 둘 중 하나는 문자열이어야 한다 ($1 $2 · 1 x 처럼 붙인 것은 승인 창)</summary>
        private bool Output()
        {
            var text = Peek("\"");
            if (!Value()) return false;
            while (_i < _p.Length)
            {
                if (Peek(",") || Peek(";") || Peek("}") || Peek(")")) return true;
                var next = Peek("\"");
                if ((!text && !next) || !Value()) return false;
                text = next;
            }
            return true;
        }

        // ---------------------------------------------------------------- 값 · 식

        private bool Value() => Peek("\"") ? Str() : Sum();

        private bool Sum()
        {
            if (++_depth > MaxDepth) return false;
            do { if (!Operand()) return false; } while (Sym("+") || Sym("-") || Sym("*") || Sym("%") || Sym("/"));
            _depth--;
            return true;
        }

        private bool Operand()
        {
            if (Peek("$")) return Take(FieldRx);
            if (Sym("(")) return Sum() && Sym(")");
            if (Take(NumberRx)) return true;
            var w = PeekWord();
            if (ReadVars.Contains(w)) return Word(w);
            if (w is "length" or "int" or "tolower" or "toupper") return Word(w) && Sym("(") && Value() && Sym(")");
            if (w == "substr")
                return Word(w) && Sym("(") && Value() && Sym(",") && Sum() && (!Sym(",") || Sum()) && Sym(")");
            return Name() && (!Peek("[") || Key());
        }

        private bool Key() => Sym("[") && (Peek("\"") ? Str() : Peek("$") ? Take(FieldRx) : Take(NumberRx) || Name()) && Sym("]");
    }
}
