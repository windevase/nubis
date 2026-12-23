using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit8OciGuardTests
{
    // ---------- OCI: 권한 없는 컴파트먼트 · 리전 조회 실패는 부분 결과(IsPartial) ----------

    [Fact]
    public async Task 일부_컴파트먼트_조회가_권한_오류면_부분_결과다()
    {
        var scopes = new[] { ("ap-seoul-1", "root"), ("ap-seoul-1", "dev"), ("us-ashburn-1", "dev") };
        var (items, errors) = await CloudProviders.ParallelCollect(scopes, 8,
            s => s.Item2 == "dev" && s.Item1 == "ap-seoul-1"
                ? throw new OciApiException(404, "NotAuthorizedOrNotFound", "Authorization failed or requested resource not found")
                : Task.FromResult<IEnumerable<string>>(new[] { s.Item1 + "/" + s.Item2 }),
            s => $"{s.Item1} · {s.Item2}");

        Assert.Equal(2, items.Count);
        var err = Assert.Single(errors);
        Assert.StartsWith("ap-seoul-1 · dev: ", err);

        // 결과에 오류가 하나라도 있으면 IsPartial → CloudSync 가 아무것도 지우지 않는다
        Assert.True(new CloudFetchResult(items.Select(MakeInstance).ToList(), errors).IsPartial);
    }

    [Fact]
    public async Task 일부_리전_조회가_실패해도_부분_결과다()
    {
        var scopes = new[] { "ap-seoul-1", "us-ashburn-1" };
        var (items, errors) = await CloudProviders.ParallelCollect(scopes, 8,
            r => r == "us-ashburn-1"
                ? throw new OciApiException(403, "NotAuthenticated", "forbidden")
                : Task.FromResult<IEnumerable<string>>(new[] { r }),
            r => r);
        Assert.Single(items);
        Assert.Single(errors);
        Assert.True(new CloudFetchResult(new List<CloudInstance>(), errors).IsPartial);
    }

    [Fact]
    public async Task 모두_성공하면_부분_결과가_아니다()
    {
        var (items, errors) = await CloudProviders.ParallelCollect(new[] { "a", "b" }, 2,
            x => Task.FromResult<IEnumerable<string>>(new[] { x }), x => x);
        Assert.Equal(2, items.Count);
        Assert.Empty(errors);
        Assert.False(new CloudFetchResult(new List<CloudInstance>(), errors).IsPartial);
    }

    private static CloudInstance MakeInstance(string id) =>
        new(id, id, "", "", "", "", "", false, "");

    // ---------- ClaudeGuard: 감사 로그 보호 ----------

    [Theory]
    [InlineData(@"C:\Users\a\AppData\Roaming\Nubis", null)]
    [InlineData(@"C:\Users\a\AppData\Roaming\Nubis\users\github_1", @"C:\Users\a\AppData\Roaming\Nubis")]
    public void 감사_로그는_회전_파일까지_쓰기_도구와_셸로_고치지_못한다(string dataDir, string? rootDir)
    {
        var rules = ClaudeGuard.DenyRules(dataDir, rootDir);
        var data = ClaudeGuard.ToRulePath(dataDir)!;
        // Edit 규칙의 끝 * 가 claude_audit.log.1 (회전 파일)도 덮는다
        Assert.Contains($"Edit({data}/claude_audit.log*)", rules);
        if (rootDir != null)
        {
            var root = ClaudeGuard.ToRulePath(rootDir)!;
            Assert.Contains($"Edit({root}/claude_audit.log*)", rules);
            Assert.Contains($"Edit({root}/users/**/claude_audit.log*)", rules);
        }
        Assert.Contains("Bash(*claude_audit*)", rules);
        Assert.Contains("PowerShell(*claude_audit*)", rules);
        // 읽기는 허용
        Assert.DoesNotContain(rules, r => r.StartsWith("Read(") && r.Contains("claude_audit"));
    }
}
