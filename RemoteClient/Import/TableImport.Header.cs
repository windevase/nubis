using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>표 가져오기: 머리글 행 찾기 · 열 이름 → 열 종류 (TableImport 의 일부)</summary>
public static partial class TableImport
{
    // ───────── 머리글 ─────────

    private static string NormHeader(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Trim().ToLowerInvariant())
            if (!char.IsWhiteSpace(ch) && ch is not ('_' or '-' or '.' or '/' or '(' or ')' or '[' or ']' or ':' or '*' or '#'))
                sb.Append(ch);
        return sb.ToString();
    }

    /// <summary>열 이름 → 열 종류. 괄호가 있으면 괄호 앞과 안을 따로 본다 ("서버명(Server Name)" · "계정(ID)" · "계정(PW)")</summary>
    private static Field? MapHeader(string header)
    {
        if (MapName(header) is { } f) return f;
        int open = header.IndexOfAny(new[] { '(', '[' });
        if (open <= 0 || header.Length > 64) return null;
        var before = MapName(header[..open]);
        var inside = MapName(header[(open + 1)..].TrimEnd(')', ']', ' '));
        if (before == Field.Password || inside == Field.Password) return Field.Password;
        // "서버(IP)" 는 이름이 아니라 주소 열이다
        return inside == Field.Address && before is (Field.Name or Field.Host) ? inside : before ?? inside;
    }

    private static Field? MapName(string header)
    {
        var n = NormHeader(header);
        if (n.Length == 0) return null;
        // 비밀번호는 정확히 일치하지 않아도 (예: "root 비밀번호", "admin password") 무조건 비밀번호 열로 본다
        if (n.Contains("password") || n.Contains("passwd") || n.Contains("비밀번호") || n.Contains("패스워드") || n.Contains("암호"))
            return Field.Password;
        // "ID/PW" · "접속 PW" 처럼 줄여 쓴 비밀번호 열
        if (n.Contains("비번") || n.Contains("passphrase") || n is "idpw" or "idpwd" or "idpass" or "rootpw" or "userpw" or "adminpw" || SuffixLoose(header, "pw", "pwd"))
            return Field.Password;
        if (IsNetworkHeader(n)) return null;
        if (HeaderNames.TryGetValue(n, out var f)) return f == Field.Address && IsWeakAddressHeader(n) ? Field.WeakAddress : f;
        // 흔한 변형: "서버 IP", "관리 IP", "SSH 포트", "접속 계정"
        // 접미사("ip" · "port" · "계정" 등)만 보면 Relationship · Support · Transport · Membership 같은 낱말이 걸린다 —
        // 접미사 앞이 비었거나 허용한 수식어("서버" · "관리" · "ssh" 등)의 연속일 때만 인정한다 (단어 경계)
        if (SuffixWithQualifiers(n, "ip", "ip주소", "아이피", "ipaddress", "ipaddr", "ipv4address", "ipv6address", "ipv4", "ipv6", "ipv4주소", "ipv6주소")
            || SuffixLoose(header, "ip", "ip주소", "ip 주소", "아이피", "ip address", "ipv4 address", "ipv6 address", "ipv4"))
            return IsWeakAddressHeader(n) ? Field.WeakAddress : Field.Address;
        // "IP(사설)" · "IP 공인" 처럼 IP 가 앞에 오는 형태
        if (n.StartsWith("ip", StringComparison.Ordinal) && (n.Contains("사설") || n.Contains("공인") || n.Contains("내부") || n.Contains("외부")
            || n.EndsWith("private", StringComparison.Ordinal) || n.EndsWith("public", StringComparison.Ordinal)
            || IpInOutRx.IsMatch(n)))   // "IPSec External" 같은 다른 장비 · 설정 열은 아니다
            return Field.Address;
        if (SuffixWithQualifiers(n, "port", "포트") || SuffixLoose(header, "port", "포트") || PrefixWithQualifiers(n, "port", "포트")) return Field.Port;
        if (SuffixWithQualifiers(n, "username", "계정", "계정명") || SuffixLoose(header, "username", "계정", "계정명")
            || SuffixWithQualifiers(n, "아이디")) return Field.User;
        // vSphere · RVTools 의 "OS according to the configuration file"
        if (n.StartsWith("osaccordingto", StringComparison.Ordinal)) return Field.Os;
        return null;
    }

    private static readonly Regex IpInOutRx = new(@"^ip(?:v[46])?(?:주소|address|addr)?(?:internal|external)$", RegexOptions.CultureInvariant);

    /// <summary>머리글 앞뒤에 붙을 수 있는 수식어 (정규화된 형태). 이 목록에 없는 낱말이 붙으면 다른 열로 본다</summary>
    private static readonly string[] HeaderQualifiers =
    {
        "서버", "server", "관리", "mgmt", "management", "admin", "관리자", "호스트", "host", "접속", "원격", "remote", "로그인", "login",
        "ssh", "rdp", "tcp", "os", "시스템", "system", "대상", "target", "장비", "vm", "node", "노드",
        "private", "public", "사설", "공인", "내부", "외부", "internal", "external", "primary", "main", "기본",
        "번호", "number", "num", "no", "windows", "linux", "윈도우", "리눅스", "bastion", "점프", "jump",
    };

    /// <summary>text 가 수식어(비어도 됨) + suffixes 중 하나로 끝나는가</summary>
    private static bool SuffixWithQualifiers(string text, params string[] suffixes)
    {
        foreach (var suf in suffixes)
            if (text.EndsWith(suf, StringComparison.Ordinal) && OnlyQualifiers(text.AsSpan(0, text.Length - suf.Length)))
                return true;
        return false;
    }

    /// <summary>접미사 바로 앞에 영문 낱말 한 개가 붙은 경우(Relationship · Support · Transport · Passport · Membership)만 거부하고,
    /// 공백·구분자로 떨어진 수식어("DB IP" · "WAS IP") · 한글 수식어("웹서버 IP") · 흔한 약어(EIP · VIP)는 인정한다</summary>
    private static bool SuffixLoose(string header, params string[] suffixes)
    {
        var raw = header.Trim().ToLowerInvariant();
        if (raw.Length == 0 || raw.Length > 48) return false;
        foreach (var suf in suffixes)
        {
            if (!raw.EndsWith(suf, StringComparison.Ordinal)) continue;
            var head = raw.Substring(0, raw.Length - suf.Length);
            if (head.Length == 0) return true;
            var last = head[head.Length - 1];
            bool lastAsciiLetter = last is >= 'a' and <= 'z';
            if (!lastAsciiLetter) return true;              // 공백 · 구분자 · 숫자 · 한글 등으로 떨어진 수식어
            bool oneWord = true;
            foreach (var ch in head) if (ch is not (>= 'a' and <= 'z')) { oneWord = false; break; }
            if (!oneWord) return true;                       // "웹server ip" 처럼 섞인 형태
            if (head is "e" or "v" or "nat" or "s" or "w") return true;   // EIP · VIP · NAT IP 같은 약어
            // 영문 한 낱말 안에 접미사가 박힌 경우 (Relationship …) — 거부
        }
        return false;
    }

    /// <summary>text 가 prefixes 중 하나 + 수식어(비어도 됨) 로 시작하는가</summary>
    private static bool PrefixWithQualifiers(string text, params string[] prefixes)
    {
        foreach (var pre in prefixes)
            if (text.StartsWith(pre, StringComparison.Ordinal) && OnlyQualifiers(text.AsSpan(pre.Length)))
                return true;
        return false;
    }

    /// <summary>s 가 HeaderQualifiers 낱말만 이어 붙인 것인가 (빈 문자열 포함)</summary>
    private static bool OnlyQualifiers(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return true;
        if (s.Length > 48) return false;   // 긴 문장형 머리글은 열 이름이 아니다
        foreach (var q in HeaderQualifiers)
            if (s.StartsWith(q.AsSpan(), StringComparison.Ordinal) && OnlyQualifiers(s.Slice(q.Length)))
                return true;
        return false;
    }

    /// <summary>머리글로 살펴볼 앞쪽 줄 수 (비어 있지 않은 줄 — 제목 · 작성일 줄이 머리글보다 먼저 오는 엑셀)</summary>
    private const int HeaderSearchRows = 10;

    /// <summary>
    /// 머리글 행 찾기: 앞쪽 줄 중 아는 열 이름이 가장 많은 줄 (주소 열이 있으면 우선). 없으면 (-1, null).
    /// 아는 열이 하나뿐이고 주소 열도 아니면("서버" 라고만 적힌 제목일 수 있음) 첫 줄이고 아래 줄에 따로 IP 칸이 없을 때만 머리글로 본다
    /// </summary>
    private static (int Row, Dictionary<Field, List<int>>? Map, int Score) FindHeader(List<List<string>> rows)
    {
        int best = -1, bestScore = 0, seen = 0, weak = -1;
        Dictionary<Field, List<int>>? bestMap = null, weakMap = null;
        for (int i = 0; i < rows.Count && seen < HeaderSearchRows; i++)
        {
            if (IsBlank(rows[i])) continue;
            seen++;
            var map = TryHeader(rows[i], out var hasIp);
            // 머리글 다음의 데이터가 시작됐으면 멈춘다 — 아래에 이어 붙인 다른 표의 머리글을 이 표의 것으로 고르지 않게
            if (best >= 0 && (hasIp || (map == null && IsDataRow(rows[i], bestMap!)))) break;
            if (map == null)
            {
                if (hasIp) weakMap = null;
                continue;
            }
            bool hasAddress = map.ContainsKey(Field.Address);
            if (map.Count < 2 && !hasAddress)
            {
                if (seen == 1) { weak = i; weakMap = map; }
                continue;
            }
            int score = map.Count + (hasAddress ? 100 : 0);
            if (score > bestScore) { best = i; bestMap = map; bestScore = score; }
        }
        if (best >= 0) return (best, bestMap, bestScore);
        return weakMap != null ? (weak, weakMap, 1) : (-1, null, 0);
    }

    /// <summary>머리글이 아닌 줄의 주소 칸에 주소로 쓸 값(호스트명 · 짧은 이름 포함)이 있는가</summary>
    private static bool IsDataRow(List<string> row, Dictionary<Field, List<int>> map) =>
        map.TryGetValue(Field.Address, out var idx) && idx.Any(i => NarrowValue(row, i) is { } v && ImportMerge.IsValidAddress(ImportMerge.SplitHostPort(v).Host));

    /// <summary>한 행을 머리글로 읽어 본다. IP · 포트 같은 값이 있거나 아는 열 이름이 없으면 null</summary>
    private static Dictionary<Field, List<int>>? TryHeader(List<string> row, out bool hasIp)
    {
        var map = new Dictionary<Field, List<int>>();
        hasIp = false;
        bool hasPort = false;
        for (int i = 0; i < row.Count; i++)
        {
            var c = Narrow(row[i]).Trim();
            if (c.Length == 0) continue;
            if (IsIpLiteral(SplitAddress(c).Host)) { hasIp = true; return null; }
            if (ParsePort(c) != null) { hasPort = true; continue; }
            if (MapHeader(c) is { } f)
            {
                if (!map.TryGetValue(f, out var list)) map[f] = list = new List<int>();
                list.Add(i);
            }
        }
        if (hasPort) return null;
        // "ID" 는 관리 번호일 수도 있어, 비밀번호 열과 짝으로 있고 다른 사용자 열이 없을 때만 로그인 ID 로 본다
        if (map.Remove(Field.Id, out var id) && map.ContainsKey(Field.Password) && !map.ContainsKey(Field.User)) map[Field.User] = id;
        // Host 열은 따로 IP 열이 없으면 주소 열이다
        if (!map.ContainsKey(Field.Address) && map.Remove(Field.Host, out var host)) map[Field.Address] = host;
        // DNS · iLO · 점프 서버 IP 열은 다른 주소 열이 없을 때만 주소 열이다
        if (map.Remove(Field.WeakAddress, out var weak) && !map.ContainsKey(Field.Address)) map[Field.Address] = weak;
        return map.Count > 0 ? map : null;
    }

    /// <summary>
    /// 표를 머리글 단위로 나눈다. 한 번에 붙인 표가 여러 개면(머리글이 다시 나오면) 표마다 자기 머리글로 읽는다
    /// </summary>
    private static List<Section> SplitSections(List<List<string>> rows, int headerRow, Dictionary<Field, List<int>> map)
    {
        // First = 머리글의 첫 줄 (두 단 머리글이면 윗줄), Row = 마지막 줄
        var starts = new List<(int First, int Row, List<string> Header, Dictionary<Field, List<int>> Map)>();
        void Add(int r, Dictionary<Field, List<int>> found)
        {
            if (MergeLowerHeader(rows, r, found) is { } lower) starts.Add((r, r + 1, lower.Header, lower.Map));
            else if (starts.Count == 0 && MergeUpperHeader(rows, r, found) is { } merged) starts.Add((r, r, merged.Header, merged.Map));
            else starts.Add((r, r, rows[r], found));
        }
        Add(headerRow, map);
        for (int r = starts[0].Row + 1; r < rows.Count; r++)
            if (IsNextHeader(rows, r, starts[^1].Header, starts[^1].Map, out var next))
            {
                Add(r, next!);
                r = starts[^1].Row;
            }

        var sections = new List<Section>(starts.Count);
        for (int i = 0; i < starts.Count; i++)
        {
            var s = new Section { FirstRow = starts[i].First, HeaderRow = starts[i].Row, End = i + 1 < starts.Count ? starts[i + 1].First : rows.Count, Header = starts[i].Header, Map = starts[i].Map };
            s.NoAddressColumn = !s.Map.ContainsKey(Field.Address);
            ResolveHostUse(rows, s);
            ResolveNat(rows, s);
            sections.Add(s);
        }
        return sections;
    }

    /// <summary>주소 열 이름에 반드시 들어 있는 낱말 — 데이터 줄을 칸마다 해석하지 않고 거른다</summary>
    private static readonly SearchValues<string> AddressHeaderWords =
        SearchValues.Create(["ip", "addr", "host", "fqdn", "dns", "주소", "아이피", "호스트"], StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 데이터 사이에 다시 나온 머리글인가: 주소 열 이름을 포함해 아는 열이 둘 이상이고 주소 · 숫자 값이 없는 줄.
    /// "서버 | ns01 | (빈 칸) | DNS" 처럼 IP 가 빈 데이터 줄도 이 모양이라 근거를 더 본다 — 지금 머리글과 같은 열 이름이 둘 이상이거나,
    /// 아래 줄의 주소가 새 열에 맞거나, 거의 모든 칸이 아는 열 이름일 때만 머리글이다
    /// </summary>
    private static bool IsNextHeader(List<List<string>> rows, int r, List<string> header, Dictionary<Field, List<int>> current, out Dictionary<Field, List<int>>? map)
    {
        map = null;
        var row = rows[r];
        bool addressWord = false;
        foreach (var c in row)
        {
            if (c.Length < 2) continue;
            if (c.Length > 64 || char.IsAsciiDigit(c[0])) return false;   // 데이터 줄은 대개 여기서 끝난다
            addressWord = addressWord || c.AsSpan().ContainsAny(AddressHeaderWords);
        }
        if (!addressWord) return false;
        map = TryHeader(row, out _);
        if (map is not { Count: > 1 } next || !next.TryGetValue(Field.Address, out var address) || row.Any(c => LooksLikeAddress(c))) return false;

        var cells = row.Select(c => Narrow(c).Trim()).Where(c => c.Length > 0).ToList();
        var known = cells.Where(c => MapHeader(c) != null).ToList();
        var names = header.Select(h => NormHeader(Narrow(h))).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (known.Select(NormHeader).Distinct().Count(names.Contains) >= 2) return true;
        // 이름 · 주소 열의 자리가 그대로인 다른 이름의 머리글 ("서버명 · IP" 아래의 "호스트명 · IP주소")
        if (SameColumn(Field.Name) && SameColumn(Field.Address)) return true;

        bool most = known.Count * 2 > cells.Count && !cells.Any(IsPlaceholder);
        bool weak = address.All(i => MapHeader(Narrow(row[i]).Trim()) == Field.WeakAddress);   // DNS 열만으로는 주소 열이 있다고 보지 않는다
        var (fitsCurrent, fitsNext) = AddressBelow(rows, r, current, next);
        if (fitsNext && !fitsCurrent) return most || !weak;
        return !weak && most && (fitsNext || (!fitsCurrent && (known.Count >= 3 || (known.Count == cells.Count && rows.Skip(r + 1).Any(x => !IsBlank(x))))));

        bool SameColumn(Field f) => current.TryGetValue(f, out var a) && next.TryGetValue(f, out var b) && a.Intersect(b).Any();
    }

    /// <summary>아래 줄 중 주소가 있는 첫 줄이 지금 머리글 · 새 머리글 가운데 어느 쪽의 주소 열에 맞는가 (앞쪽 몇 줄만 본다)</summary>
    private static (bool Current, bool Next) AddressBelow(List<List<string>> rows, int r, Dictionary<Field, List<int>> current, Dictionary<Field, List<int>> next)
    {
        for (int i = r + 1, seen = 0; i < rows.Count && seen < HeaderSearchRows; i++)
        {
            if (IsBlank(rows[i])) continue;
            seen++;
            var (a, b) = (Fits(rows[i], current), Fits(rows[i], next));
            if (a || b) return (a, b);
        }
        return (false, false);

        static bool Fits(List<string> row, Dictionary<Field, List<int>> map) =>
            new[] { Field.Address, Field.Host }.Any(f => map.TryGetValue(f, out var idx) && idx.Any(i => NarrowValue(row, i) is { } v && (IpOf(v) != null || LooksLikeAddress(v))));
    }

    /// <summary>두 단 머리글의 아랫줄에서 "IP" 를 둘로 나누는 낱말 (정규화한 형태)</summary>
    private static readonly HashSet<string> IpSideWords = new(StringComparer.Ordinal)
        { "사설", "공인", "내부", "외부", "내부망", "외부망", "사설망", "공인망", "비공인", "private", "public", "internal", "external" };

    /// <summary>
    /// 두 단 머리글(윗줄 "서버명 · IP주소 · (빈 칸) · 계정", 아랫줄 "(빈 칸) · 내부 · 외부 · ID"): 윗줄이 머리글로 뽑혔을 때 아랫줄을 합친다.
    /// 아랫줄의 모든 칸이 아는 열 이름이나 내부 · 외부 같은 낱말이고 그중 하나가 주소 열 아래에 있을 때만. 아니면 null
    /// </summary>
    private static (List<string> Header, Dictionary<Field, List<int>> Map)? MergeLowerHeader(List<List<string>> rows, int headerRow, Dictionary<Field, List<int>> map)
    {
        if (headerRow + 1 >= rows.Count || !map.ContainsKey(Field.Address)) return null;
        var (upper, lower) = (rows[headerRow], rows[headerRow + 1]);
        var merged = new List<string>();
        var group = "";   // 병합된 윗줄 칸은 첫 칸에만 값이 있다
        bool split = false;
        for (int i = 0; i < Math.Max(upper.Count, lower.Count); i++)
        {
            var top = i < upper.Count ? Narrow(upper[i]).Trim() : "";
            var sub = i < lower.Count ? Narrow(lower[i]).Trim() : "";
            if (top.Length > 0) group = top;
            if (sub.Length == 0) { merged.Add(top); continue; }
            var (above, own) = (MapHeader(group), MapHeader(sub));
            if (IpSideWords.Contains(NormHeader(sub)))
            {
                if (above != Field.Address) return null;
                split = true;
                merged.Add(MapHeader(group + " " + sub) == Field.Address ? group + " " + sub : "IP " + sub);
                continue;
            }
            if (own == null) return null;
            split |= own == Field.Address && above == Field.Address;
            merged.Add(own == Field.Id && above == Field.User ? group : sub);
        }
        return split && TryHeader(merged, out _) is { } both && map.Keys.All(both.ContainsKey) ? (merged, both) : null;
    }

    /// <summary>
    /// 두 단 머리글(윗줄 "서버명 · 네트워크 · 계정", 아랫줄 "(빈 칸) · IP · Port · ID · PW"): 아랫줄의 빈 칸을 윗줄 이름으로 채워 다시 읽는다.
    /// 이미 찾은 종류의 열은 채우지 않는다. 채울 것이 없으면 null
    /// </summary>
    private static (List<string> Header, Dictionary<Field, List<int>> Map)? MergeUpperHeader(List<List<string>> rows, int headerRow, Dictionary<Field, List<int>> map)
    {
        if (headerRow == 0) return null;
        var (upper, lower) = (rows[headerRow - 1], rows[headerRow]);
        if (upper.Count(c => c.Trim().Length > 0) < 2 || AddressIndex(upper.Select(c => Narrow(c).Trim()).ToList()) >= 0) return null;
        var merged = new List<string>(lower);
        while (merged.Count < upper.Count) merged.Add("");
        bool filled = false;
        for (int i = 0; i < upper.Count; i++)
        {
            if (merged[i].Trim().Length > 0 || upper[i].Trim().Length == 0) continue;
            if (MapHeader(Narrow(upper[i]).Trim()) is { } f && map.ContainsKey(f)) continue;
            merged[i] = upper[i];
            filled = true;
        }
        return filled && TryHeader(merged, out _) is { } both && both.Count >= map.Count && both.ContainsKey(Field.Address) == map.ContainsKey(Field.Address) ? (merged, both) : null;
    }

    private static readonly HashSet<string> SerialHeaders = new(StringComparer.Ordinal) { "", "no", "번호", "순번", "연번", "id", "seq", "index" };

    /// <summary>가져오지 않는 열 이름 (경고용, 순번 열은 뺌). Host 는 이름 · IP 열이 따로 있을 때 쓰지 않는다</summary>
    private static IEnumerable<string> UnusedHeaders(List<List<string>> rows, Section s)
    {
        var used = new HashSet<int>(s.Map.Where(kv => kv.Key != Field.Host || s.HostUse != HostUse.None || !s.Map.ContainsKey(Field.Name)).SelectMany(kv => kv.Value));
        for (int i = 0; i < s.Header.Count; i++)
        {
            if (used.Contains(i) || ShownHeader(s, i) is not { } h) continue;
            var n = NormHeader(h);
            // "ID" 열은 관리 번호면 알리지 않지만, 값이 root · ubuntu 같은 글자면 쓰지 않았다고 알린다
            if (SerialHeaders.Contains(n) && !(n == "id" && HasTextValue(rows, s, i))) continue;
            yield return h;
        }
    }

    private static bool HasTextValue(List<List<string>> rows, Section s, int column)
    {
        for (int r = s.HeaderRow + 1; r < s.End; r++)
            if (NarrowValue(rows[r], column) is { } v && !v.Any(char.IsAsciiDigit)) return true;
        return false;
    }

    private static string? ShownHeader(Section s, int column) =>
        column < s.Header.Count && OneLine(Narrow(s.Header[column])) is { } h ? h.Length > 40 ? h[..40] + "…" : h : null;

    private static string JoinHeaders(IReadOnlyCollection<string> names)
    {
        const int maxShown = 15;
        return string.Join(", ", names.Take(maxShown)) + (names.Count > maxShown ? ", …" : "");
    }

    /// <summary>머리글 없는 표에서 줄마다 1씩 늘어나는 숫자 열(순번). 1024 이상으로 시작하면 NAT 포트(2201 · 2202…)일 수 있어 뺀다</summary>
    private static HashSet<int> SerialColumns(List<List<string>> rows)
    {
        var last = new Dictionary<int, (int Value, int Count)>();
        var broken = new HashSet<int>();
        foreach (var row in rows)
            for (int i = 0; i < row.Count; i++)
            {
                if (broken.Contains(i) || row[i].Length == 0 || ParsePort(Narrow(row[i])) is not { } v) continue;
                if (!last.TryGetValue(i, out var p)) { if (v < 1024) last[i] = (v, 1); else broken.Add(i); }
                else if (v == p.Value + 1) last[i] = (v, p.Count + 1);
                else broken.Add(i);
            }
        return last.Where(kv => kv.Value.Count > 1 && !broken.Contains(kv.Key)).Select(kv => kv.Key).ToHashSet();
    }
}
