using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// PowerShell 읽기 전용 자동 승인 — 독립 검증 4차에서 실측된 우회:
/// 파일 객체 → Select-String · 프로세스 StartInfo(환경 변수) 속성 · 공급자 한정 경로 · 레지스트리 · WMI 클래스 허용 목록 · IIS · PowerShell 이벤트 로그.
/// 판정 함수만 부르며 실제 PowerShell 로 실행하지 않는다.
/// </summary>
public class Audit8PsFix4Tests
{
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);

    // ---------------------------------------------------------------- 1. 파일 객체를 Select-String 으로 파이프

    [Theory]
    [InlineData("Get-ChildItem C:\\Users\\Administrator\\.ssh\\id_rsa | Select-String .")]
    [InlineData("gci C:\\app\\.env | sls .")]
    [InlineData("dir C:\\Users -Recurse -Filter id_rsa | Select-String KEY")]
    [InlineData("ls C:\\logs | Sort-Object Name | Select-String x")]
    [InlineData("Get-Item C:\\x\\a.txt | Select-String .")]
    [InlineData("gi C:\\x\\a.txt | sls .")]
    [InlineData("Get-ItemProperty C:\\x\\a.txt | Select-String .")]
    [InlineData("Resolve-Path C:\\x\\a.txt | Select-String .")]
    [InlineData("Get-ChildItem C:\\logs | Where-Object Length -gt 10 | Select-String error")]
    public void 파일_객체를_Select_String_으로_파이프하면_거부(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 2. 프로세스 환경 변수 · 비밀 속성

    [Theory]
    [InlineData("Get-Process -Id 4 | ForEach-Object { $_.StartInfo.EnvironmentVariables }")]
    [InlineData("Get-Process | % { $_.StartInfo }")]
    [InlineData("Get-Process | Select-Object -ExpandProperty StartInfo")]
    [InlineData("Get-Process | Select-Object StartInfo")]
    [InlineData("Get-Process | Select-Object -Property Name,StartInfo")]
    [InlineData("Get-Process | Select-Object -Property:StartInfo")]
    [InlineData("Get-Process | Format-List StartInfo")]
    [InlineData("Get-Process | Sort-Object StartInfo")]
    [InlineData("Get-Process | Where-Object { $_.StartInfo.UserName -eq 'x' }")]
    [InlineData("Get-Process | Where-Object StartInfo -ne x")]
    [InlineData("Get-Process | Where-Object -Property StartInfo -ne -Value x")]
    [InlineData("Get-Process | ConvertTo-Json -Depth 4")]
    [InlineData("Get-Process | ConvertTo-Json -Depth:3")]
    [InlineData("Get-Process | ConvertTo-Json -De 5")]
    [InlineData("Get-Process | ConvertTo-Json -Depth x")]
    [InlineData("Get-Process | ConvertTo-Xml -Depth 4")]
    [InlineData("Get-Process | Select-Object *")]
    [InlineData("Get-Process | Format-List *")]
    [InlineData("Get-Process | Format-List -Property *")]
    [InlineData("Get-Process | Sort-Object CPU | Select-Object -Property *")]
    [InlineData("Get-Process | Select-Object Start*")]
    [InlineData("Get-Process | Select-Object *Info")]
    [InlineData("Get-LocalUser | Select-Object Name, Password")]
    [InlineData("Get-Service | Select-Object Name, Token")]
    [InlineData("Get-Service | Select-Object ConnectionString")]
    [InlineData("Get-Service | Select-Object ApiKey")]
    [InlineData("Get-Service | Select-Object Pass*")]
    [InlineData("Get-Service | Select-Object -ExpandProperty Credential")]
    [InlineData("Get-Service | Format-Table SecretValue")]
    [InlineData("Get-Service | Group-Object PrivateKey")]
    [InlineData("Get-Service | Measure-Object -Property Environment")]
    public void 프로세스_환경_변수와_비밀_속성은_거부(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 3. 공급자 한정 경로

    [Theory]
    [InlineData("Get-ChildItem 'Environment::'")]
    [InlineData("Get-Item 'Environment::X'")]
    [InlineData("Get-Item \"Environment::X\"")]
    [InlineData("Get-ChildItem 'Registry::HKEY_LOCAL_MACHINE\\SOFTWARE'")]
    [InlineData("Get-Item 'FileSystem::C:\\x'")]
    [InlineData("Get-ChildItem 'Certificate::LocalMachine\\My'")]
    [InlineData("Get-Item 'Variable::x'")]
    [InlineData("Get-Item 'Function::prompt'")]
    [InlineData("Get-Item 'Alias::ls'")]
    [InlineData("Get-ChildItem 'WSMan::localhost'")]
    [InlineData("Get-Item -LiteralPath 'Microsoft.PowerShell.Core\\Environment::PATH'")]
    [InlineData("Get-Content 'Environment::X'")]
    [InlineData("Get-ChildItem Variable:")]
    [InlineData("Get-ChildItem Function:")]
    [InlineData("Get-ChildItem WSMan:\\localhost")]
    public void 공급자_한정_경로는_거부(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 4. 레지스트리

    [Theory]
    [InlineData("Get-ItemProperty HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion")]
    [InlineData("Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion'")]
    [InlineData("Get-ItemProperty HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion | Select-Object ProductName")]
    [InlineData("Get-ChildItem HKLM:\\SOFTWARE\\Microsoft | Select-Object Name")]
    [InlineData("Get-ChildItem hkcu:\\")]
    [InlineData("Get-Item HKCR:\\.txt")]
    [InlineData("Get-ItemPropertyValue -Path HKU:\\.DEFAULT -Name x")]
    [InlineData("Get-ChildItem HKCC:\\")]
    [InlineData("Get-ItemProperty -Path:HKLM:\\SOFTWARE")]
    [InlineData("gp 'HKLM:\\SOFTWARE'")]
    [InlineData("gci -LiteralPath HKLM:\\SOFTWARE")]
    [InlineData("Set-Location HKLM:\\SOFTWARE; Get-ChildItem")]
    [InlineData("cd HKCU:\\; gci")]
    public void 레지스트리_경로는_자동_승인_제외(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 5. WMI/CIM 허용 목록

    [Theory]
    [InlineData("Get-CimInstance Win32_UserAccount")]
    [InlineData("Get-CimInstance Win32_Group")]
    [InlineData("Get-CimInstance Win32_Account")]
    [InlineData("Get-CimInstance Win32_LoggedOnUser")]
    [InlineData("Get-CimInstance Win32_LogonSession")]
    [InlineData("Get-CimInstance Win32_UserProfile")]
    [InlineData("Get-CimInstance Win32_Environment")]
    [InlineData("Get-CimInstance Win32_ShadowCopy")]
    [InlineData("Get-CimInstance Win32_NTLogEvent")]
    [InlineData("Get-CimInstance Win32_ScheduledJob")]
    [InlineData("Get-CimInstance Win32_Product")]
    [InlineData("Get-CimInstance Win32_PingStatus")]
    [InlineData("Get-CimInstance -ClassName Win32_Account")]
    [InlineData("Get-WmiObject -Class Win32_UserAccount")]
    [InlineData("gwmi Win32_Desktop")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_UserAccount'")]
    [InlineData("Get-WmiObject -Query \"SELECT Name FROM Win32_Group\"")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service, Win32_Account'")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service join Win32_Account'")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service where Name=x; select * from Win32_Account'")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service where Name in references x'")]
    [InlineData("Get-CimInstance -Query 'ASSOCIATORS OF {Win32_Service.Name=\"x\"}'")]
    [InlineData("Get-CimInstance -Query 'REFERENCES OF {Win32_Service.Name=\"x\"}'")]
    [InlineData("Get-CimInstance -Query 'select * from'")]
    [InlineData("Get-CimInstance Win32_Service -Namespace root\\subscription")]
    [InlineData("Get-CimInstance -Namespace root\\SecurityCenter2 -ClassName AntiVirusProduct")]
    [InlineData("Get-WmiObject -Namespace root\\wmi -Class Win32_Service")]
    [InlineData("Get-CimInstance -ClassName MSFT_NetAdapter -Namespace root\\StandardCIMV2")]
    [InlineData("Get-CimInstance MSFT_NetAdapter")]
    [InlineData("Get-CimInstance Win32_Service Win32_Account")]
    [InlineData("Get-CimInstance -ClassName Win32_Service -Class Win32_Account")]
    [InlineData("Get-CimInstance -ClassName Win32_Service -Query 'select * from Win32_Service'")]
    [InlineData("Get-CimInstance Win32_PerfFormattedData_")]
    [InlineData("Get-CimInstance Win32_PerfFormattedDataX_Foo")]
    [InlineData("Get-CimInstance")]
    [InlineData("Get-CimInstance -Property Name")]
    [InlineData("Get-WmiObject -List")]
    [InlineData("Get-WmiObject Win32_Service -EnableAllPrivileges")]
    [InlineData("Get-CimInstance Win32_Service -QueryDialect WQL")]
    [InlineData("Get-CimInstance -ClassName")]
    public void WMI_허용_목록_밖의_클래스_질의_네임스페이스는_거부(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 6. IIS

    [Theory]
    [InlineData("Get-ChildItem IIS:\\Sites")]
    [InlineData("Get-Item 'IIS:\\AppPools\\x'")]
    [InlineData("Get-ItemProperty IIS:\\AppPools\\x")]
    [InlineData("Get-IISSite | Format-List processModel")]
    [InlineData("Get-Website | Select-Object processModel")]
    [InlineData("Get-Website | Select-Object -ExpandProperty virtualDirectories")]
    [InlineData("Get-Website | Select-Object VirtualDirectoryDefaults")]
    [InlineData("Get-Website | ForEach-Object { $_.virtualDirectories }")]
    [InlineData("Get-WebBinding | Select-Object password")]
    [InlineData("Get-IISSite | Where-Object { $_.Applications.VirtualDirectories -eq 1 }")]
    public void IIS_드라이브와_비밀_속성은_거부(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 7. 이벤트 로그

    [Theory]
    [InlineData("Get-WinEvent -LogName Microsoft-Windows-PowerShell/Operational")]
    [InlineData("Get-WinEvent -LogName 'Microsoft-Windows-PowerShell/Operational' -MaxEvents 5")]
    [InlineData("Get-WinEvent -LogName 'Windows PowerShell'")]
    [InlineData("Get-WinEvent -LogName PowerShellCore/Operational")]
    [InlineData("Get-WinEvent -LogName:Microsoft-Windows-PowerShell/Operational")]
    [InlineData("Get-WinEvent 'Microsoft-Windows-PowerShell/Operational'")]
    [InlineData("Get-EventLog -LogName 'Windows PowerShell'")]
    [InlineData("Get-EventLog 'Windows PowerShell' -Newest 5")]
    [InlineData("Get-WinEvent -Path C:\\x.evtx")]
    [InlineData("Get-WinEvent -LiteralPath C:\\x.evtx")]
    [InlineData("Get-WinEvent -Path C:\\Windows\\System32\\winevt\\Logs\\Security.evtx -MaxEvents 5")]
    [InlineData("Get-WinEvent -LogName *")]
    [InlineData("Get-WinEvent -LogName Microsoft-Windows-P*")]
    [InlineData("Get-WinEvent -LogName *PowerShell*")]
    [InlineData("Get-WinEvent -ListLog *")]
    [InlineData("Get-WinEvent -ProviderName Microsoft-Windows-PowerShell")]
    [InlineData("Get-WinEvent -ProviderName Microsoft-Windows-Power*")]
    [InlineData("Get-WinEvent -LogName Application -FilterXml '<QueryList></QueryList>'")]
    [InlineData("Get-WinEvent -LogName Application -FilterXPath '*[System[Provider[@Name=\"Microsoft-Windows-PowerShell\"]]]'")]
    public void PowerShell_이벤트_로그와_evtx_파일은_거부(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 정상 사례 (유지)

    [Theory]
    [InlineData("Get-Process | Sort-Object CPU -Descending | Select-Object -First 10 Name, Id, CPU")]
    [InlineData("Get-Service | Where-Object Status -eq Running")]
    [InlineData("Get-Service | Where-Object { $_.Status -eq 'Running' }")]
    [InlineData("Get-Process | Where-Object { $_.CPU -gt 100 } | ForEach-Object { $_.Name }")]
    [InlineData("Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service where State=\"Running\"'")]
    [InlineData("Get-CimInstance -Query 'select Name, State from Win32_Service where State=\"Running\"'")]
    [InlineData("Get-WmiObject -Query \"SELECT * FROM Win32_Process WHERE Name='svchost.exe'\"")]
    [InlineData("Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor")]
    [InlineData("Get-CimInstance Win32_PerfRawData_PerfOS_Processor")]
    [InlineData("Get-CimInstance -ClassName Win32_Processor -Property Name,NumberOfCores")]
    [InlineData("Get-CimInstance Win32_Service -ErrorAction SilentlyContinue")]
    [InlineData("Get-WmiObject -Namespace root\\cimv2 -Class Win32_BIOS")]
    [InlineData("Get-CimInstance -Namespace root/cimv2 Win32_ComputerSystem")]
    [InlineData("Get-CimInstance Win32_LogicalDisk -Filter \"DriveType=3\" | Format-Table DeviceID, FreeSpace")]
    [InlineData("gcim win32_share")]
    [InlineData("Get-ChildItem C:\\logs")]
    [InlineData("Get-ChildItem C:\\logs | Sort-Object LastWriteTime | Select-Object Name, Length")]
    [InlineData("Get-WinEvent -LogName System -MaxEvents 20")]
    [InlineData("Get-WinEvent -LogName Application -MaxEvents 5 | Select-Object -First 3 TimeCreated, Id")]
    [InlineData("Get-WinEvent -LogName Security -FilterXPath '*[System[EventID=4624]]' -MaxEvents 5")]
    [InlineData("Get-EventLog -LogName System -Newest 5")]
    [InlineData("Get-Process | Select-Object Name, Id | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Name, Id | ConvertTo-Json -Depth 2")]
    [InlineData("Get-Service | Select-Object Name | ConvertTo-Json -Depth 1")]
    [InlineData("Get-Service | Format-List *")]
    [InlineData("Get-Service -Name w32time | Format-List *")]
    [InlineData("Get-Item C:\\x | Select-Object Name, Length")]
    [InlineData("Get-LocalUser | Select-Object Name, Enabled, PasswordLastSet")]
    [InlineData("Get-LocalUser | Where-Object { $_.PasswordRequired -eq $false }")]
    [InlineData("Get-ChildItem Cert:\\LocalMachine\\My | Select-Object Subject, HasPrivateKey")]
    [InlineData("Get-Website")]
    [InlineData("Get-Website | Select-Object Name, State, PhysicalPath")]
    [InlineData("Get-NetTCPConnection -State Listen")]
    [InlineData("Test-Path HKLM:\\SOFTWARE\\Microsoft")]
    [InlineData("Test-Path C:\\x")]
    [InlineData("Get-Content C:\\app\\logs\\app.log -Tail 50 | Select-String error")]
    [InlineData("Get-Process | Select-String svchost")]
    public void 정상_조회는_계속_허용(string c) => Assert.True(Ps(c));
}
