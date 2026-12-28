// 루프 엔지니어링 5라운드 — 읽기 전용 자동 승인: /net 자동 마운트 판정의 오탐 · 우회(d-01~d-03), 긴 쿠버네티스 리소스 이름(d-04), SFTP 의 /??/UNC 경로(d-05)
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop5Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    // ================================================================ d-01: 이름과 비교만 하는 패턴 · 따옴표 안의 *

    [Theory]
    [InlineData("find . -type f -not -path \"*/node_modules/*\" -name \"*.js\"")]
    [InlineData("find /var/www -path \"*/uploads/*\" -name \"*.php\"")]
    [InlineData("find /opt -path \"*/logs/*\" -name \"*.log\" -size +100M")]
    [InlineData("find /etc -wholename \"*/conf.d/*.conf\"")]
    [InlineData("find /data -ipath '*/tmp/*' -type f")]
    [InlineData("find . -path '*/.git' -prune -o -type f -mtime -1 -print")]
    [InlineData("find / -xdev -not -path \"/net/*\" -size +100M")]     // /net 을 빼는 조건
    [InlineData("find . -path \"[a-z]*/logs/*\"")]
    [InlineData("find /etc -lname \"*/alternatives/*\"")]
    [InlineData("du -sh --exclude=\"*/cache/*\" /var/www")]
    [InlineData("du -sh --exclude \"*/cache/*\" /var/www")]
    [InlineData("du -h --exclude=\"/net/*\" -d 1 /")]
    [InlineData("yum -C provides \"*/bin/netstat\"")]
    [InlineData("dpkg -S '*/bin/ls'")]
    [InlineData("dpkg -S net/if.h")]
    public void 이름_패턴의_와일드카드는_경로가_아니다(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("find /net/x.evil.example -name a")]
    [InlineData("find / -samefile net/x.evil.example")]
    [InlineData("find / -newer /net/x.evil.example/a")]
    [InlineData("find -D -path /net/x.evil.example")]                  // -path 는 -D 의 값, 그 다음이 시작 폴더
    [InlineData("find -f -path /net/x.evil.example")]                  // BSD find -f 폴더
    [InlineData("find -Lf -path /net/x.evil.example")]
    [InlineData("find '/n?t/x.evil.example'")]                         // ? · [ ] 는 따옴표 안이어도 막는다
    [InlineData("find '/[n]et/x.evil.example'")]
    [InlineData("du -d --exclude /net/x.evil.example")]                // --exclude 는 -d 의 값
    [InlineData("du --exclude=\"*/a/*\" /net/x.evil.example")]
    [InlineData("du --exclude=\"*/a/*\" */x.evil.example")]
    [InlineData("ls \"*/a\" */a")]                                     // 같은 글자라도 따옴표 밖이 하나 있으면 펼쳐진다
    [InlineData("ls /\"n\"*/x.evil.example")]
    [InlineData("journalctl --file='/n*t/x.evil.example/a.journal'")]  // 스스로 와일드카드를 펼친다
    public void 패턴_자리가_아닌_net_경로는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ d-02: [ ] 표기

    [Theory]
    [InlineData("ls /[n]*/x.evil.example")]
    [InlineData("ls /[a-z]*/x.evil.example")]
    [InlineData("ls /[!a]*/x.evil.example")]
    [InlineData("ls /[n]e[t]/x.evil.example")]
    [InlineData("ls /[n][e][t]/x.evil.example")]
    [InlineData("ls /[n]?[t]/x.evil.example")]
    [InlineData("ls /[m-o]e[s-u]/x.evil.example")]
    [InlineData("ls /[]n]et/x.evil.example")]
    [InlineData("ls /[[:graph:]]*/x.evil.example")]
    [InlineData("ls [n]*/x.evil.example")]
    [InlineData("cd / && ls [n]*/x.evil.example")]
    [InlineData("cd /[n]* && ls x.evil.example")]
    [InlineData("cd /[n]*; ls x.evil.example")]
    [InlineData("echo /[n]*/x.evil.example/*")]
    [InlineData("ls /proc/self/root/[n]*/x.evil.example")]
    [InlineData("ls /proc/self/[r]*/[n]*/x.evil.example")]
    [InlineData("ls /var/run/.[.]/[n]et/x.evil.example")]
    public void 대괄호로_적은_net_도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ls /proc/[0-9]*/task/[0-9]*/comm")]
    [InlineData("ls -l /proc/[0-9]*/fd/[0-9]*")]
    [InlineData("ls [0-9]*/logs")]
    [InlineData("ls /var/log/[a-z]*/[0-9]*/x")]
    [InlineData("ls /home/[a-z]*/logs")]
    [InlineData("ls /opt/[a-z]*/net/http")]                            // [a-z]* 는 .. 이 될 수 없다
    public void 대괄호를_쓴_평범한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    // ================================================================ d-03: 상대 경로 · sort -T · cd -P

    [Theory]
    [InlineData("cd / && blkid net/x.evil.example")]
    [InlineData("cd / && lsblk net/x.evil.example")]
    [InlineData("cd / && who net/x.evil.example/f")]
    [InlineData("cd / && rpm -qf net/x.evil.example/f")]
    [InlineData("cd / && journalctl net/x.evil.example/f")]
    [InlineData("cd / && lscpu -s net/x.evil.example")]
    [InlineData("cd / && lspci -F net/x.evil.example/f")]
    [InlineData("cd / && pip list --path net/x.evil.example")]
    [InlineData("cd /; pip list --path net/x.evil.example")]
    [InlineData("who net/x.evil.example/f")]                           // 현재 폴더가 / 일 수 있다
    [InlineData("rpm -qf net/x.evil.example/f")]
    [InlineData("lscpu -snet/x.evil.example")]
    [InlineData("sort -T /net/x.evil.example /var/log/syslog")]
    [InlineData("sort -S 1M -T /net/x.evil.example /var/log/syslog")]
    [InlineData("cd / && sort -T net/x.evil.example /var/log/syslog")]
    [InlineData("sort -rT/net/x.evil.example /var/log/syslog")]
    [InlineData("sort -rTnet/x.evil.example /var/log/syslog")]
    [InlineData("sort --temporary-directory /net/x.evil.example /var/log/syslog")]
    [InlineData("sort --temp /net/x.evil.example /var/log/syslog")]
    [InlineData("cat /var/log/syslog | sort -T /net/x.evil.example")]
    [InlineData("cd -P /var/run && cd .. && ls net/x.evil.example")]   // 실제 폴더는 /run → /
    [InlineData("cd -P /var/run/.. && ls net/x.evil.example")]
    [InlineData("cd -eP /var/run/.. && ls net/x.evil.example")]
    [InlineData("cd /var/run && cd -P .. && ls net/x.evil.example")]
    [InlineData("cd -P /var/run/../log && cat x")]                     // /log/x — /var/log 가 아니다
    public void 다른_명령과_옵션으로_닿는_net_도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("sort -T /tmp /var/log/syslog")]
    [InlineData("sort -t/ -k3 /var/log/app.log")]
    [InlineData("sort -t '/' -rnk2 /var/log/app.log")]
    [InlineData("awk -F/ '{print $3}' /var/log/app.log")]
    [InlineData("cut -d/ -f3 /var/log/app.log")]
    [InlineData("cd / && df -h . && blkid /dev/sda1")]
    [InlineData("cd / && du -sh var opt")]
    [InlineData("cd /opt/apps && ls */logs")]
    [InlineData("cd /var/log && tail -n 20 syslog")]
    [InlineData("cd -P /var/log && ls -la")]
    [InlineData("rpm -q net-tools")]
    [InlineData("docker images net/app")]
    [InlineData("ss -tn dst '[2001:db8::]/32'")]
    public void 경로가_든_평범한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    // ================================================================ d-04: 긴 쿠버네티스 리소스 이름

    [Theory]
    [InlineData("kubectl get validatingwebhookconfigurations")]
    [InlineData("kubectl get mutatingwebhookconfigurations")]
    [InlineData("kubectl get validatingwebhookconfigurations,mutatingwebhookconfigurations")]
    [InlineData("kubectl get customresourcedefinitions")]
    [InlineData("kubectl get certificatesigningrequests")]
    [InlineData("kubectl get pods,horizontalpodautoscalers -A")]
    [InlineData("kubectl get validatingwebhookconfigurations/istio-validator-istio-system")]
    [InlineData("kubectl get validatingwebhookconfigurations.admissionregistration.k8s.io")]
    [InlineData("kubectl explain horizontalpodautoscalers.spec")]
    public void 내장_리소스의_긴_이름은_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("kubectl get validatingwebhookconfigurations/ghijklmnopabcdefghijklmnop")]   // 종류 뒤의 이름은 그대로 검사한다
    [InlineData("kubectl get validatingwebhookconfigurations.ghijklmnopabcdefghijklmnop")]
    [InlineData("kubectl get validatingwebhookconfigurationsghijkl")]
    [InlineData("kubectl get ghijklmnopabcdefghijklmnop,validatingwebhookconfigurations")]
    [InlineData("kubectl get validatingwebhookconfigurations -o yaml")]
    [InlineData("kubectl get secrets,validatingwebhookconfigurations")]
    [InlineData("kubectl delete validatingwebhookconfigurations x")]
    // 목록의 이름도 인자 글자 수에는 센다
    [InlineData("kubectl get mutatingwebhookconfigurations,validatingwebhookconfigurations,customresourcedefinitions,horizontalpodautoscalers")]
    public void 긴_이름_예외로_다른_값이_지나가지_않는다(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ d-05: SFTP 의 /??/UNC 경로

    [Theory]
    [InlineData("/??/UNC/evil.example/share")]
    [InlineData("/??/UNC/evil.example/share/x.log")]
    [InlineData("??/UNC/evil.example/share")]
    [InlineData("/./??/UNC/evil.example/share")]
    [InlineData("/x/../??/UNC/evil.example/share")]
    [InlineData(@"/??\UNC\evil.example\share")]
    [InlineData("/??/C:/x")]
    public void NT_장치_경로는_네트워크_경로로_본다(string path)
    {
        Assert.True(McpSftpRules.LooksLikeNetworkPath(path));
        Assert.False(McpSftpRules.ReadAutoApprovable(path));
        Assert.True(McpSftpRules.NeedsRealPathApproval("/var/log", path));
    }

    [Theory]
    [InlineData("/var/log/??.log")]
    [InlineData("/home/u/what??/x")]
    [InlineData("/srv/??")]
    [InlineData("/C:/Users/u")]
    [InlineData("")]
    public void 물음표가_든_보통_이름은_그대로(string path) => Assert.False(McpSftpRules.LooksLikeNetworkPath(path));
}
