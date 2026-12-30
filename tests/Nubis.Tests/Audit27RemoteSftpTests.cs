using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit27RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _prevKnownHostsFile;
    private readonly bool _prevHostKeyPrompt;
    private readonly List<string> _addedKnownHosts = [];
    private readonly List<string> _junctionsToRemove = [];

    public Audit27RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit27-remote-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _prevKnownHostsFile = OpenSshKnownHosts.FilePath;
        _prevHostKeyPrompt = SettingsStore.Current.SshHostKeyPrompt;
    }

    public void Dispose()
    {
        OpenSshKnownHosts.FilePath = _prevKnownHostsFile;
        SettingsStore.Current.SshHostKeyPrompt = _prevHostKeyPrompt;
        foreach (var id in _addedKnownHosts)
            try { KnownHostStore.Remove(id); } catch { }
        foreach (var j in _junctionsToRemove)
            try { if (Directory.Exists(j)) Directory.Delete(j, false); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private void CreateJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(10_000);
        Assert.True(p.ExitCode == 0, $"mklink /J failed: {p.StandardError.ReadToEnd()} {p.StandardOutput.ReadToEnd()}");
        _junctionsToRemove.Add(linkPath);
    }

    private static HostKeyEventArgs CreateRsaHostKeyEventArgs()
    {
        using var rsa = RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        return new HostKeyEventArgs((Renci.SshNet.Security.KeyHostAlgorithm)pk.HostKeyAlgorithms.First());
    }

    // ------------------------------------------------------------------
    // 1. SshAuth.VerifyAcceptNew respects SshHostKeyPrompt
    // ------------------------------------------------------------------

    [Fact]
    public void VerifyAcceptNew_RejectsUnseenKey_WhenSshHostKeyPromptEnabled()
    {
        var addr = $"audit27-prompt-{Guid.NewGuid():N}.example.test";
        var id = $"{addr}:22";
        _addedKnownHosts.Add(id);
        OpenSshKnownHosts.FilePath = Path.Combine(_tempDir, "missing_known_hosts");
        SettingsStore.Current.SshHostKeyPrompt = true;

        var host = new HostEntry { Label = "test", Address = addr, Port = 22 };
        var e = CreateRsaHostKeyEventArgs();

        var err = SshAuth.VerifyAcceptNew(host, e);
        Assert.NotNull(err);
        Assert.Null(KnownHostStore.Get(id));
    }

    [Fact]
    public void VerifyAcceptNew_AutoPinsUnseenKey_WhenSshHostKeyPromptDisabled()
    {
        var addr = $"audit27-noprompt-{Guid.NewGuid():N}.example.test";
        var id = $"{addr}:22";
        _addedKnownHosts.Add(id);
        OpenSshKnownHosts.FilePath = Path.Combine(_tempDir, "missing_known_hosts");
        SettingsStore.Current.SshHostKeyPrompt = false;

        var host = new HostEntry { Label = "test", Address = addr, Port = 22 };
        var e = CreateRsaHostKeyEventArgs();

        var err = SshAuth.VerifyAcceptNew(host, e);
        Assert.Null(err);
        Assert.Equal(SshAuth.Fingerprint(e), KnownHostStore.Get(id));
    }

    [Fact]
    public void VerifyAcceptNew_AutoPinsOpenSshMatch_EvenWhenSshHostKeyPromptEnabled()
    {
        var addr = $"audit27-openssh-{Guid.NewGuid():N}.example.test";
        var id = $"{addr}:22";
        _addedKnownHosts.Add(id);
        var e = CreateRsaHostKeyEventArgs();
        var kh = Path.Combine(_tempDir, "known_hosts_match");
        File.WriteAllText(kh, $"{addr} {e.HostKeyName} {Convert.ToBase64String(e.HostKey)}\n");
        OpenSshKnownHosts.FilePath = kh;
        SettingsStore.Current.SshHostKeyPrompt = true;

        var host = new HostEntry { Label = "test", Address = addr, Port = 22 };
        var err = SshAuth.VerifyAcceptNew(host, e);
        Assert.Null(err);
        Assert.Equal(SshAuth.Fingerprint(e), KnownHostStore.Get(id));
    }

    [Fact]
    public void VerifyAcceptNew_AutoPinsSiblingMatch_EvenWhenSshHostKeyPromptEnabled()
    {
        var priv = $"audit27-sib-priv-{Guid.NewGuid():N}.example.test";
        var pub = $"audit27-sib-pub-{Guid.NewGuid():N}.example.test";
        _addedKnownHosts.Add($"{priv}:22");
        _addedKnownHosts.Add($"{pub}:22");
        OpenSshKnownHosts.FilePath = Path.Combine(_tempDir, "missing_known_hosts");
        SettingsStore.Current.SshHostKeyPrompt = true;

        var e = CreateRsaHostKeyEventArgs();
        KnownHostStore.Set($"{priv}:22", SshAuth.Fingerprint(e));

        var host = new HostEntry { Label = "test", Address = pub, OriginalAddress = priv, PrivateIp = priv, PublicIp = pub, Port = 22 };
        var err = SshAuth.VerifyAcceptNew(host, e);
        Assert.Null(err);
        Assert.Equal(SshAuth.Fingerprint(e), KnownHostStore.Get($"{pub}:22"));
    }

    // ------------------------------------------------------------------
    // 2. OpenSshKnownHosts.TryReadKnownHostsLines fails closed
    // ------------------------------------------------------------------

    [Fact]
    public void OpenSshKnownHosts_DirectoryObstructedPath_ReturnsUnreadable()
    {
        var dirPath = Path.Combine(_tempDir, "known_hosts_dir");
        Directory.CreateDirectory(dirPath);
        OpenSshKnownHosts.FilePath = dirPath;

        var verdict = OpenSshKnownHosts.Check("example.com", 22, [0, 0, 0, 7, (byte)'s', (byte)'s', (byte)'h']);
        Assert.Equal(OpenSshKnownHosts.Verdict.Unreadable, verdict);
    }

    [Fact]
    public void OpenSshKnownHosts_JunctionParentMissingLeaf_ReturnsUnreadable()
    {
        var realDir = Path.Combine(_tempDir, "real-ssh");
        Directory.CreateDirectory(realDir);
        var juncDir = Path.Combine(_tempDir, "junc-ssh");
        CreateJunction(juncDir, realDir);
        OpenSshKnownHosts.FilePath = Path.Combine(juncDir, "known_hosts");

        var verdict = OpenSshKnownHosts.Check("example.com", 22, [0, 0, 0, 7, (byte)'s', (byte)'s', (byte)'h']);
        Assert.Equal(OpenSshKnownHosts.Verdict.Unreadable, verdict);
    }

    [Fact]
    public void OpenSshKnownHosts_MissingFileUnderCleanDir_ReturnsUnknown()
    {
        OpenSshKnownHosts.FilePath = Path.Combine(_tempDir, "does_not_exist_known_hosts");
        var verdict = OpenSshKnownHosts.Check("example.com", 22, [0, 0, 0, 7, (byte)'s', (byte)'s', (byte)'h']);
        Assert.Equal(OpenSshKnownHosts.Verdict.Unknown, verdict);
    }

    // ------------------------------------------------------------------
    // 3. JumpTunnel.ValidateJumpConfig rejects chained jumps & bad target
    // ------------------------------------------------------------------

    [Fact]
    public void JumpTunnel_RejectsChainedJump_And_InvalidTargetHostOrPort()
    {
        var chainedById = new HostEntry { Label = "j1", Address = "jump1.example", Username = "u", JumpHostId = Guid.NewGuid() };
        var ex1 = Assert.Throws<JumpTunnelException>(() => JumpTunnel.ValidateJumpConfig(chainedById, "target.example", 22));
        Assert.Equal(JumpFailure.Config, ex1.Kind);

        var chainedByObj = new HostEntry { Label = "j1", Address = "jump1.example", Username = "u", Jump = new HostEntry { Label = "j2" } };
        var ex2 = Assert.Throws<JumpTunnelException>(() => JumpTunnel.ValidateJumpConfig(chainedByObj, "target.example", 22));
        Assert.Equal(JumpFailure.Config, ex2.Kind);

        var cleanJump = new HostEntry { Label = "j1", Address = "jump1.example", Username = "u" };
        var ex3 = Assert.Throws<JumpTunnelException>(() => JumpTunnel.ValidateJumpConfig(cleanJump, "", 22));
        Assert.Equal(JumpFailure.Config, ex3.Kind);

        var ex4 = Assert.Throws<JumpTunnelException>(() => JumpTunnel.ValidateJumpConfig(cleanJump, "target.example", 0));
        Assert.Equal(JumpFailure.Config, ex4.Kind);

        var ex5 = Assert.Throws<JumpTunnelException>(() => JumpTunnel.ValidateJumpConfig(cleanJump, "target.example", 70000));
        Assert.Equal(JumpFailure.Config, ex5.Kind);
    }

    // ------------------------------------------------------------------
    // 4. UploadOneAsync fatal swap exceptions never fall back to O_TRUNC
    // ------------------------------------------------------------------

    [Fact]
    public void IsFatalSwapException_ClassifiesCancelConnectionTimeoutAsFatal()
    {
        Assert.True(SftpPanel.IsFatalSwapException(new OperationCanceledException()));
        Assert.True(SftpPanel.IsFatalSwapException(new SshConnectionException("lost")));
        Assert.True(SftpPanel.IsFatalSwapException(new SshOperationTimeoutException("timeout")));
        Assert.False(SftpPanel.IsFatalSwapException(new SftpPermissionDeniedException("denied")));
        Assert.False(SftpPanel.IsFatalSwapException(new NotSupportedException("unsupported")));
    }

    // ------------------------------------------------------------------
    // 5. Edit stale cache reopen decision
    // ------------------------------------------------------------------

    [Fact]
    public void ShouldReopenCachedEdit_RedownloadsCleanStaleCopy_KeepsDirtyOrUploading()
    {
        var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddSeconds(5);

        // Missing file -> must re-download
        Assert.False(SftpPanel.ShouldReopenCachedEdit(false, false, "h1", "h1", t1, 10, false, t1, 10, false));
        // Clean & unchanged metadata -> reopen
        Assert.True(SftpPanel.ShouldReopenCachedEdit(true, false, "h1", "h1", t1, 10, false, t1, 10, false));
        // Clean & mtime changed -> re-download
        Assert.False(SftpPanel.ShouldReopenCachedEdit(true, false, "h1", "h1", t2, 10, false, t1, 10, false));
        // Clean & size changed -> re-download
        Assert.False(SftpPanel.ShouldReopenCachedEdit(true, false, "h1", "h1", t1, 20, false, t1, 10, false));
        // Clean & link flag changed -> re-download
        Assert.False(SftpPanel.ShouldReopenCachedEdit(true, false, "h1", "h1", t1, 10, true, t1, 10, false));
        // Dirty local edits -> always reopen to avoid losing unsaved work
        Assert.True(SftpPanel.ShouldReopenCachedEdit(true, false, "dirty", "h1", t2, 20, true, t1, 10, false));
        // Currently uploading -> always reopen
        Assert.True(SftpPanel.ShouldReopenCachedEdit(true, true, "h1", "h1", t2, 20, true, t1, 10, false));
    }

    // ------------------------------------------------------------------
    // 8. PlanUpload rejects duplicate remote target paths
    // ------------------------------------------------------------------

    [Fact]
    public void PlanUpload_RejectsDuplicateRemotePaths_FileAndDirCollisions()
    {
        var aDir = Path.Combine(_tempDir, "a");
        var bDir = Path.Combine(_tempDir, "b");
        Directory.CreateDirectory(aDir);
        Directory.CreateDirectory(bDir);
        var f1 = Path.Combine(aDir, "same.txt");
        var f2 = Path.Combine(bDir, "same.txt");
        File.WriteAllText(f1, "one");
        File.WriteAllText(f2, "two");

        Assert.Throws<InvalidOperationException>(() => SftpPanel.PlanUpload([f1, f2], "/remote", CancellationToken.None));

        var subDir = Path.Combine(aDir, "dup");
        var dupFile = Path.Combine(bDir, "dup");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(dupFile, "file-vs-dir");

        Assert.Throws<InvalidOperationException>(() => SftpPanel.PlanUpload([subDir, dupFile], "/remote", CancellationToken.None));
    }

    // ------------------------------------------------------------------
    // 9. SftpDragData logical primary mouse button
    // ------------------------------------------------------------------

    [Fact]
    public void IsPrimaryMouseButtonPressed_HonorsSwappedButtons()
    {
        Assert.True(SftpPanel.IsPrimaryMouseButtonPressed(System.Windows.Forms.MouseButtons.Left, swapped: false));
        Assert.False(SftpPanel.IsPrimaryMouseButtonPressed(System.Windows.Forms.MouseButtons.Right, swapped: false));
        Assert.True(SftpPanel.IsPrimaryMouseButtonPressed(System.Windows.Forms.MouseButtons.Right, swapped: true));
        Assert.False(SftpPanel.IsPrimaryMouseButtonPressed(System.Windows.Forms.MouseButtons.Left, swapped: true));
    }

    // ------------------------------------------------------------------
    // 10. FormatRemoteDisplay strips control/bidi chars
    // ------------------------------------------------------------------

    [Fact]
    public void FormatRemoteDisplay_SanitizesControlAndBidiChars()
    {
        var raw = "/tmp/evil\u001b[31m\u202e.txt\nline2";
        var formatted = SftpPanel.FormatRemoteDisplay(raw);
        Assert.DoesNotContain("\u001b", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", formatted, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 11. TryHashEditFile streams hash safely for existing, missing, locked files
    // ------------------------------------------------------------------

    [Fact]
    public void TryHashEditFile_ExistingMissingAndLocked()
    {
        var file = Path.Combine(_tempDir, "edit.txt");
        var bytes = Encoding.UTF8.GetBytes("hello streaming hash");
        File.WriteAllBytes(file, bytes);
        var expected = Convert.ToHexString(SHA256.HashData(bytes));

        var (exists, locked, hash) = SftpPanel.TryHashEditFile(file);
        Assert.True(exists);
        Assert.False(locked);
        Assert.Equal(expected, hash);

        var missing = Path.Combine(_tempDir, "missing.txt");
        var (mExists, mLocked, mHash) = SftpPanel.TryHashEditFile(missing);
        Assert.False(mExists);
        Assert.False(mLocked);
        Assert.Null(mHash);

        using (var lockStream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (lExists, lLocked, lHash) = SftpPanel.TryHashEditFile(file);
            Assert.True(lExists);
            Assert.True(lLocked);
            Assert.Null(lHash);
        }
    }
}
