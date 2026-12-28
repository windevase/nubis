// sh 판정 보조 — docker · podman 의 --format 템플릿(Go text/template) 허용 문법
// 템플릿은 작은 프로그램이다: pad 는 상한 없는 공백을 만들고, 변수 · with · 파이프 · 괄호로 print 의 결과를 다시 print 하면 단계마다 두 배가 되며,
// define · template 은 자기를 부르고, 수를 도는 range(.MemTotal)는 몇십억 번 돈다. 그래서 결과가 입력 크기에 비례하는 꼴만 받는다.
// 예외는 table 형식이다: 칸을 맞추느라 줄 수 × 가장 긴 칸만큼 공백이 붙어, 라벨 값에 탭과 줄바꿈이 많으면 {{.Labels}} 만으로도 입력의 제곱이 된다. 흔한 명령이고 공백은
// 모으지 않고 흘려 쓰므로 받는 쪽의 출력 상한(SshExec)에 맡기고, 줄을 템플릿이 만드는 range · join 만 막는다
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

    /// <summary>
    /// range split .Names "," — 쉼표로 이은 목록인 값을 그 쉼표로 나눌 때만 (라벨은 만드는 사람이 정한다). 도커는 이름의 글자만 검사하고 길이는 보지 않으므로
    /// 다른 글자로 나누면("a") 조각 수가 이름 길이만큼 된다. 마운트 경로에는 쉼표가 들 수 있어, 이 안에서는 너비도 쓸 수 없다
    /// </summary>
    private static readonly Regex DockerRangeSplitRx = new(@"^(?:\$[A-Za-z_]\w*(?:,\$[A-Za-z_]\w*)?:=)?split\.(?:Names|Networks|Mounts|Ports)"", ?""\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>템플릿 하나에 적은 너비 · 정밀도의 합의 상한. 명령 길이 상한과 같아서, 칸마다 붙어도 글자를 그대로 적은 것보다 크게 늘지 않는다</summary>
    private const int MaxDockerWidths = MaxAutoApproveLength;

    /// <summary>% 뒤의 너비 · 정밀도 자리 (변환 글자 앞까지). 인자 번호 [1] 은 너비가 아니다</summary>
    private static readonly Regex DockerWidthRx = new("%[^A-Za-z%]*", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DockerArgNumberRx = new(@"\[[0-9]+\]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DockerDigitsRx = new("[0-9]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>수를 찍는 변환(%d · %c · %f …, %#v)은 바이트열을 바이트마다 채운다 — podman 의 IP 주소(net.IP)는 하나가 16바이트다</summary>
    private const int DockerBytesPerCell = 16;

    /// <summary>문자열에 적힌 너비 · 정밀도의 합: "%-30s" 는 30, 값 하나를 통째로 채우는 s · q · x · v 가 아니면 바이트 수만큼 곱해 "%5d" 는 80</summary>
    private static int DockerWidths(string text) =>
        DockerWidthRx.Matches(text).Sum(m => DockerDigitsRx.Matches(DockerArgNumberRx.Replace(m.Value, ""))
            .Sum(d => d.Length > 3 ? MaxDockerWidths + 1 : int.Parse(d.Value, System.Globalization.CultureInfo.InvariantCulture)) * (DockerWholeVerb(text, m) ? 1 : DockerBytesPerCell));

    private static bool DockerWholeVerb(string text, Match width) =>
        width.Index + width.Length < text.Length && text[width.Index + width.Length] is var verb && (verb is 's' or 'q' or 'x' or 'X' || (verb == 'v' && !width.Value.Contains('#')));

    /// <summary>table 형식인지 — 첫 {{ 앞의 글자에 있으면 그렇게 본다 (--format=table… 처럼 옵션에 붙여 쓸 수 있고, docker 는 table 뒤의 빈칸도 요구하지 않는다)</summary>
    private static bool DockerIsTable(string template) => template[..template.IndexOf("{{", StringComparison.Ordinal)].Contains("table", StringComparison.Ordinal);

    private static char DockerShape(Match t) =>
        t.Groups["text"].Success ? 't' : t.Groups["num"].Success ? 'n' : t.Groups["field"].Success ? 'f' : t.Groups["root"].Success || t.Groups["var"].Success ? 'v' :
        t.Groups["op"].Success ? t.Groups["op"].Value[0] :
        t.Groups["word"].Value switch { "range" => 'r', "with" => 'w', "printf" => 'p', "join" => 'j', "json" => 'o', "split" => 's', "index" => 'i', _ => 'x' };

    /// <summary>{{ }} 가 든 낱말이 단순한 템플릿인지. 모르는 함수(pad 등) · 변수 대입 · 글자 그대로가 아닌 printf 형식과 join 구분자 · 두 겹이 넘는 range · 합이 큰 너비 · 바이트열을 주는 메서드 · table 안의 range 와 join 은 false</summary>
    private static bool DockerTemplateOk(string template)
    {
        int ranges = 0, at = 0, widths = 0;
        var table = DockerIsTable(template);
        var loopVars = new List<string>();   // 마지막으로 연 range 가 만든 변수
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
                // .MarshalJSON 은 행 전체의 JSON 을 바이트열로 준다: 다음 {{ }} 나 with 를 거쳐도 printf 의 너비가 바이트마다 붙는다. 같은 일은 {{json .}} 이 한다
                if (!t.Groups["text"].Success && text.Contains(".Marshal", StringComparison.Ordinal)) return false;
                // podman 은 템플릿을 목록의 range 로 감싸므로 거기서 $ 는 목록 전체지만, 목록에는 이름이 없어 $.이름 은 오류로 끝난다
                if (t.Groups["root"].Success && ranges > 0) return false;
                // 안쪽 range 에서 바깥 range 의 변수를 쓰면 그 값 전체가 안쪽 칸마다 나온다($c 안의 라벨 수 × $c 의 크기 = 제곱). 안쪽 range 의 대상으로 쓰는 것($v.Labels)은 여기 오지 않는다
                if (t.Groups["var"].Success && ranges > 1 && !loopVars.Contains(text.Split('.')[0])) return false;
                // 너비는 목록 · 맵의 칸마다 붙는데 값이 목록인지는 이름으로 알 수 없으므로(라벨은 ps 에서 글자, inspect 에서 맵) 템플릿 전체의 합을 본다. 나눈 것을 도는 range 안에서는 하나도 받지 않는다
                if (t.Groups["text"].Success && DockerWidths(text) is > 0 and var width && ((widths += width) > MaxDockerWidths || blocks.Contains(2))) return false;
                // printf "%*d" 의 너비는 인자에서 온다
                if (t.Groups["text"].Success && text.Contains('%') && text.Contains('*')) return false;
                if (!t.Groups["word"].Success) continue;
                if (DockerGrowing.Contains(text)) growing++;
                else if (!DockerWords.Contains(text)) return false;
                if (table && text is "range" or "join") return false;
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
                loopVars = tokens.Contains(":=") ? tokens.TakeWhile(x => x != ":=").Where(x => x[0] == '$').ToList() : new List<string>();
            }
            else if (tokens.Contains(":=") || words.Contains("range")) return false;
            if (first is "range" or "with" or "if") blocks.Push(depth);
            else if (first == "end" && blocks.TryPop(out var closed)) ranges -= closed;
        }
        return true;
    }

    private static HashSet<string> Fields(string names) => new(S(names), StringComparer.Ordinal);

    /// <summary>
    /// 목록 조회마다 --format 에 쓸 수 있는 칸 (docker · compose · podman). 비밀이 들 수 있는 것은 없다: 라벨 · 드라이버 옵션(podman 볼륨의 Options 는 CIFS 비밀번호) ·
    /// 명령줄 · 볼륨의 Status(드라이버가 정하는 값) · 행 전체를 품은 이름(podman 의 ListContainer · InspectVolumeData · ImageSummary · ContainerStats)
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> DockerFields = new(StringComparer.Ordinal)
    {
        ["ps"] = Fields("ID Id Names Name Image ImageID State Status Ports Publishers Networks Mounts LocalVolumes CreatedAt Created CreatedHuman RunningFor StartedAt Size " +
                        "Service Project ExitCode Exited ExitedAt Health Pid Pod PodName Restarts IsInfra Platform HealthStatus"),
        ["images"] = Fields("ID Id Repository Tag Digest Size VirtualSize SharedSize UniqueSize CreatedAt CreatedSince CreatedTime Created Containers Names RepoTags RepoDigests Dangling ReadOnly ParentId Arch Os Platform"),
        ["network"] = Fields("ID Id Name Driver Scope Internal IPv4 IPv6 IPv6Enabled DNSEnabled CreatedAt Created NetworkInterface Subnets"),
        ["volume"] = Fields("Name Driver Scope Mountpoint CreatedAt Size Links Availability Group Anonymous MountCount UID GID"),
        ["stats"] = Fields("ID Name Container CPUPerc CPU AvgCPU MemUsage MemUsageBytes MemPerc MemLimit NetIO NetInput NetOutput BlockIO BlockInput BlockOutput PIDs PIDS UpTime"),
        ["df"] = Fields("Type Total TotalCount Active Size RawSize Reclaimable RawReclaimable"),
        ["compose"] = Fields("Name Status ConfigFiles"),
    };

    /// <summary>
    /// docker · podman 조회의 --format 을 한 곳에서 본다: 목록은 DockerFields 의 칸만, 표에 없는 조회에 형식이 있으면 false.
    /// version · info · network inspect 는 형식이 없어도 같은 값을 내므로 문법(DockerTemplateOk)만 본다. sub 는 첫 하위 명령, es 는 실제 조회(ls · ps …)
    /// </summary>
    private static bool DockerFormatOk(string sub, string es, List<string> a)
    {
        if (es is "" or "version" or "info" or "inspect") return true;
        var kind = es != "ls" ? es : sub switch { "container" => "ps", "image" => "images", _ => sub };
        return OptionValues(a, "", "", "format").All(f => DockerFields.TryGetValue(kind, out var fields) && DockerRowFormatOk(f, fields));
    }

    /// <summary>
    /// 목록 조회의 --format 값이 허용한 칸만 낸다. json 과 raw 는 라벨 · 옵션까지 내므로 {{ }} 없는 값은 table 만.
    /// 템플릿은 아는 칸만 고르고, 행 전체인 . 은 쓰지 않는다 ({{json .}} · {{.}}). podman 의 {{range .}} 는 안에서 칸을 고를 때만.
    /// 문법은 DockerTemplateOk 가 이미 봤다
    /// </summary>
    private static bool DockerRowFormatOk(string template, HashSet<string> fields)
    {
        if (!template.Contains("{{", StringComparison.Ordinal)) return template == "table";
        var rows = new Stack<bool>();   // 열린 블록 안의 . 이 행 전체인지
        for (var at = 0; (at = template.IndexOf("{{", at, StringComparison.Ordinal)) >= 0;)
        {
            at += 2;
            if (at + 1 < template.Length && template[at] == '-' && char.IsWhiteSpace(template[at + 1])) at++;
            var tokens = new List<string>();
            var row = !rows.TryPeek(out var inner) || inner;
            Match end;
            while (!(end = DockerEndRx.Match(template, at)).Success)
            {
                var t = DockerTokenRx.Match(template, at);
                if (!t.Success) return false;
                at += t.Length;
                var text = t.Value.TrimStart();
                tokens.Add(text);
                if (t.Groups["text"].Success || t.Groups["num"].Success || t.Groups["word"].Success || t.Groups["op"].Success) continue;
                if (text == ".") { if (row && !(tokens.Count == 2 && tokens[0] == "range")) return false; }
                else if (!text.Split('.').Skip(1).All(fields.Contains)) return false;
            }
            at += end.Length;
            var first = tokens.FirstOrDefault();
            if (first is "if") rows.Push(row);
            else if (first is "range" or "with")
            {
                var whole = tokens.Count == 2 && tokens[1] == ".";
                if (!whole && row && tokens.Contains(".")) return false;
                rows.Push(whole && row);
            }
            else if (first == "end") rows.TryPop(out _);
            else if (first == "else")
            {
                // else 안의 . 은 블록 밖의 것이다. else 뒤에 with 를 이어 쓰면 . 이 또 바뀐다
                if (tokens.Contains("with")) return false;
                rows.TryPop(out _);
                rows.Push(!rows.TryPeek(out var outer) || outer);
            }
        }
        return true;
    }
}
