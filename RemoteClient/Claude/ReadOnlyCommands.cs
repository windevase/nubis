using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

public enum CommandShell { Sh, PowerShell, Cmd }

/// <summary>
/// Claude 의 run_command 자동 승인용 "읽기 전용 명령" 판별.
/// 허용 목록 방식이라 목록에 없거나 애매하면 false (= 승인 창). 오판으로 쓰기 명령이 자동 실행되는 것보다
/// 읽기 명령이 승인 창을 한 번 더 띄우는 쪽을 택한다.
/// 셸 문법을 정확히 해석하려 하지 않는다 — 이 판별기와 셸의 해석이 갈릴 수 있는 구문(이스케이프·확장·치환 등)은 통째로 거부한다.
/// </summary>
public static class ReadOnlyCommands
{
    /// <summary>
    /// 이 판별은 정적 Regex.IsMatch 패턴을 40개 넘게 쓰는데, .NET 정적 Regex 캐시 기본 크기(15)로는 호출마다 패턴을 다시 해석한다.
    /// 캐시를 늘려 다시 해석하지 않게 한다 (캐시는 개수 한도가 있는 LRU 라 메모리는 일정)
    /// </summary>
    static ReadOnlyCommands()
    {
        if (Regex.CacheSize < 96) Regex.CacheSize = 96;
    }

    public static bool IsReadOnly(string command, CommandShell shell) => IsReadOnly(command, shell, out _);

    public static bool IsReadOnly(string command, CommandShell shell, out string reason)
    {
        reason = "";
        // 보이지 않는 글자(U+00AD 소프트 하이픈 · U+200B~200D 폭 없는 공백 · U+FEFF · U+034F · U+2060 · U+180E 등)는 PowerShell 매개변수 이름 매칭·ipconfig 가 무시한다
        // (ipconfig /re<U+00AD>lease, Get-Content x -W<U+00AD>ait) → 판별기가 본 글자와 실제 실행이 달라진다. 셸 종류와 무관하게
        // 인쇄 가능한 ASCII(0x20–0x7E)와 \t \r \n 만 받는다 (한글 검색어 등은 승인 창으로 간다 — 의도된 결과)
        if (command.Any(c => !(c is >= ' ' and <= '~' or '\t' or '\r' or '\n')))
        { reason = "ASCII 가 아닌 글자(보이지 않는 글자 포함)"; return false; }
        // 특수 공백·제어 문자 검사는 다듬기 전 원문으로 한다 — Trim() 은 앞뒤의 NBSP·U+3000 등을 지우지만,
        // 실제로 서버에 보내는 것은 원문이라 끝의 NBSP 가 인자가 된다 (cmd: net user administrator <NBSP> → 비밀번호 변경)
        if (command.Any(c => char.IsWhiteSpace(c) && c is not ' ' and not '\t' and not '\r' and not '\n'))
        { reason = "특수 공백 문자"; return false; }
        command = command.Trim(' ', '\t', '\r', '\n');
        if (command.Length == 0 || command.Length > 4000) { reason = "빈 명령이거나 너무 김"; return false; }
        // 제어 문자: 줄바꿈(여러 명령)·Ctrl-U/Ctrl-W(줄 지우기)·ESC·DEL·C1 등은 보이는 글자와 실제 실행이 달라질 수 있다 (send_to_terminal 도 이 검사에 기댐). 탭만 허용
        if (command.Any(c => (c < 0x20 && c != '\t') || (c >= 0x7f && c <= 0x9f) || c is '\u2028' or '\u2029'))
        { reason = "제어 문자"; return false; }
        // (특수 공백 문자 — NBSP · U+3000 등은 셸마다 단어를 나누는 기준이 달라(sh·cmd 는 나누지 않고 PowerShell 은 나눔) 맨 위에서 원문으로 거부했다)
        if (ApprovalDialog.IsDangerous(command)) { reason = "위험 명령 패턴"; return false; }
        return shell switch
        {
            CommandShell.Sh => CheckSh(command, out reason),
            CommandShell.PowerShell => CheckPowerShell(command, out reason),
            _ => CheckCmd(command, out reason),
        };
    }

    // ================================================================ 공통 도구

    private const string BothQuotes = "'\"";
    private const string DoubleQuoteOnly = "\"";   // cmd.exe 는 ' 를 따옴표로 보지 않는다

    private static readonly Regex QuotedRx = new("'[^']*'|\"[^\"]*\"", RegexOptions.Compiled);
    private static readonly Regex CmdQuotedRx = new("\"[^\"]*\"", RegexOptions.Compiled);

    /// <summary>따옴표를 고려해 구분자(;, |, &&, || 등)로 명령을 나눈다. 따옴표 안의 구분자는 무시.</summary>
    private static List<string> SplitSegments(string s, string quotes, bool singleAmpIsSeparator, bool groupingIsSeparator = false)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if (c == quote) quote = '\0';
                continue;
            }
            if (quotes.IndexOf(c) >= 0) { quote = c; sb.Append(c); continue; }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two is "&&" or "||") { parts.Add(sb.ToString()); sb.Clear(); i++; continue; }
            if (c is ';' or '|' or '\n' || (c == '&' && singleAmpIsSeparator) || (c is '{' or '}' or '(' or ')' && groupingIsSeparator))
            { parts.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(c);
        }
        parts.Add(sb.ToString());
        return parts.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
    }

    /// <summary>
    /// 공백 기준 토큰 (따옴표 안 공백 유지, 따옴표 제거).
    /// - 빈 따옴표('' · "")도 빈 토큰으로 남긴다 — 셸은 빈 인자를 넘기므로(kubectl -n '' delete … 의 '' 가 -n 의 값), 버리면 하위 명령 판정이 어긋난다
    /// - 단어는 공백·탭(·줄바꿈)에서만 나눈다 — sh 는 NBSP·U+3000 같은 유니코드 공백에서 나누지 않는다.
    ///   그런 문자는 토큰에 그대로 남겨 "-n " 처럼 알아볼 수 없는 옵션이 되게 한다 (판정은 보수적으로 읽기 전용 아님)
    /// </summary>
    private static List<string> Tokens(string s, string quotes)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var has = false;   // 지금 토큰이 시작됐는가 (빈 따옴표만 있어도 토큰)
        char quote = '\0';
        foreach (var c in s)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else sb.Append(c); continue; }
            if (quotes.IndexOf(c) >= 0) { quote = c; has = true; continue; }
            if (c is ' ' or '\t' or '\n' or '\r') { if (has || sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); has = false; } continue; }
            sb.Append(c);
            has = true;
        }
        if (has || sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    /// <summary>따옴표 안 내용을 지운 문자열 (구조 검사용). 짝이 안 맞는 따옴표는 그대로 남는다</summary>
    private static string StripQuoted(string s, bool cmd = false) => (cmd ? CmdQuotedRx : QuotedRx).Replace(s, cmd ? "\"\"" : "''");

    /// <summary>짝이 안 맞는 따옴표가 있다. StripQuoted 결과는 자리 표시로 '' · "" 를 넣으므로 그걸로 판단하면 안 된다 — 따옴표 문자열을 아예 지우고 남은 따옴표를 본다</summary>
    private static bool HasUnbalancedQuotes(string s, bool cmd = false) =>
        (cmd ? CmdQuotedRx : QuotedRx).Replace(s, "").IndexOfAny(cmd ? new[] { '"' } : new[] { '\'', '"' }) >= 0;

    /// <summary>큰따옴표 문자열들의 안쪽 내용 (sh·PowerShell 은 그 안에서도 치환·확장이 일어난다)</summary>
    private static IEnumerable<string> DoubleQuotedInner(string s) =>
        QuotedRx.Matches(s).Where(m => m.Value[0] == '"').Select(m => m.Value[1..^1]);

    private static string At(List<string> a, int i) => i >= 0 && i < a.Count ? a[i] : "";

    /// <summary>
    /// UNC·장치 경로로 보이는 글자열(\\, //, \/, /\ — Windows 는 / 를 \ 로 바꿔 해석)이 따옴표 안 포함 어디든 있다.
    /// \\서버\공유 는 읽기만 해도 그 서버로 NTLM 인증(해시)을 보낸다 (Get-ChildItem \\1.2.3.4\s, dir \\x\s, reg query \\x\HKLM)
    /// NT 경로 접두어 \??\ 도 포함 — Win32 파일 API 는 \??\UNC\서버\공유 를 그대로 받아 같은 SMB 접속이 된다 (dir \??\UNC\x\s)
    /// </summary>
    private static bool HasUncPath(string s) => Regex.IsMatch(s, @"[\\/]{2}|[\\/]\?\?[\\/]");

    /// <summary>-abc 같은 짧은 옵션(묶음 포함)</summary>
    private static bool IsShortOpt(string x) => x.Length > 1 && x[0] == '-' && x[1] != '-';

    /// <summary>짧은 옵션 묶음 안에 금지 글자가 하나라도 있다 (-uo, -tK 처럼 묶어 쓴 경우 포함)</summary>
    private static bool ShortHas(string x, string letters) => IsShortOpt(x) && x.Skip(1).Any(c => letters.IndexOf(c) >= 0);

    /// <summary>
    /// --xxx 긴 옵션이 금지 이름의 접두어다. GNU getopt_long 은 모호하지 않은 접두어(--out → --output)를 받아들이므로
    /// 모호한 접두어까지 포함해 막는다.
    /// </summary>
    /// <summary>
    /// kubectl 인자가 Secret 리소스를 가리키는가 (secret · secrets · secret/이름 · pods,secrets 처럼 쉼표 목록 · secret.v1 등)
    /// </summary>
    internal static bool KubectlSecretRef(string x)
    {
        if (x.StartsWith("-", StringComparison.Ordinal)) return false;
        foreach (var part in x.ToLowerInvariant().Split(','))
        {
            var kind = part.Split('/', 2)[0];
            kind = kind.Split('.', 2)[0];
            if (kind is "secret" or "secrets") return true;
        }
        return false;
    }

    private static bool LongPrefix(string x, params string[] names)
    {
        if (!x.StartsWith("--", StringComparison.Ordinal) || x.Length < 3) return false;
        var name = x[2..];
        var eq = name.IndexOf('=');
        if (eq >= 0) name = name[..eq];
        return name.Length > 0 && names.Any(n => n.StartsWith(name, StringComparison.Ordinal));
    }

    /// <summary>
    /// 하위 명령 앞의 전역 옵션을 건너뛴다. 알려진 값 없는 플래그(flags, '=' 로 끝나면 --x=값 형태)와
    /// 알려진 값 받는 옵션(valueOpts, 다음 토큰을 값으로 소비)만 허용하고, 그 밖의 옵션이 앞에 오면 false
    /// (kubectl -n get delete … 처럼 옵션 값이 하위 명령으로 오인되는 것 방지).
    /// </summary>
    private static bool SubStart(List<string> a, out int i, string[] flags, string[]? valueOpts = null)
    {
        i = 0;
        while (i < a.Count && a[i].StartsWith('-'))
        {
            var x = a[i];
            if (valueOpts != null && Array.IndexOf(valueOpts, x) >= 0) { if (i + 1 >= a.Count) return false; i += 2; continue; }
            if (valueOpts != null && valueOpts.Any(v => v.StartsWith("--", StringComparison.Ordinal) && x.StartsWith(v + "=", StringComparison.Ordinal))) { i++; continue; }
            if (!flags.Any(f => f.EndsWith('=') ? x.StartsWith(f, StringComparison.Ordinal) && x.Length > f.Length : x == f)) return false;
            i++;
        }
        return true;
    }

    /// <summary>하위 명령이 있는 도구에서, 하위 명령 뒤에 쓰기 동사가 끼어 있으면 거부 (애매하면 거부)</summary>
    private static readonly HashSet<string> MutatingVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete", "del", "rm", "rmi", "remove", "erase", "purge", "run", "exec", "install", "reinstall", "uninstall",
        "localinstall", "groupinstall", "apply", "kill", "stop", "start", "restart", "reload", "try-restart",
        "reload-or-restart", "condrestart", "force-reload", "set", "unset", "edit", "patch", "scale", "create", "update",
        "upgrade", "downgrade", "distro-sync", "autoremove", "prune", "push", "pull", "cp", "attach", "commit", "build",
        "tag", "label", "annotate", "rollout", "drain", "cordon", "uncordon", "taint", "replace", "expose", "autoscale",
        "port-forward", "proxy", "debug", "mask", "unmask", "enable", "disable", "isolate", "reset-failed",
        "daemon-reload", "daemon-reexec", "revert", "import", "load", "save", "export", "rename", "pause", "unpause",
        "undo", "rollback", "redo", "clean", "makecache", "swap", "shell", "mark", "login", "logout", "certificate",
        "add", "flush", "deleteall", "change", "append", "prepend", "restore", "enter", "poweroff", "reboot", "halt",
        "suspend", "hibernate", "kexec", "rescue", "emergency", "freeze", "thaw", "bind", "set-property", "preset",
        "preset-all", "reenable", "terminate", "up", "down", "store",
    };

    private static bool NoMutating(List<string> a, int from) => !a.Skip(from).Any(MutatingVerbs.Contains);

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

    // ================================================================ ping · traceroute · host (끝나고 상한이 있는 형태만)

    private static readonly Regex DecimalRx = new(@"^(?:[0-9]+\.?[0-9]*|\.[0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>min 이상 max 이하의 소수 (자릿수 8 이하, 지수 표기 없음)</summary>
    private static bool DecimalAtMost(string s, double max, double min = 0)
    {
        if (s.Length > 8 || !DecimalRx.IsMatch(s)) return false;
        var v = double.Parse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return v >= min && v <= max;
    }

    /// <summary>1 이상의 십진수이고 max 이하</summary>
    private static bool PositiveAtMost(string s, int max) => IntAtMost(s, max) && s.Any(c => c != '0');

    /// <summary>
    /// Linux ping: Windows(PingOk)와 같이 끝나고 상한이 있는 형태만 — -c N(1~10) 필수, -s ≤1500, -i 0.2~10, -w · -W ≤10, 대상 하나.
    /// 허용 플래그 -4 -6 -n -q -v -D -O. -f(flood) · -A(적응형) · -b(브로드캐스트) · -l(preload) · -I · -p · -R 등은 모두 거부
    /// </summary>
    private static bool ShPingOk(List<string> a)
    {
        var counted = false;
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
            if (x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("46nqvDO".IndexOf(c) >= 0) continue;
                if ("csiwW".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                var ok = c switch
                {
                    'c' => PositiveAtMost(val, 10),
                    's' => IntAtMost(val, 1500),
                    'i' => DecimalAtMost(val, 10, 0.2),
                    _ => DecimalAtMost(val, 10),   // -w · -W
                };
                if (!ok) return false;
                if (c == 'c') counted = true;
                break;
            }
        }
        return counted && targets == 1;
    }

    /// <summary>
    /// traceroute: -n -4 -6 -I -T -U 와 -m · -f (1~30) · -q (1~10) · -w (≤10) · -p (포트) 만, 대상 하나 (-g 경유지 · -i · -s · -A 등은 거부, 두 번째 위치 인자(패킷 길이)도 거부)
    /// </summary>
    private static bool ShTracerouteOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
            if (x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("n46ITU".IndexOf(c) >= 0) continue;
                if ("mfqwp".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                var ok = c switch
                {
                    'm' or 'f' => PositiveAtMost(val, 30),
                    'q' => PositiveAtMost(val, 10),
                    'w' => DecimalAtMost(val, 10),
                    _ => PositiveAtMost(val, 65535),   // -p
                };
                if (!ok) return false;
                break;
            }
        }
        return targets == 1;
    }

    /// <summary>tracepath: -n -b -4 -6 와 -m (1~30) · -l (≤1500) · -p (포트) 만, 대상 하나</summary>
    private static bool ShTracepathOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
            if (x[1] == '-') return false;
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if ("nb46".IndexOf(c) >= 0) continue;
                if ("mlp".IndexOf(c) < 0) return false;
                string val;
                if (k + 1 < x.Length) val = x[(k + 1)..];
                else if (i + 1 < a.Count) val = a[++i];
                else return false;
                var ok = c switch { 'm' => PositiveAtMost(val, 30), 'l' => PositiveAtMost(val, 1500), _ => PositiveAtMost(val, 65535) };
                if (!ok) return false;
                break;
            }
        }
        return targets == 1;
    }

    /// <summary>host: 두 번째 위치 인자는 질의할 DNS 서버 지정이라 대상은 하나. 옵션은 -a -v -d -r -4 -6 · -t 형식 · -W · -R (≤10)</summary>
    private static bool ShHostOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x.Length < 2 || x[0] != '-') { targets++; continue; }
            if (x is "-a" or "-v" or "-d" or "-r" or "-4" or "-6") continue;
            if (x == "-t") { if (i + 1 >= a.Count || !Regex.IsMatch(a[++i], @"^[A-Za-z0-9]+\z")) return false; continue; }
            if (x is "-W" or "-R") { if (i + 1 >= a.Count || !IntAtMost(a[++i], 10)) return false; continue; }
            return false;
        }
        return targets == 1;
    }

    // ================================================================ 비밀값을 읽는 조회 (자동 승인 제외)
    //
    // 자동 승인(AutoApproveReadOnly)은 "서버를 바꾸지 않는 조회" 이면서 "비밀값을 읽지 않는 조회" 만 대상이다. 읽기 자체는 막지 않고 승인 창으로 보낸다(= false).
    // 경로 판정은 문자열(정규식) 기준이다 — 심볼릭 링크 · 현재 폴더는 알 수 없다. 애매하면 거부 쪽으로 기운다
    // (예: 검색어 'id_rsa' · 'api.key' 도 경로처럼 보여 승인 창으로 간다).

    private const RegexOptions SecOpts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>파일 이름 앞 경계: 이름 맨 앞 · / · = · &lt; 뒤는 맞고 x.env · a-.env 처럼 다른 이름의 일부는 아니다</summary>
    private const string NameLb = @"(?<![\w.\-])";

    /// <summary>비밀값이 든 파일·폴더 경로 (정규화한 소문자 구분 없는 경로, 구분자 /). Windows · Linux 공용</summary>
    private static readonly string[] SecretFileParts =
    {
        @"/etc/(?:g?shadow|sudoers|security/opasswd|master\.passwd)",                     // 비밀번호 해시 · sudo 규칙 (sudoers.d · shadow- 포함)
        @"/etc/ssh/ssh_host_\w*key(?!\.pub)",                                            // 호스트 개인키 (공개키 .pub 제외)
        NameLb + @"\.ssh(?:/(?!(?:known_hosts(?:\.old)?|authorized_keys2?|[^/]+\.pub)$)|$)",   // ~/.ssh 아래 (known_hosts · authorized_keys · *.pub 만 제외)
        NameLb + @"id_(?:rsa|dsa|ecdsa|ed25519)(?:_sk)?(?!\.pub$)",                       // 개인키 파일 이름
        @"\.(?:pem|key|p12|pfx|kdbx|jks|ppk|keytab|tfvars|tfstate)(?!\w)",                // 키 · 인증서 묶음 · 비밀번호 보관함 · Terraform 값/상태
        NameLb + @"\.(?:aws|kube|gnupg|azure|oci)(?:/|$)",                                // 클라우드·쿠버네티스·GPG 자격 폴더
        NameLb + @"\.config/gcloud(?:/|$)",
        NameLb + @"\.docker/config\.json",
        NameLb + @"(?:\.(?:vault-token|git-credentials|netrc|pgpass|my\.cnf|npmrc|pypirc|dockercfg|s3cfg)|_netrc)",
        NameLb + @"\.env(?:\.[^/]*)?$",                                                   // .env · .env.production
        @"[\w\-]\.env$",                                                                  // prod.env
        @"/proc/(?:[^/]+/)+environ(?!\w)",                                                // 프로세스 환경 변수 (cmdline 은 허용)
        @"/var/lib/[^/]+/secrets(?:/|$)", @"/run/secrets(?:/|$)", @"kubernetes\.io~secret",
        @"/etc/kubernetes/(?:[^/]+\.conf(?!\w)|pki(?:/|$))",
        @"/etc/ssl/private(?:/|$)", @"/etc/wireguard(?:/|$)",
        NameLb + @"\.(?:bash_history|zsh_history|mysql_history|psql_history|sh_history|python_history|rediscli_history|node_repl_history|sqlite_history)",   // 셸 기록
        NameLb + @"consolehost_history\.txt", @"/psreadline(?:/|$)",                      // PowerShell 기록
        NameLb + @"(?:auto)?unattend\.xml", NameLb + @"sysprep\.(?:xml|inf)",             // 설치 응답 파일 (관리자 비밀번호가 남는다)
        NameLb + @"system32/config(?:/|$)", @"/repair/(?:sam|system|security)(?!\w)", NameLb + @"ntds\.dit",
        @"/microsoft/(?:credentials|protect|vault)(?:/|$)",
    };

    /// <summary>레지스트리 경로 (구분자 / 로 정규화한 뒤): SAM · SECURITY 하이브, Winlogon(자동 로그온 평문 비밀번호), 환경 변수 키(Env: 공급자와 같은 값)</summary>
    private static readonly string[] SecretRegParts =
    {
        @"(?<![\w])(?:hklm|hkey_local_machine)[:/]*(?:sam|security)(?!\w)",
        @"currentversion/winlogon(?:/|$)",
        @"(?<![\w])(?:hklm|hkcu|hku|hkey_local_machine|hkey_current_user|hkey_users)[:/]*(?:[^/]+/)*environment(?:/|$)",
    };

    private static readonly Regex SecretFileRx = new(string.Join("|", SecretFileParts.Select(p => "(?:" + p + ")")), SecOpts | RegexOptions.Compiled);
    private static readonly Regex SecretRegRx = new(string.Join("|", SecretRegParts.Select(p => "(?:" + p + ")")), SecOpts | RegexOptions.Compiled);

    /// <summary>와일드카드 경로가 비밀 파일과 겹치는지 보기 위한 구체 경로 표본 (집 폴더 · 루트 · Windows 사용자 폴더 아래 포함)</summary>
    private static readonly string[] SecretSamples = BuildSecretSamples();

    private static string[] BuildSecretSamples()
    {
        var list = new List<string>
        {
            "/etc/shadow", "/etc/shadow-", "/etc/gshadow", "/etc/gshadow-", "/etc/sudoers", "/etc/sudoers.d/90-cloud-init-users", "/etc/security/opasswd",
            "/etc/ssh/ssh_host_rsa_key", "/etc/ssh/ssh_host_ecdsa_key", "/etc/ssh/ssh_host_ed25519_key", "/etc/ssh/ssh_host_dsa_key",
            "/proc/1/environ", "/proc/self/environ", "/proc/self/task/1/environ",
            "/var/lib/x/secrets/y", "/run/secrets/x", "/var/run/secrets/kubernetes.io/serviceaccount/token",
            "/etc/ssl/private/server.key", "/etc/kubernetes/admin.conf", "/etc/kubernetes/pki/ca.key", "/etc/wireguard/wg0.conf",
            "c:/windows/panther/unattend.xml", "c:/windows/system32/sysprep/unattend.xml", "c:/windows/system32/sysprep/sysprep.xml",
            "c:/windows/system32/config/sam", "c:/windows/repair/sam", "c:/windows/ntds/ntds.dit", "c:/unattend.xml",
            "hklm:/sam/sam", "hklm:/security/policy/secrets", "hkcu:/environment",
            "hklm:/system/currentcontrolset/control/session manager/environment",
            "hklm:/software/microsoft/windows nt/currentversion/winlogon",
        };
        var homeLeafs = new[]
        {
            ".ssh/id_rsa", ".ssh/id_ecdsa", ".ssh/id_ed25519", ".ssh/id_dsa", ".ssh/config", ".aws/credentials", ".aws/config", ".kube/config",
            ".docker/config.json", ".vault-token", ".git-credentials", ".netrc", ".pgpass", ".my.cnf", ".env", ".env.local", ".npmrc",
            ".bash_history", ".zsh_history", ".mysql_history", ".psql_history", ".gnupg/secring.gpg", ".azure/accessTokens.json", ".oci/config",
            ".config/gcloud/credentials.db", "server.pem", "server.key",
        };
        foreach (var root in new[] { "/home/u", "/root", "c:/users/u" })
            foreach (var leaf in homeLeafs) list.Add(root + "/" + leaf);
        list.Add("c:/users/u/appdata/roaming/microsoft/windows/powershell/psreadline/consolehost_history.txt");
        return list.ToArray();
    }

    /// <summary>
    /// 와일드카드 마지막 이름이 폴더와 관계없이 비밀 파일 이름과 겹치는지 보는 표본.
    /// 흔한 글롭(*.log · *.txt · *.xml · app* · sys* · c*)과 겹치지 않도록 이름을 골랐다 (server.* · id_* · .env* · *.pem 처럼 비밀 파일을 겨냥한 글롭만 걸린다).
    /// Windows 응답 파일 · 기록 파일처럼 이름이 흔한 것은 이 표가 아니라 전체 경로 표본(SecretSamples)으로만 본다
    /// </summary>
    private static readonly string[] SecretLeafNames =
    {
        "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", ".env", ".env.local", "prod.env", "server.pem", "server.key", "server.p12", "server.pfx",
        "server.kdbx", "server.jks", "server.ppk", "server.keytab", "server.tfvars", "terraform.tfstate", ".vault-token", ".git-credentials",
        ".netrc", ".pgpass", ".my.cnf", ".bash_history", ".zsh_history", ".mysql_history", ".psql_history",
    };

    private static readonly char[] GlobChars = { '*', '?', '[' };
    private static readonly Regex DriveRx = new(@"^[A-Za-z][A-Za-z0-9]*:", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 경로 문자열을 비교하기 좋게 다듬는다: Windows 면 \ 를 /, ~ 와 ~사용자 는 /home/u, 중복 / · . · 폴더/.. 를 정리, 끝 / 제거.
    /// 앞쪽에서 풀 수 없는 상대 .. 는 그대로 둔다 (../../etc/shadow 는 /etc/shadow 부분 문자열로 걸린다)
    /// </summary>
    internal static string NormalizeSecretPath(string raw, bool windows)
    {
        var p = windows ? raw.Replace('\\', '/') : raw;
        if (p.StartsWith('~')) { var s = p.IndexOf('/'); p = "/home/u" + (s < 0 ? "" : p[s..]); }
        var abs = p.StartsWith('/');
        var stack = new List<string>();
        foreach (var part in p.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..") stack.RemoveAt(stack.Count - 1);
                else if (!abs) stack.Add("..");
                continue;
            }
            stack.Add(part);
        }
        return (abs ? "/" : "") + string.Join("/", stack);
    }

    /// <summary>한 낱말이 경로를 품을 수 있는 자리들: 낱말 자체 · 앞의 &lt; 를 뗀 것 · --옵션=경로 · -f경로 · (Windows) -옵션:경로 · /f:경로</summary>
    private static IEnumerable<string> SecretCandidates(string raw, bool windows)
    {
        yield return raw;
        var s = raw.TrimStart('<');
        if (s.Length != raw.Length) yield return s;
        if (raw.StartsWith('-') || (windows && raw.StartsWith('/')))
        {
            var eq = raw.IndexOf('=');
            if (eq > 0) yield return raw[(eq + 1)..];
            if (windows) { var c = raw.IndexOf(':'); if (c > 0) yield return raw[(c + 1)..]; }
            else if (raw.Length > 2 && raw[1] != '-') yield return raw[2..];
        }
    }

    /// <summary>글롭(* ? [..])을 정규식으로 (* · ? 는 / 를 넘지 않는다). 이해할 수 없는 [ 는 글자 그대로</summary>
    private static string GlobToRegex(string g)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else if (c == '[')
            {
                var end = g.IndexOf(']', Math.Min(i + 2, g.Length));
                var body = end < 0 ? "" : g[(i + 1)..end];
                if (body.StartsWith('!')) body = "^" + body[1..];
                if (end < 0 || !Regex.IsMatch(body, @"^\^?[A-Za-z0-9_.\-]+\z", RegexOptions.CultureInvariant)) { sb.Append(@"\["); continue; }
                sb.Append('[').Append(body).Append(']');
                i = end;
            }
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }

    private static bool IsRootedSecretPath(string n) => n.StartsWith('/') || DriveRx.IsMatch(n);

    /// <summary>정규화한 경로에 와일드카드가 있고 그것이 비밀 경로와 겹칠 수 있다</summary>
    private static bool SecretGlobHit(string n, bool bareWildcard)
    {
        var slash = n.LastIndexOf('/');
        var last = slash < 0 ? n : n[(slash + 1)..];
        var hasLiteral = Regex.Replace(last, @"\[[^\]]*\]|[*?]", "", RegexOptions.CultureInvariant).Length > 0;
        var rooted = IsRootedSecretPath(n);
        // cat * · grep x dir/* : 현재 폴더(어디인지 모름)의 모든 파일이라 키 파일이 섞일 수 있다
        if (!rooted && !hasLiteral) return bareWildcard;
        var g = GlobToRegex(n);
        var full = new Regex("^" + (rooted ? "" : "(?:.*/)?") + g + "$", SecOpts);
        if (SecretSamples.Any(full.IsMatch)) return true;
        if (!hasLiteral) return false;
        var lastRx = new Regex("^" + GlobToRegex(last) + "$", SecOpts);
        return SecretLeafNames.Any(lastRx.IsMatch);
    }

    /// <summary>낱말(옵션=값 · 리디렉션 붙은 꼴 포함)이 비밀 경로 · 레지스트리를 가리킬 수 있다. files=false 면 레지스트리만 본다</summary>
    private static bool SecretPathHit(string raw, bool windows, bool files = true, bool bareWildcard = true)
    {
        foreach (var cand in SecretCandidates(raw, windows))
        {
            var n = NormalizeSecretPath(cand, windows);
            if (n.Length == 0) continue;
            if (SecretRegRx.IsMatch(n)) return true;
            if (!files) continue;
            if (SecretFileRx.IsMatch(n)) return true;
            if (n.IndexOfAny(GlobChars) >= 0 && SecretGlobHit(n, bareWildcard)) return true;
        }
        return false;
    }

    /// <summary>이 폴더 아래(재귀)를 훑으면 비밀 파일이 나올 수 있다 (루트 · /etc · /root · /home · 집 폴더 · /proc · /run · /var/lib/서비스 · Windows 루트·Users·Windows)</summary>
    private static bool SecretAncestorDir(string n) =>
        n is "/" or "" || Regex.IsMatch(n, @"^(?:/home(?:/[^/]+)?|/root|/proc(?:/.*)?|/var/lib/[^/]+|[A-Za-z]:/users(?:/[^/]+)?)$", SecOpts | RegexOptions.CultureInvariant)
        || SecretSamples.Any(s => s.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase)) || SecretFileRx.IsMatch(n) || SecretRegRx.IsMatch(n);

    /// <summary>
    /// 재귀 검색(grep -r · diff -r · findstr /s)의 대상 폴더들이 모두 절대 경로이고 비밀 폴더를 품지 않는다.
    /// 대상이 없으면(= 현재 폴더) · 상대 경로면 어디를 훑는지 알 수 없어 false
    /// </summary>
    private static bool RecursiveOperandsOk(List<string> operands, bool windows)
    {
        if (operands.Count == 0) return false;
        foreach (var raw in operands)
        {
            var n = NormalizeSecretPath(raw, windows);
            if (n.Length == 0 || !IsRootedSecretPath(n)) return false;
            if (n.IndexOfAny(GlobChars) >= 0)
            {
                // 마지막 이름만 와일드카드일 때 그 위 폴더를 본다 (/var/log/*.log → /var/log). 폴더 이름 자리의 와일드카드는 판단 불가
                var slash = n.LastIndexOf('/');
                var parent = slash <= 0 ? "/" : n[..slash];
                if (parent.IndexOfAny(GlobChars) >= 0 || SecretAncestorDir(parent)) return false;
            }
            else if (SecretAncestorDir(n)) return false;
        }
        return true;
    }

    /// <summary>cd 한 뒤의 상대 경로에서 걸러야 하는 이름 (폴더를 알 수 없으니 이름만 본다): shadow · sudoers · environ · secrets · credentials · 호스트 개인키</summary>
    private static readonly Regex ShBareSecretRx = new(
        @"(?:^|/)(?:g?shadow-?|sudoers(?:\.d)?|environ|secrets|credentials|opasswd|ssh_host_\w*key(?!\.pub))(?:/|$)", SecOpts | RegexOptions.Compiled);

    private static readonly Regex DockerDirRx = new(NameLb + @"\.docker(?:/|$)", SecOpts | RegexOptions.Compiled);

    /// <summary>파일 내용을 읽지 않는(이름 · 크기 · 해시 · 존재만 보는) 명령 — 민감 경로를 인자로 받아도 자동 승인 (ls ~/.ssh · find / -name id_rsa)</summary>
    private static readonly HashSet<string> ShMetaOnly = new(StringComparer.Ordinal)
    {
        "ls", "ll", "stat", "du", "find", "file", "wc", "realpath", "readlink", "basename", "dirname", "test", "[", "echo", "printf",
        "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "lsof", "df", "which", "whereis", "type", "pwd",
    };

    /// <summary>sh 한 구간(명령 + 인자)이 비밀값을 읽지 않는다. afterCd 는 앞 구간에 cd 가 있었는지(갱신)</summary>
    private static bool ShSecretOk(string cmd, List<string> a, ref bool afterCd, out string why)
    {
        why = "";
        if (cmd == "cd")
        {
            foreach (var x in a.Where(x => !x.StartsWith('-')))
                if (SecretPathHit(x, windows: false) || DockerDirRx.IsMatch(NormalizeSecretPath(x, false))) { why = $"비밀 폴더로 이동: {x}"; return false; }
            afterCd = true;
            return true;
        }
        if (ShMetaOnly.Contains(cmd)) return true;
        foreach (var x in a)
        {
            if (SecretPathHit(x, windows: false)) { why = $"민감 경로 {x}"; return false; }
            if (afterCd && SecretCandidates(x, false).Any(c => ShBareSecretRx.IsMatch(NormalizeSecretPath(c, false))))
            { why = $"cd 뒤의 민감 이름 {x}"; return false; }
        }
        if (cmd is "grep" or "egrep" or "fgrep" or "zgrep" or "diff" && !ShRecursiveSearchOk(cmd, a)) { why = "비밀 폴더를 품을 수 있는 재귀 검색"; return false; }
        return true;
    }

    private static readonly string[] GrepValueLong =
    {
        "include", "exclude", "exclude-dir", "exclude-from", "max-count", "context", "after-context", "before-context", "regexp", "file",
        "directories", "devices", "label", "binary-files", "group-separator",
    };

    /// <summary>grep -r · diff -r 이 훑는 폴더가 모두 절대 경로이고 비밀을 품지 않는다 (재귀가 아니면 true)</summary>
    private static bool ShRecursiveSearchOk(string cmd, List<string> a)
    {
        var isDiff = cmd == "diff";
        var recursive = false;
        var patternByOption = false;
        var endOpts = false;
        var operands = new List<string>();
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (endOpts || x.Length < 2 || x[0] != '-') { operands.Add(x); continue; }
            if (x == "--") { endOpts = true; continue; }
            if (x[1] == '-')
            {
                var hasEq = x.Contains('=');
                if (LongPrefix(x, "recursive", "dereference-recursive")) recursive = true;
                if (!isDiff)
                {
                    if (LongPrefix(x, "directories") && (x.EndsWith("=recurse", StringComparison.Ordinal) || (!hasEq && At(a, i + 1) == "recurse"))) recursive = true;
                    if (LongPrefix(x, "regexp", "file")) patternByOption = true;
                    if (!hasEq && LongPrefix(x, GrepValueLong)) i++;
                }
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (c is 'r' or 'R') { recursive = true; continue; }
                if (isDiff || "ABCDdefm".IndexOf(c) < 0) continue;
                if (c is 'e' or 'f') patternByOption = true;
                var val = k + 1 < x.Length ? x[(k + 1)..] : (i + 1 < a.Count ? a[++i] : "");
                if (c == 'd' && val.StartsWith("recurse", StringComparison.Ordinal)) recursive = true;
                break;
            }
        }
        if (!recursive) return true;
        if (!isDiff && !patternByOption && operands.Count > 0) operands.RemoveAt(0);   // 첫 위치 인자는 검색어
        return RecursiveOperandsOk(operands, windows: false);
    }

    // ---------------------------------------------------------------- PowerShell · cmd

    /// <summary>파일 이름·크기·해시·존재만 보는 cmdlet (민감 파일 경로를 받아도 자동 승인 — 레지스트리·Env: 는 별도로 본다)</summary>
    private static readonly HashSet<string> PsMetaCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-ChildItem", "Test-Path", "Resolve-Path", "Get-Acl", "Get-FileHash", "Get-AuthenticodeSignature",
    };

    /// <summary>환경 변수 공급자 드라이브 (Env: · Env:\PATH · -Path:Env:)</summary>
    private static readonly Regex PsEnvDriveRx = new(@"(?<![A-Za-z0-9_])env:", SecOpts | RegexOptions.Compiled);

    /// <summary>인증서 개인키 (HasPrivateKey 는 존재 여부만이라 제외)</summary>
    private static readonly Regex PsPrivateKeyRx = new(@"(?<!has)privatekey", SecOpts | RegexOptions.Compiled);

    /// <summary>PowerShell 한 구간이 비밀값(Env: · 비밀 파일 · SAM/SECURITY 레지스트리)을 읽지 않는다. cmdlet 이 null 이면 Windows 기본 명령</summary>
    private static bool PsSecretArgsOk(string? cmdlet, List<PsTok> args, bool first, out string reason)
    {
        reason = "";
        if (cmdlet != null && !first) return true;   // | 뒤 도구(Select-String · Where-Object …)의 낱말은 검색어·식이고 파일을 읽지 못한다
        if (cmdlet is "Write-Output" or "Write-Host") return true;   // 글자를 그대로 출력할 뿐
        var meta = cmdlet != null && PsMetaCmdlets.Contains(cmdlet);
        // 낱개 * 는 '-Property *' 처럼 경로가 아닌 자리에도 쓴다 → 파일 내용을 읽는 cmdlet 일 때만 "현재 폴더 전체" 로 본다
        var readsFiles = cmdlet == null || cmdlet is "Get-Content" or "Get-Item" or "Get-ItemProperty" or "Get-ItemPropertyValue" or "Get-PfxCertificate";
        foreach (var t in args)
        {
            if (t.Kind is not (PsKind.Word or PsKind.Str)) continue;
            if (cmdlet != null && SecretCandidates(t.Text, true).Any(PsEnvDriveRx.IsMatch))
            { reason = "환경 변수 공급자(Env:) — 환경 변수 값이 출력된다"; return false; }
            if (SecretPathHit(t.Text, windows: true, files: !meta, bareWildcard: readsFiles)) { reason = $"민감 경로·레지스트리: {t.Text}"; return false; }
        }
        return true;
    }

    /// <summary>Windows 기본 명령(cmd · PowerShell 공용)의 인자가 비밀 경로·레지스트리를 가리키지 않고, 재귀 findstr 이 비밀 폴더를 훑지 않는다</summary>
    private static bool WinSecretOk(string exe, List<string> a, out string reason)
    {
        reason = "";
        foreach (var x in a)
            if (SecretPathHit(x, windows: true)) { reason = $"민감 경로·레지스트리: {x}"; return false; }
        if (exe.Equals("findstr", StringComparison.OrdinalIgnoreCase) && !FindstrRecursiveOk(a)) { reason = "비밀 폴더를 품을 수 있는 findstr /s"; return false; }
        return true;
    }

    /// <summary>findstr /s (하위 폴더까지 검색): 파일 대상이 모두 절대 경로(드라이브)이고 비밀 폴더를 품지 않는다. /s 가 없으면 true</summary>
    private static bool FindstrRecursiveOk(List<string> a)
    {
        // findstr 은 /si · /spin 처럼 스위치 글자를 이어 쓸 수 있다
        if (!a.Any(x => Regex.IsMatch(x, @"^[/-][A-Za-z]*[sS][A-Za-z]*\z"))) return true;
        var patternByOption = a.Any(x => x.StartsWith("/c:", StringComparison.OrdinalIgnoreCase) || x.StartsWith("/g:", StringComparison.OrdinalIgnoreCase) ||
                                         x.StartsWith("-c:", StringComparison.OrdinalIgnoreCase) || x.StartsWith("-g:", StringComparison.OrdinalIgnoreCase));
        var ops = a.Where(x => !(x.Length > 0 && x[0] is '/' or '-')).ToList();
        if (!patternByOption && ops.Count > 0) ops.RemoveAt(0);   // 첫 위치 인자는 검색 문자열
        return RecursiveOperandsOk(ops, windows: true);
    }

    // ================================================================ PowerShell

    // PowerShell 은 "아는 문법만" 자동 승인한다. 이 판별기는 PowerShell 을 해석하지 않고, 아래 제한 문법에 정확히 맞는 명령만 통과시킨다:
    //   명령 = 문장들을 ; 또는 줄바꿈으로 이은 것. 문장 = 구간들을 | 로 이은 파이프라인 하나 (문장끼리는 데이터를 주고받지 않는다 — 변수가 없다)
    //   첫 구간  = 데이터 원본 cmdlet(PsSources) 또는 Windows 기본 명령 + 인자
    //   | 뒤 구간 = 파이프라인 도구(PsSinks)만 (또는 findstr · find). 데이터 원본·ConvertFrom-* 는 | 뒤에 올 수 없다(파이프 속성 바인딩으로 -ComputerName 등을 채우는 길 차단)
    //   인자 = 맨글자 낱말 · 따옴표 문자열 리터럴($ · 백틱 없는 것) · 쉼표 목록 · -매개변수[:값] 만.
    //   $ ( ) [ ] @ 백틱 & < 과 > 리디렉션(2>$null · >$null · 2>&1 만 예외) 은 어디에도 쓸 수 없다. { } 는 Where-Object · ForEach-Object 의 블록 하나뿐이고,
    //   블록 안은 $_ / $PSItem 의 속성 읽기(.이름 연쇄) · 리터럴 · 비교·논리 연산자만 (메서드 호출 · 괄호 · 중괄호 · 대입 없음).
    // 이 밖의 것은 전부 거부 (= 승인 창). 새 문법을 넓힐 때는 반례 테스트(Audit8PsGrammarTests)를 먼저 추가한다.

    /// <summary>
    /// 첫 구간(데이터 원본)으로 자동 승인하는 cmdlet 허용 목록 (아는 로컬 조회용만). 목록에 없는 cmdlet 은 동사가 Get·Test 여도 자동 승인하지 않는다 —
    /// Get-ClusterLog · Get-SDDCDiagnosticInfo 처럼 인자 없이 파일을 쓰거나 Get-ADDomain 처럼 원격 서버로 인증을 보내는 이름이 계속 있어
    /// 동사 단위 허용 + 이름·매개변수 차단은 새는 곳을 막을 수 없었다.
    /// Test-NetConnection · Test-Connection 은 외부로 트래픽을 보내므로 빼고, ConvertFrom-*(Json · Csv · StringData · Yaml …)는 | 뒤로 오면 파이프 속성 바인딩이 되므로 뺐다
    /// </summary>
    private static readonly HashSet<string> PsSources = new(StringComparer.OrdinalIgnoreCase)
    {
        // 프로세스·서비스·파일·레지스트리
        "Get-Process", "Get-Service", "Get-ChildItem", "Get-Content", "Get-Item", "Get-ItemProperty", "Get-ItemPropertyValue",
        "Get-Location", "Get-PSDrive", "Get-Acl", "Get-FileHash", "Get-AuthenticodeSignature", "Get-PfxCertificate",
        "Test-Path", "Resolve-Path", "Set-Location",
        // 시스템 정보
        "Get-Date", "Get-Uptime", "Get-TimeZone", "Get-Culture", "Get-Host", "Get-ComputerInfo", "Get-HotFix", "Get-CimInstance", "Get-WmiObject",
        "Get-EventLog", "Get-WinEvent", "Get-Counter", "Get-Command", "Get-Help", "Get-Module",
        "Get-ScheduledTask", "Get-ScheduledTaskInfo", "Get-WindowsFeature",
        // 디스크·네트워크
        "Get-Volume", "Get-Disk", "Get-Partition", "Get-PhysicalDisk",
        "Get-NetIPAddress", "Get-NetIPConfiguration", "Get-NetIPInterface", "Get-NetAdapter", "Get-NetAdapterStatistics", "Get-NetRoute",
        "Get-NetTCPConnection", "Get-NetUDPEndpoint", "Get-NetNeighbor", "Get-NetFirewallRule",
        "Get-DnsClientServerAddress", "Get-DnsClientCache", "Resolve-DnsName", "Get-SmbShare",
        // 계정
        "Get-LocalUser", "Get-LocalGroup", "Get-LocalGroupMember",
        // IIS
        "Get-Website", "Get-IISSite", "Get-WebBinding",
        // 출력
        "Write-Output", "Write-Host",
    };

    /// <summary>
    /// | 뒤에 올 수 있는 파이프라인 도구. 파일·경로를 받거나 데이터를 만들어 내는 cmdlet 은 없다.
    /// (Get-Member · Out-Host 는 입력을 보여 주기만 해 허용)
    /// </summary>
    private static readonly HashSet<string> PsSinks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Select-Object", "Where-Object", "ForEach-Object", "Sort-Object", "Measure-Object", "Group-Object", "Select-String", "Get-Unique", "Get-Member",
        "Format-Table", "Format-List", "Format-Wide",
        "ConvertTo-Json", "ConvertTo-Csv", "ConvertTo-Html", "ConvertTo-Xml",
        "Out-String", "Out-Null", "Out-Host",
    };

    /// <summary>별칭 → cmdlet (별칭도 cmdlet 과 같은 규칙으로 본다)</summary>
    private static readonly Dictionary<string, string> PsAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dir"] = "Get-ChildItem", ["ls"] = "Get-ChildItem", ["gci"] = "Get-ChildItem",
        ["cat"] = "Get-Content", ["gc"] = "Get-Content", ["type"] = "Get-Content",
        ["ps"] = "Get-Process", ["gps"] = "Get-Process", ["gsv"] = "Get-Service",
        ["gwmi"] = "Get-WmiObject", ["gcim"] = "Get-CimInstance", ["gcm"] = "Get-Command",
        ["select"] = "Select-Object", ["where"] = "Where-Object", ["?"] = "Where-Object", ["sort"] = "Sort-Object",
        ["%"] = "ForEach-Object", ["foreach"] = "ForEach-Object", ["sls"] = "Select-String", ["gu"] = "Get-Unique", ["oh"] = "Out-Host",
        ["ft"] = "Format-Table", ["fl"] = "Format-List", ["fw"] = "Format-Wide",
        ["measure"] = "Measure-Object", ["group"] = "Group-Object",
        ["echo"] = "Write-Output", ["write"] = "Write-Output",
        ["gi"] = "Get-Item", ["gp"] = "Get-ItemProperty", ["gdr"] = "Get-PSDrive", ["gl"] = "Get-Location", ["pwd"] = "Get-Location",
        ["gm"] = "Get-Member", ["cd"] = "Set-Location", ["sl"] = "Set-Location",
    };

    private static readonly string[] PsCommonPathParams = { "path", "literalpath", "filter", "include", "exclude" };

    /// <summary>
    /// 경로·파일 이름이 든 매개변수를 줘도 읽기만 하는 cmdlet 과 그때 허용하는 매개변수 (접두 약어도 허용).
    /// 이 표에 없는 cmdlet 에 path·file·directory·folder·destination·out 류 매개변수가 붙으면 파일을 쓰는 것일 수 있어 거부한다
    /// </summary>
    private static readonly Dictionary<string, string[]> PsReaderParams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Get-ChildItem"] = PsCommonPathParams.Concat(new[] { "directory", "file" }).ToArray(),
        ["Get-Content"] = PsCommonPathParams, ["Get-Item"] = PsCommonPathParams, ["Get-ItemProperty"] = PsCommonPathParams,
        ["Get-ItemPropertyValue"] = PsCommonPathParams, ["Resolve-Path"] = PsCommonPathParams, ["Set-Location"] = PsCommonPathParams,
        ["Get-Acl"] = PsCommonPathParams, ["Get-FileHash"] = PsCommonPathParams,
        ["Test-Path"] = PsCommonPathParams.Concat(new[] { "pathtype" }).ToArray(),
        ["Get-AuthenticodeSignature"] = PsCommonPathParams.Concat(new[] { "filepath" }).ToArray(),
        ["Get-PfxCertificate"] = PsCommonPathParams.Concat(new[] { "filepath" }).ToArray(),
        ["Get-Help"] = new[] { "path" },
        ["Get-Process"] = new[] { "fileversioninfo" },   // 프로세스 실행 파일의 버전 정보를 읽기만 한다
        ["Get-WinEvent"] = PsCommonPathParams.Concat(new[] { "filterxpath" }).ToArray(),   // XPath 질의 문자열 (파일 경로 아님)
        ["Get-NetRoute"] = new[] { "destinationprefix" },
        ["Get-ScheduledTask"] = new[] { "taskpath" }, ["Get-ScheduledTaskInfo"] = new[] { "taskpath" },
    };

    /// <summary>
    /// 원격 컴퓨터·서버·계정·정책 저장소를 지정하는 매개변수 (접두 약어 · 이어 붙인 이름 포함). 그 서버로 NTLM·LDAP 인증이 나간다.
    /// 밑줄로 시작하는 이름(-__Server 같은 WMI 숨은 매개변수)도 같이 막는다 (PsRemoteParam)
    /// </summary>
    private static readonly string[] PsRemoteParams =
    {
        "computername", "cimsession", "session", "pssession", "pscomputername", "pscredential", "cluster", "connectionbroker", "server", "domain",
        "domaincontroller", "authentication", "credential", "certificatethumbprint", "authority", "hostname", "vmhost", "uri",
        "ipaddress", "policystore", "gposession", "dotserver", "dohserver",
    };

    /// <summary>
    /// 이름 안에 이게 들어 있으면 원격 지정으로 본다 (-PSComputerName · -DotServer · -DohServer · -PSCredential 처럼 앞에 글자가 붙은 이름).
    /// 접두 비교만으로는 -DotServer 같은 이름을 놓친다. uri · domain 처럼 다른 낱말 안에 흔히 들어가는 것은 접두 비교(PsRemoteParams)만 쓴다
    /// </summary>
    private static readonly string[] PsRemoteContains =
    {
        "computer", "session", "server", "credential", "cimsession", "authentication", "authority", "thumbprint", "hostname", "vmhost",
        "policystore", "connectionbroker", "ipaddress", "resourceuri",   // resourceuri 는 -r (-Recurse) 와 겹치지 않게 접두가 아닌 포함으로만
    };

    /// <summary>-IPAddress 가 조회 조건(IP 로 거르기)일 뿐 원격 지정이 아닌 cmdlet</summary>
    private static readonly HashSet<string> PsIpAddressFilterCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-NetIPAddress", "Get-NetNeighbor", "Get-NetRoute",
    };

    /// <summary>cmdlet 매개변수 낱말(-로 시작)의 문법: 이름은 영문자로 시작하는 영숫자, 그 뒤는 끝 또는 :값. 순수 음수(-5)는 값. 그 밖(-Wait.\x.log · -a.b · -__Server · -a=b)은 거부</summary>
    private static readonly Regex PsParamGrammarRx = new(@"^-(?:[A-Za-z][A-Za-z0-9]*(?::.*)?|[0-9]+(?:\.[0-9]+)?)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>공통 매개변수 중 값을 변수에 담는 것 (-OutVariable 등, 별칭 ov/ev/wv/iv/pv/ob 포함) — 변수 대입이 생긴다</summary>
    private static readonly string[] PsCommonVarParams =
    {
        "outvariable", "errorvariable", "warningvariable", "informationvariable", "pipelinevariable", "outbuffer",
        "ov", "ev", "wv", "iv", "pv", "ob",
    };

    /// <summary>값을 파일·경로로 받거나 출력하는 매개변수의 이름 조각 (접두 약어는 아래에서 따로 본다)</summary>
    private static readonly string[] PsWriteNameParts = { "path", "file", "directory", "folder", "destination", "out", "export", "save" };

    /// <summary>접두 약어(-Dest · -Dir · -Pa · -O)가 위 매개변수가 될 수 있는 전체 이름</summary>
    private static readonly string[] PsWriteFullNames = { "path", "file", "directory", "folder", "destination", "output" };

    /// <summary>끝나지 않고 기다리는 매개변수 (Get-Content -Wait · Get-Counter -Continuous). 접두 약어 포함.
    /// -Tail 은 마지막 N 줄을 읽고 끝나므로 허용 (-Wait 과 함께면 -Wait 으로 거부)</summary>
    private static readonly string[] PsWaitParams = { "wait", "continuous" };

    /// <summary>'SELECT * FROM 클래스 [WHERE ...]' — * 는 선택 열에만, WHERE 절에는 * ? 없음</summary>
    private static readonly System.Text.RegularExpressions.Regex WqlSelectStar = new(
        @"^\s*select\s+\*\s+from\s+[A-Za-z0-9_]+(\s+where\s+[^*?]*)?\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Where-Object 의 단순 형태(Where-Object 속성 -eq 값)에서 허용하는 매개변수 — 비교 연산자와 -Property · -Value 만</summary>
    private static readonly HashSet<string> PsWhereParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq", "ne", "gt", "ge", "lt", "le", "like", "notlike", "match", "notmatch", "contains", "notcontains", "in", "notin", "not", "property", "value",
    };

    /// <summary>Where-Object { } 블록 안에서 허용하는 연산자</summary>
    private static readonly HashSet<string> PsBlockOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "-eq", "-ne", "-gt", "-ge", "-lt", "-le", "-like", "-notlike", "-match", "-notmatch", "-contains", "-notcontains", "-in", "-notin",
        "-and", "-or", "-not",
    };

    // 블록 안 낱말: $_ · $PSItem 의 속성 읽기 연쇄 / $true · $false · $null / 숫자 (KB·MB 접미사). \d · \w 는 유니코드 숫자·글자까지 맞아 [0-9] · [A-Za-z0-9_] 로 쓴다
    private static readonly Regex PsBlockPropRx = new(@"^\$(?:_|PSItem)(?:\.[A-Za-z_][A-Za-z0-9_]*)*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsBlockPropOnlyRx = new(@"^\$(?:_|PSItem)(?:\.[A-Za-z_][A-Za-z0-9_]*)+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsBlockLiteralRx = new(@"^(?:\$(?:true|false|null)|[+-]?[0-9]+(?:\.[0-9]+)?(?:kb|mb|gb|tb|pb)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> WinNative = new(StringComparer.OrdinalIgnoreCase)
    {
        "ipconfig", "hostname", "whoami", "systeminfo", "netstat", "tasklist", "query", "quser", "qwinsta", "nslookup",
        "ping", "tracert", "route", "arp", "sc", "reg", "schtasks", "getmac", "driverquery", "w32tm",
        "bcdedit", "cmdkey", "klist", "findstr", "find", "where", "ver", "vol", "net", "manage-bde",
    };

    /// <summary>name 이 가리키는 허용 cmdlet 의 정식 이름 (별칭 포함). 없으면 null</summary>
    private static string? PsResolve(string name)
    {
        if (PsSources.TryGetValue(name, out var s)) return s;
        if (PsSinks.TryGetValue(name, out var k)) return k;
        return PsAliasMap.TryGetValue(name, out var a) ? a : null;
    }

    private static bool PsRemoteParam(string cmdlet, string p)
    {
        if (p == "cn" || p.StartsWith('_') || p.StartsWith("psc", StringComparison.Ordinal)) return true;
        var ipOk = PsIpAddressFilterCmdlets.Contains(cmdlet);   // 이 cmdlet 들의 -IPAddress 는 조회 조건
        if (PsRemoteParams.Any(b => !(ipOk && b == "ipaddress") && (b.StartsWith(p, StringComparison.Ordinal) || p.StartsWith(b, StringComparison.Ordinal)))) return true;
        return PsRemoteContains.Any(b => !(ipOk && b == "ipaddress") && p.Contains(b, StringComparison.Ordinal));
    }

    private static bool PsWriteParam(string p) =>
        PsWriteNameParts.Any(n => p.Contains(n, StringComparison.Ordinal)) || PsWriteFullNames.Any(n => n.StartsWith(p, StringComparison.Ordinal));

    private static bool PsReaderParam(string cmdlet, string p) =>
        PsReaderParams.TryGetValue(cmdlet, out var names) && names.Any(n => n.StartsWith(p, StringComparison.Ordinal));

    /// <summary>-이름 꼴의 낱말(숫자 -5 · 연산자 앞 - 단독은 아님)이면 매개변수 이름(소문자, :값 앞까지)을 돌려준다</summary>
    private static bool PsParamName(string word, out string name)
    {
        name = "";
        if (word.Length < 2 || word[0] != '-' || !(char.IsAsciiLetter(word[1]) || word[1] == '_')) return false;
        var colon = word.IndexOf(':');
        name = (colon < 0 ? word[1..] : word[1..colon]).ToLowerInvariant();
        return true;
    }

    // ---------------------------------------------------------------- PowerShell 낱말 분석

    private enum PsKind { Word, Str, Comma, Redir, Block }

    private sealed class PsTok
    {
        public PsKind Kind;
        public string Text = "";
        public List<PsTok> Inner = new();   // Block 의 안쪽 낱말
    }

    private static readonly Regex PsOptEqValueRx = new(@"^-[A-Za-z][A-Za-z0-9]*=[A-Za-z0-9]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool PsIsSep(char c) => char.IsWhiteSpace(c) || c is '|' or ';';

    /// <summary>
    /// 따옴표 문자열 하나를 읽는다 (s[i] 가 따옴표). 큰따옴표 안의 $ · 백틱은 실행·확장되므로 거부하고, 작은따옴표 안은 글자 그대로.
    /// 앞뒤에 다른 글자가 붙은 형태('a'b · a'b' · 'a''b' 의 이스케이프 따옴표 · '\'"\h\s")는 한 문자열로 이어 붙을 수 있어 거부한다
    /// </summary>
    private static bool PsReadString(string s, ref int i, bool afterParam, out PsTok tok, out string reason)
    {
        reason = "";
        tok = new PsTok { Kind = PsKind.Str };
        var q = s[i];
        if (i > 0)
        {
            var p = s[i - 1];
            if (!(char.IsWhiteSpace(p) || p is ',' or '|' or ';' or '{' || (p == ':' && afterParam)))
            { reason = "따옴표 문자열이 앞 글자에 붙어 있음"; return false; }
        }
        var end = s.IndexOf(q, i + 1);
        if (end < 0) { reason = "따옴표 짝이 맞지 않음"; return false; }
        var text = s.Substring(i + 1, end - i - 1);
        if (q == '"' && text.IndexOfAny(new[] { '$', '`', '@' }) >= 0) { reason = "큰따옴표 안 변수·이스케이프·@"; return false; }
        if (end + 1 < s.Length)
        {
            var a = s[end + 1];
            if (!(char.IsWhiteSpace(a) || a is ',' or '|' or ';' or '}')) { reason = "따옴표 문자열 뒤에 글자가 붙어 있음"; return false; }
        }
        tok.Text = text;
        i = end + 1;
        return true;
    }

    /// <summary>Where-Object · ForEach-Object 의 { } 블록 하나를 읽는다 (s[i] 가 '{'). 블록 안은 PsBlockWordOk 를 통과하는 낱말·문자열·쉼표만</summary>
    private static bool PsReadBlock(string s, ref int i, out PsTok tok, out string reason)
    {
        reason = "";
        tok = new PsTok { Kind = PsKind.Block };
        if (i == 0 || !char.IsWhiteSpace(s[i - 1])) { reason = "스크립트 블록이 앞 글자에 붙어 있음"; return false; }
        var j = i + 1;
        while (true)
        {
            if (j >= s.Length) { reason = "중괄호 짝이 맞지 않음"; return false; }
            var ch = s[j];
            if (char.IsWhiteSpace(ch)) { j++; continue; }
            if (ch == '}') break;
            if (ch == ',') { tok.Inner.Add(new PsTok { Kind = PsKind.Comma, Text = "," }); j++; continue; }
            if (ch is '\'' or '"')
            {
                if (!PsReadString(s, ref j, false, out var str, out reason)) return false;
                tok.Inner.Add(str);
                continue;
            }
            var k = j;
            while (k < s.Length && !char.IsWhiteSpace(s[k]) && s[k] is not (',' or '}'))
            {
                if ("{()[]|;&<>@`'\"".IndexOf(s[k]) >= 0) { reason = $"스크립트 블록 안의 허용되지 않는 글자 {s[k]}"; return false; }
                k++;
            }
            var word = s[j..k];
            if (!(PsBlockPropRx.IsMatch(word) || PsBlockLiteralRx.IsMatch(word) || PsBlockOps.Contains(word)))
            { reason = $"스크립트 블록 안의 허용되지 않는 식: {word}"; return false; }
            tok.Inner.Add(new PsTok { Kind = PsKind.Word, Text = word });
            j = k;
        }
        if (tok.Inner.Count == 0) { reason = "빈 스크립트 블록"; return false; }
        if (j + 1 < s.Length && !PsIsSep(s[j + 1])) { reason = "스크립트 블록 뒤에 글자가 붙어 있음"; return false; }
        i = j + 1;
        return true;
    }

    /// <summary>명령 전체를 문장(;·줄바꿈) → 구간(|) → 낱말로 나눈다. 제한 문법 밖의 글자·구조를 만나면 거부</summary>
    private static bool PsLex(string s, out List<List<List<PsTok>>> statements, out string reason)
    {
        var stmts = new List<List<List<PsTok>>>();
        statements = stmts;
        reason = "";
        var pipeline = new List<List<PsTok>>();
        var stage = new List<PsTok>();
        var n = s.Length;
        var i = 0;

        string? EndStatement()
        {
            if (stage.Count == 0) return pipeline.Count == 0 ? null : "파이프 뒤에 구간이 없음";   // 빈 문장(;; · 끝의 ;)은 건너뜀
            pipeline.Add(stage);
            stage = new();
            stmts.Add(pipeline);
            pipeline = new();
            return null;
        }

        while (i < n)
        {
            var c = s[i];
            if (c is ' ' or '\t') { i++; continue; }
            if (c is '\r' or '\n' or ';')
            {
                var why = EndStatement();
                if (why != null) { reason = why; return false; }
                i++;
                continue;
            }
            if (c == '|')
            {
                if (i + 1 < n && s[i + 1] == '|') { reason = "|| 연산자"; return false; }
                if (stage.Count == 0) { reason = "빈 파이프라인 구간"; return false; }
                pipeline.Add(stage);
                stage = new();
                i++;
                continue;
            }
            if (c == ',') { stage.Add(new PsTok { Kind = PsKind.Comma, Text = "," }); i++; continue; }
            if (c is '\'' or '"')
            {
                // findstr /C:"찾을 문자열" · /C:'..' — 따옴표 문자열이 /C: 에 붙은 하나의 인자 (공백이 있어도 한 인자). 안쪽에 $ · 백틱 없음
                if (stage.Count > 1 && stage[0].Kind == PsKind.Word && stage[^1].Kind == PsKind.Word && i > 0 && s[i - 1] == ':' &&
                    (stage[0].Text.Equals("findstr", StringComparison.OrdinalIgnoreCase) || stage[0].Text.Equals("findstr.exe", StringComparison.OrdinalIgnoreCase)) &&
                    stage[^1].Text.Length == 3 && stage[^1].Text[0] == '/' && (stage[^1].Text[1] is 'C' or 'c') && stage[^1].Text[2] == ':')
                {
                    if (!PsReadString(s, ref i, true, out var cstr, out reason)) return false;
                    if (cstr.Text.Length == 0 || cstr.Text.IndexOfAny(new[] { '$', '`' }) >= 0) { reason = "findstr /C: 문자열 안 $ · 백틱"; return false; }
                    stage[^1].Text += cstr.Text;
                    continue;
                }
                var afterParam = stage.Count > 0 && stage[^1].Kind == PsKind.Word && stage[^1].Text.StartsWith('-');
                if (!PsReadString(s, ref i, afterParam, out var str, out reason)) return false;
                stage.Add(str);
                continue;
            }
            if (c == '{')
            {
                if (!PsReadBlock(s, ref i, out var block, out reason)) return false;
                stage.Add(block);
                continue;
            }
            if (c == '>')
            {
                // 바로 앞에 붙은 한 글자(1~6 · *)는 스트림 번호 (2>$null · *>&1)
                if (stage.Count > 0 && stage[^1].Kind == PsKind.Word && stage[^1].Text.Length == 1 && "123456*".IndexOf(stage[^1].Text[0]) >= 0
                    && i >= 1 && s[i - 1] == stage[^1].Text[0] && (i < 2 || PsIsSep(s[i - 2])))
                    stage.RemoveAt(stage.Count - 1);
                var j = i + 1;
                if (j < n && s[j] == '>') { reason = "파일에 덧붙여 출력(>>)"; return false; }
                if (j + 1 < n && s[j] == '&' && s[j + 1] == '1') j += 2;
                else
                {
                    while (j < n && s[j] is ' ' or '\t') j++;
                    if (j + 5 > n || string.Compare(s, j, "$null", 0, 5, StringComparison.OrdinalIgnoreCase) != 0)
                    { reason = "파일로 출력(>)"; return false; }
                    j += 5;
                }
                if (j < n && !PsIsSep(s[j])) { reason = "리디렉션 뒤에 글자가 붙어 있음"; return false; }
                stage.Add(new PsTok { Kind = PsKind.Redir, Text = ">" });
                i = j;
                continue;
            }
            if ("$@`()[]&<}".IndexOf(c) >= 0) { reason = $"허용되지 않는 글자 {c} (변수·식·호출 연산자·하위 식·이스케이프)"; return false; }

            var k = i;
            while (k < n && !char.IsWhiteSpace(s[k]) && "|;,'\"{}()[]@$`><&".IndexOf(s[k]) < 0) k++;
            var word = s[i..k];
            // 예외: nslookup 의 -옵션=값 (-type=mx · -q=a — 값은 영숫자). 다른 명령의 = 는 PsCheckStage 가 거부하고 cmdlet 은 매개변수 문법에서 거부된다
            if (word.IndexOfAny(new[] { '=', '+', '!', '#' }) >= 0 && !PsOptEqValueRx.IsMatch(word)) { reason = $"대입·연산·주석 글자가 든 낱말: {word}"; return false; }
            if (word.Contains("::")) { reason = ".NET 정적 멤버 접근(::)"; return false; }
            stage.Add(new PsTok { Kind = PsKind.Word, Text = word });
            i = k;
        }
        var last = EndStatement();
        if (last != null) { reason = last; return false; }
        if (stmts.Count == 0) { reason = "명령 없음"; return false; }
        return true;
    }

    private static bool CheckPowerShell(string command, out string reason)
    {
        reason = "";
        // PowerShell 은 ‘ ’ ‚ ‛ “ ” „ 를 따옴표로, – — ― 를 '-' 로 받아들인다 → 이 판별기와 해석이 갈리므로 거부
        if (command.Any(c => c >= '‐' && c <= '‟')) { reason = "유니코드 따옴표·대시"; return false; }
        if (command.Contains("--%")) { reason = "인자 해석 중단(--%)"; return false; }
        // UNC 경로는 읽기만 해도 그 서버로 NTLM 인증을 보낸다. 문자열 안(작은따옴표 포함)이어도 거부
        if (HasUncPath(command)) { reason = "UNC 경로 (원격 서버로 NTLM 인증 전송)"; return false; }
        // 인증서 개인키(Cert: 드라이브의 PrivateKey 속성). HasPrivateKey(존재 여부)는 허용
        if (PsPrivateKeyRx.IsMatch(command)) { reason = "인증서 개인키(PrivateKey)"; return false; }
        if (!PsLex(command, out var statements, out reason)) return false;
        foreach (var pipeline in statements)
            for (var k = 0; k < pipeline.Count; k++)
                if (!PsCheckStage(pipeline[k], k == 0, out reason)) return false;
        return true;
    }

    /// <summary>한 파이프라인 구간. first 면 데이터 원본(또는 Windows 기본 명령), 아니면 파이프라인 도구</summary>
    private static bool PsCheckStage(List<PsTok> stage, bool first, out string reason)
    {
        reason = "";
        var toks = stage.Where(t => t.Kind != PsKind.Redir).ToList();
        if (toks.Count == 0 || toks[0].Kind != PsKind.Word) { reason = "명령 이름이 아님"; return false; }
        var name = toks[0].Text;
        if (name.Equals("sc", StringComparison.OrdinalIgnoreCase)) { reason = "PowerShell 5.1 의 sc 는 Set-Content 별칭 (sc.exe 로)"; return false; }
        var args = toks.Skip(1).ToList();
        var cmdlet = PsResolve(name);
        if (cmdlet != null)
        {
            if (first && !PsSources.Contains(cmdlet)) { reason = $"첫 구간에 올 수 없는 cmdlet(데이터 원본 아님): {name}"; return false; }
            if (!first && !PsSinks.Contains(cmdlet)) { reason = $"| 뒤에 올 수 없는 cmdlet(파이프라인 도구 아님): {name}"; return false; }
            if (!PsSecretArgsOk(cmdlet, args, first, out reason)) return false;
            return PsCmdletArgsOk(cmdlet, args, out reason);
        }

        var exe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (!WinNative.Contains(exe)) { reason = $"허용 목록에 없는 명령: {name}"; return false; }
        if (!first && !(exe.Equals("findstr", StringComparison.OrdinalIgnoreCase) || exe.Equals("find", StringComparison.OrdinalIgnoreCase)))
        { reason = $"| 뒤에 올 수 없는 명령: {name}"; return false; }
        // 기본 명령의 인자는 글자 그대로만 (쉼표 배열 · 스크립트 블록은 이 판별기가 인자 경계를 알 수 없다)
        if (args.Any(a => a.Kind is PsKind.Comma or PsKind.Block)) { reason = $"기본 명령에 배열·블록 인자: {name}"; return false; }
        var nativeArgs = args.Select(a => a.Text).ToList();
        if (nativeArgs.Any(x => x.Length == 0)) { reason = "빈 인자"; return false; }
        // -옵션=값 낱말은 렉서가 nslookup 용으로만 통과시킨다
        if (!exe.Equals("nslookup", StringComparison.OrdinalIgnoreCase) && args.Any(a => a.Kind == PsKind.Word && PsOptEqValueRx.IsMatch(a.Text)))
        { reason = $"= 가 든 옵션: {name}"; return false; }
        // 인자 안의 큰따옴표: PowerShell 5.1 은 " 가 든 인자를 이스케이프 없이 통째로 감싸 넘겨, 받는 프로그램이 여러 인자로 나눈다
        // (net user 'bob" "pw" "/add' → net.exe 는 bob · pw · /add 를 받음). 판정기가 본 인자 경계와 달라지므로 받지 않는다
        if (nativeArgs.Any(x => x.IndexOf('"') >= 0 || x.IndexOf('\\') >= 0 && x.IndexOf('\'') >= 0))
        { reason = $"기본 명령 인자에 따옴표: {name}"; return false; }
        if (!WinArgsOk(exe, nativeArgs)) { reason = $"쓰기 가능한 옵션: {name}"; return false; }
        if (!WinSecretOk(exe, nativeArgs, out reason)) return false;
        return true;
    }

    /// <summary>cmdlet 별 인자 규칙 (원격·출력 매개변수 · 무한 대기 · 변수 대입 매개변수 · cmdlet 별 문법)</summary>
    private static bool PsCmdletArgsOk(string cmdlet, List<PsTok> args, out string reason)
    {
        reason = "";
        var isWhere = cmdlet.Equals("Where-Object", StringComparison.OrdinalIgnoreCase);
        var isForEach = cmdlet.Equals("ForEach-Object", StringComparison.OrdinalIgnoreCase);
        // 쉼표는 낱말과 낱말 사이에만 (앞·뒤·연속 쉼표 거부)
        for (var k = 0; k < args.Count; k++)
            if (args[k].Kind == PsKind.Comma && (k == 0 || k == args.Count - 1 || args[k - 1].Kind == PsKind.Comma || args[k + 1].Kind == PsKind.Comma))
            { reason = $"쉼표 위치가 잘못됨 ({cmdlet})"; return false; }
        if (args.Any(a => a.Kind == PsKind.Block) && !(isWhere || isForEach)) { reason = $"스크립트 블록은 Where-Object · ForEach-Object 에만 ({cmdlet})"; return false; }
        if (args.Any(a => a.Kind == PsKind.Word && a.Text.StartsWith("--", StringComparison.Ordinal))) { reason = $"-- 로 시작하는 인자: {cmdlet}"; return false; }
        // -로 시작하는 낱말은 매개변수 문법(이름 + 끝 또는 :값)이어야 한다. PowerShell 은 -Wait.\x.log 의 이름을 Wait 로 읽는다
        foreach (var a in args)
            if (a.Kind == PsKind.Word && a.Text.StartsWith('-') && !PsParamGrammarRx.IsMatch(a.Text))
            { reason = $"매개변수 문법이 아닌 - 낱말 {a.Text} ({cmdlet})"; return false; }
        // 쉼표 목록 안의 -낱말(-Pattern foo , -Path:C:\x)도 매개변수로 읽힌다
        for (var k = 0; k < args.Count; k++)
            if (args[k].Kind == PsKind.Comma &&
                ((args[k - 1].Kind == PsKind.Word && args[k - 1].Text.StartsWith('-')) || (args[k + 1].Kind == PsKind.Word && args[k + 1].Text.StartsWith('-'))))
            { reason = $"쉼표 목록 안의 - 낱말 ({cmdlet})"; return false; }
        // 빈 인자('' · "")는 "인자 없음" 과 구분되지 않는 판정이 생길 수 있어 읽기 전용으로 보지 않는다 (sh · 기본 명령과 같은 기준)
        if (args.Any(a => a.Kind == PsKind.Str && a.Text.Length == 0)) { reason = "빈 인자"; return false; }

        if (isForEach)
        {
            // 블록 하나, 안은 $_.속성 읽기 하나뿐 (% Kill · -MemberName · 인자 없는 ForEach-Object 는 메서드 실행·파이프 속성 바인딩)
            if (args.Count == 1 && args[0].Kind == PsKind.Block && args[0].Inner.Count == 1 && args[0].Inner[0].Kind == PsKind.Word && PsBlockPropOnlyRx.IsMatch(args[0].Inner[0].Text))
                return true;
            reason = "ForEach-Object 는 { $_.속성 } 형태만";
            return false;
        }
        if (isWhere)
        {
            if (args.Count == 1 && args[0].Kind == PsKind.Block) return true;
            if (args.Any(a => a.Kind == PsKind.Block)) { reason = "Where-Object 블록 뒤·앞에 다른 인자"; return false; }
            // 단순 형태: Where-Object 속성 -eq 값 / Where-Object -Property 이름 -Match 값. 비교 연산자와 -Property · -Value 외의 매개변수는 거부
            foreach (var a in args.Where(a => a.Kind == PsKind.Word))
                if (PsParamName(a.Text, out var wp) && !PsWhereParams.Contains(wp)) { reason = $"Where-Object 의 허용되지 않는 매개변수 -{wp}"; return false; }
            return true;
        }
        if (cmdlet.Equals("Select-String", StringComparison.OrdinalIgnoreCase)) return PsSelectStringOk(args, out reason);

        if (cmdlet.Equals("Out-String", StringComparison.OrdinalIgnoreCase))
        {
            // 문자열 변환만 (-NoNewline 은 출력 형태가 달라져 거부). 허용: -Width 값 · -Stream (줄 단위로 내보낼 뿐 — 약어는 받지 않음)
            for (var k = 0; k < args.Count; k++)
            {
                if (args[k].Kind == PsKind.Word && args[k].Text.Equals("-Stream", StringComparison.OrdinalIgnoreCase)) continue;
                if (args[k].Kind == PsKind.Word && args[k].Text.Equals("-Width", StringComparison.OrdinalIgnoreCase) && k + 1 < args.Count && args[k + 1].Kind == PsKind.Word)
                { k++; continue; }
                reason = "Out-String 은 -Width · -Stream 만";
                return false;
            }
            return true;
        }
        if (cmdlet.Equals("Out-Null", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Out-Host", StringComparison.OrdinalIgnoreCase) ||
            cmdlet.Equals("Get-Unique", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count > 0) { reason = $"{cmdlet} 에 인자는 받지 않음"; return false; }
            return true;
        }

        // 부작용이 있는 WMI 클래스: Win32_PingStatus 는 Address 로 지정한 곳에 ICMP 를 보내고, Win32_Product 는 열거만 해도
        // 모든 MSI 패키지의 일관성 검사(복구)를 일으킨다. -Class · -ClassName · 위치 인자 · -Query · -Filter 어디에 있든 (따옴표 문자열 안 포함) 거부
        if ((cmdlet.Equals("Get-CimInstance", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Get-WmiObject", StringComparison.OrdinalIgnoreCase))
            && args.Any(a => a.Text.Contains("Win32_PingStatus", StringComparison.OrdinalIgnoreCase) || a.Text.Contains("Win32_Product", StringComparison.OrdinalIgnoreCase) ||
                                                                      a.Text.Contains("Win32_Environment", StringComparison.OrdinalIgnoreCase)))
        { reason = $"부작용이 있거나 환경 변수를 읽는 WMI 클래스 Win32_PingStatus · Win32_Product · Win32_Environment ({cmdlet})"; return false; }

        // 클래스 이름 와일드카드(Win32_Pro*)로 위 이름 검사를 피하지 못하게: * ? 는 '-Property *' 같은 낱개 '*' 와
        // 'SELECT * FROM 클래스' 형태의 WQL 에서만 허용 (WQL 의 FROM 은 와일드카드를 받지 않는다)
        if ((cmdlet.Equals("Get-CimInstance", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Get-WmiObject", StringComparison.OrdinalIgnoreCase))
            && args.Any(a =>
            {
                var t = a.Text.Trim('\'', '"');
                if (t.IndexOf('*') < 0 && t.IndexOf('?') < 0) return false;
                if (t == "*") return false;
                return !WqlSelectStar.IsMatch(t);
            }))
        { reason = $"WMI 클래스 이름에 와일드카드 ({cmdlet})"; return false; }

        foreach (var a in args)
        {
            if (a.Kind != PsKind.Word || !PsParamName(a.Text, out var p)) continue;
            if (PsParamRejected(cmdlet, p, a.Text, out reason)) return false;
        }
        if (cmdlet.Equals("Get-Counter", StringComparison.OrdinalIgnoreCase) && !PsCounterLimitsOk(args, out reason)) return false;
        return true;
    }

    /// <summary>Get-Counter 의 표본 수(-MaxSamples ≤ 60)와 간격(-SampleInterval ≤ 10) 상한. 약어·:값 형태 포함, 값이 숫자가 아니면 거부</summary>
    private static bool PsCounterLimitsOk(List<PsTok> args, out string reason)
    {
        reason = "";
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p)) continue;
            var max = "maxsamples".StartsWith(p, StringComparison.Ordinal) ? 60 : "sampleinterval".StartsWith(p, StringComparison.Ordinal) ? 10 : -1;
            if (max < 0) continue;
            var colon = args[k].Text.IndexOf(':');
            string? val = colon >= 0 && colon < args[k].Text.Length - 1 ? args[k].Text[(colon + 1)..]
                : k + 1 < args.Count && args[k + 1].Kind == PsKind.Word ? args[k + 1].Text : null;
            if (val == null || !IntAtMost(val, max)) { reason = $"Get-Counter 의 {args[k].Text} 값이 없거나 상한({max})을 넘음"; return false; }
        }
        return true;
    }

    /// <summary>0 이상의 십진수 문자열이고 max 이하 (자릿수 9 이하)</summary>
    private static bool IntAtMost(string s, int max) =>
        s.Length is >= 1 and <= 9 && s.All(char.IsAsciiDigit) && int.Parse(s, System.Globalization.CultureInfo.InvariantCulture) <= max;

    /// <summary>매개변수 하나(p 는 소문자 이름)가 거부 대상인가</summary>
    private static bool PsParamRejected(string cmdlet, string p, string raw, out string reason)
    {
        reason = "";
        if (PsRemoteParam(cmdlet, p)) { reason = $"원격 컴퓨터·서버 지정 매개변수 {raw} ({cmdlet})"; return true; }
        if (PsCommonVarParams.Any(v => v.StartsWith(p, StringComparison.Ordinal))) { reason = $"변수에 담는 공통 매개변수 {raw} ({cmdlet})"; return true; }
        if (PsWaitParams.Any(v => v.StartsWith(p, StringComparison.Ordinal))) { reason = $"끝나지 않고 기다리는 매개변수 {raw} ({cmdlet})"; return true; }
        // Get-Help -Online · -ShowWindow 는 창·브라우저를 연다
        if (p.Length >= 2 && ("online".StartsWith(p, StringComparison.Ordinal) || "showwindow".StartsWith(p, StringComparison.Ordinal)))
        { reason = $"창·브라우저를 여는 매개변수 {raw} ({cmdlet})"; return true; }
        if (PsWriteParam(p) && !PsReaderParam(cmdlet, p)) { reason = $"출력·경로 매개변수 {raw} ({cmdlet})"; return true; }
        return false;
    }

    /// <summary>
    /// | 뒤의 Select-String: 파이프 입력만 검색한다. -Path · -LiteralPath (두 번째 위치 인자도 -Path) 로 파일을 읽지 못하게
    /// 정해진 스위치와 -Pattern · -Context 값 하나 + 패턴 위치 인자 하나만 허용 (약어 불가)
    /// </summary>
    private static bool PsSelectStringOk(List<PsTok> args, out string reason)
    {
        reason = "";
        var switches = new[] { "simplematch", "casesensitive", "quiet", "list", "notmatch", "allmatches", "noemphasis" };
        var hasPattern = false;
        var positional = 0;
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            if (a.Kind == PsKind.Comma) continue;   // 쉼표 목록의 일부 (-Pattern a,b · -Context 2,3) — 앞 낱말과 한 인자
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                // -이름:값 형태도 이름으로 본다 (-Path:C:\x · -LiteralPath:값 이 위치 인자로 오인돼 통과하던 우회)
                var colon = a.Text.IndexOf(':');
                var attached = colon >= 0 && colon < a.Text.Length - 1;   // 값이 콜론 뒤에 붙어 있다
                if (switches.Contains(p)) continue;
                if (p is "pattern" or "context")
                {
                    if (attached)
                    {
                        if (p == "pattern") hasPattern = true;
                        while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;
                        continue;
                    }
                    if (k + 1 >= args.Count || args[k + 1].Kind is PsKind.Comma or PsKind.Block || (args[k + 1].Kind == PsKind.Word && PsParamName(args[k + 1].Text, out _)))
                    { reason = "Select-String 매개변수에 값이 없음"; return false; }
                    if (p == "pattern") hasPattern = true;
                    k++;
                    while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;   // 값 뒤에 쉼표로 이어진 값들
                    continue;
                }
                reason = $"Select-String 의 허용되지 않는 매개변수 -{p} (파일 경로 지정 불가)";
                return false;
            }
            if (a.Kind is PsKind.Word or PsKind.Str)
            {
                positional++;
                while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;
                continue;
            }
            reason = "Select-String 의 허용되지 않는 인자";
            return false;
        }
        // 위치 인자 하나는 패턴. 둘째부터는 -Path 라서 거부
        if (positional > 1 || (positional == 1 && hasPattern) || (positional == 0 && !hasPattern))
        { reason = "Select-String 은 패턴 하나만 (파일 경로 지정 불가)"; return false; }
        return true;
    }

    // ================================================================ cmd

    /// <summary>
    /// cmd 에서 %이름% 으로 써도 되는 환경 변수 (값에 큰따옴표·&amp;·|·&lt;·&gt; 가 들어갈 수 없는 시스템 변수·동적 변수).
    /// 사용자가 값을 정할 수 있는 PATH · TEMP · TMP · USERPROFILE · HOMEPATH · USERNAME 과 CMDCMDLINE · CMDEXTVERSION · 사용자 정의 변수는 제외
    /// (ERRORLEVEL · RANDOM 은 숫자라 넣는다. DATE · TIME 은 값에 공백이 들어가(00~09시는 앞 공백, en-US 날짜는 "Mon 12/23/2026") 인자가 쪼개진다 —
    ///  net user administrator%TIME% → net user administrator 9:05 → 이 이름의 비밀번호 변경. CD · APPDATA · LOCALAPPDATA 처럼 폴더 · 사용자 이름이 들어가 &amp; · 공백을 담을 수 있는 변수도 넣지 않는다)
    /// </summary>
    private static readonly HashSet<string> CmdSafeVars = new(StringComparer.OrdinalIgnoreCase)
    {
        "COMPUTERNAME", "USERDOMAIN", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA", "PATHEXT", "HOMEDRIVE",
        "ERRORLEVEL", "RANDOM",
    };

    private static bool CheckCmd(string command, out string reason)
    {
        reason = "";
        var bare = StripQuoted(command, cmd: true);   // cmd 는 큰따옴표만 따옴표
        if (HasUnbalancedQuotes(command, cmd: true)) { reason = "따옴표 짝이 맞지 않음"; return false; }
        if (bare.Contains('^')) { reason = "이스케이프(^)"; return false; }   // ^" ^& 로 따옴표·구분자 해석이 어긋남
        if (HasUncPath(command)) { reason = "UNC 경로 (원격 서버로 NTLM 인증 전송)"; return false; }
        // %VAR% 확장은 파싱 전에 (따옴표 안에서도) 일어난다 → 단순 %이름% 만 허용, %VAR:a=b% · %VAR:~n% 치환과 !지연 확장! 거부
        if (command.Contains('!')) { reason = "지연 확장(!)"; return false; }
        // 확장되는 값에 따옴표·& · | · < · > 가 들어갈 수 없는 고정 목록의 변수만 허용 — %CMDCMDLINE% 은 이 명령 줄 전체(따옴표 포함)로 확장돼
        // echo "%CMDCMDLINE% & net user x P /add & " 처럼 따옴표 짝을 어긋나게 한다. 목록 밖 변수(사용자가 만든 값 포함)는 거부
        if (Regex.Replace(command, @"%([A-Za-z_][\w()]*)%", m => CmdSafeVars.Contains(m.Groups[1].Value) ? "" : m.Value).Contains('%'))
        { reason = "변수 치환·부분 문자열 확장(%) 또는 허용 목록에 없는 변수"; return false; }
        var noNul = Regex.Replace(bare, @"(\d)?>\s*nul(?![^\s&|)])|2>&1", " ", RegexOptions.IgnoreCase);
        if (noNul.Contains('>')) { reason = "파일로 출력(>)"; return false; }
        if (bare.Contains('%') && Regex.IsMatch(bare, @"%[^%\s]+%.*\(")) { reason = "변수 확장 실행"; return false; }
        foreach (var seg in SplitSegments(command, DoubleQuoteOnly, singleAmpIsSeparator: true))
        {
            var t = Tokens(seg, DoubleQuoteOnly);
            if (t.Any(x => x.Length == 0)) { reason = "빈 인자"; return false; }
            if (t.Count == 0) continue;
            var first = t[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[0][..^4] : t[0];
            var args = t.Skip(1).ToList();
            // 비밀 경로·레지스트리 (dir · echo 는 파일 내용을 읽지 않으므로 제외)
            if (!first.Equals("dir", StringComparison.OrdinalIgnoreCase) && !first.Equals("echo", StringComparison.OrdinalIgnoreCase) &&
                !WinSecretOk(first, args, out var secretWhy))
            { reason = secretWhy; return false; }
            if (first.Equals("dir", StringComparison.OrdinalIgnoreCase) || first.Equals("type", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("echo", StringComparison.OrdinalIgnoreCase) ||
                // sort 는 /o 출력 파일 옵션이 있어 WinArgsOk 의 인자 경계 검사·조각 분할을 거친다 (sort /+1\" /o out.txt /+1\" x 우회)
                first.Equals("sort", StringComparison.OrdinalIgnoreCase) && WinArgsOk("sort", args))
                continue;   // (set 은 인자 없이 쓰면 환경 변수 전체, set AWS 처럼 접두어를 주면 그 변수들을 출력한다 → 허용하지 않는다)
            if (WinNative.Contains(first) && WinArgsOk(first, args)) continue;
            reason = $"허용 목록에 없는 명령/옵션: {seg}";
            return false;
        }
        return true;
    }

    /// <summary>Windows 기본 명령의 읽기 전용 사용 형태</summary>
    private static bool WinArgsOk(string exe, List<string> a)
    {
        // 인자 경계: 판정기가 본 인자 하나가 받는 프로그램에서 여럿으로 나뉠 수 있다 —
        // query.exe 는 quser·qwinsta 를 부르며 인자를 따옴표 없이 다시 이어 붙이고, PowerShell 5.1 은 끝이 \ 인 공백 포함 인자를
        // "a b\" 로 감싸(\ 이스케이프 없음) 다음 인자와 합쳐지며, cmd 의 x\" … \" 는 받는 쪽에서 \" 가 글자 따옴표가 된다.
        // 그래서 ① 경계를 흐리는 형태(큰따옴표, 공백이 있고 \ 로 끝남, \ 뒤 공백)는 받지 않고
        // ② 아래 옵션 검사는 각 인자를 공백으로 나눈 조각으로 한다 (query user 'x /server:host' 의 /server 도 보이게)
        if (a.Any(x => x.IndexOf('"') >= 0 || x.Contains("\\ ") || x.Contains("\\\t") ||
                       x.EndsWith('\\') && x.Any(c => c is ' ' or '\t')))
            return false;
        var origCount = a.Count;   // 인자 수는 원래 인자로 센다 — net localgroup "Remote Desktop Users" 는 인자 2개 (net.exe 는 다시 나누지 않음)
        a = a.SelectMany(x => x.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)).ToList();
        string A(int i) => i < a.Count ? a[i].ToLowerInvariant() : "";
        bool HasRx(string pattern) => a.Any(x => Regex.IsMatch(x, pattern, RegexOptions.IgnoreCase));
        // 원격 컴퓨터 지정은 그 서버로 NTLM 인증을 보낸다 (공격자 서버면 해시 유출): /node: (wmic), /server: (query·quser),
        // /computer: (w32tm), /s 서버 (tasklist·systeminfo·schtasks·getmac·driverquery — findstr 의 /s 는 하위 폴더라 제외)
        if (HasRx(@"^[-/](node|server|computer)(:|$)")) return false;
        if (exe.ToLowerInvariant() is "tasklist" or "systeminfo" or "schtasks" or "getmac" or "driverquery" && HasRx(@"^[-/]s$")) return false;
        // 옵션 모양(-… · /…) 낱말에 . 이 있으면 -s.host 처럼 옵션 이름 뒤에 값이 붙은 원격 호스트·경로일 수 있다 (tasklist -s.host)
        if (a.Any(x => x.Length > 1 && x[0] is '-' or '/' && x.Contains('.'))) return false;
        switch (exe.ToLowerInvariant())
        {
            case "ipconfig": return !HasRx(@"^[-/](release|renew|flushdns|registerdns|setclassid)");
            case "ping": return PingOk(a);
            case "tracert": return TracertOk(a);
            case "nslookup": return NslookupOk(a);
            case "netstat": return !a.Any(x => x.All(char.IsAsciiDigit));   // 숫자 인자는 반복 간격 (netstat 5 → 끝나지 않음)
            // sc \\server query 는 UNC 검사(HasUncPath)에서 이미 거부된다
            case "sc": return A(0) is "query" or "queryex" or "qc" or "qdescription" or "qfailure" or "qtriggerinfo" or "qprivs" or "qsidtype" or "enumdepend" or "getdisplayname" or "getkeyname";
            case "reg": return A(0) == "query";
            case "schtasks": return A(0) is "/query" or "-query" && !HasRx(@"^[-/](create|delete|change|run|end)");
            // wmic 은 허용 목록에서 뺐다 (Win32_Product 열거 등 부작용 있는 클래스를 이름 필터로 가려낼 수 없음 — Get-CimInstance 는 클래스 이름을 검사한다)
            case "route": return A(0) == "print" && !HasRx(@"^[-/][fp]$");
            case "arp": return A(0) is "-a" or "-g" or "/a" && !HasRx(@"^[-/][ds]$");
            case "w32tm": return (A(0).StartsWith("/query") || A(0) == "/tz" || A(0) == "/stripchart") && !HasRx(@"^/(config|resync|register|unregister|debug)(:|$)");   // /query /configuration 은 조회
            case "bcdedit": return a.All(x => !(x.StartsWith('/') || x.StartsWith('-')) || x.Equals("/enum", StringComparison.OrdinalIgnoreCase) || x.Equals("/v", StringComparison.OrdinalIgnoreCase));
            case "cmdkey": return a.Count > 0 && a.All(x => x.StartsWith("/list", StringComparison.OrdinalIgnoreCase));
            case "klist": return a.Count == 0 || (a.Count == 1 && A(0) is "tickets" or "tgt" or "sessions");   // get · purge 등은 티켓을 요청·삭제 (get 은 KDC 로 네트워크 요청)
            case "manage-bde": return A(0) is "-status" or "/status" && a.Skip(1).All(x => !x.StartsWith('-') && !x.StartsWith('/'));
            case "net":
                if (a.Any(x => x.StartsWith('/') || x.StartsWith('-') || x.Contains('*') || x.IndexOfAny(new[] { ',', ';', '=' }) >= 0)) return false;
                // net view 는 네트워크 조회(컴퓨터 목록 · 서버 공유 — SMB 접속)라 뺐다
                return (A(0) is "start" or "share" or "session" or "statistics" or "config" or "use" or "accounts" && a.Count == 1)
                       || (A(0) is "localgroup" or "user" or "group" && origCount <= 2);
            case "query": return A(0) is "user" or "session" or "process";   // termserver 는 네트워크 조회
            case "sort": return !HasRx(@"^[-/]o");   // /o 출력 파일 (긴 형태 /output 포함)
            default: return true;   // hostname, whoami, systeminfo, quser, tasklist, getmac ...
        }
    }

    private static readonly Regex WinOptRx = new(@"^[-/]([A-Za-z0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// ping: 끝나는 형태만. -t 는 끝나지 않고, -n(≤10) · -l(≤1500) · -w(≤5000) 는 상한이 있다. 허용 옵션 -a -4 -6 -f -n -l -w -i(≤255), 대상은 하나
    /// </summary>
    private static bool PingOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var m = WinOptRx.Match(a[i]);
            if (!m.Success) { targets++; continue; }
            var name = m.Groups[1].Value.ToLowerInvariant();
            switch (name)
            {
                case "a" or "4" or "6" or "f": continue;
                case "n" or "l" or "w" or "i":
                    if (i + 1 >= a.Count || !IntAtMost(a[i + 1], name switch { "n" => 10, "l" => 1500, "w" => 5000, _ => 255 })) return false;
                    i++;
                    continue;
                default: return false;   // -t · -r · -s · -j · -k · -S · -c · -p · -R · -v 등
            }
        }
        return targets == 1;
    }

    /// <summary>tracert: -d · -4 · -6 · -h(≤30) · -w(≤5000) 만, 대상은 하나 (-j 는 경유지 지정, 그 밖은 모름)</summary>
    private static bool TracertOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var m = WinOptRx.Match(a[i]);
            if (!m.Success) { targets++; continue; }
            var name = m.Groups[1].Value.ToLowerInvariant();
            switch (name)
            {
                case "d" or "4" or "6": continue;
                case "h" or "w":
                    if (i + 1 >= a.Count || !IntAtMost(a[i + 1], name == "h" ? 30 : 5000)) return false;
                    i++;
                    continue;
                default: return false;
            }
        }
        return targets == 1;
    }

    /// <summary>
    /// nslookup: 인자 없이 실행하면 대화형(끝나지 않음)이고 두 번째 위치 인자는 질의할 서버 지정이다 → 위치 인자는 정확히 하나.
    /// 옵션은 -옵션 · -옵션=값 (값은 영숫자)만 (-type=mx · -q=a · -timeout=5)
    /// </summary>
    private static bool NslookupOk(List<string> a)
    {
        var positional = 0;
        foreach (var x in a)
        {
            if (x[0] == '-')
            {
                if (!Regex.IsMatch(x, @"^-[A-Za-z][A-Za-z0-9]*(=[A-Za-z0-9]+)?\z", RegexOptions.CultureInvariant)) return false;
                continue;
            }
            if (x[0] == '/') return false;
            positional++;
        }
        return positional == 1;
    }
}
