using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 엑셀 · 구글 시트에서 복사한 표(탭 구분)나 CSV(쉼표 · 세미콜론)로 된 서버 목록을 읽는다.
/// - 구분자 자동 감지 (탭 > ; > ,), RFC4180 따옴표 (구분자 · 큰따옴표 두 번 · 줄바꿈 포함 칸)
/// - 앞쪽 줄에서 머리글(열 이름, 한국어 · 영어 동의어)을 찾아 매핑, 없으면 줄마다 값 모양으로 추정
/// - 비밀번호 열은 절대 읽지 않는다 (경고만 한 번)
/// UI 와 무관한 순수 함수 — TableImportTests 로 검증한다.
/// </summary>
public static partial class TableImport
{
    /// <summary>가져올 최대 호스트 수</summary>
    public const int MaxHosts = 10_000;
    /// <summary>받아들이는 최대 입력 길이 (8M자)</summary>
    public const int MaxChars = 8 * 1024 * 1024;
    /// <summary>읽을 최대 행 수</summary>
    public const int MaxRows = 50_000;
    /// <summary>행당 저장할 최대 열 수</summary>
    public const int MaxColumns = 128;

    private enum Field { Name, Address, WeakAddress, Host, Id, Port, Protocol, Group, User, Os, Note, Jump, Password }

    /// <summary>머리글 동의어 (정규화한 형태로 비교: 소문자, 공백 · _ · - · . 등 제거)</summary>
    private static readonly Dictionary<string, Field> HeaderNames = BuildHeaderNames();

    private static Dictionary<string, Field> BuildHeaderNames()
    {
        var d = new Dictionary<string, Field>(StringComparer.Ordinal);
        void Add(Field f, params string[] names) { foreach (var n in names) d[NormHeader(n)] = f; }
        Add(Field.Name, "name", "이름", "호스트명", "호스트 이름", "서버명", "서버 이름", "서버", "server", "server name",
            "hostname", "host name", "label", "display name", "표시 이름", "장비명", "명칭", "computer name", "컴퓨터 이름",
            "호스트네임", "서버네임", "장비 이름", "시스템명", "노드명", "인스턴스 이름", "instance name", "vm", "vm name", "vm 이름", "가상 머신", "node name", "device name");
        Add(Field.Address, "address", "주소", "ip", "ip address", "ip 주소", "ip addr", "아이피", "addr", "접속 주소", "ip/port", "ip/포트",
            "fqdn", "dns", "dns name", "private ip", "public ip", "사설 ip", "공인 ip", "내부 ip", "외부 ip", "ipv4", "ipv6");
        Add(Field.Host, "host", "호스트");
        Add(Field.Id, "id");
        Add(Field.Port, "port", "포트", "포트 번호", "port number", "ssh port", "rdp port");
        Add(Field.Protocol, "protocol", "프로토콜", "종류", "type", "유형", "접속 방식", "접속 유형", "connection", "connection type");
        Add(Field.Group, "group", "그룹", "분류", "환경", "folder", "폴더", "env", "environment", "category", "카테고리", "구분",
            "project", "프로젝트");
        Add(Field.User, "user", "username", "user name", "사용자", "사용자명", "계정", "계정명", "login", "login id", "account", "user id", "userid",
            "아이디", "사용자 id", "계정 id", "접속 id", "로그인 id", "ssh id", "login user", "로그인 계정", "접속 사용자");
        Add(Field.Os, "os", "운영체제", "운영 체제", "platform", "플랫폼", "os type", "os name", "operating system",
            "os 종류", "os 버전", "os version", "운영체제 종류", "운영체제 버전", "os 정보", "guest os", "게스트 os", "platform details", "플랫폼 세부 정보");
        Add(Field.Note, "note", "notes", "설명", "비고", "description", "purpose", "용도", "memo", "메모", "comment", "comments",
            "주석", "역할", "role");
        Add(Field.Jump, "jump", "jump host", "jump server", "점프", "점프 서버", "점프 호스트", "bastion", "bastion host", "배스천",
            "proxyjump", "proxy jump", "경유", "경유 서버");
        Add(Field.Password, "password", "비밀번호", "pw", "passwd", "pass", "pwd", "패스워드", "암호", "secret", "비번");
        return d;
    }

    private static readonly Regex Ipv4 = new(@"^\d{1,3}(\.\d{1,3}){3}$", RegexOptions.CultureInvariant);
    private static readonly Regex HostnameRx = new(
        @"^(?=.{1,253}$)([a-z0-9_]([a-z0-9_-]{0,61}[a-z0-9_])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OsWordRx = new(
        @"^(windows|linux|ubuntu|centos|rhel|red ?hat|debian|rocky|alma(linux)?|amazon ?linux|suse|freebsd|unix)(\s.*|\d[\d.]*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] LinuxWords =
        { "linux", "ubuntu", "centos", "rhel", "red hat", "redhat", "debian", "rocky", "alma", "suse", "fedora", "oracle linux", "freebsd", "unix" };

    /// <summary>붙여 넣은 표 텍스트 → 가져올 서버 목록 + 경고</summary>
    public static ImportResult Parse(string text)
    {
        var result = ImportResult.Empty();
        if (string.IsNullOrWhiteSpace(text)) return result;

        if (text.Length > MaxChars)
        {
            result.Warnings.Add(L.F("표 데이터가 너무 큽니다 ({0}자 이하).", MaxChars));
            return result;
        }
        text = text.TrimStart('\uFEFF');
        var sep = SepLine.Match(text);
        var delim = sep.Success ? (sep.Groups[1].Value == "\\t" ? '\t' : sep.Groups[1].Value[0]) : DetectDelimiter(text);
        var rows = ReadRows(text, delim, out var unclosedQuote, out var rowLimitHit);
        if (sep.Success) rows[rows.FindIndex(r => !IsBlank(r))].Clear();   // 행 번호는 그대로 두고 내용만 비운다

        int first = rows.FindIndex(r => !IsBlank(r));
        if (first < 0) return result;

        var (headerRow, map, _) = FindHeader(rows);
        var sections = map != null ? SplitSections(rows, headerRow, map) : new List<Section>();
        bool passwordWarned = sections.Any(s => s.Map.ContainsKey(Field.Password));
        if (passwordWarned)
            result.Warnings.Add(L.T("비밀번호 열은 가져오지 않습니다. 계정은 등록할 때 Vault 로 지정하세요."));
        if (sections.Any(s => s.NoAddressColumn))
            result.Warnings.Add(L.T("주소(IP) 열을 찾지 못했습니다. 이름 열이 주소 형태인 줄만 가져옵니다."));
        var unused = sections.SelectMany(s => UnusedHeaders(rows, s)).Distinct().ToList();
        if (unused.Count > 0) result.Warnings.Add(L.F("가져오지 않은 열: {0}", JoinHeaders(unused)));
        var serial = map == null ? SerialColumns(rows) : new HashSet<int>();

        var missing = new List<int>();
        var badPort = new List<int>();
        var badUser = new List<int>();
        var badNote = new List<int>();
        var unnamed = new List<int>();
        var extraIp = new List<int>();
        var outerPort = new List<int>();
        var webPort = new List<int>();
        var filledPublic = new List<int>();
        bool urlPassword = false, jumpSecret = false;
        // 엑셀에서 병합한 그룹 칸은 복사하면 첫 줄에만 값이 있고 나머지는 빈 칸 → 위 줄의 그룹으로 채운다
        // 병합 셀은 붙어 있는 줄에만 걸치므로 빈 줄을 만나면 끊는다 (빈 줄로 나눈 다음 묶음은 그룹이 없는 게 의도일 수 있음).
        // 주소가 없어 건너뛴 줄이라도 그룹 칸에 값이 있으면 그 값부터 아래로 채운다
        string? lastGroup = null;
        var lastPlace = new Dictionary<int, string>();   // 고객사 · 지점 열 → 위 줄의 값
        int filledGroups = 0;
        bool hostLimitHit = false;
        int sectionIndex = -1;
        for (int i = first; i < rows.Count; i++)
        {
            if (sectionIndex + 1 < sections.Count && i == sections[sectionIndex + 1].FirstRow) { i = sections[++sectionIndex].HeaderRow; lastGroup = null; lastPlace.Clear(); continue; }
            if (IsBlank(rows[i])) { lastGroup = null; lastPlace.Clear(); continue; }
            var cells = rows[i].Select(c => Narrow(c).Trim()).ToList();
            int rowNo = i + 1;   // 표의 행 번호 (머리글 · 빈 줄 포함, 1부터)
            var notes = new RowNotes();
            // 첫 머리글보다 위: 제목 줄은 조용히 넘기고, 주소 칸이 있는 줄만 머리글 없는 줄로 읽는다 (데이터를 말없이 버리지 않게)
            var section = sectionIndex >= 0 ? sections[sectionIndex] : null;
            if (section == null && map != null && !IsRowAboveHeader(cells)) continue;
            if (section != null && FillPublicIp(cells, section, i)) filledPublic.Add(rowNo);
            var host = section != null ? FromHeader(cells, section, notes) : FromCells(cells, serial, notes);
            if (notes.PortBad) badPort.Add(rowNo);
            if (notes.UserSecret) badUser.Add(rowNo);
            if (notes.NoteSecret) badNote.Add(rowNo);
            if (notes.UnnamedCell) unnamed.Add(rowNo);
            if (notes.ExtraIp) extraIp.Add(rowNo);
            if (notes.OuterPort) outerPort.Add(rowNo);
            if (notes.WebPort) webPort.Add(rowNo);
            urlPassword |= notes.UrlPassword;
            jumpSecret |= notes.JumpSecret;
            bool fillGroups = section != null && section.Map.ContainsKey(Field.Group);
            if (fillGroups)
            {
                if (CapMeta(NormalizeGroup(CapMeta(Cell(cells, section!.Map, Field.Group)))) is { } rowGroup) lastGroup = rowGroup;
                // "-" 처럼 그룹이 없다고 적은 줄은 위 줄의 그룹으로 채우지 않는다 (빈 칸 = 병합된 셀일 때만)
                else if (section.Map[Field.Group].Any(g => g < cells.Count && cells[g].Length > 0)) lastGroup = null;
            }
            var place = section != null ? PlaceOf(cells, section, lastPlace) : null;
            if (host == null) { missing.Add(rowNo); continue; }
            if (result.Hosts.Count >= MaxHosts) { hostLimitHit = true; break; }
            if (fillGroups && host.Group == null && lastGroup != null) { host = host with { Group = lastGroup }; filledGroups++; }
            result.Hosts.Add(place == null ? host : host with { Place = place });
        }
        var droppedAddress = sections.SelectMany(s => Enumerable.Range(0, s.Header.Count).Where(c => s.DroppedAddress[c]).Select(c => ShownHeader(s, c))).OfType<string>().Distinct().ToList();
        if (droppedAddress.Count > 0)
            result.Warnings.Add(L.F("주소 열이 여러 개라 한 줄에 하나만 접속 주소로 씁니다. 쓰지 않은 값이 있는 열: {0}", JoinHeaders(droppedAddress)));
        if (extraIp.Count > 0)
            result.Warnings.Add(L.F("IP 가 여러 개라 첫 번째만 접속 주소로 쓴 줄 ({0}개): {1}", extraIp.Count, FormatRows(extraIp)));
        if (urlPassword && !passwordWarned)
            result.Warnings.Add(L.T("비밀번호 열은 가져오지 않습니다. 계정은 등록할 때 Vault 로 지정하세요."));
        if (badUser.Count > 0)
            result.Warnings.Add(L.F("사용자 칸에 비밀번호로 보이는 값이 함께 있어 사용자명만 가져온 줄 ({0}개): {1}", badUser.Count, FormatRows(badUser)));
        if (jumpSecret)
            result.Warnings.Add(L.T("점프 서버 표기에 들어 있던 비밀번호는 가져오지 않았습니다."));
        if (badNote.Count > 0)
            result.Warnings.Add(L.F("비밀번호가 적힌 메모를 가져오지 않은 줄 ({0}개): {1}", badNote.Count, FormatRows(badNote)));
        if (unnamed.Count > 0)
            result.Warnings.Add(L.F("머리글이 없어 비밀번호일 수 있는 칸은 이름으로 쓰지 않고 주소를 이름으로 한 줄 ({0}개): {1}. 이름을 가져오려면 첫 줄에 열 이름(이름 · IP 등)을 넣으세요.", unnamed.Count, FormatRows(unnamed)));
        if (hostLimitHit)
            result.Warnings.Add(L.F("호스트가 {0}개를 넘어 나머지는 가져오지 않았습니다.", MaxHosts));
        if (filledGroups > 0)
            result.Warnings.Add(L.F("그룹 칸이 빈 {0}개 줄은 위 줄의 그룹으로 채웠습니다 (병합된 셀). 다르면 미리보기에서 확인하세요.", filledGroups));
        if (filledPublic.Count > 0)
            result.Warnings.Add(L.F("공인 IP 칸이 비고 외부 포트가 적혀 위 줄의 공인 IP 로 채운 줄 ({0}개, 병합된 셀): {1}. 다르면 미리보기에서 확인하세요.", filledPublic.Count, FormatRows(filledPublic)));
        if (webPort.Count > 0)
            result.Warnings.Add(L.F("외부 포트 80 · 443 을 웹 서비스의 포트로 보고 쓰지 않은 줄 ({0}개): {1}", webPort.Count, FormatRows(webPort)));
        if (outerPort.Count > 0)
            result.Warnings.Add(L.F("공인 IP 를 알 수 없어 외부 포트를 쓰지 않고 사설 IP 와 내부 포트(없으면 기본 포트)로 가져온 줄 ({0}개): {1}", outerPort.Count, FormatRows(outerPort)));

        if (missing.Count > 0)
            result.Warnings.Add(L.F("주소가 없어 건너뛴 줄 ({0}개): {1}", missing.Count, FormatRows(missing)));
        if (badPort.Count > 0)
            result.Warnings.Add(L.F("포트 값이 올바르지 않아 무시한 줄 ({0}개): {1}", badPort.Count, FormatRows(badPort)));
        if (rowLimitHit)
            result.Warnings.Add(L.F("표 행 수가 {0}행을 넘어 나머지는 가져오지 않았습니다.", MaxRows));
        if (unclosedQuote)
            result.Warnings.Add(L.T("닫히지 않은 따옴표가 있습니다. 마지막 줄의 내용을 확인하세요."));
        return result;
    }

    // ───────── 구분자 · 행 읽기 ─────────

    /// <summary>엑셀이 읽는 구분자 지정 줄 ("sep=;")</summary>
    private static readonly Regex SepLine = new(@"^\s*""?sep=(\\t|[^\r\n""])""?[,;\t ]*(?=\r|\n|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 앞쪽 비어 있지 않은 줄에서 구분자를 고른다. 절반 이상의 줄에 탭이 있으면 탭(엑셀 복사).
    /// 아니면 후보마다 나눠 보고 머리글 열이 많이 매핑되는 것 → 주소 칸이 있는 줄이 많은 것 → 줄마다 칸 수가 같은 것 순 (같으면 탭 > ; > ,) —
    /// 쉼표 CSV 의 메모 칸에 든 세미콜론을 구분자로 고르지 않게
    /// </summary>
    private static char DetectDelimiter(string text)
    {
        // 앞쪽 줄만 필요하므로 전체를 Split 하지 않는다 (수만 줄 붙여넣기에서 줄 배열을 한 벌 더 만들지 않게)
        var sample = new List<string>(HeaderSearchRows);
        int end = 0;
        for (int pos = 0; sample.Count < HeaderSearchRows && pos < text.Length;)
        {
            int nl = text.IndexOfAny(new[] { '\r', '\n' }, pos);
            var line = nl < 0 ? text[pos..] : text[pos..nl];
            if (nl < 0) pos = text.Length;
            else if (text[nl] == '\r' && nl + 1 < text.Length && text[nl + 1] == '\n') pos = nl + 2;
            else pos = nl + 1;
            if (line.Trim().Length > 0) sample.Add(line);
            end = pos;
        }
        if (sample.Count(l => CountOutsideQuotes(l, '\t') > 0) >= (sample.Count + 1) / 2) return '\t';
        var present = new[] { '\t', ';', ',' }.Where(c => sample.Any(l => CountOutsideQuotes(l, c) > 0)).ToList();
        if (present.Count == 0) return ',';
        if (present.Count == 1) return present[0];

        var head = text[..end];
        var best = present[0];
        (int, int, int) bestScore = (-1, -1, -1);
        foreach (var c in present)
        {
            var rows = ReadRows(head, c, out _, out _).Where(r => !IsBlank(r)).ToList();
            var score = (FindHeader(rows).Score,
                         rows.Count(r => AddressIndex(r.Select(x => Narrow(x).Trim()).ToList()) >= 0),
                         rows.Where(r => r.Count > 1).GroupBy(r => r.Count).Select(g => g.Count()).DefaultIfEmpty(0).Max());
            if (score.CompareTo(bestScore) > 0) { best = c; bestScore = score; }
        }
        return best;
    }

    private static int CountOutsideQuotes(string line, char c)
    {
        int n = 0;
        bool inQ = false;
        foreach (var ch in line)
        {
            if (ch == '"') inQ = !inQ;
            else if (ch == c && !inQ) n++;
        }
        return n;
    }

    /// <summary>RFC4180 방식으로 행 · 칸을 나눈다 (따옴표 칸 안의 구분자 · 줄바꿈 · "" 처리). 빈 줄도 행으로 남겨 행 번호를 맞춘다</summary>
    private static List<List<string>> ReadRows(string text, char delim, out bool unclosedQuote, out bool rowLimitHit)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false, quoted = false, hasText = false;
        rowLimitHit = false;

        void EndCell()
        {
            if (row.Count < MaxColumns) row.Add(cell.ToString());
            cell.Clear();
            quoted = false;
            hasText = false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        if (row.Count < MaxColumns) cell.Append('"');
                        i++;
                    }
                    else inQuotes = false;
                }
                else if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (row.Count < MaxColumns) cell.Append('\n');
                }
                else if (row.Count < MaxColumns) cell.Append(c);
                continue;
            }
            if (c == '"' && !hasText && !quoted)
            {
                // 칸 시작(앞 공백만 있음)의 따옴표 → 따옴표 칸
                cell.Clear();
                inQuotes = true;
                quoted = true;
                continue;
            }
            if (c == delim) { EndCell(); continue; }
            if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                EndCell();
                rows.Add(row);
                if (rows.Count >= MaxRows)
                {
                    rowLimitHit = i + 1 < text.Length;
                    unclosedQuote = false;
                    return rows;
                }
                row = new List<string>();
                continue;
            }
            if (row.Count < MaxColumns) cell.Append(c);
            if (!char.IsWhiteSpace(c)) hasText = true;
        }

        unclosedQuote = inQuotes;
        // 마지막 줄 (텍스트가 줄바꿈으로 끝나면 빈 행을 더하지 않는다)
        if (cell.Length > 0 || row.Count > 0 || quoted)
        {
            if (rows.Count < MaxRows)
            {
                EndCell();
                rows.Add(row);
            }
            else
            {
                rowLimitHit = true;
            }
        }
        return rows;
    }

    private static string? CapMeta(string? s) =>
        s != null && s.Length > ImportMerge.MaxMetadataLength ? s.Substring(0, ImportMerge.MaxMetadataLength) : s;

    private static bool IsBlank(List<string> row) => row.All(c => c.Trim().Length == 0);
}
