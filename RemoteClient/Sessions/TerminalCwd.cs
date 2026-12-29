using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 셸이 OSC 7 을 보내지 않을 때 화면에서 터미널 현재 폴더를 알아내기 (SFTP 패널 따라가기용).
///  - "user@host:/경로$" (Debian·Ubuntu 기본): 프롬프트에서 바로 읽는다.
///  - "[user@host 폴더]$" (RHEL·Amazon Linux·CentOS 기본): 폴더 이름만 보이므로 직전 줄의 cd 명령으로
///    경로를 계산하고, 계산한 경로의 마지막 이름이 새 프롬프트의 폴더 이름과 같을 때만 믿는다.
/// 알 수 없으면 null (따라가지 않음).
/// </summary>
public static class TerminalCwd
{
    private static readonly Regex BracketPrompt =
        new(@"^(?:\([^)]*\)\s*)?\[[^@\s\]]+@[^\s\]]+ (?<d>[^\]]+)\][$#](?<cmd>.*)$", RegexOptions.Compiled);
    private static readonly Regex FirstArg = new(@"^\s*(?:""(?<a>[^""]*)""|'(?<a>[^']*)'|(?<a>[^\s;&|]+))", RegexOptions.Compiled);
    private static readonly Regex CdFlag = new(@"^-[LPe@]+$", RegexOptions.Compiled);
    private static readonly Regex CompoundNav = new(@"[;&|()]", RegexOptions.Compiled);
    private static readonly Regex NavKeyword = new(@"(?:^|[;&|()\s])(?:cd|pushd|popd)(?:$|[;&|()\s])", RegexOptions.Compiled);

    private static bool TryParseCdArg(string cmd, out string? arg)
    {
        if (cmd == "cd") { arg = "~"; return true; }
        if (!cmd.StartsWith("cd ") && !cmd.StartsWith("cd\t")) { arg = null; return false; }

        var rest = cmd[2..];
        var endOfFlags = false;
        while (true)
        {
            rest = rest.TrimStart();
            if (rest.Length == 0) { arg = "~"; return true; }
            var m = FirstArg.Match(rest);
            if (!m.Success) { arg = null; return true; }
            var tok = m.Groups["a"].Value;
            var isQuoted = rest[0] is '"' or '\'';
            rest = rest[m.Length..];
            if (!endOfFlags && !isQuoted)
            {
                if (tok == "--") { endOfFlags = true; continue; }
                if (CdFlag.IsMatch(tok)) continue;
            }
            if (rest.Trim().Length > 0) { arg = null; return true; }
            arg = tok;
            return true;
        }
    }

    /// <param name="screen">커서 줄까지의 마지막 몇 줄 (XtermView.ReadBufferAsync)</param>
    /// <param name="home">원격 홈 폴더</param>
    /// <param name="current">직전에 알던 터미널 현재 폴더 (모르면 null)</param>
    public static string? Resolve(string screen, string home, string? current)
    {
        if (XtermView.PromptPath(screen, home) is { } p) return p;

        var lines = screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return null;
        var last = BracketPrompt.Match(lines[^1]);
        if (!last.Success || last.Groups["cmd"].Value.Trim().Length > 0) return null;   // 명령을 입력 중
        var name = last.Groups["d"].Value;
        if (name == "~") return home;
        if (name == "/") return "/";
        if (name.StartsWith("~/")) return Combine(home, name, home);
        if (name.StartsWith('/')) return Combine("/", name, home);
        for (var i = lines.Count - 2; i >= 0; i--)
        {
            var prev = BracketPrompt.Match(lines[i]);
            if (!prev.Success) continue;
            var cmd = prev.Groups["cmd"].Value.Trim();
            var hasOutput = i < lines.Count - 2;
            if (CompoundNav.IsMatch(cmd) && NavKeyword.IsMatch(cmd))
                return null;
            if (cmd is "pushd" or "popd" || cmd.StartsWith("pushd ") || cmd.StartsWith("pushd\t") || cmd.StartsWith("popd ") || cmd.StartsWith("popd\t"))
                return null;
            if (!TryParseCdArg(cmd, out var arg))
                return current != null && Leaf(current) == name ? current : null;
            if (arg == null) return null;

            var isAbsOrTilde = arg == "~" || arg.StartsWith("~/") || arg.StartsWith('/');
            if (isAbsOrTilde)
            {
                var target = Combine(current ?? "/", arg, home);
                if (target == null) return null;
                if (Leaf(target) != name) return hasOutput && current != null && Leaf(current) == name ? current : null;
                return !hasOutput || current == null || Leaf(current) != name || target == current ? target : null;
            }
            if (current == null) return null;
            if (prev.Groups["d"].Value != name)
            {
                if (Leaf(current) == name) return current;
                if (Leaf(current) != prev.Groups["d"].Value) return null;
                var target = Combine(current, arg, home);
                return target != null && Leaf(target) == name ? target : null;
            }
            if (Leaf(current) != name) return null;
            var sameLeafTarget = Combine(current, arg, home);
            if (sameLeafTarget == null) return null;
            if (Leaf(sameLeafTarget) != name) return hasOutput ? current : null;
            return sameLeafTarget == current && !hasOutput ? current : null;
        }
        return current != null && Leaf(current) == name ? current : null;
    }

    private static readonly Regex ColonPromptUser =
        new(@"^(?:\([^)]*\)\s*)?(?<u>[^@\s\[]+)@(?<h>[^:\s]+):(?:~[^\s]*|/[^\s]*)\s*[$#]$", RegexOptions.Compiled);
    private static readonly Regex BracketPromptUser =
        new(@"^(?:\([^)]*\)\s*)?\[(?<u>[^@\s\]]+)@(?<h>[^\s\]]+) [^\]]+\][$#]$", RegexOptions.Compiled);

    /// <summary>커서 줄의 새 프롬프트 ("user@host:경로$" / "[user@host 폴더]$"). 명령을 입력 중이거나 프롬프트가 아니면 null</summary>
    private static Match? PromptMatch(string screen)
    {
        var last = screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).LastOrDefault(l => l.Length > 0);
        if (last == null) return null;
        var m = ColonPromptUser.Match(last);
        if (!m.Success) m = BracketPromptUser.Match(last);
        return m.Success ? m : null;
    }

    /// <summary>
    /// 커서 줄의 새 프롬프트에 보이는 사용자 ("root@db:~#", "[root@db ~]#") — sudo su - 같은 사용자 전환 감지용.
    /// 명령을 입력 중이거나 프롬프트가 아니면 null.
    /// </summary>
    public static string? PromptUser(string screen) => PromptMatch(screen)?.Groups["u"].Value;

    /// <summary>
    /// 커서 줄의 새 프롬프트에 보이는 호스트 ("root@db:~#" → "db", "[ec2-user@ip-10-0-0-1 ~]$" → "ip-10-0-0-1").
    /// 터미널에서 다른 서버(ssh)·컨테이너(docker exec)로 들어간 것을 사용자 전환으로 오해하지 않게 비교하는 용도.
    /// 명령을 입력 중이거나 프롬프트가 아니면 null.
    /// </summary>
    public static string? PromptHost(string screen) => PromptMatch(screen)?.Groups["h"].Value;

    /// <summary>
    /// 화면(프롬프트 감시가 보낸 Enter 줄 ~ 커서 줄)의 마지막 줄, 곧 커서 줄에 글자가 있는가.
    /// 명령 출력은 줄바꿈으로 끝나 커서가 빈 줄에 있다 — 그때 위쪽 출력 줄에 "root@db:~#" 같은 글자가 있어도
    /// (cat·echo·history 출력) 새 프롬프트로 보지 않게 (sudo 전환·폴더 따라가기 오탐 방지). 새 프롬프트는 커서가 그 줄 끝에 있다.
    /// </summary>
    public static bool CursorLineHasText(string screen)
    {
        var lines = screen.Replace("\r", "").Split('\n');
        return lines[^1].TrimEnd().Length > 0;
    }

    /// <summary>커서 줄에 원격 셸 프롬프트(user@host:경로$ 또는 [user@host 폴더]$)가 있는가 (빈 커서 줄은 false)</summary>
    public static bool IsRemoteShellPrompt(string screen) =>
        CursorLineHasText(screen) && (PromptUser(screen) != null || XtermView.PromptPath(screen, "~") != null);

    private static readonly Regex PowerShellPrompt = new(@"^PS (?<p>[A-Za-z]:\\[^>]*|\\\\[^>]+|[A-Za-z]+::[^>]*)>\s*$", RegexOptions.Compiled);

    /// <summary>PowerShell 프롬프트("PS C:\Users\me>")의 현재 폴더. 프롬프트가 아니면 null</summary>
    public static string? PowerShellCwd(string screen)
    {
        var last = screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).LastOrDefault(l => l.Length > 0);
        return last != null && PowerShellPrompt.Match(last) is { Success: true } m ? m.Groups["p"].Value : null;
    }

    /// <summary>커서 줄에 PowerShell 프롬프트("PS C:\Users\me>")가 있을 때만 현재 폴더 (빈 커서 줄은 null)</summary>
    public static string? PowerShellCwdAtCursor(string screen) =>
        CursorLineHasText(screen) ? PowerShellCwd(screen) : null;

    /// <summary>cd 인자를 현재 폴더 기준 절대 경로로 (~, ., .. 처리). "-" 처럼 알 수 없으면 null</summary>
    public static string? Combine(string current, string arg, string home)
    {
        if (arg.Length == 0 || arg == "~") return home;
        if (arg == "-" || arg.StartsWith('$') || arg.StartsWith("~") && !arg.StartsWith("~/")) return null;
        var path = arg.StartsWith("~/") ? home.TrimEnd('/') + arg[1..]
                 : arg.StartsWith('/') ? arg
                 : current.TrimEnd('/') + "/" + arg;
        var tildeRoot = path == "~" || path.StartsWith("~/");
        var parts = new List<string>();
        var rawParts = tildeRoot ? (path.Length > 2 ? path[2..] : "").Split('/') : path.Split('/');
        foreach (var s in rawParts)
        {
            if (s.Length == 0 || s == ".") continue;
            if (s == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                else if (tildeRoot) return null;
                continue;
            }
            parts.Add(s);
        }
        if (tildeRoot) return parts.Count == 0 ? "~" : "~/" + string.Join("/", parts);
        return "/" + string.Join("/", parts);
    }

    private static string Leaf(string path) => path == "/" ? "/" : path.TrimEnd('/').Split('/')[^1];
}
