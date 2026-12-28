using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// ImportMerge: 표에 적힌 점프 서버를 어느 서버로 연결할지. 사설 IP 가 겹치는 다른 지점의 배스천에 연결하면 그 지점의 서버에 로그인하게 되므로,
/// 같은 지점의 것인지 확신할 수 없으면 연결하지 않고 "여러 곳" 으로 알린다.
/// 원칙: 공인 IP 까지 같은 점프 서버만 그대로 믿는다. 다른 지점이라는 근거(사설 IP 겹침 · 다른 NAT)가 있으면 비우고(Other), 겹치지는 않지만 한 지점이라는 근거가
/// 약하면(같은 대역의 NAT 가 둘 · 고객사 열의 값이 다름 · 사설 IP 로 적은 점프 서버를 목록에서만 찾음 · 이름으로 적은 점프 서버를 거치는 서버끼리 겹침) 연결하되 체크를 끄고 같은 줄에 알린다(Unsure). 모든 경로(이름 · 사설 IP · 공인 IP:포트 · 목록의 배스천)를 JumpSites.Judge 하나로 판정한다
/// </summary>
public static partial class ImportMerge
{
    /// <summary>찾은 점프 서버 (가져온 ImportedHost · 목록의 HostEntry). null = 없거나 어느 것인지 모름. SameSite = 거칠 줄과 공인 IP 까지 같음, ByPrivateIp = 이름 · 공인 주소가 아니라 사설 IP 로 적음 (이름이 그 IP 인 서버를 찾았어도)</summary>
    private readonly record struct JumpPick(object? Target, bool SameSite, bool ByPrivateIp)
    {
        /// <summary>주소로 찾았고, 포트를 적었거나 SSH 기본 포트의 서버다</summary>
        public bool Standard { get; init; }
        /// <summary>사설 IP 가 같은 다른 이름의 배스천이 또 있다 (목록에서는 포트가 같거나 적지 않았을 때, 표에서는 적지 않은 포트만 다를 때) — 연결하더라도 어느 배스천을 거치는 서버인지 견줄 때 쓰지 않는다</summary>
        public bool Twins { get; init; }
        /// <summary>고른 서버의 포트가 적은 것 · 뜻한 것과 다를 수 있다 — 연결하되 체크를 끈다</summary>
        public PortDoubt OtherPort { get; init; }
    }

    /// <summary>
    /// 점프 서버의 포트가 의심스러운 까닭. InList = 포트를 적지 않았고 표에는 기본 포트가 아닌 서버 하나뿐인데 목록에 같은 주소 · 다른 포트의 서버가 또 있음,
    /// InTable = 포트를 적지 않은 호스트명이라 목록의 기본 포트 서버로 연결하는데 표에 포트가 다른 서버가 있음, Written = 이름으로 찾은 서버의 포트가 적은 포트와 다름
    /// </summary>
    private enum PortDoubt { None, InList, InTable, Written }

    // ───────── 이름으로 찾기 ─────────

    /// <summary>이름 색인에 넣는다 — 이름만으로도, 이름 · 포트("bastion:2222")로도 찾게</summary>
    private static void AddNamed<T>(SiteMap<T> names, string name, Site site, T value, ServerId id, IEnumerable<int> ports) where T : class
    {
        names.Add(name, site, value, id);
        foreach (var p in ports) names.Add(NamePort(name, p), site, value, id);
    }

    /// <summary>이름 · 포트의 키 (이름에는 줄바꿈이 없다)</summary>
    private static string NamePort(string name, int port) => name + "\n:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>이 줄의 서버에 접속하는 포트로 적을 수 있는 값: 등록할 포트, 외부 포트, 외부 포트로 등록하는 줄이면 내부 포트</summary>
    private static IEnumerable<int> JumpPortsOf(ImportedHost h, ImportDefaults d)
    {
        var ports = new List<int> { h.Port ?? SplitHostPort(h.Address).Port ?? d.SshPort };
        if (h.OuterPort is { } outer) ports.Add(outer);
        if (h.PublicPort == true || h.PrivateAddress != null) ports.Add(h.PrivatePort ?? d.SshPort);
        return ports.Distinct();
    }

    /// <summary>점프 서버 표기를 이름으로 찾는다: 적은 값 그대로 → 이름 · 포트 → 이름. wrongPort = 이름은 있지만 적은 포트의 서버가 아님</summary>
    private static bool FindByName<T>(SiteMap<T> names, string spec, string site, out T? value, out bool sameSite, out bool wrongPort) where T : class
    {
        wrongPort = false;
        if (names.TryFind(spec.Trim(), site, out value, out sameSite)) return true;
        var (host, port) = ParseJumpSpec(spec);
        if (host.Length == 0 || (port is { } p && names.TryFind(NamePort(host, p), site, out value, out sameSite))) return host.Length > 0;
        if (!names.TryFind(host, site, out value, out sameSite)) return false;
        wrongPort = port != null;
        return true;
    }

    /// <summary>
    /// 점프 서버로 쓸 호스트를 찾는다: 표에서 공인 IP 까지 같은 것 → 목록에서 공인 IP 까지 같은 것 → 표 → 목록.
    /// site = 이 점프 서버를 거칠 줄의 공인 IP ("" = 모름). 이름 · 주소가 같은 서버가 여러 곳에 있으면 같은 곳의 것만 고른다.
    /// aliasFirst = 표의 이름이 언제나 먼저 (ImportedHost.JumpAliasFirst)
    /// </summary>
    private static JumpPick ResolveJumpTarget(string spec, string site, bool aliasFirst, SiteMap<ImportedHost> names, AddressMap<ImportedHost> addresses, SshLookup existingSsh)
    {
        spec = spec.Trim();
        var (host, port) = ParseJumpSpec(spec);
        var byPrivateIp = IsPrivateIp(host);
        // IP 로 적은 점프 서버는 주소로 먼저 찾는다. 이름이 그 IP 인 다른 서버로 찾아도 사설 IP 로 적은 것이다
        var address = addresses.Find(host, port, site);
        ImportedHost? t = null;
        var (here, wrongPort) = (false, false);
        var byName = !(IsIpLiteral(host) && address != null) && FindByName(names, spec, site, out t, out here, out wrongPort);
        if (byName) t = aliasFirst ? t : OnlyOne(t, address);
        else if (address is { } a) (t, here) = (a.Value, a.SameSite);
        var found = byName || address != null;
        if (found && here && !wrongPort) return new JumpPick(t, true, byPrivateIp);
        var listed = ResolveJump(spec, site, existingSsh);
        // 표에서 이름은 찾았지만 적은 포트의 서버가 아니면, 적은 포트의 서버가 목록에 있을 때 그것이다. 어느 쪽이든 체크를 끈다
        if (wrongPort && t != null) return (listed is { Target: not null, OtherPort: PortDoubt.None } ? listed : new JumpPick(t, here, byPrivateIp)) with { OtherPort = PortDoubt.Written };
        // 공인 IP · 호스트명을 포트 없이 적었는데 표에는 다른 포트의 서버만 있고 목록에 SSH 기본 포트의 서버가 있으면 그것이다 (사설 IP 는 다른 지점의 것일 수 있어 표가 먼저다)
        var otherPort = !byName && !byPrivateIp && address is { Standard: false } && listed is { Standard: true, Target: not null };
        if (otherPort && !IsIpLiteral(host)) return listed with { OtherPort = PortDoubt.InTable };   // 공인 IP 하나를 포트로 나눠 쓰는 NAT 와 달리, 호스트명은 배스천의 포트를 옮긴 표일 수 있다
        if (!found || otherPort || listed is { SameSite: true, Target: not null }) return listed;
        var unsure = !byName && t != null && address is { Standard: false } && addresses.HasOther(host, existingSsh.Addresses);
        return new JumpPick(t, false, byPrivateIp) { OtherPort = unsure ? PortDoubt.InList : PortDoubt.None, Twins = unsure || (!byName && address is { PortTwins: true }) };
    }

    /// <summary>고른 점프 서버를 얼마나 믿을 수 있는가: Exact = 같은 지점임이 확실함, Sure = 다른 지점이라는 근거가 없음, Unsure = 연결하되 체크를 끄고 알림, Other = 비움</summary>
    private enum JumpTrust { Exact, Sure, Unsure, Other }

    /// <summary>
    /// 표의 줄마다 고른 점프 서버를 모아 보고, 다른 지점의 것일 수 있는 연결을 가려낸다. 표의 줄과 목록의 호스트를 똑같이 본다
    /// (지점별로 나눠 가져와도 한 표로 가져온 것과 판정이 같게). 거칠 줄과 공인 IP 까지 같은 점프 서버는 언제나 믿고, 나머지는 점프 서버마다 따로 판정한다:
    /// 사설 IP 로 적은 점프 서버는 지점마다 있을 수 있어, 배스천이 다른 NAT 뒤에 있거나(NAT 공인 IP = 지점) 그것을 거칠 줄들의 NAT 가 둘 이상이거나
    /// 거칠 줄들 사이에 사설 IP 가 겹치면 어느 지점의 것인지 모른다. 이름 · 공인 주소로 적은 점프 서버는 여러 지점이 함께 쓰는 것일 수 있어 두 지점의 사설 IP 가 실제로 겹칠 때만 가려낸다.
    /// 배스천이 공인 IP 를 혼자 쓰고 줄들의 NAT 가 하나(또는 모두 배스천과 같은 공인 대역)면 한 지점의 표다
    /// </summary>
    private sealed class JumpSites
    {
        /// <summary>표의 줄이나 목록의 호스트 하나. Ip = 사설 IP · 호스트명, Site = 공인 IP ("" = 모름), Via = 거치는 점프 서버의 키 (null = 없거나 모름), Row = 줄 번호 (-1 = 목록), Group = 그룹, Place = 고객사 · 지점 열의 값</summary>
        private sealed record Server(string Ip, string Site, string Name, string? Via, int Row, HostEntry? Listed, Protocol Protocol = Protocol.Ssh, string Group = "", string Place = "");

        /// <summary>점프 서버 하나와 그것을 거칠 줄들</summary>
        private sealed class Target
        {
            public required string Key, Ip, Site, Name;
            public HostEntry? Listed;
            public int Row = -1;            // 표에서 고른 줄 (-1 = 목록에서만 찾음)
            public string Place = "";       // 고객사 · 지점 열의 값
            public string Network => Ip.Length > 0 ? Ip : Key;   // 사설 IP 가 같은 배스천들은 표만으로 구별되지 않아 한 망처럼 본다
            public readonly HashSet<string> Nats = new(StringComparer.Ordinal);     // 배스천과 거칠 서버들의 NAT 공인 IP
            public readonly HashSet<string> Linked = new(StringComparer.Ordinal);   // 목록에서 이미 이 배스천을 거치는 서버들의 NAT 공인 IP
            public readonly HashSet<string> Ips = new(StringComparer.Ordinal);      // 거칠 줄들의 사설 IP
            public readonly HashSet<int> OverlapRows = new();                       // 사설 IP 가 같은 다른 이름의 서버가 있는데 한쪽의 공인 IP 를 모르는 줄
            public readonly Dictionary<string, bool> NameOverlaps = new(StringComparer.Ordinal);   // 지점 → 이 배스천의 다른 지점과 사설 IP 가 겹치는가
            public readonly HashSet<string> NameIps = new(StringComparer.Ordinal);  // 이름 · 공인 주소로 적은 줄들의 사설 IP
            public readonly HashSet<int> UnsureRows = new();   // 같은 서버를 한 번 더 적은 것인지 다른 지점의 서버인지 모르는 줄
            public bool NameOverlap;   // 그 줄들 가운데 사설 IP 가 같은 다른 서버가 있음
            public bool Mixed, Far, Overlap;   // Mixed = 사설 IP 로 적은 줄 가운데 다른 NAT 의 것이 있음, Far = 이 망에 있을 수 있는 서버 가운데 공인 대역이 배스천과 다르거나(배스천의 것을 몰라도) 다른 NAT 뒤에 있는 것이 있음, Overlap = 사설 IP 가 같은 두 지점의 서버가 이 배스천을 거침
        }

        private const int MaxSameIp = 32;   // 사설 IP 하나를 이보다 많은 서버가 쓰면 비교하지 않고 겹친 것으로 본다

        private readonly IReadOnlyList<ImportedHost> _rows;
        private readonly JumpPick[] _picks;
        private readonly HashSet<string> _nats;
        private readonly Func<ImportedHost, HostEntry?> _findListed;
        private readonly Dictionary<object, int> _rowOf = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, HostEntry?> _listedOf = new(StringComparer.Ordinal);   // 배스천 줄의 키(R…) → 그 키를 쓰는 줄 가운데 하나가 맞은 목록의 호스트 (서로 다른 호스트가 둘이면 null)
        private readonly int[] _runs;   // 줄 → 이름이 같은 줄이 이어지는 묶음의 번호
        private readonly HashSet<string> _doubled = new(StringComparer.Ordinal);   // 이름 · 사설 IP 가 같고 공인 IP 만 다른 서버가 둘 이상인 공인 대역
        private bool _placesMatter;
        private readonly HashSet<string> _places = new(StringComparer.OrdinalIgnoreCase);   // 점프 서버가 아닌 줄의 고객사 · 지점 값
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
            _runs = new int[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                _rowOf[rows[i]] = i;
                if (InferProtocol(rows[i]) == Protocol.Ssh && AddressError(rows[i]) == null && OwnListed(rows[i]) is { } known)
                    _listedOf[RowKey(rows[i])] = !_listedOf.TryGetValue(RowKey(rows[i]), out var before) || ReferenceEquals(before, known) ? known : null;
                if (i > 0) _runs[i] = _runs[i - 1] + (SameLabel(CleanText(rows[i].Name), CleanText(rows[i - 1].Name)) ? 0 : 1);
            }
            foreach (var e in existing)
                if (SiteOf(e) is { Shared: true } site) _nats.Add(site.Ip);   // 앞서 가져올 때 NAT 로 본 공인 IP

            for (var i = 0; i < rows.Count; i++)
            {
                var target = picks[i].Target is { } t ? TargetOf(t) : null;
                var p = PairOf(origins[i]);
                var (ip, site) = (p.Private ?? p.Public, p.Private == null ? "" : p.Public);
                if (ip.Length > 0 && !IsPublicIp(ip)) AddServer(new Server(ip, site, CleanText(origins[i].Name).Trim(), target?.Key, i, null, InferProtocol(rows[i]), CleanText(rows[i].Group).Trim(), rows[i].Place ?? ""));
                var own = SiteOfRow(i);
                if (own.Length > 0) AddBlock(target?.Network ?? "", own);
                if (target == null) continue;
                if (ip.Length > 0) (picks[i].ByPrivateIp ? target.Ips : target.NameIps).Add(ip);
                if (picks[i].SameSite) continue;
                if (IsNat(own)) target.Nats.Add(own);
                target.Mixed |= picks[i].ByPrivateIp && IsOtherNat(target, own);
            }
            var bastions = _targets.Values.Where(t => t.Row >= 0).Select(t => t.Row).ToHashSet();
            for (var i = 0; i < rows.Count; i++)
                if (rows[i].Place is { Length: > 0 } place && !bastions.Contains(i)) _places.Add(place);
            _placesMatter = _targets.Values.Any(t => _places.Contains(t.Place));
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
            FindDoubled();
            var free = _byIp.Where(x => x.Value.Count(s => s.Via == null && s.Listed == null) > 1).Select(x => x.Key).ToList();
            foreach (var t in _targets.Values)
            {
                foreach (var ip in t.NameIps) FindNameOverlaps(t, ip);
                foreach (var ip in t.NameIps.Union(t.Ips)) FindUnsure(t, ip);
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

        /// <summary>
        /// 점프 서버의 키 — 표의 줄과 목록의 호스트가 같은 서버면 같은 값. 사설 · 공인 IP 가 같은 배스천 줄들은 한 줄만 등록되므로(나머지는 중복) 언제나 같은 키다:
        /// 그 가운데 하나가 이미 목록에 있으면 모두 그 호스트의 키를 쓴다 — 갈라지면 처음 가져올 때 보인 겹침 · 고객사 차이가 같은 표를 다시 가져올 때 보이지 않는다.
        /// 저마다 다른 목록의 호스트와 맞은 줄은 이름으로 가려 연결하므로 다른 키다. 목록의 호스트가 이 줄에 없는 공인 IP 를 알고 이름도 다르면(IsMaybeOtherBastion)
        /// 이 표에서 등록된 배스천이 아니라 다른 지점의 것일 수 있어 그 키를 빌리지 않는다 — 빌리면 두 배스천이 하나로 보여, 주소로 적은 점프 서버를 의심하지 않게 된다
        /// </summary>
        private string KeyOf(ImportedHost h, out HostEntry? listed)
        {
            listed = OwnListed(h) ?? (_listedOf.GetValueOrDefault(RowKey(h)) is { } lent && !IsMaybeOtherBastion(h, lent) ? lent : null);
            return listed != null ? ListedKey(listed.Id) : RowKey(h);
        }

        private static string RowKey(ImportedHost h)
        {
            var p = PairOf(h);
            return "R" + IpKey(h.PrivateAddress ?? p.Private ?? p.Public) + "|" + KnownSite(h).Ip;
        }

        /// <summary>이 배스천 줄과 같은 목록의 호스트. 주소만 같고 이름이 다른 호스트는 다른 지점의 것일 수 있어, 이름이나 공인 IP 까지 같을 때만 같은 배스천으로 본다. 이름이 없는 줄은 공인 IP 를 한쪽만 알 때(IsMaybeOtherBastion)만 빼고 같다고 본다</summary>
        private HostEntry? OwnListed(ImportedHost h)
        {
            var name = CleanText(h.Name).Trim();
            return _findListed(h) is { } listed && ((!IsMaybeOtherBastion(h, listed) && (IsNamed(listed, name) || IsAddressOnly(h)))
                || (KnownSite(listed).Ip is { Length: > 0 } ip && ip == KnownSite(h).Ip)) ? listed : null;
        }

        private Target TargetOf(object pick)
        {
            var listed = pick as HostEntry;
            var row = pick as ImportedHost;
            var key = row != null ? KeyOf(row, out listed) : ListedKey(listed!.Id);
            if (_targets.TryGetValue(key, out var t))
            {
                if (row != null && t.Row < 0) SetRow(t, row);
                return t;
            }
            var site = row != null && KnownSite(row).Ip is { Length: > 0 } own ? own : listed != null ? KnownSite(listed).Ip : "";
            var ip = row == null ? IpKey(listed!.PrimaryAddress) : PairOf(row) is var p ? IpKey(row.PrivateAddress ?? (p.PublicFirst ? p.Private : SplitHostPort(row.Address).Host)) : "";
            t = _targets[key] = new Target { Key = key, Ip = IsPublicIp(ip) ? "" : ip, Site = site, Name = row != null ? CleanText(row.Name).Trim() : listed!.Label.Trim(), Listed = listed };
            if (IsNat(site)) t.Nats.Add(site);
            if (row != null) SetRow(t, row);
            return t;

            void SetRow(Target x, ImportedHost h) => (x.Row, x.Place) = (_rowOf.GetValueOrDefault(h, -1), h.Place ?? "");
        }

        /// <summary>
        /// 이 배스천의 망에 있을 수 있는 서버인가: 이 배스천(사설 IP 가 같은 배스천 포함)을 거치거나, 표에서 점프 서버가 없거나 모르는 줄.
        /// 표에서 다른 배스천을 거치는 서버는 대개 다른 망이라 사설 IP 가 같아도 되지만, 거칠 줄의 공인 대역이 배스천과 다르거나(far) 그 서버가 배스천과 공인 · 사설 대역이 모두 같으면 이 망의 서버일 수 있다.
        /// 목록에서 점프 서버가 없는 호스트는 배스천을 목록에서만 찾았고 공인 IP 가 같은 대역일 때만 (무관한 지점의 호스트가 새 표의 판정을 바꾸지 않게, 배스천 줄이 있는 표는 처음 가져올 때와 판정이 같게)
        /// </summary>
        private bool Belongs(Server s, Target t, bool far)
        {
            var known = s.Site.Length > 0 && t.Site.Length > 0;
            if (s.Via == null) return s.Listed == null || (t.Row < 0 && known && SameBlock(s.Site, t.Site));
            if (s.Via == t.Key) return true;
            return s.Listed == null && (_targets[s.Via].Network == t.Network || (known && (far || (SameBlock(s.Site, t.Site) && SameBlock(s.Ip, t.Ip)))));
        }

        /// <summary>배스천을 거칠 줄과 사설 IP 가 같은 다른 서버를 찾는다</summary>
        private void FindOverlaps(Target t, string ip)
        {
            var all = _byIp.GetValueOrDefault(ip) ?? new List<Server>();
            var far = t.Site.Length > 0 && all.Exists(s => s.Via == t.Key && s.Site.Length > 0 && !SameBlock(s.Site, t.Site));
            // 이름 · 공인 IP 가 같은 줄은 한 번만 본다
            var servers = new Dictionary<(string, string, bool), List<Server>>();
            foreach (var s in all)
            {
                if (!Belongs(s, t, far)) continue;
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

        /// <summary>이름 · 공인 주소로 적은 점프 서버를 함께 거치는 서버들의 사설 IP 가 겹치는가 (한 점프 서버로는 둘 중 하나에만 닿는다)</summary>
        private void FindNameOverlaps(Target t, string ip)
        {
            var via = _byIp.GetValueOrDefault(ip)?.Where(s => s.Via == t.Key).DistinctBy(s => (s.Name.ToLowerInvariant(), s.Site, s.Listed != null)).Take(MaxSameIp + 1).ToList();
            if (via == null) return;
            t.NameOverlap |= via.Count > MaxSameIp;
            for (var i = 0; i < via.Count && !t.NameOverlap; i++)
                for (var j = i + 1; j < via.Count; j++) t.NameOverlap |= via[i].Site.Length > 0 && via[j].Site.Length > 0 && AreDifferent(via[i], via[j]);
        }

        /// <summary>
        /// 이 배스천을 거치는 앞 줄 · 목록의 호스트와 사설 IP 가 같은데 다른 서버라고 볼 근거는 없는 줄: 이름이 같고 공인 IP 만 다르거나(VIP), 목록의 호스트가 이름이 다르고 공인 IP 를 모름
        /// </summary>
        private void FindUnsure(Target t, string ip)
        {
            var via = _byIp.GetValueOrDefault(ip)?.Where(s => s.Via == t.Key).Take(MaxSameIp + 1).ToList();
            if (via is not { Count: > 1 and <= MaxSameIp }) return;
            foreach (var s in via.Where(s => s.Row >= 0 && s.Site.Length > 0))
                if (via.Exists(o => (o.Listed != null || o.Row < s.Row) && o.Site != s.Site && (o.Listed != null || o.Site.Length > 0)
                    && SameLabel(s.Name, o.Name) == (o.Site.Length > 0) && !AreDifferent(s, o))) t.UnsureRows.Add(s.Row);
        }

        /// <summary>공인 대역마다 이름 · 사설 IP 가 같고 공인 IP 만 다른 서버를 센다. 하나면 한 서버를 VIP 마다 적은 것이지만, 여럿이면 이름 규칙 · 사설 대역이 같은 두 지점의 표일 수 있다</summary>
        private void FindDoubled()
        {
            var one = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (ip, servers) in _byIp)
            {
                if (servers.Count < 2) continue;
                foreach (var g in servers.Where(s => s.Site.Length > 0 && !s.Site.Contains(':')).GroupBy(s => (s.Name.ToLowerInvariant(), Block(s.Site))))
                    if (g.Select(s => s.Site).Distinct().Skip(1).Any() && !one.TryAdd(g.Key.Item2, ip) && one[g.Key.Item2] != ip) _doubled.Add(g.Key.Item2);
            }
        }

        private static string Block(string ip) => ip[..(ip.LastIndexOf('.') + 1)];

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
            var self = new Server(t.Ip, t.Site, t.Name, t.Key, t.Row, null, Place: t.Place);
            foreach (var s in _byIp.GetValueOrDefault(t.Ip) ?? new List<Server>())
                if (s.Listed == null && (s.Via == null || s.Via == t.Key) && (AreDifferent(self, s) || (s.Site != t.Site && IsUnnamed(_rows[s.Row]))) && KeyOf(_rows[s.Row], out _) != t.Key) { t.Overlap = true; return; }
        }

        /// <summary>
        /// 사설 IP 가 같은 두 서버가 다른 지점의 서버인가. 이름 · 그룹이 같고 공인 IP 가 같은 대역이면 서비스마다 VIP 를 적은 한 서버일 수 있다(MayBeOneServer),
        /// 이름이 같고 한쪽만 공인 IP 를 모르면 같은 서버를 두 번 적은 것일 수 있다. 목록의 호스트와는 등록할 때와 같은 기준(IsOtherSite)으로 본다
        /// </summary>
        private bool AreDifferent(Server a, Server b)
        {
            if (a.Site == b.Site) return false;
            var sameName = SameLabel(a.Name, b.Name);
            if (a.Site.Length > 0 && b.Site.Length > 0 && sameName && !IsUnnamed(a.Name) && MayBeOneServer(a, b)) return false;
            if (a.Listed != null && b.Listed != null) return false;
            if ((a.Listed ?? b.Listed) is { } e)
            {
                var row = a.Listed == null ? a : b;
                return row.Site.Length > 0 && IsOtherSite(new Site(row.Site, IsNat(row.Site)), row.Name, row.Ip, e);
            }
            return (a.Site.Length > 0 && b.Site.Length > 0) || !sameName || OtherPlace(a.Place, b.Place);
        }

        /// <summary>
        /// 이름 · 사설 IP 가 같고 공인 IP 만 다른 두 줄이 한 서버(VIP 여러 개)일 수 있는가. 같은 대역의 두 지점이 이름 규칙 · 사설 대역까지 같을 수 있어, 그 반대 근거가 하나라도 있으면 아니다:
        /// 그룹이나 고객사 · 지점 열의 값이 다름, 두 공인 IP 를 모두 여러 서버가 함께 씀(NAT = 지점), 표에서 떨어져 있음(VIP 를 나눠 적은 줄은 붙어 있다), 그런 서버가 둘 이상
        /// </summary>
        private bool MayBeOneServer(Server a, Server b)
        {
            if (!IsOneServer(a.Site, b.Site)) return false;
            if (a.Listed == null && b.Listed == null && (a.Group != b.Group || OtherPlace(a.Place, b.Place))) return false;
            if (a.Site.Contains(':') != b.Site.Contains(':')) return true;   // IPv4 · IPv6 짝
            return !(IsNat(a.Site) && IsNat(b.Site)) && !_doubled.Contains(Block(a.Site)) && (a.Row < 0 || b.Row < 0 || _runs[a.Row] == _runs[b.Row]);
        }

        /// <summary>고객사 · 지점 열의 값이 다른가. 표의 점프 서버들이 자기 값을 다른 줄과 함께 쓰지 않으면("공통") 여러 고객이 함께 쓰는 점프 서버라 보지 않는다</summary>
        private bool OtherPlace(string a, string b) => a.Length > 0 && b.Length > 0 && !a.Equals(b, StringComparison.OrdinalIgnoreCase) && _placesMatter;

        /// <summary>줄의 고객사 · 지점 값이 고른 점프 서버의 값과 다른가. 점프 서버의 값을 점프 서버가 아닌 줄도 쓸 때만 본다 (아무도 쓰지 않는 "공통" 은 여러 고객이 함께 쓰는 점프 서버)</summary>
        private bool IsOtherPlace(int row, Target t) =>
            _rows[row].Place is { Length: > 0 } place && !place.Equals(t.Place, StringComparison.OrdinalIgnoreCase) && _places.Contains(t.Place);

        /// <summary>이 지점(NAT)의 사설 IP 가 이 배스천을 쓰는 다른 지점과 겹치는가. 이름까지 같으면 서비스마다 VIP 를 적은 표일 수 있어 세지 않는다 (공인 대역이 같은 NAT 둘이거나, 배스천과 같은 지점인데 공인 대역이 다를 때는 센다)</summary>
        private bool OverlapsByName(Target t, string site)
        {
            if (t.NameOverlaps.TryGetValue(site, out var yes)) return yes;
            foreach (var (ip, name) in _bySite.GetValueOrDefault(site) ?? new Dictionary<string, string>())
            {
                yes = _sitesOfIp[ip].Exists(o => o.Site != site && t.Nats.Contains(o.Site)
                    && (!SameName(o.Name, name) || (o.Site == t.Site && !IsOneServer(o.Site, site)) || (IsNat(site) && IsNat(o.Site) && SameBlock(o.Site, site))));
                if (yes) break;
            }
            return t.NameOverlaps[site] = yes;
        }

        /// <summary>이름 · 사설 IP 가 같은 서버의 두 공인 IP 가 한 서버의 것인가 (같은 대역이거나 IPv4 · IPv6 짝)</summary>
        private static bool IsOneServer(string a, string b) => a.Contains(':') != b.Contains(':') || SameBlock(a, b);

        /// <summary>
        /// 이 줄이 고른 점프 서버를 얼마나 믿을 수 있는가 — 점프 서버를 적은 방법과 관계없이 이 함수 하나로 정한다.
        /// maybeSame = 앞 줄이나 목록의 호스트와 이름 · 주소가 같고 공인 IP 만 다른 줄: 같은 서버면 등록하지 않으므로, 등록한다면 다른 지점의 서버다
        /// </summary>
        public JumpTrust Judge(int row, bool maybeSame = false)
        {
            var pick = _picks[row];
            if (pick.Target is not { } target) return JumpTrust.Other;
            if (pick.SameSite) return JumpTrust.Exact;
            var (t, site) = (TargetOf(target), SiteOfRow(row));
            if (t.Linked.Count == 1 && t.Linked.Contains(site)) return JumpTrust.Exact;   // 이 지점의 다른 서버가 목록에서 이미 이 배스천을 거친다 (그런 지점이 하나뿐일 때만)
            if (maybeSame) return JumpTrust.Other;
            if (!pick.ByPrivateIp)
                return site.Length > 0 && OverlapsByName(t, site) ? JumpTrust.Other : t.NameOverlap || t.UnsureRows.Contains(row) || IsOtherPlace(row, t) ? JumpTrust.Unsure : JumpTrust.Sure;
            if (t.Overlap || t.OverlapRows.Contains(row)) return JumpTrust.Other;
            // 표에 두 망이 있어도, 배스천과 공인 대역이 같은 줄은 그 대역 안에서 겹치지 않았으면 믿는다
            if (_nearNetworks || ((_twoNetworks || (_maybeTwoNetworks && t.Far)) && !SameBlock(site, t.Site))) return JumpTrust.Other;
            // 공인 IP 를 모르는 줄은 같은 점프 서버를 적은 다른 줄의 지점이 어긋나면 함께 비운다
            if (IsOtherNat(t, site) || (site.Length == 0 && (t.Mixed || _bastionSites[t.Network].Count > 1))) return JumpTrust.Other;
            var place = _rows[row].Place ?? "";
            if (t.Nats.Count > 1 && (IsNat(t.Site) || !t.Nats.All(n => SameBlock(n, t.Site)))) return JumpTrust.Other;
            // 같은 대역의 NAT 가 둘이면 한 지점인지 두 지점인지 모른다 — 고객사 · 지점 열의 값이 배스천과 같으면 한 지점으로 본다.
            // 배스천이 표에 없고 목록에서 사설 IP 로만 찾았으면(Row < 0) 앞서 가져온 다른 지점의 것일 수 있다 — 그 지점의 줄이 등록되지 않았으면 겹침도 보이지 않는다
            return t.Row < 0 || IsOtherPlace(row, t) || t.UnsureRows.Contains(row) || (t.Nats.Count > 1 && (place.Length == 0 || !place.Equals(t.Place, StringComparison.OrdinalIgnoreCase))) ? JumpTrust.Unsure : JumpTrust.Sure;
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
