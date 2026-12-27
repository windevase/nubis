using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>ImportMerge 의 색인들 (점프 서버 찾기 · 기존 목록 대조) — 수천 대 가져오기에서 줄마다 목록 전체를 훑지 않게</summary>
public static partial class ImportMerge
{
    /// <summary>점프 서버 주소(·포트) 집합 — 대소문자 무시</summary>
    private sealed class JumpAddressSet
    {
        private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _hostPorts = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string address, int port)
        {
            _hosts.Add(address);
            AddPort(address, port);
        }

        /// <summary>포트까지 적은 점프 서버만 찾게 (여러 서버가 함께 쓰는 주소)</summary>
        public void AddPort(string address, int port) => _hostPorts.Add(address + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public bool Contains(string host, int? port) =>
            port == null ? _hosts.Contains(host) : _hostPorts.Contains(host + "|" + port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// 기존 목록 색인: (종류, 포트, 주소 소문자) → 호스트들 (목록 순서). 점프 서버를 따지지 않으면 FindExisting 과 같은 결과를 O(1) 로.
    /// 주소·사설 IP·공인 IP 모두 키로 넣는다 (여러 서버가 함께 쓰는 공인 IP 는 빼고)
    /// </summary>
    private sealed class ExistingIndex
    {
        private readonly Dictionary<string, List<HostEntry>> _map = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<HostEntry>> _bySite = new(StringComparer.OrdinalIgnoreCase);   // 위 키|공인 IP
        private readonly List<HostEntry> _hosts;
        private ILookup<string, HostEntry>? _sshAt;   // 사설 IP · 호스트명 → SSH 호스트 (필요할 때 한 번 만든다)
        private readonly IReadOnlySet<string> _sharedIps;

        public ExistingIndex(IEnumerable<HostEntry> hosts, IReadOnlySet<string> sharedIps)
        {
            _sharedIps = sharedIps;
            _hosts = hosts.ToList();
            foreach (var h in _hosts) Add(h);
        }

        /// <summary>뒤에 추가한 호스트는 앞의 호스트를 가리지 않는다 (FirstOrDefault 와 같은 우선순위)</summary>
        private void Add(HostEntry h)
        {
            foreach (var a in Addresses(h, _sharedIps))
            {
                var key = IndexKey(h.Protocol, a, h.Port);
                Put(_map, key, h);
                if (SiteOf(h) is { Ip.Length: > 0 } site) Put(_bySite, SiteKey(key, site), h);
            }

            static void Put(Dictionary<string, List<HostEntry>> map, string key, HostEntry h)
            {
                if (!map.TryGetValue(key, out var list)) map[key] = list = new List<HostEntry>(1);
                if (list.Count == 0 || !ReferenceEquals(list[^1], h)) list.Add(h);
            }
        }

        /// <summary>
        /// 종류 · 포트 · 주소가 같은 호스트. 공인 IP 도 적힌 줄이면 그것까지 같은 호스트가 먼저이고, 다른 곳의 서버(IsOtherSite)는 뺀다.
        /// 그래도 여럿이면 이름까지 같은 하나만 고르고, 이름으로도 가릴 수 없으면 null — 목록의 첫 호스트는 다른 지점의 서버일 수 있다 (MatchExisting 과 같은 규칙)
        /// </summary>
        public HostEntry? Find(Protocol protocol, string address, int port, Site site, string name)
        {
            var key = IndexKey(protocol, address.Trim(), port);
            if (!_map.TryGetValue(key, out var list)) return null;
            if (site.Ip.Length > 0) list = _bySite.TryGetValue(SiteKey(key, site), out var same) ? same : list.FindAll(e => !IsOtherSite(site, name, address, e));
            if (list.Count > 1) list = list.FindAll(e => IsNamed(e, name));
            return list.Count == 1 ? list[0] : null;
        }

        /// <summary>사설 IP 가 같은 SSH 호스트 모두 — 포트는 보지 않는다 (외부 포트로 등록한 배스천도 사설 IP 가 같으면 한 서버이거나 다른 지점의 서버다)</summary>
        public IEnumerable<HostEntry> SshAt(string address)
        {
            _sshAt ??= _hosts.Where(h => h.Protocol == Protocol.Ssh).SelectMany(h => Addresses(h, _sharedIps).Select(IpKey).Distinct().Where(a => !IsPublicIp(a)).Select(a => (Ip: a, Host: h))).ToLookup(x => x.Ip, x => x.Host, StringComparer.Ordinal);
            return _sshAt[IpKey(address)];
        }

        /// <summary>종류 · 포트 · 주소가 같은 호스트 모두 (목록 순서). samePublic 이면 공인 IP 까지 같은 호스트만</summary>
        public IReadOnlyList<HostEntry> Candidates(HostEntry h, bool samePublic)
        {
            var key = IndexKey(h.Protocol, h.EffectiveAddress.Trim(), h.Port);
            return (samePublic ? _bySite.TryGetValue(SiteKey(key, SiteOf(h)), out var list) : _map.TryGetValue(key, out list)) ? list! : Array.Empty<HostEntry>();
        }

        private static string SiteKey(string key, Site site) => key + "|" + site.Ip;

        private static string IndexKey(Protocol p, string address, int port) =>
            ((int)p).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + address;
    }

    /// <summary>목록의 호스트 이름이 이 이름과 같은가 (앞뒤 공백 · 대소문자 무시, 빈 이름은 같지 않음)</summary>
    private static bool IsNamed(HostEntry e, string name) => name.Trim() is { Length: > 0 } n && e.Label.Trim().Equals(n, StringComparison.OrdinalIgnoreCase);

    /// <summary>목록의 호스트와 짝지은 결과. TakenBy = 맞는 호스트가 있지만 (다른 주소로 적힌) 앞 줄이 이미 차지함, Unclear = 맞을 수 있는 호스트가 여럿인데 이름으로도 가릴 수 없어 짝짓지 않음 (그 호스트들)</summary>
    private readonly record struct ExistingMatch(HostEntry? Match, HostEntry? TakenBy, IReadOnlyList<HostEntry>? Unclear = null);

    /// <summary>
    /// 가져온 줄들을 목록의 같은 호스트와 짝짓는다 (미리보기와 Apply 가 같이 쓴다). 사이트마다 사설 IP 가 겹칠 수 있으므로
    /// 점프 서버와 이름이 모두 같은 것 → 점프 서버가 같은 것 → 이름이 같은 것 → 둘 중 한쪽에 점프 서버가 없는 것 순으로 고르고,
    /// 공인 IP 까지 같은 호스트를 먼저 보고, 다른 곳의 서버(IsOtherSite)는 맞추지 않는다.
    /// 같은 단계에 맞는 호스트가 여럿이면 어느 것인지 모르므로 짝짓지 않는다(Unclear) — 목록의 첫 호스트를 고르면 다른 지점의 호스트가 갱신된다.
    /// 한 호스트는 한 줄에만 맞춘다 — 두 줄이 같은 호스트를 갱신해 다른 서버의 이름으로 바꾸지 않게.
    /// 점프 서버가 서로 다른 같은 주소의 앞 줄이 차지했으면 남은 줄은 새 서버다
    /// </summary>
    private static ExistingMatch[] MatchExisting(IReadOnlyList<(HostEntry Host, string? JumpId)> rows, ExistingIndex index)
    {
        var result = new ExistingMatch[rows.Count];
        var claimed = new Dictionary<HostEntry, string>(ReferenceEqualityComparer.Instance);   // 호스트 → 차지한 줄의 키
        foreach (var samePublic in new[] { true, false })
        for (var tier = 0; tier < 4; tier++)
            for (var i = 0; i < rows.Count; i++)
            {
                if (result[i].Match != null || result[i].Unclear != null) continue;
                var (host, jumpId) = rows[i];
                var site = SiteOf(host);
                if (samePublic && site.Ip.Length == 0) continue;
                var fits = index.Candidates(host, samePublic).Where(Fits).ToList();
                if (fits.Count == 0) continue;
                if (fits.Count > 1)
                {
                    result[i] = new ExistingMatch(null, null, fits);
                    continue;
                }
                var c = fits[0];
                // 클라우드 호스트는 바꾸지 않으므로 여러 줄(사설 · 공인 주소)에 맞아도 된다
                if (claimed.TryGetValue(c, out var by) && !c.IsCloud)
                {
                    if (by != Key(host)) result[i] = new ExistingMatch(null, result[i].TakenBy ?? c);
                    continue;
                }
                claimed[c] = Key(host);
                result[i] = new ExistingMatch(c, null);

                bool Fits(HostEntry e)
                {
                    if (!samePublic && IsOtherSite(site, host.Label, host.Address, e)) return false;
                    var jump = e.JumpHostId?.ToString("N");
                    var sameJump = jumpId != null && jump == jumpId;
                    return tier switch { 0 => sameJump && IsNamed(e, host.Label), 1 => sameJump, 2 => IsNamed(e, host.Label), _ => jumpId == null || jump == null };
                }
            }
        return result;
    }

    /// <summary>점프 서버 찾기: 목록의 이름 → 주소(·포트), IP 로 적었으면 주소 → 이름. SSH 호스트만. site = 이 점프 서버를 거칠 줄의 공인 IP ("" = 모름)</summary>
    private static JumpPick ResolveJump(string spec, string site, SshLookup ssh)
    {
        var (host, port) = ParseJumpSpec(spec);
        // IP 로 적은 점프 서버는 주소로 먼저 찾는다 (ResolveJumpTarget 과 같은 규칙)
        if (IsIpLiteral(host) && ssh.ByAddress(host, port, site, out var found, out var here)) return new JumpPick(found, here, IsPrivateIp(host));
        return ssh.ByLabel(spec, site, out found, out here) || (host.Length > 0 && (ssh.ByLabel(host, site, out found, out here) || ssh.ByAddress(host, port, site, out found, out here)))
            ? new JumpPick(found, here, IsPrivateIp(host)) : default;
    }

    /// <summary>
    /// 이름이 같은 두 항목이 한 서버인지 볼 값. Own = 서버 자신의 주소(사설 IP · 호스트명), 공인 IP 만 아는 서버는 "".
    /// Endpoint = 공인 IP 만 아는 서버의 접속 주소|포트 (NAT 에서는 포트가 다르면 다른 서버다)
    /// </summary>
    private readonly record struct ServerId(string Own, string Endpoint, Site Site)
    {
        private static ServerId Make(string? own, string address, int port, Site site) =>
            !string.IsNullOrEmpty(own) ? new(own, "", site) : IsPublicIp(address) ? new("", PortKey(address, port), site) : new(address, "", site);

        /// <summary>origin = 사설 IP 를 버리기 전의 줄 (NAT 줄은 사설 IP 로만 구별할 수 있다)</summary>
        public static ServerId Of(ImportedHost h, ImportedHost origin, ImportDefaults d)
        {
            var (address, port) = SplitHostPort(h.Address);
            return Make(PairOf(origin).Private, IpKey(address), h.Port ?? port ?? d.SshPort, KnownSite(h));
        }

        public static ServerId Of(HostEntry e) => Make(null, IpKey(e.PrimaryAddress), e.Port, KnownSite(e));

        /// <summary>같은 서버로 볼 수 있는가 (공인 IP 가 서로 다른지는 SiteMap 이 따로 본다). 한쪽만 공인 IP 뿐이면 그 공인 IP 를 혼자 쓰는 서버일 때만</summary>
        public bool Same(ServerId o) =>
            (Own.Length > 0) == (o.Own.Length > 0) ? Own == o.Own && Endpoint == o.Endpoint
            : Site.Ip.Length > 0 && Site.Ip == o.Site.Ip && !Site.Shared && !o.Site.Shared;

        /// <summary>같은 서버의 다른 항목에서 모르던 값을 채운다</summary>
        public ServerId Fill(ServerId o) => new(Own.Length > 0 ? Own : o.Own, Own.Length > 0 || o.Own.Length > 0 ? "" : Endpoint, Site.Ip.Length > 0 ? Site : o.Site);
    }

    /// <summary>
    /// 이름 · 주소 → 처음 넣은 값 (대소문자 무시). 같은 이름 · 주소가 공인 IP 가 다른 여러 곳에 있으면 찾는 쪽과 같은 곳의 값을 고르고,
    /// 같은 곳의 값이 없으면 고르지 않는다 (사설 IP 가 겹치는 다른 곳의 점프 서버로 연결해 그곳의 서버에 로그인하지 않게).
    /// 이름으로 찾을 때(id 를 넣음)는 다른 서버면(ServerId.Same) 공인 IP 를 모르거나 같아도 고르지 않는다 — 한 공인 IP 뒤에도 이름이 같은 배스천이 둘일 수 있다
    /// </summary>
    private sealed class SiteMap<T> where T : class
    {
        private readonly record struct Entry(T Value, ServerId Id, bool Ambiguous);

        private readonly Dictionary<string, Entry> _first = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Entry> _bySite = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string key, Site site, T value, ServerId? id = null)
        {
            var own = id ?? new ServerId("", "", site);
            Put(_first, key);
            if (site.Ip.Length > 0) Put(_bySite, key + "\n" + site.Ip);

            void Put(Dictionary<string, Entry> map, string k)
            {
                if (!map.TryGetValue(k, out var f)) map[k] = new Entry(value, own, false);
                else if (f.Ambiguous) return;
                else if ((id != null && !f.Id.Same(own)) || (site.Ip.Length > 0 && f.Id.Site.Ip.Length > 0 && f.Id.Site.Ip != site.Ip)) map[k] = f with { Ambiguous = true };
                else map[k] = f with { Id = f.Id.Fill(own) };   // 처음 값이 모르던 것을 기억해 뒤의 값과 비교한다
            }
        }

        /// <summary>key 가 있으면 true — 어느 곳의 것인지 정할 수 없으면 value 는 null. sameSite = 찾는 쪽과 공인 IP 까지 같은 값이 있음</summary>
        public bool TryFind(string key, string site, out T? value, out bool sameSite)
        {
            (value, sameSite) = (null, false);
            if (!_first.TryGetValue(key, out var f)) return false;
            if (site.Length > 0 && _bySite.TryGetValue(key + "\n" + site, out var here)) (f, sameSite) = (here, true);
            value = f.Ambiguous ? null : f.Value;
            return true;
        }
    }

    /// <summary>
    /// 목록의 SSH 호스트 색인 — 이름(앞뒤 공백 무시) · 주소 · 주소+포트 → 목록에서 처음 나오는 호스트 (FirstOrDefault 와 같은 우선순위)
    /// </summary>
    private sealed class SshLookup
    {
        private readonly SiteMap<HostEntry> _label = new(), _addr = new();

        public SshLookup(IEnumerable<HostEntry> hosts, IReadOnlySet<string> sharedIps)
        {
            foreach (var e in hosts)
            {
                if (e.Protocol != Protocol.Ssh) continue;
                var site = KnownSite(e);
                if (!IsOwnIp(e.Label, e.Address, e.PrivateIp, e.PublicIp, e.SharedPublicIp)) _label.Add(e.Label.Trim(), site, e, ServerId.Of(e));
                foreach (var a in Addresses(e, sharedIps))
                {
                    _addr.Add(a, site, e);
                    _addr.Add(PortKey(a, e.Port), site, e);
                }
            }
        }

        public bool ByLabel(string label, string site, out HostEntry? host, out bool sameSite) => _label.TryFind(label.Trim(), site, out host, out sameSite);

        public HostEntry? ByAddress(string host, int? port, string site) => ByAddress(host, port, site, out var h, out _) ? h : null;

        public bool ByAddress(string host, int? port, string site, out HostEntry? found, out bool sameSite) =>
            _addr.TryFind(port is { } p ? PortKey(host, p) : host, site, out found, out sameSite);
    }
}
