using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

public partial class MainWindow
{
    // =================== 호스트 관리 ===================

    private VaultEntry? ResolveVault(string spec)
    {
        spec = spec.Trim();
        var all = VaultStore.All();
        var hit = all.Where(v => v.Name.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
                                 (spec.Length >= 8 && v.Id.ToString().StartsWith(spec, StringComparison.OrdinalIgnoreCase))).ToList();
        if (hit.Count == 0) hit = all.Where(v => v.Name.Contains(spec, StringComparison.OrdinalIgnoreCase)).ToList();
        return hit.Count switch
        {
            1 => hit[0],
            0 => throw new McpToolException($"Vault 계정 '{spec}' 을 찾을 수 없습니다. list_vault 로 확인하세요."),
            _ => throw new McpToolException($"Vault 계정 '{spec}' 이 {hit.Count}개와 일치합니다: {string.Join(", ", hit.Select(v => TextSanitizer.OneLine(v.Name)))}"),
        };
    }

    private HostEntry ResolveOneHost(string spec)
    {
        if (spec.StartsWith("group:", StringComparison.OrdinalIgnoreCase)) throw new McpToolException("이 도구는 호스트를 하나씩 지정해야 합니다 (group: 불가).");
        var found = ResolveHosts(spec);
        return found.Count switch
        {
            1 => found[0],
            0 => throw new McpToolException($"'{spec}' 와 일치하는 호스트가 없습니다. list_hosts 로 확인하세요."),
            _ => throw new McpToolException($"'{spec}' 가 {found.Count}개와 일치합니다. id 로 지정하세요:\n" + string.Join("\n", found.Take(10).Select(HostLine))),
        };
    }

    /// <summary>
    /// 승인을 기다리는 동안 점프 서버가 지워졌거나 더는 쓸 수 없게 됐으면(SSH 가 아님 · 자기도 점프를 거침) 오류 문구. 괜찮으면 null.
    /// 바꾸지 않은 점프 서버(before 와 같음)는 보지 않는다. allowNested 는 McpHostRules.JumpRecheckError
    /// </summary>
    private string? JumpStillValid(HostEntry target, Guid? jumpId, Guid? before, bool allowNested = false) =>
        jumpId is not { } id || id == before ? null
            : McpHostRules.JumpRecheckError(target, _hosts.FirstOrDefault(x => x.Id == id), allowNested);

    private async Task<string> AddHostFromClaude(JsonElement a)
    {
        var h = new HostEntry { Protocol = Protocol.Ssh };
        h.Port = HostEntry.PreferredPort(Protocol.Ssh);
        if (!Has(a, "address")) throw new McpToolException("address 가 필요합니다.");
        ApplyHostArgs(h, a, isNew: true);
        var dup = _hosts.FirstOrDefault(x => x.Address.Equals(h.Address, StringComparison.OrdinalIgnoreCase) && x.Port == h.Port && x.Protocol == h.Protocol);
        var summary = HostSummary(h);
        var label = TextSanitizer.OneLine(h.DisplayName);
        var vaultShown = h.VaultId != null && VaultStore.Get(h.VaultId) != null;
        if (!await AskApprovalAsync("add_host", L.T("Claude 가 호스트 등록을 요청합니다"),
                L.T("아래 호스트를 등록합니다. Vault 계정을 연결하면 이 주소로 접속할 때 그 계정의 비밀번호·키가 쓰입니다. 주소가 맞는지 확인하세요.") +
                (dup != null ? L.F("\n⚠ 같은 주소·포트의 호스트 '{0}' 가 이미 있습니다.", TextSanitizer.OneLine(dup.DisplayName)) : "") +
                (h.JumpHostId != null || h.RdpGateway != null ? L.T("\n점프 서버·RD 게이트웨이를 거쳐 접속하면 로그인이 그 서버를 지나갑니다. 믿을 수 있는 서버인지 확인하세요.") : ""),
                new[] { label }, HostSummary(h, ui: true), auditCommand: summary, auditTargets: new[] { h.DisplayName }))
        {
            AuditLog.Write("add_host", new[] { h.DisplayName }, summary, "거부");
            throw new McpToolException("사용자가 호스트 등록을 거부했습니다.");
        }
        // 승인 창을 기다리는 동안(다른 승인 창 대기 포함) 같은 주소·포트의 호스트가 새로 생겼으면 — 사용자가 본 경고와 달라지므로 등록하지 않는다
        var dupNow = _hosts.FirstOrDefault(x => x.Address.Equals(h.Address, StringComparison.OrdinalIgnoreCase) && x.Port == h.Port && x.Protocol == h.Protocol);
        if (dupNow != null && dupNow != dup)
        {
            AuditLog.Write("add_host", new[] { h.DisplayName }, summary, $"승인 후 취소 (대기 중 같은 주소·포트의 '{dupNow.DisplayName}' 가 생김)");
            throw new McpToolException($"승인을 기다리는 동안 같은 주소·포트의 호스트 '{dupNow.DisplayName}' 가 생겨 등록하지 않았습니다. 확인한 뒤 다시 요청하세요.");
        }
        if (vaultShown && VaultStore.Get(h.VaultId) == null)
        {
            AuditLog.Write("add_host", new[] { h.DisplayName }, summary, "승인 후 취소 (대기 중 Vault 계정이 지워짐)");
            throw new McpToolException("승인을 기다리는 동안 Vault 계정이 지워져 등록하지 않았습니다.");
        }
        if (JumpStillValid(h, h.JumpHostId, null) is { } jumpErr)
        {
            AuditLog.Write("add_host", new[] { h.DisplayName }, summary, "승인 후 취소 (점프 서버 변경)");
            throw new McpToolException(jumpErr);
        }
        _hosts.Add(h);
        var saved = SaveHosts();
        RefreshHosts();
        AuditLog.Write("add_host", new[] { h.DisplayName }, summary, "승인·등록" + McpSaveNote.Audit(saved));
        return $"등록했습니다: {h.Id.ToString()[..8]} | {summary}" + McpSaveNote.Result(saved);
    }

    private async Task<string> UpdateHostFromClaude(JsonElement a)
    {
        var h = ResolveOneHost(McpArgs.Text(a, "host"));
        var copy = h.Clone();
        var snapshot = h.Clone();   // 요청 시점의 원본 — 승인 대기 중 같은 필드가 바뀌었는지 비교
        var tagsBefore = copy.Tags == null ? null : new Dictionary<string, string>(copy.Tags, StringComparer.OrdinalIgnoreCase);
        var (pwBefore, keyBefore) = (h.ProtectedPassword, h.KeyPath);
        var kept = new List<string>();
        var noted = ApplyHostArgs(copy, a, isNew: false);
        var changes = noted.Text;
        if (changes.Count == 0) return "바뀐 항목이 없습니다.";
        var text = string.Join("\n", changes);
        // 이 호스트를 점프 서버로 쓰는 호스트 수 (승인 창에 보인 값 — 새 점프 서버를 붙일 때만 센다)
        var addsJump = copy.JumpHostId != null && copy.JumpHostId != h.JumpHostId;
        var jumpUsers = addsJump ? JumpUsers(_hosts, h) : 0;
        // 즐겨찾기만 바꾸는 요청은 접속 대상·계정에 영향이 없어 승인 없이 반영한다 (감사 로그는 남김)
        var favoriteOnly = McpHostRules.IsFavoriteOnly(changes);
        if (!favoriteOnly)
        {
            var risky = changes.Any(McpHostRules.IsRisky);
            var desc = L.F("'{0}' 의 설정을 바꿉니다.", TextSanitizer.OneLine(h.DisplayName)) +
                       (risky ? L.T("\n주소·포트·Vault 계정·점프 서버·RD 게이트웨이가 바뀌면 저장된 계정이 쓰이는 서버나 거쳐 가는 경로가 달라집니다. 확인하세요.") : "");
            // 이 호스트를 점프 서버로 쓰는 호스트가 있는데 이 호스트에 점프를 붙이면 — 점프는 한 단계만이라 그 호스트들은 새 점프를 거치지 않는다
            if (jumpUsers > 0)
                desc += "\n" + L.F("이 호스트를 점프 서버로 쓰는 호스트 {0}개는 새 점프 서버를 거치지 않고 이 호스트에 바로 연결합니다 (점프는 한 단계만 지원).", jumpUsers);
            // SSH 가 아닌 프로토콜로 바꾸면 이 호스트를 점프 서버로 쓰는 호스트는 점프를 못 쓴다 (UI 삭제 확인과 같은 안내)
            if (h.Protocol == Protocol.Ssh && copy.Protocol != Protocol.Ssh) desc += JumpDependentsNote(new[] { h });
            // 비밀번호 · 키 파일 경로 지우기: 되돌릴 수 없고, 남은 값이 없으면 기본 Vault 계정(있으면)이 쓰이게 된다 (ResolveVault)
            if (changes.Any(c => c.StartsWith(McpHostParity.PasswordLabel + ":", StringComparison.Ordinal) || c.StartsWith(McpHostParity.KeyPathLabel + ":", StringComparison.Ordinal)))
            {
                desc += "\n" + L.T("⚠ 호스트에 저장된 비밀번호·키 파일 경로를 지웁니다. 지운 비밀번호는 되돌릴 수 없습니다.");
                var after = McpHelpers.CredentialSourceForAudit(copy, _profiles.FirstOrDefault(p => p.Id == copy.CloudProfileId));
                var afterUi = copy.CredentialSourceText(_profiles.FirstOrDefault(p => p.Id == copy.CloudProfileId));
                desc += "\n" + (afterUi != null ? L.F("지운 뒤 접속에 쓰일 계정: {0}", afterUi) : L.T("지운 뒤에는 저장된 계정이 없어 접속할 때 묻습니다."));
                text += "\n(지운 뒤 접속 계정: " + (after ?? "없음 — 접속할 때 묻는다") + ")";
            }
            if (!await AskApprovalAsync("update_host", L.T("Claude 가 호스트 설정 변경을 요청합니다"),
                    desc, new[] { TextSanitizer.OneLine(h.DisplayName) }, string.Join("\n", noted.Shown), auditCommand: text, auditTargets: new[] { h.DisplayName }))
            {
                AuditLog.Write("update_host", new[] { h.DisplayName }, text, "거부");
                throw new McpToolException("사용자가 변경을 거부했습니다.");
            }
        }
        // 승인 창을 기다리는 동안(다른 승인 창 대기 포함) 호스트가 지워졌으면 반영하지 않는다
        if (!_hosts.Contains(h))
        {
            AuditLog.Write("update_host", new[] { h.DisplayName }, text, "승인 후 취소 (대기 중 호스트가 지워짐)");
            throw new McpToolException("승인을 기다리는 동안 호스트가 목록에서 지워져 바꾸지 않았습니다.");
        }
        // 승인 창에 보인 "이전 → 이후" 의 이전 값이 그사이 달라졌으면(다른 승인·클라우드 동기화·편집 창이 같은 필드를 바꿈) 옛 값 기준 변경을 덮어쓰지 않는다
        if (McpHostRules.StaleFields(snapshot, h, changes) is { Count: > 0 } stale)
        {
            AuditLog.Write("update_host", new[] { h.DisplayName }, text, $"승인 후 취소 (대기 중 바뀜: {string.Join(", ", stale)})");
            throw new McpToolException($"승인을 기다리는 동안 {string.Join(", ", stale)} 이(가) 바뀌어 적용하지 않았습니다. 현재 값을 확인한 뒤 다시 요청하세요.");
        }
        // 새로 고른 Vault 계정이 그사이 지워졌으면 반영하지 않는다 (지워진 계정 id 가 호스트에 남지 않게)
        if (!favoriteOnly && McpHostRules.HasChange(changes, McpHostRules.VaultLabel) && copy.VaultId != null && VaultStore.Get(copy.VaultId) == null)
        {
            AuditLog.Write("update_host", new[] { h.DisplayName }, text, "승인 후 취소 (대기 중 Vault 계정이 지워짐)");
            throw new McpToolException("승인을 기다리는 동안 Vault 계정이 지워져 바꾸지 않았습니다.");
        }
        // 새로 고른 점프 서버가 그사이 지워졌거나 쓸 수 없게 됐으면 반영하지 않는다 (지워진 점프 → 연결 불가, 중첩 점프 → 점프 없이 직접 연결)
        if (JumpStillValid(copy, copy.JumpHostId, h.JumpHostId) is { } jumpErr)
        {
            AuditLog.Write("update_host", new[] { h.DisplayName }, text, "승인 후 취소 (점프 서버 변경)");
            throw new McpToolException(jumpErr);
        }
        // 그사이 이 호스트를 점프 서버로 쓰는 호스트가 늘었으면 승인 창이 알리지 못한 두 단계 점프가 된다
        if (addsJump && JumpUsers(_hosts, h) > jumpUsers)
        {
            AuditLog.Write("update_host", new[] { h.DisplayName }, text, "승인 후 취소 (대기 중 이 호스트를 점프 서버로 쓰는 호스트가 늘어남)");
            throw new McpToolException("승인을 기다리는 동안 이 호스트를 점프 서버로 쓰는 호스트가 생겨 점프 서버를 붙이지 않았습니다 (점프는 한 단계만 지원). 확인한 뒤 다시 요청하세요.");
        }
        // 확인한 값만 원본에 반영 (비밀번호·키 파일은 승인한 지우기만, 클라우드 정보는 건드리지 않음)
        if (favoriteOnly)
            h.Favorite = copy.Favorite;
        else
        {
            // 요청에서 실제로 바뀐 항목만 원본에 반영 (changes 의 모든 라벨이 반영됨 — 테스트로 고정: Audit8McpHostsTests)
            kept.AddRange(McpHostRules.ApplyChanges(h, copy, changes, tagsBefore, pwBefore, keyBefore));
        }
        var saved = SaveHosts();
        RefreshHosts();
        AuditLog.Write("update_host", new[] { h.DisplayName }, text,
            (favoriteOnly ? "변경 (즐겨찾기만 — 승인 생략)" : "승인·변경") + (kept.Count > 0 ? $" ({string.Join(" ", kept)})" : "") + McpSaveNote.Audit(saved));
        return $"바꿨습니다: {TextSanitizer.OneLine(h.DisplayName)}\n{text}" + string.Concat(kept.Select(k => "\n" + k)) + McpSaveNote.Result(saved);
    }

    private async Task<string> DeleteHostsFromClaude(JsonElement a)
    {
        var specs = McpArgs.List(a, "hosts");
        if (specs.Count == 0) throw new McpToolException("hosts 가 필요합니다.");
        var targets = specs.Select(ResolveOneHost).DistinctBy(h => h.Id).ToList();
        // 감사 로그·결과용(한국어 원문)과 승인 창용(번역)을 따로 만든다
        string Label(HostEntry h, bool ui) => $"{TextSanitizer.OneLine(h.DisplayName)}  ({h.ProtocolText} {h.Address}:{h.Port}" +
            (h.IsCloud ? ui ? L.T(", 클라우드 — 다음 동기화에서도 숨김") : ", 클라우드 — 다음 동기화에서도 숨김" : "") + ")";
        var labels = targets.Select(h => Label(h, ui: false)).ToList();
        if (!await AskApprovalAsync("delete_host", L.F("Claude 가 호스트 {0}개 삭제를 요청합니다", targets.Count),
                L.T("Nubis 목록에서 지웁니다. 서버 자체에는 영향이 없습니다.") + JumpDependentsNote(targets), targets.Select(h => Label(h, ui: true)).ToList(), "delete_host", auditTargets: labels))
        {
            AuditLog.Write("delete_host", labels, "delete_host", "거부");
            throw new McpToolException("사용자가 삭제를 거부했습니다.");
        }
        // 승인 창을 기다리는 동안 이미 지워진 호스트는 빼고 실제로 지운 것만 알린다
        var (removed, gone) = McpHelpers.SplitStillPresent(targets.Zip(labels, (h, l) => (h, l)).ToList(), t => _hosts.Contains(t.h));
        var saved = removed.Count == 0 || RemoveHosts(removed.Select(t => t.h));
        var removedLabels = removed.Select(t => t.l).ToList();
        var goneLabels = gone.Select(t => t.l).ToList();
        AuditLog.Write("delete_host", labels, "delete_host",
            (goneLabels.Count == 0 ? "승인·삭제" : $"승인·삭제 {removedLabels.Count}개 (대기 중 이미 지워짐 {goneLabels.Count}개)") + McpSaveNote.Audit(saved));
        var msg = $"{removedLabels.Count}개를 지웠습니다" + (removedLabels.Count > 0 ? ":\n" + string.Join("\n", removedLabels) : ".");
        if (goneLabels.Count > 0) msg += $"\n승인을 기다리는 동안 이미 목록에서 지워져 있던 {goneLabels.Count}개:\n" + string.Join("\n", goneLabels);
        return msg + McpSaveNote.Result(saved);
    }

    // =================== 클라우드 동기화 ===================

    private async Task<string> CloudSyncAsync(JsonElement a)
    {
        var spec = McpArgs.Text(a, "profile").Trim();
        var targets = await OnUi(() =>
        {
            if (spec.Length == 0) return new List<CloudProfile>();
            if (spec.Equals("all", StringComparison.OrdinalIgnoreCase)) return _profiles.ToList();
            bool Match(CloudProfile p, bool exact) => new[] { p.GroupName, p.Name, $"[{p.ProviderText}] {p.GroupName}" }
                .Any(n => exact ? n.Equals(spec, StringComparison.OrdinalIgnoreCase) : n.Contains(spec, StringComparison.OrdinalIgnoreCase));
            var hit = _profiles.Where(p => Match(p, true)).ToList();
            return hit.Count > 0 ? hit : _profiles.Where(p => Match(p, false)).ToList();
        });

        string Line(CloudProfile p) =>
            $"{CloudProfileLabel(p)} ({TextSanitizer.OneLine(p.Name)}) — 서버 {_hosts.Count(h => h.CloudProfileId == p.Id)}대 (실행 {_hosts.Count(h => h.CloudProfileId == p.Id && !h.IsStopped)})";

        if (targets.Count == 0)
        {
            var list = await OnUi(() => string.Join("\n", _profiles.OrderBy(p => p.Provider).ThenBy(p => p.GroupName).Select(Line)));
            if (list.Length == 0) return "클라우드 프로필이 없습니다. 사용자에게 Nubis 의 Cloud 메뉴에서 프로필을 추가해 달라고 안내하세요.";
            return (spec.Length > 0 ? $"'{spec}' 와 일치하는 프로필이 없습니다.\n" : "") + "프로필 목록 (profile 에 이름 또는 'all'):\n" + list;
        }

        // Claude 가 요청을 취소하면: 이 호출이 시작한 동기화는 취소하고(SyncProfileAsync 의 cancel),
        // 사용자·자동 동기화가 이미 진행 중이던 것은 그대로 두고 기다리기만 그만둔다 (WaitAsync)
        var ct = McpRequest.Token;
        using var gate = new SemaphoreSlim(4);
        try
        {
            await Task.WhenAll(targets.Select(async p =>
            {
                await gate.WaitAsync(ct);
                // 이미 동기화 중인 프로필은 그 동기화가 끝날 때까지 기다린다 (SyncProfileAsync 가 진행 중인 작업을 돌려줌)
                try { await (await OnUi(() => SyncProfileAsync(p, ct))).WaitAsync(ct); } finally { gate.Release(); }
            }));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AuditLog.Write("cloud_sync", targets.Select(p => $"[{p.ProviderText}] {p.GroupName}"), "sync", "취소");
            throw new McpToolException("Claude 쪽에서 요청이 취소되었습니다.");
        }
        // 변경 요약(LastResult)과 경고·실패(StatusText: 실패한 리전 · 제거된 호스트 · 점프 호스트 의존성)를 함께 보고.
        // 동기화 중에 사용자가 제거한 프로필은 따로 표시 (예전 결과처럼 보이지 않게)
        var result = await OnUi(() => string.Join("\n", targets.Select(p => !_profiles.Contains(p)
            ? $"{CloudProfileLabel(p)} ({TextSanitizer.OneLine(p.Name)}) — 동기화 중 사용자가 프로필을 제거함"
            : Line(p) + string.Concat(new[] { p.LastResult, p.StatusText }.Where(s => s.Length > 0).Select(s => " · " + TextSanitizer.OneLine(s))))));
        AuditLog.Write("cloud_sync", targets.Select(p => $"[{p.ProviderText}] {p.GroupName}"), "sync", "조회·반영");
        return "동기화 결과:\n" + result;
    }
}
