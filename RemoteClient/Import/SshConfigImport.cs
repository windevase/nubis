using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Nubis;

/// <summary>
/// OpenSSH 클라이언트 설정(~/.ssh/config, ssh_config(5)) 가져오기.
/// Host 블록의 구체적인 별칭마다 서버 한 대를 만든다. 값은 OpenSSH 와 같이 "파일 순서상 처음 얻은 값"을 쓰므로
/// 뒤쪽의 Host * 같은 와일드카드 블록은 앞에서 정하지 않은 값의 기본값이 된다.
/// Match 블록은 평가하지 않고 건너뛴다. 키 파일(IdentityFile)은 가져오지 않고 경로만 메모에 남긴다.
/// </summary>
public static class SshConfigImport
{
    /// <summary>Include 중첩 한도 (자기 자신을 다시 포함하는 순환도 여기서 끊긴다)</summary>
    public const int MaxIncludeDepth = 8;
    /// <summary>Include 로 파일을 읽는 전체 횟수 한도 (서로 포함하는 glob 의 경로 폭증 방지)</summary>
    public const int MaxIncludeReads = 1000;
    /// <summary>Include 평가(비와일드카드 포함) 전체 횟수 한도</summary>
    public const int MaxIncludeEvaluations = 10_000;

    /// <summary>Include 의 * ? 를 펼칠 때 훑는 항목(파일·폴더) 수 한도 — "Include C:\*\*\*" 가 디스크 전체를 훑지 않게 (파싱 한 번 전체)</summary>
    public const int MaxGlobEntries = 20000;
    /// <summary>Include 의 * ? 를 펼치는 데 쓸 수 있는 전체 시간(밀리초, 파싱 한 번 전체)</summary>
    public const int MaxGlobMilliseconds = 5000;
    /// <summary>설정 파일 한 개의 최대 크기 (2MB)</summary>
    public const long MaxConfigFileBytes = 2 * 1024 * 1024;
    /// <summary>파싱 전체에서 읽을 수 있는 설정 텍스트 누적 길이 한도 (8M자)</summary>
    public const int MaxTotalChars = 8 * 1024 * 1024;
    /// <summary>가져올 최대 호스트(별칭) 수</summary>
    public const int MaxHosts = 10_000;
    /// <summary>Host 패턴 매칭 전체 단계(문자 비교 포함) 예산 한도 (별칭 × 와일드카드·부정 블록 폭주 방지)</summary>
    public const int MaxPatternChecks = 10_000_000;
    /// <summary>HostName 토큰(%h 등) 확장 후 최대 길이 (IsValidAddress 는 253자 초과를 거부)</summary>
    private const int MaxExpandedHostNameLength = 1024;
    /// <summary>호스트당 메모에 기록할 최대 IdentityFile 개수</summary>
    private const int MaxIdentityFilesPerHost = 16;

    /// <summary>테스트용: 이 스레드에서 glob 항목 수 한도를 낮춘다 (파일 2만 개를 만들지 않고 한도 동작을 확인)</summary>
    [ThreadStatic] internal static int? TestGlobEntryLimit;

    private const string GroupName = "SSH config";

    /// <summary>%USERPROFILE%\.ssh\config</summary>
    public static string DefaultPath => Path.Combine(SshDir, "config");

    private static string SshDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    /// <summary>
    /// 설정 텍스트를 읽는다. Include 의 상대 경로는 baseDir(없으면 ~/.ssh) 기준.
    /// blockPath: Include 로 읽을 파일 검사 (막을 이유를 돌려주면 건너뜀) — Claude(MCP) 가 넘긴 내용이 Include 로
    /// Nubis 데이터 폴더·개인키 등을 읽지 못하게 할 때 쓴다
    /// readFile: Include 파일 읽기 함수 (테스트·샌드박스용, null 이면 File.ReadAllText)
    /// sourcePath: 원본 파일 경로(있으면 깊이 0 순환 감지 집합에 미리 등록하고 파일 이름을 소스로 사용)
    /// </summary>
    public static ImportResult Parse(string content, string? baseDir = null, Func<string, string?>? blockPath = null, Func<string, string>? readFile = null, string? sourcePath = null)
    {
        var st = new State(baseDir ?? SshDir)
        {
            BlockPath = WithNetworkBlock(blockPath, baseDir ?? SshDir),
            ReadFile = readFile,
        };
        var text = content ?? "";
        if (text.Length > MaxTotalChars)
        {
            st.TotalCharLimitWarned = true;
            st.Warnings.Add(L.F("설정 전체 크기가 한도({0}자)를 넘어 나머지는 건너뛰었습니다.", MaxTotalChars));
            return Build(st);
        }
        st.TotalChars = text.Length;
        var sourceName = "config";
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            st.Reading.Add(CanonicalKey(sourcePath, st));
            var fn = Path.GetFileName(sourcePath);
            if (!string.IsNullOrEmpty(fn)) sourceName = fn;
        }
        ParseText(text, sourceName, 0, st);
        return Build(st);
    }

    /// <summary>설정 파일을 읽는다. Include 의 상대 경로는 이 파일이 있는 폴더(보통 ~/.ssh) 기준</summary>
    public static ImportResult ParseFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 찾을 수 없습니다: {0}", path));
            return r;
        }
        var trimmed = path.Trim();
        if (McpHelpers.IsDevicePathPrefix(trimmed))
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 읽을 수 없습니다: {0} ({1})", trimmed, L.T("네트워크·장치 경로는 따라 읽지 않습니다.")));
            return r;
        }
        string full;
        try { full = Path.GetFullPath(trimmed); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 찾을 수 없습니다: {0}", path));
            return r;
        }
        if (McpHelpers.IsDevicePathPrefix(full))
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 읽을 수 없습니다: {0} ({1})", full, L.T("네트워크·장치 경로는 따라 읽지 않습니다.")));
            return r;
        }

        byte[] bytes;
        string? finalPath;
        try
        {
            bytes = ImportText.ReadCappedBytes(full, MaxConfigFileBytes, blockUncTarget: true, out finalPath);
        }
        catch (InvalidDataException)
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("설정 파일이 너무 커서 건너뛰었습니다 (2MB 이하): {0}", full));
            return r;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 찾을 수 없습니다: {0}", full));
            return r;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 읽을 수 없습니다: {0} ({1})", full, ex.Message));
            return r;
        }
        if (string.IsNullOrEmpty(finalPath) || !Path.IsPathFullyQualified(finalPath) || McpHelpers.IsDevicePathPrefix(finalPath))
        {
            var r = ImportResult.Empty();
            r.Warnings.Add(L.F("파일을 읽을 수 없습니다: {0} ({1})", full, L.T("네트워크·장치 경로는 따라 읽지 않습니다.")));
            return r;
        }
        var baseDir = Path.GetDirectoryName(finalPath) ?? SshDir;
        var st = new State(baseDir) { BlockPath = WithNetworkBlock(null, baseDir) };
        var text = ImportText.Decode(bytes);
        if (text.Length > MaxTotalChars)
        {
            st.TotalCharLimitWarned = true;
            st.Warnings.Add(L.F("설정 전체 크기가 한도({0}자)를 넘어 나머지는 건너뛰었습니다.", MaxTotalChars));
            return Build(st);
        }
        st.TotalChars = text.Length;
        st.Reading.Add(finalPath);
        ParseText(text, Path.GetFileName(finalPath), 0, st);
        return Build(st);
    }

    private static string CanonicalKey(string file, State? st = null)
    {
        var trimmed = file.Trim();
        if (st != null && st.CanonicalCache.TryGetValue(trimmed, out var cached)) return cached;
        string key;
        try { key = McpHelpers.FinalPath(Path.GetFullPath(trimmed)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { key = trimmed; }
        if (st != null)
        {
            if (st.CanonicalCache.Count >= 4096) st.CanonicalCache.Clear();
            st.CanonicalCache[trimmed] = key;
        }
        return key;
    }

    /// <summary>
    /// Include 대상이 네트워크(UNC)·장치 경로(\??\ 포함)·네트워크로 이어지는 링크면 건너뛴다 — 설정 파일 안의 "Include \\서버\공유\x" 로 이 PC 가
    /// Windows 자격 증명(NTLM)으로 외부 SMB 서버에 접속하지 않게. 설정 파일 자신이 있는 폴더(baseDir) 아래는 예외 (사용자가 직접 고른 위치).
    /// extra 가 있으면 그 검사도 함께 한다
    /// </summary>
    internal static Func<string, string?> WithNetworkBlock(Func<string, string?>? extra, string baseDir) => path =>
    {
        var t = path.Trim();
        if (IsNonUncDevicePrefix(t))
            return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
        if (Path.IsPathRooted(t) && !Path.IsPathFullyQualified(t))
            return L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요.");
        if (McpImport.IsUncLike(t))
        {
            var allowed = false;
            if (McpImport.IsUncLike(baseDir) && !IsNonUncDevicePrefix(baseDir))
            {
                try { allowed = IsSameOrUnder(Path.GetFullPath(t), Path.GetFullPath(baseDir)); }
                catch { allowed = false; }
            }
            if (!allowed) return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
        }
        try
        {
            var full = Path.GetFullPath(t);
            if (IsNonUncDevicePrefix(full))
                return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            if (McpImport.IsUncLike(full))
            {
                var allowed = false;
                if (McpImport.IsUncLike(baseDir) && !IsNonUncDevicePrefix(baseDir))
                {
                    try { allowed = IsSameOrUnder(full, Path.GetFullPath(baseDir)); }
                    catch { allowed = false; }
                }
                if (!allowed) return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            }
            string? allowedUncRoot = null;
            if (McpImport.IsUncLike(baseDir) && !IsNonUncDevicePrefix(baseDir))
            {
                try
                {
                    var b = Path.GetFullPath(baseDir);
                    if (McpImport.IsUncLike(b) && !IsNonUncDevicePrefix(b)) allowedUncRoot = b;
                }
                catch { allowedUncRoot = null; }
            }
            if (!McpHelpers.TryResolveLocalLinks(full, out var resolved, out var rawTarget, allowedUncRoot))
                return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            if (rawTarget != null)
            {
                if (IsNonUncDevicePrefix(rawTarget))
                    return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
                if (McpImport.IsUncLike(rawTarget))
                {
                    var allowed = false;
                    if (McpImport.IsUncLike(baseDir) && !IsNonUncDevicePrefix(baseDir))
                    {
                        try
                        {
                            var rawFull = Path.GetFullPath(rawTarget);
                            allowed = !IsNonUncDevicePrefix(rawFull) && McpImport.IsUncLike(rawFull) && IsSameOrUnder(rawFull, Path.GetFullPath(baseDir));
                            rawTarget = rawFull;
                        }
                        catch { allowed = false; }
                    }
                    if (!allowed) return L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다.");
                }
                else return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            }
            var final = rawTarget != null ? rawTarget : McpHelpers.FinalPath(resolved);
            if (IsNonUncDevicePrefix(final))
                return L.T("네트워크·장치 경로는 따라 읽지 않습니다.");
            if (McpImport.IsUncLike(final))
            {
                var allowed = false;
                if (McpImport.IsUncLike(baseDir) && !IsNonUncDevicePrefix(baseDir))
                {
                    try
                    {
                        var bFull = Path.GetFullPath(baseDir);
                        allowed = IsSameOrUnder(final, bFull) || (rawTarget == null && IsSameOrUnder(final, McpHelpers.FinalPath(bFull)));
                    }
                    catch { allowed = false; }
                }
                if (!allowed) return L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다.");
            }
        }
        catch { return L.T("네트워크·장치 경로는 따라 읽지 않습니다."); }
        return extra?.Invoke(path);
    };

    private static bool IsNonUncDevicePrefix(string s)
    {
        static bool Sep(char c) => c is '\\' or '/';
        return s.Length >= 4 && Sep(s[3]) &&
               (Sep(s[0]) && Sep(s[1]) && s[2] is '?' or '.' || Sep(s[0]) && s[1] == '?' && s[2] == '?');
    }

    private static bool IsSameOrUnder(string candidate, string root)
    {
        var c = candidate.TrimEnd('\\', '/');
        var r = root.TrimEnd('\\', '/');
        return r.Length > 0 && (c.Equals(r, StringComparison.OrdinalIgnoreCase)
            || c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    // ───────────── 파싱 ─────────────

    private sealed class Block
    {
        /// <summary>null = 첫 Host 앞의 전역 설정 (모든 호스트에 적용)</summary>
        public List<string>? Patterns;
        /// <summary>Match 블록 — 내용을 적용하지 않는다</summary>
        public bool Ignored;
        public readonly List<KeyValuePair<string, List<string>>> Options = new();
    }

    private sealed class State
    {
        public State(string baseDir)
        {
            BaseDir = baseDir;
            Current = new Block();
            Blocks.Add(Current);
        }
        public readonly string BaseDir;
        public readonly List<Block> Blocks = new();
        public readonly List<string> Warnings = new();
        public Block Current;
        public bool MatchWarned;
        public Func<string, string?>? BlockPath;
        public Func<string, string>? ReadFile;
        /// <summary>지금 읽고 있는 파일들 (Include 사슬) — 자기 자신을 다시 포함하면 끊는다.
        /// 깊이 한도만으로는 "Include conf.d/*" 를 서로 포함하는 파일 N개가 N^8 번 읽혀 멈춘 것처럼 된다</summary>
        public readonly HashSet<string> Reading = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>순환으로 건너뛴 파일 (경고는 파일마다 한 번)</summary>
        public readonly HashSet<string> CycleWarned = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Include 평가(비와일드카드 포함) 전체 횟수</summary>
        public int IncludeEvaluations;
        /// <summary>Include 로 읽은 파일 수 (같은 파일을 여러 번 읽은 것도 셈)</summary>
        public int IncludeReads;
        public bool IncludeLimitWarned;
        /// <summary>glob 으로 훑은 항목 수 · 경과 시간 (파싱 전체 예산 — MaxGlobEntries · MaxGlobMilliseconds)</summary>
        public int GlobVisited;
        public System.Diagnostics.Stopwatch? GlobWatch;
        public bool GlobLimitWarned;
        /// <summary>파싱 한 번 동안 같은 경로에 대한 BlockPath · CanonicalKey 중복 Win32 호출 방지 (한도 4096, 초과 시 초기화)</summary>
        public readonly Dictionary<string, string?> BlockCache = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> CanonicalCache = new(StringComparer.OrdinalIgnoreCase);
        public string? CheckPath(string path)
        {
            if (BlockPath == null) return null;
            var key = path.Trim();
            if (BlockCache.TryGetValue(key, out var cached)) return cached;
            var res = BlockPath(key);
            if (BlockCache.Count >= 4096) BlockCache.Clear();
            BlockCache[key] = res;
            return res;
        }
        /// <summary>파싱 전체에서 읽은 문자 수 누적 (MaxTotalChars 한도)</summary>
        public long TotalChars;
        public bool TotalCharLimitWarned;
        public bool PatternLimitWarned;
    }

    private static void ParseText(string text, string source, int depth, State st)
    {
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            // 첫 줄의 BOM 제거
            if (line[0] == '﻿') { line = line.Substring(1).Trim(); if (line.Length == 0 || line[0] == '#') continue; }

            if (!SplitLine(line, out var key, out var args))
            {
                st.Warnings.Add(L.F("{0} {1}번째 줄: 따옴표가 닫히지 않아 건너뛰었습니다.", source, i + 1));
                continue;
            }
            if (key.Length == 0) continue;

            switch (key.ToLowerInvariant())
            {
                case "host":
                    st.Current = new Block { Patterns = args };
                    st.Blocks.Add(st.Current);
                    break;
                case "match":
                    if (!st.MatchWarned)
                    {
                        st.MatchWarned = true;
                        st.Warnings.Add(L.T("Match 블록은 지원하지 않아 건너뛰었습니다."));
                    }
                    st.Current = new Block { Ignored = true };
                    st.Blocks.Add(st.Current);
                    break;
                case "include":
                    if (st.Current.Ignored) break;
                    foreach (var a in args) Include(a, depth, st);
                    break;
                default:
                    st.Current.Options.Add(new KeyValuePair<string, List<string>>(key.ToLowerInvariant(), args));
                    break;
            }
        }
    }

    /// <summary>Include 한 항목 처리 — 포함된 파일의 내용은 그 자리에 들어간 것처럼 읽는다</summary>
    private static void Include(string arg, int depth, State st)
    {
        // 읽기/평가 한도를 이미 넘었으면 남은 Include 는 폴더를 다시 훑지 않고 넘긴다 (경고는 한 번 남김)
        if (st.IncludeLimitWarned) return;
        st.GlobWatch ??= System.Diagnostics.Stopwatch.StartNew();
        if (++st.IncludeEvaluations > MaxIncludeEvaluations || st.GlobWatch.ElapsedMilliseconds > MaxGlobMilliseconds)
        {
            st.IncludeLimitWarned = true;
            st.Warnings.Add(L.F("Include 평가가 한도({0}회 또는 {1}초)를 넘어 나머지는 건너뛰었습니다.", MaxIncludeEvaluations, MaxGlobMilliseconds / 1000));
            return;
        }
        if (depth + 1 > MaxIncludeDepth)
        {
            st.Warnings.Add(L.F("Include 가 너무 깊게 중첩되어 건너뛰었습니다: {0}", arg));
            return;
        }

        var path = ExpandHome(arg);
        if (!Path.IsPathRooted(path)) path = Path.Combine(st.BaseDir, path);
        // 파일 존재 확인(네트워크 경로면 접속이 일어남)보다 먼저 검사
        if (st.CheckPath(path) is { } blocked)
        {
            st.Warnings.Add(L.F("Include 파일을 건너뛰었습니다: {0} ({1})", path, blocked));
            return;
        }

        List<string> files;
        if (HasWildcard(path))
            files = Glob(path, st); // 일치하는 파일이 없어도 OpenSSH 처럼 조용히 넘어간다 (빈 conf.d 등)
        else if (File.Exists(path))
            files = new List<string> { path };
        else
        {
            st.Warnings.Add(L.F("Include 파일을 찾을 수 없습니다: {0}", path));
            return;
        }

        foreach (var file in files)
        {
            if (st.CheckPath(file) is { } why)
            {
                st.Warnings.Add(L.F("Include 파일을 건너뛰었습니다: {0} ({1})", file, why));
                continue;
            }
            string key;
            string text;
            if (st.ReadFile != null)
            {
                key = CanonicalKey(file, st);
                if (st.Reading.Contains(key))
                {
                    if (st.CycleWarned.Add(key)) st.Warnings.Add(L.F("Include 가 자기 자신을 다시 포함해 건너뛰었습니다: {0}", file));
                    continue;
                }
                // 순환이 아니어도 서로 glob 으로 포함하는 파일이 많으면 경로 수가 폭증한다 — 전체 읽기 횟수로 끊는다
                if (++st.IncludeReads > MaxIncludeReads)
                {
                    if (!st.IncludeLimitWarned)
                    {
                        st.IncludeLimitWarned = true;
                        st.Warnings.Add(L.F("Include 로 읽을 파일이 {0}개를 넘어 나머지는 건너뛰었습니다.", MaxIncludeReads));
                    }
                    return;
                }
                try
                {
                    text = st.ReadFile(file);
                    if (text.Length > MaxConfigFileBytes)
                    {
                        st.Warnings.Add(L.F("Include 파일이 너무 커서 건너뛰었습니다 (2MB 이하): {0}", file));
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    st.Warnings.Add(L.F("파일을 읽을 수 없습니다: {0} ({1})", file, ex.Message));
                    continue;
                }
            }
            else
            {
                var preKey = CanonicalKey(file, st);
                if (st.Reading.Contains(preKey))
                {
                    if (st.CycleWarned.Add(preKey)) st.Warnings.Add(L.F("Include 가 자기 자신을 다시 포함해 건너뛰었습니다: {0}", file));
                    continue;
                }
                if (++st.IncludeReads > MaxIncludeReads)
                {
                    if (!st.IncludeLimitWarned)
                    {
                        st.IncludeLimitWarned = true;
                        st.Warnings.Add(L.F("Include 로 읽을 파일이 {0}개를 넘어 나머지는 건너뛰었습니다.", MaxIncludeReads));
                    }
                    return;
                }
                string? incFinalPath;
                try
                {
                    try
                    {
                        text = ImportText.Decode(ImportText.ReadCappedBytes(file, MaxConfigFileBytes, blockUncTarget: true, out incFinalPath));
                    }
                    catch (InvalidDataException)
                    {
                        st.Warnings.Add(L.F("Include 파일이 너무 커서 건너뛰었습니다 (2MB 이하): {0}", file));
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    st.Warnings.Add(L.F("파일을 읽을 수 없습니다: {0} ({1})", file, ex.Message));
                    continue;
                }
                if (string.IsNullOrEmpty(incFinalPath) || !Path.IsPathFullyQualified(incFinalPath) || McpHelpers.IsDevicePathPrefix(incFinalPath))
                {
                    st.Warnings.Add(L.F("Include 파일을 건너뛰었습니다: {0} ({1})", file, L.T("네트워크·장치 경로는 따라 읽지 않습니다.")));
                    continue;
                }
                if (!string.Equals(incFinalPath, file, StringComparison.OrdinalIgnoreCase) && st.CheckPath(incFinalPath) is { } finalWhy)
                {
                    st.Warnings.Add(L.F("Include 파일을 건너뛰었습니다: {0} ({1})", file, finalWhy));
                    continue;
                }
                key = incFinalPath;
                if (st.Reading.Contains(key))
                {
                    if (st.CycleWarned.Add(key)) st.Warnings.Add(L.F("Include 가 자기 자신을 다시 포함해 건너뛰었습니다: {0}", file));
                    continue;
                }
            }
            if (st.TotalChars + text.Length > MaxTotalChars)
            {
                st.IncludeLimitWarned = true;
                if (!st.TotalCharLimitWarned)
                {
                    st.TotalCharLimitWarned = true;
                    st.Warnings.Add(L.F("설정 전체 크기가 한도({0}자)를 넘어 나머지는 건너뛰었습니다.", MaxTotalChars));
                }
                return;
            }
            st.TotalChars += text.Length;
            var outer = st.Current;
            st.Reading.Add(key);
            try { ParseText(text, Path.GetFileName(file), depth + 1, st); }
            finally { st.Reading.Remove(key); }
            // 포함된 파일 안에서 Host/Match 가 바뀌었으면, Include 뒤의 줄은 원래 블록에 이어서 적용한다
            if (!ReferenceEquals(st.Current, outer))
            {
                st.Current = new Block { Patterns = outer.Patterns, Ignored = outer.Ignored };
                st.Blocks.Add(st.Current);
            }
        }
    }

    private static string ExpandHome(string p)
    {
        if (p == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p.Substring(2));
        return p;
    }

    private static bool HasWildcard(string s) => s.IndexOf('*') >= 0 || s.IndexOf('?') >= 0;

    /// <summary>
    /// 경로 조각마다 * ? 를 펼친다. 결과는 파일만, 조각 안에서는 이름순.
    /// 훑는 항목 수(MaxGlobEntries)·경과 시간(MaxGlobMilliseconds)이 한도를 넘으면 경고를 남기고 중단 (빈 결과)
    /// </summary>
    private static List<string> Glob(string path, State st)
    {
        if (st.GlobLimitWarned) return new List<string>();
        st.GlobWatch ??= System.Diagnostics.Stopwatch.StartNew();
        string root;
        try { root = Path.GetPathRoot(path) ?? ""; }
        catch (ArgumentException) { return new List<string>(); }
        var rest = path.Substring(root.Length);
        var segments = rest.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);

        var current = new List<string> { root };
        for (int i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            var next = new List<string>();
            foreach (var dir in current)
            {
                if (!HasWildcard(seg))
                {
                    next.Add(Path.Combine(dir, seg));
                    continue;
                }
                if (GlobOver(st)) return new List<string>();
                if (st.CheckPath(dir) != null) continue;
                if (!Directory.Exists(dir)) continue;
                var names = new List<string>();
                try
                {
                    foreach (var e in Directory.EnumerateFileSystemEntries(dir))
                    {
                        if (GlobOver(st)) return new List<string>();
                        var n = Path.GetFileName(e);
                        // glob 과 같이 점으로 시작하는 이름은 패턴도 점으로 시작할 때만
                        if (n.Length > 0 && (n[0] != '.' || seg[0] == '.') && WildcardMatch(seg, n)) names.Add(n);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                names.Sort(StringComparer.Ordinal);
                foreach (var n in names) next.Add(Path.Combine(dir, n));
            }
            current = next;
            if (current.Count == 0) break;
        }
        var files = new List<string>();
        foreach (var c in current)
        {
            if (GlobOver(st)) return new List<string>();
            if (st.CheckPath(c) != null) continue;
            if (File.Exists(c)) files.Add(c);
        }
        return files;
    }

    /// <summary>항목 하나를 훑을 때마다 부른다 — 한도를 넘으면 경고(한 번)를 남기고 true</summary>
    private static bool GlobOver(State st)
    {
        if (st.GlobLimitWarned) return true;
        if (++st.GlobVisited <= (TestGlobEntryLimit ?? MaxGlobEntries) && st.GlobWatch!.ElapsedMilliseconds <= MaxGlobMilliseconds) return false;
        st.GlobLimitWarned = true;
        st.Warnings.Add(L.F("Include 의 * ? 를 펼치다 항목 {0}개 또는 {1}초 한도를 넘어 나머지 와일드카드 Include 는 건너뛰었습니다. 더 좁은 경로를 쓰세요.",
            MaxGlobEntries, MaxGlobMilliseconds / 1000));
        return true;
    }

    /// <summary>
    /// "키 값..." 또는 "키=값..." 한 줄을 나눈다. 값은 공백으로 나뉘고 " ' 따옴표로 묶을 수 있다 (OpenSSH argv_split 과 같은 규칙).
    /// 따옴표가 닫히지 않으면 false.
    /// </summary>
    internal static bool SplitLine(string line, out string key, out List<string> args)
    {
        args = new List<string>();
        int i = 0;
        while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '=') i++;
        key = line.Substring(0, i);

        // 키 뒤의 공백과 "=" 하나 (앞뒤 공백 허용)
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        if (i < line.Length && line[i] == '=')
        {
            i++;
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        }
        return SplitArgs(line.Substring(i), args);
    }

    private static bool SplitArgs(string s, List<string> args)
    {
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            // 따옴표 밖에서 # 로 시작하는 토큰부터는 주석
            if (s[i] == '#') break;

            var sb = new StringBuilder();
            char quote = '\0';
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (quote == '\0' && char.IsWhiteSpace(c)) break;
                // 역슬래시는 따옴표·역슬래시(·따옴표 밖의 공백) 앞에서만 이스케이프 — Windows 경로는 그대로 둔다
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    if (n == '"' || n == '\'' || n == '\\' || (quote == '\0' && char.IsWhiteSpace(n)))
                    {
                        sb.Append(n);
                        i++;
                        continue;
                    }
                }
                if (quote == '\0' && (c == '"' || c == '\'')) { quote = c; continue; }
                if (quote != '\0' && c == quote) { quote = '\0'; continue; }
                sb.Append(c);
            }
            if (quote != '\0') return false;
            args.Add(sb.ToString());
        }
        return true;
    }

    // ───────────── 결과 만들기 ─────────────

    private static ImportResult Build(State st)
    {
        var result = new ImportResult(new List<ImportedHost>(), st.Warnings);

        // 구체적인 별칭 (와일드카드·부정 패턴 제외), 처음 나온 순서, 대소문자 무시 중복 제거
        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hostLimitHit = false;
        foreach (var b in st.Blocks)
        {
            if (b.Ignored || b.Patterns == null) continue;
            foreach (var p in b.Patterns)
            {
                if (p.Length == 0 || HasWildcard(p) || p.IndexOf('!') >= 0) continue;
                if (!seen.Add(p)) continue;
                if (aliases.Count >= MaxHosts) { hostLimitHit = true; continue; }
                aliases.Add(p);
            }
        }
        if (hostLimitHit)
            st.Warnings.Add(L.F("호스트가 {0}개를 넘어 나머지는 가져오지 않았습니다.", MaxHosts));

        long patternBudget = MaxPatternChecks;
        var index = new BlockIndex(st.Blocks);
        foreach (var alias in aliases)
        {
            if (patternBudget < 0) break;
            var host = Resolve(alias, st, index, ref patternBudget);
            if (host != null) result.Hosts.Add(host);
        }
        return result;
    }

    /// <summary>
    /// 별칭에 적용될 수 있는 블록 색인 — 별칭 수 × 블록 수를 모두 비교하지 않게.
    /// 와일드카드·부정(!) 패턴이 있거나 전역(Host 앞) 블록은 항상 후보, 그 밖의 블록은 패턴(소문자) → 블록 번호 사전으로 찾는다.
    /// 후보는 블록 번호(파일 순서)로 합쳐 돌려주므로 "파일 순서상 처음 얻은 값이 이긴다" 는 의미는 그대로다
    /// </summary>
    private sealed class BlockIndex
    {
        private readonly List<Block> _blocks;
        private readonly Dictionary<string, List<int>> _exact = new(StringComparer.Ordinal);
        private readonly List<int> _always = new();

        public BlockIndex(List<Block> blocks)
        {
            _blocks = blocks;
            for (int i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                if (b.Ignored) continue;
                if (b.Patterns == null || b.Patterns.Any(p => HasWildcard(p) || p.IndexOf('!') >= 0)) { _always.Add(i); continue; }
                foreach (var p in b.Patterns)
                {
                    if (p.Length == 0) continue;
                    var key = p.ToLowerInvariant();
                    if (!_exact.TryGetValue(key, out var list)) _exact[key] = list = new List<int>();
                    if (list.Count == 0 || list[^1] != i) list.Add(i);
                }
            }
        }

        /// <summary>alias 에 적용될 수 있는 블록을 파일 순서대로</summary>
        public IEnumerable<Block> Candidates(string alias)
        {
            _exact.TryGetValue(alias.ToLowerInvariant(), out var hit);
            if (hit == null) { foreach (var i in _always) yield return _blocks[i]; yield break; }
            int a = 0, h = 0;
            while (a < _always.Count || h < hit.Count)
            {
                int next;
                if (h >= hit.Count || (a < _always.Count && _always[a] < hit[h])) next = _always[a++];
                else next = hit[h++];
                yield return _blocks[next];
            }
        }
    }

    /// <summary>별칭에 적용되는 블록을 파일 순서대로 돌며 키마다 처음 얻은 값을 쓴다 (IdentityFile 은 모두 모은다)</summary>
    private static ImportedHost? Resolve(string alias, State st, BlockIndex index, ref long patternBudget)
    {
        var first = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var identities = new List<string>();
        var identitySet = new HashSet<string>(StringComparer.Ordinal);
        int extraIdentities = 0;
        string? proxyKey = null; // ProxyJump 와 ProxyCommand 중 먼저 나온 쪽 (OpenSSH 에서 둘은 서로 배타)
        List<string>? proxyArgs = null;

        foreach (var b in index.Candidates(alias))
        {
            if (b.Ignored) continue;
            if (b.Patterns != null && !HostMatches(alias, b.Patterns, ref patternBudget))
            {
                if (patternBudget < 0)
                {
                    WarnPatternLimit(st);
                    return null;
                }
                continue;
            }
            foreach (var opt in b.Options)
            {
                if (--patternBudget < 0)
                {
                    WarnPatternLimit(st);
                    return null;
                }
                if (opt.Value.Count == 0) continue;
                switch (opt.Key)
                {
                    case "identityfile":
                        var rawId = opt.Value[0];
                        var idFile = rawId.Length > ImportMerge.MaxMetadataLength ? rawId.Substring(0, ImportMerge.MaxMetadataLength) : rawId;
                        if (identitySet.Add(idFile))
                        {
                            if (identities.Count < MaxIdentityFilesPerHost) identities.Add(idFile);
                            else extraIdentities++;
                        }
                        break;
                    case "proxyjump":
                    case "proxycommand":
                        if (proxyKey == null) { proxyKey = opt.Key; proxyArgs = opt.Value; }
                        break;
                    default:
                        if (!first.ContainsKey(opt.Key)) first[opt.Key] = opt.Value;
                        break;
                }
            }
        }

        string address = alias;
        if (first.TryGetValue("hostname", out var hn) && hn[0].Length > 0)
            address = ExpandHostToken(hn[0], alias);

        int? port = null;
        if (first.TryGetValue("port", out var pv))
        {
            if (int.TryParse(pv[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p)
                && p >= 1 && p <= 65535)
                port = p;
            else
                st.Warnings.Add(L.F("{0}: 포트 값이 올바르지 않아 무시했습니다: {1}", Truncate(alias, 253), Truncate(pv[0], 80)));
        }

        string? user = first.TryGetValue("user", out var uv) && uv[0].Length > 0 ? uv[0] : null;

        string? jump = null;
        if (proxyKey == "proxyjump" && proxyArgs != null)
        {
            var hopSb = new StringBuilder();
            bool sawComma = false;
            bool multiHop = false;
            foreach (var part in proxyArgs)
            {
                if (!sawComma)
                {
                    int comma = part.IndexOf(',');
                    if (comma >= 0)
                    {
                        if (hopSb.Length < MaxExpandedHostNameLength)
                            hopSb.Append(part, 0, Math.Min(comma, MaxExpandedHostNameLength - hopSb.Length));
                        sawComma = true;
                        for (int i = comma + 1; i < part.Length; i++)
                        {
                            if (!char.IsWhiteSpace(part[i]) && part[i] != ',') { multiHop = true; break; }
                        }
                        if (multiHop) break;
                    }
                    else if (hopSb.Length < MaxExpandedHostNameLength)
                    {
                        hopSb.Append(part, 0, Math.Min(part.Length, MaxExpandedHostNameLength - hopSb.Length));
                    }
                }
                else
                {
                    for (int i = 0; i < part.Length; i++)
                    {
                        if (!char.IsWhiteSpace(part[i]) && part[i] != ',') { multiHop = true; break; }
                    }
                    if (multiHop) break;
                }
            }
            var hop = hopSb.ToString().Trim();
            if (hop.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)) hop = hop[6..].TrimEnd('/');
            if (hop.Length > 0 && !hop.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                jump = hop;
                // Nubis 의 점프 서버는 한 단계뿐 — 첫 번째(이 PC 에서 바로 닿는) 점프 서버만 쓴다
                if (multiHop)
                    st.Warnings.Add(L.F("{0}: 다단계 ProxyJump 는 첫 번째 점프 서버만 가져왔습니다.", Truncate(alias, 253)));
            }
        }
        else if (proxyKey == "proxycommand" && proxyArgs != null
                 && !(proxyArgs.Count == 1 && proxyArgs[0].Equals("none", StringComparison.OrdinalIgnoreCase)))
        {
            st.Warnings.Add(L.F("{0}: ProxyCommand 는 지원하지 않아 점프 서버 없이 가져옵니다.", Truncate(alias, 253)));
        }

        string? note = null;
        if (identities.Count > 0)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < identities.Count && sb.Length < ImportMerge.MaxMetadataLength; i++)
            {
                if (i > 0) sb.Append("; ");
                sb.Append("IdentityFile: ");
                sb.Append(identities[i]);
            }
            if (extraIdentities > 0 && sb.Length < ImportMerge.MaxMetadataLength)
                sb.Append("; ... (+").Append(extraIdentities).Append(')');
            if (sb.Length > ImportMerge.MaxMetadataLength) sb.Length = ImportMerge.MaxMetadataLength;
            note = sb.ToString();
        }

        return new ImportedHost
        {
            Name = alias,
            Address = address,
            Port = port,
            Protocol = Nubis.Protocol.Ssh,
            Group = GroupName,
            Username = user,
            JumpHost = jump,
            Note = note,
        };
    }

    private static void WarnPatternLimit(State st)
    {
        if (st.PatternLimitWarned) return;
        st.PatternLimitWarned = true;
        st.Warnings.Add(L.F("Host 패턴 비교가 {0}회를 넘어 나머지 호스트 해석을 중단했습니다.", MaxPatternChecks));
    }

    private static string Truncate(string s, int max) =>
        s.Length > max ? s.Substring(0, max) + "…" : s;

    /// <summary>HostName 의 %h(별칭) · %% 치환. 다른 토큰은 그대로 둔다 (출력은 MaxExpandedHostNameLength 자로 제한)</summary>
    private static string ExpandHostToken(string value, string alias)
    {
        if (value.AsSpan(0, Math.Min(value.Length, MaxExpandedHostNameLength)).IndexOf('%') < 0)
            return value.Length > MaxExpandedHostNameLength ? value.Substring(0, MaxExpandedHostNameLength) : value;
        var sb = new StringBuilder(Math.Min(value.Length, MaxExpandedHostNameLength));
        for (int i = 0; i < value.Length && sb.Length < MaxExpandedHostNameLength; i++)
        {
            char c = value[i];
            if (c == '%' && i + 1 < value.Length)
            {
                char n = value[i + 1];
                if (n == 'h')
                {
                    int remain = MaxExpandedHostNameLength - sb.Length;
                    if (remain > 0) sb.Append(alias, 0, Math.Min(alias.Length, remain));
                    i++;
                    continue;
                }
                if (n == '%') { sb.Append('%'); i++; continue; }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Host 패턴 목록 일치: 긍정 패턴 하나 이상 일치 + 부정(!) 패턴은 하나도 일치하지 않아야 한다</summary>
    internal static bool HostMatches(string host, IEnumerable<string> patterns)
    {
        long budget = long.MaxValue;
        return HostMatches(host, patterns, ref budget);
    }

    internal static bool HostMatches(string host, IEnumerable<string> patterns, ref long patternBudget)
    {
        bool matched = false;
        var hostSpan = host.AsSpan();
        foreach (var raw in patterns)
        {
            if (raw.Length == 0) continue;
            if (--patternBudget < 0) return false;
            bool negate = raw[0] == '!';
            var pat = negate ? raw.AsSpan(1) : raw.AsSpan();
            if (!WildcardMatch(pat, hostSpan, ref patternBudget))
            {
                if (patternBudget < 0) return false;
                continue;
            }
            if (negate) return false;
            matched = true;
        }
        return matched;
    }

    /// <summary>* (0자 이상) · ? (한 글자) 와일드카드, 대소문자 무시</summary>
    internal static bool WildcardMatch(string pattern, string text) =>
        WildcardMatch(pattern.AsSpan(), text.AsSpan());

    internal static bool WildcardMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        long budget = long.MaxValue;
        return WildcardMatch(pattern, text, ref budget);
    }

    internal static bool WildcardMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text, ref long patternBudget)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (--patternBudget < 0) return false;
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
            {
                p++; t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*')
        {
            if (--patternBudget < 0) return false;
            p++;
        }
        return p == pattern.Length;
    }
}
