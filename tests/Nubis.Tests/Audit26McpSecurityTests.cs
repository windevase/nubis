using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Nubis.Tests;

public class Audit26McpSecurityTests
{
    private static string FindRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found: " + Path.Combine(parts));
    }

    private static string CreateLongNestedDir(string root, int minLength)
    {
        var cur = root;
        while (cur.Length < minLength)
        {
            cur = Path.Combine(cur, "d1234567890123456789012345");
            Directory.CreateDirectory(McpHelpers.ToExtendedPathForWin32(cur));
        }
        return cur;
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(10_000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteTreeSafe(string root)
    {
        try
        {
            var ext = McpHelpers.ToExtendedPathForWin32(root);
            if (Directory.Exists(ext))
                Directory.Delete(ext, recursive: true);
        }
        catch { }
    }

    // ─── 1. Long-path (>=265 chars) junction & file open hardening ───

    [Fact]
    public void LongPath_Junction_ResolvesAndBlockedUploadReasonRejectsDataDir()
    {
        if (!OperatingSystem.IsWindows()) return;

        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-a26-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var secretFile = Path.Combine(dataDir, "vault.json");
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(secretFile, "{}", new UTF8Encoding(false));

            var deepParent = CreateLongNestedDir(Path.Combine(tempRoot, "deep"), 255);
            var junctionPath = Path.Combine(deepParent, "junc");
            Assert.True(junctionPath.Length >= 260, $"Expected >=260 chars, got {junctionPath.Length}");

            if (!TryCreateJunction(McpHelpers.ToExtendedPathForWin32(junctionPath), dataDir))
                return;

            var viaJunction = Path.Combine(junctionPath, "vault.json");
            Assert.True(viaJunction.Length >= 265, $"Expected >=265 chars, got {viaJunction.Length}");

            Assert.True(McpHelpers.TryResolveLocalLinks(viaJunction, out var resolved, out var rawTarget));
            Assert.Null(rawTarget);
            Assert.EndsWith(Path.Combine("data", "vault.json"), resolved, StringComparison.OrdinalIgnoreCase);

            var reason = McpHelpers.BlockedUploadReason(viaJunction, dataDir);
            Assert.NotNull(reason);
        }
        finally
        {
            DeleteTreeSafe(tempRoot);
        }
    }

    [Fact]
    public void LongPath_RegularSingleLinkFile_OpensWithReadNoHardLinksAndUploadFile()
    {
        if (!OperatingSystem.IsWindows()) return;

        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-a26-lp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(dataDir);

            var deepDir = CreateLongNestedDir(Path.Combine(tempRoot, "files"), 255);
            var longFile = Path.Combine(deepDir, "hello-world.txt");
            Assert.True(longFile.Length >= 265, $"Expected >=265 chars, got {longFile.Length}");

            File.WriteAllText(McpHelpers.ToExtendedPathForWin32(longFile), "ok-long-path", new UTF8Encoding(false));

            using (var s1 = McpHelpers.OpenReadNoHardLinks(longFile))
            using (var r1 = new StreamReader(s1, Encoding.UTF8))
                Assert.Equal("ok-long-path", r1.ReadToEnd());

            using (var s2 = McpHelpers.OpenUploadFile(longFile, dataDir, null))
            using (var r2 = new StreamReader(s2, Encoding.UTF8))
                Assert.Equal("ok-long-path", r2.ReadToEnd());
        }
        finally
        {
            DeleteTreeSafe(tempRoot);
        }
    }

    // ─── 2. IsLocalHostName: 15-char NetBIOS vs 16+-char DNS hostname ───

    [Theory]
    [InlineData("workstation1234", "WORKSTATION1234", "WORKSTATION123456", true)]
    [InlineData("WORKSTATION1234", "workstation1234", "workstation123456", true)]
    [InlineData("WORKSTATION123456.", "WORKSTATION1234", "WORKSTATION123456", true)]
    [InlineData("workstation1234.corp.local", "WORKSTATION1234", "WORKSTATION123456", true)]
    [InlineData("workstation123456", "WORKSTATION1234", "WORKSTATION123456", true)]
    [InlineData("workstation123456.corp.local", "WORKSTATION1234", "WORKSTATION123456", true)]
    [InlineData("workstation123456.corp.local", "WORKSTATION1234", "workstation123456.", true)]
    [InlineData("workstation123456-other", "WORKSTATION1234", "WORKSTATION123456", false)]
    [InlineData("otherhost.corp.local", "WORKSTATION1234", "WORKSTATION123456", false)]
    [InlineData("workstation1234", null, null, false)]
    [InlineData("", "WORKSTATION1234", "WORKSTATION123456", false)]
    [InlineData("...", "WORKSTATION1234", "WORKSTATION123456", false)]
    public void IsLocalHostName_MatchesNetbiosAndDnsNames(string host, string? netbios, string? dns, bool expected)
    {
        Assert.Equal(expected, McpHelpers.IsLocalHostName(host, netbios, dns));
    }

    // ─── 3. FindClaudeInDirs safety ───

    [Fact]
    public void FindClaudeInDirs_UsesSafeLocalExecutableCheck()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.ClaudePanel.cs"));
        Assert.Contains("if (Kubectl.IsSafeLocalExecutableFile(p)) return p;", src);
        Assert.DoesNotContain("if (File.Exists(p)) return p;", src);
    }

    [Fact]
    public void FindClaudeInDirs_IgnoresUncAndFindsRegularLocalExecutable()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-a26-claude-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            var exe = Path.Combine(tempRoot, "claude.exe");
            File.WriteAllText(exe, "stub", new UTF8Encoding(false));

            var found = MainWindow.FindClaudeInDirs(new[] { @"\\192.0.2.1\share\bin", tempRoot });
            Assert.Equal(exe, found);
        }
        finally
        {
            DeleteTreeSafe(tempRoot);
        }
    }

    // ─── 4. HostExecutionStamp & RunCommandStaleReason ───

    private static HostEntry MakeHost(Guid? id = null, string addr = "10.0.0.1", int port = 22, string user = "ubuntu") => new()
    {
        Id = id ?? Guid.NewGuid(),
        Label = "srv",
        Protocol = Protocol.Ssh,
        Address = addr,
        Port = port,
        Username = user,
    };

    [Fact]
    public void HostExecutionStamp_DetectsEndpointCredentialAndJumpChanges()
    {
        var h = MakeHost();
        var baseStamp = McpHelpers.HostExecutionStamp(h, h.Clone(), null);
        Assert.Equal(baseStamp, McpHelpers.HostExecutionStamp(h, h.Clone(), null));

        // Stopped
        var stopped = h.Clone();
        stopped.CloudProfileId = Guid.NewGuid();
        stopped.CloudState = "stopped";
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(stopped, stopped.Clone(), null));

        // Address changed
        var addrChanged = h.Clone();
        addrChanged.Address = "10.0.0.2";
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(addrChanged, addrChanged.Clone(), null));

        // Port changed
        var portChanged = h.Clone();
        portChanged.Port = 2222;
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(portChanged, portChanged.Clone(), null));

        // UsePublicIp changed
        var pubChanged = h.Clone();
        pubChanged.PublicIp = "203.0.113.10";
        pubChanged.UsePublicIp = true;
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(pubChanged, pubChanged.Clone(), null));

        // ProtectedPassword changed
        var pwChanged = h.Clone();
        pwChanged.ProtectedPassword = "enc-value-2";
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(pwChanged, pwChanged.Clone(), null));

        // KeyPath changed
        var keyPathChanged = h.Clone();
        keyPathChanged.KeyPath = @"C:\keys\id_ed25519";
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(keyPathChanged, keyPathChanged.Clone(), null));

        // KeyMaterial changed
        var keyMatChanged = h.Clone();
        keyMatChanged.KeyMaterial = "PRIVATE-KEY-V2";
        Assert.NotEqual(baseStamp, McpHelpers.HostExecutionStamp(keyMatChanged, keyMatChanged.Clone(), null));

        // Jump host changed (endpoint and credential)
        var jump = MakeHost(addr: "10.0.1.1", port: 22, user: "bastion");
        var withJump = h.Clone();
        withJump.JumpHostId = jump.Id;
        var hosts = new Dictionary<Guid, HostEntry> { [h.Id] = withJump, [jump.Id] = jump };
        var jumpStamp1 = McpHelpers.HostExecutionStamp(withJump, withJump.Clone(), null, id => hosts.GetValueOrDefault(id));
        Assert.NotEqual(baseStamp, jumpStamp1);

        var jumpEdited = jump.Clone();
        jumpEdited.Username = "other-bastion";
        hosts[jump.Id] = jumpEdited;
        var jumpStamp2 = McpHelpers.HostExecutionStamp(withJump, withJump.Clone(), null, id => hosts.GetValueOrDefault(id));
        Assert.NotEqual(jumpStamp1, jumpStamp2);
    }

    [Fact]
    public void HostExecutionStamp_CyclicJumpHosts_TerminatesSafely()
    {
        var a = MakeHost(addr: "10.0.0.1");
        var b = MakeHost(addr: "10.0.0.2");
        a.JumpHostId = b.Id;
        b.JumpHostId = a.Id;
        var map = new Dictionary<Guid, HostEntry> { [a.Id] = a, [b.Id] = b };

        var stamp1 = McpHelpers.HostExecutionStamp(a, a.Clone(), null, id => map.GetValueOrDefault(id));
        var stamp2 = McpHelpers.HostExecutionStamp(a, a.Clone(), null, id => map.GetValueOrDefault(id));
        Assert.Equal(stamp1, stamp2);

        // Self-cycle
        a.JumpHostId = a.Id;
        var selfStamp = McpHelpers.HostExecutionStamp(a, a.Clone(), null, id => map.GetValueOrDefault(id));
        Assert.NotEqual(stamp1, selfStamp);
    }

    [Fact]
    public void RunCommandStaleReason_ChecksHostAndSharedSessionChanges()
    {
        var id = Guid.NewGuid();
        var client1 = new object();
        var client2 = new object();
        var expectedHosts = new Dictionary<Guid, string> { [id] = "STAMP-1" };
        var expectedShared = new Dictionary<Guid, McpHelpers.SharedSessionSnapshot>
        {
            [id] = new(client1, 7, "ubuntu"),
        };

        // Identical
        Assert.Null(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => "STAMP-1",
            expectedShared, _ => new(client1, 7, "ubuntu")));

        // Shared disconnected (falls back to RunOne only with verified host stamp)
        Assert.Null(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => "STAMP-1",
            expectedShared, _ => null));

        // Host removed / stopped
        Assert.NotNull(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => null,
            expectedShared, _ => new(client1, 7, "ubuntu")));

        // Host stamp changed
        Assert.NotNull(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => "STAMP-2",
            expectedShared, _ => new(client1, 7, "ubuntu")));

        // Shared client replaced
        Assert.NotNull(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => "STAMP-1",
            expectedShared, _ => new(client2, 7, "ubuntu")));

        // Shared generation bumped
        Assert.NotNull(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => "STAMP-1",
            expectedShared, _ => new(client1, 8, "ubuntu")));

        // Shared user changed
        Assert.NotNull(McpHelpers.RunCommandStaleReason(
            expectedHosts, _ => "STAMP-1",
            expectedShared, _ => new(client1, 7, "root")));
    }

    // ─── 5. Structural contract checks ───

    [Fact]
    public void McpRunCommand_RechecksHostAndSharedStateAfterApprovalBeforeRunAsync()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpRunCommand.cs"));

        var idxStamp = src.IndexOf("McpHelpers.HostExecutionStamp(", StringComparison.Ordinal);
        var idxApproval = src.IndexOf("await OnUiAsync(() => AskApprovalAsync(\"run_command\"", StringComparison.Ordinal);
        var idxRecheck = src.IndexOf("McpHelpers.RunCommandStaleReason(", StringComparison.Ordinal);
        var idxRun = src.IndexOf("SshExec.RunAsync(linux,", StringComparison.Ordinal);

        Assert.True(idxStamp > 0 && idxStamp < idxApproval);
        Assert.True(idxApproval < idxRecheck && idxRecheck < idxRun);

        var betweenApprovalAndRun = src.Substring(idxApproval, idxRun - idxApproval);
        Assert.Contains("승인 후 취소 (대기 중 호스트·계정 상태 바뀜)", betweenApprovalAndRun);
        Assert.Contains("McpHelpers.SharedSessionSnapshot(", betweenApprovalAndRun);
    }

    [Fact]
    public void McpSftp_DirectHost_ShowsAccountSourceAndRechecksStampBeforeOpenSftp()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpSftp.cs"));

        var idxDirect = src.IndexOf("if (sid == null)", StringComparison.Ordinal);
        var idxOpen = src.IndexOf("return SshExec.OpenSftp(conn);", StringComparison.Ordinal);
        Assert.True(idxDirect > 0 && idxDirect < idxOpen);

        var block = src.Substring(idxDirect, idxOpen - idxDirect);
        Assert.Contains("McpHelpers.AccountLabel(conn.Username, h.CredentialSourceText(prof))", block);
        Assert.Contains("McpHelpers.AccountLabel(conn.Username, McpHelpers.CredentialSourceForAudit(h, prof), translate: false)", block);
        Assert.Contains("McpHelpers.HostExecutionStamp(", block);
        Assert.Contains("Dispatcher.Invoke(", block);
        Assert.Contains("throw new InvalidOperationException(", block);
    }

    // ─── 6. VerifyNoLinkSegments ───

    [Fact]
    public void VerifyNoLinkSegments_NormalFileAndMissingLeaf()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-a26-vnl-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            var file = Path.Combine(tempRoot, "plain.txt");
            File.WriteAllText(file, "ok", new UTF8Encoding(false));
            var missing = Path.Combine(tempRoot, "sub", "missing.txt");

            Assert.True(McpHelpers.VerifyNoLinkSegments(file, requireExistingLeaf: true));
            Assert.True(McpHelpers.VerifyNoLinkSegments(file, requireExistingLeaf: false));
            Assert.True(McpHelpers.VerifyNoLinkSegments(missing, requireExistingLeaf: false));
            Assert.False(McpHelpers.VerifyNoLinkSegments(missing, requireExistingLeaf: true));
            Assert.False(McpHelpers.VerifyNoLinkSegments(@"\\192.0.2.1\share\x", requireExistingLeaf: false));
            Assert.False(McpHelpers.VerifyNoLinkSegments(@"\\?\C:\Windows", requireExistingLeaf: false));
        }
        finally
        {
            DeleteTreeSafe(tempRoot);
        }
    }

    [Fact]
    public void VerifyNoLinkSegments_RejectsActiveAndDanglingJunction()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempRoot = Path.Combine(Path.GetTempPath(), "nubis-a26-vnlj-" + Guid.NewGuid().ToString("N"));
        try
        {
            var realDir = Path.Combine(tempRoot, "real");
            var juncDir = Path.Combine(tempRoot, "junc");
            Directory.CreateDirectory(realDir);
            if (!TryCreateJunction(juncDir, realDir)) return;

            Assert.False(McpHelpers.VerifyNoLinkSegments(juncDir, requireExistingLeaf: false));
            Assert.False(McpHelpers.VerifyNoLinkSegments(Path.Combine(juncDir, "child.txt"), requireExistingLeaf: false));

            // Dangling junction
            Directory.Delete(realDir);
            Assert.False(McpHelpers.VerifyNoLinkSegments(juncDir, requireExistingLeaf: false));
            Assert.False(McpHelpers.VerifyNoLinkSegments(Path.Combine(juncDir, "child.txt"), requireExistingLeaf: false));
        }
        finally
        {
            DeleteTreeSafe(tempRoot);
        }
    }

    // ─── 7. SftpWriteOpAsync VerifyUnchanged & AuditLabel + McpSftpTransfer step-by-step creation ───

    [Fact]
    public void SftpWriteOpAsync_VerifiesUnchangedAfterApprovalAndUsesAuditLabel()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpSftpWrite.cs"));
        var idxApproval = src.IndexOf("AskApprovalAsync(tool, title, description + note + t.Note, targets, what)", StringComparison.Ordinal);
        var idxVerify = src.IndexOf("t.VerifyUnchanged();", StringComparison.Ordinal);
        var idxAct = src.IndexOf("act(c, ct, info)", StringComparison.Ordinal);

        Assert.True(idxApproval > 0 && idxVerify > idxApproval && idxAct > idxVerify);
        Assert.Contains("var auditTargets = new[] { t.AuditLabel };", src);
        Assert.Contains("AuditLog.Write(tool, auditTargets, what, \"승인 후 취소 (대기 중 호스트·계정 상태 바뀜)\");", src);
    }

    [Fact]
    public void McpSftpTransfer_DownloadCreatesDirectoriesStepByStepWithLinkChecks()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpSftpTransfer.cs"));
        var idxDl = src.IndexOf("VerifyNoLinkSegments(downloadsDir, requireExistingLeaf: false)", StringComparison.Ordinal);
        var idxNubis = src.IndexOf("VerifyNoLinkSegments(nubisDir, requireExistingLeaf: false)", StringComparison.Ordinal);
        var idxRoot = src.IndexOf("VerifyNoLinkSegments(root, requireExistingLeaf: false)", StringComparison.Ordinal);

        Assert.True(idxDl > 0 && idxNubis > idxDl && idxRoot > idxNubis);
        Assert.Contains("SftpPanel.VerifyDownloadDirectoryContained(nubisDir, dlFinalRaw)", src);
        Assert.Contains("SftpPanel.VerifyDownloadDirectoryContained(root, nubisFinal)", src);
        Assert.Contains("var auditTarget = conn.AuditLabel;", src);
    }
}
