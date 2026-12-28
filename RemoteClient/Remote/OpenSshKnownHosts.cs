using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// OpenSSH 의 ~/.ssh/known_hosts 를 읽기 전용으로 참고한다 — ssh 로 이미 신뢰한 서버를 Nubis 가 처음 본다고 묻지 않게,
/// 그리고 ssh 가 알던 키와 다르면 바뀐 키처럼 경고하게. 파일은 절대 고치지 않는다.
/// 형식: "호스트[,호스트...] 키형식 base64 [설명]", 호스트는 이름 · [이름]:포트 · 해시(|1|salt|hash) · 와일드카드(* ?) · 부정(!).
/// @revoked 표시가 붙은 키는 폐기된 키, @cert-authority 줄은 쓰지 않는다.
/// </summary>
public static class OpenSshKnownHosts
{
    public enum Verdict
    {
        /// <summary>이 호스트의 같은 형식 키가 없음</summary>
        Unknown,
        /// <summary>같은 키가 있음 (신뢰)</summary>
        Match,
        /// <summary>같은 형식의 다른 키만 있음 (키가 바뀜)</summary>
        Mismatch,
        /// <summary>같은 호스트에 다른 형식의 키만 있음 (알고리즘 교체 의심)</summary>
        OtherType,
        /// <summary>@revoked 로 폐기된 키</summary>
        Revoked,
    }

    /// <summary>known_hosts 위치 (null 이면 %USERPROFILE%\.ssh\known_hosts). 테스트가 바꾼다</summary>
    public static string? FilePath { get; set; }

    public static Verdict Check(string host, int port, byte[] keyBlob)
    {
        var path = FilePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
        try
        {
            if (!File.Exists(path)) return Verdict.Unknown;
            return Check(File.ReadLines(path), host, port, keyBlob);
        }
        catch { return Verdict.Unknown; }   // 읽을 수 없으면 참고하지 않는다
    }

    /// <summary>이 호스트에 등록된 키 형식들 (폐기된 키 제외) — 이미 아는 형식을 먼저 협상하는 데 쓴다. 읽을 수 없으면 빈 목록</summary>
    public static HashSet<string> TrustedTypes(string host, int port)
    {
        var path = FilePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
        try
        {
            if (!File.Exists(path)) return [];
            return Entries(File.ReadLines(path), host, port).Where(e => !e.Revoked).Select(e => BlobType(e.Blob)).Where(t => t.Length > 0).ToHashSet();
        }
        catch { return []; }
    }

    /// <summary>이 호스트에 해당하는 줄의 키 (@cert-authority 와 형식이 잘못된 줄은 제외)</summary>
    private static IEnumerable<(bool Revoked, byte[] Blob)> Entries(IEnumerable<string> lines, string host, int port)
    {
        var t = (host ?? "").Trim();
        var rawHost = t.Length >= 2 && t[0] == '[' && t[^1] == ']' && !t[1..^1].Contains('[') && !t[1..^1].Contains(']')
            ? t[1..^1].Trim() : t;
        var token = port == 22 ? rawHost : $"[{rawHost}]:{port}";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = Regex.Split(line, @"\s+");
            var marker = parts[0].StartsWith('@') ? parts[0] : null;
            var f = marker == null ? parts : parts.Skip(1).ToArray();
            if (f.Length < 3 || marker == "@cert-authority") continue;
            if (!HostsMatch(f[0], token)) continue;
            byte[] blob;
            try { blob = Convert.FromBase64String(f[2]); }
            catch (FormatException) { continue; }
            yield return (marker == "@revoked", blob);
        }
    }

    public static Verdict Check(IEnumerable<string> lines, string host, int port, byte[] keyBlob)
    {
        var type = BlobType(keyBlob);
        // 순서와 상관없이 전체를 본다 — 같은 키의 일반 줄이 @revoked 줄보다 앞에 있어도 폐기가 우선 (Revoked > Match > Mismatch > OtherType > Unknown)
        bool sawOther = false, sawMatch = false, sawOtherType = false;
        foreach (var (revoked, blob) in Entries(lines, host, port))
        {
            if (BlobType(blob) != type) { if (!revoked) sawOtherType = true; continue; }   // 다른 형식의 키 (ed25519 와 rsa 등) — 알고리즘 교체 의심
            var same = blob.AsSpan().SequenceEqual(keyBlob);
            if (revoked) { if (same) return Verdict.Revoked; continue; }
            if (same) sawMatch = true;
            else sawOther = true;
        }
        return sawMatch ? Verdict.Match : sawOther ? Verdict.Mismatch : sawOtherType ? Verdict.OtherType : Verdict.Unknown;
    }

    /// <summary>호스트 목록(쉼표 구분)이 token 과 맞는가. 부정(!) 패턴이 맞으면 그 줄은 해당하지 않는다</summary>
    public static bool HostsMatch(string list, string token)
    {
        var matched = false;
        foreach (var p in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p.StartsWith('!')) { if (PatternMatch(p[1..], token)) return false; continue; }
            if (PatternMatch(p, token)) matched = true;
        }
        return matched;
    }

    /// <summary>호스트 또는 [호스트]:포트 토큰을 정규화 (끝 점·괄호 안팎 공백·IPv6 표기·IPv4 매핑 IPv6·기본 포트 22)</summary>
    private static string CanonicalToken(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith('['))
        {
            var idx = s.IndexOf("]:", StringComparison.Ordinal);
            if (idx > 0 && int.TryParse(s[(idx + 2)..].Trim(), out var port) && port is > 0 and <= 65535)
            {
                var inner = SshAuth.CanonicalHost(s[1..idx]);
                return port == 22 ? inner : $"[{inner}]:{port}";
            }
        }
        return SshAuth.CanonicalHost(s);
    }

    private static bool PatternMatch(string pattern, string token)
    {
        var canonToken = CanonicalToken(token);
        if (pattern.StartsWith("|1|", StringComparison.Ordinal))
        {
            // 해시된 호스트: |1|base64(salt)|base64(HMAC-SHA1(salt, 호스트))
            var s = pattern.Split('|');
            if (s.Length != 4) return false;
            try
            {
                var salt = Convert.FromBase64String(s[2]);
                var expected = Convert.FromBase64String(s[3]);
                if (HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(canonToken)).AsSpan().SequenceEqual(expected))
                    return true;
                var lowerRaw = token.Trim().ToLowerInvariant();
                if (lowerRaw != canonToken)
                    return HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(lowerRaw)).AsSpan().SequenceEqual(expected);
                return false;
            }
            catch (FormatException) { return false; }
        }
        if (pattern.IndexOfAny(['*', '?']) < 0)
            return string.Equals(CanonicalToken(pattern), canonToken, StringComparison.OrdinalIgnoreCase);
        var pat = NormalizeWildcardPattern(pattern);
        var rx = "^" + Regex.Escape(pat).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        try { return Regex.IsMatch(canonToken, rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>와일드카드 패턴의 끝 점·[...]:22 표기를 정규화한다</summary>
    private static string NormalizeWildcardPattern(string pattern)
    {
        var pat = pattern.Trim();
        if (pat.StartsWith('['))
        {
            var idx = pat.IndexOf("]:", StringComparison.Ordinal);
            if (idx > 0 && int.TryParse(pat[(idx + 2)..].Trim(), out var port) && port is > 0 and <= 65535)
            {
                var inner = pat[1..idx].Trim();
                var innerTrimmed = inner.TrimEnd('.');
                if (innerTrimmed.Length > 0) inner = innerTrimmed;
                return port == 22 ? inner : $"[{inner}]:{port}";
            }
        }
        var trimmed = pat.TrimEnd('.');
        return trimmed.Length > 0 ? trimmed : pat;
    }

    /// <summary>공개키 blob 의 첫 필드(키 형식 이름)</summary>
    private static string BlobType(byte[] blob)
    {
        try { return VaultStore.BlobType(blob); }
        catch { return ""; }
    }
}
