using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit25CoreLoginDocsTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit25-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "THIRD-PARTY-NOTICES.md")) &&
                File.Exists(Path.Combine(dir.FullName, "RemoteClient", "Nubis.csproj")))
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

    private static void DeleteJunctionIfExists(string link)
    {
        if (!Directory.Exists(link) && !SecureTempFile.HasReparsePoint(link)) return;
        try { Directory.Delete(link, recursive: false); } catch { }
    }

    [Fact]
    public void SingleInstance_Id_IsolatesByUserSidAndNormalizesPath()
    {
        var idA = SingleInstance.Id(@"C:\Data\Nubis", "S-1-5-21-1000-1000-1000-1001");
        var idB = SingleInstance.Id(@"C:\Data\Nubis", "S-1-5-21-1000-1000-1000-1002");
        var idANorm = SingleInstance.Id(@"c:\data\nubis\", "  s-1-5-21-1000-1000-1000-1001  ");
        var idOtherPath = SingleInstance.Id(@"C:\Data\Nubis-other", "S-1-5-21-1000-1000-1000-1001");

        Assert.Matches("^Nubis-[0-9A-F]{24}$", idA);
        Assert.Equal(idA, idANorm);
        Assert.NotEqual(idA, idB);
        Assert.NotEqual(idA, idOtherPath);

        // Single-argument overload stays deterministic and matches normalized path
        Assert.Equal(SingleInstance.Id(@"C:\Data\Nubis"), SingleInstance.Id(@"c:\data\nubis\"));
    }

    [Fact]
    public void SafeFile_Recover_WithReparsePointBackup_MarksPrimaryLockedUnread()
    {
        var root = MakeTempDir();
        var path = Path.Combine(root, "hosts.json");
        var bak = SafeFile.BackupPath(path);
        var target = Path.Combine(root, "bak-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep", Encoding.UTF8);

        try
        {
            File.WriteAllText(path, "{not-valid-json", Encoding.UTF8);
            CreateJunction(bak, target);

            SafeFile.ForgetLoadState(path);
            var loaded = SafeFile.Load(path, s => s.StartsWith("{valid", StringComparison.Ordinal) ? s : null, () => "fallback", out var failed);
            Assert.True(failed);
            Assert.Equal("fallback", loaded);
            Assert.True(SafeFile.IsLockedUnread(path));
            Assert.False(SafeFile.EnsureOriginalPreserved(path));
            Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
            Assert.Equal("{not-valid-json", File.ReadAllText(path, Encoding.UTF8));

            // restoreBackup: false ignores .bak reparse point
            SafeFile.ForgetLoadState(path);
            var loadedNoBak = SafeFile.Load(path, s => s.StartsWith("{valid", StringComparison.Ordinal) ? s : null, () => "fallback", out var failedNoBak, restoreBackup: false);
            Assert.True(failedNoBak);
            Assert.Equal("fallback", loadedNoBak);
            Assert.False(SafeFile.IsLockedUnread(path));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            DeleteJunctionIfExists(bak);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Profiles_UniqueAsidePath_SkipsExistingFilesDirsAndJunctions()
    {
        var root = MakeTempDir();
        var dir = Path.Combine(root, "github_1");
        const string stamp = "20261230010203";
        var baseAside = dir + ".empty-" + stamp;
        var target = Path.Combine(root, "target");
        Directory.CreateDirectory(target);

        try
        {
            Assert.Equal(baseAside, Profiles.UniqueAsidePath(dir, stamp));

            File.WriteAllText(baseAside, "existing-file", Encoding.UTF8);
            Assert.Equal($"{baseAside}-2", Profiles.UniqueAsidePath(dir, stamp));

            Directory.CreateDirectory($"{baseAside}-2");
            Assert.Equal($"{baseAside}-3", Profiles.UniqueAsidePath(dir, stamp));

            CreateJunction($"{baseAside}-3", target);
            Assert.Equal($"{baseAside}-4", Profiles.UniqueAsidePath(dir, stamp));

            // Dangling junction still triggers skip
            Directory.Delete(target, recursive: false);
            Assert.Equal($"{baseAside}-4", Profiles.UniqueAsidePath(dir, stamp));
        }
        finally
        {
            DeleteJunctionIfExists($"{baseAside}-3");
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Profiles_ClaimOwner_DoesNotMovePreexistingAsideIntoDirOnFailure()
    {
        var root = MakeTempDir();
        var usersDir = Path.Combine(root, "users");
        var prevDir = Path.Combine(usersDir, "github_prev");
        var newDir = Path.Combine(usersDir, "github_new");
        var asideDir = newDir + ".empty-" + DateTime.Now.ToString("yyyyMMddHHmmss");
        Directory.CreateDirectory(prevDir);
        Directory.CreateDirectory(asideDir);
        File.WriteAllText(Path.Combine(prevDir, "hosts.json"), "prev-hosts", Encoding.UTF8);
        File.WriteAllText(Path.Combine(asideDir, "sentinel.txt"), "do-not-move", Encoding.UTF8);

        try
        {
            // Hold a file open inside prevDir so Directory.Move(prevDir, newDir) fails if reached
            using var lockStream = new FileStream(
                Path.Combine(prevDir, "lock.tmp"),
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None);

            var cfg = new LoginConfig { Provider = LoginProviderKind.GitHub, ClientId = "test-client", OwnerKey = "github_new", PreviousOwnerKey = "github_prev" };
            var warnings = new List<string>();
            var ok = Profiles.ClaimOwner(cfg, newDir, root, usersDir, warnings.Add);

            Assert.False(ok);
            Assert.Equal("github_prev", cfg.PreviousOwnerKey);
            Assert.False(Directory.Exists(newDir));
            Assert.True(File.Exists(Path.Combine(asideDir, "sentinel.txt")));
            Assert.True(File.Exists(Path.Combine(prevDir, "hosts.json")));
            Assert.NotEmpty(warnings);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void App_OnStartup_GuardsPreviousOwnerKeyReparsePointBeforeUseDataDir()
    {
        var appPath = Path.Combine(FindRepoRoot(), "RemoteClient", "App.xaml.cs");
        var src = File.ReadAllText(appPath, Encoding.UTF8);

        var chooseIdx = src.IndexOf("if (Profiles.Choose(cfg, signedIn, Profiles.Exists) is { } key)", StringComparison.Ordinal);
        var claimIdx = src.IndexOf("Profiles.ClaimOwner(cfg, dir, AppPaths.RootDir, AppPaths.UsersDir)", chooseIdx, StringComparison.Ordinal);
        var useDataIdx = src.IndexOf("AppPaths.UseDataDir(dir);", chooseIdx, StringComparison.Ordinal);
        var useProfileIdx = src.IndexOf("SettingsStore.UseProfile(inheritGlobal: owner);", chooseIdx, StringComparison.Ordinal);

        Assert.True(chooseIdx >= 0);
        Assert.True(claimIdx > chooseIdx);
        Assert.True(useDataIdx > claimIdx);
        Assert.True(useProfileIdx > useDataIdx);

        var preClaimBlock = src[chooseIdx..claimIdx];
        Assert.Contains("cfg.PreviousOwnerKey", preClaimBlock, StringComparison.Ordinal);
        Assert.Contains("SecureTempFile.HasReparsePoint(Profiles.Dir(cfg.PreviousOwnerKey))", preClaimBlock, StringComparison.Ordinal);
        Assert.Contains("throw new IOException", preClaimBlock, StringComparison.Ordinal);

        var disabledBlock = src[..chooseIdx];
        Assert.Contains("!Profiles.HasUserData(Profiles.Dir(cfg.OwnerKey))", disabledBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void ThirdPartyNotices_MatchesCsprojVersionsForWebView2AndAwsSdkEks()
    {
        var repoRoot = FindRepoRoot();
        var csproj = File.ReadAllText(Path.Combine(repoRoot, "RemoteClient", "Nubis.csproj"), Encoding.UTF8);
        var notices = File.ReadAllText(Path.Combine(repoRoot, "THIRD-PARTY-NOTICES.md"), Encoding.UTF8);

        var webViewMatch = Regex.Match(csproj, "<PackageReference Include=\"Microsoft\\.Web\\.WebView2\" Version=\"([^\"]+)\"");
        var eksMatch = Regex.Match(csproj, "<PackageReference Include=\"AWSSDK\\.EKS\" Version=\"([^\"]+)\"");
        Assert.True(webViewMatch.Success);
        Assert.True(eksMatch.Success);

        var webViewVersion = webViewMatch.Groups[1].Value;
        var eksVersion = eksMatch.Groups[1].Value;

        Assert.Contains($"## Microsoft.Web.WebView2 SDK {webViewVersion}", notices, StringComparison.Ordinal);
        Assert.Contains($"AWSSDK.EKS {eksVersion}", notices, StringComparison.Ordinal);
    }
}
