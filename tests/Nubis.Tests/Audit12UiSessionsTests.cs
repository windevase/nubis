using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit12 UI · Sessions 보안·안정성·동시성 수정 검증</summary>
public class Audit12UiSessionsTests
{
    [Fact]
    public void MainWindow_LocalPowerShellCommand_UsesAbsoluteSystem32Path()
    {
        var cmd = MainWindow.LocalPowerShellCommand();
        var expectedExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var expectedPrefix = K8sTerminal.Quote(expectedExe);

        Assert.StartsWith(expectedPrefix, cmd, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(" -NoLogo", cmd, StringComparison.Ordinal);
    }

    [Fact]
    public void SshSessionView_MatchingLoginPromptHost_RequiresMatchingAuthUser()
    {
        Assert.Equal("web01", SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$", "ubuntu"));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("root@container:/#", "ubuntu"));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$", null));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("ubuntu@web01:~$", ""));
        Assert.Null(SshSessionView.MatchingLoginPromptHost("plain output line", "ubuntu"));
    }

    [Fact]
    public void XtermView_ParseOsc7_RejectsControlAndInvisibleChars()
    {
        Assert.Equal("/home/user dir", XtermView.ParseOsc7("file://web01/home/user%20dir", out var host));
        Assert.Equal("web01", host);

        Assert.Equal("/tmp", XtermView.ParseOsc7("file:///tmp", out host));
        Assert.Equal("", host);

        // 제어 문자 (경로 / 호스트)
        Assert.Null(XtermView.ParseOsc7("file://web01/tmp/%1b[31m", out host));
        Assert.Equal("", host);
        Assert.Null(XtermView.ParseOsc7("file://web01/tmp/%0aevil", out host));
        Assert.Equal("", host);
        Assert.Null(XtermView.ParseOsc7("file://web\x07/tmp", out host));
        Assert.Equal("", host);
        Assert.Null(XtermView.ParseOsc7("file://web\n01/tmp", out host));
        Assert.Equal("", host);

        // 보이지 않는 문자 / BiDi 제어 문자 (경로 / 호스트)
        Assert.Null(XtermView.ParseOsc7("file://web01/tmp/\u200Bsecret", out host));
        Assert.Equal("", host);
        Assert.Null(XtermView.ParseOsc7("file://web01/tmp/%E2%80%AEtxt", out host));
        Assert.Equal("", host);
        Assert.Null(XtermView.ParseOsc7("file://web\u202E01/tmp", out host));
        Assert.Equal("", host);
    }

    [Fact]
    public void SessionPromptGate_SerializesAccess()
    {
        Assert.True(SessionPromptGate.Gate.Wait(0));
        try
        {
            Assert.False(SessionPromptGate.Gate.Wait(0));
        }
        finally
        {
            SessionPromptGate.Gate.Release();
        }
    }

    [Fact]
    public void SshSessionView_ShouldRecordRejectedHostKey_OnlyWhenExplicitlyRejectedAndUnknown()
    {
        Assert.True(SshSessionView.ShouldRecordRejectedHostKey(accepted: false, existingKnown: null));
        Assert.False(SshSessionView.ShouldRecordRejectedHostKey(accepted: null, existingKnown: null));
        Assert.False(SshSessionView.ShouldRecordRejectedHostKey(accepted: true, existingKnown: null));
        Assert.False(SshSessionView.ShouldRecordRejectedHostKey(accepted: false, existingKnown: "SHA256:existing"));
        Assert.False(SshSessionView.ShouldRecordRejectedHostKey(accepted: null, existingKnown: "SHA256:existing"));
    }

    [Fact]
    public void XtermView_ReadPendingLines_CombinesBuffersStripsAnsiAndClamps()
    {
        Assert.Equal("", XtermView.ReadPendingLines(new StringBuilder(), new StringBuilder(), 5));

        var pending = new StringBuilder("\x1b[32mline1\x1b[0m\r\nline2\r\n");
        var outBuf = new StringBuilder("line3\r\n\x1b]0;title\x07line4");

        Assert.Equal("line3\nline4", XtermView.ReadPendingLines(pending, outBuf, 2));
        Assert.Equal("line2\nline3\nline4", XtermView.ReadPendingLines(pending, outBuf, 3));
        // 0 이하는 1 로 클램프
        Assert.Equal("line4", XtermView.ReadPendingLines(pending, outBuf, 0));
        Assert.Equal("line4", XtermView.ReadPendingLines(pending, outBuf, -10));

        // 대용량 버퍼에서 마지막 N 줄만 빠르게 추출
        var big = new StringBuilder(2_000_000);
        for (var i = 0; i < 40_000; i++)
            big.Append("\x1b[90m2026-01-01 log line ").Append(i).Append("\x1b[0m\r\n");
        var tail = XtermView.ReadPendingLines(big, new StringBuilder("final-line"), 2);
        Assert.Equal("2026-01-01 log line 39999\nfinal-line", tail);
    }

    [Fact]
    public void MainWindow_WriteRestrictedKubeconfig_WritesNoBomWithCurrentUserOnlyAcl()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cluster.kubeconfig");
        try
        {
            const string yaml1 = "apiVersion: v1\nkind: Config\n";
            MainWindow.WriteRestrictedKubeconfig(path, yaml1);

            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal(yaml1, Encoding.UTF8.GetString(bytes));
            AssertCurrentUserOnlyAcl(path);

            // 기존 파일 덮어쓰기 시에도 ACL 유지 및 내용 교체
            const string yaml2 = "apiVersion: v1\nkind: Config\ncurrent-context: prod\n";
            MainWindow.WriteRestrictedKubeconfig(path, yaml2);
            Assert.Equal(yaml2, File.ReadAllText(path, Encoding.UTF8));
            AssertCurrentUserOnlyAcl(path);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void AssertCurrentUserOnlyAcl(string path)
    {
        using var id = WindowsIdentity.GetCurrent();
        var user = id.User!;
        var sec = new FileInfo(path).GetAccessControl();
        Assert.True(sec.AreAccessRulesProtected);

        var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        var single = Assert.Single(rules);
        Assert.Equal(user, single.IdentityReference);
        Assert.Equal(AccessControlType.Allow, single.AccessControlType);
        Assert.True(single.FileSystemRights.HasFlag(FileSystemRights.FullControl));
    }

    [Fact]
    public void MainWindow_TabsForClusters_FiltersOnlyMatchingClusterIds()
    {
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var c3 = Guid.NewGuid();

        var t1 = new SessionTab { Id = 1, Title = "c1", Protocol = Protocol.Local, View = null!, K8sClusterId = c1 };
        var t2 = new SessionTab { Id = 2, Title = "c2", Protocol = Protocol.Local, View = null!, K8sClusterId = c2 };
        var t3 = new SessionTab { Id = 3, Title = "ssh", Protocol = Protocol.Ssh, View = null!, K8sClusterId = null };
        var t4 = new SessionTab { Id = 4, Title = "c3", Protocol = Protocol.Local, View = null!, K8sClusterId = c3 };

        var matched = MainWindow.TabsForClusters(new[] { t1, t2, t3, t4 }, new HashSet<Guid> { c1, c3 });
        Assert.Equal(new[] { t1, t4 }, matched);

        Assert.Empty(MainWindow.TabsForClusters(new[] { t1, t2, t3, t4 }, new HashSet<Guid>()));
    }
}
