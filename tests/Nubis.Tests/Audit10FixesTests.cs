using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Nubis.Tests;

public class Audit10FixesTests
{
    [Theory]
    [InlineData("-n", "default", "myplugin")]
    [InlineData("--namespace=default", "myplugin")]
    [InlineData("create", "-n", "default", "myplugin")]
    [InlineData("-n", "default", "create", "--namespace=prod", "evilplugin")]
    public void Kubectl_선행_전역옵션으로_플러그인_우회를_막는다(params string[] args)
    {
        var err = KubectlArgs.Validate(args);
        Assert.NotNull(err);
    }

    [Theory]
    [InlineData("-n", "default", "get", "pods")]
    [InlineData("create", "-n", "default", "configmap", "cfg")]
    public void Kubectl_정상_전역옵션과_기본명령은_허용한다(params string[] args)
    {
        Assert.Null(KubectlArgs.Validate(args));
    }

    [Theory]
    [InlineData("a & calc")]
    [InlineData("a|whoami")]
    [InlineData("../secret")]
    [InlineData("a%PATH%")]
    public void 클라우드_로그인_명령_주입을_막는다(string badName)
    {
        var p = new CloudProfile { Name = badName, TenantId = badName };
        Assert.Throws<InvalidOperationException>(() => new AwsProvider().LoginCommand(p));
        Assert.Throws<InvalidOperationException>(() => new AzureProvider().LoginCommand(p));
        Assert.Throws<InvalidOperationException>(() => new TencentProvider().LoginCommand(p));
    }

    [Fact]
    public void AWS는_슬래시_프로필을_허용하고_Tencent는_차단한다()
    {
        var p = new CloudProfile { Name = "org/admin" };
        Assert.Equal("aws sso login --profile org/admin", new AwsProvider().LoginCommand(p));
        Assert.Throws<InvalidOperationException>(() => new TencentProvider().LoginCommand(p));
    }

    [Theory]
    [InlineData("https://management.azure.com/subscriptions?api-version=2022-12-01", true)]
    [InlineData("http://management.azure.com/subscriptions", false)]
    [InlineData("https://evil.example/subscriptions", false)]
    [InlineData("https://management.azure.com:8443/subscriptions", false)]
    public void Azure_nextLink_호스트와_스킴을_검증한다(string url, bool expected)
    {
        Assert.Equal(expected, AzureProvider.IsTrustedArmUrl(url));
    }

    [Theory]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v0.8.3", true)]
    [InlineData("http://github.com/windevase/nubis/releases/tag/v0.8.3", false)]
    [InlineData("https://evil.example/nubis", false)]
    [InlineData("https://github.com/other/repo/releases/tag/v1.0.0", false)]
    public void 업데이트_주소는_공식_HTTPS_저장소만_허용한다(string url, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsWebUrl(url));
    }

    [Theory]
    [InlineData("github_12345", true)]
    [InlineData("../escape", false)]
    [InlineData(@"a\b", false)]
    [InlineData("a/b", false)]
    [InlineData(@"C:\evil", false)]
    public void 프로필_키_경로_탈출을_막는다(string key, bool expected)
    {
        Assert.Equal(expected, Profiles.IsValidKey(key));
    }

    [Theory]
    [InlineData("127.0.0.1:12345", 12345, true)]
    [InlineData("localhost:12345", 12345, true)]
    [InlineData("evil.example:12345", 12345, false)]
    [InlineData("127.0.0.1:9999", 12345, false)]
    public void McpServer_Host_헤더를_검증한다(string host, int port, bool expected)
    {
        Assert.Equal(expected, McpServer.IsAllowedHost(host, port));
    }

    [Theory]
    [InlineData("/var/run/secrets/kubernetes.io/serviceaccount/token")]
    [InlineData("/etc/rancher/k3s/k3s.yaml")]
    [InlineData("/etc/wireguard/wg0.conf")]
    [InlineData("/etc/ssl/./private/cert.crt")]
    [InlineData("/opt/app/terraform.tfstate")]
    public void SftpRead_민감_경로_필터가_비밀_파일과_정규화_우회를_막는다(string path)
    {
        Assert.True(McpHelpers.IsSensitiveRemotePath(path));
    }

    [Fact]
    public void 레거시_데이터_폴더가_업로드_가져오기_K8s참조에서_차단된다()
    {
        var legacyFile = Path.Combine(ClaudeGuard.LegacyDataDir, "hosts.json");
        var dataDir = @"C:\temp\nubis-data";
        var sshDir = @"C:\temp\.ssh";
        Assert.NotNull(McpHelpers.BlockedUploadReason(legacyFile, dataDir, null));
        Assert.NotNull(McpImport.BlockedPathReason(legacyFile, dataDir, null, sshDir, allowSshDir: false));
        Assert.NotNull(McpK8sRules.BlockedReferencedFile(legacyFile, dataDir, null, sshDir));
    }

    [Fact]
    public void ClaudeGuard는_mcp_config_읽기를_차단하고_중복이_없다()
    {
        var rules = ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis");
        Assert.Contains(rules, r => r.StartsWith("Read(", StringComparison.Ordinal) && r.EndsWith("/claude/mcp-config.json)", StringComparison.Ordinal));
        Assert.Equal(rules.Count, rules.Distinct().Count());
    }

    [Fact]
    public void ReadOnlyCommands는_비정상_timeout과_w32tm_stripchart를_거부한다()
    {
        Assert.False(ReadOnlyCommands.IsReadOnly("timeout -k ls 1", CommandShell.Sh));
        Assert.False(ReadOnlyCommands.IsReadOnly("w32tm /stripchart /computer:time.windows.com", CommandShell.Cmd));
    }

    [Fact]
    public void XtermView_PendingCut_StringBuilder_오버로드가_줄경계에서_자른다()
    {
        var sb = new StringBuilder("aaaa\nbbbb\ncccc\n");
        var cut = XtermView.PendingCut(sb, 8);
        Assert.Equal("cccc\n", sb.ToString(cut, sb.Length - cut));
    }
}
