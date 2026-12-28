using System;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// kubeconfig 의 주소(server · proxy-url)를 화면 · 승인 창 · 감사 로그 · MCP 결과에 보일 때의 모양 (UI 와 무관, Loop4McpTests).
/// 주소에는 <c>http://계정:비밀번호@프록시</c> 처럼 비밀번호가 들어갈 수 있다. 저장하는 kubeconfig 는 바꾸지 않는다
/// </summary>
internal static class KubeUrl
{
    private static readonly Regex SchemePattern = new(@"\A\s*[A-Za-z][A-Za-z0-9+.\-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex PlainHost = new(@"\A(?:[^\s:@\[\]\\]+|\[[0-9A-Fa-f:.%]+\])(?::[0-9]*)?\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// 주소의 계정 · 비밀번호를 <c>***@</c> 로 가린다 (없으면 그대로). 실제로 접속하는 호스트 · 포트는 판단에 필요하니 남긴다 —
    /// 호스트는 첫 <c>/ ? #</c> 앞에서만 찾는다 (kubectl 과 같다). 그 뒤의 <c>@</c> 를 기준으로 가리면
    /// <c>http://evil.example/@good.example</c> 이 good.example 로 보인다. 주소로 풀리지 않는 값도 원문을 내보내지 않는다.
    /// 가릴 부분에 계정 정보로 올 수 없는 글자(<c>\</c> · 공백 · 제어 · 보이지 않는 문자)가 있으면 읽는 프로그램마다 호스트가 다르다 —
    /// Node · .NET 은 <c>http://evil.example\@good.example</c> 에서 evil.example 로 접속한다. 호스트를 짐작해 보이지 않고 통째로 <c>***</c>
    /// </summary>
    /// <param name="alsoUnsafe">가릴 부분에 있으면 역시 통째로 가릴 글자</param>
    public static string MaskUserInfo(string? url, string alsoUnsafe = "")
    {
        if (string.IsNullOrEmpty(url) || !url.Contains('@')) return url ?? "";
        var sep = url.IndexOf("://", StringComparison.Ordinal);
        var start = sep > 0 && SchemePattern.IsMatch(url[..sep]) ? sep + 3 : 0;
        var end = url.IndexOfAny(['/', '?', '#'], start);
        if (end < 0) end = url.Length;
        var authority = url[start..end];
        var at = authority.LastIndexOf('@');
        if (at >= 0 && HasUnsafe(authority[..at], alsoUnsafe)) return url[..start] + "***";
        var host = at >= 0 ? "***@" + authority[(at + 1)..] : authority;
        if (!url.AsSpan(end).Contains('@')) return url[..start] + host + url[end..];
        // 뒤쪽에도 @ 가 있다: 경로이거나, 비밀번호에 / ? # 가 인코딩되지 않은 채 든 것이다. 어느 쪽이든 뒤는 보이지 않고, 앞이 호스트 모양이 아니면 앞도 비밀번호 조각일 수 있다
        return url[..start] + (at < 0 && !PlainHost.IsMatch(authority) ? "***" : host + "/***");
    }

    /// <summary>계정 정보(@ 앞)에 올 수 없는 글자가 있는가 — kubectl(Go)은 이런 주소를 거부한다</summary>
    public static bool HasUnsafe(string userInfo, string alsoUnsafe = "") =>
        userInfo.AsSpan().ContainsAnyExceptInRange('!', '~') || userInfo.Contains('\\') || userInfo.AsSpan().IndexOfAny(alsoUnsafe) >= 0;
}
