using System;
using Xunit;

namespace Nubis.Tests;

public class Audit20ClaudeMcpTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static KubeconfigDoc LoadKube(string yaml) => Kubeconfig.Load(yaml);

    // ---------------------------------------------------------------- C1. ReadOnlyCommands.ShTools: ShPsOk

    [Theory]
    [InlineData("ps -u pe 1")]
    [InlineData("ps -u Ue root")]
    [InlineData("ps -u po 1 environ")]
    [InlineData("ps --cumulative -e")]
    [InlineData("ps --header -e")]
    [InlineData("ps --quick-pid 1 -e")]
    [InlineData("ps --pi 1 -e")]
    [InlineData("ps -- -e")]
    [InlineData("ps --headers=1")]
    [InlineData("ps --quick-pid abc")]
    [InlineData("ps --user pe 1")]
    [InlineData("ps -ejf")]
    [InlineData("ps -ejF")]
    [InlineData("ps -ejl")]
    [InlineData("ps -eFl")]
    [InlineData("ps -ey")]
    [InlineData("ps -eTH")]
    [InlineData("ps -eHm")]
    [InlineData("ps -eLm")]
    [InlineData("ps -eMZ")]
    public void ShPsOk_Audit20Bypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps -u postgres")]
    [InlineData("ps -u apache")]
    [InlineData("ps -u ec2-user")]
    [InlineData("ps -u node")]
    [InlineData("ps -ef")]
    [InlineData("ps --user root --sort=-%mem")]
    [InlineData("ps --no-headers -eo pid,comm")]
    [InlineData("ps --pid 1,2 --format pid,comm")]
    [InlineData("ps --quick-pid 1,2")]
    [InlineData("ps -eyl")]
    [InlineData("ps -eH")]
    public void ShPsOk_Audit20Legitimate_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- C2. ReadOnlyCommands.ShCheck / ReadAllow / Secrets: zgrep & grep -X

    [Theory]
    [InlineData("zgrep --label -- --group-separator /etc/crontab -e . /var/log/syslog")]
    [InlineData("zgrep --binary-f text error /var/log/syslog")]
    [InlineData("zgrep --la foo error /var/log/syslog")]
    [InlineData("zgrep --ma 1 error /var/log/syslog")]
    [InlineData("zgrep --reg error /var/log/syslog")]
    [InlineData("grep -X grep /var/log/syslog")]
    [InlineData("zgrep -X grep /var/log/syslog")]
    [InlineData("zgrep -m1x foo /var/log/syslog")]
    [InlineData("grep -X read error /var/log/syslog")]
    public void ShZgrepAndGrepX_Audit20Bypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("zgrep -e --include /var/log/syslog.1.gz")]
    [InlineData("zgrep -m1 foo /var/log/syslog")]
    [InlineData("zgrep --label=syslog -e error /var/log/syslog.1.gz")]
    public void ShZgrepAndGrepX_Audit20Legitimate_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- C3. ReadOnlyCommands.PowerShellPipe: wildcard metachars & backtick evasion

    [Theory]
    [InlineData("Get-Process | Select-Object 'StartInf[o]' | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object 'Start`Inf[o]' | ConvertTo-Json")]
    [InlineData("Get-Module | Select-Object 'ExportedVariable[s]' | ConvertTo-Json")]
    [InlineData("Get-Module | Format-List 'PrivateDat[a]'")]
    [InlineData("Get-Command | Format-List 'Definitio[n]'")]
    [InlineData("Get-WinEvent -LogName 'Windows PowerShel[l]' -MaxEvents 20")]
    [InlineData("Get-WinEvent -LogName 'Microsoft-Windows-PowerShel[l]/Operational' -MaxEvents 20")]
    [InlineData("Get-WinEvent -ListLog 'Windows Power`Shell'")]
    [InlineData("Get-WinEvent -FilterXPath \"*[System[Provider[@Name='Microsoft-Windows-Power`Shell']]]\" -LogName Application")]
    public void PsPipeline_Audit20WildcardAndBacktickBypasses_Rejected(string cmd) =>
        Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-Process | Select-Object Name, Id | ConvertTo-Json")]
    [InlineData("Get-Module | Format-List Name, Version")]
    [InlineData("Get-Command | Format-List Name, CommandType")]
    [InlineData("Get-WinEvent -LogName Application -MaxEvents 20")]
    [InlineData("Get-WinEvent -ListLog System")]
    public void PsPipeline_Audit20Legitimate_Allowed(string cmd) =>
        Assert.True(Ps(cmd), cmd);

    // ---------------------------------------------------------------- C4. McpK8sRules: http(s) colon scan & whitespace splitting

    private static KubeconfigDoc LoadExecArg(string arg) =>
        LoadKube(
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
            "      - \"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\v", "\\v").Replace("\f", "\\f") + "\"\n");

    [Theory]
    [InlineData(@"https://issuer.example.com:\\198.51.100.10\share\cfg")]
    [InlineData("http://127.0.0.1:8080:file:///C:/secret")]
    [InlineData("foo\v\\\\198.51.100.10\\share\\cfg")]
    [InlineData("foo\f\\\\198.51.100.10\\share\\cfg")]
    public void ExecBlocked_Audit20HttpColonAndWhitespaceUnc_Rejected(string arg) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExecArg(arg), "ctx"));

    [Theory]
    [InlineData("https://issuer.example.com:8443/oidc")]
    [InlineData("http://127.0.0.1:8080/callback")]
    public void ExecBlocked_Audit20SafeHttp_Allowed(string arg) =>
        Assert.Null(McpK8sRules.ExecBlocked(LoadExecArg(arg), "ctx"));

    // ---------------------------------------------------------------- C5. Review follow-up: BSD desync tail & SysV conflicts

    [Theory]
    [InlineData("ps -u N -o auxe")]
    [InlineData("ps -uN -o auxe")]
    [InlineData("ps -u N -o -e")]
    [InlineData("ps -u N --sort auxe")]
    [InlineData("ps -g Noargs -o axe")]
    [InlineData("ps -u N -o ko -u environ")]
    [InlineData("ps -efZ")]
    [InlineData("ps -ef --context")]
    [InlineData("ps -eM --context")]
    [InlineData("ps -ejZ")]
    [InlineData("ps -elZ")]
    [InlineData("ps -eT --sort=pid")]
    [InlineData("ps -em --sort=pid")]
    [InlineData("ps -eT --forest")]
    [InlineData("ps -em --forest")]
    [InlineData("ps -eaww -O p")]
    [InlineData("ps -eww -O +p")]
    [InlineData("ps -eaww -o args -O p")]
    [InlineData("ps -uep1 -ww")]
    [InlineData("ps -uekpid -ww")]
    [InlineData("ps -ueUbin -ww")]
    [InlineData("ps -uO -o -axe")]
    [InlineData("ps -uO -o -e")]
    [InlineData("ps -tO -o -axe")]
    [InlineData("ps -gO -o -axe")]
    [InlineData("ps -uO --sort -axe")]
    [InlineData("ps -uep0x1")]
    [InlineData("ps -ueq0x1")]
    [InlineData("ps -ue0x1")]
    [InlineData("ps -uep+1")]
    [InlineData("ps -uep 0x1")]
    [InlineData("ps '-uep1 2'")]
    [InlineData("ps '-ueq1 2'")]
    [InlineData("ps '-ue1 2'")]
    public void ShPsOk_ReviewFollowUpBypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps -u apache -o pid,comm")]
    [InlineData("ps -u postgres -o pid,comm")]
    [InlineData("ps -u tomcat -o pid,comm")]
    [InlineData("ps -u node -o pid,comm")]
    [InlineData("ps -u ec2-user -o pid,comm")]
    [InlineData("ps -eZ")]
    public void ShPsOk_ReviewFollowUpLegitimate_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- C6. Review follow-up: Where-Object simplified wildcard & backtick

    [Theory]
    [InlineData("Get-Process | Where-Object 'StartInf*' -ne 'x'")]
    [InlineData("Get-Process | Where-Object -Property 'StartInf[o]' -ne 'x'")]
    [InlineData("Get-Process | Where-Object 'Start`Info' -ne 'x'")]
    [InlineData("Get-Process | Where-Object 'StartInf*'")]
    [InlineData("Get-Process | Select-Object 'Start`Info'")]
    public void PsPipeline_ReviewFollowUpWildcardAndBacktick_Rejected(string cmd) =>
        Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-Process | Where-Object Name -like 'svchost*'")]
    [InlineData("Get-Process | Where-Object -Property Name -eq 'explorer'")]
    public void PsPipeline_ReviewFollowUpWhereObjectLegitimate_Allowed(string cmd) =>
        Assert.True(Ps(cmd), cmd);

    // ---------------------------------------------------------------- C7. Review follow-up: McpK8sRules scheme/drive boundary & exec control/relative path

    private static KubeconfigDoc LoadExecCmd(string command) =>
        LoadKube(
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
            "      command: \"" + command.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"\n");

    private static KubeconfigDoc LoadAuthProviderCmdPath(string cmdPath) =>
        LoadKube(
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
            "    auth-provider:\n" +
            "      name: gcp\n" +
            "      config:\n" +
            "        cmd-path: \"" + cmdPath.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t") + "\"\n");

    [Theory]
    [InlineData(":\\\\198.51.100.10\\share\\cfg")]
    [InlineData("C:\\\\198.51.100.10\\share\\cfg")]
    [InlineData("https:///\\\\198.51.100.10\\share\\cfg")]
    [InlineData("my-http://198.51.100.10/x:file:///C:/secret")]
    [InlineData("foo.https://198.51.100.10/x:\\\\198.51.100.10\\share")]
    [InlineData("http:\\\\198.51.100.10\\share")]
    public void ExecBlocked_ReviewFollowUpSchemeAndDriveBypass_Rejected(string arg) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExecArg(arg), "ctx"));

    [Theory]
    [InlineData("aws\n--version")]
    [InlineData("aws\tfoo")]
    [InlineData("bin/plugin")]
    [InlineData(".\\plugin.exe")]
    public void ExecBlocked_ReviewFollowUpExecCommand_Rejected(string command) =>
        Assert.NotNull(McpK8sRules.ExecBlocked(LoadExecCmd(command), "ctx"));

    [Theory]
    [InlineData("C:\\tools\\gcloud.exe\n")]
    [InlineData("C:\\tools\\gcloud\t.exe")]
    public void ExecBlocked_ReviewFollowUpAuthProviderCmdPathControlChar_Rejected(string cmdPath)
    {
        var err = McpK8sRules.ExecBlocked(LoadAuthProviderCmdPath(cmdPath), "ctx");
        Assert.NotNull(err);
        Assert.Contains("해석할 수 없습니다", err);
    }

    [Theory]
    [InlineData(@"C:\tools\plugin.exe")]
    [InlineData("aws")]
    public void ExecBlocked_ReviewFollowUpExecCommand_Allowed(string command) =>
        Assert.Null(McpK8sRules.ExecBlocked(LoadExecCmd(command), "ctx"));

    // ---------------------------------------------------------------- C8. Round 4 follow-up: bare BSD left-to-right parsing & C23 0b/0B PID literals

    [Theory]
    [InlineData("ps axekpid,uid")]
    [InlineData("ps axekpid,comm")]
    [InlineData("ps ep1,2")]
    [InlineData("ps eq1,2")]
    [InlineData("ps e1,2")]
    [InlineData("ps axeUroot,nobody")]
    [InlineData("ps k -flag -deopid,environ")]
    [InlineData("ps k -acflg -doenviron")]
    [InlineData("ps -p 1 k -flag -doenviron")]
    [InlineData("ps krtprio axe")]
    [InlineData("ps -uep0b1")]
    [InlineData("ps -ueq0b1")]
    [InlineData("ps -ue0b1")]
    [InlineData("ps -uep 0b1")]
    [InlineData("ps -uep+0b1")]
    [InlineData("ps -uO -o -ep0b1")]
    public void ShPsOk_Round4Bypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps aux")]
    [InlineData("ps ax")]
    [InlineData("ps axo pid,comm")]
    [InlineData("ps U ec2-user")]
    [InlineData("ps U apache")]
    [InlineData("ps k -etime")]
    public void ShPsOk_Round4Legitimate_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- C9. Round 5 follow-up: GNU long-option desync, isspace PID lists, bare BSD scanner

    [Theory]
    [InlineData("ps -u --deselect -u --group --sort -wwwe")]
    [InlineData("ps -ag --format pid,environ")]
    [InlineData("ps -agO k --format UFMT,environ")]
    [InlineData("ps '-uep\n1'")]
    [InlineData("ps '-uep\r1'")]
    [InlineData("ps '-uep\v1'")]
    [InlineData("ps '-uep\f1'")]
    [InlineData("ps -uep '\n1'")]
    [InlineData("ps '-ueq\n1'")]
    [InlineData("ps '-ue1,\n2'")]
    [InlineData("ps axt -e")]
    [InlineData("ps t -E")]
    [InlineData("ps U -o")]
    [InlineData("ps U -o pid,environ")]
    [InlineData("ps N -e")]
    [InlineData("ps 1,auxe")]
    [InlineData("ps p -e")]
    [InlineData("ps p -auxe")]
    [InlineData("ps ax-")]
    public void ShPsOk_Round5Bypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ps axketime")]
    [InlineData("ps axk-etime")]
    [InlineData("ps axoetime")]
    [InlineData("ps Uapache")]
    [InlineData("ps Uec2-user")]
    public void ShPsOk_Round5Legitimate_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);
}
