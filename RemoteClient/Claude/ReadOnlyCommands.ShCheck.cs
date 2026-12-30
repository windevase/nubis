// sh(리눅스) 명령 판정 진입 — CheckSh (파싱·토큰 검사 후 ShArgsOk 호출)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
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
        // 입력 리디렉션: cat < /dev/tcp/호스트/포트 · head -c 64 </dev/tcp/… 는 bash 가 소켓을 열어 아무 서버에나 접속한다 (파일 읽기도 파일 인자로 충분하다)
        if (bare.Contains('<')) { reason = "입력 리디렉션(<)"; return false; }
        if (DevNetRx.IsMatch(command)) { reason = "/dev/tcp · /dev/udp (bash 소켓)"; return false; }
        // 따옴표 밖 괄호: 서브셸 ( cmd ), zsh glob 한정자 *(e:'cmd':) 는 코드를 실행하고, PowerShell·cmd 원격 셸에서는 하위 식이 된다
        if (bare.IndexOfAny(new[] { '(', ')' }) >= 0) { reason = "따옴표 밖 괄호 (서브셸·glob 한정자)"; return false; }
        // 옵션 자리의 와일드카드는 현재 폴더 파일명(-delete 등)으로 펼쳐질 수 있다
        if (Regex.IsMatch(bare, @"(^|\s)-[^\s=]*[*?\[]")) { reason = "옵션 자리의 와일드카드"; return false; }
        // 따옴표 밖 '#' 주석: 뒤의 명령·옵션·리디렉션이 셸에서는 무시되지만 판정기는 계속 본다 (예: ls # > /etc/x)
        if (Regex.IsMatch(bare, @"(?:^|[\s;|&])#")) { reason = "주석(#)"; return false; }
        // 버리는 리디렉션만 허용 (양쪽 경계가 독립 토큰일 때만), 나머지 '>' 는 파일 쓰기
        var noDevNull = Regex.Replace(bare, @"(?<=^|[ \t;|]|&&)(?:(?:[0-9]|&)?>>?[ \t]*/dev/null|2>&1|1>&2)(?=$|[ \t;|]|&&)", " ");
        if (noDevNull.Contains('>')) { reason = "파일로 출력(>)"; return false; }
        if (noDevNull.Replace("&&", "  ").Contains('&')) { reason = "백그라운드 실행(&)"; return false; }

        var afterCd = false;   // 앞 구간에 cd 가 있었다 (이후 상대 경로는 어느 폴더 기준인지 알 수 없다)
        // 현재 폴더는 "래퍼 없는 cd 절대경로" 가 처음이거나 && 바로 뒤에 있고, 그 뒤 구간들이 && 로만 이어질 때만 안다.
        // | · ; · || 뒤나 sudo/timeout/nice 뒤의 cd(서브셸·실행 파일이라 셸의 폴더가 안 바뀜), cd 가 실패해도 이어지는 ; 뒤 명령은 모름(null)
        string? chainCwd = null;
        _shCwd = null;
        _shInDev = false;
        try
        {
            foreach (var (seg, sep) in SplitShSegments(command))
            {
                var t = TokensWithQuote(seg, BothQuotes);
                // 빈 인자('' "")는 읽기 전용으로 보지 않는다 — 하위 명령 자리의 빈 인자를 "인자 없음" 과 구분하지 못하는 판정이 있다 (ip '' add …)
                if (t.Any(x => x.Text.Length == 0)) { reason = "빈 인자"; return false; }
                var wrapped = false;
                // sudo / timeout / nice 앞부분 건너뛰기
                while (t.Count > 0)
                {
                    if (t[0].Text == "sudo") { wrapped = true; t.RemoveAt(0); while (t.Count > 0 && t[0].Text is "-n" or "-E" or "-H") t.RemoveAt(0); continue; }
                    if (t[0].Text == "timeout" && t.Count > 1 && Regex.IsMatch(t[1].Text, @"^\d+(?:\.\d+)?[smhd]?$", RegexOptions.CultureInvariant))
                    {
                        wrapped = true;
                        t.RemoveRange(0, 2);
                        continue;
                    }
                    if (t[0].Text == "nice") { wrapped = true; t.RemoveAt(0); continue; }
                    break;
                }
                if (t.Count == 0) { reason = "명령 없음"; return false; }
                if (t[0].Text.Contains('=')) { reason = "환경변수 지정"; return false; }
                var cmd = t[0].Text;
                if (cmd.Contains('/'))
                {
                    var dir = SafeBinDirs.FirstOrDefault(d => cmd.StartsWith(d, StringComparison.Ordinal));
                    if (dir == null || cmd.Contains("..") || cmd[dir.Length..].Contains('/')) { reason = $"시스템 폴더 밖의 실행 파일: {cmd}"; return false; }
                    cmd = cmd[dir.Length..];
                    wrapped = true;   // /usr/bin/cd 는 별도 프로세스라 셸의 폴더를 바꾸지 못한다
                }
                if (!ShRedirectTokensOk(seg)) { reason = "파일로 출력(>)"; return false; }
                var args = StripRedirectWords(t.Skip(1).ToList());
                // FreeBSD --libxo 는 encoder= 로 임의 공유 라이브러리(dlopen)를 불러올 수 있다
                if (args.Any(x => x.StartsWith("--libxo", StringComparison.Ordinal))) { reason = $"허용되지 않는 옵션(--libxo): {seg}"; return false; }
                // 끝나지 않는 입력 (/dev/zero · /dev/urandom · /dev/random · 커널 로그 스트림 …) 은 어떤 명령이 읽어도 멈추지 않는다
                if (args.Any(x => EndlessSourceRx.IsMatch(x))) { reason = $"끝나지 않는 입력 장치: {seg}"; return false; }
                if (!ShSimple.Contains(cmd) && !ShSubcommands.Contains(cmd)) { reason = $"허용 목록에 없는 명령: {cmd}"; return false; }
                // 따옴표 밖 와일드카드는 현재 폴더 파일명으로 펼쳐진다 → 파일명(-delete, -ofile 등)이 옵션·하위 명령·추가 인자가 될 수 있어
                // ShArgsOk 의 검사(펼치기 전 토큰 기준)가 무의미해진다. 쓰기 옵션이 없는 명령(ShGlobOk)만 허용
                if (!ShGlobOk.Contains(cmd) && StripQuoted(seg).IndexOfAny(new[] { '*', '?', '[' }) >= 0)
                { reason = $"따옴표 밖 와일드카드 (펼쳐진 파일명이 옵션이 될 수 있음): {seg}"; return false; }
                if (!ShArgsOk(cmd, args)) { reason = $"쓰기 가능한 옵션/하위 명령: {seg}"; return false; }
                if (cmd is "zgrep" or "zegrep" or "zfgrep" && !ShZgrepArgsOk(args)) { reason = $"zgrep 에서 공백으로 분리된 미지원 옵션: {seg}"; return false; }
                // 표준 입력 전용 필터(wc · numfmt · cksum)의 모르는/모호한 옵션은 파이프 뒤에서도 거부 (fail-closed)
                if (ShStdinOnlySpecs.TryGetValue(cmd, out var stdinSpec) && ShReadOperands(stdinSpec, args, out _).Contains(AmbiguousOptionMarker))
                { reason = $"허용되지 않는 옵션: {seg}"; return false; }
                // 파이프의 첫 구간에서 파일 인자 없는 필터 명령(cat · grep x · wc -l …)은 표준 입력을 기다리며 끝나지 않는다
                if (sep != "|" && ShWaitsStdin(cmd, args)) { reason = $"표준 입력을 기다림 (파일 인자 없음): {seg}"; return false; }
                if (sep != "&&") chainCwd = null;
                _shCwd = chainCwd;
                // 비밀값(키 · 자격 증명 · 환경 변수 · 셸 기록 등)을 읽는 조회는 서버를 바꾸지 않아도 자동 승인하지 않는다 (승인 창으로)
                if (!ShSecretOk(cmd, args, ref afterCd, out var secretWhy)) { reason = $"비밀값을 읽을 수 있는 조회: {secretWhy}"; return false; }
                if (cmd == "cd") chainCwd = !wrapped && sep is "" or "&&" ? _shCwd : null;
            }
        }
        finally { _shCwd = null; _shInDev = false; }
        return true;
    }

    /// <summary>
    /// GNU zgrep 래퍼는 정확한 철자의 --binary-files · --file · --label · --max-count · --regexp 만 공백 분리 값 옵션으로 소비한다.
    /// 약어(--lab · --reg)나 그 외 grep 긴 값/경로/패턴/모호 옵션(--group-separator · --after-context · --exclude-from 등)을
    /// '=' 없이 쓰면 zgrep 과 grep 의 인자 해석이 어긋나므로 거부한다.
    /// </summary>
    private static readonly HashSet<string> ZgrepShiftLong = new(StringComparer.Ordinal)
    {
        "binary-files", "file", "label", "max-count", "regexp",
    };

    private static bool ShZgrepArgsOk(List<string> a)
    {
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x == "--") break;
            if (x.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = x.IndexOf('=');
                if (eq >= 0) continue;
                var name = x[2..];
                if (name.Length == 0) continue;
                if (ZgrepShiftLong.Contains(name))
                {
                    if (i + 1 >= a.Count) return false;
                    i++;
                    continue;
                }
                if (ResolveLong(GrepSpec, name, out _) is LongKind.Value or LongKind.Pattern or LongKind.PathPattern or LongKind.Path or LongKind.Ambiguous ||
                    name.StartsWith("binary-", StringComparison.Ordinal) ||
                    name.StartsWith("la", StringComparison.Ordinal) ||
                    name.StartsWith("ma", StringComparison.Ordinal) ||
                    name.StartsWith("reg", StringComparison.Ordinal))
                    return false;
                continue;
            }
            if (x.Length >= 2 && x[0] == '-')
            {
                for (var k = 1; k < x.Length; k++)
                {
                    if ("ABCDXdefm".IndexOf(x[k]) < 0) continue;
                    if (k + 1 == x.Length)
                    {
                        if (i + 1 >= a.Count) return false;
                        i++;
                    }
                    else if (x[k] == 'm' && !x[(k + 1)..].All(char.IsAsciiDigit))
                    {
                        return false;
                    }
                    break;
                }
            }
        }
        return true;
    }

}
