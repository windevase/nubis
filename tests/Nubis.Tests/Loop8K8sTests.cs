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

/// <summary>14라운드 k8s8: 별칭을 겹쳐 쓴 kubeconfig (c-01) · 잘린 표준 출력의 비밀번호 조각 (c-02) · 한글 도메인의 토큰 (c-03)</summary>
[Collection("settings")]
public class Loop8K8sTests
{
    private const string Mark = "\n... (출력이 길어 가운데 12자 생략) ...\n";
    // 정상이면 몇 ms — 끝나지 않는 것만 잡는 넉넉한 한도
    private static readonly TimeSpan Forever = TimeSpan.FromMinutes(2);

    private static string Config(string server, string user = "{}") =>
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: \"" + server + "\"}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: " + user + "\n";

    /// <summary>12단계: 한 단계마다 앞 단계를 10번 가리킨다 — 펼치면 10^12 개</summary>
    private static string Nested(string first) =>
        "{as-user-extra: {l0: &l0 [" + first + "], " + string.Join(", ", Enumerable.Range(1, 12)
            .Select(i => $"l{i}: &l{i} [{string.Join(",", Enumerable.Repeat($"*l{i - 1}", 10))}]")) + "}}";

    private static K8sCluster Bomb() => new()
    {
        Name = "c", ContextName = "k", DefaultNamespace = "x",
        Kubeconfig = Kubeconfig.Extract(Config("http://127.0.0.1:9", Nested("\"x\\\\y\",b")), "k", null),
    };

    // ---------- c-01 ----------

    [Fact]
    public async Task 별칭을_겹쳐_써도_끝나고_그_안의_주소도_가린다()
    {
        var text = Config("https://k.example", Nested("\"http://svc:Passw0rd@p:1\""));
        var mask = await Task.Run(() => KubeOutputMask.For(text)).WaitAsync(Forever);
        Assert.Equal("at http://***@p:1", mask.Output("at http://svc:Passw0rd@p:1"));
        Assert.Equal("bad *** x", mask.Error("bad Passw0rd x"));
    }

    [Fact]
    public void 다른_키에서_먼저_본_스칼라도_server_자리에서_다시_본다()
    {
        var mask = KubeOutputMask.For("a: &u \"admin:Passw0rd@h:1\"\nb: *u\nclusters:\n- name: c\n  cluster: {server: *u}\n");
        Assert.Equal("dial ***@h:1", mask.Output("dial admin:Passw0rd@h:1"));
    }

    [Fact]
    public void 노드가_너무_많으면_덜_가리지_않고_출력을_보이지_않는다()
    {
        var mask = KubeOutputMask.For(Config("https://a:Passw0rd@h", "{x: [" + string.Join(",", Enumerable.Repeat("b", 250_000)) + "]}"));
        Assert.StartsWith("kubeconfig ", mask.Error("bad Passw0rd x"));
    }

    [Fact]
    public async Task 별칭을_겹쳐_쓴_kubeconfig_로도_RunAsync_가_끝난다()
    {
        if (Kubectl.Locate(SettingsStore.Current.KubectlPath) == null) { TestEnvironment.CannotRun("kubectl 없음"); return; }
        using var cache = new KubeCache();
        var r = await Task.Run(() => Kubectl.RunAsync(Bomb(), ["get", "pods"], TimeSpan.FromMinutes(1), CancellationToken.None)).WaitAsync(Forever);
        Assert.NotEqual(0, r.ExitCode);
        Assert.NotEqual("", r.Error);
    }

    [Fact]
    public async Task 별칭을_겹쳐_쓴_kubeconfig_로도_포트_포워딩_시작이_돌아온다()
    {
        if (Kubectl.Locate(SettingsStore.Current.KubectlPath) == null) { TestEnvironment.CannotRun("kubectl 없음"); return; }
        using var cache = new KubeCache();
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
        var forward = new K8sForward(Bomb(), "default", K8sKind.Pods, "p", port, 80, null);
        await Task.Run(forward.Start).WaitAsync(Forever);
        forward.Stop();
        K8sForward.WaitForPendingCleanups(10_000);
    }

    // ---------- c-02 ----------

    [Fact]
    public void 잘린_표준_출력도_잘린_자리에_걸친_줄을_버린다()
    {
        var mask = KubeOutputMask.For(Config("http://admin:LongPassw0rd@p:1/x"));
        var text = "first\nat http://admin:LongPa" + Mark + "ssw0rd@p:1/x\nlast";
        Assert.Equal("first\n" + Mark + "\nlast", mask.Output(text, truncated: true));
        Assert.Equal("a" + Mark + "b", KubeOutputMask.For(Config("https://k.example")).Output("a" + Mark + "b", truncated: true));   // 가릴 것이 없으면 그대로
    }

    /// <summary>주소 길이를 한 글자씩 바꿔 잘리는 자리가 비밀번호를 지나가게 한다</summary>
    [Fact]
    public async Task 실제_kubectl_의_긴_cluster_info_에_비밀번호_조각이_남지_않는다()
    {
        if (Kubectl.Locate(SettingsStore.Current.KubectlPath) == null) { TestEnvironment.CannotRun("kubectl 없음"); return; }
        using var cache = new KubeCache();
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = ServeAsync(listener, stop.Token);
        const string password = "LongPassw0rd-Secret";
        var truncated = 0;
        for (var n = 1; n <= 12; n++)
        {
            var cluster = new K8sCluster { Name = "c", ContextName = "k", Kubeconfig = Config($"http://admin:{password}@127.0.0.1:{port}/{new string('p', n)}") };
            // 한도를 줄여 서비스 60개로도 잘리게
            var r = await Kubectl.RunAsync(cluster, ["cluster-info"], TimeSpan.FromMinutes(2), CancellationToken.None, maxOutput: 6000);
            Assert.Contains("http://***@127.0.0.1", r.Output);
            if (r.Truncated) truncated++;
            foreach (var line in r.Output.Split('\n'))
                Assert.False(line.Contains("admin:") || (line.Contains('@') && !line.Contains("://***@")), line);
        }
        Assert.Equal(12, truncated);
        stop.Cancel();
        await serving;
    }

    // ---------- c-03 ----------

    [Theory]
    [InlineData("클러스터.example", "%ED%81%B4%EB%9F%AC%EC%8A%A4%ED%84%B0.example")]
    [InlineData("%ED%81%B4%EB%9F%AC%EC%8A%A4%ED%84%B0.example", "클러스터.example")]
    [InlineData("%ed%81%b4%eb%9f%ac%ec%8a%a4%ed%84%b0.Example", "%ED%81%B4%EB%9F%AC%EC%8A%A4%ED%84%B0.Example")]
    public void 한글_도메인의_토큰도_가린다(string saved, string printed)
    {
        var mask = KubeOutputMask.For(Config($"http://tok!en@{saved}/x"));
        Assert.Equal($"at http://***@{printed}/x", mask.Output($"at http://tok%21en@{printed}/x"));
        const string other = "at http://tok%21en@다른곳.example/x";
        Assert.Equal(other, mask.Output(other));
    }

    // ---------- 도우미 ----------

    /// <summary>사용자의 ~/.kube/cache 를 건드리지 않게</summary>
    private sealed class KubeCache : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "kubecache-" + Guid.NewGuid().ToString("N"));
        private readonly string? _before = Environment.GetEnvironmentVariable("KUBECACHEDIR");
        public KubeCache() => Environment.SetEnvironmentVariable("KUBECACHEDIR", _dir);
        public void Dispose()
        {
            Environment.SetEnvironmentVariable("KUBECACHEDIR", _before);
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }
    }

    private static async Task ServeAsync(TcpListener listener, CancellationToken ct)
    {
        var services = "{\"kind\":\"ServiceList\",\"apiVersion\":\"v1\",\"metadata\":{},\"items\":[" + string.Join(",", Enumerable.Range(100, 60).Select(i =>
            $"{{\"metadata\":{{\"name\":\"svc{i}\",\"namespace\":\"kube-system\",\"labels\":{{\"kubernetes.io/cluster-service\":\"true\"}}}},\"spec\":{{\"ports\":[{{\"port\":80}}]}}}}")) + "]}";
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var path = (await reader.ReadLineAsync(ct) ?? "").Split(' ').ElementAtOrDefault(1) ?? "";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }
                var body = path.Contains("/services") ? services
                    : path.EndsWith("/api/v1") || path.Contains("/api/v1?") ? "{\"kind\":\"APIResourceList\",\"groupVersion\":\"v1\",\"resources\":[{\"name\":\"services\",\"singularName\":\"service\",\"namespaced\":true,\"kind\":\"Service\",\"verbs\":[\"get\",\"list\"]}]}"
                    : path.Contains("/apis") ? "{\"kind\":\"APIGroupList\",\"apiVersion\":\"v1\",\"groups\":[]}"
                    : "{\"kind\":\"APIVersions\",\"versions\":[\"v1\"]}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
