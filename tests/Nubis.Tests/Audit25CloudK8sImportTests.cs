using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// Audit 25 — Cloud / K8s / Import 보안·동시성 회귀 테스트 (CKI-01, CKI-02, CKI-03, CKI-04)
/// </summary>
public sealed class Audit25CloudK8sImportTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataDir;
    private readonly string _sshDir;
    private readonly string _workDir;

    public Audit25CloudK8sImportTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nubis-audit25-" + Guid.NewGuid().ToString("N"));
        _dataDir = Path.Combine(_root, "data");
        _sshDir = Path.Combine(_root, "ssh");
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_sshDir);
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string WriteTempFile(string name, string content, string? dir = null)
    {
        var targetDir = dir ?? _workDir;
        Directory.CreateDirectory(targetDir);
        var path = Path.Combine(targetDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private const string SampleKubeYaml = """
        apiVersion: v1
        kind: Config
        current-context: ctx-a
        clusters:
        - name: c-a
          cluster:
            server: https://a.example.com:6443
        users:
        - name: u-a
          user:
            token: dummy-token
        contexts:
        - name: ctx-a
          context:
            cluster: c-a
            user: u-a
        """;

    private const string SecondKubeYaml = """
        apiVersion: v1
        kind: Config
        clusters:
        - name: c-b
          cluster:
            server: https://b.example.com:6443
        users:
        - name: u-b
          user:
            token: dummy-token-b
        contexts:
        - name: ctx-b
          context:
            cluster: c-b
            user: u-b
        """;

    // ---------------------------------------------------------------- CKI-01: ReadSafeDefault & ReadFile

    [Fact]
    public void ReadSafeDefault_EmptyPaths_FailsClosed()
    {
        var src = McpK8sRules.ReadSafeDefault(Array.Empty<string>(), _dataDir, null, _sshDir);
        Assert.NotNull(src.Error);
        Assert.Empty(src.Yaml);
    }

    [Fact]
    public void ReadSafeDefault_SingleMissingFile_ReturnsError()
    {
        var missing = Path.Combine(_workDir, "does-not-exist.yaml");
        var src = McpK8sRules.ReadSafeDefault(new[] { missing }, _dataDir, null, _sshDir);
        Assert.NotNull(src.Error);
        Assert.Empty(src.Yaml);
    }

    [Fact]
    public void ReadSafeDefault_MultiFile_SkipsMissingAndMergesExisting()
    {
        var a = WriteTempFile("a.yaml", SampleKubeYaml);
        var b = WriteTempFile("b.yaml", SecondKubeYaml);
        var missing = Path.Combine(_workDir, "missing.yaml");

        var src = McpK8sRules.ReadSafeDefault(new[] { missing, a, b }, _dataDir, null, _sshDir);
        Assert.Null(src.Error);
        Assert.Null(src.BaseDir);
        Assert.Contains("ctx-a", src.Yaml);
        Assert.Contains("ctx-b", src.Yaml);
        Assert.NotNull(src.AllowedDirs);
        Assert.Contains(_workDir, src.AllowedDirs!, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadSafeDefault_MultiFile_AllMissing_ReturnsError()
    {
        var m1 = Path.Combine(_workDir, "m1.yaml");
        var m2 = Path.Combine(_workDir, "m2.yaml");
        var src = McpK8sRules.ReadSafeDefault(new[] { m1, m2 }, _dataDir, null, _sshDir);
        Assert.NotNull(src.Error);
    }

    [Theory]
    [InlineData(@"\\nonexistent-audit25-host.invalid\share\kubeconfig")]
    [InlineData(@"\\.\pipe\audit25-nonexistent")]
    [InlineData(@"\\?\C:\Windows\System32\drivers\etc\hosts")]
    public void ReadSafeDefault_MultiFile_WithBlockedUncOrDevice_FailsClosedBeforeProbe(string badPath)
    {
        var valid = WriteTempFile("valid.yaml", SampleKubeYaml);
        var src = McpK8sRules.ReadSafeDefault(new[] { valid, badPath }, _dataDir, null, _sshDir);
        Assert.NotNull(src.Error);
        Assert.Empty(src.Yaml);
    }

    [Fact]
    public void ReadSafeDefault_ProtectedDataAndSshDirs_Blocked()
    {
        var inData = WriteTempFile("cfg.yaml", SampleKubeYaml, _dataDir);
        var inSsh = WriteTempFile("cfg.yaml", SampleKubeYaml, _sshDir);

        Assert.NotNull(McpK8sRules.ReadSafeDefault(new[] { inData }, _dataDir, null, _sshDir).Error);
        Assert.NotNull(McpK8sRules.ReadSafeDefault(new[] { inSsh }, _dataDir, null, _sshDir).Error);
    }

    [Fact]
    public void ReadSafeDefault_PrivateKeyContent_Blocked()
    {
        var keyFile = WriteTempFile("not-a-key.yaml", "-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----\n");
        var src = McpK8sRules.ReadSafeDefault(new[] { keyFile }, _dataDir, null, _sshDir);
        Assert.NotNull(src.Error);
        Assert.Empty(src.Yaml);
    }

    [Theory]
    [InlineData(@"\\.\NUL")]
    [InlineData(@"\\?\C:\nonexistent\kubeconfig")]
    public void ReadFile_DevicePath_Rejected(string path)
    {
        var dir = KubeconfigImport.ReadFile(path, out var text, out var err);
        Assert.Null(dir);
        Assert.NotNull(err);
        Assert.Empty(text);
    }

    [Fact]
    public void ReadFile_MissingFile_ReturnsNullWithoutError()
    {
        var missing = Path.Combine(_workDir, "no-such-kubeconfig.yaml");
        var dir = KubeconfigImport.ReadFile(missing, out var text, out var err);
        Assert.Null(dir);
        Assert.Null(err);
        Assert.Empty(text);
    }

    [Fact]
    public void ReadFile_Oversized_RejectedByStreamingCap()
    {
        var big = Path.Combine(_workDir, "big.yaml");
        File.WriteAllText(big, new string('a', Kubeconfig.MaxChars + 1));

        var dir = KubeconfigImport.ReadFile(big, out var text, out var err);
        Assert.Null(dir);
        Assert.NotNull(err);
        Assert.Empty(text);
    }

    [Fact]
    public void ReadFile_And_ReadSafeSource_SymlinkBaseDirConsistent()
    {
        var realDir = Path.Combine(_workDir, "real");
        var realFile = WriteTempFile("config", SampleKubeYaml, realDir);
        var linkFile = Path.Combine(_workDir, "link-config");
        try
        {
            File.CreateSymbolicLink(linkFile, realFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Skip cleanly when OS denies symlink creation privilege
            return;
        }

        var safe = McpK8sRules.ReadSafeDefault(new[] { linkFile }, _dataDir, null, _sshDir);
        var uiDir = KubeconfigImport.ReadFile(linkFile, out var uiText, out var uiErr);

        Assert.Null(safe.Error);
        Assert.Null(uiErr);
        Assert.Equal(safe.Yaml, uiText);
        Assert.Equal(safe.BaseDir, uiDir, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(realDir, uiDir, StringComparer.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- CKI-02: AzureProvider.IsValidAksResourceId

    [Theory]
    [InlineData("/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/my-rg/providers/Microsoft.ContainerService/managedClusters/my-aks", "00000000-0000-0000-0000-000000000000", true)]
    [InlineData("/SUBSCRIPTIONS/00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/rg.1(prod)/PROVIDERS/microsoft.containerservice/MANAGEDCLUSTERS/aks-1", "00000000-0000-0000-0000-000000000000", true)]
    [InlineData("/subscriptions/sub-1/resourceGroups/개발그룹.1(kr)/providers/Microsoft.ContainerService/managedClusters/my-aks", "SUB-1", true)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks", null, true)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks", "sub-2", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/%2e%2e/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/%2E%2E/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg%2fextra/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/../providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/./providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks/extra", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks/", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks?x=1", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks#frag", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg\\x/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/my rg/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("/subscriptions/sub-1/resourceGroups/rg\n/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    [InlineData("", "sub-1", false)]
    [InlineData("subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.ContainerService/managedClusters/aks", "sub-1", false)]
    public void IsValidAksResourceId_Matrix(string id, string? expectedSub, bool expected)
    {
        Assert.Equal(expected, AzureProvider.IsValidAksResourceId(id, expectedSub));
    }

    [Fact]
    public void HasExpectedAksCredentialPath_AllowsUnicodeResourceGroup()
    {
        const string id = "/subscriptions/sub-1/resourceGroups/개발그룹.1(kr)/providers/Microsoft.ContainerService/managedClusters/my-aks";
        Assert.True(AzureProvider.IsValidAksResourceId(id, "sub-1"));
        var credUri = new Uri($"https://management.azure.com{id}/listClusterUserCredential?api-version=2024-02-01");
        Assert.True(AzureProvider.HasExpectedAksCredentialPath(credUri, id));
        Assert.Equal($"{id}/listClusterUserCredential", credUri.GetComponents(UriComponents.Path, UriFormat.Unescaped).StartsWith('/')
            ? credUri.GetComponents(UriComponents.Path, UriFormat.Unescaped)
            : "/" + credUri.GetComponents(UriComponents.Path, UriFormat.Unescaped));
        Assert.False(AzureProvider.HasExpectedAksCredentialPath(
            new Uri("https://management.azure.com/subscriptions/sub-1/resourceGroups/other/providers/Microsoft.ContainerService/managedClusters/my-aks/listClusterUserCredential?api-version=2024-02-01"),
            id));
    }

    // ---------------------------------------------------------------- CKI-03: Kubectl executable safety

    [Theory]
    [InlineData("kubectl*")]
    [InlineData("kubectl?")]
    [InlineData("kubectl|cmd")]
    public void CommandExists_InvalidFileNameChars_ReturnsFalse(string cmd)
    {
        Assert.False(Kubectl.CommandExists(cmd));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\nonexistent-audit25.invalid\share\kubectl.exe")]
    [InlineData(@"\\.\pipe\kubectl.exe")]
    [InlineData(@"\\?\C:\Windows\System32\cmd.exe")]
    [InlineData("relative\\kubectl.exe")]
    public void IsSafeLocalExecutableFile_RejectsUnsafeOrRelative(string path)
    {
        Assert.False(Kubectl.IsSafeLocalExecutableFile(path));
        if (!string.IsNullOrWhiteSpace(path))
            Assert.Null(Kubectl.Locate(path));
    }

    [Fact]
    public void IsSafeLocalExecutableFile_AllowsNormalLocalFile()
    {
        var exe = WriteTempFile("kubectl.exe", "MZ");
        Assert.True(Kubectl.IsSafeLocalExecutableFile(exe));
        Assert.Equal(exe, Kubectl.Locate(exe));
    }

    [Fact]
    public void CommandExists_AbsolutePath_SafeAllowedUnsafeRejected()
    {
        var exe = WriteTempFile("my-exec-plugin.exe", "MZ");
        Assert.True(Kubectl.CommandExists(exe));
        Assert.False(Kubectl.CommandExists(Path.Combine(_workDir, "missing-exec-plugin.exe")));
        Assert.False(Kubectl.CommandExists(@"\\nonexistent-audit25.invalid\share\kubectl.exe"));
        Assert.False(Kubectl.CommandExists(@"\\.\pipe\kubectl.exe"));
        Assert.False(Kubectl.CommandExists(@"\\?\C:\Windows\System32\cmd.exe"));
    }

    [Fact]
    public void IsSafeLocalExecutableFile_AllowsLocalSymlinkToLocalFile()
    {
        var target = WriteTempFile("real-kubectl.exe", "MZ");
        var link = Path.Combine(_workDir, "link-kubectl.exe");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        Assert.True(Kubectl.IsSafeLocalExecutableFile(link));
        Assert.Equal(link, Kubectl.Locate(link));
    }

    // ---------------------------------------------------------------- CKI-04: Modal TOCTOU plan re-filtering

    [Fact]
    public void StillRemovable_DropsDeletedAndNewlySelectedClusters()
    {
        var p1 = new CloudProfile { Id = Guid.NewGuid(), Provider = CloudProvider.Aws, Name = "p1", DisplayName = "g1" };
        var p2 = new CloudProfile { Id = Guid.NewGuid(), Provider = CloudProvider.Aws, Name = "p2", DisplayName = "g2" };
        var c1 = new K8sCluster { Name = "c1", CloudProfileId = p1.Id };
        var c2 = new K8sCluster { Name = "c2", CloudProfileId = p1.Id };
        var c3 = new K8sCluster { Name = "c3", CloudProfileId = p2.Id };

        // c2 was deleted while modal was open; p2 became selected while modal was open
        var approved = new[] { c1, c2, c3 };
        var current = new[] { c1, c3 };
        var selected = new HashSet<Guid> { p2.Id };

        var removable = McpK8sRules.StillRemovable(approved, current, selected);
        Assert.Single(removable);
        Assert.Equal(c1.Id, removable[0].Id);
    }

    [Fact]
    public void PlanRefilter_DropsProfilesRemovedWhileModalOpen()
    {
        var kept = new CloudProfile { Id = Guid.NewGuid(), Provider = CloudProvider.Aws, Name = "kept", DisplayName = "kept", SyncClusters = true };
        var removed = new CloudProfile { Id = Guid.NewGuid(), Provider = CloudProvider.Aws, Name = "removed", DisplayName = "removed", SyncClusters = true };
        var initial = new[] { kept, removed };
        var live = new List<CloudProfile> { kept };

        var plan = K8sProfilePick.Make(initial, new HashSet<Guid> { kept.Id, removed.Id }, Array.Empty<K8sCluster>(), removeUnselected: false);
        var filtered = new K8sProfilePick.Plan(
            plan.Fetch.Where(live.Contains).ToList(),
            plan.Disable.Where(live.Contains).ToList(),
            McpK8sRules.StillRemovable(plan.Remove, Array.Empty<K8sCluster>(), new HashSet<Guid> { kept.Id, removed.Id }));

        Assert.Single(filtered.Fetch);
        Assert.Same(kept, filtered.Fetch[0]);
        Assert.Empty(filtered.Disable);
        Assert.Empty(filtered.Remove);
    }
}
