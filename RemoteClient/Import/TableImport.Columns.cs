using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>표 가져오기: 머리글 → 열 매핑 · 행 → 서버 (TableImport 의 일부)</summary>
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
        if (HeaderNames.TryGetValue(n, out var f)) return f;
        // 흔한 변형: "서버 IP", "관리 IP", "SSH 포트", "접속 계정"
        // 접미사("ip" · "port" · "계정" 등)만 보면 Relationship · Support · Transport · Membership 같은 낱말이 걸린다 —
        // 접미사 앞이 비었거나 허용한 수식어("서버" · "관리" · "ssh" 등)의 연속일 때만 인정한다 (단어 경계)
        if (SuffixWithQualifiers(n, "ip", "ip주소", "아이피") || SuffixLoose(header, "ip", "ip주소", "아이피"))
            return Field.Address;
        // "IP(사설)" · "IP 공인" 처럼 IP 가 앞에 오는 형태
        if (n.StartsWith("ip", StringComparison.Ordinal) && (n.Contains("사설") || n.Contains("공인") || n.Contains("내부") || n.Contains("외부")
            || n.EndsWith("private", StringComparison.Ordinal) || n.EndsWith("public", StringComparison.Ordinal)))
            return Field.Address;
        if (SuffixWithQualifiers(n, "port", "포트") || SuffixLoose(header, "port", "포트") || PrefixWithQualifiers(n, "port", "포트")) return Field.Port;
        if (SuffixWithQualifiers(n, "username", "계정", "계정명") || SuffixLoose(header, "username", "계정", "계정명")) return Field.User;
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

    /// <summary>첫 행이 머리글이면 열 매핑을 돌려준다. 알려진 열 이름이 하나 이상이고 IP · 포트 같은 값이 없어야 머리글로 본다</summary>
    private static Dictionary<Field, List<int>>? TryHeader(List<string> row)
    {
        var map = new Dictionary<Field, List<int>>();
        for (int i = 0; i < row.Count; i++)
        {
            var c = Narrow(row[i]).Trim();
            if (c.Length == 0) continue;
            if (IsIpLiteral(SplitAddress(c).Host) || ParsePort(c) != null) return null;
            if (MapHeader(c) is { } f)
            {
                if (!map.TryGetValue(f, out var list)) map[f] = list = new List<int>();
                list.Add(i);
            }
        }
        return map.Count > 0 ? map : null;
    }

    // ───────── 행 → 서버 ─────────

    private static ImportedHost? FromHeader(List<string> cells, Dictionary<Field, List<int>> map, bool noAddressColumn, ref bool portBad, ref bool hadPassword)
    {
        string? Get(Field f) => Cell(cells, map, f);

        var name = Get(Field.Name);
        var address = Get(Field.Address);
        if (noAddressColumn && name != null && LooksLikeAddress(name)) address = name;

        return Build(name, address, Get(Field.Port), Get(Field.Protocol), Get(Field.Group), Get(Field.User),
                     Get(Field.Os), Get(Field.Note), Get(Field.Jump), ref portBad, ref hadPassword);
    }

    /// <summary>열 값. 같은 종류 열이 여러 개면 (예: 사설 IP · 공인 IP) 앞에서부터 처음 값이 있는 칸. 비밀번호 열은 읽지 않는다</summary>
    private static string? Cell(List<string> cells, Dictionary<Field, List<int>> map, Field f)
    {
        if (f == Field.Password || !map.TryGetValue(f, out var idx)) return null;
        foreach (var i in idx)
        {
            if (i >= cells.Count) break;
            if (cells[i].Length > 0) return cells[i];
        }
        return null;
    }

    /// <summary>머리글 없는 행: IP → 호스트명 순으로 주소를 고르고, 1~65535 정수 → 포트, ssh/rdp → 프로토콜, OS 이름 → OS, 남은 첫 글자 칸 → 이름</summary>
    private static ImportedHost? FromCells(List<string> cells, ref bool hadPassword)
    {
        int addrIdx = cells.FindIndex(c => c.Length > 0 && !c.Any(char.IsWhiteSpace) && IsIpLiteral(SplitAddress(c).Host));
        if (addrIdx < 0) addrIdx = cells.FindIndex(c => c.Length > 0 && LooksLikeAddress(c));
        if (addrIdx < 0) return null;

        string? port = null, proto = null, os = null, name = null;
        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            if (i == addrIdx || c.Length == 0) continue;
            if (port == null && ParsePort(c) != null) { port = c; continue; }
            if (proto == null && IsProtocolWord(c)) { proto = c; continue; }
            if (os == null && OsWordRx.IsMatch(c)) { os = c; continue; }
            // 이름: 주소 앞 칸을 먼저 쓴다. 주소 뒤 칸은 비밀번호처럼 보이면 쓰지 않는다 —
            // "IP · 비밀번호" 처럼 이름 열이 없는 표에서 비밀번호가 호스트 이름으로 저장 · 표시되지 않게
            if (name == null && ParsePort(c) == null && (i < addrIdx || !LooksLikeSecret(c))) name = c;
            // 나머지 칸은 버린다 (머리글이 없으면 비밀번호 칸인지 알 수 없으므로 메모에도 넣지 않는다)
        }
        bool ignored = false;
        return Build(name, cells[addrIdx], port, proto, null, null, os, null, null, ref ignored, ref hadPassword);
    }

    /// <summary>
    /// 머리글 없는 칸이 비밀번호로 보이는가: 글자 · 숫자 · 공백 · '-' '_' '.' 밖의 기호가 있거나,
    /// 공백 없이 대문자 · 소문자 · 숫자가 모두 섞였으면 (web01 · WEB-01 · 웹서버 1 은 이름, P@ss · Passw0rd 는 비밀번호)
    /// </summary>
    internal static bool LooksLikeSecret(string c)
    {
        if (c.Any(ch => !char.IsLetterOrDigit(ch) && !char.IsWhiteSpace(ch) && ch is not ('-' or '_' or '.'))) return true;
        return !c.Any(char.IsWhiteSpace) && c.Any(char.IsUpper) && c.Any(char.IsLower) && c.Any(char.IsDigit);
    }

    private static ImportedHost? Build(string? name, string? addressRaw, string? portRaw, string? protoRaw, string? group,
                                       string? user, string? os, string? note, string? jump, ref bool portBad, ref bool hadPassword)
    {
        if (string.IsNullOrWhiteSpace(addressRaw)) return null;
        // "10. 0. 0. 1" · "10.0.0.1 (VIP)" 처럼 IP 에 공백·설명이 섞인 칸: 공백을 빼서 IP 가 되면 그것, 아니면 첫 토큰이 IP 면 그것
        if (addressRaw.Any(char.IsWhiteSpace))
        {
            static bool MergesAsciiAlnum(string s)
            {
                var t = s.Trim();
                bool prevAlnum = false, sawWs = false;
                foreach (var ch in t)
                {
                    if (char.IsWhiteSpace(ch)) { sawWs = true; continue; }
                    bool alnum = char.IsAsciiLetterOrDigit(ch);
                    if (sawWs && prevAlnum && alnum) return true;
                    prevAlnum = alnum;
                    sawWs = false;
                }
                return false;
            }
            var squeezed = new string(addressRaw.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
            var firstToken = addressRaw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            var squeezedHost = SplitAddress(squeezed).Host;
            var firstHost = SplitAddress(firstToken).Host;
            if (!MergesAsciiAlnum(addressRaw) && IsIpLiteral(squeezedHost) &&
                (!IsIpLiteral(firstHost) || squeezedHost.Equals(firstHost, StringComparison.OrdinalIgnoreCase)))
                addressRaw = squeezed;
            else if (IsIpLiteral(firstHost))
                addressRaw = firstToken;
        }
        var addr = SplitAddress(addressRaw, out var pwInAddr);
        if (pwInAddr) hadPassword = true;
        if (addr.Host.Length == 0) return null;

        int? port = null;
        if (!string.IsNullOrWhiteSpace(portRaw))
        {
            port = ParsePort(portRaw);
            if (port == null) portBad = true;
        }
        port ??= addr.Port;

        os = OneLine(CapMeta(os));
        Protocol? proto = ParseProtocol(protoRaw) ?? addr.Scheme ?? InferProtocol(port, os);

        var display = OneLine(CapMeta(name));
        return new ImportedHost
        {
            Name = string.IsNullOrEmpty(display) ? CapMeta(addr.Host)! : display,
            Address = addr.Host,
            Port = port,
            Protocol = proto,
            Group = CapMeta(NormalizeGroup(CapMeta(group))),
            Username = OneLine(CapMeta(user)) ?? OneLine(CapMeta(addr.User)),
            Os = os,
            Note = OneLine(CapMeta(note)),
            JumpHost = OneLine(CapMeta(jump)),
        };
    }
}
