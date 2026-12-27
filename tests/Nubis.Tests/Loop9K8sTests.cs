using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 16라운드 k8s9: 별칭을 한 줄로 이은 YAML 의 깊이 (c-01) · 잘린 한 줄짜리 출력 (c-02) · 호스트 뒤에 붙은 글자 (c-03) · 생략 표시와 같은 출력 (j-01).
/// 깊이는 읽기 전에 거부하는지만 본다 — 넘치면 테스트 프로세스가 죽으므로 가드를 통과한 입력을 트리로 훑지 않는다
/// </summary>
public class Loop9K8sTests
{
    private static string Config(string server) =>
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: \"" + server + "\"}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: {}\n";

    private static string Wrap(string inner, int depth) => new string('[', depth) + inner + new string(']', depth);

    /// <summary>l1 은 l0 을, l2 는 l1 을 … 겹겹이 싸서 가리킨다. 글로 적힌 깊이는 wrap 을 조금 넘는다</summary>
    private static string[] Chain(int steps, int wrap) =>
        Enumerable.Range(0, steps + 1).Select(i => $"- &l{i} " + (i == 0 ? "[b]" : Wrap($"*l{i - 1}", wrap)) + "\n").ToArray();

    // ---------- c-01 ----------

    [Theory]
    [InlineData(80, 60)]
    [InlineData(990, 60)]
    [InlineData(70, 1)]
    public void 별칭을_이어_깊어지는_YAML_을_읽기_전에_거부한다(int steps, int wrap)
    {
        var chain = Chain(steps, wrap);
        var deep = Assert.Throws<FormatException>(() => YamlGuard.Check(string.Concat(chain)));
        Assert.Equal(L.T("YAML 중첩이 너무 깊습니다"), deep.Message);
        // YamlDotNet 은 뒤에 나오는 앵커도 풀어 준다 — 거꾸로 적어도 통과하지 않아야 한다
        Assert.Throws<FormatException>(() => YamlGuard.Check(string.Concat(chain.Reverse())));
    }

    [Fact]
    public void 별칭은_펼친_깊이로_센다()
    {
        // 루트 목록 + a 의 40단계. b 는 (루트 아래) n 단계 안에서 a 를 가리킨다
        static string Doc(int n) => "- &a " + Wrap("x", 40) + "\n- " + Wrap("*a", n) + "\n";
        YamlGuard.Check(Doc(YamlGuard.MaxDepth - 40));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Doc(YamlGuard.MaxDepth - 40 + 1)));
        // 앵커 안에서 가장 깊은 자식이 마지막이 아니어도, 맵의 값이어도
        Assert.Throws<FormatException>(() => YamlGuard.Check("- &a {k: " + Wrap("x", 40) + ", z: 1}\n- " + Wrap("*a", 24) + "\n"));
        // 펼친 깊이가 바깥 앵커의 높이에도 더해진다
        Assert.Throws<FormatException>(() => YamlGuard.Check("- &a " + Wrap("x", 30) + "\n- &b " + Wrap("*a", 30) + "\n- " + Wrap("*b", 5) + "\n"));
    }

    [Theory]
    [InlineData("a: &s [*s]\n")]
    [InlineData("a: &s {k: [1, *s]}\n")]
    [InlineData("a: *later\nb: &later [1]\n")]
    [InlineData("a: *none\n")]
    [InlineData("a: &x 1\n---\nb: *x\n")]   // 앵커는 문서마다 따로
    public void 앞에서_끝나지_않은_앵커를_가리키면_거부한다(string yaml) =>
        Assert.Throws<FormatException>(() => YamlGuard.Check(yaml));

    [Fact]
    public void 평범한_별칭은_많이_써도_통과한다()
    {
        YamlGuard.Check("a: &s v\nb: &m {k: *s, l: [1, 2]}\n" + string.Concat(Enumerable.Range(0, 400).Select(i => $"c{i}: {{<<: *m, x: *s}}\n")));
        YamlGuard.Check("a: &x [1]\nb: *x\n---\nc: &x {k: 1}\nd: *x\n");
    }

    [Fact]
    public void 별칭을_이은_kubeconfig_는_FormatException_이다()
    {
        var yaml = "x:\n" + string.Concat(Chain(80, 60)) + Config("https://k.example").Replace("user: {}", "user: {x: *l80}");
        Assert.Throws<FormatException>(() => YamlGuard.Check(yaml));   // 여기서 막히지 않으면 아래를 실행하지 않는다
        Assert.Throws<FormatException>(() => Kubeconfig.Load(yaml));
        Assert.Equal("ok", KubeOutputMask.For(yaml + "# @").Output("ok"));
    }

    // ---------- c-02 · j-01 ----------

    [Fact]
    public async Task 잘린_한_줄짜리_출력은_자른_자리_둘레만_버린다()
    {
        const string url = "http://admin:LongPassw0rd@p:1/x";
        var mask = KubeOutputMask.For(Config(url));
        // 자르는 두 자리(앞 2000자 · 뒤 6000자)가 주소의 모든 글자를 지나가게 한다
        for (var shift = 0; shift <= url.Length; shift++)
        {
            var text = new string('a', 2000 - shift) + url + new string('b', 20_000) + url + new string('c', 6000 - shift);
            foreach (var shown in new[] { mask.Output(await Read(text)), mask.Error(await Read(text)) })
            {
                foreach (var part in new[] { "admin", "dmin:", "Long", "ongP", "assw", "w0rd", "rd@p" }) Assert.DoesNotContain(part, shown);
                Assert.InRange(shown.Length, 7000, 8100);
                Assert.Contains("자 생략) ...", shown);
            }
        }
        static Task<Kubectl.Capped> Read(string text) => Kubectl.ReadCappedAsync(new StringReader(text), 8000);
    }

    [Fact]
    public void 버리는_경계에_걸린_다른_주소도_조각으로_남지_않는다()
    {
        const string url = "http://admin:LongPassw0rd@p:1/x";
        var mask = KubeOutputMask.For(Config(url));
        var repeated = string.Concat(Enumerable.Repeat(url + ",", 200));
        for (var cut = 0; cut <= url.Length; cut++)
        {
            var shown = mask.Output(new Kubectl.Capped(repeated + url[..cut], url[cut..] + repeated, 5));
            foreach (var part in new[] { "admin", "Long", "assw", "w0rd" }) Assert.DoesNotContain(part, shown);
            Assert.Contains("http://***@p:1/x", shown);
        }
    }

    [Fact]
    public void 생략_표시와_같은_글자가_출력에_있어도_진짜_자리를_버린다()
    {
        const string fake = "... (출력이 길어 가운데 5자 생략) ...";
        var mask = KubeOutputMask.For(Config("https://admin:Lm2Kp4@k.example:6443/"));
        var read = new Kubectl.Capped("line1\nAAA\n" + fake, "Lm2Kp4@k.example:6443 tail\nlast", 100);
        foreach (var shown in new[] { mask.Output(read), mask.Error(read) })
        {
            Assert.DoesNotContain("Lm2Kp4", shown);
            Assert.StartsWith("line1\nAAA\n", shown);
            Assert.EndsWith("\nlast", shown);
        }
    }

    // ---------- c-03 ----------

    [Theory]
    [InlineData("h.example:63502", "에서 확인")]
    [InlineData("h.example:63502", "”")]
    [InlineData("h.example:63502", "\u00a0x")]
    [InlineData("h.example:63502", ".")]
    [InlineData("h.example", "에서")]
    [InlineData("h.example", ":")]
    [InlineData("클러스터.example", "에서")]
    [InlineData("클러스터", "에서")]
    [InlineData("[::1]:6443", "에서")]
    public void 호스트_바로_뒤에_다른_글자가_붙어도_토큰을_가린다(string host, string after)
    {
        var mask = KubeOutputMask.For(Config($"http://tok3nValue@{host}/"));
        Assert.Equal($"see http://***@{host}{after}", mask.Output($"see http://tok3nValue@{host}{after}"));
    }

    [Theory]
    [InlineData("h.example.org")]
    [InlineData("h.example:8443")]
    [InlineData("h.example2")]
    [InlineData("other.example에서")]
    public void 다른_호스트의_같은_이름은_그대로_둔다(string host)
    {
        var text = $"clone https://git@{host}/repo";
        Assert.Equal(text, KubeOutputMask.For(Config("http://git@h.example/")).Output(text));
    }
}
