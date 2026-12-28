using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>표 가져오기: 칸 값 해석 — 주소 · 포트 · 프로토콜 · OS · 그룹 (TableImport 의 일부)</summary>
public static partial class TableImport
{
    // ───────── 값 해석 ─────────

    /// <summary>"[scheme://][user[:pass]@]host[:port][/path]" 분해. IPv6 는 [::1]:22 처럼 대괄호일 때만 포트를 뗀다. 비밀번호는 버리고 hadPassword 로 알린다</summary>
    private static (string Host, int? Port, string? User, Protocol? Scheme) SplitAddress(string raw) =>
        SplitAddress(raw, out _);

    private static (string Host, int? Port, string? User, Protocol? Scheme) SplitAddress(string raw, out bool hadPassword)
    {
        hadPassword = false;
        var s = raw.Trim();
        Protocol? scheme = null;
        int sep = s.IndexOf("://", StringComparison.Ordinal);
        if (sep > 0)
        {
            scheme = s[..sep].Trim().ToLowerInvariant() switch
            {
                "ssh" or "sftp" => Nubis.Protocol.Ssh,
                "rdp" => Nubis.Protocol.Rdp,
                _ => null,
            };
            s = s[(sep + 3)..];
        }

        int cut = s.IndexOfAny(new[] { '/', '?', '#' });
        if (cut >= 0)
        {
            int lastAt = s.LastIndexOf('@');
            bool preservePasswordCut = false;
            if (lastAt > cut)
            {
                var prefix = s[..cut];
                int bAt = prefix.IndexOf('@');
                if (bAt >= 0)
                {
                    preservePasswordCut = prefix[..bAt].Contains(':');
                }
                else if (!prefix.StartsWith('[') && !IsIpLiteral(prefix))
                {
                    int colon = prefix.IndexOf(':');
                    if (colon >= 0)
                        preservePasswordCut = s[cut] != '/' || ParsePort(prefix[(colon + 1)..]) == null;
                }
            }
            if (!preservePasswordCut)
                s = s[..cut];
        }

        string? user = null;
        int at = s.LastIndexOf('@');
        if (at >= 0)
        {
            var u = s[..at].Trim();
            int userColon = u.IndexOf(':');
            if (userColon >= 0)
            {
                hadPassword = true;
                u = u[..userColon].Trim();
            }
            user = u.Length > 0 ? u : null;
            s = s[(at + 1)..].Trim();
        }

        int hostCut = s.IndexOfAny(new[] { '/', '?', '#' });
        if (hostCut >= 0) s = s[..hostCut];

        int? port = null;
        if (s.StartsWith('['))
        {
            int close = s.IndexOf(']');
            if (close > 0)
            {
                var rest = s[(close + 1)..].Trim();
                if (rest.StartsWith(':')) port = ParsePort(rest[1..]);
                s = s[1..close];
            }
        }
        else if (s.Count(ch => ch == ':') == 1)
        {
            int colon = s.IndexOf(':');
            var p = ParsePort(s[(colon + 1)..]);
            if (p != null)
            {
                port = p;
                s = s[..colon];
            }
        }
        return (s.Trim(), port, user, scheme);
    }

    /// <summary>
    /// 주소 칸에서 주소 부분만: "10. 0. 0. 1"(공백 섞임) · "10.0.0.1 (VIP)" · "10.0.0.1 22"(포트) · "10.0.0.1, 10.0.1.1"(여러 IP — 첫 IPv4).
    /// 첫 낱말이 이미 IP 면 뒤를 붙이지 않는다 — 붙이면 "10.0.0.1 22" 가 다른 서버 10.0.0.122 가 된다
    /// </summary>
    private static string AddressToken(string raw, out int? port)
    {
        port = null;
        var s = raw.Trim();
        // user:pass@ 가 있으면 비밀번호 안의 쉼표 · 공백에서 끊지 않는다 (비밀번호 일부가 사용자명이 되지 않게)
        var hasUser = s.Contains('@') || s.Contains("://", StringComparison.Ordinal);
        if (!hasUser && s.IndexOfAny(TokenSeparators) >= 0)
        {
            var tokens = s.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
            int hit = -1, hit6 = -1;
            for (int i = 0; i < tokens.Length && hit < 0; i++)
            {
                if (!MayHoldIp(tokens[i]) || SplitAddress(tokens[i]).Host is not { } h || !IsIpLiteral(h)) continue;
                if (!h.Contains(':')) hit = i;
                else if (hit6 < 0) hit6 = i;
            }
            if (hit < 0) hit = hit6;
            if (hit >= 0)
            {
                if (hit + 1 < tokens.Length) port = ParsePort(tokens[hit + 1].TrimStart(':'));
                return tokens[hit];
            }
        }
        if (!s.Any(char.IsWhiteSpace)) return raw;
        var squeezed = new string(s.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        if (IsIpLiteral(SplitAddress(squeezed).Host)) return squeezed;
        var first = s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        return IsIpLiteral(SplitAddress(first).Host) ? first : raw;
    }

    private static readonly char[] TokenSeparators = { ' ', '\t', '\r', '\n', '\u00a0', ',', ';', '|', '(', ')' };

    /// <summary>1~65535. 엑셀 숫자 서식의 천 단위 쉼표("3,389")도 받는다 (쉼표 자리가 맞을 때만)</summary>
    private static int? ParsePort(string s)
    {
        s = s.Trim();
        if (s.Length is 5 or 6 && s[^4] == ',' && s.Count(ch => ch == ',') == 1) s = s.Remove(s.Length - 4, 1);
        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535 ? p : null;
    }

    /// <summary>전각 영숫자·기호(１０．０．０．１, ：)와 전각 공백을 반각으로. 한글 등 다른 글자는 그대로</summary>
    private static string Narrow(string s)
    {
        StringBuilder? sb = null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            char n = c is >= '！' and <= '～' ? (char)(c - 0xFEE0) : c == '　' ? ' ' : c;
            if (n != c)
            {
                sb ??= new StringBuilder(s, 0, i, s.Length);
                sb.Append(n);
            }
            else sb?.Append(c);
        }
        return sb?.ToString() ?? s;
    }

    private static bool IsIpLiteral(string host)
    {
        if (host.Length == 0) return false;
        if (Ipv4.IsMatch(host))
            return host.Split('.').All(o => int.TryParse(o, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v <= 255);
        return host.Contains(':') && IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
    }

    /// <summary>주소처럼 보이는 칸: IP, 점이 있는 호스트명, localhost, 또는 user@ · :포트 · scheme:// 가 붙은 형태</summary>
    private static bool LooksLikeAddress(string cell)
    {
        var c = cell.Trim();
        // 주소에는 '.' ':' '@' 중 하나가 있다 — 나머지 칸은 분해 · 정규식 없이 거른다
        if (c.IndexOfAny(AddressMarks) < 0) return c.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (c.Any(char.IsWhiteSpace)) return false;
        var a = SplitAddress(c);
        if (a.Host.Length == 0 || a.Host.Any(char.IsWhiteSpace)) return false;
        if (IsIpLiteral(a.Host) || HostnameRx.IsMatch(a.Host) || a.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        // 점 없는 이름이라도 user@ · :포트 · ssh:// 처럼 접속 주소 형태가 분명하면 주소로 본다
        return (a.User != null || a.Port != null || a.Scheme != null) && Regex.IsMatch(a.Host, @"^[A-Za-z0-9_][A-Za-z0-9_.-]*$");
    }

    private static readonly char[] AddressMarks = { '.', ':', '@' };

    private static bool IsProtocolWord(string s) =>
        s.Trim().ToLowerInvariant() is "ssh" or "rdp" or "sftp";

    /// <summary>프로토콜 열 값: ssh/rdp 또는 windows/linux 같은 종류 이름</summary>
    private static Protocol? ParseProtocol(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var v = s.Trim().ToLowerInvariant();
        if (v.Contains("rdp") || ImportMerge.IsWindowsOs(v) || v.Contains("원격 데스크톱") || v.Contains("원격데스크톱"))
            return Nubis.Protocol.Rdp;
        if (v.Contains("ssh") || v == "sftp" || v == "리눅스" || IsLinuxOs(v)) return Nubis.Protocol.Ssh;
        return null;
    }

    /// <summary>프로토콜 정보가 없을 때: 포트 3389/33890 → RDP, 22 → SSH, 그다음 OS (Windows → RDP, 리눅스 계열 → SSH)</summary>
    private static Protocol? InferProtocol(int? port, string? os)
    {
        if (port is 3389 or 33890) return Nubis.Protocol.Rdp;
        if (port == 22) return Nubis.Protocol.Ssh;
        if (string.IsNullOrWhiteSpace(os)) return null;
        var v = os.ToLowerInvariant();
        if (ImportMerge.IsWindowsOs(v)) return Nubis.Protocol.Rdp;
        if (IsLinuxOs(v) || v.Contains("리눅스")) return Nubis.Protocol.Ssh;
        return null;
    }

    private static bool IsLinuxOs(string lower) => LinuxWords.Any(w => lower.Contains(w, StringComparison.Ordinal));

    /// <summary>그룹 여러 단계 (a/b, a\b) → "a / b"</summary>
    private static string? NormalizeGroup(string? g)
    {
        if (string.IsNullOrWhiteSpace(g)) return null;
        var parts = g.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                     .Select(p => OneLine(p))
                     .Where(p => !string.IsNullOrEmpty(p))
                     .ToList();
        return parts.Count == 0 ? null : string.Join(" / ", parts);
    }

    /// <summary>칸 안 줄바꿈 · 연속 공백을 한 칸으로. 빈 값은 null</summary>
    private static string? OneLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return Regex.Replace(s.Trim(), @"\s+", " ");
    }

    /// <summary>행 번호 목록을 "3-5, 8, 10" 처럼 줄인다 (너무 길면 앞 20구간 + …)</summary>
    internal static string FormatRows(IReadOnlyList<int> rows)
    {
        var sorted = rows.Distinct().OrderBy(x => x).ToList();
        var parts = new List<string>();
        for (int i = 0; i < sorted.Count;)
        {
            int j = i;
            while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
            parts.Add(j == i ? sorted[i].ToString(CultureInfo.InvariantCulture)
                             : sorted[i].ToString(CultureInfo.InvariantCulture) + "-" + sorted[j].ToString(CultureInfo.InvariantCulture));
            i = j + 1;
        }
        const int max = 20;
        return parts.Count <= max ? string.Join(", ", parts) : string.Join(", ", parts.Take(max)) + ", …";
    }
}
