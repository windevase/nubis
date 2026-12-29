using System;
using System.IO;
using Xunit;

namespace Nubis.Tests;

public class Audit19ClaudeMcpTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static KubeconfigDoc LoadKube(string yaml) => Kubeconfig.Load(yaml);

    // ---------------------------------------------------------------- 1. ReadOnlyCommands.ReadAllow: option after positional operand

    [Theory]
    [InlineData("zgrep -e ^ /var/log/syslog -m /etc/shadow")]
    [InlineData("zgrep -e error /var/log/syslog --file=/etc/shadow")]
    [InlineData("awk 1 /var/log/syslog -F /etc/shadow")]
    [InlineData("head /var/log/syslog -n 5")]
    [InlineData("tail /var/log/syslog -n 10")]
    [InlineData("grep error /var/log/syslog --")]
    [InlineData("grep -e error /var/log/syslog -f /etc/shadow")]
    [InlineData("cd /var/log && zgrep --re error /var/log/syslog")]
    [InlineData("cd /var/log && zgrep --bi /var/log/syslog")]
    [InlineData("cd /var/log && grep --r error /var/log/syslog")]
    public void ShReadOperands_OptionAfterPositional_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Fact]
    public void ReadAllowedLinux_AmbiguousOptionMarker_RejectedWithCwd() =>
        Assert.False(ReadOnlyCommands.ReadAllowedLinux("\u0001ambiguous-option", "/var/log"));

    [Theory]
    [InlineData("zgrep -e error /var/log/syslog")]
    [InlineData("grep -e error -n /var/log/syslog")]
    [InlineData("grep -- -foo /var/log/syslog")]
    [InlineData("head -n 5 /var/log/syslog")]
    [InlineData("tail -n 10 /var/log/syslog")]
    [InlineData("awk -F: '{print $1}' /var/log/nginx/access.log")]
    public void ShReadOperands_OptionBeforePositional_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- 2. ReadOnlyCommands.ShTools: ShPsOk

    [Theory]
    [InlineData("ps -auxe")]
    [InlineData("ps -axe")]
    [InlineData("ps -auE")]
    [InlineData("ps -ue")]
    [InlineData("ps -u e")]
    [InlineData("ps -u ue")]
    [InlineData("ps -u we")]
    [InlineData("ps -a -ue")]
    [InlineData("ps -e x")]
    [InlineData("ps auxe-")]
    [InlineData("ps e-")]
    [InlineData("ps -p e")]
    [InlineData("ps -q e")]
    [InlineData("ps -s e")]
    [InlineData("ps -o pid,environ")]
    [InlineData("ps -O env")]
    [InlineData("ps axo env")]
    [InlineData("ps axO environ")]
    [InlineData("ps -C auxe")]
    [InlineData("ps -u oenviron")]
    [InlineData("ps -u axoenviron")]
    [InlineData("ps -u axo environ")]
    [InlineData("ps -e -u ax")]
    [InlineData("ps -e -u")]
    [InlineData("ps -ef -o pid,args")]
    public void ShPsOk_BypassVariants_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps aux")]
    [InlineData("ps -ef")]
    [InlineData("ps -eo pid,comm,args")]
    [InlineData("ps -u root")]
    [InlineData("ps -u deploy")]
    [InlineData("ps -u postgres")]
    [InlineData("ps -upostgres")]
    [InlineData("ps -C postgres")]
    [InlineData("ps -Cpostgres")]
    [InlineData("ps -u apache")]
    [InlineData("ps -C apache2")]
    [InlineData("ps -u ec2-user")]
    [InlineData("ps -C node")]
    [InlineData("ps -C dotnet")]
    [InlineData("ps -C nginx")]
    [InlineData("ps -C redis")]
    [InlineData("ps -C nginx -o pid,cmd")]
    [InlineData("ps -p 1 -o args")]
    [InlineData("ps -p 123,456")]
    [InlineData("ps axo pid,comm")]
    [InlineData("ps 1234")]
    [InlineData("ps aux --sort=-%mem")]
    public void ShPsOk_LegitimateCommands_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- 3. ReadOnlyCommands.PowerShellPipe: PsProjectedBefore & PsSecretPropParts

    [Theory]
    [InlineData("Get-Process | Group-Object Name | Select-Object Name | ConvertTo-Json")]
    [InlineData("Get-Process | Group-Object Name | Sort-Object Count | Select-Object Name, Count | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Name | Group-Object Name | ConvertTo-Json")]
    [InlineData("Get-Process | Group-Object Name | ConvertTo-Json")]
    [InlineData("Get-Module | Select-Object ExportedFunctions")]
    [InlineData("Get-Module | Select-Object ExportedCommands")]
    [InlineData("Get-Module | Select-Object ExportedWorkflows")]
    [InlineData("Get-Module | Select-Object ExportedVariables")]
    [InlineData("Get-Module | Select-Object OnRemove")]
    [InlineData("Get-Module | Select-Object SessionState")]
    [InlineData("Get-Module | Select-Object PrivateData")]
    [InlineData("Get-Module | Select-Object NestedModules")]
    [InlineData("Get-Module | Select-Object RequiredModules")]
    public void PsPipeline_GroupObjectBypassAndSecretModuleProps_Rejected(string cmd) =>
        Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-Process | Select-Object Name | Group-Object Name | Select-Object Name, Count | ConvertTo-Json")]
    [InlineData("Get-Process | Group-Object Name | Measure-Object | ConvertTo-Json")]
    [InlineData("Get-Process | Group-Object Name | Sort-Object Count -Descending")]
    [InlineData("Get-Process | Where-Object CPU -gt 1 | Select-Object Name | ConvertTo-Json")]
    public void PsPipeline_SafeProjectedPipelines_Allowed(string cmd) =>
        Assert.True(Ps(cmd), cmd);

    // ---------------------------------------------------------------- 4. McpK8sRules: colon/delimiter tokens & non-qualified command paths

    [Theory]
    [InlineData(@"-File:\\198.51.100.10\share\script.ps1")]
    [InlineData(@"--opt:file:///C:/secret")]
    [InlineData(@"-File:""\\198.51.100.10\share\script.ps1""")]
    [InlineData(@"--opt=https://safe.example/cb?next=\\198.51.100.10\share")]
    [InlineData(@"a=1,b=file:///C:/secret")]
    [InlineData(@"foo --bar=\\198.51.100.10\share")]
    [InlineData("p:file:/C:/secret")]
    public void ExecBlocked_ColonAndDelimiterUnsafeArg_Rejected(string arg)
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

    [Theory]
    [InlineData("--issuer=https://issuer.example.com")]
    [InlineData("https://issuer.example.com:8443/oidc")]
    [InlineData(@"--config=C:\tools\cfg.json")]
    public void ExecBlocked_SafeHttpAndDriveArgs_Allowed(string arg)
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
        Assert.Null(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx"));
    }

    [Theory]
    [InlineData("C:plugin.exe")]
    [InlineData(@"\tools\plugin.exe")]
    [InlineData("/tools/plugin.exe")]
    [InlineData("~/bin/plugin")]
    public void ExecBlocked_NonQualifiedCommandPath_Rejected(string command)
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
                  command: '{{command}}'
            """;
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx"));
    }

    [Theory]
    [InlineData("C:plugin.exe")]
    [InlineData(@"\tools\plugin.exe")]
    [InlineData("~/bin/plugin")]
    [InlineData("./evil.exe")]
    [InlineData(@"bin\evil.exe")]
    [InlineData(@"..\evil.exe")]
    public void ExecBlocked_AuthProviderNonQualifiedCmdPath_Rejected(string cmdPath)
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
                auth-provider:
                  name: gcp
                  config:
                    cmd-path: '{{cmdPath}}'
            """;
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadKube(yaml), "ctx"));
    }

    // ---------------------------------------------------------------- 5. McpHelpers.IsSafeExecutableSearchDir & 6. MainWindow.FindClaudeInDirs

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative\\dir")]
    [InlineData(@".\bin")]
    [InlineData(@"\\198.51.100.10\share\bin")]
    [InlineData("//198.51.100.10/share/bin")]
    [InlineData(@"\\?\C:\tools")]
    [InlineData(@"\\.\pipe\test")]
    [InlineData(@"\??\C:\tools")]
    [InlineData("/??/C:/tools")]
    [InlineData("file:///C:/tools")]
    [InlineData(@"""\\198.51.100.10\share\bin""")]
    public void IsSafeExecutableSearchDir_UnsafeDirs_Rejected(string? raw)
    {
        Assert.False(McpHelpers.IsSafeExecutableSearchDir(raw, out _));
    }

    [Fact]
    public void IsSafeExecutableSearchDir_QualifiedLocalDir_Allowed()
    {
        var dir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        Assert.True(McpHelpers.IsSafeExecutableSearchDir($"  \"{dir}\"  ", out var clean));
        Assert.Equal(dir, clean);
    }

    [Fact]
    public void FindClaudeInDirs_SkipsUnsafeAndFindsLocalExe()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "nubis-audit19-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var exe = Path.Combine(tmp, "claude.exe");
        File.WriteAllText(exe, "");
        try
        {
            var found = MainWindow.FindClaudeInDirs(new[]
            {
                @"\\198.51.100.10\share\bin",
                @"\\?\C:\tools",
                "file:///C:/tools",
                "relative",
                tmp,
            });
            Assert.Equal(exe, found);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
