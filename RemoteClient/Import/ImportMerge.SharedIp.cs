using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Nubis;

/// <summary>
/// ImportMerge: 여러 서버가 함께 쓰는 공인 IP(NAT · L4) 가려내기. 이런 주소를 호스트의 PublicIp 로 저장하면 사설 IP 가 닿지 않을 때
/// 다른 서버에 로그인하고 명령을 실행하게 되고, 중복 · 일치 판정에 쓰면 다른 서버의 이름을 바꾸거나 다른 서버를 점프 서버로 고른다
/// </summary>
public static partial class ImportMerge
{
    /// <summary>한 주소를 쓰는 서버들 — 서로 다른 서버(사설 IP 로 구별)가 둘 이상인지만 기억한다</summary>
    private sealed class IpOwners
    {
        private readonly Dictionary<string, string> _first = new(StringComparer.Ordinal);
        private readonly HashSet<string> _shared = new(StringComparer.Ordinal);

        /// <summary>기억하고, 다른 서버도 쓰는 주소면 true</summary>
        public bool Add(string ip, string server)
        {
            if (!_first.TryAdd(ip, server) && _first[ip] != server) _shared.Add(ip);
            return IsShared(ip);
        }

        public bool IsShared(string ip) => _shared.Contains(ip);
        public IEnumerable<string> Shared => _shared;
    }

    /// <summary>가져온 줄의 공인 · 사설 IP 짝. Private = null 이면 주소가 하나뿐인 줄 (Public = 그 주소). PublicFirst = 공인 IP 를 접속 주소로 고른 줄</summary>
    private readonly record struct IpPair(string Public, string? Private, bool PublicFirst);

    /// <summary>비교용 주소 (소문자, IPv6 는 줄인 표기로)</summary>
    private static string IpKey(string? address)
    {
        var s = (address ?? "").Trim();
        return s.Contains(':') && IPAddress.TryParse(s, out var ip) ? ip.ToString() : s.ToLowerInvariant();
    }

    private static IpPair PairOf(ImportedHost h)
    {
        var address = IpKey(SplitHostPort(h.Address).Host);
        if (h.PrivateIp is { } pv && IsValidAddress(pv)) return new IpPair(address, IpKey(pv), true);
        if (h.PublicIp is { } pb && IsValidAddress(pb)) return new IpPair(IpKey(pb), address, false);
        return new IpPair(address, null, false);
    }

    private static string PortKey(string ip, int port) => ip + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 가져온 줄에서 여러 서버가 함께 쓰는 공인 IP 를 뺀다: 같은 공인 IP 가 사설 IP 가 다른 여러 줄에 있거나, 목록의 다른 서버가 이미 쓰는 주소.
    /// 그 줄은 사설 IP 로만 등록하고 공인 IP 는 어느 곳의 서버인지 구별할 때만 쓴다(SharedPublicIp).
    /// 공인 IP 가 접속 주소이고 적힌 포트가 그 공인 IP 에 연 외부 포트면(NAT 포트 포워딩) 그 주소 · 포트로만 등록한다 — 그 포트는 사설 IP 에 열려 있지 않다.
    /// 외부 포트인지는 열 이름이 정하고(ImportedHost.PublicPort), 열 이름으로 모르면("포트") 같은 공인 IP 의 줄들에 적힌 포트로 본다(LooksLikeNatPorts).
    /// 그 줄의 사설 IP 는 PrivateAddress 에 남긴다 (사설 IP 로 적은 점프 서버를 찾을 때 쓴다).
    /// 목록과는 그 줄의 서버만 비교한다: 이미 사설 IP · 포트(외부 포트 또는 내부 포트)로 등록된 서버와 외부 포트를 다른 서버가 쓰는 줄은 사설 IP 로 등록하고, 다른 줄의 판정은 바꾸지 않는다.
    /// Notes = 줄마다 미리보기에 보일 이유 (없으면 null), Shared = 같은 호스트인지 볼 때 쓰지 않을 공인 IP
    /// </summary>
    private static (List<ImportedHost> Hosts, string?[] Notes, IReadOnlySet<string> Shared) DropSharedPublicIps(
        IEnumerable<ImportedHost> hosts, IReadOnlyList<HostEntry> existing, ImportDefaults d)
    {
        var list = hosts.ToList();
        var notes = new string?[list.Count];
        var rowIps = new IpOwners();
        var rowPorts = new IpOwners();
        var ports = new Dictionary<string, PortUse>(StringComparer.Ordinal);   // 공인 IP → 열 이름으로 어느 쪽인지 모르는 포트들
        int? WrittenPort(ImportedHost h) => h.Port ?? SplitHostPort(h.Address).Port;
        foreach (var h in list)
        {
            var p = PairOf(h);
            if (p.Public.Length == 0) continue;
            rowIps.Add(p.Public, p.Private ?? "");
            if (h.PublicPort == false) continue;   // 서버 자신의 포트 — 공인 IP 에 연 포트와 겹치는지 볼 것이 없다
            var written = WrittenPort(h);
            // 주소가 하나뿐인 줄은 포트를 비워도 그 주소의 기본 포트를 쓴다
            var port = written ?? (p.Private != null && p.Private != p.Public ? null : InferProtocol(h) == Protocol.Rdp ? d.RdpPort : d.SshPort);
            var repeated = port != null && rowPorts.Add(PortKey(p.Public, port.Value), p.Private ?? "");
            if (h.PublicPort == true) continue;
            if (!ports.TryGetValue(p.Public, out var use)) ports[p.Public] = use = new PortUse();
            use.Unclear |= port == null || repeated;
            if (written != null) use.Written.Add((written.Value, p.Private ?? ""));
            else if (port == null) use.Blank.Add(p.Private!);
        }

        var listIps = new IpOwners();
        var dropped = new HashSet<string>(StringComparer.Ordinal);   // 앞서 가져올 때 이미 여러 서버가 쓴다고 본 공인 IP
        var users = new Dictionary<string, List<HostEntry>>(StringComparer.Ordinal);       // 주소 → 그 주소를 쓰는 목록의 호스트
        var portUsers = new Dictionary<string, List<HostEntry>>(StringComparer.Ordinal);   // 주소|포트 → 〃
        foreach (var e in existing)
        {
            var primary = IpKey(e.PrimaryAddress);
            if (e.HasPublicIp) listIps.Add(IpKey(e.PublicIp), IpKey(e.PublicIp) == primary ? "" : primary);
            else if (primary.Length > 0) listIps.Add(primary, "");
            if (SiteOf(e) is { Shared: true } site && site.Ip != primary) dropped.Add(site.Ip);
            foreach (var a in Addresses(e).Select(IpKey).Distinct())
            {
                AddTo(users, a, e);
                AddTo(portUsers, PortKey(a, e.Port), e);
            }
        }

        var shared = rowIps.Shared.Concat(listIps.Shared).ToHashSet(StringComparer.Ordinal);
        var natTables = ports.Where(x => LooksLikeNatPorts(x.Value, dropped.Contains(x.Key))).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        bool Listed(string ip, int port, Predicate<HostEntry> match) => portUsers.GetValueOrDefault(PortKey(ip, port))?.Exists(match) == true;
        // 이 줄의 서버가 목록에 이미 사설 IP · 포트로 등록돼 있는가 (공인 IP 나 이름이 달라 다른 곳의 서버로 볼 호스트는 빼고)
        bool ListedByPrivate(ImportedHost h, IpPair p) => WrittenPort(h) is { } port
            && Listed(p.Private!, port, e => IpKey(e.EffectiveAddress) == p.Private && !IsOtherSite(new Site(p.Public, true), CleanText(h.Name), h.Address, e));
        // 사설 IP|서버 자신의 포트 → 그것을 쓰는 줄들의 공인 IP (모르는 줄은 "?이름"), 사설 IP|공인 IP → 줄 수
        var innerSites = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var namedSites = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // 위 키|이름 → 그 이름으로 적은 줄들의 공인 IP
        var serverRows = new Dictionary<string, int>(StringComparer.Ordinal);
        static string UnknownSite(ImportedHost h) => "?" + CleanText(h.Name).Trim().ToLowerInvariant();
        // 이 줄을 사설 IP · 포트로 바꾸면 공인 IP 를 모르는 다른 이름의 줄과 같아지는가 — 그러면 둘 중 하나가 "앞 줄과 같음" 으로 빠진다
        bool Collides(ImportedHost h, IpPair p, int port) =>
            innerSites.GetValueOrDefault(PortKey(p.Private!, port))?.Any(s => s.StartsWith('?') && s != UnknownSite(h)) == true;
        foreach (var h in list)
        {
            var p = PairOf(h);
            if ((p.Private ?? p.Public) is not { Length: > 0 } ip) continue;
            var key = PortKey(ip, (h.PublicPort == true ? h.PrivatePort : WrittenPort(h)) ?? (InferProtocol(h) == Protocol.Rdp ? d.RdpPort : d.SshPort));
            if (!innerSites.TryGetValue(key, out var sites)) innerSites[key] = sites = new HashSet<string>(StringComparer.Ordinal);
            sites.Add(p.Private == null ? UnknownSite(h) : p.Public);
            if (p.Private != null)
            {
                if (!namedSites.TryGetValue(key + UnknownSite(h), out var named)) namedSites[key + UnknownSite(h)] = named = new HashSet<string>(StringComparer.Ordinal);
                named.Add(p.Public);
            }
            serverRows[ip + "|" + p.Public] = serverRows.GetValueOrDefault(ip + "|" + p.Public) + 1;
        }
        // 이 줄의 서버가 목록에 이미 사설 IP · 내부 포트로 등록돼 있으면 그 포트 (공인 IP · 외부 포트로도 등록돼 있으면 그 호스트가 먼저).
        // 공인 IP 가 다르면 다른 곳의 서버다. 목록의 호스트가 공인 IP 를 모르면 이름으로 보되, 표의 다른 곳에도 그 이름 · 사설 IP · 포트의 줄이 있으면 어느 곳의 서버인지 모른다.
        // 내부 포트를 모르는 줄은 이름 · 사설 IP · 공인 IP 가 모두 같은 호스트가 하나일 때만 같은 서버로 본다
        int? ListedByInner(ImportedHost h, IpPair p, bool sharedIp)
        {
            if (h.PublicPort == null || WrittenPort(h) is not { } outer || Listed(p.Public, outer, e => !IsOtherServer(e, p, h.Name))) return null;
            var name = CleanText(h.Name).Trim();
            bool SameName(HostEntry e) => name.Length > 0 && e.Label.Trim().Equals(name, StringComparison.OrdinalIgnoreCase);
            if ((h.PublicPort == true ? h.PrivatePort : outer) is not { } inner)
            {
                if (serverRows[p.Private + "|" + p.Public] > 1) return null;
                var same = users.GetValueOrDefault(p.Private!)?.Where(e => e.Protocol == InferProtocol(h) && SiteOf(e).Ip == p.Public && SameName(e)).Take(2).ToList();
                return same is { Count: 1 } && !Collides(h, p, same[0].Port) ? same[0].Port : null;
            }
            var proto = InferProtocol(h with { Port = inner });
            if (Collides(h, p, inner)) return null;
            var oneSite = !innerSites[PortKey(p.Private!, inner)].Any(s => s != p.Public && !s.StartsWith('?'));
            var oneName = namedSites[PortKey(p.Private!, inner) + UnknownSite(h)].Count == 1;
            return Listed(p.Private!, inner, e =>
            {
                if (e.Protocol != proto) return false;
                var site = SiteOf(e).Ip;
                return site == p.Public || (site.Length == 0 && (SameName(e) ? oneName : oneSite && sharedIp && IsAddressName(name, h.Address)));
            }) ? inner : null;
        }
        // 사설 IP 로 접속하는 줄의 서버가 목록에 이미 공인 IP · 외부 포트로만 등록돼 있는가 (이름까지 같을 때만)
        bool ListedByOuter(ImportedHost h, IpPair p) => !p.PublicFirst && h.OuterPort is { } outer && !ListedByPrivate(h, p)
            && Listed(p.Public, outer, e => e.Protocol == InferProtocol(h) && Addresses(e).All(a => IpKey(a) == p.Public)
                && CleanText(h.Name).Trim() is { Length: > 0 } name && e.Label.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        // 외부 포트로 접속하는 줄인가 (마지막 조건 = 목록에 이미 이 공인 IP · 포트로만 등록된 서버: NAT 표의 한 줄만 다시 가져옴)
        bool IsNatRow(ImportedHost h, IpPair p) => h.PublicPort != false && WrittenPort(h) is { } port
            && !rowPorts.IsShared(PortKey(p.Public, port)) && !Listed(p.Public, port, e => IsOtherServer(e, p, h.Name)) && !ListedByPrivate(h, p) && ListedByInner(h, p, true) == null
            && (h.PublicPort == true || natTables.Contains(p.Public)
                || (port is not (22 or 3389) && Listed(p.Public, port, e => Addresses(e).All(a => IpKey(a) == p.Public))));
        for (var i = 0; i < list.Count; i++)
        {
            var h = list[i];
            var p = PairOf(h);
            if (p.Private == null || p.Private == p.Public) continue;
            if (ListedByOuter(h, p))
            {
                list[i] = h with { Address = h.PublicIp!, PublicIp = null, PrivateAddress = h.Address, Port = h.OuterPort, PublicPort = true, PrivatePort = h.Port, OuterPort = null };
                if (rowIps.IsShared(p.Public) || dropped.Contains(p.Public)) shared.Add(p.Public);
                continue;
            }
            var rowShared = rowIps.IsShared(p.Public) || dropped.Contains(p.Public);
            var other = rowShared ? null : users.GetValueOrDefault(p.Public)?.Find(e => IsOtherServer(e, p, h.Name));
            if (!rowShared && other == null)
            {
                // 공인 IP 를 혼자 쓰는 서버도 이미 내부 포트로 등록돼 있으면 외부 포트로 한 번 더 등록하지 않는다
                if (p.PublicFirst && ListedByInner(h, p, false) is { } own)
                    list[i] = h with { Address = h.PrivateIp!, PrivateIp = null, PublicIp = h.Address, Port = own, PublicPort = false, PrivatePort = null, OuterPort = h.PublicPort == true ? WrittenPort(h) : null, Name = IsAddressName(h.Name, h.Address) ? h.PrivateIp! : h.Name };
                continue;
            }
            shared.Add(p.Public);

            if (p.PublicFirst)
            {
                if (IsNatRow(h, p))
                {
                    list[i] = h with { PrivateIp = null, PrivateAddress = h.PrivateIp, Name = IsAddressName(h.Name, h.Address) ? h.PrivateIp! : h.Name };
                    notes[i] = L.F("공인 IP {0} 를 여러 서버가 포트로 나눠 쓰므로 이 주소와 포트로만 등록하고 사설 IP {1} 는 저장하지 않습니다.", p.Public, p.Private);
                    continue;
                }
                var inner = h.PublicPort == true && !ListedByPrivate(h, p) ? ListedByInner(h, p, true) : null;
                // 이름 칸이 없어 공인 IP 를 이름으로 채운 줄은 이름도 사설 IP 로 (여러 호스트가 같은 공인 IP 를 이름으로 갖지 않게)
                list[i] = h with { Address = h.PrivateIp!, PrivateIp = null, SharedPublicIp = p.Public, OuterPort = inner == null ? null : WrittenPort(h),
                    Port = inner ?? (h.PublicPort == true && !ListedByPrivate(h, p) ? h.PrivatePort : WrittenPort(h)), Name = IsAddressName(h.Name, h.Address) ? h.PrivateIp! : h.Name };
            }
            else list[i] = h with { PublicIp = null, SharedPublicIp = p.Public };
            notes[i] = other != null
                ? L.F("공인 IP {0} 는 목록의 '{1}' 도 쓰는 주소라 저장하지 않고 사설 IP 로만 등록합니다.", p.Public, other.DisplayName)
                : L.F("공인 IP {0} 는 여러 서버가 함께 쓰는 주소라 저장하지 않고 사설 IP 로만 등록합니다.", p.Public);
        }
        return (list, notes, shared);

        static void AddTo(Dictionary<string, List<HostEntry>> map, string key, HostEntry e)
        {
            if (!map.TryGetValue(key, out var l)) map[key] = l = new List<HostEntry>(1);
            l.Add(e);
        }
    }

    /// <summary>한 공인 IP 를 쓰는 줄들의 포트 (외부 포트인지 열 이름으로 모르는 줄만). Unclear = 포트가 비었거나 다른 서버와 겹치는 줄이 있음</summary>
    private sealed class PortUse
    {
        public readonly HashSet<(int Port, string Server)> Written = new();
        public readonly HashSet<string> Blank = new(StringComparer.Ordinal);
        public bool Unclear;
    }

    /// <summary>
    /// 열 이름이 "포트" 뿐일 때 적힌 포트들만으로 NAT 포트 표라고 볼 수 있는가. 22 · 3389 가 아닌 포트가 있고 서버마다 포트가 모두 적혀 있고 다르거나,
    /// 비었거나 겹친 줄이 있으면(또는 앞서 가져올 때 NAT 표가 아니라고 본 공인 IP 면) 그런 서로 다른 포트가 둘 이상이고 서버의 절반을 넘을 때.
    /// (서버마다 같은 포트를 쓰는데 몇 대만 바꾼 표는 아니다 — 기본 포트는 22 로 적든 비워 두든 마찬가지)
    /// </summary>
    private static bool LooksLikeNatPorts(PortUse use, bool dropped)
    {
        var custom = use.Written.Where(x => x.Port is not (22 or 3389)).ToList();
        if (!use.Unclear && !dropped) return custom.Count > 0;
        // 한 서버를 여러 줄(SSH 줄 · 포트가 빈 서비스 줄)에 적었을 수 있어 줄이 아니라 서버를 센다
        var servers = use.Written.Select(x => x.Server).Concat(use.Blank).Distinct().Count();
        return custom.Select(x => x.Port).Distinct().Count() >= 2 && custom.Select(x => x.Server).Distinct().Count() * 2 > servers;
    }

    /// <summary>
    /// 같은 공인 IP 를 쓰는 목록의 호스트가 이 줄과 다른 서버인가. 사설 IP 가 같으면 같은 서버다. 사설 IP 를 모르는(공인 IP 만으로 등록한) 호스트는
    /// 공인 IP 로 접속하는 줄이거나 이름이 같을 때, 사설 IP 가 다른 호스트는 공인 IP 로 접속하는 줄이고 이름도 같을 때만(사설 IP 가 바뀐 서버) 같은 서버로 본다
    /// </summary>
    private static bool IsOtherServer(HostEntry e, IpPair p, string? name)
    {
        var own = Addresses(e).Select(IpKey).ToList();
        if (own.Contains(p.Private!)) return false;
        var sameName = CleanText(name).Trim() is { Length: > 0 } n && e.Label.Trim().Equals(n, StringComparison.OrdinalIgnoreCase);
        return own.All(a => a == p.Public) ? !p.PublicFirst && !sameName : !p.PublicFirst || !sameName;
    }

    /// <summary>
    /// 서버가 있는 곳 — 접속 주소가 같은(사설 IP 가 겹치는) 서버끼리 구별하는 공인 IP. "" = 모름.
    /// Shared = 여러 서버가 함께 쓰는 공인 IP 라 접속에는 쓰지 않는 값
    /// </summary>
    private readonly record struct Site(string Ip, bool Shared)
    {
        public static readonly Site Unknown = new("", false);
    }

    /// <summary>사설 IP 로 접속하는 줄에 함께 적힌 공인 IP</summary>
    private static Site SiteOf(ImportedHost h) =>
        h.SharedPublicIp != null ? new Site(IpKey(h.SharedPublicIp), true)
        : PairOf(h) is { Private: not null, PublicFirst: false } p ? new Site(p.Public, false) : Site.Unknown;

    /// <summary>줄에 적힌 공인 IP (공인 IP 로 접속하는 줄, 공인 IP 하나만 적힌 줄도) — 이름 · 사설 IP 가 같은 점프 서버를 구별할 때 쓴다</summary>
    private static Site KnownSite(ImportedHost h)
    {
        if (SiteOf(h) is { Ip.Length: > 0 } site) return site;
        var p = PairOf(h);
        return p.PublicFirst || IsPublicIp(p.Public) ? new Site(p.Public, false) : Site.Unknown;
    }

    /// <summary>목록 호스트의 공인 IP — 공인 IP 하나만으로 등록한 호스트도 (점프 서버 구별용)</summary>
    private static Site KnownSite(HostEntry e) =>
        SiteOf(e) is { Ip.Length: > 0 } site ? site : IsPublicIp(IpKey(e.PrimaryAddress)) ? new Site(IpKey(e.PrimaryAddress), false) : Site.Unknown;

    internal static bool IsPublicIp(string address) => IPAddress.TryParse(address, out var ip) && !WinRmPolicy.IsPrivateOrLocal(ip);

    /// <summary>목록 호스트의 공인 IP (접속에 쓰는 값, 없으면 가져올 때 구별용으로 남긴 값)</summary>
    private static Site SiteOf(HostEntry e) =>
        e.HasPublicIp ? new Site(IpKey(e.PublicIp), false)
        : !string.IsNullOrWhiteSpace(e.SharedPublicIp) ? new Site(IpKey(e.SharedPublicIp), true) : Site.Unknown;

    /// <summary>
    /// 주소(사설 IP)는 같지만 서로 다른 곳의 서버인가 (사이트마다 겹치는 사설 IP). site · name · address = 가져온 줄.
    /// 한 서버만 쓰는 공인 IP: 둘 다 알고 서로 다를 때 — 이름이 같으면 공인 IP 가 바뀐 같은 서버로 보고, 바꾸지 않는 클라우드 호스트는 주소만 본다.
    /// 여러 서버가 함께 쓰는 공인 IP: 그 값이 다르면 언제나 다른 곳이고, 목록의 호스트가 공인 IP 를 모르면 이름이 같을 때만 같은 서버로 본다 —
    /// 구별할 수 없는데 맞추면 다른 곳의 호스트 이름을 바꾸거나 다른 곳의 점프 서버를 거쳐 로그인한다
    /// </summary>
    private static bool IsOtherSite(Site site, string name, string address, HostEntry e)
    {
        if (site.Ip.Length == 0) return false;
        var own = SiteOf(e).Ip;
        if (site.Shared && own.Length > 0) return own != site.Ip;
        var sameName = e.Label.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase);
        return site.Shared ? !sameName && !IsAddressName(name, address) : !e.IsCloud && own.Length > 0 && !sameName && own != site.Ip;
    }

    /// <summary>
    /// 새 호스트로 본 줄과 주소가 같은 다른 곳의 호스트가 목록에 있으면 그 안내 (없으면 null).
    /// likelySame = 이름까지 같음 — 공인 IP 만 바뀐 같은 서버일 수 있어 기본으로 고르지 않는다
    /// </summary>
    private static string? OtherSiteNote(HostEntry host, ExistingIndex index, bool unknownJump, out bool likelySame)
    {
        likelySame = false;
        var site = SiteOf(host);
        // 점프 서버가 어느 곳의 것인지 몰라 맞추지 못한 줄은 공인 IP 가 없어도 이미 등록된 서버일 수 있다
        if (site.Ip.Length == 0)
            return unknownJump && index.Candidates(host, samePublic: false) is { Count: > 0 } same ? UnknownSite(same[0]) : null;
        foreach (var e in index.Candidates(host, samePublic: false))
            if (host.Label.Length > 0 && e.Label.Trim().Equals(host.Label, StringComparison.OrdinalIgnoreCase) && IsOtherSite(site, host.Label, host.Address, e))
            {
                likelySame = true;
                return L.F("목록의 '{0}' 와 이름·사설 IP 가 같고 공인 IP 만 다릅니다. 같은 서버일 수 있으니 다른 서버일 때만 등록하세요.", e.DisplayName);
            }
        foreach (var e in index.Candidates(host, samePublic: false))
            if (IsOtherSite(site, host.Label, host.Address, e))
                return SiteOf(e).Ip.Length > 0
                    ? L.F("목록의 '{0}' 와 사설 IP 는 같지만 공인 IP 가 달라 다른 서버로 봅니다. 같은 서버면 선택을 해제하세요.", e.DisplayName)
                    : UnknownSite(e);
        return null;

        static string UnknownSite(HostEntry e) => L.F("목록의 '{0}' 와 사설 IP 는 같지만 같은 서버인지 알 수 없어 새 호스트로 봅니다. 같은 서버면 선택을 해제하세요.", e.DisplayName);
    }

    /// <summary>
    /// 앞 줄과의 중복 판정. 종류 · 주소 · 포트가 같아도 점프 서버를 둘 다 알고 서로 다르거나, 공인 IP 를 둘 다 알고 서로 다르면 다른 서버다
    /// </summary>
    private sealed class SeenRows
    {
        // 종류|주소|포트 → 공인 IP ("" = 적히지 않음, AllSites = 모든 줄) → 앞 줄들의 점프 서버 식별값 ("" = 없음)
        private const string AllSites = "*";
        private readonly Dictionary<(string Key, string Site), HashSet<string>> _jumps = new();

        /// <summary>앞 줄과 같은 서버면 false, 아니면 기억하고 true</summary>
        public bool TryAdd(string key, string site, string? jumpId)
        {
            if (site.Length == 0 ? Has(key, AllSites, jumpId) : Has(key, site, jumpId) || Has(key, "", jumpId)) return false;
            foreach (var s in new[] { site, AllSites })
            {
                if (!_jumps.TryGetValue((key, s), out var set)) _jumps[(key, s)] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(jumpId ?? "");
            }
            return true;
        }

        /// <summary>
        /// 이름 · 종류 · 주소 · 포트가 같은 앞 줄이 있고 점프 서버도 다르다고 할 수 없는가 (공인 IP 만 다름 — 서비스마다 VIP 를 적은 표의 같은 서버일 수 있음).
        /// TryAdd 가 true 인 줄마다 한 번 부르고, 부르면 기억한다
        /// </summary>
        public bool SameNameBefore(string key, string name, string? jumpId)
        {
            var named = (key, "name:" + name.ToLowerInvariant());
            if (!_jumps.TryGetValue(named, out var set)) _jumps[named] = set = new HashSet<string>(StringComparer.Ordinal);
            var same = set.Count > 0 && (jumpId == null || set.Contains("") || set.Contains(jumpId));
            set.Add(jumpId ?? "");
            return same;
        }

        private bool Has(string key, string site, string? jumpId) =>
            _jumps.TryGetValue((key, site), out var set) && (jumpId == null || set.Contains("") || set.Contains(jumpId));
    }
}
