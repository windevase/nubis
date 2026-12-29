using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit20CloudK8sImportTests
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static ImportDefaults Defaults => new() { SshPort = 22, RdpPort = 3389 };

    // ─── K1: KubectlArgs.ProtectedDirs includes KUBECONFIG & KUBERC, skips broad container dirs ───

    [Fact]
    public void K1_Kubectl_Protects_Kubeconfig_And_Kuberc_And_Skips_Broad_Dirs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit20-k1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var customKc = Path.Combine(dir, "custom.kubeconfig");
        var customRc = Path.Combine(dir, "custom.kuberc");
        var otherFile = Path.Combine(dir, "pod.yaml");
        var prevKc = Environment.GetEnvironmentVariable("KUBECONFIG");
        var prevRc = Environment.GetEnvironmentVariable("KUBERC");
        try
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", customKc);
            Environment.SetEnvironmentVariable("KUBERC", customRc);

            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", customKc }));
            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", customRc }));
            Assert.Null(KubectlArgs.Validate(new[] { "apply", "-f", otherFile }));

            // KUBERC=off must not crash or protect unrelated files
            Environment.SetEnvironmentVariable("KUBERC", "off");
            Assert.Null(KubectlArgs.Validate(new[] { "apply", "-f", otherFile }));

            // Broad container dir (TempPath) must be skipped rather than blocking everything under it
            Environment.SetEnvironmentVariable("KUBECONFIG", Path.GetTempPath());
            Environment.SetEnvironmentVariable("KUBERC", Home);
            Assert.Null(KubectlArgs.Validate(new[] { "apply", "-f", otherFile }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", prevKc);
            Environment.SetEnvironmentVariable("KUBERC", prevRc);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── K2: TableImport.SplitAddress strict scheme & password cut ───

    [Fact]
    public void K2_TableImport_SplitAddress_Scheme_And_Password_Cut()
    {
        var r1 = TableImport.Parse("Address\nadmin:Sec://ret123@10.0.0.7");
        var h1 = Assert.Single(r1.Hosts);
        Assert.Equal("10.0.0.7", h1.Address);
        Assert.Equal("admin", h1.Username);
        Assert.Contains(r1.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));

        var r2 = TableImport.Parse("Address\n10.0.0.7/login?idp=https://sso.example.com");
        var h2 = Assert.Single(r2.Hosts);
        Assert.Equal("10.0.0.7", h2.Address);

        var r3 = TableImport.Parse("Address\ncorp.local/admin:Secret123@web01.corp.local");
        var h3 = Assert.Single(r3.Hosts);
        Assert.Equal("web01.corp.local", h3.Address);
        Assert.Contains(r3.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    // ─── K3: TableImport.Build whitespace squeeze must not merge ASCII alnum tokens ───

    [Theory]
    [InlineData("10. 0. 0. 1", "10.0.0.1")]
    [InlineData("10.0.0.2 (VIP)", "10.0.0.2")]
    [InlineData("10.0.0.1 22", "10.0.0.1")]
    [InlineData("::1 22", "::1")]
    public void K3_TableImport_Build_Preserves_Ip_Without_Merging_Tokens(string raw, string expected)
    {
        var r = TableImport.Parse("Address\n" + raw);
        var h = Assert.Single(r.Hosts);
        Assert.Equal(expected, h.Address);
    }

    // ─── K4: ImportMerge.Plan skips invalid rows in jump pre-pass & uses CleanText consistently ───

    [Fact]
    public void K4_ImportMerge_Skips_Invalid_Jump_And_Normalizes_With_CleanText()
    {
        var invalidJump = new ImportedHost { Name = "bastion", Address = "bad:99999", Protocol = Protocol.Ssh };
        var appNeedsInvalid = new ImportedHost { Name = "app", Address = "10.0.0.5", Protocol = Protocol.Ssh, JumpHost = "bastion" };
        var planInvalid = ImportMerge.Plan(new[] { invalidJump, appNeedsInvalid }, new List<HostEntry>(), Defaults);
        Assert.Equal(ImportStatus.Invalid, planInvalid.Rows[0].Status);
        Assert.Equal(ImportStatus.New, planInvalid.Rows[1].Status);
        Assert.Contains("bastion", planInvalid.Rows[1].Message);

        // Invisible character in jump host name matches cleaned jump spec in both Plan and Apply
        var validJump = new ImportedHost { Name = "bas\u200Btion", Address = "10.0.0.2", Protocol = Protocol.Ssh };
        var appNeedsValid = new ImportedHost { Name = "app", Address = "10.0.0.5", Protocol = Protocol.Ssh, JumpHost = "bastion" };
        var planClean = ImportMerge.Plan(new[] { validJump, appNeedsValid }, new List<HostEntry>(), Defaults);
        Assert.Equal(ImportStatus.New, planClean.Rows[0].Status);
        Assert.Equal(ImportStatus.New, planClean.Rows[1].Status);
        Assert.DoesNotContain("찾지 못해", planClean.Rows[1].Message);

        var hosts = new List<HostEntry>();
        var applied = ImportMerge.Apply(planClean, planClean.Rows, hosts, updateExisting: false);
        Assert.Equal(2, applied.Added);
        Assert.Empty(applied.Warnings);
        var bastionEntry = hosts.Single(h => h.Address == "10.0.0.2");
        var appEntry = hosts.Single(h => h.Address == "10.0.0.5");
        Assert.Equal(bastionEntry.Id, appEntry.JumpHostId);
    }

    // ─── K5: Kubeconfig.ContextAuth / ResolveExecCommand guard ───

    [Fact]
    public void K5_Kubeconfig_ContextAuth_And_Extract_Handle_Relative_Exec()
    {
        var baseDir = Path.GetTempPath();
        var yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {exec: {apiVersion: 'client.authentication.k8s.io/v1beta1', command: 'bin/plugin.exe'}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var doc = Kubeconfig.Load(yaml);
        var info = KubeconfigImport.Describe(doc, baseDir, Array.Empty<K8sCluster>());
        var ctx = Assert.Single(info);
        Assert.True(Path.IsPathFullyQualified(ctx.ExecCommand!));
        Assert.Null(KubeconfigImport.BlockedFile(doc, "ctx", baseDir, pasted: false));
        var extracted = Kubeconfig.Extract(doc, "ctx", baseDir);
        Assert.Equal(ctx.ExecCommand, Kubeconfig.ExecCommand(extracted));

        // Malformed relative exec.command (control char / invalid path)
        var badYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {exec: {apiVersion: 'client.authentication.k8s.io/v1beta1', command: \"bin/bad\\tplugin.exe\"}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var badDoc = Kubeconfig.Load(badYaml);
        Assert.NotNull(KubeconfigImport.BlockedFile(badDoc, "ctx", baseDir, pasted: false));
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(badDoc, "ctx", baseDir));
    }

    // ─── K6: GcpProvider & OciProvider bracket bare IPv6 endpoints ───

    [Fact]
    public void K6_Gcp_And_Oci_Bracket_Bare_Ipv6_Endpoints()
    {
        using var json = JsonDocument.Parse(
            """{"clusters":[{"name":"c1","location":"us-central1","endpoint":"2001:db8::1","status":"RUNNING","masterAuth":{"clusterCaCertificate":"CA"}}]}""");
        var gke = GcpProvider.ParseGkeClusters(json.RootElement, "proj");
        var cluster = Assert.Single(gke.Items);
        Assert.Equal("https://[2001:db8::1]", cluster.Endpoint);

        Assert.Equal("https://[2001:db8::1]", OciProvider.WithHttps("2001:db8::1"));
        Assert.Equal("https://[2001:db8::1]:6443", OciProvider.WithHttps("[2001:db8::1]:6443"));
        Assert.Equal("https://2001:db8::1", OciProvider.WithHttps("https://2001:db8::1"));
        Assert.Equal("https://10.0.0.1:6443", OciProvider.WithHttps("10.0.0.1:6443"));
    }

    // ─── K7: SshConfigImport rejects non-fully-qualified rooted Include paths ───

    [Theory]
    [InlineData("C:secret.conf")]
    [InlineData(@"\etc\ssh\ssh_config")]
    public void K7_SshConfigImport_Rejects_NonFullyQualified_Rooted_Include(string includePath)
    {
        var r = SshConfigImport.Parse($"Include {includePath}\nHost web\n  HostName 10.0.0.1\n");
        Assert.Contains(r.Warnings, w => w.Contains("전체 경로") || w.Contains("fully qualified", StringComparison.OrdinalIgnoreCase));
        Assert.Single(r.Hosts);
    }

    // ─── K8: AnsibleInventoryImport YAML detection, port overflow, VarsFiles sorting ───

    [Fact]
    public void K8_Ansible_LooksLikeYaml_And_PortOverflow()
    {
        Assert.False(AnsibleInventoryImport.LooksLikeYaml("2001:db8::\n"));
        Assert.False(AnsibleInventoryImport.LooksLikeYaml("::\n"));
        Assert.True(AnsibleInventoryImport.LooksLikeYaml("all:\n  hosts:\n    a:\n"));

        var (names, port, truncated) = AnsibleInventoryImport.ExpandHostPattern("web01:99999999999999", 10);
        Assert.False(truncated);
        Assert.Null(port);
        Assert.Equal("web01:99999999999999", Assert.Single(names));

        var parsed = AnsibleInventoryImport.Parse("web01:99999999999999");
        var plan = ImportMerge.Plan(parsed.Hosts, new List<HostEntry>(), Defaults);
        Assert.Equal(ImportStatus.Invalid, Assert.Single(plan.Rows).Status);
    }

    [Fact]
    public void K8_Ansible_VarsFiles_Are_Ordered_Before_Take()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit20-k8-" + Guid.NewGuid().ToString("N"));
        var sub = Path.Combine(dir, "group_vars", "all");
        Directory.CreateDirectory(sub);
        try
        {
            File.WriteAllText(Path.Combine(sub, "02.yml"), "ansible_user: second\n");
            File.WriteAllText(Path.Combine(sub, "01.yml"), "ansible_user: first\n");
            var res = AnsibleInventoryImport.Parse("web01\n", dir);
            var h = Assert.Single(res.Hosts);
            // 02.yml is applied after 01.yml (ordinal sort), so it wins
            Assert.Equal("second", h.Username);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── Review #1: TableImport.Build squeezed IP must not change an already-valid first IP literal ───

    [Theory]
    [InlineData("2001:db8:: 22", "2001:db8::", null)]
    [InlineData(":: 22", "::", null)]
    [InlineData("::1 :22", "::1", null)]
    [InlineData("10. 0. 0. 1", "10.0.0.1", null)]
    [InlineData("10.0.0.1 : 2222", "10.0.0.1", 2222)]
    [InlineData("[::1] : 2222", "::1", 2222)]
    public void R1_TableImport_Build_Preserves_First_Ip_And_Allows_Spaced_Port(string raw, string expectedHost, int? expectedPort)
    {
        var r = TableImport.Parse("Address\n" + raw);
        var h = Assert.Single(r.Hosts);
        Assert.Equal(expectedHost, h.Address);
        Assert.Equal(expectedPort, h.Port);
    }

    // ─── Review #2 & #6: TableImport.SplitAddress bare tail / domain-slash guard / dotted URI scheme ───

    [Fact]
    public void R2_R6_TableImport_SplitAddress_DomainSlash_And_DottedScheme()
    {
        var r1 = TableImport.Parse("Address\ncorp.local/user@host");
        var h1 = Assert.Single(r1.Hosts);
        Assert.Equal("host", h1.Address);
        Assert.Equal("corp.local/user", h1.Username);

        var r2 = TableImport.Parse("Address\ncorp.local/admin:Secret123@db01");
        var h2 = Assert.Single(r2.Hosts);
        Assert.Equal("db01", h2.Address);
        Assert.Equal("corp.local/admin", h2.Username);
        Assert.Contains(r2.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));

        var r3 = TableImport.Parse("Address\nweb01.corp.local/home/ops@corp.com");
        var h3 = Assert.Single(r3.Hosts);
        Assert.Equal("web01.corp.local", h3.Address);
        Assert.Null(h3.Username);

        var r4 = TableImport.Parse("Address\ncom.microsoft.rdp://10.0.0.7");
        var h4 = Assert.Single(r4.Hosts);
        Assert.Equal("10.0.0.7", h4.Address);

        var r5 = TableImport.Parse("Address\nvnc.tls://admin:Secret123@10.0.0.7");
        var h5 = Assert.Single(r5.Hosts);
        Assert.Equal("10.0.0.7", h5.Address);
        Assert.Equal("admin", h5.Username);
        Assert.Contains(r5.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    // ─── Review #3: Kubeconfig rejects control chars in exec.command and auth-provider cmd-path ───

    [Fact]
    public void R3_Kubeconfig_Rejects_ControlChars_In_Exec_And_CmdPath()
    {
        var execYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {exec: {apiVersion: 'client.authentication.k8s.io/v1beta1', command: \"aws\\n\"}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var execDoc = Kubeconfig.Load(execYaml);
        var info = KubeconfigImport.Describe(execDoc, Path.GetTempPath(), Array.Empty<K8sCluster>());
        Assert.Single(info); // Describe stays non-throwing
        var execBlocked = KubeconfigImport.BlockedFile(execDoc, "ctx", Path.GetTempPath(), pasted: false);
        Assert.NotNull(execBlocked);
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", Path.GetTempPath()));

        var apYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {auth-provider: {name: gcp, config: {cmd-path: \"gcloud\\tbad\"}}}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var apDoc = Kubeconfig.Load(apYaml);
        var apBlocked = KubeconfigImport.BlockedFile(apDoc, "ctx", Path.GetTempPath(), pasted: false);
        Assert.NotNull(apBlocked);
        Assert.Contains("해석할 수 없습니다", apBlocked);
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", Path.GetTempPath()));
    }

    // ─── Review #4: AnsibleInventoryImport.ExpandHostPattern port range check ───

    [Theory]
    [InlineData("web01:0", "web01:0", null)]
    [InlineData("web01:65536", "web01:65536", null)]
    [InlineData("web01:2222", "web01", 2222)]
    public void R4_Ansible_ExpandHostPattern_Checks_Port_Range(string pattern, string expectedName, int? expectedPort)
    {
        var (names, port, truncated) = AnsibleInventoryImport.ExpandHostPattern(pattern, 10);
        Assert.False(truncated);
        Assert.Equal(expectedPort, port);
        Assert.Equal(expectedName, Assert.Single(names));
    }

    // ─── Review #5: OciProvider.WithHttps trims, handles IPv6 path/zone, reused by GcpProvider ───

    [Fact]
    public void R5_Oci_And_Gcp_WithHttps_Handles_Trim_Path_And_Zone()
    {
        Assert.Equal("https://[2001:db8::1]/api", OciProvider.WithHttps("  2001:db8::1/api  "));
        Assert.Equal("https://[fe80::1%25eth0]/path", OciProvider.WithHttps("fe80::1%eth0/path"));
        Assert.Equal("https://2001:db8::1", OciProvider.WithHttps("  https://2001:db8::1  "));

        using var json = JsonDocument.Parse(
            """{"clusters":[{"name":"c1","location":"us-central1","endpoint":"  2001:db8::1/k8s  ","status":"RUNNING","masterAuth":{"clusterCaCertificate":"CA"}},{"name":"c2","location":"us-central1","endpoint":"  fe80::1%eth0  ","status":"RUNNING","masterAuth":{"clusterCaCertificate":"CA"}}]}""");
        var gke = GcpProvider.ParseGkeClusters(json.RootElement, "proj");
        Assert.Equal(2, gke.Items.Count);
        Assert.Equal("https://[2001:db8::1]/k8s", gke.Items[0].Endpoint);
        Assert.Equal("https://[fe80::1%25eth0]", gke.Items[1].Endpoint);
    }

    // ─── Review #7: KubectlArgs.ProtectedDirs skips AWS parent when parent is broad/temp ───

    [Fact]
    public void R7_Kubectl_ProtectedDirs_Skips_Broad_Aws_Parent()
    {
        var tempRoot = Path.GetTempPath();
        var fakeAwsConfig = Path.Combine(tempRoot, "nubis-audit20-r7-aws-config-" + Guid.NewGuid().ToString("N"));
        var unrelatedUnderTemp = Path.Combine(tempRoot, "credentials", "pod.yaml");
        var prevAwsCfg = Environment.GetEnvironmentVariable("AWS_CONFIG_FILE");
        try
        {
            Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", fakeAwsConfig);
            Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", fakeAwsConfig }));
            // Parent is TempPath (broad/temp), so TempPath\credentials must NOT be added to ProtectedDirs
            Assert.Null(KubectlArgs.Validate(new[] { "apply", "-f", unrelatedUnderTemp }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", prevAwsCfg);
        }
    }

    // ─── Round 2 Review: TableImport.SplitAddress schemeless domain-slash guard skips IP/local prefixes ───

    [Theory]
    [InlineData("10.0.0.7:2222/ops@corp.com", "10.0.0.7", 2222, null, false)]
    [InlineData("[::1]:2222/ops@corp.com", "::1", 2222, null, false)]
    [InlineData("10.0.0.7/ops@corp.com", "10.0.0.7", null, null, false)]
    [InlineData("corp.local/user@host", "host", null, "corp.local/user", false)]
    [InlineData("corp.local/admin:Secret123@db01", "db01", null, "corp.local/admin", true)]
    [InlineData("gitlab.corp.local/@ops/deploy", "gitlab.corp.local", null, null, false)]
    [InlineData("api.corp.local/:org@v1", "api.corp.local", null, null, false)]
    [InlineData("web01.corp.local/ — ops@corp.com", "web01.corp.local", null, null, false)]
    [InlineData("localhost:2222/ops@corp.com", "localhost", 2222, null, false)]
    [InlineData("localhost/ops@corp.com", "localhost", null, null, false)]
    public void Round2_TableImport_SplitAddress_Skips_IpOrLocal_Prefix_For_DomainSlash(
        string raw, string expectedHost, int? expectedPort, string? expectedUser, bool expectedHadPassword)
    {
        var r = TableImport.Parse("Address\n" + raw);
        var h = Assert.Single(r.Hosts);
        Assert.Equal(expectedHost, h.Address);
        Assert.Equal(expectedPort, h.Port);
        Assert.Equal(expectedUser, h.Username);
        bool hasPasswordWarning = r.Warnings.Any(w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectedHadPassword, hasPasswordWarning);
    }

    // ─── SshConfigImport CanonicalKey (FinalPath) Include cycle detection ───

    [Fact]
    public void K7_SshConfigImport_Detects_Include_Cycle_Via_Canonical_FinalPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit20-cycle-" + Guid.NewGuid().ToString("N"));
        var targetDir = Path.Combine(root, "real");
        var linkDir = Path.Combine(root, "link");
        Directory.CreateDirectory(targetDir);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{targetDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var proc = System.Diagnostics.Process.Start(psi))
            {
                proc?.WaitForExit(5000);
            }
            if (!Directory.Exists(linkDir)) return;

            var confPath = Path.Combine(targetDir, "a.conf");
            var aliasPath = Path.Combine(linkDir, "a.conf");
            File.WriteAllText(confPath, $"Include \"{aliasPath}\"\nHost web\n  HostName 10.0.0.1\n");

            var res = SshConfigImport.ParseFile(confPath);
            Assert.Single(res.Hosts);
            Assert.Contains(res.Warnings, w => w.Contains("순환") || w.Contains("cycle", StringComparison.OrdinalIgnoreCase) || w.Contains("중복") || w.Contains("이미 읽는 중") || w.Contains("건너뛰었습니다"));
        }
        finally
        {
            try { if (Directory.Exists(linkDir)) Directory.Delete(linkDir, recursive: false); } catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
