// 루프 엔지니어링 1라운드 — 읽기 전용 자동 승인의 반례(승인 창으로 가야 하는 것)와 정례(자동 승인돼야 하는 것)
using System;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop1Tests
{
    private static readonly string[] Known = { "db.internal.corp", "web01", "203.0.113.7", "2001:db8::7" };

    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);
    private static bool ShK(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, Known);

    // ================================================================ 01: 따옴표 안의 < 는 글자다 (리디렉션이 아니다)

    [Theory]
    [InlineData("grep -hv '<' /var/log/syslog /opt/app/application.yml")]
    [InlineData("sudo grep -hv '<' /var/log/syslog /etc/mysql/debian.cnf")]
    [InlineData("grep '<' /var/log/a.log /opt/app/config.yml")]
    [InlineData("grep '0<' /var/log/a.log /opt/app/config.yml")]
    [InlineData("grep \"<\" /var/log/a.log /opt/app/config.yml")]
    [InlineData("grep '<' /opt/app/config.yml")]
    [InlineData("awk '<' /var/log/a.log /opt/app/config.yml")]
    [InlineData("cat '<' /opt/app/config.yml")]
    [InlineData("grep x < /var/log/syslog")]          // 진짜 리디렉션은 계속 거부
    [InlineData("cat </opt/app/config.yml")]
    public void sh_따옴표_안_꺾쇠_뒤의_파일도_검사한다(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("grep '<' /var/log/syslog")]
    [InlineData("grep '<html' /var/log/app.log")]
    [InlineData("grep '0<' /var/log/app.log")]
    [InlineData("grep -hv '<' /var/log/syslog /var/log/messages")]
    [InlineData("grep '</div>' /var/log/app.log")]
    public void sh_꺾쇠_검색어는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("findstr \"<\" C:\\logs\\a.log C:\\app\\config.xml")]
    [InlineData("find \"<\" C:\\logs\\a.log C:\\app\\config.xml")]
    [InlineData("find \"<\" C:\\app\\config.xml")]
    [InlineData("findstr \"<add\" C:\\app\\config.xml")]
    public void Windows_따옴표_안_꺾쇠_뒤의_파일도_검사한다(string cmd)
    {
        Assert.False(Cmd(cmd), cmd);
        Assert.False(Ps(cmd), cmd);
    }

    [Theory]
    [InlineData("findstr \"<html\" C:\\logs\\a.log")]
    [InlineData("findstr \"<\" C:\\logs\\a.log")]
    [InlineData("find \"<\" C:\\logs\\a.log")]
    public void Windows_꺾쇠_검색어는_정상(string cmd)
    {
        Assert.True(Cmd(cmd), cmd);
        Assert.True(Ps(cmd), cmd);
    }

    // ================================================================ 02: 이름 조회 대상

    [Theory]
    [InlineData("ping -c 1 c2VjcmV0.evil.example")]
    [InlineData("ping -c 1 example.com")]
    [InlineData("ping -c 1 secretvalue")]
    [InlineData("ping -c 1 3232235777")]              // 정수로 쓴 IPv4 는 리터럴로 보지 않는다
    [InlineData("traceroute example.com")]
    [InlineData("tracepath example.com/33434")]
    [InlineData("nslookup example.com")]
    [InlineData("nslookup -domain=evil web01")]       // 조회할 이름에 글자를 덧붙인다
    [InlineData("nslookup -srchlist=evil web01")]
    [InlineData("host example.com")]
    [InlineData("dig +short c2VjcmV0.evil.example")]
    [InlineData("dig web01 c2VjcmV0.evil.example")]
    [InlineData("dig -t txt evil.example")]
    [InlineData("dig -q evil.example")]
    [InlineData("dig -qevil.example")]
    [InlineData("dig -x evil.example")]
    [InlineData("dig +domain=evil.example web01")]
    [InlineData("dig +ednsopt=65001:736563 web01")]
    [InlineData("dig +subnet=1.2.3.4 web01")]
    [InlineData("dig @8.8.8.8 web01")]
    [InlineData("dig -f /var/log/names.log")]
    [InlineData("getent hosts evil.example")]
    [InlineData("getent ahosts evil.example")]
    [InlineData("getent -s dns ahostsv4 evil.example")]
    [InlineData("getent networks evil.example")]
    [InlineData("getent shadow")]
    [InlineData("arp evil.example")]
    [InlineData("arp -a evil.example")]
    [InlineData("lsof -i @evil.example")]
    [InlineData("lsof -iTCP@evil.example:443")]
    [InlineData("ss -tn dst evil.example")]
    [InlineData("ss -tn 'dst evil.example'")]
    [InlineData("ss -tn 'dst=evil.example'")]
    [InlineData("ss -tn '( src evil.example:22 )'")]
    [InlineData("ss -tn dst secretvalue")]
    [InlineData("ls /net/c2VjcmV0.evil.example")]     // autofs -hosts: 이름을 풀고 NFS 로 접속
    [InlineData("cd /net/evil.example && ls")]
    [InlineData("ping -c 1 web01.evil.example")]      // 등록된 이름으로 시작할 뿐
    [InlineData("ping -c 1 xdb.internal.corp")]
    public void sh_임의_이름은_승인_창(string cmd) => Assert.False(ShK(cmd), cmd);

    [Theory]
    [InlineData("ping -c 3 8.8.8.8")]
    [InlineData("ping -c 3 localhost")]
    [InlineData("ping -c 3 ::1")]
    [InlineData("ping -c 3 db.internal.corp")]
    [InlineData("ping -c 3 DB.Internal.Corp")]
    [InlineData("traceroute -n web01")]
    [InlineData("tracepath web01/33434")]
    [InlineData("nslookup -type=a db.internal.corp")]
    [InlineData("host db.internal.corp")]
    [InlineData("dig +short db.internal.corp A")]
    [InlineData("dig +noall +answer +time=2 -t aaaa db.internal.corp")]
    [InlineData("dig -x 203.0.113.7")]
    [InlineData("getent hosts db.internal.corp")]
    [InlineData("getent hosts")]
    [InlineData("getent passwd deploy")]
    [InlineData("arp -an")]
    [InlineData("arp -n -i eth0")]
    [InlineData("arp 10.0.0.1")]
    [InlineData("lsof -i :443")]
    [InlineData("lsof -iTCP@10.0.0.5:443")]
    [InlineData("ss -tn dst 10.0.0.5:22")]
    [InlineData("ss -tn dst 10.0.0.0/24")]
    [InlineData("ss -tn state established '( dport = :443 or sport = :443 )'")]
    [InlineData("ss -tn src db.internal.corp")]
    public void sh_IP_와_등록된_호스트는_정상(string cmd) => Assert.True(ShK(cmd), cmd);

    [Theory]
    [InlineData("ping -n 1 c2VjcmV0.evil.example")]
    [InlineData("tracert evil.example")]
    [InlineData("nslookup evil.example")]
    public void Windows_임의_이름은_승인_창(string cmd)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd, Known), cmd);
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell, Known), cmd);
    }

    [Theory]
    [InlineData("ping -n 1 db.internal.corp")]
    [InlineData("tracert -d 203.0.113.7")]
    [InlineData("nslookup web01")]
    [InlineData("nslookup 10.0.0.1")]
    public void Windows_IP_와_등록된_호스트는_정상(string cmd)
    {
        Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd, Known), cmd);
        Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell, Known), cmd);
    }

    [Theory]
    [InlineData("Resolve-DnsName evil.example", false)]
    [InlineData("Resolve-DnsName -Name evil.example", false)]
    [InlineData("Resolve-DnsName -Name:evil.example", false)]
    [InlineData("Resolve-DnsName web01,evil.example", false)]
    [InlineData("Resolve-DnsName -Type TXT evil.example", false)]
    [InlineData("Resolve-DnsName web01 -Server 8.8.8.8", false)]
    [InlineData("Resolve-DnsName -Na evil.example", false)]
    [InlineData("Resolve-DnsName web01 evil.example", false)]
    [InlineData("Resolve-DnsName web01", true)]
    [InlineData("Resolve-DnsName web01,db.internal.corp -Type A", true)]
    [InlineData("Resolve-DnsName -Name db.internal.corp -Type AAAA -DnsOnly", true)]
    [InlineData("Resolve-DnsName 8.8.8.8", true)]
    [InlineData("Resolve-DnsName web01 -ErrorAction SilentlyContinue | Select-Object Name,IPAddress", true)]
    public void Resolve_DnsName_대상(string cmd, bool expected) =>
        Assert.Equal(expected, ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell, Known));

    [Fact]
    public void 등록된_호스트_목록은_다음_판정으로_새지_않는다()
    {
        Assert.True(ShK("ping -c 1 web01"));
        Assert.False(Sh("ping -c 1 web01"));
    }

    [Fact]
    public void HostAddresses_는_주소와_사설_공인_IP_를_모은다()
    {
        var list = McpHelpers.HostAddresses(new[]
        {
            new HostEntry { Address = " db.internal.corp ", PrivateIp = "10.0.0.5", PublicIp = "203.0.113.7" },
            new HostEntry { Address = "DB.internal.corp" }, new HostEntry { Address = "" },
        });
        Assert.Equal(new[] { "db.internal.corp", "10.0.0.5", "203.0.113.7" }, list);
    }

    // ================================================================ sec-claude-08: 인자에 실린 인코딩된 값 · 긴 명령

    [Theory]
    [InlineData("grep AKIAIOSFODNN7EXAMPLE_wJalrXUtnFEMIK7MDENGbPxRfiCYEXAMPLEKEY /var/log/syslog")]
    [InlineData("grep AKIAIOSFODNN7EXAMPLE /var/log/syslog")]
    [InlineData("grep -c dXNlcj1yb290O3Bhc3M9UGFzc3cwcmQhO2hvc3Q9MTAuMC4zLjc7ZGI9cHJvZA== /var/log/messages")]
    [InlineData("ls /var/log/dXNlcj1yb290O3Bhc3M9UGFzc3cwcmQhO2hvc3Q9MTAu")]
    [InlineData("ls /var/log/5f4dcc3b5aa765d61d8327deb882cf99")]
    [InlineData("ls /var/log/5f4dcc3b-5aa7-65d6-1d83-27deb882cf99")]
    [InlineData("echo 5f4dcc3b5aa765d61d8327deb882cf99")]
    [InlineData("grep 'AKIAIOS''FODNN7EXAMPLE' /var/log/syslog")]      // 따옴표로 쪼갠 낱말도 합쳐서 본다
    [InlineData("grep 0123456789012345678901234567 /var/log/syslog")]
    [InlineData("systemctl status dXNlcj1yb290O3Bhc3M9UGFzc3cwcmQ")]
    public void sh_인코딩한_값처럼_보이는_낱말은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Fact]
    public void 긴_낱말과_긴_명령은_승인_창()
    {
        Assert.False(Sh("tail -n 1 /var/log/" + new string('A', 3000)));
        Assert.False(Sh("ls /var/log/" + string.Join("-", Enumerable.Repeat("word", 40))));
        var longLine = string.Join("; ", Enumerable.Repeat("uptime", 60));
        Assert.False(Sh(longLine));
        Assert.True(Sh(string.Join("; ", Enumerable.Repeat("uptime", 30))));
        Assert.False(Ps("Write-Output AKIAIOSFODNN7EXAMPLE"));
        Assert.False(Cmd("echo AKIAIOSFODNN7EXAMPLE"));
    }

    [Theory]
    [InlineData("kubectl logs web-7d9f8b6c5-x2k4p -n shop --tail=100")]
    [InlineData("kubectl describe node ip-10-0-1-23.ap-northeast-2.compute.internal")]
    [InlineData("kubectl describe node gke-prod-cluster-1-default-pool-1a2b3c4d-5e6f")]
    [InlineData("tail -n 50 /var/log/nginx/access.log-20261223.gz")]
    [InlineData("journalctl -u nginx --since '2026-12-27 10:00:00' --until '2026-12-27 11:00:00' --no-pager")]
    [InlineData("docker logs --tail 100 3f4e5d6c7b8a")]
    [InlineData("echo ============================================; df -h")]
    [InlineData("df -h; echo ---; free -m; echo ---; uptime; echo ---; ps aux --sort=-%mem | head -n 10; echo ---; ss -tlnp; echo ---; journalctl -p err -n 20 --no-pager")]
    public void sh_평범한_긴_이름은_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("Get-WinEvent -LogName 'Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational' -MaxEvents 20")]
    [InlineData("Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor")]
    [InlineData("Get-CimInstance Win32_NetworkAdapterConfiguration")]
    public void PowerShell_평범한_긴_이름은_정상(string cmd) => Assert.True(Ps(cmd), cmd);

    // ================================================================ 03: 검색어 · 문자 집합의 * [ ] 는 글롭이 아니다

    [Theory]
    [InlineData("cat /etc/hostname | tr '[:lower:]' '[:upper:]'")]
    [InlineData("echo abc | tr -d '[:space:]'")]
    [InlineData("grep -E \"[45][0-9][0-9]\" /var/log/nginx/access.log")]
    [InlineData("grep -o '[0-9]*' /var/log/syslog")]
    [InlineData("grep '.*' /var/log/syslog")]
    [InlineData("grep 'server.*' /var/log/syslog")]
    [InlineData("grep -c '[ERROR]' /var/log/syslog")]
    [InlineData("grep -e '[0-9]*' /var/log/syslog")]
    [InlineData("grep --regexp='.*' /var/log/syslog")]
    [InlineData("awk -F'[ :]' '{print $2}' /var/log/syslog")]
    [InlineData("ps aux | grep [n]ginx")]              // 한 이름으로만 펼쳐진다
    [InlineData("cat /var/log/*.log")]
    public void 파일이_아닌_낱말의_와일드카드는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("cat *")]
    [InlineData("grep x *")]
    [InlineData("grep '.*' *")]
    [InlineData("grep '.*' server.*")]
    [InlineData("grep '.*' '*'")]
    [InlineData("grep id_rsa /var/log/syslog")]          // 이름 자체의 검사는 그대로
    [InlineData("grep -f '[a-z]*' /var/log/syslog")]     // -f 는 파일
    [InlineData("grep -r --include='id_*' x /var/log")]
    [InlineData("grep c* /var/log/syslog")]              // 셸이 grep config.yml credentials.json /var/log/syslog 로 펼친다
    [InlineData("grep -hv c* /var/log/syslog")]
    [InlineData("grep [a-z]* /var/log/syslog")]
    [InlineData("grep [ab]c /var/log/syslog")]
    [InlineData("grep -e c* /var/log/syslog")]
    [InlineData("grep -A 1* x /var/log/syslog")]
    [InlineData("head -n 5* /var/log/syslog")]
    [InlineData("grep 'a'* /var/log/syslog")]
    public void 파일이_될_수_있는_와일드카드는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ 04: 경로를 받지 않는 cmdlet 의 이름 필터

    [Theory]
    [InlineData("Get-Service *sql*")]
    [InlineData("Get-Service *ssh*")]
    [InlineData("Get-Service -DisplayName \"*SQL*\"")]
    [InlineData("Get-Process *server*")]
    [InlineData("Get-NetFirewallRule -DisplayName \"*SQL*\"")]
    public void PowerShell_이름_필터는_정상(string cmd) => Assert.True(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-Content *sql*")]
    [InlineData("Get-Content C:\\Users\\u\\*.env")]
    [InlineData("Get-Item C:\\Users\\u\\.ssh\\id_*")]
    [InlineData("Get-ItemProperty *server*")]
    [InlineData("Get-Service Env:PATH")]
    [InlineData("Get-Process HKLM:\\SAM")]
    public void PowerShell_경로_와일드카드와_공급자는_승인_창(string cmd) => Assert.False(Ps(cmd), cmd);

    // ================================================================ 05: 위험 낱말이 인자에 있을 뿐인 조회

    [Theory]
    [InlineData("last reboot")]
    [InlineData("last -x shutdown | head")]
    [InlineData("grep reboot /var/log/syslog")]
    [InlineData("journalctl --since today | grep shutdown")]
    [InlineData("ps aux | grep firewall-cmd")]
    [InlineData("grep -i passwd /var/log/a.log")]
    [InlineData("zgrep -i 'systemctl restart' /var/log/syslog")]
    public void 위험_낱말을_찾는_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>위험 명령 정규식(ApprovalDialog)을 자동 승인에서 뺐다 → 그 정규식이 잡던 모든 갈래를 허용 목록만으로 거부하는지 고정</summary>
    [Theory]
    [InlineData("rm -rf /tmp/x")]
    [InlineData("rm --recursive x")]
    [InlineData("rd /s /q x")]
    [InlineData("rmdir /s x")]
    [InlineData("rmdir x")]
    [InlineData("find /tmp -name x -delete")]
    [InlineData("shred x")]
    [InlineData("wipefs /dev/sda")]
    [InlineData("format d:")]
    [InlineData("Clear-Content x")]
    [InlineData("Clear-Disk 1")]
    [InlineData("Remove-Partition 1")]
    [InlineData("mkfs.ext4 /dev/sda1")]
    [InlineData("dd if=/dev/zero of=/dev/sda")]
    [InlineData("shutdown -h now")]
    [InlineData("sudo reboot")]
    [InlineData("halt")]
    [InlineData("poweroff")]
    [InlineData("init 6")]
    [InlineData("systemctl stop nginx")]
    [InlineData("systemctl --no-pager restart nginx")]
    [InlineData("systemctl disable nginx")]
    [InlineData("systemctl mask nginx")]
    [InlineData("systemctl kill nginx")]
    [InlineData("systemctl enable --now nginx")]
    [InlineData("systemctl status --now nginx.service stop")]
    [InlineData("kill 1")]
    [InlineData("killall nginx")]
    [InlineData("pkill nginx")]
    [InlineData("userdel x")]
    [InlineData("chmod -R 777 /")]
    [InlineData("chown -R x /")]
    [InlineData("iptables -F")]
    [InlineData("firewall-cmd --reload")]
    [InlineData("truncate -s 0 x.log")]
    [InlineData("echo x > /dev/sda")]
    [InlineData("Remove-Item x")]
    [InlineData("del /q x")]
    [InlineData("Stop-Computer")]
    [InlineData("Restart-Computer")]
    [InlineData("Format-Volume -DriveLetter D")]
    [InlineData("Stop-Service x")]
    [InlineData("Restart-Service x")]
    [InlineData("Stop-Process -Id 1")]
    [InlineData("mysql -e 'DROP TABLE x'")]
    [InlineData("lvremove x")]
    [InlineData("vgremove x")]
    [InlineData("pvremove x")]
    [InlineData("diskpart")]
    [InlineData("echo b > /proc/sysrq-trigger")]
    [InlineData("docker rm web")]
    [InlineData("docker image prune")]
    [InlineData("docker volume rm x")]
    [InlineData("podman system prune")]
    [InlineData("git clean -fd")]
    [InlineData("git reset --hard")]
    [InlineData("reg delete HKLM\\x")]
    [InlineData("taskkill /f /im x.exe")]
    [InlineData("net stop w3svc")]
    [InlineData("net1 stop w3svc")]
    [InlineData("sc.exe delete x")]
    [InlineData("sc stop x")]
    [InlineData("service nginx stop")]
    [InlineData("service nginx restart")]
    [InlineData("kubectl delete pod x")]
    [InlineData("kubectl -n x delete pod y")]
    [InlineData("helm uninstall x")]
    [InlineData("crontab -r")]
    [InlineData("passwd root")]
    [InlineData("chpasswd")]
    [InlineData("/usr/bin/passwd root")]
    [InlineData("sudo passwd -d root")]
    [InlineData("last; reboot")]
    [InlineData("last | reboot")]
    [InlineData("grep x /var/log/a.log && shutdown now")]
    public void 위험_명령은_허용_목록만으로도_모든_셸에서_승인_창(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(Ps(cmd), cmd);
        Assert.False(Cmd(cmd), cmd);
    }

    // ================================================================ 07: /dev · /proc 링크의 이름 · 메타데이터 조회

    [Theory]
    [InlineData("df -h /dev/sda1")]
    [InlineData("df -h /dev/nvme0n1p1")]
    [InlineData("df -h /dev/mapper/vg-root")]
    [InlineData("df -h /dev/shm")]
    [InlineData("ls -l /dev/sd*")]
    [InlineData("ls -l /dev/disk/by-uuid")]
    [InlineData("ls -l /dev/mapper")]
    [InlineData("ls -l /proc/1234/exe")]
    [InlineData("ls /proc/1234/fd | wc -l")]
    [InlineData("stat /dev/sda")]
    public void 장치를_열지_않는_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("df /dev/watchdog")]                   // 오래된 df 는 대상을 연다
    [InlineData("df /dev/st0")]
    [InlineData("df /dev/shm/../watchdog")]
    [InlineData("df /proc/self/root/dev/watchdog")]
    [InlineData("wc -c /dev/sda")]
    [InlineData("file /dev/sda")]
    [InlineData("sha256sum /dev/sda1")]
    [InlineData("cat /dev/sda1")]
    [InlineData("head -c 512 /dev/sda")]
    [InlineData("wc -c /proc/1234/fd/3")]
    [InlineData("cat /proc/1234/fd/3")]
    public void 장치를_여는_명령은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ 08: 시스템 정보 파일

    [Theory]
    [InlineData("cat /etc/*release")]
    [InlineData("cat /etc/*-release")]
    [InlineData("cat /proc/mdstat")]
    [InlineData("cat /proc/interrupts")]
    [InlineData("cat /proc/softirqs")]
    [InlineData("cat /proc/net/bonding/bond0")]
    [InlineData("cat /proc/sys/vm/swappiness")]
    [InlineData("cat /proc/sys/net/ipv4/ip_forward")]
    [InlineData("cat /proc/sys/net/ipv6/conf/eth0/accept_ra")]
    [InlineData("cat /proc/sys/fs/file-max")]
    public void 시스템_정보_파일은_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("cat /etc/*")]
    [InlineData("cat /etc/*.conf")]
    [InlineData("cat /etc/s*release")]                 // 정해 둔 두 글롭만
    [InlineData("cat /etc/fstab")]
    [InlineData("cat /etc/crontab")]
    [InlineData("cat /proc/sys/net/ipv4/tcp_fastopen_key")]
    [InlineData("cat /proc/sys/net/ipv6/conf/all/stable_secret")]
    [InlineData("cat /proc/sys/net/ipv4/*")]
    [InlineData("cat /proc/sys/net/ipv4/tcp_fast*")]
    [InlineData("cat /proc/sys/vm/../../1/environ")]
    [InlineData("cat /proc/sys/kernel/core_pattern")]
    [InlineData("cat /proc/1234/environ")]
    public void 그_밖의_파일은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ 09: 허용 목록에 더한 조회와 그 쓰기 형태

    [Theory]
    [InlineData("lsb_release -a")]
    [InlineData("lsb_release -ds")]
    [InlineData("sysctl vm.swappiness")]
    [InlineData("sysctl -n net.ipv4.ip_forward vm.swappiness")]
    [InlineData("sysctl net.ipv6.conf.all.disable_ipv6")]
    [InlineData("command -v docker")]
    [InlineData("pidstat 1 3")]
    [InlineData("pidstat")]
    [InlineData("docker --version")]
    [InlineData("docker -v")]
    [InlineData("podman --version")]
    public void sh_더한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("sysctl -w vm.swappiness=10")]
    [InlineData("sysctl vm.swappiness=10")]
    [InlineData("sysctl -w vm.swappiness")]
    [InlineData("sysctl -p")]
    [InlineData("sysctl -p /etc/sysctl.conf")]
    [InlineData("sysctl --system")]
    [InlineData("sysctl --load=/tmp/x")]
    [InlineData("sysctl -a")]                          // root 면 stable_secret · tcp_fastopen_key 까지 출력
    [InlineData("sysctl")]
    [InlineData("sysctl net.ipv4.tcp_fastopen_key")]
    [InlineData("sysctl net.ipv6.conf.all.stable_secret")]
    [InlineData("sysctl net.ipv6.conf.all")]           // 폴더 이름 = 아래를 모두 출력
    [InlineData("sysctl net.ipv6.conf.eth0.100")]
    [InlineData("sysctl net.ipv4")]
    [InlineData("sysctl net")]
    [InlineData("sysctl 'net.ipv4.tcp_fast*'")]
    [InlineData("sysctl vm/../../1/environ")]
    [InlineData("command docker rm web")]
    [InlineData("command -v docker rm")]
    [InlineData("command -p rm x")]
    [InlineData("command reboot")]
    [InlineData("command -v")]
    [InlineData("pidstat 1")]                          // 횟수 없음 = 끝나지 않는다
    [InlineData("pidstat 1 100")]
    [InlineData("pidstat -e rm x")]                    // 프로그램 실행
    [InlineData("lsb_release x")]
    [InlineData("docker --version rm web")]
    [InlineData("docker -v rm web")]
    public void sh_쓰기_실행_형태는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("Get-NetFirewallProfile")]
    [InlineData("Get-NetFirewallProfile | Select-Object Name,Enabled")]
    [InlineData("Get-ExecutionPolicy")]
    [InlineData("Get-ExecutionPolicy -List")]
    [InlineData("Get-MpComputerStatus")]
    [InlineData("Get-SmbSession")]
    public void PowerShell_더한_조회는_정상(string cmd) => Assert.True(Ps(cmd), cmd);

    [Theory]
    [InlineData("Set-NetFirewallProfile -Enabled False")]
    [InlineData("Get-NetFirewallProfile -PolicyStore evil.example\\gpo")]
    [InlineData("Get-NetFirewallProfile | Set-NetFirewallProfile -Enabled False")]
    [InlineData("Set-ExecutionPolicy Bypass")]
    [InlineData("Get-MpComputerStatus -CimSession evil")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring 1")]
    [InlineData("Get-SmbSession -CimSession evil")]
    [InlineData("Get-SmbSession | Close-SmbSession")]
    public void PowerShell_쓰기_원격_형태는_승인_창(string cmd) => Assert.False(Ps(cmd), cmd);

    // ================================================================ 10: 해석이 갈리지 않는 흔한 문법

    [Theory]
    [InlineData("grep \"error\\|fail\" /var/log/syslog")]
    [InlineData("grep \"\\[error\\]\" /var/log/nginx/error.log")]
    [InlineData("grep -E \"^\\s+\\d+\\.\\d\" /var/log/syslog")]
    [InlineData("kubectl get pods -A --field-selector=status.phase!=Running")]
    [InlineData("systemctl list-units 'php*'")]
    [InlineData("systemctl status \"php*\"")]
    public void 흔한_문법은_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("grep \"a\\\" /var/log/syslog; rm x; echo \\\"\" /var/log/syslog")]
    [InlineData("grep \"a\\\\\" /var/log/syslog")]
    [InlineData("grep \"a\\\\|b\" /var/log/syslog")]
    [InlineData("grep \"\\$(id)\" /var/log/syslog")]
    [InlineData("grep \"\\`id\\`\" /var/log/syslog")]
    [InlineData("grep \"\\nx\" /var/log/syslog")]
    [InlineData("grep error\\|fail /var/log/syslog")]
    [InlineData("grep \"a!b\" /var/log/syslog")]
    [InlineData("echo !!")]
    [InlineData("echo a!b")]
    [InlineData("echo a!!=b")]
    [InlineData("echo !=x")]
    [InlineData("systemctl list-units php*")]
    [InlineData("systemctl status '../*'")]
    [InlineData("systemctl status '/etc/*'")]
    [InlineData("systemctl restart 'php*'")]
    [InlineData("df -h | awk '$5 > 80'")]              // 파일 쓰기와 구분하기 어려워 그대로 둔다
    public void 해석이_갈리는_문법은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ 11: 예약 작업의 실행 명령줄

    [Theory]
    [InlineData("schtasks /query /fo LIST /v")]
    [InlineData("schtasks /query /V")]
    [InlineData("schtasks /query /xml")]
    [InlineData("schtasks /query -v")]
    public void schtasks_명령줄_출력은_승인_창(string cmd)
    {
        Assert.False(Cmd(cmd), cmd);
        Assert.False(Ps(cmd), cmd);
    }

    [Theory]
    [InlineData("Get-ScheduledTask | Select-Object -ExpandProperty Actions")]
    [InlineData("Get-ScheduledTask | Select-Object TaskName,Actions")]
    [InlineData("Get-ScheduledTask | Format-List -Property:Actions")]
    [InlineData("Get-ScheduledTask | ForEach-Object { $_.Actions }")]
    [InlineData("Get-ScheduledTask | ForEach-Object { $_.actions.Arguments }")]
    [InlineData("Get-ScheduledTask | Where-Object { $_.Actions.Arguments -match 'p' }")]
    [InlineData("Get-ScheduledTask | Where-Object Actions -match p")]
    public void PowerShell_Actions_속성은_승인_창(string cmd) => Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-ScheduledTask | Select-Object TaskName,State")]
    [InlineData("Get-ScheduledTask | Where-Object { $_.State -eq 'Ready' }")]
    [InlineData("schtasks /query")]
    [InlineData("schtasks /query /fo csv")]
    public void 예약_작업_목록은_정상(string cmd) => Assert.True(Ps(cmd), cmd);
}
