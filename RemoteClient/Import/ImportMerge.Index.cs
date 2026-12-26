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
    /// 주소·사설 IP·공인 IP 모두 키로 넣는다
    /// </summary>
    private sealed class ExistingIndex
    {
        private readonly Dictionary<string, List<HostEntry>> _map = new(StringComparer.OrdinalIgnoreCase);

        public ExistingIndex(IEnumerable<HostEntry> hosts)
        {
            foreach (var h in hosts) Add(h);
        }

        /// <summary>뒤에 추가한 호스트는 앞의 호스트를 가리지 않는다 (FirstOrDefault 와 같은 우선순위)</summary>
        public void Add(HostEntry h)
        {
            foreach (var a in Addresses(h))
            {
                var key = IndexKey(h.Protocol, a, h.Port);
                if (!_map.TryGetValue(key, out var list)) _map[key] = list = new List<HostEntry>(1);
                if (list.Count == 0 || !ReferenceEquals(list[^1], h)) list.Add(h);
            }
        }

        public HostEntry? Find(Protocol protocol, string address, int port) =>
            _map.TryGetValue(IndexKey(protocol, address.Trim(), port), out var list) ? list[0] : null;

        /// <summary>
        /// 점프 서버까지 따져 찾기: 같은 점프 서버를 거치는 호스트가 우선, 다음은 점프 서버가 없거나 이름이 같은 호스트.
        /// 양쪽 다 점프 서버가 있고 서로 다르면 다른 서버다 (사이트마다 겹치는 사설 IP). jumpId 가 null 이면 구별하지 않는다
        /// </summary>
        public HostEntry? Find(Protocol protocol, string address, int port, string? jumpId, string name, Func<HostEntry, string?> jumpOf)
        {
            if (jumpId == null) return Find(protocol, address, port);
            if (!_map.TryGetValue(IndexKey(protocol, address.Trim(), port), out var list)) return null;
            HostEntry? loose = null;
            foreach (var h in list)
            {
                var j = jumpOf(h);
                if (j == jumpId) return h;
                if (loose == null && (j == null || (name.Length > 0 && h.Label.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)))) loose = h;
            }
            return loose;
        }

        private static string IndexKey(Protocol p, string address, int port) =>
            ((int)p).ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + address;
    }

    /// <summary>점프 서버 찾기: 가져온 이름 → 목록의 이름 → 주소(·포트). SSH 호스트만</summary>
    private static HostEntry? ResolveJump(string spec, Dictionary<string, HostEntry> byName, SshLookup ssh)
    {
        if (byName.TryGetValue(spec, out var named) && named.Protocol == Protocol.Ssh) return named;
        if (ssh.ByLabel(spec) is { } byLabel) return byLabel;
        var (host, port) = ParseJumpSpec(spec);
        if (host.Length == 0) return null;
        if (byName.TryGetValue(host, out var named2) && named2.Protocol == Protocol.Ssh) return named2;
        if (ssh.ByLabel(host) is { } byLabel2) return byLabel2;
        return ssh.ByAddress(host, port);
    }

    /// <summary>
    /// 목록의 SSH 호스트 색인 — 이름(앞뒤 공백 무시) · 주소 · 주소+포트 → 목록에서 처음 나오는 호스트 (FirstOrDefault 와 같은 우선순위)
    /// </summary>
    private sealed class SshLookup
    {
        private readonly Dictionary<string, HostEntry> _label = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HostEntry> _addr = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HostEntry> _addrPort = new(StringComparer.OrdinalIgnoreCase);

        public SshLookup(IEnumerable<HostEntry> hosts)
        {
            foreach (var e in hosts)
            {
                if (e.Protocol != Protocol.Ssh) continue;
                _label.TryAdd(e.Label.Trim(), e);
                foreach (var a in Addresses(e))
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
