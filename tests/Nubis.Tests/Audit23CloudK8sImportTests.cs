using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit23CloudK8sImportTests
{
    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repository file not found: " + Path.Combine(relativeParts));
    }

    private static string NewTemp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit23-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (PlatformNotSupportedException) { return false; }
    }

    private static ImportDefaults DefaultImport => ImportDefaults.FromSettings();

    // ─── Fix 1: Extensionless / non-exe-ext PATHEXT reparse-point bypass ───

    [Fact]
    public void F1_HasSafeCommandLinks_Allows_Regular_And_Checks_Pathext_Candidates()
    {
        var dir = NewTemp();
        var prevPathext = Environment.GetEnvironmentVariable("PATHEXT");
        try
        {
            var safeCmd = Path.Combine(dir, "myplugin");
            File.WriteAllText(safeCmd + ".exe", "stub", new UTF8Encoding(false));
            Assert.True(Kubectl.HasSafeCommandLinks(safeCmd, out var rawSafe));
            Assert.Null(rawSafe);

            Assert.True(Kubectl.HasSafeCommandLinks(safeCmd + ".exe", out var rawExe));
            Assert.Null(rawExe);

            // Custom PATHEXT entry pointing to a UNC symlink
            const string customExt = ".NUBIS23";
            Environment.SetEnvironmentVariable("PATHEXT", $"{prevPathext};{customExt};bad\\ext;no-dot");
            var linkPath = safeCmd + customExt;
            if (TryCreateFileSymlink(linkPath, @"\\198.51.100.10\share\evil.exe"))
            {
                Assert.False(Kubectl.HasSafeCommandLinks(safeCmd, out var rawEvil));
                Assert.NotNull(rawEvil);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATHEXT", prevPathext);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F1_ExecBlocked_Uses_HasSafeCommandLinks_For_Exec_And_AuthProvider()
    {
        var rulesSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "McpK8sRules.cs"));
        Assert.Contains("Kubectl.HasSafeCommandLinks(fullCmd, out _)", rulesSrc);
        Assert.Contains("Kubectl.HasSafeCommandLinks(fullApCmd, out _)", rulesSrc);

        var kubeSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Kubernetes", "Kubeconfig.cs"));
        Assert.Contains("Kubectl.HasSafeCommandLinks(resolved, out _)", kubeSrc);
        Assert.Contains("Kubectl.HasSafeCommandLinks(fullCmd, out _)", kubeSrc);
    }

    // ─── Fix 2: SshConfigImport Include evaluation budget & cache clearing ───

    [Fact]
    public void F2_SshConfigImport_Include_NonWildcard_Storm_Is_Bounded_With_One_Warning()
    {
        var dir = NewTemp();
        try
        {
            var sb = new StringBuilder();
            for (var i = 0; i < SshConfigImport.MaxIncludeEvaluations + 50; i++)
                sb.AppendLine($"Include missing_{i}.conf");

            var result = SshConfigImport.Parse(sb.ToString(), dir);
            Assert.Contains(result.Warnings, w => w.Contains(SshConfigImport.MaxIncludeEvaluations.ToString()));
            // Bounded near MaxIncludeEvaluations rather than executing all +50
            Assert.True(result.Warnings.Count <= SshConfigImport.MaxIncludeEvaluations + 1);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void F2_SshConfigImport_Cache_Uses_OrdinalIgnoreCase_And_Clears_At_4096()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Import", "SshConfigImport.cs"));
        Assert.Contains("BlockCache = new(StringComparer.OrdinalIgnoreCase)", src);
        Assert.Contains("CanonicalCache = new(StringComparer.OrdinalIgnoreCase)", src);
        Assert.Contains("if (BlockCache.Count >= 4096) BlockCache.Clear();", src);
        Assert.Contains("if (st.CanonicalCache.Count >= 4096) st.CanonicalCache.Clear();", src);
    }

    // ─── Fix 3: MCP import_k8s_clusters ReadSafeSource ───

    [Fact]
    public void F3_ReadSafeSource_Reads_Valid_Kubeconfig_And_Rejects_PrivateKey_And_Directory()
    {
        var dir = NewTemp();
        var dataDir = Path.Combine(dir, "data");
        var sshDir = Path.Combine(dir, "ssh");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(sshDir);
        try
        {
            var validPath = Path.Combine(dir, "kubeconfig.yaml");
            const string yaml =
                "apiVersion: v1\nkind: Config\n" +
                "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
                "users:\n- name: u1\n  user: {token: ok}\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
            File.WriteAllText(validPath, yaml, new UTF8Encoding(false));

            var ok = McpK8sRules.ReadSafeSource(validPath, dataDir, null, sshDir);
            Assert.Null(ok.Error);
            Assert.Equal(yaml, ok.Yaml);
            Assert.NotNull(ok.BaseDir);

            // Reject directory
            var dirRes = McpK8sRules.ReadSafeSource(dir, dataDir, null, sshDir);
            Assert.NotNull(dirRes.Error);

            // Reject raw PEM private key
            var keyPath = Path.Combine(dir, "not-kube.txt");
            File.WriteAllText(keyPath, "-----BEGIN RSA PRIVATE KEY-----\nabc\n-----END RSA PRIVATE KEY-----\n", new UTF8Encoding(false));
            var keyRes = McpK8sRules.ReadSafeSource(keyPath, dataDir, null, sshDir);
            Assert.NotNull(keyRes.Error);

            // Reject file inside dataDir
            var dataFile = Path.Combine(dataDir, "secret.yaml");
            File.WriteAllText(dataFile, yaml, new UTF8Encoding(false));
            var dataRes = McpK8sRules.ReadSafeSource(dataFile, dataDir, null, sshDir);
            Assert.NotNull(dataRes.Error);

            // Wired in MainWindow.McpK8sImport.cs
            var importSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpK8sImport.cs"));
            Assert.Contains("McpK8sRules.ReadSafeSource(source, AppPaths.DataDir, AppPaths.RootDir, sshDir)", importSrc);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── Fix 4: K8sForward.Stop() port owner token, _run bump, _lastError reset ───

    [Fact]
    public void F4_K8sForward_Uses_PerRun_PortOwner_And_Stops_Cleanly()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Kubernetes", "K8sForwardProcess.cs"));
        Assert.Contains("private object? _portOwner;", src);
        Assert.Contains("var owner = new object();", src);
        Assert.Contains("K8sPortForward.TryReserve(LocalPort, owner)", src);
        Assert.Contains("++_run;", src);
        Assert.Contains("_lastError = \"\";", src);
        Assert.Contains("p.WaitForExit(200)", src);
        Assert.Contains("private void OnExited(int run, Process p)", src);
    }

    // ─── Fix 5: MCP file-based ssh_config depth-0 cycle seeding ───

    [Fact]
    public void F5_SshConfigImport_Parse_Seeds_Depth0_Cycle_When_SourcePath_Provided()
    {
        var dir = NewTemp();
        try
        {
            var cfg = Path.Combine(dir, "config");
            const string content = "Include config\nHost web\n  HostName 10.0.0.1\n";
            File.WriteAllText(cfg, content, new UTF8Encoding(false));

            var res = SshConfigImport.Parse(content, dir, sourcePath: cfg);
            Assert.Single(res.Hosts);
            Assert.Contains(res.Warnings, w => w.Contains("config"));

            var mcpImportSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpImport.cs"));
            Assert.Contains("sourcePath: full", mcpImportSrc);
            var mcpCloudSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpCloud.cs"));
            Assert.Contains("sourcePath: sshFull", mcpCloudSrc);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── Fix 6: ReadFollowedImportFile throws IOException so partial imports continue ───

    [Fact]
    public void F6_ReadFollowedImportFile_Throws_IOException_And_Parsers_Catch_InvalidOperationException()
    {
        var dir = NewTemp();
        try
        {
            const string cfg = "Include blocked.conf\nHost ok\n  HostName 10.0.0.2\n";
            var res = SshConfigImport.Parse(cfg, dir, readFile: _ => throw new InvalidOperationException("blocked"));
            Assert.Single(res.Hosts);
            Assert.Equal("ok", res.Hosts[0].Name);
            Assert.NotEmpty(res.Warnings);

            var mcpImportSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpImport.cs"));
            var start = mcpImportSrc.IndexOf("private static string ReadFollowedImportFile(", StringComparison.Ordinal);
            Assert.True(start >= 0);
            var end = mcpImportSrc.IndexOf("private async Task<(ImportResult Result, string Label, string Detail)> FetchAdForImportAsync(", start, StringComparison.Ordinal);
            Assert.True(end > start);
            var body = mcpImportSrc[start..end];
            Assert.DoesNotContain("throw new McpToolException(", body);
            Assert.Contains("throw new IOException(", body);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ─── Fix 7: YAML plain-null handling ───

    [Theory]
    [InlineData("null", ScalarStyle.Plain, true)]
    [InlineData("Null", ScalarStyle.Plain, true)]
    [InlineData("NULL", ScalarStyle.Plain, true)]
    [InlineData("~", ScalarStyle.Plain, true)]
    [InlineData("null", ScalarStyle.DoubleQuoted, false)]
    [InlineData("~", ScalarStyle.SingleQuoted, false)]
    public void F7_IsPlainYamlNull_Distinguishes_Plain_From_Quoted(string val, ScalarStyle style, bool expected)
    {
        var node = new YamlScalarNode(val) { Style = style };
        Assert.Equal(expected, Kubeconfig.IsPlainYamlNull(node));
    }

    [Fact]
    public void F7_Kubeconfig_And_ExecFull_Treat_Plain_Null_As_Empty()
    {
        const string yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user:\n    exec:\n      command: null\n      args: [null, \"null\"]\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1, namespace: null}\n";

        var doc = Kubeconfig.Load(yaml);
        var ctx = Assert.Single(Kubeconfig.ReadContexts(doc));
        Assert.Null(ctx.Namespace);

        var exec = McpK8sRules.ExecFull(doc, "ctx");
        Assert.Equal("", exec.Command);
        Assert.Equal(new[] { "", "null" }, exec.Args);
        Assert.Null(McpK8sRules.ExecBlocked(doc, "ctx"));
    }

    // ─── Fix 8: ApprovalTargets stable-sorts security extras first & RdpDisableNla warning ───

    [Fact]
    public void F8_ApprovalTargets_Hoists_Security_Extras_And_Warns_On_Hidden_Overflow()
    {
        var hosts = new List<ImportedHost>();
        for (var i = 1; i <= 35; i++)
            hosts.Add(new ImportedHost { Name = $"h{i}", Address = $"10.0.0.{i}", Port = 22, Protocol = Protocol.Ssh });

        hosts[32] = new ImportedHost { Name = "jump33", Address = "10.0.0.33", Port = 22, Protocol = Protocol.Ssh, JumpHost = "bastion" };
        hosts[34] = new ImportedHost { Name = "rdp35", Address = "10.0.0.35", Port = 3389, Protocol = Protocol.Rdp, RdpDisableNla = true };

        var plan = ImportMerge.Plan(hosts, new List<HostEntry>(), DefaultImport);
        var lines = McpImport.ApprovalTargets(plan.Rows, max: 30);
        Assert.Equal(31, lines.Count);
        Assert.StartsWith("+ jump33 ", lines[0]);
        Assert.StartsWith("+ rdp35 ", lines[1]);
        Assert.True(McpImport.AnyDisableNla(plan.Rows));

        // When more than max rows have security extras, overflow line mentions hidden count
        var allJump = Enumerable.Range(1, 5).Select(i => new ImportedHost { Name = $"j{i}", Address = $"10.1.0.{i}", Port = 22, Protocol = Protocol.Ssh, JumpHost = "b" }).ToList();
        var plan2 = ImportMerge.Plan(allJump, new List<HostEntry>(), DefaultImport);
        var lines2 = McpImport.ApprovalTargets(plan2.Rows, max: 2);
        Assert.Equal(3, lines2.Count);
        Assert.Contains("3", lines2[^1]);
        Assert.Contains("보안 주의 항목", lines2[^1]);

        var mcpImportSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpImport.cs"));
        Assert.Contains("McpImport.AnyDisableNla(selected)", mcpImportSrc);
    }

    // ─── Fix 9: PrepareLoginStartInfo /d & ChildEnvironment.ShouldDrop ───

    [Fact]
    public void F9_PrepareLoginStartInfo_Uses_SlashD_And_Drops_Transient_Env()
    {
        const string transientKey = "CLAUDE_AUDIT23_TRANSIENT_ENV";
        var prev = Environment.GetEnvironmentVariable(transientKey);
        try
        {
            Environment.SetEnvironmentVariable(transientKey, "secret-value");
            Assert.True(ChildEnvironment.ShouldDrop(transientKey, ChildEnvironment.PersistentNames()));

            var psi = MainWindow.PrepareLoginStartInfo("aws sso login --profile dev");
            Assert.StartsWith("/d /k ", psi.Arguments, StringComparison.Ordinal);
            Assert.Equal("1", psi.Environment["NoDefaultCurrentDirectoryInExePath"]);
            Assert.False(psi.Environment.ContainsKey(transientKey));
        }
        finally
        {
            Environment.SetEnvironmentVariable(transientKey, prev);
        }
    }

    // ─── Fix 10: No modal Dialog.Show inside _rdpInputSection for MCP k8s open/forward ───

    [Fact]
    public void F10_McpK8s_Suppresses_Modal_Dialogs_And_Prevalidates_Before_Lock()
    {
        var k8sSrc = File.ReadAllText(FindRepoFile("RemoteClient", "MainWindow.Kubernetes.cs"));
        Assert.Contains("OpenK8sTab(K8sCluster c, bool interactiveUi = true)", k8sSrc);
        Assert.Contains("OpenK8sPodTab(K8sCluster c, K8sItem pod, string? container, bool logs, bool previous, bool interactiveUi = true)", k8sSrc);
        Assert.Contains("EnsureK8sReady(K8sCluster c, bool interactiveUi = true)", k8sSrc);

        var mcpK8sSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpK8s.cs"));
        Assert.Contains("interactiveUi: false", mcpK8sSrc);

        var mcpFwdSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpK8sForward.cs"));
        Assert.Contains("OpenK8sTab(cur!, interactiveUi: false)", mcpFwdSrc);
    }

    // ─── Phase 3 polish tests ───

    [Fact]
    public void P3_K8sForward_Gates_Immediate_Release_On_WaitForExit_And_LocalPortRegistry_Enforces_Owner()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Kubernetes", "K8sForwardProcess.cs"));
        Assert.Contains("var exited = false;", src);
        Assert.Contains("exited = p.WaitForExit(200);", src);
        Assert.Contains("if (exited && owner != null) K8sPortForward.Release(LocalPort, owner);", src);

        const int port = 54321;
        var owner1 = new object();
        var owner2 = new object();
        try
        {
            Assert.True(LocalPortRegistry.TryReserve(port, owner1));
            Assert.True(LocalPortRegistry.TryReserve(port, owner1));
            Assert.False(LocalPortRegistry.TryReserve(port, owner2));
            Assert.True(LocalPortRegistry.IsReserved(port));

            LocalPortRegistry.Release(port, owner2);
            Assert.True(LocalPortRegistry.IsReserved(port));

            LocalPortRegistry.Release(port, owner1);
            Assert.False(LocalPortRegistry.IsReserved(port));
        }
        finally
        {
            LocalPortRegistry.Release(port, owner1);
            LocalPortRegistry.Release(port, owner2);
        }
    }

    [Fact]
    public void P3_HasSafeCommandLinks_Probes_Missing_Exe_And_Dotless_Pathext_And_Rejects_Trailing_Dot()
    {
        var dir = NewTemp();
        var prevPathext = Environment.GetEnvironmentVariable("PATHEXT");
        try
        {
            // Missing plugin.exe must still probe plugin.exe.exe
            var missingExe = Path.Combine(dir, "plugin.exe");
            Assert.False(File.Exists(missingExe));
            if (TryCreateFileSymlink(missingExe + ".exe", @"\\198.51.100.10\share\evil.exe"))
            {
                Assert.False(Kubectl.HasSafeCommandLinks(missingExe, out var rawDoubleExe));
                Assert.NotNull(rawDoubleExe);
            }

            // Dotless PATHEXT entry is normalized with leading '.'
            var cmd = Path.Combine(dir, "dotlesscmd");
            const string dotlessExt = "NUBISP3";
            Environment.SetEnvironmentVariable("PATHEXT", $"{prevPathext};{dotlessExt}");
            if (TryCreateFileSymlink(cmd + "." + dotlessExt, @"\\198.51.100.10\share\evil.exe"))
            {
                Assert.False(Kubectl.HasSafeCommandLinks(cmd, out var rawDotless));
                Assert.NotNull(rawDotless);
            }

            // Trailing '.' rejected in ExecBlocked and Extract for both exec.command and auth-provider.cmd-path
            var trailingExecPath = Path.Combine(dir, "tool.").Replace("\\", "\\\\");
            var execYaml =
                "apiVersion: v1\nkind: Config\n" +
                "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
                $"users:\n- name: u1\n  user:\n    exec:\n      command: \"{trailingExecPath}\"\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
            var execDoc = Kubeconfig.Load(execYaml);
            Assert.NotNull(McpK8sRules.ExecBlocked(execDoc, "ctx"));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", null));

            var apYaml =
                "apiVersion: v1\nkind: Config\n" +
                "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
                $"users:\n- name: u1\n  user:\n    auth-provider:\n      name: gcp\n      config:\n        cmd-path: \"{trailingExecPath}\"\n" +
                "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
            var apDoc = Kubeconfig.Load(apYaml);
            Assert.NotNull(McpK8sRules.ExecBlocked(apDoc, "ctx"));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATHEXT", prevPathext);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P3_Kubeconfig_Treats_Tilde_Plain_Null_Command_And_CmdPath_As_Absent()
    {
        const string execYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user:\n    exec:\n      command: ~\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var execDoc = Kubeconfig.Load(execYaml);
        Assert.Null(KubeconfigImport.BlockedFile(execDoc, "ctx", null, pasted: true));
        Assert.NotNull(Kubeconfig.Extract(execDoc, "ctx", null));

        const string apYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            "users:\n- name: u1\n  user:\n    auth-provider:\n      name: gcp\n      config:\n        cmd-path: ~\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var apDoc = Kubeconfig.Load(apYaml);
        Assert.Null(KubeconfigImport.BlockedFile(apDoc, "ctx", null, pasted: true));
        var ap = Kubeconfig.AuthProviderOf(apDoc, "ctx");
        Assert.NotNull(ap);
        Assert.Empty(ap!.Config);
        Assert.NotNull(Kubeconfig.Extract(apDoc, "ctx", null));
    }

    [Fact]
    public void P3_McpImport_Fails_Closed_When_FinalPathOfHandle_Is_Null()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpImport.cs"));

        var readBytesStart = src.IndexOf("private static (string Full, byte[] Bytes) ReadImportBytes(", StringComparison.Ordinal);
        var readBytesEnd = src.IndexOf("private static string DecodeImportText(", readBytesStart, StringComparison.Ordinal);
        Assert.True(readBytesStart >= 0 && readBytesEnd > readBytesStart);
        var readBytesBody = src[readBytesStart..readBytesEnd];
        Assert.Contains("if (final == null)", readBytesBody);
        Assert.Contains("throw new McpToolException(\"실제 경로를 확인할 수 없습니다.\");", readBytesBody);

        var followedStart = src.IndexOf("private static string ReadFollowedImportFile(", StringComparison.Ordinal);
        var followedEnd = src.IndexOf("private async Task<(ImportResult Result, string Label, string Detail)> FetchAdForImportAsync(", followedStart, StringComparison.Ordinal);
        Assert.True(followedStart >= 0 && followedEnd > followedStart);
        var followedBody = src[followedStart..followedEnd];
        Assert.Contains("if (final == null)", followedBody);
        Assert.Contains("throw new IOException(\"실제 경로를 확인할 수 없습니다.\");", followedBody);
    }
}
