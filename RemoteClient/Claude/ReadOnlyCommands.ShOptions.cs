// sh 판정 보조 — 도구별 옵션 허용 목록. 여기 적힌 조회 옵션만 자동 승인하고, 모르는 옵션 · 다른 이름 · 약어는 승인 창으로 보낸다
// 막을 이름을 나열하면 같은 옵션의 다른 이름(pip --log = --local-log, --index-url = --pypi-url), 숨은 옵션(podman --memory-profile),
// 값이 생략되면 뜻이 바뀌는 옵션(xz --files 는 표준 입력에서 파일 이름을 읽는다)이 계속 빠진다
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>
    /// 한 도구의 조회 옵션. Flags · Values · Optional 은 짧은 옵션 글자(값 없음 · 값 필요 · 붙여 쓴 값만), Long* 은 긴 옵션의 정확한 이름.
    /// 값을 다음 낱말로 받을 때 그 낱말이 - 로 시작하면 거부한다: 판이나 하위 명령마다 값을 받는지가 다른 옵션(podman logs -n)이
    /// 뒤의 위험한 옵션을 값으로 숨기지 못하게. DashValue 는 값이 - 로 시작해도 되는 옵션(grep -e -x · ps --sort -rss)
    /// </summary>
    private sealed class OptSpec
    {
        public string Flags = "", Values = "", Optional = "";
        public string[] LongFlags = Array.Empty<string>(), LongValues = Array.Empty<string>(), LongOptional = Array.Empty<string>(), DashValue = Array.Empty<string>();
        public bool Complete;    // 그 도구의 긴 옵션을 (위험한 것까지 다른 검사가 보므로) 모두 적었다 → 하나로 정해지는 약어를 받아도 도구와 해석이 같다
        public bool BoolValue;   // Go pflag: 값 없는 긴 옵션에도 =true · =false 를 붙일 수 있다
    }

    private const string Digits = "0123456789";

    private static readonly OptSpec NoOptions = new();

    private static readonly OptSpec GrepOptions = new()
    {
        Flags = Digits + "EFGPivyxwcLloqsbHhnTuUZzaIrR", Values = "ABCDdmef",
        LongFlags = S("ignore-case no-ignore-case invert-match word-regexp line-regexp count files-with-matches files-without-match only-matching quiet silent " +
                      "no-messages with-filename no-filename line-number byte-offset initial-tab null null-data text recursive dereference-recursive " +
                      "basic-regexp extended-regexp fixed-strings perl-regexp no-group-separator line-buffered unix-byte-offsets binary"),
        LongValues = S("after-context before-context context max-count include exclude exclude-dir exclude-from directories devices label binary-files group-separator regexp file"),
        LongOptional = S("color colour"), DashValue = S("e regexp"), Complete = true,
    };

    private static readonly OptSpec HashOptions = new()
    {
        Flags = "btz", LongFlags = S("binary text tag zero"),
    };

    /// <summary>gzip · bzip2 계열의 풀어서 출력하기. 압축(-z) · 폴더 훑기(-r)는 뺐다</summary>
    private static readonly OptSpec ZcatOptions = new()
    {
        Flags = "cdfklnNqtv", LongFlags = S("force quiet verbose decompress uncompress stdout to-stdout keep list name no-name test"),
    };

    /// <summary>docker · podman (하위 명령 전체의 조회 옵션). logs 의 -f 처럼 하위 명령마다 다른 것은 ShArgsOk 가 더 본다</summary>
    private static readonly OptSpec DockerOptions = new()
    {
        BoolValue = true, Flags = "aqlstvpD", Values = "fnc",
        LongFlags = S("all quiet latest size no-trunc digests tree timestamps details no-stream verbose names no-color no-log-prefix services orphans external " +
                      "pod ns namespace noheading noheadings debug no-reset color history"),
        LongValues = S("filter format last since until tail sort status index protocol context connection"),
    };

    /// <summary>yum · dnf. -v/--verbose 는 없다: repolist 가 저장소 주소(baseurl — 사용자:토큰@ 이 들 수 있다)를 가리지 않고 낸다</summary>
    private static readonly OptSpec YumOptions = new()
    {
        Flags = "qC46h",
        LongFlags = S("quiet cacheonly installed available all extras updates upgrades obsoletes recent showduplicates security bugfix enhancement newpackage refresh enabled disabled autoremove"),
        LongValues = S("enablerepo disablerepo repo repoid exclude excludepkgs disableexcludes disableexcludepkgs advisory advisories cve cves bz bzs sec-severity secseverity color"),
    };

    private static readonly OptSpec AptOptions = new()
    {
        Flags = "qanfiv",
        LongFlags = S("quiet verbose autoremovable all-versions no-all-versions installed upgradable upgradeable manual-installed names-only full important recurse no-pre-depends no-depends " +
                      "no-recommends no-suggests no-conflicts no-breaks no-replaces no-enhances"),
    };

    /// <summary>pip list · show. 편집 모드 설치(-e/--editable)와 자세히 보기(-v/--verbose)는 저장소 주소를 낼 수 있어 없다</summary>
    private static readonly OptSpec PipOptions = new()
    {
        Flags = "oulqh",
        LongFlags = S("outdated uptodate local user pre not-required exclude-editable include-editable all files quiet isolated no-index no-color no-input " +
                      "no-cache-dir disable-pip-version-check no-python-version-warning require-virtualenv"),
        LongValues = S("format exclude"),
    };

    /// <summary>hostnamectl · timedatectl · localectl · loginctl</summary>
    private static readonly OptSpec CtlOptions = new()
    {
        Flags = "alj", Values = "pno",
        LongFlags = S("no-pager all full static transient pretty value no-ask-password no-legend"), LongValues = S("property lines output json"),
    };

    private static readonly OptSpec KubectlOptions = new()
    {
        BoolValue = true, Flags = "ARpqh", Values = "nlLocv",
        LongFlags = S("all-namespaces recursive previous no-headers show-labels show-kind show-managed-fields ignore-not-found timestamps all-containers all-pods prefix " +
                      "ignore-errors namespaced cached client short containers sum show-capacity use-protocol-buffers show-events quiet list server-print " +
                      "match-server-version warnings-as-errors"),
        LongValues = S("namespace selector label-columns output container v context cluster user sort-by field-selector chunk-size request-timeout subresource " +
                       "tail since since-time limit-bytes max-log-requests pod-running-timeout api-group api-version verbs categories for types"),
    };

    private static readonly OptSpec LastOptions = new()
    {
        Flags = Digits + "adFiRwx", Values = "nfpst",
        LongFlags = S("hostlast dns fulltimes ip nohostname fullnames system"), LongValues = S("limit file present since until time-format"),
    };

    /// <summary>도구별 조회 옵션. --help · --version 은 모두에 허용한다. 옵션을 넓힐 때는 파일 쓰기 · 접속 · 목록을 표준 입력이나 파일에서 읽기 · 자동 응답 · 끝나지 않음이 아닌지 본다</summary>
    private static readonly Dictionary<string, OptSpec> ShOptions = new(StringComparer.Ordinal)
    {
        ["ls"] = LsOptions(), ["ll"] = LsOptions(),
        ["cat"] = new() { Flags = "AbeEnstTuv", LongFlags = S("show-all number-nonblank show-ends number squeeze-blank show-tabs show-nonprinting") },
        ["tac"] = new() { Flags = "br", Values = "s", LongFlags = S("before regex"), LongValues = S("separator") },
        ["head"] = new() { Flags = Digits + "qvz", Values = "nc", LongFlags = S("quiet silent verbose zero-terminated"), LongValues = S("lines bytes") },
        ["tail"] = new() { Flags = Digits + "qvzr", Values = "ncs", LongFlags = S("quiet silent verbose zero-terminated"), LongValues = S("lines bytes sleep-interval pid max-unchanged-stats") },
        ["grep"] = GrepOptions, ["egrep"] = GrepOptions, ["fgrep"] = GrepOptions, ["zgrep"] = GrepOptions,
        ["zcat"] = ZcatOptions,
        ["bzcat"] = new() { Flags = "cdfkqstv", LongFlags = S("force quiet verbose decompress stdout keep small test") },
        // --files · --files0 는 값이 없으면 표준 입력에서 파일 이름을 읽고, -f 는 xz 가 아닌 파일을 그대로 출력한다 (echo /etc/shadow | xzcat -f --files)
        ["xzcat"] = new()
        {
            Flags = "cdfkqvtl", Values = "TM", LongFlags = S("force quiet verbose decompress uncompress stdout to-stdout keep test list robot no-warn single-stream ignore-check"),
            LongValues = S("threads memlimit memory memlimit-decompress"),
        },
        ["wc"] = new() { Flags = "cmlLw", LongFlags = S("bytes chars lines max-line-length words"), LongValues = S("total") },
        ["cut"] = new() { Flags = "nsz", Values = "dfcb", LongFlags = S("only-delimited complement zero-terminated"), LongValues = S("delimiter fields characters bytes output-delimiter") },
        ["tr"] = new() { Flags = "cCdst", LongFlags = S("complement delete squeeze-repeats truncate-set1") },
        ["column"] = new()
        {
            Flags = "txeLJd", Values = "cHlNoORsTWEipr", LongFlags = S("table json fillrows keep-empty-lines table-noheadings table-header-repeat"),
            LongValues = S("output-width table-hide table-right table-name table-columns table-wrap table-order table-truncate table-noextreme output-separator separator table-limit tree tree-id tree-parent"),
        },
        ["nl"] = new()
        {
            Flags = "p", Values = "bdfhilnsvw", LongFlags = S("no-renumber"),
            LongValues = S("body-numbering section-delimiter footer-numbering header-numbering line-increment join-blank-lines number-format number-separator starting-line-number number-width"),
        },
        ["rev"] = NoOptions,
        ["fold"] = new() { Flags = Digits + "bcs", Values = "w", LongFlags = S("bytes characters spaces"), LongValues = S("width") },
        // -l/--paginate 는 pr 을 실행한다
        ["diff"] = new()
        {
            Flags = Digits + "abBcdeEiNnpPqrstTuvwyZ", Values = "CDFILSUWXx",
            LongFlags = S("brief report-identical-files new-file unidirectional-new-file text ignore-case ignore-tab-expansion ignore-trailing-space ignore-space-change " +
                          "ignore-all-space ignore-blank-lines ignore-file-name-case no-ignore-file-name-case strip-trailing-cr side-by-side left-column suppress-common-lines minimal " +
                          "speed-large-files expand-tabs initial-tab recursive no-dereference normal ed rcs show-c-function suppress-blank-empty"),
            LongValues = S("show-function-line ifdef width exclude exclude-from starting-file from-file to-file label ignore-matching-lines horizon-lines tabsize line-format old-line-format " +
                           "new-line-format unchanged-line-format old-group-format new-group-format unchanged-group-format changed-group-format"),
            LongOptional = S("unified context color"),
        },
        ["cmp"] = new() { Flags = "bls", Values = "ni", LongFlags = S("print-bytes verbose quiet silent"), LongValues = S("ignore-initial bytes") },
        ["df"] = new()
        {
            Flags = "ahHiklPTvm", Values = "Btx", LongFlags = S("all human-readable si inodes kibibytes local portability print-type no-sync total"),
            LongValues = S("type exclude-type block-size"), LongOptional = S("output"),
        },
        ["du"] = new()
        {
            Flags = "0abcDHhkLlmPSsx", Values = "BdtX",
            LongFlags = S("all apparent-size bytes total dereference dereference-args human-readable si count-links null no-dereference separate-dirs summarize one-file-system inodes"),
            LongValues = S("block-size max-depth threshold exclude exclude-from time-style"), LongOptional = S("time"),
        },
        ["uptime"] = new() { Flags = "psh", LongFlags = S("pretty since") },
        ["uname"] = new()
        {
            Flags = "asnrvmpio", LongFlags = S("all kernel-name nodename kernel-release kernel-version machine processor hardware-platform operating-system"),
        },
        ["whoami"] = NoOptions, ["groups"] = NoOptions, ["lsmod"] = NoOptions, ["getenforce"] = NoOptions,
        ["id"] = new() { Flags = "agGnruzZ", LongFlags = S("context group groups name real user zero") },
        ["ps"] = new()
        {
            Flags = "AacdefFHjlLmMNPTVwyZx", Values = "CgGoOpqstuU",
            LongFlags = S("forest headers headings deselect cumulative context no-headers no-heading no-headings no-header noheader noheaders noheading noheadings"),
            LongValues = S("sort format pid ppid quick-pid tty sid user User group Group cols columns lines rows width date-format"), DashValue = S("sort"),
        },
        ["pgrep"] = new()
        {
            Flags = "lavxfcnoiwLA", Values = "dgGPstuUFrO", LongFlags = S("list-name list-full full inverse newest oldest exact ignore-case count lightweight logpidfile ignore-ancestors"),
            LongValues = S("delimiter pgroup group parent session terminal euid uid pidfile runstates older ns nslist cgroup"),
        },
        ["pidof"] = new() { Flags = "cnqswxz", Values = "oSd", LongFlags = S("single-shot check-root with-workers"), LongValues = S("omit-pid separator") },
        ["pstree"] = new()
        {
            Flags = "aAcGhlnpSsTtUuVgZ", Values = "HN",
            LongFlags = S("arguments ascii compact-not highlight-all long numeric-sort show-pids show-pgids show-parents ns-changes thread-names hide-threads uid-changes unicode vt100 security-context"),
            LongValues = S("highlight-pid ns-sort"),
        },
        ["netstat"] = new()
        {
            Flags = "aegilMnNoprstuvwxWFCSU46", Values = "AI",
            LongFlags = S("all listening numeric numeric-hosts numeric-ports numeric-users symbolic programs route groups interfaces masquerade statistics tcp udp udplite sctp raw unix " +
                          "extend verbose wide timers fib cache context inet inet6 ip"),
            LongValues = S("protocol"),
        },
        // -K 소켓 종료 · -D 파일로 덤프 · -E 끝없이 지켜봄 · -N 이름 공간 바꾸기(마운트) · -F 조건 파일은 없다
        // -i · -m 은 root 에게 TCP-MD5 비밀번호(md5keys:)를 찍는다. -e 도 연결 속 정보라 함께 뺐다
        ["ss"] = new()
        {
            Flags = "nrlaBopsbTtudwxS0460ZzMOQHh", Values = "fA",
            LongFlags = S("numeric resolve listening all bound-inactive options processes threads summary tos cgroup tcp mptcp sctp udp dccp raw unix tipc vsock xdp packet " +
                          "ipv4 ipv6 oneline no-header no-queues context contexts tipcinfo inet-sockopt bpf"),
            LongValues = S("family query socket"),
        },
        ["lsblk"] = new()
        {
            Flags = "aAbdDfiJlmMnNOpPrsStTvz", Values = "eIowxE",
            LongFlags = S("all bytes nodeps discard fs ascii json list merge perms noheadings noempty output-all paths pairs raw inverse scsi nvme virtio topology zoned"),
            LongValues = S("exclude include output sort width dedup"), LongOptional = S("tree"),
        },
        ["blkid"] = new()
        {
            Flags = "diklpD", Values = "ostunLUOS", LongFlags = S("list-filesystems list-one probe info no-encoding no-part-details"),
            LongValues = S("label uuid output match-tag match-token match-types usages size offset"),
        },
        ["which"] = new() { Flags = "as", LongFlags = S("all skip-alias skip-functions skip-dot skip-tilde show-dot show-tilde") },
        ["whereis"] = new() { Flags = "bmsuglfBMS" },
        ["type"] = new() { Flags = "afptP" },
        ["stat"] = new() { Flags = "LftZ", Values = "c", LongFlags = S("dereference file-system terse context"), LongValues = S("format printf cached") },
        ["w"] = new() { Flags = "husfoip", LongFlags = S("no-header no-current short from old-style ip-addr pids") },
        ["who"] = new()
        {
            Flags = "abdHlmpqrstTuw", LongFlags = S("all boot dead heading login process count runlevel short time users mesg message writable ips"),
        },
        ["last"] = LastOptions, ["lastb"] = LastOptions,
        // -C · -S 기록 바꾸기, -R/--root 다른 루트. lastlog2 의 -i 가져오기 · -r 이름 바꾸기 · -d 데이터베이스 지정도 없다
        ["lastlog"] = new() { Flags = "h", Values = "btu", LongValues = S("before time user") },
        ["nproc"] = new() { LongFlags = S("all"), LongValues = S("ignore") },
        ["lscpu"] = new()
        {
            Flags = "abcJBryx", Optional = "Cep", LongFlags = S("all online offline bytes json hex physical output-all raw"), LongOptional = S("caches extended parse hierarchic"),
        },
        ["lsmem"] = new() { Flags = "abJnPr", Values = "oS", LongFlags = S("all bytes json noheadings output-all pairs raw"), LongValues = S("output split"), LongOptional = S("summary") },
        ["lsusb"] = new() { Flags = "vtV", Values = "sd", LongFlags = S("verbose tree") },   // -D 는 장치 파일을 연다
        ["getent"] = new() { Flags = "iA", Values = "s", LongFlags = S("no-idn no-addrconfig"), LongValues = S("service") },
        ["pwd"] = new() { Flags = "LP", LongFlags = S("logical physical") },
        ["cd"] = new() { Flags = "LPe@" },
        ["basename"] = new() { Flags = "az", Values = "s", LongFlags = S("multiple zero"), LongValues = S("suffix") },
        ["dirname"] = new() { Flags = "z", LongFlags = S("zero") },
        ["realpath"] = new()
        {
            Flags = "emLPqsz", LongFlags = S("canonicalize-existing canonicalize-missing logical physical quiet strip no-symlinks zero"), LongValues = S("relative-to relative-base"),
        },
        ["readlink"] = new() { Flags = "femnqsvz", LongFlags = S("canonicalize canonicalize-existing canonicalize-missing no-newline quiet silent verbose zero") },
        ["md5sum"] = HashOptions, ["sha1sum"] = HashOptions, ["sha256sum"] = HashOptions, ["sha512sum"] = HashOptions,
        ["cksum"] = new() { Flags = "z", Values = "al", LongFlags = S("untagged tag raw base64 zero"), LongValues = S("algorithm length") },
        ["sestatus"] = new() { Flags = "vb" },
        ["tty"] = new() { Flags = "s", LongFlags = S("silent quiet") },
        ["locale"] = new() { Flags = "acmkv", LongFlags = S("all-locales charmaps category-name keyword-name verbose") },
        ["uniq"] = new()
        {
            Flags = Digits + "cdDuiz", Values = "fsw", LongFlags = S("count repeated unique ignore-case zero-terminated"),
            LongValues = S("skip-fields skip-chars check-chars"), LongOptional = S("group all-repeated"),
        },
        ["base64"] = new() { Flags = "dDi", Values = "w", LongFlags = S("decode ignore-garbage"), LongValues = S("wrap") },
        ["numfmt"] = new()
        {
            Flags = "z", Values = "d", LongFlags = S("debug grouping zero-terminated"),
            LongValues = S("delimiter field format from from-unit padding round suffix to to-unit invalid"), LongOptional = S("header"),
        },
        ["clear"] = new() { Flags = "x" },
        // --files0-from 은 파일 이름 목록, --random-source 는 임의 파일을 읽는다. -T 의 폴더는 ShArgsOk 가 본다
        ["sort"] = new()
        {
            Flags = "bdfgihMnRrVcCmsuz", Values = "ktST",
            LongFlags = S("reverse numeric-sort unique ignore-case human-numeric-sort version-sort general-numeric-sort month-sort random-sort stable merge dictionary-order " +
                          "ignore-leading-blanks ignore-nonprinting zero-terminated debug"),
            LongValues = S("key field-separator buffer-size parallel batch-size sort temporary-directory"), LongOptional = S("check"),
        },
        ["dmesg"] = new()
        {
            Flags = "HkrTtuxedJLPS", Values = "flFs",
            LongFlags = S("human kernel raw ctime notime userspace decode reltime show-delta json nopager force-prefix syslog noescape"),
            LongValues = S("facility level buffer-size time-format since until file"), LongOptional = S("color"),
        },
        // -m 매직 파일 · -f 목록 파일 · -C 컴파일 · -p 시각 보존 · -S 샌드박스 끄기는 없다
        ["file"] = new() { Flags = "biLhzsk", LongFlags = S("mime mime-type mime-encoding brief dereference no-dereference uncompress special-files keep-going") },
        // -p/--poll 은 끝없이 지켜보고, -F/--tab-file · -s/--fstab · -m/--mtab 는 파일을 읽으며, -x/--verify · -w/--timeout 도 없다
        ["findmnt"] = new()
        {
            Flags = "AabCcDefiJlnPrRUuvyk", Values = "dOoSTtN",
            LongFlags = S("all ascii bytes nocanonicalize canonicalize df evaluate first-only invert json list noheadings output-all pairs raw submounts uniq notruncate " +
                          "nofsroot shadowed kernel real pseudo"),
            LongValues = S("direction options output source target types task"),
        },
        ["arp"] = new() { Flags = "anev", Values = "iHt", LongFlags = S("all numeric verbose"), LongValues = S("device hw-type") },
        ["dpkg-query"] = new()
        {
            Flags = "lWsLSp", Values = "f", LongFlags = S("list show status listfiles search print-avail no-pager"), LongValues = S("showformat"),
        },
        // --image · --root 는 다른 디스크 이미지 · 루트를 붙여 읽는다. show 는 SystemctlShowOk 가 더 좁게 본다
        ["systemctl"] = new()
        {
            Flags = "alqr", Values = "tnop",
            LongFlags = S("no-pager all full failed user system no-legend plain quiet recursive reverse after before with-dependencies show-types value no-ask-password"),
            LongValues = S("type state output lines property legend timestamp"),
        },
        ["hostnamectl"] = CtlOptions, ["timedatectl"] = CtlOptions, ["localectl"] = CtlOptions, ["loginctl"] = CtlOptions,
        ["docker"] = DockerOptions, ["podman"] = DockerOptions,
        ["kubectl"] = KubectlOptions,
        ["yum"] = YumOptions, ["dnf"] = YumOptions,
        ["apt"] = AptOptions, ["apt-cache"] = AptOptions,
        ["pip"] = PipOptions, ["pip3"] = PipOptions,
    };

    private static OptSpec LsOptions() => new()
    {
        Flags = "aAbBcCdfFgGhHiklLmnNopqQrRsStuUvxXZ1", Values = "ITw",
        LongFlags = S("all almost-all author escape ignore-backups directory file-type full-time group-directories-first no-group human-readable si dereference " +
                      "dereference-command-line dereference-command-line-symlink-to-dir inode kibibytes numeric-uid-gid literal hide-control-chars show-control-chars quote-name reverse " +
                      "recursive size context zero"),
        LongValues = S("block-size format hide indicator-style ignore quoting-style sort time time-style tabsize width"), LongOptional = S("color classify hyperlink"),
    };

    /// <summary>
    /// 옵션을 자기 검사(ShArgsOk 의 갈래)가 허용 목록으로 보는 명령과, 어떤 인자도 옵션으로 뜻이 없는 명령(echo · true · false).
    /// 값의 범위 · 개수 · 순서까지 봐야 하거나(ping · top · seq · date) 문법이 getopt 가 아닌(lsof 의 + · dig · ip · find) 것만 여기 둔다.
    /// 자기 검사도 모르는 낱말은 거부해야 한다 — 위험한 옵션만 나열하면 안 된다 (lsof 가 그래서 +m 을 놓쳤다)
    /// </summary>
    private static readonly HashSet<string> ShOwnOptionCheck = new(StringComparer.Ordinal)
    {
        "echo", "true", "false", "test", "[", "printf", "ulimit", "sleep", "seq", "command", "arch", "history", "printenv", "crontab",
        "awk", "gawk", "mawk", "jq", "find", "lsof", "mount", "swapon", "free", "date", "hostname", "top",
        "vmstat", "iostat", "mpstat", "sar", "pidstat", "lsb_release", "sysctl", "lspci", "ethtool", "chronyc", "ntpq",
        "ping", "traceroute", "tracepath", "nslookup", "dig", "host", "route", "ifconfig", "ip", "service", "rpm", "dpkg", "journalctl",
    };

    /// <summary>모든 옵션이 그 도구의 허용 목록에 있다. 긴 옵션은 정확한 이름만 (약어는 판마다 다른 옵션이 될 수 있다). 표에도 자기 검사 목록에도 없는 명령은 false.
    /// operands 는 도구가 옵션도 옵션 값도 아니라고 읽는 낱말이다 — 대상을 보는 검사는 a 를 다시 해석하지 말고 이것을 쓴다
    /// (arp -it 이름 의 이름, -- 뒤의 -이름 을 놓치지 않게). 자기 검사를 하는 명령은 빈 목록</summary>
    private static bool ShOptionsOk(string cmd, List<string> a, out List<string> operands)
    {
        operands = new List<string>();
        if (!ShOptions.TryGetValue(cmd, out var sp)) return ShOwnOptionCheck.Contains(cmd);
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { operands.Add(x); continue; }
            if (x == "--") { operands.AddRange(a.Skip(i + 1)); return true; }
            if (x[1] == '-')
            {
                var eq = x.IndexOf('=');
                var name = eq < 0 ? x[2..] : x[2..eq];
                if (sp.Complete) name = UniqueLong(sp, name);
                if (sp.LongOptional.Contains(name)) continue;
                if (sp.LongFlags.Contains(name) || name is "help" or "version")
                {
                    if (eq >= 0 && !(sp.BoolValue && x[(eq + 1)..] is "true" or "false")) return false;
                    continue;
                }
                if (!sp.LongValues.Contains(name)) return false;
                if (eq < 0 && !SeparateValueOk(a, ++i, sp.DashValue.Contains(name))) return false;
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (sp.Flags.Contains(c)) continue;
                if (sp.Optional.Contains(c)) break;
                if (!sp.Values.Contains(c)) return false;
                if (k == x.Length - 1 && !SeparateValueOk(a, ++i, sp.DashValue.Contains(c.ToString()))) return false;
                break;
            }
        }
        return true;
    }

    /// <summary>정확한 이름이 아니면서 하나로만 정해지는 약어(grep --inc=)를 전체 이름으로</summary>
    private static string UniqueLong(OptSpec sp, string name)
    {
        var all = sp.LongFlags.Concat(sp.LongValues).Concat(sp.LongOptional).ToList();
        if (all.Contains(name)) return name;
        var hits = all.Where(n => n.StartsWith(name, StringComparison.Ordinal)).ToList();
        return hits.Count == 1 ? hits[0] : name;
    }

    /// <summary>다음 낱말로 준 값: 있어야 하고, 옵션처럼 보이면(음수 · - 하나는 제외) 안 된다</summary>
    private static bool SeparateValueOk(List<string> a, int i, bool dashOk) =>
        i < a.Count && (dashOk || a[i].Length < 2 || a[i][0] != '-' || char.IsAsciiDigit(a[i][1]));

    // ================================================================ find

    private static readonly HashSet<string> FindFlags = new(StringComparer.Ordinal)
    {
        "-L", "-H", "-P", "-E", "-x", "-s", "-d", "-O0", "-O1", "-O2", "-O3", "-depth", "-mount", "-xdev", "-noleaf", "-daystart", "-follow", "-warn", "-nowarn",
        "-ignore_readdir_race", "-noignore_readdir_race", "-empty", "-nouser", "-nogroup", "-readable", "-writable", "-executable", "-true", "-false",
        "-prune", "-quit", "-print", "-print0", "-ls", "-a", "-and", "-o", "-or", "-not", "-help", "--help", "-version", "--version",
    };

    private static readonly HashSet<string> FindValues = new(StringComparer.Ordinal)
    {
        "-name", "-iname", "-path", "-ipath", "-wholename", "-iwholename", "-lname", "-ilname", "-regex", "-iregex", "-regextype", "-type", "-xtype", "-size", "-perm",
        "-mtime", "-mmin", "-atime", "-amin", "-ctime", "-cmin", "-used", "-newer", "-anewer", "-cnewer", "-user", "-group", "-uid", "-gid", "-links", "-inum",
        "-samefile", "-fstype", "-context", "-maxdepth", "-mindepth", "-printf",
    };

    /// <summary>
    /// date -d · find -newerXt 의 날짜 글자: 숫자 · 영문 · : - + @ · 공백만. 맨 앞의 TZ="경로" 는 그 파일을 연다
    /// (TZ="/dev/watchdog" 은 재부팅, /net/… 은 접속) → = · 따옴표 · / 가 든 것은 승인 창으로
    /// </summary>
    private static readonly Regex DateTextRx = new(@"^[A-Za-z0-9:+@ -]*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>find: 아는 조건만. 실행(-exec · -ok) · 삭제 · 파일 쓰기(-fprint*) · 목록 파일(-files0-from)과 새 판의 모르는 조건은 거부. 값은 - 로 시작할 수 있다(-mtime -1)</summary>
    private static bool ShFindOk(List<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-' || FindFlags.Contains(x)) continue;
            if (!FindValues.Contains(x) && !(x.Length == 8 && x.StartsWith("-newer", StringComparison.Ordinal) && "aBcm".Contains(x[6]) && "aBcmt".Contains(x[7]))) return false;
            if (++i >= a.Count) return false;
            if (x.Length == 8 && x.StartsWith("-newer", StringComparison.Ordinal) && x[7] == 't' && !DateTextRx.IsMatch(a[i])) return false;
        }
        return true;
    }
}
