using Xunit;

namespace Nubis.Tests;

/// <summary>루프18 ro18: docker 템플릿의 printf 형식 · join 구분자 · 나눈 목록 (d-01), 안전한 꼴 복구 (d-02), range 겹침 규칙의 시험 공백 (i-01)</summary>
public class ReadOnlyLoop34Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    [Theory]
    [InlineData("docker ps --format '{{printf (.Label \"x\") 1}}'")]
    [InlineData("docker network inspect -f '{{printf (index .Labels \"x\") 1}}' web")]
    [InlineData("docker ps --format '{{.Label \"x\" | printf}}'")]
    [InlineData("docker ps --format '{{1 | printf (.Label \"x\")}}'")]
    [InlineData("docker ps --format '{{printf .Names}}'")]
    [InlineData("podman ps --format '{{range .}}{{printf .Command 1}}{{end}}'")]
    public void printf_의_형식이_글자_그대로가_아니면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker ps --format '{{join (split (.Label \"x\") \"\") (.Label \"x\")}}'")]          // 라벨 길이의 제곱
    [InlineData("docker ps --format '{{.Label \"x\" | join (split (.Label \"x\") \"\")}}'")]
    [InlineData("docker network inspect -f '{{join .Peers .Name}}' web")]
    [InlineData("docker ps --format '{{printf \"%999s\" (split (.Label \"x\") \"\")}}'")]             // 너비는 칸마다 붙는다
    [InlineData("docker ps --format '{{split (.Label \"x\") \"\" | printf \"%999s\"}}'")]
    [InlineData("docker ps --format '{{printf \"%999s\" (index (split (.Label \"x\") \"\"))}}'")]     // 번호 없는 index 는 목록 전체
    [InlineData("docker ps --format '{{with split (.Label \"x\") \"\"}}{{printf \"%999s\" .}}{{end}}'")]
    public void 라벨_길이보다_빨리_커지는_나누기와_잇기는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker info --format '{{range .DriverStatus}}{{index . 0}}={{index . 1}} {{end}}'")]
    [InlineData("docker info --format '{{range $k, $v := .Runtimes}}{{$k}} {{end}}'")]
    [InlineData("docker info --format '{{range .Plugins.Volume}}{{.}} {{end}}'")]
    [InlineData("docker info --format '{{range .RegistryConfig.Mirrors}}{{.}} {{end}}'")]
    [InlineData("docker info --format '{{range .RegistryConfig.IndexConfigs}}{{.Name}} {{end}}'")]
    [InlineData("docker info --format '{{range .ClientInfo.Plugins}}{{.Name}} {{end}}'")]
    [InlineData("podman info --format '{{range $k, $v := .Registries}}{{$k}} {{end}}'")]
    [InlineData("docker network inspect --format '{{$.Name}}' bridge")]
    [InlineData("docker network inspect --format '{{range .Containers}}{{.Name}} {{end}}{{$.Name}}' bridge")]
    [InlineData("docker ps --format '{{range split .Names \",\"}}{{.}} {{end}}'")]
    [InlineData("docker ps --format '{{range $i, $n := split .Names \",\"}}{{if $i}} {{end}}{{$n}}{{end}}'")]
    [InlineData("docker ps --format '{{printf \"%s=%s\" (json .Names) (json .State)}}'")]
    public void 커질_수_없는_docker_템플릿은_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>위에서 연 꼴의 바로 옆 — 되풀이 안의 전체 자료 · 라벨 나누기 · 겹친 json · 수를 도는 range</summary>
    [Theory]
    [InlineData("docker network inspect -f '{{range .Containers}}{{$.Name}}{{end}}' web")]
    [InlineData("docker network inspect -f '{{range .Containers}}{{$.Labels}}{{end}}' web")]
    [InlineData("docker network inspect -f '{{json $}}' web")]
    [InlineData("docker ps --format '{{range split (.Label \"x\") \",\"}}{{.}}{{end}}'")]
    [InlineData("docker ps --format '{{range split .Labels \",\"}}{{.}}{{end}}'")]
    [InlineData("docker ps --format '{{range split .Names \"\"}}{{.}}{{end}}'")]
    [InlineData("docker ps --format '{{range split .Names .Image}}{{.}}{{end}}'")]
    [InlineData("docker ps --format '{{range $i, $n := split .Names \",\"}}{{range split .Names \",\"}}{{$n}}{{end}}{{end}}'")]
    [InlineData("docker network inspect -f '{{range .Containers}}{{range split .Names \",\"}}{{.}}{{end}}{{end}}' web")]
    [InlineData("docker network inspect -f '{{range split .Names \",\"}}{{range .Containers}}x{{end}}{{end}}' web")]
    [InlineData("docker ps --format '{{printf \"%s\" (json (json .Names))}}'")]
    [InlineData("docker ps --format '{{printf \"%s\" (printf \"%s\" .Names)}}'")]
    [InlineData("docker ps --format '{{json (printf \"%s\" .Names)}}'")]
    [InlineData("docker info --format '{{range .Images}}x{{end}}'")]
    [InlineData("docker info --format '{{range .NCPU}}x{{end}}'")]
    public void 복구한_꼴_옆의_커질_수_있는_템플릿은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker network inspect -f '{{range .Containers}}{{range .Labels}}{{range .Options}}x{{end}}{{end}}{{end}}' web")]
    [InlineData("docker ps --format '{{truncate .Names 99999}}'")]
    [InlineData("docker ps --format '{{slice .ID 0 10000}}'")]
    public void 세_겹_range_와_긴_숫자는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker network inspect -f '{{range .Containers}}a{{end}}{{range .Labels}}b{{end}}{{range .Options}}c{{end}}' web")]
    [InlineData("docker network inspect -f '{{range .Containers}}{{range .Labels}}a{{end}}{{range .Options}}b{{end}}{{end}}' web")]
    [InlineData("docker ps --format '{{range split .Names \",\"}}a{{end}}{{range split .Ports \",\"}}b{{end}}'")]
    [InlineData("docker ps --format '{{truncate .Names 9999}}'")]
    [InlineData("docker ps --format '{{join (split .Names \",\") \" \"}}'")]
    [InlineData("docker ps --format '{{printf \"%-30s\" (index (split .Image \":\") 0)}}'")]
    [InlineData("docker ps --format '{{with index (split .Names \",\") 0}}{{.}}{{end}}'")]
    [InlineData("docker ps --format '{{.Label \"x\" | printf \"%-20s\"}}'")]
    public void 이어_쓴_range_와_흔한_꼴은_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
