using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit21CoreLoginVaultTests
{
    private sealed record SampleDoc(string Name);

    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit21-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void LoadProtected_PlaintextWithInvalidUtf8InsideValidJson_PreservesOriginalAndFailsWithoutWrapping()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var raw = new byte[]
        {
            (byte)'{', (byte)'"', (byte)'N', (byte)'a', (byte)'m', (byte)'e', (byte)'"', (byte)':',
            (byte)'"', (byte)'b', (byte)'a', (byte)'d', 0xFF, (byte)'u', (byte)'t', (byte)'f', (byte)'8', (byte)'"', (byte)'}'
        };
        try
        {
            File.WriteAllBytes(path, raw);

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.True(failed);
            Assert.False(restored);
            Assert.Equal("fallback", loaded.Name);

            var pathBytes = File.ReadAllBytes(path);
            Assert.False(SafeFile.IsProtected(pathBytes));
            Assert.Equal(raw, pathBytes);

            var corruptCopies = Directory.GetFiles(dir, "doc.json.corrupt-*");
            var corruptPath = Assert.Single(corruptCopies);
            Assert.Equal(raw, File.ReadAllBytes(corruptPath));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void LoadProtected_PlaintextWithInvalidUtf8AndValidBackup_RecoversBackupAndPreservesOriginal()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var bak = SafeFile.BackupPath(path);
        var raw = new byte[]
        {
            (byte)'{', (byte)'"', (byte)'N', (byte)'a', (byte)'m', (byte)'e', (byte)'"', (byte)':',
            (byte)'"', (byte)'b', (byte)'a', (byte)'d', 0xFF, (byte)'u', (byte)'t', (byte)'f', (byte)'8', (byte)'"', (byte)'}'
        };
        try
        {
            File.WriteAllBytes(path, raw);
            SafeFile.WriteProtected(bak, JsonSerializer.Serialize(new SampleDoc("from-bak")), keepBackup: false);

            var loaded = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<SampleDoc>(s),
                () => new SampleDoc("fallback"),
                out var failed,
                out var restored);

            Assert.False(failed);
            Assert.True(restored);
            Assert.Equal("from-bak", loaded.Name);

            var corruptCopies = Directory.GetFiles(dir, "doc.json.corrupt-*");
            var corruptPath = Assert.Single(corruptCopies);
            Assert.Equal(raw, File.ReadAllBytes(corruptPath));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void RemoveMigratedPlaintext_NonUtf8LegacyFile_DoesNotDeleteOrWrapReplacementChars()
    {
        var dir = MakeTempDir();
        var legacyDir = Path.Combine(dir, "legacy");
        var targetDir = Path.Combine(dir, "target");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(targetDir);
        var legacyFile = Path.Combine(legacyDir, "hosts.json");
        var targetFile = Path.Combine(targetDir, "hosts.json");
        var invalidUtf8 = new byte[] { 0xFF, 0xFE, (byte)'{', 0x00, (byte)'}' };
        try
        {
            File.WriteAllBytes(legacyFile, invalidUtf8);
            File.WriteAllBytes(targetFile, invalidUtf8);

            AppPaths.RemoveMigratedPlaintext(legacyFile, targetFile);

            Assert.True(File.Exists(legacyFile));
            Assert.Equal(invalidUtf8, File.ReadAllBytes(legacyFile));

            var targetBytes = File.ReadAllBytes(targetFile);
            Assert.False(SafeFile.IsProtected(targetBytes));
            Assert.Equal(invalidUtf8, targetBytes);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void WriteDurable_StaleReadOnlyTmpFile_SucceedsCleanly()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "doc.json");
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, "stale", new UTF8Encoding(false));
            File.SetAttributes(tmp, File.GetAttributes(tmp) | FileAttributes.ReadOnly);

            var payload = Encoding.UTF8.GetBytes("{\"Name\":\"fresh\"}");
            SafeFile.WriteDurable(path, payload, keepBackup: true);

            Assert.True(File.Exists(path));
            Assert.Equal(payload, File.ReadAllBytes(path));
            Assert.False(File.Exists(tmp));
        }
        finally
        {
            TryDelete(dir);
        }
    }
}
