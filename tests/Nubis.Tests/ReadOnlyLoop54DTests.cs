using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프28 roD28: 비밀이 적힐 수 있는 설정 파일(저장소 주소 · 웹 서버 설정 …)은 읽기 허용 위치가 아니고,
/// PowerShell 에서 명령 · 모듈 · IIS 사이트 객체는 속성 이름을 명시한 조회만 자동 승인한다 (e-02 · e-03 · e-07 · e-09)
/// </summary>
public class ReadOnlyLoop54DTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, new[] { "10.0.0.5", "db.example.com" });
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);

    // ---------------------------------------------------------------- e-02 · e-07 비밀이 적힐 수 있는 설정 파일

    [Theory]
    [InlineData("/etc/apt/sources.list")]            // deb https://사용자:토큰@…
    [InlineData("/etc/nginx/nginx.conf")]            // proxy_set_header Authorization …
    [InlineData("/etc/nginx/conf.d/api.conf")]
    [InlineData("/etc/nginx/conf.d/*.conf")]
    [InlineData("/etc/nginx/sites-enabled/default")]
    [InlineData("/etc/nginx/sites-available/default")]
    [InlineData("/etc/httpd/conf/httpd.conf")]       // AuthLDAPBindPassword · SetEnv
    [InlineData("/etc/sysctl.conf")]                 // stable_secret · tcp_fastopen_key
    [InlineData("/etc/logrotate.d/app")]             // postrotate 스크립트
    [InlineData("/etc/ssh/ssh_config")]              // ProxyCommand · SetEnv
    public void 비밀이_적힐_수_있는_설정_파일은_승인_창(string path)
    {
        Assert.False(Sh("cat " + path), path);
        Assert.False(Sh("grep -v '^#' " + path), path);
        Assert.False(Sh("sudo head -n 20 " + path), path);
        Assert.False(ReadOnlyCommands.ReadAllowedLinux(path, null), path);   // sftp_read 도 같은 목록
    }

    /// <summary>같은 종류인데 원래 목록에 없던 것 — 앞으로도 넣지 않는다</summary>
    [Theory]
    [InlineData("/etc/apt/sources.list.d/app.list")]
    [InlineData("/etc/apt/sources.list.d/app.sources")]
    [InlineData("/etc/apt/apt.conf.d/95proxy")]
    [InlineData("/etc/apt/auth.conf")]
    [InlineData("/etc/apt/auth.conf.d/app.conf")]
    [InlineData("/etc/yum.conf")]
    [InlineData("/etc/dnf/dnf.conf")]
    [InlineData("/etc/yum.repos.d/app.repo")]
    [InlineData("/etc/zypp/repos.d/app.repo")]
    [InlineData("/etc/pip.conf")]
    [InlineData("/etc/npmrc")]
    [InlineData("/etc/environment")]
    [InlineData("/etc/default/app")]
    [InlineData("/etc/sysconfig/app")]
    [InlineData("/etc/crontab")]
    [InlineData("/etc/cron.d/app")]
    [InlineData("/etc/fstab")]
    [InlineData("/etc/exports")]
    [InlineData("/etc/wgetrc")]
    [InlineData("/etc/curlrc")]
    [InlineData("/etc/sysctl.d/99-app.conf")]
    [InlineData("/etc/apache2/apache2.conf")]
    [InlineData("/etc/profile")]
    public void 목록에_없던_설정_파일도_계속_승인_창(string path)
    {
        Assert.False(Sh("cat " + path), path);
        Assert.False(ReadOnlyCommands.ReadAllowedLinux(path, null), path);
    }

    [Theory]
    [InlineData("cat /etc/os-release")]
    [InlineData("cat /etc/*release")]
    [InlineData("cat /etc/redhat-release")]
    [InlineData("cat /etc/debian_version")]
    [InlineData("cat /etc/hostname")]
    [InlineData("cat /etc/hosts")]
    [InlineData("cat /etc/resolv.conf")]
    [InlineData("cat /etc/nsswitch.conf")]
    [InlineData("cat /etc/timezone")]
    [InlineData("cut -d: -f1 /etc/passwd")]
    [InlineData("cat /etc/group")]
    [InlineData("cat /etc/services")]
    [InlineData("cat /etc/motd")]
    [InlineData("cat /etc/selinux/config")]
    [InlineData("cat /etc/security/limits.conf")]
    [InlineData("grep -v '^#' /etc/ssh/sshd_config")]
    [InlineData("cat /etc/ssl/certs/ca-certificates.crt")]
    [InlineData("tail -n 50 /var/log/nginx/error.log")]
    [InlineData("cat /proc/sys/vm/swappiness")]
    // 막힌 파일을 대신하는 조회: 이름 · 크기만 보거나 도구가 비밀을 빼고 보여 준다
    [InlineData("ls -la /etc/nginx/conf.d")]
    [InlineData("stat /etc/apt/sources.list")]
    [InlineData("apt-cache policy")]
    [InlineData("sysctl vm.swappiness")]
    public void 비밀이_없는_파일과_대신_쓰는_조회는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-03 Get-Command · Get-Module

    /// <summary>스크립트 · 함수 · 모듈의 본문(ScriptContents · Definition)은 * 를 적지 않아도 나온다</summary>
    [Theory]
    [InlineData("Get-Command -CommandType ExternalScript | ConvertTo-Csv")]
    [InlineData("Get-Command -CommandType ExternalScript | ConvertTo-Csv -NoTypeInformation")]
    [InlineData("Get-Command deploy | ConvertTo-Html")]
    [InlineData("Get-Command deploy | ConvertTo-Html -Fragment")]
    [InlineData("Get-Command deploy | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-Command deploy | Format-List")]
    [InlineData("gcm deploy | fl")]
    [InlineData("Get-Command deploy | Format-List -Force")]
    [InlineData("Get-Command deploy | Format-List -GroupBy Name")]
    [InlineData("Get-Command deploy | Format-List -GroupBy:Name")]
    [InlineData("Get-Command deploy | Format-List -GroupBy: Name")]
    [InlineData("Get-Command deploy | Format-List -GroupBy Name, Version")]
    [InlineData("Get-Command deploy | Format-List -Expand Both")]
    [InlineData("Get-Command deploy | Sort-Object Name | Format-List")]
    [InlineData("Get-Command deploy | Where-Object { $_.Name -like 'd' } | ConvertTo-Csv")]
    [InlineData("Get-Command deploy | Select-Object -First 1 | Format-List")]
    [InlineData("Get-Command deploy | Select-Object -First 1 | ConvertTo-Csv")]
    [InlineData("Get-Command deploy | Format-List | Out-String")]
    [InlineData("Get-Command deploy | Group-Object Name | ForEach-Object { $_.Group } | Format-List")]
    [InlineData("Get-Command deploy | Select-Object -ExcludeProperty Name")]          // PowerShell 7: 나머지 속성을 모두 고른다
    [InlineData("Get-Command deploy -ShowCommandInfo")]                               // 결과에 Definition 이 들어 있다
    [InlineData("Get-Command deploy -Show")]
    [InlineData("Get-Command deploy | Select-Object Name, Module | ConvertTo-Json")]  // 모듈 본문까지 안쪽으로 직렬화
    [InlineData("Get-Command deploy | Select-Object ResolvedCommand | ConvertTo-Json")]
    [InlineData("Get-Command deploy | Group-Object Name | Select-Object Group | ConvertTo-Json")]
    [InlineData("Get-Command deploy | Select-Object Name, NoSuchProperty")]           // 모르는 속성은 승인 창
    [InlineData("Get-Module app | ConvertTo-Csv")]
    [InlineData("Get-Module | ConvertTo-Html")]
    [InlineData("Get-Module app | Select-Object ExportedCommands | ConvertTo-Json")]
    [InlineData("Get-Module app | ForEach-Object { $_.ExportedCommands.Values } | Format-List")]
    [InlineData("Get-ChildItem Alias: | ForEach-Object { $_.ResolvedCommand } | Format-List")]
    [InlineData("Get-ChildItem Alias:")]
    public void 명령과_모듈_객체를_통째로_펼치면_승인_창(string cmd) => Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-Command git")]
    [InlineData("Get-Command -CommandType ExternalScript")]
    [InlineData("Get-Command Get-Process -Syntax")]
    [InlineData("Get-Command git | Format-Table")]
    [InlineData("Get-Command git | Format-Table -AutoSize")]
    [InlineData("Get-Command git | Format-Table Name, Version, Source -AutoSize")]
    [InlineData("Get-Command git | Format-List Name, Source, Path")]
    [InlineData("Get-Command git | Format-List -Property Name, Version")]
    [InlineData("Get-Command git | Select-Object -ExpandProperty Source")]
    [InlineData("Get-Command git | ForEach-Object { $_.Path }")]
    [InlineData("Get-Command git | Select-Object Name, Source, Version | ConvertTo-Json")]
    [InlineData("Get-Command git | Select-Object Name, Source | ConvertTo-Csv -NoTypeInformation")]
    [InlineData("Get-Command git | Select-Object Name, Source | Format-List")]
    [InlineData("Get-Command -Module Storage | Where-Object CommandType -eq Function")]
    [InlineData("Get-Command -Module Storage | Where-Object { $_.Name -like 'Get*' } | Select-Object -First 5")]
    [InlineData("Get-Command -Module Storage | Group-Object CommandType | Select-Object Name, Count")]
    [InlineData("Get-Command -Module Storage | Measure-Object")]
    [InlineData("Get-Command -Module Storage | Measure-Object | Format-List")]
    [InlineData("Get-Command git | Out-String")]
    [InlineData("Get-Module")]
    [InlineData("Get-Module | Format-List")]                                          // 정해진 보기(이름 · 경로 · 내보낸 명령)만 나온다
    [InlineData("Get-Module -ListAvailable | Sort-Object Name | Format-Table Name, Version")]
    [InlineData("Get-Module -ListAvailable | Select-Object Name, Version, ModuleBase")]
    [InlineData("Get-Module Storage | Select-Object -ExpandProperty ExportedCommands")]
    public void 명령과_모듈의_보통_조회는_그대로_자동(string cmd) => Assert.True(Ps(cmd), cmd);

    // ---------------------------------------------------------------- e-09 IIS

    [Theory]
    [InlineData("Get-Website | ConvertTo-Csv")]
    [InlineData("Get-Website | ConvertTo-Html")]
    [InlineData("Get-Website | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-Website | Format-List")]
    [InlineData("Get-Website | ForEach-Object { $_.Collection }")]
    [InlineData("Get-Website | ForEach-Object { $_.Collection.Collection }")]
    [InlineData("Get-Website | Select-Object -ExpandProperty Collection")]
    [InlineData("Get-Website | Select-Object Name, Attributes")]
    [InlineData("Get-Website | Select-Object Name, ChildElements")]
    [InlineData("Get-Website | Select-Object userName")]
    [InlineData("Get-Website | Get-Member")]                                          // 속성 값까지 "string password=…" 로 보여 준다
    [InlineData("Get-Website | Select-Object -ExcludeProperty Name")]
    [InlineData("Get-IISSite | Format-List")]
    [InlineData("Get-IISSite | ConvertTo-Csv")]
    [InlineData("Get-IISSite | ForEach-Object { $_.Applications }")]
    [InlineData("Get-IISSite | Select-Object -ExpandProperty Applications")]
    [InlineData("Get-IISSite | Select-Object RawAttributes")]
    [InlineData("Get-WebApplication")]
    [InlineData("Get-WebConfiguration /system.applicationHost/sites")]
    public void IIS_객체는_속성을_명시하지_않으면_승인_창(string cmd) => Assert.False(Ps(cmd), cmd);

    [Theory]
    [InlineData("Get-Website")]
    [InlineData("Get-IISSite")]
    [InlineData("Get-WebBinding")]
    [InlineData("Get-Website | Format-Table -AutoSize")]
    [InlineData("Get-Website | Format-Table Name, State, PhysicalPath")]
    [InlineData("Get-Website | Format-List Name, Id, State, PhysicalPath, ApplicationPool")]
    [InlineData("Get-Website | Select-Object Name, State, PhysicalPath | ConvertTo-Csv")]
    [InlineData("Get-Website | Select-Object Name, State, PhysicalPath | ConvertTo-Json")]
    [InlineData("Get-Website | Select-Object -First 5")]
    [InlineData("Get-Website | Where-Object { $_.State -eq 'Started' }")]
    [InlineData("Get-Website | Where-Object State -eq Stopped")]
    [InlineData("Get-Website | ForEach-Object { $_.bindings.Collection }")]
    [InlineData("Get-IISSite | ForEach-Object { $_.Bindings }")]
    [InlineData("Get-Website | Group-Object State | Select-Object Name, Count")]
    [InlineData("Get-Website | Measure-Object")]
    public void IIS_의_보통_조회는_그대로_자동(string cmd) => Assert.True(Ps(cmd), cmd);

    // ---------------------------------------------------------------- 같은 뿌리 점검

    [Theory]
    [InlineData("Get-Alias")]
    [InlineData("Get-Variable | Format-List")]
    [InlineData("Get-ChildItem Env:")]
    [InlineData("Get-ChildItem Function:")]
    [InlineData("Get-Process | Select-Object *")]
    [InlineData("Get-Process | ConvertTo-Json")]
    [InlineData("Get-CimInstance Win32_Environment | Format-List")]
    public void 환경_변수와_변수를_펼치는_조회는_계속_승인_창(string cmd) => Assert.False(Ps(cmd), cmd);

    /// <summary>글자로만 바꾸거나 정해진 보기만 내는 것을 실제로 실행해 확인한 조회 (Get-Process 의 StartInfo 는 형식 이름만 나온다)</summary>
    [Theory]
    [InlineData("Get-Process | Format-List")]
    [InlineData("Get-Process | ConvertTo-Csv")]
    [InlineData("Get-Service | Format-List *")]
    [InlineData("Get-Service | ConvertTo-Csv")]
    [InlineData("Get-Item C:\\x | Format-List")]
    [InlineData("Get-CimInstance Win32_OperatingSystem | Format-List *")]
    [InlineData("Get-WmiObject Win32_LogicalDisk | ConvertTo-Csv")]
    [InlineData("Get-NetIPAddress | ConvertTo-Csv")]
    public void 비밀이_나오지_않는_전체_조회는_그대로_자동(string cmd) => Assert.True(Ps(cmd), cmd);
}
