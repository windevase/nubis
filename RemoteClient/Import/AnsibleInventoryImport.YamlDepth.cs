using System;
using System.Collections.Generic;

namespace Nubis;

/// <summary>
/// Ansible YAML 중첩 깊이 검사 (AnsibleInventoryImport 의 일부).
/// YamlDotNet 의 YamlStream.Load 는 재귀로 읽어 `[` 수천 단 중첩에서 프로세스가 StackOverflow 로 죽는다 (잡을 수 없음).
/// 읽기 전에 흐름 컬렉션([ {) 중첩과 블록 들여쓰기 단계를 근사로 세어 MaxYamlDepth 를 넘으면 FormatException 을 던진다.
/// TODO: YamlGuard.Check 로 교체 예정 (같은 동작 — Core\YamlGuard.cs, 다른 작업에서 추가됨)
/// </summary>
public static partial class AnsibleInventoryImport
{
    /// <summary>YAML 중첩 깊이 한도 (YamlGuard.MaxDepth 와 같은 값)</summary>
    private const int MaxYamlDepth = 64;

    private static void CheckYamlDepth(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        int flow = 0;
        var indents = new List<int>();   // 블록 들여쓰기 단계 (증가하는 스택)
        char quote = '\0';               // 여러 줄에 걸친 따옴표 문자열 안
        int pos = 0;
        while (pos <= text.Length)
        {
            int end = text.IndexOf('\n', pos);
            if (end < 0) end = text.Length;
            var line = text.AsSpan(pos, end - pos);
            pos = end + 1;

            int i = 0;
            // 블록 단계는 흐름 · 따옴표 밖에서 줄 첫머리의 들여쓰기로만 센다
            if (flow == 0 && quote == '\0')
            {
                while (i < line.Length && line[i] is ' ' or '\t') i++;
                if (i >= line.Length || line[i] is '#' or '\r') continue;
                // "- - - a" 처럼 한 줄에 시퀀스 항목을 겹친 것도 단계로 센다
                int dashes = 0, j = i;
                while (j + 1 < line.Length && line[j] == '-' && line[j + 1] is ' ' or '\t')
                {
                    dashes++;
                    j++;
                    while (j < line.Length && line[j] is ' ' or '\t') j++;
                }
                while (indents.Count > 0 && indents[^1] >= i) indents.RemoveAt(indents.Count - 1);
                indents.Add(i);
                if (indents.Count + dashes > MaxYamlDepth) throw TooDeep();
                i = j;
            }

            for (; i < line.Length; i++)
            {
                char c = line[i];
                if (quote != '\0')
                {
                    if (quote == '"' && c == '\\') i++;
                    else if (c == quote) quote = '\0';
                    continue;
                }
                if (c is '"' or '\'')
                {
                    // 따옴표 문자열은 값 · 흐름 안에서만 시작한다 (단어 중간의 ' 는 무시)
                    if (i == 0 || line[i - 1] is ' ' or '\t' or '[' or '{' or ',' or ':' or '-') quote = c;
                }
                else if (c == '#' && (i == 0 || line[i - 1] is ' ' or '\t')) break;
                else if (c is '[' or '{')
                {
                    if (++flow + indents.Count > MaxYamlDepth) throw TooDeep();
                }
                else if (c is ']' or '}' && flow > 0) flow--;
            }
        }
    }

    private static FormatException TooDeep() =>
        new(L.F("YAML 중첩이 {0}단계를 넘습니다.", MaxYamlDepth));
}
