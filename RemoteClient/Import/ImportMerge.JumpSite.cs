using System;
using System.Collections.Generic;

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
    /// 표의 줄마다 고른 점프 서버를 모아 보고, 다른 지점의 것일 수 있는 연결을 가려낸다. 거칠 줄과 공인 IP 까지 같은 점프 서버는 언제나 믿는다.
    /// 여러 서버가 함께 쓰는 공인 IP(NAT)는 지점을 뜻하므로, 배스천과 그것을 거칠 줄들의 NAT 공인 IP 가 둘 이상이면 어느 지점의 것인지 모른다.
    /// 배스천이 공인 IP 를 혼자 쓰고 거칠 줄들의 NAT 공인 IP 가 하나면 한 지점의 표다.
    /// 이름이나 공인 주소로 적은 점프 서버는 여러 지점이 함께 쓰는 것일 수 있어, 두 지점의 사설 IP 가 실제로 겹칠 때만 가려낸다
    /// </summary>
    private sealed class JumpSites
    {
        private readonly IReadOnlySet<string> _shared;
        private readonly bool _twoNetworks;   // 표에 사설 IP 가 같고 공인 IP 가 다른 서버가 있음 (공인 IP 칸이 빈 줄은 이름이 다를 때만)
        private readonly Dictionary<object, HashSet<string>> _sites = new(ReferenceEqualityComparer.Instance);   // 점프 서버 → 그것을 거칠 줄들의 NAT 공인 IP
        private readonly HashSet<object> _mixed = new(ReferenceEqualityComparer.Instance);   // 사설 IP 로 고른 줄 가운데 공인 IP 가 배스천의 NAT 공인 IP 와 다른 것이 있는 점프 서버
        private readonly Dictionary<string, Dictionary<string, string>> _servers = new(StringComparer.Ordinal);   // 공인 IP → 그 뒤의 사설 IP → 이름
        private readonly Dictionary<(string, string, bool), bool> _overlaps = new();

        public JumpSites(IEnumerable<ImportedHost> origins, IReadOnlySet<string> shared)
        {
            _shared = shared;
            var names = new Dictionary<string, (string Name, string Site)>(StringComparer.Ordinal);   // 사설 IP → 처음 나온 줄의 이름 · 공인 IP
            foreach (var h in origins)
            {
                var pair = PairOf(h);
                if ((pair.Private ?? pair.Public) is { Length: > 0 } inner && !IsPublicIp(inner))
                {
                    var (name, site) = (CleanText(h.Name).Trim(), pair.Private == null ? "" : pair.Public);
                    if (!names.TryAdd(inner, (name, site)) && names[inner] is var first && first.Site != site)
                    {
                        // 이름이 같고 한쪽만 공인 IP 를 모르면 같은 서버를 두 번 적은 것일 수 있다
                        if ((first.Site.Length > 0 && site.Length > 0) || !first.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) _twoNetworks = true;
                        else if (first.Site.Length == 0) names[inner] = (name, site);
                    }
                }
                if (pair is not { Private: { } own } p) continue;
                if (!_servers.TryGetValue(p.Public, out var map)) _servers[p.Public] = map = new Dictionary<string, string>(StringComparer.Ordinal);
                map.TryAdd(own, CleanText(h.Name).Trim());
            }
        }

        /// <summary>두 공인 IP 뒤에 같은 사설 IP 가 있는가. renamed = 이름까지 다를 때만 (같은 서버를 서비스마다 다른 VIP 로 적은 표가 아님)</summary>
        private bool Overlaps(string site, string other, bool renamed)
        {
            if (_overlaps.TryGetValue((site, other, renamed), out var yes)) return yes;
            if (_servers.TryGetValue(site, out var mine) && _servers.TryGetValue(other, out var theirs))
                foreach (var (ip, name) in mine)
                    if (theirs.TryGetValue(ip, out var n) && (!renamed || !n.Equals(name, StringComparison.OrdinalIgnoreCase))) { yes = true; break; }
            return _overlaps[(site, other, renamed)] = yes;
        }

        private bool IsNat(string site) => site.Length > 0 && _shared.Contains(site);

        private static string SiteOfTarget(object target) => (target is ImportedHost h ? KnownSite(h) : KnownSite((HostEntry)target)).Ip;

        private bool IsOtherNat(object target, string site) => site.Length > 0 && SiteOfTarget(target) is var own && site != own && IsNat(own);

        public void Add(JumpPick pick, string site)
        {
            if (pick is not { Target: { } t, SameSite: false }) return;
            if (pick.ByPrivateIp && IsOtherNat(t, site)) _mixed.Add(t);
            if (!IsNat(site)) return;
            if (!_sites.TryGetValue(t, out var set)) _sites[t] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(site);
        }

        /// <summary>이 줄이 고른 점프 서버가 다른 지점의 것일 수 있는가</summary>
        public bool IsDoubtful(JumpPick pick, string site)
        {
            if (pick is not { Target: { } t, SameSite: false }) return false;
            var own = SiteOfTarget(t);
            var sites = new HashSet<string>(_sites.GetValueOrDefault(t) ?? new HashSet<string>(), StringComparer.Ordinal);
            if (IsNat(own)) sites.Add(own);
            // 공인 IP 를 모르는 줄은 같은 점프 서버를 적은 다른 줄의 지점이 어긋나면 함께 비운다
            if (pick.ByPrivateIp) return _twoNetworks || sites.Count > 1 || IsOtherNat(t, site) || (site.Length == 0 && _mixed.Contains(t));
            if (site.Length == 0) return false;
            foreach (var other in sites)
                if (other != site && Overlaps(site, other, renamed: other != own)) return true;
            return false;
        }
    }
}
