using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Nubis;

/// <summary>
/// kubectl 출력에서 kubeconfig 주소(server · proxy-url · exec 의 프록시)에 든 계정 · 비밀번호를 가린다 (UI 와 무관, Loop6K8sTests · Loop7K8sTests).
/// 비밀번호의 <c>% / #</c> 를 인코딩하지 않았거나 scheme 을 빠뜨린 주소는 kubectl 이 오류에 원문 그대로 찍고, 그 오류는 MCP 결과 · 감사 로그로 간다.
/// 출력에서 주소 모양을 찾는 것만으로는 그런 주소를 가릴 수 없어, 저장된 kubeconfig 의 값을 그대로 찾아 바꾼다.
/// 정상 주소도 경로가 있으면 kubectl(Go)이 풀었다가 다시 써서 표기가 달라진다 (<c>!</c> → <c>%21</c>, <c>%24</c> → <c>$</c>) — 다시 쓴 모양도 찾고, 주소 안의 계정은 푼 값끼리 비교한다
/// </summary>
internal sealed class KubeOutputMask
{
    private const string Hidden = "***";
    // 짧은 조각까지 바꾸면 오류 문구가 깨진다. 이보다 짧은 조각은 GoParts 가 맡는다
    private const int MinPiece = 4, MinPassword = 6;
    // 찾을 글자의 수. 정상 kubeconfig 는 주소가 한두 개다 (주소 하나에 많아야 열 개 남짓) — 하나마다 출력 전체를 훑으므로 일부러 많이 넣어 오래 걸리게 하지 못하게
    private const int MaxForms = 500;
    // 훑는 노드의 수 (별칭으로 다시 만난 것도 센다). 정상 kubeconfig 는 context 가 수백 개여도 수만 안쪽이다
    private const int MaxVisits = 200_000;

    private static readonly Regex UrlUser = new(@"://[^\s""'/?#]*@", RegexOptions.CultureInvariant);
    private static readonly Regex UrlAccount = new(@"://([^\s""'/?#]*)@[A-Za-z0-9.\-_:\[\]%\u0080-\uFFFF]*", RegexOptions.CultureInvariant);
    // 계정에 ' 가 든 주소. 따옴표로 감싼 주소의 경계를 넘어 읽으므로, 저장된 계정에 ' 가 있을 때만 쓰고 저장된 것과 맞는 데까지만 가린다 (AccountEnd)
    private static readonly Regex UrlQuotedAccount = new(@"://([^\s""/?#]*)@[A-Za-z0-9.\-_:\[\]%\u0080-\uFFFF]*", RegexOptions.CultureInvariant);
    // Go 의 주소 해석 오류는 비밀번호의 일부만 따로 찍기도 한다: invalid port ":S3r" after host · invalid URL escape "%xy"
    private static readonly Regex GoParts = new(@"(invalid port|invalid URL escape) (?:""(?:[^""\\]|\\.)*""|\S+)", RegexOptions.CultureInvariant);
    // 잘린 자리에 걸친 줄이 이보다 짧으면 줄째 버린다. 길면(한 줄짜리 출력) 비밀번호 조각이 있을 수 있는 만큼만
    private const int MaxClipLine = 1000;

    // 주소 전체 (표준 출력에도 적용) 와, 오류에만 적용하는 비밀번호 조각. 긴 것부터
    private readonly List<(string Text, string Shown)> _urls = new(), _pieces = new();
    private readonly HashSet<string> _seenUrls = new(StringComparer.Ordinal), _seenPieces = new(StringComparer.Ordinal);
    // 주소에 든 계정:비밀번호 (Go 가 쓰는 모양으로 맞춘 것)
    private readonly HashSet<string> _accounts = new(StringComparer.Ordinal);
    // 비밀번호가 없는 계정 → 그 호스트들. 흔한 이름(git 등)과 겹칠 수 있어 호스트까지 맞을 때만 가린다
    private readonly Dictionary<string, HostSet> _tokens = new(StringComparer.Ordinal);
    // 위 두 곳에 든 계정의 길이 — 출력의 계정을 그 길이까지만 풀어 본다
    private readonly HashSet<int> _accountLengths = new();
    private int _longestAccount;
    // 저장된 계정에 ' 가 있는가
    private bool _quoteInAccount;
    // 이미 본 노드 (참조 기준 — YamlNode 의 Equals 는 값을 재귀로 비교한다). 별칭을 겹쳐 쓰면 같은 노드를 지수로 다시 만난다.
    // 스칼라는 어느 키의 값인지에 따라 주소로 볼지가 달라져 (x: &u "a:pw@h" … server: *u) 두 경우를 따로 센다
    private readonly HashSet<YamlNode> _seenNodes = new(ReferenceEqualityComparer.Instance), _seenServers = new(ReferenceEqualityComparer.Instance);
    private int _visits;
    private bool _tooMany;

    private KubeOutputMask() { }

    public static KubeOutputMask For(string? kubeconfig)
    {
        var mask = new KubeOutputMask();
        // 대부분의 kubeconfig 에는 가릴 것이 없다 — 해석하지 않고 끝낸다 (\ 는 이스케이프로 적은 @)
        if (string.IsNullOrEmpty(kubeconfig) || kubeconfig.IndexOfAny(['@', '\\']) < 0) return mask;
        try { mask.Collect(Kubeconfig.Load(kubeconfig).Root); }
        catch (FormatException) { }   // 읽지 못하는 kubeconfig — 주소 모양으로만 가린다
        mask._urls.Sort((a, b) => b.Text.Length.CompareTo(a.Text.Length));
        mask._pieces.Sort((a, b) => b.Text.Length.CompareTo(a.Text.Length));
        return mask;
    }

    /// <summary>
    /// 표준 출력: 주소에 든 것만 바꾼다 — JSON 으로 해석하는 값이라 비밀번호와 같은 낱말까지 바꾸지 않는다.
    /// </summary>
    public string Output(string text)
    {
        if (_tooMany) return text.Contains('@') ? TooManyText : text;
        text = MaskQuoted(Replace(text, _urls));
        return _accountLengths.Count == 0 ? text : UrlAccount.Replace(text, MaskAccount);
    }

    private string MaskQuoted(string text) => _quoteInAccount ? UrlQuotedAccount.Replace(text, MaskAccount) : text;

    private string MaskAccount(Match m) =>
        AccountEnd(m.Value, 3, 3 + m.Groups[1].Length) is var end and > 0 ? $"://{Hidden}{m.Value[end..]}" : m.Value;

    /// <summary>
    /// 저장된 계정이 끝나는 @ 의 자리 (없으면 -1). 주소 뒤에 @ 가 든 글자가 공백 없이 이어지면(<c>http://토큰@호스트,admin@corp.com</c>) 마지막 @ 가
    /// 계정의 끝이 아니므로 모든 @ 를 본다 — 여럿 맞으면 가장 많이 가리는 것. @ 마다 처음부터 다시 풀지 않고, 저장된 가장 긴 계정까지만 푼다
    /// </summary>
    /// <param name="start">계정이 시작하는 자리</param>
    /// <param name="last">마지막 @ 의 자리</param>
    private int AccountEnd(string url, int start, int last)
    {
        var account = new StringBuilder();
        var (found, password) = (-1, false);
        while (true)
        {
            var at = url.IndexOf('@', start);
            var part = url[start..at];
            var colon = password ? -1 : part.IndexOf(':');
            if (colon >= 0)
            {
                account.Append(Encode(DecodeJson(part[..colon]), GoUser)).Append(':');
                (password, part) = (true, part[(colon + 1)..]);
            }
            account.Append(Encode(DecodeJson(part), GoUser));
            if (_accountLengths.Contains(account.Length) && IsSaved(account.ToString(), url, at + 1)) found = at;
            if (at >= last || account.Length > _longestAccount) return found;
            account.Append("%40");
            start = at + 1;
        }
    }

    private bool IsSaved(string account, string url, int host)
    {
        if (_accounts.Contains(account)) return true;
        if (!_tokens.TryGetValue(account, out var hosts)) return false;
        var end = host;
        while (end < url.Length && (char.IsAsciiLetterOrDigit(url[end]) || url[end] >= '\u0080' || HostMarks.Contains(url[end]))) end++;
        return hosts.Matches(Host(url[host..end]));
    }

    /// <summary>잘린 표준 출력도 Error 와 같이 잘린 자리를 버린다 (잘린 JSON 은 이미 해석할 수 없다)</summary>
    public string Output(Kubectl.Capped read) => _tooMany && read.Truncated ? TooManyText : Masked(read, Output);

    // 호스트:포트에 올 수 있는 글자 (영문 숫자 · 한글 등 밖에)
    private const string HostMarks = ".:-_[]%";

    private sealed class HostSet
    {
        private readonly HashSet<string> _hosts = new(StringComparer.Ordinal);
        private readonly HashSet<int> _lengths = new();

        public void Add(string host)
        {
            if (_hosts.Add(host)) _lengths.Add(host.Length);
        }

        /// <summary>
        /// 저장된 호스트인가. 바로 뒤에 붙은 문장부호 · 한글 조사 · 굽은따옴표는 호스트가 아닐 수 있어 떼고도 본다.
        /// 저장된 호스트를 하나씩 대보지 않고, 끊을 수 있는 자리에서 잘라 집합에서 찾는다 (호스트 수천 개 × 출력의 주소 수백만 개)
        /// </summary>
        public bool Matches(string host)
        {
            var hosts = _hosts.GetAlternateLookup<ReadOnlySpan<char>>();
            var loose = true;   // end 뒤가 문장부호뿐이거나, 문장부호 다음에 ASCII 가 아닌 글자가 온다
            for (var end = host.Length; end >= 0; end--)
            {
                if (end < host.Length && !HostMarks.Contains(host[end])) loose = !char.IsAscii(host[end]);
                if (_lengths.Contains(end) && (loose || Ends(host, end)) && hosts.Contains(host.AsSpan(0, end))) return true;
            }
            return false;
        }

        /// <summary>뒤에 영문 숫자가 이어져도 end 에서 호스트가 끝났는가: 문장부호가 겹쳤거나(<c>h...and</c>) 포트 뒤에 숫자가 아닌 글자가 왔거나(<c>h:6443.and</c>),
        /// 여는 괄호가 없는 ] 가 왔다(<c>[https://토큰@h]see</c>). <c>h.see</c> · <c>h-and</c> 는 다른 호스트와 구별할 수 없다</summary>
        private static bool Ends(string host, int end)
        {
            if (host[end] == ']' && host.AsSpan(0, end) is var before && before.LastIndexOf('[') <= before.LastIndexOf(']')) return true;
            if (HostMarks.Contains(host[end]) && end + 1 < host.Length && HostMarks.Contains(host[end + 1])) return true;
            if (char.IsAsciiDigit(host[end])) return false;
            var port = end;
            while (port > 0 && char.IsAsciiDigit(host[port - 1])) port--;
            return port < end && port > 0 && host[port - 1] == ':';
        }
    }

    /// <summary>
    /// 앞뒤를 따로 가린 뒤, 잘린 자리에 비밀번호의 일부만 남았을 수 있는 부분을 버린다. 먼저 버리면 그 경계가 다른 주소를 잘라
    /// 새 조각을 만든다. 버린 만큼 생략한 글자 수에 더한다
    /// </summary>
    private string Masked(Kubectl.Capped read, Func<string, string> mask)
    {
        if (!read.Truncated || _urls.Count == 0) return mask(read.Text);
        var longest = Math.Max(_urls[0].Text.Length, _pieces.Count > 0 ? _pieces[0].Text.Length : 0);
        var margin = longest * 3 + 64;   // 글자마다 %XX 로 다시 쓴 모양과 GoParts 의 앞 문구까지
        var (head, tail) = (mask(read.Head), mask(read.Tail));
        var before = Drop(head.Length - 1 - head.LastIndexOf('\n'), margin);
        var line = tail.IndexOf('\n');
        var after = Drop(line < 0 ? tail.Length : line, margin);
        return new Kubectl.Capped(head[..^before], tail[after..], read.Dropped + before + after).Text;
    }

    /// <param name="line">잘린 자리에 걸친 줄의 길이</param>
    private static int Drop(int line, int margin) => line <= Math.Max(margin, MaxClipLine) ? line : margin;

    /// <summary>다 가릴 수 없으면 조용히 덜 가리지 않고 출력을 보이지 않는다</summary>
    private static string TooManyText => L.T("kubeconfig 가 너무 크거나 계정이 든 주소가 너무 많아 비밀번호를 모두 가릴 수 없습니다. kubectl 출력을 표시하지 않습니다.");

    /// <summary>오류 출력 — 비밀번호 조각까지 바꾼다</summary>
    public string Error(string text)
    {
        if (text.Length == 0) return text;
        if (_tooMany) return TooManyText;
        if (_urls.Count > 0) text = GoParts.Replace(Replace(MaskQuoted(Replace(text, _urls)), _pieces), $"$1 \"{Hidden}\"");
        return UrlUser.Replace(text, $"://{Hidden}@");
    }

    /// <summary>가운데를 잘랐으면 잘린 자리를 버린다 — 비밀번호의 일부만 남아 찾을 수 없다</summary>
    public string Error(Kubectl.Capped read) => _tooMany ? Error(read.Text) : Masked(read, Error);

    private static string Replace(string text, List<(string Text, string Shown)> items)
    {
        foreach (var (from, to) in items) text = text.Replace(from, to, StringComparison.Ordinal);
        return text;
    }

    // 재귀하지 않는다 (Kubeconfig.CheckBody 와 같은 이유)
    private void Collect(YamlNode root)
    {
        var stack = new Stack<(YamlNode Node, string? Key)>();
        stack.Push((root, null));
        while (stack.TryPop(out var next))
        {
            if (_tooMany || (_tooMany = ++_visits > MaxVisits)) return;
            var (node, key) = next;
            var server = key is "server" or "proxy-url";
            if (!(server && node is YamlScalarNode ? _seenServers : _seenNodes).Add(node)) continue;
            switch (node)
            {
                case YamlMappingNode map:
                    foreach (var (k, v) in map.Children) stack.Push((v, (k as YamlScalarNode)?.Value));
                    break;
                case YamlSequenceNode list:
                    foreach (var v in list.Children) stack.Push((v, null));
                    break;
                case YamlScalarNode { Value: { } value } when value.Contains('@'):
                    AddValue(value, server);
                    break;
            }
        }
    }

    private void AddValue(string value, bool server)
    {
        var sep = value.IndexOf("://", StringComparison.Ordinal);
        if (sep >= 0)
        {
            // --proxy=http://… 처럼 앞에 다른 글자가 붙을 수 있다
            var start = sep;
            while (start > 0 && (char.IsAsciiLetterOrDigit(value[start - 1]) || value[start - 1] is '+' or '.' or '-')) start--;
            AddUrl(value[start..(sep + 3)], value[(sep + 3)..].TrimEnd());
        }
        else if (server) AddUrl("", value.Trim());
    }

    /// <param name="rest">scheme 뒤 전체</param>
    private void AddUrl(string scheme, string rest)
    {
        var at = rest.LastIndexOf('@');
        if (at < 0) return;
        AddAccount(scheme, rest);
        var user = rest[..at];
        var clean = user.IndexOfAny(['/', '?', '#']) < 0;
        // 비밀번호에 / ? # 가 든 것인지 경로에 @ 가 든 것인지 알 수 없으면 호스트를 짐작해 보이지 않는다
        var shown = clean ? Hidden + rest[at..] : Hidden;
        var colon = user.IndexOf(':');
        if (colon < 0)
        {
            // 비밀번호가 없는 주소의 이름@호스트 는 다른 출력(메일 주소 등)과 겹칠 수 있어 scheme 까지 맞을 때만
            AddTo(_urls, _seenUrls, scheme + rest, scheme + shown);
            return;
        }
        AddTo(_urls, _seenUrls, rest, shown);
        AddTo(_urls, _seenUrls, user + "@", Hidden + "@");
        var password = user[(colon + 1)..];
        AddPiece(password, clean ? MinPassword : MinPiece);
        if (clean) return;
        // kubectl 은 첫 / ? # 앞을 호스트:포트로 읽는다 — "svc:비밀번호앞부분" 이 접속 오류에 나온다
        var hostPort = user[..user.IndexOfAny(['/', '?', '#'])];
        if (hostPort.Contains(':')) AddTo(_pieces, _seenPieces, hostPort, Hidden);
        foreach (var piece in password.Split(['/', '?', '#'])) AddPiece(piece, MinPiece);
    }

    /// <summary>비밀번호(의 조각)와, 그것을 풀거나 다시 인코딩한 모양</summary>
    private void AddPiece(string piece, int min)
    {
        if (piece.Length >= min) AddTo(_pieces, _seenPieces, piece, Hidden);
        var raw = Decode(piece);
        foreach (var form in new[] { Encoding.UTF8.GetString(raw), Encode(raw, GoUser), Encode(raw, GoPath), Encode(raw, "") })
            if (form != piece && form.Length >= MinPassword) AddTo(_pieces, _seenPieces, form, Hidden);
    }

    /// <summary>kubectl 이 읽는 대로 (첫 / ? # 앞의 마지막 @ 까지) 계정을 기억하고, 다시 쓴 모양을 찾을 글자에 넣는다</summary>
    private void AddAccount(string scheme, string rest)
    {
        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        var at = authority.LastIndexOf('@');
        if (at < 0) return;
        var user = authority[..at];
        var colon = user.IndexOf(':');
        if (colon < 0 || colon == user.Length - 1)
        {
            foreach (var token in Remember(Key(user)))
            {
                if (!_tokens.TryGetValue(token, out var hosts)) _tokens[token] = hosts = new();
                foreach (var host in WithDefaultPort(scheme, Host(authority[(at + 1)..]))) hosts.Add(host);
            }
            return;
        }
        _accounts.UnionWith(Remember(Key(user)));
        // 주소 모양(://)이 아닌 곳에 나올 때
        var (name, password) = (Decode(user[..colon]), Decode(user[(colon + 1)..]));
        foreach (var form in new[]
        {
            user, Account(user), Encode(name, "") + ":" + Encode(password, ""), Encoding.UTF8.GetString(name) + ":" + Encoding.UTF8.GetString(password),
        }) AddTo(_urls, _seenUrls, form + "@", Hidden + "@");
    }

    /// <summary>저장된 호스트와, 기본 포트를 붙이거나 뗀 같은 호스트 (<c>https://h</c> = <c>https://h:443</c>). scheme 이 없으면 http · https 둘 다로 본다</summary>
    private static IEnumerable<string> WithDefaultPort(string scheme, string host)
    {
        yield return host;
        string[] ports = scheme.ToLowerInvariant() switch
        {
            "https://" => [":443"], "http://" => [":80"], "" => [":443", ":80"], _ => [],
        };
        var hasPort = host.IndexOf(':', host.LastIndexOf(']') + 1) >= 0;   // [::1] 안의 : 은 포트가 아니다
        foreach (var port in ports)
            if (!hasPort) yield return host + port;
            else if (host.EndsWith(port, StringComparison.Ordinal)) yield return host[..^port.Length];
    }

    /// <summary>출력의 계정과 비교할 모양들 — ' 가 있으면 YAML 작은따옴표 문자열에 적힌 모양('')도</summary>
    private string[] Remember(string account)
    {
        var quoted = account.Contains("%27");   // Encode 가 ' 를 쓰는 모양
        _quoteInAccount |= quoted;
        string[] forms = quoted ? [account, account.Replace("%27", "%27%27")] : [account];
        foreach (var form in forms)
        {
            _accountLengths.Add(form.Length);
            _longestAccount = Math.Max(_longestAccount, form.Length);
        }
        return forms;
    }

    // Go net/url 이 계정 · 경로에서 인코딩하지 않는 글자 (영문 숫자와 -_.~ 는 언제나 그대로)
    private const string GoUser = "$&+,;=", GoPath = "$&+,/:;=@";

    /// <summary>계정:비밀번호를 Go 의 url.String() 이 쓰는 모양으로 — 같은 값은 어떻게 인코딩했든 같은 글자가 된다</summary>
    private static string Account(string user)
    {
        var colon = user.IndexOf(':');
        return colon < 0 ? Encode(Decode(user), GoUser) : Encode(Decode(user[..colon]), GoUser) + ":" + Encode(Decode(user[(colon + 1)..]), GoUser);
    }

    /// <summary>출력의 계정과 비교할 값 — Account 와 같지만 JSON 의 <c>\u0026</c> 도 푼다 (저장된 값 · 출력 양쪽에 똑같이)</summary>
    private static string Key(string user)
    {
        var colon = user.IndexOf(':');
        return colon < 0 ? Encode(DecodeJson(user), GoUser) : Encode(DecodeJson(user[..colon]), GoUser) + ":" + Encode(DecodeJson(user[(colon + 1)..]), GoUser);
    }

    /// <summary>비교할 호스트 — 경로가 있으면 Go 는 한글 도메인도 %ED… 로 다시 쓴다</summary>
    private static string Host(string host) => Encoding.UTF8.GetString(Decode(host)).ToLowerInvariant();

    // 글자가 아니라 바이트로 푼다 — UTF-8 이 아닌 %FF 도 Go 와 같게
    private static byte[] Decode(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var n = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == '%' && i + 2 < bytes.Length && char.IsAsciiHexDigit((char)bytes[i + 1]) && char.IsAsciiHexDigit((char)bytes[i + 2]))
            {
                bytes[n++] = (byte)(Convert.ToInt32(((char)bytes[i + 1]).ToString(), 16) * 16 + Convert.ToInt32(((char)bytes[i + 2]).ToString(), 16));
                i += 2;
            }
            else bytes[n++] = bytes[i];
        }
        return bytes[..n];
    }

    /// <summary>Decode 뒤에 Go 의 JSON 이 바꿔 쓰는 &amp; &lt; &gt; (<c>\u0026 \u003c \u003e</c>)와, 다른 프로그램의 JSON 이 쓰는 ' (<c>\u0027</c>)도 푼다</summary>
    private static byte[] DecodeJson(string text)
    {
        var bytes = Decode(text);
        if (Array.IndexOf(bytes, (byte)'\\') < 0) return bytes;
        var n = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            var rest = bytes.AsSpan(i);
            var c = rest.StartsWith("\\u0026"u8) ? '&'
                  : rest.StartsWith("\\u0027"u8) ? '\''
                  : rest.StartsWith("\\u003c"u8) || rest.StartsWith("\\u003C"u8) ? '<'
                  : rest.StartsWith("\\u003e"u8) || rest.StartsWith("\\u003E"u8) ? '>' : '\0';
            bytes[n++] = c == '\0' ? bytes[i] : (byte)c;
            if (c != '\0') i += 5;
        }
        return bytes[..n];
    }

    private static string Encode(byte[] bytes, string keep)
    {
        var sb = new StringBuilder(bytes.Length + 16);
        foreach (var b in bytes)
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' || keep.Contains(c)) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>원문과, 출력에서 이스케이프된 모양 (Go 의 %q · 그것을 한 번 더 감싼 로그 · JSON · YAML 작은따옴표)</summary>
    private void AddTo(List<(string Text, string Shown)> to, HashSet<string> seen, string text, string shown)
    {
        if (text.Length == 0 || _tooMany) return;
        static string Quoted(string v) => v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\t", "\\t");
        var q = Quoted(text);
        var json = q.Replace("&", "\\u0026").Replace("<", "\\u003c").Replace(">", "\\u003e");
        foreach (var form in new[] { text, q, Quoted(q), json, text.Replace("'", "''") })
            if (seen.Add(form)) to.Add((form, shown));
        _tooMany = _urls.Count + _pieces.Count > MaxForms;
    }
}
