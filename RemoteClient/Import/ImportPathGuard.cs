using System;
using System.Collections.Generic;
using System.IO;

namespace Nubis;

/// <summary>
/// 가져오기 파일이 따라 읽는 파일(ssh_config 의 Include · Ansible 의 group_vars/host_vars)의 경로 검사.
/// 네트워크(UNC) · 장치 경로와 네트워크로 이어지는 링크를 막는다 — 파일 안의 "Include \\서버\공유\x" 로 이 PC 가
/// Windows 자격 증명(NTLM)으로 외부 SMB 서버에 접속하지 않게. 사용자가 직접 고른 파일의 폴더(baseDir)와 그 아래는 예외
/// (네트워크 공유 · WSL · 네트워크 드라이브에 있는 인벤토리의 group_vars 등)
/// </summary>
internal static class ImportPathGuard
{
    /// <summary>
    /// 막을 이유를 돌려주는 검사 함수. extra 가 있으면 그 검사도 함께 한다. <b>가져오기 한 번에 하나씩</b> 만들어 쓴다 —
    /// 경로별 결과를 기억하므로 (서로 glob 으로 포함하는 Include 는 같은 경로를 수천 번 다시 묻는데, 검사마다 경로 조각을 모두 훑고 연다)
    /// </summary>
    public static Func<string, string?> ForBase(string? baseDir, Func<string, string?>? extra = null)
    {
        // 기준 폴더의 최종 경로는 네트워크 접속이 일어날 수 있어 필요할 때 한 번만 구한다. Z: 같은 네트워크 드라이브는 여기서 UNC 로 풀린다
        var baseFinal = new Lazy<string?>(() =>
        {
            if (string.IsNullOrEmpty(baseDir)) return null;
            try { return RawPath.FolderFinal(RawPath.Folder(baseDir)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
        });
        var known = new Dictionary<string, string?>(StringComparer.Ordinal);
        return path =>
        {
            var key = path ?? "";
            if (!known.TryGetValue(key, out var why)) known[key] = why = Check(key);
            return why;
        };

        string? Check(string path)
        {
            var t = path.Trim();   // 앞부분의 모양을 볼 때만 쓴다 — 링크는 실제로 여는 path 로 본다
            if (t.StartsWith(@"\??\", StringComparison.Ordinal) || t.StartsWith("/??/", StringComparison.Ordinal))
                return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            // 대체 데이터 스트림(파일:이름)은 따라 읽을 일이 없다 — 드라이브 문자 뒤의 : 는 모두 거부 (MCP 의 경로 검사와 같다)
            if (t.IndexOf(':', Math.Min(t.Length, NetworkLinkGuard.IsDevice(t) ? 6 : 2)) >= 0) return L.T("잘못된 경로입니다.");
            // 여는 것(FinalPath)만으로도, ~ 가 있으면 Path.GetFullPath 만으로도 접속이 일어나므로 적힌 글자부터 본다
            if (McpImport.IsUncLike(t) && !(McpImport.IsUncLike(baseDir ?? "") && FullOrNull(path) is { } unc && IsSameOrUnder(unc, FullOrNull(baseDir, folder: true))))
                return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            string full;
            try { full = RawPath.Long(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return extra?.Invoke(path); }
            var final = McpHelpers.FinalPath(full);
            if (McpImport.IsUncLike(final) && !(baseFinal.Value is { } b && McpImport.IsUncLike(b) && IsSameOrUnder(final, b)))
                return L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다.");
            return extra?.Invoke(path);
        }
    }

    /// <summary>글자로만 정리한 전체 경로 (네트워크를 보지 않음 — 폴더로는 UNC 만 묻는다)</summary>
    private static string? FullOrNull(string? path, bool folder = false)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try { return folder ? RawPath.Folder(path) : RawPath.Full(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>path 가 dir 자신이거나 그 아래인가 (둘 다 정규화된 전체 경로)</summary>
    internal static bool IsSameOrUnder(string path, string? dir)
    {
        if (dir == null) return false;
        var d = dir.TrimEnd('\\', '/');
        var p = path.TrimEnd('\\', '/');
        return p.Equals(d, StringComparison.OrdinalIgnoreCase) || p.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
