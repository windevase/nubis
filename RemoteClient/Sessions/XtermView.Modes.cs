using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>터미널 모드 초기화 (끊김·새 셸) · 화면 준비 전 출력의 대체 화면·숨은 글자 판정</summary>
public sealed partial class XtermView
{
    /// <summary>
    /// 앞 프로그램이 켜 둔 터미널 모드를 모두 끄는 시퀀스. vim·htop·tmux 를 쓰다 끊기면 그 프로그램이 되돌리지 못한 모드
    /// (대체 화면 · 마우스 추적 · 브래킷 붙여넣기 · 커서 키 · 숨긴 커서 · 스크롤 영역 등)를 새 셸이 물려받아, 마우스만 움직여도 글자가 입력되고
    /// 여러 줄 붙여넣기 확인이 생략됐다. 화면 글자·스크롤백은 지우지 않는다.
    /// (C# 의 \x 는 뒤 글자가 16진수면 더 먹으므로 "ESC 7" 은 \u001b 로 적는다)
    ///  - CAN: 중간에 잘린 이스케이프 시퀀스를 끝낸다
    ///  - ESC 7 + ?1049l: 대체 화면이면 들어가기 전 커서로 돌아오고, 이미 일반 화면이면 방금 저장한 제자리라 커서가 움직이지 않는다
    ///  - 스크롤 영역은 CSI r 대신 DECSTR(CSI ! p)로 — CSI r 은 커서를 화면 맨 위로 옮긴다
    /// </summary>
    internal const string ModeReset =
        "\x18\u001b7\x1b[?1049l" +
        "\x1b[?9l\x1b[?1000l\x1b[?1002l\x1b[?1003l\x1b[?1006l\x1b[?1016l" +   // 마우스 추적·좌표 형식
        "\x1b[?1004l\x1b[?2004l\x1b[?1l\x1b>\x1b[4l\x1b[20l\x1b[?25h" +       // 포커스 알림·브래킷 붙여넣기·커서 키·키패드·삽입·LNM·커서 표시
        "\x1b[!p\x1b(B\x0f\x1b[0 q\x1b[0m";                                     // 나머지 모드·스크롤 영역 · 글자 집합 · 커서 모양 · 색

    /// <summary>터미널 모드를 처음 상태로 (끊겼을 때와 새 셸을 시작하기 전, 어느 스레드에서 불러도 됨). 출력과 같은 줄에서 순서대로 처리된다</summary>
    public void ResetModes() => Write(ModeReset);

    /// <summary>
    /// 화면 준비 전 대기 버퍼(pending + outBuf)에서 마지막 대체 화면(alternate screen) 전환 시퀀스가
    /// 활성화(h)로 끝나는지 확인한다 (?1049h/l, ?1047h/l, ?47h/l). 버퍼를 앞에서부터 조각째로 한 번만 훑는다 —
    /// StringBuilder 인덱서로 끝에서부터 거슬러 읽으면 조각 목록을 글자마다 다시 찾아 수 MB 에서 UI 가 멈칫했다
    /// </summary>
    internal static bool IsPendingAlternateScreen(StringBuilder pending, StringBuilder outBuf)
    {
        var alt = false;
        var state = 0;      // 0 밖 · 1 ESC · 2 ESC[ · 3 ESC[? (번호 읽는 중)
        var num = 0;
        var isAlt = false;  // 지금 시퀀스의 번호 중 대체 화면이 있는가
        foreach (var sb in new[] { pending, outBuf })
            foreach (var chunk in sb.GetChunks())
            {
                var span = chunk.Span;
                for (var i = 0; i < span.Length; i++)
                {
                    if (state == 0)
                    {
                        var esc = span[i..].IndexOf('\x1b');
                        if (esc < 0) break;
                        i += esc;
                        state = 1;
                        continue;
                    }
                    var c = span[i];
                    if (c == '\x1b') { state = 1; continue; }
                    if (state == 1) { state = c == '[' ? 2 : 0; continue; }
                    if (state == 2) { state = c == '?' ? 3 : 0; num = 0; isAlt = false; continue; }
                    if (c is >= '0' and <= '9') { num = Math.Min(num * 10 + (c - '0'), 100_000); continue; }
                    isAlt |= num is 47 or 1047 or 1049;
                    num = 0;
                    if (c == ';') continue;
                    if (isAlt && (c is 'h' or 'l')) alt = c == 'h';
                    state = 0;
                }
            }
        return alt;
    }

    private static readonly Regex SgrRegex = new(@"\x1b\[([0-9;:]*)m", RegexOptions.Compiled);

    /// <summary>
    /// 숨김 속성(SGR 8)으로 쓴 글자를 빼고 자리에 표시를 남긴다 (화면 준비 전 출력을 Claude 가 읽을 때 — 그려진 화면은 terminal.html 의
    /// visibleText 가 같은 일을 한다). mark = false 면 같은 길이의 공백
    /// </summary>
    internal static string MaskConcealed(string text, bool mark)
    {
        if (!SgrRegex.IsMatch(text)) return text;
        var sb = new StringBuilder(text.Length);
        var hidden = false;
        var pos = 0;
        void Take(int end)
        {
            var part = text[pos..end];
            if (!hidden) { sb.Append(part); return; }
            foreach (var seg in Regex.Split(part, @"(\r?\n)"))
            {
                if (seg.Length == 0 || seg[^1] == '\n') { sb.Append(seg); continue; }
                var shown = AnsiStripRegex.Replace(seg, "");
                var n = shown.Count(c => !char.IsWhiteSpace(c));
                sb.Append(mark && n > 0 ? $"[숨은 글자 {n}자]" : new string(' ', shown.Length));
            }
        }
        foreach (Match m in SgrRegex.Matches(text))
        {
            Take(m.Index);
            pos = m.Index + m.Length;
            var args = m.Groups[1].Value.Split(';');
            for (var i = 0; i < args.Length; i++)
            {
                // 38;5;8 · 48;2;r;g;b 의 색 번호를 속성으로 읽지 않는다
                if (args[i] is "38" or "48" or "58") { i += i + 1 < args.Length && args[i + 1] == "2" ? 4 : 2; continue; }
                if (args[i].TrimStart('0') is "" or "28") hidden = false;
                else if (args[i].TrimStart('0') == "8") hidden = true;
            }
        }
        Take(text.Length);
        return sb.ToString();
    }
}
