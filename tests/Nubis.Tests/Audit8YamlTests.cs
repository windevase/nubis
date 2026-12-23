using System;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>YamlGuard — 깊은 중첩으로 YamlDotNet 이 StackOverflow 로 프로세스를 죽이기 전에 거른다</summary>
public class Audit8YamlTests
{
    private const string NormalKubeconfig = """
        apiVersion: v1
        kind: Config
        current-context: prod
        preferences: {}
        clusters:
        - name: prod
          cluster:
            server: https://k8s.example.com:6443
            certificate-authority-data: "QUJD"
        users:
        - name: admin
          user:
            exec:
              apiVersion: client.authentication.k8s.io/v1beta1
              command: aws
              args:
              - eks
              - get-token
              - --cluster-name
              - prod
              env:
              - name: AWS_PROFILE
                value: "x # not a comment"
        contexts:
        - name: prod
          context: { cluster: prod, user: admin, namespace: default }
        """;

    private const string NormalInventory = """
        all:
          children:
            web:
              children:
                seoul:
                  hosts:
                    web01:
                      ansible_host: 10.0.0.1
                      ansible_user: ops
                      notes: |
                            긴 설명 줄
                                더 깊은 들여쓰기
                                    더 더 깊은 들여쓰기
                    web02: {ansible_host: 10.0.0.2, tags: [a, b, [c, d]]}
        """;

    private static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();

    [Fact]
    public void 정상_kubeconfig와_인벤토리는_통과()
    {
        YamlGuard.Check(NormalKubeconfig);
        YamlGuard.Check(NormalInventory);
        YamlGuard.Check("");
        YamlGuard.Check("a: b\r\nc:\r\n  - d\r\n");
    }

    [Fact]
    public void 정상_kubeconfig는_읽힌다()
    {
        var contexts = Kubeconfig.ReadContexts(NormalKubeconfig);
        Assert.Single(contexts);
        Assert.Equal("prod", contexts[0].Name);
    }

    [Fact]
    public void 깊은_대괄호_중첩은_거부()
    {
        var ex = Assert.Throws<FormatException>(() => YamlGuard.Check(Repeat("[", 50_000)));
        Assert.Contains("깊", ex.Message);
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: " + Repeat("[", YamlGuard.MaxDepth + 1) + Repeat("]", YamlGuard.MaxDepth + 1)));
    }

    [Fact]
    public void 깊은_중괄호_중첩은_거부()
    {
        Assert.Throws<FormatException>(() => YamlGuard.Check(Repeat("{a: ", 50_000)));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Repeat("{", YamlGuard.MaxDepth + 1)));
    }

    [Fact]
    public void 흐름_중첩이_상한_이하면_통과()
    {
        YamlGuard.Check(Repeat("[", YamlGuard.MaxDepth) + Repeat("]", YamlGuard.MaxDepth));
    }

    [Fact]
    public void 앵커_태그_뒤_컬렉션도_센다()
    {
        Assert.Throws<FormatException>(() => YamlGuard.Check(Repeat("&a [", 50_000)));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Repeat("!!seq [", 50_000)));
    }

    [Fact]
    public void 깊은_블록_들여쓰기는_거부()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++) sb.Append(' ', i).Append("k: \n");
        Assert.Throws<FormatException>(() => YamlGuard.Check(sb.ToString()));

        // 한 줄에 겹친 시퀀스 항목
        Assert.Throws<FormatException>(() => YamlGuard.Check(Repeat("- ", 50_000) + "x"));
    }

    [Fact]
    public void 따옴표_주석_블록스칼라_안의_괄호는_세지_않는다()
    {
        YamlGuard.Check("a: \"" + Repeat("[", 1000) + "\"\nb: '" + Repeat("{", 1000) + "'\nc: x # " + Repeat("[", 1000) + "\n");
        YamlGuard.Check("a: |\n  " + Repeat("[", 1000) + "\n  " + Repeat("{", 1000) + "\nb: 1\n");
        YamlGuard.Check("url: http://x/a[1]{2}\nit: it's [fine]\n");
    }

    [Fact]
    public void 문서_경계에서_들여쓰기_단계는_초기화()
    {
        var sb = new StringBuilder();
        for (int round = 0; round < 10; round++)
        {
            sb.Append("---\n");
            for (int i = 0; i < 20; i++) sb.Append(' ', i * 2).Append("k:\n");
        }
        YamlGuard.Check(sb.ToString());
    }

    [Fact]
    public void Kubeconfig는_깊은_입력을_파싱_전에_거부()
    {
        Assert.Throws<FormatException>(() => Kubeconfig.Load(Repeat("[", 50_000)));
        Assert.Throws<FormatException>(() => Kubeconfig.Load("a: " + Repeat("{b: ", 5000)));
    }

    // GHSA-r5w3-c3gf-w53h: 16.3.0 은 자기 참조 별칭을 매핑 키로 쓰면 GetHashCode 무한 재귀로 프로세스가 죽었다.
    // 이 입력들은 이제 YamlGuard 가 컬렉션·별칭 키로 먼저 거부한다. 가드를 거치지 않고 YamlDotNet(18.1.2)에 직접 넘겨도 프로세스가 죽지 않는지는 따로 확인한다
    [Theory]
    [InlineData("&a [*a]: x")]
    [InlineData("&a {*a : 1}: x")]
    [InlineData("&a [*a, *a]: &b [*b]")]
    public void 자기_참조_별칭_키는_가드가_거부하고_YamlDotNet_도_죽지_않는다(string yaml)
    {
        Assert.Throws<FormatException>(() => YamlGuard.Check(yaml));
        // 예외가 나거나 읽히거나 둘 다 괜찮다 — StackOverflow 로 테스트 프로세스가 죽지만 않으면 된다
        _ = Record.Exception(() => new YamlDotNet.RepresentationModel.YamlStream().Load(new System.IO.StringReader(yaml)));
    }

    // 18.1.2 자체 깊이 제한(InvalidOperationException)은 YamlException 이 아니라 호출부 catch 에 안 걸린다 → YamlGuard 가 먼저 막아야 한다
    [Fact]
    public void YamlGuard_상한은_YamlDotNet_자체_제한보다_먼저_걸린다()
    {
        var yaml = "a: " + Repeat("[", YamlGuard.MaxDepth) + Repeat("]", YamlGuard.MaxDepth);
        YamlGuard.Check(yaml);
        new YamlDotNet.RepresentationModel.YamlStream().Load(new System.IO.StringReader(yaml));
    }
}
