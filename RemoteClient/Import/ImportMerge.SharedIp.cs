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
    /// 공인 IP 가 접속 주소인 NAT 포트 포워딩 표면 외부 포트가 적힌 줄은 그 주소 · 포트로만 등록한다(그 포트는 사설 IP 에 열려 있지 않다).
    /// NAT 표인지는 그 공인 IP 를 쓰는 줄 전체를 보고 정한다 — 한 대만 종류 · 포트가 다르다고 그 서버의 사설 IP 를 버리지 않게:
    /// 포트가 줄마다 적혀 있고 모두 다르거나, 일부가 비었거나 겹쳐도 적힌 포트만으로 NAT 표가 분명할 때(LooksLikeNatPorts).
    /// 뒤의 경우 포트가 비었거나 겹치는 줄만 사설 IP 로 등록한다. 22 · 3389 로만 갈린 표는 기본 포트를 적은 것이라 NAT 로 보지 않는다.
    /// Notes = 줄마다 미리보기에 보일 이유 (없으면 null), Shared = 같은 호스트인지 볼 때 쓰지 않을 공인 IP
    /// </summary>
    private static (List<ImportedHost> Hosts, string?[] Notes, IReadOnlySet<string> Shared) DropSharedPublicIps(
        IEnumerable<ImportedHost> hosts, IReadOnlyList<HostEntry> existing, ImportDefaults d)
    {
        var list = hosts.ToList();
        var notes = new string?[list.Count];
        var rowIps = new IpOwners();
        var rowPorts = new IpOwners();
        var ports = rowPorts;
        var written = new Dictionary<string, HashSet<(int Port, string Server)>>(StringComparer.Ordinal);   // 공인 IP → 표에 적힌 포트들
        var blank = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // 공인 IP → 포트를 적지 않은 서버(사설 IP)들
        var notNat = new HashSet<string>(StringComparer.Ordinal);       // 포트로 나눠 쓰지 않는 공인 IP
        var customPort = new HashSet<string>(StringComparer.Ordinal);   // 22 · 3389 가 아닌 포트가 있는 공인 IP
        int? WrittenPort(ImportedHost h) => h.Port ?? SplitHostPort(h.Address).Port;
        void AddPort(string ip, int port, string server)
        {
            if (port is not (22 or 3389)) customPort.Add(ip);
            if (ports.Add(PortKey(ip, port), server)) notNat.Add(ip);
        }
        foreach (var h in list)
        {
            var p = PairOf(h);
            if (p.Public.Length == 0) continue;
            rowIps.Add(p.Public, p.Private ?? "");
            if (WrittenPort(h) is { } port)
            {
                if (!written.TryGetValue(p.Public, out var set)) written[p.Public] = set = new HashSet<(int, string)>();
                set.Add((port, p.Private ?? ""));
                AddPort(p.Public, port, p.Private ?? "");
            }
            else if (p.Private != null && p.Private != p.Public)   // 외부 포트를 모르는 서버
            {
                notNat.Add(p.Public);
                if (!blank.TryGetValue(p.Public, out var servers)) blank[p.Public] = servers = new HashSet<string>(StringComparer.Ordinal);
                servers.Add(p.Private);
            }
            else AddPort(p.Public, InferProtocol(h) == Protocol.Rdp ? d.RdpPort : d.SshPort, p.Private ?? "");
        }
        var natTables = written.Where(x => LooksLikeNatPorts(x.Value, blank.GetValueOrDefault(x.Key)?.Count ?? 0)).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);

        var listIps = new IpOwners();
        ports = new IpOwners();   // 목록의 호스트끼리만 — 표의 줄과는 아래에서 IsOtherServer 로 비교한다
        var dropped = new HashSet<string>(StringComparer.Ordinal);   // 앞서 가져올 때 이미 여러 서버가 쓴다고 본 공인 IP
        var users = new Dictionary<string, List<HostEntry>>(StringComparer.Ordinal);       // 주소 → 그 주소를 쓰는 목록의 호스트
        var portUsers = new Dictionary<string, List<HostEntry>>(StringComparer.Ordinal);   // 주소|포트 → 〃
        foreach (var e in existing)
        {
            var primary = IpKey(e.PrimaryAddress);
            if (e.HasPublicIp) listIps.Add(IpKey(e.PublicIp), IpKey(e.PublicIp) == primary ? "" : primary);
            else if (primary.Length > 0) listIps.Add(primary, "");
            if (SiteOf(e) is { Ip.Length: > 0 } site && site.Ip != primary)
            {
                AddPort(site.Ip, e.Port, primary);
                if (site.Shared) { dropped.Add(site.Ip); notNat.Add(site.Ip); }
            }
            foreach (var a in Addresses(e).Select(IpKey).Distinct())
            {
                AddTo(users, a, e);
                AddTo(portUsers, PortKey(a, e.Port), e);
            }
        }

        var shared = rowIps.Shared.Concat(listIps.Shared).ToHashSet(StringComparer.Ordinal);
        // 이 줄의 공인 IP · 포트를 목록의 다른 서버가 쓰는가
        bool PortTaken(ImportedHost h, IpPair p) => WrittenPort(h) is { } port
            && portUsers.GetValueOrDefault(PortKey(p.Public, port))?.Exists(e => IsOtherServer(e, p, h.Name)) == true;
        foreach (var h in list)
        {
            var p = PairOf(h);
            if (p is not { Private: not null, PublicFirst: true }) continue;
            if (PortTaken(h, p)) notNat.Add(p.Public);
            // 바꾼 포트가 서버 자신의 포트로 이미 등록돼 있으면 표의 포트 열은 외부 포트가 아니다
            if (WrittenPort(h) is not (null or 22 or 3389) && ListedByPrivate(h, p)) { notNat.Add(p.Public); natTables.Remove(p.Public); }
        }
        // 목록에 이 줄의 사설 IP · 포트로 접속하는 호스트가 있는가
        bool ListedByPrivate(ImportedHost h, IpPair p) => WrittenPort(h) is { } port && p.Private is { } own
            && portUsers.GetValueOrDefault(PortKey(own, port))?.Exists(e => IpKey(e.EffectiveAddress) == own) == true;
        // 외부 포트로 접속하는 줄인가: NAT 표의 줄이거나, 목록에 이미 이 공인 IP · 포트로만 등록된 서버 (NAT 표의 한 줄만 다시 가져옴)
        bool IsNatRow(ImportedHost h, IpPair p) => WrittenPort(h) is { } port
            && !rowPorts.IsShared(PortKey(p.Public, port)) && !PortTaken(h, p) && !ListedByPrivate(h, p)
            && (natTables.Contains(p.Public) || (customPort.Contains(p.Public) && !notNat.Contains(p.Public))
                || (port is not (22 or 3389) && portUsers.GetValueOrDefault(PortKey(p.Public, port))?.Exists(e => Addresses(e).All(a => IpKey(a) == p.Public)) == true));
        for (var i = 0; i < list.Count; i++)
        {
            var h = list[i];
            var p = PairOf(h);
            if (p.Private == null || p.Private == p.Public) continue;
            var rowShared = rowIps.IsShared(p.Public) || dropped.Contains(p.Public);
            var other = rowShared ? null : users.GetValueOrDefault(p.Public)?.Find(e => IsOtherServer(e, p, h.Name));
            if (!rowShared && other == null) continue;
            shared.Add(p.Public);

            if (p.PublicFirst)
            {
                if (IsNatRow(h, p))
                {
                    list[i] = h with { PrivateIp = null };
                    notes[i] = L.F("공인 IP {0} 를 여러 서버가 포트로 나눠 쓰므로 이 주소와 포트로만 등록하고 사설 IP {1} 는 저장하지 않습니다.", p.Public, p.Private);
                    continue;
                }
                // 이름 칸이 없어 공인 IP 를 이름으로 채운 줄은 이름도 사설 IP 로 (여러 호스트가 같은 공인 IP 를 이름으로 갖지 않게)
                list[i] = h with { Address = h.PrivateIp!, PrivateIp = null, SharedPublicIp = p.Public, Port = WrittenPort(h), Name = IsAddressName(h.Name, h.Address) ? h.PrivateIp! : h.Name };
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

    /// <summary>
    /// 한 공인 IP 에 적힌 포트들만으로 NAT 포트 표라고 볼 수 있는가: 22 · 3389 가 아닌 서로 다른 포트가 둘 이상이고, 그 수가 그 공인 IP 를 쓰는 줄 전체의 절반을 넘을 때.
    /// (서버마다 같은 포트를 쓰는데 몇 대만 바꾼 표는 아니다 — 기본 포트는 22 로 적든 비워 두든 마찬가지). blank = 포트를 적지 않은 서버 수
    /// </summary>
    private static bool LooksLikeNatPorts(HashSet<(int Port, string Server)> written, int blank)
    {
        var custom = written.Select(x => x.Port).Where(x => x is not (22 or 3389)).Distinct().Count();
        return custom >= 2 && custom * 2 > written.Count + blank;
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

    private static bool IsPublicIp(string address) => IPAddress.TryParse(address, out var ip) && !WinRmPolicy.IsPrivateOrLocal(ip);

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
    private static string? OtherSiteNote(HostEntry host, ExistingIndex index, out bool likelySame)
    {
        likelySame = false;
        var site = SiteOf(host);
        if (site.Ip.Length == 0) return null;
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
                    : L.F("목록의 '{0}' 와 사설 IP 는 같지만 같은 서버인지 알 수 없어 새 호스트로 봅니다. 같은 서버면 선택을 해제하세요.", e.DisplayName);
        return null;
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
