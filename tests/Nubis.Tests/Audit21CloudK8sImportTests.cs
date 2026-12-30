using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit21CloudK8sImportTests
{
    private static ImportDefaults Defaults => new() { SshPort = 22, RdpPort = 3389 };

    // ─── 1. KubeFileGuard: IsBroadContainerDir temp/canonical & KUBERC / KUBERC=off ───

    [Fact]
    public void F1_IsBroadContainerDir_Covers_Temp_And_Canonical_Temp()
    {
        var temp = Path.GetTempPath().TrimEnd('\\', '/');
        Assert.True(KubeFileGuard.IsBroadContainerDir(temp));
        var tempFinal = McpHelpers.FinalPath(temp).TrimEnd('\\', '/');
        if (tempFinal.Length > 0)
            Assert.True(KubeFileGuard.IsBroadContainerDir(tempFinal));
        var parent = Path.GetDirectoryName(temp);
        if (!string.IsNullOrEmpty(parent))
            Assert.True(KubeFileGuard.IsBroadContainerDir(parent));
    }

    [Fact]
    public void F1_KubeFileGuard_Blocks_Custom_Kuberc_And_Ignores_Off()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit21-kuberc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var kuberc = Path.Combine(dir, "my-kuberc.yaml");
        File.WriteAllText(kuberc, "apiVersion: kubectl.config.k8s.io/v1alpha1\n");
        var prev = Environment.GetEnvironmentVariable("KUBERC");
        try
        {
            Environment.SetEnvironmentVariable("KUBERC", kuberc);
            Assert.NotNull(KubeFileGuard.Blocked(kuberc, kuberc, AppPaths.DataDir, AppPaths.RootDir, field: "certificate-authority", baseDir: dir));

            Environment.SetEnvironmentVariable("KUBERC", "off");
            Assert.Null(KubeFileGuard.Blocked(kuberc, kuberc, AppPaths.DataDir, AppPaths.RootDir, field: "certificate-authority", baseDir: dir));
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBERC", prev);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── 2. KubectlArgs: custom OCI key_file / security_token_file parent blocked for -R -f ───

    [Fact]
    public void F2_Kubectl_Blocks_Recursive_Read_Of_Custom_Oci_Key_Parent()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit21-oci-" + Guid.NewGuid().ToString("N"));
        var cfgDir = Path.Combine(root, "cfg");
        var keyDir = Path.Combine(root, "keys");
        var tokDir = Path.Combine(root, "tokens");
        Directory.CreateDirectory(cfgDir);
        Directory.CreateDirectory(keyDir);
        Directory.CreateDirectory(tokDir);
        var cfgPath = Path.Combine(cfgDir, "config");
        var keyPath = Path.Combine(keyDir, "oci_api_key.pem");
        var tokPath = Path.Combine(tokDir, "session_token");
        File.WriteAllText(keyPath, "DUMMY");
        File.WriteAllText(tokPath, "DUMMY");
        File.WriteAllText(cfgPath,
            "[DEFAULT]\n" +
            $"key_file={keyPath}\n" +
            $"security_token_file={tokPath}\n");
        var prev = Environment.GetEnvironmentVariable("OCI_CLI_CONFIG_FILE");
        try
        {
            Environment.SetEnvironmentVariable("OCI_CLI_CONFIG_FILE", cfgPath);
            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-R", "-f", keyDir }));
            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-R", "-f", tokDir }));
            Assert.Contains(KubeFileGuard.CustomOciProtectedPaths(), p => string.Equals(p, keyPath, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(KubeFileGuard.CustomOciProtectedPaths(), p => string.Equals(p, tokPath, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OCI_CLI_CONFIG_FILE", prev);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ─── 3. AnsibleInventoryImport: WithDefaultBlock rejects UNC / C:inv, BOM $ANSIBLE_VAULT skipped ───

    [Theory]
    [InlineData(@"\\evil-server\share\vars")]
    [InlineData("C:inv")]
    [InlineData(@"\etc\ansible\vars")]
    public void F3_Ansible_WithDefaultBlock_Rejects_Unc_And_RelativeRooted(string badPath)
    {
        var block = AnsibleInventoryImport.WithDefaultBlock(null, @"C:\safe\inventory");
        Assert.NotNull(block(badPath));
    }

    [Fact]
    public void F3_Ansible_Parse_Skips_Bom_Vault_VarsFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit21-ans-" + Guid.NewGuid().ToString("N"));
        var gvars = Path.Combine(dir, "group_vars");
        Directory.CreateDirectory(gvars);
        try
        {
            var vaultFile = Path.Combine(gvars, "all.yml");
            File.WriteAllText(vaultFile, "\uFEFF  $ANSIBLE_VAULT;1.1;AES256\n303132\n");
            var res = AnsibleInventoryImport.Parse("web01\n", dir);
            Assert.Single(res.Hosts);
            Assert.Contains(res.Warnings, w => w.Contains("Vault", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F3_Ansible_Parse_Always_Applies_DefaultBlock_Even_With_Custom_BlockPath()
    {
        var called = false;
        var res = AnsibleInventoryImport.Parse("web01\n", "C:inv", blockPath: _ => { called = true; return null; });
        Assert.Single(res.Hosts);
        Assert.False(called);
    }

    // ─── 4. OciProvider.Clusters: WithHttps empty / :// in query / OkeEndpoint trim ───

    [Fact]
    public void F4_Oci_WithHttps_And_OkeEndpoint_Hardening()
    {
        Assert.Equal("", OciProvider.WithHttps(""));
        Assert.Equal("", OciProvider.WithHttps("   "));
        Assert.Equal("https://10.0.0.1/path?next=https://other", OciProvider.WithHttps("10.0.0.1/path?next=https://other"));
        Assert.Equal("https://my-host.example.com:6443", OciProvider.WithHttps("https://my-host.example.com:6443"));
        Assert.Equal("http://127.0.0.1:8080", OciProvider.WithHttps("http://127.0.0.1:8080"));
        Assert.Equal("https://[2001:db8::1]?next=https://other", OciProvider.WithHttps("2001:db8::1?next=https://other"));

        using var json = JsonDocument.Parse("""{"endpoints":{"publicEndpoint":"  10.0.0.1:6443  "}}""");
        var (type, host) = OciProvider.OkeEndpoint(json.RootElement);
        Assert.Equal("PUBLIC_ENDPOINT", type);
        Assert.Equal("10.0.0.1:6443", host);
    }

    // ─── 5. OciProvider: VnicIdsByInstance non-int32 nicIndex does not throw ───

    [Fact]
    public void F5_Oci_VnicIdsByInstance_Handles_NonInt32_NicIndex()
    {
        using var json = JsonDocument.Parse("""
        [
          {"lifecycleState":"ATTACHED","instanceId":"inst1","vnicId":"v-big","nicIndex":9999999999999},
          {"lifecycleState":"ATTACHED","instanceId":"inst1","vnicId":"v-float","nicIndex":1.5},
          {"lifecycleState":"ATTACHED","instanceId":"inst1","vnicId":"v-zero","nicIndex":0}
        ]
        """);
        var map = OciProvider.VnicIdsByInstance(json.RootElement.EnumerateArray());
        var ids = map["inst1"];
        Assert.Equal("v-zero", ids[0]);
        Assert.Equal(3, ids.Count);
    }

    // ─── 6. AzureProvider & K8sSync: IPv6 and whitespace normalization ───

    [Fact]
    public void F6_Azure_And_K8sSync_Normalize_Ipv6_And_Trim()
    {
        using var json = JsonDocument.Parse("""
        {"id":"/subscriptions/s/resourceGroups/r/providers/Microsoft.ContainerService/managedClusters/c",
         "name":"c","location":"koreacentral",
         "properties":{"fqdn":"   ","privateFQDN":"  2001:db8::10  ","aadProfile":{}}}
        """);
        var info = AzureProvider.ParseAks(json.RootElement);
        Assert.Equal("2001:db8::10", info.Fqdn);

        var yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c\n  cluster:\n    server: '  https://[2001:db8::10]:443/  '\n    certificate-authority-data: '  Q0E=  '\n" +
            "contexts:\n- name: c\n  context: {cluster: c, user: u}\n";
        var (server, ca) = AzureProvider.ClusterOfKubeconfig(yaml);
        Assert.Equal("https://[2001:db8::10]:443/", server);
        Assert.Equal("Q0E=", ca);

        var cluster = AzureProvider.BuildAksCluster(info, yaml);
        Assert.Equal("https://[2001:db8::10]", cluster.Endpoint);

        Assert.True(K8sSync.SameEndpoint("2001:db8::10", "https://[2001:db8::10]:443/"));
        Assert.True(K8sSync.SameEndpoint("  fe80::1%eth0  ", "https://[fe80::1%25eth0]:443"));
    }

    // ─── 7. Kubeconfig: empty baseDir, BOM tokenFile, UNC exec.command / cmd-path ───

    [Fact]
    public void F7_Kubeconfig_Empty_BaseDir_Does_Not_Fallback_To_Cwd()
    {
        Assert.Null(Kubeconfig.ResolvePath("certs/ca.crt", ""));
        Assert.Null(Kubeconfig.ResolvePath("certs/ca.crt", "   "));

        var yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {exec: {apiVersion: 'client.authentication.k8s.io/v1beta1', command: 'bin/plugin.exe'}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var doc = Kubeconfig.Load(yaml);
        var (_, cmd) = Kubeconfig.ContextAuth(doc, "ctx", "   ");
        Assert.Equal("bin/plugin.exe", cmd);
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(doc, "ctx", ""));
    }

    [Fact]
    public void F7_Kubeconfig_Inlines_TokenFile_With_Bom_Trimmed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit21-tok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tokFile = Path.Combine(dir, "token.txt");
            File.WriteAllText(tokFile, " \uFEFF  my-secret-token  \n");
            var yaml =
                "apiVersion: v1\nkind: Config\n" +
                "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
                "users:\n- name: u1\n  user: {tokenFile: 'token.txt'}\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
            var extracted = Kubeconfig.Extract(yaml, "ctx", dir);
            Assert.Contains("my-secret-token", extracted, StringComparison.Ordinal);
            Assert.DoesNotContain("\uFEFF", extracted, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F7_Kubeconfig_Rejects_Unc_Exec_And_CmdPath()
    {
        var execYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {exec: {apiVersion: 'client.authentication.k8s.io/v1beta1', command: '\\\\srv\\share\\plugin.exe'}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(execYaml, "ctx", null));

        var apYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {auth-provider: {name: gcp, config: {cmd-path: 'file:///C:/bin/gcloud.exe'}}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(apYaml, "ctx", null));
    }

    // ─── 9. ImportMerge: duplicate jump alias excluded & ParseJumpSpec strictness ───

    [Fact]
    public void F9_ImportMerge_Excludes_Duplicate_Jump_Alias_In_Plan()
    {
        var first = new ImportedHost { Name = "bastion-a", Address = "10.0.0.2", Protocol = Protocol.Ssh };
        var dup = new ImportedHost { Name = "bastion-b", Address = "10.0.0.2", Protocol = Protocol.Ssh };
        var app = new ImportedHost { Name = "app", Address = "10.0.0.5", Protocol = Protocol.Ssh, JumpHost = "bastion-b" };

        var plan = ImportMerge.Plan(new[] { first, dup, app }, new List<HostEntry>(), Defaults);
        Assert.Equal(ImportStatus.New, plan.Rows[0].Status);
        Assert.Equal(ImportStatus.Duplicate, plan.Rows[1].Status);
        Assert.Equal(ImportStatus.New, plan.Rows[2].Status);
        Assert.Contains("bastion-b", plan.Rows[2].Message);

        var hosts = new List<HostEntry>();
        var applied = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: false);
        Assert.Equal(2, applied.Added);
        Assert.Contains(applied.Warnings, w => w.Contains("bastion-b"));
    }

    [Theory]
    [InlineData("[2001:db8::1]:2222", "2001:db8::1", 2222)]
    [InlineData("[2001:db8::1]", "2001:db8::1", null)]
    [InlineData("[2001:db8::1]:99999", "[2001:db8::1]:99999", null)]
    [InlineData("[2001:db8::1]:0", "[2001:db8::1]:0", null)]
    [InlineData("[2001:db8::1]:ssh", "[2001:db8::1]:ssh", null)]
    [InlineData("[2001:db8::1]extra", "[2001:db8::1]extra", null)]
    [InlineData("bastion:0", "bastion:0", null)]
    [InlineData("bastion:70000", "bastion:70000", null)]
    [InlineData("bastion:+22", "bastion:+22", null)]
    [InlineData("bastion:2222", "bastion", 2222)]
    public void F9_ParseJumpSpec_Validates_Port_And_Ipv6_Suffix(string spec, string expectedHost, int? expectedPort)
    {
        var (host, port) = ImportMerge.ParseJumpSpec(spec);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    // ─── 10. Round 2 regressions: KUBERC canonical broad dir & K8sForwardProcess ordering ───

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repository file not found: " + Path.Combine(relativeParts));
    }

    [Fact]
    public void R2_KubeFileGuard_Kuberc_Checks_IsBroadContainerDir_On_Canonical_Path()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Kubernetes", "KubeFileGuard.cs"));
        Assert.Contains("if (!IsBroadContainerDir(cpFinal) && !McpImport.IsUncLike(cpFinal) && !McpHelpers.IsDevicePathPrefix(cpFinal) &&", source);

        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit21-kuberc-junc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var junc = Path.Combine(root, "temp-link");
        var probeFile = Path.Combine(root, "ca.crt");
        File.WriteAllText(probeFile, "DUMMY");
        var prev = Environment.GetEnvironmentVariable("KUBERC");
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junc}\" \"{Path.GetTempPath().TrimEnd('\\', '/')}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            proc?.WaitForExit(5000);
            if (proc is not { ExitCode: 0 } || !Directory.Exists(junc)) return;

            Environment.SetEnvironmentVariable("KUBERC", junc);
            Assert.Null(KubeFileGuard.Blocked(probeFile, probeFile, AppPaths.DataDir, AppPaths.RootDir, field: "certificate-authority", baseDir: root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBERC", prev);
            try { if (Directory.Exists(junc)) Directory.Delete(junc, false); } catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void R2_K8sForwardProcess_Enables_RaisingEvents_After_Assigning_Proc_And_Cleans_Up_Safely()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Kubernetes", "K8sForwardProcess.cs"));
        var startMethod = source.IndexOf("public void Start()", StringComparison.Ordinal);
        var stopMethod = source.IndexOf("public void Stop()", StringComparison.Ordinal);
        Assert.True(startMethod >= 0 && stopMethod > startMethod);
        var body = source[startMethod..stopMethod];

        Assert.Contains("Process? p = null;", body);
        Assert.DoesNotContain("new Process { StartInfo = psi, EnableRaisingEvents = true }", body);
        Assert.Contains("var proc = p;", body);
        Assert.Contains("p.Exited += (_, _) => Ui(() => OnExited(run, proc));", body);

        var pStart = body.IndexOf("p.Start();", StringComparison.Ordinal);
        var startedAssign = body.IndexOf("started = p;", StringComparison.Ordinal);
        var jobAdd = body.IndexOf("ProcessJob.Add(p);", StringComparison.Ordinal);
        var beginOut = body.IndexOf("p.BeginOutputReadLine();", StringComparison.Ordinal);
        var beginErr = body.IndexOf("p.BeginErrorReadLine();", StringComparison.Ordinal);
        var procAssign = body.IndexOf("_proc = p;", StringComparison.Ordinal);
        var enableEvents = body.IndexOf("p.EnableRaisingEvents = true;", StringComparison.Ordinal);
        Assert.True(
            pStart >= 0 && startedAssign > pStart && jobAdd > startedAssign &&
            beginOut > jobAdd && beginErr > beginOut && procAssign > beginErr && enableEvents > procAssign,
            "K8sForwardProcess.Start must assign _proc and enable raising events only after Start/ProcessJob/Begin*ReadLine.");

        var catchIdx = body.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        Assert.True(catchIdx > enableEvents);
        var catchBody = body[catchIdx..];
        var procNull = catchBody.IndexOf("_proc = null;", StringComparison.Ordinal);
        var killIdx = catchBody.IndexOf("started.Kill(entireProcessTree: true);", StringComparison.Ordinal);
        var disposeIdx = catchBody.IndexOf("p?.Dispose();", StringComparison.Ordinal);
        Assert.True(procNull >= 0 && killIdx > procNull && disposeIdx > killIdx,
            "catch block must clear _proc before killing started and always dispose p.");
    }
}
