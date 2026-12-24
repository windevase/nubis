using System;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit13ClaudeMcpTests
{
    // =================== Fix 1: Shell Redirection Tokenization Desync (sh) ===================

    [Theory]
    [InlineData("ls>/dev/null")]
    [InlineData("echo foo>/dev/null")]
    [InlineData("ls 2>/dev/nullx")]
    [InlineData("ls >/dev/nullfoo")]
    [InlineData("ls > /dev/nullx")]
    [InlineData("ls &>/dev/nullx")]
    [InlineData("ls 2>&1foo")]
    [InlineData("ls foo2>&1")]
    [InlineData("ls 1>&2bar")]
    [InlineData("ls foo1>&2")]
    [InlineData("systemctl status nginx 2>&1x")]
    [InlineData("ls > \"/dev/null\"")]
    [InlineData("ls > '/dev/null'")]
    [InlineData("echo a>/dev/null")]
    [InlineData("ls 2>> /dev/nullx")]
    [InlineData("ls #")]
    [InlineData("ls # comment")]
    [InlineData("ls # > /etc/passwd")]
    [InlineData("ls; # comment")]
    [InlineData("ls && # comment")]
    [InlineData("ls | # comment")]
    [InlineData("# ls")]
    [InlineData("hostname \"2>&1\"")]
    [InlineData("uniq /var/log/syslog \"2>&1\"")]
    [InlineData("cat /var/log/syslog \">&9\"")]
    [InlineData("cat /var/log/syslog \">\"")]
    public void Sh_거부_붙여쓴_리디렉션과_주석(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh), $"거부되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("ls >/dev/null")]
    [InlineData("ls > /dev/null")]
    [InlineData("ls 2>/dev/null")]
    [InlineData("ls 2> /dev/null")]
    [InlineData("ls 2>&1")]
    [InlineData("ls 1>&2")]
    [InlineData("ls &>/dev/null")]
    [InlineData("ls >/dev/null && id")]
    [InlineData("ls >/dev/null; id")]
    [InlineData("ls >/dev/null | head -n 5")]
    [InlineData("ls 2>&1 | grep foo")]
    [InlineData("systemctl status nginx 2>&1")]
    [InlineData("echo '#'")]
    [InlineData("echo 'a>b'")]
    [InlineData("grep '#foo' /etc/hosts")]
    public void Sh_허용_독립_리디렉션과_따옴표_안_문자(string cmd)
    {
        Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh), $"허용되어야 함: {cmd}");
    }

    // =================== Fix 1: Shell Redirection Tokenization Desync (cmd) ===================

    [Theory]
    [InlineData("dir>nul")]
    [InlineData("dir foo>nul")]
    [InlineData("dir 2>nulx")]
    [InlineData("dir 1>nulx")]
    [InlineData("dir > nulx")]
    [InlineData("dir 2>&1foo")]
    [InlineData("dir foo2>&1")]
    [InlineData("dir > \"nul\"")]
    [InlineData(">nul dir")]
    [InlineData("2>&1 dir")]
    [InlineData("> nul dir")]
    [InlineData("findstr foo file.txt>nul")]
    [InlineData("dir foo>nul & echo ok")]
    [InlineData("net user administrator \"2>&1\"")]
    [InlineData("net user administrator \">nul\"")]
    [InlineData("net user administrator \">\" \"nul\"")]
    [InlineData("net user administrator \">\" nul")]
    public void Cmd_거부_붙여쓴_리디렉션과_앞쪽_리디렉션(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd), $"거부되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("dir >nul")]
    [InlineData("dir > nul")]
    [InlineData("dir 2>nul")]
    [InlineData("dir 2> nul")]
    [InlineData("dir 2>&1")]
    [InlineData("dir 2>NUL")]
    [InlineData("dir >nul & whoami")]
    [InlineData("dir 2>&1 | findstr a")]
    [InlineData("ipconfig /all 2>nul")]
    [InlineData("ver | findstr Windows 2>nul")]
    [InlineData("echo \">nul\"")]
    [InlineData("echo \"2>&1\"")]
    public void Cmd_허용_독립_리디렉션과_따옴표_안_문자(string cmd)
    {
        Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd), $"허용되어야 함: {cmd}");
    }

    // =================== Fix 2: Stale Mutable HostEntry Reuse ===================

    [Fact]
    public void SessionMatchesHostTarget_주소_포트_점프_일치_검사()
    {
        var jump = Guid.NewGuid();
        var otherJump = Guid.NewGuid();
        var target = new HostEntry
        {
            Address = "10.0.0.10",
            PublicIp = "203.0.113.10",
            Port = 2222,
            JumpHostId = jump,
        };

        // 사설/공인 주소 모두 일치 (대소문자 무시)
        Assert.True(McpHelpers.SessionMatchesHostTarget("10.0.0.10", 2222, jump, target));
        Assert.True(McpHelpers.SessionMatchesHostTarget("203.0.113.10", 2222, jump, target));

        // 주소·포트·점프 호스트가 하나라도 다르면 불일치
        Assert.False(McpHelpers.SessionMatchesHostTarget("10.0.0.99", 2222, jump, target));
        Assert.False(McpHelpers.SessionMatchesHostTarget("10.0.0.10", 22, jump, target));
        Assert.False(McpHelpers.SessionMatchesHostTarget("10.0.0.10", 2222, otherJump, target));
        Assert.False(McpHelpers.SessionMatchesHostTarget("10.0.0.10", 2222, null, target));
    }

    [Fact]
    public void SessionMatchesHostTarget_호스트명_대소문자_무시()
    {
        var target = new HostEntry { Address = "Web01.Example.COM", Port = 22 };
        Assert.True(McpHelpers.SessionMatchesHostTarget("web01.example.com", 22, null, target));
    }

    [Fact]
    public void BannerOsForSession_이동된_호스트의_SshBannerOs는_무시()
    {
        var movedHost = new HostEntry
        {
            Address = "10.0.0.20",
            Port = 22,
            SshBannerOs = SshServerOs.Unix,
        };

        // 다른 주소로 옮겨진 저장 호스트의 unix-sh 배너를 빌려오면 안 됨
        var banner = McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: null, movedHost);
        Assert.Null(banner);
        Assert.True(McpHelpers.ShellNotKnownSh(os: null, bannerOs: banner));

        // 초기 배너가 있었으면 초기 배너 유지
        var kept = McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: SshServerOs.Windows, movedHost);
        Assert.Equal(SshServerOs.Windows, kept);

        // 같은 대상을 가리키면 저장된 배너 우선 (없으면 초기값)
        var sameHost = new HostEntry { Address = "10.0.0.10", Port = 22, SshBannerOs = SshServerOs.Unix };
        Assert.Equal(SshServerOs.Unix, McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: null, sameHost));

        sameHost.SshBannerOs = null;
        Assert.Equal(SshServerOs.Windows, McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: SshServerOs.Windows, sameHost));

        // stored 가 null 이면 initialBannerOs 그대로
        Assert.Equal(SshServerOs.Unix, McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: SshServerOs.Unix, stored: null));
    }

    [Fact]
    public void BannerOsForSession_같은_대상에서_저장값_null이면_초기_unix로_되돌리지_않고_windows는_유지()
    {
        var sameHost = new HostEntry { Address = "10.0.0.10", Port = 22, SshBannerOs = null };

        // 저장된 배너가 null 이면 초기 unix-sh 로 되돌리지 않는다 (null 유지 -> ShellNotKnownSh = true)
        Assert.Null(McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: SshServerOs.Unix, sameHost));
        Assert.True(McpHelpers.ShellNotKnownSh(os: null, bannerOs: McpHelpers.BannerOsForSession("10.0.0.10", 22, null, SshServerOs.Unix, sameHost)));

        // 저장값이 unix 여도 초기값이 windows 면 windows 유지
        sameHost.SshBannerOs = SshServerOs.Unix;
        Assert.Equal(SshServerOs.Windows, McpHelpers.BannerOsForSession("10.0.0.10", 22, null, initialBannerOs: SshServerOs.Windows, sameHost));
    }

    [Fact]
    public void OsForSession_이동된_호스트는_무시하고_Windows는_보존()
    {
        var moved = new HostEntry { Address = "10.0.0.20", Port = 22, Os = "Ubuntu 24.04" };
        Assert.Equal("Windows Server 2022", McpHelpers.OsForSession("10.0.0.10", 22, null, initialOs: "Windows Server 2022", moved));
        Assert.Null(McpHelpers.OsForSession("10.0.0.10", 22, null, initialOs: null, moved));

        var same = new HostEntry { Address = "10.0.0.10", Port = 22, Os = "Ubuntu 24.04" };
        Assert.Equal("Windows Server 2022", McpHelpers.OsForSession("10.0.0.10", 22, null, initialOs: "Windows Server 2022", same));
        Assert.Equal("Ubuntu 24.04", McpHelpers.OsForSession("10.0.0.10", 22, null, initialOs: "Debian 12", same));

        same.Os = "Windows Server 2025";
        Assert.Equal("Windows Server 2025", McpHelpers.OsForSession("10.0.0.10", 22, null, initialOs: "Ubuntu 24.04", same));
    }

    [Fact]
    public void ApplyChanges_대상_변경시_SshBannerOs와_OsDistro_초기화()
    {
        // Port 변경
        var origPort = new HostEntry { Id = Guid.NewGuid(), Protocol = Protocol.Ssh, Address = "10.0.0.10", Port = 22, SshBannerOs = SshServerOs.Unix, OsDistro = "ubuntu" };
        var copyPort = origPort.Clone();
        copyPort.Port = 2222;
        McpHostRules.ApplyChanges(origPort, copyPort, new[] { $"{McpHostRules.PortLabel}: 22 → 2222" }, null, null, null);
        Assert.Null(origPort.SshBannerOs);
        Assert.Null(origPort.OsDistro);

        // Protocol 변경
        var origProto = new HostEntry { Id = Guid.NewGuid(), Protocol = Protocol.Ssh, Address = "10.0.0.10", Port = 22, SshBannerOs = SshServerOs.Unix, OsDistro = "ubuntu" };
        var copyProto = origProto.Clone();
        copyProto.Protocol = Protocol.Rdp;
        McpHostRules.ApplyChanges(origProto, copyProto, new[] { $"{McpHostRules.ProtocolLabel}: SSH → RDP" }, null, null, null);
        Assert.Null(origProto.SshBannerOs);
        Assert.Null(origProto.OsDistro);

        // JumpHostId 변경
        var origJump = new HostEntry { Id = Guid.NewGuid(), Protocol = Protocol.Ssh, Address = "10.0.0.10", Port = 22, SshBannerOs = SshServerOs.Unix, OsDistro = "ubuntu" };
        var copyJump = origJump.Clone();
        copyJump.JumpHostId = Guid.NewGuid();
        McpHostRules.ApplyChanges(origJump, copyJump, new[] { $"{McpHostRules.JumpLabel}: 없음 → bastion" }, null, null, null);
        Assert.Null(origJump.SshBannerOs);
        Assert.Null(origJump.OsDistro);
    }

    // =================== Fix 3: open_app_page Modal Stacking & Deferred Dialog ===================

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void CanOpenMcpPage_모달_중첩_차단(bool mcpEditDialogOpen, bool isThreadModal, bool expected)
    {
        Assert.Equal(expected, MainWindow.CanOpenMcpPage(mcpEditDialogOpen, isThreadModal));
    }

    [Theory]
    [InlineData("onboarding", true)]
    [InlineData("ONBOARDING", true)]
    [InlineData("new_host", true)]
    [InlineData("new-host", true)]
    [InlineData("vault_new", true)]
    [InlineData("kubeconfig_import", true)]
    [InlineData("vault_edit:prod", true)]
    [InlineData("cloud_profile:aws-main", true)]
    [InlineData("host_edit:web01", true)]
    [InlineData("  Host_Edit:web01  ", true)]
    [InlineData("hosts", false)]
    [InlineData("cloud", false)]
    [InlineData("kubernetes", false)]
    [InlineData("vault", false)]
    [InlineData("known_hosts", false)]
    [InlineData("settings", false)]
    [InlineData("settings_theme", false)]
    [InlineData("settings_ports", false)]
    public void IsDeferredDialogPage_대화상자_페이지_분류(string page, bool expected)
    {
        Assert.Equal(expected, MainWindow.IsDeferredDialogPage(page));
    }
}
