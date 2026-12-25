using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit16CloudK8sImportTests
{
    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // --- CKI-01: Kubectl.CommandExists rejects UNC / NT device / file: URL ---

    [Theory]
    [InlineData(@"\\server\share\plugin.exe")]
    [InlineData(@"  \\server\share\plugin.exe  ")]
    [InlineData(@"//server/share/plugin.exe")]
    [InlineData(@"\??\C:\tools\plugin.exe")]
    [InlineData(@"/??/C:/tools/plugin.exe")]
    [InlineData(@"\??/C:/tools/plugin.exe")]
    [InlineData(@"/??\C:\tools\plugin.exe")]
    [InlineData(@"file:///C:/tools/plugin.exe")]
    [InlineData(@"FILE:\\server\share\plugin.exe")]
    [InlineData(@"   ")]
    public void Kubectl_CommandExists_RejectsUnsafePaths(string cmd)
    {
        Assert.False(Kubectl.CommandExists(cmd));
    }

    [Fact]
    public void Kubectl_CommandExists_IgnoresQuotedEmptyPathEntry()
    {
        var saved = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", "\"\"");
            Assert.False(Kubectl.CommandExists("definitely-nonexistent-audit16-plugin-xyz"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", saved);
        }
    }

    [Fact]
    public void KubectlArgs_ProtectedDirs_IncludesTempDataDir()
    {
        var tempFile = Path.Combine(ClaudeGuard.TempDataDir, "secret.yaml");
        Assert.NotNull(KubectlArgs.FileArgReason(tempFile));
    }

    // --- CKI-04: KubeFileGuard blocks custom CloudPaths and AWS sibling credentials ---

    [Fact]
    public void KubeFileGuard_BlocksCustomCloudPathsAndAwsSiblingCredentials()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-audit16-kfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var awsDir = Path.Combine(tempRoot, "aws-custom");
        Directory.CreateDirectory(awsDir);
        var awsConfig = Path.Combine(awsDir, "config");
        var awsCreds = Path.Combine(awsDir, "credentials");
        var gcpAdc = Path.Combine(tempRoot, "my-gcp-adc.json");
        var azureDir = Path.Combine(tempRoot, "my-azure");
        Directory.CreateDirectory(azureDir);
        var azureProfile = Path.Combine(azureDir, "azureProfile.json");
        var dataDir = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(dataDir);

        File.WriteAllText(awsConfig, "");
        File.WriteAllText(awsCreds, "");
        File.WriteAllText(gcpAdc, "{}");
        File.WriteAllText(azureProfile, "{}");

        var cloudPaths = SettingsStore.Current.CloudPaths;
        var saved = new Dictionary<string, string>(cloudPaths, StringComparer.OrdinalIgnoreCase);
        try
        {
            cloudPaths["Aws"] = awsConfig;
            cloudPaths["Gcp"] = gcpAdc;
            cloudPaths["Azure"] = azureDir;

            Assert.NotNull(KubeFileGuard.Blocked(awsConfig, awsConfig, dataDir, dataDir, "certificate-authority", tempRoot));
            Assert.NotNull(KubeFileGuard.Blocked(awsCreds, awsCreds, dataDir, dataDir, "certificate-authority", tempRoot));
            Assert.NotNull(KubeFileGuard.Blocked(gcpAdc, gcpAdc, dataDir, dataDir, "client-key", tempRoot));
            Assert.NotNull(KubeFileGuard.Blocked(azureProfile, azureProfile, dataDir, dataDir, "client-certificate", tempRoot));

            var unrelated = Path.Combine(tempRoot, "ca.crt");
            File.WriteAllText(unrelated, "ca");
            Assert.Null(KubeFileGuard.Blocked(unrelated, unrelated, dataDir, dataDir, "certificate-authority", tempRoot));
        }
        finally
        {
            cloudPaths.Clear();
            foreach (var kv in saved) cloudPaths[kv.Key] = kv.Value;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void KubeFileGuard_SkipsRelativeRootUncCloudPathsAndBlocksAwsSharedCredsEnv()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-audit16-kfg-env-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var dataDir = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(dataDir);
        var envCreds = Path.Combine(tempRoot, "env-aws-credentials");
        var unrelated = Path.Combine(tempRoot, "ca.crt");
        File.WriteAllText(envCreds, "");
        File.WriteAllText(unrelated, "ca");

        var cloudPaths = SettingsStore.Current.CloudPaths;
        var savedPaths = new Dictionary<string, string>(cloudPaths, StringComparer.OrdinalIgnoreCase);
        var savedEnv = Environment.GetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE");
        try
        {
            cloudPaths["Aws"] = @"relative\aws-config";
            cloudPaths["Gcp"] = Path.GetPathRoot(tempRoot) ?? @"C:\";
            cloudPaths["Azure"] = @"\\example-invalid-unc\share\azure";
            Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", envCreds);

            Assert.NotNull(KubeFileGuard.Blocked(envCreds, envCreds, dataDir, dataDir, "certificate-authority", tempRoot));
            Assert.Null(KubeFileGuard.Blocked(unrelated, unrelated, dataDir, dataDir, "certificate-authority", tempRoot));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", savedEnv);
            cloudPaths.Clear();
            foreach (var kv in savedPaths) cloudPaths[kv.Key] = kv.Value;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // --- CKI-05: TencentProvider.RequirePage & GcpProvider.ParseGkeClusters ---

    [Fact]
    public void TencentProvider_RequirePage_AcceptsValidArrayOrNullWhenZero()
    {
        var okArray = ParseJson("""{"TotalCount":1,"InstanceSet":[{"InstanceId":"ins-1"}]}""");
        var res1 = TencentProvider.RequirePage(okArray, "InstanceSet");
        Assert.Equal(1, res1.GetProperty("TotalCount").GetInt32());

        var okNullZero = ParseJson("""{"TotalCount":0,"Clusters":null}""");
        var res2 = TencentProvider.RequirePage(okNullZero, "Clusters");
        Assert.Equal(0, res2.GetProperty("TotalCount").GetInt32());
    }

    [Theory]
    [InlineData("""{"InstanceSet":[]}""")]
    [InlineData("""{"TotalCount":"1","InstanceSet":[]}""")]
    [InlineData("""{"TotalCount":-1,"InstanceSet":[]}""")]
    [InlineData("""{"TotalCount":0}""")]
    [InlineData("""{"TotalCount":1,"InstanceSet":null}""")]
    [InlineData("""{"TotalCount":1,"InstanceSet":{}}""")]
    public void TencentProvider_RequirePage_RejectsInvalidPage(string json)
    {
        var el = ParseJson(json);
        Assert.Throws<InvalidOperationException>(() => TencentProvider.RequirePage(el, "InstanceSet"));
    }

    [Fact]
    public void GcpProvider_ParseGkeClusters_EmptyNameSetsUnexpectedErrors()
    {
        var el = ParseJson("""
        {
          "clusters": [
            { "name": "", "location": "asia-northeast3", "endpoint": "1.2.3.4", "status": "RUNNING" }
          ]
        }
        """);
        var result = GcpProvider.ParseGkeClusters(el, "my-proj");
        Assert.Empty(result.Items);
        Assert.NotEmpty(result.Errors);
        Assert.Empty(result.ProtectedIds);
        Assert.True(result.HasUnexpectedErrors);
    }

    // --- CKI-06: CloudProviders.Http.MaxResponseContentBufferSize ---

    [Fact]
    public void CloudProviders_Http_Has64MbBufferCap()
    {
        Assert.Equal(64 * 1024 * 1024, CloudProviders.Http.MaxResponseContentBufferSize);
    }

    // --- CKI-07: TableImport caps & inline CR/CRLF handling ---

    [Fact]
    public void TableImport_RejectsInputOverMaxChars()
    {
        var huge = new string('a', TableImport.MaxChars + 1);
        var result = TableImport.Parse(huge);
        Assert.Empty(result.Hosts);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void TableImport_HandlesCrAndCrLfInlineAndCapsColumns()
    {
        var headerCols = new List<string> { "name", "address" };
        for (int i = 0; i < TableImport.MaxColumns + 10; i++) headerCols.Add($"extra{i}");
        var row1 = new List<string> { "web01", "10.0.0.1" };
        for (int i = 0; i < TableImport.MaxColumns + 10; i++) row1.Add($"\"val,with\r\nnewline{i}\"");
        var row2 = new List<string> { "web02", "10.0.0.2" };
        var text = string.Join(",", headerCols) + "\r\n" + string.Join(",", row1) + "\r" + string.Join(",", row2);

        var result = TableImport.Parse(text);
        Assert.Equal(2, result.Hosts.Count);
        Assert.Equal("web01", result.Hosts[0].Name);
        Assert.Equal("10.0.0.1", result.Hosts[0].Address);
        Assert.Equal("web02", result.Hosts[1].Name);
        Assert.Equal("10.0.0.2", result.Hosts[1].Address);
    }

    [Fact]
    public void TableImport_CapsMetadataLength()
    {
        var longNote = new string('n', ImportMerge.MaxMetadataLength + 500);
        var longGroup = new string('g', ImportMerge.MaxMetadataLength + 500);
        var csv = $"name,address,group,note\nweb01,10.0.0.1,{longGroup},{longNote}\n";

        var result = TableImport.Parse(csv);
        var host = Assert.Single(result.Hosts);
        Assert.True((host.Note?.Length ?? 0) <= ImportMerge.MaxMetadataLength);
        Assert.True((host.Group?.Length ?? 0) <= ImportMerge.MaxMetadataLength);
    }

    [Fact]
    public void TableImport_CapsSlashHeavyGroupAndAddressUserHost()
    {
        var slashGroup = string.Join("/", Enumerable.Repeat("g", ImportMerge.MaxMetadataLength));
        var longUser = new string('u', ImportMerge.MaxMetadataLength + 100);
        var longHost = new string('h', ImportMerge.MaxMetadataLength + 100);
        var csv = $"address,group\n{longUser}@{longHost},{slashGroup}\n";

        var result = TableImport.Parse(csv);
        var host = Assert.Single(result.Hosts);
        Assert.True((host.Group?.Length ?? 0) <= ImportMerge.MaxMetadataLength);
        Assert.True((host.Username?.Length ?? 0) <= ImportMerge.MaxMetadataLength);
        Assert.True(host.Name.Length <= ImportMerge.MaxMetadataLength);
    }

    [Fact]
    public void TableImport_StopsPastMaxRowsWithWarning()
    {
        var sb = new StringBuilder();
        sb.Append("name,address\n");
        for (int i = 0; i < TableImport.MaxRows + 5; i++)
            sb.Append("h").Append(i).Append(",10.0.0.1\n");

        var result = TableImport.Parse(sb.ToString());
        Assert.Equal(TableImport.MaxHosts, result.Hosts.Count);
        Assert.Contains(result.Warnings, w => w.Contains(TableImport.MaxRows.ToString()) || w.Contains("50000"));
    }

    // --- CKI-03: SshConfigImport.Glob & AnsibleInventoryImport skip blocked dirs ---

    [Fact]
    public void SshConfigImport_Glob_SkipsBlockedDirAndFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit16-ssh-" + Guid.NewGuid().ToString("N"));
        var blockedDir = Path.Combine(root, "secret");
        var allowedDir = Path.Combine(root, "ok");
        Directory.CreateDirectory(blockedDir);
        Directory.CreateDirectory(allowedDir);
        var blockedFile = Path.Combine(blockedDir, "a.conf");
        var allowedFile = Path.Combine(allowedDir, "b.conf");
        File.WriteAllText(blockedFile, "Host secret-host\n  HostName 10.0.0.99\n");
        File.WriteAllText(allowedFile, "Host ok-host\n  HostName 10.0.0.1\n");

        var checkedPaths = new List<string>();
        try
        {
            var cfg = $"Include {blockedDir.Replace('\\', '/')}/*.conf\nInclude {allowedDir.Replace('\\', '/')}/*.conf\n";
            var result = SshConfigImport.Parse(cfg, root, blockPath: p =>
            {
                checkedPaths.Add(p);
                return p.Contains("secret", StringComparison.OrdinalIgnoreCase) ? "blocked" : null;
            });

            Assert.DoesNotContain(result.Hosts, h => h.Name == "secret-host");
            Assert.Contains(result.Hosts, h => h.Name == "ok-host");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnsibleInventoryImport_SkipsBlockedVarsDirsAndSubdir()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit16-ans-" + Guid.NewGuid().ToString("N"));
        var groupVars = Path.Combine(root, "group_vars");
        var subDir = Path.Combine(groupVars, "web");
        Directory.CreateDirectory(subDir);
        var invFile = Path.Combine(root, "hosts.ini");
        File.WriteAllText(invFile, "[web]\nweb01 ansible_host=10.0.0.1\n");
        File.WriteAllText(Path.Combine(subDir, "vars.yml"), "ansible_user: from_blocked_subdir\n");

        try
        {
            var result = AnsibleInventoryImport.Parse(
                "[web]\nweb01 ansible_host=10.0.0.1\n",
                varsDir: root,
                blockPath: p => p.EndsWith(Path.Combine("group_vars", "web"), StringComparison.OrdinalIgnoreCase) ? "blocked" : null);

            var host = Assert.Single(result.Hosts);
            Assert.NotEqual("from_blocked_subdir", host.Username);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
