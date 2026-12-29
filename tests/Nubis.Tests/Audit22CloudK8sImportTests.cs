using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit22CloudK8sImportTests
{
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

    private static string NewTemp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit22-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ─── Fix 1: OciProvider.PrepareRefreshStartInfo & TryRefreshSessionAsync ───

    [Fact]
    public void F1_Oci_PrepareRefreshStartInfo_Scrubs_Transient_Env_And_Sets_Explicit_Vars()
    {
        const string transientKey = "CLAUDE_AUDIT22_TRANSIENT_ENV";
        var prev = Environment.GetEnvironmentVariable(transientKey);
        try
        {
            Environment.SetEnvironmentVariable(transientKey, "secret-value");
            Assert.True(ChildEnvironment.ShouldDrop(transientKey, ChildEnvironment.PersistentNames()));
            var cfg = @"C:\custom\oci\config";
            var psi = OciProvider.PrepareRefreshStartInfo("my-profile", cfg);

            Assert.Equal("1", psi.Environment["NoDefaultCurrentDirectoryInExePath"]);
            Assert.Equal(cfg, psi.Environment["OCI_CLI_CONFIG_FILE"]);
            Assert.Equal("True", psi.Environment["OCI_CLI_SUPPRESS_FILE_PERMISSIONS_WARNING"]);
            Assert.False(psi.Environment.ContainsKey(transientKey));
            Assert.Contains("/d", psi.ArgumentList);
            Assert.Contains("/c", psi.ArgumentList);
            Assert.Contains("my-profile", psi.ArgumentList);
        }
        finally
        {
            Environment.SetEnvironmentVariable(transientKey, prev);
        }
    }

    [Fact]
    public async Task F1_Oci_TryRefreshSessionAsync_Uses_Bounded_Read_And_Safe_Cleanup()
    {
        var big = new string('x', 50_000);
        using var reader = new StringReader(big);
        var (text, truncated) = await Kubectl.ReadCappedAsync(reader, 16384);
        Assert.True(truncated);
        Assert.True(text.Length < big.Length);

        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Cloud", "OciProvider.cs"));
        var start = source.IndexOf("private static async Task TryRefreshSessionAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private static InvalidOperationException LoginNeeded(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = source[start..end];

        Assert.Contains("PrepareRefreshStartInfo(", body);
        Assert.Contains("using var proc = Process.Start(psi);", body);
        Assert.Contains("ProcessJob.Add(proc);", body);
        Assert.Contains("Kubectl.ReadCappedAsync(", body);
        Assert.DoesNotContain("ReadToEndAsync()", body);
        Assert.Contains("WaitForExit(1000)", body);
        Assert.Contains("Task.WhenAll(outTask, errTask).ConfigureAwait(false)", body);
    }

    // ─── Fix 2: Kubeconfig.ShouldReadFileKey / FileReferences / Extract ───

    [Theory]
    [InlineData("certificate-authority-data: \"\", certificate-authority: \"ca.crt\"")]
    [InlineData("certificate-authority: \"ca.crt\", certificate-authority-data: \"\"")]
    public void F2_CaData_Empty_Does_Not_Suppress_CaFile_In_Both_Key_Orders(string clusterFields)
    {
        var dir = NewTemp();
        try
        {
            var caBytes = "AUDIT22-CA-BODY"u8.ToArray();
            File.WriteAllBytes(Path.Combine(dir, "ca.crt"), caBytes);
            var yaml =
                "apiVersion: v1\nkind: Config\n" +
                $"clusters:\n- name: c1\n  cluster: {{server: 'https://127.0.0.1:6443', {clusterFields}}}\n" +
                "users:\n- name: u1\n  user: {token: abc}\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

            var doc = Kubeconfig.Load(yaml);
            var r = Assert.Single(Kubeconfig.FileReferences(doc, "ctx", dir));
            Assert.Equal("certificate-authority", r.Field);

            var extracted = Kubeconfig.Extract(doc, "ctx", dir);
            Assert.Contains(Convert.ToBase64String(caBytes), extracted, StringComparison.Ordinal);
            Assert.DoesNotContain("certificate-authority:", extracted, StringComparison.Ordinal);
            Assert.Empty(Kubeconfig.FileReferences(Kubeconfig.Load(extracted), "ctx", null));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F2_Blank_IdpCaData_Does_Not_Suppress_IdpCaFile()
    {
        var dir = NewTemp();
        try
        {
            var idpBytes = "AUDIT22-IDP-CA"u8.ToArray();
            File.WriteAllBytes(Path.Combine(dir, "idp.pem"), idpBytes);
            var yaml =
                "apiVersion: v1\nkind: Config\n" +
                "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
                "users:\n- name: u1\n  user:\n    auth-provider:\n      name: oidc\n      config:\n" +
                "        idp-certificate-authority-data:\n" +
                "        idp-certificate-authority: \"idp.pem\"\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

            var doc = Kubeconfig.Load(yaml);
            var r = Assert.Single(Kubeconfig.FileReferences(doc, "ctx", dir));
            Assert.Equal("auth-provider.config.idp-certificate-authority", r.Field);

            var extracted = Kubeconfig.Extract(doc, "ctx", dir);
            Assert.Contains(Convert.ToBase64String(idpBytes), extracted, StringComparison.Ordinal);
            Assert.DoesNotContain("idp-certificate-authority:", extracted, StringComparison.Ordinal);
            Assert.Empty(Kubeconfig.FileReferences(Kubeconfig.Load(extracted), "ctx", null));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("token: \"stale\", tokenFile: \"tok\"")]
    [InlineData("tokenFile: \"tok\", token: \"stale\"")]
    [InlineData("token: \"\", tokenFile: \"tok\"")]
    [InlineData("tokenFile: \"tok\", token: \"\"")]
    public void F2_TokenFile_Wins_Over_Token_In_Both_Key_Orders(string userFields)
    {
        var dir = NewTemp();
        try
        {
            File.WriteAllText(Path.Combine(dir, "tok"), "FRESH-FILE-TOKEN\n", new UTF8Encoding(false));
            var yaml =
                "apiVersion: v1\nkind: Config\n" +
                "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
                $"users:\n- name: u1\n  user: {{{userFields}}}\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

            var doc = Kubeconfig.Load(yaml);
            var r = Assert.Single(Kubeconfig.FileReferences(doc, "ctx", dir));
            Assert.Equal("tokenFile", r.Field);

            var extracted = Kubeconfig.Extract(doc, "ctx", dir);
            Assert.Contains("FRESH-FILE-TOKEN", extracted, StringComparison.Ordinal);
            Assert.DoesNotContain("stale", extracted, StringComparison.Ordinal);
            Assert.DoesNotContain("tokenFile:", extracted, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F2_BlockedFile_Blocks_Unsafe_TokenFile_Even_When_Token_Is_Present()
    {
        var yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user: {token: \"stale\", tokenFile: \"~/.ssh/id_rsa\"}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

        var doc = Kubeconfig.Load(yaml);
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "ctx", @"C:\base", pasted: false));
    }

    // ─── Fix 4: Shared local symlink / reparse-point pre-block guard ───

    private static bool TryCreateDirSymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (PlatformNotSupportedException) { return false; }
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (PlatformNotSupportedException) { return false; }
    }

    [Fact]
    public void F4_TryResolveLocalLinks_Detects_Unc_Symlink_Without_Network_Touch()
    {
        var dir = NewTemp();
        try
        {
            var link = Path.Combine(dir, "unc-link");
            if (!TryCreateDirSymlink(link, @"\\198.51.100.10\share"))
                return; // Symlink privilege unavailable on this host

            var target = Path.Combine(link, "secret.crt");
            Assert.True(McpHelpers.TryResolveLocalLinks(target, out _, out var rawTarget));
            Assert.NotNull(rawTarget);
            Assert.StartsWith(@"\\198.51.100.10\share", rawTarget, StringComparison.OrdinalIgnoreCase);

            Assert.NotNull(McpK8sRules.BlockedReferencedFile(target, Path.Combine(dir, "data"), null, Path.Combine(dir, "ssh")));
            Assert.NotNull(KubeFileGuard.Blocked(target, target, Path.Combine(dir, "data"), null));
            Assert.NotNull(SshConfigImport.WithNetworkBlock(null, dir)(target));
            Assert.NotNull(AnsibleInventoryImport.WithDefaultBlock(null, dir)(target));
            Assert.NotNull(KubectlArgs.FileArgReason(target));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F4_TryResolveLocalLinks_Detects_Dangling_Ssh_Symlink()
    {
        var dir = NewTemp();
        try
        {
            var sshDir = Path.Combine(dir, ".ssh");
            var danglingTarget = Path.Combine(sshDir, "id_rsa");
            var link = Path.Combine(dir, "key-link.pem");
            if (!TryCreateFileSymlink(link, danglingTarget))
                return; // Symlink privilege unavailable on this host

            Assert.True(McpHelpers.TryResolveLocalLinks(link, out var resolved, out var rawTarget));
            Assert.Null(rawTarget);
            Assert.Equal(Path.GetFullPath(danglingTarget), resolved, ignoreCase: true);

            Assert.NotNull(McpK8sRules.BlockedReferencedFile(link, Path.Combine(dir, "data"), null, sshDir));
            Assert.NotNull(KubeFileGuard.Blocked(link, link, Path.Combine(dir, "data"), null));
            Assert.NotNull(KubectlArgs.FileArgReason(link));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F4_TryResolveLocalLinks_Handles_NonExistent_And_Regular_Paths()
    {
        var dir = NewTemp();
        try
        {
            var existing = Path.Combine(dir, "ok.txt");
            File.WriteAllText(existing, "hello", new UTF8Encoding(false));
            Assert.True(McpHelpers.TryResolveLocalLinks(existing, out var resolved1, out var raw1));
            Assert.Null(raw1);
            Assert.Equal(existing, resolved1, ignoreCase: true);

            var missing = Path.Combine(dir, "no-such-dir", "no-such-file.txt");
            Assert.True(McpHelpers.TryResolveLocalLinks(missing, out var resolved2, out var raw2));
            Assert.Null(raw2);
            Assert.Equal(missing, resolved2, ignoreCase: true);

            Assert.True(McpHelpers.TryResolveLocalLinks(@"\\198.51.100.10\share\a", out _, out var rawUnc));
            Assert.Equal(@"\\198.51.100.10\share\a", rawUnc);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── Phase 3: Raw FSCTL_GET_REPARSE_POINT, BlockedPathReason, BlockedUploadReason, allowedUncRoot ───

    private static byte[] BuildMountPointBuffer(string substituteName, string printName = "")
    {
        var subBytes = Encoding.Unicode.GetBytes(substituteName);
        var printBytes = Encoding.Unicode.GetBytes(printName);
        var pathBufLen = subBytes.Length + 2 + printBytes.Length + 2;
        var dataLen = 8 + pathBufLen;
        var buf = new byte[8 + dataLen];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)dataLen);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0); // SubOffset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), (ushort)subBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), (ushort)(subBytes.Length + 2)); // PrintOffset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), (ushort)printBytes.Length);
        subBytes.CopyTo(buf, 16);
        printBytes.CopyTo(buf, 16 + subBytes.Length + 2);
        return buf;
    }

    private static byte[] BuildSymlinkBuffer(string substituteName, bool isRelative, string printName = "")
    {
        var subBytes = Encoding.Unicode.GetBytes(substituteName);
        var printBytes = Encoding.Unicode.GetBytes(printName);
        var pathBufLen = subBytes.Length + 2 + printBytes.Length + 2;
        var dataLen = 12 + pathBufLen;
        var buf = new byte[8 + dataLen];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0xA000000Cu); // IO_REPARSE_TAG_SYMLINK
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)dataLen);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0); // SubOffset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), (ushort)subBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), (ushort)(subBytes.Length + 2)); // PrintOffset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), (ushort)printBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), isRelative ? 1u : 0u);
        subBytes.CopyTo(buf, 20);
        printBytes.CopyTo(buf, 20 + subBytes.Length + 2);
        return buf;
    }

    [Theory]
    [InlineData(@"\??\C:\safe")]
    [InlineData(@"\??\Volume{12345678-1234-1234-1234-1234567890ab}\Users\me\AppData\Local\Nubis")]
    [InlineData(@"\??\GLOBALROOT\Device\Mup\198.51.100.10\share")]
    [InlineData(@"\??\UNC\198.51.100.10\share")]
    public void P3_TryParseReparseTarget_MountPoint_Preserves_NtPrefix(string subName)
    {
        var buf = BuildMountPointBuffer(subName);
        Assert.True(McpHelpers.TryParseReparseTarget(buf, out var target, out var isRel));
        Assert.Equal(subName, target);
        Assert.False(isRel);
    }

    [Theory]
    [InlineData(@"\??\UNC\198.51.100.10\share\a.pem", false)]
    [InlineData(@"..\secret\id_rsa", true)]
    public void P3_TryParseReparseTarget_Symlink_AbsoluteAndRelative(string subName, bool expectedRel)
    {
        var buf = BuildSymlinkBuffer(subName, expectedRel);
        Assert.True(McpHelpers.TryParseReparseTarget(buf, out var target, out var isRel));
        Assert.Equal(subName, target);
        Assert.Equal(expectedRel, isRel);
    }

    [Fact]
    public void P3_TryParseReparseTarget_NonLinkTag_ReturnsNullTarget()
    {
        var buf = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x9000101Au); // Cloud placeholder
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), 8);
        Assert.True(McpHelpers.TryParseReparseTarget(buf, out var target, out var isRel));
        Assert.Null(target);
        Assert.False(isRel);
    }

    [Fact]
    public void P3_TryParseReparseTarget_Rejects_Malformed_And_Truncated_Buffers()
    {
        Assert.False(McpHelpers.TryParseReparseTarget(Array.Empty<byte>(), out _, out _));
        Assert.False(McpHelpers.TryParseReparseTarget(new byte[7], out _, out _));

        // Mount point header truncated
        var shortMp = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(shortMp.AsSpan(0, 4), 0xA0000003u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(shortMp.AsSpan(4, 2), 4);
        Assert.False(McpHelpers.TryParseReparseTarget(shortMp, out _, out _));

        // Out-of-bounds SubLen
        var badLen = BuildMountPointBuffer(@"\??\C:\ok");
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(badLen.AsSpan(10, 2), 0x0FF0);
        Assert.False(McpHelpers.TryParseReparseTarget(badLen, out _, out _));

        // Odd byte length
        var oddLen = BuildMountPointBuffer(@"\??\C:\ok");
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(oddLen.AsSpan(10, 2), 5);
        Assert.False(McpHelpers.TryParseReparseTarget(oddLen, out _, out _));

        // Zero byte length
        var zeroLen = BuildMountPointBuffer(@"\??\C:\ok");
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(zeroLen.AsSpan(10, 2), 0);
        Assert.False(McpHelpers.TryParseReparseTarget(zeroLen, out _, out _));

        // Symlink header truncated
        var shortSl = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(shortSl.AsSpan(0, 4), 0xA000000Cu);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(shortSl.AsSpan(4, 2), 8);
        Assert.False(McpHelpers.TryParseReparseTarget(shortSl, out _, out _));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string lpszVolumeMountPoint, StringBuilder lpszVolumeName, uint cchBufferLength);

    internal static string? GetSystemVolumeGuid(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return null;
        if (!root.EndsWith('\\')) root += '\\';
        var sb = new StringBuilder(64);
        return GetVolumeNameForVolumeMountPointW(root, sb, (uint)sb.Capacity) ? sb.ToString() : null;
    }

    internal static bool TryCreateJunction(string junctionPath, string targetPath)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /c mklink /J \"{junctionPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0 && Directory.Exists(junctionPath);
        }
        catch { return false; }
    }

    [Fact]
    public void P3_NtfsJunction_To_VolumeGuid_Is_Detected_And_Blocked()
    {
        var dir = NewTemp();
        var junc = Path.Combine(dir, "vol-junc");
        var juncCreated = false;
        try
        {
            var volGuid = GetSystemVolumeGuid(dir);
            if (volGuid == null) return;
            // mklink /J accepts \\?\Volume{GUID}\ directly
            juncCreated = TryCreateJunction(junc, volGuid);
            if (!juncCreated) return;

            var target = Path.Combine(junc, "Windows", "win.ini");
            Assert.True(McpHelpers.TryResolveLocalLinks(target, out _, out var rawTarget));
            Assert.NotNull(rawTarget);
            Assert.StartsWith(@"\??\Volume{", rawTarget, StringComparison.OrdinalIgnoreCase);

            Assert.NotNull(KubectlArgs.FileArgReason(target));
            Assert.NotNull(McpImport.BlockedPathReason(target, Path.Combine(dir, "data"), null, Path.Combine(dir, "ssh"), allowSshDir: false));
            Assert.NotNull(McpHelpers.BlockedUploadReason(target, Path.Combine(dir, "data")));
        }
        finally
        {
            if (juncCreated)
                try { Directory.Delete(junc, recursive: false); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P3_BlockedUploadReason_Allows_Direct_External_Unc_For_Prompt()
    {
        var dir = NewTemp();
        try
        {
            Assert.Null(McpHelpers.BlockedUploadReason(@"\\198.51.100.10\share\report.txt", Path.Combine(dir, "data")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P3_BlockedPathReason_Blocks_Dangling_Ssh_And_Unc_Symlink()
    {
        var dir = NewTemp();
        try
        {
            var sshDir = Path.Combine(dir, ".ssh");
            var danglingTarget = Path.Combine(sshDir, "id_rsa");
            var keyLink = Path.Combine(dir, "key-link.txt");
            if (TryCreateFileSymlink(keyLink, danglingTarget))
            {
                Assert.NotNull(McpImport.BlockedPathReason(keyLink, Path.Combine(dir, "data"), null, sshDir, allowSshDir: false));
                Assert.NotNull(McpHelpers.BlockedUploadReason(keyLink, Path.Combine(dir, "data")));
            }

            var uncLink = Path.Combine(dir, "unc-link");
            if (TryCreateDirSymlink(uncLink, @"\\198.51.100.10\share"))
            {
                var uncFile = Path.Combine(uncLink, "cfg.txt");
                Assert.NotNull(McpImport.BlockedPathReason(uncFile, Path.Combine(dir, "data"), null, sshDir, allowSshDir: false));
                Assert.NotNull(McpHelpers.BlockedUploadReason(uncFile, Path.Combine(dir, "data")));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P3_TryResolveLocalLinks_AllowedUncRoot_Allows_Under_And_Blocks_Sibling()
    {
        const string uncBase = @"\\server\share\dir";
        const string inside = @"\\server\share\dir\sub\conf";
        const string sibling = @"\\server\share\dir2\conf";

        Assert.True(McpHelpers.TryResolveLocalLinks(inside, out var resolved, out var rawInside, allowedUncRoot: uncBase));
        Assert.Null(rawInside);
        Assert.Equal(inside, resolved);

        Assert.True(McpHelpers.TryResolveLocalLinks(sibling, out _, out var rawSibling, allowedUncRoot: uncBase));
        Assert.Equal(sibling, rawSibling);
    }

    [Fact]
    public void P3_UncDotDotEscape_NormalizedAndBlockedByImportGuards()
    {
        const string uncBase = @"\\corp-fs\share\configs\ssh";
        const string escapeTarget = @"\\corp-fs\share\configs\ssh\..\..\hr-secrets\passwords.yml";
        const string expectedNormalized = @"\\corp-fs\share\hr-secrets\passwords.yml";

        var dir = NewTemp();
        try
        {
            var escapeLink = Path.Combine(dir, "escape.conf");
            if (TryCreateFileSymlink(escapeLink, escapeTarget))
            {
                Assert.True(McpHelpers.TryResolveLocalLinks(escapeLink, out _, out var rawTarget, allowedUncRoot: uncBase));
                Assert.Equal(expectedNormalized, rawTarget);
                Assert.NotNull(SshConfigImport.WithNetworkBlock(null, uncBase)(escapeLink));
                Assert.NotNull(AnsibleInventoryImport.WithDefaultBlock(null, uncBase)(escapeLink));
            }
            var dirLink = Path.Combine(dir, "dirlink");
            if (TryCreateDirSymlink(dirLink, uncBase))
            {
                var uncollapsed = dirLink + @"\..\..\hr-secrets\passwords.yml";
                Assert.True(McpHelpers.TryResolveLocalLinks(uncollapsed, out _, out var rawDirTarget, allowedUncRoot: uncBase));
                Assert.Equal(expectedNormalized, rawDirTarget);
                var underDirLink = Path.Combine(dirLink, "sub.conf");
                Assert.NotNull(SshConfigImport.WithNetworkBlock(null, dir)(underDirLink));
                Assert.NotNull(AnsibleInventoryImport.WithDefaultBlock(null, dir)(underDirLink));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        var sshSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Import", "SshConfigImport.cs"));
        var ansSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Import", "AnsibleInventoryImport.cs"));
        Assert.Contains("var rawFull = Path.GetFullPath(rawTarget);", sshSrc);
        Assert.Contains("rawTarget = rawFull;", sshSrc);
        Assert.Contains("var rawFull = Path.GetFullPath(rawTarget);", ansSrc);
        Assert.Contains("rawTarget = rawFull;", ansSrc);
    }
}
