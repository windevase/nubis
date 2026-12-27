using System;
using System.IO;
using System.Linq;

namespace Nubis;

/// <summary>
/// 보통 경로로 적으면 Windows 가 다른 것을 여는 이름: 끝의 점 · 공백은 떼고(evil. → evil), nul 같은 장치 이름은 장치를 연다. 폴더 목록에는 그대로 나오고
/// \\?\ 를 붙이면 열리며, claude CLI 도 그렇게 읽는다 — 붙이지 않고 다시 물으면 "없음" 이 되어 점검을 조용히 지나간다.
/// 폴더를 훑어 얻은 이름은 <see cref="Child"/>, 링크를 푼 경로는 <see cref="Exact"/> 를 거친다. 보통 이름의 경로는 바꾸지 않는다
/// </summary>
internal static class RawPath
{
    private const string Prefix = @"\\?\", UncPrefix = @"\\?\UNC\";

    /// <summary>보통 경로로는 열 수 없는 이름인지. 장치 이름의 범위는 Windows 버전마다 달라 Windows 에 묻는다</summary>
    internal static bool IsOddName(string name)
    {
        if (name is "" or "." or "..") return false;
        var probe = @"C:\x\" + name;
        return !Path.GetFullPath(probe).Equals(probe, StringComparison.Ordinal);
    }

    /// <summary>폴더를 훑어 얻은 항목의 경로</summary>
    internal static string Child(string dir, string name) => Path.Combine(dir, name) is var path && IsOddName(name) ? WithPrefix(path) : path;

    /// <summary>적힌 그대로인 절대 경로(링크 대상 · 최종 경로) → 그대로 열리는 경로</summary>
    internal static string Exact(string path) => path.Split('\\').Any(IsOddName) ? WithPrefix(path) : path;

    /// <summary>\\?\ 를 스스로 붙이지 않는 API(권한 읽기 · CreateFile)에 넘길 경로 — 긴 경로를 열지 못하면 "권한을 읽을 수 없음" 이 된다</summary>
    internal static string Native(string path) => path.Length >= 240 ? WithPrefix(path) : path;

    /// <summary><see cref="McpHelpers.FinalPath"/> 와 같되 그대로 열리는 경로로 돌려준다. 열 수 없으면 받은 경로</summary>
    internal static string Final(string path)
    {
        var native = Native(path);
        var final = McpHelpers.FinalPath(native);
        return final.Equals(native, StringComparison.Ordinal) ? path : Exact(final);
    }

    private static string WithPrefix(string path) =>
        path.StartsWith(Prefix, StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? UncPrefix + path[2..] : Prefix + path;
}
