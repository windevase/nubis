using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit26RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _prevKnownHostsFile;
    private readonly string? _prevDefaultKeyDir;
    private readonly List<string> _addedKnownHosts = [];
    private readonly List<string> _junctionsToRemove = [];

    private static readonly string RsaB64 = TestKeys.RsaPublic.Split(' ')[1];
    private static readonly byte[] RsaKey = Convert.FromBase64String(RsaB64);

    public Audit26RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit26-remote-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _prevKnownHostsFile = OpenSshKnownHosts.FilePath;
        _prevDefaultKeyDir = SshAuth.DefaultKeyDir;
    }

    public void Dispose()
    {
        OpenSshKnownHosts.FilePath = _prevKnownHostsFile;
        SshAuth.DefaultKeyDir = _prevDefaultKeyDir;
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
    // 1. LocalEntryExists, UniquePath, MovePartToUniqueDestination, Containment
    // ------------------------------------------------------------------

    [Fact]
    public void LocalEntryExists_And_UniquePath_HandleDanglingJunction_File_Dir_And_Missing()
    {
        var file = Path.Combine(_tempDir, "existing.txt");
        File.WriteAllText(file, "hello");
        var dir = Path.Combine(_tempDir, "existing-dir");
        Directory.CreateDirectory(dir);
        var missing = Path.Combine(_tempDir, "missing.txt");

        var target = Path.Combine(_tempDir, "junction-target");
        Directory.CreateDirectory(target);
        var dangling = Path.Combine(_tempDir, "dangling-junction");
        CreateJunction(dangling, target);
        Directory.Delete(target); // 이제 끊긴 정션

        Assert.True(SftpPanel.LocalEntryExists(file));
        Assert.True(SftpPanel.LocalEntryExists(dir));
        Assert.True(SftpPanel.LocalEntryExists(dangling));
        Assert.False(SftpPanel.LocalEntryExists(missing));

        Assert.Equal(Path.Combine(_tempDir, "existing (1).txt"), SftpPanel.UniquePath(file, isDir: false));
        Assert.Equal(Path.Combine(_tempDir, "existing-dir (1)"), SftpPanel.UniquePath(dir, isDir: true));
        Assert.Equal(Path.Combine(_tempDir, "dangling-junction (1)"), SftpPanel.UniquePath(dangling, isDir: false));
        Assert.Equal(missing, SftpPanel.UniquePath(missing, isDir: false));
    }

    [Fact]
    public void MovePartToUniqueDestination_PreservesExistingFile()
    {
        var dest = Path.Combine(_tempDir, "report.txt");
        var part = Path.Combine(_tempDir, "report.txt.abcd1234.part");
        File.WriteAllText(dest, "original");
        File.WriteAllText(part, "new-download");

        var saved = SftpPanel.MovePartToUniqueDestination(part, dest);

        Assert.Equal(Path.Combine(_tempDir, "report (1).txt"), saved);
        Assert.Equal("original", File.ReadAllText(dest));
        Assert.Equal("new-download", File.ReadAllText(saved));
        Assert.False(File.Exists(part));
    }

    [Fact]
    public void VerifyDownloadDirectoryContained_RejectsEscapingJunction()
    {
        var root = Path.Combine(_tempDir, "dl-root");
        var outside = Path.Combine(_tempDir, "outside");
        var insideSub = Path.Combine(root, "sub");
        Directory.CreateDirectory(insideSub);
        Directory.CreateDirectory(outside);

        Assert.True(McpHelpers.TryOpenNonLinkPath(root, requireDirectory: true, out var rootFinalRaw, out _));
        var rootFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(rootFinalRaw!)) + Path.DirectorySeparatorChar;

        // 정상 하위 폴더는 통과
        var okFinal = SftpPanel.VerifyDownloadDirectoryContained(insideSub, rootFinal);
        Assert.StartsWith(rootFinal, okFinal, StringComparison.OrdinalIgnoreCase);

        // 밖을 가리키는 정션은 거부
        var escape = Path.Combine(root, "escape");
        CreateJunction(escape, outside);
        Assert.Throws<IOException>(() => SftpPanel.VerifyDownloadDirectoryContained(escape, rootFinal));
    }

    [Fact]
    public void VerifyDownloadDirectoryContained_AllowsSubfolderUnderDriveRoot()
    {
        var driveRoot = Path.GetPathRoot(_tempDir)!;
        Assert.True(Path.EndsInDirectorySeparator(driveRoot));
        Assert.True(McpHelpers.TryOpenNonLinkPath(driveRoot, requireDirectory: true, out var rootFinalRaw, out _));

        // DownloadCoreAsync 가 붙이는 끝 구분자(예: "C:\")를 그대로 전달해도 "C:\\" 로 망가지지 않아야 한다
        var rootFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(rootFinalRaw!)) + Path.DirectorySeparatorChar;
        var verified = SftpPanel.VerifyDownloadDirectoryContained(_tempDir, rootFinal);
        Assert.StartsWith(driveRoot, verified, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UniqueTargets_BoundsAttemptsAndThrowsIOException()
    {
        Assert.Throws<IOException>(() =>
            SftpPanel.UniqueTargets([("collision.txt", false)], _tempDir, exists: _ => true));
    }

    // ------------------------------------------------------------------
    // 2. Bidi RLO Extension Spoofing & Unescaped Remote Filenames
    // ------------------------------------------------------------------

    [Fact]
    public void SafeLocalName_StripsBidiAndInvisibleChars_PreservesKoreanAndValidEmojiZwj()
    {
        Assert.Equal("report__fdp.exe", SftpPanel.SafeLocalName("report_\u202Efdp.exe"));
        Assert.Equal("a_b_c_d_e_f_g_h_", SftpPanel.SafeLocalName("a\u2066b\u2067c\u2068d\u2069e\u200Bf\u2028g\x7fh\x9f"));
        Assert.Equal("보고서_최종.pdf", SftpPanel.SafeLocalName("보고서_최종.pdf"));

        // 정상 이모지 ZWJ 시퀀스(가족 이모지)는 유지
        const string familyEmoji = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        Assert.Equal(familyEmoji, SftpPanel.SafeLocalName(familyEmoji));
    }

    [Fact]
    public void ValidateRemoteName_RejectsBidiAndZeroWidth()
    {
        Assert.NotNull(SftpPanel.ValidateRemoteName("report_\u202Efdp.exe"));
        Assert.NotNull(SftpPanel.ValidateRemoteName("file\u200Bname.txt"));
        Assert.Null(SftpPanel.ValidateRemoteName("정상_파일.txt"));
    }

    [Fact]
    public void FormatRemoteDisplay_EscapesNewlineAndRlo_WhileSftpItemNameStaysRaw()
    {
        const string rawName = "line1\nreport_\u202Efdp.exe";
        var item = new SftpItem
        {
            Name = rawName,
            FullName = "/tmp/" + rawName,
            IsDir = false,
            Size = 42,
        };

        Assert.Equal(rawName, item.Name);
        Assert.Equal("/tmp/" + rawName, item.FullName);
        Assert.Equal("line1\\nreport_\\u{202E}fdp.exe", item.DisplayName);
        Assert.DoesNotContain('\u202E', item.DisplayName);
        Assert.DoesNotContain('\n', item.DisplayName);
        Assert.Contains("\\u{202E}", item.ToolTipText);
    }

    // ------------------------------------------------------------------
    // 3. OpenSshKnownHosts Fail-Closed & NonBacktracking
    // ------------------------------------------------------------------

    [Fact]
    public void OpenSshKnownHosts_ConcurrentReadWrite_StillDetectsRevokedAndMismatch()
    {
        var khPath = Path.Combine(_tempDir, "known_hosts_rw");
        using var writer = new FileStream(khPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        var content = Encoding.UTF8.GetBytes($"@revoked srv.example.com ssh-rsa {RsaB64}\n");
        writer.Write(content);
        writer.Flush();

        OpenSshKnownHosts.FilePath = khPath;
        Assert.Equal(OpenSshKnownHosts.Verdict.Revoked, OpenSshKnownHosts.Check("srv.example.com", 22, RsaKey));
    }

    [Fact]
    public void OpenSshKnownHosts_ExclusiveLockOrJunction_ReturnsUnreadable_AndVerifyAcceptNewDoesNotPin()
    {
        var lockedPath = Path.Combine(_tempDir, "known_hosts_locked");
        File.WriteAllText(lockedPath, $"locked.example.com ssh-rsa {RsaB64}\n");
        using (var _ = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            OpenSshKnownHosts.FilePath = lockedPath;
            Assert.Equal(OpenSshKnownHosts.Verdict.Unreadable, OpenSshKnownHosts.Check("locked.example.com", 22, RsaKey));

            var host = new HostEntry { Label = "locked", Address = $"audit26-lock-{Guid.NewGuid():N}.example.com", Port = 22 };
            var id = SshAuth.HostKeyId(host);
            _addedKnownHosts.Add(id);
            KnownHostStore.Remove(id);

            var reason = SshAuth.VerifyAcceptNew(host, CreateRsaHostKeyEventArgs());
            Assert.NotNull(reason);
            Assert.Null(KnownHostStore.Get(id));
        }

        // 정션 안의 known_hosts 경로도 Unreadable
        var realDir = Path.Combine(_tempDir, "kh-real");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(Path.Combine(realDir, "known_hosts"), $"j.example.com ssh-rsa {RsaB64}\n");
        var jDir = Path.Combine(_tempDir, "kh-junction");
        CreateJunction(jDir, realDir);
        OpenSshKnownHosts.FilePath = Path.Combine(jDir, "known_hosts");
        Assert.Equal(OpenSshKnownHosts.Verdict.Unreadable, OpenSshKnownHosts.Check("j.example.com", 22, RsaKey));
    }

    [Fact]
    public void OpenSshKnownHosts_DeviceAndUncPaths_ReturnUnreadable()
    {
        OpenSshKnownHosts.FilePath = @"\\.\NUL";
        Assert.Equal(OpenSshKnownHosts.Verdict.Unreadable, OpenSshKnownHosts.Check("dev.example.com", 22, RsaKey));

        OpenSshKnownHosts.FilePath = @"\\192.0.2.1\share\known_hosts";
        Assert.Equal(OpenSshKnownHosts.Verdict.Unreadable, OpenSshKnownHosts.Check("unc.example.com", 22, RsaKey));
    }

    [Fact]
    public void OpenSshKnownHosts_NegatedWildcard_RunsFast()
    {
        var badPattern = "*,!" + string.Concat(Enumerable.Repeat("*a", 20)) + "b";
        var token = new string('a', 40) + "c";
        var sw = Stopwatch.StartNew();
        var matched = OpenSshKnownHosts.HostsMatch(badPattern, token);
        sw.Stop();

        Assert.True(matched);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"HostsMatch took too long: {sw.ElapsedMilliseconds}ms");
    }

    // ------------------------------------------------------------------
    // 4. SshAuth.ReadCappedKeyFileBytes & LoadDefaultKeys
    // ------------------------------------------------------------------

    [Fact]
    public void ReadCappedKeyFileBytes_RejectsDevice_Unc_Junction_And_Oversized()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SshAuth.ReadCappedKeyFileBytes("any", maxBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SshAuth.ReadCappedKeyFileBytes("any", maxBytes: -1));
        Assert.Throws<InvalidDataException>(() => SshAuth.ReadCappedKeyFileBytes(@"\\.\CON"));
        Assert.Throws<InvalidDataException>(() => SshAuth.ReadCappedKeyFileBytes(@"\\192.0.2.1\share\id_rsa"));

        var valid = Path.Combine(_tempDir, "valid_key");
        var expected = Encoding.ASCII.GetBytes("test-key-bytes");
        File.WriteAllBytes(valid, expected);
        Assert.Equal(expected, SshAuth.ReadCappedKeyFileBytes(valid));

        var big = Path.Combine(_tempDir, "big_key");
        File.WriteAllBytes(big, new byte[VaultEntryDialog.MaxImportedKeyBytes + 1]);
        Assert.Throws<InvalidDataException>(() => SshAuth.ReadCappedKeyFileBytes(big));

        var realKeyDir = Path.Combine(_tempDir, "key-real");
        Directory.CreateDirectory(realKeyDir);
        File.WriteAllText(Path.Combine(realKeyDir, "id_rsa"), "fake-key");
        var jKeyDir = Path.Combine(_tempDir, "key-junction");
        CreateJunction(jKeyDir, realKeyDir);
        Assert.Throws<InvalidDataException>(() => SshAuth.ReadCappedKeyFileBytes(Path.Combine(jKeyDir, "id_rsa")));
    }

    [Fact]
    public void LoadDefaultKeys_SkipsOversizedAndJunctionKeys()
    {
        var keyDir = Path.Combine(_tempDir, "default-keys");
        Directory.CreateDirectory(keyDir);
        File.WriteAllBytes(Path.Combine(keyDir, "id_rsa"), new byte[VaultEntryDialog.MaxImportedKeyBytes + 10]);

        SshAuth.DefaultKeyDir = keyDir;
        var keys = SshAuth.LoadDefaultKeys();
        Assert.Empty(keys);

        var jDir = Path.Combine(_tempDir, "default-keys-j");
        CreateJunction(jDir, keyDir);
        SshAuth.DefaultKeyDir = jDir;
        Assert.Empty(SshAuth.LoadDefaultKeys());
    }
}
