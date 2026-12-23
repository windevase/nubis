using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 터미널 화면에서 Ctrl+클릭한 원격 경로 정리 (UI 독립, TerminalLinksTests).
/// 페이지(terminal.html)가 골라 보낸 글자를 그대로 믿지 않고 여기서 다시 확인한다.
/// </summary>
public static class TerminalLinks
{
    /// <summary>경로 끝의 줄·열 번호 (컴파일 오류·grep -n 출력의 "/src/app.c:42:7")</summary>
    private static readonly Regex LineSuffix = new(@"(:\d+){1,2}:?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// 클릭한 글자를 SFTP 로 열 절대 경로로. "~" 는 원격 홈으로 바꾸고, ".", "..", 겹친 "/" 는 글자로 정리한다.
    /// 절대 경로가 아니거나(상대 경로·URL) 제어 문자가 있거나 너무 길면 null
    /// </summary>
    public static string? NormalizeRemotePath(string? raw, string home)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 4096) return null;
        var p = raw.Trim();
        foreach (var c in p) if (char.IsControl(c)) return null;
        p = LineSuffix.Replace(p, "");
        p = p.TrimEnd('.', ',', ';', ':', '\'', '"', ')', ']', '}', '>');
        if (p == "~") p = home;
        else if (p.StartsWith("~/", StringComparison.Ordinal)) p = (home.EndsWith('/') ? home : home + "/") + p[2..];
        if (!p.StartsWith('/') || p.StartsWith("//", StringComparison.Ordinal)) return null;
        var parts = new List<string>();
        foreach (var seg in p.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(seg);
        }
        return "/" + string.Join('/', parts);
    }
}
