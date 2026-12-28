using System;
using System.Text;

namespace Nubis;

/// <summary>
/// 클라우드 메타데이터(인스턴스 이름·태그·클러스터 이름 등 — 클라우드 계정에서 권한만 있으면 누구나 정할 수 있는 값)를
/// 저장하기 전에 정리한다. 줄바꿈·탭·제어 문자는 공백 하나로, 폭 없는 문자·양방향 제어 문자(U+202E 등)는 지운다.
/// 정리하지 않으면 Claude 가 읽는 호스트 목록에 위조 줄이 끼어들거나(프롬프트 인젝션), 호스트 카드·승인 창에서 다른 서버처럼 보이게 꾸밀 수 있다.
/// 보이는 글자는 그대로 두므로 사용자가 이름으로 호스트를 찾는 데에는 영향이 없다.
/// </summary>
public static class CloudText
{
    public const int MaxName = 256;
    public const int MaxField = 256;

    /// <summary>한 줄용으로 정리: 제어 문자·줄바꿈 → 공백(연속은 하나로), 보이지 않는·표시 순서를 바꾸는 문자 → 제거, 앞뒤 공백 제거, 길이 제한</summary>
    public static string Clean(string? text, int maxLength = MaxField)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, maxLength + 1));
        for (var i = 0; i < text.Length && sb.Length < maxLength + 1; i++)
        {
            var ch = text[i];
            if (ch is '\u2028' or '\u2029' || ch < 0x20 || ch is >= '\x7f' and <= '\x9f')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            else if (McpHelpers.IsInvisibleFormatChar(text, i)) continue;
            else sb.Append(ch);
        }
        var s = sb.ToString().Trim();
        if (s.Length > maxLength)
        {
            var cut = maxLength;
            if (char.IsHighSurrogate(s[cut - 1])) cut--;   // 서로게이트 쌍을 반으로 자르지 않는다
            s = s[..cut].TrimEnd();
        }
        return s;
    }
}
