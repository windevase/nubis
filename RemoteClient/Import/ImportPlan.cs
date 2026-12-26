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
    /// <summary>점프 서버로 연결될 호스트 (ImportedHost · HostEntry, 찾지 못했으면 null)</summary>
    internal object? JumpTarget { get; init; }
    /// <summary>등록하면 거치게 될 점프 서버 안내 ("점프 서버 bastion (2.2.2.2)", 없으면 null)</summary>
    internal string? JumpText { get; init; }
    /// <summary>Existing 줄: 갱신한 뒤의 값 (클라우드 호스트처럼 바꾸지 않는 줄은 지금 값)</summary>
    internal (string Label, string Group, string Username)? Updated { get; init; }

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
    // "이미 있음" 줄은 새로 만들 때의 값이 아니라 갱신한 뒤의 값을 보인다 (그룹 · Vault 옵션은 새 호스트에만 적용됨)
    public string NameText => Updated is { Label.Length: > 0 } up ? up.Label : Host?.Label is { Length: > 0 } l ? l
        : (ImportMerge.CleanText(Source.Name).Trim().Length > 0 ? ImportMerge.CleanText(Source.Name).Trim() : ImportMerge.CleanText(Source.Address).Trim());
    public string AddressText => Host?.Address ?? ImportMerge.CleanText(Source.Address).Trim();
    public string PortText => Host?.Port.ToString() ?? Source.Port?.ToString() ?? "";
    public string ProtocolText => Host != null ? Host.ProtocolText : Source.Protocol switch
    {
        Protocol.Ssh => "SSH",
        Protocol.Rdp => "RDP",
        _ => "",
    };
    public string GroupText => Updated is { } up ? up.Group : Host?.Group ?? ImportMerge.CleanText(Source.Group);
    /// <summary>로그인 사용자 — Vault 를 지정했으면 그 계정 이름</summary>
    public string UserText => (Updated != null ? Existing?.VaultId : Host?.VaultId) is { } vid
        ? (VaultStore.Get(vid) is { } v ? "Vault · " + v.Name : "Vault")
        : Updated is { } up ? up.Username
        : (Host?.Username is { Length: > 0 } u ? u : ImportMerge.CleanText(Source.Username));
    public string StatusText => Status switch
    {
        ImportStatus.New => L.T("새 호스트"),
        ImportStatus.Existing => L.T("이미 있음"),
        ImportStatus.Duplicate => L.T("중복"),
        _ => L.T("오류"),
    };
    /// <summary>메모 칸: 경고가 있으면 앞에, 그다음 점프 서버 · 원본 메모·OS</summary>
    public string DetailText => string.Join(" · ", new[] { Message, JumpText, Source.Note, Source.Os }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => ImportMerge.CleanText(s).Trim()));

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
