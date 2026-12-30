using System;
using System.IO;
using Xunit;

namespace Nubis.Tests;

public class Audit23ClaudeMcpTests
{
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);
    private static bool ShTerm(string cmd) => ReadOnlyCommands.IsReadOnlyForTerminal(cmd, CommandShell.Sh);

    // ─── Fix 1: ReadOnlyCommands stdin-hang bypasses ───

    [Theory]
    [InlineData("cat - /var/log/syslog")]
    [InlineData("cat /var/log/syslog -")]
    [InlineData("grep -e error - /var/log/syslog")]
    [InlineData("wc -l - /var/log/syslog")]
    [InlineData("head -n 5 - /var/log/syslog")]
    [InlineData("awk '{print}' x=1")]
    [InlineData("awk '{print x}' x=1 /var/log/syslog")]
    [InlineData("gawk '{print}' FOO_1=bar")]
    [InlineData("mawk 'BEGIN{print x}' x=1")]
    [InlineData("awk '{print}' -- x=1")]
    [InlineData("gawk '{print}' ns::x=1.log")]
    public void Fix1_StdinHangAndAwkPositionalAssign_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("cat /var/log/syslog")]
    [InlineData("grep - /var/log/syslog")]
    [InlineData("ls | cat -")]
    [InlineData("ls | grep -e error -")]
    [InlineData("awk -v x=1 '{print x}' /var/log/syslog")]
    [InlineData("awk -vx=1 '{print x}' /var/log/syslog")]
    [InlineData("awk -v x=1 'BEGIN{print x}'")]
    public void Fix1_SafeFilterAndAwkForms_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── Fix 2: ntpq interactive REPL bypass ───

    [Theory]
    [InlineData("ntpq")]
    [InlineData("ntpq -n")]
    [InlineData("ntpq -n -n")]
    [InlineData("ntpq -p -c quit")]
    public void Fix2_NtpqInteractiveOrExtraFlags_Rejected(string cmd) =>
        Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ntpq -p")]
    [InlineData("ntpq -pn")]
    [InlineData("ntpq -np")]
    [InlineData("ntpq -p -n")]
    [InlineData("ntpq -n -p")]
    public void Fix2_NtpqPeersFlag_Allowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    // ─── Fix 3: IsReadOnlyForTerminal systemd pager trap ───

    [Theory]
    [InlineData("systemctl status sshd")]
    [InlineData("journalctl -xeu nginx")]
    [InlineData("timedatectl status")]
    [InlineData("localectl status")]
    [InlineData("loginctl list-sessions")]
    public void Fix3_IsReadOnly_NonPty_StillAllowed(string cmd) =>
        Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("systemctl status sshd")]
    [InlineData("journalctl -xeu nginx")]
    [InlineData("timedatectl status")]
    [InlineData("localectl status")]
    [InlineData("loginctl list-sessions")]
    [InlineData("sudo /usr/bin/journalctl -xeu nginx")]
    [InlineData("timeout 10 systemctl status sshd")]
    [InlineData("nice systemctl status sshd")]
    [InlineData("systemctl status sshd && echo ok")]
    [InlineData("systemctl status -- --no-pager")]
    [InlineData("journalctl --output-fields --no-pager")]
    [InlineData("journalctl -g --no-pager")]
    [InlineData("systemctl list-units -p --no-pager")]
    [InlineData("loginctl list-sessions -p --no-pager")]
    [InlineData("timedatectl show -p --no-pager")]
    [InlineData("systemctl")]
    public void Fix3_IsReadOnlyForTerminal_SystemdPager_Rejected(string cmd) =>
        Assert.False(ShTerm(cmd), cmd);

    [Theory]
    [InlineData("systemctl --no-pager status sshd")]
    [InlineData("systemctl status sshd --no-pager")]
    [InlineData("systemctl status sshd | cat")]
    [InlineData("journalctl --no-pager -xeu nginx")]
    [InlineData("journalctl -u sshd --no-pager")]
    [InlineData("journalctl -n 20 | head -n 5")]
    [InlineData("sudo /usr/bin/journalctl --no-pager -xeu nginx")]
    [InlineData("timedatectl --no-pager status")]
    [InlineData("localectl --no-pager status")]
    [InlineData("loginctl --no-pager list-sessions")]
    [InlineData("systemctl is-active sshd")]
    [InlineData("systemctl -q is-enabled sshd")]
    [InlineData("systemctl is-failed sshd")]
    public void Fix3_IsReadOnlyForTerminal_NoPagerPipedOrPredicate_Allowed(string cmd) =>
        Assert.True(ShTerm(cmd), cmd);

    // ─── Fix 4: McpHelpers.TryResolveLocalLinks allowedUncRoot .. normalization ───

    [Theory]
    [InlineData(@"\\server\share\dir\..\other\secret.txt", @"\\server\share\dir")]
    [InlineData(@"\\server\share\dir\..\..\evil.txt", @"\\server\share\dir")]
    [InlineData(@"\\server\share\other\file.txt", @"\\server\share\dir")]
    [InlineData(@"\\server\share\dir\..\dir2\file.txt", @"\\server\share\other\..\dir")]
    [InlineData(@"\\server\share\dir\file.txt", null)]
    public void Fix4_TryResolveLocalLinks_OutOfRootUnc_ReturnsRawNormalizedWithoutProbing(string path, string? allowedRoot)
    {
        var ok = McpHelpers.TryResolveLocalLinks(path, out _, out var raw, allowedRoot);
        Assert.True(ok);
        Assert.NotNull(raw);
        Assert.Equal(Path.GetFullPath(path), raw, ignoreCase: true);
    }

    [Fact]
    public void Fix4_TryResolveLocalLinks_DevicePath_ReturnsRawImmediately()
    {
        const string devPath = @"\\?\C:\Windows\win.ini";
        var ok = McpHelpers.TryResolveLocalLinks(devPath, out _, out var raw, @"\\server\share\dir");
        Assert.True(ok);
        Assert.Equal(devPath, raw);
    }

    [Fact]
    public void Fix4_TryResolveLocalLinks_InvalidUncPath_FailsClosed()
    {
        var badPath = "\\\\server\\share\\dir\\bad\0file.txt";
        var ok = McpHelpers.TryResolveLocalLinks(badPath, out _, out var raw, @"\\server\share\dir");
        Assert.False(ok);
        Assert.Null(raw);
    }

    [Fact]
    public void Fix4_TryResolveLocalLinks_InvalidAllowedUncRoot_FallsBackToNull()
    {
        const string uncPath = @"\\server\share\dir\file.txt";
        var badRoot = "\\\\server\\share\\bad\0root";
        var ok = McpHelpers.TryResolveLocalLinks(uncPath, out _, out var raw, badRoot);
        Assert.True(ok);
        Assert.Equal(uncPath, raw, ignoreCase: true);
    }
}
