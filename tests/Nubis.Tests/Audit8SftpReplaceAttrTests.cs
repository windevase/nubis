using System.Linq;
using Nubis;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

/// <summary>교체 업로드가 원본 권한(rwx · setuid/setgid/sticky)을 옮기는 판단 — 서버 없이 순수 함수만</summary>
public class Audit8SftpReplaceAttrTests
{
    private const uint Reg = 0x8000;   // 일반 파일 종류 비트

    [Fact]
    public void WantedPermissions_takes_07777_from_old_and_keeps_temp_type_bits()
    {
        Assert.Equal(Reg | 0x1ED, SftpPanel.WantedPermissions(Reg | 0x1ED, Reg | 0x180));          // 0755 <- 0600
        Assert.Equal(Reg | 0x800 | 0x1ED, SftpPanel.WantedPermissions(Reg | 0x800 | 0x1ED, Reg | 0x180)); // 4755
        Assert.Equal(Reg | 0x1ED, SftpPanel.WantedPermissions(0x1ED, Reg | 0x180));                // 원본에 종류 비트가 없어도 임시 파일 것을 유지
    }

    [Theory]
    [InlineData(0x1A4u, 0x1A4u, SftpPanel.ModeResult.Exact, 0u)]                       // 0644 == 0644
    [InlineData(0x9EDu, 0x9EDu, SftpPanel.ModeResult.Exact, 0u)]                       // 4755 == 4755
    [InlineData(0x9EDu, 0x1EDu, SftpPanel.ModeResult.SpecialBitsLost, 0x800u)]         // setuid 못 걸림
    [InlineData(0x5EDu, 0x1EDu, SftpPanel.ModeResult.SpecialBitsLost, 0x400u)]         // setgid 못 걸림
    [InlineData(0xFEDu, 0x9EDu, SftpPanel.ModeResult.SpecialBitsLost, 0x600u)]         // setgid + sticky 못 걸림
    [InlineData(0x1A4u, 0x180u, SftpPanel.ModeResult.Mismatch, 0u)]                    // 0644 인데 0600 으로 남음 → 바꿔치기 금지
    [InlineData(0x9EDu, 0x180u, SftpPanel.ModeResult.Mismatch, 0u)]                    // rwx 도 다르면 특수 비트보다 우선
    public void JudgeMode_cases(uint oldMode, uint after, SftpPanel.ModeResult expected, uint lost)
    {
        Assert.Equal(expected, SftpPanel.JudgeMode(Reg | oldMode, Reg | after, out var l));
        Assert.Equal(lost, l);
    }

    [Fact]
    public void JudgeMode_ignores_file_type_bits()
    {
        Assert.Equal(SftpPanel.ModeResult.Exact, SftpPanel.JudgeMode(0x1A4, Reg | 0x1A4, out _));
    }

    [Fact]
    public void JudgeMode_extra_special_bits_on_temp_are_not_reported_lost()
    {
        // 임시 파일에 원본에 없던 sticky 가 있어도 "잃은 비트"는 아님 (실제로는 원본 값을 걸어 생기지 않는 경우)
        Assert.Equal(SftpPanel.ModeResult.Exact, SftpPanel.JudgeMode(Reg | 0x1A4, Reg | 0x1A4 | 0x200, out var lost));
        Assert.Equal(0u, lost);
    }

    [Theory]
    [InlineData(0x800u, "setuid")]
    [InlineData(0xC00u, "setuid, setgid")]
    [InlineData(0xE00u, "setuid, setgid, sticky")]
    [InlineData(0x200u, "sticky")]
    public void SpecialBitsText_names(uint bits, string expected) => Assert.Equal(expected, SftpPanel.SpecialBitsText(bits));

    [Fact]
    public void Owner_guard_still_blocks_swap_when_owner_or_group_differs()
    {
        // 소유자·그룹이 달라지는 교체는 하지 않는다 (직접 덮어쓰기로 소유자·ACL·SELinux 레이블 유지) — sudo(root) 경로도 같다
        Assert.True(SftpPanel.CanSwapReplace(1000, 1000, 1000, 1000));
        Assert.False(SftpPanel.CanSwapReplace(33, 33, 0, 0));
        Assert.False(SftpPanel.CanSwapReplace(1000, 33, 1000, 1000));
    }

    [Fact]
    public void Permissions_roundtrip_through_attributes_including_special_bits()
    {
        // SSH.NET 내부 속성(Permissions)이 있는지 — 없으면 rwx 9비트만 다뤄진다 (특수 비트 복원 불가)
        Assert.True(SftpRaw.PermissionsSupported);
        // 공개 생성자가 없어(서버 응답으로만 만들어짐) 내부 생성자를 리플렉션으로 — 인수 개수가 바뀌면 이 테스트가 알려 준다
        var ctor = typeof(SftpFileAttributes).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .First(c => c.GetParameters().Length >= 7);
        var args = ctor.GetParameters().Select(p => p.ParameterType == typeof(uint) ? (object)(Reg | 0x180u) : p.ParameterType.IsValueType ? System.Activator.CreateInstance(p.ParameterType)! : null!).ToArray();
        var a = (SftpFileAttributes)ctor.Invoke(args);
        Assert.Equal(Reg | 0x180, SftpRaw.ModeOf(a));
        SftpRaw.SetModeOf(a, Reg | 0x800 | 0x1ED);
        Assert.Equal(Reg | 0x800 | 0x1ED, SftpRaw.ModeOf(a));
        Assert.True(a.OwnerCanExecute);
        Assert.True(a.OthersCanRead);
        Assert.False(a.OthersCanWrite);
    }
}
