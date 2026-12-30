using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace Nubis;

/// <summary>미리보기 한 줄의 상태</summary>
public enum ImportStatus
{
    /// <summary>새로 등록할 호스트</summary>
    New,
    /// <summary>목록에 이미 있음 (주소·포트·종류가 같음)</summary>
    Existing,
    /// <summary>가져오기 결과 안에서 앞 줄과 겹침 — 첫 줄만 쓴다</summary>
    Duplicate,
    /// <summary>주소·포트가 잘못됨</summary>
    Invalid,
}

/// <summary>가져온 서버를 HostEntry 로 바꿀 때 쓸 값 (미리보기 화면의 옵션)</summary>
public sealed record ImportDefaults
{
    /// <summary>포트가 없는 SSH 서버에 넣을 포트 (설정의 기본 SSH 포트)</summary>
    public int SshPort { get; init; } = 22;
    /// <summary>포트가 없는 RDP 서버에 넣을 포트 (설정의 기본 RDP 포트)</summary>
    public int RdpPort { get; init; } = 3389;
    /// <summary>가져온 그룹 앞에 붙일 이름 ("상위 / 가져온 그룹"). null·빈 값이면 붙이지 않음</summary>
    public string? GroupPrefix { get; init; }
    /// <summary>null 이 아니면 모든 호스트를 이 그룹으로 ("" = 그룹 없음). GroupPrefix 보다 우선</summary>
    public string? GroupOverride { get; init; }
    /// <summary>SSH 호스트에 지정할 Vault 계정 (지정하면 가져온 사용자명은 넣지 않음)</summary>
    public Guid? SshVaultId { get; init; }
    /// <summary>RDP 호스트에 지정할 Vault 계정</summary>
    public Guid? RdpVaultId { get; init; }

    /// <summary>설정의 기본 포트로 채운 기본값</summary>
    public static ImportDefaults FromSettings() => new()
    {
        SshPort = HostEntry.PreferredPort(Protocol.Ssh),
        RdpPort = HostEntry.PreferredPort(Protocol.Rdp),
    };
}

/// <summary>미리보기 한 줄. 체크(IsSelected)만 화면에서 바뀐다</summary>
public sealed class ImportRow : INotifyPropertyChanged
{
    public ImportRow(ImportedHost source, ImportStatus status, HostEntry? host, HostEntry? existing, string message)
    {
        Source = source;
        Status = status;
        Host = host;
        Existing = existing;
        Message = message;
        _isSelected = IsSelectable;
    }

    /// <summary>파서가 읽은 원본</summary>
    public ImportedHost Source { get; }
    public ImportStatus Status { get; }
    /// <summary>등록할 호스트 (Invalid 이면 null). Existing 이면 갱신에 쓸 값</summary>
    public HostEntry? Host { get; }
    /// <summary>목록에 이미 있는 같은 호스트 (Existing 일 때)</summary>
    public HostEntry? Existing { get; }
    /// <summary>경고·안내 (점프 서버를 못 찾음, 클라우드 호스트라 건너뜀 등)</summary>
    public string Message { get; }

    /// <summary>체크할 수 있는 줄 — 새 호스트, 또는 클라우드가 아닌 기존 호스트 (갱신 옵션용)</summary>
    public bool IsSelectable => Status == ImportStatus.New || (Status == ImportStatus.Existing && Existing is { IsCloud: false });

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            var v = value && IsSelectable;
            if (_isSelected == v) return;
            _isSelected = v;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    // ----- 미리보기 표시용 -----
    // Host 가 없는 줄(오류)은 파서 값 그대로라 제어·양방향 문자를 지워서 보인다 (Host 가 있으면 ToHostEntry 가 이미 지움)
    public string NameText => Host?.Label is { Length: > 0 } l ? l
        : (ImportMerge.CleanText(Source.Name).Trim().Length > 0 ? ImportMerge.CleanText(Source.Name).Trim() : ImportMerge.CleanText(Source.Address).Trim());
    public string AddressText => Host?.Address ?? ImportMerge.CleanText(Source.Address).Trim();
    public string PortText => Host?.Port.ToString() ?? Source.Port?.ToString() ?? "";
    public string ProtocolText => Host != null ? Host.ProtocolText : Source.Protocol switch
    {
        Protocol.Ssh => "SSH",
        Protocol.Rdp => "RDP",
        _ => "",
    };
    public string GroupText => Host?.Group ?? ImportMerge.CleanText(Source.Group);
    /// <summary>로그인 사용자 — Vault 를 지정했으면 그 계정 이름 (기존 호스트는 UpdateExisting 실제 반영 결과와 일치)</summary>
    public string UserText
    {
        get
        {
            if (Status == ImportStatus.Existing && Existing is { } ex)
            {
                if (ex.VaultId is { } evid)
                    return VaultStore.Get(evid) is { } ev ? "Vault · " + ev.Name : "Vault";
                if (ex.IsCloud)
                    return ImportMerge.CleanText(ex.Username);
                var imported = ImportMerge.CleanText(Source.Username).Trim();
                if (ImportMerge.CanUpdateUsername(ex, imported, Host?.VaultId != null))
                    return imported;
                return ImportMerge.CleanText(ex.Username);
            }
            return Host?.VaultId is { } vid
                ? (VaultStore.Get(vid) is { } v ? "Vault · " + v.Name : "Vault")
                : (Host?.Username is { Length: > 0 } u ? u : ImportMerge.CleanText(Source.Username));
        }
    }
    public string StatusText => Status switch
    {
        ImportStatus.New => L.T("새 호스트"),
        ImportStatus.Existing => L.T("이미 있음"),
        ImportStatus.Duplicate => L.T("중복"),
        _ => L.T("오류"),
    };
    /// <summary>메모 칸: 경고가 있으면 앞에, 그다음 원본 메모·OS</summary>
    public string DetailText => string.Join(" · ", new[] { Message, Source.Note, Source.Os }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ImportMerge.CleanText(s).Trim()));

    /// <summary>줄 툴팁 (메모가 없으면 null — 빈 툴팁을 띄우지 않게)</summary>
    public string? DetailTip => DetailText is { Length: > 0 } t ? t : null;

    private string? _searchText;
    /// <summary>
    /// 미리보기 검색 대상 (이름 · 주소 · 그룹 · 사용자 · 메모). 줄 값은 바뀌지 않으므로 처음 한 번만 만든다 —
    /// 수천 줄에서 글자를 칠 때마다 줄마다 메모 문자열을 새로 합치지 않게
    /// </summary>
    public string SearchText => _searchText ??= string.Join("\n", NameText, AddressText, GroupText, UserText, DetailText);

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>미리보기 결과 (줄 목록 + 만들 때 쓴 옵션)</summary>
public sealed record ImportPlan(List<ImportRow> Rows, ImportDefaults Defaults);

/// <summary>등록 결과</summary>
public sealed record ImportApplyResult(int Added, int Updated, int Skipped, List<string> Warnings)
{
    /// <summary>새로 추가한 호스트 Id (추가한 순서). "가져온 호스트 보기" 처럼 등록 뒤 목록에서 골라 보여 줄 때 쓴다</summary>
    public IReadOnlyList<Guid> AddedIds { get; init; } = Array.Empty<Guid>();
    /// <summary>값이 바뀐 기존 호스트 Id (갱신한 순서)</summary>
    public IReadOnlyList<Guid> UpdatedIds { get; init; } = Array.Empty<Guid>();

    /// <summary>"N개 추가 · M개 갱신 · K개 건너뜀"</summary>
    public string Summary => L.F("{0}개 추가 · {1}개 갱신 · {2}개 건너뜀", Added, Updated, Skipped);
}

/// <summary>가져오기 창이 돌려주는 값 — 호출하는 쪽(MainWindow)이 ApplyTo 로 호스트 목록에 반영하고 저장한다</summary>
public sealed record ImportPlanResult(ImportPlan Plan, IReadOnlyList<ImportRow> Selected, bool UpdateExisting)
{
    public ImportApplyResult ApplyTo(List<HostEntry> hosts) => ImportMerge.Apply(Plan, Selected, hosts, UpdateExisting);
}

/// <summary>
/// 가져온 서버(ImportedHost) → HostEntry 변환 · 기존 목록과의 중복 판정 · 등록. UI 와 무관 (ImportMergeTests).
/// 비밀번호·키는 어떤 경우에도 넣지 않는다 — 계정은 Vault 로 지정한다.
/// </summary>
public static partial class ImportMerge
{
    /// <summary>ImportedHost 를 새 HostEntry 로 (주소·포트 검사는 하지 않음 — Plan 이 한다)</summary>
    public static HostEntry ToHostEntry(ImportedHost h, ImportDefaults d) => ToHostEntry(h, d, null);

    private static HostEntry ToHostEntry(ImportedHost h, ImportDefaults d, Dictionary<string, (string Cleaned, bool HasInvisible)>? cleanCache)
    {
        var proto = InferProtocol(h);
        var (address, addrPort) = SplitHostPort(h.Address);
        // 모든 파서의 공통 출구 — 이름·그룹·사용자명·OS·게이트웨이의 제어·양방향 문자는 여기서 지운다
        // (승인 창·감사 로그·목록에서 줄을 속이거나 글자 순서를 뒤집지 못하게)
        var name = CleanTextCached(h.Name, cleanCache).Cleaned.Trim();
        var vault = proto == Protocol.Rdp ? d.RdpVaultId : d.SshVaultId;
        var cleanGroup = CleanTextCached(h.Group, cleanCache).Cleaned;
        return new HostEntry
        {
            Label = name.Length > 0 ? name : address,
            Address = address,
            Protocol = proto,
            Port = h.Port ?? addrPort ?? (proto == Protocol.Rdp ? d.RdpPort : d.SshPort),
            Group = ResolveGroupCleaned(cleanGroup, d, cleanCache),
            // Vault 를 지정하면 계정은 Vault 가 정한다 (호스트에 따로 적지 않음)
            Username = vault == null ? CleanTextCached(h.Username, cleanCache).Cleaned.Trim() : "",
            VaultId = vault,
            Os = string.IsNullOrWhiteSpace(h.Os) ? null : CleanTextCached(h.Os, cleanCache).Cleaned.Trim(),
            // RDP 전용 값은 RDP 호스트에만 (호스트 편집기 · MCP 와 같은 규칙)
            RdpGateway = proto == Protocol.Rdp && !string.IsNullOrWhiteSpace(h.RdpGateway) ? CleanTextCached(h.RdpGateway, cleanCache).Cleaned.Trim() : null,
            RdpDisableNla = proto == Protocol.Rdp && h.RdpDisableNla,
        };
    }

    private static (string Cleaned, bool HasInvisible) CleanTextCached(string? s, Dictionary<string, (string Cleaned, bool HasInvisible)>? cache)
    {
        if (string.IsNullOrEmpty(s)) return ("", false);
        if (cache != null && cache.TryGetValue(s, out var hit)) return hit;
        var capped = s.Length > MaxMetadataLength ? s.Substring(0, MaxMetadataLength) : s;
        var hasInv = McpHelpers.HasInvisibleChars(capped);
        var cleaned = hasInv ? StripInvisible(capped) : capped;
        var res = (cleaned, hasInv);
        if (cache != null)
        {
            if (cache.Count >= 4096) cache.Clear();
            cache[s] = res;
        }
        return res;
    }

    private static string StripInvisible(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c < 0x20 || c is >= '\x7f' and <= '\x9f')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            else if (!McpHelpers.IsInvisibleFormatChar(s, i)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>이름·그룹·사용자명·메모 등 사람이 읽는 메타데이터 필드 최대 길이</summary>
    public const int MaxMetadataLength = 1024;

    /// <summary>
    /// 이름·그룹·사용자명처럼 사람이 읽는 값에서 제어 문자(줄바꿈·탭 등)는 공백으로, 보이지 않는 서식·양방향 문자는 지운다.
    /// 길이는 <see cref="MaxMetadataLength"/> 자로 제한한다. 아무것도 걸리지 않으면 같은 문자열을 그대로 돌려준다 (수천 줄 가져오기에서 할당을 피함)
    /// </summary>
    public static string CleanText(string? s) => CleanTextCached(s, null).Cleaned;

    private static string CapMetadata(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.Length > MaxMetadataLength ? s.Substring(0, MaxMetadataLength) : s;

    private static string TruncateSpec(string s) =>
        s.Length > 256 ? s.Substring(0, 256) + "…" : s;

    /// <summary>
    /// 주소 칸에 포트가 붙어 온 경우("host:2222" · "[v6]:22" · "[v6]")를 나눈다. 콜론이 여럿인 IPv6 는 그대로.
    /// 이렇게 하지 않으면 "host:2222" 가 주소로 등록돼 접속할 수 없다 (':' 는 IPv6 때문에 주소 글자로 허용됨)
    /// </summary>
    public static (string Host, int? Port) SplitHostPort(string address)
    {
        var span = (address ?? "").AsSpan().Trim();
        if (span.Length > MaxMetadataLength)
            return (span[..MaxMetadataLength].ToString(), null);
        var s = span.ToString();
        if (s.StartsWith('[') && s.IndexOf(']') is var close && close > 0)
        {
            var rest = s[(close + 1)..];
            var host6 = s[1..close].Trim();
            if (rest.Length == 0) return (host6, null);
            if (rest[0] == ':' && int.TryParse(rest[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p6) && p6 is >= 1 and <= 65535)
                return (host6, p6);
            return (s, null);
        }
        var colon = s.IndexOf(':');
        if (colon > 0 && colon == s.LastIndexOf(':') &&
            int.TryParse(s[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535)
            return (s[..colon], p);
        return (s, null);
    }

    /// <summary>종류: 출처에 있으면 그대로, 없으면 OS 에 Windows 가 있거나 포트가 3389 면 RDP, 아니면 SSH</summary>
    public static Protocol InferProtocol(ImportedHost h)
    {
        if (h.Protocol is { } p) return p;
        if (CapMetadata(h.Os).Contains("windows", StringComparison.OrdinalIgnoreCase) || (h.Port ?? SplitHostPort(h.Address).Port) == 3389) return Protocol.Rdp;
        return Protocol.Ssh;
    }

    /// <summary>그룹: "모두 이 그룹으로" 가 우선, 아니면 "앞에 붙일 이름 / 가져온 그룹"</summary>
    public static string ResolveGroup(string? group, ImportDefaults d) =>
        ResolveGroupCleaned(CleanText(group), d, null);

    private static string ResolveGroupCleaned(string cleanGroup, ImportDefaults d, Dictionary<string, (string Cleaned, bool HasInvisible)>? cleanCache)
    {
        if (d.GroupOverride != null) return CleanTextCached(d.GroupOverride, cleanCache).Cleaned.Trim();
        var p = CleanTextCached(d.GroupPrefix, cleanCache).Cleaned.Trim();
        var g = cleanGroup.Trim();
        if (p.Length > 0 && g.Length > 0) return $"{p} / {g}";
        return p.Length > 0 ? p : g;
    }

    /// <summary>미리보기: 줄마다 상태(새 호스트 / 이미 있음 / 중복 / 오류)와 등록할 HostEntry 를 만든다</summary>
    public static ImportPlan Plan(IEnumerable<ImportedHost> hosts, IReadOnlyList<HostEntry> existing, ImportDefaults d)
    {
        var list = hosts.ToList();
        var rows = new List<ImportRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        static string? ValidateHostAddress(ImportedHost h, Protocol proto, string rawTrimmed, string address) =>
            proto == Protocol.Local ? L.T("SSH 또는 RDP 서버만 가져올 수 있습니다.")
            : address.Length == 0 ? L.T("주소가 없습니다.")
            : !IsValidAddress(address) ? L.T("주소 형식이 올바르지 않습니다.")
            // 콜론이 하나뿐이면 IPv6 가 아니라 포트를 읽지 못한 "host:99999" · "host:ssh" 같은 값 (그대로 두면 접속할 수 없는 호스트가 생김)
            : address.Count(c => c == ':') == 1 ? L.T("주소 뒤의 포트 형식이 올바르지 않습니다.")
            // 괄호가 남아 있으면 SplitHostPort 가 읽지 못한 "[v6]:0" · "[v6]:99999" · "[v6]x" (괄호째 등록되면 접속할 수 없음)
            : address.IndexOfAny(new[] { '[', ']' }) >= 0 ? L.T("주소 뒤의 포트 형식이 올바르지 않습니다.")
            : (rawTrimmed.StartsWith('[') || address.Contains(':') || address.Contains('%')) && !IsValidIpv6WithOptionalZone(address) ? L.T("주소 형식이 올바르지 않습니다.")
            : (h.Port is < 1 or > 65535) ? L.T("포트는 1~65535 사이여야 합니다.")
            : null;

        var cleanCache = new Dictionary<string, (string Cleaned, bool HasInvisible)>(ReferenceEqualityComparer.Instance);
        // 점프 서버를 찾을 수 있는지 미리 보기 위한 이름·주소 (가져온 것 + 기존 SSH 호스트)
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addrs = new JumpAddressSet();
        // 가져온 SSH 호스트 색인 (점프 서버가 또 점프 서버를 거치는지 미리 보기 위함) — 이름 · 주소 · 주소|포트
        var importedJump = new Dictionary<string, ImportedHost>(StringComparer.OrdinalIgnoreCase);
        var jumpSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in list)
        {
            // 점프 서버는 SSH 호스트만 될 수 있다 (등록할 때도 SSH 만 찾음) — RDP 항목 이름으로 "찾음" 이라 미리 보이지 않게
            if (InferProtocol(h) != Protocol.Ssh) continue;
            var rawJumpTrimmed = (h.Address ?? "").Trim();
            var (ha, hp) = SplitHostPort(rawJumpTrimmed);
            if (ValidateHostAddress(h, Protocol.Ssh, rawJumpTrimmed, ha) != null) continue;
            var pp = h.Port ?? hp ?? d.SshPort;
            if (!jumpSeen.Add(Key(Protocol.Ssh, ha, pp))) continue;
            var cleanName = CleanTextCached(h.Name, cleanCache).Cleaned.Trim();
            if (cleanName.Length > 0) { names.Add(cleanName); importedJump.TryAdd("n:" + cleanName, h); }
            addrs.Add(ha, pp);
            importedJump.TryAdd("a:" + ha, h);
            importedJump.TryAdd("a:" + ha + "|" + pp.ToString(System.Globalization.CultureInfo.InvariantCulture), h);
        }
        SshLookup? existingSsh = null;
        var keptJump = new HashSet<object>(ReferenceEqualityComparer.Instance);    // 점프가 남는 가져온 줄
        var usedAsJump = new HashSet<object>(ReferenceEqualityComparer.Instance);  // 다른 줄의 점프 서버가 된 호스트
        foreach (var e in existing.Where(x => x.Protocol == Protocol.Ssh))
        {
            if (!string.IsNullOrWhiteSpace(e.Label)) names.Add(e.Label.Trim());
            foreach (var a in Addresses(e)) addrs.Add(a, e.Port);
        }
        // 기존 목록 대조용 색인 (줄마다 목록 전체를 훑지 않게 — 수백~수천 대 가져오기)
        var index = new ExistingIndex(existing);

        foreach (var h in list)
        {
            var proto = InferProtocol(h);
            var rawTrimmed = (h.Address ?? "").Trim();
            var address = SplitHostPort(rawTrimmed).Host;
            var error = ValidateHostAddress(h, proto, rawTrimmed, address);
            if (error != null)
            {
                rows.Add(new ImportRow(h, ImportStatus.Invalid, null, null, error));
                continue;
            }

            var host = ToHostEntry(h, d, cleanCache);
            var notes = new List<string>();
            var jumpCandidate = false;
            if (CleanTextCached(h.Name, cleanCache).HasInvisible || CleanTextCached(h.Group, cleanCache).HasInvisible || CleanTextCached(h.Username, cleanCache).HasInvisible)
                notes.Add(L.T("이름·그룹·사용자명의 제어 문자·보이지 않는 문자를 지웠습니다."));
            var jumpSpec = CleanTextCached(h.JumpHost, cleanCache).Cleaned.Trim();
            if (jumpSpec.Length > 0)
            {
                if (host.Protocol != Protocol.Ssh) notes.Add(L.T("RDP 는 점프 서버를 쓰지 않아 무시합니다."));
                else if (!CanResolveJump(jumpSpec, names, addrs)) notes.Add(L.F("점프 서버 '{0}' 를 찾지 못해 비워 둡니다.", TruncateSpec(jumpSpec)));
                else jumpCandidate = true;
            }

            if (!seen.Add(Key(host.Protocol, host.Address, host.Port)))
            {
                rows.Add(new ImportRow(h, ImportStatus.Duplicate, host, null, L.T("앞 줄과 주소·포트·종류가 같아 건너뜁니다.")));
                continue;
            }

            var match = index.Find(host.Protocol, host.Address, host.Port);
            if (match != null)
            {
                notes.Insert(0, match.IsCloud
                    ? L.F("클라우드 동기화 호스트 '{0}' 와 같아 바꾸지 않습니다.", match.DisplayName)
                    : L.F("목록의 '{0}' 와 같습니다.", match.DisplayName));
                rows.Add(new ImportRow(h, ImportStatus.Existing, host, match, string.Join(" ", notes)));
                continue;
            }
            // 점프 한 단계 규칙을 Apply 와 같은 순서(줄 순서, 먼저 연결한 쪽이 남음)로 미리 계산한다 — 새로 추가될 줄만
            if (jumpCandidate)
            {
                var target = ResolveJumpTarget(jumpSpec, importedJump, ref existingSsh, existing);
                var targetHasJump = target switch
                {
                    ImportedHost ih => keptJump.Contains(ih),
                    HostEntry he => he.JumpHostId != null,
                    _ => false,
                };
                if (targetHasJump || usedAsJump.Contains(h))
                    notes.Add(L.F("점프 서버는 한 단계만 지원합니다. 줄 순서상 먼저 연결된 쪽이 남고 {0} 의 점프 설정은 비웁니다.", host.DisplayName));
                else if (target != null)
                {
                    keptJump.Add(h);
                    usedAsJump.Add(target);
                }
            }
            rows.Add(new ImportRow(h, ImportStatus.New, host, null, string.Join(" ", notes)));
        }
        return new ImportPlan(rows, d);
    }

    /// <summary>
    /// 고른 줄을 호스트 목록에 반영한다 (목록을 바꾼다 — 저장은 호출한 쪽에서).
    /// 새 호스트는 추가, 이미 있는 호스트는 updateExisting 이면 이름·그룹·사용자명만 갱신 (Vault·클라우드 값 등은 그대로, 클라우드 호스트는 항상 건너뜀).
    /// 등록 직전에 목록과 다시 대조하므로 미리보기 뒤에 목록이 바뀌어도 중복 등록하지 않는다.
    /// Skipped = 미리보기 줄 중 추가·갱신되지 않은 줄 (체크 안 함 · 중복 · 오류 · 바뀐 값 없음 포함).
    /// </summary>
    public static ImportApplyResult Apply(ImportPlan plan, IEnumerable<ImportRow> selected, List<HostEntry> existing, bool updateExisting)
    {
        var picked = new HashSet<ImportRow>(selected, ReferenceEqualityComparer.Instance);
        var warnings = new List<string>();
        var added = new List<(ImportRow Row, HostEntry Host)>();
        var byName = new Dictionary<string, HostEntry>(StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.Ordinal);
        int addCount = 0, updateCount = 0;
        var updatedIds = new List<Guid>();
        var index = new ExistingIndex(existing);

        foreach (var row in plan.Rows)
        {
            if (row.Host is not { } src || row.Status is ImportStatus.Invalid or ImportStatus.Duplicate) continue;
            var name = CleanText(row.Source.Name).Trim();
            var match = index.Find(src.Protocol, src.Address, src.Port);
            // 고르지 않은 줄이라도 이미 목록에 있으면 점프 서버 이름으로 찾을 수 있게
            if (match != null && name.Length > 0) byName.TryAdd(name, match);
            if (!picked.Contains(row) || !done.Add(Key(src.Protocol, src.Address, src.Port))) continue;

            if (match != null)
            {
                if (updateExisting && !match.IsCloud && UpdateExisting(match, row, plan.Defaults))
                {
                    updateCount++;
                    updatedIds.Add(match.Id);
                }
                continue;
            }
            var host = src.Clone();
            host.Id = Guid.NewGuid();
            host.ProtectedPassword = null;
            host.KeyPath = null;
            host.JumpHostId = null;
            existing.Add(host);
            index.Add(host);
            added.Add((row, host));
            addCount++;
            if (name.Length > 0) byName.TryAdd(name, host);
        }

        // 점프 서버는 모두 추가한 뒤에 연결 (가져온 순서와 무관하게 찾도록)
        // SSH 호스트 색인은 한 번만 (점프 서버를 쓰는 호스트 수천 대 × 목록 전체를 훑지 않게)
        SshLookup? ssh = null;
        // 점프 서버는 한 단계만 지원 (McpHostRules.JumpError) — 점프 서버가 또 점프 서버를 거치거나(체인),
        // 이미 다른 호스트의 점프 서버인 호스트에 점프를 달거나, A↔B 순환이 되면 그 호스트의 점프를 비운다. 먼저 연결한 쪽이 남는다
        var usedAsJump = new HashSet<Guid>();
        foreach (var (row, host) in added)
        {
            var spec = CleanText(row.Source.JumpHost).Trim();
            if (spec.Length == 0 || host.Protocol != Protocol.Ssh) continue;
            ssh ??= new SshLookup(existing);
            var jump = ResolveJump(spec, byName, ssh);
            if (jump == null || jump.Id == host.Id || jump.Protocol != Protocol.Ssh)
                warnings.Add(L.F("{0}: 점프 서버 '{1}' 를 찾지 못해 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
            else if (McpHostRules.JumpError(host, jump) != null)
                warnings.Add(L.F("{0}: 점프 서버 '{1}' 도 점프 서버를 거쳐 접속합니다. 점프 서버는 한 단계만 지원해 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
            else if (usedAsJump.Contains(host.Id))
                warnings.Add(L.F("{0}: 이 호스트가 이미 다른 호스트의 점프 서버라 점프 서버 '{1}' 를 지정하지 않았습니다 (점프 서버는 한 단계만 지원).", host.DisplayName, TruncateSpec(spec)));
            else
            {
                host.JumpHostId = jump.Id;
                usedAsJump.Add(jump.Id);
            }
        }

        return new ImportApplyResult(addCount, updateCount, plan.Rows.Count - addCount - updateCount, warnings)
        {
            AddedIds = added.Select(x => x.Host.Id).ToList(),
            UpdatedIds = updatedIds.Distinct().ToList(),
        };
    }

    internal static bool CanUpdateUsername(HostEntry target, string user, bool defaultsHasVault)
    {
        if (user.Length == 0 || defaultsHasVault || target.VaultId != null) return false;
        if ((!string.IsNullOrEmpty(target.ProtectedPassword) || !string.IsNullOrEmpty(target.KeyPath))
            && !string.IsNullOrWhiteSpace(target.Username)
            && !string.Equals(target.Username, user, StringComparison.Ordinal))
            return false;
        return true;
    }

    /// <summary>기존 호스트 갱신: 이름·그룹·사용자명만 (가져온 값이 있을 때만, Vault 지정·인라인 자격 증명 보호 규칙 적용). 바뀌었으면 true</summary>
    private static bool UpdateExisting(HostEntry target, ImportRow row, ImportDefaults d)
    {
        var before = (target.Label, target.Group, target.Username);
        var name = CleanText(row.Source.Name).Trim();
        // 이름 칸이 없어 파서가 주소를 이름으로 채운 줄("10.0.0.1")이면 사용자가 붙여 둔 이름을 주소로 덮지 않는다
        if (name.Length > 0 && !IsAddressName(name, row.Source.Address)) target.Label = name;
        // 가져온 그룹 정보가 없으면 기존 그룹을 지우거나 "앞에 붙일 이름" 만으로 바꾸지 않는다
        // ("모두 이 그룹으로" 를 고른 경우만 그 값으로)
        if (d.GroupOverride != null) target.Group = CleanText(d.GroupOverride).Trim();
        else if (!string.IsNullOrWhiteSpace(CleanText(row.Source.Group))) target.Group = ResolveGroup(CleanText(row.Source.Group), d);
        var vault = target.Protocol == Protocol.Rdp ? d.RdpVaultId : d.SshVaultId;
        var user = CleanText(row.Source.Username).Trim();
        if (CanUpdateUsername(target, user, vault != null)) target.Username = user;
        return before != (target.Label, target.Group, target.Username);
    }

    /// <summary>이름이 주소 그 자체인지 ("host:2222" · "[v6]" 처럼 포트 · 괄호가 붙은 형태 포함 — 이름 쪽에 괄호 · 포트가 있어도)</summary>
    private static bool IsAddressName(string name, string address)
    {
        var a = address.Trim();
        if (a.Length == 0) return false;
        return name.Equals(a, StringComparison.OrdinalIgnoreCase)
            || SplitHostPort(name).Host.Equals(SplitHostPort(a).Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>목록에서 같은 호스트 (주소 대소문자 무시 + 포트 + 종류). 클라우드 호스트는 사설·공인 IP 도 비교</summary>
    public static HostEntry? FindExisting(IEnumerable<HostEntry> existing, Protocol protocol, string address, int port) =>
        existing.FirstOrDefault(e => e.Protocol == protocol && e.Port == port &&
                                     Addresses(e).Any(a => a.Equals(address, StringComparison.OrdinalIgnoreCase)));

    private static IEnumerable<string> Addresses(HostEntry e)
    {
        foreach (var a in new[] { e.Address, e.PrivateIp, e.PublicIp })
            if (!string.IsNullOrWhiteSpace(a)) yield return a.Trim();
    }

    private static string Key(Protocol p, string address, int port) => $"{p}|{address.Trim().ToLowerInvariant()}|{port}";

    /// <summary>IP · 호스트명에 쓸 수 있는 글자만 (공백·@·/ 등이 있으면 잘못 읽은 값)</summary>
    public static bool IsValidAddress(string address) =>
        address.Length is > 0 and <= 253 && address.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '%' or '[' or ']');

    /// <summary>유효한 IPv6 주소(선택적 %zone 접미사 하나, 영숫자·.·_·- 만 허용)</summary>
    internal static bool IsValidIpv6WithOptionalZone(string host)
    {
        if (host.IndexOfAny(new[] { '[', ']' }) >= 0) return false;
        var ipPart = host;
        var pct = host.IndexOf('%');
        if (pct >= 0)
        {
            if (host.IndexOf('%', pct + 1) >= 0) return false;
            var zone = host[(pct + 1)..];
            if (zone.Length == 0 || !zone.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
            ipPart = host[..pct];
        }
        return ipPart.Contains(':') && IPAddress.TryParse(ipPart, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
    }

    /// <summary>
    /// 점프 서버 표기 → (주소, 포트). "user@host:port" · "[v6]:port" · "host". 여러 단계("a,b")면 대상 바로 앞(마지막) 단계.
    /// </summary>
    public static (string Host, int? Port) ParseJumpSpec(string spec)
    {
        var s = spec.Trim();
        var comma = s.LastIndexOf(',');
        if (comma >= 0) s = s[(comma + 1)..].Trim();
        var at = s.LastIndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close > 0)
            {
                var host6 = s[1..close];
                var rest = s[(close + 1)..];
                if (rest.Length == 0) return (host6, null);
                if (rest.Length > 1 && rest[0] == ':' &&
                    int.TryParse(rest[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p6) &&
                    p6 is >= 1 and <= 65535)
                    return (host6, p6);
                return (s, null);
            }
        }
        var colon = s.IndexOf(':');
        if (colon > 0 && colon == s.LastIndexOf(':') &&
            int.TryParse(s[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) &&
            port is >= 1 and <= 65535)
            return (s[..colon], port);
        return (s, null);
    }

    /// <summary>점프 서버로 쓸 호스트(가져온 ImportedHost · 기존 HostEntry)를 찾는다 — 미리보기 안내용. 못 찾으면 null</summary>
    private static object? ResolveJumpTarget(string spec, Dictionary<string, ImportedHost> imported, ref SshLookup? existingSsh, IReadOnlyList<HostEntry> existing)
    {
        spec = spec.Trim();
        ImportedHost? t = null;
        if (!imported.TryGetValue("n:" + spec, out t))
        {
            var (host, port) = ParseJumpSpec(spec);
            if (host.Length > 0 && !imported.TryGetValue("n:" + host, out t))
            {
                var key = port == null ? "a:" + host : "a:" + host + "|" + port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                imported.TryGetValue(key, out t);
            }
        }
        if (t != null) return t;
        existingSsh ??= new SshLookup(existing);
        return ResolveJump(spec, new Dictionary<string, HostEntry>(), existingSsh);
    }

    private static bool CanResolveJump(string spec, HashSet<string> names, JumpAddressSet addrs)
    {
        if (names.Contains(spec.Trim())) return true;
        var (host, port) = ParseJumpSpec(spec);
        return host.Length > 0 && (names.Contains(host) || addrs.Contains(host, port));
    }
}
