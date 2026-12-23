using Xunit;

namespace Nubis.Tests;

public class TerminalLinksTests
{
    [Theory]
    [InlineData("/etc/nginx/nginx.conf", "/etc/nginx/nginx.conf")]
    [InlineData("/src/app.c:42", "/src/app.c")]
    [InlineData("/src/app.c:42:7", "/src/app.c")]
    [InlineData("/src/app.c:42:", "/src/app.c")]
    [InlineData("/var/log/", "/var/log")]
    [InlineData("/var//log/./nginx/../syslog", "/var/log/syslog")]
    [InlineData("/../../etc", "/etc")]
    [InlineData("/", "/")]
    [InlineData("~", "/home/me")]
    [InlineData("~/logs/app.log", "/home/me/logs/app.log")]
    [InlineData("/etc/hosts.", "/etc/hosts")]
    [InlineData("/데이터/파일.txt", "/데이터/파일.txt")]
    public void 절대_경로로_정리한다(string raw, string expected) =>
        Assert.Equal(expected, TerminalLinks.NormalizeRemotePath(raw, "/home/me"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/path")]
    [InlineData("//server/share")]
    [InlineData("~other/x")]
    [InlineData("/etc/\u001b[31m")]
    [InlineData("/a\nb")]
    public void 절대_경로가_아니면_null(string? raw) =>
        Assert.Null(TerminalLinks.NormalizeRemotePath(raw, "/home/me"));

    [Fact]
    public void 너무_긴_경로는_null() =>
        Assert.Null(TerminalLinks.NormalizeRemotePath("/" + new string('a', 4096), "/home/me"));

    [Fact]
    public void 홈이_슬래시로_끝나도_겹치지_않는다() =>
        Assert.Equal("/x", TerminalLinks.NormalizeRemotePath("~/x", "/"));
}
