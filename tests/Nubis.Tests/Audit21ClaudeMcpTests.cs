using Xunit;

namespace Nubis.Tests;

public class Audit21ClaudeMcpTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);

    private static KubeconfigDoc LoadExecArg(string arg) =>
        Kubeconfig.Load(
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
            "    exec:\n" +
            "      apiVersion: client.authentication.k8s.io/v1beta1\n" +
            "      command: aws\n" +
            "      args:\n" +
            "      - \"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"\n");

    // ---------------------------------------------------------------- 1. GNU grep --context

    [Theory]
    [InlineData("grep -r -E --context 2 '/var/log/|.'")]
    [InlineData("grep -r -E --cont 2 '/var/log/|.'")]
    [InlineData("grep --context 2 app.log")]
    [InlineData("zgrep --context 2 error /var/log/syslog")]
    [InlineData("grep --context 2 error /var/log/syslog")]
    [InlineData("grep -C 2 error /var/log/syslog")]
    public void GrepContext_Audit21Misclassified_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("grep --context=2 error /var/log/syslog")]
    [InlineData("grep -C2 error /var/log/syslog")]
    [InlineData("zgrep --context=2 error /var/log/syslog.1.gz")]
    public void GrepContext_Audit21Legitimate_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- 2. GlobToRegex bracket expressions

    [Theory]
    [InlineData("cat /var/log/id_rs[a+x]")]
    [InlineData("cat /var/log/.en[v+x]")]
    [InlineData("cat /var/log/id_rs[[:alpha:]]")]
    [InlineData("grep -r error /var/log/.[.+x]")]
    [InlineData("cat /sys/kernel/d[e+x]bug/sched")]
    [InlineData("cat /sys/[f+x]irmware/dmi/tables/DMI")]
    [InlineData("cat /var/log/id_rs[z-a]")]
    [InlineData("cat /var/log/id_r[[=s][a=]")]
    [InlineData("cat /var/log/id_rs[[=aa=]")]
    [InlineData("cat /var/log/.en[[=vv=]")]
    [InlineData("grep -r error /var/log/[[=.][.=]")]
    [InlineData("grep -r error /var/log/[[=..=][[=..=]")]
    [InlineData("cat [[=a-z][a-z=]*")]
    [InlineData("cat /var/log/[[=i]d_r[s=][a]")]
    public void GlobBracket_Audit21ShBypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData(@"Get-Content 'C:\Windows\Logs\id_rs[a+x]'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\.en[v+x]'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\id_rs[!a]'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\id_rs[^a]'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\id_r[[=s][a=]'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\id_r[[.s][a.]'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\*' -Include 'id_`rsa'")]
    [InlineData(@"Get-Content 'C:\Windows\Logs\*' -Include 'id_rs[`]a]'")]
    public void GlobBracket_Audit21PsBypasses_Rejected(string cmd) =>
        Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("cat /var/log/app[z-a].log")]
    [InlineData("cat /var/log/app[a-_].log")]
    public void GlobBracket_Audit21InvalidRanges_DoNotThrow(string cmd)
    {
        var ex = Record.Exception(() => Sh(cmd));
        Assert.Null(ex);
    }

    // ---------------------------------------------------------------- 3. McpK8sRules '+' scheme boundary

    [Theory]
    [InlineData(@"smb+http://198.51.100.10/x:\\198.51.100.10\share")]
    [InlineData(@"git+https://198.51.100.10/x:\\198.51.100.10\share")]
    [InlineData(@"smb+http://198.51.100.10/share")]
    [InlineData(@"git+https://198.51.100.10/share")]
    [InlineData(@"C:\dir\http://198.51.100.10/share")]
    public void ExecBlocked_Audit21PlusSchemeBoundary_Rejected(string arg) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExecArg(arg), "ctx"));

    // ---------------------------------------------------------------- 4. McpSftpRules.ParentCanonChanged

    [Theory]
    [InlineData("/", null, null, false)]
    [InlineData("///", null, null, false)]
    [InlineData("/", "/other", null, false)]
    [InlineData("/var/log", "/var/log", "/var/log", false)]
    [InlineData("/srv/link", "/data/a/", "/data/a", false)]
    [InlineData("/srv/link", "/data/a", "/data/b", true)]
    [InlineData("/srv/link", "/data/a", null, true)]
    [InlineData("/srv/link", null, "/data/a", true)]
    public void ParentCanonChanged_Audit21Cases(string parentPath, string? expected, string? actual, bool changed) =>
        Assert.Equal(changed, McpSftpRules.ParentCanonChanged(parentPath, expected, actual));
}
