using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>SFTP 패널 따라가기: 직전에 열지 못한 폴더로 연달아 따라가지 않는 판정</summary>
public class SftpFollowFailedTests
{
    [Fact]
    public void SameAsFailed_IsSkipped() =>
        Assert.False(SftpPanel.ShouldFollow("/root", "/home/a", "/root"));

    [Fact]
    public void DifferentFromFailed_Follows() =>
        Assert.True(SftpPanel.ShouldFollow("/var", "/home/a", "/root"));

    [Fact]
    public void NoFailure_Follows() =>
        Assert.True(SftpPanel.ShouldFollow("/root", "/home/a", null));

    [Fact]
    public void SameAsCurrent_Skipped() =>
        Assert.False(SftpPanel.ShouldFollow("/home/a", "/home/a", null));

    [Fact]
    public void Empty_Skipped() =>
        Assert.False(SftpPanel.ShouldFollow("", "/home/a", null));
}
