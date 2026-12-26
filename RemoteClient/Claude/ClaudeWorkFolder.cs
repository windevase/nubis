using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nubis;

/// <summary>
/// Claude 패널을 띄우기 전 작업 폴더(데이터 폴더의 claude 폴더) 점검. claude 는 이 폴더의 .claude 폴더 · .mcp.json 을 읽어 훅과 MCP 서버를 실행하고
/// CLAUDE.md 를 지침으로 따른다 — 데이터 폴더를 사용자 프로필 밖(NUBIS_DATA_DIR)에 두면 같은 PC 의 다른 사용자가 심어 둘 수 있다.
/// 이 파일들은 사용자·claude 가 직접 쓰는 것(메모, "다시 묻지 않기" 허용)이라 앱이 덮어쓰거나 지우지 않는다. 대신 믿을 수 없으면
/// 읽지 않고 띄운다 (ClaudeLaunch.Args 의 userSettingsOnly).
/// <para>
/// 권한 판단은 DataDirGuard, "좁히기 전에 열려 있었는가 · 내용을 확인했는가" 는 DataDirTrust 가 한다 (설정 파일과 같은 기록).
/// 내용은 폴더마다 한 번만 확인한다: 앱이 만든 것과 안전한 설정뿐이면 조용히, 아니면 사용자에게 물어서. 확인한 뒤에는 다른 사용자가 고칠 수 없는 동안 다시 묻지 않는다.
/// </para>
/// </summary>
internal static class ClaudeWorkFolder
{
    /// <param name="Open">지금 다른 사용자가 고칠 수 있는 폴더·파일</param>
    /// <param name="Unverified">지금은 아니지만 예전에 심어 뒀을 수 있어 사용자가 확인해야 하는 파일</param>
    /// <param name="UserConfig">지금 다른 사용자가 고칠 수 있는 사용자 전체 Claude 설정 (~/.claude) — 작업 폴더 설정을 읽지 않고 띄워도 읽힌다</param>
    /// <param name="NeedsReview">내용 확인이 아직 끝나지 않았는지</param>
    internal sealed record Result(List<string> Open, List<string> Unverified, List<string> UserConfig, bool NeedsReview)
    {
        /// <summary>작업 폴더의 설정·지침을 읽어도 되는가</summary>
        public bool Clean => Open.Count == 0 && Unverified.Count == 0;
    }

    private const int MaxFiles = 2000;
    private const long MaxFileBytes = 1024 * 1024;

    /// <summary>claude 가 작업 폴더와 모든 상위 폴더에서 스스로 읽는 지침</summary>
    private static readonly string[] Memory = { "CLAUDE.md", "CLAUDE.local.md", @".claude\CLAUDE.md", @".claude\rules" };

    /// <summary>믿을 수 없는 경로 목록 (비어 있으면 정상)</summary>
    public static List<string> Concerns(string dataDir, string workDir)
    {
        var r = Check(dataDir, workDir);
        return r.Open.Concat(r.Unverified).ToList();
    }

    /// <param name="overridden">NUBIS_DATA_DIR 로 정한 폴더인지 (null = 지금 설정). 기본 위치가 파일 서버로 리디렉션된 PC 는 프로필 밖이어도 느슨하게 본다</param>
    /// <param name="profileDir">사용자 프로필 폴더 (테스트용, null = 지금 사용자)</param>
    /// <param name="userConfigDir">함께 볼 사용자 전체 Claude 설정 폴더 (null 이면 보지 않음)</param>
    internal static Result Check(string dataDir, string workDir, bool? overridden = null, string? userConfigDir = null, string? profileDir = null)
    {
        var open = new List<string>();
        foreach (var dir in new[] { dataDir, workDir }) if (DataDirGuard.CanOthersWrite(dir)) open.Add(dir);
        var files = AutoLoaded(workDir, out var tooMany);
        open.AddRange(files.Where(DataDirGuard.CanOthersWrite));
        // 상위 폴더의 CLAUDE.md 도 읽는다 — D:\ 처럼 누구나 파일을 만들 수 있는 곳이면 데이터 폴더 권한과 상관없이 심을 수 있다
        for (var d = Path.GetDirectoryName(DataDirTrust.KeyOf(workDir)); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
            open.AddRange(Memory.Select(m => Path.Combine(d, m)).Where(p => (File.Exists(p) || Directory.Exists(p)) && DataDirGuard.CanOthersWrite(p)));

        var profile = profileDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var inProfile = profile.Length > 0 && Path.GetFullPath(dataDir).StartsWith(profile.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        // 프로필 밖 데이터 폴더는 열려 있었다는 기록이 없어도 한 번은 확인한다 — 기록이 생기기 전에 사용자가 직접 권한을 좁혔을 수 있다
        var unknown = !inProfile && !DataDirTrust.IsReviewed(workDir);
        var strict = DataDirTrust.NeedsReview(workDir) || (unknown && (overridden ?? AppPaths.IsOverridden));
        var unverified = new List<string>();
        if (strict)
        {
            unverified.AddRange(files.Where(f => !IsHarmless(workDir, f)));
            if (tooMany) unverified.Add(Path.Combine(workDir, ".claude"));
        }
        else if (unknown)
            unverified.AddRange(files.Where(f => IsProjectSettings(workDir, f) && RunsCode(f)));
        return new Result(Unique(open), Unique(unverified.Except(open, StringComparer.OrdinalIgnoreCase)), UserConfigConcerns(userConfigDir), strict || unknown);
    }

    private static List<string> Unique(IEnumerable<string> paths) => paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>지금 내용을 믿기로 했다고 남긴다 (다른 사용자가 고칠 수 없는 폴더일 때만 — 아니면 false)</summary>
    internal static bool Accept(string workDir) => DataDirTrust.MarkReviewed(workDir);

    /// <summary>claude 가 쓰는 사용자 전체 설정 폴더 (CLAUDE_CONFIG_DIR 또는 ~/.claude)</summary>
    internal static string UserConfigDir =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")?.Trim() is { Length: > 0 } dir ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    private static List<string> UserConfigConcerns(string? dir)
    {
        if (dir == null || !Directory.Exists(dir)) return new();
        return new[] { "", "settings.json", "settings.local.json", "CLAUDE.md", "rules", "skills", "commands", "agents" }
            .Select(n => n.Length == 0 ? dir : Path.Combine(dir, n))
            .Where(p => (File.Exists(p) || Directory.Exists(p)) && DataDirGuard.CanOthersWrite(p)).ToList();
    }

    /// <summary>
    /// claude 가 작업 폴더에서 스스로 읽는 것: CLAUDE.md · CLAUDE.local.md · .mcp.json 과 .claude 아래 모든 파일·폴더 (설정 · 훅 스크립트 · rules · skills · commands · agents).
    /// 링크·정션은 따라가지 않고 그 자체를 넣는다
    /// </summary>
    private static List<string> AutoLoaded(string workDir, out bool tooMany)
    {
        tooMany = false;
        var found = new List<string>();
        foreach (var name in new[] { "CLAUDE.md", "CLAUDE.local.md", ".mcp.json" })
            if (Path.Combine(workDir, name) is var p && (File.Exists(p) || Directory.Exists(p))) found.Add(p);
        var pending = new Stack<string>();
        pending.Push(Path.Combine(workDir, ".claude"));
        while (pending.TryPop(out var path))
        {
            if (File.Exists(path)) { found.Add(path); continue; }
            if (!Directory.Exists(path)) continue;
            if (found.Count + pending.Count > MaxFiles) { tooMany = true; break; }
            found.Add(path);
            if (IsLink(path)) continue;
            try
            {
                var entries = Directory.EnumerateFileSystemEntries(path).Take(MaxFiles + 1).ToList();
                tooMany |= entries.Count > MaxFiles;
                foreach (var e in entries) pending.Push(e);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { tooMany = true; }   // 읽을 수 없으면 믿지 않는다
        }
        return found;
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static bool IsProjectSettings(string workDir, string path) =>
        new[] { @".claude\settings.json", @".claude\settings.local.json", ".mcp.json" }.Any(n => path.Equals(Path.Combine(workDir, n), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 묻지 않고 믿어도 되는 것: 폴더 자체, 빈 파일, 앱이 만든 CLAUDE.md 그대로, 허용을 늘리지 않는 설정 파일. 나머지(지침 · 스킬 · 명령 · 훅 스크립트)는 내용으로 안전을 판단할 수 없다
    /// </summary>
    private static bool IsHarmless(string workDir, string path)
    {
        if (IsLink(path)) return false;
        if (Directory.Exists(path)) return true;
        try
        {
            var info = new FileInfo(path);
            if (info.Length == 0) return true;
            if (info.Length > MaxFileBytes) return false;
            if (path.Equals(Path.Combine(workDir, "CLAUDE.md"), StringComparison.OrdinalIgnoreCase)) return IsAppWrittenMemo(File.ReadAllText(path));
            return IsProjectSettings(workDir, path) && !GrantsAnything(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ----- 앱이 만든 CLAUDE.md -----

    /// <summary>처음 한 번 만들어 두는 CLAUDE.md. 바꾸면 이전 글의 해시를 <see cref="OldMemos"/> 에 더한다 (고치지 않은 사용자에게 경고가 뜨지 않게)</summary>
    internal const string DefaultMemo =
        "# Nubis 의 Claude 패널\n\n" +
        "이 대화는 원격 접속 클라이언트 Nubis 안에서 실행 중이다. `nubis` MCP 도구로 앱을 다룬다 (도구 사용 지침은 앱이 MCP 로 따로 전달한다).\n\n" +
        "이 파일은 사용자 메모다 — 늘 알려 줄 내용을 직접 적는다. 앱은 다시 덮어쓰지 않고, Claude 는 고칠 수 없다.\n";

    /// <summary>0.8.10 까지의 버전이 만든 CLAUDE.md 의 SHA-256 (그때의 MCP 지침이 함께 들어 있었다)</summary>
    private static readonly HashSet<string> OldMemos = new(StringComparer.Ordinal)
    {
        "1B6AEA508C0F4F8E5CE6C773A0B9F6FA46DA6E4D5C33F948C50E05BF1C127896",
        "2CE16A73EE5E1FE1BA7A3DEFC2EA6CEE7E7D11084583D676F16946E83DB86A07",
        "1CE2BDF2212FC5FBF76B91DDBA2ECE57E6F5304710C5F2D89B52AF10D630089D",
        "2BB24D108F22826C055855E86A2DDD9AC6C003768B25A085ADF5D2F2E3CF3F72",
        "F914DB50A8063EC8B23259FC7F378D799C7793A2C46BCF5AFDCFBB0EC70CC5CF",
        "AF38ACB7CC60021F98B8E1A5C5E394CD6651329AE034631F1DCD054146C88808",
        "97753EFBCF69CF5E0E64EB1806E14301FF1C5CFB364FCDABD7FA33CD81552FCB",
        "622E23A4661A22FF11F001FDF51FC72DA1B7F8BA06DE2C06A4974D0C31467FB9",
        "7412D6E572CA68523A6790D5E796472D1BD367A8BAF08486EC5D2440A1E3B785",
        "22FD5BA0EFF0A3561B23BB442D2C424C4017136EED93DA3E60DB6E480194B712",
        "A2CB3F5E4A9FD80DC208B75555C2D0C9F7FB75903DCCEC197F06271CEEB0F2AA",
        "FA6C60DD864B87B14258E93E8D282E517E6EA215F20D24C7D6A7F72E7D290681",
        "85911F546522B86CAB461842C36410121C9E4CF2EC7C079BB36DEEBBD20CA425",
    };

    internal static bool IsAppWrittenMemo(string text)
    {
        var lf = text.Replace("\r\n", "\n");
        return lf == DefaultMemo || string.IsNullOrWhiteSpace(lf) || OldMemos.Contains(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lf))));
    }

    // ----- 설정 파일 -----

    private static JsonDocument ParseJson(string path) =>
        JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

    /// <summary>묻지 않고 허용해도 아무것도 바꾸지 않는 도구: 보기 전용 도구와 이 앱의 MCP 도구 (앱이 --allowedTools 로 이미 허용하고, 위험한 것은 앱이 따로 승인받는다)</summary>
    private static bool IsViewOnlyRule(string? rule)
    {
        if (rule == null) return false;
        const string app = "mcp__" + McpServer.ServerName;
        if (rule == app || rule.StartsWith(app + "__", StringComparison.Ordinal)) return true;
        var tool = rule.IndexOf('(') is >= 0 and var i ? rule[..i] : rule;
        return tool is "Read" or "Glob" or "Grep" or "LS" or "NotebookRead" or "TodoWrite";
    }

    /// <summary>
    /// 설정 파일이 거부(deny)·확인(ask) 규칙과 보기 전용 허용 말고 다른 것을 담고 있는가: 셸·쓰기 허용, 훅, MCP 서버, 환경 변수, 권한 모드 등.
    /// 모르는 키 · 읽을 수 없음 · JSON 이 아님도 true
    /// </summary>
    internal static bool GrantsAnything(string path)
    {
        try
        {
            using var doc = ParseJson(path);
            return doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Any(p => p.Name switch
            {
                "$schema" => false,
                "hooks" or "mcpServers" => p.Value.ValueKind != JsonValueKind.Object || p.Value.EnumerateObject().Any(),
                "permissions" => p.Value.ValueKind != JsonValueKind.Object || p.Value.EnumerateObject().Any(x => x.Name switch
                {
                    "deny" or "ask" => false,
                    "allow" => x.Value.ValueKind != JsonValueKind.Array ||
                               x.Value.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String || !IsViewOnlyRule(r.GetString())),
                    _ => true,
                }),
                _ => true,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return true; }
    }

    /// <summary>
    /// 프로젝트 설정이 권한 목록 말고 다른 것(훅 · MCP 서버 · 상태 줄 명령 · 기본 권한 모드 등)을 담고 있는가.
    /// claude 가 스스로 쓰는 것은 "다시 묻지 않기" 의 permissions allow · deny · ask, /add-dir 의 additionalDirectories, 출력 스타일 이름(outputStyle)이다.
    /// 추가 폴더가 네트워크 경로면 여는 것만으로 내 계정 해시가 나갈 수 있어 걸리게 둔다. 읽을 수 없거나 JSON 이 아니면 true
    /// </summary>
    internal static bool RunsCode(string path)
    {
        try
        {
            using var doc = ParseJson(path);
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
