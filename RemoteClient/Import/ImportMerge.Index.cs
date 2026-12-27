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
            _hosts.Add(IpKey(address));
            AddPort(address, port);
        }

        /// <summary>포트까지 적은 점프 서버만 찾게 (여러 서버가 함께 쓰는 주소)</summary>
        public void AddPort(string address, int port) => _hostPorts.Add(PortKey(IpKey(address), port));

        public bool Contains(string host, int? port) =>
            port == null ? _hosts.Contains(IpKey(host)) : _hostPorts.Contains(PortKey(IpKey(host), port.Value));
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
            var key = IndexKey(protocol, address, port);
            if (!_map.TryGetValue(key, out var list)) return null;
            if (site.Ip.Length > 0) list = _bySite.TryGetValue(SiteKey(key, site), out var same) ? same : list.FindAll(e => !IsOtherSite(site, name, address, e));
            if (list.Count > 1) list = list.FindAll(e => IsNamed(e, name));
            return list.Count == 1 ? list[0] : null;
        }

        /// <summary>
        /// 이 주소를 쓰는 SSH 호스트 모두. 사설 IP 면 포트는 보지 않는다 (외부 포트로 등록한 배스천도 사설 IP 가 같으면 한 서버이거나 다른 지점의 서버다).
        /// 호스트명은 지점마다 겹치지 않으므로 포트까지 같은 호스트만 — 같은 도메인의 다른 포트는 한 NAT 뒤의 다른 서버다. 공인 IP 는 지점을 가리므로 넣지 않는다
        /// </summary>
        public IEnumerable<HostEntry> SshAt(string address, int port)
        {
            _sshAt ??= _hosts.Where(h => h.Protocol == Protocol.Ssh).SelectMany(h => Addresses(h, _sharedIps).Append(NamedPrivateIp(h) ?? "").Select(IpKey).Distinct().Where(a => a.Length > 0 && !IsPublicIp(a)).Select(a => (Ip: a, Host: h))).ToLookup(x => x.Ip, x => x.Host, StringComparer.Ordinal);
            var key = IpKey(address);
            return IsIpLiteral(key) ? _sshAt[key] : _sshAt[key].Where(h => h.Port == port);
        }

        /// <summary>종류 · 포트 · 주소가 같은 호스트 모두 (목록 순서). samePublic 이면 공인 IP 까지 같은 호스트만</summary>
        public IReadOnlyList<HostEntry> Candidates(HostEntry h, bool samePublic)
        {
            var key = IndexKey(h.Protocol, h.EffectiveAddress, h.Port);
            return (samePublic ? _bySite.TryGetValue(SiteKey(key, SiteOf(h)), out var list) : _map.TryGetValue(key, out list)) ? list! : Array.Empty<HostEntry>();
        }

        private static string SiteKey(string key, Site site) => key + "|" + site.Ip;

        private static string IndexKey(Protocol p, string address, int port) =>
            ((int)p).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + IpKey(address);
    }

    /// <summary>목록의 호스트와 짝지은 결과. TakenBy = 맞는 호스트가 있지만 (다른 주소로 적힌) 앞 줄이 이미 차지함, Unclear = 맞을 수 있는 호스트가 여럿인데 이름으로도 가릴 수 없어 짝짓지 않음 (그 호스트들)</summary>
    private readonly record struct ExistingMatch(HostEntry? Match, HostEntry? TakenBy, IReadOnlyList<HostEntry>? Unclear = null);

    /// <summary>
    /// 가져온 줄들을 목록의 같은 호스트와 짝짓는다 (미리보기와 Apply 가 같이 쓴다). 사이트마다 사설 IP 가 겹칠 수 있으므로
    /// 점프 서버와 이름이 모두 같은 것 → 점프 서버가 같은 것 → 이름이 같은 것 → 둘 중 한쪽에 점프 서버가 없는 것 → 이름은 같지만 점프 서버가 서로 다른 것 순으로 고르고,
    /// (맨 뒤의 것은 점프 서버를 바꾼 같은 서버일 수도, 이름이 같은 다른 지점의 서버일 수도 있다 — 점프 서버를 모르는 줄이 먼저 차지하지 않으면 줄 순서에 따라 다른 지점의 호스트가 갱신된다.)
    /// 공인 IP 까지 같은 호스트를 먼저 보고, 다른 곳의 서버(IsOtherSite)는 맞추지 않는다.
    /// 맞는 호스트가 하나인데 줄이 여럿이면 이름 없는 호스트는 이름 없는 줄이 먼저 차지한다 (단계 3 — IP 는 이름이 아니므로 여러 호스트 가운데 고르는 데는 쓰지 않는다).
    /// 같은 단계에 맞는 호스트가 여럿이면 어느 것인지 모르므로 짝짓지 않는다(Unclear) — 목록의 첫 호스트를 고르면 다른 지점의 호스트가 갱신된다.
    /// 한 호스트는 한 줄에만 맞춘다 — 두 줄이 같은 호스트를 갱신해 다른 서버의 이름으로 바꾸지 않게.
    /// 점프 서버가 서로 다른 같은 주소의 앞 줄이 차지했으면 남은 줄은 새 서버다
    /// </summary>
    private static ExistingMatch[] MatchExisting(IReadOnlyList<(HostEntry Host, string? JumpId)> rows, ExistingIndex index)
    {
        var result = new ExistingMatch[rows.Count];
        var claimed = new Dictionary<HostEntry, string>(ReferenceEqualityComparer.Instance);   // 호스트 → 차지한 줄의 키
        // 단계 3 에서는 자기 자신을 적은 줄(OwnJumpId)이 먼저 차지한다 — 둘 다 이름이 없어 가릴 수 없는데 점프 서버를 모르는 줄이 먼저 차지하면, 자신을 적은 줄이 다시 가져올 때마다 새 호스트가 된다
        var inOrder = Enumerable.Range(0, rows.Count).ToArray();
        var ownFirst = inOrder.OrderBy(i => rows[i].JumpId == OwnJumpId ? 0 : 1).ToArray();
        foreach (var samePublic in new[] { true, false })
        {
        var awaited = new HashSet<HostEntry>(ReferenceEqualityComparer.Instance);   // 미룬 줄(late)이 이름으로 기다리는 호스트 — 단계 4 에서 이름이 다른 줄이 차지하지 못한다 (이름이 같거나 없는 줄은 먼저 차지한다)
        var late = new bool[rows.Count];   // 이름이 같은 호스트의 점프 서버가 줄의 것과 달라 맨 뒤로 미룬 줄 — 단계 5 에서 그 호스트를, 다른 줄이 차지했으면 단계 6 에서 점프 서버 없는 호스트를 본다
        for (var tier = 0; tier < 7; tier++)
            foreach (var i in tier == 3 ? ownFirst : inOrder)
            {
                if (result[i].Match != null || result[i].Unclear != null || (tier > 2 && late[i] != (tier > 4))) continue;
                var (host, jumpId) = rows[i];
                var site = SiteOf(host);
                if (samePublic && site.Ip.Length == 0) continue;
                var fits = index.Candidates(host, samePublic).Where(Fits).ToList();
                if (fits.Count == 0) continue;
                if (tier == 3 && (fits.Count > 1 || !IsUnnamed(fits[0].Label) || !IsUnnamed(host.Label))) continue;
                if (fits.Count > 1)
                {
                    result[i] = new ExistingMatch(null, null, fits);
                    continue;
                }
                var c = fits[0];
                if (tier == 2 && jumpId != null && c.JumpHostId is { } other && other.ToString("N") != jumpId)
                {
                    late[i] = true;
                    awaited.Add(c);
                    continue;
                }
                if (tier == 4 && awaited.Contains(c) && !IsUnnamed(host.Label) && !IsNamed(c, host.Label)) continue;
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
                    return tier switch { 0 => sameJump && IsNamed(e, host.Label), 1 => sameJump, 2 or 5 => IsNamed(e, host.Label), _ => jumpId == null || jump == null };
                }
            }
        }
        return result;
    }

    /// <summary>점프 서버 찾기: 목록의 이름 → 주소(·포트), IP 로 적었으면 주소 → 이름 (ResolveJumpTarget 과 같은 규칙). SSH 호스트만. site = 이 점프 서버를 거칠 줄의 공인 IP ("" = 모름)</summary>
    private static JumpPick ResolveJump(string spec, string site, SshLookup ssh)
    {
        var (host, port) = ParseJumpSpec(spec);
        var address = ssh.Addresses.Find(host, port, site);
        if (!(IsIpLiteral(host) && address != null) && FindByName(ssh.Names, spec, site, out var found, out var here, out var wrongPort))
            return new JumpPick(OnlyOne(found, address), here, IsPrivateIp(host)) { OtherPort = wrongPort ? PortDoubt.Written : PortDoubt.None };
        return address is { } a ? new JumpPick(a.Value, a.SameSite, IsPrivateIp(host)) { Standard = a.Standard, Twins = a.Twins } : default;
    }

    /// <summary>이름으로 찾은 서버. 적은 값이 다른 서버의 호스트명이기도 하면 어느 것인지 모르므로 null</summary>
    private static T? OnlyOne<T>(T? named, Found<T>? address) where T : class => address is { Value: { } other } && !ReferenceEquals(other, named) ? null : named;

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
    /// 주소(·포트) → SSH 서버. 표의 줄과 목록의 호스트가 같은 규칙을 쓴다: 포트를 적지 않으면 SSH 기본 포트(설정의 기본 포트 — 포트를 비운 줄이 등록되는 포트, 없으면 22)의 서버이고, 그런 서버가 없는데 포트가 다른 서버가 둘 이상이면 고르지 않는다 —
    /// 한 주소의 포트를 나눠 쓰는 다른 서버(NAT · 컨테이너)에 로그인하지 않게
    /// </summary>
    private sealed class AddressMap<T> where T : class
    {
        private readonly SiteMap<T> _map = new();
        private readonly Dictionary<string, (int Port, string Name, string Site)> _firstOf = new(StringComparer.Ordinal);
        private readonly HashSet<string> _several = new(StringComparer.Ordinal);   // 포트가 다른 서버가 둘 이상인 주소
        private readonly HashSet<string> _twins = new(StringComparer.Ordinal);     // 사설 IP · 포트는 같고 이름이 다른 서버가 둘 이상인 주소|포트 (공인 IP 까지 같으면 한 서버다)
        private readonly HashSet<string> _portTwins = new(StringComparer.Ordinal); // 사설 IP 는 같고 이름 · 포트가 다른 서버가 둘 이상인 주소 (〃) — 한 서버의 포트를 나눠 쓰는 것인지 두 지점의 배스천인지 모른다
        private readonly Dictionary<string, (string Server, string Site)> _hidden = new(StringComparer.Ordinal);
        private readonly HashSet<string> _unclear = new(StringComparer.Ordinal);   // AddHidden 으로만 넣은 서로 다른 서버가 둘 이상인데 공인 IP 로 가릴 수 없는 주소
        private readonly int[] _standard;

        public AddressMap(int sshPort) => _standard = new[] { sshPort, 22 }.Distinct().ToArray();

        public void Add(string address, int port, Site site, T value, string name)
        {
            var ip = IpKey(address);
            _map.Add(ip, site, value);
            AddPort(ip, port, site, value);
            if (Differs(ip, f => port != f.Port)) _several.Add(ip);
            if (site.Ip.Length > 0 && Differs(ip + "\n" + site.Ip, f => port != f.Port)) _several.Add(ip + "\n" + site.Ip);
            if (!IsPrivateIp(ip)) return;
            if (Differs(ip, f => port != f.Port && OtherSite(f.Site))) _portTwins.Add(ip);
            if (Differs(PortKey(ip, port), f => OtherSite(f.Site))) _twins.Add(PortKey(ip, port));

            bool OtherSite(string s) => site.Ip.Length == 0 || site.Ip != s;
            bool Differs(string key, Func<(int Port, string Name, string Site), bool> other) =>
                !_firstOf.TryAdd(key, (port, name, site.Ip)) && _firstOf[key] is var f && !IsOneServer(ip, f.Name, name) && other(f);
        }

        /// <summary>한 주소의 포트가 다른 두 항목이 (다른 포트로 한 번 더 적은) 한 서버인가: 붙인 이름이 같다. 이름이 그 주소 자체면(이름 칸이 빈 줄) 이름으로 가릴 수 없어 포트가 다르면 다른 서버다</summary>
        private static bool IsOneServer(string ip, string a, string b) => SameName(a, b) && HostKey(b) != ip;

        /// <summary>포트 없이 찾은 이 주소의 (첫) 서버와 이름 · 포트가 다른 서버가 다른 색인(목록)에 있는가 — 표와 목록을 한 표로 가져왔으면 여럿이다</summary>
        public bool HasOther<TOther>(string host, AddressMap<TOther> list) where TOther : class
        {
            var ip = IpKey(host);
            return _firstOf.TryGetValue(ip, out var own) && (list._several.Contains(ip) || (list._firstOf.TryGetValue(ip, out var f) && f.Port != own.Port && !IsOneServer(ip, f.Name, own.Name)));
        }

        /// <summary>
        /// 접속에 쓰지 않는 주소(고르지 않은 쪽의 IP · 이름으로 적힌 사설 IP). 접속 주소를 모두 넣은 뒤에 부른다 — 그쪽이 먼저이고, 공인 IP 가 어긋날 때만 여러 곳이 된다.
        /// server = 그 서버의 접속 주소: 접속 주소로 쓰는 서버가 없는데 서로 다른 서버가 둘 이상이면 고르지 않는다
        /// </summary>
        public void AddHidden(string address, IEnumerable<int> ports, Site site, T value, string server)
        {
            var ip = IpKey(address);
            if (!_firstOf.ContainsKey(ip) && !_hidden.TryAdd(ip, (server, site.Ip)) && _hidden[ip] is var f && f.Server != server && (site.Ip.Length == 0 || f.Site.Length == 0)) _unclear.Add(ip);
            _map.Add(ip, site, value);
            foreach (var p in ports) AddPort(address, p, site, value);
        }

        /// <summary>포트까지 적은 점프 서버만 찾게</summary>
        public void AddPort(string address, int port, Site site, T value) => _map.Add(PortKey(IpKey(address), port), site, value);

        /// <summary>이 주소(·포트)의 서버 (없으면 null)</summary>
        public Found<T>? Find(string host, int? port, string site)
        {
            var ip = IpKey(host);
            if (_unclear.Contains(ip) && _map.TryFind(ip, site, out _, out var exact) && !exact) return new(null, false, true, false);
            if (port is { } p) return At(PortKey(ip, p), site);
            if (!_map.TryFind(ip, site, out var value, out var sameSite)) return null;
            if (value == null) return new(null, sameSite, true, false);
            var ports = !sameSite && _portTwins.Contains(ip);
            foreach (var std in _standard)
                if (At(PortKey(ip, std), site) is { } s && (s.SameSite || !sameSite)) return s with { Twins = s.Twins || (!s.SameSite && ports), PortTwins = !s.SameSite && ports };
            return new(_several.Contains(sameSite ? ip + "\n" + site : ip) ? null : value, sameSite, false, ports) { PortTwins = ports };
        }

        private Found<T>? At(string key, string site) => _map.TryFind(key, site, out var value, out var sameSite) ? new(value, sameSite, true, !sameSite && _twins.Contains(key)) : null;
    }

    /// <summary>AddressMap 에서 찾은 서버. Value = null 이면 어느 서버인지 모름, SameSite = 찾는 쪽과 공인 IP 까지 같음, Standard = 포트를 적었거나 SSH 기본 포트의 서버임, Twins = 사설 IP 와 (포트를 적었으면) 포트가 같은 다른 이름의 서버가 또 있음</summary>
    private readonly record struct Found<T>(T? Value, bool SameSite, bool Standard, bool Twins) where T : class
    {
        /// <summary>포트를 적지 않았는데 사설 IP 가 같고 포트가 다른 서버가 또 있음</summary>
        public bool PortTwins { get; init; }
    }

    /// <summary>
    /// 목록의 SSH 호스트 색인 — 이름(앞뒤 공백 무시) · 주소 · 주소+포트 → 목록에서 처음 나오는 호스트 (FirstOrDefault 와 같은 우선순위)
    /// </summary>
    private sealed class SshLookup
    {
        /// <summary>이름(·포트) → 호스트</summary>
        public SiteMap<HostEntry> Names { get; } = new();

        public AddressMap<HostEntry> Addresses { get; }

        public SshLookup(IEnumerable<HostEntry> hosts, IReadOnlySet<string> sharedIps, ImportDefaults d)
        {
            Addresses = new AddressMap<HostEntry>(d.SshPort);
            var ssh = hosts.Where(e => e.Protocol == Protocol.Ssh).ToList();
            foreach (var e in ssh)
            {
                var site = KnownSite(e);
                if (NamedPrivateIp(e) == null && !IsOwnAddress(e, sharedIps)) AddNamed(Names, e.Label.Trim(), site, e, ServerId.Of(e), new[] { e.Port });
                foreach (var a in ImportMerge.Addresses(e, sharedIps).Select(IpKey).Distinct()) Addresses.Add(a, e.Port, site, e, e.Label);
            }
            foreach (var e in ssh)
                if (NamedPrivateIp(e) is { } ip) Addresses.AddHidden(ip, new[] { d.SshPort, e.Port }.Distinct(), KnownSite(e), e, IpKey(e.EffectiveAddress));
        }
    }
}
