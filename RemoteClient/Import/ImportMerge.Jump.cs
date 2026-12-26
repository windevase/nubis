using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;

namespace Nubis;

/// <summary>ImportMerge: 점프 서버 표기 해석 · 비밀번호 제거 · 미리보기용 대상 찾기</summary>
public static partial class ImportMerge
{
    /// <summary>
    /// 점프 서버 표기에서 비밀번호를 뗀다: "ssh://ops:pw@bastion:22" → "ops@bastion:22" (여러 단계 "a,b" 는 단계마다).
    /// 이 값은 미리보기 · 승인 창 · 감사 로그에 그대로 나오므로 모든 파서가 ImportedHost.JumpHost 에 넣기 전에 거친다
    /// </summary>
    public static string CleanJumpSpec(string spec, out bool hadPassword)
    {
        hadPassword = false;
        var s = spec.Trim();
        if (!s.Contains('@') && !s.Contains("://", StringComparison.Ordinal)) return s;
        var parts = s.Split(',');
        var hops = new List<string>();
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            // 비밀번호 안의 쉼표("ops:a,b@host")에서 끊긴 조각이면 다시 잇는다
            if (EndsInsidePassword(part))
            {
                int close = Array.FindIndex(parts, i + 1, p => p.Contains('@'));
                if (close > i) { part = string.Join(",", parts, i, close - i + 1); i = close; }
            }
            hops.Add(CleanHop(part, ref hadPassword));
        }
        return string.Join(",", hops);
    }

    private static string StripScheme(string s) =>
        s.IndexOf("://", StringComparison.Ordinal) is var sep && sep > 0 ? s[(sep + 3)..] : s;

    private static bool EndsInsidePassword(string part)
    {
        var s = StripScheme(part.Trim());
        int colon = s.IndexOf(':');
        return colon > 0 && !s.Contains('@') && !IPAddress.TryParse(s, out _)
            && !ushort.TryParse(s[(colon + 1)..].TrimEnd('/'), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static string CleanHop(string hop, ref bool hadPassword)
    {
        var raw = hop.Trim();
        var s = StripScheme(raw);
        int at = s.LastIndexOf('@');
        var user = at >= 0 ? s[..at] : "";
        var host = s[(at + 1)..];
        if (s.Length != raw.Length && host.IndexOfAny(new[] { '/', '?', '#' }) is var cut && cut >= 0) host = host[..cut];
        if (user.IndexOf(':') is var colon && colon >= 0)
        {
            hadPassword = true;
            user = user[..colon];
        }
        user = user.Trim();
        return user.Length > 0 ? user + "@" + host.Trim() : host.Trim();
    }

    /// <summary>
    /// 점프 서버 식별값 — 주소 · 포트가 같아도 서로 다른 점프 서버를 거치면 다른 서버로 본다 (사이트마다 겹치는 사설 IP).
    /// 목록에 이미 있는 서버면 그 Id, 새로 추가될 서버면 주소 키. 점프 서버를 찾지 못했으면 null (= 구별하지 않음)
    /// </summary>
    private static string? JumpId(object? target, ExistingIndex index, ImportDefaults d)
    {
        if (target is HostEntry e) return e.Id.ToString("N");
        if (target is not ImportedHost h) return null;
        var (address, addrPort) = SplitHostPort(h.Address);
        var port = h.Port ?? addrPort ?? d.SshPort;
        var site = SiteOf(h);
        return index.Find(Protocol.Ssh, address, port, site, CleanText(h.Name))?.Id.ToString("N") ?? "new:" + Key(Protocol.Ssh, address, port) + "|" + site;
    }

    /// <summary>미리보기 · 승인 창에 보일 점프 서버 "이름 (주소:포트)" — 이름만으로는 어떤 서버를 거치는지 알 수 없다</summary>
    private static string JumpLabel(object target, ImportDefaults d)
    {
        string name, address;
        int port;
        if (target is HostEntry e) (name, address, port) = (e.DisplayName, e.EffectiveAddress, e.Port);
        else
        {
            var h = (ImportedHost)target;
            (address, var addrPort) = SplitHostPort(h.Address);
            port = h.Port ?? addrPort ?? d.SshPort;
            name = CleanText(h.Name).Trim();
        }
        var at = port == 22 ? address : address.Contains(':') ? $"[{address}]:{port}" : $"{address}:{port}";
        return name.Length == 0 || name.Equals(address, StringComparison.OrdinalIgnoreCase) ? at : $"{name} ({at})";
    }

    /// <summary>
    /// 점프 서버 표기 → (주소, 포트). "user@host:port" · "[v6]:port" · "host". 여러 단계("a,b")면 대상 바로 앞(마지막) 단계.
    /// </summary>
    public static (string Host, int? Port) ParseJumpSpec(string spec)
    {
        var s = spec.Trim();
        var comma = s.LastIndexOf(',');
        if (comma >= 0) s = s[(comma + 1)..].Trim();
        var at = s.LastIndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close > 0)
            {
                var host6 = s[1..close];
                return s.Length > close + 2 && s[close + 1] == ':' && int.TryParse(s[(close + 2)..], out var p6) ? (host6, p6) : (host6, null);
            }
        }
        var colon = s.IndexOf(':');
        if (colon > 0 && colon == s.LastIndexOf(':') && int.TryParse(s[(colon + 1)..], out var port))
            return (s[..colon], port);
        return (s, null);
    }

    /// <summary>점프 서버로 쓸 호스트(가져온 ImportedHost · 기존 HostEntry)를 찾는다 — 미리보기 안내용. 못 찾으면 null</summary>
    private static object? ResolveJumpTarget(string spec, Dictionary<string, ImportedHost> imported, ref SshLookup? existingSsh, IReadOnlyList<HostEntry> existing, IReadOnlySet<string> sharedIps)
    {
        spec = spec.Trim();
        ImportedHost? t = null;
        if (!imported.TryGetValue("n:" + spec, out t))
        {
            var (host, port) = ParseJumpSpec(spec);
            if (host.Length > 0 && !imported.TryGetValue("n:" + host, out t))
            {
                var key = port == null ? "a:" + host : "a:" + host + "|" + port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                imported.TryGetValue(key, out t);
            }
        }
        if (t != null) return t;
        existingSsh ??= new SshLookup(existing, sharedIps);
        return ResolveJump(spec, existingSsh);
    }

    private static bool CanResolveJump(string spec, HashSet<string> names, JumpAddressSet addrs)
    {
        if (names.Contains(spec.Trim())) return true;
        var (host, port) = ParseJumpSpec(spec);
        return host.Length > 0 && (names.Contains(host) || addrs.Contains(host, port));
    }
}
