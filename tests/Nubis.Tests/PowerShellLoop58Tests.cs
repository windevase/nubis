using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프30 psF30: 속성 이름 허용 목록을 거치지 않던 두 길 — Select-Object 의 -Expand 약어, 첫 구간의 -Property · WQL 열
/// (findings29 p-01 · p-02 · p-03, j-01 · j-02)
/// </summary>
public class PowerShellLoop58Tests
{
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);

    // ---------------------------------------------------------------- p-01 · j-01

    [Theory]
    [InlineData("Get-CimInstance Win32_Process | Select-Object -Expand CommandLine")]
    [InlineData("Get-CimInstance Win32_Process | Select-Object -Expand:CommandLine")]
    [InlineData("Get-CimInstance Win32_Process | select -EXPAND 'CommandLine'")]
    [InlineData("Get-CimInstance Win32_Process | Select-Object Name -Expand CommandLine")]
    [InlineData("Get-CimInstance Win32_Process | Select-Object -Expand CimInstanceProperties")]
    [InlineData("Get-CimInstance Win32_Service | Select-Object -Expand PathName")]
    [InlineData("Get-WmiObject Win32_Service | select -expand PathName")]
    [InlineData("Get-WmiObject Win32_Service | Select-Object -Expand Properties")]
    [InlineData("Get-ScheduledTask | select -expand CimInstanceProperties | select -expand Value")]
    [InlineData("Get-Process | Select-Object -Expand CommandLine")]
    [InlineData("Get-Service | Select-Object -Expand BinaryPathName")]
    [InlineData("Get-Service | Select-Object -Expand PSObject")]
    // 다른 cmdlet 의 매개변수 이름을 빌려도 값을 건너뛰지 않는다
    [InlineData("Get-Service | Select-Object -View PSObject")]
    [InlineData("Get-Service | Sort-Object -Expand PSObject")]
    [InlineData("Get-Service | Format-List -Title PSObject")]
    public void 약어로_펼친_속성도_허용_목록으로_본다(string c) => Assert.False(Ps(c), c);

    /// <summary>-ExpandProperty 로 정해지는 접두 약어는 모두 같은 판정이다</summary>
    [Fact]
    public void ExpandProperty_의_모든_접두_약어()
    {
        const string full = "ExpandProperty";
        for (var n = 3; n <= full.Length; n++)
        {
            var p = full[..n];
            Assert.False(Ps($"Get-CimInstance Win32_Process | Select-Object -{p} CommandLine"), p);
            Assert.False(Ps($"Get-CimInstance Win32_Process | Select-Object -{p}:CommandLine"), p);
            Assert.True(Ps($"Get-Service W3SVC | Select-Object -{p} DependentServices"), p);
        }
    }

    // ---------------------------------------------------------------- p-02 · j-02

    [Theory]
    [InlineData("Get-CimInstance Win32_Process -Property CommandLine")]
    [InlineData("Get-CimInstance Win32_Process -Property:CommandLine")]
    [InlineData("Get-CimInstance Win32_Process -Prop Name,'commandline'")]
    [InlineData("Get-CimInstance -P CommandLine -ClassName Win32_Process")]
    [InlineData("Get-CimInstance Win32_Process -Property 'Name,CommandLine'")]
    [InlineData("Get-CimInstance Win32_Service -Property PathName")]
    [InlineData("Get-CimInstance Win32_Service -Property PathName | Format-List")]
    [InlineData("Get-WmiObject Win32_Service -Property Name,PathName")]
    [InlineData("Get-WmiObject Win32_Service -Property *")]
    [InlineData("Get-WmiObject -Query \"select Name,PathName from Win32_Service\"")]
    [InlineData("Get-WmiObject -Query 'SELECT Name , pathname FROM win32_service where State = \"Running\"'")]
    [InlineData("Get-CimInstance -Query 'select CommandLine from Win32_Process'")]
    [InlineData("Get-CimInstance -Q:'select CommandLine from Win32_Process'")]
    public void 첫_구간에서_고른_명령줄_열은_승인_창(string c) => Assert.False(Ps(c), c);

    [Theory]
    [InlineData("Get-CimInstance Win32_Process -Property Name,ProcessId")]
    [InlineData("Get-CimInstance Win32_Service -Property Name,State,StartMode")]
    [InlineData("Get-CimInstance -Query 'select Name, ProcessId from Win32_Process'")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service'")]
    [InlineData("Get-WmiObject -Query \"select Name,State from Win32_Service where State = 'Running'\"")]
    [InlineData("Get-CimInstance Win32_OperatingSystem -Property Caption,CurrentTimeZone")]   // 명령줄이 없는 클래스는 열을 가리지 않는다
    [InlineData("Get-Service | Format-Table -Expand Both")]
    public void 명령줄이_없는_열은_그대로_자동(string c) => Assert.True(Ps(c), c);

    // ---------------------------------------------------------------- p-03

    [Theory]
    [InlineData("Get-Process | Sort-Object CPU -Descending -ErrorAction SilentlyContinue | Select-Object -First 5")]
    [InlineData("Get-Process | Select-Object Name,Id -ErrorAction:Ignore")]
    [InlineData("Get-Process | Format-Table Name,Id -ea SilentlyContinue")]
    [InlineData("Get-Command Get-Process | Select-Object Name,Source -ErrorAction SilentlyContinue")]
    [InlineData("Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor | Select-Object Name,PercentPrivilegedTime")]
    [InlineData("Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory | Select-Object PercentCommittedBytesInUse")]
    [InlineData("Get-CimInstance Win32_OperatingSystem | Select-Object Caption,ServicePackMajorVersion")]
    [InlineData("Get-CimInstance Win32_LogicalDisk | Select-Object DeviceID,VolumeSerialNumber")]
    [InlineData("Get-Disk | Select-Object Number,UniqueId")]
    public void 정상_조회는_자동(string c) => Assert.True(Ps(c), c);

    /// <summary>오류 처리 매개변수의 값 자리에 속성 이름을 숨길 수 없다</summary>
    [Theory]
    [InlineData("Get-Service | Select-Object -ErrorAction PSObject")]
    [InlineData("Get-Service | Select-Object -ErrorAction:PSObject")]
    [InlineData("Get-Service | Select-Object -ErrorAction SilentlyContinue PSObject")]
    [InlineData("Get-Service | Select-Object -ErrorAction SilentlyContinue,PSObject")]
    [InlineData("Get-Service | Select-Object -ErrorAction:Ignore -Expand PSObject")]
    [InlineData("Get-Process | Sort-Object CPU -ErrorAction Inquire")]
    [InlineData("Get-Command x | Select-Object -ErrorAction SilentlyContinue Definition")]
    public void 오류_처리_매개변수로_이름을_숨길_수_없다(string c) => Assert.False(Ps(c), c);
}
