// sh 판정 보조 — docker · podman 의 --format 템플릿(Go text/template) 허용 문법
// 템플릿은 작은 프로그램이다: pad 는 상한 없는 공백을 만들고, 변수 · with · 파이프 · 괄호로 print 의 결과를 다시 print 하면 단계마다 두 배가 되며,
// define · template 은 자기를 부르고, 수를 도는 range(.MemTotal)는 몇십억 번 돈다. 그래서 결과가 입력 크기에 비례하는 꼴만 받는다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>템플릿 조각 하나. 문자열은 흔한 이스케이프만 받는다 (\x25 로 % 를 숨기지 못하게). $ 만 쓴 변수(전체 자료)는 되풀이 안에서 크기의 제곱이 되므로 받지 않고, $.이름 은 range 밖에서만 받는다</summary>
    private static readonly Regex DockerTokenRx = new(
        @"\G\s*(?:(?<text>""(?:[^""\\]|\\[nrt""\\])*""|`[^`]*`)|(?<num>-?[0-9]{1,4}(?![\w.]))|(?<field>(?:\.[A-Za-z_]\w*)+|\.(?!\w))|(?<root>\$(?:\.[A-Za-z_]\w*)+)|(?<var>\$[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)|(?<word>[A-Za-z_]\w*)|(?<op>:=|[(),|]))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DockerEndRx = new(@"\G(?:\s+-)?\s*\}\}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>range $k, $v := 뒤의 목록 — 수는 돌지 않게 목록인 이름만 (Containers 는 docker info 에서 수지만 실제 컨테이너 수라 크게 만들 수 없다)</summary>
    private static readonly Regex DockerRangeRx = new(@"^(?:\$[A-Za-z_]\w*(?:,\$[A-Za-z_]\w*)?:=)?(?:\$[A-Za-z_]\w*)?(?:\.[A-Za-z_]\w*)*\.(?<last>[A-Za-z_]\w*)\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> DockerLists = new(StringComparer.Ordinal)
    {
        "Config", "Containers", "Components", "Labels", "Options", "Ports", "Networks", "Names", "Mounts", "Tags", "RepoTags", "RepoDigests", "SecurityOptions", "Warnings", "Subnets", "Peers",
        "DriverStatus", "Runtimes", "Volume", "Plugins", "Mirrors", "IndexConfigs", "Registries",   // docker · podman info. .Images 는 info 에서 수라 넣지 않는다
    };

    /// <summary>결과의 길이가 인자의 길이를 넘지 않는(많아야 몇 배) 함수와 제어 낱말</summary>
    private static readonly HashSet<string> DockerWords = new(StringComparer.Ordinal)
    {
        "if", "else", "end", "range", "with", "upper", "lower", "title", "split", "truncate", "len", "index", "slice",
        "eq", "ne", "lt", "le", "gt", "ge", "and", "or", "not", "true", "false", "nil",
    };

    /// <summary>겹치면 결과가 거듭 커지는 함수 — {{ }} 하나에 한 번만, 값을 담아 두는 with · range 에는 쓸 수 없다</summary>
    private static readonly HashSet<string> DockerGrowing = new(StringComparer.Ordinal) { "print", "printf", "println", "join", "json" };

    // {{ }} 하나의 모양 — 조각마다 한 글자: t 문자열 · n 수 · f .이름 · v 변수 · r range · w with · p printf · j join · o json · s split · i index · x 그 밖의 낱말

    /// <summary>printf 의 형식이 글자 그대로가 아니다: 라벨 값에 적힌 너비(%999999[1]d)는 명령줄에 보이지 않는다</summary>
    private static readonly Regex DockerLooseFormatRx = new("p(?!t)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>join 의 구분자가 글자 그대로가 아니다: 라벨 값을 글자마다 나눠 그 라벨로 이으면 길이의 제곱이다</summary>
    private static readonly Regex DockerLooseJoinRx = new(@"j(?!(?:[fv]|\((?:[^()]|\([^()]*\))*\)f?)t)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>나눈 것 가운데 하나만 고르는 꼴: (index (split .Image ":") 0). 번호가 없으면 목록 전체다</summary>
    private static readonly Regex DockerPickRx = new(@"i\(s(?:[fv]|\(ft\))t\)n", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>printf "형식" 의 인자가 값이나 (json 값) 뿐이면 json 은 한 겹이라 거듭 커지지 않는다</summary>
    private static readonly Regex DockerFlatPrintfRx = new(@"^pt(?:[fv]|\(o[fv]\))+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>range split .Names "," — 도커가 이름 규칙을 검사해 길게 만들 수 없는 값만 (라벨은 만드는 사람이 정한다)</summary>
    private static readonly Regex DockerRangeSplitRx = new(@"^(?:\$[A-Za-z_]\w*(?:,\$[A-Za-z_]\w*)?:=)?split\.(?:Names|Networks|Mounts|Ports)""[^""]+""\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static char DockerShape(Match t) =>
        t.Groups["text"].Success ? 't' : t.Groups["num"].Success ? 'n' : t.Groups["field"].Success ? 'f' : t.Groups["root"].Success || t.Groups["var"].Success ? 'v' :
        t.Groups["op"].Success ? t.Groups["op"].Value[0] :
        t.Groups["word"].Value switch { "range" => 'r', "with" => 'w', "printf" => 'p', "join" => 'j', "json" => 'o', "split" => 's', "index" => 'i', _ => 'x' };

    /// <summary>{{ }} 가 든 낱말이 단순한 템플릿인지. 모르는 함수(pad 등) · 변수 대입 · 글자 그대로가 아닌 printf 형식과 join 구분자 · 두 겹이 넘는 range 는 false</summary>
    private static bool DockerTemplateOk(string template)
    {
        int ranges = 0, at = 0;
        var blocks = new Stack<int>();   // 열린 블록이 range 몇 겹인지 (0 = range 가 아님)
        while ((at = template.IndexOf("{{", at, StringComparison.Ordinal)) >= 0)
        {
            at += 2;
            if (at + 1 < template.Length && template[at] == '-' && char.IsWhiteSpace(template[at + 1])) at++;
            var tokens = new List<string>();
            var growing = 0;
            var shape = "";
            var words = new List<string>();
            Match end;
            while (!(end = DockerEndRx.Match(template, at)).Success)
            {
                var t = DockerTokenRx.Match(template, at);
                if (!t.Success) return false;
                at += t.Length;
                var text = t.Value.TrimStart();
                tokens.Add(text);
                shape += DockerShape(t);
                // podman 은 템플릿을 목록의 range 로 감싸므로 거기서 $ 는 목록 전체지만, 목록에는 이름이 없어 $.이름 은 오류로 끝난다
                if (t.Groups["root"].Success && ranges > 0) return false;
                // printf "%*d" 의 너비는 인자에서 온다
                if (t.Groups["text"].Success && text.Contains('%') && text.Contains('*')) return false;
                if (!t.Groups["word"].Success) continue;
                if (DockerGrowing.Contains(text)) growing++;
                else if (!DockerWords.Contains(text)) return false;
                words.Add(text);
            }
            at += end.Length;
            var first = tokens.FirstOrDefault();
            var range = first == "range";
            var depth = 0;
            var holds = words.Any(w => w is "with" or "range");
            if ((growing > 1 && !DockerFlatPrintfRx.IsMatch(shape)) || (growing > 0 && holds)) return false;
            if (DockerLooseFormatRx.IsMatch(shape) || DockerLooseJoinRx.IsMatch(shape)) return false;
            // printf 의 너비는 목록의 칸마다 붙는다: 나눈 목록을 printf 나 with(다음 {{ }} 의 printf)에 넘기지 않는다
            if (shape.IndexOfAny(new[] { 'p', 'w' }) >= 0 && DockerPickRx.Replace(shape, "").Contains('s')) return false;
            if (range)
            {
                // podman 은 목록 전체를 . 으로 준다: {{range .}}{{.Names}}{{end}}
                var list = string.Concat(tokens.Skip(1));
                depth = DockerRangeSplitRx.IsMatch(list) ? 2 : 1;   // 나눈 것을 도는 range 는 다른 range 와 겹치지 않는다
                if (depth == 1 && !(list == "." && blocks.Count == 0) && !(DockerRangeRx.Match(list) is { Success: true } m && DockerLists.Contains(m.Groups["last"].Value))) return false;
                if ((ranges += depth) > 2) return false;
            }
            else if (tokens.Contains(":=") || words.Contains("range")) return false;
            if (first is "range" or "with" or "if") blocks.Push(depth);
            else if (first == "end" && blocks.TryPop(out var closed)) ranges -= closed;
        }
        return true;
    }
}
