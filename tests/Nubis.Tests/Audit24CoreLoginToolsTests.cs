using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit24CoreLoginToolsTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit24-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SECURITY.md")) &&
                File.Exists(Path.Combine(dir.FullName, "tools", "build-sshnet.ps1")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static void CreateJunction(string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);
    }

    [Fact]
    public void Profiles_ClaimOwner_And_ClaimLegacy_RefuseJunctionWithoutTouchingFiles()
    {
        var root = MakeTempDir();
        var realLegacy = Path.Combine(root, "real-legacy");
        var realProfile = Path.Combine(root, "real-profile");
        var legacyLink = Path.Combine(root, "legacy-link");
        var profileLink = Path.Combine(root, "profile-link");
        var usersDir = Path.Combine(root, "users");
        Directory.CreateDirectory(realLegacy);
        Directory.CreateDirectory(realProfile);
        Directory.CreateDirectory(usersDir);

        File.WriteAllText(Path.Combine(realLegacy, "hosts.json"), "legacy-hosts", Encoding.UTF8);
        File.WriteAllText(Path.Combine(realLegacy, "vault.json"), "legacy-vault", Encoding.UTF8);
        File.WriteAllText(Path.Combine(realLegacy, "login.json"), "legacy-login", Encoding.UTF8);

        var prevTarget = Path.Combine(root, "real-prev");
        var prevLink = Path.Combine(usersDir, "github_1");
        Directory.CreateDirectory(prevTarget);
        File.WriteAllText(Path.Combine(prevTarget, "hosts.json"), "prev-hosts", Encoding.UTF8);

        try
        {
            CreateJunction(legacyLink, realLegacy);
            CreateJunction(profileLink, realProfile);
            CreateJunction(prevLink, prevTarget);

            var warnings = new List<string>();

            // ClaimLegacy refuses when rootDir is a junction
            Assert.Equal(0, Profiles.ClaimLegacy(legacyLink, realProfile, warnings.Add));
            Assert.True(File.Exists(Path.Combine(realLegacy, "hosts.json")));
            Assert.True(File.Exists(Path.Combine(realLegacy, "vault.json")));
            Assert.True(File.Exists(Path.Combine(realLegacy, "login.json")));
            Assert.False(File.Exists(Path.Combine(realProfile, "hosts.json")));

            // ClaimLegacy refuses when profileDir is a junction
            Assert.Equal(0, Profiles.ClaimLegacy(realLegacy, profileLink, warnings.Add));
            Assert.True(File.Exists(Path.Combine(realLegacy, "hosts.json")));
            Assert.False(File.Exists(Path.Combine(realProfile, "hosts.json")));

            // ClaimOwner refuses when PreviousOwnerKey directory is a junction
            var cfg = new LoginConfig { OwnerKey = "google_99", PreviousOwnerKey = "github_1" };
            var newDir = Path.Combine(usersDir, "google_99");
            Assert.False(Profiles.ClaimOwner(cfg, newDir, realLegacy, usersDir, warnings.Add));
            Assert.True(File.Exists(Path.Combine(prevTarget, "hosts.json")));
            Assert.False(Directory.Exists(newDir));
            Assert.Equal("github_1", cfg.PreviousOwnerKey);
            Assert.Equal(newDir, Profiles.DirForRun(cfg, newDir, usersDir, claimed: false));
            Assert.False(Profiles.HasUserData(prevLink));
        }
        finally
        {
            try { if (Directory.Exists(legacyLink)) Directory.Delete(legacyLink, false); } catch { }
            try { if (Directory.Exists(profileLink)) Directory.Delete(profileLink, false); } catch { }
            try { if (Directory.Exists(prevLink)) Directory.Delete(prevLink, false); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void AppPaths_MigrateFiles_RefusesJunctionWithoutCopyingOrDeleting()
    {
        var root = MakeTempDir();
        var realLegacy = Path.Combine(root, "real-legacy");
        var realTarget = Path.Combine(root, "real-target");
        var legacyLink = Path.Combine(root, "legacy-link");
        var targetLink = Path.Combine(root, "target-link");
        Directory.CreateDirectory(realLegacy);
        Directory.CreateDirectory(realTarget);

        File.WriteAllText(Path.Combine(realLegacy, "hosts.json"), "legacy-hosts", Encoding.UTF8);
        File.WriteAllText(Path.Combine(realLegacy, "vault.json"), "legacy-vault", Encoding.UTF8);
        File.WriteAllText(Path.Combine(realLegacy, "login.json"), "legacy-login", Encoding.UTF8);

        try
        {
            CreateJunction(legacyLink, realLegacy);
            CreateJunction(targetLink, realTarget);

            AppPaths.MigrateFiles(legacyLink, realTarget);
            Assert.True(File.Exists(Path.Combine(realLegacy, "hosts.json")));
            Assert.True(File.Exists(Path.Combine(realLegacy, "vault.json")));
            Assert.True(File.Exists(Path.Combine(realLegacy, "login.json")));
            Assert.Empty(Directory.GetFiles(realTarget));

            AppPaths.MigrateFiles(realLegacy, targetLink);
            Assert.True(File.Exists(Path.Combine(realLegacy, "hosts.json")));
            Assert.True(File.Exists(Path.Combine(realLegacy, "vault.json")));
            Assert.True(File.Exists(Path.Combine(realLegacy, "login.json")));
            Assert.Empty(Directory.GetFiles(realTarget));

            Assert.Empty(AppPaths.FindPlaintextLeftovers(legacyLink));
        }
        finally
        {
            try { if (Directory.Exists(legacyLink)) Directory.Delete(legacyLink, false); } catch { }
            try { if (Directory.Exists(targetLink)) Directory.Delete(targetLink, false); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void SettingsStore_UseProfile_DetectsDanglingSymlinkOrChecksReparsePoint()
    {
        var storagePath = Path.Combine(FindRepoRoot(), "RemoteClient", "Core", "Storage.cs");
        var text = File.ReadAllText(storagePath, Encoding.UTF8);
        Assert.Contains("if (File.Exists(FilePath) || SecureTempFile.HasReparsePoint(FilePath))", text);

        var root = MakeTempDir();
        var missingTarget = Path.Combine(root, "does-not-exist");
        var linkPath = Path.Combine(root, "settings.json");
        var prevDir = AppPaths.DataDir;
        var isJunction = false;
        try
        {
            try
            {
                File.CreateSymbolicLink(linkPath, missingTarget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Directory.CreateDirectory(missingTarget);
                CreateJunction(linkPath, missingTarget);
                Directory.Delete(missingTarget);
                isJunction = true;
            }

            Assert.False(File.Exists(missingTarget));
            Assert.False(Directory.Exists(missingTarget));
            Assert.True(SecureTempFile.HasReparsePoint(linkPath));

            SafeFile.ForgetLoadState(linkPath);
            AppPaths.UseDataDir(root);
            SettingsStore.UseProfile(inheritGlobal: false);
            Assert.True(SafeFile.IsLockedUnread(linkPath));
            Assert.False(SafeFile.EnsureOriginalPreserved(linkPath));
        }
        finally
        {
            SafeFile.ForgetLoadState(linkPath);
            AppPaths.UseDataDir(prevDir);
            SettingsStore.UseProfile(inheritGlobal: false);
            try
            {
                if (isJunction)
                {
                    if (Directory.Exists(linkPath) || SecureTempFile.HasReparsePoint(linkPath)) Directory.Delete(linkPath, false);
                }
                else
                {
                    if (File.Exists(linkPath) || SecureTempFile.HasReparsePoint(linkPath)) File.Delete(linkPath);
                }
            }
            catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void LoginConfig_CanonicalMicrosoftTenant_And_Within_And_Normalize()
    {
        var guid = "12345678-1234-5678-1234-567812345678";
        Assert.Equal("organizations", LoginConfig.CanonicalMicrosoftTenant(null));
        Assert.Equal("organizations", LoginConfig.CanonicalMicrosoftTenant("   "));
        Assert.Equal(guid, LoginConfig.CanonicalMicrosoftTenant($" {{{guid.ToUpperInvariant()}}} "));
        Assert.Equal("contoso.onmicrosoft.com", LoginConfig.CanonicalMicrosoftTenant("  contoso.onmicrosoft.com  "));

        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        var who = new LoginIdentity(LoginProviderKind.Microsoft, "me@contoso.com", "Me", "oid-1");

        // Empty tenant config canonicalizes to "organizations"
        var cfgEmpty = new LoginConfig { Provider = LoginProviderKind.Microsoft, ClientId = "app", Tenant = "   " };
        var stEmpty = LoginState.Create(who, cfgEmpty, orgMember: false, now.AddHours(-1));
        Assert.Equal("organizations", stEmpty.Tenant);
        Assert.True(stEmpty.Within(cfgEmpty, TimeSpan.FromHours(8), now));
        Assert.True(stEmpty.Within(new LoginConfig { Provider = LoginProviderKind.Microsoft, ClientId = "app", Tenant = "ORGANIZATIONS" }, TimeSpan.FromHours(8), now));

        // Braced vs unbraced GUID match
        var cfgBraced = new LoginConfig { Provider = LoginProviderKind.Microsoft, ClientId = "app", Tenant = $"{{{guid.ToUpperInvariant()}}}" };
        var cfgPlain = new LoginConfig { Provider = LoginProviderKind.Microsoft, ClientId = "app", Tenant = guid };
        var stBraced = LoginState.Create(who, cfgBraced, orgMember: false, now.AddHours(-1));
        Assert.Equal(guid, stBraced.Tenant);
        Assert.True(stBraced.Within(cfgPlain, TimeSpan.FromHours(8), now));

        // Legacy stored empty Tenant still returns false (forces re-login)
        var legacy = new LoginState { Provider = LoginProviderKind.Microsoft, ClientId = "app", Account = "me@contoso.com", AccountId = "oid-1", Tenant = "", LastSuccessUtc = now.AddHours(-1) };
        Assert.False(legacy.Within(cfgEmpty, TimeSpan.FromHours(8), now));

        // AppSettings.Normalize for Tenant and Language
        var s = new AppSettings { Language = "  EN  ", Login = new LoginConfig { Tenant = "   " } }.Normalize();
        Assert.Equal("en", s.Language);
        Assert.Equal("organizations", s.Login.Tenant);
        var s2 = new AppSettings { Language = "   ", Login = new LoginConfig { Tenant = "  contoso.onmicrosoft.com  " } }.Normalize();
        Assert.Null(s2.Language);
        Assert.Equal("contoso.onmicrosoft.com", s2.Login.Tenant);
    }

    [Fact]
    public void DeviceFlow_SourceContract_UsesCanonicalTenantAndSafeUnixSecondsCompare()
    {
        var path = Path.Combine(FindRepoRoot(), "RemoteClient", "Login", "DeviceFlow.cs");
        var text = File.ReadAllText(path, Encoding.UTF8);
        Assert.Contains("LoginConfig.CanonicalMicrosoftTenant(_cfg.Tenant)", text);
        Assert.Contains("exp <= DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds()", text);
        Assert.DoesNotContain("DateTimeOffset.FromUnixTimeSeconds(exp)", text);
    }

    [Fact]
    public void Localization_HandlesNullAndWhitespaceLanguageSafely()
    {
        Assert.True(L.IsEnglishLanguage(" EN "));
        Assert.False(L.IsEnglishLanguage("ko"));
        Assert.False(L.IsEnglishLanguage("   "));
        Assert.False(L.IsEnglishLanguage(null));

        Assert.Equal("", L.Translate(null, english: true));
        Assert.Equal("", L.Translate(null, english: false));
        Assert.Equal("", L.F(null, "ignored"));
        Assert.Equal("", L.F("{0}", null!));
        Assert.Equal("", new TrExtension { Text = null! }.ProvideValue(null!));
    }

    [Fact]
    public void Profiles_ExistsIn_ReturnsTrueForReparsePointEntries()
    {
        var root = MakeTempDir();
        var profileForSettings = Path.Combine(root, "profile-settings");
        var profileForData = Path.Combine(root, "profile-data");
        var missingSettingsTarget = Path.Combine(root, "missing-settings");
        var missingHostsTarget = Path.Combine(root, "missing-hosts");
        var settingsLink = Path.Combine(profileForSettings, "settings.json");
        var hostsLink = Path.Combine(profileForData, "hosts.json");
        Directory.CreateDirectory(profileForSettings);
        Directory.CreateDirectory(profileForData);
        try
        {
            Directory.CreateDirectory(missingSettingsTarget);
            CreateJunction(settingsLink, missingSettingsTarget);
            Directory.Delete(missingSettingsTarget);
            Assert.True(SecureTempFile.HasReparsePoint(settingsLink));
            Assert.True(Profiles.ExistsIn(profileForSettings));

            Directory.CreateDirectory(missingHostsTarget);
            CreateJunction(hostsLink, missingHostsTarget);
            Directory.Delete(missingHostsTarget);
            Assert.True(SecureTempFile.HasReparsePoint(hostsLink));
            Assert.True(Profiles.ExistsIn(profileForData));
        }
        finally
        {
            try { if (Directory.Exists(settingsLink) || SecureTempFile.HasReparsePoint(settingsLink)) Directory.Delete(settingsLink, false); } catch { }
            try { if (Directory.Exists(hostsLink) || SecureTempFile.HasReparsePoint(hostsLink)) Directory.Delete(hostsLink, false); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void AppPaths_And_AppStartup_ReparsePointOrderContract()
    {
        var repoRoot = FindRepoRoot();
        var storageText = File.ReadAllText(Path.Combine(repoRoot, "RemoteClient", "Core", "Storage.cs"), Encoding.UTF8);
        Assert.Contains("if (!SecureTempFile.HasReparsePoint(dir)) Directory.CreateDirectory(dir);", storageText);

        var appText = File.ReadAllText(Path.Combine(repoRoot, "RemoteClient", "App.xaml.cs"), Encoding.UTF8);
        var rootCheckIdx = appText.IndexOf("if (SecureTempFile.HasReparsePoint(AppPaths.RootDir))", StringComparison.Ordinal);
        Assert.True(rootCheckIdx >= 0, "OnStartup must check AppPaths.RootDir for reparse points.");
        Assert.True(rootCheckIdx < appText.IndexOf("SingleInstance.TryAcquire(", StringComparison.Ordinal));
        Assert.True(rootCheckIdx < appText.IndexOf("CloudPaths.Apply(", StringComparison.Ordinal));
        Assert.True(rootCheckIdx < appText.IndexOf("LanguageWindow.EnsureChosen(", StringComparison.Ordinal));
        Assert.True(rootCheckIdx < appText.IndexOf("LoginWindow.EnsureAtStartup(", StringComparison.Ordinal));

        var disabledIdx = appText.IndexOf("if (!cfg.Enabled)", StringComparison.Ordinal);
        var chooseIdx = appText.IndexOf("if (Profiles.Choose(cfg, signedIn, Profiles.Exists) is { } key)", StringComparison.Ordinal);
        Assert.True(disabledIdx >= 0 && disabledIdx < chooseIdx, "App.OnStartup must check reparse points when !cfg.Enabled before Profiles.Choose.");
        var disabledBlock = appText.Substring(disabledIdx, chooseIdx - disabledIdx);
        Assert.Contains("SecureTempFile.HasReparsePoint(AppPaths.UsersDir)", disabledBlock);
        Assert.Contains("SecureTempFile.HasReparsePoint(Profiles.Dir(cfg.OwnerKey))", disabledBlock);
        Assert.Contains("SecureTempFile.HasReparsePoint(Profiles.Dir(cfg.PreviousOwnerKey))", disabledBlock);
    }

    [Fact]
    public void PowerShellScripts_HaveUtf8BomAndHardenedContracts()
    {
        var root = FindRepoRoot();

        var vtPath = Path.Combine(root, "tools", "vt-scan.ps1");
        var vtBytes = File.ReadAllBytes(vtPath);
        Assert.True(vtBytes.Length >= 3 && vtBytes[0] == 0xEF && vtBytes[1] == 0xBB && vtBytes[2] == 0xBF, "vt-scan.ps1 must keep UTF-8 BOM");
        var vtText = Encoding.UTF8.GetString(vtBytes, 3, vtBytes.Length - 3);
        Assert.Contains("if ($r.Code -ne 200 -or -not $r.Body.data.id) { throw", vtText);
        Assert.Contains("if (-not $body.data.id) { throw", vtText);

        var sshPath = Path.Combine(root, "tools", "build-sshnet.ps1");
        var sshBytes = File.ReadAllBytes(sshPath);
        Assert.True(sshBytes.Length >= 3 && sshBytes[0] == 0xEF && sshBytes[1] == 0xBB && sshBytes[2] == 0xBF, "build-sshnet.ps1 must keep UTF-8 BOM");
        var sshText = Encoding.UTF8.GetString(sshBytes, 3, sshBytes.Length - 3);
        Assert.Contains("[guid]::NewGuid().ToString('N')", sshText);
        Assert.Contains("ReparsePoint", sshText);
        Assert.DoesNotContain("if (Test-Path $work) { Remove-Item $work -Recurse -Force }", sshText);
    }
}
