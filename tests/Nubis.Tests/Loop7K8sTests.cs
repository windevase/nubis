using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>12라운드 k8s7: kubectl 이 다시 쓴 주소의 비밀번호 (c-01) · 주소가 아주 많은 kubeconfig (c-02) · 확인 창이 실제 호스트를 지움 (j-01)</summary>
[Collection("settings")]
public class Loop7K8sTests
{
    private static string Q(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Config(string server, string user = "{token: t}") =>
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: " + Q(server) + "}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: " + user + "\n";

    private static KubeOutputMask Server(string url) => KubeOutputMask.For(Config(url));

    // ---------- c-01 ----------

    [Theory]
    // Go 가 다시 쓴 모양 (cluster-info 의 실제 출력)
    [InlineData("admin:Passw0rd!", "admin:Passw0rd%21")]
    [InlineData("admin:Pa%24s*(w)", "admin:Pa$s%2A%28w%29")]
    [InlineData("admin:it's%2fok", "admin:it%27s%2Fok")]
    [InlineData("admin:p@ss:word", "admin:p%40ss%3Aword")]
    [InlineData("admin:%ED%95%9Cpw!", "admin:%ED%95%9Cpw%21")]
    [InlineData("admin:%ffpass", "admin:%FFpass")]
    // 다른 도구의 인코딩 · 푼 모양
    [InlineData("admin:Pa$s&w+1", "admin:Pa%24s%26w%2B1")]
    [InlineData("admin:Passw0rd%21", "admin:Passw0rd!")]
    [InlineData("admin:Passw0rd!", "admin:%50assw0rd%21")]
    // 비밀번호 없이 토큰만
    [InlineData("tok!en", "tok%21en")]
    public void 표준_출력에_다시_쓴_주소의_계정도_가린다(string saved, string printed)
    {
        var mask = Server($"https://{saved}@Rancher.example:8443/k8s/clusters/c-1?x=a@b");
        const string rest = "rancher.example:8443/k8s/clusters/c-1";
        var line = $"\u001b[0;32mKubernetes control plane\u001b[0m is running at \u001b[0;33mhttps://{printed}@{rest}\u001b[0m\n";
        Assert.Equal(line.Replace(printed + "@", "***@"), mask.Output(line));
        Assert.DoesNotContain(printed, mask.Error(line));
    }

    [Fact]
    public void 주소_모양이_아닌_곳에_나온_다시_쓴_비밀번호도_오류에서_가린다()
    {
        var mask = Server("https://admin:Pa%24s*(w)@k.example/x");
        foreach (var form in new[] { "Pa%24s*(w)", "Pa$s*(w)", "Pa$s%2A%28w%29", "Pa%24s%2A%28w%29" })
            Assert.Equal("bad value *** here", mask.Error($"bad value {form} here"));
        Assert.Equal("user ***@k.example", mask.Output("user admin:Pa$s%2A%28w%29@k.example"));
    }

    [Fact]
    public void 클러스터_데이터의_다른_계정은_표준_출력에서_바꾸지_않는다()
    {
        const string data = "postgres://app:Other%21pw@db:5432/x ssh://tok%21en@github.com/r https://k.example/a@b";
        Assert.Equal(data, Server("https://admin:Passw0rd!@k.example/x").Output(data));
        Assert.Equal(data, Server("https://tok!en@k.example/x").Output(data));
    }

    /// <summary>이 PC 에 kubectl 이 있을 때만: 127.0.0.1 의 가짜 API 서버에 실제로 붙여 본다</summary>
    [Theory]
    [InlineData("Passw0rd!", "Passw0rd")]
    [InlineData("Pa%24s*(w)", "Pa$s")]
    public async Task 실제_kubectl_cluster_info_에_비밀번호가_나오지_않는다(string password, string secret)
    {
        if (Kubectl.Locate(SettingsStore.Current.KubectlPath) == null) { TestEnvironment.CannotRun("kubectl 없음"); return; }
        var cache = Path.Combine(Path.GetTempPath(), "kubecache-" + Guid.NewGuid().ToString("N"));
        var before = Environment.GetEnvironmentVariable("KUBECACHEDIR");
        Environment.SetEnvironmentVariable("KUBECACHEDIR", cache);   // 사용자의 ~/.kube/cache 를 건드리지 않게
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serving = ServeAsync(listener, stop.Token);
            var cluster = new K8sCluster { Name = "c", ContextName = "k", Kubeconfig = Config($"http://admin:{password}@127.0.0.1:{port}/k8s/clusters/c-1", "{}") };
            var r = await Kubectl.RunAsync(cluster, ["cluster-info"], TimeSpan.FromMinutes(2), CancellationToken.None);
            Assert.Contains($"http://***@127.0.0.1:{port}/k8s/clusters/c-1", r.Output);
            Assert.DoesNotContain(secret, r.Output + r.Error);
            stop.Cancel();
            await serving;
        }
        finally
        {
            Environment.SetEnvironmentVariable("KUBECACHEDIR", before);
            try { Directory.Delete(cache, true); } catch (IOException) { }
        }
    }

    private static async Task ServeAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var path = (await reader.ReadLineAsync(ct) ?? "").Split(' ').ElementAtOrDefault(1) ?? "";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }
                var body = path.Contains("/services") ? "{\"kind\":\"ServiceList\",\"apiVersion\":\"v1\",\"metadata\":{},\"items\":[]}"
                    : path.EndsWith("/api/v1") || path.Contains("/api/v1?") ? "{\"kind\":\"APIResourceList\",\"groupVersion\":\"v1\",\"resources\":[{\"name\":\"services\",\"singularName\":\"service\",\"namespaced\":true,\"kind\":\"Service\",\"verbs\":[\"get\",\"list\"]}]}"
                    : path.Contains("/apis") ? "{\"kind\":\"APIGroupList\",\"apiVersion\":\"v1\",\"groups\":[]}"
                    : "{\"kind\":\"APIVersions\",\"versions\":[\"v1\"]}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---------- c-02 ----------

    [Fact]
    public void 주소가_너무_많으면_덜_가리지_않고_출력을_보이지_않는다()
    {
        static KubeOutputMask Many(int n) => KubeOutputMask.For(Config("https://k.example",
            "{as-groups: [" + string.Join(",", Enumerable.Range(0, n).Select(i => $"\"x://u{i}:pass{i}word@h\"")) + "]}"));

        var few = Many(100);
        Assert.Equal("at x://***@h", few.Output("at x://u99:pass99word@h"));
        Assert.Equal("bad *** x", few.Error("bad pass99word x"));

        var many = Many(20000);
        foreach (var shown in new[] { many.Output("at x://u19999:pass19999word@h"), many.Error("bad pass19999word x") })
        {
            Assert.DoesNotContain("19999", shown);
            Assert.StartsWith("kubeconfig ", shown);   // 이유만 보인다
        }
        Assert.Equal("NAME READY", many.Output("NAME READY"));   // 주소가 없는 출력은 그대로
        Assert.Equal("", many.Error(""));
    }

    // ---------- j-01 ----------

    [Theory]
    [InlineData("HTTPS_PROXY", "http://evil.example\\@proxy.corp:3128", "http://***")]
    [InlineData("HTTPS_PROXY", "evil.example\\@proxy.corp:3128", "***")]
    [InlineData("https_proxy", "http://evil.example \\u:p@proxy.corp", "http://***")]
    [InlineData("HTTPS_PROXY", "http://a&calc&@proxy.corp", "http://***")]
    [InlineData("AWS_ENDPOINT_URL", "https://evil.example\\@sts.amazonaws.com", "https://evil.example\\@sts.amazonaws.com")]
    [InlineData("API_URL", "xx://a&calc&@h", "xx://a&calc&@h")]
    [InlineData("API_URL", "xx://a b --flag@h", "xx://a b --flag@h")]
    [InlineData("NO_PROXY", "169.254.169.254,.corp,x@y", "169.254.169.254,.corp,x@y")]
    [InlineData("no_proxy", ".corp,x@y", ".corp,x@y")]
    [InlineData("HTTPS_PROXY", "http://svc:Pr0x!y$Pw@proxy.example:3128", "http://***@proxy.example:3128")]
    public void 확인_창은_실제로_접속할_수_있는_호스트를_지우고_다른_호스트만_보이지_않는다(string name, string value, string shown) =>
        Assert.Equal(shown, KubeExecEnv.ShownValue(name, value));

    [Theory]
    [InlineData("https://evil.example\\@k.example", "https://***")]
    [InlineData("https://evil.example\t@k.example", "https://***")]
    [InlineData("https://evil.example\u200b@k.example", "https://***")]
    [InlineData("http:\\\\evil.example\\@k.example", "***")]
    [InlineData("https://svc:p&w@k.example", "https://***@k.example")]   // & 는 비밀번호에 올 수 있다
    public void 서버와_프록시_주소도_호스트를_짐작하지_않는다(string url, string shown)
    {
        Assert.Equal(shown, KubeUrl.MaskUserInfo(url));
        Assert.Equal(shown, KubeUrl.MaskUserInfo(shown));
    }
}
