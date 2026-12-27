using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프23 ro23: 도구별 옵션 허용 목록(ShOptions) — 다른 이름 · 약어 · 숨은 옵션 · 표준 입력 목록 · 자동 응답 (d-01~d-06, j-01, j-03, j-04)</summary>
public class ReadOnlyLoop44Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, new[] { "10.0.0.5" });

    [Theory]
    [InlineData("echo /etc/shadow | sudo xzcat -f --files")]
    [InlineData("find /etc -name shadow -print0 | sudo xzcat -f --files0")]
    [InlineData("echo /etc/shadow | xzcat -qf --files")]
    [InlineData("echo /etc/shadow | xzcat -f --fil")]
    [InlineData("xzcat -f --files=/var/log/list.log /var/log/x.xz")]
    [InlineData("xzcat --files /var/log/x.xz")]
    [InlineData("cd /var/log && xzcat -f *.log")]                 // --files=x.log 라는 이름의 파일이 옵션이 된다
    [InlineData("xzcat --compress /var/log/x")]
    [InlineData("zcat -r /var/log")]
    [InlineData("bzcat -z /var/log/x")]
    [InlineData("sort --files0-from=/var/log/list.log")]
    [InlineData("wc --files0-from=/var/log/list.log")]
    [InlineData("sort -T /etc/cron.d /var/log/syslog")]
    public void 파일_이름_목록과_압축_옵션은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("sudo pip3 list --local-log /etc/cron.d/x")]
    [InlineData("pip freeze --local-log=/tmp/x")]
    [InlineData("pip show x --local-l /tmp/x")]
    [InlineData("pip list --local-")]
    [InlineData("pip list -o --pypi-url http://10.0.0.9/x")]
    [InlineData("pip list -o --pypi=http://10.0.0.9/x")]
    [InlineData("pip list -o --keyring-provider subprocess")]
    [InlineData("pip list --cache-dir /tmp")]
    [InlineData("pip list --python /tmp/x")]
    public void pip_의_다른_이름과_약어는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("sudo podman ps --memory-profile /etc/passwd")]
    [InlineData("podman images --memory-profile=/etc/passwd")]
    [InlineData("podman system df --memory-profile /etc/passwd")]
    [InlineData("podman images -n --memory-profile /etc/passwd")]  // -n 이 값을 받는지는 하위 명령마다 다르다
    [InlineData("podman ps --network-config-dir /tmp/x")]
    [InlineData("podman ps --registries-conf /tmp/x")]
    [InlineData("podman ps --default-mounts-file /tmp/x")]
    [InlineData("podman ps --db-backend sqlite")]
    [InlineData("podman ps --sync")]
    [InlineData("docker ps --unknown-option")]
    public void podman_의_숨은_옵션은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("echo y | sudo dnf check-update")]
    [InlineData("echo y | sudo -n timeout 5 yum check-update")]
    [InlineData("dnf check-update -y")]
    [InlineData("dnf check-update -qy")]
    [InlineData("dnf check-update --assumeyes")]
    [InlineData("dnf check-update --assumey")]
    [InlineData("yum list installed -y")]
    [InlineData("dnf check-update --nogpgcheck")]
    [InlineData("dnf list -R 100")]
    [InlineData("dnf list --randomwait=100")]
    [InlineData("dnf list --releasever=/../../tmp/x")]
    [InlineData("echo y | sudo apt list --upgradable")]
    [InlineData("echo y | sudo docker ps")]
    public void 확인_질문에_자동으로_답하는_꼴은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("apt list --Option=Dir::Cache=/tmp")]              // apt 는 긴 옵션의 대소문자를 가리지 않는다
    [InlineData("apt-cache show x --Config-File=/tmp/x")]
    [InlineData("apt list --with-source=/tmp/x")]
    [InlineData("lastlog -i /tmp/x")]
    [InlineData("lastlog -r new -u old")]
    [InlineData("lastlog -d /tmp/x")]
    [InlineData("lastlog --import /tmp/x")]
    [InlineData("lastlog --root /tmp")]
    [InlineData("systemctl status --image=/tmp/x")]
    [InlineData("systemctl list-units --state=failed --root=/tmp")]
    [InlineData("systemctl status nginx --image-policy=x")]
    [InlineData("systemctl status nginx -o json")]                 // 저널 줄의 모든 필드(명령줄)
    [InlineData("systemctl status nginx --output=verbose")]
    [InlineData("lscpu --sysroot=/tmp")]
    [InlineData("lsblk --sysroot /tmp")]
    [InlineData("lsusb -D /dev/bus/usb/001/001")]
    [InlineData("lsof -k /etc/shadow")]
    [InlineData("lsof -nm /etc/shadow")]
    [InlineData("ss -N x")]
    [InlineData("diff -l /var/log/a.log /var/log/b.log")]          // pr 을 실행한다
    [InlineData("find /var/log -newoption x")]
    [InlineData("ps -E")]                                          // macOS: 환경 변수
    public void 그_밖의_모르는_옵션은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("xzcat /var/log/messages.1.xz | head")]
    [InlineData("xzcat -f /var/log/syslog")]
    [InlineData("xzcat -T0 /var/log/*.xz")]
    [InlineData("cat /var/log/x.xz | xzcat -k")]
    [InlineData("zcat -f /var/log/syslog.2.gz | grep -i error")]
    [InlineData("bzcat /var/log/x.bz2 | tail -n 5")]
    [InlineData("pip list -o")]
    [InlineData("pip3 list --local")]
    [InlineData("pip list --outdated --format=json")]
    [InlineData("pip freeze --exclude-editable")]
    [InlineData("podman ps -a --format '{{.Names}}'")]
    [InlineData("podman images --digests")]
    [InlineData("docker ps -a --no-trunc=true")]
    [InlineData("docker logs --tail 100 -t web")]
    [InlineData("docker logs -n 50 web")]
    [InlineData("docker compose ps -a")]
    [InlineData("docker system df -v")]
    [InlineData("dnf check-update")]
    [InlineData("sudo dnf -q check-update --refresh")]
    [InlineData("yum list installed | grep nginx")]
    [InlineData("dnf list --showduplicates nginx")]
    [InlineData("apt list --upgradable")]
    [InlineData("apt-cache search --names-only nginx")]
    [InlineData("lastlog -u root")]
    [InlineData("lastlog -b 90 -t 100")]
    [InlineData("systemctl status nginx -l --no-pager -n 50")]
    [InlineData("systemctl list-units -t service --output=json")]
    [InlineData("systemctl list-dependencies nginx --reverse")]
    [InlineData("timedatectl show -p NTP --value")]
    [InlineData("loginctl show-session 1 -p Name")]
    [InlineData("kubectl get pods -A --no-headers=true")]
    [InlineData("ps -eo pid,comm --sort -rss | head")]
    [InlineData("journalctl -u nginx | grep -e -error")]
    [InlineData("grep --inc=*.log -r x /var/log")]
    [InlineData("sort -T /tmp /var/log/syslog")]
    [InlineData("cut -d - -f 1 /var/log/x.log")]
    [InlineData("lscpu -e=cpu,node")]
    [InlineData("find /etc -newermt 2024-01-01 -name '*.conf'")]
    [InlineData("find /var -xdev -size +100M -mtime -1 -ls")]
    public void 흔한_점검_명령은_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>허용 목록에 새 도구를 넣으면 옵션표나 자기 검사 목록 중 정확히 한 곳에도 넣어야 한다 (빠지면 언제나 승인 창)</summary>
    [Fact]
    public void 허용_목록의_모든_도구는_옵션_검사가_있다()
    {
        static object Get(string n) => typeof(ReadOnlyCommands).GetField(n, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var table = ((System.Collections.IDictionary)Get("ShOptions")).Keys.Cast<string>().ToHashSet();
        var own = (HashSet<string>)Get("ShOwnOptionCheck");
        var tools = ((HashSet<string>)Get("ShSimple")).Concat((HashSet<string>)Get("ShSubcommands")).ToHashSet();
        Assert.All(tools, t => Assert.True(table.Contains(t) != own.Contains(t), t));
        Assert.All(table.Concat(own), t => Assert.True(tools.Contains(t), t));
    }
}
