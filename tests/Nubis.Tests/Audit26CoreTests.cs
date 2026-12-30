using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit26CoreTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit26-" + Guid.NewGuid().ToString("N"));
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
    public void SecureTempFile_HasReparsePoint_DetectsWebViewDirStates()
    {
        var root = MakeTempDir();
        var webViewDir = Path.Combine(root, "WebView2");
        var target = Path.Combine(root, "webview-target");

        try
        {
            // Non-existent WebView2 directory
            Assert.False(SecureTempFile.HasReparsePoint(webViewDir));

            // Active directory junction
            Directory.CreateDirectory(target);
            CreateJunction(webViewDir, target);
            Assert.True(SecureTempFile.HasReparsePoint(webViewDir));

            // Dangling directory junction
            Directory.Delete(target, recursive: false);
            Assert.True(SecureTempFile.HasReparsePoint(webViewDir));
        }
        finally
        {
            DeleteJunctionIfExists(webViewDir);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void App_OnStartup_GuardsWebViewDirReparsePointBeforeSingleInstanceAndMainWindow()
    {
        var appPath = Path.Combine(FindRepoRoot(), "RemoteClient", "App.xaml.cs");
        var src = File.ReadAllText(appPath, Encoding.UTF8);

        var rootGuardIdx = src.IndexOf("SecureTempFile.HasReparsePoint(AppPaths.RootDir)", StringComparison.Ordinal);
        var webViewGuardIdx = src.IndexOf("SecureTempFile.HasReparsePoint(AppPaths.WebViewDir)", StringComparison.Ordinal);
        var singleInstanceIdx = src.IndexOf("SingleInstance.TryAcquire(", StringComparison.Ordinal);
        var mainWindowIdx = src.IndexOf("new MainWindow()", StringComparison.Ordinal);

        Assert.True(rootGuardIdx >= 0);
        Assert.True(webViewGuardIdx > rootGuardIdx);
        Assert.True(singleInstanceIdx > webViewGuardIdx);
        Assert.True(mainWindowIdx > webViewGuardIdx);

        var guardBlock = src[webViewGuardIdx..singleInstanceIdx];
        Assert.Contains("throw new IOException", guardBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void SafeFile_UniqueCorruptCopyPath_SkipsFilesDirsActiveAndDanglingJunctions()
    {
        var root = MakeTempDir();
        var path = Path.Combine(root, "hosts.json");
        const string stamp = "20261230-010203";
        var basePath = $"{path}.corrupt-{stamp}";
        var target = Path.Combine(root, "corrupt-target");
        Directory.CreateDirectory(target);

        try
        {
            Assert.Equal(basePath, SafeFile.UniqueCorruptCopyPath(path, stamp));

            File.WriteAllText(basePath, "existing-file", Encoding.UTF8);
            Assert.Equal($"{basePath}-2", SafeFile.UniqueCorruptCopyPath(path, stamp));

            Directory.CreateDirectory($"{basePath}-2");
            Assert.Equal($"{basePath}-3", SafeFile.UniqueCorruptCopyPath(path, stamp));

            CreateJunction($"{basePath}-3", target);
            Assert.Equal($"{basePath}-4", SafeFile.UniqueCorruptCopyPath(path, stamp));

            // Dangling junction still triggers skip
            Directory.Delete(target, recursive: false);
            Assert.Equal($"{basePath}-4", SafeFile.UniqueCorruptCopyPath(path, stamp));
        }
        finally
        {
            DeleteJunctionIfExists($"{basePath}-3");
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SafeFile_UniqueCorruptCopyPath_ThrowsOnReparseAncestorInsteadOfSpinning()
    {
        var root = MakeTempDir();
        var realDir = Path.Combine(root, "real-dir");
        var junction = Path.Combine(root, "junction-dir");
        Directory.CreateDirectory(realDir);
        CreateJunction(junction, realDir);

        try
        {
            var pathUnderJunction = Path.Combine(junction, "sub", "hosts.json");
            Assert.Throws<IOException>(() => SafeFile.UniqueCorruptCopyPath(pathUnderJunction, "20261230-010203"));
        }
        finally
        {
            DeleteJunctionIfExists(junction);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SafeFile_KeepCorruptCopy_SkipsFileDirAndJunctionCollisions()
    {
        var root = MakeTempDir();
        var path = Path.Combine(root, "hosts.json");
        const string payload = "{corrupt-payload-unique}";
        File.WriteAllText(path, payload, Encoding.UTF8);

        var targetActive = Path.Combine(root, "target-active");
        var targetDangling = Path.Combine(root, "target-dangling");
        Directory.CreateDirectory(targetActive);
        Directory.CreateDirectory(targetDangling);

        var createdJunctions = new List<string>();
        try
        {
            // Cover both active and dangling junction collisions cleanly across second boundaries.
            foreach (var dangling in new[] { false, true })
            {
                string? expected = null;
                string? kept = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    var basePath = $"{path}.corrupt-{stamp}";
                    if (File.Exists(basePath) || Directory.Exists(basePath) || SecureTempFile.HasReparsePoint(basePath))
                    {
                        System.Threading.Thread.Sleep(1050);
                        continue;
                    }

                    File.WriteAllText(basePath, "different-content", Encoding.UTF8);
                    Directory.CreateDirectory($"{basePath}-2");
                    var junctionPath = $"{basePath}-3";
                    if (dangling)
                    {
                        var perAttemptTarget = Path.Combine(root, $"target-dangling-{attempt}");
                        Directory.CreateDirectory(perAttemptTarget);
                        CreateJunction(junctionPath, perAttemptTarget);
                        Directory.Delete(perAttemptTarget, recursive: false);
                    }
                    else
                    {
                        CreateJunction(junctionPath, targetActive);
                    }
                    createdJunctions.Add(junctionPath);

                    var afterStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    if (afterStamp != stamp)
                        continue;

                    expected = $"{basePath}-4";
                    kept = SafeFile.KeepCorruptCopy(path);
                    break;
                }

                Assert.NotNull(expected);
                Assert.Equal(expected, kept);
                Assert.True(File.Exists(kept));
                Assert.Equal(payload, File.ReadAllText(kept!, Encoding.UTF8));

                // Next call with identical content reuses the saved backup copy.
                Assert.Equal(kept, SafeFile.KeepCorruptCopy(path));
                File.Delete(kept!);
            }
        }
        finally
        {
            foreach (var j in createdJunctions)
                DeleteJunctionIfExists(j);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ThirdPartyNotices_CoversEveryResolvedPackageInProjectAssets()
    {
        var repoRoot = FindRepoRoot();
        var assetsPath = Path.Combine(repoRoot, "RemoteClient", "obj", "project.assets.json");
        var noticesPath = Path.Combine(repoRoot, "THIRD-PARTY-NOTICES.md");

        Assert.True(File.Exists(assetsPath), $"Missing {assetsPath}");
        var notices = File.ReadAllText(noticesPath, Encoding.UTF8);

        using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath, Encoding.UTF8));
        var targets = doc.RootElement.GetProperty("targets");
        var net10 = targets.GetProperty("net10.0-windows");

        var missing = new List<string>();
        var checkedCount = 0;
        foreach (var pkg in net10.EnumerateObject())
        {
            if (!pkg.Value.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "package")
                continue;

            var slash = pkg.Name.IndexOf('/');
            var id = slash >= 0 ? pkg.Name[..slash] : pkg.Name;
            checkedCount++;

            if (id.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
            {
                if (!notices.Contains("Microsoft.Extensions.* Abstractions · Options · Primitives", StringComparison.Ordinal))
                    missing.Add(id);
                continue;
            }

            if (!notices.Contains(id, StringComparison.OrdinalIgnoreCase))
                missing.Add(id);
        }

        Assert.True(checkedCount > 0, "Expected at least one resolved NuGet package.");
        Assert.True(missing.Count == 0, $"Undocumented packages in THIRD-PARTY-NOTICES.md: {string.Join(", ", missing)}");
    }
}
