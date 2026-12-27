using System;
using System.Collections.Generic;

namespace Nubis;

/// <summary>ImportMerge: "이미 있음" 줄로 목록의 호스트를 갱신할지(KeepNote — 규칙은 ImportMerge.JumpPlan.cs 의 설명)와 바뀔 값(PlanUpdate)</summary>
public static partial class ImportMerge
{
    /// <summary>
    /// "이미 있음" 으로 짝지은 호스트(match)를 갱신하지 않을 이유 (갱신해도 되면 null). 다른 지점의 호스트일 수 있으면 이름 · 그룹 · 사용자를 바꾸지 않는다:
    /// 같은 서버인지 모르면(IsSameServer 가 아님) — 다른 지점의 배스천일 수 있는 호스트(otherBastions)이거나, 이 줄에 적은 점프 서버가 이 호스트의 지점 것인지 모를 때(Sure 가 아님).
    /// 이름이 같아도 — 다른 지점의 배스천일 수 있는 호스트를 거친다고 적었을 때
    /// </summary>
    private static string? KeepNote(PlanLine line, HostEntry match, JumpProof proof, IReadOnlySet<HostEntry> otherBastions)
    {
        if (match.IsCloud) return null;
        var unproven = proof is JumpProof.Unknown or JumpProof.OtherBastion;
        if (IsSameServer(line.Source, match) || !(unproven || otherBastions.Contains(match)))
            return proof == JumpProof.OtherBastion ? L.T("점프 서버가 다른 지점의 것일 수 있으므로 갱신하지 않습니다.") : null;
        var label = TruncateSpec(line.Host!.Label);
        var note = IsUnnamed(line.Source) ? L.F("표의 '{0}' 줄은 이름이 없고 주소만 같아 다른 지점의 서버일 수 있으므로 갱신하지 않습니다.", label)
            : L.F("표의 '{0}' 는 이름이 다르고 주소만 같아 다른 지점의 서버일 수 있으므로 갱신하지 않습니다.", label);
        if (!unproven) return note;
        // 갱신을 막은 것이 점프 서버 칸이면 무엇을 고치면 되는지 알린다 (찾지 못한 SSH 줄에는 이미 그 안내가 있다)
        var spec = TruncateSpec(CleanText(line.Source.JumpHost).Trim());
        var how = line.JumpTwins && !line.OtherSites ? " " + L.T("점프 서버와 사설 IP 가 같은 서버가 또 있습니다. 점프 서버를 이름으로 적거나 포트까지 적으면 어느 것인지 가릴 수 있습니다.") : "";
        return line.Picked != null || line.OtherSites ? note + " " + L.F("표에 적은 점프 서버 '{0}' 가 이 서버와 같은 지점의 것인지 확인할 수 없습니다.", spec) + how
            : line.Host.Protocol == Protocol.Ssh ? note
            : note + " " + L.F("표에 적은 점프 서버 '{0}' 를 찾지 못했습니다 (RDP 연결에는 쓰지 않고 어느 지점의 서버인지 볼 때만 씁니다).", spec);
    }

    /// <summary>주소가 같은 표의 줄과 목록의 호스트가 같은 서버임이 분명한가: 이름이 같거나(이름을 모르는 줄은 아님) 공인 IP 까지 같음</summary>
    private static bool IsSameServer(ImportedHost row, HostEntry match) =>
        HasSameName(row, match.Label) || (KnownSite(row).Ip is { Length: > 0 } ip && ip == KnownSite(match).Ip);

    /// <summary>기존 호스트를 갱신하면 바뀔 값 (미리보기 · 승인 창과 Apply 가 같이 쓴다. 호스트는 건드리지 않음)</summary>
    private static ImportUpdate PlanUpdate(HostEntry target, ImportedHost source, ImportDefaults d)
    {
        var (label, group, username) = (target.Label, target.Group, target.Username);
        var name = CleanText(source.Name).Trim();
        // 이름 칸이 없어 파서가 주소를 이름으로 채운 줄("10.0.0.1")이면 사용자가 붙여 둔 이름을 주소로 덮지 않는다
        if (!IsAddressOnly(source)) label = name;
        // 가져온 그룹 정보가 없으면 기존 그룹을 지우거나 "앞에 붙일 이름" 만으로 바꾸지 않는다
        // ("모두 이 그룹으로" 를 고른 경우만 그 값으로). 파서가 붙인 기본 그룹("SSH config" · "ungrouped")도 그룹 정보가 아니다
        if (d.GroupOverride != null) group = CleanText(d.GroupOverride).Trim();
        else if (!source.GroupIsDefault && !string.IsNullOrWhiteSpace(CleanText(source.Group))) group = ResolveGroup(CleanText(source.Group), d);
        // 호스트에 비밀번호 · 키가 직접 저장돼 있으면 사용자명을 바꾸지 않는다 (새 사용자명 + 옛 비밀번호로 로그인하게 됨)
        var ownCredential = !string.IsNullOrEmpty(target.ProtectedPassword) || !string.IsNullOrWhiteSpace(target.KeyPath);
        if (!ownCredential && CleanText(source.Username).Trim() is { Length: > 0 } user) username = user;
        return new ImportUpdate(target.Label, label, target.Group, group, target.Username, username);
    }

    /// <summary>기존 호스트 갱신: 이름·그룹·사용자명만 (가져온 값이 있을 때만, 규칙은 PlanUpdate). 바뀌었으면 true</summary>
    private static bool UpdateExisting(HostEntry target, ImportRow row, ImportDefaults d)
    {
        var u = PlanUpdate(target, row.Source, d);
        // 미리보기 · 승인 창에 보인 것과 결과가 달라지면 바꾸지 않는다 (그사이 이름·그룹·사용자명이 바뀌었거나,
        // 직접 저장한 비밀번호 · 키가 생기거나 지워져 사용자명 규칙이 달라진 경우)
        if (!u.HasChange || u != row.Update) return false;
        (target.Label, target.Group, target.Username) = (u.NewLabel, u.NewGroup, u.NewUsername);
        return true;
    }

    /// <summary>아무 값도 바꾸지 않는 갱신 (이미 있음으로 보이지만 다른 지점의 호스트일 수 있을 때)</summary>
    private static ImportUpdate KeepAsIs(HostEntry e) => new(e.Label, e.Label, e.Group, e.Group, e.Username, e.Username);
}
