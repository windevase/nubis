using System;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit22 UI · Sessions · TerminalCwd · Jump/SharedVault 보안 수정 검증</summary>
public class Audit22UiSessionsTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(Path.Combine(parts) + " not found from " + AppContext.BaseDirectory);
    }

    [Fact]
    public void IsSameSessionTarget_RejectsJumpHostAndRdpGatewayChanges()
    {
        var jumpA = Guid.NewGuid();
        var jumpB = Guid.NewGuid();

        Assert.True(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            jumpA, jumpA, null, ""));

        Assert.True(MainWindow.IsSameSessionTarget(
            true, Protocol.Rdp, 3389, "10.0.0.2", "10.0.0.2",
            Protocol.Rdp, 3389, "10.0.0.2", "10.0.0.2",
            null, null, "gw.example.com", "GW.EXAMPLE.COM"));

        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            jumpA, jumpB));

        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            jumpA, null));

        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Rdp, 3389, "10.0.0.2", "10.0.0.2",
            Protocol.Rdp, 3389, "10.0.0.2", "10.0.0.2",
            null, null, "gw1.example.com", "gw2.example.com"));

        Assert.False(MainWindow.IsSameSessionTarget(
            true, Protocol.Rdp, 3389, "10.0.0.2", "10.0.0.2",
            Protocol.Rdp, 3389, "10.0.0.2", "10.0.0.2",
            null, null, null, "gw.example.com"));
    }

    [Theory]
    [InlineData("[ubuntu@web01 app]$ cd /dev\n[ubuntu@web01 dev]$ ls\nnull\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 dev]$ cd /dev\n[ubuntu@web01 dev]$ pwd\n/dev\n[ubuntu@web01 dev]$ ", "/home/ubuntu/dev")]
    [InlineData("[ubuntu@web01 app]$ cd $(echo /dev)\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 app]$ cd d*v\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 app]$ cd d?v\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 app]$ builtin cd /dev\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 app]$ command cd /dev\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 app]$ \\cd /dev\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    [InlineData("[ubuntu@web01 app]$ cd ../dev\n[ubuntu@web01 dev]$ ", "/home/ubuntu/dev")]
    [InlineData("[ubuntu@web01 app]$ cd dev\n/dev\n[ubuntu@web01 dev]$ ", "/home/ubuntu/app")]
    public void CanAutoApprovePromptScreen_BlocksUnsafeCdAndMultiPromptCases(string screen, string? knownCwd)
    {
        Assert.False(SshSessionView.CanAutoApprovePromptScreen(screen, "ubuntu", "web01", null, false, knownCwd));
    }

    [Fact]
    public void TerminalCwd_Combine_RejectsShellMetacharacters()
    {
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "a$b", "/home/ubuntu"));
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "`id`", "/home/ubuntu"));
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "d*v", "/home/ubuntu"));
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "d?v", "/home/ubuntu"));
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "d[e]v", "/home/ubuntu"));
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "d\\ev", "/home/ubuntu"));
        Assert.Null(TerminalCwd.Combine("/home/ubuntu", "{a,b}", "/home/ubuntu"));
    }

    [Fact]
    public void ResolvePromptFollowUser_GatesForeignOsc7Host()
    {
        string? loginHost = "web01";
        Assert.Null(SshSessionView.ResolvePromptFollowUser("root@web01:~#", "ubuntu", ref loginHost, osc7ForeignHost: true));
        Assert.Equal("root", SshSessionView.ResolvePromptFollowUser("root@web01:~#", "ubuntu", ref loginHost, osc7ForeignHost: false));
    }

    [Fact]
    public void SourceContracts_JumpBinding_SharedVaultTarget_And_Osc7ForeignHostGates()
    {
        var tabsSrc = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Tabs.cs"));
        Assert.Contains("boundJumpHostId, saved.JumpHostId, boundRdpGateway, saved.RdpGateway", tabsSrc);
        Assert.Contains("boundJump is { } bj", tabsSrc);
        Assert.Contains("jumpSaved.Id == bj.Id", tabsSrc);
        Assert.Contains("bj.NestedJumpId, jumpSaved.JumpHostId", tabsSrc);
        Assert.Contains("expectedPublicIp, bool expectedUsePublicIp, Guid? expectedJumpHostId, string? expectedRdpGateway", tabsSrc);
        Assert.Contains("saved.PublicIp ?? \"\", expectedPublicIp ?? \"\"", tabsSrc);
        Assert.Contains("saved.UsePublicIp != expectedUsePublicIp", tabsSrc);
        Assert.Contains("saved.JumpHostId != expectedJumpHostId", tabsSrc);
        Assert.Contains("saved.RdpGateway ?? \"\", expectedRdpGateway ?? \"\"", tabsSrc);

        var sshSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("if (_osc7ForeignHost) _promptCwd = null;", sshSrc);

        var sftpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Sftp.cs"));
        Assert.Contains("if (_osc7ForeignHost) return;", sftpSrc);
        Assert.Contains("if (_osc7ForeignHost) return null;", sftpSrc);
        Assert.Contains("if (_osc7ForeignHost || !_watchingPrompt || _sftp == null) return;", sftpSrc);
        Assert.Contains("ResolvePromptFollowUser(screen, _authUser, ref _loginPromptHost, _osc7ForeignHost, allowCaptureLoginHost: _loginPromptCaptureOpen)", sftpSrc);

        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        Assert.Contains("onCursor && !_osc7ForeignHost ? TerminalCwd.PromptUser(screen) : null", infoSrc);
        Assert.Contains("else if (foreignPrompt) { cwd = null; how = \"\"; }", infoSrc);
    }
}
