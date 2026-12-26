using System;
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

    private static Field? MapHeader(string header)
    {
        var n = NormHeader(header);
        if (n.Length == 0) return null;
        // 비밀번호는 정확히 일치하지 않아도 (예: "root 비밀번호", "admin password") 무조건 비밀번호 열로 본다
        if (n.Contains("password") || n.Contains("passwd") || n.Contains("비밀번호") || n.Contains("패스워드") || n.Contains("암호"))
            return Field.Password;
        // "ID/PW" · "접속 PW" 처럼 줄여 쓴 비밀번호 열
        if (n.Contains("비번") || n.Contains("passphrase") || n is "idpw" or "idpwd" or "idpass" or "rootpw" or "userpw" or "adminpw" || SuffixLoose(header, "pw", "pwd"))
            return Field.Password;
        if (HeaderNames.TryGetValue(n, out var f)) return f;
        // 흔한 변형: "서버 IP", "관리 IP", "SSH 포트", "접속 계정"
        // 접미사("ip" · "port" · "계정" 등)만 보면 Relationship · Support · Transport · Membership 같은 낱말이 걸린다 —
        // 접미사 앞이 비었거나 허용한 수식어("서버" · "관리" · "ssh" 등)의 연속일 때만 인정한다 (단어 경계)
        if (SuffixWithQualifiers(n, "ip", "ip주소", "아이피", "ipaddress", "ipaddr", "ipv4address", "ipv6address", "ipv4", "ipv6", "ipv4주소")
            || SuffixLoose(header, "ip", "ip주소", "ip 주소", "아이피", "ip address", "ipv4 address", "ipv6 address", "ipv4"))
            return Field.Address;
        // "IP(사설)" · "IP 공인" 처럼 IP 가 앞에 오는 형태
        if (n.StartsWith("ip", StringComparison.Ordinal) && (n.Contains("사설") || n.Contains("공인") || n.Contains("내부") || n.Contains("외부")
            || n.EndsWith("private", StringComparison.Ordinal) || n.EndsWith("public", StringComparison.Ordinal)))
            return Field.Address;
        if (SuffixWithQualifiers(n, "port", "포트") || SuffixLoose(header, "port", "포트") || PrefixWithQualifiers(n, "port", "포트")) return Field.Port;
        if (SuffixWithQualifiers(n, "username", "계정", "계정명") || SuffixLoose(header, "username", "계정", "계정명")
            || SuffixWithQualifiers(n, "아이디")) return Field.User;
        // vSphere · RVTools 의 "OS according to the configuration file"
        if (n.StartsWith("osaccordingto", StringComparison.Ordinal)) return Field.Os;
        return null;
    }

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
            if (hasIp && best >= 0) break;   // 머리글 다음의 데이터가 시작됐다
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
        return map.Count > 0 ? map : null;
    }

    /// <summary>IP 열이 전부 비어 있고 Host 열에만 값이 있으면 Host 를 주소 열로 쓴다</summary>
    private static void UseHostWhenNoIp(List<List<string>> rows, int headerRow, Dictionary<Field, List<int>> map)
    {
        if (!map.ContainsKey(Field.Host)) return;
        var idx = map[Field.Address];
        for (int r = headerRow + 1; r < rows.Count; r++)
            foreach (var i in idx)
                if (i < rows[r].Count && Narrow(rows[r][i]).Trim() is { Length: > 0 } v && !IsPlaceholder(v)) return;
        map.Remove(Field.Host, out var host);
        map[Field.Address] = host!;
    }

    private static readonly HashSet<string> SerialHeaders = new(StringComparer.Ordinal) { "", "no", "번호", "순번", "연번", "id", "seq", "index" };

    /// <summary>가져오지 않는 열 이름 (경고용, 순번 열은 뺌). Host 는 이름 · IP 열이 따로 있을 때 쓰지 않는다</summary>
    private static List<string> UnusedHeaders(List<string> header, Dictionary<Field, List<int>> map)
    {
        var used = new HashSet<int>(map.Where(kv => kv.Key != Field.Host || !map.ContainsKey(Field.Name)).SelectMany(kv => kv.Value));
        var list = new List<string>();
        for (int i = 0; i < header.Count; i++)
        {
            var h = OneLine(Narrow(header[i]));
            if (h == null || used.Contains(i) || SerialHeaders.Contains(NormHeader(h))) continue;
            list.Add(h.Length > 40 ? h[..40] + "…" : h);
        }
        return list;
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
