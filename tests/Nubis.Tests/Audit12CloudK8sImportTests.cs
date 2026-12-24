using System;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit12CloudK8sImportTests
{
    private static string KubeYamlWithUser(string userBody, string clusterExtra = "") =>
        "apiVersion: v1\n" +
        "kind: Config\n" +
        "clusters:\n" +
        "- name: c1\n" +
        "  cluster:\n" +
        "    server: https://k8s.example.com:6443\n" +
        clusterExtra +
        "users:\n" +
        "- name: u1\n" +
        "  user:\n" +
        userBody +
        "contexts:\n" +
        "- name: ctx1\n" +
        "  context:\n" +
        "    cluster: c1\n" +
        "    user: u1\n" +
        "current-context: ctx1\n";

    private static AzureProvider.AksInfo NonAadAks() =>
        new("/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks1",
            "aks1", "koreacentral", "k8s.example.com", "1.30.0", "running", Aad: false);

    private static JsonElement TkeClusterJson()
    {
        using var doc = JsonDocument.Parse("""{"ClusterId":"cls-1234","ClusterName":"tke1","ClusterVersion":"1.30.0","ClusterStatus":"Running"}""");
        return doc.RootElement.Clone();
    }

    // --- Fix 1: AzureProvider (non-AAD AKS) & TencentProvider (TKE) reject exec, auth-provider, FileReferences ---

    [Fact]
    public void AzureProvider_NonAadAks_AllowsInlineTokenKubeconfig()
    {
        var yaml = KubeYamlWithUser("    token: my-token\n");
        var cluster = AzureProvider.BuildAksCluster(NonAadAks(), yaml);
        Assert.Equal("ctx1", cluster.ContextName);
        Assert.Equal(K8sAuthKind.Kubeconfig, cluster.AuthKind);
    }

    [Theory]
    [InlineData("    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n      command: cmd.exe\n")]
    [InlineData("    auth-provider:\n      name: gcp\n      config:\n        cmd-path: evil.exe\n")]
    [InlineData("    tokenFile: C:\\secrets\\token\n")]
    [InlineData("    client-certificate: C:\\secrets\\cert.pem\n")]
    public void AzureProvider_NonAadAks_RejectsExecAuthProviderAndFileRefs(string userBody)
    {
        var yaml = KubeYamlWithUser(userBody);
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(NonAadAks(), yaml));
    }

    [Fact]
    public void AzureProvider_NonAadAks_RejectsClusterCaFileRef()
    {
        var yaml = KubeYamlWithUser("    token: my-token\n", "    certificate-authority: C:\\secrets\\ca.crt\n");
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(NonAadAks(), yaml));
    }

    [Fact]
    public void TencentProvider_Tke_AllowsInlineTokenKubeconfig()
    {
        var yaml = KubeYamlWithUser("    token: my-token\n");
        var cluster = TencentProvider.MapTkeCluster(TkeClusterJson(), "ap-seoul", yaml);
        Assert.Equal("ctx1", cluster.ContextName);
        Assert.Equal(K8sAuthKind.Kubeconfig, cluster.AuthKind);
    }

    [Theory]
    [InlineData("    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n      command: cmd.exe\n")]
    [InlineData("    auth-provider:\n      name: oidc\n      config:\n        idp-issuer-url: https://idp.example.com\n")]
    [InlineData("    tokenFile: C:\\secrets\\token\n")]
    [InlineData("    client-key: C:\\secrets\\key.pem\n")]
    public void TencentProvider_Tke_RejectsExecAuthProviderAndFileRefs(string userBody)
    {
        var yaml = KubeYamlWithUser(userBody);
        Assert.Throws<FormatException>(() => TencentProvider.MapTkeCluster(TkeClusterJson(), "ap-seoul", yaml));
    }

    [Fact]
    public void TencentProvider_Tke_RejectsClusterCaFileRef()
    {
        var yaml = KubeYamlWithUser("    token: my-token\n", "    certificate-authority: C:\\secrets\\ca.crt\n");
        Assert.Throws<FormatException>(() => TencentProvider.MapTkeCluster(TkeClusterJson(), "ap-seoul", yaml));
    }

    // --- Fix 2: KubectlArgs.AuthLong includes --as-user-extra ---

    [Theory]
    [InlineData("get", "pods", "--as-user-extra=role=admin")]
    [InlineData("get", "pods", "--as-user-extra", "role=admin")]
    [InlineData("get", "pods", "--as_user_extra=role=admin")]
    [InlineData("get", "pods", "--AS-USER-EXTRA=role=admin")]
    public void KubectlArgs_RejectsAsUserExtra(params string[] args)
    {
        Assert.NotNull(KubectlArgs.Validate(args));
        Assert.False(KubectlArgs.IsReadOnly(args));
    }

    [Fact]
    public void KubectlArgs_AllowsNormalGetPods()
    {
        Assert.Null(KubectlArgs.Validate(new[] { "get", "pods", "-n", "default" }));
    }

    // --- Fix 3: ClusterTransportRisks YAML 1.1 truthy booleans ---

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("Yes")]
    [InlineData("y")]
    [InlineData("Y")]
    [InlineData("on")]
    [InlineData("ON")]
    [InlineData("  yes  ")]
    public void Kubeconfig_ClusterTransportRisks_DetectsYaml11TruthyInsecureSkipTlsVerify(string value)
    {
        var yaml = KubeYamlWithUser("    token: abc\n", $"    insecure-skip-tls-verify: \"{value}\"\n");
        var doc = Kubeconfig.Load(yaml);
        var risks = Kubeconfig.ClusterTransportRisks(doc, "ctx1");
        Assert.Contains("insecure-skip-tls-verify=true", risks);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("no")]
    [InlineData("n")]
    [InlineData("off")]
    [InlineData("")]
    public void Kubeconfig_ClusterTransportRisks_IgnoresFalsyInsecureSkipTlsVerify(string value)
    {
        var yaml = KubeYamlWithUser("    token: abc\n", $"    insecure-skip-tls-verify: \"{value}\"\n");
        var doc = Kubeconfig.Load(yaml);
        var risks = Kubeconfig.ClusterTransportRisks(doc, "ctx1");
        Assert.DoesNotContain("insecure-skip-tls-verify=true", risks);
    }

    // --- Fix 4: ImportMerge.IsValidAddress ASCII-only alphanumeric ---

    [Theory]
    [InlineData("example.com")]
    [InlineData("server-01.internal_corp.local")]
    [InlineData("10.0.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[2001:db8::1]")]
    public void ImportMerge_IsValidAddress_AcceptsValidAsciiAddresses(string addr)
    {
        Assert.True(ImportMerge.IsValidAddress(addr));
    }

    [Theory]
    [InlineData("еxample.com")] // Cyrillic 'е' (U+0435)
    [InlineData("аррӏе.com")]   // Cyrillic homoglyphs
    [InlineData("서버.example.com")]
    [InlineData("host name")]
    [InlineData("user@host")]
    [InlineData("")]
    public void ImportMerge_IsValidAddress_RejectsNonAsciiAndInvalidAddresses(string addr)
    {
        Assert.False(ImportMerge.IsValidAddress(addr));
    }

    // --- Fix 5: Kubeconfig.ReadContexts deduplicates context names (first match wins) ---

    [Fact]
    public void Kubeconfig_ReadContexts_DeduplicatesContextNamesFirstMatchWins()
    {
        var yaml =
            "apiVersion: v1\n" +
            "kind: Config\n" +
            "clusters:\n" +
            "- name: c1\n" +
            "  cluster:\n" +
            "    server: https://first.example.com\n" +
            "- name: c2\n" +
            "  cluster:\n" +
            "    server: https://second.example.com\n" +
            "users:\n" +
            "- name: u1\n" +
            "  user:\n" +
            "    token: t1\n" +
            "contexts:\n" +
            "- name: dup\n" +
            "  context:\n" +
            "    cluster: c1\n" +
            "    user: u1\n" +
            "- name: dup\n" +
            "  context:\n" +
            "    cluster: c2\n" +
            "    user: u1\n" +
            "- name: nullfirst\n" +
            "  context: null\n" +
            "- name: nullfirst\n" +
            "  context:\n" +
            "    cluster: c2\n" +
            "    user: u1\n" +
            "- name: unique\n" +
            "  context:\n" +
            "    cluster: c2\n" +
            "    user: u1\n";

        var doc = Kubeconfig.Load(yaml);
        var contexts = Kubeconfig.ReadContexts(doc);

        Assert.Equal(2, contexts.Count);
        Assert.Equal("dup", contexts[0].Name);
        Assert.Equal("c1", contexts[0].Cluster);
        Assert.Equal("https://first.example.com", contexts[0].Server);
        Assert.Equal("unique", contexts[1].Name);
        Assert.Equal("c2", contexts[1].Cluster);
    }
}
