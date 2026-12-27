using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 커서 줄의 새 셸 프롬프트에서 읽은 것 (TerminalCwd 가 쓴다 — 형식별 예는 PromptFixtureTests).
/// 폴더는 화면에 실제 경로가 다 보이는 형식에서만 읽는다: fish·powerline 처럼 줄여 그리는 형식은 사용자·호스트만 (Folder = null).
/// 화면의 줄은 서버가 마음대로 만들 수 있고 이 코드는 UI 스레드에서 돈다 — 되풀이되는 조각은 원자 그룹으로 묶어 되짚지 않게 한다 (지수 시간 방지)
/// </summary>
/// <param name="Folder">프롬프트에 보이는 폴더 글자 그대로 — 뒤에 git 브랜치 같은 꼬리가 붙어 있을 수 있다. 알 수 없으면 null</param>
/// <param name="NameOnly">Folder 가 경로가 아니라 마지막 폴더 이름만인가 ("[user@host 폴더]$" · "user@host:폴더$")</param>
internal sealed record ShellPrompt(string User, string Host, string? Folder, bool NameOnly = false)
{
    // ---------- 조각 ----------
    /// <summary>프롬프트 끝 글자</summary>
    private const string End = "[$#%>❯➜λ»]";
    /// <summary>앞머리: (venv) · (base) · (chroot) · 시각</summary>
    private const string Pre = @"^(?:(?:\([^()]*\)|\[?\d{1,2}:\d{2}(?::\d{2})?(?:\s[AP]M)?\]?(?=\s))\s*)*";
    /// <summary>사용자 — AD 에 가입한 서버(sssd)는 "me@corp.local" 처럼 이름에 @ 가 든다: 마지막 @ 앞까지가 사용자다</summary>
    private const string User_ = @"(?<u>[^@\s\[\]()㉿\uE0A0-\uE0D4]+(?:@[^@:/~\s\[\]()㉿\uE0A0-\uE0D4]+)*)";
    /// <summary>호스트 — 경로(/srv · ~/x)는 아니다</summary>
    private const string Host_ = @"(?<h>[^@:/~\s\[\]()\uE0A0-\uE0D4]+)";
    /// <summary>뒤에 공백이 오는 호스트 — 끝 글자가 붙어 있으면("root@web# dmesg &gt; x" · "SYS@ORCL&gt; ") 폴더 없는 프롬프트에 친 명령이다</summary>
    private const string HostThenSpace = Host_ + @"(?<![$#%>❯➜λ»])";
    /// <summary>
    /// 꼬리들: (main) · git:(main) · [main *] · {x} · ‹main› · &lt;main&gt; · 시각 · 가지 아이콘+이름 · 기호(✗ * ±), 끝으로 "on main …".
    /// 한 번 읽은 꼬리는 되짚지 않는다(원자 그룹) — 그래서 글자가 정해지지 않은 조각은 끝 글자(stop)를 삼키지 않게 하고,
    /// 뒤를 모두 삼키는 "on …" 은 되풀이하지 않고 마지막에 한 번만 본다
    /// </summary>
    /// <param name="stop">꼬리가 아니라 프롬프트의 끝인 자리 (빈 글자면 줄 끝까지 모두 꼬리)</param>
    private static string Tails(string stop, bool atLeastOne = false)
    {
        var ch = stop.Length > 0 ? $"(?!{stop})" : "";
        var item = @"(?:(?:git:)?\((?>(?:[^()]|\([^()]*\))*)\)|\[[^\[\]]*\]|\{[^{}]*\}|‹[^‹›]*›|<[^<>]*>" +
                   $@"|(?<=\s)(?:git:(?:{ch}\S)+|[\uE0A0\uE725\uF126\uF418]\s?(?:{ch}\S)+|\d{{1,2}}:\d{{2}}(?::\d{{2}})?(?:\s?[AP]M)?" +
                   $@"|(?:{ch}[^\p{{L}}\p{{N}}\s/~._()\[\]{{}}<‹-])+))";
        const string on = @"\s+on\s\S.*?(?<!\s)";   // 낱말 끝에서만 멈춘다 — 긴 공백의 칸마다 뒤를 다시 읽지 않게
        return atLeastOne ? $@"(?:(?>(?:\s*{item})+)(?:{on})?|{on})" : $@"(?>(?:\s*{item})*)(?:{on})?";
    }
    /// <summary>줄 끝의 프롬프트에 붙은 꼬리</summary>
    private static readonly string LineTails = Tails(End + "$");
    /// <summary>프롬프트 끝 글자 뒤 공백("$ ")·공백 두 개가 끼지 않는 글자 — 끼면 명령을 입력 중인 줄이거나 표 같은 출력이다</summary>
    private const string Text = @"(?:(?!" + End + @"\s|\s\s).)*?";

    /// <summary>안전망: 정규식은 줄 길이에 비례해 끝나게 만들었지만, 그래도 오래 걸리면 그만두고 프롬프트가 아닌 것으로 본다 (UI 스레드가 멈추지 않게)</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(500);

    /// <summary>이 클래스의 정규식 전부 (Warm 용) — Make 가 채우므로 정규식보다 먼저 만들어져야 한다</summary>
    private static readonly List<Regex> All = [];

    private static Regex Make(string pattern)
    {
        var rx = new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, Limit);
        All.Add(rx);
        return rx;
    }

    /// <summary>Warm 이 돌려 보는 글자 — 정규식마다 적어도 하나는 맞아야 한다 (맞지 않는 글자는 매칭 코드까지 가지 않아 준비가 되지 않는다)</summary>
    private static readonly string[] WarmSamples =
    [
        "u@web:~/x (main)$", "u@web:x (main)$", "[u@web ~] (main)$", "[u@web:ORCL ~]$", "[u@web:~]$", "u@web x (main) %", " u@web \uE0B0 ~ \uE0B0",
        "└─$", "$", "┌──(u㉿web)-[~]", "u@web:~/x", "u@web ~", "u in web in ~", "➜  x", "~/x (main)", "[u@web:5432 x]#",
    ];

    /// <summary>
    /// 정규식의 매칭 코드는 처음 맞춰 볼 때 만들어진다(하나에 수십 ms, 시간 한도에도 들어간다) — 첫 프롬프트·첫 Enter 때 UI 스레드가
    /// 멈칫하지 않게 배경 스레드에서 미리 한 번씩 돌린다
    /// </summary>
    internal static void Warm()
    {
        foreach (var rx in All)
            foreach (var s in WarmSamples)
                try { rx.IsMatch(s); }
                catch (RegexMatchTimeoutException) { }   // 느린 PC: 만드는 시간이 한도를 넘어도 만든 것은 남는다
    }

    // ---------- 한 줄 프롬프트 ----------
    /// <summary>"user@host:경로$" (Debian·Ubuntu) · "user@host:경로>" (SUSE) · "user@host:경로%" (tcsh·zsh). "a@b:/x 45%" 같은 진행률은 아니다</summary>
    private static readonly Regex Colon = Make($@"(?!.*\s\d{{1,3}}%$){Pre}{User_}@{Host_}:(?<p>[~/]{Text})\s*{End}$");
    /// <summary>
    /// "user@host:폴더$" — PS1 의 \W 처럼 마지막 폴더 이름만 보이는 것. DB 프롬프트("root@localhost:mydb&gt;" · "postgres@h:mydb=#")와
    /// 헷갈리지 않게 끝 글자는 $ # % 만, 이름이 = 같은 기호로 끝나면 아니다
    /// </summary>
    private const string Name = @"[^\s~/:$#%>()\[\]{}<‹][^\s/:]*?";
    private const string NameEnd = @"(?<![=*^!'""?-])";
    private static readonly Regex ColonName = Make($@"(?!.*\s\d{{1,3}}%$){Pre}{User_}@{Host_}:(?<n>{Name}{NameEnd}{LineTails})\s*[$#%]$");
    /// <summary>
    /// "[user@host:값 폴더]$" 의 값 — PS1 의 $ORACLE_SID · \l(터미널 번호). 비어 있을 수도 있다("[user@host: 폴더]$"). 경로(BracketColon)가 아니다
    /// </summary>
    private const string HostValue = @":(?:[^\s\]~/][^\s\]]*)?";
    /// <summary>
    /// 대괄호로 두른 DB 프롬프트: MySQL 의 "[root@localhost mydb]&gt;", psql 의 "[postgres@db:5432 mydb]#"(값이 네 자리 이상 숫자 = 포트이고 뒤가 경로가 아님.
    /// 세 자리는 PS1 의 \l — 접속이 많은 서버의 터미널 번호다)
    /// </summary>
    private const string NotDbBracket = @"(?!\[[^\s\]]*@(?:(?:localhost|127\.0\.0\.1) [^~/\]][^\]]*\]\s*>|[^\s:\]]+:\d{4,5} [^~/\]]))";
    /// <summary>
    /// "[user@host 폴더]$" (RHEL) · "[user@host:값 폴더]$" (Oracle 서버) · "[user@host: 폴더]$" — 닫는 괄호 뒤에 꼬리가 와도 된다.
    /// 값이 붙은 모양은 끝 글자가 $ # % 일 때만 (MySQL 의 "[root@db:3306 mydb]&gt;" 와 헷갈리지 않게)
    /// </summary>
    private static readonly Regex Bracket =
        Make($@"{Pre}{NotDbBracket}\[{User_}@{Host_}(?:{HostValue}(?=.*[$#%]$))? (?<n>[^\]]+)\]{LineTails}\s*{End}$");
    /// <summary>psql 관리자의 "[postgres@db:5432 mydb]#" — NotDbBracket 이 빼는 모양 중 셸로도 읽힐 수 있는 # 로 끝나는 것</summary>
    private static readonly Regex DbBracket = Make($@"{Pre}(?!{NotDbBracket})\[[^\]]+\]#$");

    /// <summary>커서 줄이 대괄호로 두른 DB 프롬프트인가</summary>
    internal static bool IsDbBracket(string screen)
    {
        var last = screen.Replace("\r", "").Split('\n')[^1].TrimEnd();
        try { return last.Length is > 0 and <= MaxLine && DbBracket.IsMatch(last); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>"[user@host:경로]$"</summary>
    private static readonly Regex BracketColon = Make($@"{Pre}\[{User_}@{Host_}:(?<p>[~/][^\]]*)\]{LineTails}\s*{End}$");
    /// <summary>공백 뒤의 폴더 이름. 괄호로 시작하면 폴더가 아니다 (MySQL 의 "root@localhost [(none)]&gt;")</summary>
    private const string Word = @"[^\s~/()\[\]{}<‹]\S*?" + WordEnd;
    /// <summary>끝 글자가 = 같은 기호에 바로 붙어 있으면 폴더가 아니다 (psql 의 "postgres@localhost mydb=#"). zsh 는 끝 글자 앞에 공백을 둔다("old- %")</summary>
    private const string WordEnd = @"(?<![=*^!'""?-][$#>])(?:" + NameEnd + @"|(?=\s))";
    /// <summary>MySQL 의 "root@localhost mydb&gt;" (프롬프트를 \u@\h \d&gt; 로 정한 것) — 끝이 &gt; 인 셸(fish)은 폴더를 ~ · / 부터 그린다</summary>
    private const string NotDb = @"(?!\S*@(?:localhost|127\.0\.0\.1)\s(?>(?:in\s)?)[^~/\s<][^$#%<>❯➜λ»]*>(?:\s|$))";
    /// <summary>"user@host 폴더 %" (macOS zsh) · "user@host ~/x (main)>" (fish). 폴더는 줄여 그린 것일 수 있어 ~ 와 / 만 믿는다</summary>
    private static readonly Regex Spaced =
        Make($@"(?!.*\s\d{{1,3}}%$){Pre}{NotDb}{User_}@{HostThenSpace}\s(?:in\s)?(?:(?<p>[~/])|[~/]{Text}|{Word}{LineTails})\s*{End}$");
    /// <summary>powerline (agnoster 등) — 칸 사이와 끝이 화살 글자</summary>
    private static readonly Regex Powerline = Make($@"^[\s\uE0B0-\uE0D4]*{User_}@{Host_}\s*[\uE0B0-\uE0D4].*[\uE0B0-\uE0D4]$");

    // ---------- 두 줄 프롬프트: 윗줄에 사용자·호스트, 커서 줄에는 끝 글자만 ----------
    private static readonly Regex CornerEnd = Make($@"^[└╰][─\-╼>]*\s*{End}$");
    /// <summary>모서리 없는 끝 글자. ">" 는 여러 줄 명령의 이어 쓰기 표시(PS2)와 구별되지 않아 뺀다</summary>
    private static readonly Regex BareEnd = Make("^[$#%❯➜λ»]$");
    /// <summary>"┌──(kali㉿kali)-[~]" (Kali) · "┌─[user@parrot]─[~]" (Parrot)</summary>
    private static readonly Regex BoxHead =
        Make(@"^[┌╭][─\-]*(?:[(\[][^()\[\]]*[)\]][─\-]*)*?[(\[](?<u>[^@㉿\s()\[\]]+?(?:@[^@㉿\s()\[\]]+)*?)(?:@|㉿|💀)(?<h>[^@㉿\uDC80:/~\s()\[\]]+)[)\]][─\-]*\[(?<p>[^\[\]]+)\]");
    private static readonly Regex Corner = Make(@"^[┌╭][─\-]*\s*");
    private static readonly Regex ColonHead = Make($"{Pre}{User_}@{Host_}:(?<p>[~/]{Text})$");
    private static readonly Regex SpacedHead = Make($@"{Pre}{User_}@{HostThenSpace}\s(?:in\s)?(?:(?<p>[~/])|[~/]{Text})$");
    /// <summary>
    /// starship: "user in 🌐 host in ~/x on main". 호스트를 감춘 "root in app on main" 의 app 은 폴더다 — 🌐 가 없으면 뒤에 in 이 와야 호스트로 본다
    /// </summary>
    private static readonly Regex StarshipHead = Make($@"^{User_}\s(?:in|on|at)\s(?:🌐\s*{Host_}\s(?:in|on)|{Host_}\sin)\s\S.*$");

    /// <summary>이보다 긴 줄은 프롬프트로 보지 않는다 (서버가 보낸 매우 긴 줄에 정규식을 돌리지 않게)</summary>
    private const int MaxLine = 1024;

    /// <summary>화면의 마지막 줄(빈 줄 제외)이 새 프롬프트면 그 내용. 명령을 입력 중이거나 프롬프트가 아니면 null</summary>
    internal static ShellPrompt? Read(string screen)
    {
        try { return Parse(screen); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>Read 의 본체 — 정규식이 시간 한도를 넘기면 예외 (테스트가 한도에 닿지 않는지 본다)</summary>
    internal static ShellPrompt? Parse(string screen)
    {
        string? last = null, above = null;
        foreach (var raw in screen.Replace("\r", "").Split('\n').Reverse())
        {
            var line = raw.TrimEnd();
            if (last == null) { if (line.Length > 0) last = line; continue; }
            above = line;   // 두 줄 프롬프트는 바로 윗줄이어야 한다 (빈 줄이면 아님)
            break;
        }
        if (last == null || last.Length > MaxLine) return null;
        if (Colon.Match(last) is { Success: true } c) return Of(c);
        if (ColonName.Match(last) is { Success: true } cn)
            return new(cn.Groups["u"].Value, cn.Groups["h"].Value, cn.Groups["n"].Value.TrimEnd(), NameOnly: true);
        if (Bracket.Match(last) is { Success: true } b)
        {
            var name = b.Groups["n"].Value;
            var isPath = name.StartsWith("~/", StringComparison.Ordinal) || name.Length > 1 && name[0] == '/';   // PS1 의 \w
            return new(b.Groups["u"].Value, b.Groups["h"].Value, name, NameOnly: !isPath);
        }
        if (BracketColon.Match(last) is { Success: true } bc) return Of(bc);
        if (Spaced.Match(last) is { Success: true } s) return Of(s);
        if (Powerline.Match(last) is { Success: true } pl) return Of(pl);

        if (above == null || above.Length is 0 or > MaxLine) return null;
        var corner = CornerEnd.IsMatch(last);
        if (!corner && !BareEnd.IsMatch(last)) return null;
        if (corner && BoxHead.Match(above) is { Success: true } box) return Of(box);
        var head = Corner.Replace(above, "");
        if (ColonHead.Match(head) is { Success: true } ch) return Of(ch);
        if (SpacedHead.Match(head) is { Success: true } sh) return Of(sh);
        // "me in the house in …" 같은 문장과 헷갈리지 않게 끝 글자가 셸 테마의 것일 때만
        if (last[^1] is '❯' or '➜' or 'λ' or '»' && StarshipHead.Match(head) is { Success: true } st) return Of(st);
        return null;
    }

    private static ShellPrompt Of(Match m) =>
        new(m.Groups["u"].Value, m.Groups["h"].Value, m.Groups["p"] is { Success: true } p ? p.Value.TrimEnd() : null);

    private const string EndThenText = End + @"(?:\s|$)";
    private static readonly Regex Leading = Make(
        $@"{Pre}(?:{User_}@{Host_}:(?:[~/].*?{EndThenText}|{Name}{NameEnd}{Tails(EndThenText)}\s*[$#%](?:\s|$))" +
        $@"|{NotDbBracket}\[{User_}@{Host_}(?:(?: [^\]]+|:[~/][^\]]*)\]{Tails(End)}\s*{End}|:[^\]~/][^\]]*\]{Tails(End)}\s*[$#%])" +
        $@"|{NotDb}{User_}@{HostThenSpace}\s(?:in\s)?(?:[~/]{Text}|{Word}{Tails(EndThenText)})\s*{EndThenText})");

    /// <summary>줄 맨 앞의 프롬프트 — 뒤에 명령이 있어도 된다 ("ubuntu@web:~$ ssh db"). 프롬프트가 없으면 null</summary>
    internal static (string User, string Host)? AtLineStart(string line)
    {
        if (line.Length > 8 * MaxLine) return null;
        if (line.Length > MaxLine) line = line[..MaxLine];   // 뒤는 친 명령이다
        try { return Leading.Match(line) is { Success: true } m ? (m.Groups["u"].Value, m.Groups["h"].Value) : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>
    /// 호스트가 보이지 않는 셸 프롬프트로 보이는 줄: "$" · "bash-5.1$" · "web%" · "❯" · oh-my-zsh 의 "➜  폴더 …" · SUSE root 의 "web:/etc #" ·
    /// alpine 의 "/app #". 진행률("45%")은 아니다
    /// </summary>
    private static readonly Regex Hostless = Make(@"^(?:➜\s.*|[^\s@]{0,40}(?:[$#❯➜λ»]|(?<!\d)%)|(?:[\w.-]+:)?[~/]\S*\s[$#])$");

    /// <summary>
    /// 커서 줄이 사용자·호스트·폴더를 알 수 없는 셸 프롬프트로 보이는가. 그러면 전에 다른 프롬프트에서 읽은 폴더는 지금 폴더가 아닐 수 있다
    /// (bash 로그인 뒤 zsh · sh 로 바꾼 경우)
    /// </summary>
    internal static bool LooksHostless(string screen)
    {
        var last = screen.Replace("\r", "").Split('\n')[^1].TrimEnd();
        try { return last.Length is > 0 and <= MaxLine && Hostless.IsMatch(last); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    // ---------- 폴더 꼬리 ----------
    private static readonly Regex TailSplit = Make($"^(?<p>.+?){Tails("", atLeastOne: true)}$");

    /// <summary>폴더 글자에서 꼬리(git 브랜치·시각·기호)로 보이는 뒷부분을 뗀 것. 꼬리가 없으면 null. "보고서 (사본)" 같은 진짜 폴더 이름일 수도 있다</summary>
    internal static string? WithoutTail(string folder)
    {
        try { return TailSplit.Match(folder) is { Success: true } m ? m.Groups["p"].Value.TrimEnd() : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>
    /// 프롬프트의 폴더일 수 있는 경로들 (home 은 ~ 를 바꿀 폴더). 첫째는 보이는 글자 그대로, 다음은 꼬리를 뗀 것 —
    /// 꼬리로 보이는 것이 없는데 공백이 있으면("~/repo main" 처럼 괄호 없이 브랜치만 붙인 프롬프트) 공백 앞까지도 후보다.
    /// 경로일 수 없는 것("~ (main)" · 줄여 그린 "~/…/x")은 뺀다. 이름만 보이는 프롬프트이거나 폴더를 모르면 빈 목록
    /// </summary>
    internal FolderCandidates Candidates(string home)
    {
        var list = new List<string>();
        if (Folder == null || NameOnly) return new(list, false);
        void Add(string text)
        {
            if (ToPath(text.TrimEnd(), home) is { } p && !list.Contains(p)) list.Add(p);
        }
        Add(Folder);
        var bare = WithoutTail(Folder);
        if (bare != null) Add(bare);
        else
            for (int i = Folder.IndexOf(' '), n = 0; i > 0 && n < 4; i = Folder.IndexOf(' ', i + 1), n++) Add(Folder[..i]);
        return new(list, bare != null);
    }

    private static string? ToPath(string text, string home)
    {
        if (text.Split('/').Any(s => s is "..." or "…")) return null;   // 줄여 그린 경로 (PROMPT_DIRTRIM · Kali)
        if (text == "~") return home;
        if (text.StartsWith("~/", StringComparison.Ordinal)) return home.TrimEnd('/') + text[1..];
        return text.StartsWith('/') ? text : null;
    }
}

/// <param name="Paths">폴더일 수 있는 경로 (첫째 = 프롬프트에 보이는 글자 그대로)</param>
/// <param name="HasTail">git 브랜치·시각 같은 꼬리가 붙은 모양인가 — 그러면 첫째를 그대로 믿지 않는다</param>
internal sealed record FolderCandidates(IReadOnlyList<string> Paths, bool HasTail)
{
    /// <summary>서버에 물어보지 않고 고른 폴더. 꼬리와 폴더 이름을 구별할 수 없으면 null</summary>
    internal string? Certain => Paths.Count == 1 || Paths.Count > 1 && !HasTail ? Paths[0] : null;

    /// <summary>
    /// 서버에 실제로 있는 폴더로 고른다: 하나만 있으면 그것. 둘 다 있으면("repo" 와 "repo (main)") 꼬리 모양일 때는 알 수 없음(null),
    /// 꼬리 모양이 아니면 보이는 글자 그대로
    /// </summary>
    internal string? Pick(IReadOnlyList<bool> exists)
    {
        var found = Paths.Where((_, i) => exists[i]).ToList();
        return found.Count == 1 || found.Count > 1 && !HasTail && exists[0] ? found[0] : null;
    }
}
