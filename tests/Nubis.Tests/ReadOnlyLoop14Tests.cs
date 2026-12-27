// 루프 엔지니어링 14라운드 — /sys · /proc 의 링크를 지난 .. · .. 로 끝나는 cd · /run/shm(→ /dev/shm) 에서 올라간 경로의 읽기 전용 자동 승인
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop14Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    // ================================================================ d-01 /sys 의 링크를 지난 .. 로 허용 위치를 벗어난다

    [Theory]
    [InlineData("cat /sys/class/net/lo/subsystem/../../../opt/app/config.yml")]   // subsystem → /sys/class/net
    [InlineData("cat /sys/class/net/lo/subsystem/.././../../opt/app/*.yml")]
    [InlineData("base64 /sys/class/net/lo/subsystem/../../../opt/app/db.sqlite")]
    [InlineData("cat /sys/block/sda/subsystem/../../../etc/fstab")]
    [InlineData("cat ~/../../sys/block/sda/subsystem/../../../opt/app/config.yml")]
    [InlineData("wc --files0-from=/sys/class/net/lo/subsystem/../../../opt/app/list")]
    [InlineData("cd /sys/class/net/lo/subsystem && cat ../../../opt/app/config.yml")]
    [InlineData("cd /sys/class/net/lo && cat subsystem/../../../opt/app/config.yml")]
    [InlineData("cd /sys/class/net/lo/subsystem/../../../opt/app && cat config.yml")]   // 접은 폴더가 없어 bash 가 적힌 그대로 다시 옮긴다
    [InlineData("cd /sys/class/net/lo/subsystem && cd ../../../opt/app && cat config.yml")]
    [InlineData("cd /sys/class/net/lo/subsystem && cd ../../../opt && cd app && cat config.yml")]
    [InlineData("cat /proc/self/../cpuinfo")]
    public void 커널_링크를_지난_점점으로_읽기는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Fact]
    public void sftp_read_도_sys_안의_점점은_승인_창() =>
        Assert.False(McpSftpRules.ReadAutoApprovable("/sys/class/net/lo/subsystem/../../../opt/app/config.yml"));

    [Theory]
    [InlineData("cat /sys/class/net/lo/mtu")]
    [InlineData("cd /sys/class/net && cat lo/mtu")]
    [InlineData("cd /sys/class/net/lo && cd .. && cat lo/mtu")]
    [InlineData("cd /sys/class/net/lo/../eth0 && cd /var/log && cat syslog")]
    [InlineData("cd /srv/app && cat ../../proc/meminfo")]
    [InlineData("tail /var/log/nginx/../syslog")]
    [InlineData("cd /var/log/nginx && tail ../syslog")]
    [InlineData("wc -l /sys/class/net/eth0/../lo/mtu")]
    public void 평범한_시스템_정보_읽기는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ================================================================ d-02 .. 로 끝나는 cd 는 bash 가 다시 옮기지 않는다

    [Theory]
    [InlineData("cd /var/www/html && cd .. && du -sh */*")]
    [InlineData("cd /srv/app/.. && du -sh */logs")]
    [InlineData("cd /srv/app && cd .. && wc -l */main.c")]
    [InlineData("cd /srv/app/src && cd ../.. && md5sum */package.json")]
    [InlineData("cd /srv/app && cd .. && du -sh dev/logs")]
    public void 점점으로_끝나는_cd_뒤의_하위_폴더_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("cd /var/run && cd ../dev/shm && cd .. && wc -c sda")]
    [InlineData("cd /var/run/../dev && cd . && wc -c sda")]
    [InlineData("cd /var/run; cd ..; wc -c dev/sda")]
    [InlineData("cd -P /var/run/.. && wc -c dev/sda")]
    [InlineData("cd /proc/net/../cwd && cd .. && wc -c dev/sda")]
    public void 다시_옮길_수_있는_cd_뒤의_장치는_계속_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ j-01 Debian 의 /run/shm 은 /dev/shm 링크 → 그 위는 /dev

    [Theory]
    [InlineData("wc -c /run/shm/../zero")]
    [InlineData("wc -c /var/run/shm/../zero")]
    [InlineData("wc -c /var/lock/../shm/../zero")]
    [InlineData("md5sum /run/shm/../watchdog")]
    [InlineData("df /run/shm/../watchdog")]
    [InlineData("sha256sum /run/shm/./../sda")]
    [InlineData("wc -c /run/shm/x/../../zero")]
    [InlineData("wc -c /run/sh?/../zero")]
    [InlineData("wc -c /run/*/.[.]/zero")]
    [InlineData("cd /run/shm && wc -c ../zero")]
    [InlineData("cd /run/shm; wc -c ../zero")]
    [InlineData("cd /run && cd shm && md5sum ../watchdog")]
    [InlineData("cd /var/run/../shm && wc -c ../zero")]
    [InlineData("cd /run/shm && cd ../mapper && md5sum root")]
    [InlineData("cd -P /run/shm/.. && wc -c zero")]
    [InlineData("cd shm; wc -c ../zero")]
    public void run_shm_에서_올라간_장치는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ls /run/shm/..")]
    [InlineData("du -sh /run/shm")]
    [InlineData("wc -c /run/shm/a.bin")]
    [InlineData("wc -c /run/shm/x/../a.bin")]
    [InlineData("cd /run/shm && cd .. && wc -c utmp")]   // 글자대로 접은 /run 으로 간다
    [InlineData("wc -l /srv/shm/../a.txt")]
    [InlineData("cd app; wc -l ../a.txt")]
    public void shm_의_평범한_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
