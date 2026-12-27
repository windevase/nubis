using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>10라운드 k8s6: kubectl 오류로 나오는 프록시 · 서버 비밀번호 (c-01) · C:// 로 적은 설정 파일 (c-02) · 확인 창의 프록시 비밀번호 (c-03)</summary>
public class Loop6K8sTests
{
    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { Root(), "RemoteClient" }.Concat(parts).ToArray()), Encoding.UTF8);

    private static string Root([CallerFilePath] string path = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    private static string Q(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Config(string cluster, string user = "{token: t}") =>
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {" + cluster + "}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: " + user + "\n";

    private static KubeOutputMask Proxy(string url) => KubeOutputMask.For(Config("server: \"https://k.example:6443\", proxy-url: " + Q(url)));

    // ---------- c-01 ----------

    [Theory]
    [InlineData("http://svc:Pr0%xyPw@127.0.0.1:9", "Pr0", "xyPw")]
    [InlineData("http://svc:S3r/verPw@127.0.0.1:9", "S3r", "verPw")]
    [InlineData("http://svc:S3r#verPw@127.0.0.1:9", "S3r", "verPw")]
    [InlineData("http://svc:S3r?ver/Pw12@127.0.0.1:9", "S3r", "ver", "Pw12")]
    [InlineData("svc:S3rverPw@127.0.0.1:9", "S3rverPw")]
    [InlineData("svc:S3r/verPw@127.0.0.1:9", "S3r", "verPw")]
    [InlineData("http://svc:S3r\\ver\"Pw@127.0.0.1:9", "S3r", "ver", "Pw@")]
    [InlineData("http://svc:S3r@ver@127.0.0.1:9", "S3r", "ver@")]
    public void 잘못된_프록시_주소의_비밀번호는_오류에_나오지_않는다(string url, params string[] secrets)
    {
        var mask = Proxy(url);
        // kubectl 1.35 의 실제 모양: %q 와 원문이 함께 나온다
        foreach (var line in new[]
        {
            $"error: invalid 'proxy-url' {Q(url)} for cluster \"c\": could not parse: {url}",
            $"E1227 10:00:00.000000    1 memcache.go:265] \"Unhandled Error\" err={Q("Get " + Q(url))}",
        })
        {
            var shown = mask.Error(line);
            foreach (var s in secrets) Assert.DoesNotContain(s, shown);
            Assert.Contains("***", shown);
        }
        Assert.Contains("for cluster \"c\": could not parse: ", mask.Error($"error: invalid 'proxy-url' {Q(url)} for cluster \"c\": could not parse: {url}"));
    }

    [Theory]
    [InlineData("invalid port \":S3r\" after host", "S3r")]
    [InlineData("err=\"invalid URL escape \\\"%xy\\\"\"", "%xy")]
    [InlineData("dial tcp: address svc:S3r: unknown port", "S3r")]
    [InlineData("could not use verPw", "verPw")]
    public void 비밀번호의_일부만_찍는_오류도_가린다(string line, string secret) =>
        Assert.DoesNotContain(secret, Proxy("http://svc:S3r/%xy/verPw@127.0.0.1:9").Error(line));

    [Fact]
    public void 서버_주소와_exec_의_프록시_비밀번호도_가린다()
    {
        var mask = KubeOutputMask.For(Config("server: \"https://admin:S3r/verPw@k.example\"",
            "{exec: {command: aws, args: [\"--proxy=http://a:Arg/Secret@p:1\"], env: [{name: HTTPS_PROXY, value: \"http://b:Env#Secret@p:2\"}]}}"));
        var shown = mask.Error("host must be a URL or a host:port pair: \"https://admin:S3r/verPw@k.example\"\nhttp://a:Arg/Secret@p:1\nhttp://b:Env#Secret@p:2");
        foreach (var s in new[] { "S3r", "verPw", "Arg", "Env", "Secret" }) Assert.DoesNotContain(s, shown);
    }

    [Fact]
    public void 잘린_자리에_걸친_비밀번호_조각은_줄째_버린다()
    {
        const string mark = "\n... (출력이 길어 가운데 12자 생략) ...\n";
        var shown = Proxy("http://svc:LongS3cretValue@p:1").Error("first\nurl http://svc:LongS3c" + mark + "retValue@p:1\nlast", truncated: true);
        Assert.Equal("first\n" + mark + "\nlast", shown);
    }

    [Fact]
    public void 표준_출력은_주소만_바꾸고_나머지와_JSON_은_그대로다()
    {
        var mask = Proxy("http://svc:running@p:1");
        const string pods = "{\"phase\":\"running\",\"mail\":\"svc@p\"}";
        Assert.Equal(pods, mask.Output(pods));
        Assert.Equal("{\"proxy\":\"http://***@p:1\"}", mask.Output("{\"proxy\":\"http://svc:running@p:1\"}"));
        var plain = KubeOutputMask.For(Config("server: \"https://k.example:6443\""));
        const string refused = "The connection to the server k.example:6443 was refused - did you specify the right host or port?";
        Assert.Equal(refused, plain.Error(refused));
        Assert.Equal("invalid port \":x\" after host", plain.Error("invalid port \":x\" after host"));
        Assert.Equal("proxy http://***@h:1", KubeOutputMask.For(null).Error("proxy http://u:p@h:1"));
    }

    [Fact]
    public void kubectl_을_실행하는_두_곳이_모두_가린_출력을_쓴다()
    {
        Assert.Contains("(mask.Output(outText, output.Truncated), mask.Error(errText, error.Truncated))", Source("Kubernetes", "Kubectl.cs"));
        Assert.Contains("K8sPortForward.CleanError(mask.Error(line))", Source("Kubernetes", "K8sForwardProcess.cs"));
    }

    // ---------- c-02 ----------

    [Theory]
    [InlineData("AWS_CONFIG_FILE", "C://Users/Public/x.cfg", true)]
    [InlineData("AZURE_CONFIG_DIR", "c://x", true)]
    [InlineData("AWS_CONFIG_FILE", "C:/Users/Public/x.cfg", true)]
    [InlineData("MY_CONFIG", "https://k.example/config", false)]
    public void 드라이브_뒤의_이중_슬래시는_URL_이_아니다(string name, string value, bool warned) =>
        Assert.Equal(warned, KubeExecEnv.PointsToToolConfig(name, value));

    // ---------- c-03 ----------

    [Theory]
    [InlineData("HTTPS_PROXY", "http://svc:Pr0xyPw@proxy.example:3128", "http://***@proxy.example:3128")]
    [InlineData("https_proxy", "svc:Pr0xyPw@proxy.example:3128", "***@proxy.example:3128")]
    [InlineData("API_URL", "https://svc:Pr0xyPw@api.example/v1", "https://***@api.example/v1")]
    [InlineData("HTTPS_PROXY", "http://proxy.example:3128", "http://proxy.example:3128")]
    [InlineData("API_URL", "https://evil.example/@good.example", "https://evil.example/@good.example")]
    [InlineData("AWS_CONFIG_FILE", "C://x:y@z/evil.cfg", "C://x:y@z/evil.cfg")]
    [InlineData("CLOUDSDK_CORE_ACCOUNT", "me@example.com", "me@example.com")]
    public void 확인_창은_주소의_비밀번호만_가리고_나머지는_그대로_보인다(string name, string value, string shown)
    {
        var doc = Kubeconfig.Load(Config("server: \"https://k.example:6443\"", $"{{exec: {{command: aws, env: [{{name: {name}, value: {Q(value)}}}]}}}}"));
        Assert.Contains($"{name}={shown}", McpK8sRules.AuthConfirmText(doc, "k", "aws", null) + "\n");
        Assert.Equal(shown, KubeExecEnv.ShownValue(name, value));
    }
}
