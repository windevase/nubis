using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// 표 가져오기: 외부 포트(NAT 포트 포워딩) 읽기 (TableImport 의 일부). 외부 포트는 공인 IP 로 접속할 때만 쓰고, 종류(SSH · RDP)는 내부 포트로 정한다.
/// 열 이름이 외부 포트임을 밝힌 표만 다루고, 어느 쪽인지 알 수 없는 표는 앞에서부터 처음 값이 있는 포트 칸을 쓴다
/// </summary>
public static partial class TableImport
{
    /// <summary>표 전체를 봐야 아는 것을 미리 정한다: 병합된 공인 IP 칸, 사설 IP 하나를 외부 포트로 나눠 쓰는 표. 외부 포트 열이 없으면 아무것도 하지 않는다</summary>
    private static void ResolveNat(List<List<string>> rows, Section s)
    {
        if (!s.HasOuterPort || !s.Map.TryGetValue(Field.Address, out var addr)) return;
        s.PublicColumn = addr.FindIndex(i => s.KindOf(i) == AddrKind.Public) is var at && at >= 0 ? addr[at] : -1;

        var used = new HashSet<(string Ip, int Port)>();   // 공인 IP 가 적힌 줄의 외부 포트
        var gateways = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int r = s.HeaderRow + 1; r < s.End; r++)
        {
            var (outer, own, _, _) = PortCells(rows[r], s, NarrowValue);
            if (outer == null || ParsePort(outer) is not { } port) continue;
            if (s.PublicColumn >= 0 && NarrowValue(rows[r], s.PublicColumn) is { } pub && IpOf(pub) is { } publicIp) used.Add((publicIp, port));
            foreach (var i in addr)
                if (s.KindOf(i) != AddrKind.Private && NarrowValue(rows[r], i) is { } v && IpOf(v) is { } ip && !gateways.TryAdd(ip + "|" + own, port) && gateways[ip + "|" + own] != port)
                    s.Gateways.Add(ip + "|" + own);
        }
        if (s.PublicColumn < 0) return;

        // 병합한 칸은 복사하면 첫 줄에만 값이 있다. 외부 포트가 적힌 줄만, 그 포트를 그 공인 IP 의 다른 줄이 쓰지 않을 때만 채운다.
        // 22 · 3389 는 서버의 포트를 그대로 적은 것일 수 있어 채우지 않는다.
        // 고객사 · 지점 열의 값이 바뀌면 다른 곳의 서버라 채우지 않는다. 그룹이 바뀌거나 같은 공인 IP 를 줄마다 적은 표의 빈칸이면 공인 IP 를 모르는 다른 곳의 서버일 수 있다 — 그 묶음(다음 그룹 · 공인 IP · 빈 줄까지)의
        // 사설 IP 가 모두 위 줄들과 같은 대역이고 겹치지 않을 때만 이어서 채우고, 아니면 다음 공인 IP 까지 채우지 않는다
        string? last = null, group = null, above = null;   // above = 바로 윗줄에 직접 적힌 공인 IP
        bool repeated = false;
        string? place = null;
        var placeAbove = new Dictionary<int, string>();
        var behind = new Dictionary<string, List<string>>(StringComparer.Ordinal);   // 공인 IP → 그 뒤의 사설 IP (위 줄까지)
        string? PrivateOf(List<string> row) => addr.Where(i => i != s.PublicColumn).Select(i => NarrowValue(row, i) is { } a && IpOf(a) is { } ip && !ImportMerge.IsPublicIp(ip) ? ip : null).FirstOrDefault(x => x != null);
        string? GroupOf(List<string> row) => s.Map.TryGetValue(Field.Group, out var groups) ? groups.Select(i => NarrowValue(row, i)).FirstOrDefault(v => v != null) : null;
        bool HasPublicCell(List<string> row) => s.PublicColumn < row.Count && row[s.PublicColumn].Trim().Length > 0;
        void Remember(string? ip, List<string> row)
        {
            if (ip == null || PrivateOf(row) is not { } own) return;
            if (!behind.TryGetValue(ip, out var list)) behind[ip] = list = new List<string>();
            list.Add(own);
        }
        bool SamePlace(int from, string ip, string? before, string? current)
        {
            if (!behind.TryGetValue(ip, out var known)) return false;
            var used = known.ToHashSet(StringComparer.Ordinal);
            var roles = IsRole(before) && (current == before || IsRole(current));
            var first = known[^1];
            for (int r = from; r < s.End && !IsBlank(rows[r]) && !HasPublicCell(rows[r]) && (GroupOf(rows[r]) ?? current) == current; r++)
                if (PrivateOf(rows[r]) is { } own && (used.Contains(own) || !(roles ? ImportMerge.SamePrefix(own, first, 2, 6) : ImportMerge.SamePrefix(own, first, 3, 8)))) return false;
            return true;
        }
        for (int r = s.HeaderRow + 1; r < s.End; r++)
        {
            var row = rows[r];
            if (IsBlank(row)) { last = above = null; continue; }
            var before = group;
            group = GroupOf(row) ?? group;
            var placeBefore = place;
            place = PlaceOf(row, s, placeAbove) ?? place;
            if (HasPublicCell(row))
            {
                var ip = IpOf(Narrow(row[s.PublicColumn]).Trim());
                repeated = ip != null && (ip == above || (repeated && ip == last));
                last = above = ip;
                Remember(ip, row);
                continue;
            }
            var check = group != before || (repeated && above != null);
            above = null;
            if (placeBefore != null && !placeBefore.Equals(place, StringComparison.OrdinalIgnoreCase)) last = null;
            if (check && last != null && !SamePlace(r, last, before, group)) last = null;
            if (last == null) continue;
            if (PortCells(row, s, NarrowValue).Outer is { } v && ParsePort(v) is { } port && port is not (22 or 3389)
                && PrivateOf(row) is { } own && own.Contains(':') == last.Contains(':') && used.Add((last, port))) s.MergedPublicIps[r] = last;
            Remember(last, row);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex RoleRx = new(
        @"^(web|was|ap|app|api|db|rdb|dbms|database|dmz|batch|cache|redis|mq|kafka|lb|l4|proxy|nginx|bastion|gateway|gw|mgmt|management|admin|monitoring|log|file|nas|backup|front ?end|front|back ?end|back|auth|dev|stg|staging|prod|웹|디비|데이터베이스|배치|인증|운영|개발|스테이징|관리|운영 ?관리|배스천|게이트웨이|모니터링|로그|파일|백업|캐시|프록시)[\s_-]*(서버|server|zone|tier|망|영역|용)?[\s_-]*\d*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex RoleSplitRx = new(@"[/,+&·()\[\]]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>지점이 아니라 서버의 역할을 적은 그룹인가 ("WEB" · "DB 서버" · "WEB/WAS" · "DB(운영)") — 역할마다 서브넷을 나눈 한 지점의 표는 /16 까지 같은 대역으로 본다. 여러 낱말이면 모두 역할일 때만 ("WEB(부산)" 은 아니다)</summary>
    private static bool IsRole(string? group) =>
        group != null && RoleSplitRx.Split(group).Select(x => x.Trim()).Where(x => x.Length > 0).ToList() is { Count: > 0 } parts && parts.All(x => RoleRx.IsMatch(x));

    /// <summary>병합된 공인 IP 칸이면 위 줄의 값을 넣고 true</summary>
    private static bool FillPublicIp(List<string> cells, Section s, int row)
    {
        if (!s.MergedPublicIps.TryGetValue(row, out var ip)) return false;
        while (cells.Count <= s.PublicColumn) cells.Add("");
        cells[s.PublicColumn] = ip;
        return true;
    }

    /// <summary>한 줄의 외부 포트 · 그 밖의 포트(OuterIndex · OwnIndex = Map[Field.Port] 안의 순서, 없으면 -1). 같은 쪽 열이 여러 개면 처음 값이 있는 칸</summary>
    private static (string? Outer, string? Own, int OwnIndex, int OuterIndex) PortCells(List<string> cells, Section s, Func<List<string>, int, string?> value)
    {
        string? outer = null, own = null;
        int ownIndex = -1, outerIndex = -1;
        for (int i = 0; i < s.PortSides.Length; i++)
        {
            if (value(cells, s.Map[Field.Port][i]) is not { } v) continue;
            if (s.PortSides[i] == true) { if (outer == null) (outer, outerIndex) = (v, i); }
            else if (own == null) (own, ownIndex) = (v, i);
        }
        return (outer, own, ownIndex, outerIndex);
    }

    /// <summary>
    /// 포트 칸 고르기: 외부 포트는 공인 IP 와, 나머지 포트는 사설 IP 와 짝이다. 공인 IP 로 접속하는 줄이면 외부 포트를 먼저 쓴다.
    /// 사설 IP 열이 앞이어도 그 줄에 외부 포트만 적혀 있으면 공인 IP 로 접속하게 바꾸고 (그 포트는 사설 IP 에 열려 있지 않다),
    /// 공인 IP 를 모르면 외부 포트를 버리고 알린다. serverPort = 종류를 추측할 포트 (내부 포트, 없으면 외부 포트),
    /// named = 외부 포트 열의 이름에 적힌 종류 ("외부 RDP 포트" — 내부 포트를 모를 때만), OuterPort = 쓰지 않은 외부 포트
    /// </summary>
    private static (string? Port, bool? IsPublic, string? PrivatePort, string? OuterPort) PickPort(List<string> cells, Section s, ref Picked picked, RowNotes notes, out string? serverPort, out Protocol? named)
    {
        (serverPort, named) = (null, null);
        if (!s.Map.TryGetValue(Field.Port, out var idx)) return default;
        var (outer, own, ownIndex, outerIndex) = PortCells(cells, s, Value);
        serverPort = own ?? outer;
        if (own == null && outer != null) named = LoginPortHeader(s.Header[idx[outerIndex]]);
        bool? ownSide = own == null ? null : s.HasOuterPort ? false : s.PortSides[ownIndex];   // 외부 포트 열이 따로 있으면 나머지는 서버 자신의 포트다
        if (outer == null) return (own, ownSide, null, null);
        // "SSH 포트 22 | 외부 오픈 포트 443" — 외부 포트가 웹 서비스의 것이다. "SSH 내부 포트 22 | SSH 외부 포트 443" 은 443 으로 연 SSH 다
        if (own != null && ParsePort(outer) is 80 or 443 && s.PortSides[ownIndex] == null
            && IsLoginPortHeader(s.Header[idx[ownIndex]]) && !IsLoginPortHeader(s.Header[idx[outerIndex]]))
        {
            notes.WebPort = true;
            return (own, false, null, null);
        }
        var ip = picked.Address is { } a ? IpOf(a) : null;
        if (picked.Kind == AddrKind.Public || (picked.PublicIp == null && picked.Kind != AddrKind.Private && ip != null && ImportMerge.IsPublicIp(ip))) return (outer, true, own, null);
        if (picked.PublicIp != null)
        {
            if (own != null) return (own, false, null, outer);
            if (ParsePort(outer) != null && ip != null && !picked.Address!.Contains('@') && !picked.Address.Contains("://", StringComparison.Ordinal))
            {
                picked = picked with { Address = picked.PublicIp, PrivateIp = ip, PublicIp = null, Kind = AddrKind.Public };
                return (outer, true, null, null);
            }
        }
        // 서버의 사설 IP 가 분명한가 — "IP" 열뿐인 표는 공인 IP 열이나 내부 포트가 있고 그 주소를 여러 외부 포트로 나눠 쓰지 않을 때만
        else if (picked.Kind == AddrKind.Private || (ip != null && (own != null || s.PublicColumn >= 0) && !s.Gateways.Contains(ip + "|" + own)))
        {
            if (own != null)
            {
                // 공인 IP 열이 있는데 그 줄의 칸만 비었으면 밖에서 접속할 포트를 버렸다고 알린다
                notes.OuterPort = s.PublicColumn >= 0 && ParsePort(outer) is { } dropped && dropped != ParsePort(own);
                return (own, null, null, null);
            }
            if (ParsePort(outer) is null or 22 or 3389) return (outer, null, null, null);
            notes.OuterPort = true;
            return default;
        }
        return (Cell(cells, s.Map, Field.Port), null, null, null);
    }

    /// <summary>원격 접속 포트임을 밝힌 열 이름인가 ("SSH 포트" · "RDP Port")</summary>
    private static bool IsLoginPortHeader(string header) => NormHeader(Narrow(header)) is var n && (n.Contains("ssh") || n.Contains("rdp"));

    /// <summary>열 이름에 적힌 종류 ("외부 RDP 포트"). 둘 다 적혔거나 없으면 null</summary>
    private static Protocol? LoginPortHeader(string header)
    {
        var n = NormHeader(Narrow(header));
        return n.Contains("ssh") == n.Contains("rdp") ? null : n.Contains("rdp") ? Nubis.Protocol.Rdp : Nubis.Protocol.Ssh;
    }
}
