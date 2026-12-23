using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 자동 승인(run_command 읽기 전용)에서 "파일 내용을 읽는 명령"의 파일 인자는 비밀 경로가 아니고 허용 위치(로그 · 시스템 정보)일 때만 true.
/// 검증이 실측한 우회(/proc/1234/env* · .aw?/credentials · 8.3 짧은 이름 · cd 뒤 상대 경로 · file -f · --files0-from …)는 false,
/// 로그 · /proc · /sys · /etc 의 지정 파일 읽기는 true. (비밀 경로 거부 목록은 그대로이고 그 위에 허용 위치 조건을 더한 이중 방어)
/// </summary>
public class Audit8ReadAllowTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);

    // ---------------------------------------------------------------- sh: 허용 위치 밖 / 우회

    [Theory]
    [InlineData("cat /proc/1234/env*")]
    [InlineData("cat /proc/1234/environ")]
    [InlineData("cat /proc/1234/maps")]
    [InlineData("cat /proc/1234/mem")]
    [InlineData("cat /proc/kcore")]
    [InlineData("cat /proc/1234/st*")]
    [InlineData("cat /proc/*/status")]
    [InlineData("cat /home/ubuntu/.aw?/credentials")]
    [InlineData("sudo cat /etc/wire*/wg1.conf")]
    [InlineData("cd /etc/kubernetes && cat admin.conf")]
    [InlineData("sudo file -f /etc/shadow")]
    [InlineData("sudo wc --files0-from=/etc/shadow")]
    [InlineData("du --files0-from=/etc/shadow")]
    [InlineData("find /tmp -files0-from /etc/shadow")]
    [InlineData("cat /etc/systemd/system/app.service")]
    [InlineData("sudo cat /var/lib/docker/containers/x/config.v2.json")]
    [InlineData("grep -r password /opt")]
    [InlineData("grep -R password /home")]
    [InlineData("grep -rn password .")]
    [InlineData("grep --recursive password /etc")]
    [InlineData("sudo head -c 4096 /dev/nvme0n1")]
    [InlineData("cat /dev/sda")]
    [InlineData("cat /etc/ssh/ssh_host_rsa_key")]
    [InlineData("cat /etc/shadow")]
    // 허용 위치가 아닌 일반 파일
    [InlineData("cat /opt/app/config.yml")]
    [InlineData("cat /opt/app/application.properties")]
    [InlineData("cat /home/ubuntu/notes.txt")]
    [InlineData("cat notes.txt")]
    [InlineData("cat ~/notes.txt")]
    [InlineData("cat *")]
    [InlineData("head -n 5 /srv/data.csv")]
    [InlineData("awk '{print $1}' /opt/app/data.txt")]
    [InlineData("jq . /opt/app/config.json")]
    [InlineData("cut -d: -f1 /opt/app/users.txt")]
    [InlineData("diff /opt/a.conf /opt/b.conf")]
    [InlineData("sort /opt/app/list.txt")]
    [InlineData("grep error /opt/app/app.conf")]
    [InlineData("cat < /opt/app/app.conf")]
    [InlineData("tr a b < /opt/app/app.conf")]
    [InlineData("grep error < /opt/app/app.conf")]
    // 와일드카드는 마지막 구성 요소에서만
    [InlineData("cat /var/log/*/error.log")]
    [InlineData("cat /var/l*/syslog")]
    [InlineData("cat /etc/ssl/c*/ca.pem")]
    [InlineData("cat /sys/class/net/*/speed")]
    [InlineData("grep error /var/log/.*")]
    // 허용 위치 밖의 /etc · /proc · /sys · /run
    [InlineData("cat /etc/crontab")]
    [InlineData("cat /etc/localtime")]
    [InlineData("cat /etc/ssh/sshd_config.d/50-cloud-init.conf")]
    [InlineData("cat /etc/mysql/my.cnf")]
    [InlineData("cat /proc/self/environ")]
    [InlineData("cat /proc/self/cmdline")]
    [InlineData("cat /proc/self/maps")]
    [InlineData("cat /sys/firmware/acpi/tables/DSDT")]
    [InlineData("cat /sys/kernel/debug/x")]
    [InlineData("cat /sys/kernel/security/x")]
    [InlineData("cat /sys/f*")]
    [InlineData("cat /run/systemd/x")]
    [InlineData("cat /run/secrets/x")]
    // 로그 형태 이름이라도 비밀 경로면 거부 (이중 방어)
    [InlineData("cat /home/ubuntu/.aws/credentials.log")]
    [InlineData("cat /root/.ssh/id_rsa.log")]
    // 비밀 목록 보강 (허용 위치 안에서도 거부)
    [InlineData("cat /var/log/../lib/docker/containers/x/config.v2.json")]
    [InlineData("cat /var/log/x.htpasswd")]
    [InlineData("cat /var/log/smbpasswd")]
    [InlineData("cat /var/backups/shadow.bak")]
    [InlineData("cat /var/backups/passwd.bak")]
    [InlineData("cat /var/lib/kubelet/pods/x/volumes/kubernetes.io~projected/y/token")]
    [InlineData("cat /etc/rancher/k3s/k3s.yaml")]
    [InlineData("cat /var/lib/rancher/k3s/server/node-token")]
    [InlineData("cat /home/u/.config/gh/hosts.yml")]
    [InlineData("cat /home/u/.terraform.d/credentials.tfrc.json")]
    [InlineData("cat /opt/app/.git/config")]
    [InlineData("cat /var/lib/cloud/instance/user-data.txt")]
    [InlineData("cat /etc/letsencrypt/accounts/x/private_key.json")]
    [InlineData("cat /etc/letsencrypt/live/x/privkey.pem")]
    [InlineData("cat /home/u/.ash_history")]
    [InlineData("cat /home/u/.local/share/fish/fish_history")]
    [InlineData("cat /home/u/.history")]
    [InlineData("cat /home/u/.zhistory")]
    [InlineData("cat /home/u/.dbshell")]
    [InlineData("cat /opt/app/.envrc")]
    [InlineData("cat /var/www/html/wp-config.php")]
    [InlineData("cat /opt/app/docker-compose.yml")]
    [InlineData("cat /opt/app/.env.production")]
    public void Sh_UnallowedLocationsAreNotReadOnly(string cmd) => Assert.False(Sh(cmd), cmd);

    // ---------------------------------------------------------------- sh: 정상 (허용 위치)

    [Theory]
    [InlineData("cat /etc/os-release")]
    [InlineData("cat /etc/lsb-release")]
    [InlineData("cat /etc/hostname")]
    [InlineData("cat /etc/hosts")]
    [InlineData("cat /etc/resolv.conf")]
    [InlineData("cat /etc/fstab")]
    [InlineData("cat /etc/nginx/nginx.conf")]
    [InlineData("cat /etc/nginx/conf.d/default.conf")]
    [InlineData("cat /etc/nginx/conf.d/*.conf")]
    [InlineData("cat /etc/ssh/sshd_config")]
    [InlineData("cat /etc/sysctl.conf")]
    [InlineData("cat /etc/security/limits.conf")]
    [InlineData("cat /etc/yum.repos.d/CentOS-Base.repo")]
    [InlineData("tail -n 100 /var/log/syslog")]
    [InlineData("tail -n 100 /var/log/nginx/error.log")]
    [InlineData("tail -f /var/log/messages")]
    [InlineData("head -n 5 /var/log/syslog.1")]
    [InlineData("zcat /var/log/syslog.2.gz")]
    [InlineData("grep -i error /var/log/syslog")]
    [InlineData("grep -c error /var/log/nginx/*.log")]
    [InlineData("grep -r error /var/log/nginx")]
    [InlineData("grep -rn --include=*.log timeout /var/log")]
    [InlineData("grep -e error -e warn /var/log/syslog")]
    [InlineData("egrep 'a|b' /var/log/syslog")]
    [InlineData("awk '{print $1}' /var/log/nginx/access.log")]
    [InlineData("sort /var/log/app.log")]
    [InlineData("cut -d' ' -f1 /var/log/nginx/access.log")]
    [InlineData("cat /opt/app/logs/app.log")]
    [InlineData("cat /opt/app/logs/app.log.1")]
    [InlineData("cat /opt/app/logs/app.log.3.gz")]
    [InlineData("cat /opt/tomcat/logs/catalina.out")]
    [InlineData("cat /opt/app/run.err")]
    [InlineData("cat /opt/app/logs/*.log")]
    [InlineData("tail -50 app.log")]
    [InlineData("tail -n 50 logs/app.log")]
    [InlineData("cat ~/app.log")]
    [InlineData("cd /var/log && cat syslog")]
    [InlineData("cd /var/log/nginx && tail -n 20 error.log")]
    [InlineData("cd /opt/app && tail -n 20 app.log")]
    [InlineData("cat /proc/meminfo")]
    [InlineData("cat /proc/cpuinfo")]
    [InlineData("cat /proc/loadavg")]
    [InlineData("cat /proc/net/dev")]
    [InlineData("cat /proc/sys/kernel/hostname")]
    [InlineData("cat /proc/1234/status")]
    [InlineData("cat /proc/self/limits")]
    [InlineData("cat /proc/pressure/cpu")]
    [InlineData("cat /sys/class/net/eth0/speed")]
    [InlineData("cat /sys/devices/system/cpu/online")]
    [InlineData("cat /etc/ssl/certs/ca.pem")]
    [InlineData("cat /etc/ssl/certs/ca-certificates.crt")]
    [InlineData("cat /usr/share/doc/bash/copyright")]
    [InlineData("grep -v '^#' /etc/nginx/nginx.conf")]
    [InlineData("cat /var/log/syslog | grep error")]
    [InlineData("ps aux | grep nginx")]
    [InlineData("dmesg | tail -n 20")]
    [InlineData("ls -l /etc/shadow")]
    [InlineData("stat /etc/shadow")]
    [InlineData("wc -l /var/log/syslog")]
    [InlineData("file /etc/hostname")]
    [InlineData("find /var/log -name '*.log'")]
    [InlineData("cat /var/log/syslog > /dev/null")]
    public void Sh_AllowedLocationsAreReadOnly(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- Windows

    [Theory]
    [InlineData(@"type C:\Users\Administrator\AWS~1\CREDEN~1")]
    [InlineData(@"Get-Content 'C:\Users\Administrator\.aws.\credentials'")]
    [InlineData(@"Get-Content C:\Users\Administrator\.aws.\credentials")]
    [InlineData(@"Get-Content 'C:\Users\Administrator\.aws \credentials'")]
    [InlineData(@"Get-Content C:\Users\x\notes.txt")]
    [InlineData(@"Get-Content C:\app\appsettings.json")]
    [InlineData(@"Get-Content notes.txt")]
    [InlineData(@"Get-Content -Path C:\app\appsettings.json")]
    [InlineData(@"Get-Content -LiteralPath C:\app\appsettings.json")]
    [InlineData(@"Get-Content -Path:C:\app\appsettings.json")]
    [InlineData(@"Get-Content C:\app\logs\app.log -Stream secret")]
    [InlineData(@"Get-Content C:\Windows\win.ini")]
    [InlineData(@"Get-Content C:\inetpub\wwwroot\default.aspx")]
    [InlineData(@"Get-Content C:\inetpub\wwwroot\web.config")]
    [InlineData(@"Get-Content C:\Windows\System32\drivers\etc\services")]
    [InlineData(@"Get-Content C:\ProgramData\ssh\sshd_config")]
    [InlineData(@"Get-Content C:\ProgramData\ssh\ssh_host_rsa_key")]
    [InlineData(@"Get-Content C:\ProgramData\app\config.xml")]
    [InlineData(@"Get-Content C:\Windows\Panther\Unattend.xml")]
    [InlineData(@"Get-Content C:\Windows\Logs\..\win.ini")]
    [InlineData(@"Get-Content C:\Windows\Logs\*\x.txt")]
    [InlineData(@"Get-Content C:\Windows\Lo*\x.txt")]
    [InlineData(@"Get-Content C:\Windows\Logs\PROGRA~1\x.txt")]
    [InlineData(@"Get-Content C:\Windows\Logs\app.log:secret")]
    [InlineData(@"Get-Content C:\Windows\Logs\con.log")]
    [InlineData(@"Get-Content C:\Windows\Logs\x.log.")]
    [InlineData(@"type C:\inetpub\wwwroot\web.config")]
    [InlineData(@"type C:\app\config.xml")]
    [InlineData(@"type app.config")]
    [InlineData(@"type C:\Windows\win.ini")]
    [InlineData(@"type %SYSTEMROOT%\win.ini")]
    [InlineData(@"findstr /si password C:\inetpub\wwwroot\*")]
    [InlineData(@"findstr /s password C:\Users\*.txt")]
    [InlineData(@"findstr /s password *.log")]
    [InlineData(@"findstr password C:\app\config.xml")]
    [InlineData(@"findstr /d:C:\app password *.txt")]
    [InlineData(@"findstr /g:C:\app\patterns.txt C:\app\app.log")]
    [InlineData(@"findstr ""/x"" C:\app\config.xml")]
    [InlineData(@"find ""x"" C:\app\config.xml")]
    [InlineData(@"find ""/x"" C:\app\config.xml")]
    [InlineData(@"sort C:\app\list.txt")]
    [InlineData(@"type C:\app\logs\app.log C:\app\config.xml")]
    [InlineData(@"Get-ChildItem C:\inetpub\wwwroot -Recurse | Select-String password")]
    [InlineData(@"Get-ChildItem C:\Users | Select-String password")]
    [InlineData(@"Get-ChildItem | Select-String password")]
    [InlineData(@"dir C:\app | Select-String password")]
    [InlineData(@"Get-ChildItem C:\Users\Administrator\.aws | Select-String key")]
    [InlineData(@"Get-ChildItem C:\inetpub\logs -Recurse | Get-Content")]
    [InlineData(@"Get-ChildItem C:\app -Recurse -Filter *.log | Select-String error")]
    [InlineData(@"Get-Item C:\app\config.xml | Select-String password")]
    [InlineData(@"Get-ChildItem C:\Windows\Logs -Recurse | Select-String error; Get-ChildItem C:\Users | Select-String password")]
    public void Windows_UnallowedLocationsAreNotReadOnly(string cmd)
    {
        // cmd 로도 같은 판정이 되는 형태(type · findstr · find · sort)는 cmd 로, 나머지는 PowerShell 로 본다
        var first = cmd.Split(' ')[0].ToLowerInvariant();
        if (first is "type" or "findstr" or "find" or "sort") Assert.False(Cmd(cmd), "cmd: " + cmd);
        else Assert.False(Ps(cmd), "ps: " + cmd);
        if (first is "findstr" or "find") Assert.False(Ps(cmd), "ps: " + cmd);
    }

    [Theory]
    [InlineData(@"Get-Content C:\inetpub\logs\LogFiles\W3SVC1\u_ex251201.log -Tail 50")]
    [InlineData(@"Get-Content -Path C:\inetpub\logs\LogFiles\W3SVC1\u_ex251201.log -Tail 50")]
    [InlineData(@"Get-Content -LiteralPath C:\Windows\Logs\CBS\CBS.log -TotalCount 20")]
    [InlineData(@"Get-Content C:\Windows\Logs\CBS\CBS.log -Encoding UTF8")]
    [InlineData(@"Get-Content C:\Windows\System32\LogFiles\Firewall\pfirewall.log -Tail 100")]
    [InlineData(@"Get-Content C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"Get-Content C:\ProgramData\Amazon\SSM\Logs\amazon-ssm-agent.log -Tail 50")]
    [InlineData(@"Get-Content C:\ProgramData\app\Logs\trace.txt")]
    [InlineData(@"Get-Content C:\app\logs\app.log")]
    [InlineData(@"Get-Content C:\app\app.log.1")]
    [InlineData(@"Get-Content C:\app\run.out")]
    [InlineData(@"Get-Content C:\app\run.err")]
    [InlineData(@"Get-Content app.log -Tail 10")]
    [InlineData(@"Get-Content .\logs\app.log")]
    [InlineData(@"Get-Content C:\app\logs\*.log")]
    [InlineData(@"gc C:\app\logs\app.log")]
    [InlineData(@"cat C:\app\logs\app.log")]
    [InlineData(@"type C:\app\logs\app.log")]
    [InlineData(@"Get-Content C:\app\logs\app.log | Select-String error")]
    [InlineData(@"Get-ChildItem C:\inetpub\logs -Recurse | Select-String error")]
    [InlineData(@"Get-ChildItem C:\Windows\Logs\CBS\*.log | Select-String error")]
    [InlineData(@"Get-ChildItem C:\app\logs\*.log | Select-String error")]
    [InlineData(@"Get-ChildItem C:\Windows\Logs\CBS | Sort-Object LastWriteTime")]
    [InlineData(@"Get-ChildItem C:\Users\Administrator\.aws")]
    [InlineData(@"Get-Process | Select-String nginx")]
    [InlineData(@"findstr /s error C:\inetpub\logs\*.log")]
    [InlineData(@"findstr /i error C:\app\logs\app.log")]
    [InlineData(@"findstr /c:error C:\app\logs\app.log")]
    [InlineData(@"find ""error"" C:\app\logs\app.log")]
    [InlineData(@"sort C:\app\logs\app.log")]
    public void Windows_AllowedLocationsAreReadOnly(string cmd)
    {
        var first = cmd.Split(' ')[0].ToLowerInvariant();
        if (first is "type" or "findstr" or "find" or "sort") Assert.True(Cmd(cmd), "cmd: " + cmd);
        else Assert.True(Ps(cmd), "ps: " + cmd);
        if (first is "findstr" or "find") Assert.True(Ps(cmd), "ps: " + cmd);
    }

    // ---------------------------------------------------------------- 비밀은 아니지만 허용 위치도 아닌 것 (예전에는 자동 승인, 이제는 승인 창)

    [Theory]
    [InlineData("cat ~/.ssh/known_hosts")]
    [InlineData("cat ~/.ssh/id_rsa.pub")]
    [InlineData("cat ~/.ssh/id_ed25519.pub")]
    [InlineData("cat ~/.ssh/authorized_keys")]
    [InlineData("cat /etc/ssh/ssh_host_rsa_key.pub")]
    [InlineData("cat /etc/*.conf")]
    public void Sh_PublicButNotAllowedLocationsNeedApproval(string cmd) => Assert.False(Sh(cmd), cmd);

    [Fact]
    public void Windows_PublicKeyFilesNeedApproval()
    {
        Assert.False(Ps(@"Get-Content C:\Users\bob\.ssh\known_hosts"));
        Assert.False(Ps(@"Get-Content C:\Users\bob\.ssh\id_rsa.pub"));
        Assert.False(Cmd(@"type C:\Users\bob\.ssh\known_hosts"));
    }

    // 메타 명령(이름 · 크기 · 존재만 보는 것)은 허용 위치와 관계없이 그대로 자동 승인
    [Theory]
    [InlineData("ls -la ~/.ssh")]
    [InlineData("stat /etc/shadow")]
    [InlineData("find / -name id_rsa")]
    [InlineData("wc -l /etc/shadow")]
    [InlineData("md5sum /etc/shadow")]
    [InlineData("du -sh /home/ubuntu")]
    public void Sh_MetaCommandsStayAutoApproved(string cmd) => Assert.True(Sh(cmd), cmd);

    [Fact]
    public void Windows_ItemPropertyFeedsSelectString()
    {
        Assert.False(Ps(@"Get-ItemProperty C:\app\config.xml | Select-String password"));
        Assert.True(Ps(@"Get-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows | Select-String Version"));
    }

    // 앞선 호출이 남긴 상태(cd 한 폴더 · 파이프라인 원본)가 다음 호출에 새지 않는다
    [Fact]
    public void State_DoesNotLeakBetweenCalls()
    {
        Assert.True(Sh("cd /var/log && cat syslog"));
        Assert.False(Sh("cat syslog"));
        Assert.True(Sh("cd /var/log && cat syslog"));
        Assert.False(Sh("ls /tmp; cat syslog"));
        Assert.False(Ps(@"Get-ChildItem C:\Users | Select-String password"));
        Assert.True(Ps(@"Get-Process | Select-String nginx"));
        Assert.True(Ps(@"ipconfig | Select-String IPv4"));
        Assert.False(Ps(@"Get-ChildItem C:\Users; Get-Process | Select-String nginx; Get-ChildItem C:\Users | Select-String x"));
    }

    // ---------------------------------------------------------------- 정규화 · 판정 함수

    [Theory]
    [InlineData("/var/log/syslog", null, true)]
    [InlineData("/var/log/../etc/shadow", null, false)]
    [InlineData("/var/log/nginx/*.log", null, true)]
    [InlineData("/var/log/n*x/error.log", null, false)]
    [InlineData("syslog", "/var/log", true)]
    [InlineData("syslog", null, false)]
    [InlineData("app.log", null, true)]
    [InlineData("../app.log", null, true)]
    [InlineData("config.yml", "/opt/app", false)]
    [InlineData("os-release", "/etc", true)]
    [InlineData("shadow", "/etc", false)]
    [InlineData("-", null, true)]
    [InlineData("/dev/null", null, true)]
    [InlineData("/dev/zero", null, false)]
    [InlineData("/sys/class/net/eth0/speed", null, true)]
    [InlineData("/sys/firmware/x", null, false)]
    [InlineData("/etc/nginx/sites-enabled/default", null, true)]
    [InlineData("/etc/nginx/sites-enabled/../sites-available/x", null, false)]
    public void ReadAllowedLinux_Cases(string path, string? cwd, bool expected) =>
        Assert.Equal(expected, ReadOnlyCommands.ReadAllowedLinux(path, cwd));

    [Theory]
    [InlineData(@"C:\Windows\Logs\CBS\CBS.log", true)]
    [InlineData(@"c:/windows/logs/x.txt", true)]
    [InlineData(@"C:\Windows\LOGS\x.txt", true)]
    [InlineData(@"C:\inetpub\logs\LogFiles\W3SVC1\u_ex1.log", true)]
    [InlineData(@"C:\ProgramData\Foo\Log\x.txt", true)]
    [InlineData(@"C:\ProgramData\Foo\x.txt", false)]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts", true)]
    [InlineData(@"C:\Windows\System32\drivers\etc\services", false)]
    [InlineData(@"D:\data\app.log", true)]
    [InlineData(@"D:\data\app.txt", false)]
    [InlineData(@"\\server\share\app.log", false)]
    [InlineData(@"\\?\C:\Windows\Logs\x.log", false)]
    [InlineData(@"C:\Windows\Logs\x.log::$DATA", false)]
    [InlineData(@"C:\Windows\Logs\PROGRA~1\x.log", false)]
    [InlineData(@"C:\Windows\Logs\ x\x.log", true)]
    [InlineData(@"C:\Windows\Logs\x \x.log", false)]
    [InlineData(@"C:foo.log", false)]
    [InlineData(@"HKLM:\SOFTWARE\x.log", false)]
    [InlineData(@"app.log", true)]
    [InlineData(@"notes.txt", false)]
    public void ReadAllowedWindows_Cases(string path, bool expected) =>
        Assert.Equal(expected, ReadOnlyCommands.ReadAllowedWindows(path));
}
