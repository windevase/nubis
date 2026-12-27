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
        // 다른 지점의 배스천일 수 있으면(공인 IP 가 다름 · 이름이 다르고 한쪽만 공인 IP 를 앎) 그 호스트를 거치는 목록의 서버와 같다고 보지 않는다 (그 서버의 이름 · 사용자를 바꾸지 않게)
        if (FindListed(h, index, d) is { } listed && !IsOtherJumpSite(h, listed) && !IsMaybeOtherBastion(h, listed)) return listed.Id.ToString("N");
        return "new:" + Key(Protocol.Ssh, address, h.Port ?? addrPort ?? d.SshPort) + "|" + SiteOf(h).Ip;
    }

    /// <summary>한 줄의 점프 서버 식별값. Seen = 앞 줄과 같은 서버인지(중복) 볼 값, Match = 목록의 호스트와 짝지을 때 쓸 값 (null = 구별하지 않음)</summary>
    private readonly record struct JumpIds(string? Seen, string? Match);

    /// <summary>
    /// 줄의 점프 서버 식별값을 정하는 단 한 곳 (Plan 과 Apply 가 같이 쓴다). 사설 IP 가 같은 배스천 가운데 어느 것인지 모르는 점프 서버(twins)는 짝짓기에 쓰지 않지만,
    /// 중복 판정에서까지 "적지 않음" 으로 보면 다른 배스천을 적은 앞 줄과 중복이 되어 고를 수도 없다 — 목록의 배스천이면 "어느 것인지 모름" 이라는 따로인 값을 쓴다 (표의 줄이면 앞 줄도 같은 줄을 고른다).
    /// 자기 자신을 적은 줄(own)은 아무것도 거치지 않는다고 적은 줄이다 — 점프 서버를 거치는 앞 줄과는 다른 서버이고, 점프 서버를 거치는 목록의 호스트와는 이름이 같을 때만 맞춘다
    /// </summary>
    private static JumpIds JumpIdsOf(object? target, bool twins, bool own, ExistingIndex index, ImportDefaults d)
    {
        if (own) return new("own", "own");
        if (JumpId(target, index, d) is not { } id) return default;
        return !twins ? new(id, id) : new(target is HostEntry ? "?" + id : id, null);
    }

    /// <summary>
    /// 점프 서버 칸의 IP(·포트)가 이 SSH 줄 자신의 것인가 — 주소가 같은 다른 줄을 점프 서버로 고르지 않게 찾기 전에 본다. 포트를 적지 않았으면 기본 포트를 적은 것이다.
    /// 함께 적힌 공인 IP 는 배스천의 것(NAT)일 수 있어 보지 않는다
    /// </summary>
    private static bool IsOwnJump(ImportedHost h, string spec, ImportDefaults d)
    {
        var (host, port) = ParseJumpSpec(spec);
        if (InferProtocol(h) != Protocol.Ssh || !IsIpLiteral(host)) return false;
        var (address, addrPort) = SplitHostPort(h.Address);
        var own = h.Port ?? addrPort ?? d.SshPort;
        return (port == null ? own == d.SshPort || own == 22 : own == port) && new[] { address, h.PrivateIp }.Any(a => IpKey(a) == IpKey(host));
    }

    /// <summary>새로 추가될 점프 서버의 식별값에서 공인 IP 를 뺀다 (JumpId 의 "new:주소 키|공인 IP")</summary>
    private static string? WithoutSite(string? jumpId) =>
        jumpId?.StartsWith("new:", StringComparison.Ordinal) == true ? jumpId[..jumpId.LastIndexOf('|')] : jumpId;

    /// <summary>점프 서버가 될 표의 줄과 같은 서버로 볼 목록의 호스트 (없으면 null = 새로 추가될 서버)</summary>
    private static HostEntry? FindListed(ImportedHost h, ExistingIndex index, ImportDefaults d)
    {
        var (address, addrPort) = SplitHostPort(h.Address);
        return index.Find(Protocol.Ssh, address, h.Port ?? addrPort ?? d.SshPort, SiteOf(h), CleanText(h.Name));
    }

    /// <summary>
    /// 점프 서버가 될 표의 줄(jump)이 목록의 호스트와 맞았지만 둘의 공인 IP 가 다른가. 공인 IP 가 바뀐 같은 서버인지 사설 IP · 이름이 겹치는 다른 지점의
    /// 배스천인지 알 수 없다 — 그대로 연결하면 다른 지점의 서버에 로그인할 수 있으므로 점프 서버를 비운다
    /// </summary>
    private static bool IsOtherJumpSite(ImportedHost jump, HostEntry? listed) =>
        listed != null && KnownSite(jump).Ip is { Length: > 0 } ip && KnownSite(listed).Ip is { Length: > 0 } own
        && own != ip && !Addresses(listed).Any(a => IpKey(a) == ip);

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

    private static bool CanResolveJump(string spec, HashSet<string> names, JumpAddressSet addrs)
    {
        if (names.Contains(spec.Trim())) return true;
        var (host, port) = ParseJumpSpec(spec);
        return host.Length > 0 && (names.Contains(host) || addrs.Contains(host, port));
    }
}
