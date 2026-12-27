// 루프 엔지니어링 16라운드 — .. 로 펼쳐지는 와일드카드(.? · .* · .[.])를 뒤의 .. 과 함께 접어 허용 위치로 잘못 보던 읽기 전용 자동 승인
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop16Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    [Theory]
    [InlineData("sudo grep -rh . /var/log/.?/../etc")]
    [InlineData("grep -rh . /var/log/.?/../root")]
    [InlineData("grep -rn password /var/log/.?/..")]
    [InlineData("grep -rh . /var/log/.*/../root")]
    [InlineData("grep -rh . /var/log/.[.]/../root")]
    [InlineData("grep -rh . /var/log/.[^a]/../root")]
    [InlineData("grep -rh . /var/log/[.]?/../root")]
    [InlineData("grep -rh . /var/log/..*/../root")]
    [InlineData("grep -d recurse -h . /var/log/.?/../root")]
    [InlineData("grep -rh . /var/log/nginx/../.?/../root")]
    [InlineData("diff -r /var/log/.?/../etc /var/log/apt")]
    [InlineData("cat /var/log/.?/../etc/fstab")]
    [InlineData("cat /var/log//.?/./../etc/fstab")]
    [InlineData("cat \"/var/log/\".?/../etc/fstab")]
    [InlineData("timeout 5 head -n 5 /var/log/.*/../etc/fstab | head")]
    [InlineData("cat /etc/ssl/certs/.?/.?/../../opt/app/config.yml")]
    [InlineData("cat /usr/share/doc/.[.]/.?/../../root/anaconda-ks.cfg")]
    [InlineData("cat /opt/.?/../srv/app.log")]
    [InlineData("cd /var/log && cat .?/../etc/fstab")]
    [InlineData("cd /var && cat log/.?/../etc/fstab")]
    [InlineData("wc --files0-from /var/log/.?/../opt/list")]
    [InlineData("grep -f /var/log/.?/../etc/fstab /var/log/syslog")]
    public void 점점으로_펼쳐지는_와일드카드를_지난_읽기는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Fact]
    public void sftp_read_도_같은_규칙() => Assert.False(McpSftpRules.ReadAutoApprovable("/var/log/.?/../etc/fstab"));

    [Theory]
    [InlineData("tail /var/log/nginx/../syslog")]
    [InlineData("tail -n 5 /var/log/*.log")]
    [InlineData("cat /var/log/app/[0-9][0-9]*")]
    [InlineData("grep -rh '.*' /var/log/nginx")]
    [InlineData("grep -h '.?/../x' /var/log/syslog")]
    [InlineData("grep -rn error /var/log/nginx/../apt")]
    [InlineData("ls -la /srv/.?/../app")]
    public void 평범한_와일드카드와_점점은_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
