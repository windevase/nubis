using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>표 가져오기: 행 → 서버 (TableImport 의 일부)</summary>
public static partial class TableImport
{
    // ───────── 행 → 서버 ─────────

    /// <summary>한 줄을 읽으면서 나온 경고 표시 (줄마다 새로)</summary>
    private sealed class RowNotes
    {
        public bool PortBad;
        /// <summary>사용자 칸에서 비밀번호일 수 있는 뒷부분을 버림</summary>
        public bool UserSecret;
        /// <summary>주소 칸의 user:pass@ 를 버림</summary>
        public bool UrlPassword;
        /// <summary>점프 서버 칸의 user:pass@ 를 버림</summary>
        public bool JumpSecret;
        /// <summary>메모 칸에 비밀번호가 적혀 있어 메모를 버림</summary>
        public bool NoteSecret;
        /// <summary>머리글 없는 줄에서 비밀번호일 수 있어 이름으로 쓰지 않은 칸이 있음 (이름은 주소로)</summary>
        public bool UnnamedCell;
        /// <summary>머리글 없는 줄에 IP 가 더 있어 첫 번째만 주소로 씀</summary>
        public bool ExtraIp;
        /// <summary>외부 포트만 적혀 있는데 공인 IP 를 몰라 그 포트를 버림</summary>
        public bool OuterPort;
        /// <summary>외부 포트 80 · 443 을 웹 서비스의 것으로 보고 버림</summary>
        public bool WebPort;
    }

    /// <summary>엑셀 대장에서 "값 없음" 으로 적는 표시 — 빈 칸으로 본다</summary>
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "--", "–", "—", "―", "ㅡ", "n/a", "n.a.", "#n/a", "#ref!", "#value!", "#name?", "없음", "해당없음", "해당 없음", "null", "(null)", "none", "(blank)",
    };

    private static bool IsPlaceholder(string cell) => cell.Length <= 8 && Placeholders.Contains(cell);

    private static ImportedHost? FromHeader(List<string> cells, Section section, RowNotes notes)
    {
        var map = section.Map;
        string? Get(Field f) => Cell(cells, map, f);

        var name = Get(Field.Name);
        var picked = PickAddress(cells, section);
        var (port, publicPort, privatePort, outerPort) = PickPort(cells, section, ref picked, notes, out var serverPort, out var named);
        var address = picked.Address;
        if (section.NoAddressColumn && name != null && LooksLikeAddress(name)) address = name;

        // IP 열과 Host 열이 함께 있고 이름 열이 없으면 Host 가 이름이다
        if (name == null && !map.ContainsKey(Field.Name)) name = Get(Field.Host) ?? picked.Other;

        var host = Build(name, address, port, Get(Field.Protocol), Get(Field.Group), Get(Field.User),
                         Get(Field.Os), Get(Field.Note), Get(Field.Jump), notes, serverPort, named);
        if (host == null || (picked.PrivateIp ?? picked.PublicIp) == null) return host;
        host = host with { PrivateIp = picked.PrivateIp, PublicIp = picked.PublicIp, PublicPort = publicPort, PrivatePort = privatePort == null ? null : ParsePort(privatePort), OuterPort = outerPort == null ? null : ParsePort(outerPort) };
        // 포트 열이 비었고 공인 IP 칸에 붙여 적은 포트("1.1.1.1:10122")도 외부 포트다. 공인 IP 를 못 쓰게 되면 그 값을 그대로 쓴다
        return port == null && picked.Kind == AddrKind.Public && host.Port != null ? host with { PublicPort = true, PrivatePort = host.Port } : host;
    }

    /// <summary>칸 값 — 빈 칸 · "값 없음" 표시("-" · "N/A" 등)면 null</summary>
    private static string? Value(List<string> cells, int i) =>
        i < cells.Count && cells[i].Length > 0 && !IsPlaceholder(cells[i]) ? cells[i] : null;

    /// <summary>열 값. 같은 종류 열이 여러 개면 앞에서부터 처음 값이 있는 칸. 비밀번호 열은 읽지 않는다</summary>
    private static string? Cell(List<string> cells, Dictionary<Field, List<int>> map, Field f)
    {
        if (f == Field.Password || !map.TryGetValue(f, out var idx)) return null;
        foreach (var i in idx)
            if (Value(cells, i) is { } v) return v;
        return null;
    }

    /// <summary>지점을 밝힌 열 이름 (정규화한 형태). 값은 저장하지 않고 점프 서버가 같은 지점의 것인지 볼 때만 쓴다 (ImportedHost.Place)</summary>
    private static readonly HashSet<string> PlaceHeaders = new(StringComparer.Ordinal)
    {
        "고객사", "고객사명", "고객", "고객명", "지점", "지점명", "사이트", "사이트명", "센터", "센터명", "데이터센터", "idc", "거점", "거점명", "사업장", "지역",
        "customer", "customername", "client", "tenant", "branch", "site", "sitename", "datacenter", "region",
    };

    /// <summary>고객사 · 지점 열의 값 (여러 열이면 이어서). 병합된 칸은 위 줄의 값으로 채운다 — above = 열마다의 위 줄 값, "-" 는 값이 없다는 뜻이라 채우지 않는다</summary>
    private static string? PlaceOf(List<string> cells, Section section, Dictionary<int, string> above)
    {
        List<string>? parts = null;
        for (int i = 0; i < section.Header.Count; i++)
        {
            if (!PlaceHeaders.Contains(NormHeader(Narrow(section.Header[i])))) continue;
            if (Value(cells, i) is { } v) above[i] = OneLine(CapMeta(v)) ?? "";
            else if (i < cells.Count && cells[i].Length > 0) above.Remove(i);
            // "www.example.com" 같은 값은 지점이 아니라 웹 사이트다
            if (above.TryGetValue(i, out var place) && place.Length > 0 && !LooksLikeAddress(place) && !place.Contains("://", StringComparison.Ordinal)) (parts ??= new List<string>(1)).Add(place);
        }
        return parts == null ? null : string.Join(" / ", parts);
    }

    /// <summary>
    /// 머리글 없는 행: IP → 호스트명 순으로 주소를 고르고, 포트 숫자 → 포트, ssh/rdp → 프로토콜, OS 이름 → OS, 주소 앞 글자 칸 → 이름.
    /// serial = 줄마다 1씩 늘어나는 열(순번) — 포트로 보지 않는다
    /// </summary>
    private static ImportedHost? FromCells(List<string> cells, HashSet<int> serial, RowNotes notes)
    {
        int addrIdx = AddressIndex(cells);
        if (addrIdx < 0) return null;

        string? port = null, portBefore = null, proto = null, os = null, name = null;
        bool dropped = false, textBefore = false;
        for (int i = 0; i < cells.Count; i++)
        {
            if (i == addrIdx || Value(cells, i) is not { } c) continue;
            if (ParsePort(c) is { } p)
            {
                // 주소 뒤에서도 순번 · 코어 수(4) 같은 작은 수는 포트로 보지 않고, 22 · 3389 가 있으면 그것을 쓴다
                if (i > addrIdx) { if (p is 22 or 3389 ? port is not ("22" or "3389") : port == null && p >= 100 && !serial.Contains(i)) port = c; }
                // 주소 앞 숫자는 대개 순번 · 관리 번호다. "web02 | 2222 | 10.0.0.2" 처럼 이름과 주소 사이에 낀 것만 포트로 본다
                else if (i == addrIdx - 1 && textBefore && p is (22 or 3389 or >= 1024) && !serial.Contains(i)) portBefore = c;
                continue;
            }
            if (i < addrIdx) textBefore = true;
            if (IpOf(c) is { } ip && !c.Any(char.IsWhiteSpace))
            {
                if (ip != IpOf(cells[addrIdx])) notes.ExtraIp = true;
                continue;
            }
            if (proto == null && IsProtocolWord(c)) { proto = c; continue; }
            // "win01" 은 이름일 수 있으므로 줄임말(Win2019)은 주소 뒤에서만 OS 로 본다
            if (os == null && (OsWordRx.IsMatch(c) || (i > addrIdx && ImportMerge.IsWindowsOs(c)))) { os = c; continue; }
            if (name != null) continue;
            // 이름은 주소 앞 칸. 주소 뒤 칸은 비밀번호("qwer1234")와 이름("web01")을 구별할 수 없어 한글 등이 든 칸만 이름으로 쓴다 —
            // "IP · 비밀번호" 표에서 비밀번호가 호스트 이름으로 저장 · 표시되지 않게. 나머지 칸은 버린다 (메모에도 넣지 않음)
            if (i < addrIdx ? !LooksLikeSecretName(c) : HasNonAsciiLetter(c)) name = c;
            else dropped = true;
        }
        // "10.0.0.1 web01" 처럼 한 칸에 공백으로 이어 적은 이름도 버린 것이다 — 같은 안내를 한다
        if (name == null && (dropped || HasTextBesidesAddress(cells[addrIdx]))) notes.UnnamedCell = true;
        return Build(name, cells[addrIdx], port ?? portBefore, proto, null, null, os, null, null, notes);
    }

    /// <summary>주소 칸에 주소 · 포트 말고 다른 낱말이 있는가</summary>
    private static bool HasTextBesidesAddress(string cell) =>
        cell.Any(char.IsWhiteSpace) && cell.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries) is { Length: > 1 } words
        && words.Any(w => w.Any(char.IsLetter) && IpOf(w) == null);

    /// <summary>serverPort = 종류(SSH · RDP)를 추측할 서버 자신의 포트 — 등록할 포트(portRaw)가 외부 포트여도 이것으로 정한다 (없으면 portRaw), named = 포트 열 이름에 적힌 종류 (다른 근거가 없을 때만)</summary>
    private static ImportedHost? Build(string? name, string? addressRaw, string? portRaw, string? protoRaw, string? group,
                                       string? user, string? os, string? note, string? jump, RowNotes notes, string? serverPort = null, Protocol? named = null)
    {
        if (string.IsNullOrWhiteSpace(addressRaw)) return null;
        var addr = SplitAddress(AddressToken(addressRaw, out var spacedPort), out var pwInAddr);
        if (pwInAddr) notes.UrlPassword = true;
        if (addr.Host.Length == 0) return null;

        int? port = null;
        if (!string.IsNullOrWhiteSpace(portRaw))
        {
            port = ParsePort(portRaw);
            if (port == null) notes.PortBad = true;
        }
        port ??= addr.Port ?? spacedPort;

        os = OneLine(CapMeta(os));
        Protocol? proto = ParseProtocol(protoRaw) ?? addr.Scheme ?? InferProtocol(serverPort == null ? port : ParsePort(serverPort) ?? port, os) ?? named;
        // 서버 자신의 포트를 아는데도 모르면 SSH — 외부 포트가 우연히 3389 여도 RDP 로 보지 않는다
        if (serverPort != null && serverPort != portRaw && port != null && ParsePort(serverPort) != null) proto ??= Nubis.Protocol.Ssh;

        if (note != null && NoteHasSecret(CapMeta(note)!)) { notes.NoteSecret = true; note = null; }
        if (jump != null)
        {
            jump = ImportMerge.CleanJumpSpec(CapMeta(jump)!, out var pwInJump);
            if (pwInJump) notes.JumpSecret = true;
        }

        var display = OneLine(CapMeta(name));
        return new ImportedHost
        {
            Name = string.IsNullOrEmpty(display) ? CapMeta(addr.Host)! : display,
            Address = addr.Host,
            Port = port,
            Protocol = proto,
            Group = CapMeta(NormalizeGroup(CapMeta(group))),
            Username = OneLine(CleanUser(CapMeta(user), notes)) ?? OneLine(CapMeta(addr.User)),
            Os = os,
            Note = OneLine(CapMeta(note)),
            JumpHost = OneLine(jump),
        };
    }
}
