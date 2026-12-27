using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Nubis;

/// <summary>
/// "이 데이터 폴더는 다른 사용자가 고칠 수 있었다" 는 영구 기록. 앱이 권한을 좁히면(<see cref="DataDirGuard.Prepare"/>) 지금 권한만으로는 그 전에 심어 둔 것을
/// 알 수 없으므로, 좁히기 전에 여기 남기고 내용 확인이 끝날 때까지 의심한다. 설정(SettingsStore)과 Claude 작업 폴더(ClaudeWorkFolder)가 함께 쓰는 하나뿐인 판단이다.
/// - 위치: %LOCALAPPDATA%\Nubis\data-dir-trust\ (데이터 폴더 밖, 프로필 권한으로 보호 + DPAPI). 폴더마다 파일 하나라 다른 데이터 폴더를 쓰는 Nubis 와 부딪히지 않는다
/// - 폴더를 옮기면 경로가 바뀌어 기록이 끊기므로, 내용이 있는 채로 처음 보는 폴더와 다른 폴더가 열려 있었다는 기록이 새로 생긴 뒤의 폴더도
///   "옮겨 온 것"(Arrived)으로 보고 똑같이 확인한다 (<see cref="NoteArrival"/>)
/// - 이 사용자가 마지막으로 저장한 설정 표시(Seal)도 함께 둔다 — settings.json 안의 표시는 다른 사용자가 지우거나 예전 것으로 되돌릴 수 있다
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
        /// <summary>다른 사용자가 고칠 수 있었다</summary>
        public bool Exposed { get; set; }
        /// <summary>몇 번째로 열린 것인지 (모든 폴더를 통틀어 1부터) — 시계와 상관없이 앞뒤를 안다</summary>
        public int Epoch { get; set; }
        /// <summary>내용이 다른 폴더에서 옮겨 온 것일 수 있다</summary>
        public bool Arrived { get; set; }
        /// <summary>옮겨 왔을 때 이 사용자가 이미 표시(Seal)를 남기는 버전을 쓰고 있었다. 나중에 계산하면 옮겨 온 뒤에 남긴 표시와 구별할 수 없다</summary>
        public bool SealedBefore { get; set; }
        /// <summary>내용이 있는 이 폴더를 마지막으로 봤을 때 다른 폴더들의 가장 큰 Epoch</summary>
        public int Seen { get; set; }
        /// <summary>마지막으로 봤을 때 비어 있었다 — 내용이 생긴 다음 실행을 처음 보는 것으로 다룬다</summary>
        public bool Empty { get; set; }
        public List<string> Reviewed { get; set; } = new();
        /// <summary>권한이 없어 읽을 수 없는 다른 기록(파일 이름) 중 이미 확인에 반영한 것 — 계속 읽을 수 없어도 실행할 때마다 다시 묻지 않는다</summary>
        public List<string>? Denied { get; set; }
        /// <summary>settings.json 항목: 이 사용자가 마지막으로 저장한 표시 (SettingsSeal)</summary>
        public string? Seal { get; set; }

        [JsonIgnore] public bool Suspect => Exposed || Arrived;
        /// <summary>파일은 있는데 지금 읽지 못해(다른 프로그램이 잠금 · 접근 거부) 대신 만든 기록 — 실제 내용을 모른다. 깨진 파일은 해당하지 않는다</summary>
        [JsonIgnore] public bool Unreadable { get; init; }
        /// <summary><see cref="Unreadable"/> 중 접근 거부 — 잠금과 달리 다음 실행에도 풀리지 않을 수 있다</summary>
        [JsonIgnore] public bool AccessDenied { get; init; }
    }

    private static readonly object Gate = new();
    // 기록하지 못한 폴더 (이번 실행 동안만) — 이때는 권한도 좁히지 않으므로 다음 실행이 다시 알아본다
    private static readonly HashSet<string> Unsaved = new(StringComparer.OrdinalIgnoreCase);
    // 표시(Seal)를 이번 실행에서 처음 남긴 항목 — 예전 버전에서 올라온 첫 실행이 "표시를 지운 것" 으로 보이지 않게
    private static readonly HashSet<string> SealedThisRun = new(StringComparer.OrdinalIgnoreCase);

    internal static string KeyOf(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string FileOf(string key) =>
        Path.Combine(StoreDir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())), 0, 16) + ".json");

    /// <summary>path 자신과 모든 상위 폴더</summary>
    private static IEnumerable<string> SelfAndAncestors(string path)
    {
        for (string? p = KeyOf(path); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p)) yield return p;
    }

    private static Record? Read(string key) => ReadFile(FileOf(key), key);

    private static Record? ReadFile(string file, string key)
    {
        bool unreadable = false, denied = false;
        for (var attempt = 1; File.Exists(file); attempt++)
        {
            try
            {
                var bytes = File.ReadAllBytes(file);
                if (SafeFile.IsProtected(bytes) && JsonSerializer.Deserialize<Record>(SafeFile.UnprotectBytes(bytes)) is { Reviewed: not null } r) return r;
                break;
            }
            catch (IOException) when (attempt < 3) { Thread.Sleep(50); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = true; denied = ex is UnauthorizedAccessException; break; }
            catch { break; }
        }
        return File.Exists(file) ? new Record { Dir = key, Exposed = true, Epoch = 1, Unreadable = unreadable, AccessDenied = denied } : null;
    }

    private static List<(string File, Record Record)> All()
    {
        string[] files;
        try { files = Directory.Exists(StoreDir) ? Directory.GetFiles(StoreDir, "*.json") : Array.Empty<string>(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new() { ("", new Record { Exposed = true, Epoch = 1, Unreadable = true }) }; }
        return files.Select(f => (f, Record: ReadFile(f, ""))).Where(x => x.Record != null).Select(x => (x.f, x.Record!)).ToList();
    }

    private static int LastEpoch(IEnumerable<Record> records) => records.Select(r => r.Exposed ? Math.Max(1, r.Epoch) : 0).DefaultIfEmpty().Max();

    /// <summary>이 폴더와 상위·하위 폴더가 아닌 곳이 마지막으로 열린 번호 (없으면 0). 상위 폴더의 기록은 항목마다 따로 본다</summary>
    /// <param name="unknown">지금 잠겨 있어 읽지 못한 다른 기록이 있다 — 어느 폴더가 몇 번째로 열렸는지 모른다 (번호에는 넣지 않는다)</param>
    /// <param name="denied">권한이 없어 읽지 못한 다른 기록의 파일 이름</param>
    /// <param name="except">이 폴더 아래의 기록은 세지 않는다</param>
    private static int ExposedElsewhere(string key, out bool unknown, out List<string> denied, string? except = null)
    {
        var all = All();
        var mine = SelfAndAncestors(key).Select(FileOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var below = key.TrimEnd('\\') + "\\";
        var locked = all.Where(x => x.Record.Unreadable && !mine.Contains(x.File)).ToList();
        if (locked.Count > 0)
        {
            var own = OwnRecordFiles(key);
            locked.RemoveAll(x => own.Contains(x.File));
        }
        unknown = locked.Any(x => !x.Record.AccessDenied);
        denied = locked.Where(x => x.Record.AccessDenied).Select(x => Path.GetFileName(x.File)).ToList();
        return LastEpoch(all.Where(x => !x.Record.Unreadable && !mine.Contains(x.File) && !x.Record.Dir.StartsWith(below, StringComparison.OrdinalIgnoreCase)
            && (except == null || !x.Record.Dir.StartsWith(except + "\\", StringComparison.OrdinalIgnoreCase))).Select(x => x.Record));
    }

    /// <summary>
    /// 읽지 못해도 "다른 폴더가 열렸다" 는 기록일 수 없는 것 (읽지 못한 기록은 어느 폴더의 것인지 파일 이름으로만 안다): 이 폴더 · 공통 폴더와 그 로그인 프로필들의
    /// settings.json · Claude 작업 폴더 항목, 이 폴더 아래의 프로필 폴더. 기본 위치만 쓰는 사용자도 설정 표시 때문에 이 기록은 있다
    /// </summary>
    private static HashSet<string> OwnRecordFiles(string key)
    {
        static string[] ProfilesOf(string dir)
        {
            try { return Directory.Exists(Path.Combine(dir, "users")) ? Directory.GetDirectories(Path.Combine(dir, "users")) : Array.Empty<string>(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }
        var root = Path.GetDirectoryName(key) is { } users && Path.GetFileName(users).Equals("users", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(users) : null;
        return new[] { key, root }.OfType<string>().SelectMany(d => ProfilesOf(d).Prepend(d)).SelectMany(d => new[] { "settings.json", "claude" }.Select(n => Path.Combine(d, n)))
            .Concat(ProfilesOf(key)).Select(p => FileOf(KeyOf(p))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 로그인 프로필(공통 폴더\users\계정)이고 공통 폴더도 열려 있었으면 그 users 폴더: 다른 계정의 프로필은 같은 데이터 폴더의 일부라 함께 열려 있었을 뿐
    /// 거기서 옮겨 온 것이 아니다. 이 프로필의 내용은 공통 폴더의 기록으로 확인한다 — 그 확인이 하나라도 끝났거나 공통 폴더가 열린 적이 없으면 null (다른 프로필도 센다).
    /// 공통 폴더의 기록을 지금 읽지 못해도 null — 열려 있었는지 모른 채 다른 프로필을 빼면, 본 번호(Seen)만 올라가 다시는 확인하지 않는다
    /// </summary>
    private static string? SharedUsersDir(string key)
    {
        if (Path.GetDirectoryName(key) is not { } users || !Path.GetFileName(users).Equals("users", StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(users) is not { } root || Read(root) is not { Exposed: true, Unreadable: false } r) return null;
        return r.Reviewed.Any(x => x.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase)) ? null : users;
    }

    private static bool Write(string key, Record r)
    {
        if (r.Unreadable) return false;   // 읽지 못해 대신 만든 기록으로 실제 기록을 덮지 않는다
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
            var r = Read(key) ?? new Record();
            // 지금 읽지 못하면 예전 확인이 남아 있을 수 있다 — 남긴 것으로 치고 좁히면 다음 실행이 그 확인을 믿는다
            if (r.Unreadable) { Unsaved.Add(key); return false; }
            if (r is { Exposed: true, Reviewed.Count: 0 }) return true;
            r.Exposed = true;
            // 읽지 못한 기록의 번호는 모르므로 다른 폴더가 이미 본 번호(Seen)보다도 크게 — 같은 번호를 다시 쓰면 그 폴더가 새로 열린 것을 알아보지 못한다
            var all = All().Select(x => x.Record).ToList();
            r.Epoch = all.Select(x => x.Seen).Append(LastEpoch(all)).Max() + 1;
            r.Reviewed.Clear();
            if (Write(key, r)) return true;
            Unsaved.Add(key);
            return false;
        }
    }

    /// <summary>
    /// 데이터 폴더를 쓰기 전에 (NUBIS_DATA_DIR 폴더 · 기본 위치 · 로그인 프로필): 내용이 다른 사용자가 고칠 수 있었던 폴더에서 옮겨 온 것일 수 있으면 그렇게 남긴다.
    /// - 다른 폴더가 열려 있었다는 기록이, 이 폴더를 마지막으로 본 뒤에 생겼다 (함께 열려 있던 같은 공통 폴더의 다른 계정 프로필은 다른 폴더가 아니다 — SharedUsersDir)
    /// - NUBIS_DATA_DIR 폴더인데 내용이 있는 채로 처음 본다 (기록을 남기지 않던 예전 버전이 쓰던 폴더에서 옮겼을 수 있다). 이미 아는 폴더 아래의 프로필은 새로 온 것이 아니다
    /// 비어 있는 채로 켠 것은 확인한 것이 아니다 — 빈 목록을 보고 예전 파일을 복사해 넣는 순서가 흔하므로, 내용이 생긴 다음 실행에서 확인한다.
    /// 비어 있는 동안 상위 폴더(공통 폴더)의 기록에 남은 확인도 빈 내용을 본 것이라 함께 지운다 (새 계정의 빈 프로필을 켠 뒤 예전 프로필을 복사).
    /// 기본 위치만 쓰는 사용자에게는 아무것도 남기지 않는다. 예외를 던지지 않는다
    /// </summary>
    internal static void NoteArrival(string dir, bool overridden)
    {
        var key = KeyOf(dir);
        lock (Gate)
        {
            var r = Read(key);
            // 이 폴더의 기록을 지금 읽지 못한다 — 비어 있었는지 · 어디까지 봤는지 모르므로 이번 실행은 의심하고, 기록은 그대로 두어 다음 실행이 판단한다
            if (r is { Unreadable: true }) { Unsaved.Add(key); return; }
            var elsewhere = ExposedElsewhere(key, out var unknown, out var denied);
            var empty = !HasContent(key);
            // 다른 기록이 잠겨 있으면 그 사이 새로 열린 폴더가 있는지 모른다 — 이번 실행만 의심하고, 본 것으로도 옮겨 온 것으로도 남기지 않는다
            if (unknown && !empty) { Unsaved.Add(key); return; }
            // 접근 거부는 잠금과 달리 저절로 풀리지 않는다 — 처음 보는 것이면 옮겨 온 것으로 보고 한 번만 확인한다. 다시 읽히면 목록에서 빼, 또 거부되면 다시 확인한다
            var known = r?.Denied ?? new List<string>();
            var newlyDenied = denied.Except(known, StringComparer.OrdinalIgnoreCase).Any();
            var sameDenied = !newlyDenied && known.Count == denied.Count;
            if (r == null ? !overridden && elsewhere == 0 && !newlyDenied : empty ? r.Empty : !r.Empty && elsewhere <= r.Seen && sameDenied) return;
            // 본 번호(Seen)에는 다른 계정의 프로필도 넣는다 — 공통 폴더의 확인이 끝난 뒤에 그 번호가 새로 열린 것으로 보이지 않게
            var arrivedFrom = SharedUsersDir(key) is { } users ? ExposedElsewhere(key, out _, out _, except: users) : elsewhere;
            // 비어 있는 채로만 본 이 폴더 자신의 기록은 아는 폴더로 치지 않는다 (열린 기록이 하나도 없는 PC 에서도 복사해 넣은 것을 확인한다)
            var fromElsewhere = newlyDenied || arrivedFrom > (r?.Seen ?? 0) || !SelfAndAncestors(key).Skip(r is { Empty: true } ? 1 : 0).Any(k => Read(k) != null);
            if (r is { Empty: true } && !empty)
            {
                r.Reviewed.Clear();
                // 지우지 못하면 이번 실행은 의심하고, 비어 있었다는 기록을 남겨 두어 다음 실행이 다시 지운다
                if (!ForgetReviewsBelow(key)) { Unsaved.Add(key); return; }
            }
            r ??= new Record();
            if (fromElsewhere && !empty)
            {
                r.Arrived = true;
                r.SealedBefore = All().Any(x => x.Record.Seal != null && !SealedThisRun.Contains(x.Record.Dir));
                r.Reviewed.Clear();
            }
            r.Seen = empty ? 0 : elsewhere;
            r.Empty = empty;
            r.Denied = empty || denied.Count == 0 ? null : denied;   // 비어 있을 때 본 것은 확인한 것이 아니다
            if (!Write(key, r)) Unsaved.Add(key);
        }
    }

    /// <summary>상위 폴더의 기록에서 이 폴더 아래 항목의 확인을 지운다. 기록을 읽지 못하면 지울 확인이 있는지 알 수 없으므로 지우지 못한 것(false)이다</summary>
    private static bool ForgetReviewsBelow(string key)
    {
        foreach (var k in SelfAndAncestors(key).Skip(1))
            if (Read(k) is { } r && (r.Unreadable || r.Reviewed.RemoveAll(x => x.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase)) > 0 && !Write(k, r))) return false;
        return true;
    }

    private static bool HasContent(string dir)
    {
        try { return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>이 경로가 다른 사용자가 고칠 수 있었던 데이터 폴더(하위 포함)에 있는지 — 확인이 끝났는지와 무관</summary>
    internal static bool WasExposed(string path)
    {
        lock (Gate) return SelfAndAncestors(path).Any(k => Unsaved.Contains(k) || Read(k) is { Exposed: true });
    }

    /// <summary>열려 있었거나 옮겨 온 폴더에 있고, 그 뒤로 내용을 아직 확인하지 않은 항목인지. 상위 폴더 하나라도 확인 전이면 true</summary>
    internal static bool NeedsReview(string item)
    {
        var key = KeyOf(item);
        lock (Gate) return SelfAndAncestors(key).Any(k => Unsaved.Contains(k) || Read(k) is { Suspect: true } r && !Has(r, key));
    }

    /// <summary>이 항목의 상위 폴더 중 열려 있었거나 옮겨 왔다는 기록이 있는 폴더 (확인이 끝났는지와 무관)</summary>
    internal static List<string> SuspectsAbove(string item)
    {
        lock (Gate) return SelfAndAncestors(item).Skip(1).Where(k => Unsaved.Contains(k) || Read(k) is { Suspect: true }).ToList();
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
            var suspect = SelfAndAncestors(key).Select(k => (Key: k, Record: Read(k))).Where(x => x.Record is { Suspect: true }).ToList();
            if (suspect.Count == 0) suspect.Add((key, Read(key) ?? new Record()));
            foreach (var (k, r) in suspect)
            {
                if (Has(r!, key)) continue;
                r!.Reviewed.Add(key);
                if (!Write(k, r)) return false;
            }
            return true;
        }
    }

    // ----- 설정 표시 -----

    /// <summary>이 settings.json 에 마지막으로 저장한 표시 (없으면 null)</summary>
    internal static string? SealOf(string file)
    {
        lock (Gate) return Read(KeyOf(file))?.Seal;
    }

    /// <summary>이 settings.json 에 저장한 표시를 남긴다. 남기지 못하면 false</summary>
    internal static bool SaveSeal(string file, string seal)
    {
        var key = KeyOf(file);
        lock (Gate)
        {
            var r = Read(key) ?? new Record();
            var first = r.Seal == null;
            r.Seal = seal;
            if (!Write(key, r)) return false;
            if (first) SealedThisRun.Add(key);
            return true;
        }
    }

    /// <summary>
    /// 표시가 없는 settings.json 을 "표시를 만들기 전의 버전이 저장한 것" 으로 볼 수 없는지: 옮겨 온 폴더인데 그때 이 사용자는 이미 표시를 남기는 버전을 쓰고 있었다 —
    /// 옮기기 전의 폴더에서 다른 사용자가 표시를 지웠을 수 있다. 업그레이드한 뒤 처음 로그인하는 다른 계정의 프로필은 여기 해당하지 않는다
    /// </summary>
    internal static bool MissingSealIsSuspicious(string file)
    {
        lock (Gate) return SelfAndAncestors(file).Any(k => Read(k) is { Arrived: true, SealedBefore: true });
    }

    /// <summary>테스트용: 이번 실행의 메모리 기록을 비운다 (다음 실행 흉내)</summary>
    internal static void ForgetSessionForTests()
    {
        lock (Gate)
        {
            Unsaved.Clear();
            SealedThisRun.Clear();
        }
    }
}
