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
        /// <summary>known_hosts 가 존재하거나 링크·잠금·크기 초과 등으로 읽을 수 없음 (자동 신뢰 금지)</summary>
        Unreadable,
    }

    internal const int MaxFileBytes = 16 * 1024 * 1024;

    /// <summary>known_hosts 위치 (null 이면 %USERPROFILE%\.ssh\known_hosts). 테스트가 바꾼다</summary>
    public static string? FilePath { get; set; }

    /// <summary>
    /// known_hosts 파일을 단일 핸들(FileShare.ReadWrite | FileShare.Delete)로 최대 MaxFileBytes 까지 읽는다.
    /// 파일이 없으면 (true, null), 링크/잠금/권한/크기 초과 등으로 읽지 못하면 (false, null).
    /// </summary>
    private static bool TryReadKnownHostsLines(string path, out List<string>? lines)
    {
        lines = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            var trimmed = path.Trim();
            if (McpHelpers.IsDevicePathPrefix(trimmed) || McpImport.IsUncLike(trimmed))
                return false;
            var fullPath = Path.GetFullPath(trimmed);
            if (McpHelpers.IsDevicePathPrefix(fullPath) || McpImport.IsUncLike(fullPath))
                return false;
            if (!McpHelpers.VerifyNoLinkSegments(fullPath, requireExistingLeaf: false))
                return false;
            var extPath = McpHelpers.ToExtendedPathForWin32(fullPath);
            using var fs = new FileStream(extPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if ((File.GetAttributes(fs.SafeFileHandle) & FileAttributes.Directory) != 0)
                return false;
            var finalPath = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
            if (string.IsNullOrEmpty(finalPath) || McpHelpers.IsDevicePathPrefix(finalPath) || McpImport.IsUncLike(finalPath))
                return false;
            if (!McpHelpers.VerifyNoLinkSegments(fullPath, requireExistingLeaf: true))
                return false;
            var normFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(finalPath));
            var normFull = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(fullPath));
            var parent = Path.GetDirectoryName(normFull);
            var leaf = Path.GetFileName(normFull);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(leaf))
                return false;
            var resolvedParent = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(McpHelpers.FinalPath(parent)));
            var expectedFinal = Path.Combine(resolvedParent, leaf);
            if (!string.Equals(normFinal, expectedFinal, StringComparison.OrdinalIgnoreCase))
                return false;
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            long total = 0;
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                total += n;
                if (total > MaxFileBytes)
                    return false;
                ms.Write(buf, 0, n);
            }
            ms.Position = 0;
            var result = new List<string>();
            using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
                result.Add(line);
            lines = result;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            try
            {
                var fullPath = Path.GetFullPath(path.Trim());
                return McpHelpers.VerifyNoLinkSegments(fullPath, requireExistingLeaf: false);
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public static Verdict Check(string host, int port, byte[] keyBlob)
    {
        var path = FilePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
        if (!TryReadKnownHostsLines(path, out var lines)) return Verdict.Unreadable;
        if (lines == null) return Verdict.Unknown;
        return Check(lines, host, port, keyBlob);
    }

    internal static Verdict Check(HostEntry h, byte[] keyBlob, IEnumerable<string?>? originalAddresses = null)
    {
        var path = FilePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
        if (!TryReadKnownHostsLines(path, out var lines)) return Verdict.Unreadable;
        if (lines == null) return Verdict.Unknown;
        return Check(lines, h, keyBlob, originalAddresses);
    }

    internal static Verdict Check(IReadOnlyCollection<string> lines, HostEntry h, byte[] keyBlob, IEnumerable<string?>? originalAddresses = null)
    {
        var self = Check(lines, h.Address, h.Port, keyBlob);
        if (self == Verdict.Revoked) return Verdict.Revoked;

        var selfCanon = SshAuth.CanonicalHost(h.Address);
        var seen = new HashSet<(string RawLower, string Canon)> { ((h.Address ?? "").Trim().ToLowerInvariant(), selfCanon) };
        var siblings = new List<(string Raw, string Canon)>();
        var candidates = new List<string?> { h.OriginalAddress, h.PrivateIp, h.PublicIp };
        if (originalAddresses != null) candidates.AddRange(originalAddresses);
        foreach (var a in candidates)
        {
            if (string.IsNullOrWhiteSpace(a)) continue;
            var raw = a.Trim();
            var canon = SshAuth.CanonicalHost(raw);
            if (canon.Length == 0 || !seen.Add((raw.ToLowerInvariant(), canon))) continue;
            siblings.Add((raw, canon));
        }

        var bestSibling = Verdict.Unknown;
        foreach (var s in siblings)
        {
            var v = Check(lines, s.Raw, h.Port, keyBlob);
            if (v == Verdict.Revoked) return Verdict.Revoked;
            var stored = KnownHostStore.Get($"{s.Canon}:{h.Port}");
            if (stored != null && stored != KnownHostStore.UnavailableMark &&
                (!KnownHostStore.IsRejected(stored) || v == Verdict.Match))
                continue;
            if (SiblingRank(v) > SiblingRank(bestSibling)) bestSibling = v;
        }

        return self != Verdict.Unknown ? self : bestSibling;
    }

    private static int SiblingRank(Verdict v) => v switch
    {
        Verdict.Mismatch => 3,
        Verdict.Match => 2,
        Verdict.OtherType => 1,
        _ => 0,
    };

    public static Verdict Check(IEnumerable<string> lines, string host, int port, byte[] keyBlob)
    {
        var t = (host ?? "").Trim();
        var rawHost = t.Length >= 2 && t[0] == '[' && t[^1] == ']' && !t[1..^1].Contains('[') && !t[1..^1].Contains(']')
            ? t[1..^1].Trim() : t;
        var token = port == 22 ? rawHost : $"[{rawHost}]:{port}";
        var type = BlobType(keyBlob);
        // 순서와 상관없이 전체를 본다 — 같은 키의 일반 줄이 @revoked 줄보다 앞에 있어도 폐기가 우선 (Revoked > Match > Mismatch > OtherType > Unknown)
        bool sawOther = false, sawMatch = false, sawOtherType = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = Regex.Split(line, @"\s+");
            var marker = parts[0].StartsWith('@') ? parts[0] : null;
            var f = marker == null ? parts : parts.Skip(1).ToArray();
            if (f.Length < 3 || marker is not (null or "@revoked") || f[0].StartsWith('@')) continue;
            if (!HostsMatch(f[0], token)) continue;
            byte[] blob;
            try { blob = Convert.FromBase64String(f[2]); }
            catch (FormatException) { continue; }
            if (BlobType(blob) != type) { if (marker != "@revoked") sawOtherType = true; continue; }   // 다른 형식의 키 (ed25519 와 rsa 등) — 알고리즘 교체 의심
            var same = blob.AsSpan().SequenceEqual(keyBlob);
            if (marker == "@revoked") { if (same) return Verdict.Revoked; continue; }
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
        try { return Regex.IsMatch(canonToken, rx, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100)); }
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
