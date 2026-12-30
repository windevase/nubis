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

    /// <summary>
    /// send_to_terminal 전용 읽기 전용 판별: IsReadOnly 를 통과하고, 어느 구간에서도 현재 폴더를 바꾸는 명령
    /// (cd · chdir · pushd · popd · sl · Set-Location · Push-Location · Pop-Location)을 쓰지 않는다.
    /// </summary>
    internal static bool IsReadOnlyForTerminal(string command, CommandShell shell)
    {
        if (!IsReadOnly(command, shell)) return false;
        command = command.Trim(' ', '\t', '\r', '\n');
        return shell switch
        {
            CommandShell.Sh => !ShHasCdSegment(command) && !ShHasPagerSegment(command),
            CommandShell.Cmd => !CmdHasCdSegment(command),
            CommandShell.PowerShell => !PsHasCdSegment(command),
            _ => false,
        };
    }

    private static bool UnwrapShSegment(string seg, out string cmd, out List<string> args)
    {
        cmd = "";
        args = new List<string>();
        var t = TokensWithQuote(seg, BothQuotes);
        while (t.Count > 0)
        {
            if (t[0].Text == "sudo") { t.RemoveAt(0); while (t.Count > 0 && t[0].Text is "-n" or "-E" or "-H") t.RemoveAt(0); continue; }
            if (t[0].Text == "timeout" && t.Count > 1 && Regex.IsMatch(t[1].Text, @"^\d+(?:\.\d+)?[smhd]?$", RegexOptions.CultureInvariant))
            {
                t.RemoveRange(0, 2);
                continue;
            }
            if (t[0].Text == "nice") { t.RemoveAt(0); continue; }
            break;
        }
        if (t.Count == 0) return false;
        var name = t[0].Text;
        if (name.Contains('/'))
        {
            var dir = SafeBinDirs.FirstOrDefault(d => name.StartsWith(d, StringComparison.Ordinal));
            if (dir != null && !name.Contains("..") && !name[dir.Length..].Contains('/')) name = name[dir.Length..];
        }
        cmd = name;
        args = StripRedirectWords(t.Skip(1).ToList());
        return true;
    }

    private static bool ShHasCdSegment(string command)
    {
        foreach (var (seg, _) in SplitShSegments(command))
        {
            if (!UnwrapShSegment(seg, out var cmd, out _)) continue;
            if (cmd is "cd" or "pushd" or "popd") return true;
        }
        return false;
    }

    private static bool ShHasPagerSegment(string command)
    {
        var segs = SplitShSegments(command);
        for (var i = 0; i < segs.Count; i++)
        {
            var isPiped = i + 1 < segs.Count && segs[i + 1].Sep == "|";
            if (isPiped) continue;
            if (!UnwrapShSegment(segs[i].Text, out var cmd, out var args)) continue;
            if (cmd is not ("journalctl" or "systemctl" or "timedatectl" or "localectl" or "loginctl" or "dmesg")) continue;
            if (cmd == "dmesg")
            {
                if (DmesgUsesPager(args) && !DmesgHasNoPager(args)) return true;
                continue;
            }
            if (cmd == "journalctl")
            {
                if (JournalHasNoPager(args)) continue;
                return true;
            }
            var flags = cmd == "systemctl" ? SystemctlFlags : CtlFlags;
            if (CtlHasNoPager(args, flags)) continue;
            if (cmd == "systemctl" && SubStart(args, out var subIdx, SystemctlFlags)
                && At(args, subIdx) is "is-active" or "is-enabled" or "is-failed")
                continue;
            return true;
        }
        return false;
    }

    private static bool DmesgUsesPager(List<string> args)
    {
        foreach (var x in args)
        {
            if (x == "--") return false;
            if (ShortHas(x, "H") || LongPrefix(x, "human")) return true;
        }
        return false;
    }

    private static readonly HashSet<string> DmesgLongFlags = new(StringComparer.Ordinal)
    {
        "ctime", "show-delta", "reltime", "notime", "decode", "human", "kernel", "userspace",
        "raw", "syslog", "force-prefix", "help", "version", "json", "nopager",
    };

    private static readonly HashSet<string> DmesgLongValue = new(StringComparer.Ordinal)
    {
        "file", "facility", "level", "buffer-size", "since", "until", "time-format",
    };

    private static bool DmesgHasNoPager(List<string> args)
    {
        const string shortFlags = "CcdDeEhHJkLPprStTuVWwx";
        const string shortValue = "FflsMN";
        var noPager = false;
        for (var i = 0; i < args.Count; i++)
        {
            var x = args[i];
            if (x == "--") break;
            if (x.Length < 2 || x[0] != '-') continue;
            if (x[1] == '-')
            {
                var eq = x.IndexOf('=');
                var hasValue = eq >= 0;
                var name = hasValue ? x[2..eq] : x[2..];
                if (name == "nopager") { if (hasValue) return false; noPager = true; continue; }
                if (name == "color") continue;
                if (DmesgLongFlags.Contains(name)) { if (hasValue) return false; continue; }
                if (DmesgLongValue.Contains(name)) { if (!hasValue) { if (i + 1 >= args.Count) return false; i++; } continue; }
                return false;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (c == 'P') { noPager = true; continue; }
                if (shortFlags.IndexOf(c) >= 0) continue;
                if (shortValue.IndexOf(c) >= 0)
                {
                    if (k == x.Length - 1) { if (i + 1 >= args.Count) return false; i++; }
                    break;
                }
                return false;
            }
        }
        return noPager;
    }

    private static bool JournalHasNoPager(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var x = args[i];
            if (!x.StartsWith('-') || Regex.IsMatch(x, @"^-\d+$")) continue;
            if (x == "--") return false;
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var name = x[2..];
                var eq = name.IndexOf('=');
                var hasValue = eq >= 0;
                if (hasValue) name = name[..eq];
                if (name == "no-pager" && !hasValue) return true;
                if (JournalLongFlags.Contains(name)) { if (hasValue) return false; continue; }
                if (JournalLongOptional.Contains(name)) continue;
                if (JournalLongValue.Contains(name)) { if (!hasValue) i++; continue; }
                return false;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (JournalShortFlags.IndexOf(c) >= 0) continue;
                if (c is 'n' or 'b') break;
                if (JournalShortValue.IndexOf(c) >= 0)
                {
                    if (k == x.Length - 1) i++;
                    break;
                }
                return false;
            }
        }
        return false;
    }

    private static bool CtlHasNoPager(List<string> args, string[] flags)
    {
        for (var k = 0; k < args.Count; k++)
        {
            var x = args[k];
            if (x == "--") return false;
            if (x != "--no-pager") continue;
            if (k == 0) return true;
            var prev = args[k - 1];
            if (!prev.StartsWith('-')) return true;
            if (prev.StartsWith("--", StringComparison.Ordinal) && prev.Contains('=')) return true;
            if (flags.Any(f => !f.EndsWith('=') && f == prev)) return true;
            if (IsShortOpt(prev) && prev.Skip(1).All(c => flags.Any(f => f.Length == 2 && f[0] == '-' && f[1] == c))) return true;
        }
        return false;
    }

    private static bool CmdHasCdSegment(string command)
    {
        foreach (var (seg, _) in SplitCmdSegments(command))
        {
            var t = TokensWithQuote(seg, DoubleQuoteOnly);
            if (t.Count == 0) continue;
            var first = t[0].Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[0].Text[..^4] : t[0].Text;
            if (first.ToLowerInvariant() is "cd" or "chdir" or "pushd" or "popd") return true;
        }
        return false;
    }

    private static bool PsHasCdSegment(string command)
    {
        if (!PsLex(command, out var statements, out _)) return true;
        foreach (var pipeline in statements)
        {
            foreach (var stage in pipeline)
            {
                var first = stage.FirstOrDefault(t => t.Kind != PsKind.Redir);
                if (first is not { Kind: PsKind.Word }) continue;
                var name = first.Text;
                if (IsPsCdCommand(name)) return true;
                var resolved = PsResolve(name);
                if (resolved != null && IsPsCdCommand(resolved)) return true;
            }
        }
        return false;
    }

    private static bool IsPsCdCommand(string name) =>
        name.ToLowerInvariant() is "cd" or "chdir" or "sl" or "set-location" or "pushd" or "push-location" or "popd" or "pop-location";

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

    /// <summary>
    /// 공백 기준 토큰과 각 토큰에서 따옴표가 한 번이라도 열렸는지(Quoted)를 함께 돌려준다.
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

}
