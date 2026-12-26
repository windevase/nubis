using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit12ClaudeMcpTests
{
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);
    private static bool Cmd(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd);

    private static readonly string FakeDataDir = Path.Combine(Path.GetTempPath(), "nubis-audit12-data");
    private static readonly string FakeRootDir = Path.Combine(Path.GetTempPath(), "nubis-audit12-root");
    private static readonly string FakeSshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    // ---------------------------------------------------------------- Fix 1: rpm --queryformat & dpkg-query

    [Theory]
    [InlineData("rpm --queryformat '%{NAME}' -i foo.rpm")]
    [InlineData("rpm --queryformat='%{NAME}' -i foo.rpm")]
    [InlineData("rpm --qf='%{NAME}' -i foo.rpm")]
    [InlineData("rpm -i foo.rpm")]
    [InlineData("rpm --queryall -i foo.rpm")]
    [InlineData("rpm --queryformat '%{NAME}' bash")]
    public void Rpm_QueryFormatWithoutQueryFlag_Rejected(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("rpm -q bash")]
    [InlineData("rpm --query bash")]
    [InlineData("rpm -q --queryformat='%{NAME}' bash")]
    [InlineData("rpm -q --queryformat '%{NAME}' bash")]
    [InlineData("rpm --query --qf='%{NAME}' bash")]
    public void Rpm_WithExplicitQueryFlag_Allowed(string cmd) => Assert.True(Sh(cmd));

    [Theory]
    [InlineData("dpkg-query")]
    [InlineData("dpkg-query --load-avail -l")]
    [InlineData("dpkg-query -l --load-avail")]
    [InlineData("dpkg-query -l --load-a")]
    [InlineData("dpkg-query -l --admindir=/tmp/db")]
    [InlineData("dpkg-query -l --root=/tmp/r")]
    [InlineData("dpkg-query --unknown")]
    public void DpkgQuery_MissingActionOrMutatingFlags_Rejected(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("dpkg-query -l")]
    [InlineData("dpkg-query -W bash")]
    [InlineData("dpkg-query -s bash")]
    [InlineData("dpkg-query -L bash")]
    [InlineData("dpkg-query -S /bin/sh")]
    [InlineData("dpkg-query -p bash")]
    [InlineData("dpkg-query --list")]
    [InlineData("dpkg-query --show bash")]
    [InlineData("dpkg-query --status bash")]
    [InlineData("dpkg-query --listfiles bash")]
    [InlineData("dpkg-query --search /bin/sh")]
    [InlineData("dpkg-query --print-avail bash")]
    public void DpkgQuery_ReadOnlyActions_Allowed(string cmd) => Assert.True(Sh(cmd));

    // ---------------------------------------------------------------- Fix 2: Local credential guard

    [Fact]
    public void LocalCredentialDirs_BlockedForUploadAndImport()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] blockedPaths =
        {
            Path.Combine(profile, ".aws", "credentials"),
            Path.Combine(profile, ".azure", "accessTokens.json"),
            Path.Combine(profile, ".oci", "config"),
            Path.Combine(profile, ".tccli", "default.credential"),
            Path.Combine(profile, ".docker", "config.json"),
            Path.Combine(profile, ".gnupg", "secring.gpg"),
            Path.Combine(profile, ".config", "gcloud", "credentials.db"),
            Path.Combine(profile, ".config", "gh", "hosts.yml"),
            Path.Combine(appData, "gcloud", "application_default_credentials.json"),
            Path.Combine(appData, "Microsoft", "Credentials", "secret"),
            Path.Combine(appData, "Microsoft", "Protect", "masterkey"),
            Path.Combine(localAppData, "Microsoft", "Credentials", "secret"),
            Path.Combine(localAppData, "Microsoft", "Protect", "masterkey"),
            Path.Combine(profile, ".kube", "config"),
            Path.Combine(profile, ".ssh", "config"),
        };

        foreach (var path in blockedPaths)
        {
            Assert.NotNull(McpHelpers.BlockedUploadReason(path, FakeDataDir, FakeRootDir));
            Assert.NotNull(McpImport.BlockedPathReason(path, FakeDataDir, FakeRootDir, FakeSshDir, allowSshDir: false));
        }
    }

    [Fact]
    public void K8sBlockedSourcePath_AllowsKubeConfig_StillBlocksOtherCredentials()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var kubeConfig = Path.Combine(profile, ".kube", "config");
        var sshConfig = Path.Combine(profile, ".ssh", "config");
        var awsCreds = Path.Combine(profile, ".aws", "credentials");

        Assert.Null(McpK8sRules.BlockedSourcePath(kubeConfig, FakeDataDir, FakeRootDir, FakeSshDir));
        Assert.NotNull(McpK8sRules.BlockedSourcePath(sshConfig, FakeDataDir, FakeRootDir, FakeSshDir));
        Assert.NotNull(McpK8sRules.BlockedSourcePath(awsCreds, FakeDataDir, FakeRootDir, FakeSshDir));
    }

    [Theory]
    [InlineData(@"/??/C:\Windows\win.ini")]
    [InlineData(@"\??\C:\Windows\win.ini")]
    [InlineData(@"\\?\C:\Windows\win.ini")]
    [InlineData(@"\\.\pipe\test")]
    public void DevicePaths_RejectedByUploadAndImport(string path)
    {
        Assert.NotNull(McpHelpers.BlockedUploadReason(path, FakeDataDir, FakeRootDir));
        Assert.NotNull(McpImport.BlockedPathReason(path, FakeDataDir, FakeRootDir, FakeSshDir, allowSshDir: false));
    }

    [Theory]
    [InlineData(@"C:\work\id_rsa")]
    [InlineData(@"C:\work\id_custom")]
    [InlineData(@"C:\work\id_ed25519.")]
    [InlineData(@"C:\work\.git-credentials")]
    [InlineData(@"C:\work\.netrc")]
    [InlineData(@"C:\work\_netrc")]
    [InlineData(@"C:\work\.vault-token")]
    [InlineData(@"C:\work\.npmrc")]
    [InlineData(@"C:\work\.pypirc")]
    [InlineData(@"C:\work\.pgpass")]
    [InlineData(@"C:\work\.my.cnf")]
    [InlineData(@"C:\work\credentials.tfrc.json")]
    [InlineData(@"C:\work\server.ppk")]
    [InlineData(@"C:\work\server.pem")]
    [InlineData(@"C:\work\server.pem.")]
    [InlineData(@"C:\work\server.pem ")]
    [InlineData(@"C:\work\server.key")]
    [InlineData(@"C:\work\cert.pfx")]
    [InlineData(@"C:\work\cert.p12")]
    [InlineData(@"C:\work\vault.kdbx")]
    [InlineData(@"C:\work\trust.jks")]
    [InlineData(@"C:\work\app.keystore")]
    [InlineData(@"C:\work\krb5.keytab")]
    [InlineData(@"C:\work\prod.tfvars")]
    [InlineData(@"C:\work\terraform.tfstate")]
    public void CredentialFilenamesAndExtensions_Blocked(string path)
    {
        Assert.NotNull(McpHelpers.BlockedUploadReason(path, FakeDataDir, FakeRootDir));
        Assert.NotNull(McpImport.BlockedPathReason(path, FakeDataDir, FakeRootDir, FakeSshDir, allowSshDir: false));
    }

    [Theory]
    [InlineData(@"C:\work\hosts.csv")]
    [InlineData(@"C:\work\id_rsa.pub")]
    public void BenignPaths_Allowed(string path)
    {
        Assert.Null(McpHelpers.BlockedUploadReason(path, FakeDataDir, FakeRootDir));
        Assert.Null(McpImport.BlockedPathReason(path, FakeDataDir, FakeRootDir, FakeSshDir, allowSshDir: false));
    }

    [Fact]
    public void AwsSharedCredentialsEnvFile_Blocked()
    {
        const string varName = "AWS_SHARED_CREDENTIALS_FILE";
        var original = Environment.GetEnvironmentVariable(varName);
        var customPath = Path.Combine(Path.GetTempPath(), $"nubis-audit12-awscreds-{Guid.NewGuid():N}");
        try
        {
            Environment.SetEnvironmentVariable(varName, customPath);
            Assert.NotNull(McpHelpers.BlockedUploadReason(customPath, FakeDataDir, FakeRootDir));
            Assert.NotNull(McpImport.BlockedPathReason(customPath, FakeDataDir, FakeRootDir, FakeSshDir, allowSshDir: false));
        }
        finally
        {
            Environment.SetEnvironmentVariable(varName, original);
        }
    }

    // ---------------------------------------------------------------- Fix 3: AcquirePerKeyGateAsync

    [Fact]
    public async Task AcquirePerKeyGateAsync_SerializesSameKeyAndAllowsDifferentKeys()
    {
        var table = new ConditionalWeakTable<object, SemaphoreSlim>();
        var keyA = new object();
        var keyB = new object();

        using var gateA1 = await MainWindow.AcquirePerKeyGateAsync(table, keyA, CancellationToken.None);

        // Different key acquires immediately while keyA is held
        using var gateB = await MainWindow.AcquirePerKeyGateAsync(table, keyB, CancellationToken.None);

        // Second waiter on keyA must wait until gateA1 is disposed
        var secondTask = MainWindow.AcquirePerKeyGateAsync(table, keyA, CancellationToken.None);
        Assert.False(secondTask.IsCompleted);

        gateA1.Dispose();
        gateA1.Dispose(); // double-dispose must be a no-op

        using var gateA2 = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(secondTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AcquirePerKeyGateAsync_CancellationDoesNotReleaseHolder()
    {
        var table = new ConditionalWeakTable<object, SemaphoreSlim>();
        var key = new object();

        using var holder = await MainWindow.AcquirePerKeyGateAsync(table, key, CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MainWindow.AcquirePerKeyGateAsync(table, key, cts.Token));

        // Holder still owns the gate; a new waiter must still block until holder disposes
        var nextWaiter = MainWindow.AcquirePerKeyGateAsync(table, key, CancellationToken.None);
        Assert.False(nextWaiter.IsCompleted);

        holder.Dispose();
        using var next = await nextWaiter.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(nextWaiter.IsCompletedSuccessfully);
    }

    // ---------------------------------------------------------------- Fix 4: CheckCmd stdin-hanging after non-pipe separators

    [Theory]
    [InlineData("echo hi && findstr foo")]
    [InlineData("echo hi & findstr foo")]
    [InlineData("echo hi || findstr foo")]
    [InlineData("echo hi && find \"foo\"")]
    [InlineData("echo hi & sort")]
    [InlineData("echo hi || sort")]
    [InlineData("findstr foo")]
    [InlineData("sort")]
    public void CheckCmd_StdinWaitingFilterAfterNonPipeSeparator_Rejected(string cmd) =>
        Assert.False(Cmd(cmd));

    [Theory]
    [InlineData("echo hi | findstr foo")]
    [InlineData("dir | sort")]
    [InlineData("echo hi && findstr foo C:\\logs\\a.log")]
    [InlineData("echo hi && sort C:\\logs\\a.log")]
    [InlineData("echo hi && dir | findstr foo")]
    public void CheckCmd_PipedOrWithFileOperand_Allowed(string cmd) =>
        Assert.True(Cmd(cmd));

    // ---------------------------------------------------------------- Fix 5: ClusterStaleReason

    [Fact]
    public void ClusterStaleReason_DetectsDeletionAndMutations()
    {
        var id = Guid.NewGuid();
        var approved = new K8sCluster
        {
            Id = id,
            Name = "prod",
            Endpoint = "https://k8s-a.example.com",
            ContextName = "ctx-a",
            DefaultNamespace = "ns-a",
        };
        var same = new K8sCluster
        {
            Id = id,
            Name = "prod-renamed",
            Endpoint = "https://k8s-a.example.com",
            ContextName = "ctx-a",
            DefaultNamespace = "ns-a",
        };

        Assert.Null(McpK8sRules.ClusterStaleReason(approved, same, checkDefaultNamespace: true));
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, null, checkDefaultNamespace: true));
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, null, checkDefaultNamespace: false));

        var changedEndpoint = new K8sCluster
        {
            Id = id,
            Endpoint = "https://k8s-evil.example.com",
            ContextName = "ctx-a",
            DefaultNamespace = "ns-a",
        };
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, changedEndpoint, checkDefaultNamespace: false));

        var changedContext = new K8sCluster
        {
            Id = id,
            Endpoint = "https://k8s-a.example.com",
            ContextName = "ctx-other",
            DefaultNamespace = "ns-a",
        };
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, changedContext, checkDefaultNamespace: false));

        var changedNamespace = new K8sCluster
        {
            Id = id,
            Endpoint = "https://k8s-a.example.com",
            ContextName = "ctx-a",
            DefaultNamespace = "ns-b",
        };
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, changedNamespace, checkDefaultNamespace: true));
        Assert.Null(McpK8sRules.ClusterStaleReason(approved, changedNamespace, checkDefaultNamespace: false));
    }
}
