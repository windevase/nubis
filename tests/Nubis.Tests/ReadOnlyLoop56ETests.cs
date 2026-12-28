using Xunit;

namespace Nubis.Tests;

/// <summary>루프29 roE29: 컨테이너 도구 목록의 --format 칸 · /etc/ssl 아래 내용 읽기 · 터미널의 which · 인그레스 describe · ps 정렬 값 (d-01~d-03, e-01, e-03, j-02, j-03, i-01)</summary>
public class ReadOnlyLoop56ETests
{
    private static readonly string[] Hosts = { "10.0.0.5" };
    private static bool Sh(string c, bool linux = true) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, Hosts, linux);
    private static bool Terminal(string c) => McpHelpers.IsReadOnlyInSession(c, CommandShell.Sh, "ubuntu", true, null, "unix-sh", Hosts);
    private static bool RunCommand(string c) =>
        McpHelpers.IsReadOnlyOnAll(c, new[] { new HostEntry { Address = "10.0.0.5", OsDistro = "ubuntu", SshBannerOs = "unix-sh" } }, System.Array.Empty<HostEntry>(), false, Hosts);

    // ---------------------------------------------------------------- d-01 · j-02 컨테이너 도구의 --format

    /// <summary>podman 의 볼륨 목록은 inspect 와 같은 자료라 드라이버 옵션(CIFS 계정 · 비밀번호)까지 나온다</summary>
    [Theory]
    [InlineData("podman volume ls --format json")]
    [InlineData("podman volume ls --format=json")]
    [InlineData("podman volume ls --format raw")]
    [InlineData("sudo podman volume ls --format json")]
    [InlineData("podman volume ls --format '{{json .}}'")]
    [InlineData("podman volume ls --format '{{.}}'")]
    [InlineData("podman volume ls --format '{{.Options}}'")]
    [InlineData("podman volume ls --format '{{json .Options}}'")]
    [InlineData("sudo podman volume ls --format '{{.Name}} {{.Options}}'")]
    [InlineData("podman volume ls --format 'table {{.Name}} {{.Options}}'")]
    [InlineData("podman volume ls --format '{{range .}}{{.Options}}{{end}}'")]
    [InlineData("podman volume ls --format '{{range $k, $v := .Options}}{{$v}}{{end}}'")]
    [InlineData("podman volume ls --format '{{index .Options \"o\"}}'")]
    [InlineData("podman volume ls --format '{{.Status}}'")]
    [InlineData("podman volume ls --format '{{.InspectVolumeData}}'")]
    [InlineData("podman volume ls --format '{{.VolumeConfigResponse}}'")]
    [InlineData("podman volume ls --format '{{.Name}}' --format json")]
    [InlineData("docker volume ls --format '{{.Labels}}'")]
    [InlineData("docker volume ls --format '{{.Label \"x\"}}'")]
    [InlineData("docker --context prod volume ls --format json")]
    public void 볼륨_목록의_옵션과_라벨은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker network ls --format json")]
    [InlineData("docker network ls --format '{{.Labels}}'")]
    [InlineData("podman network ls --format '{{.Options}}'")]
    [InlineData("podman network ls --format '{{.IPAMOptions}}'")]
    [InlineData("docker images --format json")]
    [InlineData("docker images --format '{{json .}}'")]
    [InlineData("podman images --format '{{.Labels}}'")]
    [InlineData("podman images --format '{{.ImageSummary}}'")]
    [InlineData("podman image ls --format json")]
    [InlineData("docker stats --no-stream --format json")]
    [InlineData("docker stats --no-stream --format '{{json .}}'")]
    [InlineData("podman stats --no-stream --format '{{.ContainerStats}}'")]
    [InlineData("docker system df --format json")]
    [InlineData("docker system df --format '{{json .}}'")]
    [InlineData("docker compose ls --format json")]
    [InlineData("docker compose images --format json")]
    [InlineData("docker ps --format '{{.Command}}'")]
    [InlineData("docker ps --no-trunc --format '{{.Names}} {{.Command}}'")]
    [InlineData("docker ps --format '{{.Env}}'")]
    [InlineData("docker ps --format '{{.Config}}'")]
    [InlineData("docker top web --format json")]
    [InlineData("docker port web --format json")]
    // 칸을 확인하지 않은 조회는 형식이 없어도 승인 창
    [InlineData("docker history web")]
    [InlineData("docker context ls")]
    [InlineData("docker context ls --format json")]
    [InlineData("docker secret ls --format '{{.Labels}}'")]
    [InlineData("docker config ls --format '{{.Labels}}'")]
    [InlineData("docker node ls --format json")]
    [InlineData("docker service ls --format json")]
    [InlineData("docker stack ls --format json")]
    [InlineData("docker plugin ls --format json")]
    public void 다른_목록의_모르는_칸과_json_은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("docker volume ls")]
    [InlineData("docker volume ls -q")]
    [InlineData("podman volume ls")]
    [InlineData("sudo podman volume ls")]
    [InlineData("podman volume ls --format table")]
    [InlineData("podman volume ls --format '{{.Name}}'")]
    [InlineData("docker volume ls --format '{{.Name}} {{.Driver}} {{.Mountpoint}}'")]
    [InlineData("podman volume ls --format '{{range .}}{{.Name}}{{end}}'")]
    [InlineData("docker volume ls --filter dangling=true --format '{{json .Name}}'")]
    [InlineData("docker network ls")]
    [InlineData("docker network ls --format 'table {{.ID}}\\t{{.Name}}\\t{{.Driver}}\\t{{.Scope}}'")]
    [InlineData("docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}}{{end}}' bridge")]
    [InlineData("docker images")]
    [InlineData("docker images -a")]
    [InlineData("docker images --format '{{.Repository}}:{{.Tag}} {{.Size}} {{.CreatedSince}}'")]
    [InlineData("docker image ls --format 'table {{.ID}}\\t{{.Digest}}'")]
    [InlineData("docker stats --no-stream")]
    [InlineData("docker stats --no-stream --format 'table {{.Name}}\\t{{.CPUPerc}}\\t{{.MemUsage}}\\t{{.NetIO}}\\t{{.BlockIO}}\\t{{.PIDs}}'")]
    [InlineData("docker system df")]
    [InlineData("docker system df --format 'table {{.Type}}\\t{{.TotalCount}}\\t{{.Active}}\\t{{.Size}}\\t{{.Reclaimable}}'")]
    [InlineData("docker compose ls")]
    [InlineData("docker compose images")]
    [InlineData("docker version --format '{{.Server.Version}}'")]
    [InlineData("docker info -f '{{.LoggingDriver}}'")]
    [InlineData("docker ps -a --format '{{.Names}} {{.Image}} {{.Status}}'")]
    [InlineData("docker logs --tail 50 web")]
    [InlineData("docker port web")]
    [InlineData("docker top web")]
    public void 아는_칸과_기본_표는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-01 · j-03 /etc/ssl

    /// <summary>RHEL 의 /etc/ssl/certs 는 /etc/pki/tls/certs 의 링크고, 개인키와 인증서를 한 .pem 에 넣는 설치가 흔하다</summary>
    [Theory]
    [InlineData("sudo cat /etc/ssl/certs/vsftpd.pem")]
    [InlineData("cat /etc/ssl/certs/haproxy.pem")]
    [InlineData("grep -v x /etc/ssl/certs/stunnel.pem")]
    [InlineData("head -5 /etc/ssl/certs/server.crt")]
    [InlineData("cat /etc/ssl/certs/pass.txt")]
    [InlineData("cat /etc/ssl/certs/*")]
    [InlineData("cd /etc/ssl/certs && cat vsftpd.pem")]
    [InlineData("cat /etc/ssl/certs/ca-certificates.crt")]
    [InlineData("cat /etc/pki/tls/certs/vsftpd.pem")]
    [InlineData("cat /etc/pki/tls/certs/ca-bundle.crt")]
    [InlineData("cat /etc/ssl/openssl.cnf")]
    [InlineData("cat /usr/share/ca-certificates/mozilla/x.crt")]
    [InlineData("file -f /etc/ssl/certs/x.pem")]
    public void 인증서_폴더의_내용_읽기는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("/etc/ssl/certs/vsftpd.pem")]
    [InlineData("/etc/ssl/certs/ca-certificates.crt")]
    public void sftp_read_도_같은_규칙(string path) => Assert.False(ReadOnlyCommands.ReadAllowedLinux(path, null), path);

    [Theory]
    [InlineData("ls -la /etc/ssl/certs")]
    [InlineData("ls -l /etc/ssl/certs/vsftpd.pem")]
    [InlineData("stat /etc/ssl/certs/vsftpd.pem")]
    [InlineData("readlink -f /etc/ssl/certs")]
    [InlineData("ls /etc/pki/tls/certs")]
    [InlineData("find /etc/ssl/certs -name '*.pem'")]
    [InlineData("sha256sum /etc/ssl/certs/ca-certificates.crt")]
    [InlineData("cat /usr/share/doc/bash/copyright")]
    public void 인증서_폴더의_이름만_보는_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- d-02 · d-03 which · command -v

    /// <summary>레드햇 계열의 대화형 셸에서 which 는 별칭의 정의와 함수의 본문을 보여 주는 함수다 (/etc/profile.d/which2.sh)</summary>
    [Theory]
    [InlineData("which docker")]
    [InlineData("which -a mysql")]
    [InlineData("command -v docker")]
    [InlineData("type docker")]
    [InlineData("df -h; which docker")]
    [InlineData("sudo which docker")]
    public void 터미널에서는_which_와_command_v_가_승인_창(string cmd) => Assert.False(Terminal(cmd), cmd);

    [Theory]
    [InlineData("whereis docker")]
    [InlineData("ls -l /usr/bin/docker")]
    [InlineData("ps -ef")]
    public void 터미널의_다른_조회는_자동(string cmd) => Assert.True(Terminal(cmd), cmd);

    [Theory]
    [InlineData("which docker")]
    [InlineData("which -a mysql")]
    [InlineData("command -v docker")]
    [InlineData("command -v docker >/dev/null 2>&1 && docker ps")]
    public void run_command_에서는_which_와_command_v_가_자동(string cmd) => Assert.True(RunCommand(cmd), cmd);

    /// <summary>type 과 command -V 는 함수의 본문까지 낸다 (~/.bashrc 는 대화형이 아니어도 읽힐 수 있다)</summary>
    [Theory]
    [InlineData("type docker")]
    [InlineData("command -V docker")]
    [InlineData("command docker ps")]
    [InlineData("command -v")]
    [InlineData("command -v -V")]
    [InlineData("command -pv docker")]
    [InlineData("command -v docker rm")]
    public void run_command_에서도_본문을_내거나_실행하는_꼴은_승인_창(string cmd) => Assert.False(RunCommand(cmd), cmd);

    // ---------------------------------------------------------------- d-03 · i-01 ps

    [Theory]
    [InlineData("ps aux --sort -%mem")]
    [InlineData("ps aux --sort -%cpu")]
    [InlineData("ps aux --sort -rss")]
    [InlineData("ps aux --sort -rss | head -10")]
    [InlineData("ps -eo pid,rss,cmd --sort -rss")]
    [InlineData("ps -eo pid,%mem,cmd --sort -%mem,pid")]
    [InlineData("ps -eo pid,oom_score,cmd")]
    [InlineData("ps -eo pid,unit,cmd")]
    [InlineData("ps -eo pid,oom_score,cmd --sort=-oom_score")]
    [InlineData("ps -C NetworkManager -o pid,cmd")]
    public void ps_떼어_쓴_내림차순과_더한_칸은_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>다시 읽힐 때 값이 옵션이 되면 그 안의 e 가 환경 변수 표시다. % 로 시작하면 BSD 해석이 오류로 끝난다</summary>
    [Theory]
    [InlineData("ps --sort -etime")]
    [InlineData("ps --sort -time")]
    [InlineData("ps aux --sort -pmem")]
    [InlineData("ps --sort -rss,-etime")]
    [InlineData("ps -N --sort -rss 1234")]
    [InlineData("ps --sort -rss -N")]
    [InlineData("ps -N --sort -%mem 1234")]
    [InlineData("ps --sort -")]
    [InlineData("ps --sort --rss")]
    [InlineData("ps --sort -bogus")]
    [InlineData("ps --format -rss")]
    [InlineData("ps -o -rss")]
    [InlineData("ps -eo pid,environ")]
    [InlineData("ps -eo pid,exe")]
    public void ps_떼어_쓴_값에_e_가_있으면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    /// <summary>procps 3.3.10 의 BSD 식 N 은 다음 낱말을 삼킨다: 그 판이 모르는 칸(cputimes)이 삼켜지면 두 번째 해석이 성공해 환경 변수가 나온다</summary>
    [Theory]
    [InlineData("ps -C N -ocputimes -e")]
    [InlineData("ps -C eN -ocputimes")]
    [InlineData("ps -CN --sort=oom_score -e")]
    public void ps_C_의_이름이_N_으로_끝나면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ---------------------------------------------------------------- e-03 kubectl describe

    /// <summary>describe 는 주석(nginx snippet 의 Authorization 헤더)과 PV 의 드라이버 옵션을 가리지 않는다</summary>
    [Theory]
    [InlineData("kubectl describe ing -A")]
    [InlineData("kubectl describe ingress web")]
    [InlineData("kubectl describe ingresses")]
    [InlineData("kubectl describe ing/web")]
    [InlineData("kubectl describe svc,ing")]
    [InlineData("kubectl describe INGRESS web")]
    [InlineData("kubectl describe ingress.networking.k8s.io web")]
    [InlineData("kubectl describe ingressclass nginx")]
    [InlineData("kubectl describe pv")]
    [InlineData("kubectl describe persistentvolume x")]
    [InlineData("kubectl describe configmap app")]
    [InlineData("kubectl describe secret app")]
    // 이름만 같은 다른 그룹의 리소스 (Knative 의 Service 는 환경 변수를 품는다)
    [InlineData("kubectl describe services.serving.knative.dev web")]
    public void kubectl_describe_주석과_옵션이_나오는_종류는_승인_창(string cmd)
    {
        Assert.False(Sh(cmd), cmd);
        Assert.False(KubectlArgs.IsReadOnly(cmd.Split(' ')[1..]), cmd);
    }

    [Theory]
    [InlineData("kubectl describe node n1")]
    [InlineData("kubectl describe svc web")]
    [InlineData("kubectl describe svc.v1 web")]
    [InlineData("kubectl describe netpol.networking.k8s.io web")]
    [InlineData("kubectl describe hpa.v2.autoscaling web")]
    [InlineData("kubectl describe pvc data")]
    [InlineData("kubectl describe ns default")]
    [InlineData("kubectl get ing -A")]
    [InlineData("kubectl get pv")]
    [InlineData("kubectl get ingress web -o wide")]
    public void kubectl_값이_없는_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
