using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>독립 검증에서 나온 MCP 발견(update_host 반영 누락·대기 중 변경 덮어쓰기, PowerShell Get- 출력 매개변수, 터미널 입력·배너 정리 등)</summary>
public class Audit8McpFix2Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);
    private static bool ReadOnly(string t) => ReadOnlyCommands.IsReadOnly(t, CommandShell.Sh);

    // ---------------------------------------------------------------- 1. update_host 반영 (McpHostRules.ApplyChanges)

    private static readonly Guid JumpA = Guid.NewGuid(), JumpB = Guid.NewGuid(), VaultA = Guid.NewGuid(), VaultB = Guid.NewGuid();

    /// <summary>모든 필드에 값이 있는 SSH 호스트</summary>
    private static HostEntry Full() => new()
    {
        Protocol = Protocol.Ssh, Address = "10.0.0.1", Port = 22, Label = "web", Group = "g1", Username = "ops",
        PublicIp = "1.2.3.4", UsePublicIp = false, VaultId = VaultA, Favorite = false, JumpHostId = JumpA,
        RdpGateway = null, RdpDisableNla = false, KeyPath = @"C:\k\id", ProtectedPassword = "pw",
        PromptAnswers = new Dictionary<string, string> { ["otp"] = "1" },
        Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["env"] = "dev", ["keep"] = "x" },
        PortForwards = new List<PortForwardRule> { new() { LocalPort = 15432, TargetPort = 5432 } },
    };

    /// <summary>update_host 의 한 줄 변경 항목 ("라벨: 이전 → 이후")</summary>
    private static string C(string label) => $"{label}: a → b";

    // 값 필드를 비교·반영하는 라벨 목록은 McpHostRules.ScalarLabels 한곳 (태그는 "태그 키", 규칙·비밀번호·키 경로·기억한 답은 McpHostRules.OtherLabels).
    // ApplyHostArgs 의 Note 라벨은 McpHostRules 의 같은 상수를 쓴다
    public static IEnumerable<object[]> ScalarLabelData => McpHostRules.ScalarLabels.Select(l => new object[] { l });

    /// <summary>label 하나만 changes 에 두고, 사본은 모든 필드를 바꿔 둔다 — 그 라벨의 필드만 원본에 반영돼야 한다</summary>
    [Theory]
    [MemberData(nameof(ScalarLabelData))]
    public void changes_에_있는_라벨은_그_필드만_원본에_반영된다(string label)
    {
        var original = Full();
        var copy = Full();
        copy.Protocol = Protocol.Rdp; copy.Address = "10.0.0.2"; copy.Port = 3389; copy.Label = "web2"; copy.Group = "g2"; copy.Username = "root";
        copy.PublicIp = "5.6.7.8"; copy.UsePublicIp = true; copy.VaultId = VaultB; copy.Favorite = true; copy.JumpHostId = JumpB;
        copy.RdpGateway = "gw.example.com"; copy.RdpDisableNla = true;
        copy.PortForwards = null;   // ApplyChanges 가 아니라 원본의 프로토콜(아래)에 따라 정리되는지 보기 위해 사본은 비워 둔다

        // RD 게이트웨이·NLA 는 RDP 전용 — SSH 원본이면 반영한 뒤 최종 프로토콜 기준 정리로 지워지므로 이 두 라벨은 RDP 원본으로 본다
        var rdpOnly = label is McpHostRules.GatewayLabel or McpHostRules.NlaLabel;
        if (rdpOnly) { original.Protocol = Protocol.Rdp; original.Port = 3389; original.JumpHostId = null; original.PortForwards = null; }

        McpHostRules.ApplyChanges(original, copy, new[] { C(label) }, copy.Tags, original.ProtectedPassword, original.KeyPath);

        var expected = Full();
        if (rdpOnly) { expected.Protocol = Protocol.Rdp; expected.Port = 3389; expected.JumpHostId = null; expected.PortForwards = null; }
        switch (label)
        {
            case McpHostRules.ProtocolLabel: case McpHostRules.AddressLabel: case McpHostRules.PortLabel:   // 접속 대상은 한 묶음
                expected.Protocol = Protocol.Rdp; expected.Address = "10.0.0.2"; expected.Port = 3389;
                expected.PortForwards = null;   // SSH 가 아니면 포워딩 규칙도 지운다
                expected.JumpHostId = null;     // 반영한 뒤 최종 프로토콜 기준 정리: SSH 가 아니면 점프 서버도 지운다
                break;
            case McpHostRules.NameLabel: expected.Label = "web2"; break;
            case McpHostRules.GroupLabel: expected.Group = "g2"; break;
            case McpHostRules.UsernameLabel: expected.Username = "root"; break;
            case McpHostRules.PublicIpLabel: expected.PublicIp = "5.6.7.8"; break;
            case McpHostRules.UsePublicIpLabel: expected.UsePublicIp = true; break;
            case McpHostRules.VaultLabel: expected.VaultId = VaultB; break;
            case McpHostRules.FavoriteLabel: expected.Favorite = true; break;
            case McpHostRules.JumpLabel: expected.JumpHostId = JumpB; break;
            case McpHostRules.GatewayLabel: expected.RdpGateway = "gw.example.com"; break;
            case McpHostRules.NlaLabel: expected.RdpDisableNla = true; break;
        }
        AssertSameFields(expected, original);
    }

    [Fact]
    public void 모든_라벨을_한_번에_바꾸면_원본이_사본과_같아진다()
    {
        // 즐겨찾기 + 다른 항목 (점프·게이트웨이·NLA 는 SSH/RDP 별로 나눠 두 번)
        var original = Full();
        var copy = Full();
        copy.Address = "10.0.0.2"; copy.Port = 2222; copy.Label = "web2"; copy.Group = "g2"; copy.Username = "root";
        copy.PublicIp = "5.6.7.8"; copy.UsePublicIp = true; copy.VaultId = VaultB; copy.Favorite = true; copy.JumpHostId = JumpB;
        copy.ProtectedPassword = null; copy.KeyPath = null; copy.PromptAnswers = null;
        copy.Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["env"] = "prod", ["new"] = "1", ["keep"] = "x" };
        var changes = new[]
        {
            C("주소"), C("포트"), C("이름"), C("그룹"), C("사용자명"), C("공인 IP"), C("공인 IP 로 접속"), C("Vault 계정"), C(McpHostRules.FavoriteLabel),
            C(McpHostRules.JumpLabel), C(McpHostParity.PasswordLabel), C(McpHostParity.KeyPathLabel), C(McpHostRules.AnswersLabel),
            C(McpHostRules.TagLabel + " env"), C(McpHostRules.TagLabel + " new"),
        };
        var kept = McpHostRules.ApplyChanges(original, copy, changes, Full().Tags, "pw", @"C:\k\id");
        Assert.Empty(kept);
        AssertSameFields(copy, original);
        Assert.Equal("prod", original.Tags!["env"]);
        Assert.Equal("1", original.Tags["new"]);
        Assert.Equal("x", original.Tags["keep"]);

        var rdpOrig = new HostEntry { Protocol = Protocol.Rdp, Address = "h", Port = 3389, RdpGateway = "a.example.com", RdpDisableNla = false };
        var rdpCopy = rdpOrig.Clone();
        rdpCopy.RdpGateway = null; rdpCopy.RdpDisableNla = true;
        McpHostRules.ApplyChanges(rdpOrig, rdpCopy, new[] { C(McpHostRules.GatewayLabel), C(McpHostRules.NlaLabel) }, null, null, null);
        Assert.Null(rdpOrig.RdpGateway);
        Assert.True(rdpOrig.RdpDisableNla);
    }

    [Fact]
    public void SSH_에서_RDP_로_바꾸면_프로토콜_전용_값_정리가_원본에_반영된다()
    {
        var original = Full();
        original.Port = 22;
        var copy = original.Clone();
        // ApplyHostArgs 가 프로토콜을 바꿀 때 남기는 변경 항목과 같은 사본 상태: 점프·키 경로·포워딩이 정리되고 기본 포트가 따라감
        copy.Protocol = Protocol.Rdp; copy.Port = 3389; copy.JumpHostId = null; copy.KeyPath = null; copy.PortForwards = null;
        var changes = new[] { C("프로토콜"), C("포트"), C(McpHostRules.JumpLabel), C(McpHostParity.KeyPathLabel), C(McpHostRules.ForwardsLabel) };
        McpHostRules.ApplyChanges(original, copy, changes, Full().Tags, "pw", @"C:\k\id");
        Assert.Equal(Protocol.Rdp, original.Protocol);
        Assert.Equal(3389, original.Port);
        Assert.Null(original.JumpHostId);     // 승인 창에 "점프 서버 → 없음" 으로 보인 값
        Assert.Null(original.KeyPath);
        Assert.Null(original.PortForwards);
    }

    [Fact]
    public void RDP_에서_SSH_로_바꾸면_게이트웨이_NLA_정리가_반영된다()
    {
        var original = new HostEntry { Protocol = Protocol.Rdp, Address = "h", Port = 3389, RdpGateway = "gw.example.com", RdpDisableNla = true };
        var copy = original.Clone();
        copy.Protocol = Protocol.Ssh; copy.Port = 22; copy.RdpGateway = null; copy.RdpDisableNla = false;
        McpHostRules.ApplyChanges(original, copy, new[] { C("프로토콜"), C("포트"), C(McpHostRules.GatewayLabel), C(McpHostRules.NlaLabel) }, null, null, null);
        Assert.Equal(Protocol.Ssh, original.Protocol);
        Assert.Null(original.RdpGateway);
        Assert.False(original.RdpDisableNla);
    }

    [Fact]
    public void 즐겨찾기를_다른_항목과_함께_바꿔도_반영된다()
    {
        var original = Full();
        var copy = original.Clone();
        copy.Favorite = true; copy.Label = "web2";
        McpHostRules.ApplyChanges(original, copy, new[] { C("이름"), C(McpHostRules.FavoriteLabel) }, original.Tags, null, null);
        Assert.True(original.Favorite);
        Assert.Equal("web2", original.Label);
    }

    [Fact]
    public void 요청에_없는_필드는_대기_중_바뀐_값을_유지한다()
    {
        var original = Full();
        var copy = original.Clone();          // 요청 시점 사본
        copy.Label = "web2";
        original.Group = "moved-while-waiting"; original.Favorite = true; original.JumpHostId = JumpB;   // 승인 대기 중 다른 경로가 바꿈
        McpHostRules.ApplyChanges(original, copy, new[] { C("이름") }, original.Tags, null, null);
        Assert.Equal("web2", original.Label);
        Assert.Equal("moved-while-waiting", original.Group);
        Assert.True(original.Favorite);
        Assert.Equal(JumpB, original.JumpHostId);
    }

    [Fact]
    public void 대기_중_새로_저장된_비밀번호와_키_경로는_지우지_않는다()
    {
        var original = Full();
        var copy = original.Clone();
        copy.ProtectedPassword = null; copy.KeyPath = null;
        original.ProtectedPassword = "new-pw"; original.KeyPath = @"C:\k\new";
        var kept = McpHostRules.ApplyChanges(original, copy, new[] { C(McpHostParity.PasswordLabel), C(McpHostParity.KeyPathLabel) }, original.Tags, "pw", @"C:\k\id");
        Assert.Equal(2, kept.Count);
        Assert.Equal("new-pw", original.ProtectedPassword);
        Assert.Equal(@"C:\k\new", original.KeyPath);
    }

    private static void AssertSameFields(HostEntry expected, HostEntry actual)
    {
        Assert.Equal(expected.Protocol, actual.Protocol);
        Assert.Equal(expected.Address, actual.Address);
        Assert.Equal(expected.Port, actual.Port);
        Assert.Equal(expected.Label, actual.Label);
        Assert.Equal(expected.Group, actual.Group);
        Assert.Equal(expected.Username, actual.Username);
        Assert.Equal(expected.PublicIp, actual.PublicIp);
        Assert.Equal(expected.UsePublicIp, actual.UsePublicIp);
        Assert.Equal(expected.VaultId, actual.VaultId);
        Assert.Equal(expected.Favorite, actual.Favorite);
        Assert.Equal(expected.JumpHostId, actual.JumpHostId);
        Assert.Equal(expected.RdpGateway, actual.RdpGateway);
        Assert.Equal(expected.RdpDisableNla, actual.RdpDisableNla);
        Assert.Equal(expected.KeyPath, actual.KeyPath);
        Assert.Equal(expected.ProtectedPassword, actual.ProtectedPassword);
        Assert.Equal(expected.PromptAnswers?.Count, actual.PromptAnswers?.Count);
        Assert.Equal(expected.PortForwards?.Count, actual.PortForwards?.Count);
    }

    // ---------------------------------------------------------------- 2. 승인 대기 중 같은 필드가 바뀐 경우 (StaleFields)

    [Theory]
    [InlineData("주소")]
    [InlineData("포트")]
    [InlineData("프로토콜")]
    public void 접속_대상_하나만_요청해도_셋_중_하나가_대기_중_바뀌면_취소(string label)
    {
        var snapshot = Full();
        var current = Full();
        current.Address = "10.9.9.9";   // 다른 승인·클라우드 동기화가 바꿈
        Assert.Single(McpHostRules.StaleFields(snapshot, current, new[] { C(label) }));
        current = Full(); current.Port = 2200;
        Assert.Single(McpHostRules.StaleFields(snapshot, current, new[] { C(label) }));
        current = Full(); current.Protocol = Protocol.Rdp;
        Assert.Single(McpHostRules.StaleFields(snapshot, current, new[] { C(label) }));
    }

    [Fact]
    public void 대기_중_바뀐_값이_없거나_요청과_무관한_필드면_통과()
    {
        var snapshot = Full();
        Assert.Empty(McpHostRules.StaleFields(snapshot, Full(), new[] { C("주소"), C("이름") }));
        var current = Full(); current.Group = "other"; current.Favorite = true;
        Assert.Empty(McpHostRules.StaleFields(snapshot, current, new[] { C("주소") }));   // 요청이 건드리지 않는 필드
        Assert.Equal(new[] { "그룹" }, McpHostRules.StaleFields(snapshot, current, new[] { C("그룹") }));
    }

    [Fact]
    public void 모든_스칼라_라벨은_대기_중_변경을_감지한다()
    {
        foreach (var label in McpHostRules.ScalarLabels.Where(l => l is not (McpHostRules.ProtocolLabel or McpHostRules.AddressLabel or McpHostRules.PortLabel)))
        {
            var snapshot = Full();
            var current = Full();
            switch (label)
            {
                case McpHostRules.NameLabel: current.Label = "x"; break;
                case McpHostRules.GroupLabel: current.Group = "x"; break;
                case McpHostRules.UsernameLabel: current.Username = "x"; break;
                case McpHostRules.PublicIpLabel: current.PublicIp = "9.9.9.9"; break;
                case McpHostRules.UsePublicIpLabel: current.UsePublicIp = true; break;
                case McpHostRules.VaultLabel: current.VaultId = VaultB; break;
                case McpHostRules.FavoriteLabel: current.Favorite = true; break;
                case McpHostRules.JumpLabel: current.JumpHostId = JumpB; break;
                case McpHostRules.GatewayLabel: current.RdpGateway = "gw"; break;
                case McpHostRules.NlaLabel: current.RdpDisableNla = true; break;
                default: throw new InvalidOperationException(label);
            }
            var expected = label is McpHostRules.PublicIpLabel or McpHostRules.UsePublicIpLabel or McpHostRules.JumpLabel or McpHostRules.GatewayLabel
                ? new[] { "접속 대상(프로토콜·주소·포트)", label }
                : new[] { label };
            Assert.Equal(expected, McpHostRules.StaleFields(snapshot, current, new[] { C(label) }));
        }
    }

    // ---------------------------------------------------------------- 4. PowerShell Get-/Select- 동사 허용에서 새는 cmdlet

    [Theory]
    [InlineData("Get-WindowsUpdateLog -LogPath C:\\Windows\\System32\\x.ps1")]
    [InlineData("Get-WindowsUpdateLog")]
    [InlineData("Get-GPOReport -All -ReportType Html -Path C:\\x.html")]
    [InlineData("Get-GPResultantSetOfPolicy -ReportType Html -Path C:\\x.html")]
    [InlineData("Get-StorageDiagnosticInfo -DestinationPath C:\\x")]
    [InlineData("Get-NetView -OutputDirectory C:\\x")]
    [InlineData("Get-Certificate -Template WebServer -CertStoreLocation Cert:\\LocalMachine\\My")]
    [InlineData("Select-AzSubscription -SubscriptionId x")]
    [InlineData("Select-AzContext x")]
    [InlineData("Get-Cluster evil")]
    [InlineData("Get-RDUserSession -ConnectionBroker evil.example.com")]
    [InlineData("Get-RDUserSession")]
    [InlineData("Get-ClusterNode -Cluster evil")]
    // 일반 규칙: 알려지지 않은 Get-* 에 출력·경로 매개변수 (약어 포함)
    [InlineData("Get-Foo -Path C:\\x")]
    [InlineData("Get-Foo -LogPath C:\\x")]
    [InlineData("Get-Foo -lo C:\\x")]
    [InlineData("Get-Foo -Pa C:\\x")]
    [InlineData("Get-Foo -DestinationPath C:\\x")]
    [InlineData("Get-Foo -Dest C:\\x")]
    [InlineData("Get-Foo -OutputDirectory C:\\x")]
    [InlineData("Get-Foo -OutFile C:\\x")]
    [InlineData("Get-Foo -FilePath C:\\x")]
    [InlineData("Get-Foo -Path:C:\\x")]
    [InlineData("Get-Process | Get-Foo -Path C:\\x")]
    public void PowerShell_파일을_쓰거나_외부로_인증하는_Get_Select_는_거부(string cmd) => Assert.False(Ps(cmd));

    [Theory]
    [InlineData("Get-Content -Path C:\\Windows\\Logs\\x.log")]
    [InlineData("Get-Content C:\\x.log -TotalCount 20")]
    [InlineData("Get-ChildItem -Path C:\\ -Recurse")]
    [InlineData("Get-ChildItem -Path C:\\Windows -Filter *.log")]
    [InlineData("Get-Item -Path C:\\Windows")]
    [InlineData("Get-FileHash -Path C:\\x.exe")]
    [InlineData("Test-Path -Path C:\\x")]
    [InlineData("Get-Process | Sort-Object CPU -Descending | Select-Object -First 5")]
    [InlineData("Get-Process | Sort-Object -Descending CPU")]
    [InlineData("Get-Service | Where-Object { $_.Status -eq 'Running' } | Select-Object Name")]
    [InlineData("Get-Process -Name svchost")]
    [InlineData("Get-NetTCPConnection -State Listen")]
    [InlineData("Get-CimInstance Win32_Process -Property Name")]
    public void PowerShell_정상_조회는_허용(string cmd) => Assert.True(Ps(cmd));

    // ---------------------------------------------------------------- 5. send_to_terminal 비ASCII

    [Theory]
    [InlineData("ls \u012E")]               // U+012E — C 로캘 readline 에서 M-. 등으로 해석될 수 있는 비ASCII
    [InlineData("ls -la \u00AE")]
    [InlineData("ls 한글")]
    [InlineData("ls \u200Bx")]
    [InlineData("ls\t-l")]
    [InlineData("ls\nrm x")]
    [InlineData("ls \u001b[D")]
    [InlineData("ls \u007f")]
    public void 터미널_입력은_인쇄_가능한_ASCII_만_자동_승인(string text) =>
        Assert.False(McpHelpers.CanAutoApproveTerminalInput(true, text, true, true, _ => true));

    [Theory]
    [InlineData("ls -la /var/log", true)]
    [InlineData("ls -la /var/log\n", true)]      // 끝의 줄바꿈 하나는 Enter 와 같다
    [InlineData("ls -la /var/log\r\n", true)]
    [InlineData("ls -la\n\n", false)]
    [InlineData("echo '~!@#$%^&*()_+{}|:\"<>?'", true)]
    public void 터미널_입력_끝의_줄바꿈만_허용(string text, bool expected) =>
        Assert.Equal(expected, McpHelpers.CanAutoApproveTerminalInput(true, text, true, true, ReadOnly));

    [Fact]
    public void run_command_경로도_비ASCII_는_승인_창으로()
    {
        // 바뀜(Audit8PsGrammar2Tests): 보이지 않는 글자(U+00AD 등)가 PowerShell 매개변수 이름·ipconfig 에서 무시돼 판별기와 실행이 갈리므로
        // 셸 종류와 무관하게 ASCII 가 아닌 글자가 든 명령은 자동 승인하지 않는다 (한글 검색어도 승인 창으로 간다)
        Assert.False(Sh("echo 한글"));
        Assert.True(Sh("echo hello"));
    }

    // ---------------------------------------------------------------- 6. cmd 변수 허용 목록

    [Theory]
    [InlineData("echo %ERRORLEVEL%")]
    [InlineData("echo %RANDOM%")]
    [InlineData("echo %COMPUTERNAME%")]
    public void cmd_숫자_날짜_변수는_허용(string cmd) => Assert.True(Cmd(cmd));

    [Theory]
    [InlineData("echo %CD%")]
    [InlineData("dir %APPDATA%")]
    [InlineData("dir %LOCALAPPDATA%")]
    public void cmd_폴더_사용자_이름이_들어가는_변수는_승인(string cmd) => Assert.False(Cmd(cmd));

    [Theory]
    [InlineData("echo %PATH%")]
    [InlineData("echo %TEMP%")]
    [InlineData("echo %TMP%")]
    [InlineData("echo %USERPROFILE%")]
    [InlineData("echo %HOMEPATH%")]
    [InlineData("echo %USERNAME%")]
    public void cmd_사용자가_값을_정할_수_있는_변수는_거부(string cmd) => Assert.False(Cmd(cmd));

    // ---------------------------------------------------------------- 8. test_connection 배너

    [Fact]
    public void 배너는_80자로_자르고_ASCII_외에는_물음표()
    {
        Assert.Equal("SSH-2.0-OpenSSH_9.6", McpHelpers.SanitizeBanner("SSH-2.0-OpenSSH_9.6"));
        Assert.Equal("SSH-2.0-x?y??", McpHelpers.SanitizeBanner("SSH-2.0-x\u0001y\u00e9한"));
        Assert.Equal("a?b", McpHelpers.SanitizeBanner("a\u202eb"));
        var longBanner = "SSH-2.0-" + new string('A', 200);
        Assert.Equal(80, McpHelpers.SanitizeBanner(longBanner).Length);
        Assert.Equal("", McpHelpers.SanitizeBanner(""));
    }
}
