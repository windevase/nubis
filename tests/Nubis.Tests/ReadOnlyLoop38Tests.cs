using Xunit;

namespace Nubis.Tests;

/// <summary>루프20 ro20: docker 템플릿의 너비가 바이트열의 바이트마다 붙던 것(d-01), table 의 칸 맞춤으로 출력이 입력의 제곱이 되던 것(d-02)</summary>
public class ReadOnlyLoop38Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    [Theory]
    [InlineData("docker ps -a --format '{{printf \"%200d\" .MarshalJSON}}'")]
    [InlineData("docker images --format '{{printf \"%200v\" .MarshalJSON}}'")]
    [InlineData("docker ps -a --format '{{.MarshalJSON | printf \"%99v\"}}'")]
    [InlineData("docker ps -a --format '{{with .MarshalJSON}}{{printf \"%99v\" .}}{{end}}'")]                  // 다음 {{ }} 로 넘긴 것
    [InlineData("docker ps -a --format '{{printf \"%99v\" (slice .MarshalJSON 0 9)}}'")]
    [InlineData("docker system df -v --format '{{range $c := .Containers}}{{printf \"%99v\" $c.MarshalJSON}}{{end}}'")]
    [InlineData("docker system df -v --format '{{printf \"%99v\" $.MarshalJSON}}'")]
    [InlineData("docker system df -v --format '{{printf \"%99v\" (index .Containers 0).MarshalJSON}}'")]
    [InlineData("podman network inspect -f '{{.Created.MarshalText}}' web")]
    public void 바이트열을_주는_메서드는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    /// <summary>podman 의 IP 주소(net.IP)는 바이트 16개라, 수를 찍는 변환은 주소 하나에 너비가 16번 붙는다</summary>
    [Theory]
    [InlineData("podman network inspect -f '{{printf \"%200d\" .NetworkDNSServers}}' web")]
    [InlineData("podman network inspect -f '{{printf \"%.13d\" .Subnets}}' web")]
    [InlineData("podman network inspect -f '{{printf \"%99c\" .Subnets}}' web")]
    [InlineData("podman network inspect -f '{{printf \"%99.9f\" .Subnets}}' web")]
    [InlineData("podman network inspect -f '{{printf \"%#99v\" .Subnets}}' web")]                               // Go 문법으로 찍으면 문자열이 아니라 바이트다
    [InlineData("podman network inspect -f '{{printf \"%[1]99d\" .Subnets}}' web")]
    [InlineData("podman network inspect -f '{{printf \"%7d\" .Subnets}}{{printf \"%7d\" .Subnets}}' web")]      // 합으로 본다
    public void 수를_찍는_변환의_큰_너비는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps -a --format 'table {{join (split (.Label \"x\") \"a\") `\\t\\n`}}{{.Label \"x\"}}\\t|'")]
    [InlineData("docker ps -a --no-trunc --format 'table {{range split .Mounts \",\"}}x\\t\\n{{end}}{{.Names}}\\t|'")]
    [InlineData("docker ps -a --format='table {{range split .Mounts \",\"}}x\\t\\n{{end}}{{.Names}}\\t|'")]     // 옵션에 붙여 쓴 값
    [InlineData("docker ps -a --format 'table{{range split .Mounts \",\"}}x\\t\\n{{end}}{{.Names}}\\t|'")]      // docker 는 빈칸이 없어도 table 이다
    [InlineData("docker ps -a --format 'table {{.Names}}\\t{{range split .Ports \", \"}}{{.}}{{end}}'")]
    [InlineData("podman ps -a --format 'table {{.Names}}\\t{{join .Networks \",\"}}'")]
    public void table_안의_range_와_join_은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps -a --format 'table {{.Names}}\\t{{.Labels}}\\t{{.Status}}'")]                         // 흔한 명령: 출력 상한에 맡긴다
    [InlineData("docker ps --format 'table {{.Names}}\\t{{.Image}}\\t{{.Ports}}'")]
    [InlineData("docker ps --format='table {{.Names}}\\t{{.Label \"com.docker.compose.project\"}}'")]
    [InlineData("docker ps --format 'table {{.ID}}\\t{{if .Ports}}{{.Ports}}{{else}}-{{end}}'")]
    [InlineData("docker images --format 'table {{.Repository}}\\t{{.Tag}}\\t{{.Size}}'")]
    [InlineData("docker stats --no-stream --format 'table {{.Name}}\\t{{.CPUPerc}}\\t{{.MemUsage}}'")]
    [InlineData("docker ps --filter name=table --format '{{range split .Names \",\"}}{{.}} {{end}}'")]          // 다른 인자의 table 은 상관없다
    [InlineData("docker ps --format '{{.Names}} table {{range split .Ports \", \"}}{{.}} {{end}}'")]            // 앞에 있지 않으면 글자일 뿐이다
    [InlineData("podman ps --format '{{.Names}} {{join .Networks \",\"}}'")]
    [InlineData("docker ps --format '{{json .}}'")]
    [InlineData("docker ps --format '{{printf \"%-40s %-60s\" .Names .Image}}'")]
    [InlineData("docker network inspect -f '{{range .Containers}}{{printf \"%-30v %q\" .Name .IPv4Address}}{{end}}' web")]
    [InlineData("docker info --format '{{printf \"%5d %d\" .Containers .MemTotal}}'")]                          // 작은 수의 칸
    [InlineData("docker info --format '{{printf \"%5.1f\" 1}}'")]
    public void 흔한_템플릿은_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
