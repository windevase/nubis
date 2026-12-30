using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Xunit;

namespace Nubis.Tests;

public class Audit25ClaudeMcpTests
{
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);

    // ─── CLAUDE-01: docker / podman bypasses ───

    [Theory]
    [InlineData("podman version --memory-profile=/tmp/p")]
    [InlineData("sudo podman version --memory-profile=/tmp/p")]
    [InlineData("podman version --memory-pr=/tmp/p")]
    [InlineData("podman ps --events-logfile-path=/tmp/e")]
    [InlineData("podman ps --events-backend=file")]
    [InlineData("podman ps --syslog")]
    [InlineData("podman ps --trace")]
    [InlineData("podman ps --cgroup-manager=cgroupfs")]
    [InlineData("podman ps --transient-store")]
    [InlineData("podman version -r")]
    [InlineData("podman info -Dr")]
    [InlineData("podman -c remote ps")]
    [InlineData("podman ps --connection=remote")]
    [InlineData("docker compose ps --env-file /etc/shadow")]
    [InlineData("docker compose -f /tmp/evil.yml ps")]
    [InlineData("docker compose ps -f /tmp/evil.yml")]
    [InlineData("docker compose ps --file=/tmp/evil.yml")]
    [InlineData("docker compose ps --project-directory /tmp")]
    [InlineData("docker compose ps --project-name foo")]
    [InlineData("docker compose ps --profile dev")]
    [InlineData("docker compose ps --ansi=never")]
    [InlineData("docker compose ps --progress=plain")]
    [InlineData("podman compose ps --env-file /tmp/.env")]
    [InlineData("podman compose -f /tmp/c.yml ps")]
    [InlineData("docker compose ps -p foo")]
    [InlineData("podman ps --network-config-dir=/tmp")]
    [InlineData("podman ps --cdi-spec-dir=/tmp")]
    public void CLAUDE01_DockerPodmanBypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps")]
    [InlineData("docker ps -a")]
    [InlineData("podman ps")]
    [InlineData("podman ps -a")]
    [InlineData("docker compose ps")]
    [InlineData("podman compose ps")]
    [InlineData("docker --context prod ps")]
    public void CLAUDE01_DockerPodmanSafeCommands_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── CLAUDE-02: indirect file-list bypasses ───

    [Theory]
    [InlineData("sort --files0-from=/tmp/a.log")]
    [InlineData("sort --files0-from /tmp/a.log")]
    [InlineData("sort --fi=/tmp/a.log")]
    [InlineData("sort --fi /tmp/a.log")]
    [InlineData("wc --files0-from=/tmp/a.log")]
    [InlineData("wc --files0-from /tmp/a.log")]
    [InlineData("wc --f=/tmp/a.log")]
    [InlineData("du --files0-from=/tmp/a.log")]
    [InlineData("du --files0-from /tmp/a.log")]
    [InlineData("du --f=/tmp/a.log")]
    [InlineData("du --exclude-from=/tmp/a.log")]
    [InlineData("du --exclude-from /tmp/a.log")]
    [InlineData("du --exclude-f=/tmp/a.log")]
    [InlineData("du --ex=/tmp/a.log")]
    [InlineData("du --excl /tmp/a.log")]
    [InlineData("du -X /etc/shadow /var/log")]
    [InlineData("du -shX- /var/log")]
    [InlineData("du --e=/tmp/a.log /var/log")]
    [InlineData("find /var/log -files0-from /tmp/a.log")]
    [InlineData("find /var/log -files0 /tmp/a.log")]
    public void CLAUDE02_IndirectFileListFlags_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("sort /var/log/syslog")]
    [InlineData("sort -u /var/log/syslog")]
    [InlineData("wc -l /var/log/syslog")]
    [InlineData("du -sh /var/log")]
    [InlineData("du -sh --exclude=*.gz /var/log")]
    [InlineData("find /var/log -name '*.log'")]
    public void CLAUDE02_NormalSortWcDuFind_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── CLAUDE-03: base64 strict allowlist ───

    [Theory]
    [InlineData("true | base64 -i/Users/alice/secret.txt")]
    [InlineData("base64 -i/Users/alice/secret.txt")]
    [InlineData("base64 -b /var/log/syslog")]
    [InlineData("base64 -o /tmp/out")]
    [InlineData("base64 --input=/etc/hosts")]
    [InlineData("base64 --break=76 /etc/hostname")]
    [InlineData("base64 --output=/tmp/out /etc/hostname")]
    [InlineData("base64 --dec /etc/hostname")]
    [InlineData("base64 --decode=1 /etc/hostname")]
    [InlineData("base64 --wrap=abc /etc/hostname")]
    [InlineData("base64 /etc/hostname -d")]
    [InlineData("base64 /etc/hostname /etc/hosts")]
    [InlineData("base64 -i")]
    [InlineData("base64 -- -f")]
    [InlineData("true | base64 -id")]
    [InlineData("true | base64 -iw0")]
    [InlineData("true | base64 -i -d")]
    [InlineData("base64 -i --decode")]
    public void CLAUDE03_Base64Bypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("base64 -d /var/log/syslog")]
    [InlineData("true | base64 -d")]
    [InlineData("true | base64 -w 76")]
    [InlineData("true | base64 --wrap=0")]
    [InlineData("true | base64 --decode --ignore-garbage")]
    [InlineData("true | base64 -i")]
    [InlineData("base64 -i /etc/hostname")]
    [InlineData("base64 -w0 /etc/hostname")]
    [InlineData("true | base64 -di")]
    public void CLAUDE03_Base64SafeForms_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── CLAUDE-04: McpServer.WriteClientConfigFile ACL + reparse checks & ClaudePanel fail-closed ───

    [Fact]
    public void CLAUDE04_WriteClientConfigFile_CreatesProtectedAclAndContainsToken()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit25-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cfgPath = Path.Combine(root, "mcp-config.json");
            const string token = "deadbeef1234567890";
            const string url = "http://127.0.0.1:54321/mcp";

            var returned = McpServer.WriteClientConfigFile(cfgPath, url, token);
            Assert.Equal(cfgPath, returned);
            Assert.True(File.Exists(cfgPath));

            var text = File.ReadAllText(cfgPath, Encoding.UTF8);
            Assert.Contains($"Bearer {token}", text, StringComparison.Ordinal);
            Assert.Contains(url, text, StringComparison.Ordinal);

            // No leftover .tmp files
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));

            var sec = new FileInfo(cfgPath).GetAccessControl();
            Assert.True(sec.AreAccessRulesProtected);

            using var id = WindowsIdentity.GetCurrent();
            var userSid = id.User!;
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();

            Assert.All(rules, r => Assert.False(r.IsInherited));
            Assert.Contains(rules, r => r.IdentityReference.Equals(userSid) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
            Assert.Contains(rules, r => r.IdentityReference.Equals(systemSid) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CLAUDE04_WriteClientConfigFile_RefusesReparsePointDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit25-rp-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        try
        {
            Directory.CreateDirectory(target);
            var psi = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var proc = Process.Start(psi))
            {
                proc?.WaitForExit(5000);
                if (proc == null || proc.ExitCode != 0 || !Directory.Exists(link))
                    return; // 환경이 junction 생성을 허용하지 않으면 건너뜀
            }

            var cfgPath = Path.Combine(link, "mcp-config.json");
            Assert.Throws<IOException>(() => McpServer.WriteClientConfigFile(cfgPath, "http://127.0.0.1:54321/mcp", "tok"));
            Assert.False(File.Exists(Path.Combine(target, "mcp-config.json")));
        }
        finally
        {
            if (Directory.Exists(link))
                try { Directory.Delete(link, recursive: false); } catch { }
            if (Directory.Exists(root))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CLAUDE04_ClaudePanel_FailClosedRestartAndAuditLogReparseCheck()
    {
        var panelPath = FindRepoFile(Path.Combine("RemoteClient", "Claude", "MainWindow.ClaudePanel.cs"));
        var src = File.ReadAllText(panelPath, Encoding.UTF8);

        // EnsureClaude restart lambda must require _mcp != null and must not swallow guard write failures
        var lambdaStart = src.IndexOf("new LocalTerminalView(() =>", StringComparison.Ordinal);
        Assert.True(lambdaStart > 0);
        var lambdaEnd = src.IndexOf("FindClaude()", lambdaStart, StringComparison.Ordinal);
        Assert.True(lambdaEnd > lambdaStart);
        var lambdaHeader = src[lambdaStart..lambdaEnd];

        Assert.Contains("_mcp ?? throw new InvalidOperationException", lambdaHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("catch { }", lambdaHeader, StringComparison.Ordinal);
        Assert.Contains("EnsureNotReparsePoint(guardPath)", lambdaHeader, StringComparison.Ordinal);

        // OnOpenAuditLog must check reparse point before opening/creating
        var auditStart = src.IndexOf("private void OnOpenAuditLog(", StringComparison.Ordinal);
        Assert.True(auditStart > 0);
        var auditEnd = src.IndexOf("private void OnRestartClaude(", auditStart, StringComparison.Ordinal);
        Assert.True(auditEnd > auditStart);
        var auditBody = src[auditStart..auditEnd];

        Assert.Contains("SecureTempFile.HasReparsePoint", auditBody, StringComparison.Ordinal);
        Assert.Contains("catch (Exception ex)", auditBody, StringComparison.Ordinal);
    }

    // ─── CLAUDE-06: AwkBeginOnly, column, sort -y stdin-hang bypasses ───

    [Theory]
    [InlineData("awk 'BEGIN { x = \"{\" } { y = \"}\" }'")]
    [InlineData("awk 'BEGIN { if (/a{1}/) x=1 } { y = \"}\" }'")]
    [InlineData("awk 'BEGIN { # { }'")]
    [InlineData("awk -- 'BEGIN { x = \"{\" } { print }'")]
    [InlineData("awk 'BEGIN { print \"unterminated }'")]
    [InlineData("column -t -E /var/log/syslog")]
    [InlineData("column -t --table-noextreme /var/log/syslog")]
    [InlineData("column -t -p /var/log/syslog")]
    [InlineData("column -t -l /var/log/syslog")]
    [InlineData("column -t --input-separator /var/log/syslog")]
    [InlineData("column -t --wrap-separator /var/log/syslog")]
    [InlineData("column -t --columns /var/log/syslog")]
    [InlineData("column -t --table-columns-limit /var/log/syslog")]
    [InlineData("sort -y /var/log/syslog")]
    public void CLAUDE06_StdinHangBypasses_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("awk 'BEGIN { print \"ok\" }'")]
    [InlineData("awk -- 'BEGIN { print \"ok\" }'")]
    [InlineData("column -t /var/log/syslog")]
    [InlineData("column -t -l 5 /var/log/syslog")]
    [InlineData("column -t --table-empty-lines /var/log/syslog")]
    [InlineData("sort -u /var/log/syslog")]
    public void CLAUDE06_SafeAwkColumnSort_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    [Fact]
    public void Phase3_A5_PortForwardAndSftp_RequireConnectedBeforeApproval()
    {
        var pfPath = FindRepoFile(Path.Combine("RemoteClient", "Claude", "MainWindow.McpPortForward.cs"));
        var pfSrc = File.ReadAllText(pfPath, Encoding.UTF8);
        var pfGen = pfSrc.IndexOf("var capturedGen = capturedView.ConnectionGeneration;", StringComparison.Ordinal);
        var pfAsk = pfSrc.IndexOf("await AskApprovalAsync(\"add_port_forward\"", StringComparison.Ordinal);
        var pfConn = pfSrc.LastIndexOf("if (tab.Status != SessionStatus.Connected)", pfGen, StringComparison.Ordinal);
        Assert.True(pfConn > 0 && pfConn < pfGen && pfGen < pfAsk);

        var sftpPath = FindRepoFile(Path.Combine("RemoteClient", "Claude", "MainWindow.McpSftp.cs"));
        var sftpSrc = File.ReadAllText(sftpPath, Encoding.UTF8);
        var sftpNav = sftpSrc.IndexOf("private async Task<string> SftpPanelNavigateAsync", StringComparison.Ordinal);
        var sftpGen = sftpSrc.IndexOf("var capturedGen = ssh.ConnectionGeneration;", sftpNav, StringComparison.Ordinal);
        var sftpAsk = sftpSrc.IndexOf("await AskApprovalAsync(\"sftp_panel_navigate\"", sftpNav, StringComparison.Ordinal);
        var sftpConn = sftpSrc.IndexOf("if (tab.Status != SessionStatus.Connected)", sftpNav, StringComparison.Ordinal);
        Assert.True(sftpConn > sftpNav && sftpConn < sftpGen && sftpGen < sftpAsk);
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate repo file: {relativePath}");
    }
}
