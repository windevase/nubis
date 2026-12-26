using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 8회 쿠버네티스 2차: PowerShell 인용(유니코드 작은따옴표) · 클러스터 탭 안내 문구를 환경 변수로 ·
/// kubeconfig 태그·병합·비스칼라 키 거부 · auth-provider 확인 · UNC exec 명령 비확인 · 이름 정규식 \z
/// </summary>
[Collection("settings")]
public class Audit8K8s2Tests
{
    private static string Decode(string commandLine)
    {
        const string marker = "-EncodedCommand ";
        var b64 = commandLine[(commandLine.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];
        return Encoding.Unicode.GetString(Convert.FromBase64String(b64));
    }

    // ---------------------------------------------------------------- 1. PowerShell 인용

    [Theory]
    [InlineData("\u2018")]
    [InlineData("\u2019")]
    [InlineData("\u201A")]
    [InlineData("\u201B")]
    [InlineData("'")]
    public void PowerShell_작은따옴표_글자는_모두_두_번으로(string q)
    {
        Assert.Equal($"'a{q}{q}b'", PowerShellQuote.Single($"a{q}b"));
        Assert.Equal($"'{q}{q}{q}{q}'", PowerShellQuote.Single($"{q}{q}"));
        Assert.Equal("'abc'", PowerShellQuote.Single("abc"));
        Assert.Equal("''", PowerShellQuote.Single(""));
    }

    [Fact]
    public void 터미널_입력_명령의_PsQuote_는_공용_인용을_쓴다()
    {
        Assert.Equal("'a\u2019\u2019b'", K8sTerminal.PsQuote("a\u2019b"));
        Assert.Equal("'a''b'", K8sTerminal.PsQuote("a'b"));
    }

    [Fact]
    public void 클러스터_셸_스크립트에는_이름이_들어가지_않는다()
    {
        var name = "prod\u2019; Write-Host pwned; Write-Host \u2018x";
        var c = new K8sCluster { Name = name, ContextName = name };
        var script = Decode(K8sTerminal.ClusterShellCommand());
        Assert.DoesNotContain("pwned", script);
        Assert.DoesNotContain("prod", script);
        Assert.Contains("$env:" + K8sTerminal.BannerVar1, script);
        Assert.Contains("$env:" + K8sTerminal.BannerVar2, script);
        // 이름은 환경 변수 값으로만 간다
        var env = K8sTerminal.ClusterEnvironment(c, @"C:\tmp\k.yaml");
        Assert.Contains("pwned", env[K8sTerminal.BannerVar1]);
        Assert.Equal(@"C:\tmp\k.yaml", env["KUBECONFIG"]);
    }

    [Fact]
    public void 안내_환경_변수_값에는_제어_문자가_없다()
    {
        var c = new K8sCluster { Name = "a\0PATH=C:\\evil\nb\u001b[2J", ContextName = "x" };
        var env = K8sTerminal.ClusterEnvironment(c, @"C:\tmp\k.yaml");
        foreach (var v in env.Values) Assert.DoesNotContain(v, ch => char.IsControl(ch));
    }

    [Fact]
    public void Claude_hook_명령의_경로도_유니코드_작은따옴표를_두_번으로()
    {
        var cmd = ClaudeGuard.ContextHookCommand("C:\\it\u2019s\\active-session.txt");
        var script = cmd.Contains("-EncodedCommand ") ? Decode(cmd) : cmd;
        Assert.Contains("'C:/it\u2019\u2019s/active-session.txt'", script);
    }

    // ---------------------------------------------------------------- 2. kubeconfig 키 조회 통일

    private const string Head = "apiVersion: v1\nkind: Config\n";

    private static string Cfg(string cluster = "cluster: {server: 'https://x'}", string user = "user: {token: abc}", string extra = "") =>
        Head + $"clusters:\n- name: c1\n  {cluster}\nusers:\n- name: u1\n  {user}\ncontexts:\n- name: ctx\n  context: {{cluster: c1, user: u1}}\n" + extra;

    [Theory]
    [InlineData("!!str tokenFile: \\\\host\\share\\t")]
    [InlineData("<<: {tokenFile: x}")]
    [InlineData("? [a, b]\n    : c")]
    [InlineData("!!str exec: {command: aws}")]
    public void 사용자_맵의_태그_병합_비스칼라_키는_거부(string line)
    {
        var yaml = Cfg(user: "user:\n    " + line);
        Assert.Throws<FormatException>(() => Kubeconfig.Load(yaml));
        Assert.Throws<FormatException>(() => Kubeconfig.ReadContexts(yaml));
    }

    [Fact]
    public void 중첩_exec_와_auth_provider_맵의_태그_키도_거부()
    {
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg(user: "user: {exec: {!!str command: aws}}")));
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg(user: "user: {auth-provider: {<<: {name: gcp}}}")));
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg(user: "user: {auth-provider: {name: gcp, config: {!!str cmd-path: x}}}")));
    }

    [Fact]
    public void 항목_맵_cluster_맵_최상위의_태그_키도_거부()
    {
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg(cluster: "!!str cluster: {server: 'https://x'}")));
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg(cluster: "cluster: {server: 'https://x', !!str certificate-authority: '\\\\h\\s\\ca'}")));
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Cfg() + "!!str current-context: ctx\n"));
    }

    [Fact]
    public void 평범한_kubeconfig_와_따옴표_키는_그대로_읽힌다()
    {
        var yaml = Cfg(user: "\"user\": {\"tokenFile\": 'C:\\t.txt', 'exec': null}");
        var doc = Kubeconfig.Load(yaml);
        Assert.Equal("c1", Kubeconfig.ReadContexts(doc).Single().Cluster);
        Assert.Contains(@"C:\t.txt", Kubeconfig.ReferencedFiles(doc, "ctx", null));
    }

    // ---------------------------------------------------------------- 3. UNC exec 명령은 확인하지 않는다

    [Theory]
    [InlineData(@"\\10.255.255.1\share\plugin.exe")]
    [InlineData("//10.255.255.1/share/plugin")]
    [InlineData(@"\\?\UNC\10.255.255.1\share\p.exe")]
    [InlineData(@"\\.\pipe\x")]
    public void CommandExists_는_UNC_장치_경로를_접근하지_않고_false(string cmd)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(Kubectl.CommandExists(cmd));
        Assert.True(sw.ElapsedMilliseconds < 10000);   // 네트워크 접속을 시도했다면 시간 초과까지 걸린다
    }

    // ---------------------------------------------------------------- 4. auth-provider

    private const string ApUser = "user:\n    auth-provider:\n      name: gcp\n      config:\n        cmd-path: C:\\tools\\gcloud.cmd\n        access-token: SECRETTOKEN123\n" +
                                  "        idp-certificate-authority: C:\\certs\\idp.pem\n        cmd-args: config config-helper";

    [Fact]
    public void auth_provider_는_가져오기_정보에_드러난다()
    {
        var doc = Kubeconfig.Load(Cfg(user: ApUser));
        var info = Assert.Single(KubeconfigImport.Describe(doc, null, Array.Empty<K8sCluster>()));
        Assert.Equal("gcp", info.AuthProvider);
        Assert.True(info.NeedsAuthConfirm);
        Assert.Null(info.ExecCommand);
        // 일반 토큰 사용자는 확인이 필요 없다
        var plain = Assert.Single(KubeconfigImport.Describe(Kubeconfig.Load(Cfg()), null, Array.Empty<K8sCluster>()));
        Assert.False(plain.NeedsAuthConfirm);
    }

    [Fact]
    public void auth_provider_확인_문구는_명령은_보이고_토큰값은_숨긴다()
    {
        var doc = Kubeconfig.Load(Cfg(user: ApUser));
        var text = McpK8sRules.AuthConfirmText(doc, "ctx", null, "gcp");
        Assert.Contains("auth-provider gcp", text);
        Assert.Contains(@"cmd-path=C:\tools\gcloud.cmd", text);
        Assert.Contains("cmd-args=config config-helper", text);
        Assert.Contains("access-token", text);
        Assert.DoesNotContain("SECRETTOKEN123", text);
        Assert.Equal("", McpK8sRules.AuthConfirmText(doc, "ctx", null, null));
    }

    [Fact]
    public void exec_가_있으면_확인_문구는_exec_형식을_그대로_쓴다()
    {
        var doc = Kubeconfig.Load(Cfg(user: "user: {exec: {command: aws, args: [eks, get-token], env: [{name: K, value: V}]}}"));
        var info = Assert.Single(KubeconfigImport.Describe(doc, null, Array.Empty<K8sCluster>()));
        var text = McpK8sRules.AuthConfirmText(doc, "ctx", info.ExecCommand, info.AuthProvider);
        Assert.Contains("ctx: aws eks get-token", text);
        Assert.Contains("env: K", text);
        Assert.DoesNotContain("V\n", text + "\n");
    }

    [Fact]
    public void oidc_idp_certificate_authority_경로도_참조_파일_검사_대상()
    {
        var yaml = Cfg(user: "user:\n    auth-provider:\n      name: oidc\n      config:\n        idp-certificate-authority: \\\\evil\\share\\ca.pem");
        var doc = Kubeconfig.Load(yaml);
        Assert.Equal(new[] { @"\\evil\share\ca.pem" }, Kubeconfig.ReferencedFiles(doc, "ctx", @"C:\base"));
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "ctx", @"C:\base", pasted: false));
        // *-data 가 같이 있으면 파일은 읽히지 않는 것으로
        var withData = Cfg(user: "user:\n    auth-provider:\n      name: oidc\n      config:\n        idp-certificate-authority: x.pem\n        idp-certificate-authority-data: QUJD");
        Assert.Empty(Kubeconfig.ReferencedFiles(Kubeconfig.Load(withData), "ctx", @"C:\base"));
    }

    [Fact]
    public void auth_provider_확인_머리글()
    {
        Assert.Equal("", McpK8sRules.AuthConfirmHeader(false, false));
        Assert.Contains("exec", McpK8sRules.AuthConfirmHeader(true, false));
        Assert.DoesNotContain("auth-provider", McpK8sRules.AuthConfirmHeader(true, false));
        Assert.Contains("auth-provider", McpK8sRules.AuthConfirmHeader(false, true));
        Assert.Equal(2, McpK8sRules.AuthConfirmHeader(true, true).Split('\n').Length);
    }

    // ---------------------------------------------------------------- 5. 이름 정규식 \z

    [Theory]
    [InlineData("web\n")]
    [InlineData("web\r\n")]
    [InlineData("a.b\n")]
    public void 쿠버네티스_이름은_끝_줄바꿈을_허용하지_않는다(string s)
    {
        Assert.False(K8sPortForward.IsK8sName(s));
        Assert.False(K8sCluster.IsValidNamespace(s));
        Assert.True(K8sPortForward.IsK8sName(s.TrimEnd('\r', '\n')));
    }
}
