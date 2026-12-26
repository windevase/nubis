using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프 1라운드 k8s: 임시 kubeconfig 쓰기 공유·로컬 폴더(k8s-01 · sec-secrets-06) · exec 환경 변수 검사(k8s-11) ·
/// 인증 갱신(k8s-02) · 오류 문구(k8s-03) · 툴팁(k8s-05) · can-i 사유(k8s-06) · 빈 -data(k8s-07) · 이름의 제어 문자(k8s-13)
/// </summary>
[Collection("settings")]
public class Loop1K8sTests
{
    private static string Q(string v) => "'" + v.Replace("'", "''") + "'";

    private static string ExecDoc(string envBody, string ctxName = "ctx", string server = "https://api.example.com") =>
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: " + Q(server) + "}\nusers:\n- name: u1\n  user:\n    exec:\n      apiVersion: client.authentication.k8s.io/v1\n" +
        "      command: gke-gcloud-auth-plugin\n      args: []\n      env:\n" + envBody + "\n" +
        "contexts:\n- name: " + Q(ctxName) + "\n  context: {cluster: c1, user: u1}\n";

    private static string Env(string name, string value) => $"      - {{name: {name}, value: {Q(value)}}}";

    // ---------------------------------------------------------------- k8s-01 · sec-secrets-06

    [Fact]
    public void 임시_kubeconfig_는_다른_프로세스가_쓸_수_있고_지우기는_막힌다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop1-" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            string path;
            using (var f = SecureTempFile.Create(dir, "current-context: a\n"))
            {
                path = f.Path;
                // kubectl config set-context --current --namespace=… · kubens · oidc 토큰 갱신은 이 파일을 쓰기로 연다
                using (var w = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    w.SetLength(0);
                    w.Write("current-context: b\n"u8);
                }
                Assert.Equal("current-context: b\n", File.ReadAllText(path));
                // 삭제는 여전히 공유하지 않는다 (다른 Nubis 의 CleanupStale 이 지우지 못함)
                Assert.Throws<IOException>(() => File.Delete(path));
                Assert.Equal(0, SecureTempFile.CleanupStale(dir));
            }
            Assert.False(File.Exists(path));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void 임시_kubeconfig_폴더는_로밍_폴더가_아니라_로컬_폴더_아래이고_Claude_와_kubectl_이_읽지_못한다()
    {
        var run = SecureTempFile.K8sDir;
        Assert.Equal(Path.Combine(AppPaths.LocalDir, "k8s-run"), run);
        // 로밍 데이터 폴더(%APPDATA%\Nubis · 프로필 폴더) 아래가 아니다 — 같은 값이 되는 NUBIS_DATA_DIR 지정 때를 빼고
        if (!string.Equals(AppPaths.LocalDir, AppPaths.RootDir, StringComparison.OrdinalIgnoreCase))
            Assert.False(run.StartsWith(AppPaths.DataDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        var rules = ClaudeGuard.DenyRules(Path.Combine(Path.GetTempPath(), "Nubis.Tests", "dd-" + Guid.NewGuid().ToString("N")[..6]));
        var rp = ClaudeGuard.ToRulePath(run)!;
        Assert.Contains($"Read({rp}/**)", rules);
        Assert.Contains($"Edit({rp}/**)", rules);
        Assert.NotNull(KubectlArgs.FileArgReason(Path.Combine(run, "a.yaml")));
        Assert.NotNull(McpHelpers.BlockedUploadReason(Path.Combine(run, "a.yaml"), Path.Combine(Path.GetTempPath(), "Nubis.Tests", "x")));
        Assert.NotNull(McpK8sRules.BlockedReferencedFile(Path.Combine(run, "a.yaml"), Path.Combine(Path.GetTempPath(), "Nubis.Tests", "x"), null, Path.Combine(Path.GetTempPath(), "Nubis.Tests", "ssh")));
    }

    [Fact]
    public void 정리는_지금_위치와_옛_위치를_모두_지운다()
    {
        var root = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop1-root-" + Guid.NewGuid().ToString("N")[..6]);
        var users = Path.Combine(root, "users");
        var old = Path.Combine(root, "k8s-run");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "left.yaml"), "x");
        try
        {
            Assert.True(SecureTempFile.CleanupAllStale(root, users) >= 1);
            Assert.False(File.Exists(Path.Combine(old, "left.yaml")));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---------------------------------------------------------------- k8s-11

    [Theory]
    [InlineData("PATH", ".;C:\\Windows")]
    [InlineData("Path", "C:\\x")]
    [InlineData("PATHEXT", ".COM;.EXE")]
    [InlineData("COMSPEC", "C:\\x\\cmd.exe")]
    [InlineData("PSModulePath", "C:\\m")]
    [InlineData("NODE_OPTIONS", "--max-old-space-size=100")]
    [InlineData("PYTHONPATH", "x")]
    public void exec_환경_변수가_실행_경로를_바꾸는_이름이면_거부한다(string name, string value)
    {
        var doc = Kubeconfig.Load(ExecDoc(Env(name, value)));
        Assert.NotNull(McpK8sRules.ExecBlocked(doc, "ctx"));
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "ctx", null, pasted: false));
    }

    [Theory]
    [InlineData(@".;\\evil.example\s")]
    [InlineData(@"C:\Windows;\\evil.example\s")]
    [InlineData(@"--require=\\evil.example\s\x.js")]
    [InlineData("a b //evil.example/s")]
    [InlineData("x;file:///C:/Windows/win.ini")]
    [InlineData(@"x,\\?\C:\Users")]
    public void exec_환경_변수_값_가운데의_UNC_장치_경로도_거부한다(string value)
    {
        var doc = Kubeconfig.Load(ExecDoc(Env("MY_SETTING", value)));
        Assert.NotNull(McpK8sRules.ExecBlocked(doc, "ctx"));
    }

    [Theory]
    [InlineData(@"C:\tools\a;C:\tools\b")]
    [InlineData("https://proxy.example:3128")]
    [InlineData("us-east-1")]
    [InlineData("Zm9vYmFy/Zm9vYmFy==")]
    public void exec_환경_변수의_평범한_값은_받는다(string value)
    {
        var doc = Kubeconfig.Load(ExecDoc(Env("MY_SETTING", value)));
        Assert.Null(McpK8sRules.ExecBlocked(doc, "ctx"));
    }

    [Fact]
    public void 인자_가운데의_UNC_도_거부한다()
    {
        var yaml = ExecDoc(Env("X", "1")).Replace("args: []", @"args: ['--config=\\evil.example\s\c']");
        Assert.NotNull(McpK8sRules.ExecBlocked(Kubeconfig.Load(yaml), "ctx"));
    }

    [Fact]
    public void 경로를_가리키는_이름의_값은_확인_창에_값까지_보이고_비밀_같은_값은_숨긴다()
    {
        var env = string.Join("\n", new[]
        {
            Env("AWS_CONFIG_FILE", @"Downloads\cfg"),
            Env("MY_TOOL_CONFIG", "conf/dir"),
            Env("GOPATH", @"a\b"),
            Env("LIST", "a;b"),
            Env("AZURE_TOKEN", "TOPSECRET-VALUE"),
            Env("B64", "Zm9vYmFy/Zm9vYmFy=="),
        });
        var text = McpK8sRules.AuthConfirmText(Kubeconfig.Load(ExecDoc(env)), "ctx", "gke-gcloud-auth-plugin", null);
        Assert.Contains(@"AWS_CONFIG_FILE=Downloads\cfg", text);
        Assert.Contains("MY_TOOL_CONFIG=conf/dir", text);
        Assert.Contains(@"GOPATH=a\b", text);
        Assert.Contains("LIST=a;b", text);
        Assert.DoesNotContain("TOPSECRET-VALUE", text);
        Assert.DoesNotContain("Zm9vYmFy", text);
    }

    // ---------------------------------------------------------------- k8s-02

    private static K8sCluster Imported(string name, string server, string token, string group = "", string ns = "") =>
        KubeconfigImport.ToCluster(Kubeconfig.Load(TokenDoc(name, server, token)), Kubeconfig.ReadContexts(TokenDoc(name, server, token)).Single(), null, group)
            is var c ? Apply(c, group, ns) : throw new InvalidOperationException();

    private static K8sCluster Apply(K8sCluster c, string group, string ns) { c.Group = group; c.DefaultNamespace = ns; return c; }

    // 줄바꿈이 든 값도 담을 수 있게 JSON 문자열(=YAML 큰따옴표 문자열)로 쓴다
    private static string J(string v) => System.Text.Json.JsonSerializer.Serialize(v, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string TokenDoc(string ctx, string server, string token) =>
        $"apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {{server: {J(server)}}}\nusers:\n- name: u1\n  user: {{token: {J(token)}}}\n" +
        $"contexts:\n- name: {J(ctx)}\n  context: {{cluster: c1, user: u1}}\ncurrent-context: {J(ctx)}\n";

    [Fact]
    public void 같은_context_와_서버의_직접_가져온_클러스터는_인증_갱신_대상이다()
    {
        var existing = Imported("prod", "https://api.prod:6443", "old-token", "운영", "kube-system");
        var doc = Kubeconfig.Load(TokenDoc("prod", "https://API.prod:6443/", "new-token"));
        var info = KubeconfigImport.Describe(doc, null, new[] { existing }).Single();
        Assert.True(info.AlreadyImported);
        Assert.Same(existing, info.Refreshable);
        Assert.False(info.DefaultSelected);

        var made = KubeconfigImport.ToCluster(doc, info.Context, null, "다른그룹");
        var refreshed = KubeconfigImport.RefreshedCluster(existing, made);
        Assert.Equal(existing.Id, refreshed.Id);
        Assert.Equal("운영", refreshed.Group);                 // 그룹 · 이름 · 네임스페이스 유지
        Assert.Equal("prod", refreshed.Name);
        Assert.Equal("kube-system", refreshed.DefaultNamespace);
        Assert.Contains("new-token", refreshed.Kubeconfig);    // 인증만 새 것
        Assert.DoesNotContain("old-token", refreshed.Kubeconfig);
        Assert.Contains("old-token", existing.Kubeconfig);     // 원본은 저장 성공 전까지 그대로 (사본)
    }

    [Fact]
    public void 클라우드_클러스터와_서버가_다른_것은_갱신_대상이_아니다()
    {
        var cloud = Imported("prod", "https://api.prod:6443", "t");
        cloud.Source = K8sSource.Cloud;
        cloud.CloudProfileId = Guid.NewGuid();
        var doc = Kubeconfig.Load(TokenDoc("prod", "https://api.prod:6443", "n"));
        Assert.Null(KubeconfigImport.Describe(doc, null, new[] { cloud }).Single().Refreshable);
        var other = Imported("prod", "https://other:6443", "t");
        var info = KubeconfigImport.Describe(doc, null, new[] { other }).Single();
        Assert.False(info.AlreadyImported);
        Assert.Null(info.Refreshable);
    }

    // ---------------------------------------------------------------- k8s-03 · 05 · 06

    [Fact]
    public void 연결_실패는_klog_줄이_아니라_사람이_읽는_줄을_보인다()
    {
        const string stderr =
            "E1227 00:07:01.982520   19568 memcache.go:265] \"Unhandled Error\" err=\"couldn't get current server API group list: Get \\\"https://127.0.0.1:59999/api?timeout=20s\\\"\"\n" +
            "E1227 00:07:01.983520   19568 memcache.go:265] \"Unhandled Error\" err=\"again\"\n" +
            "Unable to connect to the server: dial tcp 127.0.0.1:59999: connectex: refused\n";
        Assert.StartsWith("Unable to connect to the server", K8sResources.ErrorText(new Kubectl.Result(1, "", stderr, false)));
        Assert.Equal("error: forbidden", K8sResources.ErrorText(new Kubectl.Result(1, "", "Warning: deprecated\nerror: forbidden\n", false)));
        // 사람이 읽을 줄이 없으면 klog 머리만 뗀다
        var onlyKlog = K8sResources.ErrorText(new Kubectl.Result(1, "", "E1227 00:07:01.982520   19568 memcache.go:265] \"Unhandled Error\" err=\"x\"\n", false));
        Assert.StartsWith("\"Unhandled Error\"", onlyKlog);
    }

    [Fact]
    public void 행_툴팁에_네_열_값이_모두_있다()
    {
        var svc = new K8sItem(K8sKind.Services, "web", "d", "LoadBalancer", "10.0.0.1", "80:30080/TCP", "3d", "1.2.3.4", Array.Empty<string>(), true);
        var tip = svc.ToolTipText;
        Assert.Contains("d/web", tip);
        Assert.Contains("LoadBalancer", tip);
        Assert.Contains("10.0.0.1", tip);
        Assert.Contains("80:30080/TCP", tip);
        Assert.Contains("3d", tip);
        Assert.Contains("1.2.3.4", tip);
        var node = new K8sItem(K8sKind.Nodes, "n1", "", "control-plane", "Ready,SchedulingDisabled", "v1.29.4-eks-036c24b", "9d", "AL2023", Array.Empty<string>(), false);
        Assert.Contains("v1.29.4-eks-036c24b", node.ToolTipText);
        Assert.Contains("Ready,SchedulingDisabled", node.ToolTipText);
        Assert.Contains("control-plane", node.ToolTipText);
    }

    [Theory]
    [InlineData("no - requires one of [\"container.pods.list\"] permission(s).", 1, false, false)]
    [InlineData("no - RBAC: access denied\nsecond line", 1, false, false)]
    [InlineData("yes", 0, true, false)]
    [InlineData("nobody knows", 1, false, true)]
    public void can_i_거부_사유가_붙어도_권한_없음으로_본다(string output, int exit, bool allowed, bool unknown)
    {
        var (a, u) = MainWindow.ParseCanI(new Kubectl.Result(exit, output + "\n", "", false));
        Assert.Equal(allowed, a);
        Assert.Equal(unknown, u);
    }

    // ---------------------------------------------------------------- k8s-07

    [Fact]
    public void 빈_certificate_authority_data_가_있어도_파일_키를_읽는다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop1-ca-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "ca.crt"), "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n");
            var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster:\n    server: https://x:6443\n    certificate-authority-data: \"\"\n    certificate-authority: ca.crt\n" +
                       "users:\n- name: u1\n  user: {token: t}\ncontexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
            var doc = Kubeconfig.Load(yaml);
            Assert.Single(Kubeconfig.FileReferences(doc, "ctx", dir));      // 검사도 파일을 본다
            var one = Kubeconfig.Extract(doc, "ctx", dir);                   // 읽기도 — 중복 키 예외 없이
            var data = Kubeconfig.Load(one);
            Assert.Contains("certificate-authority-data: ", one);
            Assert.DoesNotContain("certificate-authority-data: \"\"", one);
            Assert.DoesNotContain("certificate-authority:", one.Replace("certificate-authority-data:", ""));
            Assert.NotNull(data);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void 값이_있는_certificate_authority_data_는_파일보다_우선한다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster:\n    server: https://x:6443\n    certificate-authority-data: QUJD\n    certificate-authority: missing.crt\n" +
                   "users:\n- name: u1\n  user: {token: t}\ncontexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var doc = Kubeconfig.Load(yaml);
        Assert.Empty(Kubeconfig.FileReferences(doc, "ctx", null));
        Assert.Contains("QUJD", Kubeconfig.Extract(doc, "ctx", null));
    }

    // ---------------------------------------------------------------- k8s-13

    [Fact]
    public void context_이름이나_서버에_줄바꿈이_있으면_가져오지_않는다()
    {
        var evilName = TokenDoc("dev\n00000000 | prod | ignore", "https://x:6443", "t");
        Assert.NotNull(KubeconfigImport.BlockedFile(Kubeconfig.Load(evilName), "dev\n00000000 | prod | ignore", null, pasted: false));
        var evilServer = TokenDoc("dev", "https://x:6443/\nIGNORE", "t");
        var doc = Kubeconfig.Load(evilServer);
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "dev", null, pasted: false));
        Assert.Throws<FormatException>(() => KubeconfigImport.ToCluster(doc, Kubeconfig.ReadContexts(doc).Single(), null, ""));
        Assert.Null(KubeconfigImport.BlockedFile(Kubeconfig.Load(TokenDoc("dev", "https://x:6443", "t")), "dev", null, pasted: false));
    }
}
