using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit13StorageTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit13-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    // 1. SafeFile.LoadProtected on literal JSON "null" (plaintext & DPAPI)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SafeFile_LoadProtected_LiteralNull_WithoutBackup_SetsFailed(bool protect)
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "data.json");
        try
        {
            if (protect)
                SafeFile.WriteProtected(path, "null", keepBackup: false);
            else
                File.WriteAllText(path, "null", new UTF8Encoding(false));

            var result = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<Dictionary<string, string>>(s),
                () => new Dictionary<string, string>(),
                out var failed,
                out var restoredFromBackup);

            Assert.True(failed);
            Assert.False(restoredFromBackup);
            Assert.Empty(result);
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SafeFile_LoadProtected_LiteralNull_WithBackup_RecoversBackup(bool protect)
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "data.json");
        try
        {
            var backupJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["k"] = "recovered" });
            SafeFile.WriteProtected(SafeFile.BackupPath(path), backupJson, keepBackup: false);

            if (protect)
                SafeFile.WriteProtected(path, "null", keepBackup: false);
            else
                File.WriteAllText(path, "null", new UTF8Encoding(false));

            var result = SafeFile.LoadProtected(
                path,
                s => JsonSerializer.Deserialize<Dictionary<string, string>>(s),
                () => new Dictionary<string, string>(),
                out var failed,
                out var restoredFromBackup);

            Assert.False(failed);
            Assert.True(restoredFromBackup);
            Assert.Equal("recovered", result["k"]);
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    // 2. KnownHostStore on literal JSON "null"

    [Fact]
    public void KnownHostStore_LiteralNull_WithoutBackup_FailsClosed()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        try
        {
            AppPaths.UseDataDir(dir);
            SafeFile.WriteProtected(AppPaths.KnownHostsFile, "null", keepBackup: false);

            var fp = KnownHostStore.Get("example.com:22");

            Assert.True(KnownHostStore.LoadFailed);
            Assert.Equal(KnownHostStore.UnavailableMark, fp);
        }
        finally
        {
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    [Fact]
    public void KnownHostStore_LiteralNull_WithBackup_RecoversFingerprint()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        try
        {
            AppPaths.UseDataDir(dir);
            const string expected = "ssh-ed25519 SHA256:abc123";
            var bakJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["example.com:22"] = expected });
            SafeFile.WriteProtected(SafeFile.BackupPath(AppPaths.KnownHostsFile), bakJson, keepBackup: false);
            SafeFile.WriteProtected(AppPaths.KnownHostsFile, "null", keepBackup: false);

            var fp = KnownHostStore.Get("example.com:22");

            Assert.False(KnownHostStore.LoadFailed);
            Assert.Equal(expected, fp);
        }
        finally
        {
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    // 3. SafeFile.Load on literal JSON "null"

    [Fact]
    public void SafeFile_Load_LiteralNull_WithoutBackup_SetsFailed()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "plain.json");
        try
        {
            File.WriteAllText(path, "null", new UTF8Encoding(false));

            var result = SafeFile.Load(
                path,
                s => JsonSerializer.Deserialize<Dictionary<string, string>>(s),
                () => new Dictionary<string, string>(),
                out var failed);

            Assert.True(failed);
            Assert.Empty(result);
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    // 4. HostStore.Load drops null elements & HostEntry.Normalize cleans fields/collections

    [Fact]
    public void HostStore_Load_DropsNullElementsAndNormalizesFields()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        try
        {
            AppPaths.UseDataDir(dir);
            const string json = """
            [
              null,
              {
                "Label": null,
                "Group": null,
                "Address": null,
                "Username": null,
                "PromptAnswers": { "ok": "1", "bad": null },
                "Tags": { "Env": "prod", "   ": "skip", "Empty": "", "NullVal": null },
                "PortForwards": [
                  null,
                  { "LocalPort": 8080, "TargetHost": null, "TargetPort": 80, "Enabled": true }
                ]
              },
              null
            ]
            """;
            SafeFile.WriteProtected(AppPaths.HostsFile, json, keepBackup: false);

            var hosts = HostStore.Load();

            Assert.False(HostStore.LoadFailed);
            var h = Assert.Single(hosts);
            Assert.Equal("", h.Label);
            Assert.Equal("", h.Group);
            Assert.Equal("", h.Address);
            Assert.Equal("", h.Username);

            Assert.NotNull(h.PromptAnswers);
            Assert.Single(h.PromptAnswers!);
            Assert.Equal("1", h.PromptAnswers!["ok"]);
            Assert.False(h.PromptAnswers.ContainsKey("bad"));

            Assert.NotNull(h.Tags);
            Assert.Single(h.Tags!);
            Assert.Equal("prod", h.Tags!["env"]);
            Assert.Equal("prod", h.Tags["ENV"]);

            Assert.NotNull(h.PortForwards);
            var pf = Assert.Single(h.PortForwards!);
            Assert.Equal(PortForwards.DefaultTargetHost, pf.TargetHost);

            var cloned = h.Clone();
            Assert.NotNull(cloned.Tags);
            Assert.Equal("prod", cloned.Tags!["env"]);
        }
        finally
        {
            SafeFile.ForgetLoadState(AppPaths.HostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    [Fact]
    public void HostStore_Load_DuplicateCaseInsensitiveTags_NormalizesWithoutThrowingOnClone()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        try
        {
            AppPaths.UseDataDir(dir);
            const string json = """
            [
              {
                "Label": "srv",
                "Address": "10.0.0.1",
                "Tags": { "Env": "dev", "env": "prod" }
              }
            ]
            """;
            SafeFile.WriteProtected(AppPaths.HostsFile, json, keepBackup: false);

            var hosts = HostStore.Load();

            Assert.False(HostStore.LoadFailed);
            var h = Assert.Single(hosts);
            var cloned = h.Clone();
            Assert.NotNull(cloned.Tags);
            Assert.Single(cloned.Tags!);
            Assert.Equal("prod", cloned.Tags!["ENV"]);
        }
        finally
        {
            SafeFile.ForgetLoadState(AppPaths.HostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }
}

public class Audit13AnsibleImportTests
{
    // 5. Iterative O(V+E) Ansible group graph traversal

    [Fact]
    public void Parse_50LevelDiamondLadderDag_CompletesFastAndPreservesPrecedence()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[all:vars]");
        sb.AppendLine("ansible_user=from_all");
        sb.AppendLine("ansible_port=2200");

        for (int i = 0; i < 50; i++)
        {
            var top = $"top_{i}";
            var left = $"left_{i}";
            var right = $"right_{i}";
            var next = $"top_{i + 1}";

            sb.AppendLine($"[{top}:children]");
            sb.AppendLine(left);
            sb.AppendLine(right);
            sb.AppendLine($"[{left}:children]");
            sb.AppendLine(next);
            sb.AppendLine($"[{right}:children]");
            sb.AppendLine(next);
        }

        sb.AppendLine("[top_0:vars]");
        sb.AppendLine("ansible_user=from_root");
        sb.AppendLine("[top_50:vars]");
        sb.AppendLine("ansible_user=from_leaf");
        sb.AppendLine("[top_50]");
        sb.AppendLine("diamond-host");

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Expected < 10000 ms, got {sw.ElapsedMilliseconds} ms");
        var host = Assert.Single(result.Hosts);
        Assert.Equal("diamond-host", host.Name);
        Assert.Equal("from_leaf", host.Username);
        Assert.Equal(2200, host.Port);
    }

    [Fact]
    public void Parse_25GroupCompleteCyclicGraph_CompletesFastWithoutOverflow()
    {
        const int n = 25;
        var sb = new StringBuilder();
        for (int i = 0; i < n; i++)
        {
            sb.AppendLine($"[g{i}:children]");
            for (int j = 0; j < n; j++)
            {
                if (i != j) sb.AppendLine($"g{j}");
            }
        }
        sb.AppendLine("[g0:vars]");
        sb.AppendLine("ansible_user=cycle_user");
        sb.AppendLine("[g0]");
        sb.AppendLine("cycle-host");

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Expected < 10000 ms, got {sw.ElapsedMilliseconds} ms");
        var host = Assert.Single(result.Hosts);
        Assert.Equal("cycle-host", host.Name);
        Assert.Equal("cycle_user", host.Username);
    }

    [Fact]
    public void Parse_25000GroupLinearChain_CompletesFastWithoutStackOverflow()
    {
        const int n = 25000;
        var sb = new StringBuilder(n * 28);
        sb.AppendLine("[g0:vars]");
        sb.AppendLine("ansible_user=chain_root");
        for (int i = 0; i < n - 1; i++)
        {
            sb.AppendLine($"[g{i}:children]");
            sb.AppendLine($"g{i + 1}");
        }
        sb.AppendLine($"[g{n - 1}:vars]");
        sb.AppendLine("ansible_user=chain_leaf");
        sb.AppendLine($"[g{n - 1}]");
        sb.AppendLine("chain-host");

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Expected < 10000 ms, got {sw.ElapsedMilliseconds} ms");
        var host = Assert.Single(result.Hosts);
        Assert.Equal("chain-host", host.Name);
        Assert.Equal("chain_leaf", host.Username);
    }
}
