using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Nubis;

/// <summary>
/// 로그인 계정별 프로필 폴더 (%APPDATA%\Nubis\users\&lt;제공자&gt;_&lt;계정 ID&gt;).
/// 호스트·Vault·클라우드 프로필·known_hosts·Claude 작업 폴더·감사 로그·화면 설정이 계정마다 따로 저장된다.
/// 암호화는 Windows 계정 단위(DPAPI)라, 같은 Windows 계정을 쓰는 사람끼리 파일을 직접 푸는 것까지 막지는 못한다
/// (앱 화면에서 섞이지 않게 나누는 것).
/// </summary>
public static class Profiles
{
    /// <summary>프로필로 옮기는 데이터 (로그인을 켜기 전 공통 폴더에 있던 것)</summary>
    public static readonly string[] DataFiles = { "hosts.json", "cloud_profiles.json", "known_hosts.json", "vault.json", "k8s_clusters.json", "claude_audit.log" };
    public static readonly string[] DataDirs = { "claude" };

    /// <summary>
    /// 프로필 이름: 제공자 + 바뀌지 않는 계정 ID (GitHub 사용자 번호 등. 아이디를 바꿔도 같은 프로필).
    /// ID 가 없으면 계정 이름. 파일 이름에 쓸 수 없는 문자는 _ 로.
    /// </summary>
    public static string Key(LoginProviderKind provider, string id, string account)
    {
        var raw = (id ?? "").Trim().Length > 0 ? id!.Trim() : (account ?? "").Trim().ToLowerInvariant();
        var sb = new StringBuilder();
        foreach (var ch in raw)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '@' ? ch : '_');
        var safe = sb.ToString();
        while (safe.Contains("..")) safe = safe.Replace("..", "_");
        safe = safe.Trim('.', '_');
        if (safe.Length == 0) safe = "user";
        if (safe.Length > 80)
        {
            var prefix = safe[..62].TrimEnd('.', '_');
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw)), 0, 8).ToLowerInvariant();
            safe = prefix.Length > 0 ? $"{prefix}-{hash}" : hash;
        }
        return $"{provider.ToString().ToLowerInvariant()}_{safe}";
    }

    /// <summary>이번 실행에서 인증된(또는 선택된) 프로필 키 (ClaimOwner 실패로 이전 폴더를 써도 소유자 판별이 어긋나지 않게 별도 기록)</summary>
    public static string? ActiveKey { get; set; }

    private static readonly System.Collections.Generic.HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>평문 settings.json 에서 읽은 프로필 키가 users 폴더 안의 단일 폴더 이름인지 검증 (경로 탈출 방지)</summary>
    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 120) return false;
        if (key != key.Trim() || key[^1] == '.' || key is "." or ".." || key.Contains("..", StringComparison.Ordinal)) return false;
        if (key.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) return false;
        if (key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var dot = key.IndexOf('.');
        var stem = dot >= 0 ? key[..dot] : key;
        return !ReservedNames.Contains(stem);
    }

    private static string? SafeChildDir(string usersDir, string? key)
    {
        if (!IsValidKey(key)) return null;
        try
        {
            var root = Path.GetFullPath(usersDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var child = Path.GetFullPath(Path.Combine(usersDir, key!));
            return child.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(child), key, StringComparison.OrdinalIgnoreCase)
                ? child : null;
        }
        catch { return null; }
    }

    public static string Dir(string key) =>
        SafeChildDir(AppPaths.UsersDir, key) ?? throw new ArgumentException($"Invalid profile key: {key}", nameof(key));

    /// <summary>
    /// 시작할 때 쓸 프로필: 로그인을 쓰면 로그인한 계정의 프로필, 로그인을 껐어도 소유자 프로필이 있으면 그것,
    /// 둘 다 아니면 null (공통 폴더를 그대로 씀).
    /// </summary>
    public static string? Choose(LoginConfig cfg, string? signedInKey, Func<string, bool> profileExists)
    {
        if (cfg.Enabled) return IsValidKey(signedInKey) ? signedInKey : null;
        var hasOwner = IsValidKey(cfg.OwnerKey) && profileExists(cfg.OwnerKey);
        var hasPrev = IsValidKey(cfg.PreviousOwnerKey) && profileExists(cfg.PreviousOwnerKey);
        if (hasOwner || (IsValidKey(cfg.OwnerKey) && hasPrev)) return cfg.OwnerKey;
        return hasPrev ? cfg.PreviousOwnerKey : null;
    }

    /// <summary>
    /// 소유자 변경 시 PreviousOwnerKey 를 갱신한다.
    /// 아직 옮겨지지 않은 이전 소유자(PreviousOwnerKey)에 데이터가 있고 현재 소유자(OwnerKey)에 데이터가 없으면
    /// A→B→C 연쇄 변경에서 A 의 데이터를 잃지 않도록 기존 PreviousOwnerKey 를 유지한다.
    /// </summary>
    internal static string NextPreviousOwnerKey(string currentOwnerKey, string previousOwnerKey, Func<string, bool> hasUserData)
    {
        var currentValid = IsValidKey(currentOwnerKey);
        if (previousOwnerKey.Length > 0 && IsValidKey(previousOwnerKey)
            && !(currentValid && hasUserData(currentOwnerKey)) && hasUserData(previousOwnerKey))
            return previousOwnerKey;
        return currentValid ? currentOwnerKey : "";
    }

    /// <summary>
    /// 로그인을 켜기 전 공통 폴더의 데이터를 소유자 프로필로 옮긴다. 프로필에 이미 같은 파일이 있으면 건드리지 않는다.
    /// 옮긴 항목 수를 돌려준다.
    /// </summary>
    /// <param name="warn">
    /// 일부를 옮기지 못했을 때 알린다 (예: hosts.json 은 옮겼는데 vault.json 은 못 옮김 → 호스트가 가리키는 Vault 계정이 없어 보인다).
    /// 다음 실행 때 다시 시도하지만, 그 사이 프로필 쪽에 같은 파일이 새로 생기면 더는 옮기지 않으므로 조용히 넘기지 않는다.
    /// </param>
    public static int ClaimLegacy(string rootDir, string profileDir, Action<string>? warn = null)
    {
        if (SecureTempFile.HasReparsePoint(rootDir) || SecureTempFile.HasReparsePoint(profileDir))
        {
            warn?.Invoke(L.F("로그인 전 데이터 일부를 프로필로 옮기지 못했습니다:\n{0}\n{1}\n→ {2}\n\n다른 프로그램이 파일을 쓰고 있지 않은지 확인한 뒤 Nubis 를 다시 시작하면 다시 옮깁니다. 그 전에 같은 데이터를 새로 만들면 자동으로 옮기지 않으니 직접 옮기세요.",
                "reparse point", rootDir, profileDir));
            return 0;
        }
        Directory.CreateDirectory(profileDir);
        var moved = 0;
        var failed = new System.Collections.Generic.List<string>();
        foreach (var f in DataFiles)
        {
            var src = Path.Combine(rootDir, f);
            var dst = Path.Combine(profileDir, f);
            if (SecureTempFile.HasReparsePoint(src) || SecureTempFile.HasReparsePoint(dst))
            {
                failed.Add($"{f} (reparse point)");
                continue;
            }
            var movedThis = false;
            if (File.Exists(src) && !File.Exists(dst))
            {
                try { File.Move(src, dst); moved++; movedThis = true; }
                catch (Exception ex) { failed.Add($"{f} ({ex.Message.Split('\n')[0]})"); }
            }
            ClaimBackup(src, dst, movedThis, failed);
        }
        foreach (var d in DataDirs)
        {
            var src = Path.Combine(rootDir, d);
            var dst = Path.Combine(profileDir, d);
            if (SecureTempFile.HasReparsePoint(src) || SecureTempFile.HasReparsePoint(dst))
            {
                failed.Add($"{d}\\ (reparse point)");
                continue;
            }
            if (!Directory.Exists(src) || Directory.Exists(dst)) continue;
            try { Directory.Move(src, dst); moved++; }
            catch (Exception ex) { failed.Add($"{d}\\ ({ex.Message.Split('\n')[0]})"); }
        }
        if (failed.Count > 0)
            warn?.Invoke(L.F("로그인 전 데이터 일부를 프로필로 옮기지 못했습니다:\n{0}\n{1}\n→ {2}\n\n다른 프로그램이 파일을 쓰고 있지 않은지 확인한 뒤 Nubis 를 다시 시작하면 다시 옮깁니다. 그 전에 같은 데이터를 새로 만들면 자동으로 옮기지 않으니 직접 옮기세요.",
                string.Join("\n", failed), rootDir, profileDir));
        return moved;
    }

    /// <summary>
    /// 공통 폴더에 남은 직전 저장본(.bak)을 정리한다. 원본이 공통 폴더에 그대로 있으면(못 옮겼거나 프로필에 이미 있음) 짝이 맞으니 건드리지 않는다.
    /// 원본이 공통 폴더에서 없어졌는데 .bak 만 남으면, 나중에 공통 폴더로 시작할 때 오래된 .bak 이 "복구" 로 되살아난다 —
    /// 방금 원본을 옮겼거나 프로필에 같은 파일이 아직 없으면 .bak 도 프로필로 옮기고, 프로필에 이미 자기 데이터가 있으면 지운다.
    /// </summary>
    private static void ClaimBackup(string src, string dst, bool movedThis, System.Collections.Generic.List<string> failed)
    {
        var srcBak = SafeFile.BackupPath(src);
        var dstBak = SafeFile.BackupPath(dst);
        if (SecureTempFile.HasReparsePoint(srcBak) || SecureTempFile.HasReparsePoint(dstBak))
        {
            failed.Add($"{Path.GetFileName(srcBak)} (reparse point)");
            return;
        }
        if (SecureTempFile.HasReparsePoint(src) || SecureTempFile.HasReparsePoint(dst)) return;
        if (!File.Exists(srcBak) || File.Exists(src)) return;
        try
        {
            if (!File.Exists(dstBak) && (movedThis || !File.Exists(dst))) File.Move(srcBak, dstBak);
            else File.Delete(srcBak);
        }
        catch (Exception ex) { failed.Add($"{Path.GetFileName(srcBak)} ({ex.Message.Split('\n')[0]})"); }
    }

    /// <summary>
    /// 소유자가 처음 로그인했을 때: 로그인 방식을 바꾼 경우 예전 프로필을 새 이름으로 옮기고,
    /// 로그인을 켜기 전 공통 폴더의 데이터를 넘겨받는다.
    /// </summary>
    public static bool ClaimOwner(LoginConfig cfg, string dir, string rootDir, string usersDir)
    {
        var hadPrevious = cfg.PreviousOwnerKey.Length > 0;
        var ok = ClaimOwner(cfg, dir, rootDir, usersDir, ShowWarning);
        // 끝났으면 예전 소유자 이름을 settings.json 에서도 지운다 — 남아 있으면 나중에 그 이름의 (별개) 프로필이 새 소유자 프로필로 옮겨질 수 있다
        if (ok && hadPrevious) SettingsStore.UpdateGlobal(s => s.Login.PreviousOwnerKey = "");
        return ok;
    }

    /// <summary>
    /// ClaimOwner 본체. 예전 프로필을 옮기지 못하면 warn 으로 알리고, 새 폴더를 만들지 않는다 (PreviousOwnerKey 가 남아 다음 실행 때 다시 시도).
    /// 새 프로필에 이미 데이터가 있으면 합치지 않고 알린다. 옮겼으면 true, 옮길 것이 없었어도 true, 실패·충돌이면 false.
    /// true 로 끝나면 cfg.PreviousOwnerKey 를 비운다 (메모리 값만 — 4개 인자 오버로드가 settings.json 에도 저장).
    /// </summary>
    public static bool ClaimOwner(LoginConfig cfg, string dir, string rootDir, string usersDir, Action<string>? warn)
    {
        var done = ClaimOwnerCore(cfg, dir, rootDir, usersDir, warn);
        if (done) cfg.PreviousOwnerKey = "";
        return done;
    }

    private static bool ClaimOwnerCore(LoginConfig cfg, string dir, string rootDir, string usersDir, Action<string>? warn)
    {
        if (SecureTempFile.HasReparsePoint(rootDir) || SecureTempFile.HasReparsePoint(usersDir) || SecureTempFile.HasReparsePoint(dir))
        {
            warn?.Invoke(L.F("예전 소유자 프로필을 새 프로필로 옮기지 못했습니다: {0}\n{1}\n→ {2}\n\n다른 프로그램(탐색기·다른 Nubis 등)이 폴더를 쓰고 있지 않은지 확인한 뒤 Nubis 를 다시 시작하면 다시 옮깁니다.",
                "reparse point", usersDir, dir));
            return false;
        }
        var prev = SafeChildDir(usersDir, cfg.PreviousOwnerKey);
        if (prev != null && SecureTempFile.HasReparsePoint(prev))
        {
            warn?.Invoke(L.F("예전 소유자 프로필을 새 프로필로 옮기지 못했습니다: {0}\n{1}\n→ {2}\n\n다른 프로그램(탐색기·다른 Nubis 등)이 폴더를 쓰고 있지 않은지 확인한 뒤 Nubis 를 다시 시작하면 다시 옮깁니다.",
                "reparse point", prev, dir));
            return false;
        }
        if (prev != null && Directory.Exists(prev) && !SamePath(prev, dir) && !(HasUserData(dir) && !HasUserData(prev)))
        {
            if (HasUserData(dir))
            {
                // 둘 다 데이터가 있으면 어느 쪽이 맞는지 알 수 없어 합치지 않는다
                warn?.Invoke(L.F("예전 소유자 프로필({0})과 새 프로필({1})에 모두 데이터가 있어 자동으로 합치지 않았습니다.\n필요하면 Nubis 를 끈 뒤 직접 옮기세요:\n{2}\n→ {3}",
                    cfg.PreviousOwnerKey, Path.GetFileName(dir), prev, dir));
                ClaimLegacy(rootDir, dir, warn);
                return false;
            }
            string? aside = null;
            var movedAside = false;
            try
            {
                Directory.CreateDirectory(usersDir);
                if (Directory.Exists(dir))
                {
                    // 데이터 없는 새 폴더(예전에 옮기기를 실패한 뒤 만들어진 것 등)는 지우지 않고 옆으로 비켜 둔다
                    aside = UniqueAsidePath(dir, DateTime.Now.ToString("yyyyMMddHHmmss"));
                    Directory.Move(dir, aside);
                    movedAside = true;
                }
                Directory.Move(prev, dir);
            }
            catch (Exception ex)
            {
                if (movedAside && aside != null && !Directory.Exists(dir) && !SecureTempFile.HasReparsePoint(aside)) { try { Directory.Move(aside, dir); } catch { } }
                // 빈 새 폴더를 만들지 않는다 (ClaimLegacy 도 건너뜀) — PreviousOwnerKey 가 남아 있어 다음 실행 때 다시 옮긴다
                warn?.Invoke(L.F("예전 소유자 프로필을 새 프로필로 옮기지 못했습니다: {0}\n{1}\n→ {2}\n\n다른 프로그램(탐색기·다른 Nubis 등)이 폴더를 쓰고 있지 않은지 확인한 뒤 Nubis 를 다시 시작하면 다시 옮깁니다.",
                    ex.Message, prev, dir));
                return false;
            }
        }
        ClaimLegacy(rootDir, dir, warn);
        return true;
    }

    /// <summary>
    /// 이번 실행에 쓸 소유자 폴더. ClaimOwner 가 예전 프로필을 옮기지 못했고(claimed = false) 새 폴더에 데이터가 없으면
    /// 예전 소유자 프로필을 그대로 쓴다 — 새 폴더를 쓰면 빈 호스트 목록으로 시작해 데이터가 사라진 것처럼 보이고,
    /// 그 상태에서 무엇이든 저장하면 다음 실행부터는 "둘 다 데이터 있음" 이 되어 옮기지 못한다.
    /// 옮겼거나, 두 쪽 다 데이터가 있어 합치지 않은 경우는 새 폴더.
    /// </summary>
    public static string DirForRun(LoginConfig cfg, string dir, string usersDir, bool claimed)
    {
        if (claimed || SecureTempFile.HasReparsePoint(usersDir) || SecureTempFile.HasReparsePoint(dir) || HasUserData(dir) || cfg.PreviousOwnerKey.Length == 0) return dir;
        var prev = SafeChildDir(usersDir, cfg.PreviousOwnerKey);
        return prev != null && !SecureTempFile.HasReparsePoint(prev) && Directory.Exists(prev) && !SamePath(prev, dir) ? prev : dir;
    }

    /// <summary>호스트·Vault·클라우드 프로필·Kubernetes 클러스터 파일(또는 그 .bak) 중 하나라도 있는지 (빈 폴더·설정 파일만 있는 폴더는 데이터 없음으로 본다)</summary>
    internal static bool HasUserData(string dir) =>
        !SecureTempFile.HasReparsePoint(dir) && Directory.Exists(dir) && new[] { "hosts.json", "vault.json", "cloud_profiles.json", "k8s_clusters.json" }
            .Any(f =>
            {
                var p = Path.Combine(dir, f);
                var bak = SafeFile.BackupPath(p);
                return (!SecureTempFile.HasReparsePoint(p) && File.Exists(p))
                    || (!SecureTempFile.HasReparsePoint(bak) && File.Exists(bak));
            });

    internal static string UniqueAsidePath(string dir, string stamp)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(dir));
        if (string.IsNullOrEmpty(parent) || SecureTempFile.HasReparsePoint(parent))
            throw new IOException("Refusing to write through a reparse point.");
        var basePath = dir + ".empty-" + stamp;
        var candidate = basePath;
        for (var n = 2; File.Exists(candidate) || Directory.Exists(candidate) || SecureTempFile.HasReparsePoint(candidate); n++)
        {
            if (n > 10_000 || SecureTempFile.HasReparsePoint(parent))
                throw new IOException("Unable to allocate a non-reparse backup path.");
            candidate = $"{basePath}-{n}";
        }
        return candidate;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    /// <summary>앱 시작 중 경고 (테스트 등 WPF 앱이 없으면 표시하지 않음)</summary>
    private static void ShowWarning(string message)
    {
        if (System.Windows.Application.Current == null) return;
        Dialog.Show(message, L.T("프로필 옮기기"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }

    /// <summary>프로필 폴더가 있고 데이터가 하나라도 있는지</summary>
    public static bool Exists(string key) => ExistsIn(Dir(key));

    internal static bool ExistsIn(string dir) =>
        !SecureTempFile.HasReparsePoint(dir) && Directory.Exists(dir) && (DataFiles.Any(f =>
        {
            var p = Path.Combine(dir, f);
            var bak = SafeFile.BackupPath(p);
            return File.Exists(p) || SecureTempFile.HasReparsePoint(p)
                || File.Exists(bak) || SecureTempFile.HasReparsePoint(bak);
        }) || File.Exists(Path.Combine(dir, "settings.json")) || SecureTempFile.HasReparsePoint(Path.Combine(dir, "settings.json")));
}
