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
/// claude 는 상위 폴더의 지침도 읽으므로 확인은 데이터 폴더(프로필이면 공통 폴더)까지 한다 — 데이터 폴더를 통째로 옮기면 그 바로 아래에 심어 둔 것도 함께 온다.
/// 내용은 폴더마다 한 번만 확인한다: 앱이 만든 것과 안전한 설정뿐이면 조용히, 아니면 사용자에게 물어서. 확인한 뒤에는 다른 사용자가 고칠 수 없는 동안 다시 묻지 않는다.
/// </para>
/// </summary>
internal static partial class ClaudeWorkFolder
{
    /// <param name="Open">지금 다른 사용자가 고칠 수 있는 폴더·파일</param>
    /// <param name="Unverified">지금은 아니지만 예전에 심어 뒀을 수 있어 사용자가 확인해야 하는 파일</param>
    /// <param name="UserConfig">지금 다른 사용자가 고칠 수 있는 사용자 전체 Claude 설정 (~/.claude) — 작업 폴더 설정을 읽지 않고 띄워도 읽힌다</param>
    /// <param name="NeedsReview">내용 확인이 아직 끝나지 않았는지</param>
    /// <param name="Unchecked"><paramref name="UserConfig"/> 중 다른 사용자가 고칠 수 있어서가 아니라 보지 않아서 알리는 것 (<see cref="PluginFolders.Unopened"/> · <see cref="PluginFolders.TooMany"/>)</param>
    internal sealed record Result(List<string> Open, List<string> Unverified, List<string> UserConfig, bool NeedsReview, List<string> Unchecked)
    {
        /// <summary>사용자 전체 설정(<see cref="UserConfig"/>) 경고의 문구와 목록. 알릴 것이 없으면 null</summary>
        public (string Text, string Detail)? UserConfigWarning()
        {
            if (UserConfig.Count == 0) return null;
            var open = UserConfig.Except(Unchecked, StringComparer.OrdinalIgnoreCase).ToList();
            if (open.Count == 0)
                return (L.T("Claude 사용자 설정(settings.json 의 env)에 적힌 플러그인 폴더 중 아래의 것은 안전한지 확인하지 않았습니다. 네트워크에 있는 폴더는 여는 것만으로 그 서버에 내 Windows 자격 증명이 나갈 수 있어, 누가 적었든 열지 않고 늘 알립니다. settings.json 이 보이면 폴더를 너무 많이 적어 일부만 본 것입니다. 다른 사용자가 고칠 수 있다고 확인된 것은 아닙니다.\n\n시작하면 Claude 가 이 폴더의 플러그인을 내 권한으로 실행할 수 있습니다. 직접 적은 폴더일 때만 계속하세요. 직접 쓰는 공유라면 설정 파일 대신 Windows 환경 변수로 정하면 Nubis 가 권한을 확인합니다.\n\n시작할까요?"),
                    string.Join("\n", Unchecked));
            return (L.T("이 PC 의 다른 사용자가 내 계정의 Claude 설정 폴더를 고칠 수 있습니다. 거기에 심어 둔 명령이 내 권한으로 실행될 수 있고, Nubis 밖에서 쓰는 Claude 에도 적용됩니다. 폴더 권한을 먼저 고치는 것이 안전합니다.\n\n그래도 시작할까요?"),
                string.Join("\n", Unchecked.Count == 0 ? open : open.Append("").Append(L.T("열지 않아 확인하지 못한 플러그인 폴더 (settings.json 의 env):")).Concat(Unchecked)));
        }

        /// <summary>작업 폴더의 설정·지침을 읽어도 되는가</summary>
        public bool Clean => Open.Count == 0 && Unverified.Count == 0;
    }

    private const long MaxFileBytes = 1024 * 1024;

    // ClaudeGuard 도 이 목록으로 Claude 의 편집을 막는다 — 스스로 읽는 것이 늘면 여기만 고친다

    /// <summary>claude 가 작업 폴더와 모든 상위 폴더에서 스스로 읽는 지침 파일 · MCP 서버 목록</summary>
    internal static readonly string[] ParentFiles = { "CLAUDE.md", "CLAUDE.local.md", @".claude\CLAUDE.md", ".mcp.json" };

    /// <summary>작업 폴더가 홈 폴더 안이면 claude 가 홈 폴더까지만 읽는 지침 폴더 (홈 밖이면 모든 상위 폴더). 스킬은 allowed-tools 로 도구까지 허용할 수 있다</summary>
    private static readonly string[] DirsUpToHome = { @".claude\skills", @".claude\agents", @".claude\commands" };

    /// <summary>claude 가 작업 폴더와 상위 폴더에서 스스로 읽는 지침 폴더</summary>
    internal static readonly string[] ParentDirs = DirsUpToHome.Prepend(@".claude\rules").ToArray();

    /// <summary>작업 폴더 자체에서 읽는 것 (.claude 아래는 모두)</summary>
    internal static readonly string[] WorkFiles = { "CLAUDE.md", "CLAUDE.local.md", ".mcp.json" };

    /// <summary>사용자 전체 설정 폴더(<see cref="UserConfigDir"/>)에서 스스로 읽는 파일 · 폴더</summary>
    internal static readonly string[] UserFiles = { "settings.json", "settings.local.json", "CLAUDE.md" };
    internal static readonly string[] UserDirs = { "rules", "skills", "commands", "agents" };

    /// <summary>
    /// 사용자 전체 설정 폴더의 플러그인 — 켜 둔 플러그인의 훅을 시작할 때 실행한다 (CLI 2.1.331 로 확인).
    /// 저장소를 통째로 내려받은 큰 폴더라 <see cref="UserDirs"/> 와 따로 훑는다 (스킬을 볼 몫을 쓰지 않게)
    /// </summary>
    internal const string UserPlugins = "plugins";

    /// <summary>플러그인 하나의 폴더에서 훅 · MCP 서버를 정하는 파일</summary>
    private static readonly string[] PluginFiles = { @"hooks\hooks.json", @".claude-plugin\plugin.json", ".mcp.json" };

    /// <summary>플러그인 폴더를 옮기거나 더하는 환경 변수 (CLI 2.1.331 로 확인). 뒤의 둘은 ; 로 여러 폴더를 적는다</summary>
    private static readonly string[] PluginDirVariables = { "CLAUDE_CODE_PLUGIN_CACHE_DIR", "CLAUDE_CODE_PLUGIN_SEED_DIR", "CLAUDE_CODE_PLUGIN_DIRS" };

    /// <summary>사용자 설정 파일의 env 에서 받아들이는 플러그인 폴더 수 — 점검은 화면 스레드에서 돈다</summary>
    private const int MaxSettingsPluginDirs = 64;

    /// <param name="Dirs">안을 볼 폴더</param>
    /// <param name="Unopened">
    /// 사용자 설정 파일의 env 에 적힌 네트워크 경로. 규칙은 만들되 <b>열지 않고</b> 확인하지 못한 것으로 알린다: 설정 파일을 다른 사용자가 고쳤으면 여는 것만으로
    /// 그 서버에 이 PC 의 자격 증명이 나가, 경고에 "아니요" 를 골라도 늦다. 지금 권한이 닫혀 있어도 예전에 고쳐 뒀을 수 있어 늘 그렇게 한다
    /// </param>
    /// <param name="TooMany">적은 폴더가 <see cref="MaxSettingsPluginDirs"/> 를 넘어 다 보지 않은 설정 파일 (아니면 null)</param>
    internal sealed record PluginFolders(List<string> Dirs, List<string> Unopened, string? TooMany);

    /// <summary>
    /// 환경 변수(사용자 설정 파일의 env 포함)로 정한 플러그인 폴더 (없으면 빈 목록). 기본 위치(<see cref="UserPlugins"/>)를 대신하지 않고 더한다 — 영구 변수가 아니면 claude 에 넘어가지 않아 기본 위치를 쓴다.
    /// CLI 처럼 맨 앞의 ~ 는 홈 폴더, 상대 경로는 작업 폴더 기준
    /// </summary>
    /// <param name="userConfigDir">이 사용자 설정 폴더의 settings.json 의 env 에 적은 것도 더한다 — claude 가 시작할 때 환경 변수로 쓴다 (작업 폴더 설정의 env 에 적은 이 변수들은 쓰지 않는다). null 이면 환경 변수만</param>
    internal static PluginFolders EnvPluginDirs(string workDir, string? userConfigDir = null)
    {
        var dirs = ParsePluginDirs(workDir, PluginDirVariables.Select(n => (n, Environment.GetEnvironmentVariable(n) ?? "")));
        if (userConfigDir == null) return new(dirs, new(), null);
        var added = ParsePluginDirs(workDir, SettingsPluginDirs(userConfigDir)).Except(dirs, StringComparer.OrdinalIgnoreCase).ToList();
        var tooMany = added.Count > MaxSettingsPluginDirs ? Path.Combine(userConfigDir, UserFiles[0]) : null;
        var local = added.Take(MaxSettingsPluginDirs).ToLookup(IsLocal);
        return new(dirs.Concat(local[true]).ToList(), local[false].ToList(), tooMany);
    }

    /// <summary>이 PC 의 드라이브 경로인지. UNC 와 \\.\UNC\ · \\?\GLOBALROOT\ 같은 장치 경로는 모두 네트워크로 나갈 수 있는 것으로 본다</summary>
    private static bool IsLocal(string full)
    {
        var p = full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full[4..] : full;
        return p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\' && !DataDirGuard.OnNetwork(p);
    }

    private static List<string> ParsePluginDirs(string workDir, IEnumerable<(string Name, string Value)> values)
    {
        var dirs = new List<string>();
        foreach (var (name, value) in values)
        {
            foreach (var part in name == PluginDirVariables[0] ? new[] { value } : value.Split(Path.PathSeparator))
            {
                // CLI 는 CLAUDE_CODE_PLUGIN_DIRS 만 공백을 떼고 나머지는 적힌 이름 그대로 연다 (CLI 2.1.331 의 소스로 확인)
                var dir = name == PluginDirVariables[2] ? part.Trim() : part;
                if (string.IsNullOrWhiteSpace(dir)) continue;
                if (dir == "~" || dir.StartsWith("~/", StringComparison.Ordinal) || dir.StartsWith(@"~\", StringComparison.Ordinal))
                    dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + dir[1..];
                try { dirs.Add(RawPath.Exact(RawPath.Folder(dir, RawPath.Long(workDir)))); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { }   // 경로가 아닌 값 — claude 도 열지 못한다
            }
        }
        return Unique(dirs);
    }

    /// <summary>사용자 설정 파일의 env 에 적은 플러그인 폴더 변수. 읽을 수 없거나 JSON 이 아니면 claude 도 쓰지 못하므로 없는 것으로 본다</summary>
    private static List<(string Name, string Value)> SettingsPluginDirs(string userConfigDir)
    {
        var found = new List<(string, string)>();
        try
        {
            var path = Path.Combine(userConfigDir, UserFiles[0]);
            if (!DataDirGuard.CanEnter(path) || !File.Exists(path) || new FileInfo(path).Length > MaxFileBytes) return found;
            using var doc = ParseJson(path);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object) return found;
            foreach (var p in env.EnumerateObject())   // Windows 의 환경 변수 이름은 대소문자를 가리지 않는다
                if (p.Value.ValueKind == JsonValueKind.String && PluginDirVariables.FirstOrDefault(n => n.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) is { } name)
                    found.Add((name, p.Value.GetString()!));
        }
        // InvalidOperationException: 짝 없는 서로게이트가 든 문자열
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException) { }
        return found;
    }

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
        using var memo = CheckMemo.Begin();
        DataDirGuard.StartProbes(WorkFiles.Append(".claude").Select(n => Path.Combine(workDir, n))
            .Concat(userConfigDir == null ? Array.Empty<string>() : UserFiles.Concat(UserDirs).Append(UserPlugins).Select(n => Path.Combine(userConfigDir, n)).Concat(EnvPluginDirs(workDir).Dirs)));
        var pluginDirs = userConfigDir == null ? new(new(), new(), null) : EnvPluginDirs(workDir, userConfigDir);   // 설정 파일이 꺼진 공유에 있으면 기다리므로 위의 확인을 모두 시작한 뒤에
        DataDirGuard.StartProbes(pluginDirs.Dirs);
        var open = new List<string>();
        foreach (var dir in new[] { dataDir, workDir }) if (DataDirGuard.CanOthersWrite(dir)) open.Add(dir);
        // 확인을 남길 수 있는 조건(DataDirTrust.MarkReviewed)과 같은 범위 — 프로필 폴더를 쓰면 공통 폴더까지. 다르면 고를 수 없는 "읽고 시작" 을 권하게 된다
        open.AddRange(DataDirGuard.OpenPaths(workDir));
        var files = AutoLoaded(workDir, out var incomplete);
        open.AddRange(files.Where(OthersCanChange));
        var profile = profileDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool InProfile(string path) => profile.Length > 0 && (DataDirTrust.KeyOf(path) + "\\").StartsWith(profile.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        List<(string Dir, bool AboveHome)> Above(string work)
        {
            var workInProfile = InProfile(work);
            var above = new List<(string, bool)>();
            for (var d = Path.GetDirectoryName(work); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d)) above.Add((d, workInProfile && !InProfile(d)));
            return above;
        }
        var (typed, realOnly) = MergeReal(Above(DataDirTrust.KeyOf(workDir)), workDir, Above);
        var parents = typed.Select(d => LoadedFromParent(d.Dir, d.AboveHome)).ToList();
        foreach (var p in parents.Concat(realOnly.Select(d => LoadedFromParent(d.Dir, d.AboveHome))))
            open.AddRange(p.Unreadable.Concat(p.Found.Where(OthersCanChange)));

        var inProfile = InProfile(dataDir);
        // 프로필 밖 데이터 폴더는 열려 있었다는 기록이 없어도 한 번은 확인한다 — 기록이 생기기 전에 사용자가 직접 권한을 좁혔을 수 있다.
        // 프로필 안이라도 다른 곳에서 옮겨 온 폴더면 DataDirTrust 가 확인할 것으로 본다 (NoteArrival)
        var unknown = !inProfile && !DataDirTrust.IsReviewed(workDir);
        var strict = DataDirTrust.NeedsReview(workDir) || (unknown && (overridden ?? AppPaths.IsOverridden));
        var unverified = new List<string>();
        if (strict)
        {
            // 상위 폴더의 것을 앞에 둔다 — 사용자가 잘 모르는 곳이라, 작업 폴더의 긴 목록 뒤에 있으면 못 보고 지나친다.
            // 데이터 폴더 밖의 상위 폴더는 넣지 않는다 — 옮겨 온 것이 아니라 사용자가 그 자리에 둔 지침이다 (지금 열려 있으면 위의 Open 이 알린다)
            var top = ReviewTop(dataDir, workDir);
            foreach (var p in parents.Where(p => p.Dir.Length >= top.Length))
                unverified.AddRange(p.Unreadable.Concat(p.TooMany).Concat(p.Found.Where(f => !IsHarmless(p.Dir, f))));
            if (incomplete) unverified.Add(Path.Combine(workDir, ".claude"));
            unverified.AddRange(files.Where(f => !IsHarmless(workDir, f)));
        }
        else if (unknown)
            unverified.AddRange(files.Where(f => IsProjectSettings(workDir, f) && RunsCode(f)));   // 폴더 리디렉션된 기본 위치
        var exposed = Unique(UserConfigConcerns(userConfigDir).Concat(PluginDirConcerns(pluginDirs)));
        var notSeen = Unique((pluginDirs.TooMany is { } file ? pluginDirs.Unopened.Append(file) : pluginDirs.Unopened).Except(exposed, StringComparer.OrdinalIgnoreCase));
        return new Result(Unique(open), Unique(unverified.Except(open, StringComparer.OrdinalIgnoreCase)), exposed.Concat(notSeen).ToList(), strict || unknown, notSeen);
    }

    /// <summary>
    /// 링크·정션을 거친 작업 폴더면 실제 상위 폴더도 볼 것에 더한다: claude 는 작업 폴더를 실제 경로로 바꾼 뒤 그 상위 폴더를 읽는다 (CLI 2.1.331 로 확인).
    /// 실제 상위 폴더 중 적힌 경로의 상위 폴더와 같은 곳은 한 번만 보되, 어느 한쪽이라도 홈 안이면(= 스킬도 읽으면) 그렇게 본다.
    /// 홈 폴더 자체가 정션이면(C:\Users → D:\Users) claude 는 실제 경로를 홈 밖으로 보고 모든 상위 폴더의 스킬까지 읽는다 — 그래서 홈은 풀지 않고 비교한다
    /// </summary>
    /// <returns>적힌 경로의 상위 폴더, 실제 경로에만 있는 상위 폴더</returns>
    private static (List<(string Dir, bool AboveHome)> Typed, List<(string Dir, bool AboveHome)> RealOnly) MergeReal(
        List<(string Dir, bool AboveHome)> typed, string workDir, Func<string, List<(string Dir, bool AboveHome)>> above)
    {
        var realWork = RealPath(workDir);
        if (realWork.Equals(DataDirTrust.KeyOf(workDir), StringComparison.OrdinalIgnoreCase)) return (typed, new());
        var real = above(realWork);
        var typedReal = typed.Select(t => RealPath(RawPath.Exact(t.Dir))).ToList();
        bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        return (typed.Select((t, i) => (t.Dir, t.AboveHome && !real.Any(r => !r.AboveHome && Same(r.Dir, typedReal[i])))).ToList(),
            real.Where(r => !typedReal.Any(t => Same(t, r.Dir))).ToList());
    }

    /// <summary>
    /// 링크·정션·subst 드라이브를 푼 실제 경로 (폴더 · 파일). 아직 없으면 있는 상위 폴더까지만 푼다. 링크가 네트워크로 가면 열지 않고 푼다.
    /// 적힌 경로가 네트워크(UNC · 네트워크 드라이브)인데 제때 답하지 않으면 열지 않고 적힌 그대로 — 꺼진 공유를 열면 수십 초 동안 화면이 멈춘다 (그런 폴더는 점검이 따로 알린다).
    /// 끊긴 링크는 가리키는 자리의 경로다 — 거기에 새로 만들면 링크가 살아난다. 순환하는 링크는 받은 경로 그대로
    /// </summary>
    internal static string RealPath(string path)
    {
        var full = RawPath.Exact(DataDirTrust.KeyOf(path));
        var links = new List<string>();
        var end = full;
        if (NetworkLinkGuard.NetworkTarget(full, links: links, enter: p => { end = p; return true; }) is { } network) return DataDirTrust.KeyOf(network);
        end = DataDirTrust.KeyOf(end);
        if (DataDirGuard.OnNetwork(end) && !DataDirGuard.CanEnter(full)) return end;
        var real = File.Exists(full) ? RawPath.Final(full) : Path.Combine(RawPath.Final(ClaudeGuard.ExistingParent(full, out var below)), below);
        if (links.Count > 0 && DataDirTrust.KeyOf(real).Equals(full, StringComparison.OrdinalIgnoreCase))
        {
            var again = new List<string>();
            NetworkLinkGuard.NetworkTarget(end, links: again);
            return again.Count > 0 ? full : RealPath(end);   // 끝까지 풀었는데도 링크면 순환
        }
        return DataDirTrust.KeyOf(RawPath.Exact(real));
    }

    /// <summary>
    /// 내용을 확인할 상위 폴더의 끝: 이 데이터 폴더, 이번에 준비한 공통 폴더, 의심 기록이 남은 데이터 폴더 중 가장 위.
    /// 모두 작업 폴더의 상위 폴더라 길이로 위아래를 안다
    /// </summary>
    private static string ReviewTop(string dataDir, string workDir) =>
        DataDirGuard.PreparedAbove(workDir).Concat(DataDirTrust.SuspectsAbove(workDir)).Append(DataDirTrust.KeyOf(dataDir)).MinBy(d => d.Length)!;

    /// <param name="Found">claude 가 이 상위 폴더에서 읽는 파일 · 폴더</param>
    /// <param name="Unreadable">읽을 수 없는 폴더</param>
    /// <param name="TooMany">파일이 너무 많아 다 보지 못한 폴더 — 다른 사용자가 고칠 수 있다는 뜻이 아니므로 내용을 확인할 때만 알린다</param>
    private sealed record ParentItems(string Dir, List<string> Found, List<string> Unreadable, List<string> TooMany);

    /// <summary>
    /// 상위 폴더 하나에서 claude 가 읽는 것. D:\ 처럼 누구나 파일을 만들 수 있는 곳이면 데이터 폴더 권한과 상관없이 심을 수 있다.
    /// 폴더는 권한이 막혀 있어도 안의 파일만 남의 것일 수 있어 그 아래까지 본다
    /// </summary>
    /// <param name="aboveHome">홈 폴더 안에서 시작하는데 이 폴더는 홈 폴더 위인지 — claude 가 읽지 않는 폴더(<see cref="DirsUpToHome"/>)로 경고하지 않는다</param>
    private static ParentItems LoadedFromParent(string dir, bool aboveHome)
    {
        var claude = Path.Combine(dir, ".claude");
        // 홈 폴더의 .claude 는 사용자 전체 설정이다 — 작업 폴더를 읽지 않게 해도 읽히므로 여기 넣지 않고 UserConfig 가 따로 알린다
        var userConfig = Exists(claude) && string.Equals(RealPath(claude), RealPath(UserConfigDir), StringComparison.OrdinalIgnoreCase);
        var closed = !userConfig && Exists(claude) && !DataDirGuard.CanEnter(claude);   // 답하지 않는 공유로 가는 링크 — 안을 보지 않고 알린다
        List<string> Present(IEnumerable<string> names) =>
            names.Select(n => Path.Combine(dir, n)).Where(p => !((userConfig || closed) && p.StartsWith(claude + "\\", StringComparison.OrdinalIgnoreCase)) && Exists(p)).ToList();
        var found = Present(ParentFiles);
        var folders = Present(aboveHome ? ParentDirs.Except(DirsUpToHome) : ParentDirs);
        var unreadable = new List<string>();
        var tooMany = new List<string>();
        if (closed) unreadable.Add(claude);
        if (folders.Concat(found).Any(p => p.StartsWith(claude + "\\", StringComparison.OrdinalIgnoreCase))) found.Insert(0, claude);
        foreach (var folder in folders)
        {
            var w = Walk(new[] { folder });
            found.AddRange(w.Found);
            unreadable.AddRange(w.Unreadable);
            if (w.TooMany) tooMany.Add(folder);
        }
        return new ParentItems(dir, found, unreadable, tooMany);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>링크·정션은 링크 자신과 가리키는 곳(DataDirGuard.CanOthersWrite)에 더해, 링크를 바꿔치기할 수 있는지 링크가 놓인 폴더도 본다</summary>
    private static bool OthersCanChange(string path) =>
        DataDirGuard.CanOthersWrite(path) || (IsLink(path) && Path.GetDirectoryName(path) is { } parent && DataDirGuard.CanOthersWrite(RawPath.Exact(parent)));

    private static List<string> Unique(IEnumerable<string> paths) => paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>지금 내용을 믿기로 했다고 남긴다 (다른 사용자가 고칠 수 없는 폴더일 때만 — 아니면 false)</summary>
    internal static bool Accept(string workDir) => DataDirTrust.MarkReviewed(workDir);

    /// <summary>claude 가 쓰는 사용자 전체 설정 폴더 (CLAUDE_CONFIG_DIR 또는 ~/.claude)</summary>
    internal static string UserConfigDir => UserConfigDirIn(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string UserConfigDirIn(string home) => ConfigDirVariable ?? Path.Combine(home, ".claude");

    /// <summary>CLAUDE_CONFIG_DIR 이 가리키는 폴더 (없으면 null). 이름 끝의 공백을 떼지 않는다 — 떼면 옆의 다른 폴더를 점검한다</summary>
    internal static string? ConfigDirVariable
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(dir)) return null;
            return Path.IsPathFullyQualified(dir) && RawPath.IsOddName(Path.GetFileName(Path.TrimEndingDirectorySeparator(dir))) ? RawPath.Exact(RawPath.Folder(dir)) : dir;
        }
    }

    /// <summary>
    /// 사용자 전체 설정에서 지금 다른 사용자가 고칠 수 있는 것. 스킬 하나만 링크로 둔 것(skills\x → D:\shared\x)도 읽히므로 링크 안까지 본다.
    /// 파일이 너무 많아 다 보지 못한 것은 알리지 않는다 — 고칠 권한이 없어 사용자가 없앨 수 없는 경고가 된다
    /// </summary>
    private static List<string> UserConfigConcerns(string? dir)
    {
        if (dir == null) return new();
        if (!DataDirGuard.CanEnter(dir)) return new() { dir };
        if (!Directory.Exists(dir)) return new();
        var open = UserFiles.Select(n => Path.Combine(dir, n)).Prepend(dir).Where(p => Exists(p) && OthersCanChange(p)).ToList();
        var w = Walk(UserDirs.Select(n => Path.Combine(dir, n)).ToArray(), skimBulky: true);
        var plugins = Walk(new[] { Path.Combine(dir, UserPlugins) }, skimBulky: true, skillDepth: 3);   // plugins\cache\마켓\플러그인
        open.AddRange(w.Found.Concat(plugins.Found).Where(OthersCanChange));
        // 직접 둔 폴더를 읽을 수 없으면 claude 도 읽지 못한다. 링크 너머면 남의 폴더일 수 있어 알린다
        var own = RealPath(dir) + "\\";
        open.AddRange(w.Unreadable.Concat(plugins.Unreadable).Where(p => !(RealPath(p) + "\\").StartsWith(own, StringComparison.OrdinalIgnoreCase)));
        return Unique(open);
    }

    /// <summary>환경 변수로 정한 플러그인 폴더에서 지금 다른 사용자가 고칠 수 있는 것 (<see cref="UserConfigConcerns"/> 와 같은 규칙. 열지 않는 것은 부르는 쪽이 따로 알린다. 기본 플러그인 폴더의 몫을 쓰지 않게 따로 훑는다)</summary>
    private static List<string> PluginDirConcerns(PluginFolders plugins)
    {
        var closed = plugins.Dirs.Where(d => !DataDirGuard.CanEnter(d)).ToList();
        var roots = plugins.Dirs.Except(closed).Where(Directory.Exists).ToList();
        var open = closed.ToList();
        if (roots.Count == 0) return open;
        // 시작할 때 실행되는 것은 폴더가 아무리 많아도 빠지지 않게 먼저 본다
        open.AddRange(roots.SelectMany(r => PluginFiles.Select(f => Path.Combine(r, f))).Where(p => DataDirGuard.CanEnter(p) && Exists(p) && OthersCanChange(p)));
        var w = Walk(roots, skimBulky: true, skillDepth: 3, bulkyDepth: 1);
        open.AddRange(w.Found.Where(OthersCanChange));
        var own = roots.Select(r => RealPath(r).TrimEnd('\\') + "\\").ToList();
        open.AddRange(w.Unreadable.Where(p => !own.Any(o => (RealPath(p) + "\\").StartsWith(o, StringComparison.OrdinalIgnoreCase))));
        return open;
    }

    /// <summary>
    /// claude 가 작업 폴더에서 스스로 읽는 것: CLAUDE.md · CLAUDE.local.md · .mcp.json 과 .claude 아래 모든 파일·폴더 (설정 · 훅 스크립트 · rules · skills · commands · agents).
    /// 링크·정션은 그 자체와 가리키는 곳의 내용을 모두 넣는다
    /// </summary>
    /// <param name="incomplete">다 보지 못했는지 (너무 많음 · 읽을 수 없음)</param>
    private static List<string> AutoLoaded(string workDir, out bool incomplete)
    {
        var w = Walk(new[] { Path.Combine(workDir, ".claude") }, skillDepth: 2);
        incomplete = w.TooMany || w.Unreadable.Count > 0;
        return WorkFiles.Select(n => Path.Combine(workDir, n)).Where(Exists).Concat(w.Found).ToList();
    }

    private static bool IsProjectSettings(string workDir, string path) =>
        new[] { @".claude\settings.json", @".claude\settings.local.json", ".mcp.json" }.Any(n => path.Equals(Path.Combine(workDir, n), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 묻지 않고 믿어도 되는 것: 폴더 자체, 빈 파일, 앱이 만든 CLAUDE.md 그대로, 허용을 늘리지 않는 설정 파일. 나머지(지침 · 스킬 · 명령 · 훅 스크립트)는 내용으로 안전을 판단할 수 없다
    /// </summary>
    /// <param name="workDir">작업 폴더 또는 path 를 읽는 상위 폴더</param>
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
    /// 다른 사용자가 고칠 수 있었던 폴더에 쓴다. 모르는 키 · 읽을 수 없음 · JSON 이 아님도 true
    /// </summary>
    internal static bool GrantsAnything(string path) => HasUnsafe(path, ownRules: false);

    /// <summary>
    /// 권한 목록 말고 다른 것(훅 · MCP 서버 · 상태 줄 명령 · 기본 권한 모드 등)을 담고 있는가. <see cref="GrantsAnything"/> 에서 claude 가 스스로 쓰는 것만 더 봐준다:
    /// "다시 묻지 않기" 의 permissions allow, /add-dir 의 additionalDirectories, 출력 스타일 이름(outputStyle).
    /// 열려 있었다는 기록이 없는 기본 위치(파일 서버로 리디렉션)에만 쓴다 — 여기서 걸리는 것은 GrantsAnything 에서도 반드시 걸린다
    /// </summary>
    internal static bool RunsCode(string path) => HasUnsafe(path, ownRules: true);

    // 두 판단은 이 함수 하나다: 허용하는 키를 따로 적으면 한쪽만 고쳐져 빠져나갈 길이 생긴다
    private static bool HasUnsafe(string path, bool ownRules)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes) return true;
            using var doc = ParseJson(path);
            return doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Any(p => p.Name switch
            {
                "$schema" => false,
                "outputStyle" => !ownRules || p.Value.ValueKind != JsonValueKind.String,
                "hooks" or "mcpServers" => p.Value.ValueKind != JsonValueKind.Object || p.Value.EnumerateObject().Any(),
                "permissions" => p.Value.ValueKind != JsonValueKind.Object || p.Value.EnumerateObject().Any(x => x.Name switch
                {
                    "deny" or "ask" => false,
                    "allow" => x.Value.ValueKind != JsonValueKind.Array ||
                               x.Value.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String || (!ownRules && !IsViewOnlyRule(r.GetString()))),
                    "additionalDirectories" => !ownRules || !LocalFolders(x.Value),
                    _ => true,
                }),
                _ => true,
            });
        }
        // InvalidOperationException: 짝 없는 서로게이트가 든 문자열
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return true; }
    }

    /// <summary>추가 폴더가 네트워크 경로면 여는 것만으로 내 계정 해시가 나갈 수 있다</summary>
    private static bool LocalFolders(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array && list.EnumerateArray().All(d =>
            d.ValueKind == JsonValueKind.String && d.GetString()!.TrimStart() is var s && !(s.Length > 1 && s[0] is '\\' or '/' && s[1] is '\\' or '/' or '?'));
}
