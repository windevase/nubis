using System;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>18라운드 k8s10: 주소 뒤에 @ 가 든 글자가 이어질 때 (c-01) · 찾을 글자의 수 (c-02) · 오류 문구에 들어가는 긴 이름 (c-03)</summary>
public class Loop10K8sTests
{
    private static string Config(string server, string user = "{}") =>
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: \"" + server + "\"}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: " + user + "\n";

    // ---------- c-01 ----------

    [Theory]
    [InlineData("tok3nValue", "tok3nValue", ",admin@corp.com")]
    [InlineData("tok3nValue", "tok3nValue", ";admin@corp.com")]
    [InlineData("tok3nValue", "tok3nValue", "(admin@corp.com)")]
    [InlineData("tok3nValue", "tok3nValue", "|a@b|c@d")]
    [InlineData("tok3nValue", "tok3nValue", "\\nadmin@corp.com")]   // JSON 문자열의 줄바꿈
    [InlineData("tok3nValue", "tok3nValue", ",admin:x@corp.com")]
    [InlineData("tok3nValue", "tok3nValue", "에서,admin@corp.com")]
    [InlineData("tok3nValue", "tok3nValue", "...and")]
    [InlineData("tok3nValue", "tok3nValue", ".and")]
    [InlineData("tok3nValue", "tok3nValue", "-admin@corp.com")]
    [InlineData("to@k3n", "to%40k3n", ",admin@corp.com")]
    [InlineData("to%40k3n", "to@k3n", ",admin@corp.com")]
    [InlineData("tok!3n", "tok%213n", ",admin@corp.com")]
    [InlineData("svc:LongPw0rd", "svc:Long%50w0rd", ",admin@corp.com")]
    [InlineData("svc:Lo@ng:Pw0rd", "svc:Lo@ng%3APw0rd", ",x:y@corp.com")]
    public void 주소_뒤에_골뱅이가_든_글자가_이어져도_계정을_가린다(string saved, string printed, string after)
    {
        var mask = KubeOutputMask.For(Config($"http://{saved}@h.example:6443/"));
        Assert.Equal($"see http://***@h.example:6443{after} end", mask.Output($"see http://{printed}@h.example:6443{after} end"));
    }

    [Theory]
    [InlineData("http://git@h.example.org,admin@corp.com")]
    [InlineData("http://git@h.example2,admin@corp.com")]
    [InlineData("http://x@h.example,git@corp.com")]
    [InlineData("http://git2@h.example,admin@corp.com")]
    [InlineData("http://git:x@h.example,admin@corp.com")]
    public void 이어진_글자가_있어도_다른_계정과_호스트는_그대로_둔다(string text) =>
        Assert.Equal(text, KubeOutputMask.For(Config("http://git@h.example/")).Output(text));

    [Fact]
    public void 포트가_더_긴_다른_주소는_그대로_둔다()
    {
        const string text = "http://git@h.example:64430/x";
        Assert.Equal(text, KubeOutputMask.For(Config("http://git@h.example:6443/")).Output(text));
    }

    // ---------- c-02 ----------

    [Fact]
    public void 토큰_주소가_수천_개면_하나씩_찾지_않고_출력을_보이지_않는다()
    {
        static KubeOutputMask Many(int n) => KubeOutputMask.For(Config("https://k.example",
            "{as-groups: [" + string.Join(",", Enumerable.Range(0, n).Select(i => $"\"x://tok@h{i}.example/\"")) + "]}"));
        Assert.Equal("at x://***@h399.example, x://tok@h400.example", Many(400).Output("at x://tok@h399.example, x://tok@h400.example"));
        Assert.StartsWith("kubeconfig ", Many(4900).Output("at x://tok@h1.example"));
    }

    // ---------- c-03 ----------

    [Theory]
    [InlineData("a: *{0}\n")]
    [InlineData("a: &{0} 1\nb: &{0} 2\n")]
    public void 긴_이름은_오류_문구에서_자른다(string yaml)
    {
        var text = yaml.Replace("{0}", new string('b', 100_000));
        var ex = Assert.Throws<FormatException>(() => Kubeconfig.Load(text));
        Assert.InRange(ex.Message.Length, 10, 500);
    }

    [Fact]
    public void 오류_문구의_이름에_보이지_않는_문자를_그대로_넣지_않는다()
    {
        var ex = Assert.Throws<FormatException>(() => YamlGuard.Check("a: *ab\u202Ecd\n"));
        Assert.DoesNotContain('\u202E', ex.Message);
        Assert.Contains("*ab", ex.Message);
        Assert.Contains("(*none)", Assert.Throws<FormatException>(() => YamlGuard.Check("a: *none\n")).Message);
    }
}
