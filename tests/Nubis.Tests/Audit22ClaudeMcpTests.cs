using System;
using System.IO;
using Xunit;

namespace Nubis.Tests;

public class Audit22ClaudeMcpTests
{
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);

    private static KubeconfigDoc LoadExec(string? arg = null, string? envName = null, string? envValue = null, string? apKey = null, string? apValue = null)
    {
        var argsBlock = arg != null
            ? "      args:\n      - \"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n"
            : "";
        var envBlock = envName != null
            ? $"      env:\n      - name: {envName}\n        value: \"" + (envValue ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n"
            : "";
        var apBlock = apKey != null
            ? $"    auth-provider:\n      name: oidc\n      config:\n        {apKey}: \"" + (apValue ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n"
            : "";
        var execBlock = arg != null || envName != null
            ? "    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n      command: aws\n" + argsBlock + envBlock
            : "";
        return Kubeconfig.Load(
            "apiVersion: v1\n" +
            "kind: Config\n" +
            "contexts:\n" +
            "- name: ctx\n" +
            "  context:\n" +
            "    cluster: c\n" +
            "    user: u\n" +
            "clusters:\n" +
            "- name: c\n" +
            "  cluster:\n" +
            "    server: https://example.com\n" +
            "users:\n" +
            "- name: u\n" +
            "  user:\n" +
            execBlock + apBlock);
    }

    // ─── Fix 1: McpK8sRules embedded UNC / device / file: bypass ───

    [Theory]
    [InlineData(@"-r\\198.51.100.10\share\preload.js")]
    [InlineData(@"@\\198.51.100.10\share\vmargs")]
    [InlineData(@"-ffile:///etc/passwd")]
    [InlineData(@"/ffile://198.51.100.10/share/x")]
    [InlineData(@"foo\??\C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"foo/??/UNC/198.51.100.10/share")]
    [InlineData(@"foo\??/C:/Windows/win.ini")]
    [InlineData(@"foo/??\C:\Windows\win.ini")]
    [InlineData(@"--cfg=C:\a\\b")]
    [InlineData(@"prefix//198.51.100.10/share")]
    [InlineData(@"prefix\/198.51.100.10/share")]
    [InlineData(@"prefix/\198.51.100.10/share")]
    public void Fix1_ExecArgs_EmbeddedUncDeviceOrFileUrl_Rejected(string arg) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExec(arg: arg), "ctx"));

    [Theory]
    [InlineData("NODE_OPTIONS", @"-r\\198.51.100.10\share\preload.js")]
    [InlineData("JAVA_TOOL_OPTIONS", @"@\\198.51.100.10\share\vmargs")]
    [InlineData("CUSTOM_FILE", @"-ffile:///etc/passwd")]
    [InlineData("CUSTOM_NT", @"foo\??\UNC\198.51.100.10\share")]
    public void Fix1_ExecEnv_EmbeddedUncDeviceOrFileUrl_Rejected(string name, string value) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExec(envName: name, envValue: value), "ctx"));

    [Theory]
    [InlineData("cmd-args", @"-r\\198.51.100.10\share\preload.js")]
    [InlineData("idp-issuer-url", @"file:///etc/passwd")]
    [InlineData("extra", @"@\\198.51.100.10\share\vmargs")]
    public void Fix1_AuthProvider_EmbeddedUncDeviceOrFileUrl_Rejected(string key, string value) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExec(apKey: key, apValue: value), "ctx"));

    [Theory]
    [InlineData("--profile:prod")]
    [InlineData(@"--token-file:C:\tools\token")]
    [InlineData(@"-cC:\tools\cfg.json")]
    [InlineData("https://issuer.example.com:8443/oidc")]
    [InlineData("http://localhost:8080/callback")]
    public void Fix1_ExecArgs_SafeValues_Allowed(string arg) =>
        Assert.Null(McpK8sRules.ExecBlocked(LoadExec(arg: arg), "ctx"));

    // ─── Fix 2: BSD/macOS grep --include-dir & space-separated --context & unknown long options ───

    [Theory]
    [InlineData("grep --context 2 error /var/log/syslog")]
    [InlineData("grep -r --context 2 error /var/log")]
    [InlineData("grep -r --include-dir logs error /etc")]
    [InlineData("grep --unknown-opt foo /var/log/syslog")]
    [InlineData("grep -r --unknown-opt foo /var/log")]
    [InlineData("grep --inclu foo /var/log/syslog")]
    [InlineData("awk --unknown-opt '{print}' /var/log/syslog")]
    [InlineData("jq --unknown-opt '.' /var/log/syslog")]
    [InlineData("grep -C 2 error /var/log/syslog")]
    public void Fix2_BsdGrepAndUnknownLongOptions_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("grep --context=2 error /var/log/syslog")]
    [InlineData("grep -C2 error /var/log/syslog")]
    [InlineData("grep --include '*.log' error /var/log/syslog")]
    [InlineData("grep --include=*.log error /var/log/syslog")]
    [InlineData("grep --include-dir=logs error /var/log/syslog")]
    [InlineData("grep --include-dir logs error /var/log/syslog")]
    [InlineData("grep -r --include-dir logs error /var/log")]
    public void Fix2_SafeGrepForms_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("grep --include-dir /etc/shadow error /var/log/syslog")]
    [InlineData("grep --include-dir=. /etc/shadow")]
    [InlineData("grep -r --include-dir=. error /etc")]
    public void Fix2_IncludeDir_SecretPath_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    // ─── Fix 3: McpSftpRules.NeedsRealPathApproval (sudo / manual mode & Windows drive paths) ───

    [Fact]
    public void Fix3_NeedsRealPathApproval_ManualOrSudo_FlagsAnyRedirect()
    {
        Assert.True(McpSftpRules.NeedsRealPathApproval("/var/log/link.log", "/var/log/other.log", requireAllRedirects: true));
        Assert.False(McpSftpRules.NeedsRealPathApproval("/var/log/link.log", "/var/log/other.log", requireAllRedirects: false));
        Assert.True(McpSftpRules.NeedsRealPathApproval("/var/log/link.log", "/etc/shadow", requireAllRedirects: false));
        Assert.False(McpSftpRules.NeedsRealPathApproval("/var/log/app.log", "/var/log/app.log/", requireAllRedirects: true));
    }

    [Fact]
    public void Fix3_NeedsRealPathApproval_NormalizesRelativeAndWindowsDrivePaths()
    {
        Assert.False(McpSftpRules.NeedsRealPathApproval("logs/app.log", "/home/u/logs/app.log", requireAllRedirects: true, workingDirectory: "/home/u"));
        Assert.True(McpSftpRules.NeedsRealPathApproval("logs/app.log", "/opt/other/app.log", requireAllRedirects: true, workingDirectory: "/home/u"));
        Assert.False(McpSftpRules.NeedsRealPathApproval("C:/Users/u/a/../b.log", "/c:/Users/u/b.log", requireAllRedirects: true));
        Assert.False(McpSftpRules.NeedsRealPathApproval("/c:/Users/u/app.log", "C:/Users/u/app.log", requireAllRedirects: true));
        Assert.True(McpSftpRules.NeedsRealPathApproval("C:/Users/u/app.log", "/C:/Windows/win.ini", requireAllRedirects: true));
    }

    // ─── Phase 3: McpK8sRules.ExecBlocked & Kubeconfig.Extract block junction/symlink exec commands ───

    [Fact]
    public void P3_ExecBlocked_And_Extract_Reject_Junction_To_VolumeGuid()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit22-p3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var junc = Path.Combine(dir, "vol-junc");
        var juncCreated = false;
        try
        {
            var volGuid = Audit22CloudK8sImportTests.GetSystemVolumeGuid(dir);
            if (volGuid == null) return;
            juncCreated = Audit22CloudK8sImportTests.TryCreateJunction(junc, volGuid);
            if (!juncCreated) return;

            var cmdPath = Path.Combine(junc, "tools", "kubelogin.exe");
            var yaml =
                "apiVersion: v1\nkind: Config\n" +
                "contexts:\n- name: ctx\n  context:\n    cluster: c\n    user: u\n" +
                "clusters:\n- name: c\n  cluster:\n    server: https://example.com\n" +
                "users:\n- name: u\n  user:\n    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n" +
                $"      command: \"{cmdPath.Replace("\\", "\\\\")}\"\n";
            var doc = Kubeconfig.Load(yaml);

            Assert.NotNull(McpK8sRules.ExecBlocked(doc, "ctx"));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(doc, "ctx", dir));

            // Relative exec.command resolving through the junction
            var relYaml =
                "apiVersion: v1\nkind: Config\n" +
                "contexts:\n- name: ctx\n  context:\n    cluster: c\n    user: u\n" +
                "clusters:\n- name: c\n  cluster:\n    server: https://example.com\n" +
                "users:\n- name: u\n  user:\n    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n" +
                "      command: \"vol-junc/tools/kubelogin.exe\"\n";
            var relDoc = Kubeconfig.Load(relYaml);
            Assert.NotNull(McpK8sRules.ExecBlocked(relDoc, "ctx", baseDir: dir));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(relDoc, "ctx", dir));

            // auth-provider.config.cmd-path pointing through the junction
            var apYaml =
                "apiVersion: v1\nkind: Config\n" +
                "contexts:\n- name: ctx\n  context:\n    cluster: c\n    user: u\n" +
                "clusters:\n- name: c\n  cluster:\n    server: https://example.com\n" +
                "users:\n- name: u\n  user:\n    auth-provider:\n      name: gcp\n      config:\n" +
                $"        cmd-path: \"{cmdPath.Replace("\\", "\\\\")}\"\n";
            var apDoc = Kubeconfig.Load(apYaml);
            Assert.NotNull(McpK8sRules.ExecBlocked(apDoc, "ctx"));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", dir));
        }
        finally
        {
            if (juncCreated)
                try { Directory.Delete(junc, recursive: false); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
