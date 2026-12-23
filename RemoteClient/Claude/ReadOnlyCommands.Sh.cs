// sh(리눅스) 명령 판정 — 허용 목록·옵션 검사·journalctl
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

    private static bool CheckSh(string command, out string reason)
    {
        reason = "";
        var bare = StripQuoted(command);   // 작은따옴표·큰따옴표 내용을 지운 구조
        if (HasUnbalancedQuotes(command)) { reason = "따옴표 짝이 맞지 않음"; return false; }
        // 큰따옴표 안에서도 명령 치환·변수 확장·히스토리 확장이 일어난다. 백슬래시는 \" 로 따옴표 해석을 어긋나게 하므로 거부
        foreach (var inner in DoubleQuotedInner(command))
            if (inner.IndexOfAny(new[] { '`', '\\', '!' }) >= 0 || inner.Contains("$(") || inner.Contains("${") || inner.Contains("$["))
            { reason = "큰따옴표 안 명령 치환·확장"; return false; }
        // 변수 확장: $_ (직전 명령의 마지막 인자) · $1 · $OLDPWD · $IFS 등은 이 판별기가 보지 못한 값(-exec, link set … 등)으로 바뀐다
        //  (echo -exec; find / $_ sh -c 'id' ';' → find / -exec sh -c 'id' ';').
        // 작은따옴표 밖의 $ 는 모두 거부. 단 큰따옴표 안의 "$HOME" · "$USER" (이 명령 안에서 바꿀 수 없음)와 끝의 $ (글자 그대로)만 허용
        foreach (var inner in DoubleQuotedInner(command))
            if (ShSafeVarRx.Replace(inner, "").Contains('$')) { reason = "큰따옴표 안 변수 확장"; return false; }
        if (bare.Contains('$')) { reason = "따옴표 밖 변수 확장($)"; return false; }
        // 따옴표 밖: 명령/프로세스 치환, ${..}·$[..] 확장, $'..' (안에서 \' 이스케이프), 백슬래시 이스케이프, 히스토리 확장(!), 중괄호 확장
        if (bare.IndexOfAny(new[] { '`', '\\', '!', '{', '}' }) >= 0 || bare.Contains("$(") || bare.Contains("${") || bare.Contains("$[") ||
            bare.Contains("$''") || bare.Contains("<(") || bare.Contains(">(") || bare.Contains("<<"))
        { reason = "명령 치환·확장·here-doc·이스케이프"; return false; }
        // 따옴표 밖 괄호: 서브셸 ( cmd ), zsh glob 한정자 *(e:'cmd':) 는 코드를 실행하고, PowerShell·cmd 원격 셸에서는 하위 식이 된다
        if (bare.IndexOfAny(new[] { '(', ')' }) >= 0) { reason = "따옴표 밖 괄호 (서브셸·glob 한정자)"; return false; }
        // 옵션 자리의 와일드카드는 현재 폴더 파일명(-delete 등)으로 펼쳐질 수 있다
        if (Regex.IsMatch(bare, @"(^|\s)-[^\s=]*[*?\[]")) { reason = "옵션 자리의 와일드카드"; return false; }
        // 버리는 리디렉션만 허용, 나머지 '>' 는 파일 쓰기
        var noDevNull = Regex.Replace(bare, @"(\d|&)?>>?\s*/dev/null(?![^\s;|&)])|2>&1|1>&2", " ");
        if (noDevNull.Contains('>')) { reason = "파일로 출력(>)"; return false; }
        if (noDevNull.Replace("&&", "  ").Contains('&')) { reason = "백그라운드 실행(&)"; return false; }

        var afterCd = false;   // 앞 구간에 cd 가 있었다 (이후 상대 경로는 어느 폴더 기준인지 알 수 없다)
        foreach (var seg in SplitSegments(command, BothQuotes, singleAmpIsSeparator: false))
        {
            var t = Tokens(seg, BothQuotes);
            // 빈 인자('' "")는 읽기 전용으로 보지 않는다 — 하위 명령 자리의 빈 인자를 "인자 없음" 과 구분하지 못하는 판정이 있다 (ip '' add …)
            if (t.Any(x => x.Length == 0)) { reason = "빈 인자"; return false; }
            // sudo / timeout / nice 앞부분 건너뛰기
            while (t.Count > 0)
            {
                if (t[0] == "sudo") { t.RemoveAt(0); while (t.Count > 0 && t[0] is "-n" or "-E" or "-H") t.RemoveAt(0); continue; }
                if (t[0] == "timeout" && t.Count > 1) { t.RemoveRange(0, 2); continue; }
                if (t[0] == "nice") { t.RemoveAt(0); continue; }
                break;
            }
            if (t.Count == 0) { reason = "명령 없음"; return false; }
            if (t[0].Contains('=')) { reason = "환경변수 지정"; return false; }
            var cmd = t[0];
            if (cmd.Contains('/'))
            {
                var dir = SafeBinDirs.FirstOrDefault(d => cmd.StartsWith(d, StringComparison.Ordinal));
                if (dir == null || cmd.Contains("..") || cmd[dir.Length..].Contains('/')) { reason = $"시스템 폴더 밖의 실행 파일: {cmd}"; return false; }
                cmd = cmd[dir.Length..];
            }
            var args = t.Skip(1).ToList();
            if (!ShSimple.Contains(cmd) && !ShSubcommands.Contains(cmd)) { reason = $"허용 목록에 없는 명령: {cmd}"; return false; }
            // 따옴표 밖 와일드카드는 현재 폴더 파일명으로 펼쳐진다 → 파일명(-delete, -ofile 등)이 옵션·하위 명령·추가 인자가 될 수 있어
            // ShArgsOk 의 검사(펼치기 전 토큰 기준)가 무의미해진다. 쓰기 옵션이 없는 명령(ShGlobOk)만 허용
            if (!ShGlobOk.Contains(cmd) && StripQuoted(seg).IndexOfAny(new[] { '*', '?', '[' }) >= 0)
            { reason = $"따옴표 밖 와일드카드 (펼쳐진 파일명이 옵션이 될 수 있음): {seg}"; return false; }
            if (!ShArgsOk(cmd, args)) { reason = $"쓰기 가능한 옵션/하위 명령: {seg}"; return false; }
            // 비밀값(키 · 자격 증명 · 환경 변수 · 셸 기록 등)을 읽는 조회는 서버를 바꾸지 않아도 자동 승인하지 않는다 (승인 창으로)
            if (!ShSecretOk(cmd, args, ref afterCd, out var secretWhy)) { reason = $"비밀값을 읽을 수 있는 조회: {secretWhy}"; return false; }
        }
        return true;
    }

    private static readonly string[] SystemctlFlags =
    {
        "--no-pager", "--all", "-a", "--full", "-l", "--failed", "--user", "--system", "--no-legend", "--plain", "-q", "--quiet",
        "--type=", "--state=", "--output=",
    };

    private static readonly string[] CtlFlags = { "--no-pager", "--all", "-a", "--full", "-l", "--static", "--transient", "--pretty", "--value", "--no-ask-password" };

    private static readonly string[] IpOptions =
    {
        "-4", "-6", "-s", "-d", "-o", "-j", "-p", "-c", "-h", "-br", "-brief", "-stats", "-statistics", "-details", "-oneline",
        "-json", "-pretty", "-color", "-human",
    };

    private static readonly HashSet<string> IpMutating = new(StringComparer.Ordinal)
    {
        "add", "del", "delete", "set", "flush", "change", "replace", "append", "prepend", "restore", "save", "exec", "deleteall", "update",
    };

    /// <summary>
    /// systemd 도구(systemctl·hostnamectl·timedatectl·localectl·loginctl)의 원격 대상 지정: -H/--host 는 이 서버의 ssh 키로
    /// 다른 서버에 접속하고, -M/--machine 은 다른 컨테이너를 대상으로 한다. getopt 라 하위 명령 뒤에 와도 적용되므로 위치와 관계없이 거부
    /// </summary>
    private static bool SystemdRemote(List<string> a) =>
        a.Any(x => ShortHas(x, "HM") || LongPrefix(x, "host", "machine"));

    private static bool ShArgsOk(string cmd, List<string> a)
    {
        if (cmd is "systemctl" or "hostnamectl" or "timedatectl" or "localectl" or "loginctl" && SystemdRemote(a)) return false;
        switch (cmd)
        {
            case "systemctl":
            {
                if (!SubStart(a, out var i, SystemctlFlags)) return false;
                // cat 은 유닛 파일 전체(Environment= 줄 — 비밀번호·토큰이 흔하다)를, 속성 지정 없는 show 는 Environment 속성을 보여 준다
                // → cat 은 승인, show 는 -p/--property 로 Environment 계열이 아닌 속성만 고른 경우만 자동 승인
                if (At(a, i) == "show")
                {
                    var props = new List<string>();
                    for (int k = i + 1; k < a.Count; k++)
                    {
                        var x = a[k];
                        if (x is "-p" or "--property") { if (k + 1 >= a.Count) return false; props.Add(a[++k]); }
                        else if (x.StartsWith("--property=", StringComparison.Ordinal)) props.Add(x["--property=".Length..]);
                        else if (x.StartsWith("-p", StringComparison.Ordinal) && x.Length > 2) props.Add(x[2..]);
                    }
                    if (props.Count == 0) return false;
                    if (props.SelectMany(p => p.Split(',')).Any(p => p.Length == 0 || p.Contains("environment", StringComparison.OrdinalIgnoreCase)
                                                                     || p.Contains("exec", StringComparison.OrdinalIgnoreCase)
                                                                     || p.Contains("credential", StringComparison.OrdinalIgnoreCase)))
                        return false;
                    return NoMutating(a, i + 1);
                }
                return At(a, i) is "" or "status" or "is-active" or "is-enabled" or "is-failed" or "list-units" or "list-unit-files"
                    or "list-timers" or "list-sockets" or "list-jobs" or "list-dependencies" or "get-default"
                    && NoMutating(a, i + 1);
            }
            case "service":
                return (a.Count == 1 && a[0] == "--status-all") || (a.Count == 2 && !a[0].StartsWith('-') && a[1] == "status");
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
                                   "out", "runtime", "cpu-profile", "events-backend", "static-dir"))) return false;   // --out 은 출력을 파일로, --runtime 은 실행 파일 지정
                if (!SubStart(a, out var i, new[] { "-D", "--debug" }, new[] { "--context", "-c", "--connection" })) return false;
                var sub = At(a, i);
                // inspect 는 컨테이너·이미지의 환경 변수(Config.Env — 비밀번호·토큰이 흔히 들어 있다)를 그대로 보여 준다 → 자동 승인하지 않는다.
                // network · volume 의 inspect 는 환경 변수가 없어 허용
                if (sub == "inspect" || (sub is "container" or "image" && At(a, i + 1) == "inspect")) return false;
                // history 는 이미지 빌드 명령(ARG·ENV 로 넘긴 비밀값이 남는다)을 보여 준다 → 자동 승인하지 않는다
                var ok = sub is "" or "ps" or "images" or "logs" or "stats" or "version" or "info" or "top" or "port" or "diff"
                         || (sub is "container" or "image" or "network" or "volume" or "system" or "compose"
                             && At(a, i + 1) is "ls" or "ps" or "inspect" or "logs" or "top" or "port" or "df" or "info" or "images");
                return ok && NoMutating(a, i + 1);
            }
            case "kubectl":
            {
                if (a.Any(x => x.StartsWith("--kubeconfig", StringComparison.Ordinal))) return false;   // exec 자격 증명 플러그인 실행 가능
                // -s/--server 로 API 서버 주소를 바꾸면 kubeconfig 의 토큰·클라이언트 인증서가 그 서버로 간다 (kubectl get pods -s https://공격자).
                // 옵션은 run_kubectl 과 같은 pflag 해석(KubectlArgs.Check)으로 본다: 짧은 옵션 묶음(-As x · -Asx · -ws x), 긴 이름의 _ 표기
                // (--tls_server_name · --profile_output), 값 옵션 뒤의 --(-l -- --server=x), 로컬 파일 읽기·쓰기(-o go-template-file= ·
                // --profile-output · --log-file · --kuberc), 플러그인(kubectl-이름 실행). 그 서버 kubeconfig 안의 --context·--cluster·--user 선택만 허용
                if (KubectlArgs.Check(a, fixedCluster: false) != null) return false;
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
                return At(a, i + 1) is "" or "show" or "sh" or "sho" or "list" or "lst" or "ls" or "get"
                       && !a.Skip(i + 1).Any(IpMutating.Contains);
            }
            case "rpm":
            {
                if (a.Any(x => x.Contains("%(") || x.Contains("lua:"))) return false;
                bool IsQueryOpt(string x) => (IsShortOpt(x) && x[1] == 'q' && x.Skip(2).All(c => "ailcdfpRsv".IndexOf(c) >= 0))
                                             || x.StartsWith("--query", StringComparison.Ordinal);
                if (!a.Any(IsQueryOpt)) return false;   // -q 없이 -i 는 설치
                return a.All(x => !x.StartsWith('-') || IsQueryOpt(x) || x is "-a" or "-i" or "-l" or "-c" or "-d" or "-f" or "-p" or "-R"
                    or "--qf" or "--last" or "--changelog" or "--provides" or "--requires" or "--scripts" or "--whatprovides" or "--whatrequires"
                    or "--info" or "--list" or "--all");
            }
            case "dpkg":
                return a.Count > 0 && a[0] is "-l" or "-s" or "-L" or "-S" or "--list" or "--status" or "--listfiles" or "--search" or "-p" or "--print-avail"
                       && a.Skip(1).All(x => !x.StartsWith('-'));
            case "dpkg-query":
                return true;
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
                if (a.Any(x => LongPrefix(x, "setopt", "config", "installroot", "downloaddir", "destdir", "debugsolver") || ShortHas(x, "c"))) return false;
                if (!SubStart(a, out var i, new[] { "-q", "--quiet", "-C", "--cacheonly", "-v", "--verbose" })) return false;
                var sub = At(a, i);
                if (sub == "history") return At(a, i + 1) is "" or "list" or "info" or "summary" && NoMutating(a, i + 1);
                return sub is "list" or "info" or "search" or "check-update" or "repolist" or "provides" && NoMutating(a, i + 1);
            }
            case "pip":
            case "pip3":
            {
                if (a.Any(x => LongPrefix(x, "log", "log-file"))) return false;   // --log 파일 쓰기
                if (!SubStart(a, out var i, Array.Empty<string>())) return false;
                return At(a, i) is "list" or "show" or "freeze" && NoMutating(a, i + 1);
            }
            case "crontab":
                return a.Count == 1 && a[0] == "-l" || (a.Count == 3 && a[0] == "-u" && a[2] == "-l") || (a.Count == 3 && a[0] == "-l" && a[1] == "-u");
            case "journalctl":
                return JournalArgsOk(a);
            case "dmesg":
                return !a.Any(x => ShortHas(x, "cCDEn") || LongPrefix(x, "clear", "read-clear", "console-off", "console-on", "console-level"));
            case "date":
                foreach (var x in a)
                {
                    if (x.StartsWith('+')) continue;   // 출력 형식
                    if (x.StartsWith("--", StringComparison.Ordinal))
                    {
                        if (LongPrefix(x, "set")) return false;
                        if (x is "--utc" or "--universal" or "--debug" or "--rfc-2822" or "--rfc-email" ||
                            x.StartsWith("--rfc-3339=", StringComparison.Ordinal) || x.StartsWith("--iso-8601", StringComparison.Ordinal) ||
                            x.StartsWith("--date=", StringComparison.Ordinal)) continue;
                        return false;
                    }
                    // -u, -R, -d<날짜>, -I[형식] 만 (-s 묶음·-s<날짜> 거부). 그 밖의 인자(MMDDhhmm 등)는 시각 설정
                    if (Regex.IsMatch(x, @"^-[uR]*(d.+)?$") || Regex.IsMatch(x, @"^-[uR]*I(date|hours|minutes|seconds|ns)?$")) continue;
                    return false;
                }
                return true;
            case "hostname":
                return a.All(x => x is "-f" or "-s" or "-d" or "-i" or "-I" or "-a" or "-A" or "-y" or "--fqdn" or "--long" or "--short"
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
                        sub.StartsWith("show-", StringComparison.Ordinal)) && NoMutating(a, i + 1);
            }
            case "top":
                return a.Any(x => x == "-b" || x.StartsWith("-b", StringComparison.Ordinal));
            case "ping":
                return ShPingOk(a);
            case "traceroute":
                return ShTracerouteOk(a);
            case "tracepath":
                return ShTracepathOk(a);
            case "nslookup":
                return NslookupOk(a);   // 인자 없음(대화형)·두 번째 위치 인자(질의할 서버 지정)는 Windows 와 같이 거부
            case "dig":
                // @서버 는 임의 DNS 서버 지정 (Windows 의 Resolve-DnsName -Server 거부와 같은 기준). -f 는 파일을 읽어 질의, -k · -y 는 TSIG 키
                return !a.Any(x => x.StartsWith('@') || ShortHas(x, "fky"));
            case "host":
                return ShHostOk(a);
            case "printenv":
                return false;   // 환경 변수 전체·개별 값 (AWS 키 · 토큰 · 비밀번호가 담긴다)
            case "getent":
                return !a.Any(x => x.Equals("shadow", StringComparison.OrdinalIgnoreCase) || x.Equals("gshadow", StringComparison.OrdinalIgnoreCase));
            case "ps":
                // BSD 형식 e (ps e · ps auxe · ps eww)는 각 프로세스의 환경 변수를 명령 뒤에 덧붙인다
                return !(a.Count > 0 && Regex.IsMatch(a[0], @"^[A-Za-z]*e[A-Za-z]*$")) && !a.Any(x => Regex.IsMatch(x, @"^e+w*\z"));
            case "arp":
                return !a.Any(x => ShortHas(x, "dsf") || LongPrefix(x, "delete", "set", "file"));
            case "route":
                return a.All(x => x is "-n" or "-e" or "-ee" or "-v" or "-F" or "-C" or "--numeric" or "--extend" or "--verbose");
            case "ifconfig":
                return a.Count <= 1 || (a.Count == 2 && a[0] == "-a");
            case "find":
                return !a.Any(x => x is "-delete" or "-exec" or "-execdir" or "-ok" or "-okdir" or "-fprint" or "-fprint0" or "-fprintf" or "-fls");
            case "sort":
                return !a.Any(x => ShortHas(x, "o") || LongPrefix(x, "output", "compress-program"));
            case "awk":
            case "gawk":
            case "mawk":
            {
                // 옵션은 -F 구분자, -v 변수만 (-f 프로그램 파일, -i/-l/@load 확장, -o/-p/-d 파일 쓰기 등 거부)
                var i = 0;
                while (i < a.Count && a[i].StartsWith('-'))
                {
                    var x = a[i];
                    if (x is "-F" or "-v") { i += 2; continue; }
                    if (x.StartsWith("-F", StringComparison.Ordinal) || (x.StartsWith("-v", StringComparison.Ordinal) && x.Length > 2)) { i++; continue; }
                    if (x == "--") { i++; break; }
                    return false;
                }
                if (i >= a.Count) return false;
                // 프로그램 안의 system(…)(공백 허용), 파이프(| "cmd", "cmd" | getline), 리디렉션(print > "f"), getline, @load 등 거부
                return !a.Any(x => Regex.IsMatch(x, @"\bsystem\b") || x.Contains("getline") || x.IndexOfAny(new[] { '|', '>', '@' }) >= 0 ||
                                   x.StartsWith("/inet", StringComparison.Ordinal));
            }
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
                return a.All(x => x is "-s" or "--show" or "--summary");
            case "ethtool":
                return (a.Count == 1 && !a[0].StartsWith('-')) ||
                       (a.Count == 2 && a[0] is "-i" or "-S" or "-k" or "-g" or "-a" or "-c" or "-T" or "--driver" or "--statistics" or "--show-features" && !a[1].StartsWith('-'));
            case "chronyc":
            {
                // -m (여러 명령) 등 다른 옵션 거부, 조회 명령 하나만
                var subs = a.Where(x => !x.StartsWith('-')).ToList();
                return subs.Count == 1 && subs[0] is "tracking" or "sources" or "sourcestats" or "activity" or "clients"
                       && a.Where(x => x.StartsWith('-')).All(x => x is "-n" or "-c" or "-v");
            }
            case "ntpq":
                return a.All(x => x is "-p" or "-n" or "-pn" or "-np");
            case "ss":
                return !a.Any(x => ShortHas(x, "KD") || LongPrefix(x, "kill", "diag"));   // -K 소켓 종료, -D 파일로 덤프
            case "history":
                return false;   // 이 계정이 친 명령 기록 — 명령줄에 쓴 비밀번호·토큰이 남는다 (-c -d -w -a -r -n -s -p 는 기록 변경·파일 쓰기이기도 하다)
            case "sar":
                return !a.Any(x => ShortHas(x, "o"));   // -o 파일 쓰기
            case "file":
                return !a.Any(x => ShortHas(x, "C") || LongPrefix(x, "compile"));
            case "printf":
                return !a.Any(x => x.StartsWith("-v", StringComparison.Ordinal));   // -v 변수 대입 (PATH 등)
            case "ulimit":
                return a.All(x => x.StartsWith('-'));   // 값을 주면 한도 변경
            case "lastlog":
                return !a.Any(x => ShortHas(x, "CS") || LongPrefix(x, "clear", "set"));
            case "blkid":
                // -g 캐시 정리, -c <파일> 캐시 파일 지정 · -w <파일> 캐시 쓰기 (sudo blkid -c /etc/fstab 은 fstab 을 캐시로 덮어씀)
                return !a.Any(x => ShortHas(x, "gcw") || LongPrefix(x, "garbage-collect", "cache-file", "write-cache"));
            default:
                return true;
        }
    }

    // journalctl 은 조회 옵션 허용 목록 방식 (--cursor-file=경로 는 커서를 파일로 쓰고, --flush·--rotate·--vacuum-*·--sync·
    // --relinquish-var·--setup-keys·--update-catalog 등도 쓰기). 긴 옵션은 정확한 이름만 — 접두어 약어(--cursor-f 등)는 거부
    private static readonly HashSet<string> JournalLongFlags = new(StringComparer.Ordinal)
    {
        "no-pager", "follow", "reverse", "catalog", "pager-end", "list-boots", "disk-usage", "utc", "quiet", "dmesg", "all", "full",
        "no-full", "no-hostname", "merge", "system", "user", "fields",
    };

    private static readonly HashSet<string> JournalLongValue = new(StringComparer.Ordinal)
    {
        "unit", "user-unit", "since", "until", "priority", "output", "grep", "identifier", "output-fields", "field", "facility",
    };

    /// <summary>선택 인자 (--lines[=N], --boot[=ID]). 값은 '=' 로만 붙는다고 보고 다음 토큰은 소비하지 않는다</summary>
    private static readonly HashSet<string> JournalLongOptional = new(StringComparer.Ordinal) { "lines", "boot" };

    private const string JournalShortFlags = "xefrqkalmN";
    private const string JournalShortValue = "upogtSUF";

    private static bool JournalArgsOk(List<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            // 일치 조건(FIELD=값, 실행 파일 경로)과 -b -1 · -n -5 같은 음수 값
            if (!x.StartsWith('-') || Regex.IsMatch(x, @"^-\d+$")) continue;
            if (x == "--") return false;
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var name = x[2..];
                var eq = name.IndexOf('=');
                var hasValue = eq >= 0;
                if (hasValue) name = name[..eq];
                if (JournalLongFlags.Contains(name)) { if (hasValue) return false; continue; }
                if (JournalLongOptional.Contains(name)) continue;
                if (JournalLongValue.Contains(name))
                {
                    if (!hasValue) { if (i + 1 >= a.Count) return false; i++; }   // --since today
                    continue;
                }
                return false;
            }
            // 짧은 옵션 묶음 (-xeu nginx, -n50, -fu nginx)
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (JournalShortFlags.IndexOf(c) >= 0) continue;
                if (c is 'n' or 'b') break;   // 선택 인자: 묶음의 나머지가 값 (-n50, -b-1)
                if (JournalShortValue.IndexOf(c) >= 0)
                {
                    if (k == x.Length - 1) { if (i + 1 >= a.Count) return false; i++; }   // -u nginx (나머지가 있으면 그게 값: -unginx)
                    break;
                }
                return false;
            }
        }
        return true;
    }
}
