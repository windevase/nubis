using System;
using System.Collections.Generic;
using System.IO;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit19CloudK8sImportTests
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static ImportDefaults Defaults => new() { SshPort = 22, RdpPort = 3389 };

    private static ImportedHost Host(string name, string address, int? port = null) =>
        new() { Name = name, Address = address, Port = port, Protocol = Protocol.Ssh };

    private static string KubeWithExec(string cmd) =>
        "apiVersion: v1\nkind: Config\n" +
        "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
        $"users:\n- name: u1\n  user: {{exec: {{apiVersion: 'client.authentication.k8s.io/v1beta1', command: '{cmd.Replace("'", "''")}'}}}}\n" +
        "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

    private static string KubeWithCmdPath(string cmdPath) =>
        "apiVersion: v1\nkind: Config\n" +
        "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
        $"users:\n- name: u1\n  user: {{auth-provider: {{name: gcp, config: {{cmd-path: '{cmdPath.Replace("'", "''")}'}}}}}}\n" +
        "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

    private static string KubeWithFileRef(string field, string path)
    {
        var userPart = field == "certificate-authority" ? "{token: abc}" : $"{{{field}: '{path.Replace("'", "''")}'}}";
        var clusterPart = field == "certificate-authority"
            ? $"{{server: 'https://127.0.0.1:6443', certificate-authority: '{path.Replace("'", "''")}'}}"
            : "{server: 'https://127.0.0.1:6443'}";
        return $"apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {clusterPart}\n" +
               $"users:\n- name: u1\n  user: {userPart}\n" +
               "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
    }

    // ─── 1. Kubectl.IsProtectedPath: Go filepath.Glob metacharacters ───

    [Theory]
    [InlineData(@"C:\Users\me\.kub?\config")]
    [InlineData(@"C:\Users\me\.ss*\id_rsa")]
    [InlineData(@"C:\Users\me\.[s]sh\id_rsa")]
    [InlineData(@"C:\work\*.yaml")]
    [InlineData(@"manifests/pod?.yaml")]
    [InlineData(@"manifests/[ab].yaml")]
    public void Kubectl_Rejects_Glob_Metacharacters_In_File_Args(string path)
    {
        Assert.NotNull(KubectlArgs.Validate(new[] { "apply", "-f", path }));
    }

    [Fact]
    public void Kubectl_Allows_Ipv6_Http_Url_In_File_Arg()
    {
        Assert.Null(KubectlArgs.Validate(new[] { "apply", "-f", "http://[::1]:8080/manifest.yaml" }));
        Assert.Null(KubectlArgs.Validate(new[] { "apply", "-f", "https://[::1]:8443/manifest.yaml" }));
    }

    // ─── 2. Kubeconfig: drive-relative, root-relative, tilde exec.command & cmd-path ───

    [Theory]
    [InlineData("C:plugin.exe")]
    [InlineData(@"C:Downloads\plugin.exe")]
    [InlineData(@"\Users\Public\plugin.exe")]
    [InlineData("/tools/plugin.exe")]
    [InlineData("~/bin/plugin.exe")]
    [InlineData(@"~\Downloads\plugin.exe")]
    [InlineData(" ~/bin/plugin")]
    public void Kubeconfig_Rejects_Ambiguous_Exec_And_CmdPath(string cmd)
    {
        var baseDir = Path.GetTempPath();
        var execDoc = Kubeconfig.Load(KubeWithExec(cmd));
        Assert.NotNull(KubeconfigImport.BlockedFile(execDoc, "ctx", baseDir, pasted: false));
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", baseDir));

        var apDoc = Kubeconfig.Load(KubeWithCmdPath(cmd));
        Assert.NotNull(KubeconfigImport.BlockedFile(apDoc, "ctx", baseDir, pasted: false));
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", baseDir));
    }

    [Theory]
    [InlineData("aws")]
    [InlineData("kubelogin")]
    [InlineData(@"C:\tools\gcloud.cmd")]
    public void Kubeconfig_Allows_Bare_And_FullyQualified_Exec_And_CmdPath(string cmd)
    {
        var baseDir = Path.GetTempPath();
        Assert.Null(KubeconfigImport.BlockedFile(Kubeconfig.Load(KubeWithExec(cmd)), "ctx", baseDir, pasted: false));
        Assert.Null(KubeconfigImport.BlockedFile(Kubeconfig.Load(KubeWithCmdPath(cmd)), "ctx", baseDir, pasted: false));
    }

    [Theory]
    [InlineData("./plugin")]
    [InlineData(@"bin\plugin.exe")]
    public void Kubeconfig_Resolves_RelativeWithSeparator_Against_BaseDir(string cmd)
    {
        var baseDir = Path.GetTempPath();
        var doc = Kubeconfig.Load(KubeWithExec(cmd));
        Assert.Null(KubeconfigImport.BlockedFile(doc, "ctx", baseDir, pasted: false));
        var extracted = Kubeconfig.Extract(doc, "ctx", baseDir);
        Assert.True(Path.IsPathFullyQualified(Kubeconfig.ExecCommand(extracted)!));
    }

    // ─── 3. KubeFileGuard: .docker, .kube sensitive subpaths, active KUBECONFIG ───

    [Theory]
    [InlineData("certificate-authority")]
    [InlineData("client-key")]
    [InlineData("tokenFile")]
    public void KubeFileGuard_Blocks_Docker_And_Kube_Sensitive_Files_Across_All_Fields(string field)
    {
        var paths = new[]
        {
            Path.Combine(Home, ".docker", "config.json"),
            Path.Combine(Home, ".docker", "certs.d", "reg", "client.key"),
            Path.Combine(Home, ".kube", "config"),
            Path.Combine(Home, ".kube", "kuberc"),
            Path.Combine(Home, ".kube", "cache", "oidc-login", "token.json"),
            Path.Combine(Home, ".kube", "http-cache", "discovery", "cache.json"),
        };
        foreach (var p in paths)
        {
            var doc = Kubeconfig.Load(KubeWithFileRef(field, p));
            Assert.NotNull(KubeconfigImport.BlockedFile(doc, "ctx", Path.Combine(Home, ".kube"), pasted: false));
        }
    }

    [Fact]
    public void KubeFileGuard_Allows_Dedicated_Kube_And_Minikube_Token_Files()
    {
        Assert.Null(KubeFileGuard.Blocked(Path.Combine(Home, ".kube", "token"), Path.Combine(Home, ".kube", "token"), AppPaths.DataDir, AppPaths.RootDir, "tokenFile"));
        Assert.Null(KubeFileGuard.Blocked("~/.kube/cache/token", Path.Combine(Home, ".kube", "cache", "token"), AppPaths.DataDir, AppPaths.RootDir, "tokenFile"));
        Assert.Null(KubeFileGuard.Blocked("~/.minikube/profiles/minikube/token", Path.Combine(Home, ".minikube", "profiles", "minikube", "token"), AppPaths.DataDir, AppPaths.RootDir, "tokenFile"));
    }

    [Fact]
    public void KubeFileGuard_Blocks_Active_Kubeconfig_Env_Paths_And_Skips_Unsafe_Entries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit19-kc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var activeKc = Path.Combine(dir, "custom.kubeconfig");
        var siblingTok = Path.Combine(dir, "token");
        var prev = Environment.GetEnvironmentVariable("KUBECONFIG");
        try
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", $@"\\evil\share\kc;relative.yaml;{activeKc}");
            Assert.NotNull(KubeFileGuard.Blocked(activeKc, activeKc, AppPaths.DataDir, AppPaths.RootDir, "certificate-authority", dir));
            Assert.NotNull(KubeFileGuard.Blocked(activeKc, activeKc, AppPaths.DataDir, AppPaths.RootDir, "tokenFile", dir));
            Assert.Null(KubeFileGuard.Blocked(siblingTok, siblingTok, AppPaths.DataDir, AppPaths.RootDir, "tokenFile", dir));
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", prev);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void KubeFileGuard_Exposes_Internal_Helpers()
    {
        Assert.True(KubeFileGuard.IsBroadContainerDir(Home));
        Assert.Null(KubeFileGuard.ExpandLocalCloudPath(@"\\server\share\file"));
        Assert.Null(KubeFileGuard.ExpandLocalCloudPath("relative/path"));
        Assert.NotNull(KubeFileGuard.ExpandLocalCloudPath(Path.Combine(Home, ".kube", "config")));
    }

    // ─── 4. TableImport.SplitAddress: password cut & bare hostname tail ───

    [Theory]
    [InlineData("ssh://admin:MyP@ssw0rd.corp?1@10.0.0.7", "10.0.0.7", null, "admin")]
    [InlineData("corp/admin:Secret123@10.0.0.7", "10.0.0.7", null, "corp/admin")]
    [InlineData("ssh://admin:MyP@ssw0rd.corp?1@host.example.com", "host.example.com", null, "admin")]
    [InlineData("ssh://admin:MyP@ssw0rd/1@host.example.com", "host.example.com", null, "admin")]
    [InlineData("ssh://admin:Secret/1@[::1]:2222", "::1", 2222, "admin")]
    [InlineData("ssh://admin:Secret/1@web01.example.com:2222", "web01.example.com", 2222, "admin")]
    public void TableImport_SplitAddress_Preserves_Password_Cut(string raw, string expectedHost, int? expectedPort, string expectedUser)
    {
        var r = TableImport.Parse("Address\n" + raw);
        var h = Assert.Single(r.Hosts);
        Assert.Equal(expectedHost, h.Address);
        Assert.Equal(expectedPort, h.Port);
        Assert.Equal(expectedUser, h.Username);
        Assert.Contains(r.Warnings, w => w.Contains("비밀번호") || w.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TableImport_SplitAddress_Keeps_Query_With_Equals()
    {
        var r = TableImport.Parse("Address\nssh://user:pass@host.com?mail=ops@corp.com");
        var h = Assert.Single(r.Hosts);
        Assert.Equal("host.com", h.Address);
        Assert.Null(h.Port);
        Assert.Equal("user", h.Username);
    }

    // ─── 5. ImportMerge.Plan: strict IPv6 / zone validation ───

    [Theory]
    [InlineData("::1", "::1", 22)]
    [InlineData("[::1]:22", "::1", 22)]
    [InlineData("fe80::1%12", "fe80::1%12", 22)]
    [InlineData("[fe80::1%eth0]:2200", "fe80::1%eth0", 2200)]
    public void ImportMerge_Accepts_Valid_Ipv6_With_Optional_Zone(string raw, string expectedHost, int expectedPort)
    {
        var plan = ImportMerge.Plan(new[] { Host("v6", raw) }, new List<HostEntry>(), Defaults);
        var row = Assert.Single(plan.Rows);
        Assert.Equal(ImportStatus.New, row.Status);
        Assert.Equal(expectedHost, row.Host!.Address);
        Assert.Equal(expectedPort, row.Host.Port);
    }

    [Theory]
    [InlineData("host.example.com::22")]
    [InlineData("10.0.0.1:22:22")]
    [InlineData(":::")]
    [InlineData("100%")]
    [InlineData("dc%1.example.com")]
    [InlineData("[127.0.0.1]:22")]
    [InlineData("[dc.example.com]:22")]
    [InlineData("fe80::1%")]
    [InlineData("fe80::1%a%b")]
    [InlineData("[[::1]")]
    public void ImportMerge_Rejects_Invalid_Colon_Percent_And_Bracket_Addresses(string raw)
    {
        var plan = ImportMerge.Plan(new[] { Host("bad", raw) }, new List<HostEntry>(), Defaults);
        Assert.Equal(ImportStatus.Invalid, Assert.Single(plan.Rows).Status);
    }

    [Fact]
    public void TableImport_Ipv6Zone_UsesStrictValidation()
    {
        var ok = TableImport.Parse("Address\nfe80::1%eth0");
        Assert.Equal("fe80::1%eth0", Assert.Single(ok.Hosts).Address);

        Assert.False(ImportMerge.IsValidIpv6WithOptionalZone("[[::1]"));
        var badJump = new ImportedHost { Name = "", Address = "[[::1]", Protocol = Protocol.Ssh };
        var app = new ImportedHost { Name = "app", Address = "10.0.0.5", Protocol = Protocol.Ssh, JumpHost = "[[::1]" };
        var plan = ImportMerge.Plan(new[] { badJump, app }, new List<HostEntry>(), Defaults);
        Assert.Equal(ImportStatus.Invalid, plan.Rows[0].Status);
        Assert.Equal(ImportStatus.New, plan.Rows[1].Status);
        Assert.Contains("[[::1]", plan.Rows[1].Message);
    }
}
