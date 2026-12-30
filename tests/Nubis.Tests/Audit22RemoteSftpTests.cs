using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

public class Audit22RemoteSftpTests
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

    private static SftpFileAttributes CreateAttributes(bool isSymbolicLink)
    {
        var permissions = isSymbolicLink ? 0xA1FFu : 0x81A4u;
        var ctor = typeof(SftpFileAttributes)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .First(c => c.GetParameters().Length >= 7);
        var args = ctor.GetParameters().Select(p =>
        {
            if (p.ParameterType == typeof(uint)) return (object)permissions;
            if (p.ParameterType.IsValueType) return Activator.CreateInstance(p.ParameterType)!;
            return null!;
        }).ToArray();
        return (SftpFileAttributes)ctor.Invoke(args);
    }

    // ------------------------------------------------------------------
    // 1. Canonical path & ancestor symlink swap TOCTOU (SftpPanel.Edit.cs)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("/real/a.txt", "/real/a.txt", "/real", "/real", false, nameof(SftpPanel.EditConflictKind.None))]
    [InlineData("/real/a.txt", "/other/a.txt", "/real", "/real", false, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    [InlineData("/real/a.txt", null, "/real", "/real", false, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    [InlineData("/real/a.txt", "/real/a.txt", "/real", "/swapped", false, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    [InlineData("/real/a.txt", "/real/a.txt", "/real", null, false, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    [InlineData("/real/a.txt", null, "/real", "/real", true, nameof(SftpPanel.EditConflictKind.None))]
    [InlineData("/real/a.txt", null, "/real", "/swapped", true, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    [InlineData("/real/a.txt", null, "/real", null, true, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    [InlineData(null, null, null, null, false, nameof(SftpPanel.EditConflictKind.None))]
    [InlineData("/a.txt", "/a.txt", null, null, false, nameof(SftpPanel.EditConflictKind.None))]
    [InlineData("/a.txt", "/b.txt", null, null, false, nameof(SftpPanel.EditConflictKind.TargetPathChanged))]
    public void ClassifyEditCanonicalState_DetectsRepointAndAncestorSwap(
        string? expectedCanon,
        string? actualCanon,
        string? expectedParentCanon,
        string? actualParentCanon,
        bool remoteMissing,
        string expectedName)
    {
        var expected = Enum.Parse<SftpPanel.EditConflictKind>(expectedName);
        var actual = SftpPanel.ClassifyEditCanonicalState(expectedCanon, actualCanon, expectedParentCanon, actualParentCanon, remoteMissing);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void EditSession_And_SyncFlush_TrackAndVerifyCanonicalPaths()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));

        Assert.Contains("public string? ExpectedCanon { get; set; }", source);
        Assert.Contains("public string? ExpectedParentCanon { get; set; }", source);
        Assert.Contains("TargetPathChanged,", source);
        Assert.Contains("ExpectedCanon = expectedCanon,", source);
        Assert.Contains("ExpectedParentCanon = expectedParentCanon,", source);
        Assert.Contains("ClassifyEditCanonicalState(s.ExpectedCanon, actualCanon, s.ExpectedParentCanon, actualParentCanon, remoteMissing: attr == null) == EditConflictKind.TargetPathChanged", source);
        Assert.Contains("if (nowIsLink && s.ExpectedCanon is { Length: > 0 } targetCanon)", source);
        Assert.Contains("uploadPath = targetCanon;", source);
        Assert.Contains("uploadNoFollow = true;", source);
        Assert.Contains("if (updatedCanon != null) s.ExpectedCanon = updatedCanon;", source);
        Assert.Contains("if (updatedParentCanon != null) s.ExpectedParentCanon = updatedParentCanon;", source);
    }

    [Theory]
    // !nowIsLink with swapped ancestor directory (RemoteMissing and ChangedOnServer / !remoteMissing)
    [InlineData(false, true, "/var/www/index.html", null, "/var/www", "/etc/cron.d", true)]
    [InlineData(false, false, "/var/www/index.html", "/var/www/index.html", "/var/www", "/etc/cron.d", true)]
    [InlineData(false, true, "/var/www/index.html", null, "/var/www", null, true)]
    // !nowIsLink with unchanged parent but changed actualCanon when !remoteMissing
    [InlineData(false, false, "/var/www/index.html", "/etc/passwd", "/var/www", "/var/www", true)]
    [InlineData(false, false, "/var/www/index.html", null, "/var/www", "/var/www", true)]
    // !nowIsLink clean pass when canonical paths match (and when remoteMissing with matching parent)
    [InlineData(false, false, "/var/www/index.html", "/var/www/index.html", "/var/www", "/var/www", false)]
    [InlineData(false, true, "/var/www/index.html", null, "/var/www", "/var/www", false)]
    // Clean pass when parent is "/" (expectedParentCanon/actualParentCanon null)
    [InlineData(false, false, "/index.html", "/index.html", null, null, false)]
    [InlineData(false, false, "/index.html", "/other.html", null, null, true)]
    // nowIsLink checks both parent canonical path and target canonical path
    [InlineData(true, false, "/real/index.html", "/real/index.html", "/var/www", "/var/www", false)]
    [InlineData(true, false, "/real/index.html", "/real/index.html", "/var/www", "/etc/cron.d", true)]
    [InlineData(true, false, "/real/index.html", "/other/index.html", "/var/www", "/var/www", true)]
    public void ShouldAbortCanonicalRecheck_EnforcesParentAndTargetInvariants(
        bool nowIsLink,
        bool remoteMissing,
        string? expectedCanon,
        string? actualCanon,
        string? expectedParentCanon,
        string? actualParentCanon,
        bool expectedAbort)
    {
        Assert.Equal(
            expectedAbort,
            SftpPanel.ShouldAbortCanonicalRecheck(
                nowIsLink,
                remoteMissing,
                expectedCanon,
                actualCanon,
                expectedParentCanon,
                actualParentCanon));
    }

    [Fact]
    public void SyncEditAsync_SecondLock_And_FlushEditOnCloseAsync_RecheckParentAndCanonUnconditionally()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));

        // Extract SyncEditAsync's second WithClientLockAsync block (right before UploadOneAsync)
        var syncStart = source.IndexOf("private async Task SyncEditAsync(EditSession s)", StringComparison.Ordinal);
        var flushStart = source.IndexOf("private static async Task<string?> FlushEditOnCloseAsync(", StringComparison.Ordinal);
        var tryGetStart = source.IndexOf("private static SftpFileAttributes? TryGetAttributes(", StringComparison.Ordinal);
        Assert.True(syncStart >= 0 && flushStart > syncStart && tryGetStart > flushStart);

        var syncBody = source[syncStart..flushStart];
        var firstLockIdx = syncBody.IndexOf("await WithClientLockAsync(", StringComparison.Ordinal);
        var secondLockIdx = syncBody.IndexOf("await WithClientLockAsync(", firstLockIdx + 1, StringComparison.Ordinal);
        Assert.True(firstLockIdx >= 0 && secondLockIdx > firstLockIdx);
        var secondLockBody = syncBody[secondLockIdx..];

        var syncRecheckIdx = secondLockBody.IndexOf("ShouldAbortCanonicalRecheck(", StringComparison.Ordinal);
        var syncLinkBranchIdx = secondLockBody.IndexOf("if (nowIsLink && s.ExpectedCanon is { Length: > 0 } targetCanon)", StringComparison.Ordinal);
        var syncUploadIdx = secondLockBody.IndexOf("await UploadOneAsync(", StringComparison.Ordinal);
        Assert.True(syncRecheckIdx >= 0 && syncLinkBranchIdx > syncRecheckIdx && syncUploadIdx > syncLinkBranchIdx);
        Assert.Contains("if (!nowIsLink && recheckIsLink)", secondLockBody[..syncLinkBranchIdx]);
        Assert.Contains("var curParentCanon = p != \"/\" ? SftpRaw.TryCanonicalPath(c, p) : null;", secondLockBody[..syncLinkBranchIdx]);

        var flushBody = source[flushStart..tryGetStart];
        var flushRecheckIdx = flushBody.IndexOf("ShouldAbortCanonicalRecheck(", StringComparison.Ordinal);
        var flushLinkBranchIdx = flushBody.IndexOf("if (nowIsLink && s.ExpectedCanon is { Length: > 0 } targetCanon)", StringComparison.Ordinal);
        var flushUploadIdx = flushBody.IndexOf("await UploadOneAsync(", StringComparison.Ordinal);
        Assert.True(flushRecheckIdx >= 0 && flushLinkBranchIdx > flushRecheckIdx && flushUploadIdx > flushLinkBranchIdx);
        Assert.Contains("if (!nowIsLink && recheckIsLink)", flushBody[..flushLinkBranchIdx]);
        Assert.Contains("var curParentCanon = p != \"/\" ? SftpRaw.TryCanonicalPath(c, p) : null;", flushBody[..flushLinkBranchIdx]);
    }

    // ------------------------------------------------------------------
    // 2. IsTransferBusy, post-dialog _closed, CanExecuteConfirmedDelete
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(false, false, 1, 1, null, null, true)]
    [InlineData(false, false, 2, 2, "root", "root", true)]
    [InlineData(true, false, 1, 1, null, null, false)]
    [InlineData(false, true, 1, 1, null, null, false)]
    [InlineData(false, false, 1, 2, null, null, false)]
    [InlineData(false, false, 1, 1, "root", "www-data", false)]
    [InlineData(false, false, 1, 1, "root", null, false)]
    [InlineData(false, false, 1, 1, null, "root", false)]
    [InlineData(false, false, 1, 1, "Root", "root", false)]
    public void CanExecuteConfirmedDelete_EnforcesClosedBusyGenAndRunAs(
        bool closed,
        bool busy,
        int capturedGen,
        int currentGen,
        string? capturedRunAs,
        string? currentRunAs,
        bool expected)
    {
        Assert.Equal(expected, SftpPanel.CanExecuteConfirmedDelete(closed, busy, capturedGen, currentGen, capturedRunAs, currentRunAs));
    }

    [Fact]
    public void TransferEntryPoints_UseIsTransferBusyAndPostDialogClosedGuards()
    {
        var fileOps = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.FileOps.cs"));
        Assert.Contains("internal bool IsTransferBusy => _busy || _preparingDelete;", fileOps);
        Assert.Contains("if (_busy || _preparingDelete) { ShowBusyHint(); return; }", fileOps);
        Assert.Contains("capturedGen = Volatile.Read(ref _sessionGen);", fileOps);
        Assert.Contains("capturedRunAs = _runAs;", fileOps);
        Assert.Contains("CanExecuteConfirmedDelete(_closed, _busy, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs)", fileOps);
        Assert.Contains("CanExecuteConfirmedDelete(_closed, busy: false, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs)", fileOps);

        var runAs = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.RunAs.cs"));
        Assert.Contains("if (RunAsFailed(user) || IsTransferBusy) return false;", runAs);

        var transfer = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Transfer.cs"));
        Assert.Contains("!IsTransferBusy && _cwd.Length > 0", transfer);
        Assert.Contains("else if (IsTransferBusy && e.Data.GetDataPresent(DataFormats.FileDrop))", transfer);
        Assert.Contains("if (IsTransferBusy || target.Length == 0) return;", transfer);
        Assert.Contains("if (IsTransferBusy) return Task.FromResult<List<string>?>(null);", transfer);
        Assert.Contains("if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;\r\n        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs) ||", transfer.Replace("\r\n", "\n").Replace("\n", "\r\n"));

        var dragOut = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.DragOut.cs"));
        Assert.Contains("if (IsTransferBusy) { ShowBusyHint(); return; }", dragOut);
        Assert.Contains("if (IsTransferBusy || _closed) return false;", dragOut);

        var edit = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));
        Assert.Contains("if (IsTransferBusy) { ShowBusyHint(); return; }", edit);
    }

    // ------------------------------------------------------------------
    // 3. LimitedEditWriteStream & post-confirm re-validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task LimitedEditWriteStream_EnforcesByteCapAcrossSyncAndAsyncWrites()
    {
        using var inner = new MemoryStream();
        await using var limited = new SftpPanel.LimitedEditWriteStream(inner, 10);

        limited.Write(new byte[] { 1, 2, 3 }, 0, 3);
        limited.Write((ReadOnlySpan<byte>)new byte[] { 4, 5 });
        await limited.WriteAsync(new byte[] { 6, 7 }, 0, 2);
        await limited.WriteAsync((ReadOnlyMemory<byte>)new byte[] { 8, 9, 10 });
        await limited.FlushAsync();

        Assert.Equal(10, inner.Length);

        Assert.Throws<InvalidOperationException>(() => limited.Write(new byte[] { 11 }, 0, 1));
        Assert.Throws<InvalidOperationException>(() => limited.Write((ReadOnlySpan<byte>)new byte[] { 11 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => limited.WriteAsync(new byte[] { 11 }, 0, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await limited.WriteAsync((ReadOnlyMemory<byte>)new byte[] { 11 }));

        Assert.Equal(10, inner.Length);
    }

    [Fact]
    public void EditFileAsync_WrapsDownloadStreamAndRevalidatesAfterConfirm()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));

        Assert.Contains("new LimitedEditWriteStream(fs, Math.Min((long)int.MaxValue, Array.MaxLength))", source);
        Assert.Contains("if (openedAsLink != initialOpenedAsLink)", source);
        Assert.Contains("if (ClassifyEditSize(item.Size, attr.Size) == EditSizeAction.RejectTooLarge)", source);
    }

    // ------------------------------------------------------------------
    // 4. Broken-symlink guard in RefuseIfLinkNowAsync
    // ------------------------------------------------------------------

    [Fact]
    public void IsBrokenSymlinkOnFollow_DetectsSymlinkOnlyWhenFollowing()
    {
        var linkAttr = CreateAttributes(isSymbolicLink: true);
        var fileAttr = CreateAttributes(isSymbolicLink: false);

        Assert.True(SftpPanel.IsBrokenSymlinkOnFollow(refuseLink: false, linkAttr));
        Assert.False(SftpPanel.IsBrokenSymlinkOnFollow(refuseLink: true, linkAttr));
        Assert.False(SftpPanel.IsBrokenSymlinkOnFollow(refuseLink: false, fileAttr));
        Assert.False(SftpPanel.IsBrokenSymlinkOnFollow(refuseLink: false, null));
    }

    [Fact]
    public void RefuseIfLinkNowAsync_ChecksIsBrokenSymlinkOnFollow()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.UploadReplace.cs"));
        var refuseStart = source.IndexOf("private static async Task RefuseIfLinkNowAsync(", StringComparison.Ordinal);
        Assert.True(refuseStart >= 0);
        var refuseBody = source[refuseStart..source.IndexOf("private static readonly", refuseStart, StringComparison.Ordinal)];
        Assert.Contains("if (IsBrokenSymlinkOnFollow(refuseLink, now))", refuseBody);
    }

    // ------------------------------------------------------------------
    // 5. IsRiskyToOpen newly added Windows shell-executable extensions
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("evil.deskthemepack")]
    [InlineData("EVIL.DESKTHEMEPACK")]
    [InlineData("support.msrcincident")]
    [InlineData("trouble.diagpkg")]
    [InlineData("addin.wll")]
    [InlineData("db.accda")]
    [InlineData("db.accdr")]
    [InlineData("db.accdt")]
    [InlineData("db.accdu")]
    [InlineData("db.accdu. ")]
    public void IsRiskyToOpen_FlagsAdditionalExecutableExtensions(string fileName)
    {
        Assert.True(SftpPanel.IsRiskyToOpen(fileName));
    }
}
