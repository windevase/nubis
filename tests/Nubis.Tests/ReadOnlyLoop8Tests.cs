// 루프 엔지니어링 8라운드 — 폴더 이름을 와일드카드로 적은 특수 경로(/[d]ev · /[p]roc/…/root · trace_pipe · 비밀 이름)의 읽기 전용 자동 승인
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop8Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    // ================================================================ /dev 아래

    [Theory]
    [InlineData("wc /[d]ev/zero")]
    [InlineData("wc -c /[d]ev/sda")]
    [InlineData("md5sum /[^]x]ev/sda")]
    [InlineData("sha256sum /[^a]ev/sda")]
    [InlineData("cksum /[[:alpha:]]ev/sda")]
    [InlineData("sha1sum /[a-z]ev/sda")]
    [InlineData("sha512sum /d[e]v/sda")]
    [InlineData("wc /de?/zero")]
    [InlineData("wc /d*/zero")]
    [InlineData("du -s /[d]ev/shm/x")]
    [InlineData("wc /./[d]ev//zero")]
    [InlineData("wc /[d]ev/[n]ull")]                                   // null 이 아닌 이름으로도 펼쳐질 수 있는지 따지지 않는다
    [InlineData("wc /srv/../[d]ev/zero")]
    [InlineData("wc /var/run/../dev/sda")]                             // /var/run 은 /run 으로 가는 링크다
    [InlineData("wc /var/run/.[.]/dev/sda")]
    [InlineData("wc ../../[d]ev/sda")]
    [InlineData("sudo wc /[d]ev/sda")]
    [InlineData("/usr/bin/md5sum /[d]ev/sda")]
    [InlineData("uptime; wc /[d]ev/sda")]
    public void 와일드카드로_적은_dev_는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("cd /[d]ev && wc sda")]
    [InlineData("cd /[d]ev; wc -c sda")]
    [InlineData("cd /d*; md5sum sda")]
    [InlineData("cd /[d]ev/mapper && wc x")]
    [InlineData("cd /; wc dev/sda")]
    [InlineData("cd /; wc [d]ev/sda")]
    [InlineData("cd / && wc [d]ev/sda")]
    [InlineData("cd /; cd [d]ev; wc sda")]
    [InlineData("cd /var/run/..; wc dev/sda")]
    [InlineData("cd /srv; cd .[.]; wc dev/sda")]
    [InlineData("cd /proc/self; wc root/dev/sda")]
    [InlineData("cd /proc; cd self/fd; wc 0")]
    [InlineData("cd /[p]roc/self && wc fd/0")]
    public void cd_로_옮긴_뒤의_장치도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ /proc 링크 · 끝나지 않는 /proc · /sys 파일

    [Theory]
    [InlineData("wc /[p]roc/self/root/dev/sda")]
    [InlineData("wc /proc/self/[r]oot/dev/sda")]
    [InlineData("wc /proc/self/r*/dev/sda")]
    [InlineData("wc /proc/self/f[d]/0")]
    [InlineData("md5sum /proc/1/[^]x]xe")]
    [InlineData("wc /proc/[k]msg")]
    [InlineData("wc /[p]roc/kmsg")]
    [InlineData("wc /proc/./kmsg")]
    [InlineData("wc /proc/km*")]
    [InlineData("wc /proc/*")]
    [InlineData("cd /proc && wc kmsg")]
    [InlineData("cd /proc; wc kmsg")]
    [InlineData("md5sum /proc/kcore")]
    [InlineData("md5sum /proc/[k]core")]
    [InlineData("wc /sys/kernel/tracing/trace_pip[e]")]
    [InlineData("wc /sys/kernel/[t]racing/trace_p*")]
    [InlineData("wc /sys/kernel/debug/tracing/per_cpu/cpu0/trace_pip?")]
    [InlineData("wc /[s]ys/kernel/tracing/trace_pip?_raw")]
    [InlineData("cat /sys/kernel/tracing/trace_pip[e]")]
    [InlineData("head -n 5 /sys/kernel/tracing/[^]x]race_pipe_ra?")]
    [InlineData("grep x /sys/kernel/tracing/*")]
    [InlineData("cat /sys/kernel/tracing/per_cpu/cpu0/trace_p*")]
    public void 와일드카드로_적은_proc_sys_특수_파일은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ 허용 폴더 안의 비밀 이름

    [Theory]
    [InlineData("cat /var/log/[^]x]redentials.json")]
    [InlineData("cat /var/log/[[:alpha:]]redentials.json")]
    [InlineData("cat /var/log/[c,]redentials.json")]
    [InlineData("cat /var/log/[B-C]redentials.json")]                  // 로캘에 따라 범위에 소문자가 든다
    [InlineData("cat /var/log/[^]x]d_rsa")]
    [InlineData("cat /var/log/[\"^\"c]redentials.json")]               // 따옴표로 감싼 ^ · ] 는 글자
    [InlineData("cat /var/log/[a']'c]redentials.json")]
    [InlineData("cat /var/log/[0']'[c]redentials.json")]
    public void 해석이_갈리는_묶음으로_적은_비밀_이름은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Fact]
    public void 거꾸로_된_범위도_예외_없이_판정한다()
    {
        Assert.True(Sh("cat /var/log/app[9-0].log"));
        Assert.True(Sh("cat /var/log/app[z-a].log"));
    }

    // ================================================================ 평범한 조회는 그대로 자동

    [Theory]
    [InlineData("ls /proc/[0-9]*/comm")]
    [InlineData("ls -l /proc/[0-9]*/exe")]                             // ls 는 대상을 열지 않는다
    [InlineData("ls /[d]ev/sd*")]
    [InlineData("ls -l /dev/sd[a-z]")]
    [InlineData("stat /dev/sd[a-z]")]
    [InlineData("cat /var/log/[a-z]*.log")]
    [InlineData("cat /var/log/app-[0-9][0-9].log")]
    [InlineData("tail -n 20 /var/log/nginx/*.log")]
    [InlineData("grep -c error /var/log/app[1-3].log")]
    [InlineData("grep '[^]]x' /var/log/app[1-3].log")]
    [InlineData("ps aux | grep [n]ginx")]
    [InlineData("wc -l /proc/[0-9]*/status")]
    [InlineData("wc -l /proc/net/tcp")]
    [InlineData("wc -l /var/log/*.log")]
    [InlineData("wc -l /var/log/[a-z]*/*.log")]
    [InlineData("wc -l /srv/[a-z]*/dev/*.log")]                        // / 바로 아래가 아닌 dev
    [InlineData("wc -l ~/dev/app/*.c")]
    [InlineData("wc -l dev/*.c")]
    [InlineData("wc -l *")]
    [InlineData("wc -c /dev/null")]
    [InlineData("md5sum /etc/*.conf")]
    [InlineData("md5sum /opt/app[1-2]/\"my app\".jar")]                // 묶음 밖의 따옴표
    [InlineData("du -sh /*")]
    [InlineData("du -sh /[d]ev")]                                      // 폴더 자체
    [InlineData("du -sh /home/*/*")]
    [InlineData("du -sh ../*")]
    [InlineData("cd /; du -sh *")]
    [InlineData("cd / && du -sh * 2>/dev/null")]
    [InlineData("cd /srv; wc -l dev/x.c")]
    [InlineData("cd /proc; wc -l cpuinfo")]
    [InlineData("cd /proc/1; wc -l status")]
    [InlineData("cd /var/log; du -sh *")]
    [InlineData("cd /; find . -maxdepth 2 -path '*/x*'")]
    [InlineData("find / -xdev -path '/???/cache' -type d")]            // 이름과 비교만 한다
    [InlineData("cat /sys/class/net/eth0/statistics/*_bytes")]
    [InlineData("wc -l /sys/class/net/eth0/statistics/*")]
    [InlineData("df -h /dev/sda1")]
    public void 평범한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);
}
