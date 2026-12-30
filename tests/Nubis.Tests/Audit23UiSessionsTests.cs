using System;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit23 UI · Sessions · RDP · ConPTY 보안 및 안정성 수정 검증</summary>
public class Audit23UiSessionsTests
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

    public sealed class FakeTransportSettings
    {
        public string GatewayPassword { get; set; } = "pw";
        public string GatewayUsername { get; set; } = "gwuser";
        public string GatewayDomain { get; set; } = "CORP";
        public string GatewayEncryptedOtpCookie { get; set; } = "otp";
        public uint GatewayEncryptedOtpCookieSize { get; set; } = 123u;
        public string GatewayEncryptedAuthCookie { get; set; } = "auth";
        public uint GatewayEncryptedAuthCookieSize { get; set; } = 456u;
        public uint GatewayPreAuthRequirement { get; set; } = 1u;
        public string GatewayPreAuthServerAddr { get; set; } = "preauth.example.com";
        public string GatewayAuthCookieServerAddr { get; set; } = "cookie.example.com";
        public string GatewayAuthLoginPage { get; set; } = "/login";
    }

    public sealed class ThrowingOtpTransportSettings
    {
        public string GatewayPassword { get; set; } = "pw";
        public string GatewayUsername { get; set; } = "gwuser";
        public string GatewayEncryptedOtpCookie
        {
            get => "otp";
            set => throw new NotSupportedException("simulated older OS");
        }
        public string GatewayAuthLoginPage { get; set; } = "/login";
    }

    [Fact]
    public void RdpAxHost_ClearGatewayCredentials_ClearsAllFieldsAndToleratesUnsupportedProperties()
    {
        var ts = new FakeTransportSettings();
        RdpAxHost.ClearGatewayCredentials(ts);

        Assert.Equal("", ts.GatewayPassword);
        Assert.Equal("", ts.GatewayUsername);
        Assert.Equal("", ts.GatewayDomain);
        Assert.Equal("", ts.GatewayEncryptedOtpCookie);
        Assert.Equal(0u, ts.GatewayEncryptedOtpCookieSize);
        Assert.Equal("", ts.GatewayEncryptedAuthCookie);
        Assert.Equal(0u, ts.GatewayEncryptedAuthCookieSize);
        Assert.Equal(0u, ts.GatewayPreAuthRequirement);
        Assert.Equal("", ts.GatewayPreAuthServerAddr);
        Assert.Equal("", ts.GatewayAuthCookieServerAddr);
        Assert.Equal("", ts.GatewayAuthLoginPage);

        var partial = new ThrowingOtpTransportSettings();
        RdpAxHost.ClearGatewayCredentials(partial);
        Assert.Equal("", partial.GatewayPassword);
        Assert.Equal("", partial.GatewayUsername);
        Assert.Equal("", partial.GatewayAuthLoginPage);
    }

    [Fact]
    public void Rdp_SourceContracts_ScrubPooledState_And_ApplyGatewayClearsCredentials()
    {
        var axSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpAxHost.cs"));
        Assert.Contains("internal void ScrubPooledState()", axSrc);
        Assert.Contains("ClearGatewayCredentials(ts);", axSrc);
        Assert.Contains("ts.GatewayUsageMethod = 0u;", axSrc);
        Assert.Contains("ts.GatewayProfileUsageMethod = 1u;", axSrc);
        Assert.Contains("ts.GatewayHostname = \"\";", axSrc);
        Assert.Contains("ocx.Server = \"\";", axSrc);
        Assert.Contains("ocx.UserName = \"\";", axSrc);
        Assert.Contains("ocx.Domain = \"\";", axSrc);
        Assert.Contains("ocx.AdvancedSettings9.ClearTextPassword = \"\";", axSrc);
        Assert.Contains("NonScriptable?.ResetPassword();", axSrc);
        Assert.Contains("try { ax.ScrubPooledState(); } catch { ocxFailed = true; }", axSrc);
        Assert.Contains("catch { _owner.Faulted = true; }", axSrc);
        Assert.Contains("Exception? first = null;", axSrc);
        Assert.Contains("try { ocx.AdvancedSettings9.ClearTextPassword = \"\"; } catch (Exception ex) { first ??= ex; }", axSrc);
        Assert.Contains("try { NonScriptable?.ResetPassword(); } catch (Exception ex) { first ??= ex; }", axSrc);
        Assert.Contains("System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();", axSrc);

        var viewSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "RdpSessionView.cs"));
        var tsIdx = viewSrc.IndexOf("var ts = ocx.TransportSettings2;", StringComparison.Ordinal);
        Assert.True(tsIdx >= 0);
        var clearIdx = viewSrc.IndexOf("RdpAxHost.ClearGatewayCredentials(ts);", tsIdx, StringComparison.Ordinal);
        var branchIdx = viewSrc.IndexOf("if (!string.IsNullOrWhiteSpace(_host.RdpGateway))", tsIdx, StringComparison.Ordinal);
        Assert.True(clearIdx > tsIdx && clearIdx < branchIdx);
    }

    [Fact]
    public void MainWindow_IsSameBoundSession_RequiresDialedIpToMatch()
    {
        var jumpA = Guid.NewGuid();
        // Unused primary IP changed, but dialed public IP is unchanged -> still same bound session
        Assert.True(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "198.51.100.1",
            Protocol.Ssh, 22, "10.0.0.2", "198.51.100.1",
            jumpA, jumpA));

        // Normalization (case/trailing dot/brackets) matches
        Assert.True(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "WEB01.EXAMPLE.COM.",
            Protocol.Ssh, 22, "10.0.0.1", "web01.example.com",
            jumpA, jumpA));

        // Single-address trailing-dot normalization matches
        Assert.True(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "web01.example.com.", "web01.example.com.",
            Protocol.Ssh, 22, "web01.example.com", "web01.example.com",
            jumpA, jumpA));

        // IPv6 canonicalization matches
        Assert.True(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "[2001:0db8:0:0::1]", "[2001:0db8:0:0::1]",
            Protocol.Ssh, 22, "2001:db8::1", "2001:db8::1",
            jumpA, jumpA));

        // Trailing dot on IPv4 literal must NOT be equated to plain IPv4
        Assert.False(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1.",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            jumpA, jumpA));

        // Dialed IP changed while primary IP stayed the same -> must fail closed
        Assert.False(MainWindow.IsSameBoundSession(
            true, Protocol.Ssh, 22, "10.0.0.1", "198.51.100.1",
            Protocol.Ssh, 22, "10.0.0.1", "198.51.100.2",
            jumpA, jumpA));

        // Jump host or membership changed -> false
        Assert.False(MainWindow.IsSameBoundSession(
            false, Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1",
            Protocol.Ssh, 22, "10.0.0.1", "10.0.0.1"));
    }

    [Fact]
    public void MainWindow_Tabs_SourceContracts_ValidateBoundJumpWithoutMutation()
    {
        var tabsSrc = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Tabs.cs"));
        Assert.Contains("internal static bool IsSameBoundSession(", tabsSrc);
        Assert.Contains("Norm(curConnAddr), Norm(boundConnAddr)", tabsSrc);
        Assert.Contains("boundJump is not { } bJump", tabsSrc);
        Assert.Contains("return jumpOk && IsSameBoundSession(_hosts.Contains(saved), boundProto, boundPort, boundPrimary, boundConnAddr,", tabsSrc);
        Assert.DoesNotContain("boundJump = (rj.Id, rj.Port, rj.PrimaryAddress, rj.Address, rj.JumpHostId);", tabsSrc);
    }

    [Theory]
    [InlineData("web01", "web01", true)]
    [InlineData("WEB01.", "web01", true)]
    [InlineData("web01.example.com.", "web01.example.com", true)]
    [InlineData("web01.example.com", "web01", true)]
    [InlineData("web01", "web01.example.com", true)]
    [InlineData("web01", "web010.example.com", false)]
    [InlineData("db01.example.com", "web01", false)]
    [InlineData("10.0.0.1", "10.0.0.1", true)]
    [InlineData("10", "10.0.0.1", false)]
    [InlineData("10.0.0.1", "10", false)]
    [InlineData("10.0.0.1", "10.0.0.2", false)]
    [InlineData("", "web01", false)]
    public void SshSessionView_Osc7HostMatchesLoginPrompt_Cases(string osc7Host, string loginHost, bool expected)
    {
        Assert.Equal(expected, SshSessionView.Osc7HostMatchesLoginPrompt(osc7Host, loginHost));
    }

    [Fact]
    public void SshSessionView_AcceptOsc7_WithLoginPromptHost_RejectsNestedForeignHostImmediately()
    {
        string? osc7Host = null;
        var foreign = false;

        // First OSC 7 comes from nested foreign SSH host while outer host emitted none
        Assert.False(SshSessionView.AcceptOsc7("db01", ref osc7Host, ref foreign, "web01.example.com"));
        Assert.True(foreign);
        Assert.Null(osc7Host);

        // Once foreign, subsequent matching OSC 7 stays rejected
        Assert.False(SshSessionView.AcceptOsc7("web01", ref osc7Host, ref foreign, "web01.example.com"));

        // Matching FQDN/short label accepted and locks host
        osc7Host = null;
        foreign = false;
        Assert.True(SshSessionView.AcceptOsc7("web01.example.com", ref osc7Host, ref foreign, "web01"));
        Assert.Equal("web01.example.com", osc7Host);
        Assert.False(foreign);

        // Trailing dot normalized and accepted when matching locked host
        Assert.True(SshSessionView.AcceptOsc7("web01.example.com.", ref osc7Host, ref foreign, "web01"));
        Assert.False(foreign);

        // First host with trailing dot stores trimmed value
        osc7Host = null;
        foreign = false;
        Assert.True(SshSessionView.AcceptOsc7("web01.example.com.", ref osc7Host, ref foreign, "web01"));
        Assert.Equal("web01.example.com", osc7Host);
        Assert.True(SshSessionView.AcceptOsc7("web01.example.com", ref osc7Host, ref foreign, "web01"));
        Assert.False(foreign);

        // Dot-only host is rejected and marks session foreign
        osc7Host = null;
        foreign = false;
        Assert.False(SshSessionView.AcceptOsc7(".", ref osc7Host, ref foreign, "web01"));
        Assert.True(foreign);
    }

    [Fact]
    public void SshSessionView_SourceContracts_Osc7Revalidation_And_DeferredSwitchReplay()
    {
        var sshSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.cs"));
        Assert.Contains("AcceptOsc7(host, ref _osc7Host, ref foreign, _loginPromptHost)", sshSrc);
        Assert.Contains("private void RevalidateOsc7AgainstLoginPrompt()", sshSrc);
        Assert.Contains("_deferredPromptScreen = null;", sshSrc);

        var connSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Connect.cs"));
        Assert.Contains("_switchingUser = false;", connSrc);
        Assert.Contains("_deferredPromptScreen = null;", connSrc);

        var infoSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Info.cs"));
        var canAutoIdx = infoSrc.IndexOf("CanAutoApproveAtPromptAsync()", StringComparison.Ordinal);
        Assert.True(canAutoIdx >= 0);
        var canAutoBody = infoSrc[canAutoIdx..];
        Assert.Contains("RevalidateOsc7AgainstLoginPrompt();", canAutoBody);
        Assert.Contains("if (_osc7ForeignHost) return false;", canAutoBody);
        Assert.True(canAutoBody.IndexOf("RevalidateOsc7AgainstLoginPrompt();", StringComparison.Ordinal)
            < canAutoBody.IndexOf("CanAutoApprovePromptScreen(", StringComparison.Ordinal));

        var sftpSrc = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.Sftp.cs"));
        Assert.Contains("private string? _deferredPromptScreen;", sftpSrc);
        Assert.Contains("_watchingPrompt = true;", sftpSrc);
        Assert.Contains("var gen = _gen;", sftpSrc);
        Assert.Contains("if (_closed || gen != _gen || _status != SessionStatus.Connected || _sftp == null) return;", sftpSrc);
        Assert.Contains("if (_osc7ForeignHost) { _promptCwd = null; return; }", sftpSrc);
        Assert.Contains("if (_lastCwd is { } oscCwd)", sftpSrc);
        Assert.Contains("if (gen == _gen)", sftpSrc);
        Assert.Contains("Interlocked.Exchange(ref _deferredPromptScreen, null)", sftpSrc);
        Assert.Contains("RevalidateOsc7AgainstLoginPrompt();", sftpSrc);
    }

    [Fact]
    public void ConPty_SourceContracts_ClosesThreadHandleImmediately_And_SerializesInputDisposal()
    {
        var src = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "ConPty.cs"));
        Assert.DoesNotContain("_hThread", src);
        Assert.Contains("try { ResumeThread(pi.hThread); }", src);
        Assert.Contains("finally { if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread); }", src);
        Assert.Contains("var input = Interlocked.Exchange(ref _input, null);", src);
        Assert.Contains("var inputWrite = Interlocked.Exchange(ref _inputWrite, null);", src);
        Assert.Contains("input?.Dispose();", src);
        Assert.Contains("inputWrite?.Dispose();", src);
        Assert.Contains("TaskScheduler.Default", src);
    }
}
