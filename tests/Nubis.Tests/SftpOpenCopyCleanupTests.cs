using System;
using System.IO;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>SFTP '사본 열기' 임시 폴더 정리 대상 판정 (나이 · 루트 하위 여부)</summary>
public class SftpOpenCopyCleanupTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "Nubis", "sftp");
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Age = SftpPanel.OpenCopyMaxAge;

    [Fact]
    public void Older_ThanMaxAge_IsStale() =>
        Assert.True(SftpPanel.IsStaleOpenCopy(Path.Combine(Root, "h", "a1"), Root, Now - Age - TimeSpan.FromMinutes(1), Now, Age));

    [Fact]
    public void Newer_ThanMaxAge_IsKept() =>
        Assert.False(SftpPanel.IsStaleOpenCopy(Path.Combine(Root, "h", "a1"), Root, Now - TimeSpan.FromMinutes(5), Now, Age));

    [Fact]
    public void OutsideRoot_IsNeverStale()
    {
        var other = Path.Combine(Path.GetTempPath(), "Nubis", "sftp-edit", "h", "a1");
        Assert.False(SftpPanel.IsStaleOpenCopy(other, Root, DateTime.MinValue, Now, Age));
        Assert.False(SftpPanel.IsStaleOpenCopy(Path.Combine(Path.GetTempPath(), "Nubis", "sftp2", "x"), Root, DateTime.MinValue, Now, Age));
    }

    [Fact]
    public void Root_Itself_IsNeverStale() =>
        Assert.False(SftpPanel.IsStaleOpenCopy(Root, Root, DateTime.MinValue, Now, Age));
}
