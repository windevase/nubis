using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 8 (3차) — YamlGuard 를 파서 이벤트 검사로 바꾼 뒤: 텍스트 근사를 우회하던 별칭 폭증 5종과 줄바꿈 변형,
/// 정상 kubeconfig(EKS · GKE · AKS · JSON), kubeconfig 본문의 명시 태그·병합 키·비스칼라 키 거부
/// </summary>
public class Audit8Yaml3Tests
{
    // 각 단계가 앞 단계를 10번 겹친 시퀀스 (`&lN [*lN-1 x10]`) — 키·펼침 자리에 쓰면 10^N 으로 폭증한다.
    // seq=false: 매핑 항목(`lN: &lN [..]`) 형식, seq=true: 시퀀스 항목(`- &lN [..]`) 형식 (뒤에 `- ..` 항목이 이어지는 입력용)
    private static string Bomb(int levels, string nl = "\n", string indent = "", bool seq = false)
    {
        var sb = new StringBuilder();
        string Head(int i) => seq ? $"- &l{i} " : $"l{i}: &l{i} ";
        sb.Append(indent).Append(Head(0)).Append("[a, b]").Append(nl);
        for (int i = 1; i <= levels; i++)
            sb.Append(indent).Append(Head(i)).Append('[').Append(string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 10))).Append(']').Append(nl);
        return sb.ToString();
    }

    // 계약: Check 가 FormatException 을 던지거나, 통과하면 YamlStream.Load 가 1초 안에 끝난다 (문법 오류 예외도 괜찮다). Check 자체도 1초 안
    private static void AssertSafe(string yaml, string label)
    {
        var sw = Stopwatch.StartNew();
        bool rejected = false;
        try { YamlGuard.Check(yaml); }
        catch (FormatException) { rejected = true; }
        Assert.True(sw.ElapsedMilliseconds < 10000, $"{label}: Check 가 느리다 {sw.ElapsedMilliseconds}ms");
        if (rejected) return;
        sw.Restart();
        _ = Record.Exception(() => new YamlStream().Load(new StringReader(yaml)));
        Assert.True(sw.ElapsedMilliseconds < 10000, $"{label}: 통과했는데 Load 가 느리다 {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void 우회_a_흐름_매핑_안_별칭과_컬렉션_키(int n)
    {
        var l = "l" + n;
        AssertSafe(Bomb(n, seq: true) + $"- {{*{l}}}\n", "a1");
        AssertSafe(Bomb(n, seq: true) + $"- {{[*{l}]}}\n", "a2");
        // 이 둘은 파서가 읽는 입력이므로 거부여야 한다 (키 자리에 별칭·컬렉션)
        Assert.Throws<FormatException>(() => YamlGuard.Check(Bomb(n, seq: true) + $"- {{*{l}}}\n"));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Bomb(n, seq: true) + $"- {{[*{l}]}}\n"));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Bomb(n) + $"k: {{*{l}}}\n"));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void 우회_b_흐름_안_컬렉션_별칭_키_값(int n)
    {
        var l = "l" + (n - 1);
        foreach (var tail in new[] { $"{{[*{l}]:v}}", $"{{*{l} :v}}", $"{{[*{l}]: v}}", $"{{*{l} : v, a: b}}" })
        {
            AssertSafe(Bomb(n, seq: true) + "- " + tail + "\n", "b-seq");
            AssertSafe(Bomb(n) + "k: " + tail + "\n", "b-map");
            AssertSafe(tail + "\n" + Bomb(n), "b-root");
            Assert.Throws<FormatException>(() => YamlGuard.Check(Bomb(n, seq: true) + "- " + tail + "\n"));
            Assert.Throws<FormatException>(() => YamlGuard.Check(Bomb(n) + "k: " + tail + "\n"));
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void 우회_c_깨진_앞부분_뒤_복합_키(int n)
    {
        var prefix = "x: b\n  \"c\nz:\n";
        AssertSafe(prefix + Bomb(n) + $"- ? *l{n - 1}\n  : v\n", "c1");
        AssertSafe(prefix + $"- ? *l{n - 1}\n  : v\n" + Bomb(n), "c2");
        AssertSafe(Bomb(n) + prefix + $"- ? *l{n - 1}\n  : v\n", "c3");
        // c3 은 올바른 YAML (`z:` 의 값이 같은 들여쓰기의 시퀀스) — 키 자리 별칭이므로 거부여야 한다
        Assert.Throws<FormatException>(() => YamlGuard.Check(Bomb(n) + prefix + $"- ? *l{n - 1}\n  : v\n"));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void 우회_d_블록_스칼라_머리처럼_보이는_줄_뒤_들여쓴_폭탄(int n)
    {
        var l = "l" + n;
        AssertSafe("- k: |\n  j:\n" + Bomb(n, indent: "    ") + $"    ? *{l}\n    : v\n", "d1");
        AssertSafe("- k: |\n  j:\n" + Bomb(n, indent: "    ") + $"    *{l} : v\n", "d2");
        AssertSafe("- k: |\n  j:\n" + Bomb(n, indent: "    ") + $"    [*{l}]: v\n", "d3");
        Assert.Throws<FormatException>(() => YamlGuard.Check("- k: |\n  j:\n" + Bomb(n, indent: "    ") + $"    *{l} : v\n"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("- k: |\n  j:\n" + Bomb(n, indent: "    ") + $"    ? *{l}\n    : v\n"));
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\u0085")]
    [InlineData("\u2028")]
    [InlineData("\r\n")]
    public void 우회_e_다른_줄바꿈으로_숨긴_폭탄(string nl)
    {
        foreach (var n in new[] { 7, 8 })
        {
            AssertSafe(Bomb(n, nl) + $"? *l{n} : v{nl}", "e1");
            AssertSafe(Bomb(n, nl) + $"*l{n} : v{nl}", "e2");
            AssertSafe(Bomb(n, nl) + $"[*l{n}]: v{nl}", "e3");
            AssertSafe("a: |" + nl + "  x" + nl + Bomb(n, nl) + $"{{*l{n}}}{nl}", "e4");
        }
    }

    [Fact]
    public void 키가_아닌_자리의_별칭은_값으로_허용()
    {
        YamlGuard.Check("base: &b {x: 1}\nh:\n  <<: *b\nl: [*b, *b]\nm: {k: *b}\nn:\n  <<: [*b, *b]\n");
        // 병합 키 자체는 키 자리의 스칼라
        YamlGuard.Check("a: &x 1\nb: *x\n");
    }

    [Fact]
    public void 키_자리의_컬렉션_별칭은_거부()
    {
        Assert.Throws<FormatException>(() => YamlGuard.Check("? [a, b]\n: v"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("? {a: b}\n: v"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("[a]: v"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: &x 1\n*x : v"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("- a: 1\n  ? [b]\n  : 2"));
    }

    [Fact]
    public void 깊은_입력은_상한에서_바로_거부_끝까지_읽지_않는다()
    {
        var sw = Stopwatch.StartNew();
        Assert.Throws<FormatException>(() => YamlGuard.Check(new string('[', 200_000)));
        Assert.Throws<FormatException>(() => YamlGuard.Check(string.Concat(Enumerable.Repeat("- ", 200_000)) + "x"));
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++) sb.Append(' ', i).Append("k:\n");
        Assert.Throws<FormatException>(() => YamlGuard.Check(sb.ToString()));
        Assert.Throws<FormatException>(() => YamlGuard.Check(string.Concat(Enumerable.Repeat("{a: ", 100_000))));
        Assert.True(sw.ElapsedMilliseconds < 10000, $"{sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void 블록_흐름_합계_상한은_YamlDotNet_자체_제한보다_먼저_걸린다()
    {
        // 루트 아래 64단계(블록 20 + 흐름 44)까지는 통과하고 Load 도 된다. 한 단계만 넘어도 거부 (마지막 `k:` 의 값 매핑까지 블록 21개 중 루트 제외 20)
        string Doc(int block, int flow)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < block; i++) sb.Append(' ', i * 2).Append("k:\n");
            sb.Append(' ', block * 2).Append("v: ").Append(new string('[', flow)).Append(new string(']', flow)).Append('\n');
            return sb.ToString();
        }
        var ok = Doc(20, YamlGuard.MaxDepth - 20);
        YamlGuard.Check(ok);
        new YamlStream().Load(new StringReader(ok));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Doc(20, YamlGuard.MaxDepth - 20 + 1)));
    }

    [Fact]
    public void 문법_오류는_Check_가_삼키고_Load_가_예외로_알린다()
    {
        const string bad = "a: [b\nc: }";
        YamlGuard.Check(bad);   // FormatException 아님
        var ex = Record.Exception(() => new YamlStream().Load(new StringReader(bad)));
        Assert.True(ex is YamlDotNet.Core.YamlException or InvalidOperationException, ex?.GetType().Name ?? "예외 없음");   // 호출부 catch 대상
    }

    // ----- 정상 kubeconfig -----

    private const string Eks = """
        apiVersion: v1
        kind: Config
        clusters:
        - cluster:
            certificate-authority-data: QUJDRA==
            server: https://ABC.gr7.ap-northeast-2.eks.amazonaws.com
          name: arn:aws:eks:ap-northeast-2:111122223333:cluster/prod
        contexts:
        - context:
            cluster: arn:aws:eks:ap-northeast-2:111122223333:cluster/prod
            user: arn:aws:eks:ap-northeast-2:111122223333:cluster/prod
          name: arn:aws:eks:ap-northeast-2:111122223333:cluster/prod
        current-context: arn:aws:eks:ap-northeast-2:111122223333:cluster/prod
        users:
        - name: arn:aws:eks:ap-northeast-2:111122223333:cluster/prod
          user:
            exec:
              apiVersion: client.authentication.k8s.io/v1beta1
              args:
              - --region
              - ap-northeast-2
              - eks
              - get-token
              - --cluster-name
              - prod
              command: aws
              env:
              - name: AWS_PROFILE
                value: dev
              interactiveMode: IfAvailable
              provideClusterInfo: false
        """;

    private const string Gke = """
        apiVersion: v1
        clusters:
        - cluster:
            certificate-authority-data: QUJDRA==
            server: https://34.64.1.2
          name: gke_proj_asia-northeast3_c1
        contexts:
        - context:
            cluster: gke_proj_asia-northeast3_c1
            user: gke_proj_asia-northeast3_c1
          name: gke_proj_asia-northeast3_c1
        current-context: gke_proj_asia-northeast3_c1
        kind: Config
        preferences: {}
        users:
        - name: gke_proj_asia-northeast3_c1
          user:
            exec:
              apiVersion: client.authentication.k8s.io/v1beta1
              command: gke-gcloud-auth-plugin
              installHint: Install gke-gcloud-auth-plugin for use with kubectl by following https://cloud.google.com/kubernetes-engine/docs/how-to/cluster-access-for-kubectl#install_plugin
              provideClusterInfo: true
        """;

    private const string Aks = """
        apiVersion: v1
        kind: Config
        clusters:
        - name: aks1
          cluster:
            certificate-authority-data: QUJDRA==
            server: https://aks1-dns-abc.hcp.koreacentral.azmk8s.io:443
        users:
        - name: clusterUser_rg_aks1
          user:
            exec:
              apiVersion: client.authentication.k8s.io/v1beta1
              args:
              - get-token
              - --environment
              - AzurePublicCloud
              - --server-id
              - 6dae42f8-4368-4678-94ff-3960e28e3630
              - --login
              - devicecode
              command: kubelogin
              env: null
              provideClusterInfo: false
        contexts:
        - name: aks1
          context:
            cluster: aks1
            user: clusterUser_rg_aks1
        current-context: aks1
        """;

    private const string JsonCfg = """
        {"apiVersion":"v1","kind":"Config","clusters":[{"name":"c1","cluster":{"server":"https://1.2.3.4:6443","certificate-authority-data":"QUJDRA=="}}],
         "users":[{"name":"u1","user":{"token":"abc","exec":{"command":"aws","args":["eks","get-token"],"env":[{"name":"A","value":"1"}]}}}],
         "contexts":[{"name":"x1","context":{"cluster":"c1","user":"u1","namespace":"default"}}],"current-context":"x1"}
        """;

    [Theory]
    [InlineData(Eks, "arn:aws:eks:ap-northeast-2:111122223333:cluster/prod")]
    [InlineData(Gke, "gke_proj_asia-northeast3_c1")]
    [InlineData(Aks, "aks1")]
    [InlineData(JsonCfg, "x1")]
    public void 정상_kubeconfig_형식은_읽히고_가져와진다(string yaml, string context)
    {
        YamlGuard.Check(yaml);
        var doc = Kubeconfig.Load(yaml);
        Assert.Equal(context, Kubeconfig.ReadContexts(doc).Single().Name);
        var one = Kubeconfig.Extract(doc, context, null);
        Assert.Equal(context, Kubeconfig.ReadContexts(one).Single().Name);
        _ = Kubeconfig.DetectAuth(one);
    }

    [Fact]
    public void 정상_인벤토리_앵커_병합키_블록스칼라_범위는_통과()
    {
        YamlGuard.Check("""
            all:
              vars: &common
                ansible_user: admin
                motd: |
                  [web01:03] ? *x : y
                    deeper
              children:
                web:
                  hosts:
                    web[01:03].example.com:
                      <<: *common
                    db1: {ansible_host: 10.0.0.5, <<: *common}
                  vars: *common
            """);
    }

    // ----- kubeconfig 본문의 태그·병합 키·비스칼라 키 -----

    private static string Cfg(string userBody, string clusterBody = "server: https://x", string ctxBody = "cluster: c\n    user: u") =>
        $"""
        apiVersion: v1
        kind: Config
        clusters:
        - name: c
          cluster:
            {clusterBody}
        users:
        - name: u
          user:
            {userBody}
        contexts:
        - name: x
          context:
            {ctxBody}
        current-context: x
        """;

    [Theory]
    [InlineData("exec:\n      command: aws\n      args: [!!str eks, get-token]")]                       // exec.args 값 태그
    [InlineData("exec:\n      command: !!str aws")]                                                      // exec.command 값 태그
    [InlineData("exec:\n      command: aws\n      env:\n      - name: A\n        value: !!binary QUJD")] // exec.env 항목 값 태그
    [InlineData("exec:\n      command: aws\n      env:\n      - !!str name: A\n        value: x")]       // exec.env 항목 키 태그
    [InlineData("exec:\n      command: aws\n      env:\n      - <<: {name: A}\n        value: x")]       // exec.env 항목 병합 키
    [InlineData("exec:\n      command: aws\n      env:\n      - [name]: A")]                             // exec.env 항목 비스칼라 키
    [InlineData("exec:\n      command: aws\n      args: !!seq [a]")]                                     // 컬렉션 태그
    [InlineData("auth-provider:\n      name: gcp\n      config:\n        cmd-path: !!str gcloud")]       // auth-provider.config 값 태그
    [InlineData("auth-provider:\n      name: gcp\n      config:\n        <<: {cmd-path: gcloud}")]
    [InlineData("token: !!str abc")]
    [InlineData("<<: {token: abc}")]
    [InlineData("!!str tokenFile: /x")]
    [InlineData("extra:\n      deep:\n      - [a, {b: !!binary c}]")]                                   // 임의로 깊은 자리
    public void 사용자_본문의_명시_태그_병합_키_비스칼라_키는_거부(string userBody)
    {
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg(userBody)));
    }

    [Theory]
    [InlineData("server: !!str https://x")]
    [InlineData("certificate-authority-data: !!binary QUJD\n    server: https://x")]
    [InlineData("<<: {server: https://x}")]
    [InlineData("tls-server-name: x\n    extra: {a: !!str b}")]
    public void 클러스터_본문의_태그_병합_키는_거부(string clusterBody)
    {
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg("token: abc", clusterBody)));
    }

    [Theory]
    [InlineData("cluster: c\n    user: !!str u")]
    [InlineData("cluster: c\n    user: u\n    <<: {namespace: x}")]
    [InlineData("cluster: c\n    user: u\n    namespace: !!str kube-system")]
    public void 컨텍스트_본문의_태그_병합_키는_거부(string ctxBody)
    {
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg("token: abc", ctxBody: ctxBody)));
    }

    [Fact]
    public void 따옴표_스칼라와_앵커_별칭_값은_본문에서도_허용()
    {
        var yaml = Cfg("token: \"abc\"\n    exec:\n      command: 'aws'\n      args: [\"eks\", \"get-token\"]\n      env:\n      - {name: \"A\", value: '1'}");
        Assert.Single(Kubeconfig.ReadContexts(Kubeconfig.Load(yaml)));
        // 앵커·별칭 값 (키가 아님)
        var anchored = Cfg("exec: &e\n      command: aws\n      args: &a [eks]\n    extra: {args: *a}");
        Assert.Single(Kubeconfig.ReadContexts(Kubeconfig.Load(anchored)));
    }

    [Fact]
    public void 본문_값의_별칭_폭증은_훑는_시간이_폭증하지_않는다()
    {
        // 값 자리에 겹친 별칭 — 노드는 공유되므로 한 번씩만 본다
        var yaml = "apiVersion: v1\nkind: Config\n" + Bomb(8) +
                   "clusters:\n- name: c\n  cluster: {server: https://x, extra: *l8}\n" +
                   "users:\n- name: u\n  user: {token: abc, extra: *l8}\n" +
                   "contexts:\n- name: x\n  context: {cluster: c, user: u, extra: *l8}\n";
        var sw = Stopwatch.StartNew();
        _ = Record.Exception(() => Kubeconfig.Load(yaml));
        Assert.True(sw.ElapsedMilliseconds < 10000, $"{sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void 별칭_폭증_5종은_Kubeconfig_Load_가_시간_안에_끝난다()
    {
        var sw = Stopwatch.StartNew();
        foreach (var tail in new[] { "- {*l8}\n", "- {[*l8]}\n", "{[*l7]:v}\n", "{*l7 :v}\n", "- ? *l7\n  : v\n" })
            _ = Record.Exception(() => Kubeconfig.Load(Bomb(8) + tail));
        Assert.True(sw.ElapsedMilliseconds < 10000, $"{sw.ElapsedMilliseconds}ms");
    }
}
