using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nubis;

// MCP 도구 import_k8s_clusters: Kubernetes 페이지의 'kubeconfig 가져오기' 와 같은 동작 (KubeconfigImport 공용).
// 파일은 앱이 읽어 DPAPI 로 저장하고, Claude 에게는 context 이름 · API 서버 · 인증 방식 · 이미 있음 여부만 돌려준다 (토큰 · 인증서 · 키 없음).
// 붙여넣기(텍스트) 출처는 일부러 받지 않는다 — Claude 가 만든 kubeconfig 를 그대로 등록하는 통로가 되지 않게 (파일 경로는 사용자가 승인 창에서 확인)
public partial class MainWindow
{
    private async Task<object> ImportK8sFromClaude(JsonElement a)
    {
        var source = Arg(a, "source").Trim();
        if (source.Length == 0) source = "default";
        // ~/.kube/config 처럼 홈 폴더 기준으로 적어도 되게 (kubectl 과 같은 표기)
        if (source.StartsWith("~/", StringComparison.Ordinal) || source.StartsWith("~\\", StringComparison.Ordinal))
            source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), source[2..]);
        var apply = BoolArg(a, "apply") == true;
        var requested = ListArg(a, "contexts");
        var group = Has(a, "group") ? Arg(a, "group").Trim() : "";
        if (McpHelpers.HasInvisibleChars(group)) throw new McpToolException($"group 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(group)}");
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

        // ----- 원본 읽기 (UI 스레드 밖 — 파일 열기 · 경로 확인) -----
        var (label, src) = await Task.Run(() =>
        {
            if (source.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                // UI 가져오기 창의 기본 원본과 같다: KUBECONFIG 의 파일들 (없으면 ~/.kube/config). 사용자의 환경 변수라 Claude 가 정할 수 없다
                var paths = KubeconfigImport.DefaultPaths;
                return (string.Join("; ", paths), KubeconfigImport.ReadDefault(paths));
            }
            if (McpK8sRules.BlockedSourcePath(source, AppPaths.DataDir, AppPaths.RootDir, sshDir) is { } why) throw new McpToolException(why);
            var full = Path.GetFullPath(source);
            if (Directory.Exists(full)) throw new McpToolException($"폴더가 아니라 kubeconfig 파일 경로를 지정하세요: {full}");
            return (full, KubeconfigImport.ReadPath(full));
        });
        if (src.Error != null) throw new McpToolException(src.Error);
        KubeconfigDoc doc;
        try { doc = Kubeconfig.Load(src.Yaml); }
        catch (FormatException ex) { throw new McpToolException(ex.Message); }

        static T ResolveKube<T>(Func<T> fn)
        {
            try { return fn(); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            { throw new McpToolException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.")); }
        }
        var infos = ResolveKube(() => KubeconfigImport.Describe(doc, src.BaseDir, K8sStore.All()));
        if (infos.Count == 0) return $"가져올 context 가 없습니다. 출처: {McpHelpers.VisibleControlChars(label)}";
        var (selected, unknown) = McpK8sRules.SelectContexts(infos, requested);
        if (unknown.Count > 0)
            throw new McpToolException($"이 kubeconfig 에 없는 context: {string.Join(", ", unknown.Select(McpHelpers.VisibleControlChars))}\n" +
                                       $"있는 context: {string.Join(", ", infos.Select(i => McpHelpers.VisibleControlChars(i.Context.Name)))}");
        var fileRefs = ResolveKube(() => infos.ToDictionary(i => i.Context.Name, i => Kubeconfig.FileReferences(doc, i.Context.Name, src.BaseDir), StringComparer.Ordinal));
        var transportRisks = infos.ToDictionary(i => i.Context.Name, i => Kubeconfig.ClusterTransportRisks(doc, i.Context.Name), StringComparer.Ordinal);
        var counts = fileRefs.ToDictionary(kv => kv.Key, kv => kv.Value.Count, StringComparer.Ordinal);
        var preview = McpK8sRules.FormatPreview(label, infos, selected, counts, transportRisks: transportRisks);
        var importable = selected.Where(i => !i.AlreadyImported).ToList();
        var auditTargets = importable.Select(i => $"{McpHelpers.VisibleControlChars(i.Context.Name)} ({McpHelpers.VisibleControlChars(i.Context.Server ?? "-")})").ToList();

        if (!apply)
        {
            AuditLog.Write("import_k8s_clusters", auditTargets.Count > 0 ? auditTargets : new List<string> { "(대상 없음)" }, $"preview source={label}", "미리보기 (읽기만)");
            return preview + "\n\n등록하려면 같은 인자에 apply=true 를 붙여 다시 호출하세요 (사용자 승인 한 번). " +
                   (requested.Count == 0 ? "contexts 를 생략하면 '가져옴' 표시된 것(current-context, 등록된 클러스터가 없으면 전부)을 가져옵니다." : "");
        }
        if (importable.Count == 0) return "가져올 context 가 없습니다 (고른 것이 모두 이미 있음).\n" + preview;

        // 가져올 때 읽을 인증 파일 경로 검사 (승인 전) — UNC · 데이터 폴더 · ~/.ssh 는 인증으로 읽지 않는다
        string? CheckFiles()
        {
            foreach (var i in importable)
                foreach (var r in fileRefs[i.Context.Name])
                    if (KubeFileGuard.Blocked(r.RawPath, r.Path, AppPaths.DataDir, AppPaths.RootDir, r.Field, src.BaseDir, src.AllowedDirs) is { } why)
                        return $"context '{McpHelpers.VisibleControlChars(i.Context.Name)}' 의 인증 파일 {McpHelpers.VisibleControlChars(r.Path)}: {why}";
            // exec 환경 변수 값의 UNC·장치 경로·file:// · 확인 창에서 잘리는 긴 인자 (UI 가져오기와 같은 검사)
            foreach (var i in importable)
                if (McpK8sRules.ExecBlocked(doc, i.Context.Name, baseDir: src.BaseDir) is { } execWhy)
                    return $"context '{McpHelpers.VisibleControlChars(i.Context.Name)}' 의 exec 인증: {execWhy}";
            // 확인 창에 다 보일 수 없을 만큼 많으면 일부를 숨기지 않고 거부한다
            if (KubeFileGuard.TooManyReason(importable.SelectMany(i => fileRefs[i.Context.Name])) is { } tooMany) return tooMany;
            if (McpK8sRules.TooManyAuthConfirm(importable.Count(i => i.NeedsAuthConfirm)) is { } tooManyAuth) return tooManyAuth;
            return null;
        }
        if (await Task.Run(CheckFiles) is { } blocked) throw new McpToolException(blocked);

        var execs = importable.Where(i => i.NeedsAuthConfirm).ToList();
        var riskItems = importable
            .Where(i => transportRisks[i.Context.Name].Count > 0)
            .Select(i => $"{McpHelpers.VisibleControlChars(i.Context.Name)}: {string.Join(", ", transportRisks[i.Context.Name].Select(McpHelpers.VisibleControlChars))}")
            .ToList();
        var lines = new List<string> { $"import_k8s_clusters source={label}" + (group.Length > 0 ? $" group=\"{group}\"" : "") };
        foreach (var i in importable)
        {
            var rList = transportRisks[i.Context.Name];
            lines.Add($"{McpHelpers.VisibleControlChars(i.Context.Name)} → {McpHelpers.VisibleControlChars(i.Context.Server ?? "-")} · {new K8sCluster { AuthKind = i.Auth }.AuthBadge}" +
                      (i.ExecCommand is { } cmd ? $" · exec 명령: {McpHelpers.VisibleControlChars(cmd)}" : "") +
                      (i.AuthProvider is { } ap ? $" · auth-provider: {McpHelpers.VisibleControlChars(ap)}" : "") +
                      (rList.Count > 0 ? $" · 전송 위험: {string.Join(", ", rList.Select(McpHelpers.VisibleControlChars))}" : ""));
            foreach (var (r, _) in KubeFileGuard.Distinct(fileRefs[i.Context.Name]))
                lines.Add($"    인증 파일: {McpHelpers.VisibleControlChars(r.Field)}: {McpHelpers.VisibleControlChars(r.Path)} → {McpHelpers.VisibleControlChars(r.Server ?? "?")}");
        }
        var command = string.Join("\n", lines);
        var description = L.T("kubeconfig 의 context 를 Nubis 쿠버네티스 클러스터로 등록합니다. 인증(토큰·인증서·키)은 이 PC 에 암호화해 저장하고 Claude 에게 보내지 않습니다.") +
                          "\n" + L.F("출처: {0}", McpHelpers.VisibleControlChars(label)) +
                          (riskItems.Count > 0 ? "\n" + L.T("⚠ 전송 보안·라우팅 설정이 있는 클러스터가 포함되어 있습니다 (프록시·TLS 검증 생략·SNI 덮어쓰기):") + "\n" + string.Join("\n", riskItems) : "") +
                          (execs.Count > 0 ? "\n" + McpK8sRules.AuthConfirmHeader(execs.Any(i => i.ExecCommand != null), execs.Any(i => i.AuthProvider != null)) +
                                             "\n" + ExecDetailText(execs) : "") +
                          // 파일 참조: 어느 파일을 어느 서버로 보내는지 (UI 가져오기 확인과 같은 문구)
                          (importable.SelectMany(i => fileRefs[i.Context.Name]).ToList() is { Count: > 0 } allRefs ? "\n\n" + KubeFileGuard.ConfirmText(allRefs) : "");
        // exec 인자 · 환경 변수 이름은 사용자가 실행될 내용을 판단하도록 승인 창 설명에만 넣는다 — 인자에 값(토큰 등)이 있을 수 있어
        // 명령 칸(요청 취소 때 감사 로그에 기록됨)·감사 로그·Claude 에게 돌려주는 결과에는 넣지 않는다. 길면 줄·개수를 자른다
        string ExecDetailText(List<KubeconfigImport.ContextInfo> list)
        {
            // 자르지 않는다 — 너무 많으면 승인 전에 CheckFiles 가 거부한다 (숨겨진 context 의 exec 명령이 확인 없이 저장되지 않게)
            var detail = list.Select(i => McpK8sRules.AuthConfirmText(doc, i.Context.Name, i.ExecCommand, i.AuthProvider)).ToList();
            return L.T("실행될 exec 명령 (환경 변수는 이름만):") + "\n" + string.Join("\n", detail);
        }
        var approvalTargets = auditTargets.Take(20).Concat(auditTargets.Count > 20 ? new[] { L.F("… 외 {0}개", auditTargets.Count - 20) } : Array.Empty<string>()).ToList();
        if (!await OnUiAsync(() => AskApprovalAsync("import_k8s_clusters", L.F("Claude 가 kubeconfig 에서 클러스터 {0}개 가져오기를 요청합니다", importable.Count),
                description, approvalTargets, command)))
        {
            AuditLog.Write("import_k8s_clusters", auditTargets, command, "거부");
            throw new McpToolException("사용자가 클러스터 가져오기를 거부했습니다.");
        }

        // ----- 승인 뒤: 인증 파일을 다시 확인하고 읽어 독립 kubeconfig 로 (UI 스레드 밖) -----
        var built = await Task.Run<(List<K8sCluster>? List, string? Error)>(() =>
        {
            if (CheckFiles() is { } why) return (null, why);
            var list = new List<K8sCluster>();
            foreach (var i in importable)
            {
                try { list.Add(KubeconfigImport.ToCluster(doc, i.Context, src.BaseDir, group, src.AllowedDirs)); }
                catch (FormatException ex) { return (null, $"{McpHelpers.VisibleControlChars(i.Context.Name)}: {ex.Message}"); }
            }
            return (list, null);
        });
        if (built.List == null)
        {
            AuditLog.Write("import_k8s_clusters", auditTargets, command, "승인·가져오기 실패: " + built.Error);
            throw new McpToolException("가져오지 못했습니다: " + built.Error);
        }

        // 저장 (UI 스레드 — 화면 갱신). 승인을 기다리는 동안 같은 클러스터가 생겼으면 건너뛴다 (UI 가져오기 창과 같은 중복 규칙)
        var (added, skipped, saveError) = await OnUi(() =>
        {
            var existing = K8sStore.All();
            var fresh = built.List.Where(c => !existing.Any(x => x.ContextName == c.ContextName && K8sSync.SameEndpoint(x.Endpoint, c.Endpoint))).ToList();
            var (n, err) = AddK8sClusters(fresh);
            if (n > 0) FlashHostStatus(L.F("클러스터 {0}개를 추가했습니다", n), ToastKind.Success);
            return (n, built.List.Count - fresh.Count, err);
        });
        AuditLog.Write("import_k8s_clusters", auditTargets, command,
            $"승인·등록 {added}개" + (skipped > 0 ? $" (대기 중 같은 클러스터가 생겨 {skipped}개 제외)" : "") + (saveError != null ? " · 저장 실패: " + saveError : ""));
        if (saveError != null && added == 0) throw new McpToolException("저장 실패: " + saveError);
        return $"클러스터 {added}개를 등록했습니다" + (skipped > 0 ? $" (승인을 기다리는 동안 같은 클러스터가 생겨 {skipped}개 제외)" : "") +
               (saveError != null ? $". 일부 저장 실패: {saveError}" : "") + ". list_k8s_clusters 로 확인하고 test_k8s_cluster 로 연결을 확인할 수 있습니다.";
    }
}
