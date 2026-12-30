using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public sealed class Audit25RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;

    public Audit25RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit25-sftp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (proc == null) return false;
        proc.WaitForExit(10_000);
        return proc.ExitCode == 0;
    }

    // ------------------------------------------------------------------
    // 1. REM-SFTP-01: CanOpenMcpSftp matrix
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(false, 1, 1, true, "alice", "alice", null, null, true)]
    [InlineData(false, 2, 2, true, "alice", "alice", "root", "root", true)]
    [InlineData(false, 2, 2, true, "alice", "alice", "www-data", "www-data", true)]
    [InlineData(true, 1, 1, true, "alice", "alice", null, null, false)]
    [InlineData(false, 1, 2, true, "alice", "alice", null, null, false)]
    [InlineData(false, 1, 1, false, "alice", "alice", null, null, false)]
    [InlineData(false, 1, 1, true, "alice", "bob", null, null, false)]
    [InlineData(false, 1, 1, true, "alice", "Alice", null, null, false)]
    [InlineData(false, 1, 1, true, "alice", null, null, null, false)]
    [InlineData(false, 1, 1, true, "alice", "alice", null, "root", false)]
    [InlineData(false, 1, 1, true, "alice", "alice", "root", null, false)]
    [InlineData(false, 1, 1, true, "alice", "alice", "root", "www-data", false)]
    [InlineData(false, 1, 1, true, "alice", "alice", "Root", "root", false)]
    public void CanOpenMcpSftp_ValidatesAllIdentityAndSessionConditions(
        bool closed,
        int capturedGen,
        int currentGen,
        bool sameClient,
        string? capturedUser,
        string? currentUser,
        string? capturedRunAs,
        string? currentRunAs,
        bool expected)
    {
        Assert.Equal(expected, SshSessionView.CanOpenMcpSftp(
            closed, capturedGen, currentGen, sameClient, capturedUser, currentUser, capturedRunAs, currentRunAs));
    }

    // ------------------------------------------------------------------
    // 2. REM-SFTP-02: CanExecuteConfirmedAction / CanExecuteConfirmedDelete authUser overloads
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(false, 1, 1, "alice", "alice", null, null, true)]
    [InlineData(false, 3, 3, "alice", "alice", "root", "root", true)]
    [InlineData(false, 1, 1, null, "", null, null, true)]
    [InlineData(true, 1, 1, "alice", "alice", null, null, false)]
    [InlineData(false, 1, 2, "alice", "alice", null, null, false)]
    [InlineData(false, 1, 1, "alice", "bob", null, null, false)]
    [InlineData(false, 1, 1, "alice", "Alice", null, null, false)]
    [InlineData(false, 1, 1, "alice", "alice", "root", "app", false)]
    [InlineData(false, 1, 1, "alice", "alice", null, "root", false)]
    [InlineData(false, 1, 1, "alice", "alice", "root", null, false)]
    public void CanExecuteConfirmedAction_AuthUserOverload_ValidatesAuthUserGenAndRunAs(
        bool closed,
        int capturedGen,
        int currentGen,
        string? capturedAuthUser,
        string? currentAuthUser,
        string? capturedRunAs,
        string? currentRunAs,
        bool expected)
    {
        Assert.Equal(expected, SftpPanel.CanExecuteConfirmedAction(
            closed, capturedGen, currentGen, capturedAuthUser, currentAuthUser, capturedRunAs, currentRunAs));
        Assert.Equal(expected, SftpPanel.CanExecuteConfirmedDelete(
            closed, busy: false, capturedGen, currentGen, capturedAuthUser, currentAuthUser, capturedRunAs, currentRunAs));
        Assert.False(SftpPanel.CanExecuteConfirmedDelete(
            closed, busy: true, capturedGen, currentGen, capturedAuthUser, currentAuthUser, capturedRunAs, currentRunAs));
    }

    // ------------------------------------------------------------------
    // 3. REM-SFTP-03: HasExcessGroupOtherAccess matrix
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(0x180u, 0x1A4u, true)]   // 0600 vs 0644
    [InlineData(0x1A0u, 0x1A4u, true)]   // 0640 vs 0644
    [InlineData(0x180u, 0x180u, false)]  // 0600 vs 0600
    [InlineData(0x1A4u, 0x1A4u, false)]  // 0644 vs 0644
    [InlineData(0x1A0u, 0x1B0u, true)]   // 0640 vs 0660
    [InlineData(0u, 0u, false)]          // 0 vs 0
    [InlineData(0x180u, 0x181u, true)]   // 0600 vs 0601
    [InlineData(0x180u, 0x188u, true)]   // 0600 vs 0610
    [InlineData(0x1A4u, 0x180u, false)]  // 0644 vs 0600 (stricter temp is fine)
    public void HasExcessGroupOtherAccess_BlocksOnlyNewGroupOrOtherBits(
        uint oldMode, uint tempMode, bool expected)
    {
        Assert.Equal(expected, SftpPanel.HasExcessGroupOtherAccess(oldMode, tempMode));
    }

    // ------------------------------------------------------------------
    // 4. REM-SFTP-04: OpenLocalUploadStream & PlanUpload root tracking
    // ------------------------------------------------------------------

    [Fact]
    public void OpenLocalUploadStream_AllowsNormalSingleFile()
    {
        var file = Path.Combine(_tempDir, "single.txt");
        File.WriteAllText(file, "hello");

        var (files, _, skipped) = SftpPanel.PlanUpload([file], "/remote", CancellationToken.None);
        Assert.Equal(0, skipped);
        var planned = Assert.Single(files);
        Assert.Equal(Path.GetFullPath(file), planned.Root);

        using var fs = SftpPanel.OpenLocalUploadStream(planned.Local, planned.Root);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        Assert.Equal("hello", reader.ReadToEnd());
    }

    [Fact]
    public void OpenLocalUploadStream_AllowsFileInsideSubdir()
    {
        var root = Path.Combine(_tempDir, "upload-root");
        var sub = Path.Combine(root, "nested");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(sub, "data.txt");
        File.WriteAllText(file, "nested-data");

        var (files, _, skipped) = SftpPanel.PlanUpload([root], "/remote", CancellationToken.None);
        Assert.Equal(0, skipped);
        var planned = Assert.Single(files);
        Assert.Equal(Path.GetFullPath(root), planned.Root);

        using var fs = SftpPanel.OpenLocalUploadStream(planned.Local, planned.Root);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        Assert.Equal("nested-data", reader.ReadToEnd());
    }

    [Fact]
    public void OpenLocalUploadStream_RejectsJunctionBelowSelectedRoot()
    {
        var root = Path.Combine(_tempDir, "root-with-junction");
        var outside = Path.Combine(_tempDir, "outside-secret");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top-secret");

        var junction = Path.Combine(root, "sub");
        if (!TryCreateJunction(junction, outside))
            return;
        try
        {
            var viaJunction = Path.Combine(junction, "secret.txt");
            Assert.Throws<IOException>(() => SftpPanel.OpenLocalUploadStream(viaJunction, root));
        }
        finally
        {
            try { Directory.Delete(junction, recursive: false); } catch { }
        }
    }

    [Fact]
    public void OpenLocalUploadStream_AllowsJunctionAboveSelectedRoot()
    {
        var realBase = Path.Combine(_tempDir, "real-base");
        var selectedRoot = Path.Combine(realBase, "proj");
        Directory.CreateDirectory(selectedRoot);
        File.WriteAllText(Path.Combine(selectedRoot, "ok.txt"), "ok");

        var junctionAbove = Path.Combine(_tempDir, "alias-base");
        if (!TryCreateJunction(junctionAbove, realBase))
            return;
        try
        {
            var aliasedRoot = Path.Combine(junctionAbove, "proj");
            var aliasedFile = Path.Combine(aliasedRoot, "ok.txt");
            using var fs = SftpPanel.OpenLocalUploadStream(aliasedFile, aliasedRoot);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            Assert.Equal("ok", reader.ReadToEnd());
        }
        finally
        {
            try { Directory.Delete(junctionAbove, recursive: false); } catch { }
        }
    }

    [Fact]
    public void OpenLocalUploadStream_RejectsPathOutsideSelectedRoot()
    {
        var root = Path.Combine(_tempDir, "root-a");
        var other = Path.Combine(_tempDir, "root-b");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(other);
        var otherFile = Path.Combine(other, "file.txt");
        File.WriteAllText(otherFile, "x");

        Assert.Throws<IOException>(() => SftpPanel.OpenLocalUploadStream(otherFile, root));
    }

    // ------------------------------------------------------------------
    // 5. REM-SFTP-06: ValidateListingChildren pre-validation
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("bad\0name")]
    public void ValidateListingChildren_ThrowsUnsafeNameExceptionBeforeTraversal(string badName)
    {
        Assert.Throws<SftpRaw.UnsafeNameException>(() =>
            SftpRaw.ValidateListingChildren("/srv/dir", [badName], n => n));
    }

    [Fact]
    public void ValidateListingChildren_ReturnsValidatedChildPaths()
    {
        var result = SftpRaw.ValidateListingChildren("/srv/dir", ["a.txt", "sub"], n => n);
        Assert.Equal(2, result.Count);
        Assert.Equal("/srv/dir/a.txt", result[0].Child);
        Assert.Equal("/srv/dir/sub", result[1].Child);
    }

    // ------------------------------------------------------------------
    // 6. Phase 3 fixes: StripExtendedPrefix, TryOpenNonLinkPath, extended prefix stream, OnDrop guard
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(@"\\?\C:\a\b", @"C:\a\b")]
    [InlineData(@"\\?\UNC\srv\share\f.txt", @"\\srv\share\f.txt")]
    [InlineData(@"C:\a\b", @"C:\a\b")]
    [InlineData(@"\\srv\share\f.txt", @"\\srv\share\f.txt")]
    public void StripExtendedPrefix_NormalizesExtendedPathsOnly(string input, string expected)
    {
        Assert.Equal(expected, McpHelpers.StripExtendedPrefix(input));
    }

    [Fact]
    public void TryOpenNonLinkPath_HandlesNormalDirFileJunctionAndMissing()
    {
        var normalDir = Path.Combine(_tempDir, "normal-dir");
        Directory.CreateDirectory(normalDir);
        var normalFile = Path.Combine(normalDir, "file.txt");
        File.WriteAllText(normalFile, "ok");
        var missing = Path.Combine(_tempDir, "does-not-exist");

        Assert.True(McpHelpers.TryOpenNonLinkPath(normalDir, requireDirectory: true, out var dirFinal, out var dirIsLink));
        Assert.False(dirIsLink);
        Assert.False(string.IsNullOrEmpty(dirFinal));

        Assert.True(McpHelpers.TryOpenNonLinkPath(normalFile, requireDirectory: false, out var fileFinal, out var fileIsLink));
        Assert.False(fileIsLink);
        Assert.False(string.IsNullOrEmpty(fileFinal));

        Assert.False(McpHelpers.TryOpenNonLinkPath(normalFile, requireDirectory: true, out _, out var fileDirIsLink));
        Assert.False(fileDirIsLink);

        Assert.False(McpHelpers.TryOpenNonLinkPath(missing, requireDirectory: false, out _, out var missingIsLink));
        Assert.False(missingIsLink);

        var targetDir = Path.Combine(_tempDir, "j-target");
        Directory.CreateDirectory(targetDir);
        var junction = Path.Combine(_tempDir, "j-link");
        if (!TryCreateJunction(junction, targetDir))
            return;
        try
        {
            Assert.False(McpHelpers.TryOpenNonLinkPath(junction, requireDirectory: true, out _, out var jIsLink));
            Assert.True(jIsLink);
        }
        finally
        {
            try { Directory.Delete(junction, recursive: false); } catch { }
        }
    }

    [Fact]
    public void OpenLocalUploadStream_AllowsMixedExtendedLengthPrefix()
    {
        var root = Path.Combine(_tempDir, "ext-root");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "hello.txt");
        File.WriteAllText(file, "extended-ok");

        var extRoot = @"\\?\" + Path.GetFullPath(root);
        using var fs = SftpPanel.OpenLocalUploadStream(file, extRoot);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        Assert.Equal("extended-ok", reader.ReadToEnd());
    }

    [Fact]
    public void ToExtendedPathForWin32_AppliesPrefixForLongDriveAndUncPathsOnly()
    {
        const string shortDrive = @"C:\a\b.txt";
        Assert.Equal(shortDrive, McpHelpers.ToExtendedPathForWin32(shortDrive));

        var longSegment = new string('a', 120);
        var longDrive = $@"C:\{longSegment}\{longSegment}\file.txt";
        Assert.True(longDrive.Length >= 248);
        Assert.Equal(@"\\?\" + longDrive, McpHelpers.ToExtendedPathForWin32(longDrive));

        var longUnc = $@"\\server\share\{longSegment}\{longSegment}\file.txt";
        Assert.True(longUnc.Length >= 248);
        Assert.Equal(@"\\?\UNC\" + longUnc[2..], McpHelpers.ToExtendedPathForWin32(longUnc));

        var alreadyExtended = @"\\?\" + longDrive;
        Assert.Equal(alreadyExtended, McpHelpers.ToExtendedPathForWin32(alreadyExtended));

        var devicePath = $@"\\.\pipe\{longSegment}\{longSegment}";
        Assert.True(devicePath.Length >= 248);
        Assert.Equal(devicePath, McpHelpers.ToExtendedPathForWin32(devicePath));
    }

    [Fact]
    public void TryOpenNonLinkPath_HandlesLongPath()
    {
        var longRoot = Path.Combine(_tempDir, "long-root");
        var extRoot = McpHelpers.ToExtendedPathForWin32(Path.GetFullPath(longRoot));
        var sub = longRoot;
        var seg = new string('d', 40);
        while (Path.Combine(sub, "longfile.txt").Length < 265)
            sub = Path.Combine(sub, seg);

        var longFile = Path.Combine(sub, "longfile.txt");
        Assert.True(longFile.Length >= 265);

        Directory.CreateDirectory(@"\\?\" + Path.GetFullPath(sub));
        try
        {
            File.WriteAllText(@"\\?\" + Path.GetFullPath(longFile), "long-ok");

            Assert.True(McpHelpers.TryOpenNonLinkPath(longFile, requireDirectory: false, out var finalPath, out var isLink));
            Assert.False(isLink);
            Assert.False(string.IsNullOrEmpty(finalPath));
        }
        finally
        {
            try { Directory.Delete(extRoot.StartsWith(@"\\?\", StringComparison.Ordinal) ? extRoot : @"\\?\" + extRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OnDrop_CapturesIdentityBeforeGetDataAndRevalidatesAfter()
    {
        var transferPath = FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Transfer.cs");
        var src = File.ReadAllText(transferPath);
        var start = src.IndexOf("private async void OnDrop(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = src.IndexOf("private async void OnUploadClick(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var body = src[start..end];

        var genIdx = body.IndexOf("capturedGen = Volatile.Read(ref _sessionGen);", StringComparison.Ordinal);
        var userIdx = body.IndexOf("capturedAuthUser = _getAuth()?.User;", StringComparison.Ordinal);
        var runAsIdx = body.IndexOf("capturedRunAs = _runAs;", StringComparison.Ordinal);
        var getDataIdx = body.IndexOf("e.Data.GetData(DataFormats.FileDrop)", StringComparison.Ordinal);
        var checkIdx = body.IndexOf("CanExecuteConfirmedAction(_closed, capturedGen,", StringComparison.Ordinal);
        var uploadIdx = body.IndexOf("await UploadAsync(paths, target);", StringComparison.Ordinal);

        Assert.True(genIdx >= 0 && userIdx >= 0 && runAsIdx >= 0);
        Assert.True(genIdx < getDataIdx && userIdx < getDataIdx && runAsIdx < getDataIdx);
        Assert.True(getDataIdx < checkIdx && checkIdx < uploadIdx);
        Assert.Contains("IsTransferBusy || !CanExecuteConfirmedAction(", body);
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(Path.Combine(relativeParts));
    }
}
