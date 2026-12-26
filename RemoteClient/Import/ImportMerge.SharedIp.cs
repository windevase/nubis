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

        public void Add(string ip, string server)
        {
            if (!_first.TryAdd(ip, server) && _first[ip] != server) _shared.Add(ip);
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
    /// 그 줄은 사설 IP 로만 등록한다. 공인 IP 가 접속 주소인 표에서 줄마다 포트가 다르면(NAT 포트 포워딩) 그 주소 · 포트로만 등록한다.
    /// Notes = 줄마다 미리보기에 보일 이유 (없으면 null), Shared = 같은 호스트인지 볼 때 쓰지 않을 공인 IP
    /// </summary>
    private static (List<ImportedHost> Hosts, string?[] Notes, IReadOnlySet<string> Shared) DropSharedPublicIps(
        IEnumerable<ImportedHost> hosts, IReadOnlyList<HostEntry> existing, ImportDefaults d)
    {
        var list = hosts.ToList();
        var notes = new string?[list.Count];
        var rowIps = new IpOwners();
        var rowPorts = new IpOwners();
        int PortOf(ImportedHost h) => h.Port ?? SplitHostPort(h.Address).Port ?? (InferProtocol(h) == Protocol.Rdp ? d.RdpPort : d.SshPort);
        foreach (var h in list)
        {
            var p = PairOf(h);
            if (p.Public.Length == 0) continue;
            rowIps.Add(p.Public, p.Private ?? "");
            rowPorts.Add(PortKey(p.Public, PortOf(h)), p.Private ?? "");
        }

        var listIps = new IpOwners();
        var users = new Dictionary<string, List<HostEntry>>(StringComparer.Ordinal);       // 주소 → 그 주소를 쓰는 목록의 호스트
        var portUsers = new Dictionary<string, List<HostEntry>>(StringComparer.Ordinal);   // 주소|포트 → 〃
        foreach (var e in existing)
        {
            var primary = IpKey(e.PrimaryAddress);
            if (e.HasPublicIp) listIps.Add(IpKey(e.PublicIp), IpKey(e.PublicIp) == primary ? "" : primary);
            else if (primary.Length > 0) listIps.Add(primary, "");
            foreach (var a in Addresses(e).Select(IpKey).Distinct())
            {
                AddTo(users, a, e);
                AddTo(portUsers, PortKey(a, e.Port), e);
            }
        }

        var shared = rowIps.Shared.Concat(listIps.Shared).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var h = list[i];
            var p = PairOf(h);
            if (p.Private == null || p.Private == p.Public) continue;
            var rowShared = rowIps.IsShared(p.Public);
            var other = rowShared ? null : users.GetValueOrDefault(p.Public)?.Find(e => IsOtherServer(e, p, h.Name));
            if (!rowShared && other == null) continue;
            shared.Add(p.Public);

            if (p.PublicFirst)
            {
                var portKey = PortKey(p.Public, PortOf(h));
                if (!rowPorts.IsShared(portKey) && portUsers.GetValueOrDefault(portKey)?.Exists(e => IsOtherServer(e, p, h.Name)) != true)
                {
                    list[i] = h with { PrivateIp = null };
                    notes[i] = L.F("공인 IP {0} 를 여러 서버가 포트로 나눠 쓰므로 이 주소와 포트로만 등록하고 사설 IP {1} 는 저장하지 않습니다.", p.Public, p.Private);
                    continue;
                }
                // 이름 칸이 없어 공인 IP 를 이름으로 채운 줄은 이름도 사설 IP 로 (여러 호스트가 같은 공인 IP 를 이름으로 갖지 않게)
                list[i] = h with { Address = h.PrivateIp!, PrivateIp = null, Port = h.Port ?? SplitHostPort(h.Address).Port, Name = IsAddressName(h.Name, h.Address) ? h.PrivateIp! : h.Name };
            }
            else list[i] = h with { PublicIp = null };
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
    /// 사설 IP 는 같지만 서로 다른 곳의 서버인가 (사이트마다 겹치는 사설 IP): 공인 IP 를 둘 다 알고 서로 다를 때.
    /// 이름이 같으면 공인 IP 가 바뀐 같은 서버로 보고, 바꾸지 않는 클라우드 호스트는 전처럼 주소만 본다
    /// </summary>
    private static bool IsOtherSite(string? publicIp, string name, HostEntry e) =>
        !e.IsCloud && !string.IsNullOrWhiteSpace(publicIp) && e.HasPublicIp && !e.Label.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)
        && IpKey(publicIp) != IpKey(e.PublicIp);

    /// <summary>사설 IP 로 접속하는 줄에 함께 적힌 공인 IP ("" = 없음) — 접속 주소가 같은 줄끼리 구별할 때 쓴다</summary>
    private static string SiteOf(ImportedHost h) => PairOf(h) is { Private: not null, PublicFirst: false } p ? p.Public : "";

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

        private bool Has(string key, string site, string? jumpId) =>
            _jumps.TryGetValue((key, site), out var set) && (jumpId == null || set.Contains("") || set.Contains(jumpId));
    }
}
