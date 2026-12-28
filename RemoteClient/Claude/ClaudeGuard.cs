using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Nubis;

/// <summary>
/// Claude 패널에 넘기는 권한 거부 규칙 (claude --settings).
/// 계정·암호·키가 든 데이터 파일(hosts.json, cloud_profiles.json, vault.json)을 Claude 가 Read 도구나 셸 명령으로 읽지 못하게 하고,
/// 감사 로그·MCP 설정·이 규칙 파일은 고치지 못하게 한다.
/// 같은 Windows 계정에서 도는 프로그램이라 완전한 차단은 아니며(사용자가 다른 방법을 승인하면 우회 가능),
/// 실수나 프롬프트 주입으로 암호 파일을 건드리는 것을 막는 용도다. 암호 자체는 DPAPI 로 암호화되어 있다.
/// <para>
/// 이 규칙은 <b>2차 안전장치</b>일 뿐이다. 규칙은 단순한 부분 문자열·glob 패턴이라
/// 와일드카드(host?.json), 문자열 쪼개기('Protected'+'Data'), python 등 다른 인터프리터의 스크립트로 쉽게 돌아갈 수 있다 — 빈틈없게 만들려 하지 않는다.
/// 실제 보호는 (1) 데이터 파일 전체 DPAPI 암호화(SafeFile.WriteProtected) · (2) 원격에 영향을 주는 MCP 동작의 승인 창(ApprovalDialog) + 감사 로그 ·
/// (3) MCP 결과·로그에 비밀번호를 넣지 않는 것이다. 새 보호가 필요하면 이 규칙이 아니라 그쪽을 강화한다.
/// </para>
/// </summary>
public static class ClaudeGuard
{
    public const string FileName = "nubis-permissions.json";

    /// <summary>계정·암호가 저장되는 파일 (백업·임시 파일 포함하도록 뒤에 * 를 붙여 쓴다)</summary>
    private static readonly string[] SecretFiles = { "hosts.json", "cloud_profiles.json", "known_hosts.json", VaultStore.FileName, LoginState.FileName, K8sStore.FileName };

    /// <summary>
    /// Windows 경로를 Claude Code 권한 규칙의 절대 경로 형식으로 바꾼다. C:\Users\a → //c/Users/a,
    /// \\서버\공유\a → //서버/공유/a (폴더 리디렉션으로 %APPDATA% 가 파일 서버에 있는 PC — claude CLI 2.1.331 로 확인한 표기).
    /// 규칙으로 쓸 수 없는 경로(\\.\ 장치 경로 등)면 null.
    /// </summary>
    public static string? ToRulePath(string windowsPath)
    {
        var full = RawPath.Long(windowsPath).TrimEnd('\\');
        // \\?\C:\a · \\?\UNC\서버\공유 는 접두어를 뗀 보통 표기로
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) full = @"\\" + full[8..];
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full[4..];
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return full.Length > 2 && full[2] is not ('.' or '?' or '\\') && full.IndexOf('\\', 2) > 0 ? full.Replace('\\', '/') : null;
        if (full.Length < 2 || full[1] != ':' || !char.IsLetter(full[0])) return null;
        return "//" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
    }

    /// <summary>
    /// 이름 변경 전 데이터 폴더 (%APPDATA%\RemoteClient). 이전(AppPaths.Migrate)에 실패하면 평문 계정 파일이 남아 있을 수 있어 같이 보호한다.
    /// </summary>
    public static string LegacyDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteClient");

    /// <summary>SFTP 편집·임시 파일이 놓이는 임시 폴더 (%TEMP%\Nubis)</summary>
    internal static string TempDataDir => Path.Combine(Path.GetTempPath(), "Nubis");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint size);

    /// <summary>
    /// 같은 폴더의 다른 표기 — 긴 이름과 8.3 짧은 이름, 링크·정션을 거친 경로면 실제 경로(claude 는 작업 폴더를 실제 경로로 바꿔 쓴다). 폴더가 없거나 변환에 실패하면 그 표기는 빠진다.
    /// </summary>
    internal static IEnumerable<string> PathVariants(string path)
    {
        var list = new List<string>();
        void Add(Func<string, StringBuilder, uint, uint> f, string p)
        {
            try
            {
                var sb = new StringBuilder(1024);
                var n = f(p, sb, (uint)sb.Capacity);
                if (n > 0 && n < sb.Capacity) list.Add(sb.ToString());
            }
            catch { }
        }
        Add(GetLongPathNameW, path);
        Add(GetShortPathNameW, path);
        var real = McpHelpers.FinalPath(path);
        if (!real.Equals(path, StringComparison.OrdinalIgnoreCase) && !list.Contains(real, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(real);
            if (!real.StartsWith(@"\\", StringComparison.Ordinal)) Add(GetShortPathNameW, real);
        }
        return list;
    }

    /// <param name="dataDir">지금 쓰는 데이터 폴더 (로그인했으면 그 계정의 프로필 폴더)</param>
    /// <param name="rootDir">공통 폴더 (로그인 설정·로그인 기록, users\ 아래 다른 계정의 프로필). 생략하면 dataDir 와 같음</param>
    /// <param name="legacyDir">이름 변경 전 데이터 폴더 (보통 <see cref="LegacyDataDir"/>). 생략하면 넣지 않음</param>
    /// <param name="homeDir">사용자 홈 폴더 (테스트용, null = 지금 사용자)</param>
    public static List<string> DenyRules(string dataDir, string? rootDir = null, string? legacyDir = null, string? homeDir = null)
    {
        var rules = new List<string>();
        var root = ToRulePath(dataDir);
        var common = rootDir != null ? ToRulePath(rootDir) : null;
        if (common == root) common = null;
        var legacy = legacyDir != null ? ToRulePath(legacyDir) : null;
        if (legacy == root || legacy == common) legacy = null;
        // 같은 보호 규칙을 지금 데이터 폴더 · 공통 폴더 · 모든 계정 프로필(users\**) · 옛 데이터 폴더에 건다
        // (공통 settings.json 에는 로그인 설정이 있어, 고쳐서 로그인을 끄거나 소유자를 바꾸는 우회도 막는다)
        var bases = new List<string>();
        if (root != null) bases.Add(root);
        if (common != null) bases.Add(common);
        if ((common ?? root) is { } top) bases.Add($"{top}/users/**");
        if (legacy != null) bases.Add(legacy);
        // 같은 폴더의 8.3 짧은 이름 / 긴 이름 표기도 같이 건다 (폴더가 실제로 있을 때만 변환됨).
        // APPDATA 가 짧은 이름(C:\Users\ABCDEF~1)으로 잡혀 있으면 규칙도 짧은 이름으로만 만들어져 긴 이름 접근을 놓친다
        var dirs = new List<(string Dir, bool Users)> { (dataDir, rootDir == null) };
        if (rootDir != null) dirs.Add((rootDir, true));
        if (legacyDir != null) dirs.Add((legacyDir, false));
        foreach (var (dir, users) in dirs)
            foreach (var v in PathVariants(dir))
            {
                if (ToRulePath(v) is not { } rp) continue;
                foreach (var b in users ? new[] { rp, $"{rp}/users/**" } : new[] { rp })
                    if (!bases.Contains(b, StringComparer.OrdinalIgnoreCase)) bases.Add(b);
            }

        foreach (var f in SecretFiles)
        {
            foreach (var b in bases)
                foreach (var tool in new[] { "Read", "Edit" })   // Edit 규칙이 Write 등 모든 쓰기 도구를 막는다
                    rules.Add($"{tool}({b}/{f}*)");
            // 셸로 우회하는 것도 막는다 (파일 이름이 그대로 들어간 명령만 — 와일드카드·문자열 조합 등은 못 막는 2차 안전장치)
            rules.Add($"Bash(*{f}*)");
            rules.Add($"PowerShell(*{f}*)");
        }
        foreach (var b in bases)
        {
            rules.Add($"Edit({b}/claude_audit.log*)");
            rules.Add($"Edit({b}/error.log*)");   // 감사 로그를 쓸 수 없을 때 대신 남기는 곳
            AddWorkFolder(rules, $"{b}/claude");
            AddParentInstructions(rules, b);
            // 앱 설정은 update_settings(검증·승인)로만 — 파일을 직접 고쳐 자동 승인을 켜는 우회를 막는다
            rules.Add($"Read({b}/settings.json*)");
            rules.Add($"Edit({b}/settings.json*)");
            // 쿠버네티스 탭·kubectl 실행 동안 복호화해 둔 kubeconfig (토큰·클라이언트 키)
            rules.Add($"Read({b}/k8s-run/**)");
            rules.Add($"Edit({b}/k8s-run/**)");
        }
        // 복호화한 임시 kubeconfig 는 %LOCALAPPDATA%\Nubis\k8s-run (SecureTempFile.K8sDir) — 데이터 폴더 밖이라 따로 건다 (8.3 짧은 이름 표기 포함)
        foreach (var localBase in new[] { AppPaths.LocalDir }.Concat(PathVariants(AppPaths.LocalDir)))
            if (ToRulePath(Path.Combine(localBase, SecureTempFile.K8sDirName)) is { } k8sRun)
                foreach (var tool in new[] { "Read", "Edit" })
                    if (!rules.Contains($"{tool}({k8sRun}/**)")) rules.Add($"{tool}({k8sRun}/**)");
        // 작업 폴더 자체가 다른 곳으로 가는 링크면 위의 규칙(데이터 폴더 아래)이 닿지 않는다 — 폴더 이름도 claude 가 아닐 수 있어 실제 경로에 같은 규칙을 건다
        var realWorks = new[] { dataDir, rootDir }.OfType<string>().Select(d => Path.Combine(Path.GetFullPath(d), "claude")).Distinct(StringComparer.OrdinalIgnoreCase).Select(typedWork =>
        {
            var real = ClaudeWorkFolder.RealPath(typedWork);
            if (ToRulePath(real) is { } work && !rules.Contains($"Edit({work}/{FileName})") && !bases.Any(b => work.Equals($"{b}/claude", StringComparison.OrdinalIgnoreCase)))
            {
                AddWorkFolder(rules, work);
                AddParentInstructions(rules, work);
            }
            AddLinkTargets(rules, typedWork, ClaudeWorkFolder.WorkFiles.Append(".claude/**").Concat(ClaudeWorkFolder.ParentDirs.Select(d => d.Replace('\\', '/') + "/**")));
            return real;
        }).ToList();
        // 작업 폴더의 모든 상위 폴더에서도 지침을 읽는다 (C:\Users\나\CLAUDE.md 등) — 데이터 폴더와 그 위. 링크를 거치면 실제 경로 쪽도 (PathVariants)
        foreach (var dir in new[] { dataDir, rootDir }.OfType<string>().SelectMany(d => PathVariants(d).Prepend(Path.GetFullPath(d))).Concat(realWorks))
            for (var d = Path.GetDirectoryName(dir.TrimEnd('\\')); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
                if (ToRulePath(RawPath.Exact(d)) is { } above) AddParentInstructions(rules, above);
        // 데이터 폴더가 열려 있었다는 기록 — 지우면 심어 둔 설정·지침을 다음 실행이 의심하지 않는다. 폴더가 아직 없을 수 있어 8.3 짧은 이름은 상위 폴더로 구한다
        foreach (var dir in PathVariants(ExistingParent(DataDirTrust.StoreDir, out var below)).Select(v => Path.Combine(v, below)).Prepend(DataDirTrust.StoreDir))
            if (ToRulePath(dir) is { } trust && !rules.Contains($"Edit({trust}/**)")) rules.Add($"Edit({trust}/**)");
        rules.Add($"Bash(*{DataDirTrust.DirName}*)");
        rules.Add($"PowerShell(*{DataDirTrust.DirName}*)");
        // 감사 로그(claude_audit.log · 회전 파일 .1)와 MCP 토큰 설정을 셸로 읽거나 덮어쓰는 것도 막는다 (2차 안전장치)
        rules.Add("Bash(*claude_audit*)");
        rules.Add("PowerShell(*claude_audit*)");
        rules.Add("Bash(*mcp-config.json*)");
        rules.Add("PowerShell(*mcp-config.json*)");
        rules.Add("Bash(*k8s-run*)");
        rules.Add("PowerShell(*k8s-run*)");
        // SFTP 편집·임시 파일 폴더 (%TEMP%\Nubis) — 서버에서 내려받아 편집 중인 설정·키 파일이 놓일 수 있다
        var tempBases = new List<string>();
        if (ToRulePath(TempDataDir) is { } tempRp) tempBases.Add(tempRp);
        foreach (var v in PathVariants(Path.GetTempPath()).Select(p => Path.Combine(p, "Nubis")).Concat(PathVariants(TempDataDir)))
            if (ToRulePath(v) is { } tv && !tempBases.Contains(tv, StringComparer.OrdinalIgnoreCase))
                tempBases.Add(tv);
        foreach (var t in tempBases)
        {
            rules.Add($"Read({t}/**)");
            rules.Add($"Edit({t}/**)");
        }
        foreach (var pat in new[] { "*sftp-edit*", "*Nubis/sftp*", @"*Nubis\sftp*" })
        {
            rules.Add($"Bash({pat})");
            rules.Add($"PowerShell({pat})");
        }
        // 사용자 전역 Claude Code 설정도 고치지 못하게 한다 — 작업 폴더의 .claude\ 를 막아도 ~/.claude/settings*.json 에 hook·allow 규칙을,
        // ~/.claude.json 에 프로젝트별 allowedTools · mcpServers 를 써 넣으면 같은 우회가 된다 (Edit 도구만 해당, claude 자체 저장은 영향 없음)
        foreach (var f in GlobalClaudeSettings) rules.Add($"Edit({f})");
        // 전역 설정 폴더나 그 안의 파일·폴더가 링크(dotfiles 저장소 등)면 실제 경로에도
        var home = homeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // 점검한 뒤 시간이 지났으면 공유의 응답을 다시 묻는다 — 한꺼번에 시작해, 꺼진 공유가 여러 개여도 한 번만 기다린다
        var claudeWork = Path.Combine(Path.GetFullPath(dataDir), "claude");
        DataDirGuard.StartProbes(ClaudeWorkFolder.EnvPluginDirs(claudeWork).Dirs.Append(ClaudeWorkFolder.UserConfigDirIn(home)));
        if (home.Length > 0) AddLinkTargets(rules, home, GlobalClaudeSettings.Select(f => f[2..]));
        // CLAUDE_CONFIG_DIR 을 쓰면 전역 설정이 ~/.claude 가 아니라 그 폴더에 있다 (claude 는 이 앱의 환경 변수를 물려받는다)
        if (ClaudeConfigDirRule() is { } cfgDir)
        {
            foreach (var f in UserConfigRules.Append(".claude.json"))
                rules.Add($"Edit({cfgDir}/{f})");
            AddLinkTargets(rules, ClaudeWorkFolder.UserConfigDir, UserConfigRules.Append(".claude.json"));
        }
        // 환경 변수(사용자 설정의 env 포함)로 옮긴 플러그인 폴더 — 훅을 고치면 다음에 시작할 때 실행된다. 드라이브 전체(D:\)는 막지 않는다 (점검이 알린다)
        var pluginDirs = ClaudeWorkFolder.EnvPluginDirs(claudeWork, ClaudeWorkFolder.UserConfigDirIn(home));
        DataDirGuard.StartProbes(pluginDirs.Dirs);
        foreach (var (dir, mayOpen) in pluginDirs.Dirs.Select(d => (d, true)).Concat(pluginDirs.Unopened.Select(d => (d, false))))
        {
            if (Path.GetDirectoryName(dir) is not { Length: > 0 } parent || ToRulePath(dir) is not { } plugins) continue;
            if ($"Edit({plugins}/**)" is var rule && !rules.Contains(rule)) rules.Add(rule);
            if (mayOpen) AddLinkTargets(rules, parent, new[] { Path.GetFileName(dir) + "/**" });
            // 열지 않는 네트워크 드라이브(Z:\)는 연결된 공유의 이름으로도 — 이름은 이 PC 가 안다
            else if (DataDirGuard.ShareOf(dir) is { } share && ToRulePath(share) is { } unc && $"Edit({unc}/**)" is var shareRule && !rules.Contains(shareRule)) rules.Add(shareRule);
        }
        // 셸로 앱 settings.json 을 고치는 것도 막는다 — Nubis 경로가 들어간 명령 · 작업 폴더(<data>\claude)에서 본 상위 폴더만 (2차 안전장치)
        foreach (var pat in new[] { "*Nubis*settings.json*", "*../settings.json*", @"*..\settings.json*" })
        {
            rules.Add($"Bash({pat})");
            rules.Add($"PowerShell({pat})");
        }
        // 저장된 암호 복호화(DPAPI) 시도 — 키워드가 그대로 들어간 명령만 막는다 (2차 안전장치, 우회 가능)
        foreach (var kw in new[] { "ProtectedData", "CryptUnprotectData", "ProtectedPassword", "ProtectedSecret", "ProtectedClientSecret", "ProtectedKey", "ProtectedPassphrase", "ProtectedKubeconfig", "AutoApproveReadOnly", "OwnerKey", "AllowedAccounts" })
        {
            rules.Add($"Bash(*{kw}*)");
            rules.Add($"PowerShell(*{kw}*)");
        }
        return rules;
    }

    /// <summary>사용자 전역 설정 폴더 안에서 claude 가 스스로 읽는 것 (ClaudeWorkFolder 와 같은 목록)</summary>
    private static readonly string[] UserConfigRules = ClaudeWorkFolder.UserFiles.Concat(ClaudeWorkFolder.UserDirs.Append(ClaudeWorkFolder.UserPlugins).Select(d => d + "/**")).ToArray();

    /// <summary>사용자 전역 Claude Code 설정·지침 (권한 규칙의 ~/ 표기 — 홈 폴더 기준)</summary>
    internal static readonly string[] GlobalClaudeSettings = UserConfigRules.Select(f => "~/.claude/" + f).Append("~/.claude.json").ToArray();

    /// <summary>Claude 작업 폴더 하나에 거는 규칙 (적힌 경로와 실제 경로가 같은 목록을 쓴다)</summary>
    private static void AddWorkFolder(List<string> rules, string work)
    {
        rules.Add($"Read({work}/mcp-config.json)");
        rules.Add($"Edit({work}/mcp-config.json)");
        rules.Add($"Read({work}/mcp-config.json.*)");   // 바꿔 끼우기 전 임시 파일 (McpServer.WriteClientConfig)
        rules.Add($"Edit({work}/{FileName})");
        rules.Add($"Edit({work}/{ActiveContextFile})");
        // claude 는 작업 폴더(<data>\claude\)의 프로젝트 설정(.claude\settings*.json · .mcp.json)도 읽는다.
        // 한 번 편집을 승인받아 hook·allow 규칙을 써 넣으면 이 규칙들을 우회할 수 있으므로 고치지 못하게 한다.
        // CLAUDE.md 등은 실행할 때마다 지침으로 읽힌다 — 서버 출력에 속은 Claude 가 여기 써 두면 다음 대화에도 남는다. 사용자가 손으로 고치는 것은 영향 없음
        rules.Add($"Edit({work}/.claude/**)");
        foreach (var f in ClaudeWorkFolder.WorkFiles) rules.Add($"Edit({work}/{f})");
    }

    /// <summary>
    /// dir 아래의 항목(이름 또는 "폴더/**")이 링크를 거치면 실제 경로에도 Edit 거부를 건다. 폴더면 바로 아래의 링크도 본다 —
    /// 스킬 하나만 링크로 두는 것(skills/x → ~/dev/x)이 흔하다. 더 깊은 곳의 링크는 보지 않는다
    /// </summary>
    private static void AddLinkTargets(List<string> rules, string dir, IEnumerable<string> items)
    {
        const string all = "/**";
        void Add(string typed, bool folder)
        {
            var real = ClaudeWorkFolder.RealPath(typed);
            if (!real.Equals(typed, StringComparison.OrdinalIgnoreCase) && ToRulePath(real) is { } path
                && $"Edit({path}{(folder ? all : "")})" is var rule && !rules.Contains(rule)) rules.Add(rule);
        }
        foreach (var item in items)
        {
            var folder = item.EndsWith(all, StringComparison.Ordinal);
            var typed = RawPath.Long(Path.Combine(dir, folder ? item[..^all.Length] : item));
            Add(typed, folder);
            if (!folder || !DataDirGuard.CanEnter(typed)) continue;
            try
            {
                foreach (var e in new DirectoryInfo(typed).EnumerateFileSystemInfos().Where(e => (e.Attributes & FileAttributes.ReparsePoint) != 0).Take(MaxLinks))
                    Add(RawPath.Child(typed, e.Name), (e.Attributes & FileAttributes.Directory) != 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // 폴더가 없음 · 읽을 수 없음
        }
    }

    /// <summary>폴더 하나에서 규칙을 만들 링크 수 (클라우드 폴더는 모든 파일이 재분석 지점이다)</summary>
    private const int MaxLinks = 500;

    /// <summary>폴더 하나에서 claude 가 작업 폴더의 상위 폴더로서 스스로 읽는 지침 (ClaudeWorkFolder 가 점검하는 것과 같은 목록)</summary>
    private static void AddParentInstructions(List<string> rules, string folderRule)
    {
        foreach (var f in ClaudeWorkFolder.ParentFiles.Concat(ClaudeWorkFolder.ParentDirs.Select(d => d + "/**")))
            if ($"Edit({folderRule}/{f.Replace('\\', '/')})" is var rule && !rules.Contains(rule)) rules.Add(rule);
    }

    /// <summary>path 자신이나 있는 가장 가까운 상위 폴더와, 거기서부터의 나머지 경로</summary>
    internal static string ExistingParent(string path, out string below)
    {
        var full = RawPath.Exact(Path.TrimEndingDirectorySeparator(RawPath.Long(path)));   // 조각마다 잘라 물어도 같은 이름을 보게
        var d = full;
        while (!Directory.Exists(d) && Path.GetDirectoryName(d) is { Length: > 0 } up) d = up;
        below = Path.GetRelativePath(d, full);
        if (below == ".") below = "";
        return d;
    }

    /// <summary>CLAUDE_CONFIG_DIR 환경 변수가 가리키는 폴더의 규칙 경로 (없거나 잘못된 경로면 null)</summary>
    private static string? ClaudeConfigDirRule()
    {
        var dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")?.Trim();
        if (string.IsNullOrEmpty(dir)) return null;
        try { return ToRulePath(dir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>앱이 현재 탭 정보를 써 두는 파일 (claude 작업 폴더 안)</summary>
    public const string ActiveContextFile = "active-session.txt";

    /// <summary>
    /// UserPromptSubmit hook 명령: 현재 탭 정보 파일을 출력한다 (출력이 사용자 메시지에 덧붙는 맥락이 된다).
    /// hook 을 bash·cmd·PowerShell 어느 셸이 실행해도 같게 동작하도록 powershell.exe 를 직접 부르고,
    /// 경로는 슬래시로 바꿔 백슬래시 이스케이프 문제를 피한다. 한글이 깨지지 않게 UTF-8 로 출력.
    /// </summary>
    public static string ContextHookCommand(string contextFile)
    {
        var p = Path.GetFullPath(contextFile).Replace('\\', '/');
        // PowerShell 은 U+2018 · U+2019 · U+201A · U+201B 도 작은따옴표로 취급한다 — 공용 인용으로 모두 두 번 (경로가 인용을 벗어나 명령이 되지 않게)
        var q = PowerShellQuote.Single(p);
        var script = $"[Console]::OutputEncoding=[Text.Encoding]::UTF8; if (Test-Path -LiteralPath {q}) {{ Get-Content -Raw -Encoding UTF8 -LiteralPath {q} }}";
        // 경로에 셸이 해석하는 문자($ ` " % ! — bash 큰따옴표 안의 변수·명령 치환, cmd 의 %변수%·!변수!)가 있으면
        // 이스케이프 대신 -EncodedCommand(UTF-16LE base64: 영숫자와 + / = 만)로 넘겨 어느 셸이 실행해도 그대로 전달되게 한다
        if (p.Any(ch => ch is '$' or '`' or '"' or '%' or '!' || char.IsControl(ch) || (ch != '\'' && PowerShellQuote.IsSingleQuote(ch))))
            return "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
                   Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"";
    }

    /// <exception cref="IOException">데이터 폴더를 규칙 경로로 바꿀 수 없음 — 계정 파일 보호 없이 claude 를 띄우지 않게 부르는 쪽이 멈춘다</exception>
    public static string BuildSettingsJson(string dataDir, string? contextFile = null, string? rootDir = null, string? legacyDir = null)
    {
        foreach (var dir in new[] { dataDir, rootDir })
            if (dir != null && ToRulePath(dir) == null) throw new IOException(L.F("이 데이터 폴더에는 접근 차단 규칙을 만들 수 없습니다: {0}", dir));
        var deny = DenyRules(dataDir, rootDir, legacyDir);
        object settings = contextFile == null
            ? new { permissions = new { deny } }
            : new
            {
                permissions = new { deny },
                hooks = new
                {
                    UserPromptSubmit = new[]
                    {
                        new { hooks = new[] { new { type = "command", command = ContextHookCommand(contextFile), timeout = 10 } } },
                    },
                },
            };
        return JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
    }
}
