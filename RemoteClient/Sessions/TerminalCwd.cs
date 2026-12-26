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
        // 이름이 지금 폴더와 같으면 그대로 — 이미 옮긴 뒤 같은 화면을 다시 읽어 cd 를 한 번 더 적용하지 않게
        // (같은 이름의 하위 폴더로 cd 한 경우는 놓친다)
        if (current != null && Leaf(current) == name) return current;

        // 새 프롬프트 바로 위쪽에서 cd 를 실행한 프롬프트 줄 찾기
        for (var i = lines.Count - 2; i >= 0; i--)
        {
            var m = BracketPrompt.Match(lines[i]);
            if (!m.Success) continue;
            var cmd = m.Groups["cmd"].Value.Trim();
            if (current == null) return null;
            string? target = null;
            if (cmd == "cd") target = home;
            else if (cmd.StartsWith("cd ") || cmd.StartsWith("cd\t"))
            {
                var a = FirstArg.Match(cmd[2..]);
                if (a.Success) target = Combine(current, a.Groups["a"].Value, home);
            }
            else if (Leaf(current) == name) return current;   // cd 가 아닌 명령: 폴더 그대로
            return target != null && Leaf(target) == name ? target : null;
        }
        return null;
    }

    /// <summary>
    /// "user@host:경로$" 프롬프트. 경로에는 공백이 있어도 되지만("/data/My Files") 공백 두 개나 "$ "·"# " 가 끼면 경로가 아니라
    /// 프롬프트 뒤에 명령을 입력 중인 줄("u@h:~$ echo $")이나 표 같은 출력으로 본다
    /// </summary>
    internal static readonly Regex ColonPrompt =
        new(@"^(?:\([^)]*\)\s*)?(?<u>[^@\s\[]+)@(?<h>[^:\s]+):(?<p>[~/](?:(?![$#]\s|\s\s).)*?)\s*[$#]$", RegexOptions.Compiled);
    private static readonly Regex BracketPromptUser =
        new(@"^(?:\([^)]*\)\s*)?\[(?<u>[^@\s\]]+)@(?<h>[^\s\]]+) [^\]]+\][$#]$", RegexOptions.Compiled);

    /// <summary>커서 줄의 새 프롬프트 ("user@host:경로$" / "[user@host 폴더]$"). 명령을 입력 중이거나 프롬프트가 아니면 null</summary>
    private static Match? PromptMatch(string screen)
    {
        var last = screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).LastOrDefault(l => l.Length > 0);
        if (last == null) return null;
        var m = ColonPrompt.Match(last);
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

    private static readonly Regex Leading =
        new(@"^(?:\([^)]*\)\s*)?(?:(?<u>[^@\s\[]+)@(?<h>[^:\s]+):[~/].*?[$#](?:\s|$)|\[(?<u>[^@\s\]]+)@(?<h>[^\s\]]+) [^\]]+\][$#])", RegexOptions.Compiled);

    /// <summary>줄 맨 앞의 프롬프트 ("ubuntu@web:~$ ssh db" 처럼 뒤에 명령이 있어도 된다)의 사용자·호스트. 프롬프트가 없으면 null</summary>
    internal static (string User, string Host)? LeadingPrompt(string line) =>
        Leading.Match(line) is { Success: true } m ? (m.Groups["u"].Value, m.Groups["h"].Value) : null;

    /// <summary>같은 서버의 이름인가 — 한쪽만 도메인이 붙은 경우(web01 · web01.corp.local)는 첫 마디로 비교한다</summary>
    internal static bool SameHost(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.Contains('.') == b.Contains('.')) return false;
        return string.Equals(a.Split('.')[0], b.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 커서 줄의 프롬프트가 로그인한 서버가 아닌 다른 곳(터미널에서 ssh 로 들어간 서버 · docker exec 컨테이너)의 것이면 그 호스트 이름.
    /// 로그인한 서버의 이름을 모르거나(null) 프롬프트가 보이지 않으면 null (판단하지 않음)
    /// </summary>
    internal static string? OtherHost(string screen, string? loginHost) =>
        loginHost is { Length: > 0 } && CursorLineHasText(screen) && PromptHost(screen) is { } h && !SameHost(h, loginHost) ? h : null;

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
        var parts = new List<string>();
        foreach (var s in path.Split('/'))
        {
            if (s.Length == 0 || s == ".") continue;
            if (s == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(s);
        }
        return "/" + string.Join("/", parts);
    }

    private static string Leaf(string path) => path == "/" ? "/" : path.TrimEnd('/').Split('/')[^1];
}
