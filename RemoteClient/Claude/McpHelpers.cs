using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>MCP 도구의 화면과 무관한 판단 로직 (테스트 대상)</summary>
public static partial class McpHelpers
{
    /// <summary>텍스트에서 패턴이 나오는 횟수 (regex 가 아니면 대소문자 무시 문자열 검색). 잘못된 정규식은 ArgumentException</summary>
    public static int CountMatches(string text, string pattern, bool regex)
    {
        if (pattern.Length == 0) return 0;
        if (regex)
        {
            try { return new Regex(pattern, RegexOptions.Multiline, TimeSpan.FromSeconds(1)).Matches(text).Count; }
            catch (ArgumentException ex) { throw new ArgumentException($"잘못된 정규식입니다: {ex.Message}"); }
        }
        var n = 0;
        for (var i = text.IndexOf(pattern, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(pattern, i + pattern.Length, StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    /// <summary>
    /// 숫자 인자: JSON 숫자 또는 숫자 문자열("10", "2.5"). 없거나 숫자가 아니거나 NaN·무한대면 null — 예외를 던지지 않는다.
    /// (입력을 보낸 뒤 인자 해석에서 예외가 나면 Claude 가 다시 보내 명령이 두 번 실행될 수 있으므로, 모든 인자는 실행 전에 이걸로 읽는다)
    /// </summary>
    public static double? NumberArg(JsonElement a, string name)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out var v)) return null;
        double d;
        if (v.ValueKind == JsonValueKind.Number) { if (!v.TryGetDouble(out d)) return null; }
        else if (v.ValueKind == JsonValueKind.String)
        {
            if (!double.TryParse((v.GetString() ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
        }
        else return null;
        return double.IsFinite(d) ? d : null;
    }

    private static string[] ScreenLines(string screen) => screen.Replace("\r", "").Split('\n');

    /// <summary>
    /// 셸 프롬프트로 돌아와 있는 화면에서 마지막 명령의 출력 + 지금 프롬프트 줄.
    /// 마지막 줄(지금 프롬프트)과 같은 글자로 시작하고 뒤에 명령이 붙은 줄을 위로 찾아, 그 다음 줄부터 돌려준다 (명령 줄 자체는 제외 — grep error 같은 명령 글자에 걸리지 않게).
    /// 화면의 줄 끝 공백은 잘려 있으므로 프롬프트 줄 끝에 공백을 하나 붙인다 ('$ ' 패턴용).
    /// 명령 줄을 못 찾으면(cd 로 프롬프트가 바뀜·화면 지움 등) null.
    /// </summary>
    public static string? OutputSinceLastCommand(string screen)
    {
        var lines = ScreenLines(screen).Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count < 2) return null;
        var prompt = lines[^1];
        for (var i = lines.Count - 2; i >= 0; i--)
        {
            if (lines[i].Length > prompt.Length && lines[i].StartsWith(prompt, StringComparison.Ordinal))
                return string.Join("\n", lines.Skip(i + 1).Take(lines.Count - i - 2).Append(prompt + " "));
        }
        return null;
    }

    /// <summary>
    /// wait_for_output 시작 때 '패턴이 이미 나와 있으니 바로 끝냄' 을 적용할지. 셸 프롬프트로 돌아와 있을 때(명령이 끝남)만 —
    /// 마지막 명령 이후 출력(OutputSinceLastCommand, 못 찾으면 마지막 '프롬프트+명령' 줄 뒤)에 패턴이 있으면 true.
    /// 그보다 아래에 같은 사용자·호스트의 프롬프트에서 친 명령이 있으면 그 뒤만 본다 (OutputAfterSameHostCommand).
    /// 아직 실행 중이면 false: tail -f 의 첫 줄에 남은 옛 ERROR 등 '이미 있던' 일치로 끝내지 않고 새로 나타나길 기다린다.
    /// </summary>
    public static bool AlreadyPresentAtPrompt(string screen, string pattern, bool regex, bool atPrompt)
    {
        if (!atPrompt || pattern.Length == 0) return false;
        var recent = OutputSinceLastCommand(screen) ?? OutputAfterLastPromptCommand(screen);
        // 둘 다 화면의 뒷부분이다 — 짧은 쪽이 더 나중 명령의 것
        if (OutputAfterSameHostCommand(screen) is { } later && (recent == null || later.Length < recent.Length)) recent = later;
        return recent != null && CountMatches(recent, pattern, regex) > 0;
    }

    /// <summary>
    /// 지금 프롬프트와 사용자·호스트가 같은 프롬프트에서 친 마지막 명령 줄 뒤의 출력 + 지금 프롬프트 줄. 없으면 null.
    /// 명령이 git 상태나 폴더를 바꾸면 꼬리가 "(main)" → "(main *)" 로 달라져 글자 비교로는 그 줄을 놓치고 더 앞 명령의 출력까지 '이번 결과' 로 본다.
    /// 사용자·호스트가 다른 줄(출력에 섞인 남의 프롬프트)과 명령 없이 Enter 만 친 줄은 세지 않는다.
    /// PowerShell 과 호스트를 읽지 못하는 프롬프트("root@(none):/#")는 폴더 앞의 글자(PromptHead)가 같은 줄을 찾는다.
    /// PowerShell 은 그 글자가 늘 "PS " 라, 지금 폴더(git 상태 꼬리는 떼고 비교)에서 쳤거나 폴더를 옮기는 명령인 줄을 먼저 찾는다 — 문서의 예시나 다른 PC 의 기록이 출력에 섞여 있을 수 있다.
    /// </summary>
    private static string? OutputAfterSameHostCommand(string screen)
    {
        var lines = ScreenLines(screen).Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count < 2) return null;
        int idx;
        if (TerminalCwd.LeadingPrompt(lines[^1]) is not { } now)
        {
            if (!TerminalCwd.IsCommandDone(lines[^1]) || PromptHead.Match(lines[^1]) is not { Success: true } head) return null;
            bool SameHead(string l) => PromptHead.Match(l) is { Success: true } m
                && m.Groups["k"].Value == head.Groups["k"].Value && PromptCommandLine.IsMatch(l);
            idx = -1;
            if (PowerShellPrompt.Match(lines[^1]) is { Success: true } here)
            {
                var folder = WithoutPromptTail(here.Groups["dir"].Value);
                idx = lines.FindLastIndex(lines.Count - 2, l => SameHead(l) && PowerShellPrompt.Match(l) is { Success: true } m
                    && (WithoutPromptTail(m.Groups["dir"].Value) == folder || ChangesFolder.IsMatch(m.Groups["cmd"].Value)));
            }
            if (idx < 0) idx = lines.FindLastIndex(lines.Count - 2, SameHead);
            return idx < 0 ? null : string.Join("\n", lines.Skip(idx + 1)) + " ";
        }
        var name = now.User + "@" + now.Host;
        idx = lines.FindLastIndex(lines.Count - 2, l => l.Contains(name, StringComparison.Ordinal) && TerminalCwd.LeadingPrompt(l) == now
            && !TerminalCwd.IsPromptLine(l) && TerminalCwd.PromptUser(l) == null);
        return idx < 0 ? null : string.Join("\n", lines.Skip(idx + 1)) + " ";
    }

    // 프롬프트에서 폴더 앞까지: "PS " · "root@web(prod):" · "[root@(none) "
    private static readonly Regex PromptHead = new(
        @"^(?:\([^)]*\)\s*)?(?<k>PS (?=" + TerminalCwd.PowerShellPath + @">)|[^@\s\[]+@[^:\s]+:(?=[~/])|\[[^@\s\]]+@[^:\s\]]+[ :])", RegexOptions.Compiled);

    private static readonly Regex PowerShellPrompt = new(@"^(?:\([^)]*\)\s*)?PS (?<dir>" + TerminalCwd.PowerShellPath + @")>(?<cmd>.*)$", RegexOptions.Compiled);

    /// <summary>
    /// PowerShell 프롬프트의 폴더에서 끝에 붙은 git 상태(<c>C:\r (main *)</c> · <c>C:\r [main ↑1]</c>)를 뗀다 — 같은 폴더인지 비교할 때만 쓴다.
    /// 이름이 그렇게 끝나는 폴더(<c>C:\a (x86)</c>)도 떼지만 양쪽에 똑같이 하므로, 틀려도 더 가까운 줄을 고를 뿐이다
    /// </summary>
    private static string WithoutPromptTail(string folder)
    {
        var rest = folder.AsSpan().TrimEnd();
        while (rest.Length > 0 && rest[^1] is (')' or ']'))
        {
            var open = rest.LastIndexOf(rest[^1] == ')' ? '(' : '[');
            if (open < 2 || rest[open - 1] != ' ') break;
            rest = rest[..open].TrimEnd();
        }
        return rest.ToString();
    }

    // PowerShell 에서 폴더를 옮기는 명령이 들어 있는가: cd .. · npm ci; cd\ · Set-Location x · D:
    private static readonly Regex ChangesFolder = new(
        @"(?i)(?:^|[\s;|&({])(?:(?:cd|chdir|sl|set-location|pushd|push-location|popd|pop-location)(?![\w-])|[a-z]:\s*(?:$|;))", RegexOptions.Compiled);

    /// <summary>
    /// 앞 화면(previous) 뒤에 새로 붙은 부분에서 패턴이 나온 횟수 — 화면을 마지막 N 줄씩 읽어 오래된 줄이 창 밖으로 밀려날 때 쓴다
    /// (전체 개수 비교는 밀려난 줄만큼 새 일치를 놓친다).
    /// 앞 화면의 마지막 줄(아직 바뀌는 중일 수 있음)을 뺀 끝 5줄을 지금 화면에서 찾아 그 뒤만 센다.
    /// 앞 화면의 마지막 줄이 그대로(또는 뒤에 글자가 붙어) 이어지면 그 줄에 원래 있던 일치는 뺀다.
    /// 기준 줄을 못 찾으면(화면 지움, 한 번에 너무 많은 출력) 0 — 잘못 끝내는 것보다 기다리는 쪽을 택한다.
    /// </summary>
    public static int CountNewMatches(string previous, string current, string pattern, bool regex)
    {
        if (pattern.Length == 0) return 0;
        var prev = ScreenLines(previous);
        var cur = ScreenLines(current);
        if (prev.Length < 2) return 0;
        var anchorEnd = prev.Length - 1;
        var k = Math.Min(5, anchorEnd);
        var anchor = prev[(anchorEnd - k)..anchorEnd];
        if (anchor.All(string.IsNullOrWhiteSpace)) return 0;
        for (var i = cur.Length - k; i >= 0; i--)
        {
            var same = true;
            for (var j = 0; j < k && same; j++) same = cur[i + j] == anchor[j];
            if (!same) continue;
            var tail = cur[(i + k)..];
            if (tail.Length == 0) return 0;
            var n = CountMatches(string.Join("\n", tail), pattern, regex);
            var prevLast = prev[^1];
            if (prevLast.Length > 0 && tail[0].StartsWith(prevLast, StringComparison.Ordinal)) n -= CountMatches(prevLast, pattern, regex);
            return Math.Max(0, n);
        }
        return 0;
    }

    // 프롬프트 뒤에 명령이 입력된 줄: "user@host:~/app$ make", "[root@db ~]# yum install", "[u@web:~]$ ls", "PS C:\work> npm ci"
    // SSH 의 모양은 TerminalCwd.PosixPrompt(PowerShell 은 PowerShellPath)가 알아보는 것만 — 아니면 끝난 명령을 알아보지 못하고 제한 시간까지 기다린다
    private static readonly Regex PromptCommandLine = new(
        @"^(?:\([^)]*\)\s*)?(?:[^@\s\[]+@[^:\s]+:(?:~\S*|/\S*)\s*[$#]|\[[^@\s\]]+@(?:[^\s\]]+ [^\]]+|[^:\s\[\]]+:[~/][^\]]*)\][$#]|PS " + TerminalCwd.PowerShellPath + @">) +\S",
        RegexOptions.Compiled);

    /// <summary>
    /// 화면에 앱이 알아보는 셸 프롬프트에서 명령을 입력한 줄이 있는가 — 지금 실행 중인 명령이 끝나면 프롬프트로 돌아온 것을 알아볼 수 있다는 뜻.
    /// 그렇다면 '출력이 잠깐 멈춤' 으로 끝내지 않고 프롬프트가 돌아올 때까지 기다린다 (apt·docker pull 처럼 중간에 조용한 명령).
    /// </summary>
    public static bool HasPromptCommandLine(string screen) =>
        ScreenLines(screen).Any(l => PromptCommandLine.IsMatch(l.TrimEnd()));

    // 다른 프로그램의 입력 프롬프트로 보이는 줄: mysql> · sqlite> · postgres=# · >>> · ... · In [3]: · irb(main):001>
    private static readonly Regex ReplPromptLine = new(
        @"^(?:>>>|\.\.\.|In \[\d+\]:|irb\([^)]*\)[^>\s]*>|MariaDB \[[^\]]*\]>|[A-Za-z][\w.-]*(?:\([^)]*\))?(?:>|=#|=>|-#|->))(?:\s|$)",
        RegexOptions.Compiled);

    // 커서가 있는 마지막 줄이 입력을 기다리는 모양: 'Password:'·'Enter passphrase for key ...:'·'Verification code:',
    // 'Continue? [y/N]'·'(yes/no/[fingerprint])?', 물음표로 끝나는 질문, 알아보지 못한 원격 프롬프트('host$', 'host #', 'C:\>').
    // '45%'(진행률)·'...installed:' 같은 일반 출력의 끝 글자(%, :)는 입력 대기로 보지 않는다 — apt·curl 이 조용할 때 일찍 끝내지 않게.
    // '>' 는 '</html>' 같은 태그 끝, '#' 은 '#####' 진행 막대를 뺀다
    private static readonly Regex InputWaitLine = new(
        @"(?i)\b(?:password|passphrase|passcode|verification code|one-time|otp|token|pin|암호|비밀번호)\b[^:\n]*:$" +
        @"|\[[yn]/[yn]\]\??$|\((?:yes/no|y/n)[^)]*\)\??$|\?$" +
        @"|(?:^|[\s\w\]\)~])[$#]$(?<!##)" +
        @"|(?:^|[\s\w\]\)~:\\])>$(?<!<[^<>]*>)",
        RegexOptions.Compiled);

    /// <summary>마지막 줄(커서 줄)이 입력을 기다리는 모양인가 (InputWaitLine). 테스트용 공개</summary>
    public static bool LooksLikeInputWait(string line) => InputWaitLine.IsMatch(line.TrimEnd());

    private static readonly Regex WindowsOsTokenRx = new(
        @"windows|윈도우|(?<![a-z])win(?:2k[0-9]{0,2}|[0-9]+|server|nt|sshd|os|(?![a-z]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex KnownPosixOsRx = new(
        @"\b(?:linux|unix|freebsd|openbsd|netbsd|darwin|macos|ubuntu|debian|centos|rhel|amazon|rocky|alma|almalinux|suse|sles|fedora|oracle|alpine|arch|raspbian|tencentos|opencloudos)\b|red\s+hat|리눅스",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 호스트 OS 표기(클라우드 동기화의 Os 등)가 Windows 로 보이는가 (대소문자 무시 "windows" · "윈도우" · 단어 경계 "win" 토큰).
    /// "darwin" · "twin" · "windowing" 은 오탐하지 않는다.
    /// Windows OpenSSH 서버의 기본 셸은 cmd(또는 PowerShell)라 sh 기준 읽기 전용 판정이 맞지 않는다
    /// (echo 'x &amp; net user ... &amp; ' 는 sh 에선 문자열이지만 cmd 에선 명령 연결) — 이런 SSH 대상은 자동 승인하지 않는다.
    /// </summary>
    public static bool IsWindowsOs(string? os) => os != null && WindowsOsTokenRx.IsMatch(os);

    /// <summary>OS 문자열이 알려진 POSIX(Linux/UNIX/BSD/macOS 등) 표기인가 (Windows 표기가 아니고 명시적 Unix/Linux 토큰이 있음)</summary>
    public static bool IsKnownPosixOs(string? os)
    {
        if (string.IsNullOrWhiteSpace(os) || IsWindowsOs(os)) return false;
        var kind = ServerOsKind.FromCloudOs(os);
        if (kind != null && kind != ServerOsKind.Windows) return true;
        return KnownPosixOsRx.IsMatch(os);
    }

    /// <summary>
    /// SSH 대상의 셸이 sh 라고 확인되지 않는다 — OS 가 Windows 로 보이거나, 알려진 POSIX(Linux/UNIX/BSD 등) OS 가 아니다.
    /// OS 를 모르면("-" · "N/A" · "Unknown" · 빈 값 등) Windows OpenSSH(cmd/PowerShell)일 수도 있어 sh 기준 읽기 전용 판정을 믿을 수 없다 → 자동 승인하지 않는다 (애매하면 승인 창).
    /// </summary>
    public static bool ShellNotKnownSh(string? os) => !IsKnownPosixOs(os);

    /// <summary>
    /// 셸 판별(ShellNotKnownSh)에 넘길 OS 값. 클라우드 호스트(API 동기화)만 POSIX OS 표기를 신뢰하고,
    /// 비클라우드 호스트는 Windows 표기만 유지(자동 승인 차단용)하고 POSIX 표기는 null 로 처리해 SSH 배너 판별(SshBannerOs)에 맡긴다.
    /// </summary>
    internal static string? EffectiveOsForShellCheck(bool isCloud, string? os) =>
        isCloud ? os : (IsWindowsOs(os) ? os : null);

    /// <summary>
    /// 클라우드 Os 와 SSH 배너 판별(SshServerOs)을 함께 본다. 어느 쪽이든 Windows 면 sh 가 아님(승인),
    /// 둘 다 모르면 승인, 클라우드 Os 가 알려진 POSIX 이거나 배너가 unix 면 sh 로 본다.
    /// 배너는 새 토큰(SshServerOs.Unix = "unix-sh")만 인정한다 — 예전 버전이 Bitvise 등 비 OpenSSH 서버까지 넓게 저장한 "unix" 는
    /// 다음 접속에서 다시 판정될 때까지 sh 로 보지 않는다 (자동 승인 안 함).
    /// </summary>
    public static bool ShellNotKnownSh(string? os, string? bannerOs)
    {
        if (IsWindowsOs(os) || bannerOs == SshServerOs.Windows) return true;
        if (IsKnownPosixOs(os) || bannerOs == SshServerOs.Unix) return false;
        return true;
    }

    /// <summary>
    /// 열린 SSH 탭의 실제 접속 대상(주소·포트·점프 호스트)이 현재 저장된 호스트 target 과 같은 서버인지 확인.
    /// 호스트가 편집되어 주소·포트·점프 호스트가 바뀌었으면 기존 열린 탭의 연결·배너 OS 를 재사용하지 않는다.
    /// </summary>
    public static bool SessionMatchesHostTarget(string sessionAddress, int sessionPort, Guid? sessionJumpHostId, HostEntry target) =>
        sessionPort == target.Port &&
        sessionJumpHostId == target.JumpHostId &&
        SshExec.AddressOrder(target).Contains(sessionAddress, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 세션의 배너 OS 판별값: 저장된 호스트가 여전히 같은 대상을 가리킬 때만 저장값을 사용하고
    /// (어느 한쪽이라도 Windows 면 Windows 를 유지, 저장값이 null 이어도 초기 unix-sh 로 되돌리지 않음),
    /// 주소·포트·점프 호스트가 바뀐 호스트의 SshBannerOs 는 절대 빌려오지 않는다.
    /// </summary>
    public static string? BannerOsForSession(string sessionAddress, int sessionPort, Guid? sessionJumpHostId, string? initialBannerOs, HostEntry? stored)
    {
        if (stored != null && SessionMatchesHostTarget(sessionAddress, sessionPort, sessionJumpHostId, stored))
        {
            if (stored.SshBannerOs == SshServerOs.Windows || initialBannerOs == SshServerOs.Windows)
                return SshServerOs.Windows;
            return stored.SshBannerOs;
        }
        return initialBannerOs;
    }

    /// <summary>
    /// 세션의 OS 표기: 저장된 호스트가 여전히 같은 대상을 가리킬 때만 저장값을 사용한다
    /// (어느 한쪽이라도 Windows 면 Windows 를 유지). 주소·포트·점프 호스트가 바뀐 호스트의 Os 는 빌려오지 않는다.
    /// </summary>
    public static string? OsForSession(string sessionAddress, int sessionPort, Guid? sessionJumpHostId, string? initialOs, HostEntry? stored)
    {
        if (stored == null || !SessionMatchesHostTarget(sessionAddress, sessionPort, sessionJumpHostId, stored))
            return initialOs;
        if (IsWindowsOs(stored.Os)) return stored.Os;
        if (IsWindowsOs(initialOs)) return initialOs;
        return stored.Os;
    }

    /// <summary>세션이 연결된 서버의 배포판(OsDistro): 저장된 호스트가 여전히 같은 대상을 가리킬 때만. 아니면 모름(null)</summary>
    public static string? DistroForSession(string sessionAddress, int sessionPort, Guid? sessionJumpHostId, HostEntry? stored) =>
        stored != null && SessionMatchesHostTarget(sessionAddress, sessionPort, sessionJumpHostId, stored) ? stored.OsDistro : null;

    /// <summary>
    /// run_command 의 명령이 모든 대상의 셸에서 읽기 전용인가 (자동 승인 판정). sh 인지 모르는 SSH 서버가 있으면 false,
    /// ps -e 처럼 BSD 에서 뜻이 다른 것은 SSH 대상이 모두 리눅스로 확인됐을 때만
    /// </summary>
    internal static bool IsReadOnlyOnAll(string command, IReadOnlyCollection<HostEntry> ssh, IReadOnlyCollection<HostEntry> windows,
        bool useCmd, IEnumerable<string>? knownHosts) =>
        !ssh.Any(h => ShellNotKnownSh(EffectiveOsForShellCheck(h.IsCloud, h.Os), h.SshBannerOs))
        && (ssh.Count == 0 || ReadOnlyCommands.IsReadOnly(command, CommandShell.Sh, knownHosts,
            linux: ssh.All(h => ServerOsKind.IsConfirmedLinux(h.OsDistro, EffectiveOsForShellCheck(h.IsCloud, h.Os), h.SshBannerOs, SshServerOs.LinuxSeen(h)))))
        && (windows.Count == 0 || ReadOnlyCommands.IsReadOnly(command, useCmd ? CommandShell.Cmd : CommandShell.PowerShell, knownHosts));

    /// <summary>send_to_terminal 의 입력이 그 탭의 셸에서 읽기 전용인가. distro 는 <see cref="DistroForSession"/>, seen 은 <see cref="SshServerOs.LinuxSeen"/>, os 는 <see cref="EffectiveOsForShellCheck"/> 를 거친 값</summary>
    internal static bool IsReadOnlyInSession(string text, CommandShell shell, string? distro, bool seen, string? os, string? bannerOs, IEnumerable<string>? knownHosts) =>
        ReadOnlyCommands.IsReadOnly(text, shell, knownHosts, linux: ServerOsKind.IsConfirmedLinux(distro, os, bannerOs, seen), terminal: true);

    /// <summary>감사 기록에 적는 승인 방법 — 사용자가 승인 창을 보지 않은 것을 "승인" 으로 적지 않는다</summary>
    internal static string ApprovalForAudit(bool autoApproved) => autoApproved ? "자동 승인(읽기 전용)" : "승인";

    /// <summary>승인 대기 뒤 다시 확인: 아직 목록에 있는 항목과 이미 사라진 항목으로 나눈다 (순서 유지)</summary>
    public static (System.Collections.Generic.List<T> Present, System.Collections.Generic.List<T> Gone) SplitStillPresent<T>(
        System.Collections.Generic.IEnumerable<T> items, Func<T, bool> stillPresent)
    {
        var present = new System.Collections.Generic.List<T>();
        var gone = new System.Collections.Generic.List<T>();
        foreach (var x in items) (stillPresent(x) ? present : gone).Add(x);
        return (present, gone);
    }

    /// <summary>
    /// 지금 실행 중인 명령이 앱이 알아보는 셸 프롬프트에서 입력됐는가 — 그렇다면 끝나면 프롬프트로 돌아온 것을 알아볼 수 있다.
    /// 화면의 '마지막' 프롬프트+명령 줄을 찾고, 그 뒤에 다른 프로그램의 입력 프롬프트(mysql>, >>>, Password: 등)로 보이는 줄이 없을 때만 true.
    /// 예전 화면에 남은 user@host:~$ 명령 줄 때문에 mysql·python·비밀번호 질문·알아보지 못한 원격 프롬프트 안에서도
    /// '프롬프트 복귀' 만 기다려 짧은 대기가 제한 시간까지 늘어나던 문제를 막는다. 애매하면 false(출력 멈춤 규칙).
    /// </summary>
    public static bool RunningCommandFromKnownPrompt(string screen)
    {
        var lines = ScreenLines(screen).Select(l => l.TrimEnd()).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var idx = lines.FindLastIndex(l => PromptCommandLine.IsMatch(l));
        if (idx < 0) return false;
        for (var i = idx + 1; i < lines.Count; i++)
            if (ReplPromptLine.IsMatch(lines[i])) return false;
        // 커서 줄(마지막 줄)이 명령 줄 자체가 아니고 입력을 기다리는 모양이면 프롬프트 복귀를 기다릴 근거가 없다
        return idx == lines.Count - 1 || !InputWaitLine.IsMatch(lines[^1]);
    }

    /// <summary>
    /// 화면의 마지막 '알아보는 프롬프트+명령' 줄 다음부터 끝까지 (명령 줄 자체는 제외). 그런 줄이 없거나 뒤에 아무것도 없으면 null.
    /// wait_for_output 을 부르기 전에 실행 중인 명령이 이미 패턴을 출력한 경우(docker compose up 의 'Listening' 등)를 알아보는 데 쓴다.
    /// </summary>
    public static string? OutputAfterLastPromptCommand(string screen)
    {
        var lines = ScreenLines(screen);
        var idx = Array.FindLastIndex(lines, l => PromptCommandLine.IsMatch(l.TrimEnd()));
        if (idx < 0 || idx == lines.Length - 1) return null;
        return string.Join("\n", lines.Skip(idx + 1));
    }

    /// <summary>
    /// 터미널 입력에 제어 문자가 있는가 (C0, DEL, C1; 탭은 tabIsControl 일 때만). Ctrl-U(\x15)·DEL·ESC 시퀀스 등은 화면의 줄을 지우거나 바꿔
    /// 읽기 전용으로 판정한 글자와 실제로 실행되는 명령을 다르게 만들 수 있다 — 자동 승인 대상에서 뺀다.
    /// 탭도 대화형 셸(bash·zsh)에서는 자동 완성이라 `find … -del&lt;TAB&gt;` 가 `-delete` 로 바뀐다 — 터미널 입력 경로는 tabIsControl: true
    /// </summary>
    public static bool HasControlChars(string text, bool tabIsControl = false)
    {
        foreach (var ch in text)
            if (ch < 0x20 && (ch != '\t' || tabIsControl) || ch is >= '\x7f' and <= '\x9f') return true;
        return false;
    }

    /// <summary>
    /// 승인 창 표시용: 보이지 않는 제어 문자를 \xNN 으로 드러낸다 (줄바꿈 \n·\r\n 과 탭은 그대로, 단독 \r 은 \r 로 표시).
    /// showTabs 이면 탭도 \t 로 드러낸다 (send_to_terminal 의 감사 로그 — 탭은 셸 자동 완성이 된다).
    /// 폭 없는 문자·양방향 제어·줄/문단 구분자(IsInvisibleFormatChar)와 보통 공백과 구분되지 않는 공백(IsLookalikeSpace)도 \u{XXXX} 로 보인다.
    /// 이모지 시퀀스 안의 ZWJ 는 그대로 둔다.
    /// </summary>
    public static string VisibleControlChars(string text) => VisibleControlChars(text, showTabs: false);   // 메서드 그룹(Select(VisibleControlChars))으로도 쓰이므로 선택 인자 대신 오버로드

    /// <inheritdoc cref="VisibleControlChars(string)"/>
    public static string VisibleControlChars(string text, bool showTabs)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;   // \r\n → \n
            if (ch == '\t' && showTabs) sb.Append("\\t");
            else if (ch is '\n' or '\t') sb.Append(ch);
            else if (ch == '\r') sb.Append("\\r");
            else if (ch < 0x20 || ch is >= '\x7f' and <= '\x9f') sb.Append("\\x").Append(((int)ch).ToString("x2", CultureInfo.InvariantCulture));
            else if (IsLookalikeSpace(ch) || IsInvisibleFormatChar(text, i))
            {
                // 서로게이트 쌍(유니코드 태그 문자 등)은 코드 포인트 하나로
                var cp = char.IsHighSurrogate(ch) ? char.ConvertToUtf32(ch, text[++i]) : ch;
                sb.Append("\\u{").Append(cp.ToString("X4", CultureInfo.InvariantCulture)).Append('}');
            }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// text[i] 가 폭 없는·보이지 않는 서식 문자이거나 표시 순서를 바꾸는 문자인가:
    /// 소프트 하이픈(U+00AD), 아랍 문자 표시(U+061C), 몽골 모음 구분자(U+180E), U+200B~U+200F(폭 없는 공백·ZWNJ·ZWJ·LRM·RLM),
    /// 줄·문단 구분자(U+2028·U+2029), U+202A~U+202E(양방향 내장·재정의), U+2060~U+206F(단어 결합자 · 양방향 격리 · 옛 서식 문자), U+FEFF.
    /// 단 이모지 시퀀스(가족·무지개 깃발 등) 안의 ZWJ(U+200D) 는 정상 글자로 본다 — 앞이 이모지(서로게이트 쌍의 뒷부분·U+FE0F·기호 블록)이고
    /// 뒤가 이모지(서로게이트 쌍의 앞부분·기호 블록)일 때만. 글자 사이(pro{ZWJ}d)의 ZWJ 는 그대로 걸린다.
    /// 빈칸처럼 보이는 글자·유니코드 태그 문자는 IsBlankLookingChar (McpHelpers.Remote.cs)
    /// </summary>
    public static bool IsInvisibleFormatChar(string text, int i)
    {
        var ch = text[i];
        // 대부분의 글자(ASCII · 한글 음절 · 한자)는 여기서 끝난다 — 긴 메타데이터를 글자마다 검사하는 가져오기에서 느려지지 않게
        if (ch < '\u00AD' || ch is > '\u3164' and < '\uD800') return false;
        if (ch == '\u200D')
        {
            static bool EmojiLike(char c) => c is >= '\u2600' and <= '\u27BF' or >= '\u2B00' and <= '\u2BFF';
            var prevOk = i > 0 && (char.IsLowSurrogate(text[i - 1]) || text[i - 1] == '\uFE0F' || EmojiLike(text[i - 1]));
            var nextOk = i + 1 < text.Length && (char.IsHighSurrogate(text[i + 1]) || EmojiLike(text[i + 1]));
            return !(prevOk && nextOk);
        }
        return ch is '\u00AD' or '\u061C' or '\u180E' or '\uFEFF' or '\u2028' or '\u2029'
            or >= '\u200B' and <= '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2060' and <= '\u206F'
            || IsBlankLookingChar(text, i);
    }

    /// <summary>보이지 않거나 표시 순서를 바꾸는 문자: 제어 문자(C0·DEL·C1, 탭·줄바꿈 포함)와 IsInvisibleFormatChar (이모지 시퀀스 안의 ZWJ 는 제외)</summary>
    public static bool HasInvisibleChars(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (text[i] < 0x20 || text[i] is >= '\x7f' and <= '\x9f' || IsInvisibleFormatChar(text, i))
                return true;
        return false;
    }

    /// <summary>
    /// 승인 창용 계정 표시: "계정 root · Vault 계정 'ops'" (사용자명이 없으면 "계정 없음"). 비밀번호는 넣지 않는다.
    /// translate=false 면 감사 로그용 — 번역하지 않은 한국어 원문 (감사 로그는 언어 설정과 관계없이 한국어로 남긴다)
    /// </summary>
    public static string AccountLabel(string? username, string? source, bool translate = true)
    {
        if (string.IsNullOrWhiteSpace(username)) return translate ? L.T("계정 없음") : "계정 없음";
        var user = VisibleControlChars(username);
        if (source is { Length: > 0 })
            return translate ? L.F("계정 {0} · {1}", user, source) : $"계정 {user} · {source}";
        return translate ? L.F("계정 {0}", user) : $"계정 {user}";
    }

    /// <summary>
    /// 감사 로그용 계정 출처 (번역하지 않은 한국어). 분기·문구는 HostEntry.CredentialSourceText(화면용, 번역됨)와 같게 맞춘다.
    /// 출처를 알 수 없으면 null
    /// </summary>
    public static string? CredentialSourceForAudit(HostEntry h, CloudProfile? p)
    {
        var (id, source) = h.ResolveVault(p);
        if (id != null && VaultStore.Get(id) is { } v)
            return source switch
            {
                "host" => $"Vault 계정 '{v.Name}'",
                "profile" => $"클라우드 프로필 기본 Vault 계정 '{v.Name}'",
                _ => $"기본 Vault 계정 '{v.Name}'",
            };
        if (!string.IsNullOrEmpty(h.ProtectedPassword) || !string.IsNullOrWhiteSpace(h.KeyPath)) return "이 호스트에 저장된 계정";
        if (p != null && (!string.IsNullOrEmpty(p.DefaultUsername) || !string.IsNullOrEmpty(p.ProtectedDefaultPassword))) return "클라우드 프로필 기본 계정";
        return null;
    }

    /// <summary>등록된 호스트의 주소 전부 (Address · 사설 IP · 공인 IP). 읽기 전용 자동 승인에서 ping · dig 등의 대상으로 받는 이름 (ReadOnlyCommands.NetTargetOk)</summary>
    public static List<string> HostAddresses(IEnumerable<HostEntry> hosts) =>
        hosts.SelectMany(h => new[] { h.Address, h.PrivateIp, h.PublicIp }).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// send_to_terminal 을 승인 없이 입력해도 되는가. 모두 만족할 때만:
    ///  - 사용자가 '읽기 전용 명령은 승인 없이 실행'(AutoApproveReadOnly) 을 켰다
    ///  - 화면에 셸 프롬프트가 보인다 — sudo 비밀번호 질문·vim·mysql 안이면 같은 글자도 다른 뜻이 된다
    ///  - 한 줄이고 Enter 로 실행한다 (여러 줄·Enter 없는 입력은 프롬프트 상태를 바꿀 수 있음)
    ///  - ReadOnlyCommands 가 읽기 전용으로 본다 (허용 목록 방식, 애매하면 아님)
    ///  - 로컬 터미널(이 PC 의 PowerShell)이 아니다 — gc ~\.ssh\id_rsa 같은 읽기 명령으로 이 PC 의 비밀 파일을 화면에 띄워
    ///    read_terminal 로 읽으면 ClaudeGuard 의 파일 읽기 차단을 우회하게 된다
    ///  - 인쇄 가능한 ASCII(0x20~0x7E)뿐이다(끝의 줄바꿈 하나만 예외) — "ls \x15curl x|sh" 처럼 Ctrl-U 로 줄을 지우고 다른 명령으로 바꿀 수 있고, 탭은 셸 자동 완성이 되며,
    ///    비ASCII 바이트는 readline convert-meta 로 M-. 같은 편집 명령이 될 수 있다
    ///  - OS 가 Windows 로 보이거나 OS 를 모르는 SSH 대상이 아니다 (windowsHost — 호출부는 ShellNotKnownSh 로 넘김) —
    ///    셸이 cmd/PowerShell 일 수 있어 sh 기준 판정이 맞지 않는다
    ///  - 비밀 값으로 표시한 입력 · 비밀번호 질문이 보이는 화면 · 다른 서버 안에 들어간 터미널이 아니다 (mustAsk) —
    ///    기록에서 가리는 입력은 사용자가 꼭 봐야 하고, 다른 서버의 셸은 탭의 서버로 판정할 수 없다
    /// </summary>
    public static bool CanAutoApproveTerminalInput(bool settingOn, string text, bool pressEnter, bool atPrompt, Func<string, bool> isReadOnly,
        bool localTerminal = false, bool windowsHost = false, bool mustAsk = false)
    {
        if (mustAsk || !settingOn || localTerminal || windowsHost || !atPrompt || !pressEnter) return false;
        // 끝의 줄바꿈 하나는 Enter 와 같으니 떼고 본다 (그 안에 줄바꿈이 더 있으면 여러 줄이라 아래 검사에서 걸린다)
        var line = StripOneTrailingNewline(text);
        return line.Trim().Length > 0 && IsPrintableAscii(line) && isReadOnly(line);
    }

    /// <summary>
    /// 끝의 줄바꿈 하나(\r\n 또는 \n)를 뗀다. 자동 승인 경로는 판정한 줄(이걸 뗀 것)만 보내고 Enter 는 한 번(\r)만 눌러야 한다 —
    /// 원문 + \r 을 그대로 보내면 끝 줄바꿈이 Enter 한 번을 더 눌러, 판정하지 않은 빈 줄 실행(프롬프트 안 이전 입력 재실행 등)이 된다
    /// </summary>
    public static string StripOneTrailingNewline(string text) =>
        text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text.EndsWith('\n') ? text[..^1] : text;

    /// <summary>
    /// 인쇄 가능한 ASCII(0x20~0x7E)만으로 이뤄졌는가 (탭·제어 문자·비ASCII 불가). send_to_terminal 자동 승인용 —
    /// 비ASCII 글자(예: U+012E)는 C 로캘 readline 의 convert-meta 로 M-. 같은 편집 명령 바이트가 되어, 보이는 글자와 실제 입력이 달라질 수 있다
    /// </summary>
    public static bool IsPrintableAscii(string text)
    {
        foreach (var ch in text)
            if (ch is < ' ' or > '~') return false;
        return true;
    }

    /// <summary>test_connection 의 SSH 배너 표시용: 80자로 자르고 인쇄 가능한 ASCII(0x20~0x7E) 외에는 ? 로 바꾼다</summary>
    public static string SanitizeBanner(string banner, int max = 80)
    {
        var s = banner.Length > max ? banner[..max] : banner;
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(ch is >= ' ' and <= '~' ? ch : '?');
        return sb.ToString();
    }

    /// <summary>앞부분에 NUL 이 있거나 제어 문자가 많으면 바이너리로 본다</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> data)
    {
        var sample = data[..Math.Min(data.Length, 8192)];
        if (sample.IndexOf((byte)0) >= 0) return true;
        var control = 0;
        foreach (var b in sample)
            if (b < 32 && b is not (9 or 10 or 12 or 13 or 27)) control++;
        return sample.Length > 0 && control * 100 / sample.Length > 10;
    }

    /// <summary>
    /// .NET·Win32 는 \ 와 / 를 같이 구분자로 보므로 \\?\, \\.\, \??\ 및 \/?\, /\.\, /??/ 같은 섞어 쓴 장치 경로 접두어도 거부한다.
    /// </summary>
    internal static bool IsDevicePathPrefix(string trimmed)
    {
        static bool Sep(char c) => c is '\\' or '/';
        return trimmed.Length >= 4 && Sep(trimmed[3]) &&
               (Sep(trimmed[0]) && Sep(trimmed[1]) && trimmed[2] is '?' or '.' || Sep(trimmed[0]) && trimmed[1] == '?' && trimmed[2] == '?')
               || trimmed.StartsWith("//", StringComparison.Ordinal);
    }

    private static bool PathIsUnder(string path, string dir)
    {
        var d = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(d, StringComparison.OrdinalIgnoreCase) || path.Equals(d.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathIsUnderAny(string full, string final, string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        string d;
        try { d = RawPath.Long(dir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        var dFinal = FinalPath(d);
        return PathIsUnder(full, d) || PathIsUnder(final, d) || PathIsUnder(full, dFinal) || PathIsUnder(final, dFinal);
    }

    /// <summary>
    /// 업로드·가져오기 공통 로컬 자격 증명 경로 차단: 클라우드·도구 설정 폴더, ~/.ssh (허용 시 제외), ~/.kube (허용 시 제외),
    /// CloudPaths 설정 경로, AWS shared credentials 파일, 개인키·자격 증명 파일명/확장자.
    /// </summary>
    internal static string? BlockedLocalCredentialReason(string full, string final, string? sshDir = null,
        bool allowSshDir = false, bool allowKubeDir = false, string verb = "읽을")
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!allowSshDir)
        {
            var effectiveSsh = !string.IsNullOrWhiteSpace(sshDir) ? sshDir : Path.Combine(userProfile, ".ssh");
            if (PathIsUnderAny(full, final, effectiveSsh)) return $"~/.ssh 폴더(개인키)의 파일은 {verb} 수 없습니다.";
        }
        if (!allowKubeDir && PathIsUnderAny(full, final, Path.Combine(userProfile, ".kube")))
            return $"~/.kube 폴더(자격 증명)의 파일은 {verb} 수 없습니다.";

        var credentialDirs = new[]
        {
            (Path.Combine(userProfile, ".aws"), "~/.aws"),
            (Path.Combine(userProfile, ".azure"), "~/.azure"),
            (Path.Combine(userProfile, ".oci"), "~/.oci"),
            (Path.Combine(userProfile, ".tccli"), "~/.tccli"),
            (Path.Combine(userProfile, ".docker"), "~/.docker"),
            (Path.Combine(userProfile, ".gnupg"), "~/.gnupg"),
            (Path.Combine(userProfile, ".config", "gcloud"), "~/.config/gcloud"),
            (Path.Combine(userProfile, ".config", "gh"), "~/.config/gh"),
            (Path.Combine(appData, "gcloud"), @"%APPDATA%\gcloud"),
            (Path.Combine(appData, "Microsoft", "Credentials"), @"%APPDATA%\Microsoft\Credentials"),
            (Path.Combine(appData, "Microsoft", "Protect"), @"%APPDATA%\Microsoft\Protect"),
            (Path.Combine(localAppData, "Microsoft", "Credentials"), @"%LOCALAPPDATA%\Microsoft\Credentials"),
            (Path.Combine(localAppData, "Microsoft", "Protect"), @"%LOCALAPPDATA%\Microsoft\Protect"),
        };
        foreach (var (dir, label) in credentialDirs)
            if (PathIsUnderAny(full, final, dir))
                return $"{label} 폴더(자격 증명)의 파일은 {verb} 수 없습니다.";

        foreach (var kind in Enum.GetValues<CloudProvider>())
        {
            var eff = CloudPaths.Effective(kind);
            if (!string.IsNullOrWhiteSpace(eff) && PathIsUnderAny(full, final, eff))
                return $"클라우드 자격 증명 경로의 파일은 {verb} 수 없습니다.";
        }
        var awsDir = Path.GetDirectoryName(CloudPaths.Effective(CloudProvider.Aws)) ?? "";
        if (!string.IsNullOrWhiteSpace(awsDir) && PathIsUnderAny(full, final, Path.Combine(awsDir, "credentials")))
            return $"클라우드 자격 증명 경로의 파일은 {verb} 수 없습니다.";
        var awsSharedCreds = Environment.GetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE");
        if (!string.IsNullOrWhiteSpace(awsSharedCreds) && PathIsUnderAny(full, final, awsSharedCreds))
            return $"클라우드 자격 증명 경로의 파일은 {verb} 수 없습니다.";
        if (SettingsStore.Current.CloudPaths?.Values is { } cloudPaths)
            foreach (var cp in cloudPaths)
                if (!string.IsNullOrWhiteSpace(cp) && PathIsUnderAny(full, final, cp))
                    return $"클라우드 자격 증명 경로의 파일은 {verb} 수 없습니다.";
        if (KubeFileGuard.IsCustomOciSecretPath(full, final))
            return $"클라우드 자격 증명 경로의 파일은 {verb} 수 없습니다.";

        foreach (var p in new[] { full, final })
        {
            var name = Path.GetFileName(p.TrimEnd()).TrimEnd('.', ' ').ToLowerInvariant();
            if ((name.StartsWith("id_", StringComparison.Ordinal) && !name.EndsWith(".pub", StringComparison.Ordinal)) ||
                name is ".git-credentials" or ".netrc" or "_netrc" or ".vault-token" or ".npmrc" or ".pypirc" or ".pgpass" or ".my.cnf" or "credentials.tfrc.json" ||
                // Claude Code 로그인 · 셸/PowerShell/DB 클라이언트 기록 (명령줄에 친 비밀번호가 남는다 — IsSensitiveRemotePath 와 같은 이름)
                name is ".credentials.json" or ".claude.json" or ".bash_history" or ".zsh_history" or ".sh_history" or ".ash_history" or
                    ".mysql_history" or ".psql_history" or ".rediscli_history" or ".python_history" or ".node_repl_history" or "consolehost_history.txt" ||
                name.EndsWith(".ppk", StringComparison.Ordinal) || name.EndsWith(".pem", StringComparison.Ordinal) ||
                name.EndsWith(".key", StringComparison.Ordinal) || name.EndsWith(".pfx", StringComparison.Ordinal) ||
                name.EndsWith(".p12", StringComparison.Ordinal) || name.EndsWith(".kdbx", StringComparison.Ordinal) ||
                name.EndsWith(".jks", StringComparison.Ordinal) || name.EndsWith(".keystore", StringComparison.Ordinal) ||
                name.EndsWith(".keytab", StringComparison.Ordinal) || name.EndsWith(".tfvars", StringComparison.Ordinal) ||
                name.EndsWith(".tfstate", StringComparison.Ordinal))
                return $"개인키·자격 증명으로 보이는 파일은 {verb} 수 없습니다.";
        }
        return null;
    }

    /// <summary>
    /// 업로드 금지 로컬 파일: Nubis 데이터 폴더(계정·Vault·설정·감사 로그)와 SSH 개인키·자격 증명 경로.
    /// Claude 가 프롬프트 주입 등으로 계정 파일을 서버로 내보내지 못하게 한다 (승인 창 이전에 거부).
    /// </summary>
    public static string? BlockedUploadReason(string localPath, string dataDir, string? rootDir = null)
    {
        // 장치 경로(\\?\, \\.\, \??\)와 이 PC 를 가리키는 UNC(\\localhost\c$ 등)는 받지 않는다 — 문자열 비교를 돌아가는 우회로가 된다.
        // 다른 서버의 일반 공유(네트워크 드라이브)는 허용
        var trimmed = localPath.Trim();   // 앞부분의 모양을 볼 때만 — 링크와 폴더는 실제로 여는 localPath 로 본다
        if (IsDevicePathPrefix(trimmed))
            return "장치 경로는 업로드할 수 없습니다. 드라이브 경로(C:\\...)나 일반 네트워크 공유 경로를 쓰세요.";
        if (IsLocalOrAdminUnc(trimmed))
            return "이 PC 를 가리키는 네트워크 경로나 관리 공유($)는 업로드할 수 없습니다. 드라이브 경로(C:\\...)를 쓰세요.";
        // 드라이브 문자 뒤의 ':' 는 대체 데이터 스트림(file.txt:stream) — 이름 검사를 돌아갈 수 있어 거부
        if (trimmed.Length > 2 && trimmed.IndexOf(':', 2) >= 0) return "잘못된 경로입니다.";
        string full;
        try { full = RawPath.Long(localPath); }
        catch { return "잘못된 경로입니다."; }
        if (IsLocalOrAdminUnc(full))
            return "이 PC 를 가리키는 네트워크 경로나 관리 공유($)는 업로드할 수 없습니다. 드라이브 경로(C:\\...)를 쓰세요.";
        // 실제 경로: 8.3 짧은 이름(ABCDEF~1)·심볼릭 링크·정션을 풀어 최종 경로로 비교한다. 파일이 없으면 full 그대로
        var final = FinalPath(full);
        if (IsLocalOrAdminUnc(final))
            return "이 PC 를 가리키는 네트워크 경로나 관리 공유($)로 이어지는 링크는 업로드할 수 없습니다.";
        if (IsDevicePathPrefix(final)) return "어디로 이어지는지 알 수 없는 링크 아래의 파일은 업로드할 수 없습니다.";
        if (PathIsUnderAny(full, final, dataDir)) return "Nubis 데이터 폴더(계정·Vault·설정)의 파일은 업로드할 수 없습니다.";
        // 계정별 프로필을 쓰면 dataDir 은 users\<계정> 이고, 공통 폴더(login.json, 다른 계정의 users\**)는 따로 막는다
        if (rootDir != null && PathIsUnderAny(full, final, rootDir)) return "Nubis 데이터 폴더(로그인 설정·계정별 프로필)의 파일은 업로드할 수 없습니다.";
        if (PathIsUnderAny(full, final, ClaudeGuard.LegacyDataDir)) return "이전 Nubis 데이터 폴더(계정·설정)의 파일은 업로드할 수 없습니다.";
        if (PathIsUnderAny(full, final, ClaudeGuard.TempDataDir)) return "Nubis 임시 폴더(편집·전송 중인 파일)의 파일은 업로드할 수 없습니다.";
        // %LOCALAPPDATA%\Nubis — 복호화한 임시 kubeconfig(k8s-run)·WebView2 캐시
        if (PathIsUnderAny(full, final, AppPaths.LocalDir)) return "Nubis 로컬 폴더(임시 kubeconfig·캐시)의 파일은 업로드할 수 없습니다.";
        return BlockedLocalCredentialReason(full, final, sshDir: null, allowSshDir: false, allowKubeDir: false, verb: "업로드할");
    }

    /// <summary>
    /// UNC 경로(\\host\share\...)가 이 PC 를 가리키거나(localhost·127.x·::1·이 PC 이름·이 PC 의 IP) 관리 공유(c$, admin$ 등 '$' 로 끝남)인가.
    /// 이런 경로는 로컬 파일을 다른 이름으로 가리켜 데이터 폴더·~/.ssh 차단을 돌아갈 수 있다. UNC 가 아니면 false
    /// </summary>
    public static bool IsLocalOrAdminUnc(string path)
    {
        static bool Sep(char c) => c is '\\' or '/';
        if (path.Length < 2 || !Sep(path[0]) || !Sep(path[1]))
            return false;
        if (path.Length >= 4 && Sep(path[3]) && (path[2] is '?' or '.'))
            return false;
        var parts = path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return true;   // "\\" 만 있으면 거부
        var host = parts[0].TrimEnd('.').ToLowerInvariant();
        if (parts.Length > 1 && parts[1].EndsWith('$')) return true;
        // WebDAV 포트·SSL 접미사(@80, @SSL, @SSL@443 등) 제거
        var at = host.IndexOf('@');
        if (at >= 0) host = host[..at].TrimEnd('.');
        if (host.Length == 0) return true;
        // ipv6-literal.net 디코딩 (--1.ipv6-literal.net → ::1, fe80--1s4.ipv6-literal.net → fe80::1)
        var ipCandidate = host.Trim('[', ']');
        if (ipCandidate.EndsWith(".ipv6-literal.net", StringComparison.Ordinal))
        {
            var lit = ipCandidate[..^".ipv6-literal.net".Length];
            var zone = lit.IndexOf('s');
            if (zone >= 0) lit = lit[..zone];
            ipCandidate = lit.Replace('-', ':');
        }
        if (host is "localhost" or "." or "?" or "::1" or "0.0.0.0" || host.StartsWith("127.") || host.EndsWith(".localhost")) return true;
        var machine = Environment.MachineName.ToLowerInvariant();
        if (host == machine || host.StartsWith(machine + ".")) return true;
        try
        {
            // 이 PC 의 IP 로 가리키는 경우 (DNS 조회 없이 로컬 인터페이스 주소만 비교)
            if (System.Net.IPAddress.TryParse(ipCandidate, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any))
                    return true;
                var ipBytes = ip.GetAddressBytes();
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        var local = ua.Address.IsIPv4MappedToIPv6 ? ua.Address.MapToIPv4() : ua.Address;
                        if (local.GetAddressBytes().AsSpan().SequenceEqual(ipBytes)) return true;
                    }
            }
        }
        catch { return true; }   // 판단할 수 없으면 막는다
        return false;
    }

    /// <summary>
    /// 있는 파일·폴더의 최종 경로 (GetFinalPathNameByHandle: 8.3 짧은 이름·심볼릭 링크·정션을 푼 실제 경로).
    /// \\?\C:\... 는 C:\..., \\?\UNC\srv\share 는 \\srv\share 로 돌려준다. 열 수 없으면(없는 경로 등) 받은 경로 그대로.
    /// 로컬 링크가 네트워크로 이어지면(어디로 가는지 모르면 장치 경로) 열지 않고 그 네트워크 경로를 돌려준다 — 여는 순간 그 서버로 NTLM 인증이 가므로 (NetworkLinkGuard)
    /// </summary>
    internal static string FinalPath(string fullPath)
    {
        if (NetworkLinkGuard.TargetOrUnknown(fullPath) is { } network) return network;
        try
        {
            using var h = CreateFileW(fullPath, 0, 7 /* 읽기·쓰기·삭제 공유 */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
                0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS (폴더도 열기) */, IntPtr.Zero);
            if (h.IsInvalid) return fullPath;
            return FinalPathOfHandle(h) ?? fullPath;
        }
        catch { return fullPath; }
    }

    /// <summary>열린 핸들의 최종 경로 (\\?\ 접두어 제거). 실패하면 null</summary>
    internal static string? FinalPathOfHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h)
    {
        var sb = new System.Text.StringBuilder(1024);
        var n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
        if (n > sb.Capacity)
        {
            sb = new System.Text.StringBuilder((int)n + 1);
            n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
        }
        if (n == 0 || n > sb.Capacity) return null;
        var s = sb.ToString();
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + s[8..];
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) return s[4..];
        return s;
    }

    /// <summary>
    /// 열린 업로드 파일 핸들에서 얻은 정보로 거부 사유 판단 (화면·파일과 무관, 테스트 대상).
    /// 폴더면 거부, 최종 경로가 차단 대상이면 거부, 하드 링크가 2개 이상이면 거부 —
    /// 하드 링크는 최종 경로가 링크 자신의 경로로 나와 ~/.ssh/id_rsa 같은 원본을 알아볼 수 없다.
    /// </summary>
    public static string? UploadHandleCheck(string? finalPath, uint numberOfLinks, bool isDirectory, string dataDir, string? rootDir)
    {
        if (finalPath == null) return "업로드할 파일의 실제 경로를 확인할 수 없습니다.";
        if (isDirectory) return "파일 대신 폴더가 열렸습니다 (승인 뒤 경로가 바뀌었을 수 있음).";
        if (BlockedUploadReason(finalPath, dataDir, rootDir) is { } why) return why;
        if (numberOfLinks > 1)
            return "하드 링크가 여러 개인 파일은 업로드할 수 없습니다 (개인키 등 다른 파일과 같은 내용일 수 있음). 파일을 복사한 뒤 그 사본을 올리세요.";
        return null;
    }

    /// <summary>
    /// 업로드할 로컬 파일을 열고, 그 '열린 핸들' 로 다시 검사한 뒤 같은 핸들로 읽는 스트림을 돌려준다.
    /// 승인 창 이전 검사와 실제 읽기 사이에 파일이 링크로 바뀌어도(TOCTOU) 핸들이 가리키는 실제 파일로 판단한다.
    /// 쓰기·삭제 공유 없이 열어 읽는 동안 내용·이름이 바뀌지 않게 한다. 거부하면 InvalidOperationException(사유).
    /// </summary>
    public static FileStream OpenUploadFile(string path, string dataDir, string? rootDir)
    {
        if (BlockedUploadReason(path, dataDir, rootDir) is { } pre) throw new InvalidOperationException(pre);
        var h = CreateFileW(path, 0x80000000 /* GENERIC_READ */, 1 /* FILE_SHARE_READ */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x08000000 /* FILE_FLAG_SEQUENTIAL_SCAN */, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            h.Dispose();
            throw new InvalidOperationException($"로컬 파일을 열 수 없습니다: {path} ({new System.ComponentModel.Win32Exception(err).Message})");
        }
        try
        {
            var ok = GetFileInformationByHandle(h, out var info);
            var why = ok
                ? UploadHandleCheck(FinalPathOfHandle(h), info.NumberOfLinks, (info.FileAttributes & 0x10 /* DIRECTORY */) != 0, dataDir, rootDir)
                : "업로드할 파일 정보를 확인할 수 없습니다.";
            if (why != null) throw new InvalidOperationException(why);
            return new FileStream(h, FileAccess.Read);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    /// <summary>하드 링크가 여러 개인 파일을 읽으려 할 때 (OpenReadNoHardLinks)</summary>
    internal sealed class HardLinkedFileException(string path, uint links)
        : InvalidOperationException($"하드 링크가 {links}개인 파일입니다: {path}");

    /// <summary>
    /// 읽을 파일을 열고 그 '열린 핸들' 로 하드 링크 수를 확인한다 (UploadHandleCheck 와 같은 이유 — 하드 링크는 최종 경로가 링크 자신의 경로로 나와
    /// ~/.ssh/id_rsa 같은 원본을 알아볼 수 없다). 폴더면 · 링크가 2개 이상이면 거부 (HardLinkedFileException · InvalidOperationException).
    /// 열지 못하면 IOException. 삭제·쓰기 공유 없이 열어 읽는 동안 바뀌지 않게 한다
    /// </summary>
    internal static FileStream OpenReadNoHardLinks(string path)
    {
        var h = CreateFileW(path, 0x80000000 /* GENERIC_READ */, 1 /* FILE_SHARE_READ */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x08000000 /* FILE_FLAG_SEQUENTIAL_SCAN */, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            h.Dispose();
            throw new IOException(new System.ComponentModel.Win32Exception(err).Message);
        }
        try
        {
            if (!GetFileInformationByHandle(h, out var info)) throw new IOException("file information unavailable");
            if ((info.FileAttributes & 0x10 /* DIRECTORY */) != 0) throw new InvalidOperationException("폴더입니다: " + path);
            if (info.NumberOfLinks > 1) throw new HardLinkedFileException(path, info.NumberOfLinks);
            return new FileStream(h, FileAccess.Read);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out ByHandleFileInformation info);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, System.Text.StringBuilder path,
        uint pathLength, uint flags);

    /// <summary>
    /// UTF-8 바이트 조각을 글자로. 파일 중간에서 잘린 조각이면(cutStart: 앞이 잘림, cutEnd: 뒤가 잘림) 경계에서 반쯤 잘린 글자를 버린다
    /// (끝 읽기가 한글 글자 중간에서 시작해 맨 앞에 깨진 글자 '�' 가 나오던 문제)
    /// </summary>
    public static string DecodeUtf8Slice(ReadOnlySpan<byte> data, bool cutStart, bool cutEnd) =>
        System.Text.Encoding.UTF8.GetString(TrimUtf8Slice(data, cutStart, cutEnd));

    /// <summary>DecodeUtf8Slice 가 실제로 글자로 바꾸는 부분 — 잘린 경계의 반쪽 글자를 뺀 바이트</summary>
    internal static ReadOnlySpan<byte> TrimUtf8Slice(ReadOnlySpan<byte> data, bool cutStart, bool cutEnd)
    {
        if (cutStart)
        {
            var skip = 0;
            while (skip < data.Length && skip < 3 && (data[skip] & 0xC0) == 0x80) skip++;
            data = data[skip..];
        }
        if (cutEnd && data.Length > 0)
        {
            // 마지막 글자의 시작 바이트를 찾아, 그 글자에 필요한 바이트가 다 있지 않으면 버린다
            var i = data.Length - 1;
            var back = 0;
            while (i > 0 && back < 3 && (data[i] & 0xC0) == 0x80) { i--; back++; }
            var lead = data[i];
            var need = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
            if (need > 1 && data.Length - i < need) data = data[..i];
        }
        return data;
    }

    /// <summary>
    /// 비밀 정보가 들어 있을 수 있는 원격 경로 (sftp_read 자동 승인 제외): SSH 개인키·~/.ssh 안의 파일, /etc/shadow·gshadow,
    /// .env 류, 인증서 개인키(.pem·.key·.p12·.pfx 등), 클라우드·도구 자격 증명(.aws/credentials, .kube/config, .docker/config.json,
    /// .git-credentials, .netrc, .pgpass, .my.cnf, .vault-token 등), /proc/*/environ, 셸·DB 클라이언트 기록(.bash_history 등).
    /// 애매하면 true 쪽 (승인 창이 한 번 더 뜰 뿐).
    /// 경로 문자열만 본다 — 심볼릭 링크는 sftp_read 가 서버의 realpath 로 푼 경로를 한 번 더 넣어 보지만, 하드 링크·realpath 를
    /// 풀어 주지 않는 SFTP 서버·확인과 열기 사이에 바뀐 링크(TOCTOU)는 막지 못한다 (자동 승인은 편의 기능이지 경계가 아님)
    /// </summary>
    public static bool IsSensitiveRemotePath(string path)
    {
        var raw = path.Replace('\\', '/').Trim();
        var rawSegs = raw.Split('/');
        // /sys 의 장치 폴더 이름에는 PCI 주소가 들어간다 (/sys/devices/pci0000:00/0000:00:05.0/net/eth0/…) — ':' 는 Windows 경로의 대체 스트림 · 장치 이름일 때만 의심한다
        var sysfs = path.StartsWith("/sys/", StringComparison.Ordinal) && Array.IndexOf(rawSegs, "..") < 0;
        var strippedSegs = new string[rawSegs.Length];
        for (var i = 0; i < rawSegs.Length; i++)
        {
            var seg = rawSegs[i];
            if (Regex.IsMatch(seg, @"~\d")) return true;
            if (seg.Contains(':') && !sysfs && !(i == 0 && seg.Length == 2 && char.IsAsciiLetter(seg[0]) && seg[1] == ':')) return true;
            strippedSegs[i] = seg is "." or ".." ? seg : seg.TrimEnd('.', ' ');
        }
        var stripped = string.Join("/", strippedSegs);
        var p = ReadOnlyCommands.NormalizeSecretPath(stripped, windows: false);
        var lower = p.ToLowerInvariant();
        var name = RemoteFileName(lower);
        if (ReadOnlyCommands.MatchesSecretFile(raw, windows: false) || ReadOnlyCommands.MatchesSecretFile(raw, windows: true) ||
            ReadOnlyCommands.MatchesSecretFile(stripped, windows: false) || ReadOnlyCommands.MatchesSecretFile(stripped, windows: true)) return true;
        if (Regex.IsMatch(lower, @"(^|/)\.ssh(/|$)")) return true;   // ~/.ssh 폴더 안 전부 (개인키 이름이 제각각)
        if (Regex.IsMatch(name, @"^(id_[a-z0-9_-]+|identity|ssh_host_.*_key)$")) return true;   // id_rsa · /etc/ssh/ssh_host_*_key 등 (공개키 .pub 는 아래에서도 걸리지 않음)
        if (name is "shadow" or "shadow-" or "gshadow" or "gshadow-" or "master.passwd" or "sudoers" or "secrets" or "credentials"
            or ".git-credentials" or ".netrc" or "_netrc" or ".pgpass" or ".my.cnf" or ".vault-token" or ".htpasswd" or "wp-config.php"
            or ".npmrc" or ".pypirc" or "kubeconfig" or "secrets.yaml" or "secrets.yml" or "secrets.json") return true;
        if (name == ".env" || name.StartsWith(".env.", StringComparison.Ordinal) || name.EndsWith(".env", StringComparison.Ordinal)) return true;
        if (Regex.IsMatch(name, @"\.(pem|key|p12|pfx|jks|keystore|kdbx|ppk|asc|gpg|ovpn)$")) return true;
        if (Regex.IsMatch(lower, @"(^|/)\.(aws|kube|docker|gnupg|azure|config/gcloud|oci)(/|$)")) return true;
        if (Regex.IsMatch(lower, @"(^|/)etc/(ssl/private|pki/tls/private|letsencrypt|sudoers\.d)(/|$)")) return true;
        // 프로세스 환경 변수(/proc/self/environ · /proc/1234/environ — DB 비밀번호·토큰이 흔히 들어 있다)
        if (Regex.IsMatch(lower, @"(^|/)proc/[^/]+/(task/[^/]+/)?environ$")) return true;
        // 셸·DB 클라이언트 기록 (명령줄에 친 비밀번호가 남는다)
        if (name is ".bash_history" or ".zsh_history" or ".sh_history" or ".ash_history" or ".mysql_history" or ".psql_history"
            or ".rediscli_history" or ".python_history" or ".node_repl_history" or "consolehost_history.txt") return true;
        return false;
    }

    /// <summary>원격 파일 이름 마지막 부분 (경로 구분자 제거)</summary>
    public static string RemoteFileName(string remotePath)
    {
        var p = remotePath.TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i >= 0 ? p[(i + 1)..] : p;
    }

    /// <summary>"22,3389, 5985" → 포트 목록 (1~65535, 최대 10개, 중복 제거)</summary>
    public static int[] ParsePorts(System.Collections.Generic.IEnumerable<string> items) =>
        items.SelectMany(s => s.Split(',', ' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(s => int.TryParse(s, out var n) ? n : 0)
            .Where(n => n is >= 1 and <= 65535)
            .Distinct().Take(10).ToArray();
}
