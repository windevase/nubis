using System;
using System.Collections.Generic;
using YamlDotNet.RepresentationModel;

namespace Nubis;

/// <summary>
/// kubeconfig 가 가리키는 로컬 파일 한 건. kubectl 은 이 파일을 읽어 클러스터 서버로 보낸다 (tokenFile 내용은 Bearer 토큰으로 그대로 전송).
/// RawPath 는 kubeconfig 에 적힌 원문, Path 는 ~ 를 풀고 상대 경로를 baseDir 기준으로 푼 경로 (풀 수 없으면 원문). Server 는 그 context 의 API 서버 주소
/// </summary>
public sealed record KubeFileRef(string Context, string Field, string RawPath, string Path, string? Server);

public static partial class Kubeconfig
{
    /// <summary>
    /// context 를 가져올 때(Extract) 읽게 될 인증 파일 참조 — certificate-authority · client-certificate · client-key · tokenFile ·
    /// auth-provider 의 idp-certificate-authority 중 같은 맵에 *-data / token 값이 없는 것 (Extract 와 같은 규칙, `*-data` 인라인 필드는 대상 아님).
    /// ~ 는 홈 폴더로, 상대 경로는 baseDir(kubeconfig 파일이 있는 폴더 — kubectl 과 같다) 기준으로 푼다. 파일은 읽지 않는다
    /// </summary>
    public static List<KubeFileRef> FileReferences(KubeconfigDoc doc, string context, string? baseDir)
    {
        var root = doc.Root;
        var list = new List<KubeFileRef>();
        if (Named(root, "contexts", context) is not { } ci || Map(ci, "context") is not { } ctx) return list;
        var clusterName = Str(ctx, "cluster") ?? "";
        var userName = Str(ctx, "user") ?? "";
        var clusterMap = Named(root, "clusters", clusterName) is { } c ? Map(c, "cluster") : null;
        var server = clusterMap != null && Str(clusterMap, "server") is { } rawServer ? KubeUrl.MaskUserInfo(rawServer) : null;   // 확인 창 · 감사 로그에 보이는 값

        void Collect(YamlMappingNode? m, string prefix, params (string FileKey, string DataKey)[] rules)
        {
            if (m == null) return;
            foreach (var (fileKey, dataKey) in rules)
            {
                if (HasData(m, dataKey)) continue;
                if (Get(m, fileKey) is not YamlScalarNode { Value: { Length: > 0 } p }) continue;
                list.Add(new KubeFileRef(context, prefix + fileKey, p, ResolvePath(p, baseDir) ?? p, server));
            }
        }
        Collect(clusterMap, "", ("certificate-authority", "certificate-authority-data"));
        var user = Named(root, "users", userName) is { } u ? Map(u, "user") : null;
        Collect(user, "", ("client-certificate", "client-certificate-data"), ("client-key", "client-key-data"), ("tokenFile", "token"));
        // auth-provider(oidc)의 CA 파일도 같은 검사 대상 — kubectl 이 읽는다
        Collect(user != null && Map(user, "auth-provider") is { } ap ? Map(ap, "config") : null, "auth-provider.config.",
            ("idp-certificate-authority", "idp-certificate-authority-data"));
        return list;
    }

    /// <summary>FileReferences 의 경로만 (MCP 미리보기 개수 · 기존 호출용)</summary>
    public static List<string> ReferencedFiles(KubeconfigDoc doc, string context, string? baseDir)
    {
        var list = new List<string>();
        foreach (var r in FileReferences(doc, context, baseDir)) list.Add(r.Path);
        return list;
    }
}
