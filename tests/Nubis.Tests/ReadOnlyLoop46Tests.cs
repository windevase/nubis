using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프24 ro24: 거부 목록으로 남아 있던 도구(lsof 등)를 옵션 허용 목록으로, 대상 검사는 옵션 해석과 같은 낱말로 (d-01~d-03, d-06, j-01, i-01)</summary>
public class ReadOnlyLoop46Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, new[] { "10.0.0.5", "db.example.com" });

    private static object Field(string n) => typeof(ReadOnlyCommands).GetField(n, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Theory]
    [InlineData("sudo lsof -e / +m /etc/shadow")]                  // 마운트 보충 파일로 읽어 줄마다 오류로 출력한다
    [InlineData("sudo lsof -e / +m/etc/shadow")]
    [InlineData("sudo lsof -e / +wm /etc/shadow")]
    [InlineData("sudo lsof -e / +am /etc/shadow")]
    [InlineData("sudo lsof -e / +L1m /etc/shadow")]
    [InlineData("sudo lsof -e / +L 1m/etc/shadow")]                // 수 뒤의 글자는 다시 옵션이다
    [InlineData("sudo lsof -e / +L 1m /etc/shadow")]
    [InlineData("lsof +m")]
    [InlineData("lsof -m /etc/shadow")]
    [InlineData("lsof -k /etc/shadow")]
    [InlineData("lsof -A /etc/shadow")]
    [InlineData("lsof -o3D /tmp/x")]
    [InlineData("lsof -i-Db/tmp/x")]
    [InlineData("lsof +r 2")]
    [InlineData("lsof -nr2")]
    [InlineData("lsof +c -r")]
    [InlineData("lsof -u -r")]
    [InlineData("lsof -p")]
    [InlineData("lsof -Y")]
    [InlineData("lsof +Y")]
    [InlineData("lsof --version")]
    public void lsof_의_모르는_옵션과_파일을_읽는_옵션은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("cd /tmp/x && sudo getent -s a/b passwd root")]    // libnss_a/b.so.2 를 현재 폴더에서 연다
    [InlineData("getent -s ../a passwd root")]
    [InlineData("getent -s passwd:../a passwd root")]
    [InlineData("getent -is../a passwd root")]
    [InlineData("getent --service=../a passwd root")]
    [InlineData("getent --service ../a passwd root")]
    [InlineData("getent -s evil passwd root")]
    [InlineData("getent -s hesiod passwd value1")]
    [InlineData("getent hosts -- -value1.evil.example")]           // -- 뒤의 이름도 DNS 로 푼다
    [InlineData("getent -s dns hosts evil.example")]
    public void getent_의_서비스_이름과_대상(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("arp -it value1.evil.example")]                    // -i 의 값이 t, 그 다음은 호스트
    [InlineData("arp -nit value1.evil.example")]
    [InlineData("arp -Ht value1.evil.example")]
    [InlineData("arp -iH value1.evil.example")]
    [InlineData("arp -i t value1.evil.example")]
    [InlineData("arp --device=t value1.evil.example")]
    [InlineData("arp -- -value1.evil.example")]
    [InlineData("ss -tn -- dst -value1.evil.example")]
    public void 이름을_푸는_대상은_옵션_해석과_같은_낱말로_본다(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("loginctl user-status root -o json")]
    [InlineData("loginctl user-status root -ojson")]
    [InlineData("loginctl session-status 1 -o verbose")]
    [InlineData("loginctl session-status 1 --output=json-pretty")]
    [InlineData("loginctl user-status root -n 100 --output verbose")]
    [InlineData("loginctl user-status root -oexport")]
    [InlineData("loginctl seat-status seat0 -lo json")]
    [InlineData("loginctl user-status root -j")]
    [InlineData("loginctl user-status root --json=short")]
    public void loginctl_상태의_저널_형식은_한_줄만(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("cd /var/log && tail +5f syslog")]                 // 옛 문법: 다섯째 줄부터 끝없이
    [InlineData("rpm -i -q /tmp/x.rpm")]
    [InlineData("sar -s 10")]                                      // 판에 따라 간격 10초로 끝없이
    [InlineData("top -b -n 1 -O -d9999")]
    [InlineData("ifconfig -X")]
    [InlineData("ip link show -batch")]
    [InlineData("findmnt -o --tab-file=/tmp/x")]
    public void 자기_검사_도구의_값_위장과_모르는_낱말은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("lsof -i :443")]
    [InlineData("lsof -nP -iTCP -sTCP:LISTEN")]
    [InlineData("sudo lsof -Pni tcp:8080")]
    [InlineData("lsof +D /var/log")]
    [InlineData("lsof +aL1 /var")]
    [InlineData("lsof +L1 | grep deleted")]
    [InlineData("lsof +c 0 -a -u root -i")]
    [InlineData("lsof -uroot -p ^1,22")]
    [InlineData("lsof -t /var/log/syslog")]
    [InlineData("lsof -d 0-9,txt -F pcn")]
    [InlineData("getent passwd root")]
    [InlineData("getent -s files passwd root")]
    [InlineData("getent --service=passwd:sss passwd bob")]
    [InlineData("getent -s dns hosts db.example.com")]
    [InlineData("arp -n -i eth0")]
    [InlineData("arp -ni eth0 10.0.0.5")]
    [InlineData("arp --device eth0")]
    [InlineData("ss -tn -- dst 10.0.0.5")]
    [InlineData("loginctl list-sessions -o json")]
    [InlineData("loginctl user-status root -n 20 -o short-iso")]
    [InlineData("top -bn1 -o -%MEM")]
    [InlineData("sar -s 10:00:00 -e 11:00:00")]
    [InlineData("rpm -qa --last")]
    [InlineData("cd /var/log && tail -n +5 syslog")]
    [InlineData("apt list --upgradable -v")]
    [InlineData("apt list --upgradable --verbose")]
    [InlineData("apt list --autoremovable")]
    [InlineData("dnf repolist --enabled")]
    [InlineData("yum -C repolist --disabled")]
    [InlineData("dnf -C list --autoremove")]
    [InlineData("ps -V")]
    [InlineData("podman logs --color web")]
    [InlineData("podman images --history")]
    public void 흔한_점검_명령은_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps -n --unknown-option")]                  // 값 자리에 숨은 모르는 옵션
    [InlineData("docker ps --last --unknown-option")]
    [InlineData("df -t --unknown-option")]
    [InlineData("ls --all=x")]                                     // 값 없는 옵션에 붙은 값
    [InlineData("df --total=x")]
    [InlineData("docker ps --all=x")]
    public void 값_위장과_값_없는_옵션의_값은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    /// <summary>grep --in 은 initial-tab · include 둘 다의 앞부분이라 어느 쪽인지 모른다. 뒤의 다른 검사가 아니라 옵션표가 거부해야 한다</summary>
    [Theory]
    [InlineData("--in", false)]
    [InlineData("--no", false)]
    [InlineData("--inc=*.log", true)]
    [InlineData("--include=*.log", true)]
    public void 약어는_하나로_정해질_때만(string option, bool ok)
    {
        var m = typeof(ReadOnlyCommands).GetMethod("ShOptionsOk", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(ok, (bool)m.Invoke(null, new object?[] { "grep", new List<string> { option, "x", "/var/log/a.log" }, null })!);
    }

    /// <summary>자동 승인되는 기본 꼴. 자기 검사 목록에 도구를 더하면 여기에도 더한다 (언제나 승인 창이면 null)</summary>
    private static readonly Dictionary<string, string?> OwnBase = new()
    {
        ["test"] = "test -f /etc/hosts", ["["] = "[ -f /etc/hosts ]", ["printf"] = "printf 'x'", ["ulimit"] = "ulimit -n", ["sleep"] = "sleep 1", ["seq"] = "seq 1 5",
        ["type"] = null, ["command"] = null, ["arch"] = "arch", ["history"] = null, ["printenv"] = null, ["crontab"] = null,
        ["awk"] = "awk '{print $1}' /var/log/syslog", ["gawk"] = "gawk '{print $1}' /var/log/syslog", ["mawk"] = "mawk '{print $1}' /var/log/syslog",
        ["jq"] = "jq . /var/log/app.json", ["find"] = "find /var/log", ["lsof"] = "lsof -n", ["mount"] = "mount", ["swapon"] = "swapon -s", ["free"] = "free -m",
        ["date"] = "date -u", ["hostname"] = "hostname -f", ["top"] = "top -bn1", ["vmstat"] = "vmstat 1 2", ["iostat"] = "iostat -x", ["mpstat"] = "mpstat -A",
        ["sar"] = "sar -u", ["pidstat"] = "pidstat -d", ["lsb_release"] = "lsb_release -a", ["sysctl"] = "sysctl vm.swappiness", ["lspci"] = "lspci -nn",
        ["ethtool"] = "ethtool -i eth0", ["chronyc"] = "chronyc tracking", ["ntpq"] = "ntpq -p", ["ping"] = "ping -c 1 10.0.0.5", ["traceroute"] = "traceroute 10.0.0.5",
        ["tracepath"] = "tracepath 10.0.0.5", ["nslookup"] = "nslookup 10.0.0.5", ["dig"] = "dig db.example.com", ["host"] = "host 10.0.0.5", ["route"] = "route -n",
        ["ifconfig"] = "ifconfig", ["ip"] = "ip addr show", ["service"] = "service nginx status", ["rpm"] = "rpm -qa", ["dpkg"] = "dpkg -l", ["journalctl"] = "journalctl -b",
    };

    /// <summary>옵션표 밖에서 자기 검사를 하는 도구도 모르는 옵션은 거부한다 — 위험한 옵션만 나열한 검사가 다시 들어오면 여기서 걸린다</summary>
    [Fact]
    public void 자기_검사를_하는_모든_도구는_모르는_옵션을_거부한다()
    {
        var own = ((HashSet<string>)Field("ShOwnOptionCheck")).Except(new[] { "echo", "true", "false" }).ToHashSet();
        Assert.Equal(own.OrderBy(x => x, System.StringComparer.Ordinal), OwnBase.Keys.OrderBy(x => x, System.StringComparer.Ordinal));
        foreach (var (tool, line) in OwnBase)
        {
            if (line == null) { Assert.False(Sh(tool), tool); continue; }
            Assert.True(Sh(line), line);
            foreach (var bad in new[] { "--zz-unknown", "--zz-unknown=1", "-%", "--zz-unknown /etc/passwd" })
            {
                var first = tool + " " + bad + line[tool.Length..];
                Assert.False(Sh(first), first);
                if (tool is "[" or "printf") continue;   // ] 뒤에는 아무것도 오지 못하고, printf 의 형식 뒤는 찍을 글자다
                Assert.False(Sh(line + " " + bad), line + " " + bad);
            }
        }
    }

    /// <summary>표에 끝나지 않음 · 쓰기 · 자동 응답 옵션이 섞이지 않았다 (뒤의 거부 목록이 아니라 표 자체)</summary>
    [Theory]
    [InlineData("tail", "-f")]
    [InlineData("tail", "-F")]
    [InlineData("tail", "--follow")]
    [InlineData("dmesg", "-w")]
    [InlineData("dmesg", "-c")]
    [InlineData("sort", "-o")]
    [InlineData("systemctl", "--now")]
    [InlineData("dnf", "-y")]
    [InlineData("pip", "--local-log")]
    [InlineData("podman", "--memory-profile")]
    [InlineData("ss", "-K")]
    [InlineData("arp", "-d")]
    [InlineData("file", "-m")]
    [InlineData("findmnt", "-p")]
    [InlineData("findmnt", "--tab-file")]
    public void 옵션표_자체가_위험한_옵션을_모른다(string tool, string option)
    {
        var m = typeof(ReadOnlyCommands).GetMethod("ShOptionsOk", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.False((bool)m.Invoke(null, new object?[] { tool, new List<string> { option, "x" }, null })!);
    }
}
