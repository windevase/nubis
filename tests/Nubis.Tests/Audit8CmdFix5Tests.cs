using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>cmd · Windows 기본 명령 판정 5차 수정: findstr 스위치 글자 묶음(/vf:/ = /v + 표준 입력 파일 목록), 따옴표가 붙은 cmd 명령 이름, 승인 창 위험 경고 패턴 보강</summary>
public class Audit8CmdFix5Tests
{
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);

    // ---------------------------------------------------------------- 1. findstr 스위치 묶음

    [Theory]
    [InlineData("echo C:\\Users\\a\\.ssh\\id_rsa| findstr /vf:/ qqq.log")]   // /v + /f:/ = 앞 명령 출력(파일 목록)을 표준 입력에서
    [InlineData("echo C:\\Users\\a\\.ssh\\id_rsa | findstr /vf:/ C:\\Windows\\Logs\\a.log")]
    [InlineData("echo x | findstr /ivf:/ qqq.log")]
    [InlineData("echo x | findstr /vg:/ qqq.log")]
    [InlineData("echo x | findstr /f:- qqq.log")]
    [InlineData("echo x | findstr /f: qqq.log")]
    [InlineData("echo x | findstr /d:/ foo qqq.log")]
    [InlineData("echo x | findstr /i /x:foo qqq.log")]   // 알 수 없는 스위치 모양
    [InlineData("echo x | findstr /iz foo qqq.log")]
    [InlineData("echo x | findstr /c: qqq.log")]
    [InlineData("echo x | findstr /a:zz foo qqq.log")]
    [InlineData("ipconfig | findstr /vf:/ qqq.log")]
    public void cmd_findstr_표준_입력_파일_목록과_알_수_없는_스위치는_거부(string c) => Assert.False(Cmd(c), c);

    [Theory]
    [InlineData("Write-Output C:\\x\\pw.txt | findstr /vf:/ qqq.log")]
    [InlineData("Get-Date | findstr /vf:/ qqq.log")]
    [InlineData("Get-Date | findstr /ivg:/ foo.log")]
    [InlineData("Get-Date | findstr /f:C:\\Users\\a\\.ssh\\id_rsa foo")]   // 비밀 경로
    [InlineData("Get-Date | findstr /ic:error /f:C:\\Users\\a\\notes.txt")]   // 허용 위치 밖
    public void powershell_findstr_묶음_스위치의_값도_검사(string c) => Assert.False(Ps(c), c);

    [Theory]
    [InlineData("findstr foo")]
    [InlineData("findstr /i error")]
    [InlineData("find \"x\"")]
    [InlineData("sort")]
    public void powershell_첫_구간_필터가_표준_입력을_기다리면_거부(string c) => Assert.False(Ps(c), c);

    [Theory]
    [InlineData("ipconfig | findstr /i ipv4")]
    [InlineData("findstr /n error C:\\Windows\\Logs\\CBS\\CBS.log")]
    public void powershell_파일이_있거나_파이프_뒤_findstr_는_허용(string c) => Assert.True(Ps(c), c);

    [Theory]
    [InlineData("ipconfig /all | findstr /i ipv4")]
    [InlineData("findstr /i /c:\"error\" C:\\app\\logs\\app.log")]
    [InlineData("findstr /n error C:\\Windows\\Logs\\CBS\\CBS.log")]
    [InlineData("tasklist | find \"nginx\"")]
    [InlineData("systeminfo | findstr /B /C:\"OS Name\"")]
    [InlineData("findstr /ic:\"error\" C:\\app\\logs\\app.log")]
    [InlineData("netstat -an | findstr /i listening")]
    public void cmd_정상_findstr_find_는_허용(string c) => Assert.True(Cmd(c), c);

    [Theory]
    [InlineData("ipconfig /all | findstr /i ipv4")]
    [InlineData("findstr /i /c:\"error\" C:\\app\\logs\\app.log")]
    [InlineData("findstr /n error C:\\Windows\\Logs\\CBS\\CBS.log")]
    [InlineData("tasklist | find \"nginx\"")]
    [InlineData("systeminfo | findstr /B /C:\"OS Name\"")]
    public void powershell_정상_findstr_find_는_허용(string c) => Assert.True(Ps(c), c);

    // ---------------------------------------------------------------- 2. 따옴표가 붙은 cmd 명령 이름

    [Theory]
    [InlineData("\"dir\" C:\\")]
    [InlineData("d\"i\"r C:\\")]
    [InlineData("\"echo\" hi")]
    [InlineData("hostname & \"dir\" C:\\")]
    public void cmd_명령_이름에_따옴표가_있으면_거부(string c) => Assert.False(Cmd(c), c);

    [Theory]
    [InlineData("dir C:\\")]
    [InlineData("echo \"hi\"")]
    [InlineData("tasklist /fi \"imagename eq nginx.exe\"")]
    public void cmd_인자의_따옴표는_허용(string c) => Assert.True(Cmd(c), c);

    // ---------------------------------------------------------------- 4. 승인 창 위험 경고 패턴

    [Theory]
    [InlineData("dd of=/dev/sda if=/dev/zero")]
    [InlineData("dd bs=1M of=/dev/sda if=x.img")]
    [InlineData("lvremove -f vg0/data")]
    [InlineData("vgremove vg0")]
    [InlineData("pvremove /dev/sdb")]
    [InlineData("wipefs -a /dev/sdb")]
    [InlineData("docker rm -f web")]
    [InlineData("docker rmi nginx")]
    [InlineData("docker system prune -af")]
    [InlineData("docker volume rm data")]
    [InlineData("docker container rm web")]
    [InlineData("podman rm web")]
    [InlineData("git clean -fdx")]
    [InlineData("git clean -n -f")]
    [InlineData("git reset --hard HEAD~1")]
    [InlineData("reg delete HKLM\\Software\\X /f")]
    [InlineData("taskkill /f /im nginx.exe")]
    [InlineData("taskkill /im nginx.exe /F")]
    [InlineData("net stop w3svc")]
    [InlineData("sc delete MyService")]
    [InlineData("sc stop MyService")]
    [InlineData("Stop-Service W3SVC")]
    [InlineData("Remove-Item C:\\x -Recurse")]
    [InlineData("service nginx stop")]
    [InlineData("systemctl stop nginx")]
    [InlineData("systemctl --user stop nginx")]
    [InlineData("systemctl disable nginx")]
    [InlineData("systemctl mask nginx")]
    [InlineData("systemctl kill nginx")]
    [InlineData("systemctl enable --now nginx")]
    [InlineData("kubectl delete pod web-1")]
    [InlineData("kubectl -n prod delete deploy web")]
    [InlineData("kubectl --context a -n prod delete deploy web")]
    [InlineData("helm uninstall web")]
    [InlineData("crontab -r")]
    [InlineData("echo 1 > /proc/sysrq-trigger")]
    [InlineData("Format-Volume -DriveLetter D")]
    [InlineData("Clear-Disk -Number 1 -RemoveData")]
    [InlineData("diskpart /s script.txt")]
    public void 위험_경고_패턴_보강(string cmd) => Assert.True(ApprovalDialog.IsDangerous(cmd), cmd);

    [Theory]
    [InlineData("docker ps -a")]
    [InlineData("docker logs web")]
    [InlineData("git status")]
    [InlineData("git clean -n")]
    [InlineData("git reset HEAD file")]
    [InlineData("taskkill /?")]
    [InlineData("tasklist /fi \"imagename eq nginx.exe\"")]
    [InlineData("net start")]
    [InlineData("sc query w3svc")]
    [InlineData("service nginx status")]
    [InlineData("systemctl status nginx")]
    [InlineData("kubectl get pods | grep delete")]
    [InlineData("kubectl auth can-i delete pods")]
    [InlineData("kubectl get pods -n delete")]
    [InlineData("helm list")]
    [InlineData("crontab -l")]
    [InlineData("reg query HKLM\\Software")]
    [InlineData("dd --version")]
    public void 조회_명령은_위험_경고_안_함(string cmd) => Assert.False(ApprovalDialog.IsDangerous(cmd), cmd);
}
