using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// Audit 27 — Claude &amp; MCP 보안 수정 회귀 테스트:
/// 1) rpm 옵션-값 desync, 2) pip/pip3 --python·--cache-dir·--root-user-action·--config-settings,
/// 3) FreeBSD --libxo 전역 차단, 4) grep -X / 분리된 -C 및 sort -R / 분리된 -S,
/// 5) McpK8sRules.ClusterStaleReason 의 AuthKind·ProtectedKubeconfig 검사,
/// 6) CmdSafeVars 축소 및 netstat '%', 7) McpSftpRules.LocalPathListProblem 대소문자 동일 경로.
/// </summary>
public class Audit27ClaudeMcpTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool ShTerm(string c) => ReadOnlyCommands.IsReadOnlyForTerminal(c, CommandShell.Sh);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);

    // ---------------------------------------------------------------- Fix 1: rpm option-value desync

    [Theory]
    [InlineData("rpm --qf -q -i foo.rpm")]
    [InlineData("rpm --qf --query -i foo.rpm")]
    [InlineData("rpm --queryformat -q -i foo.rpm")]
    [InlineData("rpm --queryformat --query -i foo.rpm")]
    [InlineData("rpm --whatprovides -q -i foo.rpm")]
    [InlineData("rpm --whatrequires -q -i foo.rpm")]
    [InlineData("rpm --qf -qa -i foo.rpm")]
    [InlineData("rpm -q --qf")]
    [InlineData("rpm -q --queryformat")]
    [InlineData("rpm -q --whatprovides")]
    [InlineData("rpm -q --whatrequires")]
    [InlineData("rpm -q --whatprovides '--pipe=id' bash")]
    [InlineData("rpm -q --whatrequires -e bash")]
    [InlineData("rpm -i foo.rpm")]
    public void Fix1_Rpm_OptionValueDesync_Rejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Theory]
    [InlineData("rpm -qa")]
    [InlineData("rpm -qi nginx")]
    [InlineData("rpm -q bash")]
    [InlineData("rpm --query bash")]
    [InlineData("rpm -q --qf '%{NAME}\\n' bash")]
    [InlineData("rpm -q --queryformat '%{NAME}' bash")]
    [InlineData("rpm -q --queryformat='%{NAME}' bash")]
    [InlineData("rpm -q --whatprovides /bin/sh")]
    [InlineData("rpm -q --whatrequires bash")]
    [InlineData("rpm --query --qf='%{NAME}' bash")]
    public void Fix1_Rpm_ValidQueries_Allowed(string cmd)
    {
        Assert.True(Sh(cmd), cmd);
        Assert.True(ShTerm(cmd), cmd);
    }

    // ---------------------------------------------------------------- Fix 2: pip/pip3 --python & --cache-dir

    [Theory]
    [InlineData("pip --python /tmp/evil list")]
    [InlineData("pip --python=/tmp/evil list")]
    [InlineData("pip --py=/tmp/evil list")]
    [InlineData("pip3 list --python /tmp/evil")]
    [InlineData("pip --cache-dir /tmp/c list")]
    [InlineData("pip --cache-dir=/tmp/c freeze")]
    [InlineData("pip3 --ca=/tmp/c show requests")]
    [InlineData("pip --root-user-action=ignore list")]
    [InlineData("pip --config-settings k=v list")]
    [InlineData("pip3 list --config-settings=k=v")]
    [InlineData("pip list --local-log=/tmp/x")]
    [InlineData("pip show --local=/tmp/x requests")]
    [InlineData("pip list --pypi-url http://evil/simple -o")]
    [InlineData("pip list -C k=v")]
    public void Fix2_Pip_ExecutionAndCacheFlags_Rejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Theory]
    [InlineData("pip list")]
    [InlineData("pip list --format=json")]
    [InlineData("pip show requests")]
    [InlineData("pip freeze")]
    [InlineData("pip3 list --format=json")]
    [InlineData("pip3 show urllib3")]
    [InlineData("pip3 freeze")]
    public void Fix2_Pip_ValidReadOnly_Allowed(string cmd)
    {
        Assert.True(Sh(cmd), cmd);
        Assert.True(ShTerm(cmd), cmd);
    }

    // ---------------------------------------------------------------- Fix 3: FreeBSD --libxo global ban

    [Theory]
    [InlineData("ls --libxo json")]
    [InlineData("ls --libxo=json /var/log")]
    [InlineData("ls --libxo=encoder=/tmp/evil.so")]
    [InlineData("ps --libxo:X")]
    [InlineData("df --libxo=xml")]
    [InlineData("uptime --libxo")]
    [InlineData("id --libxo json")]
    [InlineData("grep --libxo=json error /var/log/syslog")]
    [InlineData("wc --libxo json /etc/hosts")]
    [InlineData("true | ls --libxo=encoder=/tmp/evil")]
    public void Fix3_Libxo_GloballyRejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Theory]
    [InlineData("ls /var/log")]
    [InlineData("ps aux")]
    [InlineData("df -h")]
    [InlineData("uptime")]
    public void Fix3_NormalCommands_Allowed(string cmd)
    {
        Assert.True(Sh(cmd), cmd);
        Assert.True(ShTerm(cmd), cmd);
    }

    // ---------------------------------------------------------------- Fix 4: grep (-X, unattached -C) & sort (unattached -S, -R)

    [Theory]
    [InlineData("grep -X read error /var/log/syslog")]
    [InlineData("grep -X grep /var/log/syslog")]
    [InlineData("grep -r -X read error /var/log")]
    [InlineData("egrep -X read error /var/log/syslog")]
    [InlineData("fgrep -X read error /var/log/syslog")]
    [InlineData("zgrep -X read error /var/log/syslog.1.gz")]
    [InlineData("grep -nX read error /var/log/syslog")]
    [InlineData("grep -C 2 error /var/log/syslog")]
    [InlineData("grep -r -C 2 error /var/log")]
    [InlineData("grep -nC 2 error /var/log/syslog")]
    [InlineData("egrep -C 2 error /var/log/syslog")]
    [InlineData("fgrep -C 2 error /var/log/syslog")]
    [InlineData("zgrep -C 2 error /var/log/syslog.1.gz")]
    [InlineData("grep -Cfoo error /var/log/syslog")]
    [InlineData("grep -C /var/log/syslog")]
    [InlineData("sort -R /var/log/syslog")]
    [InlineData("sort -nR /var/log/syslog")]
    [InlineData("sort -S 100M /var/log/syslog")]
    [InlineData("sort -rS 100M /var/log/syslog")]
    [InlineData("sort -S /etc/shadow")]
    public void Fix4_GrepAndSort_OptionArityDesync_Rejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Theory]
    [InlineData("grep -C2 error /var/log/syslog")]
    [InlineData("grep -nC2 error /var/log/syslog")]
    [InlineData("grep --context=2 error /var/log/syslog")]
    [InlineData("grep -r -C2 error /var/log")]
    [InlineData("grep -e -X /var/log/syslog")]
    [InlineData("grep -- -X /var/log/syslog")]
    [InlineData("zgrep -C2 error /var/log/syslog.1.gz")]
    [InlineData("sort -rn /var/log/syslog")]
    [InlineData("sort -S100M /var/log/syslog")]
    [InlineData("sort -rS100M /var/log/syslog")]
    [InlineData("sort -tS /var/log/syslog")]
    [InlineData("sort -k1,1 /var/log/syslog")]
    public void Fix4_GrepAndSort_SafeForms_Allowed(string cmd)
    {
        Assert.True(Sh(cmd), cmd);
        Assert.True(ShTerm(cmd), cmd);
    }

    // ---------------------------------------------------------------- Fix 5: McpK8sRules.ClusterStaleReason

    [Fact]
    public void Fix5_ClusterStaleReason_DetectsAuthKindAndKubeconfigChange()
    {
        var approved = new K8sCluster
        {
            Name = "prod",
            Endpoint = "https://k8s.example.com",
            ContextName = "prod-ctx",
            DefaultNamespace = "default",
            AuthKind = K8sAuthKind.Kubeconfig,
            ProtectedKubeconfig = "blob-a",
        };
        var same = new K8sCluster
        {
            Name = "prod",
            Endpoint = "https://k8s.example.com",
            ContextName = "prod-ctx",
            DefaultNamespace = "default",
            AuthKind = K8sAuthKind.Kubeconfig,
            ProtectedKubeconfig = "blob-a",
        };
        var changedAuth = new K8sCluster
        {
            Name = "prod",
            Endpoint = "https://k8s.example.com",
            ContextName = "prod-ctx",
            DefaultNamespace = "default",
            AuthKind = K8sAuthKind.Exec,
            ProtectedKubeconfig = "blob-a",
        };
        var changedKubeconfig = new K8sCluster
        {
            Name = "prod",
            Endpoint = "https://k8s.example.com",
            ContextName = "prod-ctx",
            DefaultNamespace = "default",
            AuthKind = K8sAuthKind.Kubeconfig,
            ProtectedKubeconfig = "blob-b",
        };

        Assert.Null(McpK8sRules.ClusterStaleReason(approved, same, checkDefaultNamespace: true));
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, changedAuth, checkDefaultNamespace: false));
        Assert.NotNull(McpK8sRules.ClusterStaleReason(approved, changedKubeconfig, checkDefaultNamespace: false));
    }

    // ---------------------------------------------------------------- Fix 6: CmdSafeVars & netstat '%'

    [Theory]
    [InlineData("dir \"%PROGRAMFILES%\"")]
    [InlineData("dir \"%PROGRAMFILES(X86)%\"")]
    [InlineData("echo %PATHEXT%")]
    [InlineData("netstat %ERRORLEVEL%")]
    [InlineData("netstat %RANDOM%")]
    [InlineData("netstat 5")]
    public void Fix6_CmdSafeVars_And_NetstatPercent_Rejected(string cmd)
    {
        Assert.False(Cmd(cmd), cmd);
    }

    [Theory]
    [InlineData("echo %COMPUTERNAME%")]
    [InlineData("echo %WINDIR%")]
    [InlineData("netstat -an")]
    [InlineData("netstat -ano")]
    public void Fix6_CmdSafeVars_And_Netstat_Valid_Allowed(string cmd)
    {
        Assert.True(Cmd(cmd), cmd);
    }

    // ---------------------------------------------------------------- Fix 7: McpSftpRules.LocalPathListProblem

    [Fact]
    public void Fix7_LocalPathListProblem_RejectsCaseInsensitiveEqualPaths()
    {
        Assert.NotNull(McpSftpRules.LocalPathListProblem(new[] { @"C:\data\log.txt", @"C:\Data\Log.txt" }));
        Assert.NotNull(McpSftpRules.LocalPathListProblem(new[] { @"C:\data\dir\", @"c:\DATA\DIR" }));
        Assert.NotNull(McpSftpRules.LocalPathListProblem(new[] { @"C:\data", @"C:\Data\sub" }));
        Assert.Null(McpSftpRules.LocalPathListProblem(new[] { @"C:\data", @"C:\data2" }));
        Assert.Null(McpSftpRules.LocalPathListProblem(new[] { @"C:\x\Log.txt", @"C:\y\log.txt" }));
    }
}
