using System.Text;

namespace Nubis;

/// <summary>
/// PowerShell 작은따옴표 문자열 인용 (공용). PowerShell 은 ASCII ' 만이 아니라 U+2018 · U+2019 · U+201A · U+201B 도 작은따옴표로 취급하므로
/// 이 다섯 글자를 모두 두 번으로 바꾼다 — 데이터(클러스터·context 이름, 경로)가 인용을 벗어나 명령이 되지 못하게.
/// 가능하면 데이터는 스크립트 문자열에 넣지 말고 환경 변수로 넘기고, 못 그러는 곳(터미널에 입력하는 명령, hook 명령)에서만 쓴다.
/// </summary>
public static class PowerShellQuote
{
    /// <summary>PowerShell 이 작은따옴표로 취급하는 글자인가</summary>
    public static bool IsSingleQuote(char ch) => ch is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B';

    /// <summary>작은따옴표 문자열 리터럴 ('...') — 안의 작은따옴표 글자는 두 번</summary>
    public static string Single(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('\'');
        foreach (var ch in s)
        {
            sb.Append(ch);
            if (IsSingleQuote(ch)) sb.Append(ch);
        }
        return sb.Append('\'').ToString();
    }
}
