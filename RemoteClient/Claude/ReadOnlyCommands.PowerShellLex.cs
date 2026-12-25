// PowerShell 낱말 분석기 — 따옴표 문자열·블록·문장 분해
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    private static readonly Regex PsOptEqValueRx = new(@"^-[A-Za-z][A-Za-z0-9]*=[A-Za-z0-9]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool PsIsSep(char c) => char.IsWhiteSpace(c) || c is '|' or ';';

    /// <summary>
    /// 따옴표 문자열 하나를 읽는다 (s[i] 가 따옴표). 큰따옴표 안의 $ · 백틱은 실행·확장되므로 거부하고, 작은따옴표 안은 글자 그대로.
    /// 앞뒤에 다른 글자가 붙은 형태('a'b · a'b' · 'a''b' 의 이스케이프 따옴표 · '\'"\h\s")는 한 문자열로 이어 붙을 수 있어 거부한다
    /// </summary>
    private static bool PsReadString(string s, ref int i, bool afterParam, out PsTok tok, out string reason)
    {
        reason = "";
        tok = new PsTok { Kind = PsKind.Str };
        var q = s[i];
        if (i > 0)
        {
            var p = s[i - 1];
            if (!(char.IsWhiteSpace(p) || p is ',' or '|' or ';' or '{' || (p == ':' && afterParam)))
            { reason = "따옴표 문자열이 앞 글자에 붙어 있음"; return false; }
        }
        var end = s.IndexOf(q, i + 1);
        if (end < 0) { reason = "따옴표 짝이 맞지 않음"; return false; }
        var text = s.Substring(i + 1, end - i - 1);
        if (q == '"' && text.IndexOfAny(new[] { '$', '`', '@' }) >= 0) { reason = "큰따옴표 안 변수·이스케이프·@"; return false; }
        if (end + 1 < s.Length)
        {
            var a = s[end + 1];
            if (!(char.IsWhiteSpace(a) || a is ',' or '|' or ';' or '}')) { reason = "따옴표 문자열 뒤에 글자가 붙어 있음"; return false; }
        }
        tok.Text = text;
        i = end + 1;
        return true;
    }

    /// <summary>Where-Object · ForEach-Object 의 { } 블록 하나를 읽는다 (s[i] 가 '{'). 블록 안은 PsBlockWordOk 를 통과하는 낱말·문자열·쉼표만</summary>
    private static bool PsReadBlock(string s, ref int i, out PsTok tok, out string reason)
    {
        reason = "";
        tok = new PsTok { Kind = PsKind.Block };
        // 앞은 공백이어야 한다. 예외: 별칭 % · ? 에 바로 붙은 블록(gps|%{ $_.Name } · ?{ $_.Id -gt 4 }) — % · ? 는 낱말로 따로 읽히고 앞이 구간 경계일 때만
        var glued = i >= 2 && s[i - 1] is '%' or '?' && PsIsSep(s[i - 2]);
        if (i == 0 || !(char.IsWhiteSpace(s[i - 1]) || glued)) { reason = "스크립트 블록이 앞 글자에 붙어 있음"; return false; }
        var j = i + 1;
        while (true)
        {
            if (j >= s.Length) { reason = "중괄호 짝이 맞지 않음"; return false; }
            var ch = s[j];
            if (char.IsWhiteSpace(ch)) { j++; continue; }
            if (ch == '}') break;
            if (ch == ',') { tok.Inner.Add(new PsTok { Kind = PsKind.Comma, Text = "," }); j++; continue; }
            if (ch is '\'' or '"')
            {
                if (!PsReadString(s, ref j, false, out var str, out reason)) return false;
                tok.Inner.Add(str);
                continue;
            }
            var k = j;
            while (k < s.Length && !char.IsWhiteSpace(s[k]) && s[k] is not (',' or '}'))
            {
                if ("{()[]|;&<>@`'\"".IndexOf(s[k]) >= 0) { reason = $"스크립트 블록 안의 허용되지 않는 글자 {s[k]}"; return false; }
                k++;
            }
            var word = s[j..k];
            if (!(PsBlockPropRx.IsMatch(word) || PsBlockLiteralRx.IsMatch(word) || PsBlockOps.Contains(word)))
            { reason = $"스크립트 블록 안의 허용되지 않는 식: {word}"; return false; }
            tok.Inner.Add(new PsTok { Kind = PsKind.Word, Text = word });
            j = k;
        }
        if (tok.Inner.Count == 0) { reason = "빈 스크립트 블록"; return false; }
        if (j + 1 < s.Length && !PsIsSep(s[j + 1])) { reason = "스크립트 블록 뒤에 글자가 붙어 있음"; return false; }
        i = j + 1;
        return true;
    }

    /// <summary>명령 전체를 문장(;·줄바꿈) → 구간(|) → 낱말로 나눈다. 제한 문법 밖의 글자·구조를 만나면 거부</summary>
    private static bool PsLex(string s, out List<List<List<PsTok>>> statements, out string reason)
    {
        var stmts = new List<List<List<PsTok>>>();
        statements = stmts;
        reason = "";
        var pipeline = new List<List<PsTok>>();
        var stage = new List<PsTok>();
        var n = s.Length;
        var i = 0;

        string? EndStatement()
        {
            if (stage.Count == 0) return pipeline.Count == 0 ? null : "파이프 뒤에 구간이 없음";   // 빈 문장(;; · 끝의 ;)은 건너뜀
            pipeline.Add(stage);
            stage = new();
            stmts.Add(pipeline);
            pipeline = new();
            return null;
        }

        while (i < n)
        {
            var c = s[i];
            if (c is ' ' or '\t') { i++; continue; }
            if (c is '\r' or '\n' or ';')
            {
                var why = EndStatement();
                if (why != null) { reason = why; return false; }
                i++;
                continue;
            }
            if (c == '|')
            {
                if (i + 1 < n && s[i + 1] == '|') { reason = "|| 연산자"; return false; }
                if (stage.Count == 0) { reason = "빈 파이프라인 구간"; return false; }
                pipeline.Add(stage);
                stage = new();
                i++;
                continue;
            }
            if (c == ',') { stage.Add(new PsTok { Kind = PsKind.Comma, Text = "," }); i++; continue; }
            if (c is '\'' or '"')
            {
                // findstr /C:"찾을 문자열" · /C:'..' — 따옴표 문자열이 /C: 에 붙은 하나의 인자 (공백이 있어도 한 인자). 안쪽에 $ · 백틱 없음
                if (stage.Count > 1 && stage[0].Kind == PsKind.Word && stage[^1].Kind == PsKind.Word && i > 0 && s[i - 1] == ':' &&
                    (stage[0].Text.Equals("findstr", StringComparison.OrdinalIgnoreCase) || stage[0].Text.Equals("findstr.exe", StringComparison.OrdinalIgnoreCase)) &&
                    stage[^1].Text.Length == 3 && stage[^1].Text[0] == '/' && (stage[^1].Text[1] is 'C' or 'c') && stage[^1].Text[2] == ':')
                {
                    if (!PsReadString(s, ref i, true, out var cstr, out reason)) return false;
                    if (cstr.Text.Length == 0 || cstr.Text.IndexOfAny(new[] { '$', '`' }) >= 0) { reason = "findstr /C: 문자열 안 $ · 백틱"; return false; }
                    stage[^1].Text += cstr.Text;
                    continue;
                }
                var afterParam = stage.Count > 0 && stage[^1].Kind == PsKind.Word && stage[^1].Text.StartsWith('-');
                if (!PsReadString(s, ref i, afterParam, out var str, out reason)) return false;
                stage.Add(str);
                continue;
            }
            if (c == '{')
            {
                if (!PsReadBlock(s, ref i, out var block, out reason)) return false;
                stage.Add(block);
                continue;
            }
            if (c == '>')
            {
                // 바로 앞에 붙은 한 글자(1~6 · *)는 스트림 번호 (2>$null · *>&1)
                if (stage.Count > 0 && stage[^1].Kind == PsKind.Word && stage[^1].Text.Length == 1 && "123456*".IndexOf(stage[^1].Text[0]) >= 0
                    && i >= 1 && s[i - 1] == stage[^1].Text[0] && (i < 2 || PsIsSep(s[i - 2])))
                    stage.RemoveAt(stage.Count - 1);
                var j = i + 1;
                if (j < n && s[j] == '>') { reason = "파일에 덧붙여 출력(>>)"; return false; }
                if (j + 1 < n && s[j] == '&' && s[j + 1] == '1') j += 2;
                else
                {
                    while (j < n && s[j] is ' ' or '\t') j++;
                    if (j + 5 > n || string.Compare(s, j, "$null", 0, 5, StringComparison.OrdinalIgnoreCase) != 0)
                    { reason = "파일로 출력(>)"; return false; }
                    j += 5;
                }
                if (j < n && !PsIsSep(s[j])) { reason = "리디렉션 뒤에 글자가 붙어 있음"; return false; }
                stage.Add(new PsTok { Kind = PsKind.Redir, Text = ">" });
                i = j;
                continue;
            }
            if ("$@`()[]&<}".IndexOf(c) >= 0) { reason = $"허용되지 않는 글자 {c} (변수·식·호출 연산자·하위 식·이스케이프)"; return false; }

            var k = i;
            while (k < n && !char.IsWhiteSpace(s[k]) && "|;,'\"{}()[]@$`><&".IndexOf(s[k]) < 0) k++;
            var word = s[i..k];
            // 예외: nslookup 의 -옵션=값 (-type=mx · -q=a — 값은 영숫자). 다른 명령의 = 는 PsCheckStage 가 거부하고 cmdlet 은 매개변수 문법에서 거부된다
            if (word.IndexOfAny(new[] { '=', '+', '!', '#' }) >= 0 && !PsOptEqValueRx.IsMatch(word)) { reason = $"대입·연산·주석 글자가 든 낱말: {word}"; return false; }
            if (word.Contains("::")) { reason = ".NET 정적 멤버 접근(::)"; return false; }
            // 콜론으로 끝나는 매개변수(-Unique: · -SimpleMatch: · -Delimiter:)는 바로 뒤에 따옴표 값('…' · "…")이 붙은 경우만 허용
            if (word.Length >= 3 && word[0] == '-' && char.IsAsciiLetter(word[1]) && word.EndsWith(':')
                && (k >= n || s[k] is not ('\'' or '"')))
            { reason = $"콜론으로 끝나는 매개변수 뒤에 값이 바로 붙어 있지 않음: {word}"; return false; }
            stage.Add(new PsTok { Kind = PsKind.Word, Text = word });
            i = k;
        }
        var last = EndStatement();
        if (last != null) { reason = last; return false; }
        if (stmts.Count == 0) { reason = "명령 없음"; return false; }
        return true;
    }
}
