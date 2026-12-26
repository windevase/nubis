using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>SSH 인증 방식 이름 목록 ("publickey,password") 읽기 — UI·SSH.NET 과 무관, 테스트 대상. 값은 서버가 정하므로 믿지 않고 거른다</summary>
internal static class AuthMethodList
{
    private const int MaxMethods = 32;
    private const int MaxNameLength = 64;

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '-';

    /// <summary>
    /// 인증 실패 메시지 끝의 괄호 안 목록. 없으면 null. 메시지에는 서버가 보낸 문자열이 들어 있을 수 있어 정규식 대신 끝에서부터 한 번만 훑는다
    /// (예전 정규식은 괄호 뒤에 공백 수만 개를 넣은 메시지에서 제곱 시간이 걸려 화면이 멈췄다)
    /// </summary>
    public static string[]? FromMessage(string? message)
    {
        if (message == null) return null;
        var s = message.AsSpan().TrimEnd();
        if (s.EndsWith(".")) s = s[..^1].TrimEnd();
        if (!s.EndsWith(")")) return null;
        s = s[..^1];
        var open = s.LastIndexOf('(');
        if (open < 0) return null;
        s = s[(open + 1)..];
        if (s.Length == 0) return null;
        foreach (var c in s)
            if (!IsNameChar(c) && c != ',') return null;
        return s.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>서버가 보낸 목록에서 방식 이름으로 볼 수 있는 것만 (화면에 보일 수 있으므로 개수·길이도 제한)</summary>
    public static IReadOnlyList<string> Clean(IEnumerable<string>? names) =>
        names == null ? [] : names.Where(n => n is { Length: > 0 and <= MaxNameLength } && n.All(IsNameChar)).Take(MaxMethods).ToArray();
}
