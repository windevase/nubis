using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit22CoreLoginVaultTests
{
    private static void ClearReadOnly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SECURITY.md")) &&
                Directory.Exists(Path.Combine(dir.FullName, "docs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing SECURITY.md and docs/.");
    }

    private static string ToGitHubSlug(string headingText)
    {
        // Strip inline markdown formatting like `code`, **bold**, links [text](url)
        var text = Regex.Replace(headingText, @"\[([^\]]+)\]\([^\)]+\)", "$1");
        text = text.Replace("`", "");
        text = text.Trim().ToLowerInvariant();

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
                sb.Append(ch);
            else if (ch == ' ')
                sb.Append('-');
        }
        return sb.ToString();
    }

    private static HashSet<string> CollectHeadingSlugs(string filePath)
    {
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var inFence = false;
        foreach (var rawLine in File.ReadLines(filePath, Encoding.UTF8))
        {
            var trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;

            var match = Regex.Match(rawLine, @"^#{1,6}\s+(.+?)\s*#*\s*$");
            if (!match.Success) continue;

            var baseSlug = ToGitHubSlug(match.Groups[1].Value);
            if (baseSlug.Length == 0) continue;

            if (counts.TryGetValue(baseSlug, out var n))
            {
                counts[baseSlug] = n + 1;
                slugs.Add($"{baseSlug}-{n}");
            }
            else
            {
                counts[baseSlug] = 1;
                slugs.Add(baseSlug);
            }
        }
        return slugs;
    }

    [Fact]
    public void LoginState_ReadOnlyLoginAndBak_LoadSaveAndSignOutSucceed()
    {
        var file = Path.Combine(AppPaths.RootDir, LoginState.FileName);
        var bak = SafeFile.BackupPath(file);
        var cfg = new LoginConfig
        {
            Provider = LoginProviderKind.GitHub,
            ClientId = "cid-audit22",
            AllowedAccounts = { "alice", "bob" }
        };
        var alice = new LoginIdentity(LoginProviderKind.GitHub, "alice", "Alice", "101");
        var bob = new LoginIdentity(LoginProviderKind.GitHub, "bob", "Bob", "102");

        try
        {
            ClearReadOnly(file);
            ClearReadOnly(bak);
            if (File.Exists(file)) File.Delete(file);
            if (File.Exists(bak)) File.Delete(bak);
            SafeFile.ForgetLoadState(file);

            LoginState.Save(alice, cfg);
            File.Copy(file, bak, overwrite: true);
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            File.SetAttributes(bak, File.GetAttributes(bak) | FileAttributes.ReadOnly);

            var loadedAlice = LoginState.Load();
            Assert.NotNull(loadedAlice);
            Assert.Equal("alice", loadedAlice!.Account);
            Assert.False(File.Exists(bak));

            File.Copy(file, bak, overwrite: true);
            File.SetAttributes(bak, File.GetAttributes(bak) | FileAttributes.ReadOnly);
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);

            LoginState.Save(bob, cfg);
            var loadedBob = LoginState.Load();
            Assert.NotNull(loadedBob);
            Assert.Equal("bob", loadedBob!.Account);
            Assert.False(File.Exists(bak));
            Assert.Equal(FileAttributes.None, File.GetAttributes(file) & FileAttributes.ReadOnly);

            File.Copy(file, bak, overwrite: true);
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            File.SetAttributes(bak, File.GetAttributes(bak) | FileAttributes.ReadOnly);

            var signedOut = LoginState.SignOut();
            Assert.True(signedOut);
            Assert.False(File.Exists(file));
            Assert.False(File.Exists(bak));
            Assert.Null(LoginState.Load());
        }
        finally
        {
            ClearReadOnly(file);
            ClearReadOnly(bak);
            try { if (File.Exists(file)) File.Delete(file); } catch { }
            try { if (File.Exists(bak)) File.Delete(bak); } catch { }
            SafeFile.ForgetLoadState(file);
        }
    }

    [Fact]
    public void Docs_RelativeLinksAndAnchors_PointToExistingFilesAndHeadings()
    {
        var root = FindRepoRoot();
        var docs = new[]
        {
            "SECURITY.md",
            "README.md",
            "README.ko.md",
            Path.Combine("docs", "guide.md"),
            Path.Combine("docs", "guide.ko.md"),
        };

        var slugCache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var linkRegex = new Regex(@"\[[^\]]*\]\(([^)\s]+)\)");
        var broken = new List<string>();

        foreach (var relDoc in docs)
        {
            var docPath = Path.Combine(root, relDoc);
            Assert.True(File.Exists(docPath), $"Missing doc file: {relDoc}");
            var docDir = Path.GetDirectoryName(docPath)!;
            var inFence = false;
            var lineNo = 0;

            foreach (var rawLine in File.ReadLines(docPath, Encoding.UTF8))
            {
                lineNo++;
                var trimmed = rawLine.TrimStart();
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence) continue;

                foreach (Match m in linkRegex.Matches(rawLine))
                {
                    var target = m.Groups[1].Value;
                    if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var hashIdx = target.IndexOf('#');
                    var pathPart = hashIdx >= 0 ? target[..hashIdx] : target;
                    var anchorPart = hashIdx >= 0 ? Uri.UnescapeDataString(target[(hashIdx + 1)..]) : null;

                    var resolvedPath = string.IsNullOrEmpty(pathPart)
                        ? docPath
                        : Path.GetFullPath(Path.Combine(docDir, pathPart));

                    if (!File.Exists(resolvedPath))
                    {
                        broken.Add($"{relDoc}:{lineNo} -> missing file '{target}'");
                        continue;
                    }

                    if (!string.IsNullOrEmpty(anchorPart) &&
                        resolvedPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!slugCache.TryGetValue(resolvedPath, out var slugs))
                        {
                            slugs = CollectHeadingSlugs(resolvedPath);
                            slugCache[resolvedPath] = slugs;
                        }
                        if (!slugs.Contains(anchorPart))
                            broken.Add($"{relDoc}:{lineNo} -> missing anchor '#{anchorPart}' in '{pathPart}'");
                    }
                }
            }
        }

        Assert.True(broken.Count == 0, "Broken markdown links:\n" + string.Join("\n", broken));
    }
}
