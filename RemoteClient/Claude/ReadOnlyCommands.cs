// run_command 읽기 전용 판별의 진입점 · 공통 문자열 도구(따옴표·토큰·옵션 헬퍼)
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
public static partial class ReadOnlyCommands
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

    public static bool IsReadOnly(string command, CommandShell shell, out string reason) => IsReadOnly(command, shell, null, out reason);

    /// <summary>knownHosts: 등록된 호스트의 주소들 (McpHelpers.HostAddresses) — ping · dig · nslookup 등의 대상으로 자동 승인할 수 있는 이름</summary>
    public static bool IsReadOnly(string command, CommandShell shell, IEnumerable<string>? knownHosts) => IsReadOnly(command, shell, knownHosts, out _);

    public static bool IsReadOnly(string command, CommandShell shell, IEnumerable<string>? knownHosts, out string reason) =>
        IsReadOnly(command, shell, knownHosts, linux: true, out reason);

    /// <summary>linux: 대상이 모두 리눅스로 확인됐다 (ServerOsKind.IsConfirmedLinux). false 면 BSD 에서 뜻이 다른 옵션(ps -e 는 환경 변수 표시)을 받지 않는다 — 서버에 실행하는 곳은 꼭 넘긴다.
    /// terminal: 사용자의 대화형 셸(터미널 탭)에 입력한다 — 별칭 · 함수가 있어 which · command -v 가 그 본문을 보여 줄 수 있다</summary>
    public static bool IsReadOnly(string command, CommandShell shell, IEnumerable<string>? knownHosts, bool linux, bool terminal = false)
    {
        _terminal = terminal;
        try { return IsReadOnly(command, shell, knownHosts, linux, out _); }
        finally { _terminal = false; }
    }

    private static bool IsReadOnly(string command, CommandShell shell, IEnumerable<string>? knownHosts, bool linux, out string reason)
    {
        _knownHosts = KnownHostSet(knownHosts);
        _notLinux = !linux;
        try { return IsReadOnlyCore(command, shell, out reason); }
        finally { _knownHosts = null; _notLinux = false; }
    }

    /// <summary>대상이 리눅스로 확인되지 않았다 (ps · netstat · vmstat · iostat · hostname 이 본다)</summary>
    [ThreadStatic] private static bool _notLinux;

    /// <summary>대화형 셸에 입력하는 명령이다 (which · command 가 본다)</summary>
    [ThreadStatic] private static bool _terminal;

    private static bool IsReadOnlyCore(string command, CommandShell shell, out string reason)
    {
        reason = "";
        // 보이지 않는 글자(U+00AD 소프트 하이픈 · U+200B~200D 폭 없는 공백 · U+FEFF · U+034F · U+2060 · U+180E 등)는 PowerShell 매개변수 이름 매칭·ipconfig 가 무시한다
        // (ipconfig /re<U+00AD>lease, Get-Content x -W<U+00AD>ait) → 판별기가 본 글자와 실제 실행이 달라진다. 셸 종류와 무관하게
        // 인쇄 가능한 ASCII(0x20–0x7E)와 \t \r \n 만 받는다 (한글 검색어 등은 승인 창으로 간다 — 의도된 결과)
        if (command.Any(c => !(c is >= ' ' and <= '~' or '\t' or '\r' or '\n')))
        { reason = "ASCII 가 아닌 글자(보이지 않는 글자 포함)"; return false; }
        command = command.Trim(' ', '\t', '\r', '\n');
        if (command.Length == 0 || command.Length > MaxAutoApproveLength) { reason = "빈 명령이거나 너무 김"; return false; }
        // 줄바꿈: 자동 승인은 한 줄 명령만이다 — 줄마다 읽기 전용이어도(df -h⏎free -m) 승인 창으로 보낸다 (의도된 결정, ReadOnlyBypassTests 가 고정).
        // 여러 조회는 ; 나 && 로 이으면 된다. 아래 분해기들의 줄바꿈 처리는 이 검사가 바뀌어도 안전하도록 남겨 둔 것이다
        if (command.IndexOfAny(new[] { '\r', '\n' }) >= 0) { reason = "줄바꿈 (여러 줄 명령)"; return false; }
        // 인자에 실린 값도 서버로 가는 데이터다 (grep <인코딩한 비밀> /var/log/syslog) — 길고 뜻 없는 낱말 · 글자가 많은 인자는 승인 창으로
        if (CarriesData(command, shell, out reason)) return false;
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

    /// <summary>
    /// 공백 기준 토큰(따옴표 안 공백 유지, 따옴표 제거)과 각 토큰에서 따옴표가 한 번이라도 열렸는지(Quoted)를 함께 돌려준다.
    /// 빈 따옴표('' · "")도 빈 토큰으로 남긴다 — 셸은 빈 인자를 넘기므로(kubectl -n '' delete … 의 '' 가 -n 의 값), 버리면 하위 명령 판정이 어긋난다.
    /// 따옴표로 감싼 리디렉션 낱말("2>&amp;1", "&gt;nul", "&gt;" 등)을 실제 셸 리디렉션으로 오인해 벗겨내지 않기 위해 사용한다.
    /// </summary>
    internal static List<(string Text, bool Quoted)> TokensWithQuote(string s, string quotes)
    {
        var list = new List<(string Text, bool Quoted)>();
        var sb = new StringBuilder();
        var has = false;
        var quoted = false;
        char quote = '\0';
        foreach (var c in s)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else sb.Append(c); continue; }
            if (quotes.IndexOf(c) >= 0) { quote = c; has = true; quoted = true; continue; }
            if (c is ' ' or '\t' or '\n' or '\r') { if (has || sb.Length > 0) { list.Add((sb.ToString(), quoted)); sb.Clear(); has = false; quoted = false; } continue; }
            sb.Append(c);
            has = true;
        }
        if (has || sb.Length > 0) list.Add((sb.ToString(), quoted));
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

    /// <summary>작은따옴표 문자열들의 안쪽 내용</summary>
    private static IEnumerable<string> SingleQuotedInner(string s) =>
        QuotedRx.Matches(s).Where(m => m.Value[0] == '\'').Select(m => m.Value[1..^1]);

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

    /// <summary>
    /// --xxx 긴 옵션이 금지 이름의 접두어다. GNU getopt_long 은 모호하지 않은 접두어(--out → --output)를 받아들이므로
    /// 모호한 접두어까지 포함해 막는다.
    /// </summary>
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

}
