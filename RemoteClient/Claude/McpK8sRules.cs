using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace Nubis;

/// <summary>
/// 쿠버네티스 관리 MCP 도구(update_k8s_cluster · find_k8s_clusters · import_k8s_clusters)의 UI 와 무관한 판단 (K8sMcpParityTests).
/// 메시지는 Claude 만 읽으므로 번역하지 않는다.
/// </summary>
internal static class McpK8sRules
{
    // ───────────── update_k8s_cluster ─────────────

    /// <summary>바꿀 값 (null = 그대로). Changes 는 승인 창·감사 로그·결과에 쓸 "항목: 전 → 후" 줄</summary>
    public sealed record ClusterEdit(string? Name, string? Namespace, string? Group, List<string> Changes)
    {
        public bool Empty => Changes.Count == 0;
    }

    /// <summary>
    /// update_k8s_cluster 인자 검사 (UI 이름 바꾸기 · 기본 네임스페이스 · 그룹과 같은 규칙):
    /// 이름은 비울 수 없고, 네임스페이스는 RFC 1123 label 또는 빈 값(kubeconfig 의 값 · 없으면 default), 클라우드 클러스터는 그룹을 바꿀 수 없다
    /// (UI 메뉴에도 없음 — 프로필 그룹을 따른다). 보이지 않는 제어·양방향 문자는 거부. 값이 지금과 같으면 바꾸지 않는다.
    /// 문제가 있으면 (null, 이유)
    /// </summary>
    public static (ClusterEdit? Edit, string? Error) ParseEdit(K8sCluster c, string? name, string? ns, string? group)
    {
        var changes = new List<string>();
        string? newName = null, newNs = null, newGroup = null;
        if (name != null)
        {
            var v = name.Trim();
            if (v.Length == 0) return (null, "name 은 비울 수 없습니다.");
            if (McpHelpers.HasInvisibleChars(v)) return (null, $"name 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(v)}");
            if (v != c.Name) { newName = v; changes.Add($"이름: {McpHelpers.VisibleControlChars(c.Name)} → {v}"); }
        }
        if (ns != null)
        {
            var v = ns.Trim();
            if (v.Length > 0 && !K8sCluster.IsValidNamespace(v))
                return (null, $"default_namespace '{McpHelpers.VisibleControlChars(v)}' 는 쿠버네티스 네임스페이스 이름이 아닙니다 (소문자·숫자·하이픈, 63자 이하). 빈 문자열은 kubeconfig 의 값(없으면 default).");
            if (v != c.DefaultNamespace)
            {
                newNs = v;
                changes.Add($"기본 네임스페이스: {Ns(c.DefaultNamespace)} → {Ns(v)}");
            }
        }
        if (group != null)
        {
            var v = group.Trim();
            if (c.IsCloud) return (null, "클라우드에서 가져온 클러스터는 그룹을 바꿀 수 없습니다 (클라우드 프로필 그룹을 따름 — UI 에도 없는 메뉴).");
            if (McpHelpers.HasInvisibleChars(v)) return (null, $"group 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(v)}");
            if (v != c.Group) { newGroup = v; changes.Add($"그룹: {(c.Group.Length > 0 ? McpHelpers.VisibleControlChars(c.Group) : "(없음)")} → {(v.Length > 0 ? v : "(없음)")}"); }
        }
        return (new ClusterEdit(newName, newNs, newGroup, changes), null);
    }

    private static string Ns(string v) => v.Length > 0 ? v : "(kubeconfig 값, 없으면 default)";

    /// <summary>승인을 기다리는 동안 다른 경로(UI 등)로 바뀐 항목이 있는가 — 사용자가 본 '전' 값과 달라졌으면 반영하지 않는다</summary>
    public static bool ChangedWhileWaiting(K8sCluster before, K8sCluster now, ClusterEdit e) =>
        (e.Name != null && now.Name != before.Name) ||
        (e.Namespace != null && now.DefaultNamespace != before.DefaultNamespace) ||
        (e.Group != null && (now.Group != before.Group || now.IsCloud));

    /// <summary>
    /// 승인 후 실행 전 클러스터 TOCTOU 검사: 삭제됐거나 엔드포인트·컨텍스트·(선택)기본 네임스페이스가 바뀌었으면 사유 문자열, 같으면 null
    /// </summary>
    public static string? ClusterStaleReason(K8sCluster approved, K8sCluster? current, bool checkDefaultNamespace = true)
    {
        if (current == null) return "대기 중 클러스터가 삭제됨";
        if (current.Endpoint != approved.Endpoint || current.ContextName != approved.ContextName)
            return "대기 중 클러스터 주소·컨텍스트가 변경됨";
        if (current.AuthKind != approved.AuthKind || current.ProtectedKubeconfig != approved.ProtectedKubeconfig)
            return "대기 중 클러스터 인증 방식·kubeconfig 가 변경됨";
        if (checkDefaultNamespace && current.NamespaceOrDefault != approved.NamespaceOrDefault)
            return "대기 중 클러스터 기본 네임스페이스가 변경됨";
        return null;
    }

    // ───────────── find_k8s_clusters ─────────────

    /// <summary>
    /// 찾을 프로필 id. specs 가 비면 UI '클라우드에서 찾기' 의 처음 체크와 같은 규칙(K8sProfilePick.DefaultChecked: 클러스터 동기화가 켜진 프로필,
    /// 하나도 없으면 전부). spec 마다 cloud 프로필 지정 규칙(CloudProfileEdit.Match)으로 정확히 하나여야 한다. 문제가 있으면 (null, 이유)
    /// </summary>
    public static (HashSet<Guid>? Ids, string? Error) ResolveFindProfiles(IReadOnlyList<CloudProfile> profiles, IReadOnlyList<string> specs)
    {
        if (specs.Count == 0) return (K8sProfilePick.DefaultChecked(profiles), null);
        var ids = new HashSet<Guid>();
        foreach (var raw in specs)
        {
            var spec = raw.Trim();
            if (spec.Length == 0) continue;
            var hit = CloudProfileEdit.Match(profiles, spec);
            if (hit.Count == 0) return (null, $"'{McpHelpers.VisibleControlChars(spec)}' 와 일치하는 클라우드 프로필이 없습니다. cloud_list_profiles 로 확인하세요.");
            if (hit.Count > 1)
                return (null, $"'{McpHelpers.VisibleControlChars(spec)}' 가 프로필 {hit.Count}개와 일치합니다. id 로 지정하세요: " +
                              string.Join(", ", hit.Select(p => $"{p.Id.ToString()[..8]} [{p.ProviderText}] {McpHelpers.VisibleControlChars(p.GroupName)}")));
            ids.Add(hit[0].Id);
        }
        if (ids.Count == 0) return (null, "profiles 에 프로필 이름이 없습니다. 생략하면 UI 와 같은 기본 선택(클러스터 동기화가 켜진 프로필, 없으면 전부)입니다.");
        return (ids, null);
    }

    /// <summary>
    /// MCP 찾기 계획: UI 와 달리 고르지 않은 프로필의 클러스터 동기화 끄기(disableUnselected)·클러스터 제거(removeUnselected)는
    /// 인자로 요청했을 때만 (Claude 가 profiles 를 일부만 넘겼다고 사용자가 켜 둔 동기화가 꺼지지 않게).
    /// 단 지우기는 끄기를 겸한다 (UI 와 같음): 지울 클러스터가 있는 프로필의 동기화가 켜진 채면 다음 동기화 때 같은 클러스터가
    /// 새 카드로 다시 생겨(이름·네임스페이스 변경은 사라진 채) 지운 의미가 없으므로, 그 프로필은 disableUnselected 없이도 끈다
    /// </summary>
    public static K8sProfilePick.Plan FindPlan(IEnumerable<CloudProfile> profiles, IReadOnlySet<Guid> selected, IEnumerable<K8sCluster> clusters,
        bool disableUnselected, bool removeUnselected)
    {
        var plan = K8sProfilePick.Make(profiles, selected, clusters, removeUnselected);
        if (disableUnselected) return plan;
        var owners = plan.Remove.Select(c => c.CloudProfileId).OfType<Guid>().ToHashSet();
        return plan with { Disable = plan.Disable.Where(p => owners.Contains(p.Id)).ToList() };
    }

    /// <summary>찾기로 클러스터 동기화가 새로 켜질 프로필 (고른 것 중 지금 꺼진 것 — FindClustersAsync 가 켠다)</summary>
    public static List<CloudProfile> NewlyEnabled(K8sProfilePick.Plan plan) => plan.Fetch.Where(p => !p.SyncClusters).ToList();

    /// <summary>
    /// 승인이 필요한가: 사용자가 켜 둔 설정(클러스터 동기화)이 실제로 바뀌거나(켜짐·꺼짐) 클러스터를 지울 때.
    /// cloud_update_profile sync_clusters 가 켜기·끄기 모두 승인을 받으므로 같은 설정을 바꾸는 이 도구도 같게 — 이미 켜진 프로필만 찾으면 조회뿐이라 승인 없음
    /// </summary>
    public static bool FindNeedsApproval(K8sProfilePick.Plan plan) =>
        plan.Remove.Count > 0 || plan.Disable.Count > 0 || NewlyEnabled(plan).Count > 0;

    /// <summary>승인 창 명령 칸 · 감사 로그에 쓸 변경 줄 (동기화 켬 · 끔 · 지울 클러스터)</summary>
    public static List<string> FindChangeLines(K8sProfilePick.Plan plan, Func<CloudProfile, string> label)
    {
        var lines = new List<string>();
        var enable = NewlyEnabled(plan);
        if (enable.Count > 0) lines.Add("클러스터 동기화 켬: " + string.Join(", ", enable.Select(label)));
        if (plan.Disable.Count > 0) lines.Add("클러스터 동기화 끔: " + string.Join(", ", plan.Disable.Select(label)));
        if (plan.Remove.Count > 0) lines.Add("지울 클러스터: " + string.Join(", ", plan.Remove.Select(c => McpHelpers.VisibleControlChars(c.Name))));
        return lines;
    }

    /// <summary>승인 뒤 실제로 지울 클러스터: 승인 창에 보인 것 중 아직 있고, 그 프로필이 여전히 '고르지 않은' 프로필인 것만</summary>
    public static List<K8sCluster> StillRemovable(IEnumerable<K8sCluster> approved, IEnumerable<K8sCluster> current, IReadOnlySet<Guid> selected)
    {
        var now = current.Select(c => c.Id).ToHashSet();
        return approved.Where(c => now.Contains(c.Id) && c.CloudProfileId is { } pid && !selected.Contains(pid)).ToList();
    }

    // ───────────── import_k8s_clusters ─────────────

    /// <summary>
    /// source 파일 경로 검사 — import_hosts 와 같은 규칙(McpImport.BlockedPathReason, ~/.ssh 불허): 장치 경로 · UNC(이 PC 의 Windows 자격 증명이
    /// Claude 가 정한 서버로 가지 않게) · Nubis 데이터 폴더 · 개인키 이름 거부. ~/.kube 는 막지 않는다 — UI 가져오기가 기본으로 읽는 곳이고,
    /// 이 도구는 파일 내용(토큰·인증서)을 Claude 에게 돌려주지 않고 앱 안에서 DPAPI 로 저장만 한다 (미리보기는 context 이름·주소·인증 방식뿐)
    /// </summary>
    public static string? BlockedSourcePath(string path, string dataDir, string? rootDir, string sshDir) =>
        McpImport.BlockedPathReason(path, dataDir, rootDir, sshDir, allowSshDir: false, allowKubeDir: true);

    /// <summary>
    /// kubeconfig 가 가리키는 인증 파일(certificate-authority · client-certificate · client-key · tokenFile) 검사.
    /// 이 파일들은 가져올 때 읽혀 클러스터 인증으로 저장되고 그 클러스터 서버로 쓰인다 — 그래서
    /// UNC(NTLM 자격 증명 유출) · 장치 경로 · Nubis 데이터 폴더(계정·Vault) · ~/.ssh(개인키)는 거부한다.
    /// *.key · *.pem · *.crt 이름은 kubeconfig 인증서의 보통 이름이라 허용 (내용은 Claude 에게 가지 않는다). 문제 없으면 null
    /// </summary>
    public static string? BlockedReferencedFile(string path, string dataDir, string? rootDir, string sshDir)
    {
        var t = path.Trim();
        if (McpImport.IsUncLike(t) || McpHelpers.IsDevicePathPrefix(t))
            return "네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다.";
        if (!Path.IsPathRooted(t)) return "상대 경로 인증 파일은 kubeconfig 파일 위치를 알 때만 읽습니다.";
        // 해석한 뒤에도 전체 경로가 아니면(드라이브 상대 C:x · 루트 상대 \Users\x) 읽는 순간의 현재 드라이브·폴더에 따라 가리키는 곳이 달라진다
        if (!Path.IsPathFullyQualified(t)) return "드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요.";
        if (t.Length > 2 && t.IndexOf(':', 2) >= 0) return "잘못된 경로입니다.";
        string full;
        try { full = Path.GetFullPath(t); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "잘못된 경로입니다."; }
        if (McpImport.IsUncLike(full) || McpHelpers.IsDevicePathPrefix(full)) return "네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다.";
        if (!McpHelpers.TryResolveLocalLinks(full, out var resolved, out var rawTarget)) return "잘못된 경로입니다.";
        if (rawTarget != null) return "네트워크 경로(UNC)·장치 경로로 이어지는 링크는 읽지 않습니다.";
        var final = McpHelpers.FinalPath(resolved);
        if (McpImport.IsUncLike(final) || McpHelpers.IsDevicePathPrefix(final)) return "네트워크 경로(UNC)·장치 경로로 이어지는 링크는 읽지 않습니다.";
        static bool Under(string p, string dir)
        {
            var d = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return p.StartsWith(d, StringComparison.OrdinalIgnoreCase) || p.Equals(d.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        static bool UnderAny(string full, string final, string dir)
        {
            string d;
            try { d = Path.GetFullPath(dir); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
            var dFinal = McpHelpers.FinalPath(d);
            return Under(full, d) || Under(final, d) || Under(full, dFinal) || Under(final, dFinal);
        }
        if (UnderAny(full, final, dataDir) || (rootDir != null && UnderAny(full, final, rootDir)) || UnderAny(full, final, ClaudeGuard.LegacyDataDir))
            return "Nubis 데이터 폴더(계정·Vault·설정)의 파일은 인증 파일로 읽지 않습니다.";
        if (UnderAny(full, final, ClaudeGuard.TempDataDir))
            return "Nubis 임시 폴더(편집·전송 중인 파일)의 파일은 인증 파일로 읽지 않습니다.";
        if (UnderAny(full, final, sshDir)) return "~/.ssh 폴더(개인키)의 파일은 인증 파일로 읽지 않습니다.";
        return null;
    }

    /// <summary>
    /// FileStream 을 Kubeconfig.MaxChars 한도로 스트리밍 읽기 + BOM/UTF-8 디코딩한다.
    /// (단일 열린 핸들로 크기 확인·읽기를 수행해 TOCTOU 를 막는다)
    /// </summary>
    internal static bool TryReadCappedStream(FileStream fs, out string text, out string? err)
    {
        text = "";
        err = null;
        if (fs.Length > Kubeconfig.MaxChars)
        {
            err = L.T("kubeconfig 가 너무 큽니다 (1MB 이하).");
            return false;
        }
        using var ms = new MemoryStream((int)Math.Min(fs.Length, Kubeconfig.MaxChars));
        var buf = new byte[16 * 1024];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + n > Kubeconfig.MaxChars)
            {
                err = L.T("kubeconfig 가 너무 큽니다 (1MB 이하).");
                return false;
            }
            ms.Write(buf, 0, n);
        }
        var bytes = ms.ToArray();
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        else
        {
            try { text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes); }
            catch (DecoderFallbackException) { text = Encoding.Default.GetString(bytes); }
        }
        return true;
    }

    /// <summary>
    /// MCP import_k8s_clusters 용 안전한 kubeconfig 파일 읽기: 경로 차단 검사 + 하드 링크 거부 핸들 +
    /// 최종 경로 재검증 + 크기 제한 + 개인키 차단. 실패 시 Error 가 채워진 Source 반환.
    /// </summary>
    internal static KubeconfigImport.Source ReadSafeSource(string source, string dataDir, string? rootDir, string sshDir)
    {
        if (BlockedSourcePath(source, dataDir, rootDir, sshDir) is { } why)
            return new("", null, why);
        string full;
        try { full = Path.GetFullPath(source.Trim()); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new("", null, "잘못된 경로입니다.");
        }
        if (Directory.Exists(full))
            return new("", null, $"폴더가 아니라 kubeconfig 파일 경로를 지정하세요: {full}");
        try
        {
            using var fs = McpHelpers.OpenReadNoHardLinks(full);
            var final = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
            if (final == null)
                return new("", null, "실제 경로를 확인할 수 없습니다.");
            if (BlockedSourcePath(final, dataDir, rootDir, sshDir) is { } finalWhy)
                return new("", null, finalWhy);
            if (!TryReadCappedStream(fs, out var text, out var readErr))
                return new("", null, readErr);
            if (McpImport.LooksLikePrivateKey(text))
                return new("", null, "개인키가 들어 있는 파일은 읽을 수 없습니다.");
            return new(text, Path.GetDirectoryName(final), null);
        }
        catch (McpHelpers.HardLinkedFileException)
        {
            return new("", null, "하드 링크가 여러 개인 파일은 읽을 수 없습니다.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new("", null, $"{full}: {ex.Message}");
        }
    }

    /// <summary>
    /// MCP import_k8s_clusters 용 안전한 기본 kubeconfig(KUBECONFIG 다중 파일 또는 ~/.kube/config) 읽기.
    /// 존재 확인 전에 모든 경로를 BlockedSourcePath 로 검사해 없는 UNC/장치 경로로 SMB 가 나가지 않게 막고,
    /// 각 파일은 ReadSafeSource 로만 읽는다 (다중 파일 중 없는 파일은 kubectl 처럼 건너뜀).
    /// </summary>
    internal static KubeconfigImport.Source ReadSafeDefault(IReadOnlyList<string> paths, string dataDir, string? rootDir, string sshDir)
    {
        if (paths.Count == 0)
            return new("", null, L.T("KUBECONFIG 가 가리키는 파일이 하나도 없습니다."));
        foreach (var p in paths)
        {
            if (BlockedSourcePath(p, dataDir, rootDir, sshDir) is { } why)
                return new("", null, why);
        }
        if (paths.Count == 1)
            return ReadSafeSource(paths[0], dataDir, rootDir, sshDir);
        var parts = new List<(string, string?)>();
        var dirs = new List<string>();
        foreach (var p in paths)
        {
            string full;
            try { full = Path.GetFullPath(p.Trim()); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new("", null, "잘못된 경로입니다.");
            }
            if (!File.Exists(full) && !Directory.Exists(full)) continue;
            var src = ReadSafeSource(full, dataDir, rootDir, sshDir);
            if (src.Error != null) return src;
            parts.Add((src.Yaml, src.BaseDir));
            if (!string.IsNullOrEmpty(src.BaseDir) && !dirs.Contains(src.BaseDir, StringComparer.OrdinalIgnoreCase))
                dirs.Add(src.BaseDir);
        }
        if (parts.Count == 0)
            return new("", null, L.T("KUBECONFIG 가 가리키는 파일이 하나도 없습니다."));
        try { return new(Kubeconfig.Merge(parts), null, null, dirs); }
        catch (FormatException ex) { return new("", null, ex.Message); }
    }

    /// <summary>
    /// 가져올 context 고르기. requested 가 비면 UI 가져오기 창의 처음 체크(DefaultSelected)와 같다.
    /// 반환: (고른 것 — 이미 있는 것 포함, 없는 이름)
    /// </summary>
    public static (List<KubeconfigImport.ContextInfo> Selected, List<string> Unknown) SelectContexts(
        IReadOnlyList<KubeconfigImport.ContextInfo> infos, IReadOnlyList<string> requested)
    {
        if (requested.Count == 0) return (infos.Where(i => i.DefaultSelected).ToList(), new());
        var selected = new List<KubeconfigImport.ContextInfo>();
        var unknown = new List<string>();
        foreach (var name in requested.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal))
        {
            var hit = infos.FirstOrDefault(i => i.Context.Name == name);
            if (hit == null) unknown.Add(name);
            else selected.Add(hit);
        }
        return (selected, unknown);
    }

    /// <summary>인증 방식 표시 (exec 명령은 파일 이름만 — 인자에는 값이 들어 있을 수 있어 넣지 않는다)</summary>
    public static string AuthText(KubeconfigImport.ContextInfo i) =>
        new K8sCluster { AuthKind = i.Auth }.AuthBadge + (i.ExecCommand is { } cmd ? $" (exec: {McpHelpers.VisibleControlChars(Path.GetFileName(cmd))})" : "") +
        (i.AuthProvider is { } ap ? $" (auth-provider: {McpHelpers.VisibleControlChars(ap)})" : "");

    /// <summary>context 의 exec 설정 (명령 · 인자 · 환경 변수 이름과 값)</summary>
    public sealed record ExecInfo(string? Command, List<string> Args, List<(string Name, string Value)> Env);

    /// <summary>
    /// context 의 exec 설정 (Kubeconfig.ContextAuth 와 같은 조회: contexts → user → users[].user.exec). exec 가 없으면 Command 가 null
    /// </summary>
    public static ExecInfo ExecFull(KubeconfigDoc doc, string context)
    {
        static YamlNode? Get(YamlMappingNode m, string key) => Kubeconfig.Get(m, key);   // 검사·읽기와 같은 키 조회
        static string? Str(YamlMappingNode m, string key) => Get(m, key) is YamlScalarNode s && !Kubeconfig.IsPlainYamlNull(s) ? s.Value : null;
        static YamlMappingNode? Named(YamlMappingNode root, string key, string name) =>
            Get(root, key) is YamlSequenceNode seq ? seq.Children.OfType<YamlMappingNode>().FirstOrDefault(i => Str(i, "name") == name) : null;

        var args = new List<string>();
        var env = new List<(string, string)>();
        var root = doc.Root;
        var userName = Named(root, "contexts", context) is { } ci && Get(ci, "context") is YamlMappingNode ctx ? Str(ctx, "user") ?? "" : "";
        if (Named(root, "users", userName) is not { } ui || Get(ui, "user") is not YamlMappingNode user || Get(user, "exec") is not YamlMappingNode exec)
            return new ExecInfo(null, args, env);
        if (Get(exec, "args") is YamlSequenceNode a)
            foreach (var n in a.Children) args.Add(n is YamlScalarNode s ? (Kubeconfig.IsPlainYamlNull(s) ? "" : s.Value ?? "") : "(?)");
        if (Get(exec, "env") is YamlSequenceNode e)
            foreach (var m in e.Children.OfType<YamlMappingNode>())
                if (Str(m, "name") is { Length: > 0 } name) env.Add((name, Str(m, "value") ?? ""));
        return new ExecInfo(Str(exec, "command") ?? "", args, env);
    }

    /// <summary>
    /// context 의 exec 인증 인자와 환경 변수 이름. 환경 변수는 이름만 — 값은 비밀일 수 있다 (경로·URL 모양 값만 ExecApprovalText 가 보인다).
    /// 승인 창에만 쓰고 결과·감사 로그에는 넣지 않는다 (인자에도 값이 들어 있을 수 있음)
    /// </summary>
    public static (List<string> Args, List<string> EnvNames) ExecDetail(KubeconfigDoc doc, string context)
    {
        var i = ExecFull(doc, context);
        return (i.Args, i.Env.Select(e => e.Name).ToList());
    }

    /// <summary>환경 변수 값이 경로·URL 모양인가 (드라이브 문자 X:\ · X:/ · 구분자로 시작 · ~ 로 시작 · "://" 포함) — 이런 값만 승인 창에 값까지 보인다. 비밀일 수 있는 다른 값은 숨긴다</summary>
    internal static bool LooksLikePathOrUrl(string v)
    {
        var t = v.Trim();
        if (t.Length == 0) return false;
        if (t.Contains("://", StringComparison.Ordinal)) return true;
        if (t[0] is '/' or '\\' or '~') return true;
        return t.Length >= 3 && char.IsAsciiLetter(t[0]) && t[1] == ':' && t[2] is '\\' or '/';
    }

    /// <summary>UNC(\\ · //) · 장치 경로(\\?\ · \\.\ · \??\ · /??/) · file:// 모양인가 — exec 환경 변수·명령·인자·auth-provider 값으로는 거부한다 (NTLM 자격 증명 유출 · 장치 접근)</summary>
    internal static bool IsUncDeviceOrFileUrl(string v)
    {
        var t = v.Trim();
        return McpImport.IsUncLike(t)
            || McpHelpers.IsDevicePathPrefix(t)
            || t.StartsWith(@"\??\", StringComparison.Ordinal)
            || t.StartsWith("/??/", StringComparison.Ordinal)
            || t.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 승인 창 설명에 붙일 exec 한 줄: "context: 명령 인자…" + 환경 변수 이름. 보이지 않는 문자는 드러내고, 공백이 든 인자는 따옴표로,
    /// 줄마다 max 자에서 자른다 (자르지 않고 보여야 하는 경우는 ExecBlocked 가 미리 거부한다).
    /// envValues(envNames 와 같은 순서)가 있으면 경로·URL 모양 값만 NAME=값 으로 보인다
    /// </summary>
    public static string ExecApprovalText(string context, string command, IReadOnlyList<string> args, IReadOnlyList<string> envNames, int max = 300,
        IReadOnlyList<string>? envValues = null)
    {
        static string Clip(string v, int max) => v.Length > max ? v[..max] + " …" : v;
        var (cmd, env) = ExecLines(command, args, envNames, envValues);
        var line = OneLine(context) + ": " + Clip(cmd, max);
        if (env != null) line += "\n    env: " + Clip(env, max);
        return line;
    }

    // 줄바꿈·탭은 글자로 드러낸다 (값 안 줄바꿈으로 승인 창에 다른 줄처럼 보이게 하지 못하게). 그 밖의 제어·양방향 문자는 VisibleControlChars
    private static string OneLine(string v) => McpHelpers.VisibleControlChars(v).Replace("\n", "\\n").Replace("\t", "\\t");

    /// <summary>승인 창에 보일 (명령 줄, env 줄) 전체 — 자르기 전. env 줄은 환경 변수가 없으면 null</summary>
    private static (string Command, string? Env) ExecLines(string command, IReadOnlyList<string> args, IReadOnlyList<string> envNames, IReadOnlyList<string>? envValues)
    {
        static string Quote(string v) => v.Length == 0 || v.Any(char.IsWhiteSpace) || v.Contains('"') ? "\"" + v.Replace("\"", "\\\"") + "\"" : v;
        var cmd = OneLine(string.Join(" ", new[] { command }.Concat(args).Select(Quote)));
        if (envNames.Count == 0) return (cmd, null);
        var items = envNames.Select((n, i) => envValues != null && i < envValues.Count && LooksLikePathOrUrl(envValues[i]) ? n + "=" + Quote(envValues[i]) : n);
        return (cmd, OneLine(string.Join(", ", items)));
    }

    private static string UnquoteToken(string v)
    {
        var t = v.Trim();
        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
            return t[1..^1].Trim();
        return t.Trim('"', '\'').Trim();
    }

    private static bool IsHttpSchemeAtColon(string t, int colonIdx)
    {
        if (colonIdx + 3 >= t.Length || t[colonIdx + 1] != '/' || t[colonIdx + 2] != '/' || t[colonIdx + 3] is '/' or '\\')
            return false;
        static bool IsSchemeBoundary(string s, int schemeStart) =>
            schemeStart == 0 || !(char.IsAsciiLetterOrDigit(s[schemeStart - 1]) || s[schemeStart - 1] is '-' or '_' or '.' or '+' or '\\');
        return (colonIdx >= 4 && t.AsSpan(colonIdx - 4, 4).Equals("http", StringComparison.OrdinalIgnoreCase) && IsSchemeBoundary(t, colonIdx - 4)) ||
               (colonIdx >= 5 && t.AsSpan(colonIdx - 5, 5).Equals("https", StringComparison.OrdinalIgnoreCase) && IsSchemeBoundary(t, colonIdx - 5));
    }

    private static bool HasEmbeddedUncDeviceOrFileUrl(string t)
    {
        static bool Sep(char c) => c is '\\' or '/';
        for (var i = 0; i < t.Length; i++)
        {
            if (i + 3 < t.Length && Sep(t[i]) && t[i + 1] == '?' && t[i + 2] == '?' && Sep(t[i + 3]))
                return true;
            if (i + 1 < t.Length && Sep(t[i]) && Sep(t[i + 1]))
            {
                var isHttpSlashes = t[i] == '/' && t[i + 1] == '/' && i > 0 && t[i - 1] == ':' && IsHttpSchemeAtColon(t, i - 1);
                if (!isHttpSlashes) return true;
            }
            if (i + 5 <= t.Length && t.AsSpan(i, 5).Equals("file:", StringComparison.OrdinalIgnoreCase))
            {
                var boundary = i == 0
                    || !(char.IsAsciiLetterOrDigit(t[i - 1]) || t[i - 1] is '-' or '_' or '.')
                    || (i == 2 && t[0] is '-' or '/' && char.IsAsciiLetterOrDigit(t[1]));
                if (boundary) return true;
            }
        }
        return false;
    }

    private static bool HasUnsafeSegment(string seg)
    {
        var t = UnquoteToken(seg);
        if (IsUncDeviceOrFileUrl(t) || HasEmbeddedUncDeviceOrFileUrl(t)) return true;
        for (var idx = t.IndexOf(':'); idx >= 0; idx = t.IndexOf(':', idx + 1))
        {
            if ((idx == 1 && char.IsAsciiLetter(t[0]) && t.Length >= 3 && t[2] is '\\' or '/' && (t.Length < 4 || t[3] is not ('\\' or '/'))) ||
                IsHttpSchemeAtColon(t, idx)) continue;   // Windows 드라이브 문자(C:\) 및 http(s):// 는 허용
            var afterColon = UnquoteToken(t[(idx + 1)..]);
            if (IsUncDeviceOrFileUrl(afterColon)) return true;
        }
        return false;
    }

    private static bool HasUnsafePathToken(string v)
    {
        var t = UnquoteToken(v);
        if (HasUnsafeSegment(t)) return true;
        for (var eq = t.IndexOf('='); eq >= 0; eq = t.IndexOf('=', eq + 1))
        {
            if (HasUnsafeSegment(t[(eq + 1)..])) return true;
        }
        return false;
    }

    private static bool HasUnsafeEnvValue(string v)
    {
        if (HasUnsafePathToken(v)) return true;
        var start = 0;
        for (var i = 0; i <= v.Length; i++)
        {
            if (i < v.Length && v[i] is not (';' or ',') && !char.IsWhiteSpace(v[i])) continue;
            if (i > start && HasUnsafePathToken(v[start..i])) return true;
            start = i + 1;
        }
        return false;
    }

    private static bool IsUnsafeNonQualifiedCommandPath(string raw)
    {
        var t = UnquoteToken(raw);
        if (t.Length == 0) return false;
        if (t.StartsWith('~')) return true;
        if (t[0] is '\\' or '/') return !Path.IsPathFullyQualified(t);
        if (t.Length >= 2 && char.IsAsciiLetter(t[0]) && t[1] == ':')
            return !Path.IsPathFullyQualified(t);
        return false;
    }

    /// <summary>
    /// exec 확인에서 거부해야 하는 경우의 이유 (없으면 null — 화면 문구):
    /// 환경 변수 값이 UNC · 장치 경로 · file:// 이면(가져오는 순간이 아니라 kubectl 이 실행될 때마다 외부 호스트로 접속·장치 접근),
    /// 명령·인자 줄이나 환경 변수 줄이 승인 창 표시 한도(max 자)를 넘어 잘리면(뒤쪽 인자가 확인되지 않은 채 실행되지 않게)
    /// </summary>
    public static string? ExecBlocked(KubeconfigDoc doc, string context, int max = 300, string? baseDir = null)
    {
        var e = ExecFull(doc, context);
        if (e.Command != null)
        {
            if (e.Command.Any(char.IsControl) || e.Command != e.Command.Trim() ||
                e.Command.Contains('"') || e.Command.Contains('\''))
                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
            string resolvedCmd;
            try { resolvedCmd = Kubeconfig.ContextAuth(doc, context, baseDir).Command ?? e.Command; }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
            }
            if (IsUncDeviceOrFileUrl(UnquoteToken(e.Command)) || IsUncDeviceOrFileUrl(UnquoteToken(resolvedCmd)))
                return L.F("exec 명령이 네트워크 경로(UNC)·장치 경로·file:// 입니다. 읽지 않습니다.");
            if (IsUnsafeNonQualifiedCommandPath(e.Command) ||
                (Kubeconfig.IsPathLikeCommand(UnquoteToken(resolvedCmd)) && !Path.IsPathFullyQualified(UnquoteToken(resolvedCmd))))
                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
            var unquotedCmd = UnquoteToken(resolvedCmd);
            if (Kubeconfig.IsPathLikeCommand(unquotedCmd) && Path.IsPathFullyQualified(unquotedCmd))
            {
                if (unquotedCmd.EndsWith('.'))
                    return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                string fullCmd;
                try { fullCmd = Path.GetFullPath(unquotedCmd); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                }
                if (!Kubectl.HasSafeCommandLinks(fullCmd, out _))
                    return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
            }
            foreach (var arg in e.Args)
                if (HasUnsafeEnvValue(arg))
                    return L.F("exec 인자가 네트워크 경로(UNC)·장치 경로·file:// 입니다. 읽지 않습니다.");
            foreach (var (name, value) in e.Env)
                if (HasUnsafeEnvValue(value))
                    return L.F("exec 환경 변수 {0} 의 값이 네트워크 경로(UNC)·장치 경로·file:// 입니다. 읽지 않습니다.", OneLine(name));
            var (cmd, env) = ExecLines(resolvedCmd, e.Args, e.Env.Select(x => x.Name).ToList(), e.Env.Select(x => x.Value).ToList());
            if (cmd.Length > max || (env != null && env.Length > max))
                return L.F("exec 명령·인자·환경 변수가 너무 길어 확인 창에 다 보일 수 없습니다 ({0}자 초과). 읽지 않습니다.", max);
        }
        if (Kubeconfig.AuthProviderOf(doc, context) is { } ap)
        {
            static YamlNode? Get(YamlMappingNode m, string key) => Kubeconfig.Get(m, key);
            static string? Str(YamlMappingNode m, string key) => Get(m, key) is YamlScalarNode s && !Kubeconfig.IsPlainYamlNull(s) ? s.Value : null;
            static YamlMappingNode? Named(YamlMappingNode root, string key, string name) =>
                Get(root, key) is YamlSequenceNode seq ? seq.Children.OfType<YamlMappingNode>().FirstOrDefault(i => Str(i, "name") == name) : null;

            var userName = Named(doc.Root, "contexts", context) is { } ci && Get(ci, "context") is YamlMappingNode ctx ? Str(ctx, "user") ?? "" : "";
            if (Named(doc.Root, "users", userName) is { } ui &&
                Get(ui, "user") is YamlMappingNode user &&
                Get(user, "auth-provider") is YamlMappingNode apNode &&
                Get(apNode, "config") is YamlMappingNode cfg)
            {
                foreach (var (k, v) in cfg.Children)
                {
                    if (k is not YamlScalarNode { Value: { } key } || v is not YamlScalarNode { Value: { } rawVal } vs || Kubeconfig.IsPlainYamlNull(vs)) continue;
                    if (HasUnsafeEnvValue(rawVal) ||
                        (key == "cmd-args" && rawVal.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(HasUnsafeEnvValue)))
                        return L.F("auth-provider 설정 {0} 의 값이 네트워크 경로(UNC)·장치 경로·file:// 입니다. 읽지 않습니다.", OneLine(key));
                    if (key == "cmd-path")
                    {
                        if (rawVal.Any(char.IsControl) || rawVal != rawVal.Trim() ||
                            rawVal.Contains('"') || rawVal.Contains('\'') ||
                            IsUnsafeNonQualifiedCommandPath(rawVal))
                            return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                        var unquotedApCmd = UnquoteToken(rawVal);
                        if (Kubeconfig.IsPathLikeCommand(unquotedApCmd))
                        {
                            if (!Path.IsPathFullyQualified(unquotedApCmd))
                                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                            if (unquotedApCmd.EndsWith('.'))
                                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                            string fullApCmd;
                            try { fullApCmd = Path.GetFullPath(unquotedApCmd); }
                            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                            {
                                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                            }
                            if (!Kubectl.HasSafeCommandLinks(fullApCmd, out _))
                                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                        }
                    }
                }
            }
            if (ap.Config.Count > 0)
            {
                var items = ap.Config.Select(c => c.Value != null ? $"{c.Key}={c.Value}" : $"{c.Key} ({L.T("값 숨김")})");
                if (OneLine(string.Join(", ", items)).Length > max)
                    return L.F("auth-provider 설정이 너무 길어 확인 창에 다 보일 수 없습니다 ({0}자 초과). 읽지 않습니다.", max);
            }
        }
        return null;
    }

    /// <summary>
    /// exec · auth-provider 확인 창은 context 를 최대 이만큼만 보인다 — 넘으면 일부를 숨기지 않고 가져오기를 거부한다 (TooManyAuthConfirm)
    /// </summary>
    public const int MaxAuthConfirmContexts = 10;

    /// <summary>exec · auth-provider 가 있는 context 가 확인 창에 다 보일 수 없을 만큼 많으면 거부 이유 (null 이면 괜찮음)</summary>
    public static string? TooManyAuthConfirm(int count) => count > MaxAuthConfirmContexts
        ? L.F("exec·auth-provider 인증이 있는 context 가 너무 많습니다 ({0}개 — 한 번에 {1}개까지 확인할 수 있습니다). 나눠서 가져오세요.", count, MaxAuthConfirmContexts)
        : null;

    /// <summary>
    /// 승인·확인 창에 붙일 auth-provider 한 줄: "context: auth-provider 이름 · 키=값 · 키 (값 숨김)". 토큰류 값은 숨긴다 (Kubeconfig.AuthProviderOf).
    /// 보이지 않는 문자는 드러내고 max 자에서 자른다
    /// </summary>
    public static string AuthProviderApprovalText(string context, Kubeconfig.AuthProviderInfo info, int max = 300)
    {
        static string OneLine(string v) => McpHelpers.VisibleControlChars(v).Replace("\n", "\\n").Replace("\t", "\\t");
        static string Clip(string v, int max) => v.Length > max ? v[..max] + " …" : v;
        var items = info.Config.Select(c => c.Value != null ? $"{c.Key}={c.Value}" : $"{c.Key} ({L.T("값 숨김")})");
        var line = OneLine(context) + ": auth-provider " + OneLine(info.Name);
        if (info.Config.Count > 0) line += "\n    config: " + Clip(OneLine(string.Join(", ", items)), max);
        return line;
    }

    /// <summary>
    /// 가져오기 확인 문구의 context 한 항목 — exec 명령(인자 · 환경 변수 이름)과 auth-provider 설정을 같은 형식으로 (UI 확인 창 · MCP 승인 창 공용).
    /// 둘 다 없으면 빈 문자열
    /// </summary>
    public static string AuthConfirmText(KubeconfigDoc doc, string context, string? execCommand, string? authProvider)
    {
        var parts = new List<string>();
        if (execCommand != null)
        {
            var e = ExecFull(doc, context);
            parts.Add(ExecApprovalText(context, execCommand, e.Args, e.Env.Select(x => x.Name).ToList(), envValues: e.Env.Select(x => x.Value).ToList()));
        }
        if (authProvider != null && Kubeconfig.AuthProviderOf(doc, context) is { } info) parts.Add(AuthProviderApprovalText(context, info));
        return string.Join("\n", parts);
    }

    /// <summary>확인 문구 머리글: exec 가 있으면 exec 경고, auth-provider 가 있으면 그 경고 (둘 다면 두 줄). 없으면 빈 문자열</summary>
    public static string AuthConfirmHeader(bool anyExec, bool anyAuthProvider)
    {
        var lines = new List<string>();
        if (anyExec) lines.Add(L.T("⚠ exec 인증 명령이 있습니다. 이 클러스터에 kubectl 을 실행할 때마다 이 PC 에서 그 명령이 실행되니 아는 명령인지 확인하세요."));
        if (anyAuthProvider) lines.Add(L.T("⚠ auth-provider 인증 설정이 있습니다. 이 클러스터에 kubectl 을 실행할 때 그 설정의 명령(cmd-path 등)이 이 PC 에서 실행될 수 있으니 아는 설정인지 확인하세요."));
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 미리보기 표 — context 이름 · API 서버 · 인증 방식 · 네임스페이스 · 상태만 (토큰 · 인증서 · 키 · exec 인자는 넣지 않는다)
    /// </summary>
    public static string FormatPreview(string sourceLabel, IReadOnlyList<KubeconfigImport.ContextInfo> infos,
        IReadOnlyCollection<KubeconfigImport.ContextInfo> selected, IReadOnlyDictionary<string, int> fileCounts, int maxRows = 100,
        IReadOnlyDictionary<string, List<string>>? transportRisks = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"출처: {McpHelpers.VisibleControlChars(sourceLabel)}");
        sb.AppendLine($"context {infos.Count}개 (이미 있음 {infos.Count(i => i.AlreadyImported)}개) — 가져올 대상 {selected.Count(i => !i.AlreadyImported)}개");
        sb.AppendLine("상태 | context | API 서버 | 인증 | 네임스페이스 | 인증 파일");
        foreach (var i in infos.Take(maxRows))
        {
            var state = i.AlreadyImported ? "이미 있음" : selected.Contains(i) ? "가져옴" : "선택 안 함";
            var c = i.Context;
            var riskText = transportRisks != null && transportRisks.TryGetValue(c.Name, out var risks) && risks.Count > 0
                ? " | ⚠ " + string.Join(", ", risks.Select(McpHelpers.VisibleControlChars))
                : "";
            sb.AppendLine($"{state} | {McpHelpers.VisibleControlChars(c.Name)} | {McpHelpers.VisibleControlChars(c.Server ?? "-")} | {AuthText(i)} | " +
                          $"{(K8sCluster.ImportedNamespace(c.Namespace) is { Length: > 0 } ns ? ns : "default")} | {fileCounts.GetValueOrDefault(c.Name)}개{riskText}");
        }
        if (infos.Count > maxRows) sb.AppendLine($"… 외 {infos.Count - maxRows}개");
        return sb.ToString().TrimEnd();
    }
}
