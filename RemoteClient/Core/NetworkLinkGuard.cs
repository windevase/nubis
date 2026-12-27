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
    /// <summary>링크를 따라가는 최대 횟수 (Windows 의 재분석 지점 한도와 같음). 넘으면 순환으로 보고 멈춘다</summary>
    private const int MaxHops = 63;

    /// <summary>
    /// fullPath(드라이브 절대 경로, \\?\ 가 붙어도 됨)가 링크를 거쳐 네트워크로 이어지면 그 네트워크 경로, 아니면 null.
    /// 루트부터 한 조각씩 보므로 앞 조각이 로컬로 확인된 뒤에만 다음 조각을 본다.
    /// linkTarget = 그 경로 자체가 링크면 대상, 아니면 null (테스트에서 바꿔 끼움)
    /// </summary>
    /// <param name="links">지나온 링크의 경로를 넣을 목록 (볼륨 마운트 지점 포함)</param>
    /// <param name="enter">적힌 경로와 링크를 하나 푼 경로마다, 그 안을 보기 전에 부른다. false 면 멈추고 그 경로를 돌려준다. 마지막으로 받은 것이 링크를 모두 푼 경로다</param>
    public static string? NetworkTarget(string fullPath, Func<string, string?>? linkTarget = null, ICollection<string>? links = null, Func<string, bool>? enter = null)
    {
        linkTarget ??= p => CheckMemo.Link(p, ReadLink);
        var path = fullPath;
        for (var hop = 0; hop <= MaxHops; hop++)
        {
            if (enter?.Invoke(path) == false) return path;
            var root = RootLength(path);
            if (root == 0) return null;
            string? next = null;
            for (var end = path.IndexOf('\\', root); ; end = path.IndexOf('\\', end + 1))
            {
                var part = end < 0 ? path : path[..end];
                if (part.Length > root && linkTarget(part) is { Length: > 0 } raw)
                {
                    links?.Add(part);
                    // 볼륨 이름으로 가는 링크 · 마운트 지점(Normalize 가 null)은 이 PC 의 디스크라 그대로 지나간다
                    if (Normalize(raw, part) is not { } target)
                    {
                        if (end < 0) break;
                        continue;
                    }
                    var rest = end < 0 ? "" : path[end..];
                    if (RootLength(target) == 0)
                    {
                        var network = target.TrimEnd('\\') + rest;
                        enter?.Invoke(network);
                        return network;
                    }
                    next = Path.GetFullPath(RawPath.Exact(target.TrimEnd('\\') + "\\" + rest.TrimStart('\\')));
                    break;
                }
                if (end < 0) break;
            }
            if (next == null) return null;
            path = next;
        }
        return null;
    }

    private static bool IsDrivePath(string p) => p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';

    /// <summary>드라이브 경로의 루트 길이 (C:\ = 3, 이름을 그대로 여는 \\?\C:\ = 7 — RawPath). 드라이브 경로가 아니면 0</summary>
    private static int RootLength(string p) => IsDrivePath(p) ? 3 : p.StartsWith(@"\\?\", StringComparison.Ordinal) && IsDrivePath(p[4..]) ? 7 : 0;

    /// <summary>링크 대상 → 절대 경로 (장치 접두어를 떼고, 상대 대상은 링크가 있는 폴더 기준). 볼륨 마운트 지점이면 null. 알 수 없는 장치 경로는 네트워크로 본다</summary>
    private static string? Normalize(string raw, string link)
    {
        var t = raw.Replace('/', '\\');
        if (t.StartsWith(@"\??\", StringComparison.Ordinal)) t = @"\\?\" + t[4..];
        if (t.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return null;
        if (t.StartsWith(@"\\?\", StringComparison.Ordinal) && IsDrivePath(t[4..])) return RawPath.Exact(t[4..]);
        if (t.StartsWith(@"\\", StringComparison.Ordinal)) return Unc(t) ?? t;   // UNC · 그 밖의 장치 경로
        if (IsDrivePath(t)) return Path.GetFullPath(RawPath.Exact(t));
        var dir = Path.GetDirectoryName(link) ?? link;
        // 이름을 그대로 여는 경로를 기준으로 하면 끝의 점 · 공백을 떼지 않고 .. 만 푼다
        if (!t.Split('\\').Any(RawPath.IsOddName)) return Path.GetFullPath(t, dir);
        return RawPath.Exact(Path.GetFullPath(t, IsDrivePath(dir) ? @"\\?\" + dir : dir) is var full && full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full[4..] : full);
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

    /// <summary>디스크에서 링크의 대상을 읽는 동작 (테스트에서 바꿔 끼움)</summary>
    internal static Func<string, string?> ReadLink = ReparsePoint.TargetOf;
}
