// 루프 엔지니어링 10라운드 — 종류를 넘는 글자 범위([A-z]) · .. 로 되돌아온 /proc · /sys · bash 의 ~+ · 글롭이 아닌 검색어 · du 의 읽기 전용 자동 승인
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop10Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);

    // ================================================================ j-01 종류를 넘는 글자 범위는 _ 같은 기호도 품는다

    [Theory]
    [InlineData("cat /var/log/app/id[A-z]rsa")]
    [InlineData("cat /var/log/app/id[0-z]rsa")]
    [InlineData("cat /var/log/app/id[Z-a]rsa")]
    [InlineData("cat /var/log/app/id[a-cA-z]rsa")]
    [InlineData("cat /var/log/app/id[!0-z]rsa")]
    [InlineData("grep -r x /var/log/app/id[A-z]rsa")]
    [InlineData("cat /var/log/mysql/.mysql[A-z]history")]
    [InlineData("wc /sys/kernel/tracing/trace[A-z]pipe")]
    [InlineData("sudo wc -l /sys/kernel/tracing/trace[A-z]pipe")]
    [InlineData("cat /sys/kernel/tracing/trace[A-z]pipe")]
    [InlineData("tail -n 2 /sys/kernel/tracing/trace[0-z]pipe")]
    public void 종류를_넘는_글자_범위는_기호로도_펼쳐진다(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ j-02 · d-01 .. 로 되돌아온 /proc · /sys

    [Theory]
    [InlineData("wc /proc/sys/../kmsg")]
    [InlineData("sudo wc -l /proc/sys/../kmsg")]
    [InlineData("wc /proc/self/../kmsg")]
    [InlineData("wc /proc/1/../kmsg")]
    [InlineData("wc /proc/1/net/../../kmsg")]
    [InlineData("wc -c /proc/1/../[k]msg")]
    [InlineData("wc /proc/self/.[.]/kmsg")]
    [InlineData("sha256sum /proc/s*/../kmsg")]
    [InlineData("md5sum /proc/sys/../kcore")]
    [InlineData("cd /proc/sys && wc ../kmsg")]
    [InlineData("cd /proc/sys; wc ../kmsg")]
    [InlineData("cd /proc/self; wc ../kmsg")]
    [InlineData("wc -c /proc/self/../self/f[d]/0")]
    [InlineData("wc -c /sys/fs/../kernel/tracing/trace_pip[e]")]
    [InlineData("wc /sys/class/net/eth0/device/subsystem/../../kernel/tracing/trace_pip[e]")]   // 링크 뒤의 .. 는 글자대로 접히지 않는다
    [InlineData("cat /sys/class/net/eth0/device/subsystem/../../kernel/tracing/trace_pip[e]")]
    public void 점점으로_되돌아온_특수_파일은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("cd / && wc ~+/dev/sda")]
    [InlineData("cd / && wc -c ~+/[d]ev/sda")]
    [InlineData("cd /dev && cd /tmp && wc -c ~-/sda")]
    [InlineData("cd /proc && wc -c ~+/kmsg")]
    [InlineData("cd / && cd ~+/proc && wc kmsg")]
    [InlineData("cd /srv && wc -c ~1/sda")]
    [InlineData("wc ~nobody/dev/sda")]                                 // 홈이 / 인 계정
    [InlineData("wc ~nobody/proc/self/../kmsg")]
    [InlineData("wc -c ~sys/sda")]                                     // Debian 의 sys 계정은 홈이 /dev
    [InlineData("cd ~sys && wc -c sda")]
    public void 물결표로_적은_다른_폴더의_장치도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ j-03 sftp_read 는 cat 과 같은 규칙

    [Theory]
    [InlineData("/sys/kernel/tracing/trace_pipe")]
    [InlineData("/sys/kernel/tracing/per_cpu/cpu0/trace_pipe_raw")]
    [InlineData("/sys/kernel/tracing/instances/a/../../trace_pipe")]
    [InlineData("/sys/fs/../kernel/tracing/trace_pipe")]
    [InlineData("/proc/kmsg")]
    [InlineData("/proc/self/../kmsg")]
    [InlineData("/dev/shm/a.log")]
    [InlineData("/proc/1/root/srv/a.log")]
    public void sftp_read_도_끝나지_않는_파일은_승인_창(string path) => Assert.False(McpSftpRules.ReadAutoApprovable(path), path);

    [Theory]
    [InlineData("/var/log/syslog")]
    [InlineData("/opt/app/logs/app.log")]
    [InlineData("/proc/meminfo")]
    [InlineData("/proc/net/tcp")]
    [InlineData("/proc/1/status")]
    [InlineData("/sys/class/net/eth0/speed")]
    [InlineData("/etc/os-release")]
    public void sftp_read_의_허용_위치는_그대로_자동(string path) => Assert.True(McpSftpRules.ReadAutoApprovable(path), path);

    // ================================================================ d-02 파일이 아닌 검색어는 글롭이 아니다

    [Theory]
    [InlineData("journalctl -u app -g '[[]ERROR[]]'")]
    [InlineData("journalctl -u app --grep='[[]ERROR[]]'")]
    [InlineData("journalctl -g '[0-9:]*error[^a-z]*'")]
    [InlineData("journalctl -u app -g '[^,]*key'")]
    [InlineData("journalctl -u app -g 's[^ ]*d'")]
    [InlineData("pgrep -fa '[[]error[]]'")]
    public void 검색어의_묶음은_비밀_이름과_견주지_않는다(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("findstr /r \"[[]ERROR[]]\" C:\\inetpub\\logs\\LogFiles\\a.log")]
    [InlineData("findstr /i /r /c:\"[[]ERROR[]]\" C:\\inetpub\\logs\\LogFiles\\a.log")]
    public void findstr_검색_문자열의_묶음도_같다(string cmd)
    {
        Assert.True(Cmd(cmd), cmd);
        Assert.True(Ps(cmd), cmd);
    }

    [Theory]
    [InlineData("journalctl -g /home/u/.ssh/id_rsa")]                  // 이름 자체의 검사는 그대로
    [InlineData("journalctl --file='/home/u/.ssh/id_[r]sa'")]
    [InlineData("journalctl -g '[[]x[]]' '/home/u/.ssh/id_[r]sa'")]
    [InlineData("journalctl -g '/home/u/.ssh/id_[r]sa' '/home/u/.ssh/id_[r]sa'")]   // 같은 글자라도 위치 인자는 본다
    [InlineData("pgrep -F '/home/u/.ssh/id_[r]sa'")]
    [InlineData("pgrep --pidf '/home/u/.ssh/id_[r]sa' x")]
    public void 파일_자리의_글롭은_계속_견준다(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("findstr x C:\\Users\\u\\.ssh\\id_*")]
    [InlineData("findstr /g:C:\\Users\\u\\.ssh\\id_* C:\\inetpub\\logs\\LogFiles\\a.log")]
    [InlineData("findstr /c:x C:\\inetpub\\logs\\LogFiles\\server.*")]
    [InlineData("findstr server.* C:\\inetpub\\logs\\LogFiles\\a.log server.*")]
    public void findstr_파일_자리의_글롭은_계속_견준다(string cmd)
    {
        Assert.False(Cmd(cmd), cmd);
        Assert.False(Ps(cmd), cmd);
    }

    [Theory]
    [InlineData("findstr \"\" C:\\inetpub\\logs\\LogFiles\\a.log")]
    [InlineData("findstr x \"\" C:\\inetpub\\logs\\LogFiles\\a.log")]
    public void findstr_빈_인자도_예외_없이_판정한다(string cmd)
    {
        Assert.Null(Record.Exception(() => Cmd(cmd)));
        Assert.Null(Record.Exception(() => Ps(cmd)));
    }

    // ================================================================ d-03 du 는 대상의 내용을 열지 않는다

    [Theory]
    [InlineData("du -sh --exclude=/proc/* /")]
    [InlineData("du -sh --exclude=/proc/* --exclude=/sys/* /")]
    [InlineData("du -sh --exclude=/dev/* /")]
    [InlineData("du -sh /proc/*")]
    [InlineData("du -sh --exclude=/proc/1 /proc/*")]
    [InlineData("cd /proc && du -sh *")]
    [InlineData("wc -l /proc/net/*")]
    public void 크기만_보는_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("du -sh /proc/1/r*/srv")]
    [InlineData("du -sh /proc/*/*")]
    [InlineData("du -sh /[d]ev/shm/x")]
    [InlineData("du -X /proc/km* /srv")]                               // 제외 목록 파일은 읽는다
    [InlineData("du --exclude-from /proc/km* /srv")]
    [InlineData("du -shL /proc/*")]                                    // 링크를 따라 /proc/PID/root 로 나간다
    [InlineData("du --files0-from=/proc/km*")]
    [InlineData("du --exclude=/proc/* /[d]ev/shm/x")]
    [InlineData("wc /proc/net/../km*")]
    [InlineData("wc /proc/n*/*")]
    [InlineData("file /proc/kcore")]
    public void du_라도_링크와_장치와_목록_파일은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ 평범한 조회는 그대로 자동

    [Theory]
    [InlineData("cat /var/log/app[a-z].log")]
    [InlineData("cat /var/log/[A-z]*.log")]
    [InlineData("cat /var/log/app-[0-9a-f][0-9a-f].log")]
    [InlineData("tail -n 5 /var/log/id[a-z]rsa.log")]
    [InlineData("wc -l /proc/self/../cpuinfo")]
    [InlineData("cd /proc/sys; wc -l ../meminfo")]
    [InlineData("wc -l /sys/class/net/eth0/../lo/mtu")]
    [InlineData("wc -l ~/app/main.c")]
    [InlineData("wc -l ~/dev/app/*.c")]
    [InlineData("wc -l ~deploy/app/main.c")]
    [InlineData("ls ~deploy/dev/app")]
    [InlineData("cat ../logs/app.log")]
    public void 평범한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);
}
