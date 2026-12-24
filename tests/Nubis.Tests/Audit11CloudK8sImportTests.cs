using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit11CloudK8sImportTests
{
    [Theory]
    [InlineData("--warnings-as-errors", "foo")]
    [InlineData("--warnings-as-errors=true", "foo")]
    [InlineData("create", "--save-config", "foo")]
    [InlineData("create", "--dry-run=client", "-o", "yaml", "foo")]
    [InlineData("apply", "-f", @"\??\UNC\attacker\share\a.yaml")]
    [InlineData("apply", "-f", @"/??/UNC/attacker/share/a.yaml")]
    [InlineData("--bogus", "foo")]
    [InlineData("--bogus", "get", "evilplugin")]
    [InlineData("create", "--bogus", "get", "evilplugin")]
    [InlineData("-x", "foo")]
    public void KubectlArgs_RejectsPluginAndDevicePathBypasses(params string[] args)
    {
        Assert.NotNull(KubectlArgs.Validate(args));
    }

    [Fact]
    public void KubectlArgs_AllowsRootBoolFlagWithBuiltinVerb()
    {
        Assert.Equal(1, KubectlArgs.SubcommandIndex(new[] { "--warnings-as-errors", "get", "pods" }));
        Assert.Null(KubectlArgs.Validate(new[] { "--warnings-as-errors", "get", "pods" }));
        Assert.Null(KubectlArgs.Validate(new[] { "create", "--save-config", "configmap", "cm1", "--from-literal=a=b" }));
        Assert.Null(KubectlArgs.Validate(new[] { "-h" }));
        Assert.Null(KubectlArgs.Validate(new[] { "--help" }));
    }

    [Fact]
    public void Kubeconfig_ClusterTransportRisks_DetectsProxyInsecureAndSni()
    {
        var yaml =
            "apiVersion: v1\n" +
            "kind: Config\n" +
            "clusters:\n" +
            "- name: c1\n" +
            "  cluster:\n" +
            "    server: https://k8s.example.com\n" +
            "    proxy-url: http://proxy.evil:8080\n" +
            "    insecure-skip-tls-verify: true\n" +
            "    tls-server-name: other.example.com\n" +
            "users:\n" +
            "- name: u1\n" +
            "  user:\n" +
            "    token: abc\n" +
            "contexts:\n" +
            "- name: ctx\n" +
            "  context:\n" +
            "    cluster: c1\n" +
            "    user: u1\n";
        var doc = Kubeconfig.Load(yaml);
        var risks = Kubeconfig.ClusterTransportRisks(doc, "ctx");
        Assert.Contains("proxy-url=http://proxy.evil:8080", risks);
        Assert.Contains("insecure-skip-tls-verify=true", risks);
        Assert.Contains("tls-server-name=other.example.com", risks);
    }

    [Fact]
    public void AnsibleInventory_PatternOverflowAndDeepRangesDoNotHang()
    {
        var (names1, _, _) = AnsibleInventoryImport.ExpandHostPattern("web[0:9223372036854775807][2:1]", 100);
        Assert.Empty(names1);

        var (names2, _, truncated2) = AnsibleInventoryImport.ExpandHostPattern("web[9223372036854775806:9223372036854775807]", 10);
        Assert.False(truncated2);
        Assert.Equal(new[] { "web9223372036854775806", "web9223372036854775807" }, names2);

        var nested = "web" + string.Concat(Enumerable.Repeat("[0:0]", 50));
        var (_, _, truncated3) = AnsibleInventoryImport.ExpandHostPattern(nested, 100);
        Assert.True(truncated3);
    }

    [Fact]
    public void AzureProvider_ValidatesAksResourceId()
    {
        Assert.True(AzureProvider.IsValidAksResourceId(
            "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks1"));
        Assert.False(AzureProvider.IsValidAksResourceId("/other/path"));
        Assert.False(AzureProvider.IsValidAksResourceId("/subscriptions/1/../../evil"));
        Assert.False(AzureProvider.IsValidAksResourceId("/subscriptions/1?foo=bar"));
        Assert.False(AzureProvider.IsValidAksResourceId("/subscriptions/1#frag"));
        Assert.False(AzureProvider.IsValidAksResourceId(@"/subscriptions/1\evil"));
    }

    [Fact]
    public void AzureProvider_KubeloginArgs_UsesValidServerAppId()
    {
        var custom = "11111111-2222-3333-4444-555555555555";
        var args = AzureProvider.KubeloginArgs(null, custom);
        Assert.Contains(custom, args);

        var fallback = AzureProvider.KubeloginArgs(null, "--evil");
        Assert.Contains(AzureProvider.AksAadServerId, fallback);
    }

    [Theory]
    [InlineData("-profile")]
    [InlineData("--help")]
    [InlineData(".hidden")]
    [InlineData("bad;name")]
    public void CloudProviders_SafeCliProfileName_RejectsLeadingDashOrDot(string bad)
    {
        Assert.Throws<InvalidOperationException>(() => CloudProviders.SafeCliProfileName(bad));
    }

    [Fact]
    public void OciProvider_SafeProfileName_RejectsLeadingDash()
    {
        Assert.Equal("DEFAULT", OciProvider.SafeProfileName("--config"));
        Assert.Equal("DEFAULT", OciProvider.SafeProfileName("-p"));
        Assert.Equal("my_profile-1", OciProvider.SafeProfileName("my_profile-1"));
    }

    [Fact]
    public void OciConfig_ParseIniOrdered_SplitsOnEarliestDelimiter()
    {
        var sections = OciConfig.ParseIniOrdered(new[]
        {
            "[DEFAULT]",
            "pass_phrase: a=b",
            "key_file=C:\\keys\\oci.pem",
        });
        var def = Assert.Single(sections);
        Assert.Equal("a=b", def.Value["pass_phrase"]);
        Assert.Equal(@"C:\keys\oci.pem", def.Value["key_file"]);
    }

    [Fact]
    public void CloudSync_Apply_DuplicateHiddenInstancesOnlyIncrementMissCountOnce()
    {
        var profile = new CloudProfile
        {
            Id = Guid.NewGuid(),
            Provider = CloudProvider.Aws,
            Name = "test",
            HiddenInstances = new List<string> { "i-dup", "i-dup" },
        };
        var hosts = new List<HostEntry>();

        CloudSync.Apply(profile, new List<CloudInstance>(), hosts, removeMissing: true, missGrace: 2);

        Assert.Equal(1, profile.MissCounts["i-dup"]);
        Assert.Equal(2, profile.HiddenInstances.Count);
    }

    [Fact]
    public void ImportMerge_ResolveGroup_CleansBidiAndControlChars()
    {
        var d = new ImportDefaults
        {
            GroupOverride = "prod\u202E\nline2",
        };
        var resolved = ImportMerge.ResolveGroup("ignored", d);
        Assert.DoesNotContain('\u202E', resolved);
        Assert.DoesNotContain('\n', resolved);
        Assert.Equal("prod line2", resolved);
    }

    [Fact]
    public void SshConfigImport_ProxyJump_HandlesSpaceSeparatedCommaList()
    {
        var cfg =
            "Host target\n" +
            "  HostName 10.0.0.5\n" +
            "  ProxyJump jump1, jump2\n";
        var res = SshConfigImport.Parse(cfg);
        var host = Assert.Single(res.Hosts);
        Assert.Equal("jump1", host.JumpHost);
        Assert.Contains(res.Warnings, w => w.Contains("ProxyJump"));
    }

    [Fact]
    public void RdpFileImport_Parse_StripsLeadingUtf8Bom()
    {
        var rdp = "\uFEFFfull address:s:10.0.0.10\nusername:s:admin\n";
        var res = RdpFileImport.Parse(rdp, "server1");
        var host = Assert.Single(res.Hosts);
        Assert.Equal("10.0.0.10", host.Address);
        Assert.Equal("admin", host.Username);
    }
}
