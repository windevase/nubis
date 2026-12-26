namespace Nubis;

/// <summary>
/// 서버·클라우드·가져온 파일이 정한 글(호스트 이름 · 태그 · 용도 · 프로필 이름 …)을 한 줄 칸에 넣을 때의 정리.
/// 이런 값에 줄바꿈이 들어 있으면 MCP 결과에서는 가짜 줄(다른 호스트 · 지시문)이, 승인 창 설명에서는 앱이 쓴 것 같은 문장이 만들어진다
/// </summary>
internal static class TextSanitizer
{
    /// <summary>
    /// 한 줄 표시용: 제어·보이지 않는·양방향 문자를 드러내고(McpHelpers.VisibleControlChars) 줄바꿈·탭도 \n · \t 글자로 바꾼다.
    /// 값을 지우지 않으므로 숨은 문자가 있었다는 것을 알아볼 수 있다. null 은 ""
    /// </summary>
    public static string OneLine(string? text) =>
        string.IsNullOrEmpty(text) ? "" : McpHelpers.VisibleControlChars(text).Replace("\n", "\\n").Replace("\t", "\\t");
}
