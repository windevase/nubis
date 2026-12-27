using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit17CloudK8sImportTests
{
    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string NewTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nubis-audit17-{tag}-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    // --- K1: TableImport.SplitAddress strips URL userinfo passwords ---

    [Fact]
    public void K1_TableImport_StripsUserinfoPasswordsAndWarns()
    {
        var csv = "name,address\n" +
                  "srv1,ssh://root:S3cr3tP@ss!@10.0.0.7:2222/extra?foo=bar#frag\n" +
                  "srv2,deploy:Secret123@10.0.0.8\n" +
                  "srv3,:onlypass@10.0.0.9\n" +
                  "srv4,ssh://[::1]:2222/path?a=1#b\n";

        var result = TableImport.Parse(csv);

        Assert.Equal(4, result.Hosts.Count);
        Assert.Contains(result.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));

        var h1 = result.Hosts[0];
        Assert.Equal("10.0.0.7", h1.Address);
        Assert.Equal(2222, h1.Port);
        Assert.Equal("root", h1.Username);
        Assert.Equal(Protocol.Ssh, h1.Protocol);
        Assert.DoesNotContain("S3cr3t", h1.Username ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S3cr3t", h1.Address, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S3cr3t", h1.Name, StringComparison.OrdinalIgnoreCase);

        var h2 = result.Hosts[1];
        Assert.Equal("10.0.0.8", h2.Address);
        Assert.Equal("deploy", h2.Username);
        Assert.DoesNotContain("Secret123", h2.Username ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret123", h2.Address, StringComparison.OrdinalIgnoreCase);

        var h3 = result.Hosts[2];
        Assert.Equal("10.0.0.9", h3.Address);
        Assert.Null(h3.Username);
        Assert.DoesNotContain("onlypass", h3.Address, StringComparison.OrdinalIgnoreCase);

        var h4 = result.Hosts[3];
        Assert.Equal("::1", h4.Address);
        Assert.Equal(2222, h4.Port);
    }

    [Fact]
    public void K1_TableImport_PreservesPasswordWithSlashHashAndHandlesQueryAt()
    {
        var csv = "name,address\n" +
                  "p1,ssh://admin:MyS3cret#1@10.0.0.7:2222\n" +
                  "p2,ssh://admin:MyS3cret/1@10.0.0.7\n" +
                  "p3,ssh://root:P@ss.io#1@10.0.0.7\n";
        var r = TableImport.Parse(csv);
        Assert.Equal(3, r.Hosts.Count);
        Assert.Contains(r.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("10.0.0.7", r.Hosts[0].Address);
        Assert.Equal(2222, r.Hosts[0].Port);
        Assert.Equal("admin", r.Hosts[0].Username);
        Assert.DoesNotContain("MyS3cret", r.Hosts[0].Address, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("10.0.0.7", r.Hosts[1].Address);
        Assert.Equal("admin", r.Hosts[1].Username);
        Assert.DoesNotContain("MyS3cret", r.Hosts[1].Address, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("10.0.0.7", r.Hosts[2].Address);
        Assert.Equal("root", r.Hosts[2].Username);
        Assert.DoesNotContain("P@ss", r.Hosts[2].Address, StringComparison.OrdinalIgnoreCase);

        var queryAt = TableImport.Parse("name,address\nq1,10.0.0.7:2222/path?mail=ops@corp.com\n");
        var qh = Assert.Single(queryAt.Hosts);
        Assert.Equal("10.0.0.7", qh.Address);
        Assert.Equal(2222, qh.Port);
        Assert.Null(qh.Username);
        Assert.DoesNotContain(queryAt.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    // --- K2: KubectlArgs.IsProtectedPath & ProtectedDirs bypasses ---

    [Theory]
    [InlineData(@"\??/UNC/198.51.100.10/share/a.yaml")]
    [InlineData(@"/??\C:\Users\me\a.yaml")]
    [InlineData(@"  \\198.51.100.10\share\a.yaml  ")]
    [InlineData(@"\\localhost\c$\Windows\win.ini")]
    [InlineData(@"\\.\C:\Windows\win.ini")]
    public void K2_KubectlArgs_RejectsDeviceAndUncPaths(string path)
    {
        Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", path }));
    }

    [Fact]
    public void K2_KubectlArgs_RejectsCustomAwsSiblingCredentialsAndEnvOverride()
    {
        var temp = NewTempDir("k2");
        var savedAwsCfg = Environment.GetEnvironmentVariable("AWS_CONFIG_FILE");
        var savedAwsCreds = Environment.GetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE");
        var hadCloudPath = SettingsStore.Current.CloudPaths.TryGetValue(nameof(CloudProvider.Aws), out var oldAwsPath);
        try
        {
            var awsDir = Path.Combine(temp, "custom-aws");
            Directory.CreateDirectory(awsDir);
            var awsConfig = Path.Combine(awsDir, "config");
            var awsCreds = Path.Combine(awsDir, "credentials");
            var envCreds = Path.Combine(temp, "env-creds-file");
            File.WriteAllText(awsConfig, "[default]\n");
            File.WriteAllText(awsCreds, "[default]\n");
            File.WriteAllText(envCreds, "[default]\n");

            SettingsStore.Current.CloudPaths[nameof(CloudProvider.Aws)] = awsConfig;
            Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", awsConfig);
            Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", envCreds);

            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", awsCreds }));
            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", envCreds }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", savedAwsCfg);
            Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", savedAwsCreds);
            if (hadCloudPath && oldAwsPath != null) SettingsStore.Current.CloudPaths[nameof(CloudProvider.Aws)] = oldAwsPath;
            else SettingsStore.Current.CloudPaths.Remove(nameof(CloudProvider.Aws));
            TryDeleteDir(temp);
        }
    }

    // --- K3: Kubectl.Locate CWD hijacking & SMB/device-path bypass ---

    [Fact]
    public void K3_Kubectl_Locate_BlocksCwdAndUncAndDevicePaths()
    {
        var temp = NewTempDir("k3");
        var savedDir = Environment.CurrentDirectory;
        var savedPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            File.WriteAllText(Path.Combine(temp, "kubectl.exe"), "");
            Environment.CurrentDirectory = temp;
            Environment.SetEnvironmentVariable("PATH", "\"\" ;");

            // null 도 제대로 된 결과다 (환경과 무관): 현재 폴더에 심은 kubectl.exe 를 고르면 null 이 아니어서 실패한다
            var found = Kubectl.Locate();
            Assert.True(found == null || !string.Equals(Path.GetFullPath(found), Path.GetFullPath(Path.Combine(temp, "kubectl.exe")), StringComparison.OrdinalIgnoreCase));

            Assert.Null(Kubectl.Locate("kubectl.exe"));
            Assert.Null(Kubectl.Locate(@" \\198.51.100.10\share\kubectl.exe"));
            Assert.Null(Kubectl.Locate(@"\??/UNC/198.51.100.10/share/kubectl.exe"));
            Assert.Null(Kubectl.Locate(@"/??\C:\Windows\System32\kubectl.exe"));
            Assert.Null(Kubectl.Locate("file:///C:/tools/kubectl.exe"));
        }
        finally
        {
            Environment.CurrentDirectory = savedDir;
            Environment.SetEnvironmentVariable("PATH", savedPath);
            TryDeleteDir(temp);
        }
    }

    // --- K4: KubeFileGuard OCI secrets, broad baseDir, credential names ---

    [Fact]
    public void K4_KubeFileGuard_BlocksCustomOciKeyFileAndNpmrcWithUserProfileBaseDir()
    {
        var temp = NewTempDir("k4");
        var savedOciEnv = Environment.GetEnvironmentVariable("OCI_CLI_CONFIG_FILE");
        try
        {
            var ociCfgDir = Path.Combine(temp, "my-oci");
            var ociKeyDir = Path.Combine(temp, "separate-keys");
            Directory.CreateDirectory(ociCfgDir);
            Directory.CreateDirectory(ociKeyDir);
            var keyFile = Path.Combine(ociKeyDir, "api_key.pem");
            var cfgFile = Path.Combine(ociCfgDir, "config");
            File.WriteAllText(keyFile, "dummy");
            File.WriteAllText(cfgFile, $"[DEFAULT]\nkey_file={keyFile}\n");

            Environment.SetEnvironmentVariable("OCI_CLI_CONFIG_FILE", cfgFile);

            Assert.True(KubeFileGuard.IsCustomOciSecretPath(keyFile, keyFile));
            Assert.NotNull(KubeFileGuard.Blocked(keyFile, keyFile, Path.Combine(temp, "data"), null, "client-key", temp));

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var npmrc = Path.Combine(home, ".npmrc");
            Assert.NotNull(KubeFileGuard.Blocked(npmrc, npmrc, Path.Combine(temp, "data"), null, "tokenFile", home));

            var usersRoot = Path.GetDirectoryName(home);
            var appDataParent = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            var tempRoot = Path.GetTempPath();
            var dataDir = Path.Combine(temp, "data");
            var tempToken = Path.Combine(tempRoot, "audit17-token");
            if (!string.IsNullOrEmpty(usersRoot))
                Assert.NotNull(KubeFileGuard.Blocked(Path.Combine(usersRoot, "token"), Path.Combine(usersRoot, "token"), dataDir, null, "tokenFile", usersRoot));
            if (!string.IsNullOrEmpty(appDataParent))
                Assert.NotNull(KubeFileGuard.Blocked(Path.Combine(appDataParent, "token"), Path.Combine(appDataParent, "token"), dataDir, null, "tokenFile", appDataParent));
            Assert.NotNull(KubeFileGuard.Blocked(tempToken, tempToken, dataDir, null, "tokenFile", tempRoot));
            Assert.Null(KubeFileGuard.Blocked(Path.Combine(temp, "token"), Path.Combine(temp, "token"), dataDir, null, "tokenFile", temp));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OCI_CLI_CONFIG_FILE", savedOciEnv);
            TryDeleteDir(temp);
        }
    }

    // --- K5: GcpProvider.ParseGkeClusters JSON shape validation & AddInstances ---

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"clusters\": null}")]
    [InlineData("{\"clusters\": {}}")]
    [InlineData("{\"missingZones\": \"us-central1-a\"}")]
    public void K5_ParseGkeClusters_ThrowsOnInvalidShape(string json)
    {
        Assert.Throws<InvalidOperationException>(() => GcpProvider.ParseGkeClusters(ParseJson(json), "proj"));
    }

    [Fact]
    public void K5_ParseGkeClusters_EmptyObjectReturnsEmptyAndAddInstancesHandlesNullBootAndNonStringLicense()
    {
        var empty = GcpProvider.ParseGkeClusters(ParseJson("{}"), "proj");
        Assert.Empty(empty.Items);
        Assert.Empty(empty.Errors);

        var scope = ParseJson("""
            {
              "instances": [
                {
                  "id": "123",
                  "name": "vm-1",
                  "status": "RUNNING",
                  "zone": "https://www.googleapis.com/compute/v1/projects/p/zones/us-central1-a",
                  "disks": [
                    { "boot": null },
                    { "boot": true, "licenses": [ 42, "projects/ubuntu-os-cloud/global/licenses/ubuntu-2204-lts" ] }
                  ]
                }
              ]
            }
            """);
        var result = new List<CloudInstance>();
        var errors = new List<string>();
        GcpProvider.AddInstances(scope, result, errors);

        var inst = Assert.Single(result);
        Assert.Equal("123", inst.InstanceId);
        Assert.Equal("ubuntu-2204-lts", inst.Os);
    }

    // --- K6: K8sCluster.NamespaceOrDefault & Kubeconfig.CopyContext RFC 1123 validation ---

    [Fact]
    public void K6_InvalidContextNamespaceIsIgnoredAndOmitted()
    {
        const string yaml =
            "apiVersion: v1\n" +
            "kind: Config\n" +
            "clusters:\n" +
            "- name: c1\n" +
            "  cluster:\n" +
            "    server: https://k8s.example.com\n" +
            "users:\n" +
            "- name: u1\n" +
            "  user:\n" +
            "    token: dummy\n" +
            "contexts:\n" +
            "- name: ctx1\n" +
            "  context:\n" +
            "    cluster: c1\n" +
            "    user: u1\n" +
            "    namespace: \"BAD_NS\u202E\"\n";

        var doc = Kubeconfig.Load(yaml);
        var rawNs = Kubeconfig.ContextNamespace(yaml, "ctx1");
        Assert.Equal("", K8sCluster.ImportedNamespace(rawNs));

        var cluster = new K8sCluster
        {
            Name = "test",
            ContextName = "ctx1",
            DefaultNamespace = K8sCluster.ImportedNamespace(rawNs),
            Kubeconfig = yaml,
        };
        Assert.Equal("", cluster.DefaultNamespace);
        Assert.Equal("default", cluster.NamespaceOrDefault);

        var extracted = Kubeconfig.Extract(doc, "ctx1", baseDir: null);
        Assert.Null(Kubeconfig.ContextNamespace(extracted, "ctx1"));
    }

    // --- K7: CloudStore.Load & K8sStore null element/field normalization ---

    [Fact]
    public void K7_CloudStoreAndK8sStore_NormalizeNullElementsAndFields()
    {
        var temp = NewTempDir("k7");
        var cloudFile = CloudStore.FilePath;
        var k8sFile = K8sStore.FilePath;
        var cloudBackup = Path.Combine(temp, "cloud.bak");
        var k8sBackup = Path.Combine(temp, "k8s.bak");
        bool hadCloud = File.Exists(cloudFile);
        bool hadK8s = File.Exists(k8sFile);
        try
        {
            if (hadCloud) File.Copy(cloudFile, cloudBackup, overwrite: true);
            if (hadK8s) File.Copy(k8sFile, k8sBackup, overwrite: true);

            SafeFile.WriteProtected(cloudFile, """[null, {"Name": null, "DisplayName": null, "DefaultUsername": null, "HiddenInstances": [null, "i-1"]}]""");
            var profiles = CloudStore.Load();
            var p = Assert.Single(profiles);
            Assert.Equal("", p.Name);
            Assert.Equal("", p.DisplayName);
            Assert.Equal("", p.DefaultUsername);
            Assert.Equal(new[] { "i-1" }, p.HiddenInstances);
            Assert.NotNull(p.MissCounts);

            SafeFile.WriteProtected(k8sFile, """[null, {"Name": null, "Group": null, "ContextName": null, "Endpoint": null, "DefaultNamespace": null, "Version": null}]""");
            K8sStore.ResetForTests();
            var clusters = K8sStore.All();
            var c = Assert.Single(clusters);
            Assert.Equal("", c.Name);
            Assert.Equal("", c.Group);
            Assert.Equal("", c.ContextName);
            Assert.Equal("", c.Endpoint);
            Assert.Equal("", c.DefaultNamespace);
            Assert.Equal("", c.Version);
        }
        finally
        {
            if (hadCloud) File.Copy(cloudBackup, cloudFile, overwrite: true);
            else if (File.Exists(cloudFile)) File.Delete(cloudFile);
            if (hadK8s) File.Copy(k8sBackup, k8sFile, overwrite: true);
            else if (File.Exists(k8sFile)) File.Delete(k8sFile);
            K8sStore.ResetForTests();
            TryDeleteDir(temp);
        }
    }

    // --- K8: SshConfigImport skips Include inside ignored Match blocks ---

    [Fact]
    public void K8_SshConfigImport_SkipsIncludeInsideMatchBlock()
    {
        var temp = NewTempDir("k8");
        try
        {
            var subPath = Path.Combine(temp, "sub.conf");
            File.WriteAllText(subPath, "Host leaked-host\n  HostName 10.0.0.55\n  User wronguser\n");

            var main = "Match host example.com\n" +
                       "  Include sub.conf\n" +
                       "  User wronguser\n" +
                       "Host real-host\n" +
                       "  HostName 10.0.0.10\n";

            var result = SshConfigImport.Parse(main, baseDir: temp);
            var h = Assert.Single(result.Hosts);
            Assert.Equal("real-host", h.Name);
            Assert.Null(h.Username);
            Assert.DoesNotContain(result.Hosts, x => x.Name == "leaked-host" || x.Username == "wronguser");
        }
        finally
        {
            TryDeleteDir(temp);
        }
    }
}
