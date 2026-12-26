using System;
using System.Collections.Generic;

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
            _hostPorts.Add(address + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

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
        private readonly IReadOnlySet<string> _sharedIps;

        public ExistingIndex(IEnumerable<HostEntry> hosts, IReadOnlySet<string> sharedIps)
        {
            _sharedIps = sharedIps;
            foreach (var h in hosts) Add(h);
        }

        /// <summary>뒤에 추가한 호스트는 앞의 호스트를 가리지 않는다 (FirstOrDefault 와 같은 우선순위)</summary>
        public void Add(HostEntry h)
        {
            foreach (var a in Addresses(h, _sharedIps))
            {
                var key = IndexKey(h.Protocol, a, h.Port);
                Put(_map, key, h);
                if (h.HasPublicIp) Put(_bySite, SiteKey(key, h.PublicIp), h);
            }

            static void Put(Dictionary<string, List<HostEntry>> map, string key, HostEntry h)
            {
                if (!map.TryGetValue(key, out var list)) map[key] = list = new List<HostEntry>(1);
                if (list.Count == 0 || !ReferenceEquals(list[^1], h)) list.Add(h);
            }
        }

        /// <summary>종류 · 포트 · 주소가 같은 첫 호스트. 공인 IP 도 적힌 줄이면 그것까지 같은 호스트가 먼저이고, 공인 IP 가 다른 곳의 서버는 뺀다</summary>
        public HostEntry? Find(Protocol protocol, string address, int port, string? publicIp, string name) =>
            !_map.TryGetValue(IndexKey(protocol, address.Trim(), port), out var list) ? null
            : string.IsNullOrWhiteSpace(publicIp) ? list[0]
            : _bySite.TryGetValue(SiteKey(IndexKey(protocol, address.Trim(), port), publicIp), out var same) ? same[0]
            : list.Find(e => !IsOtherSite(publicIp, name, e));

        /// <summary>종류 · 포트 · 주소가 같은 호스트 모두 (목록 순서). samePublic 이면 공인 IP 까지 같은 호스트만</summary>
        public IReadOnlyList<HostEntry> Candidates(HostEntry h, bool samePublic)
        {
            var key = IndexKey(h.Protocol, h.EffectiveAddress.Trim(), h.Port);
            return (samePublic ? _bySite.TryGetValue(SiteKey(key, h.PublicIp), out var list) : _map.TryGetValue(key, out list)) ? list! : Array.Empty<HostEntry>();
        }

        private static string SiteKey(string key, string? publicIp) => key + "|" + IpKey(publicIp);

        private static string IndexKey(Protocol p, string address, int port) =>
            ((int)p).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + address;
    }

    /// <summary>목록의 호스트와 짝지은 결과. TakenBy = 맞는 호스트가 있지만 (다른 주소로 적힌) 앞 줄이 이미 차지함</summary>
    private readonly record struct ExistingMatch(HostEntry? Match, HostEntry? TakenBy);

    /// <summary>
    /// 가져온 줄들을 목록의 같은 호스트와 짝짓는다 (미리보기와 Apply 가 같이 쓴다). 사이트마다 사설 IP 가 겹칠 수 있으므로
    /// 점프 서버와 이름이 모두 같은 것 → 점프 서버가 같은 것 → 이름이 같은 것 → 둘 중 한쪽에 점프 서버가 없는 것 순으로 고르고,
    /// 공인 IP 까지 같은 호스트를 먼저 보고, 공인 IP 가 서로 다른 곳의 서버는 맞추지 않는다.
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
                if (result[i].Match != null) continue;
                var (host, jumpId) = rows[i];
                if (samePublic && !host.HasPublicIp) continue;
                foreach (var c in index.Candidates(host, samePublic))
                {
                    if (!samePublic && IsOtherSite(host.PublicIp, host.Label, c)) continue;
                    var jump = c.JumpHostId?.ToString("N");
                    var sameJump = jumpId != null && jump == jumpId;
                    var sameName = host.Label.Length > 0 && c.Label.Trim().Equals(host.Label, StringComparison.OrdinalIgnoreCase);
                    if (!(tier switch { 0 => sameJump && sameName, 1 => sameJump, 2 => sameName, _ => jumpId == null || jump == null })) continue;
                    // 클라우드 호스트는 바꾸지 않으므로 여러 줄(사설 · 공인 주소)에 맞아도 된다
                    if (claimed.TryGetValue(c, out var by) && !c.IsCloud)
                    {
                        if (by != Key(host)) result[i] = new ExistingMatch(null, result[i].TakenBy ?? c);
                        continue;
                    }
                    claimed[c] = Key(host);
                    result[i] = new ExistingMatch(c, null);
                    break;
                }
            }
        return result;
    }

    /// <summary>점프 서버 찾기: 목록의 이름 → 주소(·포트). SSH 호스트만</summary>
    private static HostEntry? ResolveJump(string spec, SshLookup ssh)
    {
        if (ssh.ByLabel(spec) is { } byLabel) return byLabel;
        var (host, port) = ParseJumpSpec(spec);
        if (host.Length == 0) return null;
        return ssh.ByLabel(host) ?? ssh.ByAddress(host, port);
    }

    /// <summary>
    /// 목록의 SSH 호스트 색인 — 이름(앞뒤 공백 무시) · 주소 · 주소+포트 → 목록에서 처음 나오는 호스트 (FirstOrDefault 와 같은 우선순위)
    /// </summary>
    private sealed class SshLookup
    {
        private readonly Dictionary<string, HostEntry> _label = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HostEntry> _addr = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HostEntry> _addrPort = new(StringComparer.OrdinalIgnoreCase);

        public SshLookup(IEnumerable<HostEntry> hosts, IReadOnlySet<string> sharedIps)
        {
            foreach (var e in hosts)
            {
                if (e.Protocol != Protocol.Ssh) continue;
                _label.TryAdd(e.Label.Trim(), e);
                foreach (var a in Addresses(e, sharedIps))
                {
                    _addr.TryAdd(a, e);
                    _addrPort.TryAdd(a + "|" + e.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), e);
                }
            }
        }

        public HostEntry? ByLabel(string label) => _label.TryGetValue(label.Trim(), out var h) ? h : null;

        public HostEntry? ByAddress(string host, int? port) =>
            (port == null
                ? _addr.TryGetValue(host, out var h)
                : _addrPort.TryGetValue(host + "|" + port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), out h)) ? h : null;
    }
}
