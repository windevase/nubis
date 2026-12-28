using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace Nubis;

// MCP 도구: cloud_update_profile 구현 (등록 · 목록 · 제거 · 동기화 취소는 MainWindow.McpCloudProfiles.cs)
public partial class MainWindow
{
    // =================== 프로필 설정 변경 ===================

    /// <summary>포트 인자: 숫자 또는 숫자 문자열, 빈 문자열·"default" = null (설정의 기본 포트)</summary>
    private static int? ProfilePortArg(JsonElement a, string name)
    {
        var v = a.GetProperty(name);
        var text = v.ValueKind switch
        {
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.String => v.GetString() ?? "",
            _ => throw new McpToolException($"{name} 은 1~65535 숫자 또는 빈 문자열('default')입니다."),
        };
        if (text.Trim().Equals("default", StringComparison.OrdinalIgnoreCase)) text = "";
        if (!ProfileDialog.TryPort(text, out var port)) throw new McpToolException($"{name} 은 1~65535 숫자 또는 빈 문자열('default')입니다.");
        return port;
    }

    /// <summary>Vault 인자: (지정했는지, 계정 — null 이면 해제)</summary>
    private (bool set, VaultEntry? vault) ProfileVaultArg(JsonElement a, string name)
    {
        if (!Has(a, name)) return (false, null);
        var spec = McpArgs.Text(a, name).Trim();
        return (true, spec.Length == 0 || spec.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : ResolveVault(spec));
    }

    private async Task<string> UpdateCloudProfileFromClaude(JsonElement a)
    {
        // 비밀번호는 MCP 인자로 받지 않는다 (Claude 대화·로그에 남지 않게) — 사용자가 프로필 설정 창에서 직접 입력
        if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("default_password", out _))
            throw new McpToolException("default_password 는 MCP 로 바꿀 수 없습니다. 사용자에게 Cloud 화면의 프로필 설정에서 직접 입력해 달라고 안내하세요.");
        var p = ResolveCloudProfile(McpArgs.Text(a, "profile"));
        // 프로필 설정 창이 열려 있으면 창의 OK 가 이 변경을 덮어쓰므로 바꾸지 않는다
        if (_editingProfile == p) throw new McpToolException("사용자가 이 프로필의 설정 창을 열어 두었습니다. 창을 닫은 뒤 다시 요청하세요.");
        var cur = CloudProfileSettings.From(p);
        var next = cur;
        // 감사 로그·결과용 한국어(Text)와 승인 창용 번역(Shown) 두 벌
        var changes = new McpChanges();
        void Note(McpFixed label, object? from, object? to)
        {
            if (Equals(from, to)) return;
            static string Ui(object? v) => v is McpFixed f ? f.Ui : v?.ToString() is { Length: > 0 } s ? TextSanitizer.OneLine(s) : L.T("(빈 값)");
            changes.Add($"{label.Ko}: {TextSanitizer.OneLine(from?.ToString())} → {TextSanitizer.OneLine(to?.ToString())}", $"{label.Ui}: {Ui(from)} → {Ui(to)}");
        }
        string Visible(string field)
        {
            var v = McpArgs.Text(a, field).Trim();
            if (McpHelpers.HasInvisibleChars(v)) throw new McpToolException($"{field} 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(v)}");
            return v;
        }
        object PortText(int? port, Protocol proto) => port is { } n ? n.ToString()
            : new McpFixed($"기본({HostEntry.PreferredPort(proto)})", L.F("기본 ({0})", HostEntry.PreferredPort(proto)));

        if (Has(a, "display_name")) { var v = Visible("display_name"); Note(new("표시 이름", L.T("표시 이름")), cur.DisplayName, v); next = next with { DisplayName = v }; }
        if (Has(a, "default_username")) { var v = Visible("default_username"); Note(new("기본 사용자명", L.T("기본 사용자명")), cur.DefaultUsername, v); next = next with { DefaultUsername = v }; }
        if (Has(a, "ssh_port")) { var v = ProfilePortArg(a, "ssh_port"); Note(new("SSH 포트", L.T("SSH 포트")), PortText(cur.SshPort, Protocol.Ssh), PortText(v, Protocol.Ssh)); next = next with { SshPort = v }; }
        if (Has(a, "rdp_port")) { var v = ProfilePortArg(a, "rdp_port"); Note(new("RDP 포트", L.T("RDP 포트")), PortText(cur.RdpPort, Protocol.Rdp), PortText(v, Protocol.Rdp)); next = next with { RdpPort = v }; }
        static McpFixed IpText(bool pub) => pub ? new("공인 IP", L.T("공인 IP")) : new("사설 IP", L.T("사설 IP"));
        if (Has(a, "use_public_ip"))
        {
            var v = McpArgs.Flag(a, "use_public_ip");
            Note(new("기본 접속 주소", L.T("기본 접속 주소")), IpText(cur.UsePublicIp), IpText(v));
            next = next with { UsePublicIp = v };
        }
        if (Has(a, "include_stopped"))
        {
            var v = McpArgs.Flag(a, "include_stopped");
            Note(new("중지된 서버 포함", L.T("중지된 서버 포함")), McpFixed.Bool(cur.IncludeStopped), McpFixed.Bool(v));
            next = next with { IncludeStopped = v };
        }
        var unhide = McpArgs.Flag(a, "unhide_removed") && p.HiddenInstances.Count > 0;
        if (unhide)
            changes.Add($"목록에서 지운 서버 {p.HiddenInstances.Count}개 다시 표시 (다음 동기화부터)",
                L.F("목록에서 지운 서버 {0}개 다시 표시 (다음 동기화부터)", p.HiddenInstances.Count));
        // 쿠버네티스 클러스터 동기화 (Kubernetes '클라우드에서 찾기' 의 프로필 선택과 같은 설정 — 프로필 설정 창에는 없음)
        bool? syncClusters = null;
        if (Has(a, "sync_clusters"))
        {
            var v = McpArgs.Flag(a, "sync_clusters");
            if (v != p.SyncClusters)
            {
                syncClusters = v;
                var k8sCount = K8sStore.All().Count(c => c.CloudProfileId == p.Id);
                changes.Add($"쿠버네티스 클러스터 동기화: {(p.SyncClusters ? "켜짐" : "꺼짐")} → {(v ? "켜짐" : "꺼짐")}",
                    v ? L.T("쿠버네티스 클러스터 동기화: 꺼짐 → 켜짐") : L.T("쿠버네티스 클러스터 동기화: 켜짐 → 꺼짐"));
                if (v)
                    changes.Add("  → 다음 동기화부터 이 프로필의 클러스터도 함께 갱신 (바로 찾지는 않음)",
                        "  → " + L.T("다음 동기화부터 이 프로필의 클러스터도 함께 갱신 (바로 찾지는 않음)"));
                else
                    changes.Add($"  → 이미 가져온 클러스터 {k8sCount}개는 목록에 남고 더 이상 갱신하지 않음",
                        "  → " + L.F("이미 가져온 클러스터 {0}개는 목록에 남고 더 이상 갱신하지 않음", k8sCount));
            }
        }

        var (sshSet, sshVault) = ProfileVaultArg(a, "ssh_vault");
        var (rdpSet, rdpVault) = ProfileVaultArg(a, "rdp_vault");
        var overrideHosts = McpArgs.Flag(a, "vault_override_hosts");
        var clearOwn = McpArgs.Flag(a, "vault_clear_own_credentials");
        var overrideAddress = McpArgs.Flag(a, "override_host_address");
        if (McpHostRules.ClearOwnError(sshVault != null || rdpVault != null, ("vault_override_hosts", overrideHosts), ("vault_clear_own_credentials", clearOwn)) is { } flagErr)
            throw new McpToolException(flagErr);

        // ----- 호스트에 미칠 영향 (승인 창 · 감사 로그에 함께 보여 준다) -----
        var members = _hosts.Where(h => h.CloudProfileId == p.Id).ToList();
        // 프로필 기본 계정이 이미 같아도 호스트 지정 해제 · 직접 적은 값 삭제가 남아 있으면 반영한다 (UI 에서 같은 계정을 다시 골라도 반영되는 것과 같음)
        if (sshSet && CloudProfileEdit.VaultNoop(members, p, Protocol.Ssh, sshVault?.Id, overrideHosts, clearOwn)) sshSet = false;
        if (rdpSet && CloudProfileEdit.VaultNoop(members, p, Protocol.Rdp, rdpVault?.Id, overrideHosts, clearOwn)) rdpSet = false;
        if (cur.UsePublicIp != next.UsePublicIp)
        {
            var withPublic = members.Count(h => h.HasPublicIp);
            var custom = CloudProfileEdit.CustomAddressCount(members, p, cur.UsePublicIp);
            changes.Add($"  → 공인 IP 가 있는 서버 {withPublic}개 중 기본값을 따르던 {withPublic - custom}개의 접속 주소를 바꿈" +
                        (custom > 0 ? overrideAddress ? $", 호스트별로 따로 고른 {custom}개도 바꿈" : $", 호스트별로 따로 고른 {custom}개는 유지" : ""),
                "  → " + L.F("공인 IP 가 있는 서버 {0}개 중 기본값을 따르던 {1}개의 접속 주소를 바꿈", withPublic, withPublic - custom) +
                (custom > 0 ? ", " + (overrideAddress ? L.F("호스트별로 따로 고른 {0}개도 바꿈", custom) : L.F("호스트별로 따로 고른 {0}개는 유지", custom)) : ""));
        }
        var newSsh = next.SshPort ?? HostEntry.PreferredPort(Protocol.Ssh);
        var newRdp = next.RdpPort ?? HostEntry.PreferredPort(Protocol.Rdp);
        void PortNote(string name, Protocol proto, int oldPort, int newPort)
        {
            if (newPort == oldPort) return;
            var n = members.Count(h => h.Protocol == proto && h.Port == oldPort);
            changes.Add($"  → 포트 {oldPort} 를 쓰던 {name} 호스트 {n}개를 {newPort} 로", "  → " + L.F("포트 {0} 를 쓰던 {1} 호스트 {2}개를 {3} 로", oldPort, name, n, newPort));
        }
        PortNote("SSH", Protocol.Ssh, p.EffectiveSshPort, newSsh);
        PortNote("RDP", Protocol.Rdp, p.EffectiveRdpPort, newRdp);
        if (!cur.IncludeStopped && next.IncludeStopped)
            changes.Add("  → 승인하면 바로 동기화 (조회 API 만 사용)", "  → " + L.T("승인하면 바로 동기화 (조회 API 만 사용)"));
        void VaultNote(Protocol proto, bool set, VaultEntry? v)
        {
            if (!set) return;
            var name = proto == Protocol.Rdp ? "RDP" : "SSH";
            var oldId = proto == Protocol.Rdp ? p.RdpVaultId : p.SshVaultId;
            static string UiName(Guid? id) => id == null ? L.T("없음") : VaultStore.Get(id) is { } e ? TextSanitizer.OneLine(e.Name) : L.T("(삭제된 계정)");
            changes.Add($"{name} 기본 Vault 계정: {ProfileVaultName(oldId)} → {ProfileVaultName(v?.Id)}", L.F("{0} 기본 Vault 계정: {1} → {2}", name, UiName(oldId), UiName(v?.Id)));
            var targets = members.Where(h => h.Protocol == proto).ToList();
            if (v == null)
            {
                var picked = targets.Count(h => h.VaultId != null);
                changes.Add($"  → {name} 호스트 {targets.Count}개" + (picked > 0 ? $", 호스트에 직접 고른 Vault 계정 {picked}개도 해제" : ""),
                    "  → " + L.F("{0} 호스트 {1}개", name, targets.Count) + (picked > 0 ? ", " + L.F("호스트에 직접 고른 Vault 계정 {0}개도 해제", picked) : ""));
                return;
            }
            var keep = GroupVaultKeep(targets, v.Id, isCloud: true, overrideHosts);
            var others = HostsWithOtherVault(targets, v.Id).Count;
            var own = targets.Count(h => !keep.Contains(h) && BulkEdit.HasOwnCredentials(h));
            changes.Add($"  → {name} 호스트 {targets.Count}개가 이 계정을 따름" +
                        (others > 0 ? overrideHosts ? $", 다른 계정을 직접 고른 {others}개의 지정도 해제" : $", 다른 계정을 직접 고른 {others}개는 유지" : "") +
                        (own > 0 ? clearOwn ? $", 직접 적은 사용자명·비밀번호·키 {own}개 삭제" : $", 직접 적은 사용자명·비밀번호·키가 있는 {own}개는 그 값이 우선" : ""),
                "  → " + L.F("{0} 호스트 {1}개가 이 계정을 따름", name, targets.Count) +
                (others > 0 ? ", " + (overrideHosts ? L.F("다른 계정을 직접 고른 {0}개의 지정도 해제", others) : L.F("다른 계정을 직접 고른 {0}개는 유지", others)) : "") +
                (own > 0 ? ", " + (clearOwn ? L.F("직접 적은 사용자명·비밀번호·키 {0}개 삭제", own) : L.F("직접 적은 사용자명·비밀번호·키가 있는 {0}개는 그 값이 우선", own)) : ""));
        }
        VaultNote(Protocol.Ssh, sshSet, sshVault);
        VaultNote(Protocol.Rdp, rdpSet, rdpVault);

        var settingsChanged = next != cur || unhide || syncClusters != null;
        if (!settingsChanged && !sshSet && !rdpSet) return "바뀐 항목이 없습니다.";

        var label = CloudProfileLabel(p);
        var text = string.Join("\n", changes.Text);
        var otherBefore = (ssh: p.SshVaultId, rdp: p.RdpVaultId, hidden: p.HiddenInstances.Count, k8s: p.SyncClusters);
        if (!await AskApprovalAsync("cloud_update_profile", L.T("Claude 가 클라우드 프로필 설정 변경을 요청합니다"),
                L.F("'{0}' 프로필의 설정을 바꿉니다. 이 프로필 서버들의 접속 주소·포트·로그인 계정이 함께 바뀔 수 있으니 아래 내용을 확인하세요.", label),
                new[] { label }, string.Join("\n", changes.Shown), auditCommand: text))
        {
            AuditLog.Write("cloud_update_profile", new[] { label }, text, "거부");
            throw new McpToolException("사용자가 프로필 설정 변경을 거부했습니다.");
        }
        // 승인을 기다리는 동안 프로필이 제거됐거나 다른 경로(프로필 설정 창 · 그룹 메뉴)로 바뀌었으면 사용자가 본 내용과 달라지므로 반영하지 않는다
        if (!_profiles.Contains(p))
        {
            AuditLog.Write("cloud_update_profile", new[] { label }, text, "승인 후 취소 (대기 중 프로필이 제거됨)");
            throw new McpToolException("승인을 기다리는 동안 프로필이 제거되어 바꾸지 않았습니다.");
        }
        if (_editingProfile == p)
        {
            AuditLog.Write("cloud_update_profile", new[] { label }, text, "승인 후 취소 (프로필 설정 창이 열려 있음)");
            throw new McpToolException("승인을 기다리는 동안 사용자가 이 프로필의 설정 창을 열어 바꾸지 않았습니다. 창을 닫은 뒤 다시 요청하세요.");
        }
        if (CloudProfileSettings.From(p) != cur || (p.SshVaultId, p.RdpVaultId, p.HiddenInstances.Count, p.SyncClusters) != otherBefore || (sshSet && sshVault != null && VaultStore.Get(sshVault.Id) == null) ||
            (rdpSet && rdpVault != null && VaultStore.Get(rdpVault.Id) == null))
        {
            AuditLog.Write("cloud_update_profile", new[] { label }, text, "승인 후 취소 (대기 중 프로필 설정 또는 Vault 계정이 바뀜)");
            throw new McpToolException("승인을 기다리는 동안 프로필 설정 또는 Vault 계정이 바뀌어 반영하지 않았습니다. cloud_list_profiles 로 확인한 뒤 다시 요청하세요.");
        }

        // UI 프로필 설정(EditProfile)과 같은 순서: 값 반영 → 호스트 주소·포트 반영 → 저장 · (중지 서버 포함을 켰으면) 동기화
        var before = CloudProfileEdit.Snapshot(p);
        CloudProfileEdit.ApplySettings(p, next, unhide);
        if (syncClusters is { } sc) p.SyncClusters = sc;   // FinishProfileEdit 가 저장
        CloudProfileEdit.ApplyCascade(_hosts, p, before, overrideAddress);
        // 그룹 우클릭 Vault 지정 · 해제와 같은 반영 (MainWindow.Groups.cs 공용 함수)
        void ApplyVault(Protocol proto, bool set, VaultEntry? v)
        {
            if (!set) return;
            var targets = _hosts.Where(h => h.CloudProfileId == p.Id && h.Protocol == proto).ToList();
            if (v == null) ClearGroupVaultOn(targets, p, proto);
            else ApplyGroupVaultTo(targets, p, proto, v.Id, clearOwn, GroupVaultKeep(targets, v.Id, isCloud: true, overrideHosts));
        }
        ApplyVault(Protocol.Ssh, sshSet, sshVault);
        ApplyVault(Protocol.Rdp, rdpSet, rdpVault);
        var (syncing, saved) = FinishProfileEdit(p, before);
        if ((sshSet || rdpSet) && VaultPage.Visibility == Visibility.Visible) RefreshVault();

        AuditLog.Write("cloud_update_profile", new[] { label }, text, "승인·변경" + (syncing ? " · 동기화 시작" : "") + McpSaveNote.Audit(saved));
        return $"바꿨습니다: {label}\n{text}" +
               (syncing ? "\n중지된 서버를 가져오도록 동기화를 시작했습니다. cloud_sync 로 같은 프로필을 부르면 끝날 때까지 기다려 결과를 볼 수 있습니다." : "") +
               (!cur.IncludeStopped && next.IncludeStopped && !syncing ? "\nhosts.json 을 읽지 못한 상태라 자동 동기화하지 않았습니다." : "") + McpSaveNote.Result(saved);
    }
}
