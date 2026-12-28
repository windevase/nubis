// 파일 내용을 읽는 명령의 "허용 위치" 판정 — 비밀 경로 거부 목록(Secrets.cs) 위에 더하는 두 번째 방어선
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ 허용 위치 (자동 승인)
    //
    // 비밀 경로 거부 목록만으로는 /proc/1234/env* · /home/u/.aw?/credentials · 8.3 짧은 이름 같은 우회를 다 막지 못했다.
    // 그래서 자동 승인(run_command 읽기 전용)에서 "파일 내용을 읽는 명령"(cat · head · grep · type · Get-Content · findstr …)의 파일 인자는
    //   ① 비밀 경로가 아니고(Secrets.cs)  ② 아래 허용 위치 안일 때만 통과시킨다. 둘 중 하나라도 아니면 승인 창으로 보낸다(= false).
    // 이름 · 크기 · 해시 · 존재만 보는 메타 명령(ls · stat · wc · find …)은 대상이 아니다 (단 file -f · wc/du --files0-from · find -files0-from 은 파일 내용을 읽는다).
    // 경로 판정은 문자열 기준이다 — 심볼릭 링크 · 마운트는 알 수 없다 (커널이 링크를 만드는 /sys · /proc 안의 .. 만 따로 거부: ClimbsInKernelFs). 와일드카드는 마지막 구성 요소에서만 허용한다.

    private const RegexOptions ReadOpts = RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>로그 형태 파일 이름: *.log · *.log.N · *.log.gz · *.log.N.gz · *.out · *.err (catalina.out 포함)</summary>
    private static readonly Regex LogNameRx = new(@"(?:\.log(?:\.[0-9]+)?(?:\.gz)?|\.out|\.err)$", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>
    /// Linux 로그 형태 파일 이름: *.log · *.log.N · *.log.gz · *.log.N.gz · logrotate dateext(*.log-YYYYMMDD[.gz] · *.log.YYYY-MM-DD[.gz]) · catalina.out · nohup.out.
    /// 일반 *.out · *.err 는 로그가 아닌 프로그램 출력일 수 있어 뺐다
    /// </summary>
    private static readonly Regex LinuxLogNameRx = new(
        @"^(?:.*\.log(?:\.[0-9]+)?(?:\.gz)?|.*\.log-[0-9]{8}(?:\.gz)?|.*\.log\.[0-9]{4}-[0-9]{2}-[0-9]{2}(?:\.gz)?|catalina\.out|nohup\.out)$",
        ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>
    /// Linux 에서 정확히 이 경로(또는 이 모양)만 허용하는 목록 (대소문자 구분). 본문에 비밀이 적힐 수 있는 설정 파일은 넣지 않는다:
    /// apt/sources.list · yum.repos.d(주소 속 계정 · 토큰) · nginx · httpd(Authorization 헤더 · LDAP 비밀번호 · SetEnv) · logrotate.d · cron(스크립트) ·
    /// sysctl.conf(stable_secret · tcp_fastopen_key) · ssh_config(ProxyCommand · SetEnv) · environment · default · sysconfig · fstab · pip.conf · npmrc · wgetrc · curlrc
    /// </summary>
    private static readonly Regex LinuxFixedRx = new("^(?:" + string.Join("|", new[]
    {
        @"/proc/(?:cpuinfo|meminfo|loadavg|uptime|version|mounts|partitions|stat|vmstat|diskstats|swaps|filesystems|mdstat|interrupts|softirqs)",
        @"/proc/net/(?:dev|tcp6?|udp6?|route|arp|sockstat)",
        @"/proc/net/bonding/[^/]+",
        @"/proc/sys/kernel/hostname", @"/proc/sys/fs/file-nr",
        @"/proc/pressure/[^/]+",
        @"/proc/self/(?:status|limits)",
        @"/proc/[0-9]+/(?:status|limits|cmdline|stat|io)",
        @"/etc/(?:os-release|[a-z][a-z0-9-]*-release|debian_version|issue|issue\.net|hostname|hosts|resolv\.conf|" +
            @"nsswitch\.conf|timezone|passwd|group|services|protocols|shells|motd|machine-id|selinux/config)",
        @"/etc/\*-?release",   // 이 글롭 글자 그대로만: cat /etc/*release · /etc/*-release (배포판 정보 파일들)
        @"/etc/ssh/sshd_config", @"/etc/security/limits\.conf",
    }) + ")$", ReadOpts);

    /// <summary>/proc/sys 의 메모리 · 네트워크 · 파일 시스템 설정값 (와일드카드 없이, 비밀 키 제외 — SysctlNameOk)</summary>
    private static readonly Regex ProcSysRx = new(@"^/proc/sys/((?:vm|net|fs)/[A-Za-z0-9_./-]+)$", ReadOpts);

    /// <summary>/sys 안의 비밀 파일 이름: iSCSI CHAP 비밀번호(…/password · password_in) · NVMe 인증 키(dhchap_secret)</summary>
    private static readonly Regex SysSecretNameRx = new(@"passw|passphrase|secret|_key$|chap", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>위의 파일이 들어 있는 폴더 (…/iscsi_session/session1 · …/nvme/nvme0) — 이 안의 와일드카드는 거부</summary>
    private static readonly Regex SysSecretDirRx = new(@"/(?:session|connection|nvme|host)[0-9]+$", ReadOpts);

    /// <summary>
    /// /var/log 안에 있지만 로그가 아니라 설정 · 비밀값 파일인 이름 (config.yml · credentials.json · dump.sql.gz · token). 로그 형태 이름(password-reset.log)은 해당 없다.
    /// 로그 내용에 찍힌 비밀(cloud-init-output.log 의 초기 비밀번호 등)은 이름으로 알 수 없다 — docs/guide 의 한계
    /// </summary>
    private static readonly Regex VarLogNotLogRx = new(
        @"^(?:.*\.(?:ya?ml|sql|dump|conf|cnf|cfg|ini|env|properties|toml)|(?:.*[._-])?(?:tokens?|credentials?|secrets?|passwords?|passwd|passphrase|api[_-]?key|private[_-]?key|kubeconfig|user-data)(?:\.(?:json|txt|xml))?" +
        @"|(?:.*[._-])?(?:config|settings)\.(?:json|xml))(?:\.(?:gz|bz2|xz|bak|old|orig|save|[0-9]+))*$", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>와일드카드가 위의 이름으로 펼쳐질 수 있는지 보는 표본 (글자가 하나라도 든 와일드카드만: config.* · cred*)</summary>
    private static readonly string[] VarLogNotLogSamples =
        { "config.yml", "config.yaml", "config.json", "credentials", "credentials.json", "secrets.json", "secret", "token", "dump.sql", "password", "user-data" };

    /// <summary>설치 기록 폴더: 자동 설치 응답 파일(계정 해시 · 키)이 함께 있다 (autoinstall-user-data). 그 안의 *.log 는 로그 이름 규칙으로 허용된다</summary>
    private static bool VarLogNotLog(string n)
    {
        if (n == "/var/log/installer" || n.StartsWith("/var/log/installer/", StringComparison.Ordinal)) return true;
        var last = n[(n.LastIndexOf('/') + 1)..];
        if (VarLogNotLogRx.IsMatch(last)) return true;   // *.yml 처럼 끝이 정해진 와일드카드 포함
        if (last.IndexOfAny(GlobChars) < 0 || !last.Any(char.IsAsciiLetterOrDigit)) return false;
        var rx = new Regex("^" + GlobToRegex(last) + "$", RegexOptions.CultureInvariant);
        return VarLogNotLogSamples.Any(rx.IsMatch);
    }

    private static readonly Regex SysExcludedRx = new(@"^/sys/(?:firmware|kernel/(?:debug|security|config))(?:/|$)", ReadOpts);

    /// <summary>
    /// 정규화한 경로에서 와일드카드는 마지막 구성 요소에만 있고, 그 이름이 . · .. 와 겹치지 않는다
    /// (.* 는 오래된 bash 에서 .. 로 펼쳐져 위 폴더를 훑는다. 맨 앞이 . · [ 인 이름만 본다)
    /// </summary>
    private static bool GlobShapeOk(string n)
    {
        if (n.IndexOfAny(GlobChars) < 0) return true;
        var slash = n.LastIndexOf('/');
        if (slash >= 0 && n[..slash].IndexOfAny(GlobChars) >= 0) return false;
        var last = n[(slash + 1)..];
        if (last.Length == 0 || (last[0] != '.' && last[0] != '[')) return true;   // 맨 앞이 와일드카드 · 글자면 . · .. 로 펼쳐지지 않는다 (* 는 점 파일을 건너뛴다)
        var rx = new Regex("^" + GlobToRegex(last) + "$", RegexOptions.CultureInvariant);
        return !rx.IsMatch("..") && !rx.IsMatch(".");
    }

    /// <summary>
    /// 접기 전 경로의 어느 조각이든 와일드카드가 .. 이나 . 로 펼쳐질 수 있다 (.? · .* · .[.]). dash 와 bash 5.1 이하는 실제로 펼친다 —
    /// NormalizeSecretPath 는 이것을 보통 이름으로 보고 뒤의 .. 과 함께 지워, /var/log/.?/../etc 를 /var/log/etc 로 읽는다 (실제로는 /etc).
    /// 접은 경로에는 흔적이 남지 않으므로 GlobShapeOk 와 따로 적힌 글자를 본다. 앞의 cd 폴더에는 와일드카드가 없다 (NextShCwd)
    /// </summary>
    private static bool GlobClimbs(string raw) => raw.IndexOfAny(GlobChars) >= 0 && raw.Split('/').Any(p =>
        p.Length > 0 && p[0] is '.' or '[' && p.IndexOfAny(GlobChars) >= 0 && (GlobMayBe(p, "..") || GlobMayBe(p, ".")));

    private static bool IsUnderVarLog(string n) => n == "/var/log" || n.StartsWith("/var/log/", StringComparison.Ordinal);

    private static bool LinuxLocationOk(string n)
    {
        if (IsUnderVarLog(n)) return !VarLogNotLog(n);
        if (LinuxFixedRx.IsMatch(n)) return true;
        if (ProcSysRx.Match(n) is { Success: true } sys) return SysctlNameOk(sys.Groups[1].Value.Replace('/', '.'));
        // /etc/ssl/certs 는 넣지 않는다: 레드햇 계열에서는 /etc/pki/tls/certs 의 링크고, 개인키와 인증서를 한 .pem 에 넣는 설치(vsftpd · stunnel · haproxy)가 흔하다
        if (n.StartsWith("/usr/share/doc/", StringComparison.Ordinal)) return true;
        if (!n.StartsWith("/sys/", StringComparison.Ordinal) || SysExcludedRx.IsMatch(n) || SysSecretNameRx.IsMatch(n[(n.LastIndexOf('/') + 1)..])) return false;
        if (n.IndexOfAny(GlobChars) >= 0)
        {
            if (SysSecretDirRx.IsMatch(n[..n.LastIndexOf('/')])) return false;
            // /sys/f* · /sys/kernel/d* 처럼 제외 폴더로 펼쳐질 수 있는 이름
            var slash = n.LastIndexOf('/');
            var rx = new Regex("^" + GlobToRegex(n[(slash + 1)..]) + "$", RegexOptions.CultureInvariant);
            var parent = n[..slash];
            if (parent == "/sys" && rx.IsMatch("firmware")) return false;
            if (parent == "/sys/kernel" && (rx.IsMatch("debug") || rx.IsMatch("security") || rx.IsMatch("config"))) return false;
        }
        return true;
    }

    /// <summary>Linux 경로를 모양(상대 → cwd 와 합침)에 맞게 다듬는다. cwd 는 앞의 cd 로 알아낸 절대 경로(모르면 null)</summary>
    private static string LinuxResolve(string raw, string? cwd)
    {
        // $HOME · ${HOME} 로 시작하면 ~ 와 같다. 그 밖의 $변수가 든 경로는 무엇이 될지 알 수 없다 — cwd 와 합치지 않고 거부("" = 알 수 없음)
        if (ExpandHomeVar(raw).Contains('$')) return "";
        var n = NormalizeSecretPath(raw, false);
        if (n.Length > 0 && !n.StartsWith('/') && cwd != null) n = NormalizeSecretPath(cwd + "/" + raw, false);
        return n;
    }

    /// <summary>
    /// Linux: 파일 내용을 읽어도 되는 위치인가. 비밀 경로가 아니고 (/var/log 하위 · 로그 형태 이름 · /proc · /sys · /etc · /usr/share/doc 의 지정 파일). 장치 · 끝나지 않는 파일(ReachesDevice)은 어디서든 아니다.
    /// 상대 경로와 ~ 아래는 로그 형태 이름만 (cd 가 절대 경로였으면 합쳐서 같은 규칙)
    /// </summary>
    internal static bool ReadAllowedLinux(string raw, string? cwd)
    {
        if (raw is "-" or "/dev/null") return true;   // 표준 입력 · 버리는 곳
        if (raw.Length == 0) return false;
        var n = LinuxResolve(raw, cwd);
        if (n.Length == 0 || SecretPathHit(n, windows: false) || !GlobShapeOk(n) || GlobClimbs(raw) || ReachesAutomount(raw, cwd)) return false;
        // 장치 · 끝나지 않는 파일(/sys/kernel/tracing/trace_pipe · trace_p*). sftp_read 는 명령 글자를 보는 규칙(EndlessSourceRx)을 거치지 않으므로 여기서 본다.
        // 링크 뒤의 .. 는 글자대로 접히지 않아 접기 전 경로도 본다
        if (n.StartsWith('/') && (ReachesDevice(n, quotedClose: true) || ReachesDevice(raw, cwd, quotedClose: true))) return false;
        if (n.StartsWith('/') && LinuxLocationOk(n) && !ClimbsInKernelFs(raw, cwd) &&
            !(cwd != null && cwd == _shCwd && ShCwdRetry() is { } retry && ClimbsInKernelFs(raw, retry))) return true;
        return LinuxLogNameRx.IsMatch(n[(n.LastIndexOf('/') + 1)..]);
    }

    /// <summary>
    /// 접기 전 경로가 /sys · /proc 안에서 .. 로 올라간다. 커널이 만든 링크를 지난 .. 는 글자대로 접히지 않아 허용 위치 밖으로 나갈 수 있다
    /// (/sys/class/net/lo/subsystem 은 /sys/class/net → 그 뒤의 ../../../opt/app/config.yml 은 /opt/app/config.yml)
    /// </summary>
    private static bool ClimbsInKernelFs(string raw, string? cwd)
    {
        var p = ExpandHomeVar(raw);
        if (p.StartsWith('~')) { var s = p.IndexOf('/'); p = "/home/u" + (s < 0 ? "" : p[s..]); }   // NormalizeSecretPath 와 같은 자리
        else if (!p.StartsWith('/') && cwd != null) p = cwd + "/" + p;
        var stack = new List<string>();
        foreach (var part in p.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (!GlobMayBe(part, "..")) { stack.Add(part); continue; }
            if (stack.Count == 0) continue;
            if (stack[0] is "sys" or "proc") return true;
            stack.RemoveAt(stack.Count - 1);
        }
        return false;
    }

    /// <summary>Linux 재귀 검색(grep -r · diff -r) 대상: /var/log 하위만</summary>
    private static bool RecursiveAllowedLinux(string raw, string? cwd)
    {
        var n = LinuxResolve(raw, cwd);
        return n.StartsWith('/') && IsUnderVarLog(n) && !SecretPathHit(n, windows: false) && GlobShapeOk(n) && !GlobClimbs(raw);
    }

    // ---------------------------------------------------------------- sh: 내용을 읽는 명령의 인자 분류

    /// <summary>한 명령이 받는 옵션 (값을 받는 옵션과 값이 경로인 옵션을 구분). 짧은 옵션은 글자 모음, 긴 옵션은 이름 목록(접두 약어 허용)</summary>
    private sealed class ReadSpec
    {
        public bool FirstIsPattern;                                 // 패턴 옵션이 없으면 첫 위치 인자는 검색어 · 프로그램 (grep · awk · jq)
        public string ShortValue = "", ShortPattern = "", ShortPathPattern = "", ShortPath = "", ShortRecursive = "";
        public bool DirRecurse;                                     // grep -d recurse · --directories=recurse
        public string[] LongValue = Array.Empty<string>(), LongValue2 = Array.Empty<string>(), LongPath2 = Array.Empty<string>(),
            LongPattern = Array.Empty<string>(), LongPathPattern = Array.Empty<string>(), LongPath = Array.Empty<string>(),
            LongRecursive = Array.Empty<string>(), LongFlag = Array.Empty<string>();
    }

    private static string[] S(string names) => names.Length == 0 ? Array.Empty<string>() : names.Split(' ');

    private static readonly ReadSpec GrepSpec = new()
    {
        FirstIsPattern = true, ShortValue = "ABCDdm", ShortPattern = "e", ShortPathPattern = "f", ShortRecursive = "rR", DirRecurse = true,
        LongValue = S("after-context before-context max-count include exclude exclude-dir directories devices label binary-files group-separator"),
        LongPattern = S("regexp"), LongPathPattern = S("file"), LongPath = S("exclude-from"), LongRecursive = S("recursive dereference-recursive"),
        LongFlag = S("context ignore-case no-ignore-case invert-match word-regexp line-regexp count files-with-matches files-without-match only-matching quiet silent " +
                     "no-messages with-filename no-filename line-number byte-offset initial-tab null null-data text basic-regexp extended-regexp fixed-strings " +
                     "perl-regexp no-group-separator line-buffered unix-byte-offsets binary color colour help version"),
    };

    private static readonly ReadSpec AwkSpec = new() { FirstIsPattern = true, ShortValue = "Fv", LongValue = S("field-separator assign") };

    private static readonly Dictionary<string, ReadSpec> ShReadSpecs = new(StringComparer.Ordinal)
    {
        ["grep"] = GrepSpec, ["egrep"] = GrepSpec, ["fgrep"] = GrepSpec, ["zgrep"] = GrepSpec,
        ["awk"] = AwkSpec, ["gawk"] = AwkSpec, ["mawk"] = AwkSpec,
        ["cat"] = new() { LongFlag = S("show-all number-nonblank show-ends number squeeze-blank show-tabs show-nonprinting") },
        ["tac"] = new() { ShortValue = "s", LongValue = S("separator"), LongFlag = S("before regex") },
        ["head"] = new() { ShortValue = "nc", LongValue = S("lines bytes"), LongFlag = S("quiet silent verbose zero-terminated") },
        ["tail"] = new()
        {
            ShortValue = "ncs", LongValue = S("lines bytes sleep-interval pid max-unchanged-stats"),
            LongFlag = S("follow retry quiet silent verbose zero-terminated"),
        },
        ["zcat"] = new() { LongFlag = S("force quiet verbose decompress stdout") },
        ["bzcat"] = new() { LongFlag = S("force quiet verbose decompress stdout") },
        ["xzcat"] = new() { LongFlag = S("force quiet verbose decompress stdout") },
        ["cut"] = new()
        {
            ShortValue = "dfcb", LongValue = S("delimiter fields characters bytes output-delimiter"), LongFlag = S("only-delimited complement zero-terminated"),
        },
        ["sort"] = new()
        {
            ShortValue = "ktST", LongValue = S("key field-separator buffer-size temporary-directory parallel batch-size sort"),
            LongPath = S("files0-from random-source"),
            LongFlag = S("reverse numeric-sort unique ignore-case human-numeric-sort version-sort general-numeric-sort month-sort random-sort stable merge " +
                         "check dictionary-order ignore-leading-blanks ignore-nonprinting zero-terminated debug"),
        },
        ["uniq"] = new()
        {
            ShortValue = "fsw", LongValue = S("skip-fields skip-chars check-chars"),
            LongFlag = S("count repeated unique ignore-case zero-terminated group all-repeated"),
        },
        ["fold"] = new() { ShortValue = "w", LongValue = S("width"), LongFlag = S("bytes spaces") },
        ["column"] = new()
        {
            // -n 은 util-linux 에서는 --table-name(값 받음), 구버전 BSD column 에서는 값 없는 플래그라 해석이 갈린다 → ShArgsOk 가 -n 을 거부한다
            ShortValue = "cHlNoORsTW",
            LongValue = S("output-width table-hide table-right table-name table-columns table-wrap table-order table-truncate output-separator separator table-limit tree-id tree-parent"),
            LongFlag = S("table json fillrows keep-empty-lines table-noheadings table-noextreme tree help version"),
        },
        ["nl"] = new()
        {
            ShortValue = "bdfhilnsvw",
            LongValue = S("body-numbering section-delimiter footer-numbering header-numbering line-increment join-blank-lines number-format number-separator starting-line-number number-width"),
            LongFlag = S("no-renumber"),
        },
        ["rev"] = new(),
        ["diff"] = new()
        {
            ShortValue = "UCFILWxD", ShortPath = "SX", ShortRecursive = "r", LongRecursive = S("recursive"),
            LongValue = S("show-function-line ifdef width exclude label ignore-matching-lines new-line-format old-line-format unchanged-line-format line-format horizon-lines tabsize"),
            LongPath = S("exclude-from starting-file from-file to-file"),
            LongFlag = S("unified context brief report-identical-files new-file text ignore-case ignore-space-change ignore-all-space ignore-blank-lines side-by-side minimal speed-large-files expand-tabs initial-tab"),
        },
        ["cmp"] = new() { ShortValue = "ni", LongValue = S("ignore-initial bytes"), LongFlag = S("print-bytes verbose quiet silent") },
        ["base64"] = new() { ShortValue = "w", LongValue = S("wrap"), LongFlag = S("decode ignore-garbage") },
        ["jq"] = new()
        {
            FirstIsPattern = true, ShortValue = "L", ShortPathPattern = "f",
            LongValue = S("indent library-path"), LongValue2 = S("arg argjson"), LongPath2 = S("slurpfile rawfile argfile"), LongPathPattern = S("from-file"),
            LongFlag = S("null-input raw-input slurp compact-output raw-output join-output ascii-output sort-keys color-output monochrome-output tab seq stream " +
                         "unbuffered exit-status args jsonargs help version"),
        },
        // 허용 목록에는 없지만 (CheckSh 가 먼저 거른다) 이 목록이 파일을 읽는 명령의 전체 모음이라 옵션을 모르는 채로 엄격하게 본다
        ["less"] = new(), ["more"] = new(), ["strings"] = new(), ["od"] = new(), ["xxd"] = new(), ["hexdump"] = new(), ["sed"] = new() { FirstIsPattern = true },
        ["paste"] = new(), ["comm"] = new(), ["join"] = new(), ["zless"] = new(), ["zegrep"] = GrepSpec, ["zfgrep"] = GrepSpec,
    };

    private enum LongKind { Unknown, Flag, Recursive, Value, Value2, Pattern, Path2, PathPattern, Path, Ambiguous }

    /// <summary>모호한 긴 옵션 약어가 있을 때 파일 인자 목록에 넣는 표시 — 허용 위치가 아니라서 자동 승인이 거부된다</summary>
    private const string AmbiguousOptionMarker = "\u0001ambiguous-option";

    /// <summary>
    /// 긴 옵션 이름이 가리키는 종류. 정확한 이름이 우선이고, 접두 약어는 **유일하게 일치할 때만** 인정한다
    /// (여러 이름과 일치하면 Ambiguous — 실제 명령의 해석과 갈릴 수 있어 거부. 예: column --table 이 table-hide 로 오인돼 다음 인자를 값으로 삼키던 문제)
    /// </summary>
    private static LongKind ResolveLong(ReadSpec sp, string name, out string full)
    {
        full = name;
        var all = new (string[] list, LongKind kind)[]
        {
            (sp.LongPath, LongKind.Path), (sp.LongPathPattern, LongKind.PathPattern), (sp.LongPath2, LongKind.Path2), (sp.LongPattern, LongKind.Pattern),
            (sp.LongValue2, LongKind.Value2), (sp.LongValue, LongKind.Value), (sp.LongRecursive, LongKind.Recursive), (sp.LongFlag, LongKind.Flag),
        };
        foreach (var (list, kind) in all) if (list.Contains(name)) return kind;
        if (name.Length == 0) return LongKind.Unknown;
        var hits = new List<(string Name, LongKind Kind)>();
        foreach (var (list, kind) in all)
            foreach (var n in list)
                if (n.StartsWith(name, StringComparison.Ordinal) && hits.All(h => h.Name != n)) hits.Add((n, kind));
        if (hits.Count == 0) return LongKind.Unknown;
        if (hits.Count > 1) return LongKind.Ambiguous;
        full = hits[0].Name;
        return hits[0].Kind;
    }

    /// <summary>명령 한 구간의 파일 인자(내용을 읽는 것)와 재귀 여부를 뽑는다</summary>
    private static List<string> ShReadOperands(ReadSpec sp, List<string> a, out bool recursive) =>
        ShReadOperands(sp, a, out recursive, out _, out _);

    /// <summary>
    /// 명령 한 구간의 파일 인자(내용을 읽는 것), 재귀 여부, 표준 입력을 대체하는 데이터 입력(dataInputs), 그리고 파일이 아닌 낱말(texts —
    /// 검색어 · 프로그램 · 짧은 옵션의 값. 값이 옵션에 붙어 있으면 그 낱말 전체)을 뽑는다
    /// </summary>
    private static List<string> ShReadOperands(ReadSpec sp, List<string> a, out bool recursive, out List<string> dataInputs, out List<string> texts)
    {
        texts = new List<string>();
        recursive = false;
        var paths = new List<string>();
        dataInputs = new List<string>();
        var positional = new List<string>();
        var patternByOpt = false;
        var endOpts = false;
        // 따옴표 밖의 < 는 CheckSh 가 이미 거부했다 → 여기 오는 < 는 항상 따옴표 안의 글자(grep '<' 파일)다. 리디렉션으로 보고 다음 낱말을 떼면
        // 검색어 자리가 밀려 첫 파일이 검사를 빠져나간다 (grep -hv '<' /var/log/syslog /opt/app/application.yml)
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (endOpts || x.Length < 2 || x[0] != '-')
            {
                positional.Add(x);
                continue;
            }
            if (x == "--") { endOpts = true; continue; }
            if (x[1] == '-')
            {
                var body = x[2..];
                var eq = body.IndexOf('=');
                var hasEq = eq >= 0;
                var name = hasEq ? body[..eq] : body;
                var val = hasEq ? body[(eq + 1)..] : null;
                string? Next() => i + 1 < a.Count ? a[++i] : null;
                switch (ResolveLong(sp, name, out var full))
                {
                    case LongKind.Path:
                        val ??= Next();
                        if (val != null)
                        {
                            paths.Add(val);
                            if (full is "files0-from" or "from-file" or "to-file") dataInputs.Add(val);
                        }
                        break;
                    case LongKind.PathPattern: patternByOpt = true; val ??= Next(); if (val != null) paths.Add(val); break;
                    case LongKind.Path2: if (!hasEq) Next(); val = hasEq ? val : Next(); if (val != null) paths.Add(val); break;
                    case LongKind.Pattern: patternByOpt = true; texts.Add(hasEq ? x : Next() ?? ""); break;
                    case LongKind.Value2: if (!hasEq) { Next(); Next(); } break;
                    case LongKind.Value:
                        val ??= Next();
                        if (sp.DirRecurse && full == "directories" && val == "recurse") recursive = true;
                        break;
                    case LongKind.Recursive: recursive = true; break;
                    case LongKind.Flag: break;
                    case LongKind.Ambiguous: paths.Add(AmbiguousOptionMarker); break;
                    default: if (val != null) paths.Add(val); break;   // 모르는 옵션의 값은 경로일 수 있다 (값 없는 모르는 옵션은 플래그로 보고 다음 낱말을 위치 인자로 검사)
                }
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (char.IsAsciiDigit(c)) continue;   // head -5 · grep -3
                if (sp.ShortRecursive.IndexOf(c) >= 0) { recursive = true; continue; }
                var kind = sp.ShortPattern.IndexOf(c) >= 0 ? 'e' : sp.ShortPathPattern.IndexOf(c) >= 0 ? 'F' : sp.ShortPath.IndexOf(c) >= 0 ? 'f'
                    : sp.ShortValue.IndexOf(c) >= 0 ? 'v' : '-';
                if (kind == '-') continue;
                var val = k + 1 < x.Length ? x[(k + 1)..] : (i + 1 < a.Count ? a[++i] : null);
                if (kind is 'e' or 'v') texts.Add(k + 1 < x.Length ? x : val ?? "");
                if (kind == 'e') patternByOpt = true;
                else if (kind == 'F') { patternByOpt = true; if (val != null) paths.Add(val); }
                else if (kind == 'f') { if (val != null) paths.Add(val); }
                else if (sp.DirRecurse && c == 'd' && val != null && val.StartsWith("recurse", StringComparison.Ordinal)) recursive = true;
                break;
            }
        }
        if (sp.FirstIsPattern && !patternByOpt && positional.Count > 0) { texts.Add(positional[0]); positional.RemoveAt(0); }
        paths.AddRange(positional);
        dataInputs.AddRange(positional);
        return paths;
    }

    /// <summary>
    /// 내용을 읽는 명령이 아니어도 "이 옵션의 값은 파일" 인 것 (last -f · dmesg -F · ss -F) 과, 메타 명령이라도 파일 내용을 읽는 옵션
    /// (file -f · wc/du --files0-from · du -X/--exclude-from · find -files0-from). du 는 제외 목록을 끝까지 메모리에 읽는다 (cd /dev 뒤의 du -Xzero)
    /// </summary>
    private static List<string> ShExtraPathOptions(string cmd, List<string> a)
    {
        var res = new List<string>();
        var shortLetters = cmd switch { "last" or "lastb" => "f", "file" => "f", "dmesg" or "ss" => "F", "du" => "X", _ => "" };
        var longNames = cmd switch
        {
            "last" or "lastb" or "dmesg" => new[] { "file" }, "file" => new[] { "files-from" }, "ss" => new[] { "filter" },
            "wc" or "sort" => new[] { "files0-from" }, "du" => new[] { "files0-from", "exclude-from" }, _ => Array.Empty<string>(),
        };
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (cmd == "find" && x == "-files0-from") { if (i + 1 < a.Count) res.Add(a[++i]); else res.Add(""); continue; }
            if (x.Length < 2 || x[0] != '-' || x == "--") continue;
            if (x[1] == '-')
            {
                var body = x[2..];
                var eq = body.IndexOf('=');
                var name = eq >= 0 ? body[..eq] : body;
                if (name.Length == 0 || (cmd == "du" && name == "exclude") || !longNames.Any(n => n.StartsWith(name, StringComparison.Ordinal))) continue;
                if (eq >= 0) res.Add(body[(eq + 1)..]); else res.Add(i + 1 < a.Count ? a[++i] : "");
                continue;
            }
            var k = x.IndexOfAny(shortLetters.ToCharArray(), 1);
            if (shortLetters.Length == 0 || k < 0) continue;
            res.Add(k + 1 < x.Length ? x[(k + 1)..] : (i + 1 < a.Count ? a[++i] : ""));
        }
        return res;
    }

    [ThreadStatic] private static string? _shCwd;

    /// <summary>
    /// cd 뒤의 현재 폴더: 절대 경로를 알면 그것(상대면 앞의 폴더와 합침), 홈 · cd - · 와일드카드 · 모르면 null.
    /// 옵션이 있어도 null — cd -P 는 링크를 푼 실제 폴더로 가서 글자로 계산한 폴더와 다르다 (cd -P /var/run/.. 는 /var 가 아니라 /)
    /// </summary>
    private static string? NextShCwd(List<string> a)
    {
        var args = a;
        // $변수 · ~ 가 든 인자는 실제 폴더를 알 수 없다 (홈이 어디인지·변수 값이 무엇인지 모른다) → 모름
        if (args.Count != 1 || args[0].StartsWith('-') || args[0].IndexOfAny(GlobChars) >= 0 || args[0].Contains('$') || args[0].StartsWith('~')) return null;
        var n = NormalizeSecretPath(args[0], false);
        if (n.StartsWith('/')) return n;
        return _shCwd != null ? NormalizeSecretPath(_shCwd + "/" + args[0], false) : null;
    }

    /// <summary>이름 · 크기 · 해시만 보는 메타 명령 중 파일 내용을 읽는 옵션을 쓴 것을 가려낸다</summary>
    private static bool ShMetaReadsOk(string cmd, List<string> a, HashSet<string> bareGlobs, bool quotedClose, out string why)
    {
        why = "";
        foreach (var p in ShExtraPathOptions(cmd, a))
            if (p == "-" || !ReadAllowedLinux(p, _shCwd)) { why = $"파일 목록·내용을 읽는 옵션의 대상이 허용 위치가 아님: {p}"; return false; }
        return ShDevPathsOk(cmd, a, bareGlobs, quotedClose, out why);
    }

    /// <summary>내용을 읽는 명령의 파일 인자가 모두 허용 위치이고, 재귀 검색이면 /var/log 하위이다</summary>
    private static bool ShContentReadOk(string cmd, List<string> a, out string why)
    {
        why = "";
        var paths = new List<string>();
        var recursive = false;
        if (ShReadSpecs.TryGetValue(cmd, out var spec)) paths = ShReadOperands(spec, a, out recursive);
        var extraPaths = ShExtraPathOptions(cmd, a);
        if (extraPaths.Any(p => p == "-")) { why = "파일 목록·내용을 읽는 옵션의 대상에 표준 입력(-)은 허용하지 않음"; return false; }
        paths.AddRange(extraPaths);
        var cwd = _shCwd;
        foreach (var p in paths)
        {
            if (!ReadAllowedLinux(p, cwd)) { why = $"파일 내용을 읽는데 허용 위치(로그 · 시스템 정보)가 아님: {p}"; return false; }
            if (recursive && !RecursiveAllowedLinux(p, cwd)) { why = $"재귀 검색은 /var/log 하위만: {p}"; return false; }
        }
        return true;
    }
}
