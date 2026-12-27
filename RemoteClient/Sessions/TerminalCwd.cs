using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 셸이 OSC 7 을 보내지 않을 때 화면에서 터미널 현재 폴더를 알아내기 (SFTP 패널 따라가기용).
///  - "user@host:/경로$" (Debian·Ubuntu 기본): 프롬프트에서 바로 읽는다. git 브랜치 같은 꼬리가 붙어 폴더 이름과 구별되지 않으면
///    Resolve 는 null 이고, 후보(Ambiguous)를 서버에 물어 고른다.
///  - "[user@host 폴더]$" (RHEL·Amazon Linux·CentOS 기본) · "user@host:폴더$" (PS1 의 \W): 폴더 이름만 보이므로 직전 줄의 cd 명령으로
///    경로를 계산하고, 계산한 경로의 마지막 이름이 새 프롬프트의 폴더 이름과 같을 때만 믿는다.
/// 알 수 없으면 null (따라가지 않음).
/// </summary>
public static class TerminalCwd
{
    /// <summary>"[user@host 폴더]$" 줄 — 뒤에 친 명령이 있어도 된다 (cd 를 찾는 용도)</summary>
    private static readonly Regex BracketPrompt =
        new(@"^(?:\([^)]*\)\s*)*\[[^@\s\]]+@[^\s\]]+ (?<d>[^\]]+)\][^$#%>]*[$#%>](?<cmd>.*)$", RegexOptions.Compiled);
    /// <summary>"user@host:폴더$ 명령" 줄 — 마지막 폴더 이름만 보이는 프롬프트(PS1 의 \W)에서 cd 를 찾는 용도</summary>
    private static readonly Regex ColonPrompt =
        new(@"^(?:\([^()]*\)\s*)*[^@\s\[\]]+@[^\s:\[\]]+:[^$#%>]*[$#%](?<cmd>.*)$", RegexOptions.Compiled);
    private static readonly Regex FirstArg = new(@"^\s*(?:""(?<a>[^""]*)""|'(?<a>[^']*)'|(?<a>[^\s;&|]+))", RegexOptions.Compiled);

    /// <param name="screen">커서 줄까지의 마지막 몇 줄 (XtermView.ReadBufferAsync)</param>
    /// <param name="home">원격 홈 폴더</param>
    /// <param name="current">직전에 알던 터미널 현재 폴더 (모르면 null)</param>
    public static string? Resolve(string screen, string home, string? current)
    {
        if (ShellPrompt.Read(screen) is not { Folder: { } name } prompt) return null;   // 명령을 입력 중 · 프롬프트가 아님 · 폴더가 안 보임
        if (!prompt.NameOnly) return prompt.Candidates(home).Certain;

        var lines = screen.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        // "[u@h repo (main)]$" — git 브랜치가 이름 뒤에 붙은 프롬프트
        var bare = ShellPrompt.WithoutTail(name);
        if (bare == "~") return home;
        if (bare == "/") return "/";
        if (name == "~") return home;
        if (name == "/") return "/";
        // 이름이 지금 폴더와 같으면 그대로 — 이미 옮긴 뒤 같은 화면을 다시 읽어 cd 를 한 번 더 적용하지 않게
        // (같은 이름의 하위 폴더로 cd 한 경우는 놓친다)
        if (current != null && Leaf(current) == name) return current;
        if (current != null && Leaf(current) == bare && CdTarget() is var t && (t == null || Leaf(t) != name)) return current;

        return CdTarget() is { } target && (Leaf(target) == name || Leaf(target) == bare) ? target : null;

        // 새 프롬프트 바로 위쪽 프롬프트 줄에서 친 cd 의 대상. cd 가 아니거나 기준 폴더를 모르면 null
        string? CdTarget()
        {
            var form = BracketPrompt.IsMatch(lines[^1]) ? BracketPrompt : ColonPrompt;
            for (var i = lines.Count - 2; i >= 0; i--)
            {
                var m = form.Match(lines[i]);
                if (!m.Success) continue;
                var cmd = m.Groups["cmd"].Value.Trim();
                if (current == null) return null;
                if (cmd == "cd") return home;
                if (!cmd.StartsWith("cd ") && !cmd.StartsWith("cd\t")) return null;
                var a = FirstArg.Match(cmd[2..]);
                return a.Success ? Combine(current, a.Groups["a"].Value, home) : null;
            }
            return null;
        }
    }

    /// <summary>
    /// 폴더 이름과 프롬프트 꼬리(git 브랜치 등)를 글자만으로 구별할 수 없을 때의 후보 — 어느 것이 실제 폴더인지 서버에 물어본다
    /// (SftpPanel.PickFolderAsync). 물어볼 것이 없으면 null
    /// </summary>
    internal static FolderCandidates? Ambiguous(string screen, string home) =>
        ShellPrompt.Read(screen)?.Candidates(home) is { Paths.Count: > 1 } c ? c : null;

    /// <summary>프롬프트에 보이는 절대 경로 — 어느 사용자의 프롬프트이든 같은 폴더다. ~ 나 이름만 보이면 null</summary>
    internal static string? AbsoluteFolder(string screen) =>
        ShellPrompt.Read(screen) is { NameOnly: false } p && p.Candidates("~").Certain is { } f && f.StartsWith('/') ? f : null;

    /// <summary>
    /// 프롬프트의 사용자가 SFTP 패널의 사용자와 같은가. 패널이 로그인 계정이면 로그인 직후 프롬프트에 보인 이름(loginUser)도 같은 계정이다
    /// (도메인 계정 CORP\me 의 "me", 프롬프트에 별칭을 쓰는 경우)
    /// </summary>
    internal static bool SamePanelUser(string promptUser, string? runAs, string authUser, string? loginUser) =>
        runAs != null ? promptUser == runAs : promptUser == authUser || promptUser == loginUser;

    /// <summary>
    /// "user@host:경로$" · "[user@host 폴더]$" · "[user@host:경로]$" — 명령이 끝났는지(IsPromptLine)와 읽기 전용 자동 승인(IsRemoteShellPrompt)에 쓴다.
    /// 여기서 알아보는 모양은 McpHelpers.PromptCommandLine(명령을 친 줄)과 맞춘다 — 어긋나면 wait_for_output 이 끝난 명령을 제한 시간까지 기다린다.
    /// ShellPrompt 가 알아보는 zsh·fish 등의 프롬프트로 넓히지 않는다: 자동 승인 판정(ReadOnlyCommands)은 sh 문법 기준이다.
    /// 경로에 공백 두 개나 프롬프트 끝 글자 + 공백("$ " · "> " · "% " …, ShellPrompt.Text 와 같은 규칙)이 끼면 명령을 입력 중인 줄
    /// ("u@web:~> grep foo$")이나 표 같은 출력으로 본다. 짝이 맞는 괄호 안의 끝 글자는 git 꼬리다 (옛 git 의 "(main % u=)$") —
    /// 원자 그룹이라 괄호가 많아도 되짚지 않는다. ShellPrompt 는 이 모양의 호스트를 읽지 않으므로 자동 승인은 넓어지지 않는다
    /// </summary>
    private static readonly Regex PosixPrompt =
        new(@"^(?:\([^)]*\)\s*)?(?:[^@\s\[]+@[^:\s]+:[~/](?>\((?:(?!\s\s)[^()])*\)|\[(?:(?!\s\s)[^\[\]])*\]|(?![$#>%❯➜λ»]\s|\s\s).)*?\s*[$#]|\[[^@\s\]]+@(?:[^\s\]]+ [^\]]+|[^:\s\[\]]+:[~/][^\]]*)\][$#])$", RegexOptions.Compiled);

    /// <summary>
    /// 커서 줄의 새 프롬프트에 보이는 사용자 ("root@db:~#", "[root@db ~]#") — sudo su - 같은 사용자 전환 감지용.
    /// 명령을 입력 중이거나 프롬프트가 아니면 null.
    /// </summary>
    public static string? PromptUser(string screen) => ShellPrompt.Read(screen)?.User;

    /// <summary>
    /// 커서 줄의 새 프롬프트에 보이는 호스트 ("root@db:~#" → "db", "[ec2-user@ip-10-0-0-1 ~]$" → "ip-10-0-0-1").
    /// 터미널에서 다른 서버(ssh)·컨테이너(docker exec)로 들어간 것을 사용자 전환으로 오해하지 않게 비교하는 용도.
    /// 명령을 입력 중이거나 프롬프트가 아니면 null.
    /// </summary>
    public static string? PromptHost(string screen) => ShellPrompt.Read(screen)?.Host;

    /// <summary>줄 맨 앞의 프롬프트 ("ubuntu@web:~$ ssh db" 처럼 뒤에 명령이 있어도 된다)의 사용자·호스트. 프롬프트가 없으면 null</summary>
    internal static (string User, string Host)? LeadingPrompt(string line) => ShellPrompt.AtLineStart(line);

    /// <summary>같은 서버의 이름인가 — 한쪽만 도메인이 붙은 경우(web01 · web01.corp.local)는 첫 마디로 비교한다</summary>
    internal static bool SameHost(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.Contains('.') == b.Contains('.')) return false;
        return string.Equals(a.Split('.')[0], b.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 커서 줄의 프롬프트가 로그인한 서버가 아닌 다른 곳(터미널에서 ssh 로 들어간 서버 · docker exec 컨테이너)의 것이면 그 호스트 이름.
    /// 프롬프트가 보이지 않으면 null (판단하지 않음)
    /// </summary>
    /// <param name="loginHost">로그인 때 기억한 이 서버의 프롬프트 이름 (모르면 null)</param>
    /// <param name="mayHaveLeft">로그인한 서버의 이름을 모를 때: 그사이 다른 서버로 갔을 수 있는 명령을 쳤는가 (UserSwitchWatch.MayHaveLeft)
    /// — 그러면 처음 보는 이름은 다른 서버로 본다</param>
    internal static string? OtherHost(string screen, string? loginHost, bool mayHaveLeft)
    {
        if (!CursorLineHasText(screen) || PromptHost(screen) is not { } h) return null;
        return (string.IsNullOrEmpty(loginHost) ? mayHaveLeft : !SameHost(h, loginHost)) ? h : null;
    }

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

    /// <summary>
    /// 커서 줄이 셸 프롬프트로 돌아와 있는가 — 명령이 끝났는지 볼 때 쓴다 (빈 커서 줄은 false).
    /// 호스트를 읽지 못하는 모양("root@web(prod):~#" · "root@(none):/#")도 프롬프트이므로 자동 승인에는 IsRemoteShellPrompt 를 쓴다
    /// </summary>
    internal static bool IsPromptLine(string screen) =>
        PosixPrompt.IsMatch(screen.Replace("\r", "").Split('\n')[^1].TrimEnd());

    /// <summary>
    /// 읽기 전용 자동 승인을 해도 되는 프롬프트인가: 셸 프롬프트이고(IsPromptLine) 호스트도 읽힌다.
    /// 호스트를 읽지 못하면 어느 서버인지 확인할 수 없으므로 아니다 — 다른 서버로 ssh 한 것을 모르고 자동 승인하지 않게
    /// </summary>
    public static bool IsRemoteShellPrompt(string screen) => IsPromptLine(screen) && PromptHost(screen) != null;

    /// <summary>
    /// SSH 탭의 명령이 끝나 셸이 입력을 기다리는가: sh 프롬프트이거나 PowerShell 프롬프트(기본 셸이 PowerShell 인 Windows OpenSSH).
    /// 기다리기 시작 판정(McpHelpers.PromptCommandLine)이 "PS C:\…>" 도 알아보므로 끝난 것도 알아봐야 한다.
    /// 끝남 판정에만 쓴다 — 자동 승인은 sh 문법 기준이라 IsRemoteShellPrompt 그대로다
    /// </summary>
    internal static bool IsCommandDone(string screen) => IsPromptLine(screen) || IsPowerShellPromptLine(screen);

    /// <summary>
    /// 커서 줄에 셸 프롬프트가 보이는가 — get_terminal_info 의 상태 줄용. 끝남 판정(IsCommandDone)에 zsh·fish 처럼 사용자만 읽히는 프롬프트를 더하고,
    /// psql 의 "[postgres@db:5432 mydb]#" 를 뺀 것 (끝남 판정은 그 안의 명령도 끝난 것을 알아야 해서 그대로 둔다).
    /// 자동 승인에는 쓰지 않는다 (IsRemoteShellPrompt)
    /// </summary>
    internal static bool IsShellWaiting(string screen) =>
        CursorLineHasText(screen) && (PromptUser(screen) != null || IsCommandDone(screen) && !ShellPrompt.IsDbBracket(screen));

    /// <summary>
    /// PowerShell 프롬프트의 경로: "C:\x" · "HKLM:\SOFTWARE" · "\\srv\share" · "Microsoft.PowerShell.Core\FileSystem::\\srv\share".
    /// 명령을 친 줄(McpHelpers.PromptCommandLine)과 돌아온 프롬프트가 같은 모양을 쓰게 한 곳에 둔다
    /// </summary>
    internal const string PowerShellPath = @"(?:[\w-]+:\\[^>]*|\\\\[^>]+|[\w.-]+(?:\\[\w.-]+)?::[^>]*)";
    private static readonly Regex PowerShellLine = new(@"^(?:\([^)]*\)\s*)?PS " + PowerShellPath + ">$", RegexOptions.Compiled);

    /// <summary>커서 줄이 PowerShell 프롬프트인가 — 레지스트리처럼 폴더가 아닌 위치도 포함 (끝남 판정용, 폴더는 PowerShellCwd)</summary>
    internal static bool IsPowerShellPromptLine(string screen) =>
        PowerShellLine.IsMatch(screen.Replace("\r", "").Split('\n')[^1].TrimEnd());

    /// <summary>폴더를 읽는 모양 (앞에 "(venv) " · "(base) " 가 와도 된다) — 레지스트리 드라이브 등은 폴더가 아니라서 뺀다</summary>
    private static readonly Regex PowerShellPrompt = new(@"^(?:\([^)]*\)\s*)?PS (?<p>[A-Za-z]:\\[^>]*|\\\\[^>]+|[A-Za-z]+::[^>]*)>\s*$", RegexOptions.Compiled);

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
