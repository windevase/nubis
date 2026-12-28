using Xunit;

namespace Nubis.Tests;

/// <summary>루프30 shF30: kubectl get 종류 허용 목록 · 저장소 접속 오류의 주소 · /var/log 로그 이름 · 컨테이너 --format 칸 · 경로로 부른 which (e-01, e-02, j-03, d-01, d-02)</summary>
public class ShLoop58Tests
{
    private static bool Sh(string c, bool linux = true, bool terminal = false) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, null, linux, terminal);

    // ---------------------------------------------------------------- e-01 kubectl get

    [Theory]
    [InlineData("get oauthclients")]
    [InlineData("get oauthclient console")]
    [InlineData("get OAuthClients")]
    [InlineData("get oauthclients.oauth.openshift.io")]
    [InlineData("get oauthclient/console")]
    [InlineData("get pods,oauthclients -A")]
    [InlineData("get pod/web oauthclient/console")]
    [InlineData("get -n default oauthclients")]
    [InlineData("get settings.harvesterhci.io")]
    [InlineData("get settings -A")]
    [InlineData("get gitrepositories -A")]
    [InlineData("get services.serving.knative.dev")]
    [InlineData("get deployments.example.com")]
    [InlineData("get pods.v1.example.com")]
    [InlineData("get oauthclients -o wide")]
    [InlineData("get -A")]
    public void 표에_비밀이_나올_수_있는_종류는_승인_창(string args)
    {
        Assert.False(Sh("kubectl " + args), args);
        Assert.False(KubectlArgs.IsReadOnly(KubectlArgs.Split(args)), args);
    }

    [Theory]
    [InlineData("get all -A")]
    [InlineData("get po,svc,deploy -n web -o wide")]
    [InlineData("get pods web-1 web-2")]
    [InlineData("get pod/web-1 svc/web")]
    [InlineData("-n web get Pods -l app=web")]
    [InlineData("get pods -L app --sort-by .metadata.name")]
    [InlineData("get pods -Ao wide")]
    [InlineData("get deployments.apps")]
    [InlineData("get deploy.v1.apps web")]
    [InlineData("get ing.networking.k8s.io -A")]
    [InlineData("get pods.metrics.k8s.io")]
    [InlineData("get clusterrolebindings")]
    [InlineData("get crd")]
    [InlineData("get nodes")]
    [InlineData("get ev --field-selector type=Warning")]
    [InlineData("get cm -n web")]
    [InlineData("get pv,pvc,sc")]
    [InlineData("describe node web-1")]
    [InlineData("describe svc -n web web")]
    public void 내장_종류의_조회는_자동(string args)
    {
        Assert.True(Sh("kubectl " + args), args);
        Assert.True(KubectlArgs.IsReadOnly(KubectlArgs.Split(args)), args);
    }

    // ---------------------------------------------------------------- e-02 yum · dnf

    [Theory]
    [InlineData("dnf check-update")]
    [InlineData("sudo dnf -q check-update --refresh")]
    [InlineData("yum check-update")]
    [InlineData("dnf list")]
    [InlineData("dnf list available")]
    [InlineData("dnf list --showduplicates nginx")]
    [InlineData("dnf list installed --updates")]
    [InlineData("dnf info nginx")]
    [InlineData("dnf info nginx installed")]
    [InlineData("dnf search nginx")]
    [InlineData("dnf provides /usr/bin/ls")]
    [InlineData("yum repolist")]
    [InlineData("yum repolist all")]
    [InlineData("dnf -C list --refresh")]
    public void 저장소에_접속하는_조회는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("dnf -C check-update")]
    [InlineData("dnf check-update --cacheonly")]
    [InlineData("yum -C list")]
    [InlineData("yum -C repolist")]
    [InlineData("dnf -q -C info nginx")]
    [InlineData("dnf list installed")]
    [InlineData("yum list installed nginx")]
    [InlineData("dnf list --installed")]
    [InlineData("dnf info installed nginx")]
    [InlineData("dnf repolist --enabled")]
    [InlineData("dnf history")]
    public void 저장소에_접속하지_않는_조회는_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    // ---------------------------------------------------------------- j-03 /var/log 이름

    [Theory]
    [InlineData("app/env")]
    [InlineData("app/shadow")]
    [InlineData("app/token.jwt")]
    [InlineData("app/kube.config")]
    [InlineData("app/vault.json")]
    [InlineData("app/authorized_keys")]
    [InlineData("app/x.ovpn")]
    [InlineData("app/settings.py")]
    [InlineData("app/config.php")]
    [InlineData("app/config.inc.php")]
    [InlineData("app/appsettings.json")]
    [InlineData("app/service-account.json")]
    [InlineData("app/gcp-key.json")]
    [InlineData("app/config")]
    [InlineData("app/config.js")]
    [InlineData("app/backup.sql.zst")]
    [InlineData("app/users.json")]
    [InlineData("app/history")]
    [InlineData("app/mysql_history")]
    [InlineData("app/wallet.dat")]
    [InlineData("app/env.1.gz")]
    [InlineData("app/catalog")]
    [InlineData("app/env*")]
    [InlineData("app/vault.*")]
    [InlineData("app/appsettings.jso[n]")]
    [InlineData("app/gcp-key.*")]
    [InlineData("app/wallet.da?")]
    [InlineData("journal/x/system.journal")]
    public void 로그_모양이_아닌_이름은_승인_창(string name)
    {
        Assert.False(Sh("cat /var/log/" + name), name);
        Assert.False(Sh("cd /var/log && head -n 5 " + name), name);
        Assert.False(ReadOnlyCommands.ReadAllowedLinux("/var/log/" + name, null), name);
    }

    [Theory]
    [InlineData("syslog")]
    [InlineData("syslog.1")]
    [InlineData("syslog.2.gz")]
    [InlineData("messages")]
    [InlineData("messages-20261220")]
    [InlineData("messages-20261220.gz")]
    [InlineData("messages.1.xz")]
    [InlineData("secure")]
    [InlineData("maillog-20261220")]
    [InlineData("mail.err.1")]
    [InlineData("cron")]
    [InlineData("boot.log-20261220")]
    [InlineData("dmesg.0")]
    [InlineData("auth.log.2.gz")]
    [InlineData("dpkg.log.old")]
    [InlineData("audit/audit.log.4")]
    [InlineData("httpd/access_log")]
    [InlineData("httpd/ssl_error_log-20261220")]
    [InlineData("apache2/other_vhosts_access.log")]
    [InlineData("nginx/access.log-20261223.gz")]
    [InlineData("tomcat/localhost_access_log.2026-12-24.txt")]
    [InlineData("tomcat/catalina.2026-12-24.log")]
    [InlineData("tomcat/catalina.out")]
    [InlineData("app/app.log.2026-12-24-10.gz")]
    [InlineData("gc.log.0.current")]
    [InlineData("samba/log.smbd")]
    [InlineData("exim4/mainlog.1")]
    [InlineData("suricata/eve.json")]
    [InlineData("vault/audit.json.1")]
    [InlineData("postgresql/postgresql-Mon.csv")]
    [InlineData("postgresql/postgresql-2026-12-24_000000.csv")]
    [InlineData("pods/web_a_1/app/0.log")]
    [InlineData("supervisor/web.err")]
    [InlineData("syslog*")]
    [InlineData("auth.log*")]
    [InlineData("nginx/access.log.*")]
    [InlineData("nginx/*.log.gz")]
    [InlineData("nginx/*")]
    [InlineData("app*")]
    [InlineData("app/*.gz")]
    public void 흔한_로그는_자동(string name) => Assert.True(Sh("cat /var/log/" + name), name);

    [Theory]
    [InlineData("grep -r error /var/log/nginx")]
    [InlineData("grep -ri error /var/log")]
    [InlineData("zcat /var/log/syslog.2.gz | head -n 5")]
    public void 로그_폴더의_검색은_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>긴 이름도 되돌아보기 없이 끝난다</summary>
    [Fact]
    public void 긴_이름의_판정() =>
        Assert.False(ReadOnlyCommands.ReadAllowedLinux("/var/log/log" + string.Concat(System.Linq.Enumerable.Repeat(".1-2_3", 2000)) + "!", null));

    // ---------------------------------------------------------------- d-01 · d-02

    [Theory]
    [InlineData("podman images --format '{{.Arch}} {{.Os}}'")]
    [InlineData("docker images --format '{{.ID}} {{.Platform}}'")]
    [InlineData("docker ps --format '{{.Names}} {{.Platform}} {{.HealthStatus}}'")]
    [InlineData("podman stats --no-stream --format '{{.CPU}} {{.PIDS}} {{.MemLimit}}'")]
    [InlineData("podman stats --no-stream --format '{{.NetInput}} {{.NetOutput}} {{.BlockInput}} {{.BlockOutput}}'")]
    public void 수치와_이름뿐인_칸은_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Fact]
    public void 경로로_부른_which_는_터미널에서도_자동()
    {
        Assert.True(Sh("/usr/bin/which docker", terminal: true));
        Assert.True(Sh("ls /tmp; /bin/which docker", terminal: true));
        Assert.False(Sh("which docker", terminal: true));
        Assert.False(Sh("/usr/bin/which docker; which docker", terminal: true));
        Assert.False(Sh("/usr/bin/which docker", linux: false, terminal: true));
    }
}
