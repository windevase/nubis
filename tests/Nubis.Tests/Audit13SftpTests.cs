using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Nubis;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

public class Audit13SftpTests
{
    private const uint S_IFMT = 0xF000;
    private const uint S_IFIFO = 0x1000;
    private const uint S_IFCHR = 0x2000;
    private const uint S_IFDIR = 0x4000;
    private const uint S_IFBLK = 0x6000;
    private const uint S_IFREG = 0x8000;
    private const uint S_IFLNK = 0xA000;
    private const uint S_IFSOCK = 0xC000;

    private static SftpFileAttributes MakeAttr(long size, uint mode)
    {
        var ctor = typeof(SftpFileAttributes)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .First(c => c.GetParameters().Length >= 7);
        var args = ctor.GetParameters().Select(p =>
        {
            if (p.ParameterType == typeof(uint)) return (object)mode;
            if (p.ParameterType == typeof(long) && string.Equals(p.Name, "size", StringComparison.OrdinalIgnoreCase)) return size;
            if (p.ParameterType.IsValueType) return Activator.CreateInstance(p.ParameterType)!;
            return null!;
        }).ToArray();
        return (SftpFileAttributes)ctor.Invoke(args);
    }

    private static SftpPanel.PlanEntry RegularFile(string name, string fullName, long size) =>
        new(name, fullName, IsSymbolicLink: false, IsDirectory: false,
            IsSocket: false, IsNamedPipe: false, IsCharacterDevice: false, IsBlockDevice: false,
            Attributes: MakeAttr(size, S_IFREG | 0x1A4u));

    private static SftpPanel.PlanEntry DirectoryEntry(string name, string fullName) =>
        new(name, fullName, IsSymbolicLink: false, IsDirectory: true,
            IsSocket: false, IsNamedPipe: false, IsCharacterDevice: false, IsBlockDevice: false,
            Attributes: MakeAttr(0, S_IFDIR | 0x1EDu));

    private static SftpPanel.PlanEntry SymlinkEntry(string name, string fullName) =>
        new(name, fullName, IsSymbolicLink: true, IsDirectory: false,
            IsSocket: false, IsNamedPipe: false, IsCharacterDevice: false, IsBlockDevice: false,
            Attributes: MakeAttr(0, S_IFLNK | 0x1FFu));

    private static SftpPanel.PlanEntry SpecialEntry(string name, string fullName, uint fileType) =>
        new(name, fullName, IsSymbolicLink: false, IsDirectory: false,
            IsSocket: (fileType & S_IFMT) == S_IFSOCK,
            IsNamedPipe: (fileType & S_IFMT) == S_IFIFO,
            IsCharacterDevice: (fileType & S_IFMT) == S_IFCHR,
            IsBlockDevice: (fileType & S_IFMT) == S_IFBLK,
            Attributes: MakeAttr(0, fileType | 0x180u));

    // ------------------------------------------------------------------
    // 1. UploadOverwritePolicy
    // ------------------------------------------------------------------
    [Theory]
    [InlineData(0, true, false, true)]   // Overwrite approved & existed before
    [InlineData(0, false, true, false)]  // Overwrite clicked for other files, but this one did not exist before
    [InlineData(1, true, true, false)]   // Skip
    [InlineData(1, false, true, false)]  // Skip & new
    [InlineData(2, true, true, false)]   // Cancel
    [InlineData(-1, false, true, false)] // No conflict dialog shown (new file)
    [InlineData(-1, true, true, false)]  // Dialog dismissed without approval
    public void UploadOverwritePolicy_승인된_기존_파일만_덮어쓰기를_허용한다(
        int choice, bool existedBefore, bool expectedKnownMissing, bool expectedAllowFallback)
    {
        var (knownMissing, allowFallbackOverwrite) = SftpPanel.UploadOverwritePolicy(choice, existedBefore);
        Assert.Equal(expectedKnownMissing, knownMissing);
        Assert.Equal(expectedAllowFallback, allowFallbackOverwrite);
    }

    // ------------------------------------------------------------------
    // 2. UploadOneAsync signature defaults
    // ------------------------------------------------------------------
    [Fact]
    public void UploadOneAsync_보안_매개변수와_기본값을_갖는다()
    {
        var method = typeof(SftpPanel).GetMethod("UploadOneAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var noFollow = method!.GetParameters().SingleOrDefault(p => p.Name == "noFollowSymlink");
        var allowFallback = method.GetParameters().SingleOrDefault(p => p.Name == "allowFallbackOverwrite");

        Assert.NotNull(noFollow);
        Assert.Equal(typeof(bool), noFollow!.ParameterType);
        Assert.True(noFollow.HasDefaultValue);
        Assert.Equal(false, noFollow.DefaultValue);

        Assert.NotNull(allowFallback);
        Assert.Equal(typeof(bool), allowFallback!.ParameterType);
        Assert.True(allowFallback.HasDefaultValue);
        Assert.Equal(true, allowFallback.DefaultValue);
    }

    // ------------------------------------------------------------------
    // 3. ClassifyEditRemoteState
    // ------------------------------------------------------------------
    [Theory]
    [InlineData(false, true, false, false, nameof(SftpPanel.EditConflictKind.TurnedIntoSymlink))]
    [InlineData(false, true, true, false, nameof(SftpPanel.EditConflictKind.TurnedIntoSymlink))]
    [InlineData(false, true, false, true, nameof(SftpPanel.EditConflictKind.TurnedIntoSymlink))]
    [InlineData(false, false, true, false, nameof(SftpPanel.EditConflictKind.RemoteMissing))]
    [InlineData(false, false, true, true, nameof(SftpPanel.EditConflictKind.RemoteMissing))]
    [InlineData(false, false, false, true, nameof(SftpPanel.EditConflictKind.ChangedOnServer))]
    [InlineData(false, false, false, false, nameof(SftpPanel.EditConflictKind.None))]
    [InlineData(true, true, false, false, nameof(SftpPanel.EditConflictKind.None))]
    [InlineData(true, true, true, false, nameof(SftpPanel.EditConflictKind.BrokenSymlink))]
    [InlineData(true, true, false, true, nameof(SftpPanel.EditConflictKind.ChangedOnServer))]
    [InlineData(true, false, true, false, nameof(SftpPanel.EditConflictKind.RemoteMissing))]
    [InlineData(true, false, false, true, nameof(SftpPanel.EditConflictKind.ChangedOnServer))]
    [InlineData(true, false, false, false, nameof(SftpPanel.EditConflictKind.None))]
    public void ClassifyEditRemoteState_원격_상태를_정확히_분류한다(
        bool openedAsLink, bool nowIsLink, bool remoteMissing, bool changedOnServer, string expected)
    {
        Assert.Equal(expected, SftpPanel.ClassifyEditRemoteState(openedAsLink, nowIsLink, remoteMissing, changedOnServer).ToString());
    }

    // ------------------------------------------------------------------
    // 4. PlanCore: zero redundant GetAttributes RPCs for regular files
    // ------------------------------------------------------------------
    [Fact]
    public void PlanCore_일반_파일은_GetAttributes를_호출하지_않고_심볼릭_링크만_1회씩_조회한다()
    {
        var tree = new Dictionary<string, SftpPanel.PlanEntry[]>(StringComparer.Ordinal)
        {
            ["/root"] =
            [
                new SftpPanel.PlanEntry(".", "/root/.", false, true, false, false, false, false, null),
                new SftpPanel.PlanEntry("..", "/root/..", false, true, false, false, false, false, null),
                RegularFile("a.txt", "/root/a.txt", 101),
                RegularFile("b.txt", "/root/b.txt", 202),
                DirectoryEntry("sub", "/root/sub"),
                SymlinkEntry("link-file", "/root/link-file"),
                SymlinkEntry("link-dir", "/root/link-dir"),
                SymlinkEntry("link-broken", "/root/link-broken"),
                SymlinkEntry("link-sock", "/root/link-sock"),
                SymlinkEntry("link-to-link", "/root/link-to-link"),
                SpecialEntry("sock", "/root/sock", S_IFSOCK),
                SpecialEntry("fifo", "/root/fifo", S_IFIFO),
                SpecialEntry("chr", "/root/chr", S_IFCHR),
                SpecialEntry("blk", "/root/blk", S_IFBLK),
            ],
            ["/root/sub"] =
            [
                RegularFile("nested1.bin", "/root/sub/nested1.bin", 303),
                RegularFile("nested2.bin", "/root/sub/nested2.bin", 404),
            ],
        };

        var attrCalls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        SftpFileAttributes GetAttr(string path)
        {
            attrCalls.AddOrUpdate(path, 1, (_, count) => count + 1);
            return path switch
            {
                "/root/link-file" => MakeAttr(555, S_IFREG | 0x1A4u),
                "/root/link-dir" => MakeAttr(0, S_IFDIR | 0x1EDu),
                "/root/link-sock" => MakeAttr(0, S_IFSOCK | 0x180u),
                "/root/link-to-link" => MakeAttr(12, S_IFLNK | 0x1FFu),
                "/root/link-broken" => throw new SftpPathNotFoundException("broken"),
                _ => throw new InvalidOperationException($"Unexpected GetAttributes call: {path}"),
            };
        }

        var files = new List<(string Remote, string Local, long Size)>();
        var dirs = new List<string>();
        var skipped = new List<string>();

        SftpPanel.PlanCore(
            dir => tree[dir],
            GetAttr,
            "/root",
            isDir: true,
            @"C:\tmp\root",
            files, dirs, skipped,
            CancellationToken.None);

        // Regular files incurred 0 GetAttributes calls
        Assert.DoesNotContain("/root/a.txt", attrCalls.Keys);
        Assert.DoesNotContain("/root/b.txt", attrCalls.Keys);
        Assert.DoesNotContain("/root/sub/nested1.bin", attrCalls.Keys);
        Assert.DoesNotContain("/root/sub/nested2.bin", attrCalls.Keys);
        Assert.DoesNotContain("/root/sock", attrCalls.Keys);
        Assert.DoesNotContain("/root/fifo", attrCalls.Keys);

        // Each symlink was queried exactly once
        Assert.Equal(5, attrCalls.Count);
        Assert.All(attrCalls.Values, c => Assert.Equal(1, c));

        // Planned files preserve exact sizes
        Assert.Equal(5, files.Count);
        Assert.Contains(files, f => f.Remote == "/root/a.txt" && f.Size == 101);
        Assert.Contains(files, f => f.Remote == "/root/b.txt" && f.Size == 202);
        Assert.Contains(files, f => f.Remote == "/root/sub/nested1.bin" && f.Size == 303);
        Assert.Contains(files, f => f.Remote == "/root/sub/nested2.bin" && f.Size == 404);
        Assert.Contains(files, f => f.Remote == "/root/link-file" && f.Size == 555);

        // Directories
        Assert.Equal(2, dirs.Count);

        // Skipped: 4 special files + 4 invalid symlinks
        Assert.Equal(8, skipped.Count);
        Assert.Contains("/root/link-dir", skipped);
        Assert.Contains("/root/link-broken", skipped);
        Assert.Contains("/root/link-sock", skipped);
        Assert.Contains("/root/link-to-link", skipped);
        Assert.Contains("/root/sock", skipped);
        Assert.Contains("/root/fifo", skipped);
        Assert.Contains("/root/chr", skipped);
        Assert.Contains("/root/blk", skipped);
    }

    [Fact]
    public void PlanCore_단일_심볼릭_링크와_중복_항목도_각_1회만_조회한다()
    {
        var tree = new Dictionary<string, SftpPanel.PlanEntry[]>(StringComparer.Ordinal)
        {
            ["/single"] = [SymlinkEntry("one", "/single/one")],
        };

        var calls = 0;
        var files = new List<(string Remote, string Local, long Size)>();
        var dirs = new List<string>();
        var skipped = new List<string>();

        SftpPanel.PlanCore(
            dir => tree[dir],
            path =>
            {
                Interlocked.Increment(ref calls);
                return MakeAttr(77, S_IFREG | 0x1A4u);
            },
            "/single", isDir: true, @"C:\tmp\single",
            files, dirs, skipped, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Single(files);
        Assert.Equal(77, files[0].Size);
        Assert.Empty(skipped);
    }

    [Fact]
    public void PlanCore_깊이_한도를_초과하면_IOException을_던진다()
    {
        var files = new List<(string Remote, string Local, long Size)>();
        var dirs = new List<string>();
        var skipped = new List<string>();

        Assert.Throws<IOException>(() =>
            SftpPanel.PlanCore(
                _ => [],
                _ => MakeAttr(1, S_IFREG | 0x1A4u),
                "/too-deep", isDir: true, @"C:\tmp\deep",
                files, dirs, skipped, CancellationToken.None,
                depth: SftpPanel.MaxPlanDepth + 1));
    }

    [Fact]
    public void PlanCore_취소_토큰이_요청되면_OperationCanceledException을_던진다()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            SftpPanel.PlanCore(
                _ => [],
                _ => MakeAttr(1, S_IFREG | 0x1A4u),
                "/root", isDir: true, @"C:\tmp\root",
                [], [], [], cts.Token));
    }

    [Fact]
    public void PlanCore_최상위_파일에_known이_있으면_GetAttributes를_호출하지_않는다()
    {
        var calls = 0;
        var files = new List<(string Remote, string Local, long Size)>();
        var dirs = new List<string>();
        var skipped = new List<string>();

        SftpPanel.PlanCore(
            _ => throw new InvalidOperationException("ListDirectory should not be called"),
            _ => { calls++; return MakeAttr(999, S_IFREG | 0x1A4u); },
            "/root/file.dat", isDir: false, @"C:\tmp\file.dat",
            files, dirs, skipped, CancellationToken.None,
            known: MakeAttr(42, S_IFREG | 0x1A4u));

        Assert.Equal(0, calls);
        Assert.Single(files);
        Assert.Equal(42, files[0].Size);
    }
}
