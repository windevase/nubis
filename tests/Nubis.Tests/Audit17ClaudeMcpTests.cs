using System;
using System.Collections.Generic;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit17 Claude/MCP 회귀 테스트 (M1~M6)</summary>
public class Audit17ClaudeMcpTests
{
    // ───────── M1: PowerShell 후행 콜론 및 스위치 콜론 우회 ─────────

    [Theory]
    [InlineData("Get-Process | Select-Object -Unique: 1 | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -Unique:'1' | ConvertTo-Json")]
    [InlineData("Get-Date | Select-String -SimpleMatch: 0")]
    [InlineData("Get-EventLog -List: 0")]
    [InlineData(@"Get-Content C:\Windows\Logs\a.log -Delimiter: -Filter x")]
    public void M1_PowerShellTrailingColonAndSwitchColonRejected(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell));
    }

    // ───────── M2: /s:<host>, -s:<host>, /u, /p 원격 RPC 차단 ─────────

    [Theory]
    [InlineData("tasklist /s:3405803786")]
    [InlineData("systeminfo -s:2001:db8::1")]
    [InlineData("schtasks /query /s:intranethost")]
    [InlineData("getmac /s:0x7f000001")]
    [InlineData("driverquery /p")]
    public void M2_WindowsRemoteHostFlagsRejected(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd));
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell));
    }

    // ───────── M3: GNU zgrep 옵션 파서 불일치 차단 ─────────

    [Theory]
    [InlineData("zgrep --group-separator . /opt/app/appsettings.json /var/log/syslog")]
    [InlineData("zgrep --after-context 1 /opt/app/config.yml /var/log/syslog")]
    [InlineData("zgrep --lab . /opt/app/appsettings.json /var/log/syslog")]
    [InlineData("zgrep --reg /opt/app/appsettings.json /var/log/syslog")]
    [InlineData("zgrep --exclude-from /var/log/syslog /opt/app/appsettings.json /var/log/auth.log")]
    public void M3_ZgrepNonShiftingSpaceSeparatedOptionsRejected(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh));
    }

    [Theory]
    [InlineData("zgrep --group-separator=-- error /var/log/syslog")]
    [InlineData("zgrep --exclude=*.tmp error /var/log/syslog")]
    public void M3_ZgrepEqualsLongOptionStillAllowed(string cmd)
    {
        var ok = ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh, out var reason);
        Assert.True(ok, reason);
    }

    // ───────── M4: ClearStaleOsOnDuplicate UsePublicIp 감지 ─────────

    [Fact]
    public void M4_ClearStaleOsOnDuplicate_ClearsWhenUsePublicIpChanges()
    {
        var src = new HostEntry
        {
            Label = "web-01",
            Address = "10.0.0.10",
            Port = 22,
            Protocol = Protocol.Ssh,
            PublicIp = "203.0.113.10",
            UsePublicIp = false,
            SshBannerOs = SshServerOs.Unix,
            OsDistro = "ubuntu",
            Os = "Ubuntu 22.04",
            Purpose = "api",
            CloudProfileId = Guid.NewGuid(),
            CloudInstanceId = "i-123456",
        };
        var copy = new HostEntry
        {
            Label = "web-01-pub",
            Address = "10.0.0.10",
            Port = 22,
            Protocol = Protocol.Ssh,
            PublicIp = "203.0.113.10",
            UsePublicIp = true,
            SshBannerOs = SshServerOs.Unix,
            OsDistro = "ubuntu",
            Os = "Ubuntu 22.04",
            Purpose = "api",
        };

        MainWindow.ClearStaleOsOnDuplicate(src, copy);

        Assert.Null(copy.SshBannerOs);
        Assert.Null(copy.OsDistro);
        Assert.Null(copy.Os);
        Assert.Null(copy.Purpose);
    }

    // ───────── M5: import_hosts 점프 서버 표시 + 비클라우드 OS 미신뢰 ─────────

    [Fact]
    public void M5_ImportApprovalTargets_IncludesJumpHostAndRoutingWarning()
    {
        var src = new ImportedHost
        {
            Name = "prod-app",
            Address = "10.1.2.3",
            Port = 22,
            Protocol = Protocol.Ssh,
            JumpHost = "bastion.example.com",
        };
        var host = new HostEntry
        {
            Label = "prod-app",
            Address = "10.1.2.3",
            Port = 22,
            Protocol = Protocol.Ssh,
        };
        var row = new ImportRow(src, ImportStatus.New, host, null, "");

        var targets = McpImport.ApprovalTargets(new[] { row });
        Assert.Single(targets);
        Assert.Contains("bastion.example.com", targets[0]);
        Assert.True(McpImport.AnyJumpHost(new[] { row }));
        Assert.True(McpImport.AnyRoutingHost(new[] { row }));
        Assert.Contains("점프 서버 bastion.example.com", McpImport.JumpExtras(row, translate: false));
    }

    [Fact]
    public void M5_NonCloudUnverifiedOs_NotTreatedAsKnownSh()
    {
        var nonCloud = new HostEntry
        {
            Label = "manual-host",
            Address = "10.2.3.4",
            Port = 22,
            Protocol = Protocol.Ssh,
            Os = "Ubuntu 22.04",
            SshBannerOs = null,
        };
        Assert.False(nonCloud.IsCloud);
        var effectiveOs = McpHelpers.EffectiveOsForShellCheck(nonCloud.IsCloud, nonCloud.Os);
        Assert.True(McpHelpers.ShellNotKnownSh(effectiveOs, nonCloud.SshBannerOs));

        // 배너가 unix-sh 로 확인된 경우에만 sh 로 인정
        Assert.False(McpHelpers.ShellNotKnownSh(effectiveOs, SshServerOs.Unix));

        // Windows 표기는 배너가 unix-sh 여도 항상 차단
        Assert.True(McpHelpers.ShellNotKnownSh(McpHelpers.EffectiveOsForShellCheck(false, "Windows Server 2022"), SshServerOs.Unix));
    }

    // ───────── M6: IsLocalOrAdminUnc 우회 + jq --args + Windows sort /te ─────────

    [Theory]
    [InlineData(@"\\--1.ipv6-literal.net\share\x")]
    [InlineData(@"\\2130706434\share\x")]
    [InlineData(@"\\localhost@80\share\x")]
    public void M6_IsLocalOrAdminUnc_BlocksBypassForms(string path)
    {
        Assert.True(McpHelpers.IsLocalOrAdminUnc(path));
    }

    [Fact]
    public void M6_JqArgsAndSortAbbreviatedSwitchesRejected()
    {
        Assert.False(ReadOnlyCommands.IsReadOnly("jq '.' --args /var/log/syslog", CommandShell.Sh));
        Assert.False(ReadOnlyCommands.IsReadOnly(@"sort /te C:\Windows\Logs", CommandShell.Cmd));
        Assert.False(ReadOnlyCommands.IsReadOnly(@"sort.exe /temp C:\Windows\Logs", CommandShell.PowerShell));
    }
}
