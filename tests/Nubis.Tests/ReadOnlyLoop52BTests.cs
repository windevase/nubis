using Xunit;

namespace Nubis.Tests;

/// <summary>루프27 roB27: 비밀을 내는 조회 옵션(systemctl show 속성 · dnf 자세히 · pip freeze), 날짜 글자 속 경로, dpkg-query 너비 표기 (e-03 ~ e-07)</summary>
public class ReadOnlyLoop52BTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, new[] { "10.0.0.5", "db.example.com" });

    // ---------------------------------------------------------------- e-03 systemctl show 속성 허용 목록

    /// <summary>마운트되지 않은 유닛의 Options 는 fstab 의 password= 를 그대로 낸다. 목록에 없는 속성은 모두 승인 창</summary>
    [Theory]
    [InlineData("systemctl show -p Options mnt-nas.mount")]
    [InlineData("systemctl show mnt-nas.mount -p Options --value")]
    [InlineData("systemctl show mnt-nas.mount -pOptions")]
    [InlineData("systemctl show mnt-nas.mount --property=Options")]
    [InlineData("systemctl show mnt-nas.mount --property Options")]
    [InlineData("systemctl show mnt-nas.mount -p options")]
    [InlineData("systemctl show mnt-nas.mount -p ActiveState,Options")]
    [InlineData("systemctl show mnt-nas.mount -p ActiveState -p Options")]
    [InlineData("sudo systemctl show mnt-nas.mount -p Options")]
    [InlineData("systemctl show mnt-nas.mount -p What")]
    [InlineData("systemctl show nginx -p StatusText")]
    [InlineData("systemctl show nginx -p NoSuchProperty")]
    public void systemctl_show_는_허용_목록_밖의_속성이면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("systemctl show nginx -p ActiveState,SubState,LoadState,UnitFileState,Result")]
    [InlineData("systemctl show nginx -p Id -p Names -p Description")]
    [InlineData("systemctl show nginx -p MainPID,NRestarts,ExecMainStatus --value")]
    [InlineData("systemctl show nginx -p ActiveEnterTimestamp,InactiveExitTimestamp,StateChangeTimestamp")]
    [InlineData("systemctl show nginx -p MemoryCurrent,MemoryMax,CPUUsageNSec,TasksCurrent,LimitNOFILE")]
    [InlineData("systemctl show nginx -p FragmentPath,DropInPaths,Restart,User,After,Requires")]
    [InlineData("systemctl show logrotate.timer -p NextElapseUSecRealtime,LastTriggerUSec")]
    [InlineData("sudo systemctl --no-pager show mnt-nas.mount -p ActiveState,Result,Where")]
    [InlineData("systemctl status nginx")]
    public void systemctl_의_흔한_조회는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-04 dnf · yum 자세히

    /// <summary>자세히 보기는 저장소 주소(baseurl — 사용자:토큰@ 이 들 수 있다)를 가리지 않고 낸다</summary>
    [Theory]
    [InlineData("dnf repolist -v")]
    [InlineData("dnf -v repolist")]
    [InlineData("dnf repolist --verbose")]
    [InlineData("dnf --verbose repolist")]
    [InlineData("dnf -qv repolist")]
    [InlineData("dnf -Cv repolist all")]
    [InlineData("yum -C repolist all -v")]
    [InlineData("yum -v repolist")]
    [InlineData("sudo yum -C repolist --verbose")]
    public void 저장소_주소를_내는_자세히_보기는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    /// <summary>원래도 승인 창이던 꼴이 그대로인지</summary>
    [Theory]
    [InlineData("dnf repoinfo")]
    [InlineData("yum repoinfo epel")]
    [InlineData("dnf repo info")]
    [InlineData("dnf repolist -d 10")]
    [InlineData("dnf repolist --debuglevel=10")]
    [InlineData("python -m pip freeze")]
    [InlineData("python3 -m pip freeze")]
    [InlineData("pip inspect")]
    [InlineData("pip config list")]
    [InlineData("date -f /etc/shadow")]
    [InlineData("TZ=/dev/watchdog date")]
    [InlineData("env TZ=/dev/watchdog date")]
    [InlineData("date --file=/etc/shadow")]
    [InlineData("systemctl show")]
    [InlineData("systemctl show mnt-nas.mount")]
    public void 이미_승인_창이던_꼴은_그대로(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("dnf repolist")]
    [InlineData("yum -C repolist all")]
    [InlineData("dnf -q repolist --enabled")]
    [InlineData("dnf list installed")]
    [InlineData("yum -C info nginx")]
    [InlineData("dnf history")]
    public void dnf_의_흔한_조회는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-05 pip

    /// <summary>freeze 는 편집 모드로 설치한 저장소의 원격 주소를 토큰째 낸다 (-e git+https://사용자:토큰@…)</summary>
    [Theory]
    [InlineData("pip freeze")]
    [InlineData("pip3 freeze")]
    [InlineData("sudo pip3 freeze")]
    [InlineData("pip freeze --local")]
    [InlineData("pip freeze --all")]
    [InlineData("pip freeze --exclude-editable")]
    [InlineData("pip freeze | grep -i django")]
    [InlineData("pip list -e")]
    [InlineData("pip list --editable")]
    [InlineData("pip list -le")]
    [InlineData("pip list -v")]
    [InlineData("pip list --verbose")]
    [InlineData("pip show -v requests")]
    [InlineData("pip show --verbose requests")]
    public void pip_의_원격_주소나_자세히_보기는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("pip list")]
    [InlineData("pip3 list --local")]
    [InlineData("pip list --format=freeze")]
    [InlineData("pip list --format=json")]
    [InlineData("pip list --exclude-editable")]
    [InlineData("pip list -o")]
    [InlineData("pip show requests")]
    [InlineData("pip3 show requests flask")]
    public void pip_의_흔한_조회는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-06 날짜 글자 속의 경로

    /// <summary>날짜 글자 맨 앞의 TZ="경로" 는 그 파일을 연다 (watchdog 장치 · 자동 마운트 폴더)</summary>
    [Theory]
    [InlineData("date -d 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("sudo date -d 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("date -d'TZ=\"/dev/watchdog\" now'")]
    [InlineData("date -ud 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("date --date='TZ=\"/dev/watchdog\" now'")]
    [InlineData("date --date 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("date -d '  TZ=\"../../../dev/watchdog\" now'")]
    [InlineData("date -d 'TZ=\"Asia/Seoul\" now'")]
    [InlineData("date -d 'TZ=\"UTC\" now'")]
    [InlineData("date -d 2024/01/01")]
    [InlineData("find /var/log -newermt 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("sudo find /var/log -newermt 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("find /var/log -newerat 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("find /var/log -newerct 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("find /var/log -newerBt 'TZ=\"/dev/watchdog\" now'")]
    [InlineData("find /var/log -type f -not -newermt 'TZ=\"/dev/watchdog\" now' -ls")]
    public void 날짜_글자에_경로나_시간대가_들면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("date")]
    [InlineData("date -u +%FT%TZ")]
    [InlineData("date +%Y/%m/%d")]
    [InlineData("date -d '1 hour ago' '+%F %T'")]
    [InlineData("date -d '2024-01-01 10:00:00 +0900' +%s")]
    [InlineData("date -d @1700000000")]
    [InlineData("date -d '-2 days'")]
    [InlineData("date --date='next monday'")]
    [InlineData("date -dyesterday")]
    [InlineData("find /var/log -newermt 2024-01-01")]
    [InlineData("find /var/log -newermt '2024-01-01 10:00:00' -name '*.log'")]
    [InlineData("find /var/log -newermt '-1 hour'")]
    [InlineData("find /var/log -not -newerat '7 days ago'")]
    [InlineData("find /var/log -newer /var/log/syslog")]
    public void 흔한_날짜는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-07 dpkg-query 너비

    /// <summary>dpkg 는 너비를 strtol(…, 0) 으로 읽는다: 16진수 · 앞 공백 · + 도 수다</summary>
    [Theory]
    [InlineData("dpkg-query -W -f '${Package;0x3B9ACA00}'")]
    [InlineData("dpkg-query -W -f '${Package;0X3B9ACA00}'")]
    [InlineData("dpkg-query -W -f '${Package;-0x3B9ACA00}'")]
    [InlineData("dpkg-query -W -f '${Package; 999999999}'")]
    [InlineData("dpkg-query -W -f '${Package;+999999999}'")]
    [InlineData("dpkg-query -W -f='${Package; -999999999}'")]
    [InlineData("dpkg-query -W --showformat='${Package;0xfffffff}'")]
    [InlineData("dpkg-query -W --showformat '${Version;20} ${Package;0xfffffff}'")]
    [InlineData("dpkg-query -W -f '${Package;0xff}'")]
    [InlineData("dpkg-query -W -f '${Package;+20}'")]
    public void dpkg_query_의_너비는_순수_10진수만(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("dpkg-query -l")]
    [InlineData("dpkg-query -W")]
    [InlineData("dpkg-query -W -f='${Package}\\t${Version}\\n'")]
    [InlineData("dpkg-query -W -f='${Package;-30} ${Version;20}\\n' bash")]
    [InlineData("dpkg-query -W -f='${Package};${Version}\\n'")]
    [InlineData("dpkg-query -W --showformat='${Installed-Size;10} ${Package}\\n'")]
    public void dpkg_query_의_흔한_형식은_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
