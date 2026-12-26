using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8 (2차) — 별칭 폭증 키(YamlGuard) · ID 가 빈 인스턴스는 부분 실패 (가짜 값만 사용)</summary>
public class Audit8Cloud2Tests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // 각 단계가 앞 단계를 10번 겹친 시퀀스 — 마지막 단계를 키로 쓰면 YamlStream.Load 가 키 해시를 전부 펼친다 (10^levels)
    private static string AliasBomb(int levels, string keyForm)
    {
        var sb = new StringBuilder("l0: &l0 [a, b]\n");
        for (int i = 1; i <= levels; i++)
            sb.Append($"l{i}: &l{i} [").Append(string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 10))).Append("]\n");
        sb.Append(string.Format(keyForm, "l" + levels)).Append('\n');
        return sb.ToString();
    }

    [Theory]
    [InlineData("? *{0} : v")]                      // 블록 복합 키
    [InlineData("? [*{0}, x]\n: v")]
    [InlineData("*{0} : v")]                        // 별칭을 키로 (앵커된 컬렉션)
    [InlineData("*{0}: v")]
    [InlineData("[*{0}, *{0}]: v")]                 // 흐름 컬렉션을 암시적 키로
    [InlineData("{{k: *{0}}}: v")]
    public void 별칭_폭증_키는_가드가_즉시_거부(string keyForm)
    {
        var yaml = AliasBomb(8, keyForm);
        var sw = Stopwatch.StartNew();
        Assert.Throws<FormatException>(() => YamlGuard.Check(yaml));
        Assert.True(sw.ElapsedMilliseconds < 10000, $"가드가 느리다: {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void 별칭_폭증_입력은_Kubeconfig_Load_가_시간_안에_거부()
    {
        var yaml = AliasBomb(8, "? *l8 : v");
        var sw = Stopwatch.StartNew();
        Assert.Throws<FormatException>(() => Kubeconfig.Load(yaml));
        Assert.True(sw.ElapsedMilliseconds < 10000, $"{sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void 흐름_안_복합_키도_거부()
    {
        // 파서 이벤트 검사는 `?` 표기가 아니라 키 자리의 노드 종류를 본다 — 스칼라 키는 `? x` 로 써도 무해하므로 통과, 컬렉션·별칭 키는 거부
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: {? [x] : 1}"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("- ? {x: 1}"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("?\n  [x]\n: 1"));
        YamlGuard.Check("a: {? x : 1}");
        YamlGuard.Check("?\n  x\n: 1");
    }

    [Fact]
    public void 별칭_사용_수_상한_초과는_거부_상한_이하는_통과()
    {
        string Doc(int n) => "base: &b {x: 1}\n" + string.Concat(Enumerable.Range(0, n).Select(i => $"h{i}:\n  <<: *b\n"));
        YamlGuard.Check(Doc(YamlGuard.MaxAliases));
        Assert.Throws<FormatException>(() => YamlGuard.Check(Doc(YamlGuard.MaxAliases + 1)));
    }

    [Fact]
    public void 정상_앵커_별칭_병합_키_따옴표_안의_기호는_통과()
    {
        YamlGuard.Check("""
            all:
              vars: &common
                ansible_user: admin
                note: "what? *x : [y]: z"
                other: 'a: *b ? c'
              children:
                web:
                  hosts:
                    web[01:03].example.com:
                      <<: *common
                    db1: {ansible_host: 10.0.0.5, tags: [a, b], <<: *common}
                  vars: *common
            # ? comment *x : y
            list: [*common, {k: *common}]
            text: |
              ? literal *x : y
              [a]: b
            question: what? really
            star: a*b
            """);
    }

    [Fact]
    public void Azure_vmId_빈_VM은_Errors_로_부분_실패()
    {
        var vms = new[]
        {
            J("""{"id":"/s/vm-ok","name":"ok","location":"koreacentral","properties":{"vmId":"id-1"}}"""),
            J("""{"id":"/s/vm-bad","name":"bad","location":"koreacentral","properties":{}}"""),
        };
        var none = Array.Empty<JsonElement>();
        var errors = new List<string>();
        var list = AzureProvider.BuildInstances(vms, none, none, none, errors);
        Assert.Contains(list, i => i.InstanceId == "id-1");
        var e = Assert.Single(errors);
        Assert.Contains("bad", e);
        Assert.True(new CloudFetchResult(list, errors).IsPartial);
    }

    [Fact]
    public void Gcp_id_빈_인스턴스는_Errors_로_부분_실패()
    {
        var scope = J("""{"instances":[{"id":"1","name":"ok","status":"RUNNING","zone":"z/a"},{"name":"bad","status":"RUNNING","zone":"z/a"},{"id":"","name":"bad2"}]}""");
        var result = new List<CloudInstance>();
        var errors = new List<string>();
        GcpProvider.AddInstances(scope, result, errors);
        Assert.Contains(result, i => i.InstanceId == "1");
        Assert.Equal(2, errors.Count);
        Assert.True(new CloudFetchResult(result, errors).IsPartial);
    }
}
