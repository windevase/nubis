using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>덮어쓰기 승인 경고 — setuid/setgid 가 있는 원본 모드 판단 · 모드 문자열</summary>
public class Audit8SftpBitsNotifyTests
{
    [Theory]
    [InlineData(0x8000u | 0x800u | 0x1EDu, "4755")]   // 일반 파일 + setuid + 0755
    [InlineData(0x400u | 0x1EDu, "2755")]             // setgid
    [InlineData(0x800u | 0x400u | 0x180u, "6600")]    // 둘 다
    [InlineData(0x800u | 0x1FFu, "4777")]
    public void setuid_setgid_가_있으면_모드_문자열을_돌려준다(uint mode, string expected) =>
        Assert.Equal(expected, SftpPanel.SetidOverwriteModeText(mode));

    [Theory]
    [InlineData(0x8000u | 0x1EDu)]            // 0755
    [InlineData(0x8000u | 0x200u | 0x1FFu)]   // sticky 만 — 경고 대상 아님
    [InlineData(0u)]
    public void 특수_권한이_없거나_sticky_만이면_null(uint mode) =>
        Assert.Null(SftpPanel.SetidOverwriteModeText(mode));
}
