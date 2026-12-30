using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit27CoreLoginVaultTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit27-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SECURITY.md")) &&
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

    // ---- 1. VaultEntryDialog.ReadImportedKeyFile ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\?\C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"\\.\pipe\test")]
    [InlineData(@"\\server\share\id_rsa")]
    [InlineData("//server/share/id_rsa")]
    public void ReadImportedKeyFile_RejectsEmptyDeviceAndUncPaths(string path)
    {
        Assert.Throws<IOException>(() => VaultEntryDialog.ReadImportedKeyFile(path));
    }

    [Fact]
    public void ReadImportedKeyFile_RejectsDirectoryAndJunctionAndAllowsRegularFile()
    {
        var root = MakeTempDir();
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        try
        {
            var keyFile = Path.Combine(target, "id_test");
            File.WriteAllText(keyFile, "dummy-private-key-content", new UTF8Encoding(false));

            // Happy path: regular local file
            Assert.Equal("dummy-private-key-content", VaultEntryDialog.ReadImportedKeyFile(keyFile));

            // Directory rejected with IOException
            Assert.Throws<IOException>(() => VaultEntryDialog.ReadImportedKeyFile(target));

            // Junction ancestor rejected with IOException
            CreateJunction(link, target);
            Assert.Throws<IOException>(() => VaultEntryDialog.ReadImportedKeyFile(Path.Combine(link, "id_test")));
        }
        finally
        {
            DeleteJunctionIfExists(link);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ---- 2. Profiles.UniqueAsidePath & LogFiles.UniqueBackupPath ----

    [Fact]
    public void UniqueAsidePath_And_LogFilesUniqueBackupPath_RejectReparseParent()
    {
        var root = MakeTempDir();
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        try
        {
            CreateJunction(link, target);
            Assert.Throws<IOException>(() => Profiles.UniqueAsidePath(Path.Combine(link, "user1"), "20261230-000000"));
            Assert.Throws<IOException>(() => LogFiles.UniqueBackupPath(Path.Combine(link, "claude_audit.log"), "20261230000000"));

            var okAside = Profiles.UniqueAsidePath(Path.Combine(target, "user1"), "20261230-000000");
            Assert.StartsWith(Path.Combine(target, "user1.empty-20261230-000000"), okAside, StringComparison.Ordinal);

            var okLog = LogFiles.UniqueBackupPath(Path.Combine(target, "claude_audit.log"), "20261230000000");
            Assert.Equal(Path.Combine(target, "claude_audit.log.20261230000000.bak"), okLog);
        }
        finally
        {
            DeleteJunctionIfExists(link);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void UniqueBackupLoops_Enforce10000Cap()
    {
        var root = FindRepoRoot();
        var profilesSrc = File.ReadAllText(Path.Combine(root, "RemoteClient", "Login", "Profiles.cs"), Encoding.UTF8);
        var loggingSrc = File.ReadAllText(Path.Combine(root, "RemoteClient", "Core", "Logging.cs"), Encoding.UTF8);

        Assert.Contains("n > 10_000 || SecureTempFile.HasReparsePoint(parent)", profilesSrc, StringComparison.Ordinal);
        Assert.Contains("n > 10_000 || SecureTempFile.HasReparsePoint(parent)", loggingSrc, StringComparison.Ordinal);
    }

    // ---- 3. Vault bidi/invisible/control spoofing ----

    [Fact]
    public void VaultEntryDialog_DisplayCharHelpers_DetectAndStripBidiAndControl()
    {
        Assert.False(VaultEntryDialog.HasUnsafeDisplayChars("prod-root"));
        Assert.True(VaultEntryDialog.HasUnsafeDisplayChars("prod\u202Eroot"));
        Assert.True(VaultEntryDialog.HasUnsafeDisplayChars("prod\u200Broot"));
        Assert.True(VaultEntryDialog.HasUnsafeDisplayChars("prod\nroot"));
        Assert.True(VaultEntryDialog.HasUnsafeDisplayChars("prod\troot"));
        Assert.True(VaultEntryDialog.HasUnsafeDisplayChars("prod\x1broot"));

        Assert.Equal("prodroot", VaultEntryDialog.StripUnsafeChars("prod\u202E\u200B\r\n\x1broot"));
        Assert.Equal("normal-name", VaultEntryDialog.StripUnsafeChars("normal-name"));
    }

    [Fact]
    public void VaultEntry_Detail_SanitizesControlAndBidiChars()
    {
        var entry = new VaultEntry
        {
            Name = "name\u202Eevil",
            Username = "root\nadmin",
            Note = "note\u200B\x1bline",
            ProtectedPassword = "x",
        };
        var displayName = entry.DisplayName;
        Assert.DoesNotContain("\u202E", displayName, StringComparison.Ordinal);
        Assert.Contains("\\u{202E}", displayName, StringComparison.Ordinal);
        var detail = entry.Detail;
        Assert.DoesNotContain("\n", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200B", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("\x1b", detail, StringComparison.Ordinal);
        Assert.Contains("\\n", detail, StringComparison.Ordinal);
        Assert.Contains("\\u{200B}", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Vault_CredentialSourceText_And_Picker_SanitizeDisplayStrings()
    {
        var root = FindRepoRoot();
        var modelsSrc = File.ReadAllText(Path.Combine(root, "RemoteClient", "Core", "Models.cs"), Encoding.UTF8);
        var pickerCs = File.ReadAllText(Path.Combine(root, "RemoteClient", "Vault", "VaultPickerDialog.xaml.cs"), Encoding.UTF8);
        var pickerXaml = File.ReadAllText(Path.Combine(root, "RemoteClient", "Vault", "VaultPickerDialog.xaml"), Encoding.UTF8);

        Assert.Contains("KubeconfigImportDialog.OneLine(v.Name)", modelsSrc, StringComparison.Ordinal);
        Assert.Contains("KubeconfigImportDialog.OneLine(v.Name)", pickerCs, StringComparison.Ordinal);
        Assert.Contains("KubeconfigImportDialog.OneLine(v.Username)", pickerCs, StringComparison.Ordinal);
        Assert.Contains("TextWrapping=\"NoWrap\"", pickerXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding DisplayName, Mode=OneTime}\"", pickerXaml, StringComparison.Ordinal);
    }

    // ---- 4. YamlGuard cyclic self-referencing anchor aliases ----

    [Fact]
    public void YamlGuard_Check_RejectsCyclicSelfReferencingAliases_AndAllowsAcyclic()
    {
        // Self-referencing sequence
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: &a [*a]\n"));
        // Self-referencing mapping
        Assert.Throws<FormatException>(() => YamlGuard.Check("m: &m\n  self: *m\n"));
        // Mutually nested ancestor cycle
        Assert.Throws<FormatException>(() => YamlGuard.Check("outer: &o\n  inner: [*o]\n"));

        // Acyclic DAG aliases remain allowed
        YamlGuard.Check("base: &b\n  k: v\nref: *b\n");
        YamlGuard.Check("items: &l [1, 2]\ncopy: *l\n");
        // Same anchor name in a separate document is allowed (and acyclic)
        YamlGuard.Check("---\na: &x [1]\nb: *x\n---\nc: &x [2]\nd: *x\n");
    }

    // ---- 5. KnownHostStore & SafeFile.WriteDurable ----

    [Fact]
    public void KnownHostStore_And_WriteDurable_GuardReparsePointsAndBakStamp()
    {
        var root = FindRepoRoot();
        var storageSrc = File.ReadAllText(Path.Combine(root, "RemoteClient", "Core", "Storage.cs"), Encoding.UTF8);

        // KnownHostStore.TryLoad checks reparse on path & bak before File.Exists/Stamp/cache
        var tryLoadIdx = storageSrc.IndexOf("private static Dictionary<string, string>? TryLoad()", StringComparison.Ordinal);
        Assert.True(tryLoadIdx >= 0);
        var tryLoadBody = storageSrc[tryLoadIdx..(tryLoadIdx + 1200)];
        var guardIdx = tryLoadBody.IndexOf("SecureTempFile.HasReparsePoint(path) || SecureTempFile.HasReparsePoint(bak)", StringComparison.Ordinal);
        var existsIdx = tryLoadBody.IndexOf("var exists = File.Exists(path);", StringComparison.Ordinal);
        Assert.True(guardIdx > 0 && existsIdx > guardIdx);
        Assert.Contains("bool bakExists, DateTime bakStamp, long bakLength", storageSrc, StringComparison.Ordinal);

        // SafeFile.WriteDurable guards reparse inside retry loop and catch File.Delete(tmp)
        var wdIdx = storageSrc.IndexOf("internal static void WriteDurable(", StringComparison.Ordinal);
        Assert.True(wdIdx >= 0);
        var wdEnd = storageSrc.IndexOf("// -----", wdIdx, StringComparison.Ordinal);
        var wdBody = storageSrc[wdIdx..wdEnd];
        Assert.Contains("if (!SecureTempFile.HasReparsePoint(tmp) && File.Exists(tmp)) File.Delete(tmp);", wdBody, StringComparison.Ordinal);
        Assert.True(wdBody.Split("SecureTempFile.HasReparsePoint(path) || SecureTempFile.HasReparsePoint(tmp)").Length >= 4);
    }

    // ---- 6. SecureTempFile.Create ----

    [Fact]
    public void SecureTempFile_Create_ZerosBytesVerifiesHoldAndGuardsDelete()
    {
        var dir = MakeTempDir();
        try
        {
            using (var tf = SecureTempFile.Create(dir, "secret-config"))
            {
                Assert.True(File.Exists(tf.Path));
                Assert.Equal("secret-config", File.ReadAllText(tf.Path, Encoding.UTF8));
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "RemoteClient", "Core", "SecureTempFile.cs"), Encoding.UTF8);
        Assert.Contains("CryptographicOperations.ZeroMemory(bytes);", src, StringComparison.Ordinal);
        Assert.Contains("McpHelpers.IsLinkHandle(hold.SafeFileHandle, out var isDir)", src, StringComparison.Ordinal);
        Assert.Contains("if (!HasReparsePoint(path)) TryDelete(path);", src, StringComparison.Ordinal);
    }

    // ---- 7. VaultEntryDialog & LoginWindow scrollable clamped layout ----

    [Fact]
    public void VaultEntryDialog_And_LoginWindow_UseScrollableClampedLayout()
    {
        var root = FindRepoRoot();
        var vaultXaml = File.ReadAllText(Path.Combine(root, "RemoteClient", "Vault", "VaultEntryDialog.xaml"), Encoding.UTF8);
        var vaultCs = File.ReadAllText(Path.Combine(root, "RemoteClient", "Vault", "VaultEntryDialog.xaml.cs"), Encoding.UTF8);
        var loginXaml = File.ReadAllText(Path.Combine(root, "RemoteClient", "Login", "LoginWindow.xaml"), Encoding.UTF8);
        var loginCs = File.ReadAllText(Path.Combine(root, "RemoteClient", "Login", "LoginWindow.xaml.cs"), Encoding.UTF8);

        Assert.Contains("<ScrollViewer Grid.Row=\"0\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" Focusable=\"False\">", vaultXaml, StringComparison.Ordinal);
        Assert.Contains("SourceInitialized += (_, _) => Dialog.ClampToWorkArea(this);", vaultCs, StringComparison.Ordinal);
        Assert.Contains("<ScrollViewer Grid.Row=\"0\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\" Focusable=\"False\">", loginXaml, StringComparison.Ordinal);
        Assert.Contains("SourceInitialized += (_, _) => Dialog.ClampToWorkArea(this);", loginCs, StringComparison.Ordinal);
        Assert.Contains("<RowDefinition Height=\"*\"/>", loginXaml, StringComparison.Ordinal);
        Assert.Contains("<Border Grid.Row=\"1\"", loginXaml, StringComparison.Ordinal);
    }

    // ---- 8. AppPaths.ParseOverrideDir & UpdateCheck ----

    [Fact]
    public void AppPaths_ParseOverrideDir_NormalizesQuotesAndHandlesMalformed()
    {
        Assert.Null(AppPaths.ParseOverrideDir(null));
        Assert.Null(AppPaths.ParseOverrideDir(""));
        Assert.Null(AppPaths.ParseOverrideDir("   "));
        Assert.Null(AppPaths.ParseOverrideDir("  \"\"  "));

        var expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "nubis-test-dir"));
        Assert.Equal(expected, AppPaths.ParseOverrideDir($"  \"{expected}\"  "));

        // Malformed path with invalid chars must return null rather than throwing inside .cctor
        Assert.Null(AppPaths.ParseOverrideDir("C:\\invalid\0path"));
        Assert.Null(AppPaths.ParseOverrideDir("C:\\missing\\bad|dir"));
        Assert.Null(AppPaths.ParseOverrideDir("C:\\bad:stream"));
        Assert.Null(AppPaths.ParseOverrideDir("\\\\.\\pipe\\x"));
    }

    [Theory]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1.2.3#section", false)]
    [InlineData("https://github.com/windevase/nubis/releases/latest#", false)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1.2.3", true)]
    public void UpdateCheck_IsWebUrl_RejectsFragments(string url, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsWebUrl(url));
    }

    [Fact]
    public void UpdateCheck_FetchLatestAsync_ChecksFinalRequestSchemeHttps()
    {
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "RemoteClient", "Core", "UpdateCheck.cs"), Encoding.UTF8);
        Assert.Contains("res.RequestMessage?.RequestUri is { } finalUri", src, StringComparison.Ordinal);
        Assert.Contains("Uri.UriSchemeHttps", src, StringComparison.Ordinal);
    }
}
