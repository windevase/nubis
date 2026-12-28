// sh(리눅스) 명령 판정 — 허용 목록·인자 검사(ShArgsOk)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ Linux sh

    private static readonly HashSet<string> ShSimple = new(StringComparer.Ordinal)
    {
        "ls", "ll", "cat", "tac", "head", "tail", "grep", "egrep", "fgrep", "zgrep", "zcat", "bzcat", "xzcat",
        "wc", "cut", "tr", "column", "nl", "rev", "fold", "diff", "cmp", "df", "du", "free", "uptime", "uname",
        "whoami", "id", "groups", "ps", "pgrep", "pidof", "pstree", "vmstat", "iostat", "mpstat", "sar", "netstat",
        "ss", "lsof", "lsblk", "blkid", "findmnt", "printenv", "which", "whereis", "type", "stat", "file", "w", "who",
        "last", "lastb", "lastlog", "nproc", "lscpu", "lsmem", "lspci", "lsusb", "lsmod", "getent", "nslookup", "dig",
        "host", "traceroute", "tracepath", "echo", "printf", "pwd", "basename", "dirname", "realpath", "readlink",
        "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "getenforce", "sestatus", "true", "false", "test", "[",
        "sleep", "cd", "history", "uniq", "arch", "tty", "locale", "ulimit", "jq", "base64",
        "chronyc", "ntpq", "ethtool", "mount", "swapon", "numfmt", "seq",
        "pidstat", "lsb_release", "sysctl", "command",
        "clear",   // 화면만 지운다 (clear; ls 처럼 조회 앞에 붙여 쓰는 경우가 많다)
    };

    private static readonly HashSet<string> ShSubcommands = new(StringComparer.Ordinal)
    {
        "systemctl", "service", "docker", "podman", "kubectl", "ip", "rpm", "dpkg", "dpkg-query", "apt", "apt-cache",
        "yum", "dnf", "pip", "pip3", "crontab", "journalctl", "dmesg", "date", "hostname", "hostnamectl", "timedatectl",
        "localectl", "loginctl", "top", "ping", "arp", "route", "ifconfig", "find", "sort", "awk", "gawk", "mawk",
    };

    /// <summary>
    /// 인자에 따옴표 밖 와일드카드(* ? [)를 써도 되는 명령. 어떤 옵션·인자가 와도 파일을 쓰거나 다른 명령을 실행하지 않는 것만
    /// (ls·cat·grep·head·tail·wc·diff·du·stat·해시 등). find(-delete)·sort(-o)·date(-s)·uniq(두 번째 인자=출력 파일)·
    /// 하위 명령 도구(systemctl 등)·특수 검사가 있는 명령은 빠져 있다.
    /// </summary>
    private static readonly HashSet<string> ShGlobOk = new(StringComparer.Ordinal)
    {
        "ls", "ll", "cat", "tac", "head", "tail", "grep", "egrep", "fgrep", "zgrep", "zcat", "bzcat", "xzcat", "wc", "diff", "cmp",
        "du", "stat", "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "basename", "dirname", "realpath", "readlink",
        "echo", "test", "[", "cd",
    };

    /// <summary>경로로 부른 명령은 시스템 실행 파일 폴더만 (/tmp/x/ls 처럼 이름만 같은 다른 프로그램 방지)</summary>
    private static readonly string[] SafeBinDirs = { "/bin/", "/usr/bin/", "/sbin/", "/usr/sbin/", "/usr/local/bin/", "/usr/local/sbin/" };

    /// <summary>큰따옴표 안에서 허용하는 변수 확장: "$HOME" · "$USER" (이름 뒤에 글자가 이어지면 다른 변수), 문자열 끝의 $ (글자 그대로)</summary>
    private static readonly Regex ShSafeVarRx = new(@"\$(?:(?:HOME|USER)(?!\w)|$)", RegexOptions.Compiled);

    private static readonly Regex DevNetRx = new(@"/dev/+(?:\./+)*(?:tcp|udp)(?![\w])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>읽어도 끝나지 않는 장치·스트림 (zero · random · urandom · full · kmsg · trace_pipe · tty · stdin)</summary>
    private static readonly Regex EndlessSourceRx = new(
        @"/dev/+(?:\./+)*(?:zero|u?random|full|kmsg|tty|stdin|fd/+0)(?![\w])|/proc/+kmsg|trace_pipe",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>swapon --show=열 이름 목록 (표시할 칸만 고른다)</summary>
    private static readonly Regex SwaponShowRx = new(@"^--show=(?:NAME|TYPE|SIZE|USED|PRIO|UUID|LABEL)(?:,(?:NAME|TYPE|SIZE|USED|PRIO|UUID|LABEL))*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool ShArgsOk(string cmd, List<string> a)
    {
        // 첫 관문은 도구별 옵션 허용 목록(ShOptions)이다. 아래 갈래의 거부 목록은 두 번째 방어선이고, 하위 명령과 값의 뜻을 본다
        if (!ShOptionsOk(cmd, a, out var operands)) return false;
        if (cmd is "systemctl" or "hostnamectl" or "timedatectl" or "localectl" or "loginctl" && SystemdRemote(a)) return false;
        // timedatectl timesync-status --monitor 등: 변경을 끝없이 지켜본다
        if (cmd is "timedatectl" or "hostnamectl" or "localectl" or "loginctl" && a.Any(x => LongPrefix(x, "monitor"))) return false;
        if (!ShWidthOk(cmd, a)) return false;
        switch (cmd)
        {
            case "systemctl":
            {
                if (!SubStart(a, out var i, SystemctlFlags)) return false;
                // cat 은 유닛 파일 전체(Environment= 줄 — 비밀번호·토큰이 흔하다)를, 속성 지정 없는 show 는 Environment 속성을 보여 준다
                // → cat 은 승인, show 는 -p/--property 로 Environment 계열이 아닌 속성만 고른 경우만 자동 승인
                if (At(a, i) == "show") return SystemctlShowOk(a, i + 1);
                // 유닛 이름은 경로·.. 없는 이름만 (systemctl 은 /경로/유닛 파일도 받는다 · service 는 /etc/init.d/<이름> 을 실행한다)
                return At(a, i) is "" or "status" or "is-active" or "is-enabled" or "is-failed" or "list-units" or "list-unit-files"
                    or "list-timers" or "list-sockets" or "list-jobs" or "list-dependencies" or "get-default"
                    && (At(a, i) != "status" || SystemctlStatusOk(a, operands)) && SystemctlOutputOk(a, At(a, i)) && NoMutating(a, i + 1) && a.Skip(i + 1).Where(x => !x.StartsWith('-')).All(UnitPatternOk);
            }
            case "service":
                // 서비스 이름은 /etc/init.d/<이름> 으로 실행된다 → ../../usr/sbin/useradd · nginx/../../../bin/sh 같은 경로 이름은 거부
                return (a.Count == 1 && a[0] == "--status-all") || (a.Count == 2 && StatusUnitOk(a[0]) && a[1] == "status");
            case "docker":
            case "podman":
            {
                // -H/--host 로 데몬 주소를 바꾸지 않는다: ssh://사용자@서버 면 이 서버의 ssh 키로 다른 서버에 접속하고,
                // tcp:// 면 다른 데몬에 접속한다 (어디에 붙는지 알 수 없음). 위치와 관계없이 거부 (환경 변수 DOCKER_HOST= 는 앞에서 거부됨)
                if (a.Any(x => x.StartsWith("-H", StringComparison.Ordinal) || LongPrefix(x, "host"))) return false;
                // podman 의 전역 옵션은 하위 명령 뒤에도 쓸 수 있다 (podman ps --url ssh://사용자@다른서버 → 이 서버의 키로 접속,
                // --identity 키 파일 지정, --root·--runroot·--tmpdir 등은 그 경로에 저장소를 만든다)
                if (a.Any(x => LongPrefix(x, "url", "identity", "remote", "root", "runroot", "tmpdir", "storage-driver", "storage-opt",
                                   "hooks-dir", "module", "config", "conmon", "network-cmd-path", "volumepath", "imagestore",
                                   "out", "runtime", "cpu-profile", "events-backend", "static-dir", "memory-profile", "network-config-dir", "registries-conf", "default-mounts-file", "db-backend"))) return false;   // --out 은 출력을 파일로, --runtime 은 실행 파일 지정
                if (a.Count == 1 && a[0] is "--version" or "-v") return true;
                if (!SubStart(a, out var i, new[] { "-D", "--debug" }, new[] { "--context", "-c", "--connection" })) return false;
                var sub = At(a, i);
                // inspect 는 컨테이너·이미지의 환경 변수(Config.Env — 비밀번호·토큰이 흔히 들어 있다)를 그대로 보여 준다 → 자동 승인하지 않는다.
                // network · volume 의 inspect 는 환경 변수가 없어 허용
                if (sub == "inspect" || (sub is "container" or "image" && At(a, i + 1) == "inspect")) return false;
                // volume inspect 는 드라이버 옵션(Options — password= 같은 값이 들어갈 수 있다)을 그대로 보여 준다
                if (sub == "volume" && At(a, i + 1) == "inspect") return false;
                // history 는 이미지 빌드 명령(ARG·ENV 로 넘긴 비밀값이 남는다)을 보여 준다 → 자동 승인하지 않는다
                var ok = sub is "" or "ps" or "images" or "logs" or "stats" or "version" or "info" or "top" or "port" or "diff"
                         || (sub is "container" or "image" or "network" or "volume" or "system" or "compose"
                             && At(a, i + 1) is "ls" or "ps" or "inspect" or "logs" or "top" or "port" or "df" or "info" or "images");
                if (!ok || !NoMutating(a, i + 1)) return false;
                // 끝나지 않는 형태 거부: logs -f/--follow, stats 는 --no-stream 필수, top 은 컨테이너 이름 하나만 (뒤에 ps 옵션을 붙일 수 없다 — top 은 ps 를 실행하고 e 옵션은 환경 변수를 보여 준다)
                var ei = sub is "container" or "image" or "network" or "volume" or "system" or "compose" ? i + 1 : i;
                var es = At(a, ei);
                if (es == "logs" && a.Skip(ei + 1).Any(x => ShortHas(x, "f") || LongPrefix(x, "follow"))) return false;
                // stats 는 --no-stream 이 있어야 끝난다 — --no-stream=false 가 하나라도 있으면(뒤의 값이 이긴다) 끝나지 않는다
                if (es == "stats" && (!a.Skip(ei + 1).Any(x => x is "--no-stream" or "--no-stream=true") ||
                                      a.Skip(ei + 1).Any(x => x.StartsWith("--no-stream", StringComparison.Ordinal) && x is not ("--no-stream" or "--no-stream=true")))) return false;
                // ps -w/--watch (podman) 는 목록을 끝없이 갱신한다
                if (es == "ps" && a.Skip(ei + 1).Any(x => ShortHas(x, "w") || LongPrefix(x, "watch"))) return false;
                if (!DockerFormatOk(sub, es, a)) return false;
                if (sub == "system" && es == "df" && a.Any(x => ShortHas(x, "v") || LongPrefix(x, "verbose")) && a.Any(x => LongPrefix(x, "format"))) return false;
                if (es == "top")
                {
                    var rest = a.Skip(ei + 1).ToList();
                    if (rest.Count != 1 || rest[0].StartsWith('-')) return false;
                }
                return true;
            }
            case "kubectl":
            {
                if (a.Any(x => x.StartsWith("--kubeconfig", StringComparison.Ordinal))) return false;   // exec 자격 증명 플러그인 실행 가능
                // -s/--server 로 API 서버 주소를 바꾸면 kubeconfig 의 토큰·클라이언트 인증서가 그 서버로 간다 (kubectl get pods -s https://공격자).
                // 옵션은 run_kubectl 과 같은 pflag 해석(KubectlArgs.Check)으로 본다: 짧은 옵션 묶음(-As x · -Asx · -ws x), 긴 이름의 _ 표기
                // (--tls_server_name · --profile_output), 값 옵션 뒤의 --(-l -- --server=x), 로컬 파일 읽기·쓰기(-o go-template-file= ·
                // --profile-output · --log-file · --kuberc), 플러그인(kubectl-이름 실행). 그 서버 kubeconfig 안의 --context·--cluster·--user 선택만 허용
                if (KubectlArgs.Check(a, fixedCluster: false) != null) return false;
                if (!KubectlVerbosityOk(a)) return false;
                if (a.Contains("--")) return false;   // 조회 명령에는 -- 가 필요 없다 (값인지 끝 표시인지 해석이 엇갈릴 수 있어 승인 받기)
                if (a.Any(x => (x.StartsWith("-s", StringComparison.Ordinal) && !x.StartsWith("--", StringComparison.Ordinal)) ||
                               KubectlArgs.ShortHas(x, "s") || LongPrefix(KubectlArgs.LongName(x), "server", "tls-server-name"))) return false;
                // 하위 명령 찾기는 run_kubectl 과 같은 규칙(KubectlArgs.SubcommandIndex): 값 받는 전역 옵션(-n x · -v 6 · --context x)은 값까지 건너뛰고,
                // 모르는 옵션이 앞에 있으면 어디가 하위 명령인지 확신할 수 없어 승인 받기
                var i = KubectlArgs.SubcommandIndex(a);
                if (i < 0) return false;
                var sub = At(a, i);
                // --raw · --flatten 은 config view 에서 클라이언트 키·토큰을 가리지 않고 출력한다 (kubectl view.go: Flatten 이면 가리기를 건너뜀) —
                // config 판정보다 먼저 막는다 (예전에는 config 를 먼저 허용하고 돌려줘 'kubectl config view --raw' 가 자동 승인됐다)
                if (a.Any(x => x == "dump" || KubectlArgs.LongName(x).StartsWith("--raw", StringComparison.Ordinal) ||
                               KubectlArgs.LongName(x).StartsWith("--flatten", StringComparison.Ordinal) ||
                               KubectlArgs.LongName(x).StartsWith("--output-directory", StringComparison.Ordinal))) return false;
                // -f/--filename · -k/--kustomize 는 로컬 파일(또는 URL)을 읽는다 — 읽기 오류에 내용 일부가 찍힐 수 있다. logs 의 -f 는 --follow
                if (sub != "logs" && a.Any(x => KubectlArgs.ShortHas(x, "fk") || LongPrefix(KubectlArgs.LongName(x), "filename", "kustomize"))) return false;
                if (sub == "logs" && a.Any(x => KubectlArgs.ShortHas(x, "k") || LongPrefix(KubectlArgs.LongName(x), "filename", "kustomize"))) return false;
                // Secret 내용(base64 값)을 출력에 담는 조회는 자동 승인하지 않는다 (get secret -o yaml, describe 는 값을 가리지만 같이 막는다)
                if (a.Skip(i + 1).Any(KubectlSecretRef)) return false;
                // config view 는 옵션이 없어도 가리는 것이 *-data · token 뿐이라(client-go ShortenConfig) basic 인증 password ·
                // auth-provider(OIDC) refresh-token · client-secret · exec env 는 그대로 나온다 → 자동 승인하지 않는다 (이름만 보이는 두 가지만)
                if (sub == "config") return At(a, i + 1) is "get-contexts" or "current-context" && NoMutating(a, i + 2);
                if (sub == "auth") return At(a, i + 1) == "can-i";   // can-i 는 권한 확인만 (뒤에 delete 등이 와도 실행 아님)
                // --cache-dir 는 그 경로에 discovery 캐시 파일을 쓴다 (sudo 면 아무 폴더에나)
                if (a.Any(x => x.StartsWith("--cache-dir", StringComparison.Ordinal))) return false;
                // 끝나지 않는 형태: -w/--watch/--watch-only (get · events), logs -f/--follow
                if (a.Any(x => KubectlArgs.ShortHas(x, "w") || LongPrefix(KubectlArgs.LongName(x), "watch", "watch-only"))) return false;
                if (sub == "logs" && a.Any(x => KubectlArgs.ShortHas(x, "f") || LongPrefix(KubectlArgs.LongName(x), "follow"))) return false;
                var rest = a.Skip(i + 1).ToList();
                if (sub is "get" or "events")
                {
                    // -o 는 표 출력(wide · name)만: yaml · json · jsonpath · go-template · custom-columns · template 은 리소스 전체(환경 변수·ConfigMap 값)를 그대로 낸다
                    var outs = KubectlOutputValues(a, i + 1);
                    if (outs == null || outs.Any(o => o is not ("wide" or "name"))) return false;
                    if (rest.Any(x => LongPrefix(KubectlArgs.LongName(x), "template"))) return false;
                    // ConfigMap 은 기본 표 출력(이름 · 항목 수)만 — -o 가 있으면 값이 나온다
                    if (outs.Count > 0 && KubectlKindIn(rest, k => k is "configmap" or "configmaps" or "cm")) return false;
                }
                // describe 는 Pod 계열의 환경 변수(Environment: 값)·ConfigMap 데이터를 그대로 보여 준다 (Secret 만 가려진다)
                // → 거부 목록이 아니라 허용 목록: 노드 · 네임스페이스 · 서비스 · PVC · 이벤트 등 값이 없는 종류만
                if (sub == "describe" && !KubectlKindsOk(operands, sub, KubectlDescribeKindOk)) return false;
                if (sub == "get" && !KubectlKindsOk(operands, sub, KubectlGetKindOk)) return false;
                return sub is "get" or "describe" or "logs" or "top" or "version" or "explain" or "api-resources" or "api-versions" or "cluster-info" or "events"
                       && NoMutating(a, i + 1);
            }
            case "ip":
            {
                // ip 는 하위 명령 약어를 받는다 (ip a d = addr del, ip link s = set) → 조회 동사는 정확한 철자만
                var i = 0;
                while (i < a.Count && a[i].StartsWith('-'))
                {
                    var o = a[i].StartsWith("--", StringComparison.Ordinal) ? a[i][1..] : a[i];
                    if (Array.IndexOf(IpOptions, o) < 0 && !o.StartsWith("-color=", StringComparison.Ordinal) && !o.StartsWith("-c=", StringComparison.Ordinal)) return false;
                    i++;
                }
                if (At(a, i) == "") return true;
                // ip monitor 는 끝나지 않는다 (mo · mon … 약어 포함: 'm' 은 maddress)
                if (At(a, i).Length >= 2 && "monitor".StartsWith(At(a, i), StringComparison.Ordinal)) return false;
                return At(a, i + 1) is "" or "show" or "sh" or "sho" or "list" or "lst" or "ls" or "get"
                       && !a.Skip(i + 1).Any(x => x.StartsWith('-') || IpMutating.Contains(x));   // 옵션은 하위 명령 앞에만
            }
            case "rpm":
            {
                // %(…) 셸 실행 · lua: · %{expand:…} 등 매크로 내장 함수 · URL 인자 거부. -p 는 패키지 파일·URL 을 읽는다(-qp http://…)
                if (a.Any(x => x.Contains("%(") || x.Contains("lua:") || x.Contains("://") || RpmMacroRx.IsMatch(x))) return false;
                bool IsQueryOpt(string x) => (IsShortOpt(x) && x[1] == 'q' && x.Skip(2).All(c => "ailcdfRsv".IndexOf(c) >= 0))
                                             || x == "--query";
                // -q 없이 -i 는 설치. 순서에 따라 뜻이 갈리지 않게 -q 가 맨 앞이어야 한다 (그 앞에는 출력 형식 · 정렬만: rpm --qf '…' -qa)
                var q = 0;
                while (At(a, q) is "--last" or "--qf" or "--queryformat" || At(a, q).StartsWith("--qf=", StringComparison.Ordinal) || At(a, q).StartsWith("--queryformat=", StringComparison.Ordinal))
                    if (a[q++] is "--qf" or "--queryformat" && (q >= a.Count || a[q++].StartsWith('-'))) return false;
                if (q >= a.Count || !IsQueryOpt(a[q])) return false;
                return a.All(x => !x.StartsWith('-') || IsQueryOpt(x) || x is "-a" or "-i" or "-l" or "-c" or "-d" or "-f" or "-R"
                    or "--qf" or "--queryformat" or "--last" or "--changelog" or "--provides" or "--requires" or "--scripts" or "--whatprovides" or "--whatrequires"
                    or "--info" or "--list" or "--all"
                    || x.StartsWith("--qf=", StringComparison.Ordinal)
                    || x.StartsWith("--queryformat=", StringComparison.Ordinal));
            }
            case "dpkg":
                return a.Count > 0 && a[0] is "-l" or "-s" or "-L" or "-S" or "--list" or "--status" or "--listfiles" or "--search" or "-p" or "--print-avail"
                       && a.Skip(1).All(x => !x.StartsWith('-'));
            case "dpkg-query":
                return a.Count > 0
                       && a[0] is "-l" or "-W" or "-s" or "-L" or "-S" or "-p" or "--list" or "--show" or "--status" or "--listfiles" or "--search" or "--print-avail"
                       && !a.Any(x => LongPrefix(x, "load-avail", "admindir", "root"));
            case "apt":
            case "apt-cache":
            {
                // -o 로 APT 설정(훅 등)을 바꾸거나 -c 로 다른 설정 파일을 읽지 못하게.
                // -p/--pkg-cache · -s/--src-cache 는 캐시 파일 경로 — 캐시를 다시 만들 때 그 경로에 쓴다 (sudo 면 아무 파일이나 덮어씀).
                // 묶음(-qo, -qp)도 거부
                if (a.Any(x => ShortHas(x, "ocps") || LongPrefix(x, "option", "config-file", "pkg-cache", "src-cache"))) return false;
                if (!SubStart(a, out var i, new[] { "-q", "--quiet" })) return false;
                var sub = At(a, i);
                var ok = cmd == "apt"
                    ? sub is "list" or "show" or "search" or "policy"
                    : sub is "show" or "showpkg" or "showsrc" or "search" or "policy" or "depends" or "rdepends" or "madison" or "stats" or "pkgnames" or "unmet";
                return ok && NoMutating(a, i + 1);
            }
            case "yum":
            case "dnf":
            {
                // 긴 옵션은 접두어 약어(--seto=)도, 짧은 옵션은 묶음(-qc)도 막는다 (-c 설정 파일, --setopt=pluginpath=… 로 플러그인 경로)
                // --repofrompath 는 임의 저장소 주소를 붙이고, --setopt 은 repo 설정(baseurl · 플러그인 경로)을 바꾼다
                if (a.Any(x => x.Contains("://"))) return false;   // 패키지 이름 자리의 주소는 그 서버로 접속할 수 있다
                if (a.Any(x => LongPrefix(x, "setopt", "config", "installroot", "downloaddir", "destdir", "debugsolver", "repofrompath", "assumeyes", "randomwait") || ShortHas(x, "cyR"))) return false;
                if (!SubStart(a, out var i, new[] { "-q", "--quiet", "-C", "--cacheonly" })) return false;
                var sub = At(a, i);
                // history info 는 그때 친 명령줄 전체를 보여 준다 (주소에 적은 토큰 · --setopt=…password=)
                if (sub == "history") return At(a, i + 1) is "" or "list" or "summary" && NoMutating(a, i + 1);
                return sub is "list" or "info" or "search" or "check-update" or "repolist" or "provides" && NoMutating(a, i + 1) && YumOffline(cmd, sub, a, operands);
            }
            case "pip":
            case "pip3":
            {
                if (a.Any(x => LongPrefix(x, "log", "log-file") || LongPrefix(x, "local-log") && x != "--local")) return false;   // --log · --log-file · --local-log 은 같은 옵션 (파일 쓰기)
                // 저장소 주소·프록시·인증서 지정은 임의 서버로 접속한다 (list -o · --outdated 가 색인을 조회한다)
                // -r/--requirement · -c/--constraint 는 지정한 파일을 읽는다 (list -r 파일)
                if (a.Any(x => LongPrefix(x, "index-url", "pypi-url", "extra-index-url", "find-links", "proxy", "trusted-host", "cert", "client-cert", "requirement", "constraint") || ShortHas(x, "ifrc"))) return false;
                if (!SubStart(a, out var i, Array.Empty<string>())) return false;
                // freeze 는 편집 모드로 설치한 저장소의 원격 주소를 토큰째 낸다 (-e git+https://사용자:토큰@…) → 승인. 같은 목록은 list --format=freeze 로 본다
                return At(a, i) is "list" or "show" && NoMutating(a, i + 1);
            }
            case "crontab":
                return false;   // 예약 작업 내용은 명령줄에 쓴 비밀번호·토큰이 남는 곳이다 (crontab -l 도 승인 창으로)
            case "journalctl":
                return JournalArgsOk(a);
            case "dmesg":
                // -w/--follow · -W/--follow-new 는 끝나지 않는다
                // -K/--kmsg-file 은 지정한 파일을 커널 로그처럼 읽는다
                return !a.Any(x => ShortHas(x, "cCDEnwWK") || LongPrefix(x, "clear", "read-clear", "console-off", "console-on", "console-level", "follow", "follow-new", "kmsg-file"));
            case "date":
                for (var di = 0; di < a.Count; di++)
                {
                    var x = a[di];
                    if (x.StartsWith('+')) continue;   // 출력 형식
                    if (x.StartsWith("--", StringComparison.Ordinal))
                    {
                        if (LongPrefix(x, "set")) return false;
                        if (x == "--date") { if (++di >= a.Count || !DateTextRx.IsMatch(a[di])) return false; continue; }   // --date 값 (보여 줄 날짜 — 시각을 바꾸지 않는다)
                        if (x is "--utc" or "--universal" or "--debug" or "--rfc-2822" or "--rfc-email" ||
                            x.StartsWith("--rfc-3339=", StringComparison.Ordinal) || x.StartsWith("--iso-8601", StringComparison.Ordinal) ||
                            (x.StartsWith("--date=", StringComparison.Ordinal) && DateTextRx.IsMatch(x["--date=".Length..]))) continue;
                        return false;
                    }
                    // -d 값은 보여 줄 날짜다 (date -d yesterday): 다음 낱말을 값으로 소비. -s 묶음·-s<날짜> 거부
                    if (Regex.IsMatch(x, @"^-[uR]*d$")) { if (++di >= a.Count || !DateTextRx.IsMatch(a[di])) return false; continue; }
                    // -u, -R, -d<날짜>, -I[형식] 만. 그 밖의 인자(MMDDhhmm 등)는 시각 설정
                    if ((Regex.IsMatch(x, @"^-[uR]*(d.+)?$") && DateTextRx.IsMatch(x)) || Regex.IsMatch(x, @"^-[uR]*I(date|hours|minutes|seconds|ns)?$")) continue;
                    return false;
                }
                return true;
            case "hostname":
                // 옵션을 모르는 옛 유닉스(Solaris 10 · HP-UX)의 hostname 은 -f 를 새 이름으로 삼는다
                return (a.Count == 0 || !_notLinux) && a.All(x => x is "-f" or "-s" or "-d" or "-i" or "-I" or "-a" or "-A" or "-y" or "--fqdn" or "--long" or "--short"
                    or "--domain" or "--ip-address" or "--all-ip-addresses" or "--alias" or "--all-fqdns" or "--nis");
            case "hostnamectl":
            {
                if (!SubStart(a, out var i, CtlFlags)) return false;
                return At(a, i) is "" or "status" && NoMutating(a, i + 1);
            }
            case "timedatectl":
            {
                if (!SubStart(a, out var i, CtlFlags)) return false;
                return At(a, i) is "" or "status" or "show" or "list-timezones" or "timesync-status" or "show-timesync" && NoMutating(a, i + 1);
            }
            case "localectl":
            {
                if (!SubStart(a, out var i, CtlFlags)) return false;
                return At(a, i) is "" or "status" or "list-locales" or "list-keymaps" && NoMutating(a, i + 1);
            }
            case "loginctl":
            {
                if (!SubStart(a, out var i, CtlFlags)) return false;
                var sub = At(a, i);
                return (sub is "" or "session-status" or "user-status" or "seat-status" || sub.StartsWith("list-", StringComparison.Ordinal) ||
                        sub.StartsWith("show-", StringComparison.Ordinal)) && LoginctlOutputOk(a, sub) && NoMutating(a, i + 1);
            }
            case "top":
                return ShTopOk(a);
            case "vmstat":
            case "iostat":
            case "mpstat":
            case "sar":
            case "pidstat":
                return ShStatOk(cmd, a);
            case "tail":
                // -f · -F 는 끝나지 않는다. 옛 문법 +5f (다섯째 줄부터 계속)도 GNU · BSD 가 아직 받는다
                return !a.Any(x => ShortHas(x, "fF") || LongPrefix(x, "follow", "retry") || Regex.IsMatch(x, @"^\+[0-9]*[bcl]?f", RegexOptions.CultureInvariant));
            case "sysctl":
                return ShSysctlOk(a);
            case "lsb_release":
                return ShLsbReleaseOk(a);
            case "type":
                return false;   // 셸 함수의 본문(적어 둔 비밀번호 · 토큰)을 보여 준다. 레드햇의 ~/.bashrc 는 대화형이 아니어도 읽힌다
            case "which":
                // 레드햇 계열의 대화형 셸에서는 별칭과 함수의 본문을 찾아 주는 함수다 (/etc/profile.d/which2.sh — 터미널이 아니면 둘 다 보지 않는다)
                // 경로로 부르면 셸의 별칭과 함수를 거치지 않는다 (옛 유닉스의 /usr/bin/which 는 ~/.cshrc 의 별칭을 찾는 csh 스크립트라 제외)
                return !_terminal || (_shByPath && !_notLinux);
            case "command":
                // command -v 이름 하나만 (그 밖은 실행하거나 본문을 낸다). 대화형 셸에서는 별칭의 정의가 나온다
                return !_terminal && a.Count == 2 && a[0] == "-v" && !a[1].StartsWith('-');
            case "sleep":
                return ShSleepOk(a);
            case "free":
                return ShFreeOk(a);
            case "netstat":
                // -c 는 1초마다 계속 출력. 위치 인자는 레드햇 계열에서 반복 간격이다 (netstat -an 5 는 끝나지 않는다). -I 의 값은 생략될 수 있어 뒤의 수도 간격일 수 있고, BSD 의 -w4 는 4초마다
                // BSD 의 -w 는 간격이라(-w -4 도) 끝나지 않는다 → 리눅스로 확인된 서버에서만
                return operands.Count == 0 && !(_notLinux && a.Any(x => ShortHas(x, "w"))) && !a.Any(x => ShortHas(x, "c") || LongPrefix(x, "continuous") || Regex.IsMatch(x, @"^-[A-Za-z0-9]*w[0-9]", RegexOptions.CultureInvariant))
                       && !OptionValues(a, "IA", "").Any(x => !NetstatNameRx.IsMatch(x));
            case "lsof":
                return ShLsofOk(a);
            case "jq":
                return ShJqOk(a);
            case "arch":
                return a.Count == 0;   // macOS 의 arch 는 인자로 받은 프로그램을 실행한다 (arch -x86_64 프로그램)
            case "ping":
                return ShPingOk(a);
            case "traceroute":
                return ShTracerouteOk(a);
            case "tracepath":
                return ShTracepathOk(a);
            case "nslookup":
                return NslookupOk(a);   // 인자 없음(대화형)·두 번째 위치 인자(질의할 서버 지정)는 Windows 와 같이 거부
            case "dig":
                return ShDigOk(a);
            case "host":
                return ShHostOk(a);
            case "printenv":
                return false;   // 환경 변수 전체·개별 값 (AWS 키 · 토큰 · 비밀번호가 담긴다)
            case "getent":
                return ShGetentOk(a, operands);
            case "ps":
                return ShPsOk(a);
            case "arp":
                return !a.Any(x => ShortHas(x, "dsf") || LongPrefix(x, "delete", "set", "file")) && operands.All(NetTargetOk);   // 위치 인자(호스트)는 이름을 풀 수 있다
            case "route":
                return a.All(x => x is "-n" or "-e" or "-ee" or "-v" or "-F" or "-C" or "--numeric" or "--extend" or "--verbose");
            case "ifconfig":
                // 값을 주면(ifconfig eth0 down) 설정이다 → 보기 옵션 하나나 장치 하나만. Solaris 의 -a 는 뒤의 명령을 모든 장치에 적용한다 (ifconfig -a down)
                return a.Count == 0 || (a.Count == 1 && (a[0] is "-a" or "-s" or "-v" or "-l" || !a[0].StartsWith('-')));
            case "find":
                return ShFindOk(a) && !a.Any(x => x is "-delete" or "-exec" or "-execdir" or "-ok" or "-okdir" or "-fprint" or "-fprint0" or "-fprintf" or "-fls");
            case "sort":
                // -T 는 그 폴더에 임시 파일을 쓴다 → 원래 쓰는 임시 폴더만
                return !a.Any(x => ShortHas(x, "o") || LongPrefix(x, "output", "compress-program"))
                       && OptionValues(a, "T", "ktS", "temporary-directory").All(x => x is "/tmp" or "/var/tmp");
            case "awk":
            case "gawk":
            case "mawk":
                return ShAwkOk(a);
            case "uniq":
                // 두 번째 피연산자는 출력 파일. '-' 단독은 표준 입력이라는 피연산자다 (uniq - /etc/cron.d/x → 출력 파일 /etc/cron.d/x).
                // '--' 는 그 뒤가 전부 피연산자라 옵션과 구분하기 어려워 거부
                return !a.Contains("--") && a.Count(x => !x.StartsWith('-') || x == "-") <= 1;
            case "base64":
                return !a.Any(x => ShortHas(x, "o") || LongPrefix(x, "output"));   // macOS base64 -o 파일 쓰기
            case "mount":
                // 목록 조회만: mount, mount -l, mount [-l] -t 형식
                return a.Count == 0 || (a.Count == 1 && a[0] == "-l") || (a.Count == 2 && a[0] == "-t" && !a[1].StartsWith('-')) ||
                       (a.Count == 3 && a[0] == "-l" && a[1] == "-t" && !a[2].StartsWith('-'));
            case "swapon":
                return a.All(x => x is "-s" or "--show" or "--summary" || SwaponShowRx.IsMatch(x));
            case "ethtool":
                // 옵션 없는 ethtool 장치 는 Wake-on-LAN 비밀번호(SecureOn password)를 보여 준다
                return (a.Count == 2 && a[0] is "-i" or "-S" or "-k" or "-g" or "-a" or "-c" or "-T" or "--driver" or "--statistics" or "--show-features" && !a[1].StartsWith('-'));
            case "chronyc":
            {
                // -m (여러 명령) 등 다른 옵션 거부, 조회 명령 하나만
                var subs = a.Where(x => !x.StartsWith('-')).ToList();
                return subs.Count == 1 && subs[0] is "tracking" or "sources" or "sourcestats" or "activity" or "clients"
                       && a.Where(x => x.StartsWith('-')).All(x => x is "-n" or "-c" or "-v");
            }
            case "ntpq":
                // -p 가 없으면 표준 입력을 명령으로 읽는다: echo "version > 파일" | sudo ntpq 는 그 파일을 덮어쓰고, "host 이름" 은 DNS 로 나간다
                return a.All(x => x is "-p" or "-n" or "-pn" or "-np") && a.Any(x => x.Contains('p'));
            case "ss":
                return !a.Any(x => ShortHas(x, "KDE") || LongPrefix(x, "kill", "diag", "events")) && ShSsTargetsOk(operands);   // -K 소켓 종료, -D 파일로 덤프, -E/--events 는 끝없이 지켜봄
            case "history":
                return false;   // 이 계정이 친 명령 기록 — 명령줄에 쓴 비밀번호·토큰이 남는다 (-c -d -w -a -r -n -s -p 는 기록 변경·파일 쓰기이기도 하다)
            case "file":
                return !a.Contains("-") && !a.Contains("--");   // '-' 는 표준 입력
            case "findmnt":
                return !a.Contains("--");
            case "seq":
                return ShSeqOk(a);
            case "column":
                return !a.Any(x => ShortHas(x, "n"));   // -n 은 util-linux 와 구버전(BSD)에서 뜻이 달라 값을 받는지 알 수 없다
            case "printf":
                return ShPrintfOk(a);
            case "ulimit":
                return ShUlimitOk(a);   // 값을 주면 한도 변경
            case "test":
            case "[":
                return ShTestOk(cmd, a);
            case "lspci":
                return ShLspciOk(a);
            case "lastlog":
                return !a.Any(x => ShortHas(x, "CSRird") || LongPrefix(x, "clear", "set", "root", "import", "rename", "database"));
            case "blkid":
                // -g 캐시 정리, -c <파일> 캐시 파일 지정 · -w <파일> 캐시 쓰기 (sudo blkid -c /etc/fstab 은 fstab 을 캐시로 덮어씀)
                return !a.Any(x => ShortHas(x, "gcw") || LongPrefix(x, "garbage-collect", "cache-file", "write-cache"));
            case "md5sum":
            case "sha1sum":
            case "sha256sum":
            case "sha512sum":
            case "cksum":
                // -c/--check 는 입력 파일 내용을 읽어 목록의 다른 파일들까지 검증한다 (임의 파일 내용·존재 노출 가능)
                return !a.Any(x => ShortHas(x, "c") || LongPrefix(x, "check"));
            default:
                return true;
        }
    }
}
