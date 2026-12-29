using System;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit18CkiTests
{
    // ───────── CKI-01: mixed-slash NT device paths & UNC baseDir ─────────

    [Theory]
    [InlineData(@"\??\C:\Windows\win.ini")]
    [InlineData(@"\??/C:/Windows/win.ini")]
    [InlineData(@"/??\C:\Windows\win.ini")]
    [InlineData(@"/??/C:/Windows/win.ini")]
    [InlineData(@"\/?\C:\Windows\win.ini")]
    [InlineData(@"/\.\C:\Windows\win.ini")]
    [InlineData(@"\\?\C:\Windows\win.ini")]
    [InlineData(@"\\.\pipe\test")]
    [InlineData(@"//?/C:/Windows/win.ini")]
    [InlineData(@"//./pipe/test")]
    public void CKI01_KubeFileGuard_Blocks_Mixed_Slash_Device_Paths(string path)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "nubis-cki01-data");
        var reason = KubeFileGuard.Blocked(path, path, dataDir, null);
        Assert.NotNull(reason);
    }

    [Theory]
    [InlineData(@"\??/server/share/config")]
    [InlineData(@"/??\server\share\config")]
    [InlineData(@"\/?\server\share\config")]
    [InlineData(@"//?/UNC/server/share/config")]
    [InlineData(@"\\?\UNC\server\share\config")]
    public void CKI01_SshAndAnsible_Block_Device_Paths_Even_With_Unc_BaseDir(string path)
    {
        const string uncBase = @"\\server\share\dir";
        Assert.NotNull(SshConfigImport.WithNetworkBlock(null, uncBase)(path));
        Assert.NotNull(AnsibleInventoryImport.DefaultBlockPath(uncBase)(path));
    }

    [Fact]
    public void CKI01_SshAndAnsible_Allow_SameOrUnder_Unc_BaseDir_And_Block_Sibling()
    {
        const string uncBase = @"\\server\share\dir";
        const string inside = @"\\server\share\dir\sub\conf";
        const string sibling = @"\\server\share\dir2\conf";

        Assert.Null(SshConfigImport.WithNetworkBlock(null, uncBase)(inside));
        Assert.NotNull(SshConfigImport.WithNetworkBlock(null, uncBase)(sibling));

        Assert.Null(AnsibleInventoryImport.DefaultBlockPath(uncBase)(inside));
        Assert.NotNull(AnsibleInventoryImport.DefaultBlockPath(uncBase)(sibling));
    }

    // ───────── CKI-02: TableImport.SplitAddress edge cases ─────────

    [Theory]
    [InlineData("ssh://ops@corp.com:2026/1@10.0.0.7", "10.0.0.7", null, "ops@corp.com")]
    [InlineData("ssh://admin:2026/MySecret@10.0.0.7:2222", "10.0.0.7", 2222, "admin")]
    [InlineData("ssh://root:P@ss.io#1@10.0.0.7", "10.0.0.7", null, "root")]
    [InlineData("ssh://user:pass@10.0.0.7:2222/path?mail=ops@corp.com", "10.0.0.7", 2222, "user")]
    [InlineData("ssh://user:pass@10.0.0.7/path?mail=ops@corp.com", "10.0.0.7", null, "user")]
    [InlineData("ssh://user:pass@host.com/path?mail=ops@corp.com", "host.com", null, "user")]
    [InlineData("ssh://10.0.0.7:2222?mail=ops@corp.com", "10.0.0.7", 2222, null)]
    [InlineData("10.0.0.7:2222#ops@corp.com", "10.0.0.7", 2222, null)]
    [InlineData("ssh://user:pass@10.0.0.7:2222?mail=ops@corp.com", "10.0.0.7", 2222, "user")]
    [InlineData("ssh://user:pass@host.com?mail=ops@corp.com", "host.com", null, "user")]
    [InlineData("ssh://10.0.0.7:2222/home/ops@corp.com", "10.0.0.7", 2222, null)]
    [InlineData("ssh://user:pass@host.com:2222/home/ops@corp.com", "host.com", 2222, "user")]
    public void CKI02_TableImport_SplitAddress_Preserves_Host_And_User(string raw, string expectedHost, int? expectedPort, string? expectedUser)
    {
        var r = TableImport.Parse("Address\n" + raw);
        var h = Assert.Single(r.Hosts);
        Assert.Equal(expectedHost, h.Address);
        Assert.Equal(expectedPort, h.Port);
        Assert.Equal(expectedUser, h.Username);
    }

    // ───────── CKI-03: Kubectl.CommandExists relative / URL / UNC rejection ─────────

    [Theory]
    [InlineData(@"sub\kubectl.exe")]
    [InlineData("sub/kubectl.exe")]
    [InlineData(@".\kubectl.exe")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData(@"\\server\share\kubectl.exe")]
    [InlineData(@"\??/C:/Windows/System32/cmd.exe")]
    public void CKI03_CommandExists_Rejects_NonFullyQualified_And_Unsafe_Paths(string cmd)
    {
        Assert.False(Kubectl.CommandExists(cmd));
    }

    // ───────── CKI-04: K8sCluster.DefaultNamespace RFC 1123 validation ─────────

    [Theory]
    [InlineData("Bad_NS")]
    [InlineData("UPPER")]
    [InlineData("ns with space")]
    [InlineData("../escape")]
    public void CKI04_Namespace_Validation_Rejects_Invalid_Values(string badNs)
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            current-context: ctx
            contexts:
              - name: ctx
                context:
                  cluster: c
                  user: u
                  namespace: prod
            clusters:
              - name: c
                cluster:
                  server: https://127.0.0.1:6443
            users:
              - name: u
                user:
                  token: dummy
            """;

        var cluster = new K8sCluster
        {
            ContextName = "ctx",
            DefaultNamespace = badNs,
            Kubeconfig = yaml,
        };

        Assert.Equal("prod", cluster.NamespaceOrDefault);
        Assert.Equal(yaml, Kubectl.EffectiveKubeconfig(cluster));
        Assert.Throws<FormatException>(() => Kubeconfig.WithNamespace(yaml, "ctx", badNs));
    }

    [Fact]
    public void CKI04_WithNamespace_Accepts_Valid_Rfc1123_Namespace()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            current-context: ctx
            contexts:
              - name: ctx
                context:
                  cluster: c
                  user: u
            clusters:
              - name: c
                cluster:
                  server: https://127.0.0.1:6443
            users:
              - name: u
                user:
                  token: dummy
            """;

        var updated = Kubeconfig.WithNamespace(yaml, "ctx", "  kube-system  ");
        Assert.Equal("kube-system", Kubeconfig.ContextNamespace(updated, "ctx"));
    }

    // ───────── CKI-05: Ansible jump host parsing & WinRM/RDP shadowing ─────────

    [Fact]
    public void CKI05_FindJumpHost_Respects_ValueFlags_Clusters_And_DoubleDash()
    {
        Assert.Equal((null, false), AnsibleInventoryImport.FindJumpHost("-- -J fake"));
        Assert.Equal((null, false), AnsibleInventoryImport.FindJumpHost("-l -J bastion"));
        Assert.Equal(("bastion", false), AnsibleInventoryImport.FindJumpHost("-i mykey -l ops -J bastion"));
        Assert.Equal(("bastion", false), AnsibleInventoryImport.FindJumpHost("-qoProxyJump=bastion"));
    }

    [Fact]
    public void CKI05_FromProxyCommand_Handles_Clusters_Ports_Ipv6_And_DoubleDash()
    {
        Assert.Equal("ops@bastion:2222", AnsibleInventoryImport.FromProxyCommand("ssh -qp2222 -l ops bastion"));
        Assert.Equal("user@bastion:2200", AnsibleInventoryImport.FromProxyCommand("ssh -p 2222 user@bastion:2200"));
        Assert.Equal("[::1]:2222", AnsibleInventoryImport.FromProxyCommand("ssh -p 2222 ::1"));
        Assert.Equal("bastion:2222", AnsibleInventoryImport.FromProxyCommand("ssh -p 2222 -- bastion"));
        Assert.Equal("admin@bastion", AnsibleInventoryImport.FromProxyCommand("ssh -l ops admin@bastion"));
    }

    [Fact]
    public void CKI05_WinRmHost_Does_Not_Shadow_Ssh_Jump_Target()
    {
        var inv = """
            [win]
            winbox ansible_host=10.0.0.5 ansible_connection=winrm

            [linux]
            sshbastion ansible_host=10.0.0.5
            app ansible_host=10.0.0.10 ansible_ssh_common_args='-J 10.0.0.5'
            """;

        var r = AnsibleInventoryImport.Parse(inv);
        var app = r.Hosts.Single(h => h.Name == "app");
        Assert.Equal("sshbastion", app.JumpHost);
    }

    // ───────── CKI-06: ActiveDirectoryImport.SplitServer validation ─────────

    [Theory]
    [InlineData("dc.example.com", "dc.example.com", null)]
    [InlineData("dc.example.com:636", "dc.example.com", 636)]
    [InlineData("[::1]:636", "::1", 636)]
    [InlineData("[::1]", "::1", null)]
    [InlineData("::1", "::1", null)]
    public void CKI06_SplitServer_Accepts_Valid_Inputs(string input, string expectedHost, int? expectedPort)
    {
        var (host, port) = ActiveDirectoryImport.SplitServer(input);
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("dc.example.com:99999")]
    [InlineData("dc.example.com:abc")]
    [InlineData("[::1]extra")]
    [InlineData("[::1]:0")]
    [InlineData("[]:389")]
    [InlineData(":389")]
    [InlineData("bad host!")]
    [InlineData("[::1")]
    [InlineData("dc.example.com::636")]
    [InlineData("dc.example.com:389:636")]
    [InlineData(":::")]
    [InlineData("[dc.example.com]:636")]
    [InlineData("[127.0.0.1]:636")]
    [InlineData("dc%1.example.com")]
    public void CKI06_SplitServer_Rejects_Invalid_Inputs(string input)
    {
        Assert.Throws<InvalidOperationException>(() => ActiveDirectoryImport.SplitServer(input));
    }

    // ───────── CKI-07: KubeFileGuard.Localize link-to-UNC/device message ─────────

    [Fact]
    public void CKI07_KubeFileGuard_Localize_Maps_UncDevice_Link_Message()
    {
        const string key = "네트워크 경로(UNC)·장치 경로로 이어지는 링크는 읽지 않습니다.";
        var localize = typeof(KubeFileGuard).GetMethod("Localize", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(localize);
        Assert.Equal(L.T(key), localize!.Invoke(null, new object[] { key }));
    }
}
