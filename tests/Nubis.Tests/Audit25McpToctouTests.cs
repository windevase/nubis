using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Nubis.Tests;

public class Audit25McpToctouTests
{
    private static string FindRepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repo file not found: " + Path.Combine(parts));
    }

    private sealed class DefaultSessionViewStub : ISessionView
    {
        public event Action<SessionStatus>? StatusChanged { add { } remove { } }
        public void FocusSession() { }
        public void CloseSession() { }
        public Task<string?> ReadTerminalAsync(int lines) => Task.FromResult<string?>(null);
        public Task<string?> GetSelectionAsync() => Task.FromResult<string?>(null);
        public bool SendText(string text) => false;
        public void Reconnect() { }
    }

    private static (string Address, int Port, Guid? JumpHostId, string? InitialBannerOs, string? InitialOs) Ep(
        string address = "10.0.0.1",
        int port = 22,
        Guid? jumpHostId = null,
        string? bannerOs = "Linux",
        string? os = "Ubuntu") => (address, port, jumpHostId, bannerOs, os);

    // ─── ISessionView.ConnectionGeneration default contract ───

    [Fact]
    public void SessionView_ConnectionGeneration_DefaultsToZero()
    {
        ISessionView view = new DefaultSessionViewStub();
        Assert.Equal(0L, view.ConnectionGeneration);
    }

    // ─── MainWindow.MatchesCapturedSession ───

    [Fact]
    public void MatchesCapturedSession_SameGenAndNullEndpoints_ReturnsTrue()
    {
        Assert.True(MainWindow.MatchesCapturedSession(5, 5, null, null));
    }

    [Fact]
    public void MatchesCapturedSession_SameGenAndIdenticalEndpoint_ReturnsTrue()
    {
        var jump = Guid.NewGuid();
        var ep = Ep("host.example.com", 2222, jump, "OpenSSH_9.6", "Linux");
        Assert.True(MainWindow.MatchesCapturedSession(3, 3, ep, ep));
    }

    [Fact]
    public void MatchesCapturedSession_BumpedGeneration_ReturnsFalse()
    {
        var ep = Ep();
        Assert.False(MainWindow.MatchesCapturedSession(1, 2, ep, ep));
        Assert.False(MainWindow.MatchesCapturedSession(1, 2, null, null));
    }

    [Fact]
    public void MatchesCapturedSession_EndpointPresenceChanged_ReturnsFalse()
    {
        var ep = Ep();
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, null, ep));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, ep, null));
    }

    [Fact]
    public void MatchesCapturedSession_EndpointFieldChanged_ReturnsFalse()
    {
        var jump1 = Guid.NewGuid();
        var jump2 = Guid.NewGuid();
        var baseEp = Ep("server-a.local", 22, jump1, "SSH-2.0-OpenSSH_9", "Linux");

        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("server-b.local", 22, jump1, "SSH-2.0-OpenSSH_9", "Linux")));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("SERVER-A.LOCAL", 22, jump1, "SSH-2.0-OpenSSH_9", "Linux")));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("server-a.local", 2222, jump1, "SSH-2.0-OpenSSH_9", "Linux")));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("server-a.local", 22, null, "SSH-2.0-OpenSSH_9", "Linux")));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("server-a.local", 22, jump2, "SSH-2.0-OpenSSH_9", "Linux")));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("server-a.local", 22, jump1, "SSH-2.0-Windows", "Linux")));
        Assert.False(MainWindow.MatchesCapturedSession(1, 1, baseEp, Ep("server-a.local", 22, jump1, "SSH-2.0-OpenSSH_9", "Windows")));
    }

    // ─── MainWindow.MatchesCapturedSftpPanel ───

    [Theory]
    [InlineData(1L, 1L, null, null, true, true)]
    [InlineData(4L, 4L, "root", "root", true, true)]
    [InlineData(1L, 2L, null, null, true, false)]
    [InlineData(1L, 2L, "root", "root", true, false)]
    [InlineData(1L, 1L, null, "root", true, false)]
    [InlineData(1L, 1L, "root", null, true, false)]
    [InlineData(1L, 1L, "root", "www-data", true, false)]
    [InlineData(1L, 1L, "Root", "root", true, false)]
    [InlineData(1L, 1L, "root", "root", false, false)]
    [InlineData(1L, 1L, null, null, false, false)]
    public void MatchesCapturedSftpPanel_VerifiesGenRunAsAndPanelIdentity(
        long capturedGen, long currentGen,
        string? capturedRunAs, string? currentRunAs,
        bool samePanel, bool expected)
    {
        Assert.Equal(expected, MainWindow.MatchesCapturedSftpPanel(capturedGen, currentGen, capturedRunAs, currentRunAs, samePanel));
    }

    // ─── Structural TOCTOU contract checks ───

    [Fact]
    public void LocalAndK8sSessionViews_TrackConnectionGeneration()
    {
        var localSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Sessions", "LocalTerminalView.cs"));
        Assert.Contains("private long _gen;", localSrc);
        Assert.Contains("public long ConnectionGeneration => Interlocked.Read(ref _gen);", localSrc);
        Assert.Equal(2, localSrc.Split("Interlocked.Increment(ref _gen);", StringSplitOptions.None).Length - 1);

        var k8sSrc = File.ReadAllText(FindRepoFile("RemoteClient", "Sessions", "K8sSessionView.cs"));
        Assert.Contains("public long ConnectionGeneration => _term?.ConnectionGeneration ?? 0;", k8sSrc);
    }

    [Fact]
    public void McpTerminal_RechecksGenerationAndEndpointAcrossEveryAwaitBeforeSendText()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpTerminal.cs"));

        var idxCapture = src.IndexOf("var capturedGen = tab.Session.ConnectionGeneration;", StringComparison.Ordinal);
        var idxPrompt = src.IndexOf("await tab.Session.IsAtPromptAsync()", StringComparison.Ordinal);
        var idxApproval = src.IndexOf("await AskApprovalAsync(\"send_to_terminal\"", StringComparison.Ordinal);
        var idxReadBefore = src.IndexOf("var before = await tab.Session.ReadTerminalAsync(200)", StringComparison.Ordinal);
        var idxSendText = src.IndexOf("var ok = tab.Session.SendText(", StringComparison.Ordinal);

        Assert.True(idxCapture > 0 && idxCapture < idxPrompt);
        Assert.True(idxPrompt < idxApproval && idxApproval < idxReadBefore && idxReadBefore < idxSendText);

        var betweenPromptAndApproval = src.Substring(idxPrompt, idxApproval - idxPrompt);
        Assert.Contains("MatchesCapturedSession(capturedGen,", betweenPromptAndApproval);

        var betweenApprovalAndRead = src.Substring(idxApproval, idxReadBefore - idxApproval);
        Assert.Contains("MatchesCapturedSession(capturedGen,", betweenApprovalAndRead);

        var betweenReadAndSend = src.Substring(idxReadBefore, idxSendText - idxReadBefore);
        Assert.Contains("MatchesCapturedSession(capturedGen,", betweenReadAndSend);
        Assert.Contains("승인 후 취소 (대기 중 다시 연결됨)", betweenReadAndSend);
    }

    [Fact]
    public void McpPortForward_RechecksGenerationAndEndpointAfterApproval()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpPortForward.cs"));

        var idxCapture = src.IndexOf("var capturedGen = capturedView.ConnectionGeneration;", StringComparison.Ordinal);
        var idxApproval = src.IndexOf("await AskApprovalAsync(\"add_port_forward\"", StringComparison.Ordinal);
        var idxAdd = src.IndexOf("view.Forwards.AddTemporary(rule)", StringComparison.Ordinal);

        Assert.True(idxCapture > 0 && idxCapture < idxApproval && idxApproval < idxAdd);

        var betweenApprovalAndAdd = src.Substring(idxApproval, idxAdd - idxApproval);
        Assert.Contains("tab.Status != SessionStatus.Connected", betweenApprovalAndAdd);
        Assert.Contains("ReferenceEquals(view, capturedView)", betweenApprovalAndAdd);
        Assert.Contains("MatchesCapturedSession(capturedGen, view.ConnectionGeneration, capturedEndpoint, view.ConnectedEndpoint)", betweenApprovalAndAdd);
        Assert.Contains("승인 후 취소 (대기 중 다시 연결됨)", betweenApprovalAndAdd);
    }

    [Fact]
    public void McpSftpPanelNavigate_RechecksGenerationEndpointRunAsAndPanelAfterApproval()
    {
        var src = File.ReadAllText(FindRepoFile("RemoteClient", "Claude", "MainWindow.McpSftp.cs"));

        var idxCapture = src.IndexOf("var capturedGen = ssh.ConnectionGeneration;", StringComparison.Ordinal);
        var idxApproval = src.IndexOf("await AskApprovalAsync(\"sftp_panel_navigate\"", StringComparison.Ordinal);
        var idxFollow = src.IndexOf("await panel.FollowAsync(path)", StringComparison.Ordinal);

        Assert.True(idxCapture > 0 && idxCapture < idxApproval && idxApproval < idxFollow);

        var betweenApprovalAndFollow = src.Substring(idxApproval, idxFollow - idxApproval);
        Assert.Contains("tab.Status != SessionStatus.Connected", betweenApprovalAndFollow);
        Assert.Contains("ReferenceEquals(tab.View, ssh)", betweenApprovalAndFollow);
        Assert.Contains("MatchesCapturedSession(capturedGen, ssh.ConnectionGeneration, capturedEndpoint, ssh.ConnectedEndpoint)", betweenApprovalAndFollow);
        Assert.Contains("MatchesCapturedSftpPanel(capturedGen, ssh.ConnectionGeneration, runAsBefore, panel.RunAs, samePanel)", betweenApprovalAndFollow);
    }
}
