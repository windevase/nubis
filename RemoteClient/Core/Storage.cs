using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nubis;

public static class AppPaths
{
    public const string AppName = "Nubis";
    private const string LegacyName = "RemoteClient";   // 이름 변경 전 데이터 폴더

    // 주의: 이 필드는 RootDir 초기화(Migrate)가 쓰므로 반드시 RootDir 보다 위에 선언한다 — 정적 필드 초기화는 선언 순서대로라
    // 아래쪽에 두면 Migrate 시점에 null 이라 예전 폴더의 평문 정리가 예외로 삼켜져 전혀 동작하지 않았다.
    /// <summary>예전 폴더에서 복사해 온 계정·서버 목록 파일 (평문이면 새 폴더에서 암호화한 뒤 예전 평문을 지운다)</summary>
    internal static readonly string[] MigratedSecretFiles = { "hosts.json", "cloud_profiles.json", "known_hosts.json", "vault.json", "login.json" };

    /// <summary>NUBIS_DATA_DIR 환경변수로 데이터 폴더를 바꿀 수 있다 (포터블 실행·테스트용)</summary>
    private static readonly string? OverrideDir = Environment.GetEnvironmentVariable("NUBIS_DATA_DIR") is { Length: > 0 } d
        ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(d)) : null;

    /// <summary>공통 데이터 폴더 (%APPDATA%\Nubis): 언어·로그인 설정(settings.json), 마지막 로그인 기록, 계정별 프로필(users\)</summary>
    public static string RootDir { get; } = Ensure(OverrideDir ?? Migrate(Environment.SpecialFolder.ApplicationData));

    /// <summary>
    /// 지금 쓰는 데이터 폴더 (호스트·Vault·클라우드 프로필·known_hosts·Claude 작업 폴더·감사 로그).
    /// 로그인을 쓰지 않으면 RootDir, 로그인하면 그 계정의 프로필 폴더 (앱 시작 때 한 번 정한다).
    /// </summary>
    public static string DataDir { get; private set; } = RootDir;

    /// <summary>계정별 프로필 폴더들의 위치</summary>
    public static string UsersDir => Path.Combine(RootDir, "users");

    public static bool UsingProfile => !string.Equals(DataDir, RootDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>앱 시작 때 로그인한 계정의 프로필 폴더로 바꾼다 (메인 창을 열기 전에)</summary>
    public static void UseDataDir(string dir) => DataDir = Ensure(Path.GetFullPath(dir));

    public static string WebViewDir { get; } = OverrideDir != null
        ? Path.Combine(OverrideDir, "WebView2")
        : Path.Combine(Migrate(Environment.SpecialFolder.LocalApplicationData), "WebView2");

    /// <summary>
    /// 이 PC 에만 두는 데이터 폴더 (%LOCALAPPDATA%\Nubis — 로밍·폴더 리디렉션 안 됨): 복호화한 임시 kubeconfig(k8s-run) 등 평문 임시 파일.
    /// NUBIS_DATA_DIR 를 쓰면 그 폴더 (테스트·포터블이 사용자 폴더를 건드리지 않게)
    /// </summary>
    public static string LocalDir { get; } = OverrideDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);

    public static string HostsFile => Path.Combine(DataDir, "hosts.json");
    public static string KnownHostsFile => Path.Combine(DataDir, "known_hosts.json");

    /// <summary>NUBIS_DATA_DIR 로 폴더를 바꿨는지 (그 폴더만 권한을 좁힌다 — DataDirGuard)</summary>
    internal static bool IsOverridden => OverrideDir != null;

    private static string Ensure(string dir)
    {
        try
        {
            if (OverrideDir != null) DataDirGuard.Prepare(dir);
            else DataDirGuard.PrepareDefault(dir);   // 열려 있던 NUBIS_DATA_DIR 폴더에서 기본 위치로 옮겨 온 것이거나, 정션으로 프로필 밖에 둔 것일 수 있다
            Directory.CreateDirectory(dir);
            // 다른 PC 나 다시 설치하기 전의 Windows 에서 권한을 좁힌 폴더는 열 수 없다 — 빈 목록으로 시작해 아무것도 저장하지 못하는 대신 이유를 알린다
            if (OverrideDir != null) _ = Directory.EnumerateFileSystemEntries(dir).Any();
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new DataDirUnavailableException(dir, ex);   // 어느 폴더가 문제인지 시작 오류 창에 보이게 (App.UserMessage)
        }
    }

    /// <summary>
    /// %APPDATA%\RemoteClient → %APPDATA%\Nubis 이전. 폴더째 옮기고, 옮기지 못했으면(사용 중 등)
    /// 새 폴더에 없는 파일만 복사한다 (다음 실행에서도 빠진 파일이 있으면 다시 시도).
    /// </summary>
    private static string Migrate(Environment.SpecialFolder root)
    {
        var baseDir = Environment.GetFolderPath(root);
        var dir = Path.Combine(baseDir, AppName);
        var legacy = Path.Combine(baseDir, LegacyName);
        try
        {
            if (!Directory.Exists(dir) && Directory.Exists(legacy)) Directory.Move(legacy, dir);
        }
        catch { }
        try
        {
            if (Directory.Exists(legacy)) MigrateFiles(legacy, dir);
        }
        catch { }
        return dir;
    }

    /// <summary>
    /// 예전 폴더(legacy)의 파일 중 새 폴더(dir)에 없는 것을 복사하고, 복사가 끝난 평문 계정·서버 목록 파일을 지운다.
    /// 경로를 인자로 받아 정적 초기화 순서와 무관하게 테스트할 수 있다.
    /// </summary>
    internal static void MigrateFiles(string legacy, string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(legacy))
        {
            var target = Path.Combine(dir, Path.GetFileName(f));
            try
            {
                // login.json(과 .bak)은 복사·암호화하지 않고 예전 파일만 지운다 — 평문 로그인 파일을 새 폴더에서 암호화하면
                // LoginState.Load 의 "평문은 거부" 검사를 우회해 읽히게 된다 (예전 설정으로 다시 로그인하면 된다)
                if (IsLegacyLoginFile(f)) { File.Delete(f); continue; }
                if (!File.Exists(target)) File.Copy(f, target);
                RemoveMigratedPlaintext(f, target);
            }
            catch { /* 이 파일은 다음 실행에서 다시 시도 */ }
        }
        NoteLegacyLeftovers(legacy);
    }

    private static bool IsLegacyLoginFile(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return name is "login.json" or "login.json.bak";
    }

    // 예전 폴더에 평문으로 남은 계정·서버 목록 파일 (Migrate 가 정적 초기화 중에 채운다 — 초기값을 주지 않는다: 필드 초기화가 다시 비우지 않게)
    private static List<string>? _legacyLeftovers;

    private static void NoteLegacyLeftovers(string legacyDir)
    {
        var left = FindPlaintextLeftovers(legacyDir);
        if (left.Count == 0) return;
        (_legacyLeftovers ??= new List<string>()).AddRange(left);
    }

    /// <summary>
    /// 예전 폴더(legacyDir)에 남은 평문 계정·서버 목록 파일 (hosts.json 등과 그 .bak). 이미 암호화된 파일은 제외.
    /// </summary>
    internal static List<string> FindPlaintextLeftovers(string legacyDir)
    {
        var found = new List<string>();
        foreach (var name in MigratedSecretFiles)
            foreach (var f in new[] { name, name + ".bak" })
            {
                var path = Path.Combine(legacyDir, f);
                try
                {
                    if (File.Exists(path) && !SafeFile.IsProtected(File.ReadAllBytes(path))) found.Add(path);
                }
                catch { found.Add(path); }   // 읽지 못한 파일은 평문이 아니라고 단정할 수 없다
            }
        return found;
    }

    /// <summary>
    /// 앱 시작 때(언어를 정한 뒤) 부른다: 예전 폴더에 평문 서버 목록·계정 파일이 지워지지 않고 남았으면 시작 경고에 올린다.
    /// 정적 초기화 중에는 아직 화면 언어가 정해지지 않아 여기서 문구를 만든다.
    /// </summary>
    public static void ReportLegacyLeftovers()
    {
        var left = _legacyLeftovers;
        if (left == null || left.Count == 0) return;
        _legacyLeftovers = null;
        lock (SafeFile.LoadWarnings)
            SafeFile.LoadWarnings.Add(L.F("예전 폴더에 평문으로 저장된 서버·계정 파일이 남아 있습니다 (자동으로 지우지 못함):\n{0}\n\n다른 프로그램이 쓰고 있지 않은지 확인하고 Nubis 를 다시 시작하면 다시 정리합니다. 그래도 남으면 직접 지우세요.",
                string.Join("\n", left)));
    }

    /// <summary>
    /// 복사가 끝난 예전 폴더의 평문 데이터 파일을 지운다 (복사 대체 경로가 평문 hosts.json 등을 남기던 문제).
    /// 새 폴더의 파일을 암호화하고, 다시 풀어 예전 파일과 내용이 똑같은 것을 확인한 경우에만 지운다 —
    /// 그 사이 새 폴더 파일이 바뀌었거나 이미 암호화된 예전 파일, 목록에 없는 파일은 건드리지 않는다.
    /// </summary>
    internal static void RemoveMigratedPlaintext(string legacyFile, string target)
    {
        // 직전 저장본(.bak) 평문도 같은 방식으로 (hosts.json.bak 등 — 서버 목록·계정 이름이 그대로 들어 있다)
        var legacyName = Path.GetFileName(legacyFile).ToLowerInvariant();
        if (legacyName.EndsWith(".bak", StringComparison.Ordinal)) legacyName = legacyName[..^4];
        if (Array.IndexOf(MigratedSecretFiles, legacyName) < 0) return;
        if (!File.Exists(legacyFile) || !File.Exists(target)) return;
        var legacyBytes = File.ReadAllBytes(legacyFile);
        if (SafeFile.IsProtected(legacyBytes)) return;
        var legacyText = Encoding.UTF8.GetString(legacyBytes).TrimStart('﻿');
        var targetBytes = File.ReadAllBytes(target);
        if (!SafeFile.IsProtected(targetBytes))
        {
            var targetText = Encoding.UTF8.GetString(targetBytes).TrimStart('﻿');
            if (targetText != legacyText) return;
            SafeFile.WriteProtected(target, targetText, keepBackup: false);
            targetBytes = File.ReadAllBytes(target);
        }
        if (!SafeFile.IsProtected(targetBytes) || SafeFile.UnprotectBytes(targetBytes) != legacyText) return;
        File.Delete(legacyFile);
    }
}

/// <summary>설정 파일 안전 저장/읽기: 임시 파일에 쓴 뒤 교체, 읽기 실패 시 원본 보관 후 경고</summary>
public static class SafeFile
{
    /// <summary>시작할 때 사용자에게 보여줄 읽기 실패 경고</summary>
    public static List<string> LoadWarnings { get; } = new();

    public static void WriteAtomic(string path, string content) =>
        WriteDurable(path, new UTF8Encoding(false).GetBytes(content), keepBackup: true);

    /// <summary>직전 저장본 (읽지 못하면 이 파일로 복구)</summary>
    public static string BackupPath(string path) => path + ".bak";

    /// <summary>
    /// 임시 파일에 쓰고 디스크까지 내린(Flush) 뒤 원본과 바꾼다. 쓰는 도중 전원이 꺼져도 0바이트 원본이 남지 않게.
    /// keepBackup 이면 바뀌기 전 원본을 .bak 으로 남긴다 (File.Replace). 원본이 없거나 Replace 를 못 쓰는 환경이면 Move
    /// </summary>
    internal static void WriteDurable(string path, byte[] bytes, bool keepBackup)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        try
        {
            const int attempts = 3;
            const int retryDelayMs = 60;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (keepBackup && File.Exists(path))
                    {
                        try
                        {
                            File.Replace(tmp, path, BackupPath(path), ignoreMetadataErrors: true);
                            return;
                        }
                        catch (IOException) { /* 아래 Move 로 (Replace 가 실패해도 tmp 는 남아 있다) */ }
                        catch (UnauthorizedAccessException) { }
                        catch (PlatformNotSupportedException) { }
                    }
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < attempts && (ex is IOException or UnauthorizedAccessException))
                {
                    System.Threading.Thread.Sleep(retryDelayMs);
                }
            }
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    // ----- 파일 전체 암호화 (DPAPI CurrentUser) -----
    // 서버 목록·IP·계정 이름까지 숨긴다. 파일 앞에 표식을 두고, 표식이 없으면 예전 평문 파일로 읽는다(다음 저장 때 암호화).

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("NUBIS-DPAPI1\n");
    private static readonly byte[] FileEntropy = Encoding.UTF8.GetBytes("Nubis.DataFile.v1");

    public static bool IsProtected(byte[] bytes) => bytes.AsSpan().StartsWith(Magic);

    public static byte[] ProtectBytes(string content) =>
        [.. Magic, .. ProtectedData.Protect(Encoding.UTF8.GetBytes(content), FileEntropy, DataProtectionScope.CurrentUser)];

    /// <summary>암호화된 파일이면 풀고, 예전 평문이면 그대로. 다른 PC·계정에서 만든 파일이면 CryptographicException</summary>
    public static string UnprotectBytes(byte[] bytes) =>
        IsProtected(bytes)
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes[Magic.Length..], FileEntropy, DataProtectionScope.CurrentUser))
            : Encoding.UTF8.GetString(bytes).TrimStart('﻿');

    /// <param name="keepBackup">false = 직전 원본을 .bak 으로 남기지 않는다 (평문 → 암호화 변환처럼 예전 내용을 남기면 안 될 때)</param>
    public static void WriteProtected(string path, string content, bool keepBackup = true) =>
        WriteDurable(path, ProtectBytes(content), keepBackup);

    /// <summary>
    /// 직전 저장본(.bak)을 지금 저장한 내용으로 바꾼다 — 지운 계정·비밀번호가 .bak 에 남아 있다가 복구로 되살아나지 않게.
    /// 지우지 않고 바꾸므로 원본이 손상됐을 때 되돌릴 사본은 그대로 있다. 저장에 성공한 뒤 부른다 (실패해도 예외 없음, 다음 저장 때 바뀐다)
    /// </summary>
    internal static void ReplaceBackup(string path, string content)
    {
        try { WriteDurable(BackupPath(path), ProtectBytes(content), keepBackup: false); }
        catch (Exception ex) { ErrorLog.Write($"{Path.GetFileName(BackupPath(path))} 에서 지운 비밀값을 정리하지 못함: {ex.Message.Split('\n')[0]}"); }
    }

    /// <summary>직전 저장본(.bak)에서 이 암호문들만 null 로 바꾼다 (나머지 내용은 그대로). .bak 이 없거나 그 값이 없으면 그대로 둔다</summary>
    internal static void ScrubBackup(string path, IEnumerable<string> secrets)
    {
        try
        {
            var bak = BackupPath(path);
            if (!File.Exists(bak)) return;
            var text = UnprotectBytes(ReadAllBytesRetry(bak));
            // 저장할 때와 같은 이스케이프('+' → \u002B)로 찾는다
            var scrubbed = NullStrings(text, secrets.Select(s => JsonSerializer.Serialize(s)).ToHashSet(StringComparer.Ordinal));
            if (scrubbed != text) WriteDurable(bak, ProtectBytes(scrubbed), keepBackup: false);
        }
        catch (Exception ex) { ErrorLog.Write($"{Path.GetFileName(BackupPath(path))} 에서 지운 비밀값을 정리하지 못함: {ex.Message.Split('\n')[0]}"); }
    }

    /// <summary>JSON 글에서 literals(따옴표까지 포함한 문자열 표기)와 같은 문자열을 null 로 바꾼다. 한 번만 훑는다 — 비밀번호 수천 개를 한꺼번에 지워도 멈추지 않게</summary>
    private static string NullStrings(string json, HashSet<string> literals)
    {
        var lookup = literals.GetAlternateLookup<ReadOnlySpan<char>>();
        var sb = new StringBuilder(json.Length);
        var copied = 0;
        for (var i = json.IndexOf('"'); i >= 0 && i < json.Length;)
        {
            var end = i + 1;
            while (end < json.Length && json[end] != '"') end += json[end] == '\\' ? 2 : 1;
            if (end >= json.Length) break;
            end++;
            if (lookup.Contains(json.AsSpan(i, end - i)))
            {
                sb.Append(json, copied, i - copied).Append("null");
                copied = end;
            }
            i = json.IndexOf('"', end);
        }
        return copied == 0 ? json : sb.Append(json, copied, json.Length - copied).ToString();
    }

    /// <summary>
    /// 암호화 파일 읽기. 예전 평문 파일이면 읽은 뒤 바로 암호화해 다시 쓴다.
    /// 읽지 못하면 원본을 .corrupt 사본으로 보관하고, 직전 저장본(.bak)이 읽히면 그것으로 복구, 아니면 빈 값으로 시작한다.
    /// </summary>
    public static T LoadProtected<T>(string path, Func<string, T?> parse, Func<T> fallback) where T : class =>
        LoadProtected(path, parse, fallback, out _);

    /// <param name="failed">원본도 .bak 도 읽지 못해 fallback 을 돌려줬으면 true (파일이 없을 때는 false)</param>
    public static T LoadProtected<T>(string path, Func<string, T?> parse, Func<T> fallback, out bool failed) where T : class =>
        LoadProtected(path, parse, fallback, out failed, out _);

    /// <param name="restoredFromBackup">
    /// 원본이 없거나 읽지 못해 직전 저장본(.bak)으로 복구해 읽었으면 true — .bak 은 최신 저장보다 오래된 것일 수 있어
    /// (예: 최근에 추가한 Vault 계정이 없을 수 있다) 호출하는 쪽은 "목록이 온전하지 않을 수 있음" 으로 다룬다
    /// </param>
    /// <param name="restoreBackup">false = 읽지 못해도 .bak 으로 되돌리지 않는다 (login.json 처럼 예전 기록이 되살아나면 안 되는 파일)</param>
    /// <param name="requireProtected">true = DPAPI 표식이 없는 평문 파일을 자동 암호화하지 않고 거부한다 (login.json 등)</param>
    public static T LoadProtected<T>(string path, Func<string, T?> parse, Func<T> fallback, out bool failed, out bool restoredFromBackup, bool restoreBackup = true, bool requireProtected = false) where T : class
    {
        failed = false;
        restoredFromBackup = false;
        Func<byte[], T?> parseBytes = bytes => parse(UnprotectBytes(bytes));
        if (!File.Exists(path)) return LoadMissing(path, parseBytes, fallback, restoreBackup, out failed, out restoredFromBackup);
        byte[] bytes;
        try { bytes = ReadAllBytesRetry(path); }
        catch (Exception ex) when (IsTransientReadError(ex)) { return Unreadable(path, ex, fallback, out failed); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return LoadMissing(path, parseBytes, fallback, restoreBackup, out failed, out restoredFromBackup); }
        catch (Exception ex) { return Recover(path, parseBytes, fallback, ex.Message.Split('\n')[0], out failed, out restoredFromBackup, restoreBackup); }
        if (requireProtected && !IsProtected(bytes))
        {
            failed = true;
            return fallback();
        }
        try
        {
            var plain = UnprotectBytes(bytes);
            var value = parse(plain) ?? throw new InvalidDataException("Data file root is null.");
            if (!IsProtected(bytes))
            {
                // 평문을 .bak 으로 남기지 않는다
                try { WriteProtected(path, plain, keepBackup: false); } catch { }
                ProtectPlainBackup(path);
            }
            return value;
        }
        catch (Exception ex)
        {
            var why = ex is CryptographicException ? L.T("이 PC·이 Windows 계정에서 만든 파일이 아니라 풀 수 없습니다") : ex.Message.Split('\n')[0];
            return Recover(path, parseBytes, fallback, why, out failed, out restoredFromBackup, restoreBackup);
        }
    }

    // 공유 위반(백신 검사·다른 프로그램이 잠깐 잡고 있음)·접근 거부는 파일이 손상된 것이 아니다 — 짧게 다시 읽어 보고, 그래도 안 되면 원본을 건드리지 않는다
    private const int ReadAttempts = 3;
    private const int ReadRetryDelayMs = 200;

    /// <summary>다시 읽어 볼 만한 읽기 오류: 없는 파일이 아닌 IOException(공유 위반 등) · UnauthorizedAccessException</summary>
    internal static bool IsTransientReadError(Exception ex) =>
        ex is UnauthorizedAccessException || (ex is IOException && ex is not (FileNotFoundException or DirectoryNotFoundException));

    private static byte[] ReadAllBytesRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (Exception ex) when (attempt < ReadAttempts && IsTransientReadError(ex)) { System.Threading.Thread.Sleep(ReadRetryDelayMs); }
        }
    }

    /// <summary>
    /// 읽기 오류(잠금·권한)로 읽지 못한 경우: 손상이 아니므로 원본을 .bak 으로 덮거나 사본을 만들지 않고, 빈 값(failed = true)으로 시작한다.
    /// 시작 경고가 "다시 시작하기 전에는 저장하지 않습니다" 라고 하므로, 이 파일에는 이번 실행 내내 저장하지 않는다
    /// (잠금이 풀린 뒤에도 — 비어 있는 목록으로 원본을 덮지 않게. EnsureOriginalPreserved 가 false).
    /// blockPath = 저장을 막을 파일 (기본은 path. 원본이 없어 .bak 을 읽다 실패했으면 원본 경로)
    /// </summary>
    private static T Unreadable<T>(string path, Exception ex, Func<T> fallback, out bool failed, string? blockPath = null) where T : class
    {
        var key = KeyOf(blockPath ?? path);
        lock (CorruptCopied) CorruptCopied[key] = false;
        lock (LockedUnread) LockedUnread.Add(key);
        if (FirstReport(path))
            lock (LoadWarnings)
                LoadWarnings.Add(L.F("{0} 을(를) 읽지 못해 빈 상태로 시작했습니다. 다른 프로그램이 파일을 쓰고 있거나 접근 권한이 없어, 손상으로 보지 않고 원본은 건드리지 않았습니다.\n그 파일을 쓰는 프로그램을 닫고 Nubis 를 다시 시작하세요. 그 전에는 원본을 지키기 위해 이 파일에 저장하지 않습니다.\n({1})",
                    Path.GetFileName(path), ex.Message.Split('\n')[0]));
        failed = true;
        return fallback();
    }

    // 원본이 없고 .bak 만 있다고 알린 파일 (경로) — 복구를 못 했을 때 읽을 때마다 경고가 쌓이지 않게
    private static readonly HashSet<string> ReportedMissing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 원본 파일이 없을 때: 직전 저장본(.bak)만 남아 있으면 빈 목록으로 시작하지 않고 Recover 처럼 .bak 으로 복구하고 알린다
    /// (File.Replace 도중 중단·원본만 지워진 경우). 의도해서 지운 것이면 .bak 도 지워야 한다 — 경고에 안내.
    /// .bak 이 없거나 restoreBackup 이 false 면 fallback (failed = false).
    /// .bak 으로 복구했으면 restored = true. .bak 을 읽지 못하면 failed = true — 잠금·권한이면 원본 자리에 저장하지 않고(.bak 이
    /// 유일한 사본이라 덮으면 사라진다), 손상이면 빈 값으로 시작한다. 어느 쪽이든 빈 목록을 "정상" 으로 보지 않게 호출하는 쪽에 알린다.
    /// </summary>
    private static T LoadMissing<T>(string path, Func<byte[], T?> parseBytes, Func<T> fallback, bool restoreBackup, out bool failed, out bool restored) where T : class
    {
        failed = false;
        restored = false;
        var bak = BackupPath(path);
        if (!restoreBackup || !File.Exists(bak)) return fallback();
        var key = KeyOf(path);
        bool first;
        lock (ReportedMissing) first = ReportedMissing.Add(key);
        try
        {
            if (parseBytes(ReadAllBytesRetry(bak)) is { } recovered)
            {
                try { if (!File.Exists(path)) File.Copy(bak, path, overwrite: false); } catch { /* 되돌려 쓰지 못함 — 이번 값은 .bak 그대로 쓴다 */ }
                if (first)
                    lock (LoadWarnings)
                        LoadWarnings.Add(L.F("{0} 이(가) 없어 직전 저장본({1})으로 복구했습니다.\n일부러 지운 것이면 {1} 도 함께 지우세요.",
                            Path.GetFileName(path), bak));
                restored = true;
                return recovered;
            }
        }
        catch (Exception ex) when (IsTransientReadError(ex)) { return Unreadable(bak, ex, fallback, out failed, blockPath: path); }
        catch { /* .bak 이 손상됨 — 빈 값으로 */ }
        // 다음 저장이 .bak 을 새 내용으로 바꾸므로, 읽지 못한 .bak(다른 PC 의 DPAPI 파일일 수도 있다)도 사본을 남겨 둔다
        string? bakCopy = null;
        try { bakCopy = KeepCorruptCopy(bak); } catch { }
        if (bakCopy == null) TrackUnpreserved(key, bak);
        else ClearUnpreserved(key, bak);
        lock (CorruptCopied) CorruptCopied[key] = bakCopy != null;
        if (first)
            lock (LoadWarnings)
                LoadWarnings.Add(bakCopy != null
                    ? L.F("{0} 이(가) 없고 직전 저장본({1})도 읽지 못해 빈 상태로 시작했습니다.\n직전 저장본은 {2} 에 보관했습니다.", Path.GetFileName(path), bak, bakCopy)
                    : L.F("{0} 이(가) 없고 직전 저장본({1})도 읽지 못해 빈 상태로 시작했습니다.", Path.GetFileName(path), bak));
        failed = true;
        return fallback();
    }

    /// <summary>
    /// 예전 평문 파일 옆에 남은 평문 직전 저장본(.bak)도 암호화한다. 원본만 암호화하면 서버 목록·계정 이름이 담긴 .bak 이
    /// 다음 저장(.bak 교체)까지 평문으로 남는다 — Vault·known_hosts 처럼 드물게 저장하는 파일은 오래 남을 수 있다.
    /// 이미 암호화된 .bak 은 건드리지 않는다.
    /// </summary>
    internal static void ProtectPlainBackup(string path)
    {
        try
        {
            var bak = BackupPath(path);
            if (!File.Exists(bak)) return;
            var bytes = File.ReadAllBytes(bak);
            if (IsProtected(bytes)) return;
            WriteDurable(bak, ProtectBytes(UnprotectBytes(bytes)), keepBackup: false);
        }
        catch { /* 다음 저장 때 .bak 이 암호화된 본으로 바뀐다 */ }
    }

    /// <param name="restoreBackup">
    /// false = 읽지 못해도 .bak 으로 되돌리지 않고 fallback(기본값)으로 시작한다. settings.json 용 — 로그인을 잘못 설정해 들어갈 수 없을 때
    /// 사용자가 settings.json 을 직접 고치는 것이 안내된 해결 방법인데, 고치다 JSON 을 틀리면 .bak(로그인이 켜진 예전 설정)이 되살아나
    /// 다시 갇히게 된다. 예전처럼 기본값(로그인 꺼짐)으로 시작하는 편이 안전하다.
    /// </param>
    public static T Load<T>(string path, Func<string, T?> parse, Func<T> fallback, bool restoreBackup = true) where T : class =>
        Load(path, parse, fallback, out _, restoreBackup);

    /// <param name="failed">읽지 못해 fallback(또는 restoreBackup 이면 .bak 도 실패)을 돌려줬으면 true</param>
    public static T Load<T>(string path, Func<string, T?> parse, Func<T> fallback, out bool failed, bool restoreBackup = true) where T : class
    {
        failed = false;
        Func<byte[], T?> parseBytes = bytes => parse(DecodeText(bytes));
        if (!File.Exists(path)) return LoadMissing(path, parseBytes, fallback, restoreBackup, out failed, out _);
        byte[] bytes;
        try { bytes = ReadAllBytesRetry(path); }
        catch (Exception ex) when (IsTransientReadError(ex)) { return Unreadable(path, ex, fallback, out failed); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return LoadMissing(path, parseBytes, fallback, restoreBackup, out failed, out _); }
        catch (Exception ex) { return Recover(path, parseBytes, fallback, ex.Message.Split('\n')[0], out failed, out _, restoreBackup); }
        try
        {
            return parseBytes(bytes) ?? throw new InvalidDataException("Data file root is null.");
        }
        catch (Exception ex)
        {
            return Recover(path, parseBytes, fallback, ex.Message.Split('\n')[0], out failed, out _, restoreBackup);
        }
    }

    /// <summary>File.ReadAllText 와 같게: BOM 으로 인코딩을 알아보고, 없으면 UTF-8</summary>
    private static string DecodeText(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // 읽기 실패로 원본 사본(.corrupt)을 만들었는지 (경로 → 성공 여부). 만들지 못했으면 원본 위에 저장하면 내용이 영영 사라진다
    private static readonly Dictionary<string, bool> CorruptCopied = new(StringComparer.OrdinalIgnoreCase);

    // 읽기 실패로 아직 .corrupt 사본을 만들지 못한 파일 목록 (원본 키 → 사본을 만들어야 할 실제 경로들: 원본 및/또는 .bak)
    private static readonly Dictionary<string, HashSet<string>> CorruptUnpreserved = new(StringComparer.OrdinalIgnoreCase);

    private static void TrackUnpreserved(string key, string target)
    {
        lock (CorruptUnpreserved)
        {
            if (!CorruptUnpreserved.TryGetValue(key, out var set))
                CorruptUnpreserved[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(target);
        }
    }

    private static void ClearUnpreserved(string key, string target)
    {
        lock (CorruptUnpreserved)
        {
            if (!CorruptUnpreserved.TryGetValue(key, out var set)) return;
            set.Remove(target);
            if (set.Count == 0) CorruptUnpreserved.Remove(key);
        }
    }

    /// <summary>
    /// 이 파일을 덮어써도 원본을 잃지 않는지: 읽기 실패가 없었거나, 실패했을 때 .corrupt 사본을 만들었으면 true.
    /// 사본을 만들지 못했으면 false — 호출하는 쪽은 저장을 막는다.
    /// </summary>
    public static bool OriginalPreserved(string path)
    {
        var key = KeyOf(path);
        lock (LockedUnread) if (LockedUnread.Contains(key)) return false;
        lock (CorruptCopied) return !CorruptCopied.TryGetValue(key, out var copied) || copied;
    }

    // 잠금·접근 거부로 읽지 못해 이번 실행 내내 저장하지 않는 파일 (경로)
    private static readonly HashSet<string> LockedUnread = new(StringComparer.OrdinalIgnoreCase);

    private static string KeyOf(string path)
    {
        try { return Path.GetFullPath(path); } catch { return path; }
    }

    /// <summary>테스트용: 이 경로의 읽기 실패 기록(저장 차단·경고 중복 방지)을 잊는다 — 같은 경로를 다른 테스트가 다시 쓰게</summary>
    internal static void ForgetLoadState(string path)
    {
        var key = KeyOf(path);
        lock (LockedUnread) LockedUnread.Remove(key);
        lock (CorruptCopied) CorruptCopied.Remove(key);
        lock (CorruptUnpreserved) CorruptUnpreserved.Remove(key);
        lock (ReportedCorrupt) ReportedCorrupt.Remove(key);
        lock (ReportedMissing) ReportedMissing.Remove(key);
    }

    /// <summary>이 파일이 시작할 때 잠금·접근 거부로 읽히지 않아 이번 실행 내내 저장이 막혀 있는지</summary>
    public static bool IsLockedUnread(string path)
    {
        lock (LockedUnread) return LockedUnread.Contains(KeyOf(path));
    }

    private static readonly HashSet<string> BlockedNotified = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 저장 실패를 사용자에게 알려야 하는지. 잠금으로 읽지 못해 이번 실행 내내 저장이 막힌 파일은 매번 똑같이 실패하므로
    /// (종료 때 디바운스 저장이 여러 번 실패해 같은 알림 창이 거듭 뜨던 문제) 파일별로 한 번만 true. 그 밖의 실패는 항상 true.
    /// </summary>
    public static bool ShouldNotifySaveFailure(string path)
    {
        if (!IsLockedUnread(path)) return true;
        lock (BlockedNotified) return BlockedNotified.Add(KeyOf(path));
    }

    /// <summary>테스트용: 이 경로의 "저장 막힘 알림을 이미 띄움" 기록을 잊는다</summary>
    internal static void ForgetBlockedNotice(string path)
    {
        lock (BlockedNotified) BlockedNotified.Remove(KeyOf(path));
    }

    /// <summary>
    /// 저장이 막혔을 때의 오류 문구. 잠금으로 읽지 못해 막힌 것이면 그 원인에 맞는 문구(원본 사본 얘기가 아니다),
    /// 아니면 호출하는 쪽이 준 일반 문구(손상 파일의 사본을 만들지 못함).
    /// </summary>
    public static string BlockedSaveMessage(string path, string generic) =>
        IsLockedUnread(path)
            ? L.F("{0} 을(를) 시작할 때 다른 프로그램이 파일을 잠가 읽지 못해, 이번 실행에서는 저장하지 않습니다. 그 프로그램을 닫고 Nubis 를 다시 시작하세요.", Path.GetFileName(path))
            : generic;

    /// <summary>
    /// 저장 직전 확인: 덮어써도 원본을 잃지 않으면 true. 사본을 만들지 못했던 파일이면
    /// - 그 사이 파일이 없어졌으면(사용자가 옮기거나 지움) 잃을 것이 없으므로 true
    /// - 아니면 사본을 다시 만들어 본다 (.corrupt 사본을 만들지 못했던 손상 파일)
    /// 잠금·접근 거부로 읽지 못한 파일은 사본 여부와 상관없이 이번 실행 내내 false 다 (시작 경고가 "다시 시작하기 전에는 저장하지 않습니다" 라고 한다) —
    /// 원본과 .bak 이 모두 없어진 경우만 예외.
    /// </summary>
    public static bool EnsureOriginalPreserved(string path)
    {
        if (OriginalPreserved(path)) return true;
        var key = KeyOf(path);
        // 잠겨 읽지 못한 파일: 원본(또는 그 .bak)이 남아 있는 동안은 계속 막는다. 둘 다 없어졌으면(사용자가 옮기거나 지움) 잃을 것이 없다
        lock (LockedUnread) if (LockedUnread.Contains(key)) return !File.Exists(path) && !File.Exists(BackupPath(path));

        List<string> targets;
        lock (CorruptUnpreserved)
        {
            targets = CorruptUnpreserved.TryGetValue(key, out var set) && set.Count > 0
                ? new List<string>(set)
                : new List<string> { path };
        }

        foreach (var target in targets)
        {
            if (File.Exists(target))
            {
                try { KeepCorruptCopy(target); }
                catch { return false; }
            }
            ClearUnpreserved(key, target);
        }

        lock (CorruptCopied) CorruptCopied[key] = true;
        return true;
    }

    /// <summary>
    /// 손상된 원본의 .corrupt 사본을 보관하고 그 경로를 돌려준다. 내용이 같은 사본이 이미 있으면 새로 만들지 않고(앱을 켤 때마다 사본이 쌓이지 않게)
    /// 그 경로를 돌려준다. 원본·기존 사본은 지우지 않는다 — 읽지 못한 사용자 데이터의 유일한 백업일 수 있다. 복사 실패는 예외.
    /// </summary>
    internal static string KeepCorruptCopy(string path)
    {
        var kept = FindIdenticalCorruptCopy(path);
        if (kept == null)
        {
            kept = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, kept, overwrite: true);
        }
        return kept;
    }

    /// <summary>같은 원본의 기존 .corrupt 사본 중 내용(크기+바이트)이 같은 것. 없으면 null</summary>
    internal static string? FindIdenticalCorruptCopy(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            byte[]? original = null;
            foreach (var copy in ListCorruptCopies(path))
            {
                try
                {
                    if (new FileInfo(copy).Length != length) continue;
                    original ??= File.ReadAllBytes(path);
                    if (File.ReadAllBytes(copy).AsSpan().SequenceEqual(original.AsSpan())) return copy;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static string[] ListCorruptCopies(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, Path.GetFileName(full) + ".corrupt-*");
        }
        catch { return Array.Empty<string>(); }
    }

    // 이미 .corrupt 사본을 만들고 경고한 손상 파일 (경로 → 수정 시각·크기). .bak 을 원본 자리로 되돌려 쓰지 못한 경우 등
    // 같은 손상 파일을 다시 읽을 때마다 .corrupt 사본과 경고가 쌓이지 않게 한 번만 처리한다
    private static readonly Dictionary<string, (DateTime stamp, long length)> ReportedCorrupt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>이 손상 파일을 처음 보는지 (처음이면 기록하고 true)</summary>
    private static bool FirstReport(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var key = Path.GetFullPath(path);
            var stamp = (info.LastWriteTimeUtc, info.Length);
            lock (ReportedCorrupt)
            {
                if (ReportedCorrupt.TryGetValue(key, out var seen) && seen == stamp) return false;
                ReportedCorrupt[key] = stamp;
                return true;
            }
        }
        catch { return true; }
    }

    /// <summary>
    /// 읽기 실패 처리: 손상된 원본을 빈 값으로 덮어쓰기 전에 .corrupt 사본으로 보관하고,
    /// 직전 저장본(.bak)이 읽히면 그 내용을 원본 자리로 되돌려 쓴다 (전원이 꺼져 0바이트가 된 경우 등).
    /// 같은 손상 파일(수정 시각·크기)을 다시 읽으면 사본·경고는 다시 만들지 않는다.
    /// </summary>
    private static T Recover<T>(string path, Func<byte[], T?> parseBytes, Func<T> fallback, string why, out bool failed, out bool restored, bool restoreBackup = true) where T : class
    {
        restored = false;
        var first = FirstReport(path);
        var backup = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
        string? copyError = null;
        var key = KeyOf(path);
        if (first)
        {
            try { backup = KeepCorruptCopy(path); }
            catch (Exception ex) { copyError = ex.Message.Split('\n')[0]; }
            if (copyError != null) TrackUnpreserved(key, path);
            else ClearUnpreserved(key, path);
            lock (CorruptCopied) CorruptCopied[key] = copyError == null;
        }
        // 사본을 만들지 못했으면 "보관했습니다" 라고 하지 않는다
        var kept = copyError == null
            ? L.F("원본은 {0} 에 보관했습니다.", backup)
            : L.F("원본 사본을 만들지 못했습니다 ({0}). 덮어쓰기 전에 {1} 을(를) 직접 다른 곳에 복사해 두세요.", copyError, path);
        var bak = BackupPath(path);
        if (restoreBackup)
        {
            var bakRead = false;
            try
            {
                if (File.Exists(bak))
                {
                    bakRead = true;
                    if (parseBytes(ReadAllBytesRetry(bak)) is { } recovered)
                    {
                        // 손상된 원본의 사본을 만들지 못했으면 그 위에 .bak 을 되돌려 쓰지 않는다 (원본이 영영 사라지지 않게)
                        if (OriginalPreserved(path))
                            try { File.Copy(bak, path, overwrite: true); } catch { /* 되돌려 쓰지 못함 — 다음 읽기도 여기로 오지만 FirstReport 로 사본·경고는 한 번만 */ }
                        if (first)
                            lock (LoadWarnings)
                                LoadWarnings.Add(L.F("{0} 을(를) 읽지 못해 직전 저장본({1})으로 복구했습니다.\n{2}\n({3})",
                                    Path.GetFileName(path), bak, kept, why));
                        failed = false;
                        restored = true;
                        return recovered;
                    }
                }
            }
            // .bak 이 잠겨 있어 읽지 못한 것은 손상이 아니다 — 빈 목록으로 시작해 저장을 허용하면 첫 저장의 File.Replace 가
            // 손상된 원본을 .bak 에 덮어 유일한 정상 사본이 사라진다. LoadMissing 과 같게 이 파일의 저장을 이번 실행 동안 막는다
            catch (Exception ex) when (IsTransientReadError(ex)) { return Unreadable(bak, ex, fallback, out failed, blockPath: path); }
            catch { /* .bak 도 읽지 못함 — 아래에서 사본을 남기고 빈 값으로 */ }

            if (first && bakRead && File.Exists(bak))
            {
                string? bakCopy = null;
                try { bakCopy = KeepCorruptCopy(bak); } catch { }
                if (bakCopy == null)
                {
                    TrackUnpreserved(key, bak);
                    lock (CorruptCopied) CorruptCopied[key] = false;
                }
                else
                {
                    ClearUnpreserved(key, bak);
                }
            }
        }
        if (first)
            lock (LoadWarnings)
                LoadWarnings.Add(restoreBackup
                    ? L.F("{0} 을(를) 읽지 못해 빈 상태로 시작했습니다.\n{1}\n({2})", Path.GetFileName(path), kept, why)
                    : L.F("{0} 을(를) 읽지 못해 기본 설정으로 시작했습니다.\n{1}\n({2})", Path.GetFileName(path), kept, why));
        failed = true;
        return fallback();
    }
}

/// <summary>Windows DPAPI(현재 사용자 범위)로 비밀번호를 암호화한다. 다른 계정/PC 에서는 복호화되지 않는다.</summary>
public static class Secret
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RemoteClient.v1");

    public static string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public static string Unprotect(string? cipher) => TryUnprotect(cipher, out var plain) ? plain : "";

    /// <summary>
    /// 비어 있으면 "" 로 성공, 풀리지 않으면(다른 PC·계정의 암호문, 손상) false.
    /// Unprotect 는 실패를 "" 로 돌려줘 빈 비밀번호와 구분되지 않으므로, 구분이 필요하면 이것을 쓴다.
    /// </summary>
    public static bool TryUnprotect(string? cipher, out string plain)
    {
        plain = "";
        if (string.IsNullOrEmpty(cipher)) return true;
        try
        {
            plain = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser));
            return true;
        }
        catch { return false; }
    }
}

public static class HostStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// hosts.json 을 읽지 못해(.bak 복구도 실패) 빈 목록으로 시작했는지. 이 상태에서 시작 자동 동기화 등이 저장하면
    /// 클라우드 호스트만 남은 목록이 원본 자리에 쓰이므로, 호출하는 쪽은 자동 동기화를 건너뛰는 데 쓴다.
    /// </summary>
    public static bool LoadFailed { get; private set; }

    public static List<HostEntry> Load()
    {
        lock (WriteGate)
        {
            var hosts = SafeFile.LoadProtected(
                AppPaths.HostsFile,
                s => JsonSerializer.Deserialize<List<HostEntry?>>(s, Options) is { } list
                    ? list.Where(h => h != null).Select(h => h!.Normalize()).ToList()
                    : null,
                () => new List<HostEntry>(),
                out var failed);
            LoadFailed = failed;
            var migrated = false;
            foreach (var h in hosts) migrated |= h.MigrateLegacyVault();
            Saved.Remember(AppPaths.HostsFile, Secrets(hosts));
            if (migrated) { try { Save(hosts); } catch { } }
            return hosts;
        }
    }

    private static readonly object WriteGate = new();

    // 지운 비밀번호를 .bak 에서도 지우기 위한 기록
    private static readonly SavedSecrets Saved = new();
    private static IEnumerable<(Guid, string?)> Secrets(IEnumerable<HostEntry> hosts) => hosts.Select(h => (h.Id, h.ProtectedPassword));

    public static void Save(IEnumerable<HostEntry> hosts)
    {
        lock (WriteGate)
        {
            // 읽지 못한 원본의 사본(.corrupt)도 만들지 못했으면 덮어쓰지 않는다 — 덮어쓰면 원래 호스트 목록을 되찾을 길이 없다
            // (사본을 다시 만들어 보고, 파일이 없어졌으면 저장한다 — 잠깐의 잠금으로 이번 실행 내내 저장이 막히지 않게)
            if (!SafeFile.EnsureOriginalPreserved(AppPaths.HostsFile))
                throw new IOException(SafeFile.BlockedSaveMessage(AppPaths.HostsFile, L.T("hosts.json 을 읽지 못했고 원본 사본도 만들지 못해, 덮어쓰지 않도록 저장하지 않았습니다. 파일을 복구하거나 다른 곳으로 옮긴 뒤 Nubis 를 다시 시작하세요.")));
            SafeFile.WriteProtected(AppPaths.HostsFile, JsonSerializer.Serialize(hosts, Options));
            Saved.AfterSave(AppPaths.HostsFile, Secrets(hosts));
            // 저장했으면 지금 목록이 원본이다 (읽지 못한 원본은 .corrupt 사본에 있다) — 자동 동기화를 더 막을 이유가 없다
            LoadFailed = false;
        }
    }
}

public sealed class AppSettings
{
    public string TerminalTheme { get; set; } = TerminalThemes.DefaultId;
    public string FontFamily { get; set; } = "Cascadia Mono";
    public int FontSize { get; set; } = 14;
    /// <summary>배경과 대비가 낮은 글자색을 자동 보정 (xterm minimumContrastRatio)</summary>
    public bool AutoContrast { get; set; } = true;
    // 구문 강조 (출력에 색 덧입히기)
    public bool HighlightIp { get; set; } = true;
    public bool HighlightNumbers { get; set; } = true;
    public bool HighlightKeywords { get; set; } = true;
    /// <summary>터미널 화면 GPU 가속 (끄면 WebView2 메모리 약 70MB 절약, 앱 재시작 시 적용)</summary>
    public bool TerminalGpu { get; set; }
    /// <summary>RDP 서버 인증서를 확인할 수 없을 때 경고 표시 (기본 켜짐. 자체 서명 인증서 환경이면 꺼서 바로 접속)</summary>
    public bool RdpCertWarning { get; set; } = true;
    /// <summary>SSH 처음 접속하는 서버의 호스트키 확인 창 (기본 꺼짐: 자동 저장. 키가 바뀐 경우는 항상 경고)</summary>
    public bool SshHostKeyPrompt { get; set; }
    /// <summary>Claude 의 run_command 중 읽기 전용으로 판별된 명령은 승인 창 없이 실행 (기본 꺼짐, 감사 로그는 남김)</summary>
    public bool AutoApproveReadOnly { get; set; }
    /// <summary>새 호스트·새 클라우드 프로필에 넣을 기본 포트 (서버들이 비표준 포트를 쓰는 환경이면 바꿔 둔다)</summary>
    public int DefaultSshPort { get; set; } = 22;
    public int DefaultRdpPort { get; set; } = 3389;
    /// <summary>SSH 로그인에 성공하면 SFTP 패널을 자동으로 연다</summary>
    public bool SftpAutoOpen { get; set; } = true;
    /// <summary>터미널에서 cd 하면 SFTP 패널도 그 폴더로 (셸이 OSC 7 로 현재 경로를 알려줄 때)</summary>
    public bool SftpFollowTerminal { get; set; } = true;
    /// <summary>SFTP 파일 편집에 쓸 프로그램 (비우면 Windows 기본 프로그램). Claude 는 바꿀 수 없다</summary>
    public string SftpEditor { get; set; } = "";
    /// <summary>kubectl.exe 경로 ("" = PATH·흔한 설치 위치에서 찾기). Claude 의 update_settings 대상이 아니다 (실행 파일 경로)</summary>
    public string KubectlPath { get; set; } = "";
    /// <summary>실행 경로·보안 설정을 이 Windows 사용자가 저장했다는 표시 (다른 사용자가 고칠 수 있었던 폴더와 거기서 옮겨 온 폴더에서만 비교한다 — SettingsSeal)</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TrustSeal { get; set; }
    /// <summary>시작하기 안내를 이미 보여줬는지 (계정별 프로필마다 처음 한 번)</summary>
    public bool OnboardingShown { get; set; }
    /// <summary>앱 시작 화면 로그인 (GitHub · Google · Microsoft). Claude 는 바꿀 수 없다</summary>
    public LoginConfig Login { get; set; } = new();
    /// <summary>화면 언어: "ko"(기본) · "en". null 이면 처음 실행 — 언어 선택 화면을 띄운다</summary>
    public string? Language { get; set; }

    // ----- 새 버전 알림 (PC 단위 공통 설정: 항상 Global 에서 읽고 UpdateGlobal / UpdateGlobalState 로 쓴다) -----
    /// <summary>하루 한 번 GitHub 에서 새 버전 확인 (기본 켬). Claude 의 update_settings 대상이 아니다 (공통 설정)</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>마지막으로 확인한 시각 (UTC, 실패해도 기록 — 하루에 한 번만 접속)</summary>
    public DateTime? UpdateLastCheckUtc { get; set; }
    /// <summary>마지막 확인에서 받은 최신 정식 릴리스 태그 · 릴리스 노트 주소 (다음 실행 때 접속 없이 사이드바 표시)</summary>
    public string? UpdateLatestTag { get; set; }
    public string? UpdateLatestUrl { get; set; }
    /// <summary>"이 버전 건너뛰기" 한 버전 (더 새 버전이 나오면 다시 알림)</summary>
    public string? UpdateSkipVersion { get; set; }
    /// <summary>클라우드 인증 파일 경로 (비우면 기본 위치). 키: Aws, Tencent, Gcp, Azure, Oci</summary>
    public Dictionary<string, string> CloudPaths { get; set; } = new();

    /// <summary>기본 Vault 계정: 계정을 따로 지정하지 않은 모든 호스트가 쓴다 (SSH · RDP 따로)</summary>
    public Guid? DefaultSshVaultId { get; set; }
    public Guid? DefaultRdpVaultId { get; set; }

    // ----- 화면 상태 기억 -----
    /// <summary>창 위치·크기 (Normal 상태 기준)와 최대화 여부</summary>
    public double[]? WindowBounds { get; set; }
    public bool WindowMaximized { get; set; }
    /// <summary>Claude 패널 폭</summary>
    public double ClaudePanelWidth { get; set; } = 520;
    /// <summary>접어 둔 직접 등록 그룹 / 펼쳐 둔 클라우드 그룹 키</summary>
    public List<string> CollapsedGroups { get; set; } = new();
    public List<string> ExpandedCloudGroups { get; set; } = new();

    // ----- 편의 -----
    /// <summary>호스트 목록 맨 위에 최근 접속 그룹 표시</summary>
    public bool ShowRecent { get; set; } = true;
    /// <summary>연결 중인 탭을 닫을 때 확인</summary>
    public bool ConfirmCloseTab { get; set; } = true;
    /// <summary>여러 줄 붙여넣기 전에 확인</summary>
    public bool ConfirmMultilinePaste { get; set; } = true;
    /// <summary>
    /// 터미널: 선택이 있으면 Ctrl+C 는 복사, Ctrl+V 는 붙여넣기 (Windows Terminal 방식).
    /// vim·htop 같은 전체 화면 프로그램 안에서는 Ctrl+V 를 프로그램에 그대로 보낸다
    /// </summary>
    public bool SmartCopyPaste { get; set; } = true;
    /// <summary>터미널: 마우스로 선택하면 바로 복사, 우클릭은 항상 붙여넣기 (PuTTY · mRemoteNG 방식)</summary>
    public bool CopyOnSelect { get; set; }
    /// <summary>SSH 연결이 끊기면 자동으로 다시 연결 (0 = 끔)</summary>
    public bool SshAutoReconnect { get; set; }
    /// <summary>클라우드 자동 동기화: 앱 시작 시 · N분마다 (0 = 끔)</summary>
    public bool CloudSyncOnStart { get; set; }
    public int CloudSyncIntervalMinutes { get; set; }
    /// <summary>SFTP 다운로드가 끝나면 탐색기 열기</summary>
    public bool SftpOpenFolderAfterDownload { get; set; } = true;

    /// <summary>JSON null 로 덮어써진 참조형 속성·컬렉션 null 항목을 기본값으로 되돌린다</summary>
    internal AppSettings Normalize()
    {
        TerminalTheme ??= TerminalThemes.DefaultId;
        FontFamily ??= "Cascadia Mono";
        SftpEditor ??= "";
        KubectlPath ??= "";
        Login ??= new();
        Login.ClientId ??= "";
        Login.Tenant ??= "organizations";
        Login.AllowedAccounts ??= new();
        Login.AllowedAccounts.RemoveAll(a => a == null);
        Login.GitHubOrg ??= "";
        Login.OwnerKey ??= "";
        Login.PreviousOwnerKey ??= "";
        if (Login.RememberHours is < 0 or > 24 * 30) Login.RememberHours = 0;
        if (Login.OfflineDays is < 0 or > 30) Login.OfflineDays = 0;
        CloudPaths = CloudPaths == null
            ? new()
            : CloudPaths.Where(kv => kv.Key != null && kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
        CollapsedGroups ??= new();
        CollapsedGroups.RemoveAll(g => g == null);
        ExpandedCloudGroups ??= new();
        ExpandedCloudGroups.RemoveAll(g => g == null);
        return this;
    }
}

/// <summary>
/// 앱 설정 (settings.json). 변경 시 Changed 로 열린 터미널에 즉시 반영한다.
/// - Global: 공통 폴더의 settings.json — 언어(Language)·로그인(Login) 은 항상 여기서 읽고 쓴다
/// - Current: 지금 계정의 설정 (테마·글꼴·SFTP 등). 로그인을 쓰지 않으면 Global 과 같은 개체
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    // 사용자가 직접 고치는 파일이라 끝 쉼표·주석은 받아들인다 (하나 때문에 모든 설정이 기본값이 되지 않게)
    private static readonly JsonSerializerOptions ReadOptions = new() { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };
    // 정적 초기화(LoadGlobal) 중에 채워질 수 있다 — 초기값을 주지 않는다 (ReportStartupIssues 가 화면 언어를 정한 뒤 문구를 만든다)
    private static List<(string Path, AppSettings Settings, List<SettingsSeal.Change> Reset, Action? Keep)>? _untrusted;
    /// <summary>
    /// 다른 사용자가 바꿨을 수 있는 설정(파일 경로, 값 목록)을 사용자에게 보여 주고 직접 정한 값이면 true (App 이 창을 연결). 없으면 묻지 않고 되돌린 채 시작 경고로만 알린다
    /// </summary>
    internal static Func<string, IReadOnlyList<string>, bool>? ConfirmUntrusted { get; set; }
    private static string? _lastGoodCopy;
    private static string GlobalPath => Path.Combine(AppPaths.RootDir, "settings.json");
    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");

    public static AppSettings Global { get; private set; } = LoadGlobal();
    public static AppSettings Current { get; private set; } = Global;

    public static event Action? Changed;

    private static AppSettings Parse(string json) =>
        (JsonSerializer.Deserialize<AppSettings>(json, ReadOptions) ?? throw new JsonException("settings root is null")).Normalize();

    /// <param name="restoreBackup">
    /// 공통 설정은 false: 사용자가 settings.json 을 직접 고치다 틀려도 예전(로그인이 켜진) 설정으로 되돌아가지 않고 기본값으로.
    /// 로그인 설정이 없는 계정별 프로필 설정은 true (직전 저장본으로 복구)
    /// </param>
    /// <param name="overridden">NUBIS_DATA_DIR 로 정한 폴더인지 (테스트용, null = 지금 설정)</param>
    /// <param name="profileDir">사용자 프로필 폴더 (테스트용, null = 지금 사용자)</param>
    internal static AppSettings Load(string path, out bool failed, bool restoreBackup = false, bool? overridden = null, string? profileDir = null)
    {
        var s = SafeFile.Load(path, Parse, () => new AppSettings(), out failed, restoreBackup);
        // 프로필 설정(restoreBackup)의 로그인 설정은 아무도 읽지 않는다 — 예전 버전이 남긴 사본을 확인해 달라고 묻지 않게 먼저 비운다
        if (restoreBackup) StripGlobalOnly(s);
        // 기본 위치는 프로필 권한으로 보호된다 — 열려 있던 폴더에서 옮겨 왔거나 실제로는 프로필 밖에 있을 때만 확인한다
        if (!failed) DropUntrusted(path, s, NeedsSeal(path, overridden, profileDir) ? DataDirGuard.MayBeTampered(path) : DataDirTrust.NeedsReview(path));
        return s;
    }

    /// <summary>프로필 권한으로 보호된다고 볼 수 없는 settings.json 인지 — 지금 권한을 보고, 저장한 표시를 데이터 폴더 밖에도 남긴다</summary>
    private static bool NeedsSeal(string path, bool? overridden = null, string? profileDir = null) =>
        (overridden ?? AppPaths.IsOverridden) || DataDirGuard.LeftProfile(path, profileDir);

    /// <summary>다른 사용자가 고쳤을 수 있는 settings.json 이면, 이 사용자가 저장한 것이 아닌 실행 경로·보안 설정을 되돌린다 (되돌린 값의 목록)</summary>
    internal static List<SettingsSeal.Change> DropUntrusted(string path, AppSettings s, bool mayBeTampered)
    {
        if (!mayBeTampered) return new();
        var reset = SettingsSeal.ResetUntrusted(s, out var keep, path);
        (_untrusted ??= new()).Add((path, s, reset, keep));   // 되돌린 것이 없어도: 확인을 끝냈다고 남긴다
        return reset;
    }

    /// <summary>
    /// 설정을 읽을 때 생긴 일을 처리한다 (화면 언어를 정한 뒤, 그리고 프로필 설정을 읽은 뒤): 되돌린 설정은 사용자에게 묻거나 시작 경고에 올리고 파일에도 쓴다.
    /// 파일까지 정리해야 확인이 끝난다 — 쓰지 못했으면(파일이 잠김) 다음 실행이 다시 확인한다 (DataDirTrust).
    /// 사용자가 직접 정한 값이라고 해서 그대로 둔 것이 있으면 true
    /// </summary>
    public static bool ReportStartupIssues()
    {
        if (_lastGoodCopy is { } copy)
        {
            _lastGoodCopy = null;
            lock (SafeFile.LoadWarnings)
                SafeFile.LoadWarnings.Add(L.F("마지막으로 정상 저장된 설정은 {0} 에 남겨 두었습니다. 되돌리려면 Nubis 를 닫고 이 파일을 settings.json 으로 복사하세요.", copy));
        }
        if (_untrusted is not { } list) return false;
        _untrusted = null;
        var keptAny = false;
        foreach (var (path, settings, reset, keep) in list)
        {
            var texts = reset.ConvertAll(c => c.Text);
            var asked = keep != null && ConfirmUntrusted != null;
            if (asked && ConfirmUntrusted!(path, texts)) { keep!(); keptAny = true; }
            // 폴더가 지금도 열려 있으면 표시로 매번 확인한다 — 다시 쓸 것이 없다. 파일에만 남의 권한이 걸린 것은 새로 쓰면 없어진다
            if (reset.Count == 0 && DataDirGuard.IsOpenNow(Path.GetDirectoryName(path) ?? path)) continue;
            bool written;
            lock (WriteGate) written = RewriteClean(path, settings);
            if (written) DataDirTrust.MarkReviewed(path);   // 아직 다른 사용자가 고칠 수 있으면 남지 않는다
            if (reset.Count == 0) continue;
            lock (SafeFile.LoadWarnings)
            {
                if (!asked)
                    SafeFile.LoadWarnings.Add(L.F("설정 파일을 이 PC 의 다른 사용자가 고칠 수 있었거나 다른 폴더에서 옮겨 와서, 이 Windows 계정으로 저장한 것인지 확인되지 않는 설정을 되돌렸습니다:\n{0}\n\n직접 정한 값이면 Nubis 에서 다시 지정하세요.\n({1})",
                        string.Join("\n", texts), path));
                else if (!written)
                    SafeFile.LoadWarnings.Add(L.F("확인한 설정을 {0} 에 저장하지 못했습니다. 다음에 시작할 때 다시 묻습니다.\n({1})", path, LastWriteError ?? ""));
            }
        }
        return keptAny;
    }

    /// <summary>
    /// 다른 사용자가 고쳤을 수 있는 settings.json 과 .bak 을 지금 값으로 새로 만든다. 원본 자리에 바꿔 넣는(Replace) 대신 새 파일을 옮겨 놓는다 —
    /// Replace 는 다른 사용자가 만든 파일의 소유자·권한을 그대로 물려받는다. WriteGate 안에서 부른다
    /// </summary>
    private static bool RewriteClean(string path, AppSettings settings)
    {
        try { File.Delete(path + ".tmp"); } catch { }   // 남이 만들어 둔 임시 파일을 이어 쓰면 그 권한이 남는다
        if (!TryWrite(path, settings, keepBackup: false)) return false;
        try
        {
            File.Delete(SafeFile.BackupPath(path));
            File.Copy(path, SafeFile.BackupPath(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastWriteError = ex.Message.Split('\n')[0];
            return false;
        }
    }

    /// <summary>
    /// 공통 settings.json 읽기. 읽지 못해 기본값으로 시작하면 로그인은 꺼지지만(갇히지 않게), 소유자 프로필 이름(OwnerKey)까지
    /// 잃으면 소유자 프로필(users\...)의 호스트·Vault 가 안 보여 데이터가 사라진 것처럼 된다 — 그래서 소유자 이름만 직전 저장본에서 되살린다.
    /// </summary>
    private static AppSettings LoadGlobal()
    {
        var s = Load(GlobalPath, out var failed);
        if (failed)
        {
            RecoverOwner(s, SafeFile.BackupPath(GlobalPath));
            _lastGoodCopy = KeepLastGood(GlobalPath);
        }
        return s;
    }

    /// <summary>
    /// 읽히는 직전 저장본(.bak)을 settings.json.last-good 으로 복사해 둔다 — 자동으로 되돌리지는 않지만(로그인에 갇히지 않게),
    /// 기본값으로 시작한 뒤의 첫 저장이 .bak 을 깨진 파일로 바꿔 정상 설정이 사라지지 않게. 복사했으면 그 경로
    /// </summary>
    internal static string? KeepLastGood(string path)
    {
        try
        {
            var bak = SafeFile.BackupPath(path);
            if (!File.Exists(bak)) return null;
            _ = Parse(File.ReadAllText(bak));
            var copy = path + ".last-good";
            File.Copy(bak, copy, overwrite: true);
            return copy;
        }
        catch { return null; }   // .bak 도 읽히지 않음 — 남길 정상본이 없다
    }

    /// <summary>bakPath 의 Login.OwnerKey · PreviousOwnerKey 만 옮긴다 (로그인 방식 등 나머지는 기본값 그대로)</summary>
    internal static void RecoverOwner(AppSettings target, string bakPath)
    {
        try
        {
            if (!File.Exists(bakPath)) return;
            var bak = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(bakPath).TrimStart('﻿'), ReadOptions)?.Normalize();
            if (bak?.Login == null) return;
            if (target.Login.OwnerKey.Length == 0) target.Login.OwnerKey = bak.Login.OwnerKey ?? "";
            if (target.Login.PreviousOwnerKey.Length == 0) target.Login.PreviousOwnerKey = bak.Login.PreviousOwnerKey ?? "";
        }
        catch { /* .bak 도 읽지 못함 — 기본값 그대로 */ }
    }

    /// <summary>
    /// AppPaths.UseDataDir 다음에 부른다: 그 계정의 settings.json 을 읽는다.
    /// 처음이면 inheritGlobal(기존 데이터를 넘겨받는 소유자) 이면 공통 설정을, 아니면 기본값으로 시작.
    /// </summary>
    public static void UseProfile(bool inheritGlobal)
    {
        if (!AppPaths.UsingProfile) { Current = Global; return; }
        if (File.Exists(FilePath)) { Current = Load(FilePath, out _, restoreBackup: true); StripGlobalOnly(Current); return; }   // 예전에 복사된 로그인 사본은 다음 저장 때 빠진다
        Current = inheritGlobal
            ? (JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(Global)) ?? new AppSettings()).Normalize()
            : new AppSettings();
        // 로그인 설정은 공통 settings.json 에만 둔다 — 프로필 사본에 남으면 아무도 읽지 않는 Client Secret 사본이 생기고,
        // "로그인을 끄려면 settings.json 의 Login → Provider" 안내를 따라 프로필 쪽 파일을 고쳐도 효과가 없어 헷갈린다
        StripGlobalOnly(Current);
        lock (WriteGate) TryWrite(FilePath, Current);
    }

    /// <summary>프로필(계정별) 설정에서 공통 설정 전용 값(로그인)을 비운다. 언어는 값만 남아 해가 없어 그대로 둔다</summary>
    internal static void StripGlobalOnly(AppSettings profile) => profile.Login = new LoginConfig();

    // settings.json 쓰기를 한 번에 하나씩 — 같은 임시 파일(settings.json.tmp)을 두 스레드가 동시에 쓰거나,
    // 직렬화하는 동안 다른 쪽이 값을 바꿔 예외로 저장이 조용히 빠지지 않게
    private static readonly object WriteGate = new();

    /// <summary>
    /// 마지막 settings.json 저장의 오류 메시지 (성공했으면 null). 저장 결과를 보고 사용자에게 알려야 하는 호출부가 읽는다
    /// (Update* 가 false 를 돌려준 직후 UI 스레드에서).
    /// </summary>
    public static string? LastWriteError { get; private set; }

    private static string? _lastLoggedError;

    /// <summary>
    /// 시작할 때 settings.json 을 다른 프로그램이 잠가 읽지 못해(이번 실행 내내 저장이 막힘) 저장을 시도했으면 true.
    /// 보안 설정·언어·로그인은 저장 실패를 따로 알리지만, 창 크기·테마 같은 나머지 설정은 조용히 사라지므로 실행당 한 번 알린다 (App 이 토스트)
    /// </summary>
    public static bool SaveBlockedSeen { get; private set; }

    /// <summary>테스트용: "저장이 막혔음" 기록을 지운다 (실행당 한 번 알림을 다시 검사할 수 있게)</summary>
    internal static void ResetSaveBlockedForTests() => SaveBlockedSeen = false;

    /// <summary>잠금으로 막힌 settings.json 에 처음 저장을 시도했을 때 한 번 (어느 스레드에서든 불린다 — 받는 쪽이 UI 스레드로 넘긴다)</summary>
    public static event Action? SaveBlocked;

    /// <summary>
    /// settings.json 을 쓴다. 읽지 못한 원본의 사본을 만들지 못했으면 덮어쓰지 않는다. 실패하면 false (LastWriteError 에 이유, error.log 에 기록).
    /// WriteGate 안에서 부른다.
    /// </summary>
    private static bool TryWrite(string path, AppSettings settings, bool keepBackup = true)
    {
        try
        {
            if (!SafeFile.EnsureOriginalPreserved(path))
                throw new IOException(SafeFile.BlockedSaveMessage(path, L.F("{0} 을(를) 읽지 못했고 원본 사본도 만들지 못해, 덮어쓰지 않도록 저장하지 않았습니다.", Path.GetFileName(path))));
            settings.TrustSeal = SettingsSeal.Create(settings);
            SafeFile.WriteDurable(path, new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(settings, WriteOptions)), keepBackup);
            if (NeedsSeal(path)) SettingsSeal.Remember(path, settings);
            LastWriteError = null;
            _lastLoggedError = null;
            return true;
        }
        catch (Exception ex)
        {
            var message = ex.Message.Split('\n')[0];
            LastWriteError = message;
            if (!SaveBlockedSeen && SafeFile.IsLockedUnread(path))
            {
                SaveBlockedSeen = true;
                try { SaveBlocked?.Invoke(); } catch { }
            }
            // 같은 오류가 반복(창 위치 저장 등)돼도 로그가 쌓이지 않게 한 번만
            if (_lastLoggedError != message)
            {
                _lastLoggedError = message;
                try
                {
                    var log = Path.Combine(Path.GetDirectoryName(path) ?? AppPaths.DataDir, "error.log");
                    LogFiles.Rotate(log);
                    File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] settings.json 저장 실패 ({path}): {ex.Message}\r\n");
                }
                catch { /* 로그 실패는 무시 */ }
            }
            return false;
        }
    }

    /// <summary>
    /// 지금 계정의 설정 변경 (테마·글꼴·SFTP·기본 포트 …). 저장에 실패하면 false — 메모리 값은 바뀐 채 남는다(이번 실행에는 적용).
    /// 보안 설정처럼 저장되지 않은 채 적용돼 있으면 안 되는 값은 revertOnFailure 로 메모리 값도 되돌린다.
    /// </summary>
    public static bool Update(Action<AppSettings> change, Action<AppSettings>? revertOnFailure = null)
    {
        bool ok;
        lock (WriteGate)
        {
            change(Current);
            ok = TryWrite(FilePath, Current);
            if (!ok) revertOnFailure?.Invoke(Current);
        }
        Changed?.Invoke();
        return ok;
    }

    /// <summary>화면 상태(창 크기·그룹 접힘 등) 저장 — 열린 터미널에 설정을 다시 보내지 않는다. 실패하면 false (로그만)</summary>
    public static bool UpdateState(Action<AppSettings> change)
    {
        lock (WriteGate)
        {
            change(Current);
            return TryWrite(FilePath, Current);
        }
    }

    /// <summary>공통 설정 변경 (언어·로그인). 저장에 실패하면 false — Update 와 같다 (revertOnFailure 로 메모리 값 되돌리기)</summary>
    public static bool UpdateGlobal(Action<AppSettings> change, Action<AppSettings>? revertOnFailure = null)
    {
        bool ok;
        lock (WriteGate)
        {
            change(Global);
            ok = TryWrite(GlobalPath, Global);
            if (!ok) revertOnFailure?.Invoke(Global);
        }
        Changed?.Invoke();
        return ok;
    }

    /// <summary>공통 설정의 상태 값 저장 (새 버전 확인 시각 등) — 열린 터미널에 설정을 다시 보내지 않는다. 실패하면 false (로그만)</summary>
    public static bool UpdateGlobalState(Action<AppSettings> change)
    {
        lock (WriteGate)
        {
            change(Global);
            return TryWrite(GlobalPath, Global);
        }
    }
}

/// <summary>SSH 서버 호스트키 지문 저장소 ("host:port" → "keytype SHA256:...")</summary>
/// <remarks>
/// known_hosts.json 을 읽지 못하면(손상·다른 PC 파일, .bak 복구도 실패) 빈 목록으로 보지 않는다 — 그러면 모든 서버가
/// "처음 보는 서버" 가 되어 비대화형 연결이 키를 전부 자동 신뢰(accept-new)하고 바뀐 키 경고도 사라진다.
/// 대신 <see cref="LoadFailed"/> 를 켜고 <see cref="Get"/> 이 어떤 지문과도 같지 않은 <see cref="UnavailableMark"/> 를 돌려준다:
/// 호출하는 쪽은 "저장값과 다름" 으로 처리하게 된다 (VerifyAcceptNew·WinRM 은 거부, 대화형 접속은 확인 창).
/// 그동안 Set 은 파일에 쓰지 않고(손상된 원본 위에 키 하나짜리 목록을 쓰면 나머지 서버가 다시 accept-new 가 됨)
/// 이번 실행 동안만 기억한다. 파일을 고치거나 지우면(수정 시각·크기가 바뀌면) 다시 읽는다.
/// </remarks>
public static class KnownHostStore
{
    private static readonly object Gate = new();
    // 읽기 실패를 한 번만 처리 (Get 마다 .corrupt 사본과 경고가 새로 생기던 문제). 같은 파일(경로·수정 시각·크기)이면 다시 읽지 않는다
    private static (string path, DateTime stamp, long length)? _failedFile;
    // 파일을 읽지 못하는 동안 대화형 확인 창에서 신뢰한 키 (이번 실행에서만)
    private static readonly Dictionary<string, string> SessionTrust = new();
    // 거부 표시(REJECTED)를 파일에 쓰지 못했을 때 이번 실행 동안 유지한다 (대화형 거부·비대화형 accept-new 차단 유지)
    private static readonly Dictionary<string, string> SessionRejected = new(StringComparer.Ordinal);

    /// <summary>known_hosts.json 을 읽지 못해 저장된 호스트키를 확인할 수 없는 상태</summary>
    public static bool LoadFailed { get; private set; }

    /// <summary>LoadFailed 동안 Get 이 돌려주는 값 — 어떤 지문과도 같지 않다 (호출하는 쪽이 "저장된 값과 다름" 으로 처리)</summary>
    public static string UnavailableMark => L.T("(known_hosts.json 을 읽지 못해 저장된 호스트키를 확인할 수 없음)");

    // 마지막으로 읽은 목록과 그 파일(경로·수정 시각·크기). 파일이 그대로면 다시 읽지 않는다 —
    // 접속(호스트키 확인)·일괄 실행 때마다 파일 전체를 DPAPI 로 풀고 JSON 을 다시 읽던 것을 줄인다. 손으로 고치면 시각·크기가 바뀌어 다시 읽는다
    private static Dictionary<string, string>? _cache;
    private static (string path, DateTime stamp, long length)? _cacheFile;

    private static (string path, DateTime stamp, long length) Stamp(string path)
    {
        var info = new FileInfo(path);
        return (path, info.LastWriteTimeUtc, info.Length);
    }

    /// <summary>읽은 목록. 읽지 못했으면 null (LoadFailed). Gate 안에서 부른다 (돌려준 사전은 캐시 — Set/Remove 만 고친다)</summary>
    private static Dictionary<string, string>? TryLoad()
    {
        var path = AppPaths.KnownHostsFile;
        var exists = File.Exists(path);
        // 원본이 없어도 직전 저장본(.bak)이 있으면 LoadProtected 가 그것으로 복구한다 (빈 목록이면 모든 서버가 "처음 보는 서버" 가 된다)
        if (!exists && !File.Exists(SafeFile.BackupPath(path))) { LoadFailed = false; _failedFile = null; _cache = null; _cacheFile = null; return new Dictionary<string, string>(); }
        if (SafeFile.IsLockedUnread(path)) { LoadFailed = true; _cache = null; _cacheFile = null; return null; }
        var stamp = exists ? Stamp(path) : (path, DateTime.MinValue, -1L);
        if (_failedFile is { } f && f == stamp) { LoadFailed = true; return null; }
        if (_cache != null && _cacheFile is { } c && c == stamp) { LoadFailed = false; return _cache; }
        _cache = null;
        _cacheFile = null;
        var all = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<Dictionary<string, string>>(s),
            () => new Dictionary<string, string>(), out var failed);
        if (failed)
        {
            _failedFile = stamp;
            if (!LoadFailed)
                lock (SafeFile.LoadWarnings)
                    SafeFile.LoadWarnings.Add(L.T("저장된 SSH 호스트키를 확인할 수 없어, 파일을 복구하거나 지울 때까지 접속할 때마다 호스트키를 확인합니다 (Claude 일괄 실행·SFTP 의 자동 신뢰는 거부)."));
            LoadFailed = true;
            return null;
        }
        LoadFailed = false;
        _failedFile = null;
        SessionTrust.Clear();
        // 평문 파일을 읽으며 암호화해 다시 썼을 수 있다 — 지금 파일 기준으로 기억
        try { if (File.Exists(path)) { _cache = all; _cacheFile = Stamp(path); } } catch { }
        return all;
    }

    /// <summary>목록(캐시)을 파일에 쓴다. 실패하면 캐시를 버려 다음 읽기가 파일 내용으로 돌아가게 한 뒤 예외를 다시 던진다</summary>
    private static void Write(Dictionary<string, string> all)
    {
        var path = AppPaths.KnownHostsFile;
        try
        {
            if (!SafeFile.EnsureOriginalPreserved(path))
                throw new IOException(SafeFile.BlockedSaveMessage(path, L.T("known_hosts.json 을 읽지 못했고 원본 사본도 만들지 못해, 덮어쓰지 않도록 저장하지 않았습니다.")));
            SafeFile.WriteProtected(path, JsonSerializer.Serialize(all, WriteOptions));
            _cache = all;
            _cacheFile = Stamp(path);
        }
        catch
        {
            _cache = null;
            _cacheFile = null;
            throw;
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>저장된 호스트키 목록 (화면 표시용). 파일을 읽지 못했으면 이번 실행에서 신뢰한 키만</summary>
    public static Dictionary<string, string> Load()
    {
        lock (Gate)
        {
            var all = TryLoad() ?? SessionTrust;
            var result = new Dictionary<string, string>(all.Count + SessionRejected.Count);
            // 손으로 고친 파일 등의 null 값은 건너뛴다 (Normalize 에서 예외가 나 설정 화면이 열리지 않게)
            // FindEntry 와 같게 대소문자 무시로 중복을 합치되, 하나라도 REJECTED 이면 REJECTED 를 우선한다
            foreach (var kv in all)
            {
                if (kv.Value == null) continue;
                var norm = Normalize(kv.Value);
                if (FindEntry(result, kv.Key) is { } existing && IsRejected(existing) && !IsRejected(norm)) continue;
                RemoveMatchingKeys(result, kv.Key);
                result[kv.Key] = norm;
            }
            foreach (var kv in SessionRejected)
                if (kv.Value != null)
                {
                    RemoveMatchingKeys(result, kv.Key);
                    result[kv.Key] = Normalize(kv.Value);
                }
            return result;
        }
    }

    /// <summary>
    /// 서명 알고리즘 이름 → 키 형식 이름. SSH.NET 의 HostKeyName 은 협상된 서명 알고리즘(rsa-sha2-512 등)이라
    /// 같은 RSA 키라도 서버 설정·버전에 따라 ssh-rsa / rsa-sha2-256 / rsa-sha2-512 로 달라진다. 지문(SHA256)은 키 자체의 것이라 형식만 맞춘다.
    /// 호스트 인증서("ssh-ed25519-cert-v01@openssh.com")도 지문은 그 안의 키 것이므로 키 형식으로 — 서버가 인증서를 도입해도 키가 바뀐 것이 아니다.
    /// </summary>
    public static string KeyType(string algorithm)
    {
        const string cert = "-cert-v01@openssh.com";
        var type = algorithm.EndsWith(cert, StringComparison.Ordinal) ? algorithm[..^cert.Length] : algorithm;
        return type is "rsa-sha2-256" or "rsa-sha2-512" ? "ssh-rsa" : type;
    }

    /// <summary>
    /// 저장값 "형식 SHA256:..." (거부 표시 "REJECTED " 포함)의 형식 부분을 키 형식으로 맞춘다 — 예전에 "rsa-sha2-512 SHA256:..." 로
    /// 저장된 값이 새 지문("ssh-rsa SHA256:...")과 같게 비교되도록. SHA256 부분은 그대로라 다른 키가 같아지지 않는다. WinRM(x509) 등 다른 값은 그대로
    /// </summary>
    public static string Normalize(string value)
    {
        // JSON 의 null 값("key": null)은 그대로 — 예전처럼 "저장된 값 없음" 으로 다룬다
        if (string.IsNullOrEmpty(value)) return value;
        var prefix = IsRejected(value) ? RejectedPrefix : "";
        var body = value[prefix.Length..];
        var sp = body.IndexOf(' ');
        if (sp <= 0) return value;
        var type = KeyType(body[..sp]);
        return type == body[..sp] ? value : prefix + type + body[sp..];
    }

    /// <summary>
    /// 키 조회: 정확히 일치하는 키 → 대소문자 무시 순으로 찾되, 혼재된 중복 키 중 하나라도 REJECTED 이면 REJECTED 를 우선한다.
    /// </summary>
    private static string? FindEntry(Dictionary<string, string> dict, string key)
    {
        string? exact = null;
        if (dict.TryGetValue(key, out var e) && e != null)
        {
            var norm = Normalize(e);
            if (IsRejected(norm)) return norm;
            exact = norm;
        }
        string? fallback = null;
        foreach (var kv in dict)
        {
            if (kv.Value == null) continue;
            if (!string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            var norm = Normalize(kv.Value);
            if (IsRejected(norm)) return norm;
            fallback ??= norm;
        }
        return exact ?? fallback;
    }

    private static bool RemoveMatchingKeys(Dictionary<string, string> dict, string key)
    {
        if (dict.Count == 0) return false;
        List<string>? toRemove = null;
        foreach (var k in dict.Keys)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) (toRemove ??= new()).Add(k);
        if (toRemove == null) return false;
        foreach (var k in toRemove) dict.Remove(k);
        return true;
    }

    /// <summary>
    /// 저장된 지문. 처음 보는 서버면 null. 파일을 읽지 못했으면 <see cref="UnavailableMark"/> (이번 실행에서 확인 창으로 신뢰한 키는 그 값)
    /// </summary>
    public static string? Get(string key)
    {
        lock (Gate)
        {
            if (FindEntry(SessionRejected, key) is { } rej) return rej;
            if (TryLoad() is { } all) return FindEntry(all, key);
            return FindEntry(SessionTrust, key) ?? UnavailableMark;
        }
    }

    // 사용자가 대화형 확인 창에서 거부한 키 표시 ("REJECTED " + 지문)
    private const string RejectedPrefix = "REJECTED ";
    public static string RejectedMark(string fingerprint) => RejectedPrefix + fingerprint;
    public static bool IsRejected(string value) => value.StartsWith(RejectedPrefix, StringComparison.Ordinal);

    public static void Set(string key, string value)
    {
        value = Normalize(value);
        var rejected = IsRejected(value);
        lock (Gate)
        {
            if (TryLoad() is not { } all)
            {
                RemoveMatchingKeys(SessionTrust, key);
                RemoveMatchingKeys(SessionRejected, key);
                if (rejected) SessionRejected[key] = value;
                else SessionTrust[key] = value;
                return;   // 손상된 원본 위에 쓰지 않는다
            }
            if (all.TryGetValue(key, out var old) && old == value &&
                !all.Keys.Any(k => k != key && string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
            {
                RemoveMatchingKeys(SessionRejected, key);
                return;   // 같은 값이면 파일을 다시 쓰지 않는다
            }
            if (RemoveMatchingKeys(all, key)) SshServerOs.ForgetSeen();   // 다른 키로 바뀜 — 서버를 다시 깔았을 수 있다
            all[key] = value;
            try
            {
                Write(all);
                RemoveMatchingKeys(SessionRejected, key);
            }
            catch
            {
                if (rejected)
                {
                    RemoveMatchingKeys(SessionRejected, key);
                    SessionRejected[key] = value;
                    return;   // 거부 기록을 잃지 않는다 (대화형 거부 표시·비대화형 accept-new 차단 유지)
                }
                throw;
            }
        }
    }

    public static void Remove(string key)
    {
        lock (Gate)
        {
            if (TryLoad() is not { } all)
            {
                RemoveMatchingKeys(SessionTrust, key);
                RemoveMatchingKeys(SessionRejected, key);
                return;
            }
            if (RemoveMatchingKeys(all, key))
            {
                SshServerOs.ForgetSeen();
                Write(all);
            }
            RemoveMatchingKeys(SessionRejected, key);
        }
    }
}
