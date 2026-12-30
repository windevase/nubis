using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

public class Audit24RemoteSftpTests
{
    private const uint S_IFDIR = 0x4000;
    private const uint S_IFREG = 0x8000;
    private const uint S_IFLNK = 0xA000;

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

    // ------------------------------------------------------------------
    // 1. EditSession privilege binding
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("alice", null, "alice", null, false)]
    [InlineData("alice", "root", "alice", "root", false)]
    [InlineData("alice", null, "alice", "root", true)]
    [InlineData("alice", "root", "alice", null, true)]
    [InlineData("alice", "root", "alice", "postgres", true)]
    [InlineData("alice", null, "bob", null, true)]
    [InlineData("alice", "root", "bob", "root", true)]
    [InlineData(null, null, "", null, false)]
    public void HasEditPrivilegeChanged_DetectsAuthUserAndRunAsChanges(
        string? openedAuth, string? openedRunAs, string? currentAuth, string? currentRunAs, bool expected)
    {
        Assert.Equal(expected, SftpPanel.HasEditPrivilegeChanged(openedAuth, openedRunAs, currentAuth, currentRunAs));
    }

    [Fact]
    public void EditSession_PrivilegeBindingContract_InEditAndClosePaths()
    {
        var editSource = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));
        Assert.Contains("public string? OpenedAuthUser { get; set; }", editSource);
        Assert.Contains("public string? OpenedRunAs { get; set; }", editSource);
        Assert.Contains("var clientIdentity = GetClientIdentity(c);", editSource);
        Assert.Contains("OpenedAuthUser = clientIdentity?.AuthUser ?? capturedAuthUser,", editSource);
        Assert.Contains("OpenedRunAs = clientIdentity != null ? clientIdentity.RunAs : capturedRunAs,", editSource);
        Assert.Contains("HasEditPrivilegeChanged(s.OpenedAuthUser, s.OpenedRunAs, capturedAuthUser, capturedRunAs)", editSource);
        Assert.Contains("HasEditPrivilegeChanged(s.OpenedAuthUser, s.OpenedRunAs, effectiveAuthUser, effectiveRunAs)", editSource);
        Assert.Contains("FormatEditIdentity(", editSource);

        var privIdx = editSource.IndexOf("HasEditPrivilegeChanged(s.OpenedAuthUser, s.OpenedRunAs, effectiveAuthUser, effectiveRunAs)", StringComparison.Ordinal);
        var flushDiscIdx = editSource.IndexOf("if (c is not { IsConnected: true })", privIdx > 0 ? privIdx - 500 : 0, StringComparison.Ordinal);
        Assert.True(privIdx > 0 && flushDiscIdx > privIdx, "FlushEditOnCloseAsync must check HasEditPrivilegeChanged before IsConnected.");

        var xamlSource = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.xaml.cs"));
        Assert.Contains("private static readonly ConditionalWeakTable<SftpClient, ClientIdentity> ClientIdentities = new();", xamlSource);
        Assert.Contains("ClientMatchesIdentity(ready, expectedAuthUser, expectedRunAs)", xamlSource);
        Assert.Contains("var retiring = Volatile.Read(ref _retiringClient);", xamlSource);
        Assert.Contains("ReferenceEquals(c, retiring) || ReferenceEquals(c, latestRetiring) || !ClientMatchesIdentity(c, auth?.User, runAs)", xamlSource);
        Assert.Contains("FlushEditOnCloseAsync(flushClient, s, locked, budget.Token, flushAuthUser, flushRunAs)", xamlSource);

        var closeNormIdx = xamlSource.IndexOf("(runAs, sudoPw) = NormalizeCloseReopen(", StringComparison.Ordinal);
        var closeDirtyIdx = xamlSource.IndexOf("var hasDirty = sessions.Any(", StringComparison.Ordinal);
        Assert.True(closeNormIdx > 0 && closeDirtyIdx > closeNormIdx, "Close() must normalize (runAs, sudoPw) before computing hasDirty.");
        Assert.Contains("if (HasEditPrivilegeChanged(s.OpenedAuthUser, s.OpenedRunAs, authUser, runAs)) return false;", xamlSource);
    }

    // ------------------------------------------------------------------
    // 2. SftpRaw entry name validation & PlanCore safety
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\0b", false)]
    [InlineData("/", false)]
    [InlineData("normal.txt", true)]
    [InlineData(".hidden", true)]
    [InlineData("a..b", true)]
    public void IsSafeRemoteEntryName_ValidatesStrictly(string? name, bool expected)
    {
        Assert.Equal(expected, SftpRaw.IsSafeRemoteEntryName(name));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\0b")]
    [InlineData("a\0/b")]
    public void ChildPath_RejectsUnsafeNamesWithUnsafeNameException(string? badName)
    {
        var ex = Assert.Throws<SftpRaw.UnsafeNameException>(() => SftpRaw.ChildPath("/dir", badName));
        Assert.DoesNotContain('\0', ex.Message);
    }

    [Fact]
    public void PlanCore_RejectsUnsafeEntryName()
    {
        var files = new List<(string, string, long)>();
        var dirs = new List<string>();
        var skipped = new List<string>();
        Assert.Throws<SftpRaw.UnsafeNameException>(() =>
            SftpPanel.PlanCore(
                _ => [new SftpPanel.PlanEntry("a\0b", "/dir/a\0b", false, false, false, false, false, false, MakeAttr(1, S_IFREG | 0x1A4u))],
                _ => throw new InvalidOperationException("Should not be called"),
                "/dir", true, @"C:\tmp\dir", files, dirs, skipped, CancellationToken.None));
    }

    [Fact]
    public void PlanCore_RejectsFullNameMismatchAgainstExpectedCanon()
    {
        var files = new List<(string, string, long)>();
        var dirs = new List<string>();
        var skipped = new List<string>();
        Assert.Throws<SftpRaw.TreeChangedException>(() =>
            SftpPanel.PlanCore(
                _ => [new SftpPanel.PlanEntry("passwd", "/etc/passwd", false, false, false, false, false, false, MakeAttr(10, S_IFREG | 0x1A4u))],
                _ => throw new InvalidOperationException("Should not be called"),
                "/dir", true, @"C:\tmp\dir", files, dirs, skipped, CancellationToken.None,
                canon: "/real/dir"));
    }

    [Fact]
    public void PlanCore_UsesChildPathAndSkipsSymlinkSwappedSubdirectory()
    {
        var attrQueries = new List<string>();
        var listedDirs = new List<string>();
        var files = new List<(string Remote, string Local, long Size)>();
        var dirs = new List<string>();
        var skipped = new List<string>();

        SftpPanel.PlanCore(
            dir =>
            {
                listedDirs.Add(dir);
                return dir switch
                {
                    "/dir" =>
                    [
                        new SftpPanel.PlanEntry("link", "/dir/link", true, false, false, false, false, false, null),
                        new SftpPanel.PlanEntry("sub", "/dir/sub", false, true, false, false, false, false, MakeAttr(0, S_IFDIR | 0x1EDu)),
                        new SftpPanel.PlanEntry("ok.txt", "/dir/ok.txt", false, false, false, false, false, false, MakeAttr(42, S_IFREG | 0x1A4u)),
                    ],
                    _ => throw new InvalidOperationException($"Unexpected listDirectory: {dir}"),
                };
            },
            path =>
            {
                attrQueries.Add(path);
                return MakeAttr(5, S_IFREG | 0x1A4u);
            },
            "/dir", true, @"C:\tmp\dir", files, dirs, skipped, CancellationToken.None,
            lstatAttributes: path => path == "/dir/sub" ? MakeAttr(0, S_IFLNK | 0x1FFu) : MakeAttr(0, S_IFDIR | 0x1EDu),
            canon: "/dir");

        Assert.Equal(["/dir/link"], attrQueries);
        Assert.Equal(["/dir"], listedDirs);
        Assert.Contains("/dir/sub", skipped);
        Assert.Contains(files, f => f.Remote == "/dir/ok.txt" && f.Size == 42);
        Assert.Contains(files, f => f.Remote == "/dir/link" && f.Size == 5);
    }

    [Fact]
    public void PlanCore_RootSymlinkDisallowed_SkipsSymlinkedRoot()
    {
        var files = new List<(string, string, long)>();
        var dirs = new List<string>();
        var skipped = new List<string>();
        var listCalled = false;

        SftpPanel.PlanCore(
            _ => { listCalled = true; return []; },
            _ => throw new InvalidOperationException("Should not be called"),
            "/dir", true, @"C:\tmp\dir", files, dirs, skipped, CancellationToken.None,
            depth: 0,
            lstatAttributes: _ => MakeAttr(0, S_IFLNK | 0x1FFu),
            allowRootSymlink: false);

        Assert.False(listCalled);
        Assert.Empty(dirs);
        Assert.Equal(["/dir"], skipped);
    }

    [Fact]
    public void PlanCore_RootSymlinkDisallowed_ThrowsIfSwappedDuringListDirectory()
    {
        var files = new List<(string, string, long)>();
        var dirs = new List<string>();
        var skipped = new List<string>();
        var lstatCalls = 0;

        Assert.Throws<SftpRaw.TreeChangedException>(() =>
            SftpPanel.PlanCore(
                _ => [new SftpPanel.PlanEntry("a.txt", "/dir/a.txt", false, false, false, false, false, false, MakeAttr(1, S_IFREG | 0x1A4u))],
                _ => throw new InvalidOperationException("Should not be called"),
                "/dir", true, @"C:\tmp\dir", files, dirs, skipped, CancellationToken.None,
                depth: 0,
                lstatAttributes: _ => ++lstatCalls == 1
                    ? MakeAttr(0, S_IFDIR | 0x1EDu)
                    : MakeAttr(0, S_IFLNK | 0x1FFu),
                allowRootSymlink: false));

        Assert.Equal(2, lstatCalls);
    }

    // ------------------------------------------------------------------
    // 3. SftpRaw.CreateDirectory (SSH_FXP_MKDIR)
    // ------------------------------------------------------------------

    [Fact]
    public void SftpRaw_MkDirSupported_AndValidatesPathAndConnection()
    {
        Assert.True(SftpRaw.MkDirSupported);
        using var c = new SftpClient("127.0.0.1", "u", "p");
        Assert.Throws<ArgumentException>(() => SftpRaw.CreateDirectory(c, "rel/dir"));
        Assert.Throws<SshConnectionException>(() => SftpRaw.CreateDirectory(c, "/abs/dir"));

        var fileOps = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.FileOps.cs"));
        var transfer = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Transfer.cs"));
        Assert.Contains("SftpRaw.CreateDirectory(c, path);", fileOps);
        Assert.Contains("SftpRaw.CreateDirectory(c, d);", transfer);
    }

    // ------------------------------------------------------------------
    // 4. Modal prompt guard (_closed volatile, _sessionGen, SessionPromptGate)
    // ------------------------------------------------------------------

    [Fact]
    public void SftpPanel_PromptOnUiIfActive_WiringAndVolatileClosed()
    {
        var xaml = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.xaml.cs"));
        var runAs = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.RunAs.cs"));
        Assert.Contains("private volatile bool _closed;", xaml);
        Assert.Contains("SessionPromptGate.Gate.Wait();", xaml);
        Assert.Contains("SessionPromptGate.Gate.Release();", xaml);
        Assert.Contains("PromptOnUiIfActive(gen,", xaml);
        Assert.Contains("PromptOnUiIfActive(gen,", runAs);
    }

    // ------------------------------------------------------------------
    // 5. SshExec.AddressOrder & SshServerOs.SameEndpoint / MarkProbed
    // ------------------------------------------------------------------

    [Fact]
    public void SshExec_AddressOrder_PreservesOriginalAddressForConnection()
    {
        var host = new HostEntry
        {
            Label = "srv",
            Address = "10.0.0.5",
            PublicIp = "203.0.113.10",
            UsePublicIp = false,
        };
        var connPublic = host.ForConnection(null, usePublic: true);
        Assert.Equal("10.0.0.5", connPublic.OriginalAddress);
        Assert.Equal("203.0.113.10", connPublic.Address);
        Assert.Equal(["203.0.113.10", "10.0.0.5"], SshExec.AddressOrder(connPublic));

        var hostUsePublic = new HostEntry
        {
            Label = "srv2",
            Address = "10.0.0.6",
            PublicIp = "203.0.113.11",
            UsePublicIp = true,
        };
        var connUsePublic = hostUsePublic.ForConnection(null);
        Assert.Equal(["203.0.113.11", "10.0.0.6"], SshExec.AddressOrder(connUsePublic));

        var connForcePrivate = hostUsePublic.ForConnection(null, usePublic: false);
        Assert.Equal("10.0.0.6", connForcePrivate.Address);
        Assert.Equal(["10.0.0.6", "203.0.113.11"], SshExec.AddressOrder(connForcePrivate));

        var hostNullAddress = new HostEntry
        {
            Label = "nulladdr",
            Address = null!,
            PublicIp = "203.0.113.13",
            UsePublicIp = false,
        };
        Assert.Equal(["203.0.113.13"], SshExec.AddressOrder(hostNullAddress));

        var hostPrivateFirst = new HostEntry
        {
            Label = "srv3",
            Address = "10.0.0.7",
            PublicIp = "203.0.113.12",
            UsePublicIp = false,
        };
        Assert.Equal(["10.0.0.7", "203.0.113.12"], SshExec.AddressOrder(hostPrivateFirst));
    }

    [Fact]
    public void SshServerOs_SameEndpointAndMarkProbed_HandleOriginalAddressIpv6AndTrailingDot()
    {
        var host = new HostEntry
        {
            Id = Guid.NewGuid(),
            Label = "v6",
            Address = "[2001:0db8::1]",
            OriginalAddress = "Server.Example.COM.",
            Port = 22,
        };
        Assert.True(SshServerOs.SameEndpoint(host, "2001:db8::1", 22));
        Assert.True(SshServerOs.SameEndpoint(host, "server.example.com", 22));
        Assert.True(SshServerOs.SameEndpoint(host, "SERVER.EXAMPLE.COM.", 22));
        Assert.False(SshServerOs.SameEndpoint(host, "2001:db8::2", 22));
        Assert.False(SshServerOs.SameEndpoint(host, "2001:db8::1", 2222));

        var id = Guid.NewGuid();
        Assert.True(SshServerOs.MarkProbed(id, "[2001:0db8::1]", 22));
        Assert.False(SshServerOs.MarkProbed(id, "2001:db8::1", 22));
        Assert.True(SshServerOs.MarkProbed(id, "Host.Example.", 22));
        Assert.False(SshServerOs.MarkProbed(id, "host.example", 22));
    }
}
