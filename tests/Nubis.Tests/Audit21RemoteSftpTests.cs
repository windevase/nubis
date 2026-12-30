using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Nubis;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

public class Audit21RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;

    public Audit21RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit21-remote-" + Guid.NewGuid().ToString("N")[..8]);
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

    // ------------------------------------------------------------------
    // 1. IsReusableClient & retiring client contract
    // ------------------------------------------------------------------

    [Fact]
    public void IsReusableClient_ReturnsFalseForNullDisconnectedOrRetiring()
    {
        using var c1 = new SftpClient("127.0.0.1", 22, "u", "p");
        using var c2 = new SftpClient("127.0.0.1", 22, "u", "p");

        Assert.False(SftpPanel.IsReusableClient(null, null, "u", null));
        Assert.False(SftpPanel.IsReusableClient(null, c1, "u", null));
        Assert.False(SftpPanel.IsReusableClient(c1, null, "u", null));
        Assert.False(SftpPanel.IsReusableClient(c1, c1, "u", null));
        Assert.False(SftpPanel.IsReusableClient(c1, c2, "u", null));
    }

    [Fact]
    public void ResetRunAs_MarksRetiringClientBeforeLockWaitAndRetireHasSingleDisposeLater()
    {
        var runAsSource = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.RunAs.cs"));
        var resetStart = runAsSource.IndexOf("public void ResetRunAs()", StringComparison.Ordinal);
        var retireStart = runAsSource.IndexOf("private async Task RetireStaleClientAsync(SftpClient old, int gen)", StringComparison.Ordinal);
        var badgeStart = runAsSource.IndexOf("private void UpdateRunAsBadge()", StringComparison.Ordinal);

        Assert.True(resetStart >= 0 && retireStart > resetStart && badgeStart > retireStart);

        var resetBody = runAsSource[resetStart..retireStart];
        var retiringWrite = resetBody.IndexOf("Volatile.Write(ref _retiringClient, old);", StringComparison.Ordinal);
        var lockWait = resetBody.IndexOf("_clientLock.Wait(0)", StringComparison.Ordinal);
        Assert.True(retiringWrite >= 0 && lockWait > retiringWrite,
            "ResetRunAs must mark _retiringClient before attempting _clientLock.Wait(0).");

        var retireBody = runAsSource[retireStart..badgeStart];
        var firstDispose = retireBody.IndexOf("DisposeLater(old);", StringComparison.Ordinal);
        Assert.True(firstDispose >= 0);
        Assert.Equal(firstDispose, retireBody.LastIndexOf("DisposeLater(old);", StringComparison.Ordinal));
    }

    [Fact]
    public void ClientAsync_And_ClientCoreAsync_UseIsReusableClient()
    {
        var xamlSource = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.xaml.cs"));
        Assert.Contains("if (IsReusableClient(_client, Volatile.Read(ref _retiringClient), _getAuth()?.User, _runAs)) return _client!;", xamlSource);
        Assert.Contains("DisposeAfterTransfer(old);", xamlSource);
        Assert.Contains("Interlocked.CompareExchange(ref _retiringClient, null, old);", xamlSource);
    }

    // ------------------------------------------------------------------
    // 2. Broken-symlink guard & old = resolved.Attributes in UploadReplace
    // ------------------------------------------------------------------

    [Fact]
    public void UploadReplace_GuardsBrokenSymlinkOnGetAndRefuseIfLinkNowAndUpdatesOldAttributes()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.UploadReplace.cs"));

        var getIdx = source.IndexOf("c.Get(remote)", StringComparison.Ordinal);
        Assert.True(getIdx >= 0);
        var catchIdx = source.IndexOf("catch (SftpPathNotFoundException ex)", getIdx, StringComparison.Ordinal);
        var oldUpdateIdx = source.IndexOf("old = resolved.Attributes;", getIdx, StringComparison.Ordinal);
        var tempNameIdx = source.IndexOf("var temp = UploadTempName(targetPath);", getIdx, StringComparison.Ordinal);

        Assert.True(catchIdx > getIdx && catchIdx < oldUpdateIdx,
            "c.Get(remote) must catch SftpPathNotFoundException and throw broken-symlink IOException.");
        Assert.True(oldUpdateIdx > catchIdx && oldUpdateIdx < tempNameIdx,
            "old must be updated to resolved.Attributes after validating resolved target.");

        var refuseStart = source.IndexOf("private static async Task RefuseIfLinkNowAsync(", StringComparison.Ordinal);
        Assert.True(refuseStart >= 0);
        var refuseBody = source[refuseStart..source.IndexOf("private static readonly", refuseStart, StringComparison.Ordinal)];
        Assert.Contains("if (!refuseLink && now == null && SftpRaw.LStatSupported && remote.StartsWith('/'))", refuseBody);
        Assert.Contains("TryLStatAttributes(c, remote)", refuseBody);
        Assert.Contains("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", refuseBody);
    }

    // ------------------------------------------------------------------
    // 3. ForceDeleteDir rejects traversal through ancestor NTFS junction
    // ------------------------------------------------------------------

    [Fact]
    public void ForceDeleteDir_DoesNotDeleteThroughAncestorJunction()
    {
        if (!OperatingSystem.IsWindows()) return;

        var realDir = Path.Combine(_tempDir, "real");
        var realLeaf = Path.Combine(realDir, "leaf");
        Directory.CreateDirectory(realLeaf);
        var keepFile = Path.Combine(realLeaf, "keep.txt");
        File.WriteAllText(keepFile, "do-not-delete");

        var junction = Path.Combine(_tempDir, "junc");
        using var proc = Process.Start(new ProcessStartInfo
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

        try
        {
            var viaJunctionLeaf = Path.Combine(junction, "leaf");
            SftpPanel.ForceDeleteDir(viaJunctionLeaf);

            Assert.True(File.Exists(keepFile), "ForceDeleteDir must not traverse an ancestor NTFS junction.");
            Assert.True(Directory.Exists(realLeaf));
        }
        finally
        {
            try { Directory.Delete(junction, false); } catch { }
        }
    }

    [Fact]
    public void EditFileAsync_AssignsDirOnlyAfterEnsureProtectedTempRoot()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));
        var candidateIdx = source.IndexOf("var candidateDir = Path.Combine(EditTempRoot, host, Guid.NewGuid().ToString(\"N\")[..8]);", StringComparison.Ordinal);
        var ensureIdx = source.IndexOf("EnsureProtectedTempRoot(candidateDir);", StringComparison.Ordinal);
        var assignIdx = source.IndexOf("dir = candidateDir;", StringComparison.Ordinal);

        Assert.True(candidateIdx >= 0 && ensureIdx > candidateIdx && assignIdx > ensureIdx);
    }

    // ------------------------------------------------------------------
    // 4. PrepareDeleteTargets caches parent canon & preserves order
    // ------------------------------------------------------------------

    [Fact]
    public void PrepareDeleteTargets_CachesParentCanonicalPathAndPreservesOrder()
    {
        var items = new[]
        {
            (Path: "/srv/app/a.txt", IsDir: false, IsLink: (bool?)false),
            (Path: "/srv/app/sub", IsDir: true, IsLink: (bool?)false),
            (Path: "/srv/app/b.txt", IsDir: false, IsLink: (bool?)false),
            (Path: "/srv/app/missing.txt", IsDir: false, IsLink: (bool?)null),
            (Path: "/srv/app/link-to-dir", IsDir: true, IsLink: (bool?)true),
            (Path: "/srv/other/c.txt", IsDir: false, IsLink: (bool?)false),
            (Path: "/top.txt", IsDir: false, IsLink: (bool?)false),
        };
        var lookup = items.ToDictionary(x => x.Path, x => x.IsLink, StringComparer.Ordinal);
        var canonCalls = new List<string>();

        var result = SftpPanel.PrepareDeleteTargets(
            items,
            x => x.Path,
            x => x.IsDir,
            p => lookup[p],
            p =>
            {
                canonCalls.Add(p);
                return "/canon" + p;
            },
            SftpPanel.ParentPath);

        // /srv/app is canonicalized once even though a.txt, b.txt, and link-to-dir share it.
        // /srv/app/sub is a plain dir so it gets its own ExpectedCanon.
        // /srv/other is canonicalized once for c.txt.
        // / is skipped for /top.txt.
        Assert.Equal(["/srv/app", "/srv/app/sub", "/srv/other"], canonCalls);

        Assert.Equal(6, result.Count);
        Assert.Equal(
            ["/srv/app/a.txt", "/srv/app/sub", "/srv/app/b.txt", "/srv/app/link-to-dir", "/srv/other/c.txt", "/top.txt"],
            result.Select(t => t.Item.Path).ToArray());

        Assert.Equal("/canon/srv/app", result[0].ExpectedParentCanon);
        Assert.Null(result[0].ExpectedCanon);
        Assert.False(result[0].IsPlainDir);

        Assert.Equal("/canon/srv/app/sub", result[1].ExpectedCanon);
        Assert.Null(result[1].ExpectedParentCanon);
        Assert.True(result[1].IsPlainDir);

        Assert.Equal("/canon/srv/app", result[2].ExpectedParentCanon);
        Assert.False(result[2].IsPlainDir);

        Assert.Equal("/canon/srv/app", result[3].ExpectedParentCanon);
        Assert.False(result[3].IsPlainDir);
        Assert.True(result[3].IsLink);

        Assert.Equal("/canon/srv/other", result[4].ExpectedParentCanon);
        Assert.Null(result[5].ExpectedParentCanon);
    }

    [Fact]
    public void OnDelete_UsesPreparingDeleteGuardAndParallelLStat()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.FileOps.cs"));
        Assert.Contains("private bool _preparingDelete;", source);
        Assert.Contains("if (_busy || _preparingDelete) { ShowBusyHint(); return; }", source);
        Assert.Contains("_preparingDelete = true;", source);
        Assert.Contains("_preparingDelete = false;", source);
        Assert.Contains("MaxDegreeOfParallelism = 8", source);
        Assert.Contains("if (_closed) { state.Stop(); return; }", source);
        Assert.Contains("ex is AggregateException agg && agg.Flatten().InnerExceptions.Count > 0 ? agg.Flatten().InnerExceptions[0] : ex", source);
    }
}
