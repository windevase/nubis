// sh 판정 보조 — jq 프로그램: 아는 함수만 · 결과가 입력에 비례하는 꼴만 자동 승인한다 (프로그램 자리는 .ShTools 의 JqSplit)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>
    /// jq 는 짧은 프로그램으로도 값을 크게 늘릴 수 있다. 늘리는 꼴을 하나씩 막는 대신 아는 함수만 받고, 결과가 입력 크기에 비례하는 꼴만 받는다.
    /// <list type="bullet">
    /// <item>변수 · as · reduce · foreach · def · 모르는 함수 · 대입(= · |= · += …)은 없다. .[9999]=null 은 그 번호까지 빈 칸을 만든다</item>
    /// <item>여러 값을 내는 것(.[] · scan …)을 입력을 쓰는 다른 값과 한 식 · 한 문자열 · 한 객체에서 섞지 않는다 (scan(".") + . 은 크기의 제곱).
    /// 값마다 입력을 돌려주는 함수의 인자(select(.[]))도 같다</item>
    /// <item>정규식은 글자 그대로만, 앞보기 · 뒤보기 없이 (일치마다 나머지 전체를 묶는다). 되풀이해 바꾸는 gsub 은 빈 자리에 맞을 수 없어야 하고,
    /// 바꿀 글자는 글자 그대로와 묶음의 값(.이름)으로만 만든다 (now|todate · "\(.)" 는 일치마다 얼마나 붙는지 셀 수 없다)</item>
    /// <item>* 는 한쪽이 네 자리 이하의 수일 때만. 왼쪽 수는 앞 곱셈 · 나눗셈의 끝(1*.b 의 1)이면 안 되고, 다른 쪽이 문자열이면 안 된다</item>
    /// </list>
    /// 남는 것은 입력의 몇 배인지뿐이라, | 로 나뉜 단계마다 배수를 곱해 <see cref="MaxGrowth"/> 를 넘으면 승인 창이다. 문법 오류는 가리지 않는다 (jq 가 실행 전에 거부한다)
    /// </summary>
    private sealed class JqSimpleProgram
    {
        private const double MaxGrowth = 2_000;
        private const int MaxDepth = 24;

        /// <summary>쓸 수 있는 함수와 결과가 입력의 몇 배쯤 될 수 있는지 (1 = 그대로거나 작다). JSON 글자로 바꾸면 따옴표마다 역슬래시가 붙는다</summary>
        private static readonly Dictionary<string, int> Functions = Weights(
            (0, "true false null empty now"),
            (1, "length utf8bytelength not keys keys_unsorted values nulls booleans numbers strings arrays objects iterables scalars type select " +
                "map map_values with_entries from_entries del has in inside contains startswith endswith ltrimstr rtrimstr trimstr trim ltrim rtrim " +
                "ascii_downcase ascii_upcase tonumber fromjson add any all flatten floor ceil round sqrt abs min max min_by max_by sort sort_by group_by " +
                "unique unique_by reverse join sub gsub test index rindex first last nth limit input inputs input_line_number implode " +
                "todate fromdate todateiso8601 fromdateiso8601 date strftime strflocaltime strptime mktime gmtime localtime"),
            (2, "tostring tojson to_entries @csv @tsv @text @json @base64 @base64d"),
            (8, "indices split splits scan explode recurse .. @html @uri @sh"),
            (100, "match capture"));

        /// <summary>여러 값을 내는 함수</summary>
        private static readonly HashSet<string> Generators = new(StringComparer.Ordinal) { "inputs", "splits", "scan", "match", "capture", "recurse", ".." };

        /// <summary>인자가 여러 값을 내도 결과는 하나인 함수</summary>
        private static readonly HashSet<string> Collectors = new(StringComparer.Ordinal)
        {
            "map", "map_values", "with_entries", "del", "add", "any", "all", "sort_by", "group_by", "unique_by", "min_by", "max_by",
        };

        /// <summary>인자가 낸 값을 그대로 내는 함수 (입력을 값마다 다시 내지 않는다). 마지막 인자만 여러 값일 수 있다</summary>
        private static readonly HashSet<string> PassThrough = new(StringComparer.Ordinal) { "first", "last", "limit", "nth" };

        private static readonly HashSet<string> RegexFunctions = new(StringComparer.Ordinal) { "test", "match", "capture", "scan", "split", "splits", "sub", "gsub" };

        private static readonly Regex TokenRx = new(
            @"\G(?:(?<num>(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)|(?<field>\.[A-Za-z_][A-Za-z0-9_]*)|" +
            @"(?<word>@?[A-Za-z_][A-Za-z0-9_]*)|(?<op>\.\.|//|==|!=|<=|>=|[.|,:;<>+*/%?()\[\]{}-]))",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex AssignRx = new(@"\G(?://|[|+*/%-])?=(?!=)", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex FactorRx = new(@"^[0-9]{1,4}(?:\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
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

        private enum Kind { End, Number, Field, Word, Op, Quote, Literal, Open, Close, EndQuote }   // Open · Close 는 "\(…)" 의 괄호

        private readonly string _p;
        private readonly List<(Kind Kind, string Text)> _t = new();
        private int _k;
        private int _depth;
        private double _growth = 1;
        private double _stage;          // 지금 단계(가장 가까운 두 | 사이)의 배수
        private int _values;            // 지금 단계의 , 개수
        private int _uses;              // 입력을 쓴 횟수 (전체)
        private int _walks;             // .. · recurse 의 수

        public JqSimpleProgram(string program) => _p = program;

        public bool Ok()
        {
            if (!Lex() || !Expr(out _, false, "")) return false;
            Pipe();
            return _growth <= MaxGrowth;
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
                if (AssignRx.IsMatch(_p, i)) return false;
                var m = TokenRx.Match(_p, i);
                if (!m.Success) return false;
                i += m.Length;
                if (m.Value == "(") parens++;
                else if (m.Value == ")") parens--;
                _t.Add((m.Groups["num"].Success ? Kind.Number : m.Groups["field"].Success ? Kind.Field : m.Groups["word"].Success ? Kind.Word : Kind.Op, m.Value));
            }
            _t.Add((Kind.End, ""));
            return outer.Count == 0;
        }

        private (Kind Kind, string Text) At(int k) => k >= 0 && k < _t.Count ? _t[k] : (Kind.End, "");

        private bool Is(int k, string op) => At(k) is var t && t.Text == op && t.Kind is Kind.Op or Kind.End or Kind.Close;

        private void Use(double times) { _stage += times; _uses++; }

        private void Pipe() { _growth *= Math.Max(_values + 1, _stage); (_stage, _values) = (0, 0); }

        // ---------------------------------------------------------------- 식

        /// <summary>한 식 안의 피연산자들: 여러 값을 내는 것은 하나만, 그때 나머지는 입력을 쓰지 않는 상수여야 한다</summary>
        private sealed class Mix
        {
            private int _many, _single;
            public bool Any => _many > 0;
            public bool Add(bool many, bool uses)
            {
                if (many) _many++; else if (uses) _single++;
                return _many == 0 || (_many == 1 && _single == 0);
            }
        }

        /// <summary>
        /// 닫는 토큰(closers) 앞까지 읽는다. many: 여러 값을 낼 수 있다(.[] 등 — , 로 늘어놓은 것은 배수로만 센다). 객체는 칸 전체가 한 식이다.
        /// commas: , 가 바깥 식을 값마다 되풀이하게 하는 자리 (괄호 · 인자 · 번호)
        /// </summary>
        private bool Expr(out bool many, bool commas, params string[] closers)
        {
            many = false;
            if (++_depth > MaxDepth) return false;
            var mix = new Mix();
            var usesAt = _uses;
            bool term = false, spread = false;            // 바로 앞이 완성된 값인가 · 그 값이 여러 개인가 (.a[].b[] 는 하나로 센다)
            var fields = closers[0] == "}";
            var key = fields;                             // 객체의 이름 자리

            bool Operand()
            {
                var ok = mix.Add(spread, _uses > usesAt);
                (usesAt, term, spread) = (_uses, false, false);
                return ok;
            }

            for (; ; _k++)
            {
                var (kind, text) = At(_k);
                if (kind is not (Kind.Quote or Kind.Literal) && closers.Contains(text))
                {
                    if (!Operand()) return false;
                    many |= mix.Any;
                    _depth--;
                    return true;
                }
                if (key && kind == Kind.Word && text[0] != '@')
                {
                    if (!Is(_k + 1, ":")) Use(1);   // {name} 은 .name
                    (key, term) = (false, true);
                    continue;
                }
                var name = key;
                key = false;
                bool inner;
                switch (kind)
                {
                    case Kind.Number:
                        term = true;
                        break;
                    case Kind.Field:
                        if (!term) Use(1);
                        term = true;
                        break;
                    case Kind.Quote:
                        var isKey = term && Is(_k - 1, ".");
                        if (!Text(out inner) || (isKey && inner)) return false;
                        if (name && !Is(_k + 1, ":")) Use(1);   // {"a"} 도 .a
                        spread |= inner;
                        term = true;
                        break;
                    case Kind.Word:
                        if (text is "and" or "or" or "try" or "catch") { if (!Operand()) return false; break; }
                        if (!(text == "if" ? If(out inner) : Call(text, out inner))) return false;
                        spread |= inner;
                        term = true;
                        break;
                    case Kind.Op:
                        switch (text)
                        {
                            case ".":
                                if (!term) Use(1);
                                term = true;
                                break;
                            case "..":
                                if (!Call(text, out inner)) return false;
                                (term, spread) = (true, true);
                                break;
                            case "?":
                                break;
                            case "[" when term && Is(_k + 1, "]"):
                                _k++;
                                spread = true;
                                break;
                            case "[":
                            case "(":
                            case "{":
                                var index = text == "[" && term;
                                _k++;
                                if (!Expr(out inner, text == "(" || index, text == "[" ? "]" : text == "(" ? ")" : "}")) return false;
                                if (index && inner) return false;       // .[.a[]] 는 같은 값을 거듭 낼 수 있다
                                spread |= inner && text != "[";         // [ ] 는 배열 하나로 모은다
                                term = true;
                                break;
                            case "|":
                            case ",":
                                if (!Operand()) return false;
                                many |= mix.Any;
                                if (!fields) mix = new Mix();
                                if (text == "|") { Pipe(); break; }
                                key = fields;
                                if (fields) break;
                                _values++;
                                if (commas) _growth *= 2;
                                break;
                            case "*":
                                if (!Times() || !Operand()) return false;
                                break;
                            case ")":
                            case "]":
                            case "}":
                            case ";":
                                return false;
                            default:
                                if (!Operand()) return false;
                                break;
                        }
                        break;
                    default:
                        return false;
                }
            }
        }

        /// <summary>문자열. 긴 글자는 값마다 붙을 수 있으므로 배수에 더하고, "\(…)" 는 안의 값을 JSON 글자로 바꾼다</summary>
        private bool Text(out bool many)
        {
            many = false;
            var chars = 0;
            var divides = Is(_k - 1, "/");   // . / "" 는 split("")
            var values = false;
            var mix = new Mix();
            for (_k++; At(_k).Kind != Kind.EndQuote; _k++)
            {
                if (At(_k).Kind == Kind.Literal) { chars += At(_k).Text.Length; continue; }
                _k++;                        // Open
                values = true;
                var usesAt = _uses;
                if (!Expr(out var inner, true, "\\)") || !mix.Add(inner, _uses > usesAt)) return false;
            }
            many = mix.Any;
            _stage += chars / 8.0;
            if (values) _growth *= 2;
            if (divides) _growth *= 8;
            return true;
        }

        private bool If(out bool many)
        {
            many = false;
            while (At(_k).Text != "end")
            {
                var test = At(_k++).Text is "if" or "elif";
                if (!Expr(out var inner, true, "then", "elif", "else", "end") || (test && inner)) return false;
                many |= inner;
            }
            return true;
        }

        /// <summary>아는 함수의 이름과 인자. 마지막 토큰에 멈춘다</summary>
        private bool Call(string name, out bool many)
        {
            many = Generators.Contains(name);
            if (!Functions.TryGetValue(name, out var weight)) return false;
            if (weight > 0) Use(weight);
            if (name is ".." or "recurse" && ++_walks > 1) return false;
            if (RegexFunctions.Contains(name)) return RegexCall(name);
            if (!Is(_k + 1, "(")) return true;
            _k += 2;
            if (name == "join")   // 구분자가 자료에서 오면(join(add)) 길이의 제곱이 된다
            {
                if (!Plain(out var separator)) return false;
                _growth *= Math.Max(1, separator.Length);
                return Is(_k, ")");
            }
            if (name is "index" or "rindex" or "indices")   // jq 1.6 까지 index("") 는 끝나지 않는다
            {
                if (At(_k).Kind == Kind.Number) _k++;
                else if (!Plain(out var find) || find.Length == 0) return false;
                return Is(_k, ")");
            }
            for (var n = 1; ; n++, _k++)
            {
                if (!Expr(out var inner, !Collectors.Contains(name), ";", ")")) return false;
                var last = Is(_k, ")");
                if (inner && !Collectors.Contains(name))
                {
                    if (!last || !PassThrough.Contains(name) || (name == "nth" && n == 1)) return false;
                    many = true;
                }
                if (last) return true;
            }
        }

        /// <summary>"\(…)" 가 없는 문자열 하나. 그 다음 토큰에 멈춘다</summary>
        private bool Plain(out string text)
        {
            text = At(_k + 1).Text;
            if (At(_k).Kind != Kind.Quote || At(_k + 2).Kind != Kind.EndQuote) return false;
            _k += 3;
            return true;
        }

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

        /// <summary>
        /// 곱셈의 한쪽이 짧은 수이고 다른 쪽이 문자열이 아니다. 왼쪽 수가 앞 곱셈의 끝이면(.a*1*.b 의 1) 실제 왼쪽 값은 앞의 곱 전체라 세지 않는다
        /// </summary>
        private bool Times()
        {
            var (left, right) = (At(_k - 1), At(_k + 1));
            var (n, other) = right.Kind == Kind.Number ? (right, left) : (left, right);
            if (n.Kind != Kind.Number || !FactorRx.IsMatch(n.Text) || other.Kind is Kind.Quote or Kind.EndQuote) return false;
            if (right.Kind != Kind.Number && At(_k - 2) is { Kind: Kind.Op, Text: "*" or "/" or "%" }) return false;
            _growth *= Math.Max(4, double.Parse(n.Text.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture) + 1);
            return true;
        }
    }
}
