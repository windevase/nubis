// cmd 및 Windows 기본 명령(ipconfig · ping · tracert · nslookup 등) 판정
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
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

    private static readonly char[] CmdArgSeparators = { ';', ',', '=' };

    private static readonly HashSet<string> CmdBuiltins = new(StringComparer.OrdinalIgnoreCase) { "dir", "type", "echo", "ver", "vol", "date", "time" };

    private static readonly Regex CmdRedirWordRx = new(@"^(?:[0-9]?>>?nul|2>&1)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CmdRedirOpRx = new(@"^[0-9]?>>?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 따옴표 밖 공백 구분 토큰 중 '>' 를 포함하는 모든 토큰이 독립된 cmd 리디렉션(CmdRedirWordRx)이거나
    /// 독립된 CmdRedirOpRx 다음 토큰이 정확히 "nul"(대소문자 무시)인지 확인한다.
    /// </summary>
    private static bool CmdRedirectTokensOk(string seg)
    {
        var bareTokens = StripQuoted(seg, cmd: true).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < bareTokens.Length; i++)
        {
            var tok = bareTokens[i];
            if (!tok.Contains('>')) continue;
            if (CmdRedirWordRx.IsMatch(tok)) continue;
            if (CmdRedirOpRx.IsMatch(tok) && i + 1 < bareTokens.Length && bareTokens[i + 1].Equals("nul", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            return false;
        }
        return true;
    }

    private static List<string> StripCmdRedirectWords(List<(string Text, bool Quoted)> args)
    {
        var res = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var x = args[i];
            if (!x.Quoted && CmdRedirWordRx.IsMatch(x.Text)) continue;
            if (!x.Quoted && CmdRedirOpRx.IsMatch(x.Text) && i + 1 < args.Count && !args[i + 1].Quoted && args[i + 1].Text.Equals("nul", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            res.Add(x.Text);
        }
        return res;
    }

    private static bool CheckCmd(string command, out string reason)
    {
        reason = "";
        var bare = StripQuoted(command, cmd: true);   // cmd 는 큰따옴표만 따옴표
        if (HasUnbalancedQuotes(command, cmd: true)) { reason = "따옴표 짝이 맞지 않음"; return false; }
        if (command.Contains("\\\"", StringComparison.Ordinal)) { reason = "따옴표 앞 백슬래시(\\\")"; return false; }
        if (!HasValidCmdQuotes(command)) { reason = "인자 경계가 아닌 따옴표(\")"; return false; }
        if (bare.Contains('^')) { reason = "이스케이프(^)"; return false; }   // ^" ^& 로 따옴표·구분자 해석이 어긋남
        // cmd 에서 ; , = 는 명령 구분자가 아니라 인자 구분자(공백과 같은 취급)다 — 이 판별기가 ; 로 구간을 나누면 `net user admin ;ECHO.exe` 의 ;ECHO.exe 가
        // 새 명령으로 보이지만 실제로는 net.exe 의 인자(= 비밀번호)다. 따옴표 밖의 ; , = 는 거부한다 (nslookup -type=mx 도 cmd 에서는 승인 창 — PowerShell 에서는 허용)
        if (bare.IndexOfAny(CmdArgSeparators) >= 0) { reason = "cmd 인자 구분자(; , =)"; return false; }
        // 입력 리다이렉션: findstr . < 파일 처럼 인자 검사를 거치지 않고 파일을 읽는다
        if (bare.Contains('<')) { reason = "입력 리다이렉션(<)"; return false; }
        if (HasUncPath(command)) { reason = "UNC 경로 (원격 서버로 NTLM 인증 전송)"; return false; }
        // %VAR% 확장은 파싱 전에 (따옴표 안에서도) 일어난다 → 단순 %이름% 만 허용, %VAR:a=b% · %VAR:~n% 치환과 !지연 확장! 거부
        if (command.Contains('!')) { reason = "지연 확장(!)"; return false; }
        // 확장되는 값에 따옴표·& · | · < · > 가 들어갈 수 없는 고정 목록의 변수만 허용 — %CMDCMDLINE% 은 이 명령 줄 전체(따옴표 포함)로 확장돼
        // echo "%CMDCMDLINE% & net user x P /add & " 처럼 따옴표 짝을 어긋나게 한다. 목록 밖 변수(사용자가 만든 값 포함)는 거부
        if (Regex.Replace(command, @"%([A-Za-z_][\w()]*)%", m => CmdSafeVars.Contains(m.Groups[1].Value) ? "" : m.Value).Contains('%'))
        { reason = "변수 치환·부분 문자열 확장(%) 또는 허용 목록에 없는 변수"; return false; }
        var noNul = Regex.Replace(bare, @"(?<=^|[ \t&|])(?:[0-9]?>>?[ \t]*nul|2>&1)(?=$|[ \t&|])", " ", RegexOptions.IgnoreCase);
        if (noNul.Contains('>')) { reason = "파일로 출력(>)"; return false; }
        if (bare.Contains('%') && Regex.IsMatch(bare, @"%[^%\s]+%.*\(")) { reason = "변수 확장 실행"; return false; }
        var segments = SplitCmdSegments(command);
        for (var si = 0; si < segments.Count; si++)
        {
            var (seg, sep) = segments[si];
            var t = TokensWithQuote(seg, DoubleQuoteOnly);
            if (t.Any(x => x.Text.Length == 0)) { reason = "빈 인자"; return false; }
            if (t.Count == 0) continue;
            if (!CmdRedirectTokensOk(seg)) { reason = "파일로 출력(>)"; return false; }
            if (!t[0].Quoted && (CmdRedirWordRx.IsMatch(t[0].Text) || CmdRedirOpRx.IsMatch(t[0].Text))) { reason = "허용되지 않은 리디렉션(>)"; return false; }
            // 명령 이름에 따옴표가 있으면(`"dir"` · `d"i"r` · `"echo"`) cmd 는 내장 명령이 아니라 PATH 의 같은 이름 exe 를 찾아 실행한다
            if (FirstWordHasQuote(seg)) { reason = "따옴표가 붙은 명령 이름"; return false; }
            // dir · type · echo · ver · vol · date · time 은 cmd 내장 명령이라 .exe 가 없다 — dir.exe 는 PATH·현재 폴더의 같은 이름 파일을 실행한다
            if (t[0].Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && CmdBuiltins.Contains(t[0].Text[..^4]))
            { reason = $"내장 명령 이름의 .exe: {t[0].Text}"; return false; }
            var first = t[0].Text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? t[0].Text[..^4] : t[0].Text;
            var args = StripCmdRedirectWords(t.Skip(1).ToList());
            // 표준 입력을 기다리는 형태: 앞에 파이프(|)가 없는 구간의 findstr · find · sort 에 파일 인자가 없으면 입력 대기로 끝나지 않는다
            if (sep != "|" && first.ToLowerInvariant() is "findstr" or "find" or "sort" && !WinHasFileOperand(first, args))
            { reason = $"표준 입력을 기다림(파일 인자 없음): {first}"; return false; }
            // date /t · time /t 는 현재 날짜·시각 출력 (/t 없이 쓰면 시스템 시각을 입력받아 바꾼다)
            if (first.ToLowerInvariant() is "date" or "time")
            {
                if (args.Count == 1 && args[0].Equals("/t", StringComparison.OrdinalIgnoreCase)) continue;
                reason = $"허용 목록에 없는 명령/옵션: {seg}";
                return false;
            }
            // type: 파일 인자 정규화·장치 이름 (type con 은 입력 대기)
            if (first.Equals("type", StringComparison.OrdinalIgnoreCase) && !WinFileOperandsOk("type", args))
            { reason = $"이상한 파일 경로(8.3 짧은 이름·끝의 점/공백·: 스트림·장치 이름): {seg}"; return false; }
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

    /// <summary>
    /// cmd 큰따옴표가 인자 경계(또는 옵션 접두어의 콜론 뒤)에만 놓였는지 검사한다.
    /// 중간 따옴표(a"b" · "file"extra · ".""*)를 거부하고, findstr /ic:"error" 같은 옵션 접두어는 허용한다.
    /// </summary>
    internal static bool HasValidCmdQuotes(string command)
    {
        for (var i = 0; i < command.Length; i++)
        {
            if (command[i] != '"') continue;
            var open = i;
            var openOk = open == 0 || command[open - 1] is ' ' or '\t' or '&' or '|';
            if (!openOk && command[open - 1] == ':')
            {
                var start = open - 1;
                while (start > 0 && command[start - 1] is not (' ' or '\t' or '&' or '|'))
                    start--;
                if (start < open && command[start] is '/' or '-')
                {
                    openOk = true;
                    for (var k = start; k < open; k++)
                        if (command[k] == '"') { openOk = false; break; }
                }
            }
            if (!openOk) return false;

            var close = command.IndexOf('"', open + 1);
            if (close < 0) return false;
            var closeOk = close + 1 == command.Length || command[close + 1] is ' ' or '\t' or '&' or '|';
            if (!closeOk) return false;
            i = close;
        }
        return true;
    }

    /// <summary>cmd 명령을 따옴표 밖 구분자(; | &amp; &amp;&amp; || \n)로 나누며 각 구간 앞의 구분자를 기록한다.</summary>
    private static List<(string Text, string Sep)> SplitCmdSegments(string s)
    {
        var parts = new List<(string Text, string Sep)>();
        var sb = new System.Text.StringBuilder();
        var sep = "";
        char quote = '\0';
        void Flush()
        {
            var text = sb.ToString().Trim();
            sb.Clear();
            if (text.Length > 0) parts.Add((text, sep));
        }
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if (c == quote) quote = '\0';
                continue;
            }
            if (c == '"') { quote = c; sb.Append(c); continue; }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two is "&&" or "||") { Flush(); sep = two; i++; continue; }
            if (c == '&' && i > 0 && s[i - 1] == '>') { sb.Append(c); continue; }
            if (c is ';' or '|' or '\n' or '&') { Flush(); sep = c.ToString(); continue; }
            sb.Append(c);
        }
        Flush();
        return parts;
    }

    /// <summary>구간 원문의 첫 낱말(공백 전까지)에 큰따옴표가 있다</summary>
    private static bool FirstWordHasQuote(string seg)
    {
        foreach (var c in seg.TrimStart())
        {
            if (c == '"') return true;
            if (c is ' ' or '\t' or '\n' or '\r') break;
        }
        return false;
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
        var orig = a;
        var origCount = a.Count;   // 인자 수는 원래 인자로 센다 — net localgroup "Remote Desktop Users" 는 인자 2개 (net.exe 는 다시 나누지 않음)
        a = a.SelectMany(x => x.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)).ToList();
        string A(int i) => i < a.Count ? a[i].ToLowerInvariant() : "";
        bool HasRx(string pattern) => a.Any(x => Regex.IsMatch(x, pattern, RegexOptions.IgnoreCase));
        // 원격 컴퓨터 지정은 그 서버로 NTLM 인증을 보낸다 (공격자 서버면 해시 유출): /node: (wmic), /server: (query·quser),
        // /computer: (w32tm), /s 서버 (tasklist·systeminfo·schtasks·getmac·driverquery — findstr 의 /s 는 하위 폴더라 제외)
        if (HasRx(@"^[-/](node|server|computer)(:|$)")) return false;
        if (exe.ToLowerInvariant() is "tasklist" or "systeminfo" or "schtasks" or "getmac" or "driverquery" && HasRx(@"^[-/](?:s|u|p)(:|$)")) return false;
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
            case "reg": return false;   // 레지스트리는 하위 키 값에 비밀(Winlogon DefaultPassword · VNC · PuTTY · SNMP community)이 흔해 조회도 자동 승인하지 않는다
            // /v · /xml 은 작업이 실행하는 명령줄(인자에 적은 비밀번호·토큰)을 보여 준다 — sh 의 crontab -l 과 같은 이유로 승인 창으로
            case "schtasks": return A(0) is "/query" or "-query" && !HasRx(@"^[-/](create|delete|change|run|end|v|xml)");
            // wmic 은 허용 목록에서 뺐다 (Win32_Product 열거 등 부작용 있는 클래스를 이름 필터로 가려낼 수 없음 — Get-CimInstance 는 클래스 이름을 검사한다)
            case "route": return A(0) == "print" && a.Skip(1).All(x => Regex.IsMatch(x, @"^(?:[-/][46]|[0-9.*]+)\z", RegexOptions.CultureInvariant));   // 이름은 풀 수 있다
            case "arp": return A(0) is "-a" or "-g" or "/a" && a.Skip(1).All(x => Regex.IsMatch(x, @"^(?:[-/][nvag]|[0-9.]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            case "w32tm": return (A(0).StartsWith("/query") || A(0) == "/tz") && !HasRx(@"^/(config|resync|register|unregister|debug)(:|$)");   // /query /configuration 은 조회 (/stripchart 는 /samples 없이 끝나지 않아 제외)
            case "bcdedit": return BcdeditOk(a);
            case "cmdkey": return a.Count > 0 && a.All(x => x.StartsWith("/list", StringComparison.OrdinalIgnoreCase));
            case "klist": return a.Count == 0 || (a.Count == 1 && A(0) is "tickets" or "sessions");   // tgt 는 세션 키와 티켓 본문을 찍는다 (SYSTEM 이면 그대로 쓸 수 있는 값). get · purge 등은 티켓을 요청·삭제 (get 은 KDC 로 네트워크 요청)
            case "manage-bde": return A(0) is "-status" or "/status" && a.Skip(1).All(x => !x.StartsWith('-') && !x.StartsWith('/'));
            case "net":
                if (a.Any(x => x.StartsWith('/') || x.StartsWith('-') || x.Contains('*') || x.IndexOfAny(new[] { ',', ';', '=' }) >= 0)) return false;
                // net view 는 네트워크 조회(컴퓨터 목록 · 서버 공유 — SMB 접속)라 뺐다
                // net group 은 도메인 컨트롤러 조회라 뺐다. 하위 명령 뒤 인자: user · localgroup 은 이름 하나(조회), statistics · config 는 workstation | server 만,
                // 나머지는 인자 없이(= 목록 조회). 인자 개수는 원래 인자로 센다
                return (A(0) is "start" or "share" or "session" or "accounts" or "use" && origCount == 1)
                       || (A(0) is "statistics" or "config" && (origCount == 1 || origCount == 2 && A(1) is "workstation" or "server" && a.Count == 2))
                       || (A(0) is "localgroup" or "user" && origCount <= 2);
            case "findstr" or "find": return WinFileOperandsOk(exe, orig);
            case "query": return A(0) is "user" or "session" or "process";   // termserver 는 네트워크 조회
            case "sort": return !HasRx(@"^[-/][ot]");   // /o 출력 파일 · /t 임시 파일을 만들 폴더 (긴 형태 /output · /temporary 포함)
            default: return true;   // hostname, whoami, systeminfo, quser, tasklist, getmac ...
        }
    }

    /// <summary>
    /// bcdedit: 인자 없음 · /v · /enum [종류]만. 종류 all · inherit · {dbgsettings} 는 네트워크 커널 디버깅의 연결 키(key)가 든 묶음까지 내므로 받지 않는다
    /// </summary>
    private static bool BcdeditOk(IReadOnlyList<string> a)
    {
        var rest = a.Where(x => !x.Equals("/v", StringComparison.OrdinalIgnoreCase)).ToList();
        if (rest.Count == 0) return true;
        if (!rest[0].Equals("/enum", StringComparison.OrdinalIgnoreCase) || rest.Count > 2) return false;
        return rest.Count == 1 || rest[1].ToLowerInvariant() is "active" or "firmware" or "bootapp" or "bootmgr" or "osloader" or "resume" or "{current}" or "{default}" or "{bootmgr}";
    }

    private static bool WinIsOption(string x) => x.Length > 1 && (x[0] == '/' || x[0] == '-');

    /// <summary>
    /// type · findstr · find · sort 의 파일 인자를 (옵션과 검색어를 빼고) 뽑는다. 두 번째 값은 /c: · /g: 로 검색어를 따로 줬는가.
    /// findstr 의 /g: /f: /d: 값은 파일·폴더 인자다
    /// </summary>
    private static List<string> WinFileOperands(string exe, List<string> a)
    {
        // findstr 은 스위치 글자 묶음(/vf:/ = /v + /f:/)을 읽는 대로 분해한다 — 해석할 수 없으면 파일 인자 없음
        if (exe.Equals("findstr", StringComparison.OrdinalIgnoreCase))
        {
            var fp = ParseFindstr(a, keepPathLikeFirst: false);
            return fp.Ok ? fp.Paths : new List<string>();
        }
        var positional = a.Where(x => !WinIsOption(x)).ToList();
        // 첫 위치 인자는 검색 문자열 (find: 항상)
        if (exe.Equals("find", StringComparison.OrdinalIgnoreCase) && positional.Count > 0) positional.RemoveAt(0);
        return positional;
    }

    /// <summary>입력을 기다리지 않고 읽을 파일 인자가 하나 이상 있다 (findstr · find · sort 를 파이프 없이 쓰면 표준 입력을 기다린다)</summary>
    private static bool WinHasFileOperand(string exe, List<string> a) =>
        exe.Equals("sort", StringComparison.OrdinalIgnoreCase) ? WinReaderPaths("sort", a, out _) is { Count: > 0 } : WinFileOperands(exe, a).Count > 0;

    /// <summary>
    /// type · findstr · find 의 파일 인자가 Windows 경로 정규화로 다른 파일을 가리킬 수 있는 모양이 아니다:
    /// 8.3 짧은 이름(PROGRA~1), 구성 요소 끝의 점·공백(Windows 가 지움), 드라이브 문자 뒤 외의 ':' (NTFS 스트림 file::$DATA · file:스트림),
    /// 장치 이름(con · nul · aux · prn · com1 · lpt1 — type con 은 입력을 기다린다)
    /// </summary>
    private static bool WinFileOperandsOk(string exe, List<string> a)
    {
        if (exe.Equals("findstr", StringComparison.OrdinalIgnoreCase) && !ParseFindstr(a, keepPathLikeFirst: false).Ok) return false;   // 알 수 없는 스위치 · 표준 입력 파일 목록(/f:/)
        foreach (var p in WinFileOperands(exe, a))
        {
            for (var i = 0; i < p.Length; i++)
                if (p[i] == ':' && !(i == 1 && char.IsAsciiLetter(p[0]))) return false;
            foreach (var comp in p.Split('\\', '/'))
            {
                if (comp.Length == 0 || comp is "." or "..") continue;
                if (Regex.IsMatch(comp, "~[0-9]")) return false;
                if (comp.EndsWith('.') || comp.EndsWith(' ') || comp.EndsWith('\t')) return false;
                var stem = comp.Split('.')[0].Trim().ToLowerInvariant();
                if (Regex.IsMatch(stem, @"^(con|prn|aux|nul|conin\$|conout\$|com[0-9]|lpt[0-9])\z")) return false;
            }
        }
        return true;
    }

    private static readonly Regex WinOptRx =new(@"^[-/]([A-Za-z0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// ping: 끝나는 형태만. -t 는 끝나지 않고, -n(≤10) · -l(≤1500) · -w(≤5000) 는 상한이 있다. 허용 옵션 -a -4 -6 -f -n -l -w -i(≤255), 대상은 하나
    /// </summary>
    private static bool PingOk(List<string> a)
    {
        var targets = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var m = WinOptRx.Match(a[i]);
            if (!m.Success) { if (!NetTargetOk(a[i])) return false; targets++; continue; }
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
            if (!m.Success) { if (!NetTargetOk(a[i])) return false; targets++; continue; }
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

    private static readonly Regex NslookupOptRx = new(
        @"^-(?:(?:no)?(?:debug|d2|recurse|rec|search|sea|defname|def|vc)|(?:type|ty|querytype|query|q|class|cl|timeout|ti|retry|ret)=[A-Za-z0-9]{1,10})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// nslookup: 인자 없이 실행하면 대화형(끝나지 않음)이고 두 번째 위치 인자는 질의할 서버 지정이다 → 위치 인자는 정확히 하나.
    /// 옵션은 아래 이름 · 값(영숫자)만 (-type=mx · -q=a · -timeout=5). -domain= · -srchlist= 는 조회할 이름에 글자를 덧붙여 뺐다. 대상은 NetTargetOk (Egress.cs)
    /// </summary>
    private static bool NslookupOk(List<string> a)
    {
        var positional = 0;
        foreach (var x in a)
        {
            if (x[0] == '-')
            {
                if (!NslookupOptRx.IsMatch(x)) return false;
                continue;
            }
            if (x[0] == '/' || !NetTargetOk(x)) return false;
            positional++;
        }
        return positional == 1;
    }
}
