using System;
using System.Diagnostics;
using System.IO;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit18CoreLoginTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit18-" + Guid.NewGuid().ToString("N"));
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

    // 1. AUD18-CORE-01: HostEntry.WithDefaults must not leak CloudProfile.ProtectedDefaultPassword

    [Fact]
    public void WithDefaults_ProfileVaultWithoutPassword_DoesNotInjectProfileDefaultPassword()
    {
        var prevDir = AppPaths.DataDir;
        var prevDefaultSsh = SettingsStore.Current.DefaultSshVaultId;
        var dir = MakeTempDir();
        try
        {
            AppPaths.UseDataDir(dir);
            VaultStore.ResetForTests();

            var keyOnlyVault = new VaultEntry { Name = "KeyOnly", Username = "vault-user" };
            VaultStore.Upsert(keyOnlyVault);
            var emptyUserKeyOnlyVault = new VaultEntry { Name = "EmptyUserKeyOnly", Username = "" };
            VaultStore.Upsert(emptyUserKeyOnlyVault);

            var profile = new CloudProfile
            {
                Name = "P",
                DefaultUsername = "profile-user",
                ProtectedDefaultPassword = Secret.Protect("profile-secret"),
                SshVaultId = keyOnlyVault.Id,
            };

            var host = new HostEntry { Protocol = Protocol.Ssh, Address = "10.0.0.1" };
            var resolved = host.WithDefaults(profile);

            Assert.Equal("vault-user", resolved.Username);
            Assert.True(string.IsNullOrEmpty(resolved.ProtectedPassword));

            var profileEmptyUserVault = new CloudProfile
            {
                Name = "P2",
                DefaultUsername = "profile-user",
                ProtectedDefaultPassword = Secret.Protect("profile-secret"),
                SshVaultId = emptyUserKeyOnlyVault.Id,
            };

            var resolvedEmptyUser = host.WithDefaults(profileEmptyUserVault);
            Assert.Equal("profile-user", resolvedEmptyUser.Username);
            Assert.True(string.IsNullOrEmpty(resolvedEmptyUser.ProtectedPassword));
        }
        finally
        {
            SettingsStore.Current.DefaultSshVaultId = prevDefaultSsh;
            SafeFile.ForgetLoadState(VaultStore.FilePath);
            VaultStore.ResetForTests();
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    [Fact]
    public void WithDefaults_CloudHostWithKeyPathAndNoPassword_DoesNotInjectProfileDefaultPassword()
    {
        var profile = new CloudProfile
        {
            Name = "Cloud",
            DefaultUsername = "cloud-user",
            ProtectedDefaultPassword = Secret.Protect("cloud-secret"),
        };

        var host = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.2",
            Username = "ec2-user",
            KeyPath = @"C:\keys\id_ed25519",
            CloudProfileId = profile.Id,
        };

        var resolved = host.WithDefaults(profile);
        Assert.Equal("ec2-user", resolved.Username);
        Assert.True(string.IsNullOrEmpty(resolved.ProtectedPassword));
    }

    [Fact]
    public void WithDefaults_WhitespaceUsername_MatchesEffectiveUsername()
    {
        var profile = new CloudProfile
        {
            Name = "Cloud",
            DefaultUsername = "profile-user",
            ProtectedDefaultPassword = Secret.Protect("profile-secret"),
        };

        var host = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.3",
            Username = "   ",
            CloudProfileId = profile.Id,
        };

        var expectedUser = host.EffectiveUsername(profile);
        var resolved = host.WithDefaults(profile);

        Assert.Equal("profile-user", expectedUser);
        Assert.Equal(expectedUser, resolved.Username);
        Assert.Equal(profile.ProtectedDefaultPassword, resolved.ProtectedPassword);
    }

    // 2. AUD18-LOGIN-01: Profiles.Key truncation/collision & IsValidKey hardening

    [Fact]
    public void Profiles_Key_Over80CharsWithDotAtIndex79_ProducesDistinctValidKeysAndDirs()
    {
        var prefix79 = new string('a', 79) + ".";
        var id1 = prefix79 + "suffix-one";
        var id2 = prefix79 + "suffix-two";

        var key1 = Profiles.Key(LoginProviderKind.GitHub, id1, "");
        var key2 = Profiles.Key(LoginProviderKind.GitHub, id2, "");

        Assert.NotEqual(key1, key2);
        Assert.False(key1.EndsWith('.'));
        Assert.False(key2.EndsWith('.'));
        Assert.True(Profiles.IsValidKey(key1));
        Assert.True(Profiles.IsValidKey(key2));
        Assert.NotEqual(Profiles.Dir(key1), Profiles.Dir(key2));
    }

    [Fact]
    public void Profiles_Key_ShortKeys_RemainBackwardCompatible()
    {
        Assert.Equal("github_12345", Profiles.Key(LoginProviderKind.GitHub, "12345", "octocat"));
        Assert.Equal("microsoft_user@example.com", Profiles.Key(LoginProviderKind.Microsoft, "", "User@Example.com"));
    }

    [Theory]
    [InlineData("github_1.")]
    [InlineData("NUL")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("AUX")]
    [InlineData("PRN")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    [InlineData("COM\u00B9")]
    [InlineData("LPT\u00B3")]
    public void Profiles_IsValidKey_RejectsTrailingDotAndReservedDeviceNames(string key)
    {
        Assert.False(Profiles.IsValidKey(key));
    }

    [Fact]
    public void Profiles_Choose_InvalidOwnerKeyWithValidPrevious_RecoversCleanly()
    {
        var cfg = new LoginConfig
        {
            OwnerKey = "NUL",
            PreviousOwnerKey = "github_1",
        };

        var chosen = Profiles.Choose(cfg, null, k => k == "github_1");
        Assert.Equal("github_1", chosen);
    }

    // 3. AUD18-CORE-02: SecureTempFile rejects NTFS junctions / reparse points

    [Fact]
    public void SecureTempFile_Create_OnJunction_ThrowsIOExceptionWithoutWritingToTarget()
    {
        var baseDir = MakeTempDir();
        var target = Path.Combine(baseDir, "target");
        var junction = Path.Combine(baseDir, "junction");
        try
        {
            Directory.CreateDirectory(target);
            CreateJunction(junction, target);

            Assert.Throws<IOException>(() => SecureTempFile.Create(junction, "secret-content"));
            Assert.Empty(Directory.GetFiles(target));
        }
        finally
        {
            TryDeleteJunction(junction);
            TryDelete(baseDir);
        }
    }

    [Fact]
    public void SecureTempFile_CleanupStale_And_CleanupAllStale_SkipJunctionsAndKeepTargetFiles()
    {
        var baseDir = MakeTempDir();
        var target = Path.Combine(baseDir, "target");
        var targetK8s = Path.Combine(target, SecureTempFile.K8sDirName);
        var rootDir = Path.Combine(baseDir, "root");
        var usersDir = Path.Combine(rootDir, "users");
        var junctionDir = Path.Combine(baseDir, "junction-k8s");
        var profileJunction = Path.Combine(usersDir, "github_1");
        var targetFile = Path.Combine(target, "keep.yaml");
        var targetK8sFile = Path.Combine(targetK8s, "keep-k8s.yaml");
        try
        {
            Directory.CreateDirectory(targetK8s);
            Directory.CreateDirectory(usersDir);
            File.WriteAllText(targetFile, "keep");
            File.WriteAllText(targetK8sFile, "keep-k8s");

            CreateJunction(junctionDir, target);
            CreateJunction(profileJunction, target);

            Assert.Equal(0, SecureTempFile.CleanupStale(junctionDir));
            Assert.True(File.Exists(targetFile));

            Assert.Equal(0, SecureTempFile.CleanupAllStale(rootDir, usersDir));
            Assert.True(File.Exists(targetK8sFile));
        }
        finally
        {
            TryDeleteJunction(junctionDir);
            TryDeleteJunction(profileJunction);
            TryDelete(baseDir);
        }
    }
}
