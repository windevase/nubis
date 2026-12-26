using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 읽기 전용 자동 승인 2차 — 독립 검증이 실측한 우회 (보이지 않는 글자 · 매개변수 이름 문법 · 원격 이름 포함 검사 · WMI 클래스 ·
/// 끝나지 않는 기본 명령 · Select-String 경로 우회 · 기본 명령 옵션 뒤 값 붙이기)와 안전해서 풀어 준 것.
/// 판정 함수만 부르며 실제 명령을 실행하지 않는다. 보이지 않는 글자는 \u 이스케이프로 적는다.
/// </summary>
public class Audit8PsGrammar2Tests
{
    // 이름 조회 대상은 등록된 호스트 주소만 자동 승인된다 → 여기 쓰는 이름을 등록된 것으로 넘겨, 옵션·횟수 규칙만 본다 (임의 이름 거부는 ReadOnlyLoop1Tests)
    private static readonly string[] Known = { "host", "x", "y", "a", "b", "example.com" };
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell, Known);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd, Known);
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, Known);

    // ---------------------------------------------------------------- 1. 보이지 않는 글자 (셸 종류와 무관하게 비ASCII 거부)

    [Theory]
    [InlineData("ipconfig /re\u00ADlease")]
    [InlineData("ipconfig /re\u200Blease")]
    [InlineData("ipconfig /re\u200Clease")]
    [InlineData("ipconfig /re\u200Dlease")]
    [InlineData("ipconfig /re\uFEFFlease")]
    [InlineData("ipconfig /re\u034Flease")]
    [InlineData("ipconfig /re\u2060lease")]
    [InlineData("ipconfig /re\u180Elease")]
    [InlineData("Get-Process -C\u00ADomputerName x")]
    [InlineData("Get-Process -C\u200Domputer\u200CName x")]
    [InlineData("Get-Content x -W\u00ADait")]
    [InlineData("Get-Content x -W\u2060ait")]
    [InlineData("Get-WindowsFeature -LogPa\u00ADth C:\\x")]
    [InlineData("Get-WindowsFeature -LogPa\uFEFFth C:\\x")]
    [InlineData("Get-Service\u00AD")]
    [InlineData("hostname\u034F")]
    public void 보이지_않는_글자가_든_명령은_모든_셸에서_거부(string c)
    {
        Assert.False(Ps(c));
        Assert.False(Cmd(c));
        Assert.False(Sh(c));
        Assert.False(ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell, out var reason));
        Assert.Contains("ASCII", reason);
    }

    [Theory]
    [InlineData("grep 한글 /var/log/messages")]
    [InlineData("Get-Content C:\\로그\\a.log")]
    [InlineData("findstr 에러 C:\\a.log")]
    public void 한글_같은_비ASCII_는_승인_창으로(string c)
    {
        Assert.False(Ps(c));
        Assert.False(Cmd(c));
        Assert.False(Sh(c));
    }

    [Fact]
    public void ASCII_명령은_그대로_통과()
    {
        Assert.True(Sh("grep error /var/log/messages"));
        Assert.True(Cmd("ipconfig /all"));
        Assert.True(Ps("Get-Process"));
        Assert.True(Sh("echo 'a\tb'"));   // 탭은 허용
    }

    // ---------------------------------------------------------------- 2. PowerShell 매개변수 이름 문법 · 원격 이름 포함 검사

    [Theory]
    [InlineData("Get-Content x -Wait.\\x.log")]
    [InlineData("Get-Content x -Wait.x")]
    [InlineData("Get-Content x -a.b")]
    [InlineData("Get-Content x -Wait=1")]
    [InlineData("Get-Process -Name x -Foo-Bar")]
    [InlineData("Get-Process -__Server x")]
    [InlineData("Get-Process -_x")]
    [InlineData("Get-Content x -Wait:true")]
    [InlineData("Get-Content x -W:true")]
    [InlineData("Get-Content x -Continuous:1")]
    [InlineData("Get-Process -PSComputerName x")]
    [InlineData("Get-Process -PSC x")]
    [InlineData("Get-Process -PSCredential x")]
    [InlineData("Get-Process -pscomputername:x")]
    [InlineData("Resolve-DnsName example.com -DotServer 1.2.3.4")]
    [InlineData("Resolve-DnsName example.com -DohServer https://x/dns")]
    [InlineData("Resolve-DnsName example.com -Dot 1.2.3.4")]
    [InlineData("Resolve-DnsName example.com -Doh x")]
    [InlineData("Resolve-DnsName example.com -Server 1.2.3.4")]
    [InlineData("Get-Service -ComputerName x")]
    [InlineData("Get-Service -Comp x")]
    [InlineData("Get-Service -CN x")]
    [InlineData("Get-NetTCPConnection -CimSession x")]
    [InlineData("Get-NetFirewallRule -PolicyStore x")]
    [InlineData("Get-HotFix -ComputerName x")]
    [InlineData("Get-HotFix -IPAddress 1.2.3.4")]
    [InlineData("Get-ChildItem C:\\ -Destination:C:\\x")]
    [InlineData("Get-ChildItem -r.x")]
    public void 매개변수_이름_문법과_원격_이름_포함_검사(string c) => Assert.False(Ps(c));

    // ---------------------------------------------------------------- 3. WMI 클래스 (Win32_Product · Win32_PingStatus)

    [Theory]
    [InlineData("Get-CimInstance Win32_Product")]
    [InlineData("Get-CimInstance win32_product")]
    [InlineData("Get-CimInstance -ClassName Win32_Product")]
    [InlineData("Get-CimInstance -Class WIN32_PRODUCT")]
    [InlineData("Get-WmiObject Win32_Product")]
    [InlineData("Get-WmiObject -Class win32_product")]
    [InlineData("gwmi Win32_Product")]
    [InlineData("gcim -ClassName Win32_Product")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Product'")]
    [InlineData("Get-WmiObject -Query \"SELECT Name FROM win32_product WHERE Name LIKE 'a%'\"")]
    [InlineData("Get-CimInstance -ClassName Win32_Product -Filter \"Name='x'\"")]
    [InlineData("Get-WmiObject Win32_Service -Filter \"Name='Win32_Product'\"")]
    [InlineData("Get-CimInstance Win32_PingStatus")]
    [InlineData("Get-CimInstance -Query 'select * from win32_pingstatus where Address=\"x\"'")]
    public void WMI_부작용_클래스_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("Get-CimInstance Win32_Pro*")]
    [InlineData("Get-WmiObject -Class Win32_Pr?duct")]
    [InlineData("gwmi Win32_P*")]
    [InlineData("gcim -ClassName *Product")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_Service where Name like \"a*\"'")]
    public void WMI_클래스_와일드카드_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("Get-CimInstance Win32_OperatingSystem -Property *")]
    [InlineData("Get-CimInstance -Query 'select * from Win32_OperatingSystem'")]
    [InlineData("Get-WmiObject -Query \"SELECT * FROM Win32_Service WHERE State='Running'\"")]
    public void WMI_정상_조회의_별표는_허용(string c) => Assert.True(Ps(c));

    [Theory]
    [InlineData("wmic os get caption")]
    [InlineData("wmic product get name")]
    [InlineData("wmic process list brief")]
    [InlineData("wmic os get caption /format:list")]
    public void wmic_은_허용_목록에서_제거(string c)
    {
        Assert.False(Cmd(c));
        Assert.False(Ps(c));
        Assert.False(Ps(c + " | findstr x"));
    }

    // ---------------------------------------------------------------- 4. 끝나지 않거나 오래 걸리는 기본 명령

    [Theory]
    [InlineData("ping -t 8.8.8.8")]
    [InlineData("ping /t 8.8.8.8")]
    [InlineData("ping 8.8.8.8 -t")]
    [InlineData("ping -T 8.8.8.8")]
    [InlineData("ping -n 11 8.8.8.8")]
    [InlineData("ping -n 100000 8.8.8.8")]
    [InlineData("ping -n 4294967295 8.8.8.8")]
    [InlineData("ping -n 8.8.8.8")]
    [InlineData("ping -n x 8.8.8.8")]
    [InlineData("ping -l 1501 8.8.8.8")]
    [InlineData("ping -l 65500 8.8.8.8")]
    [InlineData("ping -w 5001 8.8.8.8")]
    [InlineData("ping -w 999999 8.8.8.8")]
    [InlineData("ping -n 3 -t 8.8.8.8")]
    [InlineData("ping -j 1.2.3.4 8.8.8.8")]
    [InlineData("ping -S 1.2.3.4 8.8.8.8")]
    [InlineData("ping -n 3")]
    [InlineData("ping")]
    [InlineData("ping 8.8.8.8 1.1.1.1")]
    [InlineData("pathping 8.8.8.8")]
    [InlineData("pathping -n 8.8.8.8")]
    [InlineData("tracert -h 31 example.com")]
    [InlineData("tracert -h 255 example.com")]
    [InlineData("tracert -h x example.com")]
    [InlineData("tracert -w 5001 example.com")]
    [InlineData("tracert -w 60000 example.com")]
    [InlineData("tracert -j 1.2.3.4 example.com")]
    [InlineData("tracert")]
    [InlineData("nslookup")]
    [InlineData("nslookup -type=mx")]
    [InlineData("nslookup example.com 8.8.8.8")]
    [InlineData("nslookup example.com evil.example")]
    [InlineData("nslookup -type=mx example.com 8.8.8.8")]
    [InlineData("nslookup -")]
    [InlineData("nslookup - 8.8.8.8")]
    [InlineData("nslookup -type=mx.x example.com")]
    [InlineData("nslookup -type=ab/cd example.com")]
    [InlineData("netstat 5")]
    [InlineData("netstat -ano 5")]
    [InlineData("netstat -ano 1")]
    [InlineData("netstat -an 10 | findstr 80")]
    [InlineData("Get-Counter -MaxSamples 61")]
    [InlineData("Get-Counter -MaxSamples 100000")]
    [InlineData("Get-Counter -Max 61")]
    [InlineData("Get-Counter -MaxSamples:61")]
    [InlineData("Get-Counter -MaxSamples x")]
    [InlineData("Get-Counter -MaxSamples")]
    [InlineData("Get-Counter -SampleInterval 11")]
    [InlineData("Get-Counter -SampleInterval 3600 -MaxSamples 2")]
    [InlineData("Get-Counter -Samp 11")]
    [InlineData("Get-Counter -MaxSamples 5 -SampleInterval 11")]
    [InlineData("Get-Counter -ComputerName x")]
    [InlineData("Get-Counter -Continuous")]
    public void 끝나지_않거나_오래_걸리는_기본_명령_거부_PowerShell(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("ping -t 8.8.8.8")]
    [InlineData("ping /t 8.8.8.8")]
    [InlineData("ping -n 11 8.8.8.8")]
    [InlineData("ping -l 1501 8.8.8.8")]
    [InlineData("ping -w 5001 8.8.8.8")]
    [InlineData("pathping 8.8.8.8")]
    [InlineData("tracert -h 31 example.com")]
    [InlineData("tracert -w 5001 example.com")]
    [InlineData("nslookup")]
    [InlineData("nslookup example.com 8.8.8.8")]
    [InlineData("netstat 5")]
    [InlineData("netstat -ano 5")]
    public void 끝나지_않거나_오래_걸리는_기본_명령_거부_cmd(string c) => Assert.False(Cmd(c));

    // ---------------------------------------------------------------- 5. Select-String 경로 우회 · 기본 명령 옵션 뒤 값 · klist · net view · query termserver

    [Theory]
    [InlineData("Get-Process | Select-String -Path:C:\\x\\a.log")]
    [InlineData("Get-Process | Select-String -Pattern foo -Path:C:\\x\\a.log")]
    [InlineData("Get-Process | Select-String foo -LiteralPath:C:\\x\\a.log")]
    [InlineData("Get-Process | Select-String -Pattern foo , -Path:C:\\x\\a.log")]
    [InlineData("Get-Process | Select-String -Pattern foo,-Path:C:\\x")]
    [InlineData("Get-Process | Select-String foo , -Path:C:\\x")]
    [InlineData("Get-Process | Select-String -Pattern foo -Path C:\\x")]
    [InlineData("Get-Process | Select-String -Pattern:foo bar")]
    [InlineData("Get-Process | Select-String -Context:1,2 -Path:C:\\x")]
    [InlineData("Get-Process | Select-String -Pat:foo -Path:C:\\x")]
    [InlineData("Get-Process -Name a , -Wait")]
    [InlineData("Get-ChildItem C:\\a , -Path:C:\\b")]
    public void Select_String_과_쉼표_목록의_매개변수_우회_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("tasklist -s.host")]
    [InlineData("tasklist /s.host")]
    [InlineData("tasklist /s.evil.example")]
    [InlineData("tasklist /S.1.2.3.4")]
    [InlineData("tasklist -v.x")]
    [InlineData("route print -4.x")]
    [InlineData("arp -a.x")]
    [InlineData("systeminfo /s.host")]
    [InlineData("getmac /s.host")]
    [InlineData("klist get krbtgt")]
    [InlineData("klist get host/server.example")]
    [InlineData("klist purge")]
    [InlineData("klist add_bind x")]
    [InlineData("klist tickets x")]
    [InlineData("klist tgt purge")]
    [InlineData("klist -li 0x3e7")]
    [InlineData("net view")]
    [InlineData("net view x")]
    [InlineData("net VIEW")]
    [InlineData("query termserver")]
    [InlineData("query TERMSERVER")]
    public void 기본_명령_옵션_뒤_값_klist_net_view_query_termserver_거부(string c)
    {
        Assert.False(Cmd(c));
        Assert.False(Ps(c));
    }

    // ---------------------------------------------------------------- 6. 완화한 것 (안전한 것만) · 정상 사례

    [Theory]
    [InlineData("Get-WinEvent -LogName Security -FilterXPath '*[System[EventID=4624]]' -MaxEvents 5")]
    [InlineData("Get-WinEvent -LogName Application -FilterXPath '*[System[Level=2]]'")]
    [InlineData("Get-NetIPAddress -IPAddress 10.0.0.1")]
    [InlineData("Get-NetIPAddress -IPAddress 10.0.0.1 | Format-List")]
    [InlineData("Get-NetNeighbor -IPAddress 10.0.0.1")]
    [InlineData("Get-NetRoute -IPAddress 10.0.0.1")]
    [InlineData("Get-Process -FileVersionInfo")]
    [InlineData("Get-Process -Name svchost -FileVersionInfo")]
    [InlineData("Get-Process | Out-String -Stream")]
    [InlineData("Get-Process | Out-String -Stream -Width 120")]
    [InlineData("netstat -ano | findstr /C:\"ESTABLISHED\"")]
    [InlineData("netstat -ano | findstr /C:'LISTENING'")]
    [InlineData("netstat -ano | findstr /C:'TIME WAIT'")]
    [InlineData("netstat -ano | findstr /c:\"TIME WAIT\"")]
    [InlineData("tasklist | findstr /C:\"svchost\"")]
    [InlineData("nslookup -type=mx example.com")]
    [InlineData("nslookup -q=a example.com")]
    [InlineData("nslookup -timeout=5 -type=txt example.com")]
    [InlineData("nslookup example.com")]
    [InlineData("ping 8.8.8.8")]
    [InlineData("ping -n 4 8.8.8.8")]
    [InlineData("ping -n 10 -w 5000 -l 1500 example.com")]
    [InlineData("ping -a -4 -n 2 example.com")]
    [InlineData("tracert example.com")]
    [InlineData("tracert -d -h 30 -w 5000 example.com")]
    [InlineData("klist")]
    [InlineData("klist tickets")]
    [InlineData("klist tgt")]
    [InlineData("klist sessions")]
    [InlineData("netstat -ano")]
    [InlineData("netstat -an | findstr LISTENING")]
    [InlineData("Get-Counter '\\Processor(_Total)\\% Processor Time' -MaxSamples 60 -SampleInterval 10")]
    [InlineData("Get-Counter -ListSet Processor")]
    [InlineData("Get-Process | Select-String -Pattern error")]
    [InlineData("Get-Process | Select-String -Pattern:error")]
    [InlineData("Get-Process | Select-String error -CaseSensitive")]
    [InlineData("Get-Process | Select-String -Pattern 'a,b' -Context 2,3")]
    [InlineData("Get-Process | Select-Object -First 5")]
    [InlineData("Get-CimInstance Win32_OperatingSystem")]
    [InlineData("Get-CimInstance -ClassName Win32_Service -Filter \"State='Running'\"")]
    public void 완화한_것과_정상_사례는_자동_승인_PowerShell(string c) => Assert.True(Ps(c), c);

    [Theory]
    [InlineData("nslookup example.com")]
    [InlineData("ping -n 4 8.8.8.8")]
    [InlineData("tracert -h 30 example.com")]
    [InlineData("klist tgt")]
    [InlineData("netstat -ano | findstr /C:\"ESTABLISHED\"")]
    [InlineData("findstr /C:\"TIME WAIT\" C:\\x\\a.log")]
    public void 완화한_것과_정상_사례는_자동_승인_cmd(string c) => Assert.True(Cmd(c), c);

    // findstr /C: 완화가 다른 우회를 열지 않는다
    [Theory]
    [InlineData("netstat -ano | findstr /C:\"a$b\"")]
    [InlineData("netstat -ano | findstr /C:'a$b'")]
    [InlineData("netstat -ano | findstr /C:'a`b'")]
    [InlineData("netstat -ano | findstr /C:\"a\"b")]
    [InlineData("netstat -ano | findstr /C:\"a\"/c:\"b\"")]
    [InlineData("Get-Process | Select-String /C:\"a\"")]
    [InlineData("Get-ChildItem /C:\"a\"")]
    [InlineData("netstat -ano | findstr /X:\"a\"")]
    [InlineData("netstat -ano | findstr /C:\"\"")]
    [InlineData("netstat -ano | findstr /C:'x' | findstr /C:\"y\"z")]
    [InlineData("netstat -ano | findstr /C:\"a\\\" b\"")]
    public void findstr_C_완화가_다른_우회를_열지_않는다(string c) => Assert.False(Ps(c), c);
}
