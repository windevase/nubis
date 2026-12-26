using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nubis;

/// <summary>
/// Claude 패널을 띄우기 전 작업 폴더(데이터 폴더의 claude 폴더) 점검. claude 는 이 폴더의 .claude 폴더 · .mcp.json 을 읽어 훅과 MCP 서버를 실행하고
/// CLAUDE.md 를 지침으로 따른다 — 데이터 폴더를 사용자 프로필 밖(NUBIS_DATA_DIR)에 두면 같은 PC 의 다른 사용자가 심어 둘 수 있다.
/// 이 파일들은 사용자·claude 가 직접 쓰는 것(메모, "다시 묻지 않기" 허용)이라 앱이 덮어쓰거나 지우지 않는다. 대신 믿을 수 없으면
/// 읽지 않고 띄운다 (ClaudeLaunch.Args 의 userSettingsOnly)
/// </summary>
internal static class ClaudeWorkFolder
{
    /// <summary>claude 가 작업 폴더에서 스스로 읽는 것</summary>
    private static readonly string[] AutoLoaded =
        { ".claude", @".claude\settings.json", @".claude\settings.local.json", ".mcp.json", "CLAUDE.md", "CLAUDE.local.md" };

    /// <summary>
    /// 믿을 수 없는 경로 목록 (비어 있으면 정상): 다른 사용자가 쓸 수 있는 폴더, 남이 만들었거나 쓸 수 있는 자동 로드 파일,
    /// 그리고 프로필 밖 데이터 폴더의 프로젝트 설정에 든 훅 등 — 권한을 나중에 좁혔어도 그 전에 심은 것은 소유자만으로 알 수 없다
    /// </summary>
    public static List<string> Concerns(string dataDir, string workDir)
    {
        var found = new List<string>();
        foreach (var dir in new[] { dataDir, workDir }.Distinct(StringComparer.OrdinalIgnoreCase))
            if (OthersCanWrite(dir)) found.Add(dir);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var inProfile = profile.Length > 0 && Path.GetFullPath(dataDir).StartsWith(profile.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        foreach (var name in AutoLoaded)
        {
            var path = Path.Combine(workDir, name);
            if (!File.Exists(path) && !Directory.Exists(path)) continue;
            if (OthersCanWrite(path) || !inProfile && name.EndsWith(".json", StringComparison.Ordinal) && RunsCode(path)) found.Add(path);
        }
        return found;
    }

    /// <summary>다른 사용자가 이 파일·폴더를 바꿀 수 있는가 — 시작 알림과 같은 판단(DataDirGuard). 네트워크 경로(폴더 리디렉션)는 넓은 그룹만 문제로 본다</summary>
    internal static bool OthersCanWrite(string path) => DataDirGuard.CanOthersWrite(path, broadGroupsOnlyOnNetwork: true);

    /// <summary>
    /// 프로젝트 설정이 권한 목록 말고 다른 것(훅 · MCP 서버 · 상태 줄 명령 · 기본 권한 모드 등)을 담고 있는가.
    /// claude 가 스스로 쓰는 것은 "다시 묻지 않기" 의 permissions allow · deny · ask, /add-dir 의 additionalDirectories, 출력 스타일 이름(outputStyle)이다.
    /// 추가 폴더가 네트워크 경로면 여는 것만으로 내 계정 해시가 나갈 수 있어 걸리게 둔다. 읽을 수 없거나 JSON 이 아니면 true
    /// </summary>
    internal static bool RunsCode(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Any(p =>
                p.Name != "$schema" && !(p.Name == "outputStyle" && p.Value.ValueKind == JsonValueKind.String) &&
                (p.Name != "permissions" || p.Value.ValueKind != JsonValueKind.Object || p.Value.EnumerateObject().Any(x =>
                    x.Name is not ("allow" or "deny" or "ask") && !(x.Name == "additionalDirectories" && LocalFolders(x.Value)))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    private static bool LocalFolders(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array && list.EnumerateArray().All(d =>
            d.ValueKind == JsonValueKind.String && d.GetString() is { } s && !(s.Length > 1 && s[0] is '\\' or '/' && s[1] is '\\' or '/'));
}
