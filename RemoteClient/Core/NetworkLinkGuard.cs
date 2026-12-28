using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nubis;

/// <summary>
/// 로컬 경로 중간·끝의 심볼릭 링크·정션이 네트워크 공유(UNC)로 이어지는지 <b>대상을 열지 않고</b> 알아낸다.
/// 경로를 여는 순간(CreateFile · File.Exists) Windows 가 링크를 따라가 그 서버에 이 PC 의 Windows 자격 증명(NTLM)을 보내므로,
/// 최종 경로를 얻으려고 여는 것(McpHelpers.FinalPath) 자체가 유출이 된다. UI 와 무관 — 테스트 대상
/// </summary>
internal static class NetworkLinkGuard
{
    /// <summary>링크를 따라가는 최대 횟수. 넘으면 순환으로 보고 멈춘다. Windows 의 한도(63)보다 크다 — 상대 링크를 풀면 정션을 다시 지나며 세므로, 같으면 Windows 는 여는 경로를 여기서만 포기한다</summary>
    private const int MaxHops = 256;

    /// <summary>
    /// fullPath(드라이브 절대 경로, \\?\ 가 붙어도 됨)가 링크를 거쳐 네트워크로 이어지면 그 네트워크 경로, 아니면 null.
    /// 루트부터 한 조각씩 보므로 앞 조각이 로컬로 확인된 뒤에만 다음 조각을 본다.
    /// 조각은 전체 경로를 열 때와 같은 이름으로 묻는다(<see cref="Literal"/>): Windows 는 "C:\x\L \f" 의 "L " 를 그대로 지나가지만, 거기까지 자른 "C:\x\L " 를 따로 물으면
    /// 끝 공백을 떼고 옆의 "L" 을 본다 — 링크를 놓치고, 다음 조각을 묻다가 그 링크를 따라 접속하게 된다.
    /// linkTarget = 그 경로 자체가 링크면 대상, 아니면 null (테스트에서 바꿔 끼움)
    /// </summary>
    /// <param name="links">지나온 링크의 경로를 넣을 목록 (볼륨 마운트 지점 포함)</param>
    /// <param name="enter">적힌 경로와 링크를 하나 푼 경로마다, 그 안을 보기 전에 부른다. false 면 멈추고 그 경로를 돌려준다. 마지막으로 받은 것이 링크를 모두 푼 경로다</param>
    public static string? NetworkTarget(string fullPath, Func<string, string?>? linkTarget = null, ICollection<string>? links = null, Func<string, bool>? enter = null)
    {
        linkTarget ??= p => CheckMemo.Link(p, ReadLink);
        var path = Literal(fullPath);
        var crossed = new List<Crossed>();
        for (var hop = 0; hop <= MaxHops; hop++)
        {
            if (enter?.Invoke(path) == false) return path;
            var root = RootLength(path);
            if (root == 0) return IsVolume(path) ? path : null;
            string? next = null;
            for (var end = path.IndexOf('\\', root); ; end = path.IndexOf('\\', end + 1))
            {
                var part = end < 0 ? path : path[..end];
                var rest = end < 0 ? "" : path[end..];
                // 스트림 표기(T:x)는 T 에 묻는다 — 없는 스트림이면 T:x 는 "없음" 이지만, 여는 순간 Windows 는 스트림을 찾기 전에 링크 T 를 따라간다.
                // 스트림 표기는 대상에 이어 붙이지 않고 버린다: 드라이브 루트로 가는 정션이면 "C:" + ":…" 가 드라이브 상대 경로가 되어 현재 폴더 아래의 엉뚱한 곳을 보게 된다
                if (part.IndexOf(':', Math.Max(root, part.LastIndexOf('\\') + 1)) is var stream and >= 0) part = RawPath.Exact(part[..stream]);
                if (part.Length > root && linkTarget(part) is { Length: > 0 } raw)
                {
                    links?.Add(part);
                    var relative = IsRelative(raw);
                    if (!IsResolvable(raw, relative) || HasDots(rest)) raw = ReparsePoint.Unknown(part);
                    // 정션 아래의 상대 링크는 정션이 가리키는 곳이 아니라 정션을 거쳐 적은 경로를 기준으로 푼다
                    var link = relative ? Typed(crossed, part, rest) : part;
                    // 볼륨의 맨 위로 가는 마운트 지점(Normalize 가 null)은 이 PC 의 디스크라 그대로 지나간다
                    if (Normalize(raw, link) is not { } target)
                    {
                        if (end < 0) break;
                        continue;
                    }
                    if (!relative) crossed.Add(new(part, rest));
                    if (RootLength(target) == 0)
                    {
                        var network = target.TrimEnd('\\') + rest;
                        enter?.Invoke(network);
                        return network;
                    }
                    next = RawPath.Full(RawPath.Exact(rest.Length == 0 ? target : target.TrimEnd('\\') + rest));
                    break;
                }
                if (end < 0) break;
            }
            if (next == null) return null;
            path = next;
        }
        return null;
    }

    /// <summary><see cref="NetworkTarget"/> 와 같되 확인하다가 실패하면 로컬(null)이 아니라 어디인지 모르는 장치 경로 — 부른 쪽이 그 경로를 그대로 열지 않게</summary>
    internal static string? TargetOrUnknown(string fullPath)
    {
        try { return NetworkTarget(fullPath); }
        catch { return Slashed(ReparsePoint.Unknown(fullPath)); }
    }

    /// <summary>경로를 Windows 가 여는 대로 정리한 뒤, 어느 조각에서 잘라 물어도 같은 이름을 가리키는 표기로 바꾼다 (보통 이름만 있으면 접두어를 붙이지 않는다). 드라이브 경로가 아니면 그대로</summary>
    private static string Literal(string path)
    {
        if (IsVolume(path)) return RawPath.Exact(OnDrive(path));   // 볼륨 경로의 이름은 이미 적힌 그대로다
        return RootLength(path) == 0 ? path : RawPath.Exact(RawPath.Full(path));
    }

    /// <summary>절대 대상으로 간 링크. Rest 는 그때 링크 뒤에 남아 있던 경로 — 그 뒤에 푼 경로도 이것으로 끝난다</summary>
    private readonly record struct Crossed(string Link, string Rest);

    /// <summary>
    /// 상대 링크의 기준이 되는 경로 (Windows 11 에서 확인): 정션은 지나온 표기를 그대로 두고, 심볼릭 링크는 가리키는 곳으로 바꾼다. 정션이 가리키는 경로 자체에 있는 링크는 그 경로가 기준이다.
    /// crossed 에는 풀고 난 경로에서도 살아 있는 정션만 남긴다
    /// </summary>
    /// <param name="link">링크의 경로 (정션을 푼 것)</param>
    /// <param name="rest">경로에서 링크 뒤의 나머지</param>
    private static string Typed(List<Crossed> crossed, string link, string rest)
    {
        crossed.RemoveRange(0, crossed.FindLastIndex(c => IsSymlink(c.Link)) + 1);
        while (crossed.Count > 0 && crossed[^1] is var c && c.Rest.Length > rest.Length)
        {
            link = c.Link + c.Rest[..^rest.Length];
            crossed.RemoveAt(crossed.Count - 1);
        }
        return link;
    }

    private static bool IsDrivePath(string p) => p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';

    /// <summary>드라이브 경로의 루트 길이 (C:\ = 3, 이름을 그대로 여는 \\?\C:\ = 7 — RawPath, \\.\C:\ 도). 드라이브 경로가 아니면 0</summary>
    private static int RootLength(string p) => IsDrivePath(p) ? 3 : IsDevice(p) && IsDrivePath(p[4..]) ? 7 : 0;

    /// <summary>링크 대상의 표기를 맞춘다: 구분자는 \, NT 접두어(\??\)는 \\?\</summary>
    private static string Slashed(string raw) => raw.Replace('/', '\\') is var t && t.StartsWith(@"\??\", StringComparison.Ordinal) ? @"\\?\" + t[4..] : t;

    /// <summary>
    /// 링크 대상을 Windows 와 같게 풀 수 있는 모양인지. 아니면 어디로 가는지 모르는 링크로 다룬다 — 고쳐 읽으면 Windows 가 지나가는 링크를 놓친다 (Windows 11 에서 확인):
    /// 절대 대상의 . · .. 는 접지 않고 앞에서부터 지나가므로 "C:\d\T\..\f" 는 링크 T 를 따라 접속하고, / 는 구분자가 아니라 이름의 일부라 "T\a/../../f" 도 T 를 따라간다.
    /// NUL 이 있으면 경로를 정리하다가 예외가 난다. 이런 대상은 Windows 도 끝까지 열지 못하므로 쓸 수 있는 링크는 막히지 않는다 — 예외는 상대 대상 끝에 NUL 이 붙은 링크("M\0")로,
    /// Windows 는 그것을 열지만 네트워크로 가는 링크("T\0")도 똑같이 따라가므로 거부한다 (이런 링크를 만드는 도구는 알려진 것이 없다). 상대 대상의 . · .. 는 Windows 도 글자로 접는다
    /// </summary>
    private static bool IsResolvable(string raw, bool relative) => raw.IndexOfAny(['\0', '/']) < 0 && (relative || !HasDots(raw));

    /// <summary>. 이나 .. 인 조각이 있는지 (장치 접두어 \\.\ 의 점은 빼고)</summary>
    private static bool HasDots(string path) => (IsDevice(path) ? path[4..] : path).Split('\\').Any(p => p is "." or "..");

    private static bool IsRelative(string raw) => Slashed(raw) is var t && !IsDrivePath(t) && !t.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool IsVolume(string path) => path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase);

    /// <summary>볼륨 이름으로 적은 경로(\\?\Volume{…}\a) → 그 볼륨이 연결된 드라이브 · 폴더의 경로(D:\a). 볼륨 경로가 아니거나 연결된 곳이 없으면 그대로</summary>
    internal static string OnDrive(string path)
    {
        if (!IsVolume(path)) return path;
        var end = path.IndexOf('\\', 4);
        return VolumeRoot(end < 0 ? path + "\\" : path[..(end + 1)]) is { Length: > 0 } root ? root.TrimEnd('\\') + "\\" + (end < 0 ? "" : path[(end + 1)..].TrimStart('\\')) : path;
    }

    /// <summary>
    /// 링크 대상 → 절대 경로 (장치 접두어를 떼고, 상대 대상은 링크가 있는 폴더 기준). 볼륨의 맨 위로 가는 마운트 지점이면 null.
    /// 볼륨 안쪽으로 가는 링크는 드라이브 경로로 바꿔 그 안의 링크도 보게 한다. 알 수 없는 장치 경로 · 연결된 곳이 없는 볼륨은 네트워크로 본다. raw 는 <see cref="IsResolvable"/> 를 거친 것
    /// </summary>
    private static string? Normalize(string raw, string link)
    {
        var t = Slashed(raw);
        if (IsVolume(t))
        {
            var top = t.IndexOf('\\', 4) is var i && (i < 0 || t[i..].Trim('\\').Length == 0);
            if (top && !IsSymlink(link)) return null;
            t = OnDrive(t);
        }
        if (t.StartsWith(@"\\?\", StringComparison.Ordinal) && IsDrivePath(t[4..])) return RawPath.Exact(t[4..]);
        if (t.StartsWith(@"\\", StringComparison.Ordinal)) return Unc(t) ?? t;   // UNC · 그 밖의 장치 경로
        if (IsDrivePath(t)) return RawPath.Full(RawPath.Exact(t));
        // 상대 대상 "T:x" 는 T 드라이브가 아니라 옆에 있는 T 의 스트림이다 (Windows 는 T 가 링크면 따라간다) — .NET 이 드라이브로 읽지 않게 한다
        if (t.Length > 1 && t[1] == ':') t = @".\" + t;
        var dir = Path.GetDirectoryName(link) ?? link;
        // 이름을 그대로 여는 경로를 기준으로 하면 끝의 점 · 공백을 떼지 않고 .. 만 푼다
        if (!t.Split('\\').Any(RawPath.IsOddName)) return RawPath.Full(t, dir);
        return RawPath.Exact(RawPath.Full(t, IsDrivePath(dir) ? @"\\?\" + dir : dir) is var full && full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full[4..] : full);
    }

    /// <summary>장치 경로에서 같은 곳을 다르게 적는 앞부분 — \??\ 아래의 Global · GLOBALROOT 는 다시 전체 이름 공간으로 간다</summary>
    private static readonly string[] Detours = { @"GLOBALROOT\", @"Global\", @"GLOBAL??\", @"??\", @"DosDevices\" };

    /// <summary>
    /// 네트워크 공유를 가리키는 경로면 \\서버\공유\… 표기로: \\?\UNC\ · \\.\UNC\ · \\?\Global\UNC\ · \\?\GLOBALROOT\Device\Mup\ 는 모두 같은 곳을 연다.
    /// 공유인지 알 수 없는 장치 경로와 로컬 경로는 null
    /// </summary>
    internal static string? Unc(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        if (!IsDevice(path)) return path;
        var rest = path[4..];
        while (Detours.FirstOrDefault(d => rest.StartsWith(d, StringComparison.OrdinalIgnoreCase)) is { } detour) rest = rest[detour.Length..];
        foreach (var share in new[] { @"UNC\", @"Device\Mup\" })
            if (rest.StartsWith(share, StringComparison.OrdinalIgnoreCase) && rest.Length > share.Length && rest[share.Length] is not ('\\' or ';' or '?' or '.')) return @"\\" + rest[share.Length..];
        return null;
    }

    /// <summary>\\?\ · \\.\ 로 시작하는지</summary>
    internal static bool IsDevice(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    /// <summary>드라이브 절대 경로(fullPath)가 링크를 모두 풀어도 이 PC 의 디스크에 머무는지. 열지 않는다</summary>
    internal static bool StaysLocal(string fullPath)
    {
        var local = true;
        try { return NetworkTarget(fullPath, enter: p => local = !DataDirGuard.OnNetwork(p)) == null && local; }
        catch (ArgumentException) { return false; }   // 확인하지 못한 것은 로컬이 아니다
    }

    /// <summary>절대 대상의 링크가 정션이 아니라 심볼릭 링크인지 (테스트에서 바꿔 끼움)</summary>
    internal static Func<string, bool> IsSymlink = ReparsePoint.IsSymlink;

    /// <summary>볼륨(\\?\Volume{…}\)이 연결된 드라이브 문자나 폴더. 없으면 null (테스트에서 바꿔 끼움)</summary>
    internal static Func<string, string?> VolumeRoot = ReparsePoint.VolumeRoot;

    /// <summary>디스크에서 링크의 대상을 읽는 동작 (테스트에서 바꿔 끼움)</summary>
    internal static Func<string, string?> ReadLink = ReparsePoint.TargetOf;
}
