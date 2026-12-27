// sh 판정 보조 — jq 프로그램: 아는 함수만 쓰고, 단계마다 값이 몇 배로 늘 수 있는지 세어 작을 때만 자동 승인한다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>jq 인자에서 프로그램(첫 위치 인자)의 자리. 모르는 긴 옵션이 앞에 있으면 -1</summary>
    private static int JqProgramAt(List<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x == "--") return i + 1 < a.Count ? i + 1 : -1;
            if (x.Length < 2 || x[0] != '-') return i;
            if (!x.StartsWith("--", StringComparison.Ordinal)) continue;
            if (x is "--arg" or "--argjson") i += 2;
            else if (x == "--indent") i++;
            else if (!ShReadSpecs["jq"].LongFlag.Contains(x[2..])) return -1;
        }
        return -1;
    }

    /// <summary>프로그램이 좁은 문법 안이고, 나머지 인자에는 * 가 없다</summary>
    private static bool JqSimple(List<string> a)
    {
        var at = JqProgramAt(a);
        return at >= 0 && !a.Where((x, i) => i != at && x.Contains('*')).Any() && new JqSimpleProgram(a[at]).Ok();
    }

    /// <summary>
    /// jq 는 짧은 프로그램으로도 값을 몇 배씩 거듭 늘릴 수 있다 (.+. | .+. … · reduce … (. + .) · $s*1*$n · tojson|tojson …). 늘리는 꼴을 하나씩
    /// 막는 대신 아는 함수만 받고, | 로 나뉜 단계마다 입력을 몇 번 쓰는지(배수)를 곱해 <see cref="MaxGrowth"/> 를 넘으면 승인 창으로 보낸다.
    /// <list type="bullet">
    /// <item>변수 묶기(as) · reduce · foreach · def · 모르는 함수는 없다. 변수는 --arg 로 받은 것뿐인데 그 옵션도 승인 창이다 (ShJqOk)</item>
    /// <item>* 는 한쪽이 네 자리 이하의 수일 때만. 왼쪽 수는 앞 곱셈 · 나눗셈의 끝(1*$n 의 1)이면 안 되고, 다른 쪽이 변수 · 문자열이면 안 된다</item>
    /// <item>한 식에서 여러 값을 내는 것(.[] · scan …)은 하나만 — 둘이면 원소 수의 제곱이 된다</item>
    /// </list>
    /// 배수는 넉넉히 잡은 어림이고, 문법 오류는 가리지 않는다 (jq 가 실행 전에 거부한다)
    /// </summary>
    private sealed class JqSimpleProgram
    {
        private const double MaxGrowth = 10_000;
        private const int MaxDepth = 24;

        /// <summary>쓸 수 있는 함수와 결과가 입력의 몇 배쯤 될 수 있는지 (1 = 그대로거나 작다). JSON 글자로 바꾸면 따옴표마다 역슬래시가 붙는다</summary>
        private static readonly Dictionary<string, int> Functions = Weights(
            (0, "true false null empty now"),
            (1, "length utf8bytelength not keys keys_unsorted values nulls booleans numbers strings arrays objects iterables scalars type select " +
                "map map_values with_entries from_entries del has in inside contains startswith endswith ltrimstr rtrimstr trimstr trim ltrim rtrim " +
                "ascii_downcase ascii_upcase tonumber fromjson add any all flatten floor ceil round sqrt abs min max min_by max_by sort sort_by group_by " +
                "unique unique_by reverse join sub gsub test index rindex indices first last nth limit input inputs input_line_number implode " +
                "todate fromdate todateiso8601 fromdateiso8601 date strftime strflocaltime strptime mktime gmtime localtime"),
            (2, "tostring tojson to_entries @csv @tsv @text @json @base64 @base64d"),
            (8, "split splits scan explode recurse .. @html @uri @sh"),
            (100, "match capture"));

        /// <summary>여러 값을 내는 함수</summary>
        private static readonly HashSet<string> Generators = new(StringComparer.Ordinal) { "inputs", "splits", "scan", "match", "capture", "recurse", ".." };

        /// <summary>인자가 여러 값을 내도 결과는 하나인 함수</summary>
        private static readonly HashSet<string> Collectors = new(StringComparer.Ordinal)
        {
            "map", "map_values", "with_entries", "del", "add", "any", "all", "sort_by", "group_by", "unique_by", "min_by", "max_by",
        };

        private static readonly Regex TokenRx = new(
            @"\G(?:(?<num>(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)|(?<field>\.[A-Za-z_][A-Za-z0-9_]*)|(?<var>\$[A-Za-z_][A-Za-z0-9_]*)|" +
            @"(?<word>@?[A-Za-z_][A-Za-z0-9_]*)|(?<op>\.\.|//=|//|\|=|\+=|-=|\*=|/=|%=|==|!=|<=|>=|[.|,:;=<>+*/%?()\[\]{}-]))",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex FactorRx = new(@"^[0-9]{1,4}(?:\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PlainIndexRx = new(@"^-?[0-9]{1,4}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private enum Kind { End, Number, Field, Variable, Word, Op, Quote, Literal, Open, Close, EndQuote }   // Open · Close 는 "\(…)" 의 괄호

        private readonly string _p;
        private readonly List<(Kind Kind, string Text)> _t = new();
        private int _k;
        private int _depth;
        private double _growth = 1;
        private double _stage;          // 지금 단계(가장 가까운 두 | 사이)의 배수
        private int _uses;              // 입력 · 변수를 쓴 횟수 (전체)
        private int _spreads;           // 값마다 다른 값을 붙이는 단계 ({a:.x[], b:.y})
        private bool _repeated;         // gsub 의 바꿀 글자 · join 의 구분자 안: 자료의 칸마다 되풀이된다
        private bool _assigns, _oddIndex;

        public JqSimpleProgram(string program) => _p = program;

        public bool Ok()
        {
            if (!Lex() || !Expr(out _, false, "")) return false;
            Pipe();
            return _growth <= MaxGrowth && !(_assigns && _oddIndex);   // .[.n] = 1 은 그 번호까지 빈 칸을 만든다
        }

        private static Dictionary<string, int> Weights(params (int Weight, string Names)[] sets) =>
            sets.SelectMany(s => s.Names.Split(' ').Select(n => (n, s.Weight))).ToDictionary(x => x.n, x => x.Weight, StringComparer.Ordinal);

        // ---------------------------------------------------------------- 토큰

        /// <summary>프로그램을 토큰으로 나눈다. 문자열은 Quote (Literal | Open … Close)* EndQuote. 모르는 글자(# 주석 등) · 닫히지 않은 문자열은 false</summary>
        private bool Lex()
        {
            var outer = new Stack<int>();   // "\( 를 만났을 때 바깥의 괄호 깊이
            var parens = 0;
            var i = 0;

            bool Literal()
            {
                var from = i;
                for (; i < _p.Length; i++)
                {
                    if (_p[i] == '"' || (_p[i] == '\\' && i + 1 < _p.Length && _p[i + 1] == '('))
                    {
                        _t.Add((Kind.Literal, _p[from..i]));
                        if (_p[i] == '"') { i++; _t.Add((Kind.EndQuote, "\"")); return true; }
                        i += 2;
                        _t.Add((Kind.Open, "\\("));
                        outer.Push(parens);
                        parens = 0;
                        return true;
                    }
                    if (_p[i] == '\\') i++;
                }
                return false;
            }

            while (true)
            {
                while (i < _p.Length && (_p[i] is ' ' or '\t' or '\n' or '\r')) i++;
                if (i >= _p.Length) break;
                if (_p[i] == '"') { i++; _t.Add((Kind.Quote, "\"")); if (!Literal()) return false; continue; }
                if (_p[i] == ')' && parens == 0 && outer.Count > 0)
                {
                    i++;
                    _t.Add((Kind.Close, "\\)"));
                    parens = outer.Pop();
                    if (!Literal()) return false;
                    continue;
                }
                var m = TokenRx.Match(_p, i);
                if (!m.Success) return false;
                i += m.Length;
                if (m.Value == "(") parens++;
                else if (m.Value == ")") parens--;
                _t.Add((m.Groups["num"].Success ? Kind.Number : m.Groups["field"].Success ? Kind.Field : m.Groups["var"].Success ? Kind.Variable :
                    m.Groups["word"].Success ? Kind.Word : Kind.Op, m.Value));
            }
            _t.Add((Kind.End, ""));
            return outer.Count == 0;
        }

        private (Kind Kind, string Text) At(int k) => k >= 0 && k < _t.Count ? _t[k] : (Kind.End, "");

        private bool Is(int k, string op) => At(k) is var t && t.Text == op && t.Kind is Kind.Op or Kind.End or Kind.Close;

        private void Use(double times) { _stage += times; _uses++; }

        private void Pipe() { _growth *= Math.Max(1, _stage); _stage = 0; }

        // ---------------------------------------------------------------- 식

        /// <summary>
        /// 닫는 토큰(closers) 앞까지 읽는다. many: 0 값 하나 · 1 여러 값 (한 단계에서 둘을 섞으면 거부). | 로 이은 단계와 , 로 나열한 것은 최댓값,
        /// 한 단계 안에서 섞은 것 · 객체의 칸 · ; 로 나눈 인자는 합이다. commas: , 가 바깥 식을 값마다 되풀이하게 하는 자리 (괄호 · 인자 · 번호)
        /// </summary>
        private bool Expr(out int many, bool commas, params string[] closers)
        {
            many = 0;
            if (++_depth > MaxDepth) return false;
            int stage = 0, max = 0, sum = 0, usesAt = _uses;
            bool term = false, spread = false;            // 바로 앞이 완성된 값인가 · 이미 여러 값인가 (.a[].b[] 는 하나로 센다)
            var fields = closers[0] == "}";
            var key = fields;                             // 객체의 이름 자리

            bool EndStage()
            {
                if (stage > 1 || (stage == 1 && _uses - usesAt > 1 && ++_spreads > 1)) return false;
                max = Math.Max(max, stage);
                (stage, usesAt, term) = (0, _uses, false);
                return true;
            }

            for (; ; _k++)
            {
                var (kind, text) = At(_k);
                if (kind is not (Kind.Quote or Kind.Literal) && closers.Contains(text))
                {
                    if (!EndStage()) return false;
                    many = sum + max;
                    _depth--;
                    return many <= 1;
                }
                if (key && kind == Kind.Word && text[0] != '@') 
                {
                    if (!Is(_k + 1, ":")) Use(1);   // {name} 은 .name
                    (key, term) = (false, true);
                    continue;
                }
                key = false;
                int inner;
                switch (kind)
                {
                    case Kind.Number:
                        (term, spread) = (true, false);
                        break;
                    case Kind.Variable:
                        Use(1);
                        if (_repeated) _growth *= 100;    // --arg 값의 길이는 모른다
                        (term, spread) = (true, false);
                        break;
                    case Kind.Field:
                        if (!term) { Use(1); spread = false; }
                        term = true;
                        break;
                    case Kind.Quote:
                        var isKey = term && Is(_k - 1, ".");
                        if (!Text(out inner)) return false;
                        stage += inner;
                        spread = inner > 0 || (isKey && spread);
                        term = true;
                        break;
                    case Kind.Word:
                        if (text is "and" or "or" or "try" or "catch") { term = false; break; }
                        if (!(text == "if" ? If(out inner) : Call(text, out inner))) return false;
                        stage += inner;
                        (term, spread) = (true, inner > 0);
                        break;
                    case Kind.Op:
                        switch (text)
                        {
                            case ".":
                                if (!term) { Use(1); spread = false; }
                                term = true;
                                break;
                            case "..":
                                if (!Call(text, out inner)) return false;
                                stage += inner;
                                (term, spread) = (true, true);
                                break;
                            case "?":
                                break;
                            case "[" when term && Is(_k + 1, "]"):
                                _k++;
                                if (!spread) stage++;
                                spread = true;
                                break;
                            case "[":
                            case "(":
                            case "{":
                                var index = text == "[" && term;
                                var from = ++_k;
                                if (!Expr(out inner, text == "(" || index, text == "[" ? "]" : text == "(" ? ")" : "}")) return false;
                                if (index && !PlainIndex(from)) _oddIndex = true;
                                if (text == "[" && !index) inner = 0;   // 배열 하나로 모은다
                                stage += inner;
                                (term, spread) = (true, inner > 0 || (index && spread));
                                break;
                            case "|":
                            case "|=":
                                _assigns |= text == "|=";
                                if (!EndStage()) return false;
                                Pipe();
                                break;
                            case ",":
                            case ";":
                                if (!EndStage()) return false;
                                if (text == "," && commas) _growth *= 2;
                                if (text == ";" || fields) { sum += max; max = 0; }
                                key = fields;
                                break;
                            case "*":
                            case "*=":
                                if (!Times()) return false;
                                _assigns |= text == "*=";
                                term = false;
                                break;
                            case ")":
                            case "]":
                            case "}":
                                return false;
                            default:
                                _assigns |= text is "=" or "+=" or "-=" or "/=" or "%=" or "//=";
                                term = false;
                                break;
                        }
                        break;
                    default:
                        return false;
                }
            }
        }

        /// <summary>문자열. 긴 글자는 값마다 붙을 수 있으므로 배수에 더하고, "\(…)" 는 안의 값을 JSON 글자로 바꾼다</summary>
        private bool Text(out int many)
        {
            many = 0;
            var chars = 0;
            var divides = Is(_k - 1, "/");   // . / "" 는 split("")
            var values = false;
            for (_k++; At(_k).Kind != Kind.EndQuote; _k++)
            {
                if (At(_k).Kind == Kind.Literal) { chars += At(_k).Text.Length; continue; }
                _k++;                        // Open
                values = true;
                if (!Expr(out var inner, true, "\\)")) return false;
                many += inner;
            }
            _stage += chars / 8.0;
            if (values) _growth *= 2;
            if (divides) _growth *= 8;
            if (_repeated) _growth *= Math.Max(1, chars);
            return true;
        }

        private bool If(out int many)
        {
            int tests = 0, branches = 0;
            many = 0;
            while (At(_k).Text != "end")
            {
                var test = At(_k++).Text is "if" or "elif";
                if (!Expr(out var inner, false, "then", "elif", "else", "end")) return false;
                if (test) tests += inner; else branches = Math.Max(branches, inner);
            }
            many = tests + branches;
            return true;
        }

        /// <summary>아는 함수의 이름과 인자. 마지막 토큰에 멈춘다</summary>
        private bool Call(string name, out int many)
        {
            many = 0;
            if (!Functions.TryGetValue(name, out var weight)) return false;
            if (weight > 0) Use(weight);
            if (Is(_k + 1, "("))
            {
                var outer = _repeated;
                var from = _k += 2;
                if (name == "join") _repeated = true;
                if (name is "sub" or "gsub")
                {
                    if (!Expr(out many, true, ";")) return false;
                    _k++;
                    _repeated = true;
                }
                if (!Expr(out var inner, !Collectors.Contains(name), ")")) return false;
                many += inner;
                _repeated = outer;
                // 구분자가 자료에서 오면(join(add)) 길이의 제곱이 된다
                if (name == "join" && _t.GetRange(from, _k - from).Any(t => t.Kind is Kind.Field or Kind.Word || t.Text is "." or ".." && t.Kind == Kind.Op)) return false;
                if (Collectors.Contains(name)) many = 0;
            }
            if (Generators.Contains(name)) many++;
            return true;
        }

        /// <summary>[ ] 안(from ~ 지금)이 문자열 하나이거나 네 자리 이하의 번호 · 구간이다</summary>
        private bool PlainIndex(int from)
        {
            if (At(from).Kind == Kind.Quote) return true;
            var text = string.Concat(_t.GetRange(from, _k - from).Select(t => t.Text));
            return text.Split(':').All(n => n.Length == 0 || PlainIndexRx.IsMatch(n));
        }

        /// <summary>
        /// 곱셈의 한쪽이 짧은 수이고 다른 쪽이 변수 · 문자열이 아니다. 왼쪽 수가 앞 곱셈의 끝이면(1 * $n 앞의 $s *) 실제 왼쪽 값은 앞의 곱 전체라 세지 않는다
        /// </summary>
        private bool Times()
        {
            var (left, right) = (At(_k - 1), At(_k + 1));
            var (n, other) = right.Kind == Kind.Number ? (right, left) : (left, right);
            if (n.Kind != Kind.Number || !FactorRx.IsMatch(n.Text) || other.Kind is Kind.Variable or Kind.Quote or Kind.EndQuote) return false;
            if (right.Kind != Kind.Number && At(_k - 2) is { Kind: Kind.Op, Text: "*" or "/" or "%" }) return false;
            _growth *= Math.Max(4, double.Parse(n.Text.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture) + 1);
            return true;
        }
    }
}
