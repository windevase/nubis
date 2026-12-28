using System;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit16ClaudeMcpTests
{
    private static bool Ps(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell);
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);

    private static HostEntry Host() => new()
    {
        Label = "web-1",
        Protocol = Protocol.Ssh,
        Address = "10.0.0.10",
        PublicIp = "203.0.113.10",
        Port = 22,
        Username = "ubuntu",
        SshBannerOs = SshServerOs.Unix,
        OsDistro = "ubuntu",
        Os = "Ubuntu 22.04",
    };

    private static KubeconfigDoc Doc(string yaml) => Kubeconfig.Load(yaml);

    // =================== CLAUDE-01: PowerShell bypasses ===================

    [Theory]
    [InlineData("Get-Content -PSPath C:\\Windows\\win.ini")]
    [InlineData("Get-Content -lp C:\\Users\\a\\.ssh\\id_rsa")]
    [InlineData("Get-Content -UnknownFlag C:\\Windows\\Logs\\a.log")]
    [InlineData("Get-Content -Raw:foo C:\\Windows\\Logs\\a.log")]
    [InlineData("Get-Content")]
    [InlineData("Get-ChildItem -PSPath C:\\Users\\a\\.ssh | Select-String foo")]
    [InlineData("Get-ChildItem -lp C:\\Users\\a\\.ssh | Select-String foo")]
    [InlineData("Get-ItemProperty -lp C:\\Windows\\win.ini | Select-String foo")]
    [InlineData("Get-WinEvent -MaxEvents 1, C:\\secret.evtx")]
    public void CLAUDE01_거부_PowerShell_우회(string cmd)
    {
        Assert.False(Ps(cmd), $"거부되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("Get-Content -UseTx C:\\Windows\\Logs\\a.log")]
    [InlineData("Get-Content -PSPath C:\\Windows\\Logs\\a.log")]
    [InlineData("Get-Content -lp C:\\Windows\\Logs\\a.log")]
    [InlineData("Get-WinEvent -LogName Application -MaxEvents 5")]
    public void CLAUDE01_허용_PowerShell_정상(string cmd)
    {
        Assert.True(Ps(cmd), $"허용되어야 함: {cmd}");
    }

    // =================== CLAUDE-02: TempDataDir protection ===================

    [Fact]
    public void CLAUDE02_DenyRules_임시폴더_차단()
    {
        var rules = ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis");
        var tempRule = ClaudeGuard.ToRulePath(ClaudeGuard.TempDataDir);
        Assert.NotNull(tempRule);
        Assert.Contains($"Read({tempRule}/**)", rules);
        Assert.Contains($"Edit({tempRule}/**)", rules);
        Assert.Contains("Bash(*sftp-edit*)", rules);
        Assert.Contains("PowerShell(*sftp-edit*)", rules);
        Assert.Contains("Bash(*Nubis/sftp*)", rules);
        Assert.Contains(@"Bash(*Nubis\sftp*)", rules);
        Assert.Contains("PowerShell(*Nubis/sftp*)", rules);
        Assert.Contains(@"PowerShell(*Nubis\sftp*)", rules);
    }

    [Fact]
    public void CLAUDE02_업로드_가져오기_인증파일_임시폴더_차단()
    {
        var file = Path.Combine(ClaudeGuard.TempDataDir, "sftp-edit", "secret.conf");
        var dataDir = @"C:\Users\a\AppData\Roaming\Nubis";
        var sshDir = @"C:\Users\a\.ssh";
        Assert.NotNull(McpHelpers.BlockedUploadReason(file, dataDir));
        Assert.NotNull(McpImport.BlockedPathReason(file, dataDir, null, sshDir, allowSshDir: false));
        Assert.NotNull(McpK8sRules.BlockedReferencedFile(file, dataDir, null, sshDir));
    }

    // =================== CKI-01: McpK8sRules exec & auth-provider ===================

    [Theory]
    [InlineData(@"\??\C:\Windows\System32\drivers\etc\hosts")]
    [InlineData("/??/C:/Windows/System32/drivers/etc/hosts")]
    [InlineData(@"\\evil\share\tool.exe")]
    [InlineData("file:///C:/Windows/win.ini")]
    public void CKI01_IsUncDeviceOrFileUrl_거부(string v)
    {
        Assert.True(McpK8sRules.IsUncDeviceOrFileUrl(v));
    }

    [Fact]
    public void CKI01_ExecBlocked_command_args_authProvider()
    {
        var badCmd = Doc("""
            apiVersion: v1
            kind: Config
            clusters: [{ name: c, cluster: { server: https://k.example } }]
            contexts: [{ name: k, context: { cluster: c, user: u } }]
            users: [{ name: u, user: { exec: { command: "\\\\evil\\share\\p.exe" } } }]
            """);
        Assert.NotNull(McpK8sRules.ExecBlocked(badCmd, "k"));

        var badArg = Doc("""
            apiVersion: v1
            kind: Config
            clusters: [{ name: c, cluster: { server: https://k.example } }]
            contexts: [{ name: k, context: { cluster: c, user: u } }]
            users: [{ name: u, user: { exec: { command: "tool.exe", args: ["/??/C:/secret"] } } }]
            """);
        Assert.NotNull(McpK8sRules.ExecBlocked(badArg, "k"));

        var badAp = Doc("""
            apiVersion: v1
            kind: Config
            clusters: [{ name: c, cluster: { server: https://k.example } }]
            contexts: [{ name: k, context: { cluster: c, user: u } }]
            users: [{ name: u, user: { auth-provider: { name: gcp, config: { cmd-path: "file:///C:/x.exe" } } } }]
            """);
        Assert.NotNull(McpK8sRules.ExecBlocked(badAp, "k"));

        var longArgs = new string('a', 320);
        var longAp = Doc($$"""
            apiVersion: v1
            kind: Config
            clusters: [{ name: c, cluster: { server: https://k.example } }]
            contexts: [{ name: k, context: { cluster: c, user: u } }]
            users: [{ name: u, user: { auth-provider: { name: gcp, config: { cmd-args: "{{longArgs}}" } } } }]
            """);
        Assert.NotNull(McpK8sRules.ExecBlocked(longAp, "k"));
    }

    // =================== CLAUDE-03: OS detection & POSIX allowlist ===================

    [Theory]
    [InlineData("윈도우 2022", true)]
    [InlineData("Win 2022", true)]
    [InlineData("Win10", true)]
    [InlineData("Win11", true)]
    [InlineData("WinServer", true)]
    [InlineData("WinNT", true)]
    [InlineData("WinSSHD", true)]
    [InlineData("MS-Win", true)]
    [InlineData("darwin", false)]
    [InlineData("twin", false)]
    [InlineData("windowing", false)]
    public void CLAUDE03_IsWindowsOs_토큰_판별(string os, bool expected)
    {
        Assert.Equal(expected, McpHelpers.IsWindowsOs(os));
    }

    [Theory]
    [InlineData("-", true)]
    [InlineData("N/A", true)]
    [InlineData("Unknown", true)]
    [InlineData("미상", true)]
    [InlineData("Cisco IOS", true)]
    [InlineData("Windows Server 2022", true)]
    [InlineData("Ubuntu 22.04", false)]
    [InlineData("Linux/UNIX", false)]
    [InlineData("FreeBSD 14", false)]
    [InlineData("macOS 14", false)]
    [InlineData("darwin", false)]
    [InlineData("리눅스", false)]
    public void CLAUDE03_ShellNotKnownSh_양성_POSIX(string os, bool expected)
    {
        Assert.Equal(expected, McpHelpers.ShellNotKnownSh(os));
        Assert.Equal(expected, McpHelpers.ShellNotKnownSh(os, bannerOs: null));
    }

    [Fact]
    public void CLAUDE03_Unknown_OS_배너가_unix_sh_면_허용()
    {
        Assert.False(McpHelpers.ShellNotKnownSh("Unknown", SshServerOs.Unix));
        Assert.False(McpHelpers.ShellNotKnownSh("-", SshServerOs.Unix));
        Assert.True(McpHelpers.ShellNotKnownSh("Win10", SshServerOs.Unix));
    }

    // =================== CLAUDE-04 + UI-01 cascade ===================

    [Fact]
    public void CLAUDE04_StaleFields_route_and_cred_changes()
    {
        var actions = new Action<HostEntry>[]
        {
            h => h.PublicIp = "203.0.113.99",
            h => h.UsePublicIp = true,
            h => h.JumpHostId = Guid.NewGuid(),
            h => h.RdpGateway = "gw.example.com",
        };
        foreach (var move in actions)
        {
            var snap = Host();
            var cur = Host();
            move(cur);
            Assert.Contains("접속 대상(프로토콜·주소·포트)", McpHostRules.StaleFields(snap, cur, new[] { $"{McpHostRules.UsernameLabel}: a → b" }));
        }

        var credActions = new Action<HostEntry>[]
        {
            h => h.VaultId = Guid.NewGuid(),
            h => h.ProtectedPassword = "enc",
            h => h.KeyPath = @"C:\k.pem",
            h => h.Username = "other",
        };
        foreach (var move in credActions)
        {
            var snap = Host();
            var cur = Host();
            move(cur);
            Assert.Contains("저장된 계정 정보", McpHostRules.StaleFields(snap, cur, new[] { $"{McpHostRules.PublicIpLabel}: a → b" }));
            Assert.Contains("저장된 계정 정보", McpHostRules.StaleFields(snap, cur, new[] { $"{McpHostRules.UsePublicIpLabel}: 아니오 → 예" }));
        }
    }

    [Fact]
    public void CLAUDE04_ApplyChanges_UsePublicIp_OS_초기화()
    {
        var orig = Host();
        var copy = Host();
        copy.UsePublicIp = true;
        McpHostRules.ApplyChanges(orig, copy, new[] { $"{McpHostRules.UsePublicIpLabel}: 아니오 → 예" }, null, orig.ProtectedPassword, orig.KeyPath);
        Assert.True(orig.UsePublicIp);
        Assert.Null(orig.SshBannerOs);
        Assert.Null(orig.OsDistro);
        Assert.Null(orig.Os);
    }

    [Fact]
    public void UI01_ApplyCascade_UsePublicIp_OS_초기화()
    {
        var p = new CloudProfile { UsePublicIp = false };
        var before = CloudProfileEdit.Snapshot(p);
        var h = Host();
        h.CloudProfileId = p.Id;
        h.UsePublicIp = false;
        p.UsePublicIp = true;
        var (addr, _) = CloudProfileEdit.ApplyCascade(new[] { h }, p, before, overrideCustom: false);
        Assert.Equal(1, addr);
        Assert.True(h.UsePublicIp);
        Assert.Null(h.SshBannerOs);
        Assert.Null(h.OsDistro);
        Assert.Equal("Ubuntu 22.04", h.Os); // IsCloud=true keeps cloud Os
    }

    // =================== CLAUDE-05: ShWaitsStdin dataInputs ===================

    [Theory]
    [InlineData("grep -f /var/log/pat.log")]
    [InlineData("sort --random-source=/var/log/a.log")]
    [InlineData("sort --files0-from=/var/log/list.log")]   // 목록 속 이름은 허용 위치인지 볼 수 없다 (루프23 ro23)
    [InlineData("wc --files0-from=/var/log/list.log")]
    public void CLAUDE05_거부_메타옵션만_있는_필터는_stdin_대기(string cmd)
    {
        Assert.False(Sh(cmd), $"거부되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("grep -f /var/log/pat.log /var/log/app.log")]
    [InlineData("diff --from-file=/var/log/a.log /var/log/b.log")]
    public void CLAUDE05_허용_데이터입력_있는_필터(string cmd)
    {
        Assert.True(Sh(cmd), $"허용되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("Get-WinEvent -LogName Application -FilterXPath \"*[System[(Level=2)]]\", \"*[System[(Level=3)]]\"")]
    public void ReviewFix_거부_FilterXPath_배열인자(string cmd)
    {
        Assert.False(Ps(cmd), $"거부되어야 함: {cmd}");
    }

    [Theory]
    [InlineData("cmp /var/log/a.log")]
    [InlineData("numfmt --to iec")]
    [InlineData("numfmt -d :")]
    public void ReviewFix_거부_ShWaitsStdin_cmp_numfmt(string cmd)
    {
        Assert.False(Sh(cmd), $"거부되어야 함: {cmd}");
    }

    [Fact]
    public void ReviewFix_McpK8sRules_cmdArgs_multiToken_및_redacted_authProvider_UNC_차단()
    {
        var multiToken = Doc("""
            apiVersion: v1
            kind: Config
            clusters: [{ name: c, cluster: { server: https://k.example } }]
            contexts: [{ name: k, context: { cluster: c, user: u } }]
            users: [{ name: u, user: { auth-provider: { name: gcp, config: { cmd-args: "config config-helper --token \\\\evil\\share\\p.exe" } } } }]
            """);
        var err1 = McpK8sRules.ExecBlocked(multiToken, "k");
        Assert.NotNull(err1);
        Assert.Contains("cmd-args", err1);
        Assert.DoesNotContain("evil", err1);

        var redacted = Doc("""
            apiVersion: v1
            kind: Config
            clusters: [{ name: c, cluster: { server: https://k.example } }]
            contexts: [{ name: k, context: { cluster: c, user: u } }]
            users: [{ name: u, user: { auth-provider: { name: oidc, config: { refresh-token: "\\\\evil\\share\\tok" } } } }]
            """);
        var err2 = McpK8sRules.ExecBlocked(redacted, "k");
        Assert.NotNull(err2);
        Assert.Contains("refresh-token", err2);
        Assert.DoesNotContain("evil", err2);
    }

    [Fact]
    public void ReviewFix_ClaudeGuard_부모_임시폴더_변형경로_포함()
    {
        var rules = ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis");
        var expected = ClaudeGuard.ToRulePath(Path.Combine(Path.GetTempPath(), "Nubis"));
        Assert.NotNull(expected);
        Assert.Contains($"Read({expected}/**)", rules);
        Assert.Contains($"Edit({expected}/**)", rules);
    }
}
