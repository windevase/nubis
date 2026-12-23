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
