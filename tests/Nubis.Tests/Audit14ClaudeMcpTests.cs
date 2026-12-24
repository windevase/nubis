using System;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit14ClaudeMcpTests
{
    // =================== Fix 1: Cmd Quote-Boundary Hygiene & Backslash-Quote Rejection ===================

    [Theory]
    [InlineData("echo \\\"hello\\\"")]
    [InlineData("findstr \\\"foo\\\" app.log")]
    [InlineData("type \\\"C:\\temp\\a.txt\\\"")]
    [InlineData("echo a\\\"b")]
    [InlineData("echo \".\"\"*")]
    [InlineData("echo \"a\"\"b\"")]
    [InlineData("echo \"y")]
    [InlineData("echo a\"b\"")]
    [InlineData("echo \"file\"extra")]
    [InlineData("echo prefix\"file\"")]
    [InlineData("findstr foo:\"bar\" app.log")]
    [InlineData("findstr /a\"b\":\"c\" app.log")]
    [InlineData("type \"C:\\temp\\a.txt\"extra")]
    [InlineData("tasklist /fi\"imagename eq nginx.exe\"")]
    [InlineData("net localgroup a\"b\"")]
    [InlineData("echo \"\"")]
    public void Cmd_거부_백슬래시따옴표와_비정상_따옴표경계(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd), $"거부되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("findstr /ic:\"error\" app.log")]
    [InlineData("findstr /C:\"TIME WAIT\" app.log")]
    [InlineData("findstr -ic:\"warn\" app.log")]
    [InlineData("tasklist /fi \"imagename eq nginx.exe\"")]
    [InlineData("net localgroup \"Remote Desktop Users\"")]
    [InlineData("echo \"hello world\"")]
    [InlineData("echo \"hello\" & whoami")]
    [InlineData("findstr /ic:\"error\" app.log | findstr /C:\"TIME WAIT\"")]
    [InlineData("dir \"C:\\Program Files\"")]
    [InlineData("echo plain")]
    public void Cmd_허용_정상_따옴표경계와_옵션접두어(string cmd)
    {
        Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd), $"허용되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("echo \".\"\"*", false)]
    [InlineData("echo \"a\"\"b\"", false)]
    [InlineData("echo \"y", false)]
    [InlineData("echo a\"b\"", false)]
    [InlineData("echo \"file\"extra", false)]
    [InlineData("echo prefix\"file\"", false)]
    [InlineData("findstr foo:\"bar\" app.log", false)]
    [InlineData("findstr /a\"b\":\"c\" app.log", false)]
    [InlineData("dir >\"nul\"", false)]
    [InlineData("\"ok\"", true)]
    [InlineData("findstr /ic:\"error\" app.log", true)]
    [InlineData("findstr /C:\"TIME WAIT\"", true)]
    [InlineData("findstr -c:\"foo\" app.log", true)]
    [InlineData("tasklist /fi \"imagename eq nginx.exe\"", true)]
    [InlineData("net localgroup \"Remote Desktop Users\"", true)]
    [InlineData("echo \"a\"&echo \"b\"", true)]
    [InlineData("echo \"a\"|echo \"b\"", true)]
    public void HasValidCmdQuotes_직접_경계_검사(string cmd, bool expected)
    {
        Assert.Equal(expected, ReadOnlyCommands.HasValidCmdQuotes(cmd));
    }

    // =================== Fix 2: Stale Os / SshBannerOs / OsDistro on Target/Route Changes ===================

    [Fact]
    public void ApplyChanges_주소_포트_프로토콜_점프_공인IP_변경시_OS정보_초기화()
    {
        // 비클라우드 호스트: Address 변경
        var origAddr = MakeHost(isCloud: false);
        var copyAddr = origAddr.Clone();
        copyAddr.Address = "10.0.0.99";
        McpHostRules.ApplyChanges(origAddr, copyAddr, new[] { $"{McpHostRules.AddressLabel}: 10.0.0.10 → 10.0.0.99" }, null, null, null);
        Assert.Null(origAddr.SshBannerOs);
        Assert.Null(origAddr.OsDistro);
        Assert.Null(origAddr.Os);

        // 비클라우드 호스트: Port 변경
        var origPort = MakeHost(isCloud: false);
        var copyPort = origPort.Clone();
        copyPort.Port = 2222;
        McpHostRules.ApplyChanges(origPort, copyPort, new[] { $"{McpHostRules.PortLabel}: 22 → 2222" }, null, null, null);
        Assert.Null(origPort.SshBannerOs);
        Assert.Null(origPort.OsDistro);
        Assert.Null(origPort.Os);

        // 비클라우드 호스트: Protocol 변경
        var origProto = MakeHost(isCloud: false);
        var copyProto = origProto.Clone();
        copyProto.Protocol = Protocol.Rdp;
        McpHostRules.ApplyChanges(origProto, copyProto, new[] { $"{McpHostRules.ProtocolLabel}: SSH → RDP" }, null, null, null);
        Assert.Null(origProto.SshBannerOs);
        Assert.Null(origProto.OsDistro);
        Assert.Null(origProto.Os);

        // 비클라우드 호스트: JumpHostId 변경
        var origJump = MakeHost(isCloud: false);
        var copyJump = origJump.Clone();
        copyJump.JumpHostId = Guid.NewGuid();
        McpHostRules.ApplyChanges(origJump, copyJump, new[] { $"{McpHostRules.JumpLabel}: 없음 → bastion" }, null, null, null);
        Assert.Null(origJump.SshBannerOs);
        Assert.Null(origJump.OsDistro);
        Assert.Null(origJump.Os);

        // 비클라우드 호스트: PublicIp 변경
        var origPub = MakeHost(isCloud: false);
        var copyPub = origPub.Clone();
        copyPub.PublicIp = "198.51.100.77";
        McpHostRules.ApplyChanges(origPub, copyPub, new[] { $"{McpHostRules.PublicIpLabel}: 203.0.113.10 → 198.51.100.77" }, null, null, null);
        Assert.Null(origPub.SshBannerOs);
        Assert.Null(origPub.OsDistro);
        Assert.Null(origPub.Os);

        // 클라우드 호스트: PublicIp 변경 -> SshBannerOs/OsDistro 는 초기화하되 Os(클라우드 메타데이터)는 유지
        var origCloud = MakeHost(isCloud: true);
        var copyCloud = origCloud.Clone();
        copyCloud.PublicIp = "198.51.100.88";
        McpHostRules.ApplyChanges(origCloud, copyCloud, new[] { $"{McpHostRules.PublicIpLabel}: 203.0.113.10 → 198.51.100.88" }, null, null, null);
        Assert.Null(origCloud.SshBannerOs);
        Assert.Null(origCloud.OsDistro);
        Assert.Equal("Ubuntu 24.04", origCloud.Os);
    }

    [Fact]
    public void ApplyChanges_무관한_필드_변경이나_대소문자만_다른_공인IP는_유지()
    {
        var orig = MakeHost(isCloud: false);
        var copy = orig.Clone();
        copy.Label = "renamed";
        McpHostRules.ApplyChanges(orig, copy, new[] { $"{McpHostRules.NameLabel}: old → renamed" }, null, null, null);
        Assert.Equal(SshServerOs.Unix, orig.SshBannerOs);
        Assert.Equal("ubuntu", orig.OsDistro);
        Assert.Equal("Ubuntu 24.04", orig.Os);

        orig.PublicIp = "Host.Example.COM";
        copy = orig.Clone();
        copy.PublicIp = "host.example.com";
        McpHostRules.ApplyChanges(orig, copy, new[] { $"{McpHostRules.PublicIpLabel}: Host.Example.COM → host.example.com" }, null, null, null);
        Assert.Equal(SshServerOs.Unix, orig.SshBannerOs);
        Assert.Equal("ubuntu", orig.OsDistro);
        Assert.Equal("Ubuntu 24.04", orig.Os);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("port")]
    [InlineData("protocol")]
    [InlineData("jump")]
    [InlineData("publicIp")]
    public void ClearStaleOsOnDuplicate_대상_경로_변경시_OS정보와_클라우드Purpose_초기화(string field)
    {
        // 비클라우드 원본
        var srcLocal = MakeHost(isCloud: false);
        srcLocal.Purpose = "web";
        var copyLocal = srcLocal.Clone();
        MutateField(copyLocal, field);
        MainWindow.ClearStaleOsOnDuplicate(srcLocal, copyLocal);
        Assert.Null(copyLocal.SshBannerOs);
        Assert.Null(copyLocal.OsDistro);
        Assert.Null(copyLocal.Os);
        Assert.Equal("web", copyLocal.Purpose);

        // 클라우드 원본
        var srcCloud = MakeHost(isCloud: true);
        srcCloud.Purpose = "api";
        var copyCloud = srcCloud.Clone();
        copyCloud.CloudProfileId = null; // DetachFromCloud 이후 상태
        MutateField(copyCloud, field);
        MainWindow.ClearStaleOsOnDuplicate(srcCloud, copyCloud);
        Assert.Null(copyCloud.SshBannerOs);
        Assert.Null(copyCloud.OsDistro);
        Assert.Null(copyCloud.Os);
        Assert.Null(copyCloud.Purpose);
    }

    [Fact]
    public void ClearStaleOsOnDuplicate_동일_대상_경로면_OS정보_유지()
    {
        var src = MakeHost(isCloud: true);
        src.Purpose = "api";
        src.PublicIp = "Pub.Example.COM";
        var copy = src.Clone();
        copy.Label = "dup";
        copy.Address = src.Address.ToUpperInvariant();
        copy.PublicIp = "pub.example.com";

        MainWindow.ClearStaleOsOnDuplicate(src, copy);
        Assert.Equal(SshServerOs.Unix, copy.SshBannerOs);
        Assert.Equal("ubuntu", copy.OsDistro);
        Assert.Equal("Ubuntu 24.04", copy.Os);
        Assert.Equal("api", copy.Purpose);
    }

    [Fact]
    public void CloudProfileEdit_ApplyCascade_포트변경시_SSH_RDP_모두_배너와_배포판_초기화()
    {
        var profile = new CloudProfile
        {
            Id = Guid.NewGuid(),
            Name = "aws-prod",
            SshPort = 22,
            RdpPort = 3389,
            UsePublicIp = false,
        };
        var before = CloudProfileEdit.Snapshot(profile);

        var sshHost = new HostEntry
        {
            Id = Guid.NewGuid(),
            CloudProfileId = profile.Id,
            Protocol = Protocol.Ssh,
            Address = "10.0.1.10",
            Port = 22,
            SshBannerOs = SshServerOs.Unix,
            OsDistro = "ubuntu",
            Os = "Ubuntu 24.04",
        };
        var rdpHost = new HostEntry
        {
            Id = Guid.NewGuid(),
            CloudProfileId = profile.Id,
            Protocol = Protocol.Rdp,
            Address = "10.0.1.20",
            Port = 3389,
            SshBannerOs = SshServerOs.Windows,
            OsDistro = "windows",
            Os = "Windows Server 2022",
        };
        var customPortSsh = new HostEntry
        {
            Id = Guid.NewGuid(),
            CloudProfileId = profile.Id,
            Protocol = Protocol.Ssh,
            Address = "10.0.1.30",
            Port = 22022,
            SshBannerOs = SshServerOs.Unix,
            OsDistro = "debian",
        };

        profile.SshPort = 2222;
        profile.RdpPort = 13389;
        var (_, portCount) = CloudProfileEdit.ApplyCascade(new[] { sshHost, rdpHost, customPortSsh }, profile, before, overrideCustom: false);

        Assert.Equal(2, portCount);
        Assert.Equal(2222, sshHost.Port);
        Assert.Null(sshHost.SshBannerOs);
        Assert.Null(sshHost.OsDistro);
        Assert.Equal("Ubuntu 24.04", sshHost.Os);

        Assert.Equal(13389, rdpHost.Port);
        Assert.Null(rdpHost.SshBannerOs);
        Assert.Null(rdpHost.OsDistro);
        Assert.Equal("Windows Server 2022", rdpHost.Os);

        // 이전 기본 포트를 쓰지 않던 호스트는 그대로 유지
        Assert.Equal(22022, customPortSsh.Port);
        Assert.Equal(SshServerOs.Unix, customPortSsh.SshBannerOs);
        Assert.Equal("debian", customPortSsh.OsDistro);
    }

    private static HostEntry MakeHost(bool isCloud) => new()
    {
        Id = Guid.NewGuid(),
        CloudProfileId = isCloud ? Guid.NewGuid() : null,
        Protocol = Protocol.Ssh,
        Address = "10.0.0.10",
        PublicIp = "203.0.113.10",
        Port = 22,
        SshBannerOs = SshServerOs.Unix,
        OsDistro = "ubuntu",
        Os = "Ubuntu 24.04",
    };

    private static void MutateField(HostEntry h, string field)
    {
        switch (field)
        {
            case "address": h.Address = "10.0.0.99"; break;
            case "port": h.Port = 2222; break;
            case "protocol": h.Protocol = Protocol.Rdp; break;
            case "jump": h.JumpHostId = Guid.NewGuid(); break;
            case "publicIp": h.PublicIp = "198.51.100.77"; break;
            default: throw new ArgumentOutOfRangeException(nameof(field));
        }
    }
}
