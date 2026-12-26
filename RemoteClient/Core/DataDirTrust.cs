using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Nubis;

/// <summary>
/// "이 데이터 폴더는 다른 사용자가 고칠 수 있었다" 는 영구 기록. 앱이 권한을 좁히면(<see cref="DataDirGuard.Prepare"/>) 지금 권한만으로는 그 전에 심어 둔 것을
/// 알 수 없으므로, 좁히기 전에 여기 남기고 내용 확인이 끝날 때까지 의심한다. 설정(SettingsStore)과 Claude 작업 폴더(ClaudeWorkFolder)가 함께 쓰는 하나뿐인 판단이다.
/// - 위치: %LOCALAPPDATA%\Nubis\data-dir-trust\ (데이터 폴더 밖, 프로필 권한으로 보호 + DPAPI). 폴더마다 파일 하나라 다른 데이터 폴더를 쓰는 Nubis 와 부딪히지 않는다
/// - 확인(Reviewed)은 항목(settings.json 경로 · Claude 작업 폴더)마다 따로 끝난다. 폴더가 다시 열리면 모두 처음부터
/// - 읽을 수 없는 기록은 "열려 있었고 확인하지 않음" 으로 본다
/// </summary>
internal static class DataDirTrust
{
    internal const string DirName = "data-dir-trust";

    /// <summary>기록 폴더. 테스트는 시작할 때 임시 폴더로 바꾼다 (NUBIS_DATA_DIR 로는 바뀌지 않는다)</summary>
    internal static string StoreDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.AppName, DirName);

    private sealed class Record
    {
        public string Dir { get; set; } = "";
        public bool Exposed { get; set; }
        public List<string> Reviewed { get; set; } = new();
    }

    private static readonly object Gate = new();
    // 기록하지 못한 폴더 (이번 실행 동안만) — 이때는 권한도 좁히지 않으므로 다음 실행이 다시 알아본다
    private static readonly HashSet<string> Unsaved = new(StringComparer.OrdinalIgnoreCase);

    internal static string KeyOf(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string FileOf(string key) =>
        Path.Combine(StoreDir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())), 0, 16) + ".json");

    /// <summary>path 자신과 모든 상위 폴더</summary>
    private static IEnumerable<string> SelfAndAncestors(string path)
    {
        for (string? p = KeyOf(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p)) yield return p;
    }

    private static Record? Read(string key)
    {
        var file = FileOf(key);
        for (var attempt = 1; File.Exists(file); attempt++)
        {
            try
            {
                var bytes = File.ReadAllBytes(file);
                if (SafeFile.IsProtected(bytes) && JsonSerializer.Deserialize<Record>(SafeFile.UnprotectBytes(bytes)) is { Reviewed: not null } r) return r;
                break;
            }
            catch (IOException) when (attempt < 3) { Thread.Sleep(50); }
            catch { break; }
        }
        return File.Exists(file) ? new Record { Dir = key, Exposed = true } : null;
    }

    private static bool Write(string key, Record r)
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            r.Dir = key;
            SafeFile.WriteProtected(FileOf(key), JsonSerializer.Serialize(r), keepBackup: false);
            return true;
        }
        catch { return false; }
    }

    private static bool Has(Record r, string key) => r.Reviewed.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>다른 사용자가 이 폴더를 고칠 수 있다(있었다)고 남긴다. 디스크에 남겼으면 true — false 면 권한을 좁히면 안 된다</summary>
    internal static bool MarkExposed(string dir)
    {
        var key = KeyOf(dir);
        lock (Gate)
        {
            if (Read(key) is { Exposed: true, Reviewed.Count: 0 } || Write(key, new Record { Exposed = true })) return true;
            Unsaved.Add(key);
            return false;
        }
    }

    /// <summary>이 경로가 다른 사용자가 고칠 수 있었던 데이터 폴더(하위 포함)에 있는지 — 확인이 끝났는지와 무관</summary>
    internal static bool WasExposed(string path)
    {
        lock (Gate) return SelfAndAncestors(path).Any(k => Unsaved.Contains(k) || Read(k) is { Exposed: true });
    }

    /// <summary>열려 있던 폴더에 있고, 그 뒤로 내용을 아직 확인하지 않은 항목인지. 상위 폴더 하나라도 확인 전이면 true</summary>
    internal static bool NeedsReview(string item)
    {
        var key = KeyOf(item);
        lock (Gate) return SelfAndAncestors(key).Any(k => Unsaved.Contains(k) || Read(k) is { Exposed: true } r && !Has(r, key));
    }

    /// <summary>내용을 확인하고 믿기로 한 항목인지 (열린 적이 없는 폴더의 항목도 확인해 둘 수 있다)</summary>
    internal static bool IsReviewed(string item)
    {
        var key = KeyOf(item);
        lock (Gate) return !NeedsReview(key) && SelfAndAncestors(key).Any(k => Read(k) is { } r && Has(r, key));
    }

    /// <summary>
    /// 이 항목의 내용을 확인했다고 남긴다 — 다음부터는 다른 사용자가 고칠 수 없는 동안 그대로 믿는다.
    /// 지금도 다른 사용자가 고칠 수 있으면 확인이 의미가 없으므로 남기지 않는다. 남겼으면 true
    /// </summary>
    internal static bool MarkReviewed(string item)
    {
        var key = KeyOf(item);
        if (DataDirGuard.IsOpenNow(key)) return false;
        lock (Gate)
        {
            if (SelfAndAncestors(key).Any(Unsaved.Contains)) return false;
            var exposed = SelfAndAncestors(key).Select(k => (Key: k, Record: Read(k))).Where(x => x.Record is { Exposed: true }).ToList();
            if (exposed.Count == 0) exposed.Add((key, new Record()));
            foreach (var (k, r) in exposed)
            {
                if (Has(r!, key)) continue;
                r!.Reviewed.Add(key);
                if (!Write(k, r)) return false;
            }
            return true;
        }
    }

    /// <summary>테스트용: 이번 실행의 메모리 기록을 비운다 (다음 실행 흉내)</summary>
    internal static void ForgetSessionForTests() { lock (Gate) Unsaved.Clear(); }
}
