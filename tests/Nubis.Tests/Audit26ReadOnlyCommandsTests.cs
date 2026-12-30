using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// Audit 26 — ReadOnlyCommands 보안 수정 회귀 테스트:
/// cksum/*sum 허용 목록 및 와일드카드 제거, lsof -D 차단, tail -b 값 옵션, ShReadOperands 미등록 긴 옵션 fail-closed.
/// </summary>
public class Audit26ReadOnlyCommandsTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool ShTerm(string c) => ReadOnlyCommands.IsReadOnlyForTerminal(c, CommandShell.Sh);

    // ---------------------------------------------------------------- cksum & *sum

    [Theory]
    [InlineData("cksum -h /tmp/out /etc/hosts")]
    [InlineData("sudo cksum -h /etc/crontab /etc/hosts")]
    [InlineData("cksum -bh /tmp/out /etc/hosts")]
    [InlineData("cksum -C /etc/shadow /etc/hosts")]
    [InlineData("cksum -p /etc/hosts")]
    [InlineData("cksum -o 1")]
    [InlineData("cksum -o 2")]
    [InlineData("cksum -o1")]
    [InlineData("cksum -o 4 /etc/hosts")]
    [InlineData("cksum -o /etc/hosts")]
    [InlineData("cksum -o")]
    [InlineData("cksum -a sha256")]
    [InlineData("cksum -a '' /etc/hosts")]
    [InlineData("cksum -l 256")]
    [InlineData("cksum -l abc /etc/hosts")]
    [InlineData("cksum --length=abc /etc/hosts")]
    [InlineData("cksum *")]
    [InlineData("sha256sum *")]
    [InlineData("md5sum *")]
    [InlineData("sha1sum *")]
    [InlineData("sha512sum *")]
    [InlineData("md5sum --status /etc/hosts")]
    [InlineData("sha256sum --strict /etc/hosts")]
    [InlineData("sha256sum --quiet /etc/hosts")]
    [InlineData("sha256sum --warn /etc/hosts")]
    [InlineData("sha256sum --stat /etc/hosts")]
    [InlineData("cksum --check /etc/hosts")]
    [InlineData("cksum --status /etc/hosts")]
    [InlineData("cksum --strict /etc/hosts")]
    [InlineData("cksum --quiet /etc/hosts")]
    [InlineData("cksum --warn /etc/hosts")]
    [InlineData("cksum --t /etc/hosts")]
    [InlineData("cksum -q /etc/hosts")]
    [InlineData("cksum -s x /etc/hosts")]
    [InlineData("cksum -x /etc/hosts")]
    [InlineData("cksum /etc/hosts -- -h")]
    public void Checksum_UnsafeOrStdinForms_Rejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Theory]
    [InlineData("cksum /etc/hosts")]
    [InlineData("cksum -o 1 /etc/hosts")]
    [InlineData("cksum -o2 /etc/hosts")]
    [InlineData("cksum -o 3 /etc/hosts")]
    [InlineData("cksum -a sha256 /etc/hosts")]
    [InlineData("cksum --algorithm=sha256 -l 256 /etc/hosts")]
    [InlineData("cksum -r /etc/hosts")]
    [InlineData("cksum -z --tag /etc/hosts")]
    [InlineData("cksum -- /etc/hosts")]
    [InlineData("sha256sum /etc/hosts")]
    [InlineData("md5sum /etc/hosts")]
    [InlineData("sha256sum --text /etc/hosts")]
    public void Checksum_SafeForms_Allowed(string cmd)
    {
        Assert.True(Sh(cmd), cmd);
        Assert.True(ShTerm(cmd), cmd);
    }

    // ---------------------------------------------------------------- lsof -D

    [Theory]
    [InlineData("lsof -Db/tmp/cache")]
    [InlineData("lsof -D b /tmp/cache")]
    [InlineData("sudo lsof -Du/etc/fstab")]
    public void Lsof_DashD_Rejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Theory]
    [InlineData("lsof +D /var/log")]
    [InlineData("lsof +d /var/log")]
    public void Lsof_PlusD_Allowed(string cmd)
    {
        Assert.True(Sh(cmd), cmd);
        Assert.True(ShTerm(cmd), cmd);
    }

    // ---------------------------------------------------------------- tail -b

    [Fact]
    public void Tail_DashB_WithoutFile_Rejected()
    {
        Assert.False(Sh("cd /var/log && tail -b 10"));
        Assert.False(ShTerm("cd /var/log && tail -b 10"));
        Assert.False(Sh("tail -b 10"));
        Assert.False(ShTerm("tail -b 10"));
    }

    [Fact]
    public void Tail_DashB_WithFile_Allowed()
    {
        Assert.True(Sh("cd /var/log && tail -b 10 syslog"));
        Assert.False(ShTerm("cd /var/log && tail -b 10 syslog"));
        Assert.True(Sh("tail -b 10 /var/log/syslog"));
        Assert.True(ShTerm("tail -b 10 /var/log/syslog"));
    }

    // ---------------------------------------------------------------- ShReadOperands unknown long option

    [Theory]
    [InlineData("wc --libxo json")]
    [InlineData("wc --libxo=json /etc/hosts")]
    [InlineData("wc --libxo=encoder=/tmp/evil /etc/hosts")]
    [InlineData("true | wc --libxo json")]
    [InlineData("true | wc --libxo=encoder=/tmp/evil")]
    [InlineData("cat --unknown-flag /var/log/syslog")]
    [InlineData("cat --unknown-flag=/dev/null /var/log/syslog")]
    public void ShReadOperands_UnknownLongOption_Rejected(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(ShTerm(cmd), cmd);
    }

    [Fact]
    public void Wc_KnownOption_Allowed()
    {
        Assert.True(Sh("wc -l /var/log/syslog"));
        Assert.True(ShTerm("wc -l /var/log/syslog"));
    }
}
