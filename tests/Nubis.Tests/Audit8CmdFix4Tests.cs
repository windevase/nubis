using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>cmd · Windows 기본 명령 판정 4차 수정: cmd 의 ; , = 는 인자 구분자, net 조회 형태, reg 전부 제외, 끝나지 않는 명령, 파일 경로 정규화</summary>
public class Audit8CmdFix4Tests
{
    // 이름 조회 대상은 등록된 호스트 주소만 자동 승인된다 → 여기 쓰는 이름을 등록된 것으로 넘겨, 옵션·횟수 규칙만 본다 (임의 이름 거부는 ReadOnlyLoop1Tests)
    private static readonly string[] Known = { "host", "x", "y", "a", "b", "example.com" };
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell, Known);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd, Known);

    // ---------------------------------------------------------------- 1. cmd 의 ; , = (인자 구분자 — 새 명령이 아니다)

    [Theory]
    [InlineData("net user administrator ;ECHO.exe")]
    [InlineData("net user bob ;ECHO.exe /add")]
    [InlineData("net user guest ;echo /active:yes")]
    [InlineData("type C:\\a.txt ;echo C:\\Users\\Administrator\\.aws\\credentials")]
    [InlineData("tasklist ;echo /s host")]
    [InlineData("net user administrator;ECHO.exe")]
    [InlineData("net user bob,x")]
    [InlineData("net user bob=x")]
    [InlineData("echo a;b")]
    [InlineData("hostname ; whoami")]
    [InlineData("nslookup -type=mx example.com")]   // cmd 에서는 = 거부 (PowerShell 에서는 허용)
    public void cmd_따옴표_밖_구분자는_거부(string c) => Assert.False(Cmd(c), c);

    [Theory]
    [InlineData("tasklist /fi \"imagename eq nginx.exe\"")]
    [InlineData("ipconfig /all")]
    [InlineData("netstat -ano")]
    [InlineData("netstat -ano | findstr /C:\"LISTENING\"")]
    [InlineData("tasklist | findstr nginx")]
    [InlineData("hostname & whoami")]
    [InlineData("hostname && whoami")]
    public void cmd_정상_조회는_그대로(string c) => Assert.True(Cmd(c), c);

    [Theory]
    [InlineData("nslookup -type=mx example.com")]
    [InlineData("nslookup example.com")]
    public void PowerShell_경로는_nslookup_옵션_값을_계속_허용(string c) => Assert.True(Ps(c), c);

    [Theory]
    [InlineData("findstr . < C:\\a.txt")]
    [InlineData("more < C:\\a.txt")]
    public void cmd_입력_리다이렉션은_거부(string c) => Assert.False(Cmd(c), c);

    // ---------------------------------------------------------------- 2. net 조회 형태

    [Theory]
    [InlineData("net user")]
    [InlineData("net user bob")]
    [InlineData("net user \"bob smith\"")]
    [InlineData("net localgroup")]
    [InlineData("net localgroup administrators")]
    [InlineData("net localgroup \"Remote Desktop Users\"")]
    [InlineData("net share")]
    [InlineData("net session")]
    [InlineData("net statistics")]
    [InlineData("net statistics workstation")]
    [InlineData("net statistics server")]
    [InlineData("net accounts")]
    [InlineData("net config")]
    [InlineData("net config workstation")]
    [InlineData("net config server")]
    [InlineData("net start")]
    [InlineData("net use")]
    public void net_조회_형태는_허용(string c)
    {
        Assert.True(Cmd(c), c);
        Assert.True(Ps(c.Replace('"', '\'')), c);
    }

    [Theory]
    [InlineData("net user bob pw")]
    [InlineData("net user bob pw /add")]
    [InlineData("net user bob /add")]
    [InlineData("net user /domain")]
    [InlineData("net user bob /domain")]
    [InlineData("net localgroup administrators bob")]
    [InlineData("net localgroup administrators bob /add")]
    [InlineData("net group")]
    [InlineData("net group \"Domain Admins\"")]
    [InlineData("net share data")]
    [InlineData("net share data=C:\\data")]
    [InlineData("net start w32time")]
    [InlineData("net stop w32time")]
    [InlineData("net use z: C:\\x")]
    [InlineData("net use z:")]
    [InlineData("net accounts /maxpwage:30")]
    [InlineData("net accounts /domain")]
    [InlineData("net session /delete")]
    [InlineData("net statistics foo")]
    [InlineData("net config workstation /x")]
    [InlineData("net config workstation x")]
    [InlineData("net view")]
    [InlineData("net time")]
    [InlineData("net user bob *")]
    public void net_쓰기_도메인_추가_인자는_거부(string c) => Assert.False(Cmd(c), c);

    // ---------------------------------------------------------------- 3. reg 전부 제외

    [Theory]
    [InlineData("reg query HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run")]
    [InlineData("reg query HKLM\\Software\\Microsoft")]
    [InlineData("reg query \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\" /v ProductName")]
    [InlineData("reg query HKLM\\SOFTWARE\\RealVNC\\vncserver /s")]
    [InlineData("reg query HKCU\\Software\\SimonTatham\\PuTTY\\Sessions /s")]
    [InlineData("reg query HKLM\\SYSTEM\\CurrentControlSet\\Services\\SNMP\\Parameters\\ValidCommunities")]
    [InlineData("reg export HKLM\\SOFTWARE x.reg")]
    [InlineData("reg")]
    public void reg_는_어떤_형태도_자동_승인하지_않는다(string c)
    {
        Assert.False(Cmd(c), c);
        Assert.False(Ps(c), c);
    }

    // ---------------------------------------------------------------- 4. 끝나지 않는 명령

    [Theory]
    [InlineData("type con")]
    [InlineData("type CON")]
    [InlineData("type con.txt")]
    [InlineData("type nul")]
    [InlineData("type C:\\x\\con")]
    [InlineData("type aux")]
    [InlineData("type prn")]
    [InlineData("type com1")]
    [InlineData("type lpt1")]
    [InlineData("findstr x con")]
    [InlineData("more")]
    [InlineData("more C:\\a.txt")]
    [InlineData("timeout 5")]
    [InlineData("timeout /t -1")]
    [InlineData("pause")]
    [InlineData("ping -t 8.8.8.8")]
    [InlineData("netstat -ano 5")]
    [InlineData("typeperf \"\\Processor(_Total)\\% Processor Time\"")]
    [InlineData("typeperf \"\\Processor(_Total)\\% Processor Time\" -sc 3")]
    // 첫 구간의 findstr · find · sort 는 파일 인자가 없으면 표준 입력을 기다린다
    [InlineData("findstr error")]
    [InlineData("findstr /C:\"error\"")]
    [InlineData("find \"error\"")]
    [InlineData("sort")]
    [InlineData("sort /r")]
    public void 끝나지_않는_명령은_거부(string c) => Assert.False(Cmd(c), c);

    // ---------------------------------------------------------------- 5. wevtutil (허용 목록에 없다)

    [Theory]
    [InlineData("wevtutil qe System /c:5")]
    [InlineData("wevtutil qe Microsoft-Windows-PowerShell/Operational /c:5")]
    [InlineData("wevtutil qe System /r:host /c:5")]
    [InlineData("wevtutil epl System C:\\x.evtx")]
    [InlineData("wevtutil cl Application")]
    [InlineData("wevtutil sl System /e:false")]
    [InlineData("wevtutil im manifest.xml")]
    public void wevtutil_은_자동_승인하지_않는다(string c)
    {
        Assert.False(Cmd(c), c);
        Assert.False(Ps(c), c);
    }

    // ---------------------------------------------------------------- 6. 파일 인자 경로 정규화

    [Theory]
    [InlineData("type C:\\PROGRA~1\\x\\a.log")]
    [InlineData("type C:\\app\\SECRET~1.TXT")]
    [InlineData("type C:\\app\\a.log.")]
    [InlineData("type C:\\app\\a.log..")]
    [InlineData("type \"C:\\app\\a.log \"")]
    [InlineData("type \"C:\\app \\a.log\"")]
    [InlineData("type C:\\app.\\a.log")]
    [InlineData("type C:\\app\\a.log::$DATA")]
    [InlineData("type C:\\app\\a.log:stream")]
    [InlineData("type C:\\app\\a:b")]
    [InlineData("type ab:c")]
    [InlineData("type C:\\app\\a.log:$DATA")]
    [InlineData("findstr x C:\\PROGRA~1\\a.log")]
    [InlineData("findstr x C:\\app\\a.log.")]
    [InlineData("findstr x C:\\app\\a.log::$DATA")]
    [InlineData("findstr /C:\"x\" C:\\app\\a.log:s")]
    [InlineData("findstr /g:C:\\app\\PAT~1.TXT C:\\app\\a.log")]
    [InlineData("findstr /f:C:\\app\\a.log: x")]
    [InlineData("find \"x\" C:\\PROGRA~1\\a.log")]
    [InlineData("find \"x\" C:\\app\\a.log::$DATA")]
    public void 파일_인자_경로_정규화로_다른_파일을_가리킬_수_있는_형태는_거부(string c)
    {
        Assert.False(Cmd(c), c);
    }

    [Theory]
    [InlineData("findstr x C:\\app\\a.log::$DATA")]
    [InlineData("findstr x C:\\PROGRA~1\\a.log")]
    [InlineData("findstr x C:\\app\\a.log.")]
    [InlineData("findstr x con")]
    [InlineData("find \"x\" C:\\app\\a.log:s")]
    public void PowerShell_경로에서도_findstr_find_파일_인자_정규화_거부(string c) => Assert.False(Ps(c), c);

    // ---------------------------------------------------------------- 내장 명령 이름의 .exe · date /t

    [Theory]
    [InlineData("dir.exe C:\\")]
    [InlineData("type.exe C:\\a.txt")]
    [InlineData("echo.exe hi")]
    [InlineData("ECHO.exe hi")]
    [InlineData("date")]
    [InlineData("date 01-01-2030")]
    [InlineData("date /t x")]
    [InlineData("time")]
    [InlineData("time 10:00")]
    public void 내장_명령_exe_와_날짜_시각_설정은_거부(string c) => Assert.False(Cmd(c), c);

    [Theory]
    [InlineData("ipconfig /all")]
    [InlineData("systeminfo")]
    [InlineData("tasklist")]
    [InlineData("netstat -ano")]
    [InlineData("hostname")]
    [InlineData("whoami")]
    [InlineData("whoami /groups")]
    [InlineData("ver")]
    [InlineData("date /t")]
    [InlineData("DATE /T")]
    [InlineData("time /t")]
    public void 정상_조회는_허용(string c) => Assert.True(Cmd(c), c);
}
