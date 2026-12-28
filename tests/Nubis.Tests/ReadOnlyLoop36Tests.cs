using System.Linq;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프19 ro19: docker 템플릿의 printf 너비가 나눈 이름의 조각마다(d-01), 목록 · 맵의 칸마다(d-02 · j-03) 붙어 출력이 크게 늘던 것</summary>
public class ReadOnlyLoop36Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    [Theory]
    [InlineData("docker ps -a --format '{{range split .Names \"a\"}}{{printf \"%999[1]s%999[1]s\" .}}{{end}}'")]
    [InlineData("docker ps -a --format '{{range split .Names \"a\"}}{{.}}{{end}}'")]                                      // 조각 수 = 이름 길이
    [InlineData("docker ps -a --format '{{range split .Names \"-\"}}{{.}}{{end}}'")]
    [InlineData("docker ps -a --format '{{range split .Names \",\"}}{{printf \"%30s\" .}}{{end}}'")]
    [InlineData("docker ps -a --no-trunc --format '{{range split .Mounts \",\"}}{{printf \"%999s\" .}}{{end}}'")]
    [InlineData("docker ps -a --format '{{range split .Networks \", \"}}{{printf \"%.9d\" 1}}{{end}}'")]                  // 정밀도도 너비처럼 채운다
    [InlineData("docker ps -a --format '{{range $i, $m := split .Mounts \",\"}}{{$m | printf \"%-99s\"}}{{end}}'")]
    [InlineData("docker ps -a --format '{{range split .Mounts \",\"}}{{if .}}{{printf \"%99s\" .}}{{end}}{{end}}'")]      // 안쪽 블록
    [InlineData("docker ps -a --format '{{range split .Mounts \",\"}}{{with .}}x{{end}}{{printf `%99s` .}}{{end}}'")]     // 안쪽 블록을 닫은 뒤
    [InlineData("docker ps -a --format '{{range split .Mounts \",\"}}{{.}}{{else}}{{printf \"%99s\" 1}}{{end}}'")]
    public void 나눈_이름을_도는_range_의_너비와_쉼표가_아닌_구분자는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker network inspect -f '{{printf \"%999s\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%999[1]s%999[1]s\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{.Containers | printf \"%999v\"}}' web")]
    [InlineData("docker network inspect -f '{{range .Containers}}{{printf \"%999v\" .}}{{end}}' web")]
    [InlineData("docker network inspect -f '{{with .Labels}}{{printf \"%999v\" .}}{{end}}' web")]
    [InlineData("docker info --format '{{printf \"%999s\" .Plugins.Volume}}'")]
    [InlineData("docker network inspect -f '{{printf \"%99[1]s%99[1]s%99[1]s\" .Labels}}' web")]                          // 하나씩은 작아도 합이 크다
    [InlineData("docker network inspect -f '{{printf \"%[1]99s%[1]99s%[1]99s\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%99s\" .Labels}}{{printf \"%99s\" .Labels}}{{printf \"%99s\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%-201v\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%+ #201v\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%.201d\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%150.99d\" .Labels}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%201s\" .Labels}}' web")]
    public void 너비의_합이_큰_템플릿은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    /// <summary>인자 번호를 끼워 숫자를 길게 이어도 예외 없이 승인 창</summary>
    [Fact]
    public void 인자_번호로_끊은_긴_숫자는_예외_없이_승인_창() =>
        Assert.False(Sh("docker ps --format '{{printf \"%" + string.Concat(Enumerable.Repeat("999[1]", 12)) + "s\" .Names}}'"));

    /// <summary>안쪽 칸마다 바깥 값 전체가 나온다 — 칸이 많은 맵 하나로 칸 수의 제곱</summary>
    [Theory]
    [InlineData("docker network inspect -f '{{range $c := .Containers}}{{range .Labels}}{{$c}}{{end}}{{end}}'")]
    [InlineData("docker network inspect -f '{{range $c := .Containers}}{{range .Labels}}{{json $c.Labels}}{{end}}{{end}}'")]
    [InlineData("docker network inspect -f '{{range $c := .Containers}}{{range $k, $v := .Labels}}{{if $k}}{{$c.Labels}}{{end}}{{end}}{{end}}'")]
    [InlineData("docker network inspect -f '{{range $i, $c := .Containers}}{{range $k, $v := $c.Labels}}{{$v}}{{end}}{{range .Mounts}}{{$c}}{{end}}{{end}}'")]
    public void 안쪽_range_에서_바깥_range_의_변수를_쓰면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker network inspect -f '{{range $c := .Containers}}{{$c.Names}} {{range $k, $v := $c.Labels}}{{$k}}={{$v}} {{end}}{{$c.ID}}{{end}}'")]
    [InlineData("docker network inspect -f '{{range $v := .Containers}}{{range $k, $v := .Labels}}{{$v}}{{end}}{{$v.Name}}{{end}}' web")]   // 같은 이름은 안쪽 것
    [InlineData("docker ps --format '{{range $i, $n := split .Names \",\"}}{{$i}}={{$n}} {{end}}'")]
    public void 자기_range_의_변수는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps --format '{{.Names}}'")]
    [InlineData("docker ps --format 'table {{.Names}}\t{{.Status}}\t{{.Ports}}'")]
    [InlineData("docker ps --format '{{json .Names}}'")]
    [InlineData("docker network inspect -f '{{json .Labels}}' web")]
    [InlineData("docker ps --format '{{range split .Names \",\"}}{{.}} {{end}}'")]
    [InlineData("docker ps --format '{{range split .Ports \", \"}}{{println .}}{{end}}'")]
    [InlineData("docker ps --format '{{range split .Mounts \",\"}}{{printf \"%s;\" .}}{{end}}'")]                         // 너비 없는 printf
    [InlineData("docker ps --format '{{range split .Networks \",\"}}{{.}} {{end}}{{printf \"%-30s\" .Names}}'")]          // range 를 닫은 뒤
    [InlineData("docker ps --format '{{printf \"%-40s %-60s %-30s %-20s\" .Names .Image .Status .State}}'")]              // 흔한 표
    [InlineData("docker network inspect -f '{{range .Containers}}{{printf \"%-30s %s\" .Name .IPv4Address}}{{end}}' web")]
    [InlineData("docker network inspect -f '{{printf \"%[1]200s\" .Name}}' web")]                                         // 딱 상한, 인자 번호는 세지 않는다
    public void 흔한_템플릿은_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
