// 루프 엔지니어링 7라운드 — /net 자동 마운트 판정: [ ] 묶음을 닫는 자리(d-01), 파일이 아닌 검색어 · 이름 자리(d-02), apt-cache · lsof 의 빠진 표기(d-03)
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop7Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    // ================================================================ d-01: 닫는 ] 의 자리 (모두 bash 에서 net · .. · root 로 펼쳐진다)

    [Theory]
    [InlineData("ls /[^]x]et/x.evil.example")]                         // ^ 바로 뒤의 ] 는 글자
    [InlineData("ls /[^]]et/x.evil.example")]
    [InlineData("ls /[^]x][^]x]t/x.evil.example")]
    [InlineData("ls /n[^]]t/x.evil.example")]
    [InlineData("ls /ne[^]x]/x.evil.example")]
    [InlineData("ls /[^]0-9]*/x.evil.example")]
    [InlineData("ls /[^][]et/x.evil.example")]
    [InlineData("ls /[a']'n]et/x.evil.example")]                       // 따옴표로 감싼 ] 는 글자
    [InlineData("ls /[a\"]\"n]et/x.evil.example")]
    [InlineData("ls /[n']']et/x.evil.example")]
    [InlineData("ls /ne[t']']/x.evil.example")]
    [InlineData("ls /[^']'x]et/x.evil.example")]
    [InlineData("ls /[^']']*/x.evil.example")]
    [InlineData("ls /[0']'[n]et/x.evil.example")]                      // 따옴표를 벗기면 [0][n]et 과 같은 글자
    [InlineData("ls /[0']'][n]et/x.evil.example")]
    [InlineData("ls /[a']'][e']']t/x.evil.example")]
    [InlineData("ls /n[a']'[:alpha:]]t/x.evil.example")]
    [InlineData("ls [^]x]et/x.evil.example")]
    [InlineData("ls /var/run/.[^]x]/net/x.evil.example")]              // ..
    [InlineData("ls /var/run/[a']'.]./net/x.evil.example")]
    [InlineData("ls /proc/self/[^]x]oot/net/x.evil.example")]
    [InlineData("ls /proc/self/[a']'r]oot/net/x.evil.example")]
    [InlineData("cd /[^]x]et && ls x.evil.example")]
    [InlineData("cd /[a']'n]et; ls x.evil.example")]
    [InlineData("stat /[^]x]et/x.evil.example")]
    [InlineData("du -s /[a']'n]et/x.evil.example")]
    [InlineData("test -d /[^]x]et/x.evil.example")]
    [InlineData("echo /[^]x]et/x.evil.example/*")]
    public void 닫는_괄호를_글자로_넣은_net_도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ls /proc/[0-9][0-9]*/comm")]                          // 묶음이 여럿이어도 정확히 본다
    [InlineData("ls [0-9][0-9][0-9][0-9]/logs")]
    [InlineData("ls [a-c][0-9]*/logs")]
    [InlineData("ls /srv/[a-z][0-9]*/logs")]
    [InlineData("ls app[0-9][0-9]/logs")]
    [InlineData("ls /srv/[^]x]*/logs")]
    [InlineData("ls '/srv/a[1]' /proc/[0-9][0-9]*/comm")]
    [InlineData("ps aux | grep '[n]ginx'")]
    [InlineData("grep '[^]]x' /var/log/syslog")]
    public void 묶음이_여럿인_평범한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);

    // ================================================================ d-02: 파일이 아닌 검색어 · 이름

    [Theory]
    [InlineData("journalctl -u docker --since today -g \"net/http: TLS handshake timeout\"")]
    [InlineData("journalctl -u kubelet --no-pager --grep \"net/http: request canceled\"")]
    [InlineData("journalctl -u kubelet --grep=\"net/http\"")]
    [InlineData("journalctl -kg 'net/ipv4'")]
    [InlineData("journalctl -u nginx -g '*/index.html'")]
    [InlineData("journalctl -t net/x -n 5")]
    [InlineData("journalctl --unit=net/x")]
    [InlineData("pgrep -af \"net/server\"")]
    [InlineData("yum -C provides \"net/if.h\"")]
    [InlineData("yum -C -q provides net/if.h")]
    [InlineData("dnf -C search 'net/snmp'")]
    [InlineData("apt list net/stable")]
    [InlineData("apt search 'net/http'")]
    public void 검색어와_이름은_경로가_아니다(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("cd / && journalctl net/x.evil.example/a")]            // 위치 인자는 실행 파일 경로
    [InlineData("cd / && journalctl -g a net/x.evil.example/a")]
    [InlineData("cd / && journalctl -ga net/x.evil.example/a")]
    [InlineData("cd / && journalctl --grep=a net/x.evil.example/a")]
    [InlineData("cd / && journalctl -u -g net/x.evil.example/a")]      // -g 는 -u 의 값
    [InlineData("cd / && journalctl --since -g net/x.evil.example/a")]
    [InlineData("cd / && journalctl -bg net/x.evil.example/a")]        // g 는 -b 의 값
    [InlineData("cd / && journalctl -g net/x.evil.example/a net/x.evil.example/a")]
    [InlineData("journalctl -u app /net/x.evil.example/a")]
    [InlineData("cd / && pgrep -F net/x.evil.example/pid")]            // pid 파일을 연다
    [InlineData("cd / && pgrep -aFnet/x.evil.example/pid")]
    [InlineData("cd / && pgrep --pidf net/x.evil.example/pid")]
    [InlineData("cd / && dnf -C provides ./net/x.evil.example/a.rpm")]
    [InlineData("cd / && dnf -C search -x net/x.evil.example/a")]
    [InlineData("cd / && dnf -C info net/x.evil.example/a.rpm")]
    [InlineData("yum -C provides /net/x.evil.example/a")]
    [InlineData("cd / && apt show ./net/x.evil.example/a.deb")]
    [InlineData("cd / && apt list --with-source net/x.evil.example/a")]
    public void 파일을_여는_자리의_net_은_계속_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ================================================================ d-03: apt-cache 의 파일 인자 · lsof +D 에 붙여 쓴 폴더

    [Theory]
    [InlineData("cd / && apt-cache show ./net/x.evil.example/a.deb")]
    [InlineData("cd /tmp && apt-cache show ../net/x.evil.example/a.deb")]
    [InlineData("apt-cache show ~/net/x.evil.example/a.deb")]          // 집 폴더가 / 인 계정
    [InlineData("apt-cache show \"$HOME/net/x.evil.example/a.deb\"")]
    [InlineData("cd / && apt-cache show --with-source net/x.evil.example/a x")]
    [InlineData("cd / && apt-cache show --with-source=net/x.evil.example/a x")]
    [InlineData("lsof +D/net/x.evil.example")]
    [InlineData("lsof +d/net/x.evil.example")]
    [InlineData("lsof +LD/net/x.evil.example")]
    [InlineData("cd / && lsof +Dnet/x.evil.example")]
    [InlineData("lsof +D/dev/pts")]                                    // 띄어 쓴 꼴과 같은 판정
    public void 빠졌던_표기의_net_도_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("apt-cache policy net/stable")]
    [InlineData("apt-cache show nginx")]
    [InlineData("apt-cache search net/http")]
    [InlineData("lsof +D /var/log")]
    [InlineData("lsof +L1")]
    [InlineData("lsof +c0 -i :443")]
    [InlineData("date '+net/%F'")]
    public void 같은_명령의_평범한_조회는_정상(string cmd) => Assert.True(Sh(cmd), cmd);
}
