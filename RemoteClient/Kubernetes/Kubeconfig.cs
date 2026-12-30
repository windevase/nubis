using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nubis;

/// <summary>kubeconfig 의 context 하나 (가져오기 대화상자 목록용)</summary>
public sealed record KubeContext(string Name, string Cluster, string User, string? Namespace, string? Server);

/// <summary>한 번 읽은 kubeconfig (같은 내용을 context 마다 다시 읽지 않게). 읽기 전용으로만 쓴다</summary>
public sealed class KubeconfigDoc
{
    internal KubeconfigDoc(YamlMappingNode root) => Root = root;
    internal YamlMappingNode Root { get; }
}

/// <summary>
/// kubeconfig 읽기·자르기·만들기 (화면 무관, KubeconfigTests).
/// YAML 은 YamlDotNet 표현 모델(YamlStream)로만 읽는다 — 타입 인스턴스화 없음.
/// 클러스터마다 인증을 따로 두려고, 여러 context 가 든 파일에서 context 하나(cluster + user + context)만 담은
/// 독립 kubeconfig 를 만든다. 파일 경로로 가리킨 인증서·토큰은 내용으로 넣어(인라인) 원본 파일이 없어도 쓰이게 한다.
/// 새로 만드는 문자열 값은 큰따옴표로 쓴다 — plain 으로 쓰면 "123"·"true"·"1.29" 같은 이름이 숫자·bool 로 읽혀 kubectl 이 거부한다.
/// </summary>
public static partial class Kubeconfig
{
    /// <summary>받아들이는 최대 크기 (붙여넣기·파일). kubeconfig 는 보통 수십 KB</summary>
    public const int MaxChars = 1 << 20;

    /// <summary>파일 경로를 담는 키 (여러 파일 병합 때 각 파일 폴더 기준 절대 경로로 바꾼다)</summary>
    private static readonly string[] ClusterPathKeys = { "certificate-authority" };
    private static readonly string[] UserPathKeys = { "client-certificate", "client-key", "tokenFile" };

    private static YamlMappingNode LoadRoot(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) throw new FormatException(L.T("kubeconfig 내용이 비어 있습니다."));
        if (yaml.Length > MaxChars) throw new FormatException(L.T("kubeconfig 가 너무 큽니다 (1MB 이하)."));
        YamlGuard.Check(yaml);
        var stream = new YamlStream();
        try { stream.Load(new StringReader(yaml)); }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException or ArgumentException)   // InvalidOperationException: YamlDotNet 자체 깊이 한도 · ArgumentException: `!![` 같은 잘못된 전역 태그
        { throw new FormatException(L.F("kubeconfig 를 읽지 못했습니다: {0}", ex.Message)); }
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new FormatException(L.T("kubeconfig 형식이 아닙니다."));
        ValidateKeys(root);
        return root;
    }

    /// <summary>
    /// 키 조회·검사·읽기가 같은 키를 보게 하려고 검사한다 — kubectl(Go YAML)은 태그가 붙은 키(!!str tokenFile) · 병합 키(&lt;&lt;) ·
    /// 스칼라가 아닌 키를 풀어 읽는데 우리 조회는 스칼라 값만 보면 서로 다른 키를 보게 되어 검사를 비껴갈 수 있다.
    /// 최상위와 clusters/users/contexts 항목 맵은 키만, 복사·사용되는 cluster/user/context 본문은 그 안(exec · exec.env 각 항목 ·
    /// exec.args · auth-provider · auth-provider.config 포함)을 재귀로 훑어 키와 값 모두 거부한다 (명시 태그 !!binary · !!str 등은 값에도 거부 —
    /// 우리가 본 값과 kubectl 이 푼 값이 달라진다). 따옴표 스칼라(태그 없음)는 허용 (JSON kubeconfig).
    /// 별칭으로 공유된 노드는 한 번만 본다 (별칭 겹침으로 훑는 시간이 폭증하지 않게)
    /// </summary>
    private static void ValidateKeys(YamlMappingNode root)
    {
        CheckMap(root, "kubeconfig");
        var seen = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);   // YamlNode 의 Equals 는 값 비교(재귀 해시)라 쓰지 않는다
        foreach (var (listKey, bodyKey) in new[] { ("clusters", "cluster"), ("users", "user"), ("contexts", "context") })
        {
            if (Get(root, listKey) is not YamlSequenceNode seq) continue;
            for (var i = 0; i < seq.Children.Count; i++)
            {
                if (seq.Children[i] is not YamlMappingNode item) continue;
                var at = $"{listKey}[{i}]";
                CheckMap(item, at);
                if (Get(item, bodyKey) is { } body) CheckBody(body, $"{at}.{bodyKey}", seen);
            }
        }
    }

    private static void CheckMap(YamlMappingNode m, string where)
    {
        foreach (var k in m.Children.Keys)
            if (k is not YamlScalarNode { Tag.IsEmpty: true } s || s.Value == "<<")
                throw new FormatException(L.F("kubeconfig 의 {0} 에 태그가 붙은 키 · 병합 키(<<) · 스칼라가 아닌 키가 있어 읽지 않습니다.", where));
    }

    /// <summary>본문 노드 전체 검사: 명시 태그가 붙은 노드(키·값·컬렉션) · 병합 키 · 스칼라가 아닌 키가 있으면 FormatException</summary>
    private static void CheckBody(YamlNode node, string where, HashSet<YamlNode> seen)
    {
        if (!seen.Add(node)) return;
        if (!node.Tag.IsEmpty) throw BodyRejected(where);
        switch (node)
        {
            case YamlMappingNode m:
                foreach (var (k, v) in m.Children)
                {
                    if (k is not YamlScalarNode { Tag.IsEmpty: true } ks || ks.Value == "<<") throw BodyRejected(where);
                    CheckBody(v, where, seen);
                }
                break;
            case YamlSequenceNode s:
                foreach (var c in s.Children) CheckBody(c, where, seen);
                break;
        }
    }

    private static FormatException BodyRejected(string where) =>
        new(L.F("kubeconfig 의 {0} 에 명시 태그(!!binary · !!str 등)가 붙은 키·값, 병합 키(<<), 스칼라가 아닌 키가 있어 읽지 않습니다.", where));

    /// <summary>한 번 읽어 두고 여러 번 쓴다 (가져오기 대화상자). 읽지 못하면 FormatException</summary>
    public static KubeconfigDoc Load(string yaml) => new(LoadRoot(yaml));

    /// <summary>큰따옴표 문자열 스칼라 (값이 숫자·bool 처럼 보여도 문자열로 읽히게)</summary>
    private static YamlScalarNode Q(string value) => new(value) { Style = ScalarStyle.DoubleQuoted };

    /// <summary>
    /// 키 조회 — 스칼라 키의 값(Value)으로만 비교한다 (태그는 비교하지 않음: LoadRoot 가 태그·병합·비스칼라 키를 거부하므로 같은 키를 본다).
    /// 검사(ReferencedFiles · ContextAuth)와 읽기(CopyInlined · Extract)가 모두 이 함수로 같은 키를 보게 한다
    /// </summary>
    internal static YamlNode? Get(YamlMappingNode m, string key)
    {
        foreach (var (k, v) in m.Children)
            if (k is YamlScalarNode s && s.Value == key) return v;
        return null;
    }

    /// <summary>YAML plain null/~ 스칼라인지 (따옴표 "null" / "~" 는 false)</summary>
    internal static bool IsPlainYamlNull(YamlScalarNode s) =>
        s.Style is ScalarStyle.Plain or ScalarStyle.Any && s.Value is "null" or "~" or "NULL" or "Null";

    /// <summary>값이 비어 있지 않은 스칼라인지 (YAML plain null/~ 포함 시 false)</summary>
    internal static bool HasScalarValue(YamlMappingNode m, string key) =>
        Get(m, key) is YamlScalarNode { Value.Length: > 0 } s && !IsPlainYamlNull(s);

    /// <summary>파일 참조 키를 읽어야 하는지 — 파일 값이 있어야 하고, tokenFile 은 항상 우선이며 나머지는 data 키 값이 비어 있을 때만</summary>
    internal static bool ShouldReadFileKey(YamlMappingNode m, string fileKey, string dataKey) =>
        HasScalarValue(m, fileKey) && (fileKey == "tokenFile" || !HasScalarValue(m, dataKey));

    private static string? Str(YamlMappingNode m, string key) =>
        Get(m, key) is YamlScalarNode s && !IsPlainYamlNull(s) ? s.Value : null;

    private static YamlMappingNode? Map(YamlMappingNode m, string key) => Get(m, key) as YamlMappingNode;

    private static IEnumerable<YamlMappingNode> Items(YamlMappingNode root, string key) =>
        Get(root, key) is YamlSequenceNode seq ? seq.Children.OfType<YamlMappingNode>() : Enumerable.Empty<YamlMappingNode>();

    private static YamlMappingNode? Named(YamlMappingNode root, string key, string name) =>
        Items(root, key).FirstOrDefault(i => Str(i, "name") == name);

    /// <summary>context 목록 (이름 순서는 파일 순서)</summary>
    public static List<KubeContext> ReadContexts(string yaml) => ReadContexts(Load(yaml));

    public static List<KubeContext> ReadContexts(KubeconfigDoc doc)
    {
        var root = doc.Root;
        var list = new List<KubeContext>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items(root, "contexts"))
        {
            var name = Str(item, "name");
            if (string.IsNullOrEmpty(name) || !seen.Add(name)) continue;
            var ctx = Map(item, "context");
            if (ctx == null) continue;
            var cluster = Str(ctx, "cluster") ?? "";
            var server = Named(root, "clusters", cluster) is { } c && Map(c, "cluster") is { } cm ? Str(cm, "server") : null;
            list.Add(new KubeContext(name, cluster, Str(ctx, "user") ?? "", Str(ctx, "namespace"), server));
        }
        return list;
    }

    /// <summary>current-context (없으면 null)</summary>
    public static string? CurrentContext(string yaml) => CurrentContext(Load(yaml));

    public static string? CurrentContext(KubeconfigDoc doc) => Str(doc.Root, "current-context") is { Length: > 0 } c ? c : null;

    /// <summary>
    /// context 하나만 담은 독립 kubeconfig. baseDir 은 원본 파일이 있던 폴더 (상대 경로 인증서 파일을 찾는 기준, 붙여넣기면 null).
    /// 인증서·키·토큰 파일은 *-data / token 으로 넣는다. 읽지 못하면 FormatException (화면에 보이는 문구)
    /// </summary>
    public static string Extract(string yaml, string context, string? baseDir, IReadOnlyCollection<string>? allowedDirs = null) => Extract(Load(yaml), context, baseDir, allowedDirs);

    public static string Extract(KubeconfigDoc d, string context, string? baseDir, IReadOnlyCollection<string>? allowedDirs = null)
    {
        var root = d.Root;
        var ctxItem = Named(root, "contexts", context) ?? throw new FormatException(L.F("context '{0}' 이(가) 없습니다.", context));
        var ctx = Map(ctxItem, "context") ?? throw new FormatException(L.F("context '{0}' 의 내용이 없습니다.", context));
        var clusterName = Str(ctx, "cluster") ?? "";
        var userName = Str(ctx, "user") ?? "";
        var clusterItem = Named(root, "clusters", clusterName) ?? throw new FormatException(L.F("cluster '{0}' 이(가) 없습니다.", clusterName));
        var userItem = Named(root, "users", userName);

        var cluster = CopyInlined(Map(clusterItem, "cluster") ?? new YamlMappingNode(), baseDir, allowedDirs,
            ("certificate-authority", "certificate-authority-data", true));
        var newCluster = new YamlMappingNode { { "name", Q(clusterName) }, { "cluster", cluster } };

        var doc = new YamlMappingNode
        {
            { "apiVersion", "v1" },
            { "kind", "Config" },
            { "clusters", new YamlSequenceNode(newCluster) },
        };
        if (userItem != null)
        {
            var user = CopyInlined(Map(userItem, "user") ?? new YamlMappingNode(), baseDir, allowedDirs,
                ("client-certificate", "client-certificate-data", true),
                ("client-key", "client-key-data", true),
                ("tokenFile", "token", false));
            ResolveExecCommand(user, baseDir, required: true);
            InlineAuthProviderCa(user, baseDir, allowedDirs);
            doc.Add("users", new YamlSequenceNode(new YamlMappingNode { { "name", Q(userName) }, { "user", user } }));
        }
        doc.Add("contexts", new YamlSequenceNode(new YamlMappingNode { { "name", Q(context) }, { "context", CopyContext(ctx) } }));
        doc.Add("current-context", Q(context));
        var text = Save(doc);
        VerifyExtracted(d, text, context, baseDir);
        return text;
    }

    /// <summary>
    /// 추출본을 다시 읽어 화면에 보인 값(인증 방식 · exec 명령 · server)이 원본과 같은지 확인한다 — 저장 과정(앵커 · 별칭 등)에서
    /// 의미가 바뀌어 사용자가 확인한 것과 다른 명령이 저장되는 일을 막는 마지막 방어선. 다르면 FormatException
    /// </summary>
    private static void VerifyExtracted(KubeconfigDoc original, string extracted, string context, string? baseDir)
    {
        var copy = Load(extracted);
        var before = ContextAuth(original, context, baseDir);
        var after = ContextAuth(copy, context, null);
        var serverBefore = ReadContexts(original).FirstOrDefault(c => c.Name == context)?.Server;
        var serverAfter = ReadContexts(copy).FirstOrDefault(c => c.Name == context)?.Server;
        if (before != after || serverBefore != serverAfter)
            throw new FormatException(L.F("context '{0}' 을(를) 가져오는 중 내용이 달라져 중단했습니다 (같은 앵커 이름 등 YAML 구조 문제).", context));
    }

    /// <summary>
    /// 클라우드 클러스터용 kubeconfig: 인증은 exec 플러그인(aws eks get-token, gke-gcloud-auth-plugin, kubelogin, oci)이
    /// 그때그때 토큰을 받는다 — 비밀값은 들어가지 않는다
    /// </summary>
    public static string BuildExec(string name, string server, string? caData, string command, IEnumerable<string> args,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var cluster = new YamlMappingNode { { "server", Q(server) } };
        if (!string.IsNullOrEmpty(caData)) cluster.Add("certificate-authority-data", Q(caData));
        var exec = new YamlMappingNode
        {
            { "apiVersion", "client.authentication.k8s.io/v1beta1" },
            { "command", Q(command) },
            { "args", new YamlSequenceNode(args.Select(a => (YamlNode)Q(a))) },
            { "interactiveMode", "Never" },
            // bool 값 — plain 으로 써야 bool 로 읽힌다
            { "provideClusterInfo", new YamlScalarNode("false") { Style = ScalarStyle.Plain } },
        };
        if (env is { Count: > 0 })
            exec.Add("env", new YamlSequenceNode(env.Select(kv => (YamlNode)new YamlMappingNode { { "name", Q(kv.Key) }, { "value", Q(kv.Value) } })));
        var doc = new YamlMappingNode
        {
            { "apiVersion", "v1" },
            { "kind", "Config" },
            { "clusters", new YamlSequenceNode(new YamlMappingNode { { "name", Q(name) }, { "cluster", cluster } }) },
            { "users", new YamlSequenceNode(new YamlMappingNode { { "name", Q(name) }, { "user", new YamlMappingNode { { "exec", exec } } } }) },
            { "contexts", new YamlSequenceNode(new YamlMappingNode { { "name", Q(name) }, { "context", new YamlMappingNode { { "cluster", Q(name) }, { "user", Q(name) } } } }) },
            { "current-context", Q(name) },
        };
        return Save(doc);
    }

    private static bool IsYamlTruthy(string value) =>
        value.Trim().ToLowerInvariant() is "true" or "yes" or "y" or "on";

    /// <summary>
    /// 원격 클라우드 kubeconfig 의 server 가 절대 https:// URI 인지 확인한다.
    /// </summary>
    internal static bool IsHttpsServerUrl(string? server) =>
        !string.IsNullOrWhiteSpace(server)
        && Uri.TryCreate(server.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && uri.Host.Length > 0
        && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>
    /// cluster 본문 맵에 전송 보안/라우팅 위험 옵션(proxy-url · insecure-skip-tls-verify: true · tls-server-name)이 있는지 돌려준다.
    /// </summary>
    internal static List<string> ClusterMapTransportRisks(YamlMappingNode cm)
    {
        var risks = new List<string>();
        if (Str(cm, "proxy-url") is { Length: > 0 } proxy)
            risks.Add($"proxy-url={proxy}");
        if (Str(cm, "insecure-skip-tls-verify") is { } insec && IsYamlTruthy(insec))
            risks.Add("insecure-skip-tls-verify=true");
        if (Str(cm, "tls-server-name") is { Length: > 0 } sni)
            risks.Add($"tls-server-name={sni}");
        return risks;
    }

    /// <summary>
    /// context 의 클러스터 항목에 전송 보안/라우팅 위험 옵션(proxy-url · insecure-skip-tls-verify: true · tls-server-name)이 있는지 돌려준다.
    /// </summary>
    public static List<string> ClusterTransportRisks(KubeconfigDoc doc, string context)
    {
        var root = doc.Root;
        var clusterName = Named(root, "contexts", context) is { } ci && Map(ci, "context") is { } ctx ? Str(ctx, "cluster") ?? "" : "";
        if (Named(root, "clusters", clusterName) is not { } cl || Map(cl, "cluster") is not { } cm) return new List<string>();
        return ClusterMapTransportRisks(cm);
    }

    /// <summary>context 의 namespace 값만 가볍게 읽는다 (없으면 null)</summary>
    public static string? ContextNamespace(string yaml, string context)
    {
        try
        {
            var doc = Load(yaml);
            var ctx = Named(doc.Root, "contexts", context) is { } ci ? Map(ci, "context")
                : Items(doc.Root, "contexts").Select(i => Map(i, "context")).FirstOrDefault(m => m != null);
            return ctx != null && Str(ctx, "namespace") is { Length: > 0 } ns ? ns : null;
        }
        catch { return null; }
    }

    /// <summary>context 의 기본 네임스페이스를 바꾼 사본 (클러스터의 "기본 네임스페이스" 설정을 kubectl 에 반영)</summary>
    public static string WithNamespace(string yaml, string context, string ns)
    {
        ns = (ns ?? "").Trim();
        if (!K8sCluster.IsValidNamespace(ns))
            throw new FormatException(L.T("네임스페이스는 소문자·숫자·하이픈(-)만 쓸 수 있습니다."));
        var root = LoadRoot(yaml);
        var item = Named(root, "contexts", context) ?? Items(root, "contexts").FirstOrDefault()
                   ?? throw new FormatException(L.F("context '{0}' 이(가) 없습니다.", context));
        var ctx = Map(item, "context");
        if (ctx == null) { ctx = new YamlMappingNode(); item.Children[new YamlScalarNode("context")] = ctx; }
        ctx.Children[new YamlScalarNode("namespace")] = Q(ns);
        return Save(root);
    }

    /// <summary>
    /// 인증 방식 (카드 배지·필요한 플러그인 확인). 독립 kubeconfig(사용자 하나)를 가정 — 첫 사용자를 본다
    /// </summary>
    public static K8sAuthKind DetectAuth(string yaml) => AuthOfUser(FirstUser(LoadRoot(yaml)));

    /// <summary>exec 플러그인 명령 (없으면 null) — PC 에 그 명령이 있는지 확인할 때</summary>
    public static string? ExecCommand(string yaml) => FirstUser(LoadRoot(yaml)) is { } user && Map(user, "exec") is { } exec ? Str(exec, "command") : null;

    /// <summary>
    /// 여러 context 가 든 원본에서 context 의 인증 방식과 exec 명령 (인증서 파일은 읽지 않는다 — 목록 배지용).
    /// 구분자가 든 상대 경로 명령은 baseDir 기준 절대 경로로 (붙여넣기면 그대로)
    /// </summary>
    public static (K8sAuthKind Kind, string? Command) ContextAuth(KubeconfigDoc doc, string context, string? baseDir)
    {
        baseDir = string.IsNullOrWhiteSpace(baseDir) ? null : baseDir;
        var root = doc.Root;
        var userName = Named(root, "contexts", context) is { } ci && Map(ci, "context") is { } ctx ? Str(ctx, "user") ?? "" : "";
        var user = Named(root, "users", userName) is { } ui ? Map(ui, "user") : null;
        var kind = AuthOfUser(user);
        var cmd = user != null && Map(user, "exec") is { } exec ? Str(exec, "command") : null;
        if (cmd != null && baseDir != null && cmd == cmd.Trim() && !cmd.Contains('"') && !cmd.Contains('\'') && IsRelativeWithSeparator(cmd))
        {
            try { cmd = Path.GetFullPath(Path.Combine(baseDir, cmd.Trim())); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return (kind, cmd);
    }

    /// <summary>auth-provider 설정 한 줄 (Value 가 null 이면 값 숨김)</summary>
    public sealed record AuthProviderInfo(string Name, IReadOnlyList<(string Key, string? Value)> Config);

    /// <summary>값을 보여 줘도 되는 auth-provider 설정 키 — 실행할 명령·서버·식별 정보뿐. 그 밖의 키(토큰·시크릿·refresh-token 등)는 값을 숨긴다</summary>
    private static readonly HashSet<string> AuthProviderVisibleKeys = new(StringComparer.Ordinal)
    {
        "cmd-path", "cmd-args", "token-key", "expiry-key", "idp-issuer-url", "client-id", "idp-certificate-authority",
        "scopes", "tenant-id", "apiserver-id", "environment", "config-mode",
    };

    /// <summary>
    /// context 의 사용자에 auth-provider 가 있으면 그 이름·설정 키 (없으면 null). 이 설정(예: gcp 의 cmd-path)은 kubectl 이 실행할 수 있으므로
    /// exec 와 같이 가져오기 전에 확인받는다. 토큰류 값은 AuthProviderVisibleKeys 밖이면 숨긴다
    /// </summary>
    public static AuthProviderInfo? AuthProviderOf(KubeconfigDoc doc, string context)
    {
        var root = doc.Root;
        var userName = Named(root, "contexts", context) is { } ci && Map(ci, "context") is { } ctx ? Str(ctx, "user") ?? "" : "";
        if (Named(root, "users", userName) is not { } ui || Map(ui, "user") is not { } user || Map(user, "auth-provider") is not { } ap) return null;
        var config = new List<(string, string?)>();
        if (Map(ap, "config") is { } cfg)
            foreach (var (k, v) in cfg.Children)
            {
                if (k is not YamlScalarNode { Value: { } key }) continue;
                if (v is YamlScalarNode vs && IsPlainYamlNull(vs)) continue;
                config.Add((key, AuthProviderVisibleKeys.Contains(key) && v is YamlScalarNode { Value: { } val } ? val : null));
            }
        return new AuthProviderInfo(Str(ap, "name") is { Length: > 0 } n ? n : "?", config);
    }

    // ----- KUBECONFIG 여러 파일 -----

    /// <summary>
    /// KUBECONFIG 값(; 구분)의 파일 목록. 빈 항목·겹친 경로는 뺀다. 남는 게 없으면 기본 파일(~/.kube/config) 하나
    /// </summary>
    public static List<string> EnvPaths(string? env, string defaultPath)
    {
        var list = (env ?? "").Split(';')
            .Select(p => p.Trim().Trim('"').Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0) list.Add(defaultPath);
        return list;
    }

    /// <summary>
    /// 여러 kubeconfig 를 kubectl 규칙으로 합친다: 같은 이름의 cluster·user·context 는 먼저 나온 파일 것이 이기고,
    /// current-context 도 처음 정해진 값. 파일마다 상대 경로(인증서·exec 명령)는 그 파일 폴더 기준 절대 경로로 바꿔 둔다 —
    /// 그래서 결과는 기준 폴더 없이(baseDir = null) 쓸 수 있다. 빈 내용은 건너뛰고, 읽지 못하면 FormatException
    /// </summary>
    public static string Merge(IEnumerable<(string Yaml, string? BaseDir)> files)
    {
        var lists = new Dictionary<string, (List<YamlNode> Items, HashSet<string> Seen)>
        {
            ["clusters"] = (new(), new(StringComparer.Ordinal)),
            ["users"] = (new(), new(StringComparer.Ordinal)),
            ["contexts"] = (new(), new(StringComparer.Ordinal)),
        };
        string? current = null;
        foreach (var (yaml, baseDir) in files)
        {
            if (string.IsNullOrWhiteSpace(yaml)) continue;
            var root = LoadRoot(yaml);
            current ??= Str(root, "current-context") is { Length: > 0 } cc ? cc : null;
            foreach (var (key, (items, seen)) in lists)
                foreach (var item in Items(root, key))
                {
                    if (Str(item, "name") is not { Length: > 0 } name || !seen.Add(name)) continue;
                    items.Add(key switch
                    {
                        "clusters" => WithResolvedPaths(item, "cluster", ClusterPathKeys, baseDir, exec: false),
                        "users" => WithResolvedPaths(item, "user", UserPathKeys, baseDir, exec: true),
                        _ => item,
                    });
                }
        }
        var doc = new YamlMappingNode
        {
            { "apiVersion", "v1" },
            { "kind", "Config" },
            { "clusters", new YamlSequenceNode(lists["clusters"].Items) },
            { "users", new YamlSequenceNode(lists["users"].Items) },
            { "contexts", new YamlSequenceNode(lists["contexts"].Items) },
        };
        if (current != null) doc.Add("current-context", Q(current));
        return Save(doc);
    }

    /// <summary>item(name + body) 의 사본 — body 안 파일 경로 키를 baseDir 기준 절대 경로로</summary>
    private static YamlMappingNode WithResolvedPaths(YamlMappingNode item, string bodyKey, string[] pathKeys, string? baseDir, bool exec)
    {
        baseDir = string.IsNullOrWhiteSpace(baseDir) ? null : baseDir;
        if (baseDir == null || Map(item, bodyKey) is not { } body) return item;
        var newBody = CopyMap(body);
        foreach (var k in pathKeys)
            if (Str(body, k) is { Length: > 0 } p && ResolvePath(p, baseDir) is { } abs)
                newBody.Children[new YamlScalarNode(k)] = Q(abs);
        if (exec)
        {
            ResolveExecCommand(newBody, baseDir, required: false);
            // auth-provider(oidc)의 CA 파일 경로도 이 파일 폴더 기준으로 (합친 뒤에는 기준 폴더가 없다)
            if (Map(newBody, "auth-provider") is { } ap && Map(ap, "config") is { } cfg &&
                Str(cfg, "idp-certificate-authority") is { Length: > 0 } idp && ResolvePath(idp, baseDir) is { } idpAbs)
            {
                var newCfg = CopyMap(cfg);
                newCfg.Children[new YamlScalarNode("idp-certificate-authority")] = Q(idpAbs);
                var newAp = CopyMap(ap);
                newAp.Children[new YamlScalarNode("config")] = newCfg;
                newBody.Children[new YamlScalarNode("auth-provider")] = newAp;
            }
        }
        var copy = CopyMap(item);
        copy.Children[new YamlScalarNode(bodyKey)] = newBody;
        return copy;
    }

    private static YamlMappingNode? FirstUser(YamlMappingNode root) =>
        Items(root, "users").Select(u => Map(u, "user")).FirstOrDefault(u => u != null);

    private static K8sAuthKind AuthOfUser(YamlMappingNode? user)
    {
        if (user == null) return K8sAuthKind.Kubeconfig;
        if (Map(user, "exec") is { } exec) return AuthFromCommand(Str(exec, "command"));
        if (Map(user, "auth-provider") != null) return K8sAuthKind.Exec;
        return K8sAuthKind.Kubeconfig;
    }

    internal static K8sAuthKind AuthFromCommand(string? command)
    {
        var name = Path.GetFileNameWithoutExtension(command ?? "").ToLowerInvariant();
        return name switch
        {
            "aws" or "aws-iam-authenticator" => K8sAuthKind.Aws,
            "gke-gcloud-auth-plugin" or "gcloud" => K8sAuthKind.Gcp,
            "kubelogin" => K8sAuthKind.Azure,
            "oci" => K8sAuthKind.Oci,
            _ => K8sAuthKind.Exec,
        };
    }

    // ----- 내부 -----

    private static YamlMappingNode CopyMap(YamlMappingNode m)
    {
        var copy = new YamlMappingNode();
        foreach (var (k, v) in m.Children) copy.Add(k, v);
        return copy;
    }

    /// <summary>context 맵 사본 — cluster·user 는 문자열이므로 plain 으로 적혀 있으면(예: cluster: 456) 큰따옴표로 바꾸고, namespace 는 RFC 1123 규칙에 맞을 때만 남긴다</summary>
    private static YamlMappingNode CopyContext(YamlMappingNode ctx)
    {
        var copy = new YamlMappingNode();
        foreach (var (k, v) in ctx.Children)
        {
            if (k is YamlScalarNode { Value: "namespace" })
            {
                if (v is YamlScalarNode { Value: { } ns } nsNode && !IsPlainYamlNull(nsNode) && K8sCluster.IsValidNamespace(ns.Trim()))
                    copy.Add(k, Q(ns.Trim()));
                continue;
            }
            if (v is YamlScalarNode vs && IsPlainYamlNull(vs)) continue;
            copy.Add(k, k is YamlScalarNode { Value: "cluster" or "user" } && v is YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any, Value: { } s }
                ? Q(s) : v);
        }
        return copy;
    }

    /// <summary>파일 경로 키(certificate-authority 등)를 내용 키(*-data)로 바꾼 사본</summary>
    private static YamlMappingNode CopyInlined(YamlMappingNode m, string? baseDir, IReadOnlyCollection<string>? allowedDirs, params (string FileKey, string DataKey, bool Base64)[] rules)
    {
        var copy = new YamlMappingNode();
        foreach (var (k, v) in m.Children)
        {
            var key = (k as YamlScalarNode)?.Value;
            if (rules.Any(r => r.DataKey == key && ShouldReadFileKey(m, r.FileKey, r.DataKey)))
                continue;
            var rule = rules.FirstOrDefault(r => r.FileKey == key);
            if (rule.FileKey == null) { copy.Add(k, v); continue; }
            // 같은 맵에 유효한 내용 키가 이미 있으면 그것이 우선 (tokenFile 은 kubectl 과 같이 항상 우선) — 파일 키는 버린다
            if (!ShouldReadFileKey(m, rule.FileKey, rule.DataKey)) continue;
            // 빈 값(certificate-authority: "")·스칼라가 아닌 값은 kubectl 처럼 없는 것으로 본다 (ReferencedFiles 와 같은 규칙)
            if (v is not YamlScalarNode { Value: { Length: > 0 } path }) continue;
            var bytes = ReadReferenced(path, baseDir, rule.FileKey, allowedDirs);
            copy.Children[new YamlScalarNode(rule.DataKey)] = Q(rule.Base64 ? Convert.ToBase64String(bytes) : System.Text.Encoding.UTF8.GetString(bytes).Trim().Trim('\uFEFF').Trim());
        }
        return copy;
    }

    /// <summary>
    /// exec.command 가 구분자가 든 상대 경로면 (kubectl 은 kubeconfig 파일 폴더 기준으로 찾는다) baseDir 기준 절대 경로로 바꾼다 —
    /// 독립 kubeconfig 는 임시 파일로 쓰이므로 상대 경로로 두면 엉뚱한 곳을 찾는다. user 맵을 직접 바꾼다 (exec 맵은 사본으로 교체).
    /// required 면 기준 폴더가 없을 때(붙여넣기) FormatException
    /// </summary>
    private static void ResolveExecCommand(YamlMappingNode user, string? baseDir, bool required)
    {
        baseDir = string.IsNullOrWhiteSpace(baseDir) ? null : baseDir;
        if (Map(user, "exec") is not { } exec || Str(exec, "command") is not { } cmd) return;
        if (cmd.Any(char.IsControl) || cmd != cmd.Trim() || cmd.Contains('"') || cmd.Contains('\''))
        {
            if (required) throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            return;
        }
        var t = cmd.Trim();
        if (required && McpK8sRules.IsUncDeviceOrFileUrl(t))
            throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
        if (IsRelativeWithSeparator(cmd))
        {
            if (baseDir == null)
            {
                if (required) throw new FormatException(L.F("붙여 넣은 kubeconfig 의 exec 명령이 상대 경로입니다: '{0}'. 파일로 가져오거나 절대 경로로 바꿔 주세요.", cmd));
                return;
            }
            string resolved;
            try { resolved = Path.GetFullPath(Path.Combine(baseDir, t)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (required) throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
                return;
            }
            if (required && McpK8sRules.IsUncDeviceOrFileUrl(resolved))
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            if (required && !Path.IsPathFullyQualified(resolved))
                throw new FormatException(L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요."));
            if (required && !Kubectl.HasSafeCommandLinks(resolved, out _))
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            var copy = CopyMap(exec);
            copy.Children[new YamlScalarNode("command")] = Q(resolved);
            user.Children[new YamlScalarNode("exec")] = copy;
            return;
        }
        if (required && IsPathLikeCommand(t))
        {
            if (!Path.IsPathFullyQualified(t))
                throw new FormatException(L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요."));
            if (t.EndsWith('.'))
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            string fullCmd;
            try { fullCmd = Path.GetFullPath(t); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            }
            if (!Kubectl.HasSafeCommandLinks(fullCmd, out _))
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
        }
    }

    /// <summary>"bin/plugin", ".\x.exe" 처럼 경로 구분자가 든 상대 경로인지 (그냥 "aws" 는 PATH 에서 찾는 명령)</summary>
    internal static bool IsRelativeWithSeparator(string cmd)
    {
        var t = cmd.Trim();
        return (t.Contains('/') || t.Contains('\\')) && !Path.IsPathRooted(t) && !t.StartsWith('~');
    }

    /// <summary>경로 문자(:, /, \)를 포함하거나 ~ 로 시작하는 명령인지 (맨 이름 "aws" 는 false)</summary>
    internal static bool IsPathLikeCommand(string cmd) =>
        cmd.StartsWith('~') || cmd.IndexOfAny(new[] { ':', '/', '\\' }) >= 0;

    /// <summary>
    /// ~ 를 홈 폴더로 풀고 상대 경로면 baseDir 기준으로. 상대 경로인데 baseDir 이 없으면 null.
    /// 환경 변수(%X% · $X)는 풀지 않는다 — kubectl 도 풀지 않고, 풀면 검사하는 경로와 실제 읽는 경로가 어긋날 수 있다 (표기가 있으면 KubeFileGuard 가 거부)
    /// </summary>
    internal static string? ResolvePath(string path, string? baseDir)
    {
        baseDir = string.IsNullOrWhiteSpace(baseDir) ? null : baseDir;
        var expanded = path;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (expanded == "~") expanded = home;
        else if (expanded.StartsWith("~/") || expanded.StartsWith("~\\")) expanded = Path.Combine(home, expanded[2..]);
        if (Path.IsPathRooted(expanded)) return expanded;
        return baseDir == null ? null : Path.Combine(baseDir, expanded);
    }

    private static byte[] ReadReferenced(string path, string? baseDir, string field, IReadOnlyCollection<string>? allowedDirs = null)
    {
        var expanded = ResolvePath(path, baseDir)
                       ?? throw new FormatException(L.F("붙여 넣은 kubeconfig 가 파일 '{0}' 을(를) 가리킵니다. 파일로 가져오거나 *-data 값으로 바꿔 주세요.", path));
        // 읽기 직전 마지막 방어선 — 가져오기 창·MCP 의 사전 검사와 같은 규칙 (민감 파일을 읽어 클러스터 인증으로 저장하지 않는다)
        if (KubeFileGuard.Blocked(path, expanded, AppPaths.DataDir, AppPaths.RootDir, field, baseDir, allowedDirs) is { } why)
            throw new FormatException(L.F("인증 파일 '{0}' 을(를) 읽지 않습니다: {1}", path, why));
        try
        {
            // 열린 핸들로 하드 링크 수를 확인한다 (하드 링크는 최종 경로로는 원본을 알아볼 수 없다) — 읽는 것도 같은 핸들
            using var fs = McpHelpers.OpenReadNoHardLinks(expanded);
            var final = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
            if (final == null)
                throw new FormatException(L.F("인증 파일 '{0}' 을(를) 읽지 않습니다: {1}", path, L.T("실제 경로를 확인할 수 없습니다.")));
            if (KubeFileGuard.Blocked(path, final, AppPaths.DataDir, AppPaths.RootDir, field, baseDir, allowedDirs) is { } postWhy)
                throw new FormatException(L.F("인증 파일 '{0}' 을(를) 읽지 않습니다: {1}", path, postWhy));
            if (fs.Length > MaxChars) throw new FormatException(L.F("인증 파일이 너무 큽니다: {0}", path));
            var buf = new byte[(int)fs.Length];
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return read == buf.Length ? buf : buf[..read];
        }
        catch (McpHelpers.HardLinkedFileException)
        {
            throw new FormatException(L.F("인증 파일 '{0}' 은(는) 하드 링크가 여러 개라 읽지 않습니다 (개인키 등 다른 파일과 같은 내용일 수 있음). 파일을 복사한 사본을 쓰세요.", path));
        }
        // ArgumentException·NotSupportedException: 경로에 쓸 수 없는 문자 등 — 호출하는 쪽(가져오기 창·MCP)이 FormatException 만 받아도 되게 바꾼다
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            throw new FormatException(L.F("kubeconfig 가 가리키는 파일을 읽지 못했습니다: {0} ({1})", path, ex.Message));
        }
    }

    /// <summary>
    /// auth-provider(oidc) 설정의 idp-certificate-authority 파일을 idp-certificate-authority-data(base64, kubectl oidc 가 지원)로 넣는다 —
    /// 독립 kubeconfig 는 임시 파일로 쓰여 상대 경로가 어긋나고, 가져오기 때 확인한 파일과 나중에 읽는 파일이 달라질 수 있어서다.
    /// 같은 맵에 -data 가 이미 있으면 그것이 우선이고 파일 키는 버린다 (CopyInlined 와 같은 규칙). user 맵을 직접 바꾼다
    /// </summary>
    private static void InlineAuthProviderCa(YamlMappingNode user, string? baseDir, IReadOnlyCollection<string>? allowedDirs = null)
    {
        if (Map(user, "auth-provider") is not { } ap || Map(ap, "config") is not { } cfg) return;
        if (Str(cfg, "cmd-path") is { } cmdPath)
        {
            if (cmdPath.Any(char.IsControl) || cmdPath != cmdPath.Trim() || cmdPath.Contains('"') || cmdPath.Contains('\''))
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            var t = cmdPath.Trim();
            if (McpK8sRules.IsUncDeviceOrFileUrl(t))
                throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            if (IsPathLikeCommand(t))
            {
                if (!Path.IsPathFullyQualified(t))
                    throw new FormatException(L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요."));
                if (t.EndsWith('.'))
                    throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
                string fullCmd;
                try { fullCmd = Path.GetFullPath(t); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
                }
                if (!Kubectl.HasSafeCommandLinks(fullCmd, out _))
                    throw new FormatException(L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다."));
            }
        }
        if (Get(cfg, "idp-certificate-authority") is not { } fileNode) return;
        var inlineIdpCa = ShouldReadFileKey(cfg, "idp-certificate-authority", "idp-certificate-authority-data");
        var newCfg = new YamlMappingNode();
        foreach (var (k, v) in cfg.Children)
        {
            var key = (k as YamlScalarNode)?.Value;
            if (key == "idp-certificate-authority-data" && inlineIdpCa) continue;
            if (key == "idp-certificate-authority")
            {
                if (!inlineIdpCa || fileNode is not YamlScalarNode { Value: { Length: > 0 } path }) continue;
                newCfg.Children[new YamlScalarNode("idp-certificate-authority-data")] = Q(Convert.ToBase64String(ReadReferenced(path, baseDir, "idp-certificate-authority", allowedDirs)));
            }
            else newCfg.Add(k, v);
        }
        var newAp = CopyMap(ap);
        newAp.Children[new YamlScalarNode("config")] = newCfg;
        user.Children[new YamlScalarNode("auth-provider")] = newAp;
    }

    /// <summary>
    /// 출력 문서의 앵커 이름을 유일하게 만든다. 저장(Emitter)은 앵커 이름만 보고 "이미 쓴 이름이면 별칭(*이름)" 으로 쓰므로, 서로 다른 노드가
    /// 같은 이름을 가지면(여러 파일을 합칠 때 파일마다 `&amp;a` 를 쓴 경우) 두 번째 노드가 첫 번째 노드의 별칭이 되어 내용이 바뀐다.
    /// 노드마다 한 번씩만(참조 기준) 보고, 이미 쓰인 이름과 겹치면 다른 이름으로 바꾼다 — 앵커를 지워 펼치지 않는다 (별칭을 겹쳐 쓴 입력이 지수로 커진다)
    /// </summary>
    private static void EnsureUniqueAnchors(YamlNode root)
    {
        var seen = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var renames = new List<YamlNode>();
        var stack = new Stack<YamlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node)) continue;
            if (!node.Anchor.IsEmpty && !used.Add(node.Anchor.Value)) renames.Add(node);
            switch (node)
            {
                case YamlMappingNode m:
                    foreach (var (k, v) in m.Children) { stack.Push(v); stack.Push(k); }
                    break;
                case YamlSequenceNode sq:
                    foreach (var c in sq.Children) stack.Push(c);
                    break;
            }
        }
        // 이미 있는 이름(used)과 새로 지은 이름이 모두 겹치지 않게
        foreach (var node in renames)
        {
            var baseName = node.Anchor.Value;
            string name;
            var n = 2;
            do name = baseName + "_" + n++; while (!used.Add(name));
            node.Anchor = new AnchorName(name);
        }
    }

    private static string Save(YamlMappingNode doc)
    {
        EnsureUniqueAnchors(doc);
        var sw = new StringWriter { NewLine = "\n" };
        new YamlStream(new YamlDocument(doc)).Save(sw, assignAnchors: false);
        var text = sw.ToString().TrimEnd();
        if (text.EndsWith("...")) text = text[..^3].TrimEnd();
        return text + "\n";
    }
}

/// <summary>
/// kubeconfig 가져오기 공용 (가져오기 창 · MCP import_k8s_clusters): 원본 읽기 · context 정보 · 클러스터 만들기.
/// 화면 개체는 건드리지 않는다 (백그라운드에서 불러도 된다)
/// </summary>
public static class KubeconfigImport
{
    /// <summary>읽은 원본. BaseDir 은 상대 경로(인증서·exec 명령)를 찾는 기준 폴더 (여러 파일을 합쳤으면 null — 경로는 이미 절대 경로). AllowedDirs 는 다중 KUBECONFIG 병합 시 원본 폴더들</summary>
    public sealed record Source(string Yaml, string? BaseDir, string? Error, IReadOnlyList<string>? AllowedDirs = null);

    /// <summary>context 한 줄의 정보 (토큰·인증서 값 없음)</summary>
    public sealed record ContextInfo(KubeContext Context, K8sAuthKind Auth, string? ExecCommand, bool AlreadyImported, bool DefaultSelected,
        string? AuthProvider = null)
    {
        /// <summary>가져오기 전에 사용자 확인이 필요한 인증인가 — exec 명령 또는 auth-provider (kubectl 을 실행할 때 이 PC 에서 명령이 돌 수 있다)</summary>
        public bool NeedsAuthConfirm => ExecCommand != null || AuthProvider != null;
    }

    public static string HomeConfig => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube", "config");

    public static string? EnvKubeconfig => Environment.GetEnvironmentVariable("KUBECONFIG");

    /// <summary>기본 원본: KUBECONFIG 의 파일들 (없으면 ~/.kube/config) — kubectl 과 같은 규칙</summary>
    public static List<string> DefaultPaths => Kubeconfig.EnvPaths(EnvKubeconfig, HomeConfig);

    /// <summary>파일을 읽는다. 성공하면 파일 폴더, 없으면 null(err null), 읽지 못하면 null + err</summary>
    public static string? ReadFile(string path, out string text, out string? err)
    {
        text = "";
        err = null;
        if (string.IsNullOrWhiteSpace(path) || McpHelpers.IsDevicePathPrefix(path.Trim()))
        {
            err = L.T("잘못된 경로입니다.");
            return null;
        }
        try
        {
            var full = Path.GetFullPath(path.Trim());
            if (!Path.IsPathFullyQualified(full) || McpHelpers.IsDevicePathPrefix(full))
            {
                err = L.T("잘못된 경로입니다.");
                return null;
            }
            if (!McpImport.IsUncLike(full)
                && (!McpHelpers.TryResolveLocalLinks(full, out _, out var rawTarget) || rawTarget != null))
            {
                err = L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
                return null;
            }
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            var final = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
            if (string.IsNullOrEmpty(final) || !Path.IsPathFullyQualified(final) || McpHelpers.IsDevicePathPrefix(final)
                || (!McpImport.IsUncLike(full) && McpImport.IsUncLike(final)))
            {
                err = L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
                return null;
            }
            if (!McpK8sRules.TryReadCappedStream(fs, out text, out err)) return null;
            var baseDir = !McpImport.IsUncLike(final) ? (Path.GetDirectoryName(final) ?? "") : "";
            return baseDir;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            err = $"{path}: {ex.Message}";
            return null;
        }
    }

    /// <summary>파일 하나를 읽는다 (없으면 오류)</summary>
    public static Source ReadPath(string path) =>
        ReadFile(path, out var text, out var err) is { } dir ? new(text, dir, null) : new("", null, err ?? L.F("파일이 없습니다: {0}", path));

    /// <summary>
    /// 기본 원본 읽기: 파일이 하나면 그 파일, 여럿이면 kubectl 규칙으로 합친다 (없는 파일은 kubectl 처럼 건너뛰고, 읽지 못한 파일이 있으면 오류)
    /// </summary>
    public static Source ReadDefault(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1) return ReadPath(paths[0]);
        var parts = new List<(string, string?)>();
        var dirs = new List<string>();
        foreach (var p in paths)
        {
            if (ReadFile(p, out var text, out var err) is not { } dir)
            {
                if (err == null) continue;
                return new("", null, err);
            }
            parts.Add((text, dir));
            if (dir.Length > 0 && !dirs.Contains(dir, StringComparer.OrdinalIgnoreCase)) dirs.Add(dir);
        }
        if (parts.Count == 0) return new("", null, L.T("KUBECONFIG 가 가리키는 파일이 하나도 없습니다."));
        try { return new(Kubeconfig.Merge(parts), null, null, dirs); }
        catch (FormatException ex) { return new("", null, ex.Message); }
    }

    /// <summary>
    /// context 목록과 각 정보. 같은 API 서버 + context 이름이 이미 있으면 AlreadyImported (다시 가져오지 않는다).
    /// DefaultSelected: 이미 있지 않고 current-context 이거나 등록된 클러스터가 하나도 없을 때 (가져오기 창의 처음 체크와 같다)
    /// </summary>
    public static List<ContextInfo> Describe(KubeconfigDoc doc, string? baseDir, IReadOnlyCollection<K8sCluster> existing)
    {
        var current = Kubeconfig.CurrentContext(doc);
        return Kubeconfig.ReadContexts(doc).Select(c =>
        {
            var dup = K8sSync.AlreadyImported(existing, c);
            var (kind, cmd) = Kubeconfig.ContextAuth(doc, c.Name, baseDir);
            return new ContextInfo(c, kind, cmd, dup, !dup && (c.Name == current || existing.Count == 0),
                Kubeconfig.AuthProviderOf(doc, c.Name)?.Name);
        }).ToList();
    }

    /// <summary>
    /// context 를 가져올 때 읽을 인증 파일(certificate-authority · client-certificate · client-key · tokenFile · idp-certificate-authority) 검사 —
    /// MCP import_k8s_clusters 와 같은 규칙 (KubeFileGuard: UNC·장치 경로 · 환경 변수 표기 · Nubis 데이터 폴더 · 개인키·클라우드 자격 파일 등).
    /// 악성 kubeconfig 가 tokenFile 로 개인키·자격 파일을 토큰으로 서버에 보내거나 UNC 로 자격 증명을 흘리지 못하게 한다.
    /// 붙여넣기(pasted)는 기준 폴더가 없고 눈으로 확인하기 어려우므로 파일 참조 자체를 거부한다. 문제 없으면 null, 있으면 화면에 보일 이유
    /// </summary>
    public static string? BlockedFile(KubeconfigDoc doc, string context, string? baseDir, bool pasted, IReadOnlyCollection<string>? allowedDirs = null)
    {
        var refs = Kubeconfig.FileReferences(doc, context, baseDir);
        if (refs.Count > 0)
        {
            if (pasted) return L.F("붙여 넣은 kubeconfig 가 파일 '{0}' 을(를) 가리킵니다. 파일로 가져오거나 *-data 값으로 바꿔 주세요.", refs[0].Path);
            foreach (var r in refs)
                if (KubeFileGuard.Blocked(r.RawPath, r.Path, AppPaths.DataDir, AppPaths.RootDir, r.Field, baseDir, allowedDirs) is { } why)
                    return L.F("인증 파일 '{0}' 을(를) 읽지 않습니다: {1}", r.Path, why);
        }
        // exec 환경 변수의 UNC·장치 경로·file:// · 확인 창에서 잘리는 긴 인자 — 가져오는 순간 보이지 않는 곳으로 접속하거나 확인 창이 일부만 보이게 하지 않는다
        if (McpK8sRules.ExecBlocked(doc, context, baseDir: baseDir) is { } execWhy) return execWhy;
        string? execCmd;
        try { execCmd = Kubeconfig.ContextAuth(doc, context, baseDir).Command; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
        }
        if (execCmd != null)
        {
            if (execCmd.Any(char.IsControl) || execCmd != execCmd.Trim() || (baseDir != null && Kubeconfig.IsRelativeWithSeparator(execCmd)))
                return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
            var t = execCmd.Trim();
            if (Kubeconfig.IsPathLikeCommand(t) && !Path.IsPathFullyQualified(t))
                return L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요.");
        }
        if (Kubeconfig.AuthProviderOf(doc, context) is { } ap)
        {
            foreach (var (key, val) in ap.Config)
            {
                if (key != "cmd-path" || val == null) continue;
                if (val.Any(char.IsControl) || val != val.Trim())
                    return L.T("exec 명령 경로를 해석할 수 없습니다. 읽지 않습니다.");
                var t = val.Trim();
                if (Kubeconfig.IsPathLikeCommand(t) && !Path.IsPathFullyQualified(t))
                    return L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요.");
            }
        }
        return null;
    }

    /// <summary>context 하나를 독립 kubeconfig 를 가진 클러스터로 (인증 파일을 읽어 넣는다). 읽지 못하면 FormatException</summary>
    public static K8sCluster ToCluster(KubeconfigDoc doc, KubeContext ctx, string? baseDir, string group, IReadOnlyCollection<string>? allowedDirs = null)
    {
        var one = Kubeconfig.Extract(doc, ctx.Name, baseDir, allowedDirs);
        return new K8sCluster
        {
            Name = ctx.Name,
            Group = group,
            Source = K8sSource.Imported,
            ContextName = ctx.Name,
            Endpoint = ctx.Server ?? "",
            // context 의 namespace 를 기본 네임스페이스로 (패널·카드·MCP 가 default 대신 이 값을 쓴다)
            DefaultNamespace = K8sCluster.ImportedNamespace(ctx.Namespace),
            AuthKind = Kubeconfig.DetectAuth(one),
            Kubeconfig = one,
        };
    }
}
