// 루프 엔지니어링 12라운드 — .. 로 PID 폴더 안에 되돌아온 링크 · 글자대로 접은 폴더가 없는 cd · .. 뒤의 보통 dev 폴더의 읽기 전용 자동 승인
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop12Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    // ================================================================ d-01 .. 로 PID 폴더 안에 되돌아와 fd · cwd · root 로 간다

    [Theory]
    [InlineData("cd /dev && wc -c /proc/net/../cwd/sda")]              // /proc/net 은 self/net 링크
    [InlineData("cd /proc/1/ns; wc -c ../fd/3")]
    [InlineData("cd /proc/1/net; md5sum ../cwd/sda")]
    [InlineData("wc -c /proc/1/ns/../f[d]/3")]
    [InlineData("wc -c /proc/net/../fd/0")]
    [InlineData("wc -c /proc/n[e]t/.[.]/fd/0")]
    [InlineData("wc -c /proc/thread-self/../exe")]
    [InlineData("cd /dev && wc -c /proc/self/net/../cw[d]/sda")]
    [InlineData("du -sh /proc/net/../root/srv")]
    [InlineData("cat /proc/net/../cwd/a.log")]
    public void 점점으로_되돌아온_PID_폴더의_링크는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Fact]
    public void sftp_read_도_되돌아온_링크는_승인_창() => Assert.False(McpSftpRules.ReadAutoApprovable("/proc/net/../root/srv/a.log"));

    // bash 의 cd 는 글자대로 접은 폴더(/proc/cwd · /var/dev)가 없으면 적힌 그대로 다시 옮긴다
    [Theory]
    [InlineData("cd /dev && cd /proc/net/../cwd && wc -c sda")]
    [InlineData("cd /var/run/../dev && wc -c sda")]
    [InlineData("cd /var/run && cd ../dev && wc -c sda")]
    [InlineData("cd /var/run/../proc && md5sum kmsg")]
    [InlineData("cd /var/run && cd . && cd . && cd . && cd . && cd . && cd . && cd ../dev && wc -c sda")]
    public void 접은_폴더가_없는_cd_뒤의_장치도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ d-02 .. 뒤라도 이름을 더 지난 dev 는 보통 폴더

    [Theory]
    [InlineData("cd /srv/app && tail -n 20 ../logs/dev/app.log")]
    [InlineData("cat /srv/app/../logs/dev/a.log")]
    [InlineData("cd /srv/app && wc -l ../src/dev/main.c")]
    public void 점점_뒤의_보통_dev_폴더는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Fact]
    public void sftp_read_도_보통_dev_폴더는_자동() => Assert.True(McpSftpRules.ReadAutoApprovable("/srv/app/../logs/dev/a.log"));

    // ================================================================ 좁힌 뒤에도 막혀야 하는 것 · 그대로 자동이어야 하는 것

    [Theory]
    [InlineData("wc -c /var/run/../dev/sda")]
    [InlineData("wc -c /srv/app/../../dev/sda")]
    [InlineData("wc -c /proc/net/../root/dev/sda")]
    [InlineData("wc /proc/self/../kmsg")]
    [InlineData("cat /var/run/../dev/shm/a.log")]
    public void 점점_바로_뒤의_dev_는_계속_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("wc -l /proc/self/../cpuinfo")]
    [InlineData("cd /proc/sys; wc -l ../meminfo")]
    [InlineData("cd /srv/app && cd ../logs && wc -l a.log")]
    [InlineData("cd /srv/app && cd ../logs/dev && wc -l a.log")]
    [InlineData("cd /srv/app && cd .. && du -sh *")]
    [InlineData("cd /srv/app && cd .. && find . -name '*.c'")]
    public void 평범한_점점_조회는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
