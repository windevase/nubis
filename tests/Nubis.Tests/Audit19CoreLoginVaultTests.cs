using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit19CoreLoginVaultTests
{
    private sealed record SampleDoc(string Name);

    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit19-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void TryDeleteJunction(string junction)
    {
        try
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction, recursive: false);
        }
        catch { }
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new IOException($"mklink /J failed ({proc.ExitCode}): {stdout} {stderr}");
    }

    // 1. SecureTempFile: junction ancestor detection on Create & CleanupStale, double-dispose safety

    [Fact]
    public void SecureTempFile_Create_UnderJunctionAncestor_ThrowsIOExceptionWithoutCreatingSubdirOrFile()
    {
        var baseDir = MakeTempDir();
        var target = Path.Combine(baseDir, "target");
        var junction = Path.Combine(baseDir, "junction");
        var nested = Path.Combine(junction, "sub", "deep");
        try
        {
            Directory.CreateDirectory(target);
            CreateJunction(junction, target);

            Assert.Throws<IOException>(() => SecureTempFile.Create(nested, "secret-content"));
            Assert.Empty(Directory.GetDirectories(target));
            Assert.Empty(Directory.GetFiles(target));
        }
        finally
        {
            TryDeleteJunction(junction);
            TryDelete(baseDir);
        }
    }

    [Fact]
    public void SecureTempFile_CleanupStale_UnderJunctionAncestor_ReturnsZeroAndKeepsTargetFiles()
    {
        var baseDir = MakeTempDir();
        var target = Path.Combine(baseDir, "target");
        var targetSub = Path.Combine(target, "k8s-run");
        var junction = Path.Combine(baseDir, "junction");
        var nested = Path.Combine(junction, "k8s-run");
        var targetFile = Path.Combine(targetSub, "keep.yaml");
        try
        {
            Directory.CreateDirectory(targetSub);
            File.WriteAllText(targetFile, "keep");
            CreateJunction(junction, target);

            Assert.Equal(0, SecureTempFile.CleanupStale(nested));
            Assert.True(File.Exists(targetFile));
        }
        finally
        {
            TryDeleteJunction(junction);
            TryDelete(baseDir);
        }
    }

    [Fact]
    public void SecureTempFile_DoubleDispose_DoesNotThrowAndDeletesFile()
    {
        var dir = MakeTempDir();
        try
        {
            var temp = SecureTempFile.Create(dir, "apiVersion: v1\n");
            var path = temp.Path;
            Assert.True(File.Exists(path));

            temp.Dispose();
            Assert.False(File.Exists(path));

            temp.Dispose();
            Assert.False(File.Exists(path));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // 2. Storage.LoadProtected: plaintext backup handling & requireProtected

    [Fact]
    public void LoadProtected_MissingFileWithPlaintextBackup_RestoresAndEncryptsBothFiles()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            File.WriteAllText(bak, JsonSerializer.Serialize(new SampleDoc("from-bak")), new UTF8Encoding(false));

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.False(failed);
            Assert.True(restored);
            Assert.Equal("from-bak", loaded.Name);
            Assert.True(File.Exists(path));
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(path)));
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(bak)));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void LoadProtected_CorruptFileWithPlaintextBackup_RestoresAndEncryptsBothFiles()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            File.WriteAllText(path, "{corrupt", new UTF8Encoding(false));
            File.WriteAllText(bak, JsonSerializer.Serialize(new SampleDoc("bak-ok")), new UTF8Encoding(false));

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.False(failed);
            Assert.True(restored);
            Assert.Equal("bak-ok", loaded.Name);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(path)));
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(bak)));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void LoadProtected_ProtectedFileWithLeftoverPlaintextBackup_EncryptsBackup()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            SafeFile.WriteProtected(path, JsonSerializer.Serialize(new SampleDoc("current")), keepBackup: false);
            File.WriteAllText(bak, JsonSerializer.Serialize(new SampleDoc("old-plain")), new UTF8Encoding(false));

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.False(failed);
            Assert.False(restored);
            Assert.Equal("current", loaded.Name);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(bak)));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void LoadProtected_RequireProtected_RejectsPlaintextBackupForMissingAndCorruptFile()
    {
        var dir = MakeTempDir();
        var missingPath = Path.Combine(dir, "missing.json");
        var corruptPath = Path.Combine(dir, "corrupt.json");
        try
        {
            File.WriteAllText(SafeFile.BackupPath(missingPath), JsonSerializer.Serialize(new SampleDoc("plain")), new UTF8Encoding(false));
            var r1 = SafeFile.LoadProtected(
                missingPath,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed1,
                out var restored1,
                restoreBackup: true,
                requireProtected: true);
            Assert.True(failed1);
            Assert.False(restored1);
            Assert.Equal("fallback", r1.Name);

            File.WriteAllText(corruptPath, "{corrupt", new UTF8Encoding(false));
            File.WriteAllText(SafeFile.BackupPath(corruptPath), JsonSerializer.Serialize(new SampleDoc("plain")), new UTF8Encoding(false));
            var r2 = SafeFile.LoadProtected(
                corruptPath,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed2,
                out var restored2,
                restoreBackup: true,
                requireProtected: true);
            Assert.True(failed2);
            Assert.False(restored2);
            Assert.Equal("fallback", r2.Name);
        }
        finally
        {
            SafeFile.ForgetLoadState(missingPath);
            SafeFile.ForgetLoadState(corruptPath);
            TryDelete(dir);
        }
    }

    // 3. HostEntry.Normalize normalizes PortForwardRule.TargetHost

    [Fact]
    public void HostEntry_Normalize_NormalizesPortForwardTargetHost()
    {
        var host = new HostEntry
        {
            PortForwards = new List<PortForwardRule>
            {
                new() { LocalPort = 8080, TargetHost = " [ ::1 ] ", TargetPort = 80 },
                new() { LocalPort = 8081, TargetHost = null!, TargetPort = 81 },
            },
        };

        host.Normalize();

        Assert.Equal(PortForwards.NormalizeHost(" [ ::1 ] "), host.PortForwards[0].TargetHost);
        Assert.Equal(PortForwards.DefaultTargetHost, host.PortForwards[1].TargetHost);
    }

    // 4. LoginConfig & DeviceFlow hardening

    [Theory]
    [InlineData("")]
    [InlineData("organizations")]
    [InlineData("common")]
    [InlineData("consumers")]
    [InlineData(DeviceFlow.MicrosoftConsumerTenant)]
    public void LoginConfig_MicrosoftMultiTenant_BlocksDomainRuleInIsAllowedAndValidateAndStillAllowed(string tenant)
    {
        var cfg = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "client-id",
            Tenant = tenant,
            AllowedAccounts = new List<string> { "@example.com" },
        };

        var who = new LoginIdentity(LoginProviderKind.Microsoft, "alice@example.com", "Alice", "oid-1", DomainVerified: true);
        Assert.False(cfg.IsAllowed(who, orgMember: false));
        Assert.NotNull(cfg.Validate());

        var state = LoginState.Create(who, cfg, orgMember: false, DateTime.UtcNow);
        Assert.False(state.StillAllowed(cfg));
    }

    [Theory]
    [InlineData("@")]
    [InlineData("@a.")]
    [InlineData("@localhost")]
    [InlineData("@.example.com")]
    [InlineData("@a..com")]
    public void LoginConfig_InvalidDomainRule_RejectedByIsAllowedAndValidate(string rule)
    {
        var cfg = new LoginConfig
        {
            Provider = LoginProviderKind.Google,
            ClientId = "client-id",
            ClientSecret = "secret",
            AllowedAccounts = new List<string> { rule },
        };

        var who = new LoginIdentity(LoginProviderKind.Google, "alice@example.com", "Alice", "sub-1", DomainVerified: true);
        Assert.False(cfg.IsAllowed(who, orgMember: false));
        Assert.NotNull(cfg.Validate());
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void LoginConfig_InvalidTenantAndGitHubOrg_RejectedByValidate(string bad)
    {
        var ms = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "client-id",
            Tenant = bad,
            AllowedAccounts = new List<string> { "alice@example.com" },
        };
        Assert.NotNull(ms.Validate());

        var gh = new LoginConfig
        {
            Provider = LoginProviderKind.GitHub,
            ClientId = "client-id",
            GitHubOrg = bad,
        };
        Assert.NotNull(gh.Validate());
    }

    [Fact]
    public async Task DeviceFlow_ParseOrgMembershipResponseAsync_ThrowsHttpRequestExceptionOn503AndInvalidJson()
    {
        using var errRes = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            DeviceFlow.ParseOrgMembershipResponseAsync(errRes, CancellationToken.None));

        using var badJsonRes = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not-json", Encoding.UTF8, "application/json"),
        };
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            DeviceFlow.ParseOrgMembershipResponseAsync(badJsonRes, CancellationToken.None));
    }

    // 6. VaultStore.ReadPublicKey encrypted PKCS#8 empty passphrase

    [Fact]
    public void VaultStore_ReadPublicKey_EncryptedPkcs8WithEmptyPassphrase_ThrowsSshPassPhraseNullOrEmptyException()
    {
        Assert.Throws<SshPassPhraseNullOrEmptyException>(() => VaultStore.ReadPublicKey(TestKeys.RsaEncrypted, ""));
        Assert.Throws<SshPassPhraseNullOrEmptyException>(() => VaultStore.ReadPublicKey(TestKeys.RsaEncrypted, null));
    }
}
