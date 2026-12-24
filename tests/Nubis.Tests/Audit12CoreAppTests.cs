using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit12CoreAppTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // 1. App.RestoreInitialCloudEnv

    [Fact]
    public void CloudEnvKeys_ContainsExpectedProviderVariables()
    {
        Assert.Contains("AWS_CONFIG_FILE", App.CloudEnvKeys);
        Assert.Contains("AWS_SHARED_CREDENTIALS_FILE", App.CloudEnvKeys);
        Assert.Contains("GOOGLE_APPLICATION_CREDENTIALS", App.CloudEnvKeys);
        Assert.Contains("AZURE_CONFIG_DIR", App.CloudEnvKeys);
        Assert.Contains("OCI_CLI_CONFIG_FILE", App.CloudEnvKeys);
    }

    [Fact]
    public void RestoreInitialCloudEnv_RestoresValuesAndRemovesOriginallyUnsetKeys()
    {
        var env = new Dictionary<string, string?>
        {
            ["AWS_CONFIG_FILE"] = @"C:\profile-b\aws\config",
            ["GOOGLE_APPLICATION_CREDENTIALS"] = @"C:\profile-b\gcp.json",
            ["AZURE_CONFIG_DIR"] = @"C:\profile-b\.azure",
            ["OCI_CLI_CONFIG_FILE"] = @"C:\profile-b\oci\config",
            ["UNRELATED_VAR"] = "keep-me",
        };
        var initial = new Dictionary<string, string?>
        {
            ["AWS_CONFIG_FILE"] = @"C:\orig\aws\config",
            ["AWS_SHARED_CREDENTIALS_FILE"] = null,
            ["GOOGLE_APPLICATION_CREDENTIALS"] = null,
            ["AZURE_CONFIG_DIR"] = @"C:\orig\.azure",
            ["OCI_CLI_CONFIG_FILE"] = null,
        };

        App.RestoreInitialCloudEnv(env, initial);

        Assert.Equal(@"C:\orig\aws\config", env["AWS_CONFIG_FILE"]);
        Assert.Equal(@"C:\orig\.azure", env["AZURE_CONFIG_DIR"]);
        Assert.False(env.ContainsKey("AWS_SHARED_CREDENTIALS_FILE"));
        Assert.False(env.ContainsKey("GOOGLE_APPLICATION_CREDENTIALS"));
        Assert.False(env.ContainsKey("OCI_CLI_CONFIG_FILE"));
        Assert.Equal("keep-me", env["UNRELATED_VAR"]);
    }

    [Fact]
    public void RestoreInitialCloudEnv_NullInitial_IsNoOp()
    {
        var env = new Dictionary<string, string?>
        {
            ["AWS_CONFIG_FILE"] = @"C:\keep\config",
        };

        App.RestoreInitialCloudEnv(env, null);

        Assert.Equal(@"C:\keep\config", env["AWS_CONFIG_FILE"]);
    }

    // 2. App.ShouldAcceptForwardedArgs

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    public void ShouldAcceptForwardedArgs_HandlesStartupAndFailureStates(
        bool startupDone, bool startupFailed, bool hasVisibleWindow, bool expected)
    {
        Assert.Equal(expected, App.ShouldAcceptForwardedArgs(startupDone, startupFailed, hasVisibleWindow));
    }

    // 3. AppSettings.Normalize & SettingsStore

    [Fact]
    public void AppSettings_Normalize_CoalescesNullPropertiesAndRemovesNullItems()
    {
        const string json = """
        {
          "TerminalTheme": null,
          "FontFamily": null,
          "SftpEditor": null,
          "KubectlPath": null,
          "Login": null,
          "CloudPaths": null,
          "CollapsedGroups": ["grp1", null, "grp2"],
          "ExpandedCloudGroups": [null, "cloud1"]
        }
        """;

        var s = JsonSerializer.Deserialize<AppSettings>(json)!.Normalize();

        Assert.Equal(TerminalThemes.DefaultId, s.TerminalTheme);
        Assert.Equal("Cascadia Mono", s.FontFamily);
        Assert.Equal("", s.SftpEditor);
        Assert.Equal("", s.KubectlPath);
        Assert.NotNull(s.Login);
        Assert.Equal("", s.Login.ClientId);
        Assert.Equal("organizations", s.Login.Tenant);
        Assert.NotNull(s.Login.AllowedAccounts);
        Assert.Empty(s.Login.AllowedAccounts);
        Assert.Equal("", s.Login.GitHubOrg);
        Assert.Equal("", s.Login.OwnerKey);
        Assert.Equal("", s.Login.PreviousOwnerKey);
        Assert.NotNull(s.CloudPaths);
        Assert.Empty(s.CloudPaths);
        Assert.Equal(new[] { "grp1", "grp2" }, s.CollapsedGroups);
        Assert.Equal(new[] { "cloud1" }, s.ExpandedCloudGroups);
    }

    [Fact]
    public void AppSettings_Normalize_CoalescesNullLoginFieldsAndCloudPathNullValues()
    {
        const string json = """
        {
          "Login": {
            "ClientId": null,
            "Tenant": null,
            "AllowedAccounts": ["alice@example.com", null, "bob@example.com"],
            "GitHubOrg": null,
            "OwnerKey": null,
            "PreviousOwnerKey": null
          },
          "CloudPaths": {
            "Aws": "C:\\aws\\config",
            "Gcp": null
          },
          "CollapsedGroups": null,
          "ExpandedCloudGroups": null
        }
        """;

        var s = JsonSerializer.Deserialize<AppSettings>(json)!.Normalize();

        Assert.Equal("", s.Login.ClientId);
        Assert.Equal("organizations", s.Login.Tenant);
        Assert.Equal(new[] { "alice@example.com", "bob@example.com" }, s.Login.AllowedAccounts);
        Assert.Equal("", s.Login.GitHubOrg);
        Assert.Equal("", s.Login.OwnerKey);
        Assert.Equal("", s.Login.PreviousOwnerKey);
        Assert.Single(s.CloudPaths);
        Assert.Equal(@"C:\aws\config", s.CloudPaths["Aws"]);
        Assert.NotNull(s.CollapsedGroups);
        Assert.Empty(s.CollapsedGroups);
        Assert.NotNull(s.ExpandedCloudGroups);
        Assert.Empty(s.ExpandedCloudGroups);
    }

    [Fact]
    public void SettingsStore_Load_LiteralNullRoot_SetsFailedTrue()
    {
        var dir = MakeTempDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "null", new UTF8Encoding(false));

            var loaded = SettingsStore.Load(path, out var failed);

            Assert.True(failed);
            Assert.NotNull(loaded);
            Assert.Equal(TerminalThemes.DefaultId, loaded.TerminalTheme);
            Assert.NotNull(loaded.Login);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_Load_NormalizesNullFieldsWithoutFailing()
    {
        var dir = MakeTempDir();
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """{"TerminalTheme":null,"Login":null,"CollapsedGroups":[null,"a"]}""", new UTF8Encoding(false));

            var loaded = SettingsStore.Load(path, out var failed);

            Assert.False(failed);
            Assert.Equal(TerminalThemes.DefaultId, loaded.TerminalTheme);
            Assert.NotNull(loaded.Login);
            Assert.Equal(new[] { "a" }, loaded.CollapsedGroups);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_RecoverOwner_HandlesValidAndNullOwnerFields()
    {
        var dir = MakeTempDir();
        try
        {
            var bak = Path.Combine(dir, "settings.json.bak");
            File.WriteAllText(bak, """{"Login":{"OwnerKey":"owner-1","PreviousOwnerKey":"prev-1"}}""", new UTF8Encoding(false));

            var target = new AppSettings();
            SettingsStore.RecoverOwner(target, bak);

            Assert.Equal("owner-1", target.Login.OwnerKey);
            Assert.Equal("prev-1", target.Login.PreviousOwnerKey);

            File.WriteAllText(bak, """{"Login":{"OwnerKey":null,"PreviousOwnerKey":null}}""", new UTF8Encoding(false));
            var target2 = new AppSettings();
            SettingsStore.RecoverOwner(target2, bak);

            Assert.Equal("", target2.Login.OwnerKey);
            Assert.Equal("", target2.Login.PreviousOwnerKey);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // 4. BulkEdit clears SshBannerOs on port change

    [Fact]
    public void BulkEdit_PortChange_ClearsOsDistroAndSshBannerOs()
    {
        var h = new HostEntry
        {
            Label = "srv",
            Address = "10.0.0.1",
            Protocol = Protocol.Ssh,
            Port = 22,
            OsDistro = "ubuntu",
            SshBannerOs = "Ubuntu",
        };

        var changed = new BulkEdit { Port = 2222 }.Apply(new[] { h });

        Assert.Equal(1, changed);
        Assert.Equal(2222, h.Port);
        Assert.Null(h.OsDistro);
        Assert.Null(h.SshBannerOs);
    }

    [Fact]
    public void BulkEdit_SamePort_PreservesOsDistroAndSshBannerOs()
    {
        var h = new HostEntry
        {
            Label = "srv",
            Address = "10.0.0.1",
            Protocol = Protocol.Ssh,
            Port = 22,
            OsDistro = "ubuntu",
            SshBannerOs = "Ubuntu",
        };

        var changed = new BulkEdit { Port = 22 }.Apply(new[] { h });

        Assert.Equal(0, changed);
        Assert.Equal(22, h.Port);
        Assert.Equal("ubuntu", h.OsDistro);
        Assert.Equal("Ubuntu", h.SshBannerOs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void BulkEdit_InvalidPort_PreservesPortAndOsFields(int badPort)
    {
        var h = new HostEntry
        {
            Label = "srv",
            Address = "10.0.0.1",
            Protocol = Protocol.Ssh,
            Port = 22,
            OsDistro = "ubuntu",
            SshBannerOs = "Ubuntu",
        };

        var changed = new BulkEdit { Port = badPort }.Apply(new[] { h });

        Assert.Equal(0, changed);
        Assert.Equal(22, h.Port);
        Assert.Equal("ubuntu", h.OsDistro);
        Assert.Equal("Ubuntu", h.SshBannerOs);
    }
}
