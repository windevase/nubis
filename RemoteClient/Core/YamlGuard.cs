using System;
using System.Collections.Generic;

namespace Nubis;

/// <summary>
/// 외부에서 받은 YAML(kubeconfig · Ansible 인벤토리)을 YamlStream.Load 에 넘기기 전에 거르는 검사.
/// YamlDotNet 은 중첩이 아주 깊은 입력(`[` 5만 개 등, 1MB 안쪽)에서 StackOverflow 로 프로세스를 죽였다 (16.3.0 실측).
/// StackOverflow 는 잡을 수 없어서 파싱 전에 텍스트를 한 번 훑어 중첩 깊이를 근사로 세고 넘으면 거부한다.
/// 근사라서 정상 파일을 막지 않게 넉넉하게(<see cref="MaxDepth"/>) 두고, 따옴표 문자열·주석·블록 스칼라(| >) 안은 세지 않는다.
/// 별칭을 겹쳐 쓴 컬렉션(`&l2 [*l1, *l1, ...]` 를 단계마다 반복)을 매핑 키로 쓰면 깊이가 얕아도 YamlStream.Load 가 키 해시를
/// 전부 펼쳐 단계마다 ~10배 느려진다(486자 30초). 키는 컬렉션일 수 없게 — 복합 키 `? `, 컬렉션·별칭 키(`[..]: v`, `*a : v`)를 거부하고
/// 별칭 사용 수에도 상한(<see cref="MaxAliases"/>)을 둔다. kubeconfig · Ansible 인벤토리에는 필요 없는 문법이다.
/// </summary>
public static class YamlGuard
{
    /// <summary>흐름 컬렉션([ {) 중첩과 블록 들여쓰기 단계 각각의 상한. 정상 파일은 10단계 안팎</summary>
    public const int MaxDepth = 64;

    /// <summary>문서 전체 별칭(*이름) 사용 수 상한. 정상 인벤토리는 수십 개 안팎(병합 키 `<<: *x`)</summary>
    public const int MaxAliases = 1000;

    /// <summary>중첩이 너무 깊으면 FormatException (화면에 보이는 문구)</summary>
    public static void Check(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var levels = new List<int>();   // 블록 들여쓰기 열 스택 (증가 순)
        int flow = 0;                   // 흐름 컬렉션 깊이 (줄을 넘어 이어진다)
        char quote = '\0';              // 열린 따옴표 (여러 줄 문자열이면 줄을 넘어 이어진다)
        int blockScalarIndent = -1;     // >= 0 이면 블록 스칼라 안: 이 들여쓰기보다 깊은 줄은 내용
        int aliases = 0;                // 별칭 사용 수 (문서 경계와 무관하게 전체 합계)

        int pos = 0, n = text.Length;
        while (pos < n)
        {
            int ls = pos;
            int le = text.IndexOf('\n', pos);
            if (le < 0) le = n;
            pos = le + 1;
            int end = le;
            if (end > ls && text[end - 1] == '\r') end--;

            int indent = 0;
            while (ls + indent < end && text[ls + indent] == ' ') indent++;
            int cs = ls + indent;                       // 내용 시작
            if (cs >= end) continue;                    // 빈 줄

            if (blockScalarIndent >= 0)
            {
                if (indent > blockScalarIndent) continue;
                blockScalarIndent = -1;
            }

            if (quote == '\0' && flow == 0)
            {
                if (text[cs] == '#') continue;
                if (indent == 0 && end - cs >= 3 && (string.CompareOrdinal(text, cs, "---", 0, 3) == 0 || string.CompareOrdinal(text, cs, "...", 0, 3) == 0)
                    && (end - cs == 3 || text[cs + 3] is ' ' or '\t'))
                {
                    levels.Clear();                     // 문서 경계
                    cs += 3;
                    if (cs >= end) continue;
                }
                ApplyBlockLevels(levels, text, ls, cs, end);
            }

            ScanLine(text, cs, end, indent, ref flow, ref quote, ref blockScalarIndent, ref aliases);
        }
    }

    // "- - - a" 처럼 한 줄에 겹쳐 쓴 시퀀스 항목도 각각 한 단계로 센다
    private static void ApplyBlockLevels(List<int> levels, string text, int ls, int cs, int end)
    {
        int p = cs;
        while (true)
        {
            Apply(levels, p - ls);
            if (text[p] == '-' && (p + 1 >= end || text[p + 1] is ' ' or '\t'))
            {
                p++;
                while (p < end && text[p] is ' ' or '\t') p++;
                if (p >= end || text[p] == '#') return;
                continue;
            }
            return;
        }
    }

    private static void Apply(List<int> levels, int col)
    {
        while (levels.Count > 0 && levels[^1] > col) levels.RemoveAt(levels.Count - 1);
        if (levels.Count == 0 || levels[^1] < col)
        {
            levels.Add(col);
            if (levels.Count > MaxDepth) throw TooDeep();
        }
    }

    private static void ScanLine(string text, int cs, int end, int indent, ref int flow, ref char quote, ref int blockScalarIndent, ref int aliases)
    {
        bool atStart = quote == '\0';       // 스칼라·컬렉션이 시작할 수 있는 자리
        for (int p = cs; p < end; p++)
        {
            char c = text[p];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\') { p++; continue; }
                if (c == quote)
                {
                    if (quote == '\'' && p + 1 < end && text[p + 1] == '\'') { p++; continue; }
                    quote = '\0';
                    atStart = false;
                }
                continue;
            }
            if (c is ' ' or '\t') continue;
            if (c == '#' && (p == cs || text[p - 1] is ' ' or '\t')) return;   // 주석

            if (atStart)
            {
                if (c is '"' or '\'') { quote = c; atStart = false; continue; }
                if (c is '[' or '{')
                {
                    if (++flow > MaxDepth) throw TooDeep();
                    continue;                                  // 안쪽도 시작 자리
                }
                if (c == '?' && (p + 1 >= end || text[p + 1] is ' ' or '\t')) throw ComplexKey();   // 복합 키 지시자
                if (c == '*')                                  // 별칭: 수 상한 + 키 자리 거부
                {
                    if (++aliases > MaxAliases) throw ComplexKey();
                    int q = p + 1;
                    while (q < end && text[q] is not (' ' or '\t' or ',' or ':' or '[' or ']' or '{' or '}')) q++;
                    if (IsKeyColon(text, q, end)) throw ComplexKey();
                    p = q - 1;
                    atStart = false;
                    continue;
                }
                if (c is '&' or '!')                           // 앵커·태그 뒤에 컬렉션이 올 수 있다
                {
                    while (p + 1 < end && text[p + 1] is not (' ' or '\t')) p++;
                    continue;
                }
                if (flow == 0 && (c is '|' or '>') && IsBlockScalarHeader(text, p + 1, end))
                {
                    blockScalarIndent = indent;
                    return;
                }
            }

            switch (c)
            {
                case ']' or '}':
                    if (flow > 0)
                    {
                        flow--;
                        if (IsKeyColon(text, p + 1, end)) throw ComplexKey();   // [..]: v · {..}: v — 컬렉션이 키
                    }
                    atStart = false;
                    break;
                case ',' when flow > 0:
                    atStart = true;
                    break;
                case ':' when flow > 0 || p + 1 >= end || text[p + 1] is ' ' or '\t':
                    atStart = true;
                    break;
                case '-' or '?' when p + 1 >= end || text[p + 1] is ' ' or '\t':
                    break;                                     // 목록·키 표시: 시작 자리 상태 유지
                default:
                    atStart = false;
                    break;
            }
        }
    }

    // p 부터 공백을 건너뛴 자리가 키 뒤의 `: `(또는 줄 끝 `:`) 인지
    private static bool IsKeyColon(string text, int p, int end)
    {
        while (p < end && text[p] is ' ' or '\t') p++;
        return p < end && text[p] == ':' && (p + 1 >= end || text[p + 1] is ' ' or '\t');
    }

    // `|` `>` 다음이 [0-9+-]* 와 공백·주석뿐이면 블록 스칼라 머리
    private static bool IsBlockScalarHeader(string text, int p, int end)
    {
        while (p < end && (char.IsAsciiDigit(text[p]) || text[p] is '+' or '-')) p++;
        while (p < end && text[p] is ' ' or '\t') p++;
        return p >= end || text[p] == '#';
    }

    private static FormatException ComplexKey() => new(L.T("YAML 의 복합 키·별칭 키 또는 과도한 별칭은 지원하지 않습니다"));

    private static FormatException TooDeep() => new(L.T("YAML 중첩이 너무 깊습니다"));
}
