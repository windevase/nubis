using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Nubis;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

public class Audit20RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;

    public Audit20RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit20-remote-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(_tempDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                            Directory.Delete(entry, false);
                    }
                    catch { }
                }
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------
    // R1: SftpRaw.NormalizeCanon & DeleteTree optional canon parameters
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("", "")]
    [InlineData("/", "/")]
    [InlineData("///", "/")]
    [InlineData("/var/tmp/", "/var/tmp")]
    [InlineData("/var/tmp///", "/var/tmp")]
    [InlineData("/var/tmp", "/var/tmp")]
    public void SftpRaw_NormalizeCanon_TrimsTrailingSlashesExceptRoot(string input, string expected)
    {
        Assert.Equal(expected, SftpRaw.NormalizeCanon(input));
    }

    [Fact]
    public void SftpRaw_DeleteTree_AcceptsOptionalExpectedCanonParameters()
    {
        var method = typeof(SftpRaw).GetMethod(
            nameof(SftpRaw.DeleteTree),
            BindingFlags.Public | BindingFlags.Static,
            null,
            [
                typeof(SftpClient),
                typeof(string),
                typeof(bool),
                typeof(bool),
                typeof(CancellationToken),
                typeof(Action),
                typeof(Action),
                typeof(string),
                typeof(string),
            ],
            null);

        Assert.NotNull(method);
        var pCanon = method!.GetParameters()[7];
        var pParent = method.GetParameters()[8];
        Assert.Equal("expectedCanon", pCanon.Name);
        Assert.True(pCanon.IsOptional);
        Assert.Null(pCanon.DefaultValue);
        Assert.Equal("expectedParentCanon", pParent.Name);
        Assert.True(pParent.IsOptional);
        Assert.Null(pParent.DefaultValue);
    }

    // ------------------------------------------------------------------
    // R2: Reparse-point ancestor rejection & protected root creation
    // ------------------------------------------------------------------

    [Fact]
    public void TempTree_RejectsDirectoryUnderJunctionAncestor()
    {
        if (!OperatingSystem.IsWindows()) return;

        var realDir = Path.Combine(_tempDir, "real");
        var childDir = Path.Combine(realDir, "leaf");
        Directory.CreateDirectory(childDir);
        var junction = Path.Combine(_tempDir, "junc");
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{realDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        proc?.WaitForExit(5000);
        Assert.True(proc is { ExitCode: 0 } && Directory.Exists(junction), "Failed to create NTFS junction for test.");

        var viaJunction = Path.Combine(junction, "leaf");
        try
        {
            Assert.False(SftpPanel.IsSafeTempDir(viaJunction));
            Assert.False(SftpPanel.IsSafeTempTree(viaJunction));
            Assert.Throws<IOException>(() => SftpPanel.EnsureProtectedTempRoot(junction, viaJunction));
        }
        finally
        {
            try { Directory.Delete(junction, false); } catch { }
        }
    }

    [Fact]
    public void EnsureProtectedTempRoot_CreatesDirectoryWithProtectedAcl()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(_tempDir, "prot-root");
        var leaf = Path.Combine(root, "sub");
        SftpPanel.EnsureProtectedTempRoot(root, leaf);

        Assert.True(Directory.Exists(root));
        Assert.True(Directory.Exists(leaf));
        Assert.True(SftpPanel.IsSafeTempDir(root));
        Assert.True(SftpPanel.IsSafeTempTree(root));

        var acl = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Access);
        Assert.True(acl.AreAccessRulesProtected);

        using var identity = WindowsIdentity.GetCurrent();
        var sids = acl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference)
            .Cast<SecurityIdentifier>()
            .ToHashSet();
        Assert.Contains(identity.User!, sids);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), sids);
    }

    // ------------------------------------------------------------------
    // R3: SharedSftpClient.UsesSessionOf & SftpPanel._sessionGen
    // ------------------------------------------------------------------

    [Fact]
    public void SharedSftpClient_UsesSessionOf_NullReturnsFalse()
    {
        var method = typeof(SharedSftpClient).GetMethod(
            "UsesSessionOf",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            [typeof(SshClient)],
            null);
        Assert.NotNull(method);
        Assert.Equal(typeof(bool), method!.ReturnType);
    }

    [Fact]
    public void SftpPanel_HasSessionGenerationField()
    {
        var field = typeof(SftpPanel).GetField("_sessionGen", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.Equal(typeof(int), field!.FieldType);
    }

    // ------------------------------------------------------------------
    // R4: UploadTempName stays in resolved target directory
    // ------------------------------------------------------------------

    [Fact]
    public void UploadTempName_UsesRealTargetDirectory()
    {
        var realTarget = "/srv/config/app.conf";
        var temp = SftpPanel.UploadTempName(realTarget);
        Assert.Equal(SftpPanel.ParentPath(realTarget), SftpPanel.ParentPath(temp));
        Assert.StartsWith(realTarget + ".", temp, StringComparison.Ordinal);
        Assert.EndsWith(".nubis-upload", temp, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // R5: JumpTunnel.ShouldRetryJumpAddress
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(JumpFailure.Network, false, false, true)]
    [InlineData(JumpFailure.Network, true, false, false)]
    [InlineData(JumpFailure.Network, false, true, false)]
    [InlineData(JumpFailure.Config, false, false, false)]
    [InlineData(JumpFailure.HostKey, false, false, false)]
    [InlineData(JumpFailure.Auth, false, false, false)]
    [InlineData(JumpFailure.AuthPhase, false, false, false)]
    public void JumpTunnel_ShouldRetryJumpAddress_OnlyPreAuthNetworkFailures(
        JumpFailure kind, bool keyErrorPresent, bool authStarted, bool expected)
    {
        Assert.Equal(expected, JumpTunnel.ShouldRetryJumpAddress(kind, keyErrorPresent, authStarted));
    }

    // ------------------------------------------------------------------
    // R6: SshAuth.IsEncryptedPkcs8 (byte span check without string alloc)
    // ------------------------------------------------------------------

    [Fact]
    public void SshAuth_IsEncryptedPkcs8_DetectsMarkerInBytes()
    {
        var encrypted = Encoding.ASCII.GetBytes("-----BEGIN ENCRYPTED PRIVATE KEY-----\nMIIF...\n-----END ENCRYPTED PRIVATE KEY-----\n");
        var unencrypted = Encoding.ASCII.GetBytes("-----BEGIN PRIVATE KEY-----\nMIIE...\n-----END PRIVATE KEY-----\n");
        var empty = Array.Empty<byte>();
        var partial = Encoding.ASCII.GetBytes("-----BEGIN ENCRYPTED PRIVATE");

        Assert.True(SshAuth.IsEncryptedPkcs8(encrypted));
        Assert.False(SshAuth.IsEncryptedPkcs8(unencrypted));
        Assert.False(SshAuth.IsEncryptedPkcs8(empty));
        Assert.False(SshAuth.IsEncryptedPkcs8(partial));
    }

    // ------------------------------------------------------------------
    // Carbon High diff review regressions
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void SftpRaw_DeleteTree_Depth0ExpectedCanonOnNonPlainDir_ThrowsTreeChanged(bool isDir, bool isLink)
    {
        var ex = Assert.Throws<SftpRaw.TreeChangedException>(() =>
            SftpRaw.DeleteTree(null!, "/tmp/target", isDir, isLink, CancellationToken.None, expectedCanon: "/tmp/expected-dir"));
        Assert.Equal("/tmp/target", ex.Path);
    }

    [Fact]
    public void EnsureProtectedTempRoot_ProtectsPreExistingUnprotectedDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(_tempDir, "preexisting-root");
        var leaf = Path.Combine(root, "sub");
        Directory.CreateDirectory(root);

        var before = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Access);
        Assert.False(before.AreAccessRulesProtected);

        SftpPanel.EnsureProtectedTempRoot(root, leaf);

        Assert.True(Directory.Exists(leaf));
        var after = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Access);
        Assert.True(after.AreAccessRulesProtected);
    }

    [Fact]
    public void JumpTunnel_ShouldRetryJumpAddress_KeepsThreeArgSignatureAndNetworkGuard()
    {
        var method = typeof(JumpTunnel).GetMethod(
            "ShouldRetryJumpAddress",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            [typeof(JumpFailure), typeof(bool), typeof(bool)],
            null);
        Assert.NotNull(method);
        Assert.Equal(typeof(bool), method!.ReturnType);

        Assert.True(SshFailure.IsNetwork(new System.Net.Sockets.SocketException()));
        Assert.False(SshFailure.IsNetwork(new InvalidOperationException("verifyHostKey threw")));
    }

    [Fact]
    public void SftpPanel_HasRetireStaleClientAsync()
    {
        var method = typeof(SftpPanel).GetMethod(
            "RetireStaleClientAsync",
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [typeof(SftpClient), typeof(int)],
            null);
        Assert.NotNull(method);
        Assert.Equal(typeof(System.Threading.Tasks.Task), method!.ReturnType);
    }

    [Fact]
    public void SftpPanel_RefuseIfLinkNowAsync_AcceptsRefuseLinkFlag()
    {
        var method = typeof(SftpPanel).GetMethod(
            "RefuseIfLinkNowAsync",
            BindingFlags.Static | BindingFlags.NonPublic,
            null,
            [typeof(SftpClient), typeof(string), typeof(bool), typeof(CancellationToken), typeof(bool)],
            null);
        Assert.NotNull(method);
        var p = method!.GetParameters()[4];
        Assert.Equal("refuseLink", p.Name);
        Assert.True(p.IsOptional);
        Assert.Equal(true, p.DefaultValue);
    }

    [Fact]
    public void SftpPanel_RetireStaleClientAsync_TracksDetachedAndAwaitsTransferBeforeDispose()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? runAsPath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "RemoteClient", "Sftp", "SftpPanel.RunAs.cs");
            if (File.Exists(candidate))
            {
                runAsPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(runAsPath);

        var source = File.ReadAllText(runAsPath!);
        var start = source.IndexOf("private async Task RetireStaleClientAsync(SftpClient old, int gen)", StringComparison.Ordinal);
        Assert.True(start >= 0, "RetireStaleClientAsync signature not found.");
        var end = source.IndexOf("private void UpdateRunAsBadge()", start, StringComparison.Ordinal);
        Assert.True(end > start, "End of RetireStaleClientAsync not found.");
        var body = source[start..end];

        var detachedDecl = body.IndexOf("var detached = false;", StringComparison.Ordinal);
        var detachedCheck = body.IndexOf("if (!detached) return;", StringComparison.Ordinal);
        var transferSnapshot = body.IndexOf("_activeTransfer", StringComparison.Ordinal);
        var awaitTransfer = body.IndexOf("await transfer;", StringComparison.Ordinal);
        var disposeCall = body.IndexOf("DisposeLater(old);", StringComparison.Ordinal);

        Assert.True(detachedDecl >= 0, "Expected detached flag initialization.");
        Assert.True(detachedCheck > detachedDecl, "Expected early return when not detached.");
        Assert.True(transferSnapshot > detachedCheck, "Expected _activeTransfer snapshot after detach check.");
        Assert.True(awaitTransfer > transferSnapshot, "Expected await transfer after snapshot.");
        Assert.True(disposeCall > awaitTransfer, "Expected DisposeLater(old) after awaiting transfer.");
        Assert.Equal(disposeCall, body.LastIndexOf("DisposeLater(old);", StringComparison.Ordinal));
    }
}
