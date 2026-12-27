using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>표 가져오기: 어느 열이 접속 주소인지 — 주소 열 종류 · Host 열의 의미 · 여러 주소 열에서 고르기 (TableImport 의 일부)</summary>
public static partial class TableImport
{
    /// <summary>주소 열의 뜻. Other = VIP · NAT · 관리용처럼 사설/공인 짝으로 볼 수 없는 열</summary>
    private enum AddrKind { Basic, Private, Public, Other }

    /// <summary>Host 열 쓰임. Fallback = 주소 칸이 빈 줄만, Primary = Host 가 접속 주소 (공인 IP 열은 PublicIp 로)</summary>
    private enum HostUse { None, Fallback, Primary }

    /// <summary>머리글 하나가 다스리는 범위 (한 번에 붙인 표가 여러 개면 표마다 하나)</summary>
    private sealed class Section
    {
        /// <summary>머리글의 첫 줄 (두 단 머리글이면 HeaderRow 의 윗줄)</summary>
        public required int FirstRow { get; init; }
        public required int HeaderRow { get; init; }
        /// <summary>이 표의 마지막 줄 다음 번호</summary>
        public required int End { get; init; }
        public required List<string> Header { get; init; }
        public required Dictionary<Field, List<int>> Map { get; init; }
        public bool NoAddressColumn;
        public HostUse HostUse;
        /// <summary>Host 로 볼 열 (Host 열, 없으면 값이 모두 IP 인 이름 열)</summary>
        public int HostColumn = -1;
        /// <summary>값이 있었지만 주소로도 사설/공인 짝으로도 쓰지 않은 주소 열</summary>
        public readonly bool[] DroppedAddress = new bool[MaxColumns];

        private bool?[]? _portSides;
        /// <summary>포트 열마다: true = 외부 포트, false = 내부 포트, null = 이름만으로 모름 (Map[Field.Port] 와 같은 순서)</summary>
        public bool?[] PortSides => _portSides ??= Map[Field.Port].Select(i => PortSide(Narrow(Header[i]))).ToArray();

        private readonly AddrKind?[] _kinds = new AddrKind?[MaxColumns];   // 줄마다 열 이름을 다시 해석하지 않게
        public AddrKind KindOf(int column) => _kinds[column] ??= AddressKind(NormHeader(Narrow(Header[column])));
    }

    private static AddrKind AddressKind(string n)
    {
        if (n.Contains("비공인")) return AddrKind.Private;   // 네이버 클라우드의 사설 IP — "공인" 이 들어 있어 먼저 본다
        if (n.Contains("공인") || n.Contains("외부") || n.Contains("public") || n.Contains("external")) return AddrKind.Public;
        if (n.Contains("사설") || n.Contains("내부") || n.Contains("private") || n.Contains("internal")) return AddrKind.Private;
        return HeaderNames.TryGetValue(n, out var f) && f == Field.Address || n.Contains("서버") || n.Contains("server") || n.Contains("primary") || n.Contains("ipv4")
            ? AddrKind.Basic : AddrKind.Other;
    }

    // "Alternate Port" · "Native Port" 의 nat 는 NAT 이 아니다
    private static readonly Regex NatWordRx = new(@"(?<![a-z])nat(?=port|[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>포트 열이 어느 쪽 포트인가: true = 공인 IP 에 연 외부 포트("외부 포트" · "NAT 포트" · "External Port"), false = 내부 포트, null = 모름("포트" · "SSH 포트")</summary>
    private static bool? PortSide(string header)
    {
        var n = NormHeader(header).Replace("비공인", "사설");
        bool outer = n.Contains("외부") || n.Contains("공인") || n.Contains("external") || n.Contains("public") || n.Contains("포워딩") || n.Contains("forward") || NatWordRx.IsMatch(header);
        bool inner = n.Contains("내부") || n.Contains("사설") || n.Contains("internal") || n.Contains("private");
        return outer == inner ? null : outer;
    }

    /// <summary>
    /// 포트 칸 고르기: 외부 포트는 공인 IP 와, 나머지 포트는 사설 IP 와 짝이다. 공인 IP 로 접속하는 줄이면 외부 포트를 먼저 쓴다.
    /// 사설 IP 열이 앞이어도 그 줄에 외부 포트만 적혀 있으면 공인 IP 로 접속하게 바꾼다 (그 포트는 사설 IP 에 열려 있지 않다)
    /// </summary>
    private static (string? Port, bool? IsPublic, string? PrivatePort) PickPort(List<string> cells, Section s, ref Picked picked)
    {
        if (!s.Map.TryGetValue(Field.Port, out var idx)) return default;
        string? outer = null, own = null, any = null;
        bool? ownSide = s.PortSides.Contains(true) ? false : null;   // 외부 포트 열이 따로 있으면 나머지는 서버 자신의 포트다
        for (int i = 0; i < idx.Count; i++)
        {
            if (Value(cells, idx[i]) is not { } v) continue;
            any ??= v;
            if (s.PortSides[i] == true) outer ??= v;
            else if (own == null) { own = v; ownSide ??= s.PortSides[i]; }
        }
        if (outer == null) return (own, own == null ? null : ownSide, null);
        if (picked.Kind == AddrKind.Public) return (outer, true, own);
        if (picked.PublicIp != null)
        {
            if (own != null) return (own, false, null);
            if (ParsePort(outer) != null && picked.Address is { } a && IpOf(a) is { } ip && !a.Contains('@') && !a.Contains("://", StringComparison.Ordinal))
            {
                picked = picked with { Address = picked.PublicIp, PrivateIp = ip, PublicIp = null, Kind = AddrKind.Public };
                return (outer, true, null);
            }
        }
        return (picked.Kind == AddrKind.Private ? own ?? outer : any, null, null);
    }

    /// <summary>게이트웨이 · 서브넷 · 대역 — 서버의 주소가 아니다 ("Gateway IP"). 이런 열밖에 없으면 주소 열이 없는 표로 본다</summary>
    private static bool IsNetworkHeader(string n) =>
        n is "gw" or "gwip" || n.Contains("gateway") || n.Contains("게이트웨이") || n.Contains("subnet") || n.Contains("서브넷") || n.Contains("netmask")
        || n.Contains("넷마스크") || n.Contains("broadcast") || n.Contains("브로드캐스트") || n.StartsWith("ntp", StringComparison.Ordinal) || n.Contains("대역") || n.Contains("cidr");

    /// <summary>다른 장비의 주소일 가능성이 큰 열 (DNS 서버 · 원격 관리 카드 · 점프 서버) — 다른 주소 열이 없을 때만 주소로 본다. "DNS Name" 은 서버의 이름이다</summary>
    private static bool IsWeakAddressHeader(string n) =>
        (n.Contains("dns") && !n.Contains("name") && !n.Contains("이름")) || n.StartsWith("ilo", StringComparison.Ordinal) || n.Contains("idrac") || n.Contains("ipmi") || n.Contains("bmc")
        || n.Contains("bastion") || n.Contains("배스천") || n.Contains("점프") || n.Contains("jump");

    // vCenter · RVTools 내보내기에만 있는 열 — 이런 표의 Host 는 VM 이 올라간 ESXi 서버다
    private static readonly HashSet<string> HypervisorHeaders = new(StringComparer.Ordinal)
        { "vm", "vmname", "vm이름", "가상머신", "powerstate", "state", "provisionedspace", "usedspace", "hostcpu", "hostmem", "datacenter" };

    /// <summary>
    /// 값을 보고 Host 열의 쓰임을 정한다. IP 열이 있으면 IP 열이 우선이지만, 따로 있는 것이 공인 IP 뿐이고 Host 값이 줄마다 다른 IP 면 Host 가 접속 주소다.
    /// 여러 줄이 같은 Host 를 쓰거나 vCenter 표면 Host 는 ESXi 서버이므로 IP 칸이 비어 있어도 주소로 쓰지 않는다
    /// </summary>
    private static void ResolveHostUse(List<List<string>> rows, Section s)
    {
        var map = s.Map;
        if (!map.TryGetValue(Field.Address, out var addr)) return;
        bool hasName = map.TryGetValue(Field.Name, out var names);
        bool hasHost = map.TryGetValue(Field.Host, out var hosts);
        bool weakOnly = addr.All(i => IsWeakAddressHeader(NormHeader(Narrow(s.Header[i]))));
        bool publicOnly = weakOnly || addr.All(i => s.KindOf(i) == AddrKind.Public);
        // Host 열이 없을 때는 "Hostname | Public IP" 처럼 이름 열에 IP 를 적은 표만 살펴본다
        if (!hasHost && !(hasName && publicOnly)) return;

        int col = hasHost ? hosts![0] : names![0];
        bool anyAddress = false, allIp = true, any = false, shared = false, sameWeak = true;
        string? firstWeak = null;
        int weakCount = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int r = s.HeaderRow + 1; r < s.End; r++)
        {
            foreach (var i in addr)
                if (NarrowValue(rows[r], i) is { } a)
                {
                    anyAddress = true;
                    weakCount++;
                    firstWeak ??= a;
                    if (a != firstWeak) sameWeak = false;
                }
            if (NarrowValue(rows[r], col) is not { } h) continue;
            any = true;
            if (allIp && !IsIpLiteral(SplitAddress(h).Host)) allIp = false;
            // 포트가 다르면 같은 주소라도 다른 서버다 (NAT)
            var port = map.TryGetValue(Field.Port, out var ports) ? NarrowValue(rows[r], ports[0]) : null;
            if (!seen.Add(h + "|" + port)) shared = true;
        }
        if (!any) return;
        s.HostColumn = col;
        if (!hasHost)
        {
            if (allIp && !shared) s.HostUse = HostUse.Primary;
            else if (weakOnly && sameWeak && weakCount > 1) { map.Remove(Field.Address); s.NoAddressColumn = true; }   // 모든 줄이 같은 DNS 서버
            return;
        }
        bool hypervisor = hasName && (shared || s.Header.Any(h => HypervisorHeaders.Contains(NormHeader(Narrow(h)))));
        if (!hypervisor && (!anyAddress || (publicOnly && allIp && !shared))) s.HostUse = HostUse.Primary;
        else if (!hypervisor || !hasName) s.HostUse = HostUse.Fallback;
    }

    private static string? NarrowValue(List<string> row, int i) =>
        i < row.Count && Narrow(row[i]).Trim() is { Length: > 0 } v && !IsPlaceholder(v) ? v : null;

    /// <summary>한 줄의 접속 주소. PrivateIp · PublicIp = 주소로 고르지 않은 쪽 (둘 중 하나만), Other = 이름 열이 없을 때 이름으로 쓸 호스트명, Kind = 고른 주소 열의 뜻</summary>
    private readonly record struct Picked(string? Address, string? Other, string? PrivateIp, string? PublicIp, AddrKind Kind = AddrKind.Basic);

    /// <summary>
    /// 주소 고르기: Host 가 접속 주소인 표면 Host → 주소 열 중 앞에서부터 IPv4 → IPv6 → 호스트명 모양 → 처음 값 → (빈 줄이면) Host.
    /// 사설 · 공인 IP 가 둘 다 있으면 고르지 않은 쪽도 함께 돌려주고, 그래도 남는 주소 열은 DroppedAddress 에 적어 경고한다
    /// </summary>
    private static Picked PickAddress(List<string> cells, Section s)
    {
        s.Map.TryGetValue(Field.Address, out var idx);
        var hostValue = s.HostUse != HostUse.None ? Value(cells, s.HostColumn) : null;
        if (idx == null) return default;

        int ip4 = -1, ip6 = -1, name = -1, first = -1, count = 0;
        foreach (var i in idx)
        {
            if (Value(cells, i) is not { } v) continue;
            count++;
            if (first < 0) first = i;
            if (idx.Count == 1) break;
            if (IpOf(v) is { } ip) { if (ip.Contains(':')) { if (ip6 < 0) ip6 = i; } else if (ip4 < 0) ip4 = i; }
            else if (name < 0 && LooksLikeAddress(v)) name = i;
        }
        bool hostFirst = s.HostUse == HostUse.Primary && hostValue != null;
        int chosen = hostFirst ? -1 : ip4 >= 0 ? ip4 : ip6 >= 0 ? ip6 : name >= 0 ? name : first;
        // 호스트명 모양이 아닌 Host("web01")는 이름 열이 없는 표에서만 주소로 쓴다
        var address = hostFirst ? hostValue : chosen >= 0 ? cells[chosen]
            : hostValue != null && (LooksLikeAddress(hostValue) || !s.Map.ContainsKey(Field.Name)) ? hostValue : null;
        if (address == null || count == 0) return new Picked(address, null, null, null);

        var kind = chosen < 0 ? AddrKind.Basic : s.KindOf(chosen);
        string? addressIp = null, privateIp = null, publicIp = null;
        if (count > 1 || hostFirst) addressIp = IpOf(address);
        foreach (var i in idx)
        {
            if (i == chosen || (count == 1 && !hostFirst) || Value(cells, i) is not { } v) continue;
            var ip = IpOf(v);
            if (ip != null && ip == addressIp) continue;
            if (i == name && !s.Map.ContainsKey(Field.Name)) continue;   // 이름으로 쓴다
            if (ip != null && addressIp != null && ip.Contains(':') == addressIp.Contains(':'))
            {
                var k = s.KindOf(i);
                if (kind == AddrKind.Public && k is (AddrKind.Private or AddrKind.Basic) && privateIp == null) { privateIp = ip; continue; }
                if (kind is (AddrKind.Private or AddrKind.Basic) && k == AddrKind.Public && publicIp == null) { publicIp = ip; continue; }
            }
            s.DroppedAddress[i] = true;
        }
        return new Picked(address, name >= 0 && name != chosen ? cells[name] : null, privateIp, publicIp, kind);
    }

    /// <summary>칸에 든 IP (포트 · 설명은 뗌), 없으면 null</summary>
    private static string? IpOf(string cell) =>
        MayHoldIp(cell) && SplitAddress(AddressToken(cell, out _)).Host is var h && IsIpLiteral(h) ? h : null;

    /// <summary>IP 가 들어 있을 수 있는 칸인지 — 낱말 분해 · 정규식을 돌리기 전에 글자만 보고 거른다 (주소가 아닌 칸이 수십만 개인 표)</summary>
    private static bool MayHoldIp(string cell)
    {
        bool digit = false, mark = false;
        foreach (var ch in cell)
        {
            if (char.IsAsciiHexDigit(ch)) digit = true;
            else if (ch is '.' or ':') mark = true;
            if (digit && mark) return true;
        }
        return mark && cell.Contains("::", StringComparison.Ordinal);
    }

    private static int AddressIndex(List<string> cells)
    {
        int i = cells.FindIndex(c => MayHoldIp(c) && !c.Any(char.IsWhiteSpace) && IsIpLiteral(SplitAddress(c).Host));
        if (i < 0) i = cells.FindIndex(c => IpOf(c) != null);
        return i >= 0 ? i : cells.FindIndex(c => c.Length > 0 && LooksLikeAddress(c));
    }

    private static readonly Regex FileNameRx = new(@"\.(?:xlsx?|xlsm|csv|tsv|txt|docx?|pptx?|pdf|hwpx?|zip)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 머리글보다 위의 줄을 머리글 없는 서버 줄로 읽을지: 주소로 고를 칸이 통째로 IP(·포트)이거나, 칸이 둘 이상이고 그 칸이 호스트명인 줄.
    /// 제목 줄의 대역(10.0.0.0/24) · 메일 주소 · 파일 이름은 서버가 아니다
    /// </summary>
    private static bool IsRowAboveHeader(List<string> cells)
    {
        int i = AddressIndex(cells);
        if (i < 0 || !LooksLikeAddress(cells[i])) return false;
        var a = SplitAddress(cells[i]);
        if (cells[i].Contains('/') && a.Scheme == null) return false;
        return IsIpLiteral(a.Host) || (!cells[i].Contains('@') && !FileNameRx.IsMatch(a.Host) && cells.Count(c => c.Length > 0) > 1);
    }
}
