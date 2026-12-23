using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// PowerShell 읽기 전용 자동 승인 — 독립 검증 5차: Get-Command · Get-Help 로 스크립트 본문 읽기 · 속성 이름 없는 ConvertTo-Json · Xml 직렬화 · % { } · ? { } 붙여 쓰기.
/// 판정 함수만 부르며 실제 PowerShell 로 실행하지 않는다.
/// </summary>
public class Audit8PsFix5Tests
{
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);

    // ---------------------------------------------------------------- 1. Get-Command · Get-Help 의 경로 모양 인자 · 본문 속성

    [Theory]
    [InlineData("Get-Command C:\\Scripts\\deploy.ps1 | Select-Object -ExpandProperty ScriptContents")]
    [InlineData("gcm C:\\Scripts\\deploy.ps1 | Format-List *")]
    [InlineData("Get-Command deploy.ps1")]
    [InlineData("Get-Command deploy.ps1 | Select-Object Name")]
    [InlineData("Get-Command ./deploy")]
    [InlineData("Get-Command 'C:\\x\\a.bat'")]
    [InlineData("gcm x.cmd")]
    [InlineData("gcm foo.psm1")]
    [InlineData("Get-Command foo.psd1")]
    [InlineData("Get-Command -Name:C:\\x.ps1")]
    [InlineData("Get-Command -Name .\\x")]
    [InlineData("Get-Command C:")]
    [InlineData("Get-Help C:\\Scripts\\deploy.ps1")]
    [InlineData("Get-Help .\\x.psm1 -Full")]
    [InlineData("Get-Help -Path C:\\x")]
    [InlineData("Get-Help x/y")]
    [InlineData("Get-Command Get-Process | Select-Object ScriptBlock")]
    [InlineData("gcm foo | Select-Object -ExpandProperty Definition")]
    [InlineData("gcm foo | Select-Object Name, ScriptContents")]
    [InlineData("gcm foo | ForEach-Object { $_.ScriptContents }")]
    [InlineData("gcm foo | ForEach-Object { $_.ScriptBlock }")]
    [InlineData("gcm foo | Format-List Definition")]
    [InlineData("gcm foo | Format-Table Name, Definition")]
    [InlineData("gcm foo | Where-Object { $_.Definition -like 'x' }")]
    [InlineData("gcm foo | Where-Object Definition -like x")]
    [InlineData("gcm foo | Sort-Object Definition")]
    [InlineData("Get-Command | Select-Object *")]
    [InlineData("Get-Command foo | Format-List -Property *")]
    [InlineData("gcm foo | Format-List *")]
    [InlineData("gcm foo | Format-Table *")]
    public void Get_Command_Get_Help_경로_인자와_본문_속성은_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("Get-Command Get-Process")]
    [InlineData("gcm Get-Process | Format-List Name, Source")]
    [InlineData("Get-Command ssh | Select-Object Name, Source")]
    [InlineData("Get-Command -Module Microsoft.PowerShell.Management")]
    [InlineData("Get-Command -Name Get-*Process -CommandType Cmdlet")]
    [InlineData("Get-Help Get-Process -Full")]
    [InlineData("Get-Help about_Execution_Policies")]
    public void Get_Command_Get_Help_이름만_주면_허용(string c) => Assert.True(Ps(c));

    // ---------------------------------------------------------------- 1-b. 낱개 * 로 모든 속성 펼치기 — 대상 cmdlet 확대

    [Theory]
    [InlineData("Get-Process | Select-Object *")]
    [InlineData("Get-Website | Format-List *")]
    [InlineData("Get-Website | Select-Object -Property *")]
    [InlineData("Get-IISSite | Select-Object *")]
    [InlineData("Get-IISSite | Format-List -Property *")]
    [InlineData("Get-Item C:\\x | Format-List *")]
    [InlineData("gi C:\\x | Select-Object *")]
    [InlineData("Get-Item C:\\x | Sort-Object Name | Format-List *")]
    public void 낱개_별표로_모든_속성을_펼치는_원본은_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("Get-Item C:\\x | Format-List Name, Length")]
    [InlineData("Get-Website | Format-List Name, State, PhysicalPath")]
    [InlineData("Get-Service | Format-List *")]
    [InlineData("Get-LocalUser | Select-Object *")]
    public void 낱개_별표라도_목록에_없는_원본은_허용(string c) => Assert.True(Ps(c));

    // ---------------------------------------------------------------- 2. ConvertTo-* 직렬화 깊이

    [Theory]
    [InlineData("Get-Process | ConvertTo-Json")]
    [InlineData("Get-Process | ConvertTo-Json -Depth 1")]
    [InlineData("Get-Process | ConvertTo-Json -Depth 2")]
    [InlineData("Get-Service | ConvertTo-Json")]
    [InlineData("Get-Service | ConvertTo-Json -Depth 1")]
    [InlineData("Get-Process | ConvertTo-Json -Depth x")]
    [InlineData("Get-Process -Id 4 | ConvertTo-Xml -As String -Depth 2")]
    [InlineData("Get-Process | ConvertTo-Xml -As String")]
    [InlineData("Get-Process | ConvertTo-Xml")]
    [InlineData("Get-Process | ConvertTo-Xml -Depth 3")]
    [InlineData("Get-Process | Select-Object * | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -First 3 | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -ExpandProperty Modules | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -ExcludeProperty Name | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -ExcludeProperty Name,Id | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Na* | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Name | ConvertTo-Json -Depth 3")]
    [InlineData("Get-Process | Select-Object Name | ConvertTo-Xml -Depth 3")]
    [InlineData("Get-Process | Select-Object Name | Group-Object Name | ConvertTo-Json")]
    [InlineData("Get-Process | Group-Object Name | ConvertTo-Json")]
    [InlineData("Get-Process | ForEach-Object { $_.Modules } | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Name | Format-List | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -ErrorAction Ignore Name | ConvertTo-Json")]
    public void 속성_이름을_명시하지_않은_ConvertTo_Json_Xml_은_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("Get-Service | Select-Object Name, Status | ConvertTo-Json")]
    [InlineData("Get-Service | Select-Object -Property Name,Status | ConvertTo-Json -Depth 2")]
    [InlineData("Get-Service | Select-Object -Property:Name | ConvertTo-Json")]
    [InlineData("Get-Service | select Name | ConvertTo-Json -Compress")]
    [InlineData("Get-Process | Where-Object CPU -gt 1 | Select-Object Name | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Name | Sort-Object Name | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object -First 3 Name, Id | ConvertTo-Json")]
    [InlineData("Get-Process | Select-Object Name, Id -First 3 | ConvertTo-Json")]
    [InlineData("Get-Process -Id 4 | Select-Object Name, Id | ConvertTo-Xml -As String -Depth 2")]
    [InlineData("Get-Process | ConvertTo-Xml -As String -Depth 1")]
    [InlineData("Get-Process | ConvertTo-Xml -Depth:1")]
    [InlineData("Get-Service | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-Process | Measure-Object | ConvertTo-Json")]
    public void 속성을_명시했거나_깊이_1_Xml_은_허용(string c) => Assert.True(Ps(c));

    // ConvertTo-Csv · ConvertTo-Html 은 1단계 속성을 ToString 으로만 바꿔 환경 변수 값이 나오지 않는다 (5.1 실측) — 속성 이름 검사만 적용
    [Theory]
    [InlineData("Get-Process | ConvertTo-Csv")]
    [InlineData("Get-Process | ConvertTo-Csv -NoTypeInformation")]
    [InlineData("Get-Process | ConvertTo-Html")]
    [InlineData("Get-Service | ConvertTo-Html -Fragment")]
    public void ConvertTo_Csv_Html_은_허용(string c) => Assert.True(Ps(c));

    [Theory]
    [InlineData("Get-Process | Select-Object StartInfo | ConvertTo-Csv")]
    [InlineData("Get-Process | Select-Object * | ConvertTo-Csv")]
    [InlineData("Get-Process | ConvertTo-Csv | Out-File C:\\x")]
    [InlineData("Get-Process | Export-Csv C:\\x.csv")]
    [InlineData("Get-Process | Export-Clixml C:\\x.xml")]
    [InlineData("Get-Process | ConvertTo-Html -Path x")]
    public void ConvertTo_Csv_Html_도_속성_이름과_출력_규칙은_그대로(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 3. %{ } · ?{ } 붙여 쓰기

    [Theory]
    [InlineData("Get-Process | %{ $_.Name }")]
    [InlineData("Get-Process|%{$_.Name}")]
    [InlineData("gps | %{ $_.Name }")]
    [InlineData("Get-Service | ?{ $_.Status -eq 'Running' }")]
    [InlineData("Get-Service|?{$_.Status -eq 'Running'}")]
    [InlineData("Get-Service|?{$_.Status -eq 'Running'}|%{$_.Name}")]
    [InlineData("Get-Process | ?{ $_.CPU -gt 100 } | %{ $_.Name }")]
    public void 별칭에_붙인_블록은_공백_있는_블록과_같이_허용(string c) => Assert.True(Ps(c));

    [Theory]
    [InlineData("Get-Process | %{ $_.Kill() }")]
    [InlineData("Get-Process | %{ $_.StartInfo }")]
    [InlineData("Get-Process | %{ $_.StartInfo.EnvironmentVariables }")]
    [InlineData("Get-Process|%{$_.Kill()}")]
    [InlineData("Get-Process | %{ $_.Name; calc }")]
    [InlineData("Get-Process | %{ & calc }")]
    [InlineData("Get-Process | %{ $x = 1 }")]
    [InlineData("Get-Process | %{ ($_.Name) }")]
    [InlineData("Get-Process | %{ $_.Name }x")]
    [InlineData("Get-Process | ?{ $_.StartInfo.UserName -eq 'x' }")]
    [InlineData("Get-Process | ?{ $_.Name -eq 'a' } | %{ $_.StartInfo }")]
    [InlineData("Get-Process | ?{}")]
    [InlineData("Get-Process | %{}")]
    [InlineData("Get-Process | %{ $_.Name } %{ $_.Id }")]
    [InlineData("Get-Process | Select-Object Name %{ $_.Name }")]
    [InlineData("Get-Process | ForEach-Object{ $_.Name }")]
    [InlineData("Get-Process | Where-Object{ $_.Name -eq 'a' }")]
    [InlineData("Get-Process | Where-Object?{ $_.Name }")]
    [InlineData("Get-Process |a%{ $_.Name }")]
    [InlineData("Get-Process %{ $_.Name }")]
    [InlineData("Write-Output %{ $_.Name }")]
    [InlineData("%{ $_.Name }")]
    public void 붙인_블록도_블록_안_규칙과_위치_규칙은_그대로(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 4. 로그 폴더 Select-String 은 계속 거부

    [Theory]
    [InlineData("Get-ChildItem C:\\inetpub\\logs -Recurse | Select-String 500")]
    [InlineData("Get-ChildItem C:\\inetpub\\logs\\LogFiles -Recurse -Filter *.log | Select-String 500")]
    public void 로그_폴더_파일_객체_Select_String_은_거부(string c) => Assert.False(Ps(c));
}
