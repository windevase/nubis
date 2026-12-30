using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Nubis.Tests;

public class Audit24ClaudeMcpTests
{
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);
    private static bool ShTerm(string cmd) => ReadOnlyCommands.IsReadOnlyForTerminal(cmd, CommandShell.Sh);

    private static string FindRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found: " + Path.Combine(parts));
    }

    private static KubeconfigDoc LoadWithExecOrAuthProvider(string? execCommand = null, string? apCmdPath = null, bool rawApCmdPath = false)
    {
        var execBlock = execCommand != null
            ? "    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n      command: \"" +
              execCommand.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n"
            : "";
        var apBlock = apCmdPath != null
            ? "    auth-provider:\n      name: oidc\n      config:\n        cmd-path: " +
              (rawApCmdPath ? apCmdPath : "\"" + apCmdPath.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"") + "\n"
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

    // ─── Fix 1: reopen_closed_tab non-interactive path under _rdpInputSection ───

    [Fact]
    public void Fix1_ReopenClosedTab_UsesNonInteractiveMode_FromMcp()
    {
        var mcpSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpSessions.cs"));
        var tabSrc = File.ReadAllText(FindRepoFile("RemoteClient", "MainWindow.TabHistory.cs"));

        Assert.Contains("ReopenClosedTab(interactiveUi: false);", mcpSrc);
        Assert.Contains("private void ReopenClosedTab() => ReopenClosedTab(interactiveUi: true);", tabSrc);
        Assert.Contains("private void ReopenClosedTab(bool interactiveUi)", tabSrc);
        Assert.Contains("OpenK8sTab(c, interactiveUi)", tabSrc);
        Assert.Contains("ConnectCore(host, e.UsePublic)", tabSrc);
        Assert.Contains("throw new McpToolException(", tabSrc);
    }

    // ─── Fix 2: ulimit attached resource-limit values ───

    [Theory]
    [InlineData("ulimit -f0")]
    [InlineData("ulimit -t1")]
    [InlineData("ulimit -n4")]
    [InlineData("ulimit -csoft")]
    [InlineData("ulimit -funlimited")]
    [InlineData("ulimit -SHn4")]
    [InlineData("ulimit -u10")]
    [InlineData("ulimit -")]
    [InlineData("ulimit --")]
    [InlineData("ulimit -aH")]
    [InlineData("ulimit -n 1024")]
    public void Fix2_Ulimit_AttachedOrInvalidValues_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ulimit -a")]
    [InlineData("ulimit -n")]
    [InlineData("ulimit -S")]
    [InlineData("ulimit -H")]
    [InlineData("ulimit -SH")]
    [InlineData("ulimit -Sn")]
    [InlineData("ulimit -Hn")]
    [InlineData("ulimit -SHa")]
    public void Fix2_Ulimit_QueryFlags_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── Fix 3: jq strict option/operand walker & stdin-hang ───

    [Theory]
    [InlineData("jq \"-0, .\" /var/log/syslog")]
    [InlineData("jq \"-.a, .\" /var/log/syslog")]
    [InlineData("jq --arg a -n .")]
    [InlineData("jq -n input")]
    [InlineData("jq -n inputs")]
    [InlineData("jq -n '[1,2,3][input:2]'")]
    [InlineData("jq -n '.[inputs:]'")]
    [InlineData("jq -n '\"abc\"[0 + input : 2]'")]
    [InlineData("jq -n input -")]
    [InlineData("jq -n '1+1' -")]
    [InlineData("jq -f /var/log/prog.jq /var/log/syslog")]
    [InlineData("jq -L /var/log '.' /var/log/syslog")]
    [InlineData("jq --indent=2 '.' /var/log/syslog")]
    [InlineData("jq --indent 8 '.' /var/log/syslog")]
    [InlineData("jq --unknown '.' /var/log/syslog")]
    [InlineData("jq '.' -r /var/log/syslog")]
    public void Fix3_Jq_UnsafeOrStdinHang_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("jq -n '{input: 1}'")]
    [InlineData("jq -n '.input'")]
    [InlineData("jq -n -- '1+1'")]
    [InlineData("jq -n --indent 2 '{a: 1}'")]
    [InlineData("jq -n --arg k v '{k: $k}'")]
    [InlineData("jq -n --argjson k 1 '{k: $k}'")]
    [InlineData("jq -r '.a' /var/log/x.json.log")]
    [InlineData("jq -n -r '\"a\"'")]
    [InlineData("jq -nr '\"a\"'")]
    [InlineData("jq --raw-output '.a' /var/log/x.json.log")]
    [InlineData("jq --raw-output0 '.a' /var/log/x.json.log")]
    [InlineData("jq -n --binary '\"a\"'")]
    public void Fix3_Jq_SafeForms_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── Fix 4: ShWaitsStdin checks AmbiguousOptionMarker ───

    [Theory]
    [InlineData("wc /var/log/syslog -l -")]
    [InlineData("wc --total only")]
    [InlineData("cksum /var/log/syslog -a sha256 -")]
    [InlineData("cksum --t /var/log/syslog")]
    [InlineData("cksum --t /var/log/syslog -")]
    public void Fix4_ShWaitsStdin_AmbiguousOptionWithStdin_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Fact]
    public void Fix4_ShWaitsStdin_WcTotalWithFile_Allowed() =>
        Assert.True(Sh("wc --total only /var/log/syslog"));

    // ─── Fix 5: IsReadOnlyForTerminal rejects unpiped dmesg -H / --human ───

    [Theory]
    [InlineData("dmesg -H")]
    [InlineData("dmesg --human")]
    [InlineData("dmesg --hu")]
    [InlineData("dmesg -H -l --nopager")]
    [InlineData("dmesg -H -- --nopager")]
    [InlineData("dmesg -H --nopager --unknown-opt")]
    public void Fix5_DmesgPager_BlockedInTerminal(string cmd) =>
        Assert.False(ShTerm(cmd), cmd);

    [Theory]
    [InlineData("dmesg -HP")]
    [InlineData("dmesg -H --nopager")]
    [InlineData("dmesg -H -l err --nopager")]
    [InlineData("dmesg -H | tail -n 20")]
    [InlineData("dmesg -H | head -n 20")]
    [InlineData("dmesg -T")]
    public void Fix5_DmesgNoPagerOrPiped_AllowedInTerminal(string cmd) =>
        Assert.True(ShTerm(cmd), cmd);

    [Fact]
    public void Fix5_DmesgHuman_StillAllowedNonTerminal()
    {
        Assert.True(Sh("dmesg -H"));
    }

    // ─── Fix 6: McpK8sRules.ExecBlocked rejects leading/trailing whitespace & literal quotes ───

    [Theory]
    [InlineData(" aws")]
    [InlineData("aws ")]
    [InlineData(" \"aws\"")]
    [InlineData("\"aws\"")]
    [InlineData("'aws'")]
    [InlineData("C:\\tools\\\"aws\".exe")]
    [InlineData(" C:\\tools\\aws.exe")]
    [InlineData("C:\\tools\\aws.exe ")]
    public void Fix6_ExecBlocked_WhitespaceOrQuotes_ExecCommand_Rejected(string command) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadWithExecOrAuthProvider(execCommand: command), "ctx"));

    [Theory]
    [InlineData(" aws")]
    [InlineData("aws ")]
    [InlineData("\"aws\"")]
    [InlineData("'aws'")]
    [InlineData(" C:\\tools\\aws.exe")]
    [InlineData("C:\\tools\\aws.exe ")]
    public void Fix6_ExecBlocked_WhitespaceOrQuotes_AuthProviderCmdPath_Rejected(string cmdPath) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadWithExecOrAuthProvider(apCmdPath: cmdPath), "ctx"));

    [Fact]
    public void Fix6_ExecBlocked_PlainNullAuthProviderCmdPath_Allowed()
    {
        Assert.Null(McpK8sRules.ExecBlocked(LoadWithExecOrAuthProvider(apCmdPath: "null", rawApCmdPath: true), "ctx"));
        Assert.Null(McpK8sRules.ExecBlocked(LoadWithExecOrAuthProvider(apCmdPath: "~", rawApCmdPath: true), "ctx"));
    }
}
