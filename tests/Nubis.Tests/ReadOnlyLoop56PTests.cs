using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프29 psE29: PowerShell 속성 이름은 거부 목록이 아니라 허용 목록으로 판정한다. 모든 객체에 있는 메타 속성으로 돌면
/// 비밀 속성의 이름을 적지 않고도 값(환경 변수 · 예약 작업 명령줄)이 나왔다 (findings28 e-02 · j-01 · e-04 · e-05 · e-07 · e-11)
/// </summary>
public class ReadOnlyLoop56PTests
{
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);

    // ---------------------------------------------------------------- e-02 · j-01 메타 속성으로 도는 우회

    [Theory]
    // 5.1 실측: 세션 환경 변수 전체가 나온다
    [InlineData("Get-Process -Id 4 | ForEach-Object { $_.PSObject.Properties.Value } | ForEach-Object { $_.PSObject.Properties.Value }")]
    [InlineData("Get-Process | ForEach-Object { $_.PSObject.Properties } | Where-Object Name -like Start* | ForEach-Object { $_.Value.PSObject.Properties } | ForEach-Object { $_.Value }")]
    // 5.1 실측: 예약 작업의 실행 파일 · 인자가 나온다
    [InlineData("Get-ScheduledTask | ForEach-Object { $_.CimInstanceProperties.Value }")]
    [InlineData("Get-ScheduledTask | ForEach-Object { $_.CimInstanceProperties.Value.Arguments }")]
    [InlineData("Get-ScheduledTask | ForEach-Object { $_.PSObject.Properties.Value }")]
    [InlineData("Get-ScheduledTask | ForEach-Object { $_.PSObject.Properties.Value } | Format-List *")]
    [InlineData("Get-ScheduledTask | Select-Object -ExpandProperty CimInstanceProperties | Select-Object -ExpandProperty Value")]
    [InlineData("Get-ScheduledTask | Select-Object -Exp CimInstanceProperties")]
    // 한 단계씩 — 컬렉션을 여는 이름과 그 값을 읽는 이름을 각각 막는다
    [InlineData("Get-Service | ForEach-Object { $_.PSObject }")]
    [InlineData("Get-Service | ForEach-Object { $_.psobject.properties }")]
    [InlineData("Get-Service | ForEach-Object { $PSItem.PSBase }")]
    [InlineData("Get-Service | ForEach-Object { $_.PSExtended }")]
    [InlineData("Get-Service | ForEach-Object { $_.PSAdapted }")]
    [InlineData("Get-Service | ForEach-Object { $_.PSTypeNames }")]
    [InlineData("Get-Service | ForEach-Object { $_.PSStandardMembers }")]
    [InlineData("Get-Service | ForEach-Object { $_.Properties }")]
    [InlineData("Get-Service | ForEach-Object { $_.Members }")]
    [InlineData("Get-Service | ForEach-Object { $_.Value }")]
    [InlineData("Get-Service | ForEach-Object { $_.Values }")]
    [InlineData("Get-Service | ForEach-Object { $_.Item }")]
    [InlineData("Get-Service | ForEach-Object { $_.GetType }")]
    [InlineData("Get-Service | ForEach-Object { $_.get_Name }")]
    [InlineData("Get-CimInstance Win32_Process | ForEach-Object { $_.CimClass }")]
    [InlineData("Get-CimInstance Win32_Process | ForEach-Object { $_.CimSystemProperties }")]
    [InlineData("Get-WmiObject Win32_Process | ForEach-Object { $_.SystemProperties }")]
    [InlineData("Get-Process | Group-Object Name | ForEach-Object { $_.Group }")]
    [InlineData("Get-WinEvent -LogName System -MaxEvents 5 | ForEach-Object { $_.Properties.Value }")]
    [InlineData("Get-EventLog -List | ForEach-Object { $_.Entries }")]
    // 블록 밖의 이름 자리
    [InlineData("Get-Service | Where-Object { $_.PSObject.Properties.Value -like 'a*' }")]
    [InlineData("Get-Service | Where-Object PSObject -like a*")]
    [InlineData("Get-Service | Where-Object -Property PSObject -like a*")]
    [InlineData("Get-Service | Select-Object PSObject")]
    [InlineData("Get-Service | Select-Object -Property Name,PSObject")]
    [InlineData("Get-Service | Select-Object -Property:PSObject")]
    [InlineData("Get-Service | Select-Object -First 5 'PSObject'")]
    [InlineData("Get-ScheduledTask | Select-Object -ExpandProperty *")]
    [InlineData("Get-ScheduledTask | Select-Object -ExpandProperty 'Princi*'")]
    [InlineData("Get-ScheduledTask | Sort-Object CimInstanceProperties")]
    [InlineData("Get-ScheduledTask | Group-Object CimInstanceProperties")]
    [InlineData("Get-ScheduledTask | Measure-Object -Property CimInstanceProperties")]
    [InlineData("Get-ScheduledTask | Format-List CimInstanceProperties")]
    [InlineData("Get-ScheduledTask | Format-Table TaskName,CimInstanceProperties")]
    [InlineData("Get-ScheduledTask | Format-Table -GroupBy CimInstanceProperties")]
    [InlineData("Get-ScheduledTask | Format-Wide CimInstanceProperties")]
    [InlineData("Get-Service | ConvertTo-Html -Property PSObject")]
    [InlineData("Get-Process | Select-Object -ExcludeProperty CimClass")]   // PowerShell 7: 나머지 전부 = *
    [InlineData("Get-Service | Select-Object NoSuchProperty")]              // 모르는 이름은 승인 창
    public void 메타_속성과_모르는_속성은_승인_창(string c) => Assert.False(Ps(c), c);

    /// <summary>값이 속성 이름이 아닌 매개변수로 가장해 이름을 숨길 수 없다</summary>
    [Theory]
    [InlineData("Get-Service | Select-Object -ExcludeProperty Name -Property PSObject")]
    [InlineData("Get-Service | Select-Object -ExcludeProperty Name, Status PSObject")]
    [InlineData("Get-Service | Format-Table -View service PSObject")]
    [InlineData("Get-Service | Format-Table -View:service PSObject")]
    [InlineData("Get-Service | Format-List -Expand Both PSObject")]
    [InlineData("Get-Service | Sort-Object -Culture ko-KR PSObject")]
    public void 다른_매개변수_뒤의_속성_이름도_본다(string c) => Assert.False(Ps(c), c);

    // ---------------------------------------------------------------- 명령줄 · 환경 변수 · 링크 대상

    [Theory]
    [InlineData("Get-Process | Select-Object StartInfo")]
    [InlineData("Get-Process | ForEach-Object { $_.StartInfo.Environment }")]
    [InlineData("Get-Process | Select-Object Name,CommandLine")]
    [InlineData("Get-Service | Select-Object Name,BinaryPathName")]
    [InlineData("Get-ScheduledTask | Select-Object TaskName,Actions")]
    [InlineData("Get-ChildItem C:\\app | Select-Object Name,Target")]
    [InlineData("Get-CimInstance Win32_Process | Select-Object ProcessId,CommandLine")]
    [InlineData("Get-CimInstance Win32_Service | Select-Object Name,PathName")]
    [InlineData("Get-CimInstance Win32_StartupCommand | Select-Object Name,Command")]
    // 이름을 적지 않고 모든 속성을 내는 꼴 (5.1 실측: CommandLine 이 나온다)
    [InlineData("Get-CimInstance Win32_Process | Format-List *")]
    [InlineData("Get-CimInstance Win32_Process | Select-Object *")]
    [InlineData("Get-CimInstance Win32_Process | Select-Object * -ExcludeProperty Name")]
    [InlineData("Get-CimInstance Win32_Process | ConvertTo-Csv")]
    [InlineData("Get-CimInstance Win32_Process | Sort-Object Name | ConvertTo-Html")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Process' | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-CimInstance Win32_Service | Format-List -Property *")]
    [InlineData("Get-WmiObject Win32_Process")]
    [InlineData("Get-WmiObject Win32_Process | Select-Object -First 5")]
    [InlineData("Get-CimInstance Win32_StartupCommand")]
    public void 명령줄_환경_변수는_승인_창(string c) => Assert.False(Ps(c), c);

    // ---------------------------------------------------------------- e-04 Get-Help · e-05 모듈 변수

    [Theory]
    [InlineData("Get-Help deploy -Full")]
    [InlineData("Get-Help deploy -Ful")]
    [InlineData("Get-Help -Name deploy -Full")]
    [InlineData("Get-Help -Name:deploy -Full")]
    [InlineData("Get-Help deploy -Parameter Password")]
    [InlineData("Get-Help -Parameter Get-Process deploy")]
    [InlineData("Get-Help dep* -Full")]
    [InlineData("Get-Help -Category ExternalScript -Full")]
    [InlineData("Get-Help deploy | Format-List *")]
    [InlineData("Get-Help deploy | Format-List")]
    [InlineData("Get-Help deploy | ConvertTo-Csv")]
    [InlineData("Get-Module | ForEach-Object { $_.ExportedVariables.Values }")]
    [InlineData("Get-Module | Select-Object -ExpandProperty ExportedVariables")]
    public void 스크립트_기본값과_모듈_변수는_승인_창(string c) => Assert.False(Ps(c), c);

    // ---------------------------------------------------------------- e-07 klist tgt · e-11 bcdedit 디버그 키

    [Theory]
    [InlineData("klist tgt")]
    [InlineData("klist TGT")]
    [InlineData("bcdedit /enum all")]
    [InlineData("bcdedit /enum ALL /v")]
    [InlineData("bcdedit /v /enum all")]
    [InlineData("bcdedit /enum inherit")]
    [InlineData("bcdedit /enum {dbgsettings}")]
    [InlineData("bcdedit /enum active all")]
    public void 티켓_키와_디버그_키는_승인_창(string c)
    {
        Assert.False(Cmd(c), c);
        Assert.False(Ps(c), c);
    }

    [Theory]
    [InlineData("klist")]
    [InlineData("klist tickets")]
    [InlineData("klist sessions")]
    [InlineData("bcdedit")]
    [InlineData("bcdedit /v")]
    [InlineData("bcdedit /enum")]
    [InlineData("bcdedit /enum active")]
    [InlineData("bcdedit /enum firmware /v")]
    public void 키를_내지_않는_조회는_자동(string c)
    {
        Assert.True(Cmd(c), c);
        Assert.True(Ps(c), c);
    }

    // ---------------------------------------------------------------- 흔한 조회는 그대로 자동

    [Theory]
    [InlineData("Get-Process | Sort-Object CPU -Descending | Select-Object -First 5 Name,CPU")]
    [InlineData("Get-Process | Sort-Object WS -Descending | Select-Object -First 10 Id,ProcessName,WS,CPU,StartTime | Format-Table -AutoSize")]
    [InlineData("Get-Process | Where-Object { $_.WorkingSet64 -gt 500MB } | Select-Object Name,Id,Path")]
    [InlineData("Get-Process | Group-Object ProcessName | Sort-Object Count -Descending | Select-Object -First 10 Name,Count")]
    [InlineData("Get-Process | Format-Table -Property Name,Id -GroupBy PriorityClass")]
    [InlineData("Get-Service | Where-Object { $_.StartType -eq 'Automatic' -and $_.Status -ne 'Running' } | Select-Object Name,DisplayName,Status")]
    [InlineData("Get-Service W3SVC | Select-Object -ExpandProperty DependentServices")]
    [InlineData("Get-Service | Format-List *")]
    [InlineData("Get-Service | ConvertTo-Csv -Delimiter ';'")]
    [InlineData("Get-Service | ConvertTo-Html -Title 'svc list' -Property Name,Status")]
    [InlineData("Get-ScheduledTask | Where-Object State -eq Ready | Select-Object TaskPath,TaskName,State")]
    [InlineData("Get-ScheduledTaskInfo -TaskName Backup | Select-Object LastRunTime,LastTaskResult,NextRunTime")]
    [InlineData("Get-ChildItem C:\\logs | Where-Object { $_.LastWriteTime.Year -eq 2026 } | Select-Object FullName,Length,LastWriteTime")]
    [InlineData("Get-ChildItem C:\\logs | Measure-Object Length -Sum | Select-Object Count,Sum")]
    [InlineData("Get-Item C:\\app\\a.exe | ForEach-Object { $_.VersionInfo.FileVersion }")]
    [InlineData("Get-Acl C:\\app | Select-Object -ExpandProperty Access | Format-Table IdentityReference,FileSystemRights")]
    [InlineData("Get-ChildItem Cert:\\LocalMachine\\My | Sort-Object NotAfter | Select-Object Subject,Thumbprint,NotAfter,Issuer")]
    [InlineData("Get-CimInstance Win32_Process")]
    [InlineData("Get-CimInstance Win32_Process | Sort-Object WorkingSetSize -Descending | Select-Object -First 5 ProcessId,Name,WorkingSetSize")]
    [InlineData("Get-WmiObject Win32_Process | Select-Object ProcessId,ParentProcessId,Name")]
    [InlineData("Get-WmiObject Win32_Process | Format-Table ProcessId,Name")]
    [InlineData("Get-CimInstance Win32_Service | Where-Object { $_.StartMode -eq 'Auto' } | Select-Object Name,State,StartName")]
    [InlineData("Get-CimInstance Win32_OperatingSystem | Select-Object * -ExcludeProperty CimClass,CimInstanceProperties,CimSystemProperties")]
    [InlineData("Get-CimInstance Win32_OperatingSystem | Format-List *")]
    [InlineData("Get-WinEvent -LogName System -MaxEvents 20 | Select-Object TimeCreated,Id,LevelDisplayName,ProviderName,Message")]
    [InlineData("Get-EventLog -LogName System -Newest 20 | Select-Object TimeGenerated,EntryType,Source,EventID,Message")]
    [InlineData("Get-Counter -ListSet Processor | Select-Object CounterSetName")]
    [InlineData("Get-NetTCPConnection | Group-Object State | Select-Object Name,Count")]
    [InlineData("Get-NetFirewallRule | Where-Object { $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' } | Select-Object DisplayName,Action,Profile")]
    [InlineData("Get-LocalUser | Select-Object Name,Enabled,LastLogon,PasswordExpires")]
    [InlineData("Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 5 HotFixID,InstalledOn")]
    [InlineData("Get-PSDrive | Select-Object Name,Used,Free,Root")]
    [InlineData("Get-Help Get-Process -Full")]
    [InlineData("Get-Help Get-Process -Parameter Name")]
    [InlineData("Get-Help about_Execution_Policies | Out-String")]
    [InlineData("Get-Help New-Item -Examples")]
    [InlineData("Get-Module Storage | Select-Object -ExpandProperty ExportedCommands")]
    public void 흔한_조회는_그대로_자동(string c) => Assert.True(Ps(c), c);
}
