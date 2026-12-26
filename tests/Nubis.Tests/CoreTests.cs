using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>클라우드 동기화 병합 규칙</summary>
public class CloudSyncTests
{
    private static CloudProfile Profile(bool includeStopped = true, bool publicIp = false) =>
        new() { Provider = CloudProvider.Aws, Name = "im", DisplayName = "IM", IncludeStopped = includeStopped, UsePublicIp = publicIp };

    private static CloudInstance Linux(string id, string name = "web", string ip = "10.0.0.1", string state = "running", string pub = "") =>
        new(id, name, "api", state, "ap-northeast-2", ip, pub, false, "Linux/UNIX");

    private static CloudInstance Windows(string id, string ip = "10.0.0.9") =>
        new(id, "win", "db", "running", "ap-northeast-2", ip, "", true, "Windows");

    [Fact]
    public void 새_인스턴스는_OS에_맞는_프로토콜과_프로필_포트로_추가된다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        var (added, _, removed) = CloudSync.Apply(p, new() { Linux("i-1"), Windows("i-2") }, hosts);

        Assert.Equal(2, added);
        Assert.Equal(0, removed);
        var lin = hosts.Single(h => h.CloudInstanceId == "i-1");
        Assert.Equal(Protocol.Ssh, lin.Protocol);
        Assert.Equal(HostEntry.PreferredPort(Protocol.Ssh), lin.Port);   // 프로필에 포트 미지정 → 설정의 기본 포트
        Assert.Equal("10.0.0.1", lin.Address);
        Assert.Equal("api", lin.Purpose);
        var win = hosts.Single(h => h.CloudInstanceId == "i-2");
        Assert.Equal(Protocol.Rdp, win.Protocol);
        Assert.Equal(HostEntry.PreferredPort(Protocol.Rdp), win.Port);
        Assert.NotNull(p.LastSync);
    }

    [Fact]
    public void 프로필에_지정한_포트가_기본_포트보다_우선한다()
    {
        var p = Profile();
        p.SshPort = 50022;
        p.RdpPort = 33890;
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1"), Windows("i-2") }, hosts);
        Assert.Equal(50022, hosts.Single(h => h.CloudInstanceId == "i-1").Port);
        Assert.Equal(33890, hosts.Single(h => h.CloudInstanceId == "i-2").Port);
    }

    [Fact]
    public void 저장된_프로필_포트를_그대로_읽고_없으면_null()
    {
        var withPorts = System.Text.Json.JsonSerializer.Deserialize<CloudProfile>("{\"Name\":\"a\",\"SshPort\":50022,\"RdpPort\":33890}")!;
        Assert.Equal(50022, withPorts.SshPort);
        Assert.Equal(33890, withPorts.EffectiveRdpPort);
        var without = System.Text.Json.JsonSerializer.Deserialize<CloudProfile>("{\"Name\":\"b\"}")!;
        Assert.Null(without.SshPort);
        Assert.Equal(HostEntry.PreferredPort(Protocol.Ssh), without.EffectiveSshPort);
    }

    [Fact]
    public void 재동기화는_클라우드_정보만_갱신하고_사용자_변경값은_유지한다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1") }, hosts);
        var h = hosts[0];
        h.Port = 2222;
        h.Username = "admin";

        CloudSync.Apply(p, new() { Linux("i-1", name: "web-renamed", ip: "10.0.0.50", state: "stopped") }, hosts);

        Assert.Single(hosts);
        Assert.Same(h, hosts[0]);
        Assert.Equal("web-renamed", h.Label);
        Assert.Equal("10.0.0.50", h.Address);
        Assert.Equal("stopped", h.CloudState);
        Assert.True(h.IsStopped);
        Assert.Equal(2222, h.Port);
        Assert.Equal("admin", h.Username);
    }

    [Fact]
    public void 사라진_인스턴스만_제거하고_다른_프로필과_직접_등록한_호스트는_건드리지_않는다()
    {
        var p = Profile();
        var other = Profile();
        var local = new HostEntry { Label = "my-server", Address = "192.168.0.10" };
        var hosts = new List<HostEntry> { local };
        CloudSync.Apply(p, new() { Linux("i-1"), Linux("i-2", ip: "10.0.0.2") }, hosts);
        CloudSync.Apply(other, new() { Linux("x-1", ip: "10.1.0.1") }, hosts);

        var (_, _, removed) = CloudSync.Apply(p, new() { Linux("i-2", ip: "10.0.0.2") }, hosts);

        Assert.Equal(1, removed);
        Assert.Contains(local, hosts);
        Assert.Contains(hosts, h => h.CloudInstanceId == "x-1");
        Assert.DoesNotContain(hosts, h => h.CloudInstanceId == "i-1");
    }

    [Fact]
    public void 중지_서버_제외_설정이면_새로_중지된_서버는_추가하지_않고_기존_것은_설정을_유지한다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1") }, hosts);
        var vault = Guid.NewGuid();
        hosts[0].VaultId = vault;   // 사용자가 호스트에 지정한 값
        hosts[0].Port = 2222;

        // 서버를 잠깐 멈춘 상태에서 동기화해도 호스트는 지워지지 않고(목록에서만 숨김) 설정이 남는다
        p.IncludeStopped = false;
        var (added, _, removed) = CloudSync.Apply(p, new() { Linux("i-1", state: "stopped"), Linux("i-2", ip: "10.0.0.2"), Linux("i-3", ip: "10.0.0.3", state: "stopped") }, hosts);
        Assert.Equal(new[] { "i-1", "i-2" }, hosts.Select(h => h.CloudInstanceId).OrderBy(x => x));
        Assert.Equal(1, added);
        Assert.Equal(0, removed);
        var kept = hosts.Single(h => h.CloudInstanceId == "i-1");
        Assert.Equal("stopped", kept.CloudState);
        Assert.Equal(vault, kept.VaultId);
        Assert.Equal(2222, kept.Port);

        // 다시 켜면 그대로 이어서 쓴다
        CloudSync.Apply(p, new() { Linux("i-1"), Linux("i-2", ip: "10.0.0.2") }, hosts);
        Assert.Equal(vault, hosts.Single(h => h.CloudInstanceId == "i-1").VaultId);
    }

    [Fact]
    public void 사용자가_바꾼_클라우드_호스트_이름은_동기화가_덮어쓰지_않는다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1") }, hosts);
        var original = hosts[0].Label;

        // 클라우드 이름이 바뀌면 따라간다 (사용자가 안 바꿨으므로)
        CloudSync.Apply(p, new() { Linux("i-1") with { Name = "web-renamed" } }, hosts);
        Assert.Equal("web-renamed", hosts[0].Label);

        // 사용자가 이름을 바꾸면 이후 동기화에서 유지
        hosts[0].Label = "내 웹서버";
        CloudSync.Apply(p, new() { Linux("i-1") with { Name = "web-again" } }, hosts);
        Assert.Equal("내 웹서버", hosts[0].Label);
        Assert.NotEqual(original, hosts[0].Label);
    }

    [Fact]
    public void 긴_출력은_앞과_끝을_남기고_가운데를_줄인다()
    {
        var s = "HEAD" + new string('x', 20_000) + "TAIL-ERROR";
        var clipped = SshExec.ClipOutput(s, 8000);
        Assert.StartsWith("HEAD", clipped);
        Assert.EndsWith("TAIL-ERROR", clipped);
        Assert.True(clipped.Length < 8200);
        Assert.Equal("짧은 출력", SshExec.ClipOutput("짧은 출력", 8000));
    }

    [Fact]
    public void 사설과_공인IP를_모두_저장하고_프로필_기본값에_따라_접속주소를_정한다()
    {
        var p = Profile(publicIp: true);
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.3"), Linux("i-2", ip: "10.0.0.2"), Linux("i-3", ip: "") }, hosts);

        var withEip = hosts.Single(h => h.CloudInstanceId == "i-1");
        Assert.Equal("10.0.0.1", withEip.Address);
        Assert.Equal("10.0.0.1", withEip.PrivateIp);
        Assert.Equal("3.3.3.3", withEip.PublicIp);
        Assert.True(withEip.UsePublicIp);
        Assert.Equal("3.3.3.3", withEip.EffectiveAddress);
        Assert.Equal(new[] { "10.0.0.1", "3.3.3.3" }, withEip.AddressCandidates());   // 명령 실행은 항상 사설 먼저

        var noEip = hosts.Single(h => h.CloudInstanceId == "i-2");
        Assert.True(noEip.UsePublicIp);   // 공인 IP 가 없어도 프로필 기본값을 저장 (생기면 공인으로) — 지금은 사설로 접속
        Assert.Equal("10.0.0.2", noEip.EffectiveAddress);
        Assert.Single(noEip.AddressCandidates());
        Assert.DoesNotContain(hosts, h => h.CloudInstanceId == "i-3");
    }

    [Fact]
    public void 사용자가_고른_공인IP_사용은_재동기화해도_EIP를_떼도_유지된다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.3") }, hosts);
        Assert.False(hosts[0].UsePublicIp);
        hosts[0].UsePublicIp = true;

        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.4") }, hosts);
        Assert.True(hosts[0].UsePublicIp);
        Assert.Equal("3.3.3.4", hosts[0].EffectiveAddress);

        // EIP 를 떼면 공인 IP 는 없어지지만 사용자가 고른 설정은 유지 (CLAUDE.md: 동기화는 UsePublicIp 를 바꾸지 않는다) — 그동안은 사설로 접속
        CloudSync.Apply(p, new() { Linux("i-1", pub: "") }, hosts);
        Assert.True(hosts[0].UsePublicIp);
        Assert.Null(hosts[0].PublicIp);
        Assert.Equal("10.0.0.1", hosts[0].EffectiveAddress);
    }

    [Fact]
    public void 접속용_사본은_요청에_따라_공인_사설을_고른다()
    {
        var h = new HostEntry { Address = "10.0.0.1", PrivateIp = "10.0.0.1", PublicIp = "3.3.3.3", Username = "u" };
        h.Password = "p";
        Assert.Equal("10.0.0.1", h.ForConnection(null).Address);
        Assert.Equal("3.3.3.3", h.ForConnection(null, usePublic: true).Address);
        Assert.Equal("10.0.0.1", h.Address);   // 원본은 그대로
        h.UsePublicIp = true;
        Assert.Equal("3.3.3.3", h.ForConnection(null).Address);
        Assert.Equal("10.0.0.1", h.ForConnection(null, usePublic: false).Address);
    }

    [Fact]
    public void 일부_리전_조회가_실패하면_안_보인_서버를_지우지_않는다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1"), Linux("i-2", ip: "10.0.0.2") }, hosts);
        hosts[0].Username = "saved-user";

        // i-1 이 있는 리전이 일시 장애로 응답 안 함
        var (_, _, removed) = CloudSync.Apply(p, new() { Linux("i-2", ip: "10.0.0.2") }, hosts, removeMissing: false);

        Assert.Equal(0, removed);
        Assert.Equal("saved-user", hosts.Single(h => h.CloudInstanceId == "i-1").Username);
    }

    [Theory]
    [InlineData("SOL126SE-LW01:devhub", "SOL126SE-LW01", "devhub")]
    [InlineData("plain-name", "plain-name", "")]
    [InlineData("a:b:c", "a", "b:c")]
    public void 이름태그는_첫_콜론에서_이름과_용도로_나뉜다(string raw, string name, string purpose)
    {
        Assert.Equal((name, purpose), CloudInstance.SplitName(raw));
    }
}

public class HostEntryTests
{
    [Theory]
    [InlineData("running", false)]
    [InlineData("RUNNING", false)]
    [InlineData("stopped", true)]
    [InlineData("TERMINATED", true)]
    [InlineData("deallocated", true)]
    public void 클라우드_호스트의_중지_여부(string state, bool stopped)
    {
        var h = new HostEntry { CloudProfileId = Guid.NewGuid(), CloudState = state };
        Assert.Equal(stopped, h.IsStopped);
    }

    [Fact]
    public void 직접_등록한_호스트는_중지로_보지_않는다() =>
        Assert.False(new HostEntry { CloudState = "stopped" }.IsStopped);

    [Fact]
    public void 프로필_기본계정은_비어_있는_값만_채운다()
    {
        var p = new CloudProfile { DefaultUsername = "example" };
        p.DefaultPassword = "profile-pass";

        var empty = new HostEntry { CloudProfileId = p.Id };
        var filled = empty.WithDefaults(p);
        Assert.Equal("example", filled.Username);
        Assert.Equal("profile-pass", filled.Password);
        Assert.Equal("", empty.Username);   // 원본은 바뀌지 않음

        var own = new HostEntry { CloudProfileId = p.Id, Username = "me" };
        own.Password = "mine";
        Assert.Same(own, own.WithDefaults(p));
    }
}

public class TencentSignatureTests
{
    [Fact]
    public void TC3_서명이_문서_알고리즘_독립_구현값과_같다()
    {
        // 기대값: Tencent Cloud 문서 알고리즘을 Python(hmac/hashlib)으로 따로 구현해 계산한 값
        const string expected = "TC3-HMAC-SHA256 Credential=AKIDtest123/2025-11-10/cvm/tc3_request, " +
                                "SignedHeaders=content-type;host;x-tc-action, " +
                                "Signature=cdc1ddaa5c1acad9d4caf0be9f51898de9a2a81619d118ec472cef3914602ac8";
        var actual = TencentProvider.Authorization("AKIDtest123", "secretKeyForTest456", "DescribeInstances",
            "{\"Offset\":0,\"Limit\":100}", 1762750000);
        Assert.Equal(expected, actual);
    }
}

public class ApprovalDangerTests
{
    [Theory]
    [InlineData("rm -rf /tmp/x")]
    [InlineData("sudo rm -r /var/log/old")]
    [InlineData("rm -f important.db")]
    [InlineData("systemctl restart nginx")]
    [InlineData("shutdown -r now")]
    [InlineData("reboot")]
    [InlineData("Restart-Service W3SVC")]
    [InlineData("Stop-Computer -Force")]
    [InlineData("DROP TABLE users;")]
    [InlineData("kill -9 1234")]
    [InlineData("rm --recursive --force /data")]
    [InlineData("rd /s /q C:\\temp")]
    [InlineData("find /var/log -name '*.gz' -delete")]
    [InlineData("shred -u secret.txt")]
    [InlineData("Clear-Content C:\\app\\config.ini")]
    public void 위험_명령은_경고한다(string cmd) => Assert.True(ApprovalDialog.IsDangerous(cmd));

    [Theory]
    [InlineData("df -h")]
    [InlineData("ls -la /var/log")]
    [InlineData("systemctl status nginx")]
    [InlineData("free -m && uptime")]
    [InlineData("Get-Service | Where-Object Status -eq Running")]
    [InlineData("cat /etc/hosts")]
    [InlineData("grep -r error /var/log/app")]
    public void 조회_명령은_경고하지_않는다(string cmd) => Assert.False(ApprovalDialog.IsDangerous(cmd));
}

public class ReadOnlyCommandTests
{
    [Theory]
    [InlineData("df -h")]
    [InlineData("free -m && uptime")]
    [InlineData("cat /etc/os-release | grep PRETTY")]
    [InlineData("systemctl status nginx --no-pager")]
    [InlineData("sudo journalctl -u nginx -n 50 --no-pager")]
    [InlineData("ps aux | sort -k3 -rn | head")]
    [InlineData("docker ps -a")]
    [InlineData("kubectl get pods -A")]
    [InlineData("ip addr show")]
    [InlineData("ss -tlnp 2>/dev/null")]
    [InlineData("find /var/log -name '*.log' -mtime -1")]
    [InlineData("awk '{print $1}' /var/log/nginx/access.log | sort | uniq -c")]
    [InlineData("tail -n 100 /var/log/messages; date")]
    [InlineData("grep 'a;b > c' file.log")]
    public void 리눅스_조회_명령은_읽기_전용(string cmd) => Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh));

    [Theory]
    [InlineData("rm -f /tmp/x")]
    [InlineData("echo hi > /etc/motd")]
    [InlineData("cat a >> b")]
    [InlineData("systemctl restart nginx")]
    [InlineData("systemctl stop nginx")]
    [InlineData("docker rm abc")]
    [InlineData("docker exec web sh")]
    [InlineData("kubectl delete pod x")]
    [InlineData("ip link set eth0 down")]
    [InlineData("find / -name x -exec rm {} \\;")]
    [InlineData("find /tmp -delete")]
    [InlineData("ls $(rm -rf /)")]
    [InlineData("ls `reboot`")]
    [InlineData("ls; touch x")]
    [InlineData("sleep 100 & rm x")]
    [InlineData("sort -o out.txt in.txt")]
    [InlineData("awk 'BEGIN{system(\"reboot\")}'")]
    [InlineData("crontab -r")]
    [InlineData("date -s '2020-01-01'")]
    [InlineData("hostname newname")]
    [InlineData("FOO=1 ls")]
    [InlineData("bash -c 'ls'")]
    [InlineData("yum install nginx")]
    [InlineData("apt upgrade")]
    [InlineData("tee /etc/x")]
    [InlineData("sed -i s/a/b/ file")]
    [InlineData("cat <<EOF > x")]
    [InlineData("journalctl --vacuum-size=1M")]
    [InlineData("dmesg -c")]
    [InlineData("top")]
    [InlineData("ping 8.8.8.8")]
    [InlineData("yes")]
    [InlineData("less /var/log/messages")]
    public void 리눅스_쓰기_명령은_승인_필요(string cmd) => Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh));

    [Theory]
    [InlineData("Get-Service | Where-Object Status -eq Running")]
    [InlineData("Get-Process | Sort-Object CPU -Descending | Select-Object -First 10")]
    [InlineData("Get-CimInstance Win32_LogicalDisk | Format-Table DeviceID, FreeSpace")]
    [InlineData("Get-EventLog -LogName System -Newest 20")]
    [InlineData("ipconfig /all")]
    [InlineData("Get-ChildItem C:\\logs | ForEach-Object { $_.Name }")]
    [InlineData("hostname; whoami")]
    [InlineData("netstat -ano | findstr 3389")]
    public void 파워셸_조회_명령은_읽기_전용(string cmd) => Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell));

    [Theory]
    [InlineData("Restart-Service W3SVC")]
    [InlineData("Stop-Process -Id 1")]
    [InlineData("Get-Service | Stop-Service")]
    [InlineData("Get-ChildItem C:\\x | Remove-Item")]
    [InlineData("Set-Content C:\\a.txt hi")]
    [InlineData("Get-Process > C:\\p.txt")]
    [InlineData("Get-Process | Out-File C:\\p.txt")]
    [InlineData("Invoke-Expression 'rm x'")]
    [InlineData("iex (Get-Content a.ps1 -Raw)")]
    [InlineData("[IO.File]::Delete('C:\\a')")]
    [InlineData("(Get-Service W3SVC).Stop()")]
    [InlineData("Get-ChildItem | ForEach-Object { $_.Delete() }")]
    [InlineData("& 'C:\\tools\\x.exe'")]
    [InlineData("ipconfig /release")]
    [InlineData("sc stop W3SVC")]
    [InlineData("reg add HKLM\\Software\\X /v a /d 1")]
    [InlineData("net user bob pass /add")]
    [InlineData("shutdown /r /t 0")]
    [InlineData("notepad.exe")]
    [InlineData("Start-Process cmd")]
    [InlineData("Get-ChildItem C:\\tmp | % { rm $_ }")]
    [InlineData("Get-ChildItem | ForEach-Object { del $_.FullName }")]
    public void 파워셸_쓰기_명령은_승인_필요(string cmd) => Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell));

    [Theory]
    [InlineData("ipconfig /all", true)]
    [InlineData("dir C:\\logs & systeminfo", true)]
    [InlineData("sc query W3SVC", true)]
    [InlineData("reg query HKLM\\Software\\Microsoft", false)]
    [InlineData("tasklist | findstr w3wp", true)]
    [InlineData("netstat -ano > C:\\n.txt", false)]
    [InlineData("del C:\\a.txt", false)]
    [InlineData("dir & del x", false)]
    [InlineData("sc config W3SVC start= disabled", false)]
    [InlineData("schtasks /create /tn x /tr y", false)]
    [InlineData("powershell -c Get-Process", false)]
    public void cmd_판별(string cmd, bool expected) => Assert.Equal(expected, ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd));
}

public class WinRmTests
{
    [Theory]
    [InlineData(@"CORP\admin", "admin", "CORP")]
    [InlineData("admin@corp.local", "admin", "corp.local")]
    [InlineData("example", "example", "")]
    public void 계정_형식별_도메인_분리(string input, string user, string domain)
    {
        var c = WinRm.ToCredential(input, "pw");
        Assert.Equal(user, c.UserName);
        Assert.Equal(domain, c.Domain);
    }

    [Fact]
    public void PowerShell_CLIXML_오류를_읽을_수_있는_텍스트로_바꾼다()
    {
        const string clixml = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
                              "<S S=\"Error\">Get-Item : Cannot find path_x000D__x000A_</S>" +
                              "<S S=\"Error\">'C:\\nope' &amp; more_x000D__x000A_</S></Objs>";
        Assert.Equal("Get-Item : Cannot find path\n'C:\\nope' & more", WinRm.CleanClixml(clixml));
        Assert.Equal("plain error", WinRm.CleanClixml("plain error"));
    }

    [Fact]
    public void SOAP_봉투는_올바른_XML이고_셸ID를_포함한다()
    {
        var xml = WinRm.Envelope("https://10.0.0.1:5986/wsman", "http://schemas.xmlsoap.org/ws/2004/09/transfer/Delete", "SHELL-123", null, "");
        var doc = XDocument.Parse(xml);
        Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "Selector" && e.Value == "SHELL-123");
        Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "To" && e.Value == "https://10.0.0.1:5986/wsman");
    }
}

public class ChildEnvironmentTests
{
    [Fact]
    public void 세션에서_상속된_Claude_변수만_뺀다()
    {
        var persistent = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CLAUDE_CODE_USE_BEDROCK", "PATH" };
        Assert.True(ChildEnvironment.ShouldDrop("CLAUDECODE", persistent));
        Assert.True(ChildEnvironment.ShouldDrop("CLAUDE_CODE_SESSION_ID", persistent));
        Assert.True(ChildEnvironment.ShouldDrop("MCP_CONNECTION_NONBLOCKING", persistent));
        Assert.False(ChildEnvironment.ShouldDrop("CLAUDE_CODE_USE_BEDROCK", persistent));   // 사용자가 영구 설정한 값
        Assert.False(ChildEnvironment.ShouldDrop("PATH", persistent));
        Assert.False(ChildEnvironment.ShouldDrop("USERPROFILE", persistent));
    }

    [Fact]
    public void 환경블록은_널문자로_끝난다()
    {
        var block = ChildEnvironment.Build();
        Assert.EndsWith("\0\0", block);
        Assert.DoesNotContain("CLAUDECODE=", block);
    }
}

public class SftpPathTests
{
    [Theory]
    [InlineData("app-10:00.log", "app-10_00.log")]
    [InlineData("..\\..\\evil.bat", ".._.._evil.bat")]
    [InlineData("..", "_")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("report?.csv", "report_.csv")]
    [InlineData("trailing. ", "trailing")]
    public void 원격_이름을_안전한_Windows_파일명으로(string remote, string expected) =>
        Assert.Equal(expected, SftpPanel.SafeLocalName(remote));

    [Theory]
    [InlineData("/home/user", "a.txt", "/home/user/a.txt")]
    [InlineData("/", "etc", "/etc")]
    [InlineData("/var/", "log", "/var/log")]
    public void 경로_결합(string dir, string name, string expected) => Assert.Equal(expected, SftpPanel.Combine(dir, name));

    [Theory]
    [InlineData("/home/user", "/home")]
    [InlineData("/home", "/")]
    [InlineData("/", "/")]
    [InlineData("/var/log/", "/var")]
    public void 상위_경로(string path, string expected) => Assert.Equal(expected, SftpPanel.ParentPath(path));

    [Theory]
    [InlineData(500, "500 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    public void 크기_표시(long bytes, string expected) => Assert.Equal(expected, SftpPanel.HumanSize(bytes));

    [Fact]
    public void 끌어내기_대상_경로는_안전한_이름이고_겹치지_않는다()
    {
        var dir = @"C:\tmp\drag";
        var result = SftpPanel.DragTargets(new[] { "a:b.log", "a_b.log", "A_B.log", "..", "logs" }, dir);
        Assert.Equal(new[]
        {
            @"C:\tmp\drag\a_b.log", @"C:\tmp\drag\a_b (1).log", @"C:\tmp\drag\A_B (2).log", @"C:\tmp\drag\_", @"C:\tmp\drag\logs",
        }, result);
    }
}

public class RdpDefaultsTests
{
    [Fact]
    public void Default_rdp_값을_읽는다()
    {
        var d = RdpDefaults.Parse("session bpp:i:24\r\nconnection type:i:6\r\nnetworkautodetect:i:0\r\nbandwidthautodetect:i:0\r\n" +
                                  "allow font smoothing:i:1\r\ndisable wallpaper:i:1\r\nredirectprinters:i:0\r\nkeyboardhook:i:1\r\n" +
                                  "audiomode:i:2\r\ndrivestoredirect:s:*\r\nfull address:s:10.0.0.1:3389\r\n");
        Assert.Equal(24, d.ColorDepth);
        Assert.Equal(6, d.ConnectionType);
        Assert.False(d.BandwidthDetection);
        Assert.Equal(0x80 | 0x1, d.PerformanceFlags);
        Assert.False(d.RedirectPrinters);
        Assert.True(d.RedirectDrives);
        Assert.Equal(1, d.KeyboardHook);
        Assert.Equal(2, d.AudioMode);
    }

    [Fact]
    public void 자동_감지가_켜져_있으면_연결_종류는_자동()
    {
        var d = RdpDefaults.Parse("connection type:i:2\nnetworkautodetect:i:1\n");
        Assert.Equal(7, d.ConnectionType);
    }

    [Fact]
    public void RD_게이트웨이는_호스트에_적은_것만_쓰고_Default_rdp_는_쓰지_않는다()
    {
        // Default.rdp 의 게이트웨이 설정은 읽지만(자격 증명 방식만 적용) 게이트웨이 주소는 호스트 값에서만 온다
        var d = RdpDefaults.Parse("gatewayhostname:s:rdgw.corp.example:443\ngatewayusagemethod:i:2\ngatewaycredentialssource:i:0\npromptcredentialonce:i:0\n");
        Assert.Equal(0, d.GatewayCredsSource);
        Assert.False(d.GatewayCredSharing);
        Assert.Equal("my-gw", RdpSessionView.HostGateway(" my-gw "));   // 호스트에 적으면 사용 (공백 제거)
        Assert.Null(RdpSessionView.HostGateway(null));                  // 비면 Default.rdp 에 있어도 쓰지 않는다
        Assert.Null(RdpSessionView.HostGateway("   "));
    }

    [Fact]
    public void 파일이_없으면_mstsc_기본값()
    {
        var d = RdpDefaults.Load(@"Z:\없는\경로\Default.rdp");
        Assert.False(d.FromFile);
        Assert.Equal(32, d.ColorDepth);
        Assert.Equal(7, d.ConnectionType);
        Assert.Equal(2, d.KeyboardHook);
    }

    [Fact]
    public void Default_rdp_파일을_읽는다()
    {
        // 개발자 PC 의 실제 Documents\Default.rdp 가 아니라 임시 파일로 — PC 마다 결과가 달라지지 않게
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nubis-default-rdp-" + Guid.NewGuid().ToString("N") + ".rdp");
        System.IO.File.WriteAllText(path, "session bpp:i:16\n");
        try
        {
            var d = RdpDefaults.Load(path);
            Assert.True(d.FromFile);
            Assert.Equal(16, d.ColorDepth);
        }
        finally { System.IO.File.Delete(path); }
    }
}

public class ThemeTests
{
    [Fact]
    public void 모든_테마는_16색과_올바른_색상값을_가진다()
    {
        foreach (var t in TerminalThemes.All)
        {
            Assert.Equal(16, t.Ansi.Length);
            var x = t.ToXterm();
            Assert.Equal(21, x.Count);
            Assert.All(x.Values, v => Assert.Matches("^#[0-9A-Fa-f]{6}$", v));
        }
        Assert.Equal(TerminalThemes.DefaultId, TerminalThemes.Get("없는-테마").Id);
    }
}

public class ClaudeGuardTests
{
    [Fact]
    public void 윈도우_경로를_권한_규칙_형식으로_바꾼다()
    {
        Assert.Equal("//c/Users/a/AppData/Roaming/Nubis", ClaudeGuard.ToRulePath(@"C:\Users\a\AppData\Roaming\Nubis\"));
        Assert.Equal("//e/data", ClaudeGuard.ToRulePath(@"E:\data"));
        Assert.Equal("//server/share/nubis", ClaudeGuard.ToRulePath(@"\\server\share\nubis"));
    }

    [Fact]
    public void 계정_파일은_읽기와_셸_접근을_모두_막는다()
    {
        var rules = ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis");
        Assert.Contains("Read(//c/Users/a/AppData/Roaming/Nubis/hosts.json*)", rules);
        Assert.Contains("Read(//c/Users/a/AppData/Roaming/Nubis/cloud_profiles.json*)", rules);
        Assert.Contains("PowerShell(*hosts.json*)", rules);
        Assert.Contains("Bash(*cloud_profiles.json*)", rules);
        Assert.Contains("PowerShell(*ProtectedData*)", rules);
        Assert.Contains("Edit(//c/Users/a/AppData/Roaming/Nubis/claude_audit.log*)", rules);
        // 감사 로그 읽기는 허용 (사용자가 Claude 에게 기록 확인을 시킬 수 있음)
        Assert.DoesNotContain("Read(//c/Users/a/AppData/Roaming/Nubis/claude_audit.log*)", rules);
        using var doc = System.Text.Json.JsonDocument.Parse(ClaudeGuard.BuildSettingsJson(@"C:\Users\a\AppData\Roaming\Nubis"));
        Assert.Equal(rules.Count, doc.RootElement.GetProperty("permissions").GetProperty("deny").GetArrayLength());
    }

    [Fact]
    public void 현재_화면_hook_은_UserPromptSubmit_으로_파일을_출력한다()
    {
        var json = ClaudeGuard.BuildSettingsJson(@"C:\Users\a\AppData\Roaming\Nubis", @"C:\Users\a\AppData\Roaming\Nubis\claude\active-session.txt");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var hook = doc.RootElement.GetProperty("hooks").GetProperty("UserPromptSubmit")[0].GetProperty("hooks")[0];
        Assert.Equal("command", hook.GetProperty("type").GetString());
        var cmd = hook.GetProperty("command").GetString()!;
        Assert.StartsWith("powershell.exe ", cmd);
        Assert.Contains("'C:/Users/a/AppData/Roaming/Nubis/claude/active-session.txt'", cmd);   // 백슬래시 대신 슬래시
        Assert.DoesNotContain("\\", cmd);
        Assert.DoesNotContain("$", cmd);   // bash 큰따옴표 안에서 변수로 해석되지 않게
        Assert.Contains("UTF8", cmd);
        // 파일 경로의 작은따옴표는 PowerShell 문자열 규칙대로 두 번
        Assert.Contains("'C:/it''s/active-session.txt'", ClaudeGuard.ContextHookCommand(@"C:\it's\active-session.txt"));
        // Claude 가 현재 화면 파일을 고쳐 쓰지 못하게
        Assert.Contains("Edit(//c/Users/a/AppData/Roaming/Nubis/claude/active-session.txt)", ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis"));
    }

    [Fact]
    public void 현재_화면_문구는_탭_정보를_한_줄로_담는다()
    {
        var ssh = MainWindow.ActiveContextText(5, "웹서버-01\n\"x\"", Protocol.Ssh, "10.0.1.5", 22, SessionStatus.Connected, 3);
        Assert.StartsWith("[Nubis 현재 화면]", ssh);
        Assert.Contains("session_id=5", ssh);
        Assert.Contains("\"웹서버-01 'x'\"", ssh);
        Assert.Contains("10.0.1.5:22", ssh);
        Assert.Contains("연결됨", ssh);
        Assert.Contains("read_terminal", ssh);
        Assert.DoesNotContain("\n", ssh);

        var rdp = MainWindow.ActiveContextText(7, "win-01", Protocol.Rdp, "10.0.2.7", 3389, SessionStatus.Disconnected, 1);
        Assert.Contains("RDP", rdp);
        Assert.Contains("capture_screen", rdp);
        Assert.DoesNotContain("read_terminal", rdp);
        Assert.Contains("끊김", rdp);

        var home = MainWindow.ActiveContextText(null, "", Protocol.Local, null, 0, SessionStatus.Disconnected, 2);
        Assert.Contains("홈", home);
        Assert.DoesNotContain("session_id=", home);
    }
}
