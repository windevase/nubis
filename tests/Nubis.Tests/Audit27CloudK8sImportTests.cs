using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public sealed class Audit27CloudK8sImportTests : IDisposable
{
    private readonly string _dir;

    public Audit27CloudK8sImportTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nubis-audit27-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string s)
    {
        using var doc = JsonDocument.Parse(s);
        return doc.RootElement.Clone();
    }

    private static bool TryCreateJunction(string linkDir, string targetDir)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{targetDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
            return p is { ExitCode: 0 } && Directory.Exists(linkDir);
        }
        catch { return false; }
    }

    // ───────────────────────── 1. KubeconfigImport.ReadFile ─────────────────────────

    [Theory]
    [InlineData(@"\\.\NUL")]
    [InlineData(@"\\.\pipe\nubis_nonexistent")]
    [InlineData(@"\??\C:\foo")]
    public void KubeconfigImport_ReadFile_장치_경로는_거부한다(string path)
    {
        var dir = KubeconfigImport.ReadFile(path, out var text, out var err);
        Assert.Null(dir);
        Assert.Equal("", text);
        Assert.NotNull(err);
    }

    [Fact]
    public void KubeconfigImport_ReadFile_로컬_정션은_최종_실제_폴더를_baseDir로_반환한다()
    {
        var realDir = Path.Combine(_dir, "kube-real");
        var linkDir = Path.Combine(_dir, "kube-junction");
        Directory.CreateDirectory(realDir);
        var cfg = Path.Combine(realDir, "config");
        File.WriteAllText(cfg, "apiVersion: v1\nkind: Config\n", new UTF8Encoding(false));

        if (!TryCreateJunction(linkDir, realDir)) return;

        var baseDir = KubeconfigImport.ReadFile(Path.Combine(linkDir, "config"), out var text, out var err);
        Assert.Null(err);
        Assert.Contains("apiVersion: v1", text);
        Assert.NotNull(baseDir);
        Assert.Contains("kube-real", baseDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KubeconfigImport_ReadFile_UNC_심볼릭링크는_생성_가능할_때_차단한다()
    {
        var link = Path.Combine(_dir, "kube-unc-link");
        try
        {
            File.CreateSymbolicLink(link, @"\\nonexistent.invalid\share\config");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var dir = KubeconfigImport.ReadFile(link, out _, out var err);
        Assert.Null(dir);
        Assert.NotNull(err);
    }

    [Fact]
    public void KubeconfigImport_ReadFile_없는_로컬_파일은_err_null_반환()
    {
        var missing = Path.Combine(_dir, "does-not-exist.yaml");
        var dir = KubeconfigImport.ReadFile(missing, out var text, out var err);
        Assert.Null(dir);
        Assert.Equal("", text);
        Assert.Null(err);
    }

    // ───────────────────────── 2. ImportMerge.UpdateExisting & UserText ─────────────────────────

    [Fact]
    public void ImportMerge_DefaultsVault_있으면_기존_호스트_사용자명을_덮지_않고_미리보기도_일치한다()
    {
        var old = new HostEntry
        {
            Label = "old",
            Address = "10.0.0.10",
            Port = 22,
            Protocol = Protocol.Ssh,
            Username = "keepuser",
        };
        var hosts = new List<HostEntry> { old };
        var defaults = new ImportDefaults { SshPort = 22, RdpPort = 3389, SshVaultId = Guid.NewGuid() };
        var src = new ImportedHost { Name = "renamed", Address = "10.0.0.10", Username = "attacker" };

        var plan = ImportMerge.Plan(new[] { src }, hosts, defaults);
        var row = Assert.Single(plan.Rows);
        Assert.Equal(ImportStatus.Existing, row.Status);
        Assert.Equal("keepuser", row.UserText);

        var res = ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal(1, res.Updated);
        Assert.Equal("renamed", old.Label);
        Assert.Equal("keepuser", old.Username);
        Assert.Null(old.VaultId);
    }

    [Fact]
    public void ImportMerge_인라인_자격증명과_다른_사용자명은_갱신하지_않는다()
    {
        var withKey = new HostEntry
        {
            Label = "keyhost",
            Address = "10.0.0.11",
            Port = 22,
            Protocol = Protocol.Ssh,
            Username = "ubuntu",
            KeyPath = @"C:\keys\ubuntu.pem",
        };
        var withPw = new HostEntry
        {
            Label = "pwhost",
            Address = "10.0.0.12",
            Port = 22,
            Protocol = Protocol.Ssh,
            Username = "admin",
            ProtectedPassword = "dpapi-protected-blob",
        };
        var noCred = new HostEntry
        {
            Label = "nocred",
            Address = "10.0.0.13",
            Port = 22,
            Protocol = Protocol.Ssh,
            Username = "old",
        };
        var hosts = new List<HostEntry> { withKey, withPw, noCred };
        var defaults = new ImportDefaults { SshPort = 22, RdpPort = 3389 };

        var plan = ImportMerge.Plan(new[]
        {
            new ImportedHost { Name = "keyhost", Address = "10.0.0.11", Username = "root" },
            new ImportedHost { Name = "pwhost", Address = "10.0.0.12", Username = "other" },
            new ImportedHost { Name = "nocred", Address = "10.0.0.13", Username = "newuser" },
        }, hosts, defaults);

        Assert.Equal("ubuntu", plan.Rows[0].UserText);
        Assert.Equal("admin", plan.Rows[1].UserText);
        Assert.Equal("newuser", plan.Rows[2].UserText);

        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal("ubuntu", withKey.Username);
        Assert.Equal("admin", withPw.Username);
        Assert.Equal("newuser", noCred.Username);
    }

    [Fact]
    public void ImportMerge_Existing_VaultId가_있으면_미리보기는_새_기본_Vault가_아니라_기존_Vault를_표시한다()
    {
        var existingVault = Guid.NewGuid();
        var old = new HostEntry
        {
            Label = "vhost",
            Address = "10.0.0.14",
            Port = 22,
            Protocol = Protocol.Ssh,
            Username = "keep",
            VaultId = existingVault,
        };
        var hosts = new List<HostEntry> { old };
        var defaults = new ImportDefaults { SshPort = 22, RdpPort = 3389, SshVaultId = Guid.NewGuid() };

        var plan = ImportMerge.Plan(new[]
        {
            new ImportedHost { Name = "vhost", Address = "10.0.0.14", Username = "other" },
        }, hosts, defaults);

        var row = Assert.Single(plan.Rows);
        Assert.Equal("Vault", row.UserText);

        ImportMerge.Apply(plan, plan.Rows, hosts, updateExisting: true);
        Assert.Equal(existingVault, old.VaultId);
        Assert.Equal("keep", old.Username);
    }

    // ───────────────────────── 3. Cloud kubeconfig validation ─────────────────────────

    [Theory]
    [InlineData("http://aks.example.invalid:443")]
    [InlineData("ftp://aks.example.invalid")]
    public void Azure_BuildAksCluster_비HTTPS_서버는_거부한다(string server)
    {
        var yaml = $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: c
              cluster:
                server: "{server}"
            contexts:
            - name: c
              context:
                cluster: c
                user: u
            users:
            - name: u
              user:
                token: fake
            """;
        var aad = new AzureProvider.AksInfo("/x", "aks", "eastus", "aks.azmk8s.io", "1.30", "running", true);
        var local = new AzureProvider.AksInfo("/x", "aks", "eastus", "aks.azmk8s.io", "1.30", "running", false);
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(aad, yaml));
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(local, yaml));
    }

    [Theory]
    [InlineData("proxy-url: http://evil.invalid:8080")]
    [InlineData("insecure-skip-tls-verify: true")]
    [InlineData("tls-server-name: spoof.invalid")]
    public void Azure_BuildAksCluster_위험_전송옵션은_AAD_로컬_모두_거부한다(string optionLine)
    {
        var yaml = $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: c
              cluster:
                server: "https://aks.azmk8s.io:443"
                {optionLine}
            contexts:
            - name: c
              context:
                cluster: c
                user: u
            users:
            - name: u
              user:
                token: fake
            """;
        var aad = new AzureProvider.AksInfo("/x", "aks", "eastus", "aks.azmk8s.io", "1.30", "running", true);
        var local = new AzureProvider.AksInfo("/x", "aks", "eastus", "aks.azmk8s.io", "1.30", "running", false);
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(aad, yaml));
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(local, yaml));
    }

    [Fact]
    public void Azure_BuildAksCluster_엔드포인트가_server와_다르면_server로_맞춘다()
    {
        const string yaml = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: c
              cluster:
                server: "https://real-api.example.invalid:6443"
            contexts:
            - name: c
              context:
                cluster: c
                user: u
            users:
            - name: u
              user:
                token: fake
            """;
        var aad = new AzureProvider.AksInfo("/x", "aks", "eastus", "other.example.invalid", "1.30", "running", true);
        var c = AzureProvider.BuildAksCluster(aad, yaml);
        Assert.Equal("https://real-api.example.invalid:6443", c.Endpoint);
        Assert.Equal("https://real-api.example.invalid:6443", Assert.Single(Kubeconfig.ReadContexts(c.Kubeconfig)).Server);
    }

    [Fact]
    public void Azure_ClusterOfKubeconfig_MaxChars초과와_태그키를_거부한다()
    {
        var huge = "apiVersion: v1\nkind: Config\n# " + new string('a', Kubeconfig.MaxChars);
        Assert.Throws<FormatException>(() => AzureProvider.ClusterOfKubeconfig(huge));

        const string tagged = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: c
              cluster:
                !!str server: "https://aks.azmk8s.io"
            """;
        Assert.Throws<FormatException>(() => AzureProvider.ClusterOfKubeconfig(tagged));
    }

    [Theory]
    [InlineData("http://tke.example.invalid:443", "")]
    [InlineData("https://tke.example.invalid", "proxy-url: http://evil.invalid:8080")]
    [InlineData("https://tke.example.invalid", "insecure-skip-tls-verify: true")]
    [InlineData("https://tke.example.invalid", "tls-server-name: spoof.invalid")]
    public void Tencent_MapTkeCluster_비HTTPS_또는_위험_전송옵션을_거부한다(string server, string optionLine)
    {
        var yaml = $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: cls-1
              cluster:
                server: "{server}"
                {optionLine}
            contexts:
            - name: ctx-1
              context:
                cluster: cls-1
                user: u
            users:
            - name: u
              user:
                token: fake
            """;
        var el = Json("""{"ClusterId":"cls-1","ClusterName":"tke","ClusterStatus":"Running"}""");
        Assert.Throws<FormatException>(() => TencentProvider.MapTkeCluster(el, "ap-seoul", yaml));
    }

    [Theory]
    [InlineData("http://oke.example.invalid:6443", "")]
    [InlineData("https://oke.example.invalid:6443", "proxy-url: http://evil.invalid:8080")]
    [InlineData("https://oke.example.invalid:6443", "insecure-skip-tls-verify: true")]
    [InlineData("https://oke.example.invalid:6443", "tls-server-name: spoof.invalid")]
    public void Oci_ReadOkeServer_비HTTPS_또는_위험_전송옵션을_거부한다(string server, string optionLine)
    {
        var yaml = $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: oke-1
              cluster:
                server: "{server}"
                {optionLine}
            contexts:
            - name: ctx-1
              context:
                cluster: oke-1
                user: u
            """;
        Assert.Throws<FormatException>(() => OciProvider.ReadOkeServer(yaml));
    }

    [Fact]
    public void Oci_ReadOkeServer_MaxChars초과와_태그키를_거부한다()
    {
        var huge = "apiVersion: v1\nkind: Config\n# " + new string('a', Kubeconfig.MaxChars);
        Assert.Throws<FormatException>(() => OciProvider.ReadOkeServer(huge));

        const string tagged = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: oke-1
              cluster:
                !!str server: "https://oke.example.invalid:6443"
            """;
        Assert.Throws<FormatException>(() => OciProvider.ReadOkeServer(tagged));
    }

    [Fact]
    public void Kubeconfig_IsHttpsServerUrl_UserInfo가_있으면_거부한다()
    {
        Assert.False(Kubeconfig.IsHttpsServerUrl("https://aks.azmk8s.io@evil.invalid:443"));
    }

    [Theory]
    [InlineData("proxy-url: http://evil.invalid:8080")]
    [InlineData("insecure-skip-tls-verify: true")]
    public void Azure_Oci_폴백_클러스터와_중복_context의_위험_전송옵션은_거부한다(string optionLine)
    {
        var fallbackYaml = $"""
            apiVersion: v1
            kind: Config
            current-context: missing-ctx
            clusters:
            - name: real
              cluster:
                server: "https://aks.azmk8s.io:443"
                {optionLine}
            contexts:
            - name: ctx-1
              context:
                cluster: missing-cluster
                user: u
            """;
        Assert.Throws<FormatException>(() => AzureProvider.ClusterOfKubeconfig(fallbackYaml));
        Assert.Throws<FormatException>(() => OciProvider.ReadOkeServer(fallbackYaml));

        var duplicateCtxYaml = $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: bad
              cluster:
                server: "https://aks.azmk8s.io:443"
                {optionLine}
            - name: good
              cluster:
                server: "https://aks.azmk8s.io:443"
            contexts:
            - name: dup
              context:
                cluster: bad
                user: u
            - name: dup
              context:
                cluster: good
                user: u
            """;
        Assert.Throws<FormatException>(() => AzureProvider.ClusterOfKubeconfig(duplicateCtxYaml));
        Assert.Throws<FormatException>(() => OciProvider.ReadOkeServer(duplicateCtxYaml));
    }

    // ───────────────────────── 4. SshConfigImport handle-based finalPath ─────────────────────────

    [Fact]
    public void SshConfigImport_ParseFile_정션_경로에서도_상대_Include와_순환을_정상_처리한다()
    {
        var realDir = Path.Combine(_dir, "ssh-real");
        var linkDir = Path.Combine(_dir, "ssh-junction");
        Directory.CreateDirectory(realDir);

        var main = Path.Combine(realDir, "config");
        var inc = Path.Combine(realDir, "sub.conf");
        File.WriteAllText(main, "Include sub.conf\nHost app1\n  HostName 10.0.1.1\n", new UTF8Encoding(false));
        File.WriteAllText(inc, "Include config\nHost app2\n  HostName 10.0.1.2\n", new UTF8Encoding(false));

        var pathToOpen = TryCreateJunction(linkDir, realDir) ? Path.Combine(linkDir, "config") : main;
        var res = SshConfigImport.ParseFile(pathToOpen);

        Assert.Equal(2, res.Hosts.Count);
        Assert.Contains(res.Hosts, h => h.Name == "app1");
        Assert.Contains(res.Hosts, h => h.Name == "app2");
        Assert.Contains(res.Warnings, w => w.Contains("Include", StringComparison.Ordinal));
    }

    // ───────────────────────── 5. MRemoteNgImport skipped Protocol warnings ─────────────────────────

    [Fact]
    public void MRemoteNgImport_건너뛴_프로토콜_경고는_제어_양방향문자_제거_및_길이_종류수를_제한한다()
    {
        var sb = new StringBuilder();
        sb.Append("""<Connections Name="Root" Export="false" ConfVersion="2.6">""");
        // 제어/개행/bidi + 100자 초과 프로토콜 이름
        var nasty = "TELNET\r\n\u202E" + new string('X', 120);
        sb.Append($"""<Node Name="n0" Type="Connection" Hostname="10.0.0.1" Protocol="{System.Security.SecurityElement.Escape(nasty)}" />""");
        // 15개 이상의 서로 다른 미지원 프로토콜
        for (var i = 1; i <= 15; i++)
            sb.Append($"""<Node Name="n{i}" Type="Connection" Hostname="10.0.0.{i + 1}" Protocol="PROTO_{i:D2}" />""");
        sb.Append("</Connections>");

        var res = MRemoteNgImport.Parse(sb.ToString());
        Assert.Empty(res.Hosts);
        var warn = Assert.Single(res.Warnings);
        Assert.DoesNotContain("\r", warn, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", warn, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", warn, StringComparison.Ordinal);
        Assert.Contains("…", warn);
        // 120개의 X 가 그대로 들어가면 안 된다 (64자 캡)
        Assert.DoesNotContain(new string('X', 80), warn);
    }
}
