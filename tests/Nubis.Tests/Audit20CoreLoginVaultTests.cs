using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit20CoreLoginVaultTests
{
    private sealed record SampleDoc(string Name);

    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit20-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    ClearReadOnly(f);
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { }
    }

    // 1. O1: SafeFile.LoadProtected / ProtectPlainBackup

    [Fact]
    public void LoadProtected_MissingFileWithReadOnlyPlaintextBackup_RestoresEncryptedWritableFile()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            File.WriteAllText(bak, JsonSerializer.Serialize(new SampleDoc("ro-bak")), new UTF8Encoding(false));
            File.SetAttributes(bak, File.GetAttributes(bak) | FileAttributes.ReadOnly);

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.False(failed);
            Assert.True(restored);
            Assert.Equal("ro-bak", loaded.Name);
            Assert.True(File.Exists(path));
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(path)));
            Assert.Equal(FileAttributes.None, File.GetAttributes(path) & FileAttributes.ReadOnly);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(bak)));
            Assert.Equal(FileAttributes.None, File.GetAttributes(bak) & FileAttributes.ReadOnly);

            // Subsequent saves with backup rotation must succeed and rotate the previous encrypted doc into .bak
            SafeFile.WriteProtected(path, JsonSerializer.Serialize(new SampleDoc("updated")));
            Assert.Contains("updated", SafeFile.UnprotectBytes(File.ReadAllBytes(path)));
            Assert.Contains("ro-bak", SafeFile.UnprotectBytes(File.ReadAllBytes(bak)));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void LoadProtected_CorruptFileWithReadOnlyPlaintextBackup_RestoresEncryptedWritableFile()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            File.WriteAllText(path, "{corrupt", new UTF8Encoding(false));
            File.WriteAllText(bak, JsonSerializer.Serialize(new SampleDoc("ro-corrupt-bak")), new UTF8Encoding(false));
            File.SetAttributes(bak, File.GetAttributes(bak) | FileAttributes.ReadOnly);

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.False(failed);
            Assert.True(restored);
            Assert.Equal("ro-corrupt-bak", loaded.Name);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(path)));
            Assert.Equal(FileAttributes.None, File.GetAttributes(path) & FileAttributes.ReadOnly);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(bak)));
            Assert.Equal(FileAttributes.None, File.GetAttributes(bak) & FileAttributes.ReadOnly);

            // Subsequent saves with backup rotation must succeed and rotate the previous encrypted doc into .bak
            SafeFile.WriteProtected(path, JsonSerializer.Serialize(new SampleDoc("updated")));
            Assert.Contains("updated", SafeFile.UnprotectBytes(File.ReadAllBytes(path)));
            Assert.Contains("ro-corrupt-bak", SafeFile.UnprotectBytes(File.ReadAllBytes(bak)));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void LoadProtected_CorruptReadOnlyFileRestoreFails_DoesNotDpapiWrapCorruptBytes()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        const string corruptContent = "{corrupt-unrestored";
        try
        {
            File.WriteAllText(path, corruptContent, new UTF8Encoding(false));
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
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

            var rawPathBytes = File.ReadAllBytes(path);
            Assert.False(SafeFile.IsProtected(rawPathBytes));
            Assert.Equal(corruptContent, Encoding.UTF8.GetString(rawPathBytes));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void ProtectPlainBackup_InvalidUtf8Backup_LeavesBackupUntouched()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        var invalidUtf8 = new byte[] { 0xFF, 0xFE, 0x00, 0x80 };
        try
        {
            File.WriteAllBytes(bak, invalidUtf8);
            SafeFile.ProtectPlainBackup(path, s => JsonSerializer.Deserialize<SampleDoc>(s));
            Assert.Equal(invalidUtf8, File.ReadAllBytes(bak));
            Assert.False(SafeFile.IsProtected(File.ReadAllBytes(bak)));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ProtectPlainBackup_UnparseableOrNullRootBackup_LeavesBackupUntouched()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            var badJson = Encoding.UTF8.GetBytes("{not-json");
            File.WriteAllBytes(bak, badJson);
            SafeFile.ProtectPlainBackup(path, s => JsonSerializer.Deserialize<SampleDoc>(s));
            Assert.Equal(badJson, File.ReadAllBytes(bak));

            var nullJson = Encoding.UTF8.GetBytes("null");
            File.WriteAllBytes(bak, nullJson);
            SafeFile.ProtectPlainBackup(path, s => JsonSerializer.Deserialize<SampleDoc>(s));
            Assert.Equal(nullJson, File.ReadAllBytes(bak));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ProtectPlainBackup_ValidUtf8ParseableBackup_EncryptsAndPreservesContent()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        var json = JsonSerializer.Serialize(new SampleDoc("valid-bak"));
        try
        {
            File.WriteAllText(bak, json, new UTF8Encoding(false));
            SafeFile.ProtectPlainBackup(path, s => JsonSerializer.Deserialize<SampleDoc>(s));

            var protectedBytes = File.ReadAllBytes(bak);
            Assert.True(SafeFile.IsProtected(protectedBytes));
            Assert.Equal(json, SafeFile.UnprotectBytes(protectedBytes));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Theory]
    [InlineData("{corrupt")]
    [InlineData("")]
    [InlineData("null")]
    public void ProtectPlainBackup_Parameterless_InvalidOrNullJson_LeavesBackupUntouched(string content)
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        var rawBytes = Encoding.UTF8.GetBytes(content);
        try
        {
            File.WriteAllBytes(bak, rawBytes);
            SafeFile.ProtectPlainBackup(path);

            Assert.Equal(rawBytes, File.ReadAllBytes(bak));
            Assert.False(SafeFile.IsProtected(File.ReadAllBytes(bak)));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ProtectPlainBackup_Parameterless_ValidJson_EncryptsAndPreservesContent()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        var json = JsonSerializer.Serialize(new SampleDoc("valid-paramless"));
        try
        {
            File.WriteAllText(bak, json, new UTF8Encoding(false));
            SafeFile.ProtectPlainBackup(path);

            var protectedBytes = File.ReadAllBytes(bak);
            Assert.True(SafeFile.IsProtected(protectedBytes));
            Assert.Equal(json, SafeFile.UnprotectBytes(protectedBytes));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // 2. O2: Microsoft consumer GUID formats, org GUID normalization, whitespace AllowedAccounts

    [Theory]
    [InlineData("9188040d-6c67-4c5b-b112-36a304b66dad")]
    [InlineData("9188040D-6C67-4C5B-B112-36A304B66DAD")]
    [InlineData("{9188040d-6c67-4c5b-b112-36a304b66dad}")]
    [InlineData("(9188040d-6c67-4c5b-b112-36a304b66dad)")]
    [InlineData("9188040d6c674c5bb11236a304b66dad")]
    public void MicrosoftConsumerGuid_AllFormatsBlocked(string tenant)
    {
        Assert.True(LoginConfig.IsMicrosoftMultiTenant(tenant));
        Assert.False(DeviceFlow.MicrosoftDomainVerified(tenant));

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
    }

    [Theory]
    [InlineData("consumers")]
    [InlineData("common")]
    [InlineData("organizations")]
    [InlineData("invalid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void MicrosoftDomainVerified_NonGuidEmptyOrReservedAlias_ReturnsFalse(string tid)
    {
        Assert.False(DeviceFlow.MicrosoftDomainVerified(tid));
    }

    [Theory]
    [InlineData("{11111111-2222-3333-4444-555555555555}", "11111111-2222-3333-4444-555555555555")]
    [InlineData("11111111222233334444555555555555", "11111111-2222-3333-4444-555555555555")]
    [InlineData("11111111-2222-3333-4444-555555555555", "11111111-2222-3333-4444-555555555555")]
    public void MicrosoftOrgGuid_AcceptedAndNormalizedToD(string inputTenant, string expectedNormalized)
    {
        Assert.False(LoginConfig.IsMicrosoftMultiTenant(inputTenant));
        Assert.True(DeviceFlow.MicrosoftDomainVerified(inputTenant));

        var cfg = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "client-id",
            Tenant = inputTenant,
            AllowedAccounts = new List<string> { "@example.com" },
        };
        Assert.Null(cfg.Validate());

        var flow = new DeviceFlow(cfg);
        var prop = typeof(DeviceFlow).GetProperty("Tenant", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(prop);
        Assert.Equal(expectedNormalized, (string)prop!.GetValue(flow)!);
    }

    [Fact]
    public void AllowedAccounts_WhitespaceOnly_RejectedByValidateAndStrippedByNormalize()
    {
        var ms = new LoginConfig
        {
            Provider = LoginProviderKind.Microsoft,
            ClientId = "client-id",
            Tenant = "organizations",
            AllowedAccounts = new List<string> { "", "   ", "\t" },
        };
        Assert.NotNull(ms.Validate());

        var gh = new LoginConfig
        {
            Provider = LoginProviderKind.GitHub,
            ClientId = "client-id",
            AllowedAccounts = new List<string> { "  " },
        };
        Assert.NotNull(gh.Validate());

        var settings = new AppSettings
        {
            Login = new LoginConfig
            {
                AllowedAccounts = new List<string> { null!, "", "   ", "alice@example.com", "\t" },
            },
        };
        settings.Normalize();
        Assert.Equal(new[] { "alice@example.com" }, settings.Login.AllowedAccounts);
    }

    // 3. Cross-worker contract: SecureTempFile.HasReparsePoint is internal static
    [Fact]
    public void SecureTempFile_HasReparsePoint_IsAccessibleInternally()
    {
        var dir = MakeTempDir();
        try
        {
            Assert.False(SecureTempFile.HasReparsePoint(dir));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // Note on O3 (VaultEntryDialog.xaml.cs):
    // OnImportKey and OnOk empty-key guards live inside a WPF Window requiring STA/XAML initialization,
    // so they are verified by code review and build rather than headless xUnit tests.
}
