using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>표 가져오기: 행 → 서버 (TableImport 의 일부)</summary>
public static partial class TableImport
{
    // ───────── 행 → 서버 ─────────

    /// <summary>줄을 읽으면서 나온 경고 표시. PortBad · UserSecret 은 줄마다 되돌리고 나머지는 표 전체에 한 번</summary>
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
    }

    /// <summary>엑셀 대장에서 "값 없음" 으로 적는 표시 — 빈 칸으로 본다</summary>
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "--", "–", "—", "―", "ㅡ", "n/a", "n.a.", "#n/a", "#ref!", "#value!", "#name?", "없음", "해당없음", "해당 없음", "null", "(null)", "none", "(blank)",
    };

    private static bool IsPlaceholder(string cell) => cell.Length <= 8 && Placeholders.Contains(cell);

    private static ImportedHost? FromHeader(List<string> cells, Dictionary<Field, List<int>> map, bool noAddressColumn, RowNotes notes)
    {
        string? Get(Field f) => Cell(cells, map, f);

        var name = Get(Field.Name);
        var (address, otherAddress) = PickAddress(cells, map);
        if (noAddressColumn && name != null && LooksLikeAddress(name)) address = name;

        // IP 열과 Host 열이 함께 있는 표: 주소는 IP 열. 이름 열이 없으면 Host 가 이름이고, IP 칸이 빈 줄만 Host 를 주소로 쓴다.
        // 이름 열도 있으면 Host 는 쓰지 않는다 — vCenter 내보내기의 Host 는 VM 이 아니라 VM 이 올라간 ESXi 서버다
        if (name == null && !map.ContainsKey(Field.Name))
        {
            var host = Get(Field.Host);
            address ??= host;
            name = host ?? otherAddress;
        }

        return Build(name, address, Get(Field.Port), Get(Field.Protocol), Get(Field.Group), Get(Field.User),
                     Get(Field.Os), Get(Field.Note), Get(Field.Jump), notes);
    }

    /// <summary>
    /// 주소 열이 여러 개일 때 고르기: 앞에서부터 처음 나오는 IP → 호스트명 모양 → 처음 값. Other = 고르지 않은 호스트명 (이름 열이 없을 때 이름으로)
    /// </summary>
    private static (string? Address, string? Other) PickAddress(List<string> cells, Dictionary<Field, List<int>> map)
    {
        if (!map.TryGetValue(Field.Address, out var idx)) return (null, null);
        string? ip = null, host = null, first = null;
        foreach (var i in idx)
        {
            if (Value(cells, i) is not { } v) continue;
            if (idx.Count == 1) return (v, null);
            first ??= v;
            if (IsIpLiteral(SplitAddress(AddressToken(v, out _)).Host)) ip ??= v;
            else if (LooksLikeAddress(v)) host ??= v;
        }
        return ip != null ? (ip, host) : (host ?? first, null);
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

    private static int AddressIndex(List<string> cells)
    {
        int i = cells.FindIndex(c => c.Length > 0 && !c.Any(char.IsWhiteSpace) && IsIpLiteral(SplitAddress(c).Host));
        if (i < 0) i = cells.FindIndex(c => c.Length > 0 && IsIpLiteral(SplitAddress(AddressToken(c, out _)).Host));
        return i >= 0 ? i : cells.FindIndex(c => c.Length > 0 && LooksLikeAddress(c));
    }

    /// <summary>
    /// 머리글 없는 행: IP → 호스트명 순으로 주소를 고르고, 주소 뒤의 포트 숫자 → 포트, ssh/rdp → 프로토콜, OS 이름 → OS, 주소 앞 글자 칸 → 이름.
    /// serial = 줄마다 1씩 늘어나는 열(순번) — 포트로 보지 않는다
    /// </summary>
    private static ImportedHost? FromCells(List<string> cells, HashSet<int> serial, RowNotes notes)
    {
        int addrIdx = AddressIndex(cells);
        if (addrIdx < 0) return null;

        string? port = null, proto = null, os = null, name = null, dropped = null;
        for (int i = 0; i < cells.Count; i++)
        {
            if (i == addrIdx || Value(cells, i) is not { } c) continue;
            if (ParsePort(c) is { } p)
            {
                // 주소 앞 숫자는 순번이다. 주소 뒤에서도 순번 · 코어 수(4) 같은 작은 수는 포트로 보지 않고, 22 · 3389 가 있으면 그것을 쓴다
                if (i > addrIdx && (p is 22 or 3389 ? port is not ("22" or "3389") : port == null && p >= 100 && !serial.Contains(i))) port = c;
                continue;
            }
            if (proto == null && IsProtocolWord(c)) { proto = c; continue; }
            // "win01" 은 이름일 수 있으므로 줄임말(Win2019)은 주소 뒤에서만 OS 로 본다
            if (os == null && (OsWordRx.IsMatch(c) || (i > addrIdx && ImportMerge.IsWindowsOs(c)))) { os = c; continue; }
            if (name != null) continue;
            // 이름은 주소 앞 칸. 주소 뒤 칸은 비밀번호("qwer1234")와 이름("web01")을 구별할 수 없어 한글 등이 든 칸만 이름으로 쓴다 —
            // "IP · 비밀번호" 표에서 비밀번호가 호스트 이름으로 저장 · 표시되지 않게. 나머지 칸은 버린다 (메모에도 넣지 않음)
            if (i < addrIdx ? !LooksLikeSecretName(c) : HasNonAsciiLetter(c)) name = c;
            else dropped ??= c;
        }
        if (name == null && dropped != null) notes.UnnamedCell = true;
        return Build(name, cells[addrIdx], port, proto, null, null, os, null, null, notes);
    }

    private static bool HasNonAsciiLetter(string c) => c.Any(ch => ch > 0x7f && char.IsLetter(ch));

    private static readonly Regex NumberedNameRx = new(@"^[A-Za-z_-]+ ?#\d+$", RegexOptions.CultureInvariant);

    /// <summary>주소 앞 칸(이름 자리)이 비밀번호로 보이는가: 이름에 쓰지 않는 기호가 있으면 (P@ss1234). "web #1" · "웹서버(운영)" · "Web01" 은 이름</summary>
    private static bool LooksLikeSecretName(string c)
    {
        if (HasNonAsciiLetter(c) || NumberedNameRx.IsMatch(c)) return false;
        if (c.IndexOfAny("!@#$%^*=?<>{}|;~`\"'".ToCharArray()) >= 0) return true;
        return c.IndexOfAny(new[] { '&', '+' }) >= 0 && c.Any(char.IsDigit);
    }

    /// <summary>
    /// 칸이 비밀번호로 보이는가: 글자 · 숫자 · 공백 · '-' '_' '.' 밖의 기호가 있거나,
    /// 공백 없이 대문자 · 소문자 · 숫자가 모두 섞였으면 (web01 · WEB-01 은 아님, P@ss · Passw0rd 는 비밀번호)
    /// </summary>
    internal static bool LooksLikeSecret(string c)
    {
        if (c.Any(ch => !char.IsLetterOrDigit(ch) && !char.IsWhiteSpace(ch) && ch is not ('-' or '_' or '.'))) return true;
        return !c.Any(char.IsWhiteSpace) && c.Any(char.IsUpper) && c.Any(char.IsLower) && c.Any(char.IsDigit);
    }

    private static readonly char[] UserCut = { ':', '/', ',', ';', '|', '\r', '\n' };

    /// <summary>사용자 칸에 비밀번호를 함께 적은 표("root/P@ss" · "root:pw" · "root P@ss"): 사용자명만 남긴다. DOMAIN\user · UPN 은 그대로</summary>
    private static string? CleanUser(string? raw, RowNotes notes)
    {
        if (raw == null) return null;
        var user = raw.Trim();
        int cut = user.IndexOfAny(UserCut);
        if (cut >= 0)
        {
            if (user.AsSpan(cut + 1).Trim().Length > 0) notes.UserSecret = true;
            user = user[..cut].Trim();
        }
        var parts = user.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && !parts[1].Contains('\\') && LooksLikeSecret(parts[1].Trim()))
        {
            notes.UserSecret = true;
            user = parts[0];
        }
        return user.Length == 0 ? null : user;
    }

    private static readonly Regex NoteSecretRx = new(@"(비밀번호|비번|패스워드|암호|password|passwd|\bpass|\bpw|\bpwd)\s*[:=]\s*\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static ImportedHost? Build(string? name, string? addressRaw, string? portRaw, string? protoRaw, string? group,
                                       string? user, string? os, string? note, string? jump, RowNotes notes)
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
        Protocol? proto = ParseProtocol(protoRaw) ?? addr.Scheme ?? InferProtocol(port, os);

        if (note != null && NoteSecretRx.IsMatch(CapMeta(note)!)) { notes.NoteSecret = true; note = null; }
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
