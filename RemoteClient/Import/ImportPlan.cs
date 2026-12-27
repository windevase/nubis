using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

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

/// <summary>
/// 이미 있는 호스트를 갱신하면 바뀔 값 (이름 · 그룹 · 사용자명의 이전 → 이후). 미리보기 · 승인 창이 실제 결과를 보여 주고,
/// 등록할 때도 같은 계산을 쓴다 (화면에 보인 것과 실제로 바뀌는 것이 어긋나지 않게)
/// </summary>
public sealed record ImportUpdate(string OldLabel, string NewLabel, string OldGroup, string NewGroup, string OldUsername, string NewUsername)
{
    /// <summary>실제로 바뀌는 값이 있는지</summary>
    public bool HasChange => OldLabel != NewLabel || OldGroup != NewGroup || OldUsername != NewUsername;

    /// <summary>호스트의 지금 값이 계산할 때와 같은지 (승인을 기다리는 동안 다른 경로가 바꿨는지)</summary>
    public bool StillMatches(HostEntry h) => h.Label == OldLabel && h.Group == OldGroup && h.Username == OldUsername;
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
    /// <summary>Plan 에 넘긴 바로 그 항목 (Source 는 공유 공인 IP 를 뺀 사본일 수 있음) — 미리보기를 다시 만들 때 사용자가 바꾼 체크를 이어 주는 키</summary>
    internal ImportedHost? Origin { get; set; }
    public ImportStatus Status { get; }
    /// <summary>등록할 호스트 (Invalid 이면 null). Existing 이면 갱신에 쓸 값</summary>
    public HostEntry? Host { get; }
    /// <summary>목록에 이미 있는 같은 호스트 (Existing 일 때)</summary>
    public HostEntry? Existing { get; }
    /// <summary>갱신하면 바뀔 값 (이미 있는, 클라우드가 아닌 호스트일 때만)</summary>
    public ImportUpdate? Update { get; init; }
    /// <summary>경고·안내 (점프 서버를 못 찾음, 클라우드 호스트라 건너뜀 등)</summary>
    public string Message { get; }
    /// <summary>점프 서버로 연결될 호스트 (ImportedHost · HostEntry, 찾지 못했으면 null)</summary>
    internal object? JumpTarget { get; init; }
    /// <summary>JumpTarget 이 사설 IP 가 같은 배스천 가운데 하나라 목록의 호스트와 짝지을 때 쓰지 않음 — 등록할 때도 미리보기와 같게</summary>
    internal bool JumpTwins { get; init; }
    /// <summary>점프 서버 칸에 이 줄 자신을 적음 — 등록할 때도 미리보기와 같은 값으로 짝짓게</summary>
    internal bool OwnJump { get; init; }
    /// <summary>점프 서버가 될 표의 줄 (목록에서 찾았거나 없으면 null). 표기가 가리키는 줄이 중복 줄이면 그 대신 등록되는 줄</summary>
    internal ImportRow? JumpRow { get; set; }
    /// <summary>점프 서버가 될 목록의 호스트 (표의 줄을 거치면 null — JumpRow). 표기가 중복 줄을 가리켜도 그 줄과 이름 · 주소가 같은 호스트가 목록에 있으면 그 호스트</summary>
    internal HostEntry? JumpHost { get; set; }
    /// <summary>점프 서버가 될 줄이 아직 목록에 없는 새 호스트인데 함께 고르지 않아, 등록하면 점프 서버가 비게 되는가 (ImportMerge.Apply 와 같은 규칙)</summary>
    internal bool LosesJump(IReadOnlySet<ImportRow> picked) => JumpLabel is { Length: > 0 } && JumpRow is { Status: ImportStatus.New } jump && !picked.Contains(jump);
    /// <summary>등록하면 거치게 될 점프 서버 "bastion (2.2.2.2)". "" = 거치지 않음 (찾지 못함 · 한 단계 제한), null = 계산하지 않은 줄</summary>
    internal string? JumpLabel { get; init; }
    /// <summary>점프 서버로 볼 서버가 여러 곳에 있어 비운 줄 (등록 결과의 경고가 "찾지 못해" 로 나오지 않게)</summary>
    internal bool JumpAmbiguous { get; init; }
    /// <summary>점프 한 단계 규칙으로 비운 줄 — 어떤 줄을 고르든 등록할 때도 비운다 (미리보기 · 승인 창과 결과가 같게)</summary>
    internal bool JumpDropped { get; init; }
    /// <summary>등록하면 거치게 될 점프 서버 안내 ("점프 서버 bastion (2.2.2.2)", 없으면 null)</summary>
    internal string? JumpText => JumpLabel is { Length: > 0 } j ? L.F("점프 서버 {0}", j) : null;
    /// <summary>사설 · 공인 IP 를 둘 다 읽은 새 호스트에서 접속 주소가 아닌 쪽 ("공인 1.2.3.4", 없으면 null)</summary>
    internal string? OtherAddressText => Status != ImportStatus.New || Host is not { HasPublicIp: true } h ? null
        : h.UsePublicIp ? L.F("사설 {0}", h.Address) : L.F("공인 {0}", h.PublicIp);

    /// <summary>체크할 수 있는 줄 — 새 호스트, 또는 클라우드가 아닌 기존 호스트 (갱신 옵션용)</summary>
    public bool IsSelectable => Status == ImportStatus.New || (Status == ImportStatus.Existing && Existing is { IsCloud: false });

    /// <summary>고르면 목록이 바뀌는 줄인가 — 새 호스트이거나, 갱신하면 실제로 바뀌는 값이 있는 기존 호스트 (가져오기 창의 합계와 MCP 의 선택이 같이 쓴다)</summary>
    internal bool ChangesAnything => Status != ImportStatus.Existing || Update is not { HasChange: false };

    /// <summary>목록에 주소가 같은 호스트가 여럿인데 이름으로도 가릴 수 없어 새 호스트로 둔 줄 (LikelySame 으로 기본 선택에서 뺀다)</summary>
    internal bool MatchUnclear { get; init; }

    private bool _likelySame;
    /// <summary>앞 줄이나 목록의 호스트와 공인 IP 만(이름이 없으면 점프 서버만) 다르거나 맞는 호스트가 여럿이라(MatchUnclear) 같은 서버일 수 있는 새 호스트 — 기본으로 고르지 않는다 (미리보기를 만들 때만 정함)</summary>
    internal bool LikelySame
    {
        get => _likelySame;
        set => (_likelySame, _isSelected) = (value, IsSelectable && !value && !_jumpUnsure);
    }

    private bool _jumpUnsure;
    /// <summary>점프 서버가 다른 지점의 것일 수 있는 새 호스트 — 연결은 하지만 기본으로 고르지 않는다 (미리보기를 만들 때만 정함)</summary>
    internal bool JumpUnsure
    {
        get => _jumpUnsure;
        init => (_jumpUnsure, _isSelected) = (value, _isSelected && !value);
    }

    /// <summary>JumpUnsure 의 까닭이 점프 서버의 포트뿐임 — 안내 · 확인 창 · 승인 창이 "다른 지점" 이 아니라 포트를 확인하게 한다</summary>
    internal bool JumpPortOnly { get; init; }

    /// <summary>사용자가 확인하고 골라야 하는 새 호스트 (LikelySame · JumpUnsure) — 상태 칸에 "확인 필요" 로 보인다</summary>
    public bool NeedsCheck => LikelySame || JumpUnsure;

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
    // "이미 있음" 줄은 새로 만들 때의 값이 아니라 갱신한 뒤의 값을 보인다 (클라우드 호스트처럼 바꾸지 않는 줄은 지금 값).
    // 가져온 그룹이 없으면 기존 그룹이 남고(앞에 붙일 이름만으로 바뀌지 않음), 고른 Vault 는 새 호스트에만 연결된다
    public string NameText => (Update?.NewLabel ?? Existing?.DisplayName) is { Length: > 0 } now ? now : Host?.Label is { Length: > 0 } l ? l
        : (ImportMerge.CleanText(Source.Name).Trim().Length > 0 ? ImportMerge.CleanText(Source.Name).Trim() : ImportMerge.CleanText(Source.Address).Trim());
    public string AddressText => Host?.EffectiveAddress ?? ImportMerge.CleanText(Source.Address).Trim();
    public string PortText => Host?.Port.ToString() ?? Source.Port?.ToString() ?? "";
    public string ProtocolText => Host != null ? Host.ProtocolText : Source.Protocol switch
    {
        Protocol.Ssh => "SSH",
        Protocol.Rdp => "RDP",
        _ => "",
    };
    public string GroupText => Update?.NewGroup ?? Existing?.Group ?? Host?.Group ?? ImportMerge.CleanText(Source.Group);
    /// <summary>로그인 사용자 — Vault 를 지정했으면(이미 있는 호스트는 그 호스트에 지정돼 있으면) 그 계정 이름</summary>
    public string UserText => (Existing != null ? Existing.VaultId : Host?.VaultId) is { } vid
        ? (VaultStore.Get(vid) is { } v ? "Vault · " + v.Name : "Vault")
        : (Update?.NewUsername ?? Existing?.Username) is { } now ? now
        : (Host?.Username is { Length: > 0 } u ? u : ImportMerge.CleanText(Source.Username));
    public string StatusText => Status switch
    {
        ImportStatus.New when NeedsCheck => L.T("확인 필요"),
        ImportStatus.New => L.T("새 호스트"),
        ImportStatus.Existing => L.T("이미 있음"),
        ImportStatus.Duplicate => L.T("중복"),
        _ => L.T("오류"),
    };
    /// <summary>메모 칸: 경고가 있으면 앞에, 그다음 점프 서버 · 사설/공인 IP · 원본 메모·OS</summary>
    public string DetailText => string.Join(" · ", new[] { Message, JumpText, OtherAddressText, Source.Note, Source.Os }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ImportMerge.CleanText(s).Trim()));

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
public sealed record ImportPlan(List<ImportRow> Rows, ImportDefaults Defaults)
{
    /// <summary>여러 서버가 함께 쓰는 공인 IP — 등록할 때도 미리보기와 같이 같은 호스트인지 볼 때 쓰지 않는다</summary>
    internal IReadOnlySet<string> SharedIps { get; init; } = new HashSet<string>();
}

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
