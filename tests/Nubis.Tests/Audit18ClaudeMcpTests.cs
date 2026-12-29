using System;
using System.IO;
using Xunit;

namespace Nubis.Tests;

public class Audit18ClaudeMcpTests
{
    private static readonly string FakeDataDir = Path.Combine(Path.GetTempPath(), "nubis-audit18-data");
    private static readonly string FakeRootDir = Path.Combine(Path.GetTempPath(), "nubis-audit18-root");
    private static readonly string FakeSshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    // ---------------------------------------------------------------- FINDING-08: Windows OpenSSH SFTP /C:/...

    [Theory]
    [InlineData("/C:/Windows/Logs/CBS/CBS.log", false)]
    [InlineData("C:/Windows/Logs/CBS/CBS.log", false)]
    [InlineData("/C:/Users/admin/.ssh/id_rsa", true)]
    [InlineData("/C:/Windows/System32/config/SAM", true)]
    [InlineData("/C:/Windows/Logs/CBS/CBS.log:Zone.Identifier", true)]
    [InlineData("/C:/Users/ADMIN~1/Logs/app.log", true)]
    [InlineData("//C:/Windows/Logs/CBS/CBS.log", true)]
    public void IsSensitiveRemotePath_WindowsSftpDrivePrefix(string path, bool expected) =>
        Assert.Equal(expected, McpHelpers.IsSensitiveRemotePath(path));

    [Theory]
    [InlineData("C:/Windows/Logs/CBS/CBS.log", "/C:/Windows/Logs/CBS/CBS.log", false)]
    [InlineData("/C:/tmp/link", "/C:/Users/admin/.ssh/id_rsa", true)]
    [InlineData("/C:/tmp/link", "/C:/Windows/System32/config/SAM", true)]
    [InlineData("/C:/tmp/link", "/C:/Windows/Logs/CBS/CBS.log:Zone.Identifier", true)]
    [InlineData("/C:/tmp/link", "/C:/Users/ADMIN~1/Logs/app.log", true)]
    public void NeedsRealPathApproval_WindowsSftpDrivePrefix(string requested, string real, bool expected) =>
        Assert.Equal(expected, McpSftpRules.NeedsRealPathApproval(requested, real));

    // ---------------------------------------------------------------- FINDING-04: Terminal auto-approve rejects cd

    [Theory]
    [InlineData("cd /dev", false)]
    [InlineData("cd /var/log && tail -n 10 syslog", false)]
    [InlineData("tail -n 10 /var/log/syslog", true)]
    public void CanAutoApproveTerminalInput_UsesTerminalReadOnlyCheck(string command, bool expected) =>
        Assert.Equal(expected, McpHelpers.CanAutoApproveTerminalInput(
            settingOn: true,
            text: command,
            pressEnter: true,
            atPrompt: true,
            isReadOnly: t => ReadOnlyCommands.IsReadOnlyForTerminal(t, CommandShell.Sh)));

    // ---------------------------------------------------------------- CKI-01: Mixed-slash NT device paths

    [Theory]
    [InlineData(@"\??/UNC/198.51.100.10/share/ca.crt")]
    [InlineData(@"/??\UNC\198.51.100.10\share\ca.crt")]
    [InlineData(@"\??/pipe/test")]
    public void BlockedReferencedFile_MixedSlashDevicePrefix_Rejected(string path) =>
        Assert.NotNull(McpK8sRules.BlockedReferencedFile(path, FakeDataDir, FakeRootDir, FakeSshDir));

    // ---------------------------------------------------------------- CKI-03: Kubeconfig exec / auth-provider / baseDir

    private static KubeconfigDoc LoadKube(string yaml) => Kubeconfig.Load(yaml);

    [Theory]
    [InlineData(@"--config=\\198.51.100.10\share\cfg")]
    [InlineData("--config=file:///C:/x")]
    [InlineData(@"--config=""\\198.51.100.10\share\cfg""")]
    [InlineData(@"--kubeconfig=C:\safe;\\198.51.100.10\share\cfg")]
    public void ExecBlocked_UnsafeArgFlagValue_Rejected(string arg)
    {
        var yaml = $$"""
            apiVersion: v1
            kind: Config
            contexts:
            - name: ctx
              context:
                cluster: c
                user: u
            clusters:
            - name: c
              cluster:
                server: https://example.com
            users:
            - name: u
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: aws
                  args:
                  - '{{arg}}'
            """;
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx"));
    }

    [Fact]
    public void ExecBlocked_EnvSemicolonListWithUnc_Rejected()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            contexts:
            - name: ctx
              context:
                cluster: c
                user: u
            clusters:
            - name: c
              cluster:
                server: https://example.com
            users:
            - name: u
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: aws
                  env:
                  - name: PATH
                    value: 'C:\bin;\\198.51.100.10\share'
            """;
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx"));
    }

    [Theory]
    [InlineData(@"""\\198.51.100.10\share\x""")]
    [InlineData(@"--config=\\198.51.100.10\share\cfg")]
    [InlineData("--config=file:///C:/x")]
    public void ExecBlocked_AuthProviderCmdArgsUnsafe_Rejected(string cmdArgs)
    {
        var escaped = cmdArgs.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var yaml = $$"""
            apiVersion: v1
            kind: Config
            contexts:
            - name: ctx
              context:
                cluster: c
                user: u
            clusters:
            - name: c
              cluster:
                server: https://example.com
            users:
            - name: u
              user:
                auth-provider:
                  name: gcp
                  config:
                    cmd-path: gcloud
                    cmd-args: "{{escaped}}"
            """;
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx"));
    }

    [Fact]
    public void ExecBlocked_RelativeCommandWithUncBaseDir_Rejected()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            contexts:
            - name: ctx
              context:
                cluster: c
                user: u
            clusters:
            - name: c
              cluster:
                server: https://example.com
            users:
            - name: u
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: ./plugin.exe
            """;
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx", baseDir: @"\\198.51.100.10\share"));
    }

    [Fact]
    public void ExecBlocked_RelativeCommandWithLongBaseDir_Rejected()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            contexts:
            - name: ctx
              context:
                cluster: c
                user: u
            clusters:
            - name: c
              cluster:
                server: https://example.com
            users:
            - name: u
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: ./plugin.exe
            """;
        var longDir = @"C:\" + new string('a', 310);
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx", max: 300, baseDir: longDir));
    }

    [Fact]
    public void ExecBlocked_RelativeCommandWithSafeShortBaseDir_Allowed()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            contexts:
            - name: ctx
              context:
                cluster: c
                user: u
            clusters:
            - name: c
              cluster:
                server: https://example.com
            users:
            - name: u
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: ./plugin.exe
                  args:
                  - --token=abc123
            """;
        Assert.Null(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx", max: 300, baseDir: @"C:\tools"));
    }
}
