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
    /// <summary>템플릿 조각 하나. 문자열은 흔한 이스케이프만 받는다 (\x25 로 % 를 숨기지 못하게). $ 만 쓴 변수(전체 자료)는 되풀이 안에서 크기의 제곱이 되므로 받지 않는다</summary>
    private static readonly Regex DockerTokenRx = new(
        @"\G\s*(?:(?<text>""(?:[^""\\]|\\[nrt""\\])*""|`[^`]*`)|(?<num>-?[0-9]{1,4}(?![\w.]))|(?<field>(?:\.[A-Za-z_]\w*)+|\.(?!\w))|(?<var>\$[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)|(?<word>[A-Za-z_]\w*)|(?<op>:=|[(),|]))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DockerEndRx = new(@"\G(?:\s+-)?\s*\}\}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>range $k, $v := 뒤의 목록 — 수는 돌지 않게 목록인 이름만</summary>
    private static readonly Regex DockerRangeRx = new(@"^(?:\$[A-Za-z_]\w*(?:,\$[A-Za-z_]\w*)?:=)?(?:\$[A-Za-z_]\w*)?(?:\.[A-Za-z_]\w*)*\.(?<last>[A-Za-z_]\w*)\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> DockerLists = new(StringComparer.Ordinal)
    {
        "Config", "Containers", "Components", "Labels", "Options", "Ports", "Networks", "Names", "Mounts", "Tags", "RepoTags", "RepoDigests", "SecurityOptions", "Warnings", "Subnets", "Peers",
    };

    /// <summary>결과의 길이가 인자의 길이를 넘지 않는(많아야 몇 배) 함수와 제어 낱말</summary>
    private static readonly HashSet<string> DockerWords = new(StringComparer.Ordinal)
    {
        "if", "else", "end", "range", "with", "upper", "lower", "title", "split", "truncate", "len", "index", "slice",
        "eq", "ne", "lt", "le", "gt", "ge", "and", "or", "not", "true", "false", "nil",
    };

    /// <summary>겹치면 결과가 거듭 커지는 함수 — {{ }} 하나에 한 번만, 값을 담아 두는 with · range 에는 쓸 수 없다</summary>
    private static readonly HashSet<string> DockerGrowing = new(StringComparer.Ordinal) { "print", "printf", "println", "join", "json" };

    /// <summary>{{ }} 가 든 낱말이 단순한 템플릿인지. 모르는 함수(pad 등) · 변수 대입 · 두 겹이 넘는 range 는 false</summary>
    private static bool DockerTemplateOk(string template)
    {
        int ranges = 0, at = 0;
        var blocks = new Stack<bool>();   // 열린 블록이 range 인지
        while ((at = template.IndexOf("{{", at, StringComparison.Ordinal)) >= 0)
        {
            at += 2;
            if (at + 1 < template.Length && template[at] == '-' && char.IsWhiteSpace(template[at + 1])) at++;
            var tokens = new List<string>();
            var growing = 0;
            var words = new List<string>();
            Match end;
            while (!(end = DockerEndRx.Match(template, at)).Success)
            {
                var t = DockerTokenRx.Match(template, at);
                if (!t.Success) return false;
                at += t.Length;
                var text = t.Value.TrimStart();
                tokens.Add(text);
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
            var holds = words.Any(w => w is "with" or "range");
            if (growing > 1 || (growing > 0 && holds)) return false;
            if (range)
            {
                // podman 은 목록 전체를 . 으로 준다: {{range .}}{{.Names}}{{end}}
                var list = string.Concat(tokens.Skip(1));
                if (!(list == "." && blocks.Count == 0) && !(DockerRangeRx.Match(list) is { Success: true } m && DockerLists.Contains(m.Groups["last"].Value))) return false;
                if (++ranges > 2) return false;
            }
            else if (tokens.Contains(":=") || words.Contains("range")) return false;
            if (first is "range" or "with" or "if") blocks.Push(range);
            else if (first == "end" && blocks.TryPop(out var closed) && closed) ranges--;
        }
        return true;
    }
}
