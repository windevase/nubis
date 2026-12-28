using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Nubis;

/// <summary>
/// 보통 경로로 적으면 Windows 가 다른 것을 여는 이름: 끝의 점 · 공백은 떼고(evil. → evil), nul 같은 장치 이름은 장치를 연다. 폴더 목록에는 그대로 나오고
/// \\?\ 를 붙이면 열리며, claude CLI 도 그렇게 읽는다 — 붙이지 않고 다시 물으면 "없음" 이 되어 점검을 조용히 지나간다.
/// 폴더를 훑어 얻은 이름은 <see cref="Child"/>, 링크를 푼 경로와 경로를 조각에서 자른 것(상위 폴더)은 <see cref="Exact"/> 를 거친다. 보통 이름의 경로는 바꾸지 않는다
/// </summary>
internal static class RawPath
{
    private const string Prefix = @"\\?\", UncPrefix = @"\\?\UNC\";

    /// <summary>
    /// 보통 경로로는 열 수 없는 이름인지. 장치 이름의 범위는 Windows 버전마다 달라 Windows 에 묻는다.
    /// 디스크를 보지 않는다: Path.GetFullPath 는 ~ 가 든 이름을 실제 폴더에서 긴 이름으로 바꾸므로, 남이 만든 폴더(ABCDEF~1.)로 답을 바꿀 수 있다
    /// </summary>
    internal static bool IsOddName(string name) => IsOddName(name, @"C:\x");

    /// <param name="dir">이름을 붙여 볼 폴더 (테스트용 — 결과는 이 폴더에 무엇이 있는지와 상관없다)</param>
    internal static bool IsOddName(string name, string dir)
    {
        if (name is "" or "." or "..") return false;
        if (name[^1] is '.' or ' ') return true;
        var probe = dir + @"\" + name;
        var full = new char[probe.Length + 1];
        return GetFullPathNameW(probe, (uint)full.Length, full, IntPtr.Zero) != probe.Length || !probe.AsSpan().SequenceEqual(full.AsSpan(0, probe.Length));
    }

    /// <summary>
    /// 보통 경로로 열어도 적힌 이름을 모두 그대로 지나가는지. 가운데 이름은 끝의 공백과 점 두 개 이상을 떼지 않으므로("C:\p \f" 는 정말로 "p " 안의 f)
    /// 마지막 이름보다 느슨하다 — 점 하나는 가운데에서도 뗀다("a.\f" → "a\f"). 디스크를 보지 않는다
    /// </summary>
    internal static bool OpensAsTyped(string path)
    {
        var parts = path.TrimEnd('\\', '/').Split('\\', '/');
        return !IsOddName(parts[^1]) && !parts[..^1].Any(p => IsOddName(p) && !StaysAsParent(p));
    }

    private static bool StaysAsParent(string name) => $@"C:\x\{name}\x" is var probe && Full(probe).Equals(probe, StringComparison.Ordinal);

    /// <summary>
    /// Path.GetFullPath 와 같되 <b>디스크를 보지 않는다</b>. .NET 은 결과에 ~ 가 하나라도 있으면(a~b 도) 긴 이름을 찾으려고 그 경로를 연다 —
    /// UNC 나 네트워크로 가는 링크면 정리만 했는데 그 서버에 접속해 자격 증명(NTLM)이 나가고, 꺼진 서버면 수십 초 멈춘다
    /// </summary>
    /// <param name="dir">상대 경로의 기준 폴더 (null 이면 현재 폴더)</param>
    internal static string Full(string path, string? dir = null)
    {
        var stand = '\uE000';   // ~ 대신 넣을, 두 경로에 없는 글자
        while (path.Contains(stand) || dir?.Contains(stand) == true) stand++;
        path = path.Replace('~', stand);
        return (dir == null ? Path.GetFullPath(path) : Path.GetFullPath(path, dir.Replace('~', stand))).Replace(stand, '~');
    }

    /// <summary>
    /// <see cref="Full"/> 에 더해, 끝까지 이 PC 의 디스크에 있는 경로면 짧은 이름(ABCDEF~1)을 긴 이름으로 푼다 — 같은 곳인지 글자로 비교할 때.
    /// 네트워크(UNC · 네트워크 드라이브 · 그리로 가는 링크)면 적힌 이름 그대로
    /// </summary>
    internal static string Long(string path, string? dir = null)
    {
        var full = Full(path, dir);
        return full.Contains('~') && NetworkLinkGuard.StaysLocal(full) ? Path.GetFullPath(full) : full;
    }

    /// <summary>글자만 정리한다 (디스크를 보지 않음)</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFullPathNameW(string path, uint size, [Out] char[] buffer, IntPtr filePart);

    /// <summary>
    /// 사람이 적거나 붙여 넣은 경로의 앞뒤에서 떼는 것은 이것 하나다: 보통 공백 · 탭 · 줄바꿈. string.Trim() 은 U+00A0 · U+3000 같은 유니코드 공백도 떼는데
    /// Windows 는 그런 글자를 이름의 일부로 연다 — 뗀 이름으로 검사하고 원래 이름을 열면 옆의 다른 항목을 검사한 것이 된다. 검사와 열기에 같은 결과를 쓴다
    /// </summary>
    internal static string Trim(string path) => path.Trim(' ', '\t', '\r', '\n');

    /// <summary>
    /// 폴더 dir 안의 파일을 열 때 지나가는 폴더 — 기준 폴더를 견줄 때. 끝 이름도 가운데 이름처럼 정리한다: "C:\p " 안의 파일은 정말로 "p " 에 있지만 <see cref="Long"/> 은 옆의 "p" 를 돌려준다.
    /// 접두어가 없는 표기라, 폴더 자체를 묻거나 열 때는 <see cref="Exact"/> 를 거친다
    /// </summary>
    internal static string Folder(string dir, string? from = null) =>
        Long(Path.Join(dir, "x"), from) is var inside ? Path.GetDirectoryName(inside) ?? inside : dir;

    /// <summary><see cref="Folder"/> 의 최종 경로 (링크를 푼 것, 접두어 없음). 열 수 없으면 Folder 그대로</summary>
    internal static string FolderFinal(string folder) => McpHelpers.FinalPath(Exact(folder)) is var final
        && final.StartsWith(UncPrefix, StringComparison.OrdinalIgnoreCase) ? @"\\" + final[UncPrefix.Length..]
        : final.StartsWith(Prefix, StringComparison.Ordinal) && final.Length > 5 && final[5] == ':' ? final[Prefix.Length..] : final;

    /// <summary>
    /// 사람이 적은 폴더 자체를 검사하거나 열 때: 끝 이름이 점 · 공백으로 끝나면 구분자를 붙여, 그 안의 파일을 열 때와 같은 폴더를 보게 한다
    /// ("C:\p " 를 그냥 물으면 옆의 "p"). 접두어를 붙이지 않으므로 장치 경로를 막는 검사도 그대로 거칠 수 있다
    /// </summary>
    internal static string AsFolder(string dir) => dir.Length > 0 && dir[^1] is '.' or ' ' && IsOddName(dir[(dir.LastIndexOfAny(['\\', '/']) + 1)..]) ? dir + "\\" : dir;

    /// <summary>폴더를 훑어 얻은 항목의 경로</summary>
    internal static string Child(string dir, string name) => Path.Combine(dir, name) is var path && IsOddName(name) ? WithPrefix(path) : path;

    /// <summary>적힌 그대로인 절대 경로(링크 대상 · 최종 경로 · 정리한 경로의 상위 폴더) → 그대로 열리는 경로</summary>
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
        path.StartsWith(Prefix, StringComparison.Ordinal) ? path
        // \\.\C:\ · \\.\UNC\ 는 이름을 그대로 열지 않는다 (끝 점 · 공백을 뗀다)
        : path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path.Length > 5 && path[5] == ':' ? Prefix + path[4..] : NetworkLinkGuard.Unc(path) is { } unc ? UncPrefix + unc[2..] : path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? UncPrefix + path[2..] : Prefix + path;
}
