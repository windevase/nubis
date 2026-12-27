using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// ImportMerge: 표에 적힌 점프 서버를 어느 서버로 연결할지. 사설 IP 가 겹치는 다른 지점의 배스천에 연결하면 그 지점의 서버에 로그인하게 되므로,
/// 같은 지점의 것인지 확신할 수 없으면 연결하지 않고 "여러 곳" 으로 알린다
/// </summary>
public static partial class ImportMerge
{
    /// <summary>찾은 점프 서버 (가져온 ImportedHost · 목록의 HostEntry). null = 없거나 어느 것인지 모름. SameSite = 거칠 줄과 공인 IP 까지 같음, ByPrivateIp = 이름 · 공인 주소가 아니라 사설 IP 로 찾음</summary>
    private readonly record struct JumpPick(object? Target, bool SameSite, bool ByPrivateIp);

    /// <summary>
    /// 점프 서버로 쓸 호스트를 찾는다: 표에서 공인 IP 까지 같은 것 → 목록에서 공인 IP 까지 같은 것 → 표 → 목록.
    /// site = 이 점프 서버를 거칠 줄의 공인 IP ("" = 모름). 이름 · 주소가 같은 서버가 여러 곳에 있으면 같은 곳의 것만 고른다
    /// </summary>
    private static JumpPick ResolveJumpTarget(string spec, string site, SiteMap<ImportedHost> imported, SshLookup existingSsh)
    {
        spec = spec.Trim();
        var (host, port) = ParseJumpSpec(spec);
        var byName = imported.TryFind("n:" + spec, site, out var t, out var here) || (host.Length > 0 && imported.TryFind("n:" + host, site, out t, out here));
        var found = byName || (host.Length > 0 && imported.TryFind("a:" + (port is { } p ? PortKey(host, p) : host), site, out t, out here));
        var byPrivateIp = !byName && IsPrivateIp(host);
        if (found && here) return new JumpPick(t, true, byPrivateIp);
        var listed = ResolveJump(spec, site, existingSsh);
        return !found || listed is { SameSite: true, Target: not null } ? listed : new JumpPick(t, false, byPrivateIp);
    }

    private static bool IsPrivateIp(string address) => System.Net.IPAddress.TryParse(address, out _) && !IsPublicIp(address);

    /// <summary>
    /// 표의 줄마다 고른 점프 서버를 모아 보고, 다른 지점의 것일 수 있는 연결을 가려낸다. 표의 줄과 목록의 호스트를 똑같이 본다
    /// (지점별로 나눠 가져와도 한 표로 가져온 것과 판정이 같게). 거칠 줄과 공인 IP 까지 같은 점프 서버는 언제나 믿고, 나머지는 점프 서버마다 따로 판정한다:
    /// 사설 IP 로 적은 점프 서버는 지점마다 있을 수 있어, 배스천이 다른 NAT 뒤에 있거나(NAT 공인 IP = 지점) 그것을 거칠 줄들의 NAT 가 둘 이상이거나
    /// 거칠 줄들 사이에 사설 IP 가 겹치면 어느 지점의 것인지 모른다. 이름 · 공인 주소로 적은 점프 서버는 여러 지점이 함께 쓰는 것일 수 있어 두 지점의 사설 IP 가 실제로 겹칠 때만 가려낸다.
    /// 배스천이 공인 IP 를 혼자 쓰고 줄들의 NAT 가 하나(또는 모두 배스천과 같은 공인 대역)면 한 지점의 표다
    /// </summary>
    private sealed class JumpSites
    {
        /// <summary>표의 줄이나 목록의 호스트 하나. Ip = 사설 IP · 호스트명, Site = 공인 IP ("" = 모름), Via = 거치는 점프 서버의 키 (null = 없거나 모름), Row = 줄 번호 (-1 = 목록), Group = 그룹</summary>
        private sealed record Server(string Ip, string Site, string Name, string? Via, int Row, HostEntry? Listed, Protocol Protocol = Protocol.Ssh, string Group = "");

        /// <summary>점프 서버 하나와 그것을 거칠 줄들</summary>
        private sealed class Target
        {
            public required string Key, Ip, Site, Name;
            public HostEntry? Listed;
            public string Network => Ip.Length > 0 ? Ip : Key;   // 사설 IP 가 같은 배스천들은 표만으로 구별되지 않아 한 망처럼 본다
            public readonly HashSet<string> Nats = new(StringComparer.Ordinal);     // 배스천과 거칠 서버들의 NAT 공인 IP
            public readonly HashSet<string> Linked = new(StringComparer.Ordinal);   // 목록에서 이미 이 배스천을 거치는 서버들의 NAT 공인 IP
            public readonly HashSet<string> Ips = new(StringComparer.Ordinal);      // 거칠 줄들의 사설 IP
            public readonly HashSet<int> OverlapRows = new();                       // 사설 IP 가 같은 다른 이름의 서버가 있는데 한쪽의 공인 IP 를 모르는 줄
            public readonly Dictionary<string, bool> NameOverlaps = new(StringComparer.Ordinal);   // 지점 → 이 배스천의 다른 지점과 사설 IP 가 겹치는가
            public bool Mixed, Far, Overlap;   // Mixed = 사설 IP 로 적은 줄 가운데 다른 NAT 의 것이 있음, Far = 이 망에 있을 수 있는 서버 가운데 공인 대역이 배스천과 다르거나(배스천의 것을 몰라도) 다른 NAT 뒤에 있는 것이 있음, Overlap = 사설 IP 가 같은 두 지점의 서버가 이 배스천을 거침
        }

        private const int MaxSameIp = 32;   // 사설 IP 하나를 이보다 많은 서버가 쓰면 비교하지 않고 겹친 것으로 본다

        private readonly IReadOnlyList<ImportedHost> _rows;
        private readonly JumpPick[] _picks;
        private readonly HashSet<string> _nats;
        private readonly Func<ImportedHost, HostEntry?> _findListed;
        private readonly Dictionary<string, List<string>> _blocks = new(StringComparer.Ordinal);   // Target.Network ("" = 점프 서버가 없거나 모르는 줄) → 그 줄들의 공인 IP (대역이 다른 것 둘까지만)
        private readonly Dictionary<string, HashSet<string>> _bastionSites = new(StringComparer.Ordinal);   // Target.Network → 그 사설 IP 를 쓰는 배스천들의 공인 IP
        private bool _twoNetworks, _nearNetworks, _maybeTwoNetworks;   // 점프 서버가 없는 줄들 사이에 사설 IP 가 겹침 (near = 공인 대역이 같음, maybe = 한쪽의 공인 IP 를 모름)
        private readonly Dictionary<string, Target> _targets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Server>> _byIp = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _bySite = new(StringComparer.Ordinal);   // 공인 IP → 그 뒤의 사설 IP → 이름
        private readonly Dictionary<string, List<(string Site, string Name)>> _sitesOfIp = new(StringComparer.Ordinal);   // 위의 반대

        /// <summary>origins = 공인 IP 를 빼기 전의 줄, rows · picks = 같은 순서의 등록할 줄 · 고른 점프 서버, findListed = 줄과 같은 서버로 볼 목록의 호스트</summary>
        public JumpSites(IReadOnlyList<ImportedHost> origins, IReadOnlyList<ImportedHost> rows, JumpPick[] picks, IReadOnlyList<HostEntry> existing,
            IReadOnlySet<string> shared, Func<ImportedHost, HostEntry?> findListed)
        {
            (_rows, _picks, _findListed) = (rows, picks, findListed);
            _nats = shared.ToHashSet(StringComparer.Ordinal);
            foreach (var e in existing)
                if (SiteOf(e) is { Shared: true } site) _nats.Add(site.Ip);   // 앞서 가져올 때 NAT 로 본 공인 IP

            for (var i = 0; i < rows.Count; i++)
            {
                var target = picks[i].Target is { } t ? TargetOf(t) : null;
                var p = PairOf(origins[i]);
                var (ip, site) = (p.Private ?? p.Public, p.Private == null ? "" : p.Public);
                if (ip.Length > 0 && !IsPublicIp(ip)) AddServer(new Server(ip, site, CleanText(origins[i].Name).Trim(), target?.Key, i, null, InferProtocol(rows[i]), CleanText(rows[i].Group).Trim()));
                var own = SiteOfRow(i);
                if (own.Length > 0) AddBlock(target?.Network ?? "", own);
                if (target == null) continue;
                if (ip.Length > 0 && picks[i].ByPrivateIp) target.Ips.Add(ip);
                if (picks[i].SameSite) continue;
                if (IsNat(own)) target.Nats.Add(own);
                target.Mixed |= picks[i].ByPrivateIp && IsOtherNat(target, own);
            }
            foreach (var t in _targets.Values)
            {
                if (!_bastionSites.TryGetValue(t.Network, out var sites)) _bastionSites[t.Network] = sites = new HashSet<string>(StringComparer.Ordinal);
                sites.Add(t.Site);
            }
            foreach (var e in existing)
            {
                var target = e.JumpHostId is { } id ? _targets.GetValueOrDefault(ListedKey(id)) : null;
                var site = KnownSite(e).Ip;
                if (target != null && IsNat(site)) { target.Nats.Add(site); target.Linked.Add(site); }
                if (IpKey(e.PrimaryAddress) is { Length: > 0 } ip && !IsPublicIp(ip))
                    AddServer(new Server(ip, site, e.Label.Trim(), e.JumpHostId is { } jump ? ListedKey(jump) : null, -1, e));
            }
            var free = _byIp.Where(x => x.Value.Count(s => s.Via == null && s.Listed == null) > 1).Select(x => x.Key).ToList();
            foreach (var t in _targets.Values)
            {
                if (t.Ips.Count == 0) continue;
                t.Far = new[] { "", t.Network }.Any(n => _blocks.GetValueOrDefault(n)?.Exists(x => !SameBlock(x, t.Site)) == true) || t.Nats.Any(n => n != t.Site);
                foreach (var ip in t.Ips) FindOverlaps(t, ip);
                if (t.Ip.Length > 0) FindTwin(t);
            }
            foreach (var ip in free) FindFreeOverlaps(_byIp[ip]);
        }

        private void AddBlock(string network, string site)
        {
            if (!_blocks.TryGetValue(network, out var list)) _blocks[network] = list = new List<string>(2);
            if (list.Count < 2 && !list.Exists(x => SameBlock(x, site))) list.Add(site);
        }

        private void AddServer(Server s)
        {
            if (!_byIp.TryGetValue(s.Ip, out var list)) _byIp[s.Ip] = list = new List<Server>(1);
            list.Add(s);
            if (s.Site.Length == 0) return;
            if (!_bySite.TryGetValue(s.Site, out var map)) _bySite[s.Site] = map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!map.TryAdd(s.Ip, s.Name)) return;
            if (!_sitesOfIp.TryGetValue(s.Ip, out var sites)) _sitesOfIp[s.Ip] = sites = new List<(string, string)>(1);
            sites.Add((s.Site, s.Name));
        }

        private bool IsNat(string site) => site.Length > 0 && _nats.Contains(site);

        /// <summary>배스천이 NAT 뒤에 있는데 이 줄은 그 NAT 의 것이 아닌가. 줄이 공인 IP 를 혼자 쓰고 대역이 같으면 한 지점에서 따로 받은 주소로 본다</summary>
        private bool IsOtherNat(Target t, string site) => site.Length > 0 && site != t.Site && IsNat(t.Site) && (IsNat(site) || !SameBlock(site, t.Site));

        private string SiteOfRow(int row) => KnownSite(_rows[row]).Ip;
        private static string ListedKey(Guid id) => "L" + id.ToString("N");

        /// <summary>점프 서버의 키 — 표의 줄과 목록의 호스트가 같은 서버면 같은 값</summary>
        private string KeyOf(ImportedHost h, out HostEntry? listed)
        {
            listed = _findListed(h);
            // 주소만 같고 이름이 다른 목록의 호스트는 다른 지점의 것일 수 있어, 이름이나 공인 IP 까지 같을 때만 같은 배스천으로 본다
            var name = CleanText(h.Name).Trim();
            if (listed != null && (listed.Label.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) || IsAddressName(name, h.Address)
                || (KnownSite(listed).Ip is { Length: > 0 } ip && ip == KnownSite(h).Ip))) return ListedKey(listed.Id);
            listed = null;
            var p = PairOf(h);
            return "R" + IpKey(h.PrivateAddress ?? p.Private ?? p.Public) + "|" + KnownSite(h).Ip;
        }

        private Target TargetOf(object pick)
        {
            var listed = pick as HostEntry;
            var row = pick as ImportedHost;
            var key = row != null ? KeyOf(row, out listed) : ListedKey(listed!.Id);
            if (_targets.TryGetValue(key, out var t)) return t;
            var site = row != null && KnownSite(row).Ip is { Length: > 0 } own ? own : listed != null ? KnownSite(listed).Ip : "";
            var ip = row == null ? IpKey(listed!.PrimaryAddress) : PairOf(row) is var p ? IpKey(row.PrivateAddress ?? (p.PublicFirst ? p.Private : SplitHostPort(row.Address).Host)) : "";
            t = _targets[key] = new Target { Key = key, Ip = IsPublicIp(ip) ? "" : ip, Site = site, Name = row != null ? CleanText(row.Name).Trim() : listed!.Label.Trim(), Listed = listed };
            if (IsNat(site)) t.Nats.Add(site);
            return t;
        }

        /// <summary>
        /// 이 배스천의 망에 있을 수 있는 서버인가: 이 배스천(사설 IP 가 같은 배스천 포함)을 거치거나, 표에서 점프 서버가 없거나 모르는 줄. 다른 배스천을 거치는 서버는 다른 망이라 사설 IP 가 같아도 된다.
        /// 목록에서 점프 서버가 없는 호스트는 목록의 배스천과 공인 IP 가 같은 대역일 때만 (무관한 지점의 호스트가 새 표의 판정을 바꾸지 않게)
        /// </summary>
        private bool Belongs(Server s, Target t) =>
            s.Via != null ? s.Via == t.Key || (s.Listed == null && _targets[s.Via].Network == t.Network)
            : s.Listed == null || (t.Listed != null && s.Site.Length > 0 && t.Site.Length > 0 && SameBlock(s.Site, t.Site));

        /// <summary>배스천을 거칠 줄과 사설 IP 가 같은 다른 서버를 찾는다</summary>
        private void FindOverlaps(Target t, string ip)
        {
            // 이름 · 공인 IP 가 같은 줄은 한 번만 본다
            var servers = new Dictionary<(string, string, bool), List<Server>>();
            foreach (var s in _byIp.GetValueOrDefault(ip) ?? new List<Server>())
            {
                if (!Belongs(s, t)) continue;
                var id = (s.Name.ToLowerInvariant(), s.Site, s.Listed != null);
                if (!servers.TryGetValue(id, out var same)) servers[id] = same = new List<Server>(1);
                same.Add(s);
            }
            if (servers.Count > MaxSameIp) { t.Overlap = true; return; }
            var groups = servers.Values.ToList();
            for (var i = 0; i < groups.Count; i++)
                for (var j = i + 1; j < groups.Count; j++)
                {
                    var (a, b) = (groups[i][0], groups[j][0]);
                    if ((a.Via == null && b.Via == null) || !AreDifferent(a, b)) continue;
                    // 한쪽의 공인 IP 를 모르면 한 서버를 서비스 이름으로 나눠 적은 것일 수 있다 — 종류 · 그룹이 같고 아는 공인 IP 가 모두 배스천과 같은 대역이면 그 줄들만 비운다
                    if ((a.Site.Length > 0 && b.Site.Length > 0) || t.Far || a.Protocol != b.Protocol || a.Group != b.Group) { t.Overlap = true; return; }
                    foreach (var s in groups[i].Concat(groups[j])) if (s.Row >= 0) t.OverlapRows.Add(s.Row);
                }
        }

        /// <summary>점프 서버가 없는 줄들 사이에 사설 IP 가 겹치면 어느 배스천의 망인지는 몰라도 표에 두 망이 있다</summary>
        private void FindFreeOverlaps(List<Server> servers)
        {
            var free = servers.Where(s => s.Via == null && s.Listed == null).DistinctBy(s => (s.Name.ToLowerInvariant(), s.Site)).Take(MaxSameIp + 1).ToList();
            if (free.Count > MaxSameIp) _twoNetworks = _nearNetworks = true;
            for (var i = 0; i < free.Count && !(_twoNetworks && _nearNetworks); i++)
                for (var j = i + 1; j < free.Count; j++)
                {
                    if (!AreDifferent(free[i], free[j])) continue;
                    if (free[i].Site.Length == 0 || free[j].Site.Length == 0) _maybeTwoNetworks = true;
                    else if (SameBlock(free[i].Site, free[j].Site)) _nearNetworks = true;
                    else _twoNetworks = true;
                }
        }

        /// <summary>배스천과 사설 IP 가 같은 다른 서버가 표에 있으면 어느 쪽이 배스천인지 모른다</summary>
        private void FindTwin(Target t)
        {
            var self = new Server(t.Ip, t.Site, t.Name, t.Key, -1, null);
            foreach (var s in _byIp.GetValueOrDefault(t.Ip) ?? new List<Server>())
                if (s.Listed == null && (s.Via == null || s.Via == t.Key) && AreDifferent(self, s) && KeyOf(_rows[s.Row], out _) != t.Key) { t.Overlap = true; return; }
        }

        /// <summary>
        /// 사설 IP 가 같은 두 서버가 다른 지점의 서버인가. 이름 · 그룹이 같고 공인 IP 가 같은 대역이면 서비스마다 VIP 를 적은 한 서버이고,
        /// 이름이 같고 한쪽만 공인 IP 를 모르면 같은 서버를 두 번 적은 것일 수 있다. 목록의 호스트와는 등록할 때와 같은 기준(IsOtherSite)으로 본다
        /// </summary>
        private bool AreDifferent(Server a, Server b)
        {
            if (a.Site == b.Site) return false;
            var sameName = a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase);
            if (a.Site.Length > 0 && b.Site.Length > 0 && sameName && a.Name.Length > 0 && !IsAddressName(a.Name, a.Ip)
                && (a.Group == b.Group || a.Listed != null || b.Listed != null) && IsOneServer(a.Site, b.Site)) return false;
            if (a.Listed != null && b.Listed != null) return false;
            if ((a.Listed ?? b.Listed) is { } e)
            {
                var row = a.Listed == null ? a : b;
                return row.Site.Length > 0 && IsOtherSite(new Site(row.Site, IsNat(row.Site)), row.Name, row.Ip, e);
            }
            return (a.Site.Length > 0 && b.Site.Length > 0) || !sameName;
        }

        /// <summary>이 지점의 사설 IP 가 이 배스천을 쓰는 다른 지점과 겹치는가. 이름까지 같으면 서비스마다 VIP 를 적은 표일 수 있어 세지 않는다 (배스천과 같은 지점이면 공인 대역이 다를 때는 센다)</summary>
        private bool OverlapsByName(Target t, string site)
        {
            if (t.NameOverlaps.TryGetValue(site, out var yes)) return yes;
            foreach (var (ip, name) in _bySite.GetValueOrDefault(site) ?? new Dictionary<string, string>())
            {
                yes = _sitesOfIp[ip].Exists(o => o.Site != site && t.Nats.Contains(o.Site)
                    && (!o.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || (o.Site == t.Site && !IsOneServer(o.Site, site))));
                if (yes) break;
            }
            return t.NameOverlaps[site] = yes;
        }

        /// <summary>이름 · 사설 IP 가 같은 서버의 두 공인 IP 가 한 서버의 것인가 (같은 대역이거나 IPv4 · IPv6 짝)</summary>
        private static bool IsOneServer(string a, string b) => a.Contains(':') != b.Contains(':') || SameBlock(a, b);

        /// <summary>이 줄이 고른 점프 서버가 다른 지점의 것일 수 있는가</summary>
        public bool IsDoubtful(int row)
        {
            var pick = _picks[row];
            if (pick is not { Target: { } target, SameSite: false }) return false;
            var (t, site) = (TargetOf(target), SiteOfRow(row));
            if (t.Linked.Count == 1 && t.Linked.Contains(site)) return false;   // 이 지점의 다른 서버가 목록에서 이미 이 배스천을 거친다 (그런 지점이 하나뿐일 때만)
            if (!pick.ByPrivateIp) return site.Length > 0 && OverlapsByName(t, site);
            if (t.Overlap || t.OverlapRows.Contains(row)) return true;
            // 표에 두 망이 있어도, 배스천과 공인 대역이 같은 줄은 그 대역 안에서 겹치지 않았으면 믿는다
            if (_nearNetworks || ((_twoNetworks || (_maybeTwoNetworks && t.Far)) && !SameBlock(site, t.Site))) return true;
            // 공인 IP 를 모르는 줄은 같은 점프 서버를 적은 다른 줄의 지점이 어긋나면 함께 비운다
            return IsOtherNat(t, site) || (site.Length == 0 && (t.Mixed || _bastionSites[t.Network].Count > 1)) || (t.Nats.Count > 1 && (IsNat(t.Site) || !t.Nats.All(n => SameBlock(n, t.Site))));
        }
    }

    /// <summary>두 공인 IP 가 같은 대역(IPv4 /24 · IPv6 /48)인가 — 한 회선 · 한 지점이 받은 주소일 가능성이 높다</summary>
    internal static bool SameBlock(string a, string b) => SamePrefix(a, b, 3, 6);

    /// <summary>두 IP 의 앞 v4 · v6 바이트가 같은가 (IPv4 와 IPv6 는 다름)</summary>
    internal static bool SamePrefix(string a, string b, int v4, int v6)
    {
        if (!System.Net.IPAddress.TryParse(a, out var x) || !System.Net.IPAddress.TryParse(b, out var y) || x.AddressFamily != y.AddressFamily) return false;
        var (p, q) = (x.GetAddressBytes(), y.GetAddressBytes());
        return p.AsSpan(0, p.Length == 4 ? v4 : v6).SequenceEqual(q.AsSpan(0, p.Length == 4 ? v4 : v6));
    }
}
