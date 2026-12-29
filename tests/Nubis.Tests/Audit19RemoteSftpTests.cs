using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit19RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _prevKnownHostsFile;
    private readonly List<string> _addedKnownHosts = [];

    private const string Ed25519B64 = "AAAAC3NzaC1lZDI1NTE5AAAAIDlNHCWbzj7Fy6b/lfpzgzS8V9pD1vU0zlS2I5bZ8x1Z";

    public Audit19RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit19-remote-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _prevKnownHostsFile = OpenSshKnownHosts.FilePath;
    }

    public void Dispose()
    {
        OpenSshKnownHosts.FilePath = _prevKnownHostsFile;
        foreach (var id in _addedKnownHosts)
            try { KnownHostStore.Remove(id); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private static HostKeyEventArgs CreateRsaHostKeyEventArgs()
    {
        using var rsa = RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        return new HostKeyEventArgs((Renci.SshNet.Security.KeyHostAlgorithm)pk.HostKeyAlgorithms.First());
    }

    private static byte[] CreateOtherRsaKeyBlob()
    {
        using var rsa = RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        return pk.HostKeyAlgorithms.First().Data;
    }

    private static SftpFileAttributes CreateAttributes(uint permissions)
    {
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
    // 1. VerifyAcceptNew: sibling Match beats stale OpenSSH Mismatch/OtherType
    // ------------------------------------------------------------------

    [Fact]
    public void VerifyAcceptNew_SiblingMatch_BeatsStaleOpenSshMismatchAndOtherType()
    {
        var priv = $"audit19-priv-{Guid.NewGuid():N}.example.com";
        var pub = $"audit19-pub-{Guid.NewGuid():N}.example.com";
        var e = CreateRsaHostKeyEventArgs();
        var fp = SshAuth.Fingerprint(e);
        var otherKeyB64 = Convert.ToBase64String(CreateOtherRsaKeyBlob());

        var khPath = Path.Combine(_tempDir, "known_hosts_match");
        File.WriteAllText(khPath, $"{pub} ssh-rsa {otherKeyB64}\n");
        OpenSshKnownHosts.FilePath = khPath;

        var host = new HostEntry { Label = "h1", Address = pub, PrivateIp = priv, PublicIp = pub, Port = 22 };
        var privId = $"{priv}:22";
        var pubId = $"{pub}:22";
        _addedKnownHosts.Add(privId);
        _addedKnownHosts.Add(pubId);
        KnownHostStore.Set(privId, fp);
        KnownHostStore.Remove(pubId);

        Assert.Null(SshAuth.VerifyAcceptNew(host, e));
        Assert.Equal(fp, KnownHostStore.Get(pubId));

        // OtherType in known_hosts should also be overridden by sibling Match
        KnownHostStore.Remove(pubId);
        File.WriteAllText(khPath, $"{pub} ssh-ed25519 {Ed25519B64}\n");
        Assert.Null(SshAuth.VerifyAcceptNew(host, e));
        Assert.Equal(fp, KnownHostStore.Get(pubId));
    }

    [Fact]
    public void VerifyAcceptNew_OpenSshRevoked_StillBeatsSiblingMatch()
    {
        var priv = $"audit19-rev-priv-{Guid.NewGuid():N}.example.com";
        var pub = $"audit19-rev-pub-{Guid.NewGuid():N}.example.com";
        var e = CreateRsaHostKeyEventArgs();
        var fp = SshAuth.Fingerprint(e);
        var keyB64 = Convert.ToBase64String(e.HostKey);

        var khPath = Path.Combine(_tempDir, "known_hosts_revoked");
        File.WriteAllText(khPath, $"@revoked {pub} ssh-rsa {keyB64}\n");
        OpenSshKnownHosts.FilePath = khPath;

        var host = new HostEntry { Label = "h2", Address = pub, PrivateIp = priv, PublicIp = pub, Port = 22 };
        var privId = $"{priv}:22";
        var pubId = $"{pub}:22";
        _addedKnownHosts.Add(privId);
        _addedKnownHosts.Add(pubId);
        KnownHostStore.Set(privId, fp);
        KnownHostStore.Remove(pubId);

        var err = SshAuth.VerifyAcceptNew(host, e);
        Assert.NotNull(err);
        Assert.Contains("@revoked", err);
        Assert.Null(KnownHostStore.Get(pubId));
    }

    [Fact]
    public void VerifyAcceptNew_WhenSiblingUnknown_OpenSshMismatchAndOtherTypeReject()
    {
        var hostAddr = $"audit19-unk-{Guid.NewGuid():N}.example.com";
        var e = CreateRsaHostKeyEventArgs();
        var otherKeyB64 = Convert.ToBase64String(CreateOtherRsaKeyBlob());

        var khPath = Path.Combine(_tempDir, "known_hosts_unk");
        OpenSshKnownHosts.FilePath = khPath;

        var host = new HostEntry { Label = "h3", Address = hostAddr, Port = 22 };
        var id = $"{hostAddr}:22";
        _addedKnownHosts.Add(id);
        KnownHostStore.Remove(id);

        File.WriteAllText(khPath, $"{hostAddr} ssh-rsa {otherKeyB64}\n");
        Assert.NotNull(SshAuth.VerifyAcceptNew(host, e));
        Assert.Null(KnownHostStore.Get(id));

        File.WriteAllText(khPath, $"{hostAddr} ssh-ed25519 {Ed25519B64}\n");
        Assert.NotNull(SshAuth.VerifyAcceptNew(host, e));
        Assert.Null(KnownHostStore.Get(id));
    }

    // ------------------------------------------------------------------
    // 2. SftpPanel.IsNonUploadableTarget (directory & special files)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(0x41EDu, true)]  // directory (S_IFDIR)
    [InlineData(0xC1A4u, true)]  // socket (S_IFSOCK)
    [InlineData(0x11A4u, true)]  // FIFO (S_IFIFO)
    [InlineData(0x21B6u, true)]  // character device (S_IFCHR)
    [InlineData(0x61B0u, true)]  // block device (S_IFBLK)
    [InlineData(0x81A4u, false)] // regular file (S_IFREG)
    public void IsNonUploadableTarget_RejectsDirectoryAndSpecialFiles(uint mode, bool expected)
    {
        var attr = CreateAttributes(mode);
        Assert.Equal(expected, SftpPanel.IsNonUploadableTarget(attr));
    }

    [Fact]
    public void IsNonUploadableTarget_NullIsFalse()
    {
        Assert.False(SftpPanel.IsNonUploadableTarget(null));
    }

    // ------------------------------------------------------------------
    // 3. PortForwards.NormalizeHost, Rule.Key, TargetAddress, SetSavedRules
    // ------------------------------------------------------------------

    [Fact]
    public void PortForwards_NormalizeHost_HandlesBracketsAndNestedBrackets()
    {
        Assert.Equal("::1", PortForwards.NormalizeHost("[::1]"));
        Assert.Equal("::1", PortForwards.NormalizeHost("[ ::1 ]"));
        Assert.Equal("[[::1]]", PortForwards.NormalizeHost("[[::1]]"));
        Assert.NotNull(PortForwards.CheckTargetHost("[[::1]]"));
    }

    [Fact]
    public void PortForwards_KeyAndTargetAddress_NormalizeIpv6()
    {
        var bracketed = new PortForwardRule { LocalPort = 15432, TargetHost = "[::1]", TargetPort = 5432 };
        var bare = new PortForwardRule { LocalPort = 15432, TargetHost = "::1", TargetPort = 5432 };
        Assert.Equal(bare.Key, bracketed.Key);
        Assert.Equal("[::1]:5432", PortForwards.TargetAddress("[::1]", 5432));
        Assert.Equal("[::1]:5432", PortForwards.TargetAddress("::1", 5432));
        Assert.Equal("db:5432", PortForwards.TargetAddress("db", 5432));
    }

    [Fact]
    public void SshPortForwardSet_SetSavedRules_NormalizesTargetHost()
    {
        var set = new SshPortForwardSet([new PortForwardRule { LocalPort = 15432, TargetHost = "[ ::1 ]", TargetPort = 5432 }]);
        var item = Assert.Single(set.Items);
        Assert.Equal("::1", item.Rule.TargetHost);
    }

    // ------------------------------------------------------------------
    // 4. SudoSftp.HomeCommand wraps in /bin/sh -c
    // ------------------------------------------------------------------

    [Fact]
    public void SudoSftp_HomeCommand_WrapsInBinShAndQuotesSpecialChars()
    {
        var cmd = SudoSftp.HomeCommand("user'1", "TAG_1=");
        Assert.StartsWith("/bin/sh -c '", cmd, StringComparison.Ordinal);
        Assert.Contains("getent passwd", cmd, StringComparison.Ordinal);
        Assert.Contains("TAG_1=", cmd, StringComparison.Ordinal);
        Assert.EndsWith("'", cmd, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 5. SshAuth.Build early throw + patch preamble zeroing
    // ------------------------------------------------------------------

    [Fact]
    public void SshAuth_Build_WithNoCredentials_ThrowsInvalidOperationException()
    {
        var host = new HostEntry { Address = "127.0.0.1", Port = 22, Protocol = Protocol.Ssh };
        Assert.Throws<InvalidOperationException>(() => SshAuth.Build(host, "user", ""));
    }

    [Fact]
    public void PatchFile_ZerosSftpServerPreambleInFinally()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? patchPath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "third_party", "SSH.NET", "nubis-sftp-exec.patch");
            if (File.Exists(candidate)) { patchPath = candidate; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(patchPath);
        var text = File.ReadAllText(patchPath!);
        Assert.Contains("CryptographicOperations.ZeroMemory(SftpServerPreamble)", text);
        Assert.Contains("SftpServerPreamble = null;", text);
    }
}
