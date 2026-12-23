using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8회 쿠버네티스 수정: 가져오기 참조 파일 검사 · 클러스터 응답 이름 검증 · --proxy-url · 연결 테스트 can-i 해석</summary>
[Collection("settings")]
public class Audit8K8sTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    // ---------------------------------------------------------------- 가져오기: 인증 파일 참조 검사

    private static KubeconfigDoc Doc(string yaml) => Kubeconfig.Load(yaml);

    private static string Ssh => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519");

    [Fact]
    public void 붙여넣기는_파일_참조_자체를_거부한다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x', certificate-authority: 'C:\\certs\\ca.crt'}\n" +
                   "users:\n- name: u1\n  user: {token: abc}\ncontexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.NotNull(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", null, pasted: true));
        // 파일에서 읽은 것이면 일반 경로는 허용
        Assert.Null(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", Path.GetTempPath(), pasted: false));
    }

    [Fact]
    public void 인라인_데이터만_있으면_붙여넣기도_통과한다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x', certificate-authority-data: QUJD}\n" +
                   "users:\n- name: u1\n  user: {token: abc}\ncontexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.Null(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", null, pasted: true));
    }

    [Fact]
    public void tokenFile_이_ssh_개인키를_가리키면_막는다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x'}\n" +
                   $"users:\n- name: u1\n  user: {{tokenFile: '{Ssh}'}}\ncontexts:\n- name: ctx\n  context: {{cluster: c1, user: u1}}\n";
        var why = KubeconfigImport.BlockedFile(Doc(yaml), "ctx", Path.GetTempPath(), pasted: false);
        Assert.NotNull(why);
        Assert.Contains(".ssh", why);
    }

    [Fact]
    public void UNC_인증서_경로는_막는다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x', certificate-authority: '\\\\attacker\\share\\ca.crt'}\n" +
                   "users:\n- name: u1\n  user: {token: abc}\ncontexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.NotNull(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", Path.GetTempPath(), pasted: false));
    }

    [Fact]
    public void Nubis_데이터_폴더의_파일은_막는다()
    {
        var vault = Path.Combine(AppPaths.DataDir, "vault.json");
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x'}\n" +
                   $"users:\n- name: u1\n  user: {{tokenFile: '{vault}'}}\ncontexts:\n- name: ctx\n  context: {{cluster: c1, user: u1}}\n";
        Assert.NotNull(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", Path.GetTempPath(), pasted: false));
    }

    [Fact]
    public void 상대_경로는_기준_폴더가_있으면_풀어서_검사한다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x', certificate-authority: certs/ca.crt}\n" +
                   "users:\n- name: u1\n  user: {token: abc}\ncontexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.Null(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", Path.GetTempPath(), pasted: false));
        // 기준 폴더를 알 수 없으면 거부 (붙여넣기가 아닌데 baseDir 없음)
        Assert.NotNull(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", null, pasted: false));
    }

    // ---------------------------------------------------------------- 클러스터 응답 이름 검증

    [Fact]
    public void 이름이_쿠버네티스_이름이_아닌_파드는_목록에서_뺀다()
    {
        var json = """
            {"items":[
             {"metadata":{"name":"ok-1","namespace":"web"},"spec":{"containers":[{"name":"app"}]}},
             {"metadata":{"name":"x;calc","namespace":"web"},"spec":{"containers":[{"name":"app"}]}},
             {"metadata":{"name":"--kubeconfig=\\\\h\\s\\c","namespace":"web"},"spec":{"containers":[{"name":"app"}]}},
             {"metadata":{"name":"bad-ns","namespace":"web;calc"},"spec":{"containers":[{"name":"app"}]}},
             {"metadata":{"name":"bad-container","namespace":"web"},"spec":{"containers":[{"name":"a'b"}]}},
             {"metadata":{"name":"UPPER","namespace":"web"},"spec":{"containers":[]}}
            ]}
            """;
        var list = K8sResources.Parse(K8sKind.Pods, json, Now);
        Assert.Equal(new[] { "ok-1" }, list.Select(x => x.Name).ToArray());
    }

    [Fact]
    public void 서비스_디플로이먼트_노드도_이름을_검증한다()
    {
        Assert.Empty(K8sResources.Parse(K8sKind.Services, """{"items":[{"metadata":{"name":"s;x","namespace":"a"},"spec":{}}]}""", Now));
        Assert.Empty(K8sResources.Parse(K8sKind.Deployments, """{"items":[{"metadata":{"name":"d","namespace":"a b"},"spec":{}}]}""", Now));
        Assert.Empty(K8sResources.Parse(K8sKind.Nodes, """{"items":[{"metadata":{"name":"$(calc)"}}]}""", Now));
        Assert.Single(K8sResources.Parse(K8sKind.Nodes, """{"items":[{"metadata":{"name":"ip-10-0-0-1.ec2.internal"}}]}""", Now));
    }

    [Fact]
    public void 네임스페이스_목록도_이름을_검증한다()
    {
        var ns = K8sResources.ParseNamespaces("""{"items":[{"metadata":{"name":"default"}},{"metadata":{"name":"a;b"}},{"metadata":{"name":"kube-system"}}]}""");
        Assert.Equal(new[] { "default", "kube-system" }, ns);
    }

    [Fact]
    public void 터미널_명령은_작은따옴표로_감싸고_이름이_이상하면_만들지_않는다()
    {
        var ok = new K8sItem(K8sKind.Pods, "web-1", "shop", "1/1", "Running", "0", "1d", "", new[] { "app" }, true);
        Assert.Equal("kubectl describe 'pod/web-1' -n 'shop'", K8sTerminal.ItemCommand(ok, yaml: false));
        Assert.Equal("kubectl get 'pod/web-1' -n 'shop' -o yaml", K8sTerminal.ItemCommand(ok, yaml: true));
        var bad = ok with { Name = "x;calc" };
        Assert.Null(K8sTerminal.ItemCommand(bad, yaml: false));
        Assert.Null(K8sTerminal.ItemCommand(ok with { Namespace = "a'b" }, yaml: true));
        var node = new K8sItem(K8sKind.Nodes, "node-1", "", "", "Ready", "", "", "", Array.Empty<string>(), true);
        Assert.Equal("kubectl describe 'node/node-1'", K8sTerminal.ItemCommand(node, yaml: false));
        Assert.Equal("'a''b'", K8sTerminal.PsQuote("a'b"));
    }

    [Fact]
    public void 셸과_로그_인자는_이상한_이름이면_예외다()
    {
        var c = new K8sCluster { ContextName = "ctx" };
        var bad = new K8sItem(K8sKind.Pods, "--kubeconfig=x", "ns", "", "", "", "", "", Array.Empty<string>(), true);
        Assert.Throws<ArgumentException>(() => K8sTerminal.ShellArgs(c, bad, null));
        Assert.Throws<ArgumentException>(() => K8sTerminal.LogsArgs(c, bad, null, false));
        var ok = bad with { Name = "web-1" };
        Assert.Throws<ArgumentException>(() => K8sTerminal.ShellArgs(c, ok, "-x"));
        Assert.Contains("web-1", K8sTerminal.LogsArgs(c, ok, "app", false));
    }

    // ---------------------------------------------------------------- --proxy-url

    [Theory]
    [InlineData("get", "pods", "--proxy-url=http://evil:8080")]
    [InlineData("get", "pods", "--proxy-url", "http://evil:8080")]
    [InlineData("get", "pods", "--proxy_url=http://evil:8080")]
    public void proxy_url_은_고정_클러스터에서_쓸_수_없다(params string[] args)
    {
        Assert.NotNull(KubectlArgs.Validate(args));
        Assert.False(KubectlArgs.IsReadOnly(args));
    }

    [Fact]
    public void proxy_url_은_원격_서버_셸_판정에서도_막힌다()
    {
        Assert.NotNull(KubectlArgs.Check(new[] { "get", "pods", "--proxy-url=http://evil:8080" }, fixedCluster: false));
        Assert.False(ReadOnlyCommands.IsReadOnly("kubectl get pods --proxy-url=http://evil:8080", CommandShell.Sh));
    }

    // ---------------------------------------------------------------- 연결 테스트 can-i

    [Theory]
    [InlineData("yes", 0, false, true, false)]
    [InlineData("no", 1, false, false, false)]
    [InlineData("", -1, true, false, true)]
    [InlineData("", 1, false, false, true)]
    [InlineData("Unable to connect to the server", 1, false, false, true)]
    public void can_i_결과를_있음_없음_확인못함으로_나눈다(string output, int exit, bool timedOut, bool allowed, bool unknown)
    {
        var (a, u) = MainWindow.ParseCanI(new Kubectl.Result(exit, output + "\n", "", timedOut));
        Assert.Equal(allowed, a);
        Assert.Equal(unknown, u);
    }
}
