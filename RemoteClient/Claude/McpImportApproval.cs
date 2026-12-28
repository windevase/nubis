using System.Collections.Generic;
using System.Linq;

namespace Nubis;

// import_hosts 의 승인 창·감사 로그 대상 줄 (UI 와 무관 — McpImportToolTests)
internal static partial class McpImport
{
    /// <summary>
    /// 승인 창 대상 목록 — <b>고른 줄 전부</b> (대상 칸은 스크롤된다). 일부만 보이면 뒤쪽 줄에 끼운 주소에 Vault 계정이 연결되는 것을 사용자가 알 수 없다.
    /// 새 호스트: "+ 이름  (SSH 주소:포트)  [그룹]  · 사용자 …", 갱신: "~ 지금 이름  (SSH 주소:포트)  · 이름: 이전 → 이후 …" (실제로 바뀌는 값만)
    /// </summary>
    public static List<string> ApprovalTargets(IEnumerable<ImportRow> selected) => TargetLines(selected, translate: true);

    /// <summary>감사 로그용 대상 줄 (승인 창과 같은 내용, 한국어 원문)</summary>
    public static List<string> AuditTargets(IEnumerable<ImportRow> selected) => TargetLines(selected, translate: false);

    private static List<string> TargetLines(IEnumerable<ImportRow> selected, bool translate)
    {
        var rows = selected.ToList();
        var picked = rows.ToHashSet();
        return rows.Select(r => TargetLine(r, picked, translate)).ToList();
    }

    // 이름·그룹은 파일 내용 그대로일 수 있어 제어·양방향 문자와 줄바꿈을 눈에 보이게 바꾼다 (줄을 위조하거나 글자 순서를 뒤집지 못하게)
    private static string TargetLine(ImportRow r, IReadOnlySet<ImportRow> picked, bool translate)
    {
        var endpoint = $"({r.ProtocolText} {TextSanitizer.OneLine(r.AddressText)}:{r.PortText})";
        if (r is { Status: ImportStatus.Existing, Existing: { } old })
            return $"~ {TextSanitizer.OneLine(old.DisplayName)}  {endpoint}" + (r.Update is { HasChange: true } u ? "  · " + UpdateText(u, translate) : "");
        var user = r.Host?.Username is { Length: > 0 } name ? TextSanitizer.OneLine(name) : "";
        return $"+ {TextSanitizer.OneLine(r.NameText)}  {endpoint}" +
               (r.GroupText.Length > 0 ? $"  [{TextSanitizer.OneLine(r.GroupText)}]" : "") +
               (user.Length > 0 ? "  · " + (translate ? L.F("사용자 {0}", user) : $"사용자 {user}") : "") +
               OtherAddress(r, translate) + RdpExtras(r, translate) + JumpExtras(r, translate, picked);
    }

    /// <summary>갱신으로 실제로 바뀌는 값: "이름: old → new · 사용자명: root → admin"</summary>
    private static string UpdateText(ImportUpdate u, bool translate)
    {
        string V(string s) => s.Length > 0 ? TextSanitizer.OneLine(s) : translate ? L.T("(빈 값)") : "(빈 값)";
        var parts = new List<string>();
        if (u.OldLabel != u.NewLabel) parts.Add(translate ? L.F("이름: {0} → {1}", V(u.OldLabel), V(u.NewLabel)) : $"이름: {V(u.OldLabel)} → {V(u.NewLabel)}");
        if (u.OldGroup != u.NewGroup) parts.Add(translate ? L.F("그룹: {0} → {1}", V(u.OldGroup), V(u.NewGroup)) : $"그룹: {V(u.OldGroup)} → {V(u.NewGroup)}");
        if (u.OldUsername != u.NewUsername) parts.Add(translate ? L.F("사용자명: {0} → {1}", V(u.OldUsername), V(u.NewUsername)) : $"사용자명: {V(u.OldUsername)} → {V(u.NewUsername)}");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// 새로 등록할 RDP 호스트의 RD 게이트웨이 · NLA 끄기 ("  · RD 게이트웨이 gw · NLA 끔", 없으면 ""). 로그인이 게이트웨이를 지나가므로
    /// 승인 창 · 감사 로그에 보인다 (add_host 의 rdp_gateway 와 같은 취급). translate=false 면 감사 로그용 한국어 원문.
    /// 기존 호스트 갱신(~)은 이름·그룹·사용자명만 바꾸므로 붙이지 않는다
    /// </summary>
    public static string RdpExtras(ImportRow r, bool translate)
    {
        if (r.Status != ImportStatus.New || r.Host is not { Protocol: Protocol.Rdp } h) return "";
        var parts = new List<string>();
        if (h.RdpGateway is { Length: > 0 } raw && TextSanitizer.OneLine(raw) is var gw) parts.Add(translate ? L.F("RD 게이트웨이 {0}", gw) : $"RD 게이트웨이 {gw}");
        if (h.RdpDisableNla) parts.Add(translate ? L.T("NLA 끔") : "NLA 끔");
        return parts.Count > 0 ? "  · " + string.Join(" · ", parts) : "";
    }

    /// <summary>접속 주소 말고 함께 등록하는 사설 · 공인 IP — 접속에 실패하면 이 주소로도 시도하므로 승인 창 · 감사 로그에 보인다</summary>
    private static string OtherAddress(ImportRow r, bool translate) =>
        r.Status != ImportStatus.New || r.Host is not { HasPublicIp: true } h ? ""
        : "  · " + (translate ? r.OtherAddressText : h.UsePublicIp ? $"사설 {h.Address}" : $"공인 {h.PublicIp}");

    /// <summary>
    /// 새로 등록할 SSH 호스트의 점프 서버 ("  · 점프 서버 bastion (2.2.2.2)", 없으면 ""). 미리보기에서 실제로 연결될 서버의 이름과 주소다. 로그인이 점프 서버를 지나가므로
    /// 승인 창 · 감사 로그에 보인다. 기존 호스트 갱신(~)은 이름·그룹·사용자명만 바꾸므로 붙이지 않는다.
    /// picked = 함께 등록할 줄 — 점프 서버가 될 새 줄이 거기 없으면 점프 서버 없이 등록되므로 그렇게 적는다 (null 이면 보지 않음)
    /// </summary>
    public static string JumpExtras(ImportRow r, bool translate, IReadOnlySet<ImportRow>? picked = null)
    {
        if (r.Status != ImportStatus.New || r.Host is not { Protocol: Protocol.Ssh }) return "";
        if ((r.JumpLabel ?? r.Source.JumpHost) is not { Length: > 0 } jump) return "";
        var clean = TextSanitizer.OneLine(jump);
        var note = picked != null && r.LosesJump(picked) ? translate ? L.T("함께 등록하지 않아 점프 서버 없이 등록") : "함께 등록하지 않아 점프 서버 없이 등록"
            : r.JumpPortOnly ? translate ? L.T("적은 포트와 다를 수 있음") : "적은 포트와 다를 수 있음"
            : r.JumpUnsure ? translate ? L.T("다른 지점의 것일 수 있음") : "다른 지점의 것일 수 있음" : "";
        return "  · " + (translate ? L.F("점프 서버 {0}", clean) : $"점프 서버 {clean}") + (note.Length > 0 ? " — " + note : "");
    }

    /// <summary>승인 창 설명에 더할 점프 서버 안내 (줄마다 앞에 줄바꿈, 없으면 ""): 다른 지점의 것일 수 있는 점프 서버 · 포트가 적은 것과 다를 수 있는 점프 서버에 연결될 줄 · 점프 서버를 함께 등록하지 않아 비워질 줄의 개수</summary>
    public static string JumpWarnings(IEnumerable<ImportRow> selected)
    {
        var picked = selected.ToHashSet();
        var lost = picked.Count(r => r.LosesJump(picked));
        var unsure = picked.Count(r => r is { JumpUnsure: true, JumpPortOnly: false } && !r.LosesJump(picked));
        var ports = picked.Count(r => r.JumpPortOnly && !r.LosesJump(picked));
        return (unsure > 0 ? "\n" + L.F("점프 서버가 다른 지점의 것일 수 있는 호스트 {0}개 — 틀리면 다른 지점의 서버에 로그인하게 됩니다. 맞는 점프 서버인지 확인하세요.", unsure) : "") +
               (ports > 0 ? "\n" + L.F("점프 서버의 포트가 적은 것과 다를 수 있는 호스트 {0}개 — 틀리면 다른 서버에 로그인하게 됩니다. 포트를 확인하세요.", ports) : "") +
               (lost > 0 ? "\n" + L.F("점프 서버를 함께 등록하지 않아 점프 서버 없이 등록되는 호스트 {0}개", lost) : "");
    }

    /// <summary>등록할 줄 중 RD 게이트웨이를 거치는 새 호스트가 있는지 (승인 창 경고용)</summary>
    public static bool AnyGateway(IEnumerable<ImportRow> selected) =>
        selected.Any(r => r.Status == ImportStatus.New && r.Host is { Protocol: Protocol.Rdp, RdpGateway.Length: > 0 });

    /// <summary>등록할 줄 중 SSH 점프 서버를 거치는 새 호스트가 있는지 (승인 창 경고용)</summary>
    public static bool AnyJumpHost(IEnumerable<ImportRow> selected)
    {
        var picked = selected.ToHashSet();
        return picked.Any(r => r.Status == ImportStatus.New && r.Host is { Protocol: Protocol.Ssh } && (r.JumpLabel ?? r.Source.JumpHost) is { Length: > 0 } && !r.LosesJump(picked));
    }

    /// <summary>등록할 줄 중 RD 게이트웨이 또는 SSH 점프 서버를 거치는 새 호스트가 있는지 (승인 창 경고용)</summary>
    public static bool AnyRoutingHost(IEnumerable<ImportRow> selected) =>
        AnyGateway(selected) || AnyJumpHost(selected);
}
