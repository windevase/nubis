using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// Audit 18 — ReadOnlyCommands 보안 수정 회귀 테스트:
/// IsReadOnlyForTerminal, uniq 옵션-뒤-피연산자 우회, xzcat/zcat 플래그 허용 목록,
/// kubectl describe 옵션 fail-closed, PowerShell 1단계 속성 노출 · ps 환경 변수 덤프,
/// grep -d/--directories 접두어 우회, cksum · dir /p 대기 방지.
/// </summary>
public class Audit18ClaudeReadOnlyTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);

    private static bool ShTerm(string c) => ReadOnlyCommands.IsReadOnlyForTerminal(c, CommandShell.Sh);
    private static bool PsTerm(string c) => ReadOnlyCommands.IsReadOnlyForTerminal(c, CommandShell.PowerShell);
    private static bool CmdTerm(string c) => ReadOnlyCommands.IsReadOnlyForTerminal(c, CommandShell.Cmd);

    // ---------------------------------------------------------------- 1. IsReadOnlyForTerminal

    [Theory]
    [InlineData("grep \"cd\" /var/log/syslog")]
    [InlineData("ls -la /var/log")]
    [InlineData("tail -n 10 /var/log/syslog")]
    [InlineData("echo \"pushd popd\"")]
    public void Terminal_Sh_비이동_명령은_허용(string c) => Assert.True(ShTerm(c));

    [Theory]
    [InlineData("cd /dev")]
    [InlineData("cd /var/log && tail -n 10 syslog")]
    [InlineData("pushd /var/log")]
    [InlineData("popd")]
    [InlineData("sudo cd /tmp")]
    [InlineData("/usr/bin/cd /tmp")]
    public void Terminal_Sh_폴더_이동_명령은_거부(string c) => Assert.False(ShTerm(c));

    [Fact]
    public void Terminal_Sh_cd_체인_명령은_일반_IsReadOnly_에서는_허용()
    {
        Assert.True(Sh("cd /var/log && tail -n 10 syslog"));
        Assert.False(ShTerm("cd /var/log && tail -n 10 syslog"));
    }

    [Theory]
    [InlineData("dir C:\\logs")]
    [InlineData("echo cd")]
    [InlineData("type C:\\logs\\app.log")]
    public void Terminal_Cmd_비이동_명령은_허용(string c) => Assert.True(CmdTerm(c));

    [Theory]
    [InlineData("cd C:\\logs")]
    [InlineData("chdir C:\\logs")]
    [InlineData("pushd C:\\logs")]
    [InlineData("popd")]
    public void Terminal_Cmd_폴더_이동_명령은_거부(string c) => Assert.False(CmdTerm(c));

    [Theory]
    [InlineData("Get-ChildItem C:\\logs")]
    [InlineData("Write-Output cd")]
    [InlineData("Get-Process | Select-Object Name")]
    public void Terminal_PowerShell_비이동_명령은_허용(string c) => Assert.True(PsTerm(c));

    [Theory]
    [InlineData("cd C:\\logs")]
    [InlineData("chdir C:\\logs")]
    [InlineData("sl C:\\logs")]
    [InlineData("Set-Location C:\\logs")]
    [InlineData("pushd C:\\logs")]
    [InlineData("Push-Location C:\\logs")]
    [InlineData("popd")]
    [InlineData("Pop-Location")]
    public void Terminal_PowerShell_폴더_이동_명령은_거부(string c) => Assert.False(PsTerm(c));

    // ---------------------------------------------------------------- 2. FINDING-01: uniq

    [Theory]
    [InlineData("uniq /var/log/a.log -c")]
    [InlineData("uniq - -u")]
    [InlineData("uniq /var/log/a.log -f 1")]
    [InlineData("uniq -- /var/log/a.log")]
    [InlineData("uniq /var/log/a.log /tmp/out")]
    [InlineData("uniq -z /var/log/a.log /tmp/out")]
    [InlineData("uniq -s abc /var/log/a.log")]
    [InlineData("uniq --check-chars=xyz /var/log/a.log")]
    [InlineData("uniq --output=/tmp/out /var/log/a.log")]
    [InlineData("uniq --group=invalid /var/log/a.log")]
    [InlineData("uniq --all-repeated=bad /var/log/a.log")]
    [InlineData("uniq -x /var/log/a.log")]
    public void Uniq_옵션뒤피연산자_및_위험옵션은_거부(string c) => Assert.False(Sh(c));

    [Theory]
    [InlineData("uniq /var/log/a.log")]
    [InlineData("uniq -c /var/log/a.log")]
    [InlineData("uniq -ci /var/log/a.log")]
    [InlineData("uniq -cf 2 /var/log/a.log")]
    [InlineData("uniq -f2 /var/log/a.log")]
    [InlineData("uniq -D /var/log/a.log")]
    [InlineData("uniq --count --ignore-case /var/log/a.log")]
    [InlineData("uniq --all-repeated=separate /var/log/a.log")]
    [InlineData("uniq --group=prepend /var/log/a.log")]
    [InlineData("uniq --skip-fields 1 /var/log/a.log")]
    [InlineData("uniq --skip-chars=3 /var/log/a.log")]
    [InlineData("uniq --check-chars=10 /var/log/a.log")]
    [InlineData("cat /var/log/a.log | uniq -c")]
    public void Uniq_허용된_옵션과_단일_피연산자는_허용(string c) => Assert.True(Sh(c));

    // ---------------------------------------------------------------- 3. FINDING-02: xzcat/zcat/bzcat

    [Theory]
    [InlineData("xzcat -f --files /etc/shadow")]
    [InlineData("xzcat --files=/etc/shadow")]
    [InlineData("xzcat --files0=/etc/shadow")]
    [InlineData("zcat -rf /var/log")]
    [InlineData("zcat -r /var/log/a.log.gz")]
    [InlineData("zcat -S .gz /var/log/a.log.gz")]
    [InlineData("xzcat -T 2 /var/log/a.log.xz")]
    [InlineData("xzcat -F xz /var/log/a.log.xz")]
    [InlineData("xzcat --format=xz /var/log/a.log.xz")]
    [InlineData("bzcat --files /var/log/a.log.bz2")]
    [InlineData("bzcat -r /var/log")]
    public void 압축해제_cat_위험_플래그는_거부(string c) => Assert.False(Sh(c));

    [Theory]
    [InlineData("zcat /var/log/a.log.gz")]
    [InlineData("zcat -c /var/log/a.log.gz")]
    [InlineData("zcat -dq /var/log/a.log.gz")]
    [InlineData("zcat --stdout --decompress /var/log/a.log.gz")]
    [InlineData("xzcat -c /var/log/a.log.xz")]
    [InlineData("xzcat -k --verbose /var/log/a.log.xz")]
    [InlineData("bzcat -t /var/log/a.log.bz2")]
    [InlineData("zcat -- /var/log/-a.log.gz")]
    public void 압축해제_cat_안전_플래그는_허용(string c) => Assert.True(Sh(c));

    // ---------------------------------------------------------------- 4. FINDING-03: kubectl describe

    [Theory]
    [InlineData("kubectl describe nodes -Ao yaml")]
    [InlineData("kubectl describe nodes -ARz")]
    [InlineData("kubectl describe nodes --show-managed-fields")]
    [InlineData("kubectl describe nodes --show-events=maybe")]
    [InlineData("kubectl describe nodes --namespace")]
    [InlineData("kubectl describe nodes -n")]
    [InlineData("kubectl describe nodes -l")]
    [InlineData("kubectl describe nodes --unknown-opt foo")]
    [InlineData("kubectl describe pods nginx")]
    public void Kubectl_describe_알수없는_옵션_및_묶음플래그는_거부(string c) => Assert.False(Sh(c));

    [Theory]
    [InlineData("kubectl describe nodes")]
    [InlineData("kubectl describe node/node-1")]
    [InlineData("kubectl describe svc my-svc -n default")]
    [InlineData("kubectl describe svc my-svc -An default")]
    [InlineData("kubectl describe svc my-svc -l app=web")]
    [InlineData("kubectl describe svc my-svc -lapp=web")]
    [InlineData("kubectl describe svc my-svc --all-namespaces --show-events=false")]
    [InlineData("kubectl describe ingress -n prod -R")]
    public void Kubectl_describe_허용_옵션과_리소스는_허용(string c) => Assert.True(Sh(c));

    // ---------------------------------------------------------------- 5. FINDING-05: PowerShell depth-1 & ps env

    [Theory]
    [InlineData("Get-Command foo | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-Command foo | ConvertTo-Csv")]
    [InlineData("Get-Command foo | Format-List")]
    [InlineData("gcm foo | fl")]
    [InlineData("Get-Command foo | ConvertTo-Html")]
    [InlineData("Get-Command foo | ConvertTo-Html -As List")]
    [InlineData("Get-Website | Format-List")]
    [InlineData("Get-Website | ConvertTo-Csv")]
    [InlineData("Get-Module | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-Item C:\\logs\\a.log | Format-List")]
    [InlineData("Get-Item C:\\logs\\a.log | ConvertTo-Csv")]
    [InlineData("Get-Command foo | Format-List -Property *")]
    [InlineData("Get-Command foo | Format-List -ErrorAction SilentlyContinue")]
    [InlineData("Get-Command foo | Format-List -GroupBy Name")]
    [InlineData("Get-Command foo | ConvertTo-Html -PreContent a, b")]
    [InlineData("Get-Command foo | ConvertTo-Html -p Name")]
    public void PS_1단계_위험_원본_속성미지정_출력은_거부(string c) => Assert.False(Ps(c));

    [Theory]
    [InlineData("Get-Command Get-Process | Format-List Name, Source")]
    [InlineData("gcm Get-Process | fl Name, Source")]
    [InlineData("Get-Command Get-Process | Select-Object Name, Source | ConvertTo-Csv")]
    [InlineData("Get-Command Get-Process | Select-Object Name, Source | ConvertTo-Xml -Depth 1")]
    [InlineData("Get-Command Get-Process | ConvertTo-Html -Property Name, Source")]
    [InlineData("Get-Command Get-Process | ConvertTo-Html -Property Name -Fragment")]
    [InlineData("Get-Command Get-Process | ConvertTo-Html -Fra Name")]
    [InlineData("Get-Website | Format-List Name, State")]
    [InlineData("Get-Item C:\\logs\\a.log | Format-List Name, Length")]
    [InlineData("Get-Process | ConvertTo-Csv")]
    [InlineData("Get-Process | ConvertTo-Html")]
    [InlineData("Get-Process | ConvertTo-Xml -Depth 1")]
    public void PS_속성명시_및_비대상_원본은_허용(string c) => Assert.True(Ps(c));

    [Theory]
    [InlineData("ps -E")]
    [InlineData("ps -aE")]
    [InlineData("ps -eE")]
    [InlineData("ps auxE")]
    [InlineData("ps a uE")]
    [InlineData("ps -o pid,env:10")]
    [InlineData("ps -O env:10")]
    [InlineData("ps --format pid,env:10")]
    [InlineData("ps --format=pid,env:10")]
    [InlineData("ps auxe")]
    [InlineData("ps e")]
    [InlineData("ps -o 'pid\tenv'")]
    [InlineData("ps oenv:10")]
    [InlineData("ps axoenv,pid")]
    [InlineData("ps axOenv=HDR")]
    [InlineData("ps aeopid,args")]
    public void Ps_환경변수_덤프_옵션은_거부(string c) => Assert.False(Sh(c));

    [Theory]
    [InlineData("ps aux")]
    [InlineData("ps -ef")]
    [InlineData("ps axo pid,comm")]
    [InlineData("ps 1234")]
    [InlineData("ps -o pid,comm,args")]
    [InlineData("ps --format pid,comm")]
    [InlineData("ps -u root")]
    public void Ps_일반_조회는_허용(string c) => Assert.True(Sh(c));

    // ---------------------------------------------------------------- 6. FINDING-06: grep -d / --directories

    [Theory]
    [InlineData("grep -d rec foo /etc")]
    [InlineData("grep -d r foo /etc")]
    [InlineData("grep -d re foo /etc")]
    [InlineData("grep -d recurse foo /etc")]
    [InlineData("grep --directories=rec foo /etc")]
    [InlineData("grep --directories rec foo /etc")]
    [InlineData("grep --directories=re foo /etc")]
    [InlineData("grep --dir=rec foo /etc")]
    [InlineData("egrep -drec foo /etc")]
    public void Grep_directories_재귀_접두어_우회는_거부(string c) => Assert.False(Sh(c));

    [Theory]
    [InlineData("grep -d read foo /var/log/syslog")]
    [InlineData("grep -d rea foo /var/log/syslog")]
    [InlineData("grep -d skip foo /var/log/syslog")]
    [InlineData("grep -d s foo /var/log/syslog")]
    [InlineData("grep --directories=skip foo /var/log/syslog")]
    [InlineData("grep --directories=read foo /var/log/syslog")]
    [InlineData("grep -d rec foo /var/log")]
    public void Grep_directories_허용값_및_var_log_는_허용(string c) => Assert.True(Sh(c));

    // ---------------------------------------------------------------- 7. FINDING-07: cksum & dir /p

    [Theory]
    [InlineData("cksum")]
    [InlineData("cksum -a sha256")]
    [InlineData("cksum --algorithm sha256")]
    [InlineData("cksum -l 128")]
    [InlineData("cksum --base64")]
    [InlineData("cksum -")]
    public void Cksum_표준입력_대기는_거부(string c) => Assert.False(Sh(c));

    [Theory]
    [InlineData("cksum /var/log/syslog")]
    [InlineData("cksum -a sha256 /var/log/syslog")]
    [InlineData("cksum --algorithm=sha256 /var/log/syslog")]
    [InlineData("cat /var/log/syslog | cksum -a sha256")]
    public void Cksum_파일인자_및_파이프는_허용(string c) => Assert.True(Sh(c));

    [Theory]
    [InlineData("dir /p")]
    [InlineData("dir /P")]
    [InlineData("dir C:\\logs /p")]
    [InlineData("dir /b /p")]
    [InlineData("dir /p:1")]
    [InlineData("dir /b/p")]
    [InlineData("dir /p/b")]
    [InlineData("dir C:\\logs/p")]
    [InlineData("dir \"C:\\Program Files\\\"")]
    public void Cmd_dir_페이지_대기는_거부(string c) => Assert.False(Cmd(c));

    [Theory]
    [InlineData("dir")]
    [InlineData("dir C:\\logs")]
    [InlineData("dir /a /b /s C:\\logs")]
    [InlineData("dir /-p C:\\logs")]
    [InlineData("dir \"C:\\Program Files\"")]
    [InlineData("dir \"C:/Program Files/app.log\"")]
    [InlineData("dir -foo.txt")]
    public void Cmd_dir_비대기_옵션은_허용(string c) => Assert.True(Cmd(c));
}
