using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 재검증 3차: PowerShell cmdlet 허용 목록 전환 · cmd DATE/TIME 변수 · ConvertTo-Yaml ·
/// send_to_terminal 자동 승인 끝 줄바꿈 · update_host 태그/접속 대상 대기 중 변경 · 프로토콜 전용 값 최종 정리 · 라벨 상수
/// </summary>
public class Audit8McpFix3Tests
{
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    // ---------------------------------------------------------------- 1. cmd 변수: 값에 공백이 들어가는 DATE · TIME 제거

    [Theory]
    [InlineData("net user administrator%TIME%")]
    [InlineData("net user administrator %TIME%")]
    [InlineData("net user administrator%DATE%")]
    [InlineData("echo %DATE%")]
    [InlineData("echo %TIME%")]
    [InlineData("echo %date% %time%")]
    public void cmd_DATE_TIME_변수는_공백이_들어가_인자가_쪼개지므로_승인(string cmd) => Assert.False(Cmd(cmd));

    [Theory]
    [InlineData("echo %ERRORLEVEL%")]
    [InlineData("echo %RANDOM%")]
    [InlineData("echo %COMPUTERNAME% %USERDOMAIN%")]
    public void cmd_숫자_이름_변수는_그대로_허용(string cmd) => Assert.True(Cmd(cmd));

    // ---------------------------------------------------------------- 2. ConvertTo-Yaml 은 -OutFile 로 파일을 쓴다

    [Theory]
    [InlineData("Get-Process | ConvertTo-Yaml")]
    [InlineData("Get-Process | ConvertTo-Yaml -OutFile C:\\Windows\\x.ps1")]
    [InlineData("Get-Process | ConvertTo-Yaml -Out C:\\x")]
    public void ConvertTo_Yaml_은_자동_승인하지_않는다(string cmd) => Assert.False(Ps(cmd));

    [Theory]
    [InlineData("Get-Content x.yml | ConvertFrom-Yaml")]
    [InlineData("Get-Content x.yml -Raw | ConvertFrom-Yaml | ConvertTo-Json")]
    public void ConvertFrom_Yaml_은_계속_허용(string cmd) => Assert.True(Ps(cmd));

    // ---------------------------------------------------------------- 3. PowerShell: 아는 조회 cmdlet 허용 목록

    [Theory]
    // 목록에 없는 cmdlet 은 동사와 상관없이 승인 (보고된 우회 문자열 전부)
    [InlineData("Get-X -A ('x') -LogPath C:\\a.log")]
    [InlineData("Get-X @p")]
    [InlineData("Get-SecureBootUEFI -OutputFilePath C:\\x")]
    [InlineData("Get-WindowsUpdateLog")]
    [InlineData("Get-WindowsUpdateLog -LogPath C:\\x.log")]
    [InlineData("Get-ClusterLog")]
    [InlineData("Get-SDDCDiagnosticInfo")]
    [InlineData("Get-ADDomain evil.example.com")]
    [InlineData("Get-ADUser bob -Server evil.example.com")]
    [InlineData("Get-Cluster evil")]
    [InlineData("Get-StorageDiagnosticInfo -DestinationPath C:\\x")]
    [InlineData("Get-NetView -OutputDirectory C:\\x")]
    [InlineData("Get-WindowsUpdate -Install -AcceptAll")]
    [InlineData("Select-AzSubscription -SubscriptionId x")]
    [InlineData("Get-Process | Get-Foo -Path C:\\x")]
    [InlineData("Get-Service; Get-Foo")]
    [InlineData("Compare-Foo a b")]
    [InlineData("Resolve-Foo a")]
    // 괄호로 구간이 갈려도 뒤쪽 매개변수는 그 cmdlet 의 것으로 본다
    [InlineData("Get-ChildItem -Path ('x') -LogPath C:\\a.log")]
    [InlineData("Get-ChildItem (Get-Item x) -OutFile C:\\a.log")]
    [InlineData("Get-Content ('a') -Destination C:\\a.log")]
    [InlineData("Get-Process (1) -OutputPath y")]
    [InlineData("Get-Process { 1 } -ComputerName evil")]
    [InlineData("Get-Process (1) -ComputerName evil")]
    [InlineData("(Get-Process) -ComputerName evil")]
    // 스플래팅
    [InlineData("Get-ChildItem @p")]
    [InlineData("Get-Process @args")]
    [InlineData("$p = Get-Process; Get-ChildItem @p")]
    [InlineData("Get-ChildItem -Path C:\\ @p")]
    // 원격 지정 매개변수 (접두 약어 · 이어 붙인 이름 포함)
    [InlineData("Get-Service -ComputerName evil")]
    [InlineData("Get-Service -Comp evil")]
    [InlineData("Get-Service -Co evil")]
    [InlineData("Get-Process -cn evil")]
    [InlineData("Get-Process -ComputerName:evil")]
    [InlineData("Get-Service -Clus x")]
    [InlineData("Get-Service -Cluster x")]
    [InlineData("Get-CimInstance Win32_OperatingSystem -CimSession x")]
    [InlineData("Get-CimInstance Win32_OperatingSystem -Cim x")]
    [InlineData("Get-WmiObject Win32_Process -ComputerName evil")]
    [InlineData("Get-WmiObject Win32_Process -Credential x")]
    [InlineData("Get-WmiObject Win32_Process -Authority ntlmdomain:x")]
    [InlineData("Get-WinEvent -LogName System -ComputerName evil")]
    [InlineData("Get-EventLog -LogName System -ComputerName evil")]
    [InlineData("Get-HotFix -ComputerName evil")]
    [InlineData("Get-WindowsFeature -ComputerName evil")]
    [InlineData("Get-Module -ListAvailable -PSSession x")]
    [InlineData("Get-ScheduledTask -CimSession x")]
    [InlineData("Get-Volume -CimSession x")]
    [InlineData("Get-NetAdapter -CimSession x")]
    [InlineData("Get-Process -Server x")]
    [InlineData("Get-Process -Domain x")]
    [InlineData("Get-Process -ConnectionBroker x")]
    [InlineData("Get-Content x -Session s")]
    [InlineData("Get-Service -Authentication Negotiate")]
    [InlineData("Resolve-DnsName example.com -Server 8.8.8.8 -Credential x")]
    // 출력·파일 쓰기 매개변수 (이름 조각 · 약어)
    [InlineData("Get-Process -OutFile C:\\x")]
    [InlineData("Get-Process -OutVariable x")]
    [InlineData("Get-Process -FilePath C:\\x")]
    [InlineData("Get-Process -Path C:\\x")]
    [InlineData("Get-Service -DestinationPath C:\\x")]
    [InlineData("Get-Service -Dest C:\\x")]
    [InlineData("Get-Service -Dir C:\\x")]
    [InlineData("Get-Service -Folder C:\\x")]
    [InlineData("Get-CimInstance Win32_Process -OutputDirectory C:\\x")]
    [InlineData("Get-ChildItem -OutputFilePath C:\\x")]
    [InlineData("Get-ChildItem -ScratchDirectory C:\\x")]
    [InlineData("Get-Content -Path C:\\a -ExportPath C:\\b")]
    [InlineData("Select-String -Pattern x -Path a -OutFile b")]
    [InlineData("ConvertTo-Json -OutFile C:\\x")]
    [InlineData("Format-Table -FilePath x")]
    // 외부로 트래픽을 보내는 cmdlet
    [InlineData("Test-NetConnection 10.0.0.1 -Port 443")]
    [InlineData("Test-Connection 8.8.8.8 -Count 1")]
    [InlineData("Test-WSMan attacker")]
    [InlineData("Test-ComputerSecureChannel -Repair")]
    // 쓰기 cmdlet · 파이프
    [InlineData("Get-Process | Out-File C:\\x")]
    [InlineData("Get-Process | Export-Csv C:\\x.csv")]
    [InlineData("Get-Process | Tee-Object x")]
    [InlineData("Get-Content a | Set-Content b")]
    [InlineData("Get-Process | Stop-Process")]
    [InlineData("Get-Help Get-Process -Online")]
    [InlineData("Get-Help Get-Process -ShowWindow")]
    [InlineData("Get-Process -- -x")]
    // 블록·줄바꿈·&& 뒤의 쓰기 cmdlet, 콜론 형식 매개변수
    [InlineData("Get-ChildItem C:\\ -Recurse | ForEach-Object { Remove-Item $_ }")]
    [InlineData("Get-Process | ForEach-Object { Stop-Process $_ }")]
    [InlineData("Get-Process | Where-Object { (Remove-Item x) }")]
    [InlineData("Get-Process\nRemove-Item x")]
    [InlineData("Get-Process && Remove-Item x")]
    [InlineData("Get-ChildItem -Path:C:\\x -OutFile:C:\\y")]
    [InlineData("Get-ChildItem -Path C:\\x -ComputerName:evil")]
    public void PowerShell_허용_목록_밖_cmdlet_과_위험_매개변수는_승인(string cmd) => Assert.False(Ps(cmd));

    [Theory]
    [InlineData("Get-Process")]
    [InlineData("Get-Process -Name svchost | Select-Object Name, Id, CPU")]
    [InlineData("Get-Service | Where-Object Status -eq Running")]
    [InlineData("Get-Service | Where-Object { $_.Status -eq 'Running' } | Sort-Object Name")]
    [InlineData("Get-ChildItem -Path C:\\ -Recurse -Directory")]
    [InlineData("gci C:\\logs -Filter *.log | Select-Object -First 5 Name")]
    [InlineData("ls C:\\logs -r")]
    [InlineData("Get-Content C:\\x.log -Tail 5 | Select-String err")]
    [InlineData("Get-Content -LiteralPath C:\\x.log -Tail 5")]
    [InlineData("Get-Item C:\\Windows\\System32\\drivers\\etc\\hosts | Format-List *")]
    [InlineData("Get-ItemProperty -Path HKLM:\\SOFTWARE\\Microsoft\\Windows -Name x")]
    [InlineData("Test-Path -Path C:\\x -PathType Leaf")]
    [InlineData("Resolve-Path C:\\Windows")]
    [InlineData("Get-CimInstance -Query \"SELECT * FROM Win32_Process\"")]
    [InlineData("Get-CimInstance Win32_Process -Filter \"ProcessId=4\"")]
    [InlineData("Get-CimInstance -ClassName Win32_OperatingSystem | Select-Object Caption, Version")]
    [InlineData("Get-WmiObject -Class Win32_OperatingSystem")]
    [InlineData("gwmi Win32_LogicalDisk")]
    [InlineData("Get-NetIPAddress | Format-Table InterfaceAlias, IPAddress")]
    [InlineData("Get-NetIPConfiguration")]
    [InlineData("Get-NetAdapter | Where-Object Status -eq Up")]
    [InlineData("Get-NetRoute -DestinationPrefix 0.0.0.0/0")]
    [InlineData("Get-NetTCPConnection -State Listen | Sort-Object LocalPort | Format-Table -AutoSize")]
    [InlineData("Get-NetUDPEndpoint")]
    [InlineData("Get-NetFirewallRule -Direction Inbound -Enabled True")]
    [InlineData("Get-DnsClientServerAddress")]
    [InlineData("Get-DnsClientCache | Select-Object -First 10")]
    [InlineData("Get-Volume | Format-Table DriveLetter, SizeRemaining")]
    [InlineData("Get-Disk")]
    [InlineData("Get-Partition")]
    [InlineData("Get-PhysicalDisk")]
    [InlineData("Get-EventLog -LogName System -Newest 5")]
    [InlineData("Get-WinEvent -LogName System -MaxEvents 5")]
    [InlineData("Get-HotFix | Select-Object -First 3")]
    [InlineData("Get-Acl C:\\Windows | Format-List")]
    [InlineData("Get-LocalUser")]
    [InlineData("Get-LocalGroup")]
    [InlineData("Get-LocalGroupMember -Group Administrators")]
    [InlineData("Get-ComputerInfo")]
    [InlineData("Get-TimeZone")]
    [InlineData("Get-Culture")]
    [InlineData("Get-Host")]
    [InlineData("Get-Date")]
    [InlineData("Get-Uptime")]
    [InlineData("Get-Location")]
    [InlineData("Get-PSDrive")]
    [InlineData("Get-Command Get-Process")]
    [InlineData("Get-Help Get-Process -Full")]
    [InlineData("Get-Module -ListAvailable")]
    [InlineData("Get-ScheduledTask | Where-Object State -eq Ready")]
    [InlineData("Get-ScheduledTask -TaskPath \"\\Microsoft\\*\"")]
    [InlineData("Get-FileHash C:\\x.exe -Algorithm SHA256")]
    [InlineData("Get-WindowsFeature | Where-Object Installed")]
    [InlineData("Get-SmbShare")]
    [InlineData("Get-Website")]
    [InlineData("Get-IISSite")]
    [InlineData("Get-WebBinding")]
    [InlineData("Get-Process | Measure-Object")]
    [InlineData("Get-Process | Group-Object Name | Sort-Object Count -Descending")]
    [InlineData("Get-Service | ConvertTo-Json")]
    [InlineData("Get-Service | ConvertTo-Csv -NoTypeInformation")]
    [InlineData("Get-Process | Out-String")]
    [InlineData("Resolve-DnsName example.com -Server 8.8.8.8")]
    [InlineData("hostname; whoami")]
    [InlineData("Get-Process | Where-Object { $_.CPU -gt 100 } | ForEach-Object { $_.Name }")]
    [InlineData("(Get-Process).Count")]
    public void PowerShell_아는_조회_cmdlet_은_자동_승인(string cmd) => Assert.True(Ps(cmd));

    // ---------------------------------------------------------------- 4. send_to_terminal 자동 승인: 끝 줄바꿈은 떼고 Enter 한 번

    [Theory]
    [InlineData("ls -la", "ls -la")]
    [InlineData("ls -la\n", "ls -la")]
    [InlineData("ls -la\r\n", "ls -la")]
    [InlineData("ls -la\n\n", "ls -la\n")]
    [InlineData("\n", "")]
    [InlineData("", "")]
    public void 끝_줄바꿈_하나만_뗀다(string text, string expected) => Assert.Equal(expected, McpHelpers.StripOneTrailingNewline(text));

    [Fact]
    public void 자동_승인_판정한_줄과_보내는_줄은_같다()
    {
        // 승인 판정은 끝 줄바꿈을 뗀 줄로 한다 → 보내는 것도 그 줄 + Enter(\r) 한 번이어야 한다
        const string text = "ls -la\n";
        Assert.True(McpHelpers.CanAutoApproveTerminalInput(true, text, true, true, c => Sh(c)));
        var sent = McpHelpers.StripOneTrailingNewline(text) + "\r";
        Assert.Equal("ls -la\r", sent);
        Assert.DoesNotContain('\n', sent);
    }

    // ---------------------------------------------------------------- 5. update_host: 태그 · 접속 대상 대기 중 변경

    private static readonly Guid VaultA = Guid.NewGuid(), VaultB = Guid.NewGuid(), JumpA = Guid.NewGuid();

    private static HostEntry Host() => new()
    {
        Protocol = Protocol.Ssh, Address = "10.0.0.1", Port = 22, Label = "web", Group = "g1", Username = "ops", VaultId = VaultA, JumpHostId = JumpA,
        Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["env"] = "dev", ["team"] = "a" },
    };

    private static string C(string label) => $"{label}: a → b";

    [Fact]
    public void 요청이_바꾸는_태그_키의_값이_대기_중_달라졌으면_취소()
    {
        var snapshot = Host();
        var current = Host();
        current.Tags!["env"] = "prod";   // 다른 경로가 같은 키를 바꿈
        Assert.Equal(new[] { "태그 env" }, McpHostRules.StaleFields(snapshot, current, new[] { C("태그 env") }));
    }

    [Fact]
    public void 다른_태그_키가_바뀐_것은_무시하고_대기_중_새로_생긴_키도_본다()
    {
        var snapshot = Host();
        var current = Host();
        current.Tags!["team"] = "b";                                  // 요청과 무관한 키
        Assert.Empty(McpHostRules.StaleFields(snapshot, current, new[] { C("태그 env") }));
        current.Tags["new"] = "1";                                    // 요청이 같은 키를 새로 만들려는데 그사이 생김
        Assert.Equal(new[] { "태그 new" }, McpHostRules.StaleFields(snapshot, current, new[] { "태그 new: 없음 → 2" }));
        current.Tags.Remove("env");                                   // 지우려는 키가 그사이 사라짐
        Assert.Equal(new[] { "태그 env" }, McpHostRules.StaleFields(snapshot, current, new[] { "태그 env: dev → 없음" }));
    }

    [Fact]
    public void 태그_키_이름은_대소문자를_구분하지_않는다()
    {
        var snapshot = Host();
        var current = Host();
        current.Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ENV"] = "prod", ["team"] = "a" };
        Assert.Single(McpHostRules.StaleFields(snapshot, current, new[] { C("태그 env") }));
    }

    [Theory]
    [InlineData(McpHostRules.UsernameLabel)]
    [InlineData(McpHostRules.VaultLabel)]
    [InlineData(McpHostParity.PasswordLabel)]
    [InlineData(McpHostParity.KeyPathLabel)]
    [InlineData(McpHostRules.JumpLabel)]
    [InlineData(McpHostRules.GatewayLabel)]
    [InlineData(McpHostRules.NlaLabel)]
    public void 접속_대상이_대기_중_바뀌었으면_접속_대상을_건드리지_않는_계정_경로_변경도_취소(string label)
    {
        foreach (var move in new Action<HostEntry>[] { h => h.Address = "10.9.9.9", h => h.Port = 2200, h => h.Protocol = Protocol.Rdp })
        {
            var snapshot = Host();
            var current = Host();
            move(current);
            Assert.Equal(new[] { "접속 대상(프로토콜·주소·포트)" }, McpHostRules.StaleFields(snapshot, current, new[] { C(label) }));
        }
    }

    [Theory]
    [InlineData(McpHostRules.NameLabel)]
    [InlineData(McpHostRules.GroupLabel)]
    [InlineData(McpHostRules.FavoriteLabel)]
    [InlineData(McpHostRules.PublicIpLabel)]
    [InlineData(McpHostRules.UsePublicIpLabel)]
    [InlineData(McpHostRules.ForwardsLabel)]
    [InlineData(McpHostRules.AnswersLabel)]
    public void 접속_대상이_바뀌어도_접속_대상과_무관한_변경은_통과(string label)
    {
        var snapshot = Host();
        var current = Host();
        current.Address = "10.9.9.9";
        Assert.Empty(McpHostRules.StaleFields(snapshot, current, new[] { C(label) }));
    }

    [Fact]
    public void 접속_대상이_그대로면_계정_경로_변경은_통과()
    {
        Assert.Empty(McpHostRules.StaleFields(Host(), Host(), new[] { C(McpHostRules.UsernameLabel), C(McpHostRules.VaultLabel), C(McpHostRules.JumpLabel) }));
    }

    // ---------------------------------------------------------------- 6. 반영 뒤 원본의 최종 프로토콜 기준으로 프로토콜 전용 값 정리

    [Fact]
    public void 원본이_RDP_가_되어_있으면_요청이_점프_서버를_넣어도_정리한다()
    {
        // 요청 시점 사본은 SSH. 승인 대기 중 원본이 RDP 로 바뀌었다 (요청은 접속 대상을 건드리지 않고 점프 서버만 바꿈)
        var original = Host();
        original.Protocol = Protocol.Rdp; original.Port = 3389;
        var copy = Host();
        copy.JumpHostId = Guid.NewGuid();
        var kept = McpHostRules.ApplyChanges(original, copy, new[] { C(McpHostRules.JumpLabel) }, copy.Tags, null, null);
        Assert.Null(original.JumpHostId);
        Assert.NotEmpty(kept);
    }

    [Fact]
    public void 원본이_SSH_가_되어_있으면_게이트웨이_NLA_를_정리한다()
    {
        var original = Host();                                          // SSH
        original.JumpHostId = null;
        var copy = Host();
        copy.JumpHostId = null; copy.Protocol = Protocol.Rdp; copy.Port = 3389; copy.RdpGateway = "gw.example.com"; copy.RdpDisableNla = true;
        var kept = McpHostRules.ApplyChanges(original, copy, new[] { C(McpHostRules.GatewayLabel), C(McpHostRules.NlaLabel) }, copy.Tags, null, null);
        Assert.Equal(Protocol.Ssh, original.Protocol);                  // 접속 대상은 요청이 바꾸지 않았다
        Assert.Null(original.RdpGateway);
        Assert.False(original.RdpDisableNla);
        Assert.NotEmpty(kept);
    }

    [Fact]
    public void SSH_원본은_SSH_전용_값을_RDP_원본은_RDP_전용_값을_그대로_둔다()
    {
        var ssh = Host();
        var sshCopy = Host(); sshCopy.Label = "web2";
        var kept = McpHostRules.ApplyChanges(ssh, sshCopy, new[] { C(McpHostRules.NameLabel) }, sshCopy.Tags, null, null);
        Assert.Equal(JumpA, ssh.JumpHostId);
        Assert.Empty(kept);

        var rdp = new HostEntry { Protocol = Protocol.Rdp, Address = "h", Port = 3389, RdpGateway = "gw.example.com", RdpDisableNla = true };
        var rdpCopy = rdp.Clone(); rdpCopy.Label = "x";
        kept = McpHostRules.ApplyChanges(rdp, rdpCopy, new[] { C(McpHostRules.NameLabel) }, null, null, null);
        Assert.Equal("gw.example.com", rdp.RdpGateway);
        Assert.True(rdp.RdpDisableNla);
        Assert.Empty(kept);
    }

    // ---------------------------------------------------------------- 7. 라벨 상수 한곳

    [Fact]
    public void 라벨_목록에_빠진_것도_겹친_것도_없다()
    {
        Assert.Equal(AllLabelsExpected().OrderBy(x => x), McpHostRules.AllLabels.OrderBy(x => x));
        Assert.Equal(McpHostRules.AllLabels.Count, McpHostRules.AllLabels.Distinct().Count());
        // 라벨은 "라벨:" 머리말로 비교하므로 한 라벨이 다른 라벨의 앞부분이면 안 된다 ("포트" 와 "포트 포워딩" 은 ':' 가 붙어 구분됨)
        foreach (var a in McpHostRules.AllLabels)
            foreach (var b in McpHostRules.AllLabels.Where(x => x != a))
                Assert.False((b + ":").StartsWith(a + ":", StringComparison.Ordinal), $"{a} / {b}");
    }

    private static IEnumerable<string> AllLabelsExpected() => new[]
    {
        McpHostRules.ProtocolLabel, McpHostRules.AddressLabel, McpHostRules.PortLabel, McpHostRules.NameLabel, McpHostRules.GroupLabel,
        McpHostRules.UsernameLabel, McpHostRules.PublicIpLabel, McpHostRules.UsePublicIpLabel, McpHostRules.VaultLabel, McpHostRules.FavoriteLabel,
        McpHostRules.JumpLabel, McpHostRules.GatewayLabel, McpHostRules.NlaLabel,
        McpHostRules.ForwardsLabel, McpHostParity.PasswordLabel, McpHostParity.KeyPathLabel, McpHostRules.AnswersLabel,
    };
}
