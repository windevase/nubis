using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Nubis;

// 이 PC 의 임시 폴더(%TEMP%\Nubis\sftp-edit · sftp · sftp-drag) — 만들기(권한 보호) · 편집 잠금 · 정리
public partial class SftpPanel
{
    /// <summary>패널이 쓰는 임시 폴더의 뿌리. TEMP/TMP 를 따른다 — 테스트는 이 변수를 바꿔 사용자 폴더와 분리한다 (NUBIS_DATA_DIR 로는 바뀌지 않는다)</summary>
    internal static string NubisTempRoot => Path.Combine(Path.GetTempPath(), "Nubis");
    internal static string EditTempRoot => Path.Combine(NubisTempRoot, "sftp-edit");
    internal static string OpenTempRoot => Path.Combine(NubisTempRoot, "sftp");
    internal static string DragTempRoot => Path.Combine(NubisTempRoot, "sftp-drag");

    /// <summary>
    /// 이 프로세스의 모든 패널(탭)이 지금 편집 중인 임시 폴더 — CleanupEditTemp 가 다른 탭의 편집 폴더를 지우지 않게.
    /// (패널마다 자기 _edits 만 보면 7일 넘게 열어 둔 다른 탭의 편집 파일이 지워졌다)
    /// </summary>
    /// <remarks>
    /// 값은 폴더 안 잠금 파일(<see cref="EditLockName"/>)의 열린 핸들 — 편집 임시 폴더(%TEMP%\Nubis\sftp-edit)는 모든 Nubis 인스턴스
    /// (NUBIS_DATA_DIR 로 따로 띄운 것 포함)가 공유하므로, 프로세스 안의 이 집합만으로는 다른 인스턴스의 정리가 이쪽 편집 폴더를 지운다.
    /// 핸들을 FileShare.None 으로 편집이 끝날 때까지 열어 두면 다른 인스턴스는 열 수 없어(<see cref="IsEditDirLocked"/>) 건너뛴다.
    /// 프로세스가 죽으면 OS 가 핸들을 닫으므로 잠금이 남지 않는다
    /// </remarks>
    private static readonly Dictionary<string, FileStream?> ActiveEditDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>편집 폴더마다 편집하는 동안 열어 두는 잠금 파일 이름</summary>
    internal const string EditLockName = ".nubis-lock";

    internal static void HoldEditDir(string dir)
    {
        var full = Path.GetFullPath(dir);
        lock (ActiveEditDirs)
        {
            if (ActiveEditDirs.ContainsKey(full)) return;
            FileStream? handle = null;
            // 잠금 파일을 못 만들어도(권한 등) 이 프로세스 안의 보호(ActiveEditDirs)는 유지한다 — 편집 자체는 막지 않는다
            try { handle = new FileStream(Path.Combine(full, EditLockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); }
            catch { }
            ActiveEditDirs[full] = handle;
        }
    }

    internal static void ReleaseEditDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        FileStream? handle;
        lock (ActiveEditDirs)
        {
            var full = Path.GetFullPath(dir);
            if (!ActiveEditDirs.Remove(full, out handle)) return;
        }
        try { handle?.Dispose(); } catch { }   // 핸들을 놓는다 (누수 방지) — 잠금 파일은 폴더와 함께 정리될 때 지워진다
    }

    internal static bool IsEditDirHeld(string dir) { lock (ActiveEditDirs) return ActiveEditDirs.ContainsKey(Path.GetFullPath(dir)); }

    /// <summary>
    /// 다른 Nubis 인스턴스가 이 편집 폴더를 쓰는 중인가 — 잠금 파일이 있는데 독점으로 열 수 없으면 true.
    /// 잠금 파일이 없으면(이전 버전이 만든 폴더·편집이 끝난 폴더) false. 열 수 없는 이유가 공유 위반이 아니어도(권한 등) 안전하게 true
    /// </summary>
    internal static bool IsEditDirLocked(string dir)
    {
        var path = Path.Combine(dir, EditLockName);
        try
        {
            if (!File.Exists(path)) return false;
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return true; }
    }

    /// <summary>%TEMP%\Nubis 폴더를 현재 사용자 + SYSTEM 전용 DACL 로 보호하고, 루트부터 leafDir 까지 모든 경로 구간이 재분석 지점이 아닌지 확인하며 생성한다</summary>
    internal static void EnsureProtectedTempRoot(string leafDir) =>
        EnsureProtectedTempRoot(NubisTempRoot, leafDir);

    internal static bool IsTrustedTempOwner(
        System.Security.Principal.SecurityIdentifier? owner,
        System.Security.Principal.SecurityIdentifier? currentUser)
    {
        if (owner == null) return false;
        if (currentUser != null && owner.Equals(currentUser)) return true;
        return owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid)
            || owner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid);
    }

    private static void EnsureTrustedTempOwner(string path)
    {
        if (!IsNtfsDrive(path) || !Directory.Exists(path)) return;
        try
        {
            var owner = new DirectoryInfo(path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Owner)
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier))
                as System.Security.Principal.SecurityIdentifier;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var currentUser = identity.User;
            if (!IsTrustedTempOwner(owner, currentUser))
                throw new IOException(L.T("임시 폴더의 소유자가 신뢰할 수 없는 계정이라 중단했습니다."));
        }
        catch (PlatformNotSupportedException) { }
        catch (IOException) { throw; }
        catch (Exception ex)
        {
            throw new IOException(L.F("임시 폴더 소유자를 확인하지 못했습니다: {0}", ex.Message), ex);
        }
    }

    /// <summary>
    /// 폴더 권한이 이미 "현재 사용자 + SYSTEM 전용, 상속 끊음" 그대로인가. 같은 권한을 다시 걸면 Windows 가 하위 전체에 상속을 다시 적용해,
    /// 남은 임시 파일이 많을 때(2만 개에서 약 2초) 편집·열기·끌어내기마다 화면이 멈췄다
    /// </summary>
    internal static bool HasPrivateAcl(System.Security.AccessControl.DirectorySecurity sec, System.Security.Principal.SecurityIdentifier? user)
    {
        if (!sec.AreAccessRulesProtected) return false;
        var want = new HashSet<System.Security.Principal.SecurityIdentifier>
        {
            new(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
        };
        if (user != null) want.Add(user);
        var rules = sec.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().ToList();
        const System.Security.AccessControl.InheritanceFlags both =
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
        return rules.Count == want.Count && rules.All(r =>
            r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow &&
            r.FileSystemRights == System.Security.AccessControl.FileSystemRights.FullControl &&
            r.InheritanceFlags == both && r.PropagationFlags == System.Security.AccessControl.PropagationFlags.None &&
            want.Remove((System.Security.Principal.SecurityIdentifier)r.IdentityReference));
    }

    internal static void EnsureProtectedTempRoot(string root, string leafDir)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullLeaf = Path.TrimEndingDirectorySeparator(Path.GetFullPath(leafDir));
        if (!string.Equals(fullLeaf, fullRoot, StringComparison.OrdinalIgnoreCase) && !IsUnder(fullLeaf, fullRoot))
            throw new IOException(L.T("임시 편집 경로가 허용된 폴더 범위를 벗어났습니다."));
        EnsureNotReparsePoint(fullRoot);
        if (!Directory.Exists(fullRoot))
            Directory.CreateDirectory(fullRoot);
        EnsureNotReparsePoint(fullRoot);
        EnsureTrustedTempOwner(fullRoot);

        try
        {
            var sec = new System.Security.AccessControl.DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var flags = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var user = identity.User;
            if (user != null)
                sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(user,
                    System.Security.AccessControl.FileSystemRights.FullControl, flags,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
                System.Security.AccessControl.FileSystemRights.FullControl, flags,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            var info = new DirectoryInfo(fullRoot);
            if (!HasPrivateAcl(info.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access), user))
                info.SetAccessControl(sec);
        }
        catch (PlatformNotSupportedException) { }
        catch (Exception ex) when (IsNtfsDrive(fullRoot))
        {
            throw new IOException(L.F("임시 폴더 권한을 보호하지 못했습니다: {0}", ex.Message), ex);
        }
        catch { }

        if (string.Equals(fullLeaf, fullRoot, StringComparison.OrdinalIgnoreCase))
            return;

        var rel = Path.GetRelativePath(fullRoot, fullLeaf);
        var cur = fullRoot;
        foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            EnsureNotReparsePoint(cur);
            if (!Directory.Exists(cur))
                Directory.CreateDirectory(cur);
            EnsureNotReparsePoint(cur);
            EnsureTrustedTempOwner(cur);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (Directory.Exists(path) || File.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(L.T("임시 폴더가 심볼릭 링크/정션으로 바뀌어 있어 중단했습니다."));
        }
    }

    private static bool IsNtfsDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            return string.Equals(new DriveInfo(root).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ===================== 패널 임시 폴더 (원격 파일 내용이 들어 있음) =====================

    private readonly List<string> _tempDirs = [];

    /// <summary>패널이 닫힐 때 지울 임시 폴더 (열기·끌어내기용으로 받은 파일 — sudo 로 읽은 파일 포함). 편집용은 닫을 때 남긴다 (IsEditTempDir)</summary>
    private void TrackTempDir(string dir) { lock (_tempDirs) _tempDirs.Add(dir); }

    private List<string> TakePanelTempDirs()
    {
        lock (_tempDirs)
        {
            var list = _tempDirs.ToList();
            _tempDirs.Clear();
            return list;
        }
    }

    /// <summary>편집용 임시 폴더(EditTempRoot 아래)인가 — 패널을 닫아도 지우지 않는다</summary>
    private static bool IsEditTempDir(string dir) => IsUnder(dir, EditTempRoot);

    /// <summary>dir 이 root 폴더 아래인가 (대소문자 무시, 경로 구분자 기준 — "sftp-edit2" 같은 이름은 아래로 보지 않음)</summary>
    public static bool IsUnder(string dir, string root)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (string.Equals(fullDir, trimmed, StringComparison.OrdinalIgnoreCase)) return false;
        var r = trimmed.EndsWith(Path.DirectorySeparatorChar) ? trimmed : trimmed + Path.DirectorySeparatorChar;
        return fullDir.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    private static void DeleteTempDirs(IEnumerable<string?> dirs)
    {
        foreach (var d in dirs)
            if (!string.IsNullOrEmpty(d)) ForceDeleteDir(d);
    }

    /// <summary>임시 폴더가 존재하고 재분석 지점(심볼릭 링크·정션)이 아니며 소유자가 신뢰할 수 있는 계정인가</summary>
    internal static bool IsSafeTempDir(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            if (!IsNtfsDrive(path)) return true;
            var owner = new DirectoryInfo(path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Owner)
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier))
                as System.Security.Principal.SecurityIdentifier;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return IsTrustedTempOwner(owner, identity.User);
        }
        catch (PlatformNotSupportedException) { return true; }
        catch { return false; }
    }

    private static bool IsSafeTempTree(string root)
    {
        var nubisRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(NubisTempRoot));
        if (IsUnder(root, nubisRoot) && !IsSafeTempDir(nubisRoot)) return false;
        return IsSafeTempDir(root);
    }

    /// <summary>폴더 삭제 — 읽기 전용 사본(읽기 전용 속성)이 있으면 속성을 풀고 다시. 재분석 지점은 따라가지 않고 링크만 제거</summary>
    private static void ForceDeleteDir(string d)
    {
        try
        {
            if (!Directory.Exists(d)) return;
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(d, false);
                return;
            }
            Directory.Delete(d, true);
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(d, false);
                    return;
                }
                var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var f in Directory.EnumerateFiles(d, "*", opts))
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                Directory.Delete(d, true);
            }
            catch { }
        }
        catch { }
    }

    /// <summary>
    /// 열기 사본 폴더를 정리 대상으로 보는 나이 — 이보다 오래 손대지 않은 폴더.
    /// 잠그지 않는 뷰어(메모장 등)로 열어 둔 사본이 금방 사라지지 않게 넉넉히 둔다
    /// </summary>
    public static readonly TimeSpan OpenCopyMaxAge = TimeSpan.FromHours(2);

    /// <summary>
    /// 열기 사본 폴더가 정리 대상인가 — root 아래(root 자신 제외)이고, 폴더·안의 파일 중 가장 늦은 쓰기 시각이 maxAge 보다 오래됨.
    /// (받는 중인 파일은 시각이 계속 갱신되므로 지워지지 않는다)
    /// </summary>
    public static bool IsStaleOpenCopy(string dir, string root, DateTime latestWriteUtc, DateTime nowUtc, TimeSpan maxAge)
    {
        if (!IsUnder(dir, root)) return false;
        return latestWriteUtc < nowUtc - maxAge;
    }

    /// <summary>OpenCopyMaxAge(2시간) 넘게 지난 열기용 임시 폴더 정리 (&lt;루트&gt;\&lt;호스트&gt;\&lt;임의 이름&gt;) — 다른 프로그램이 열고 있어 지우지 못하면 조용히 건너뜀</summary>
    private static void CleanupOpenTemp() => CleanupOpenTemp(OpenTempRoot, DateTime.UtcNow);

    internal static void CleanupOpenTemp(string root, DateTime now)
    {
        try
        {
            if (!IsSafeTempTree(root)) return;
            foreach (var hostDir in Directory.GetDirectories(root))
            {
                if (!IsSafeTempDir(hostDir)) continue;
                foreach (var d in Directory.GetDirectories(hostDir))
                {
                    if (!IsSafeTempDir(d)) continue;
                    var latest = LatestFileWriteUtc(d);
                    var dirTime = Directory.GetLastWriteTimeUtc(d);
                    if (IsStaleOpenCopy(d, root, dirTime > latest ? dirTime : latest, now, OpenCopyMaxAge))
                        ForceDeleteDir(d);   // 읽기 전용 사본이 들어 있다
                }
                try { if (!Directory.EnumerateFileSystemEntries(hostDir).Any()) Directory.Delete(hostDir); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// 앱 시작 때 한 번 백그라운드로 임시 폴더를 정리한다 — 편집(7일)뿐 아니라 열기(2시간)·끌어내기(하루) 사본도.
    /// 비정상 종료나 뷰어가 붙잡아 닫을 때 못 지운 사본(sudo 로 읽은 root 전용 파일 포함)이 그 기능을 다시 쓸 때까지 남지 않게.
    /// 시작을 막지 않게 바로 돌아오고, 끝나는 Task 를 돌려준다 (실패는 삼킴). App 시작 코드에서 부른다
    /// </summary>
    public static Task CleanupTempOnStartup() => Task.Run(() =>
    {
        CleanupEditTemp();
        CleanupOpenTemp();
        CleanupDragTemp();
    });

    /// <summary>편집 임시 폴더를 남기는 기간 — 탭을 닫을 때 서버에 올리지 못한 편집본이 유일한 사본일 수 있어 넉넉히 둔다</summary>
    internal static readonly TimeSpan EditTempMaxAge = TimeSpan.FromDays(7);

    /// <summary>
    /// 7일 지난 편집 임시 폴더 정리. 이 프로세스의 어느 탭이든 편집 중인 폴더(ActiveEditDirs)와
    /// 7일 안에 저장된 파일이 있는 폴더(다른 Nubis 창·편집기에 열린 채 저장한 것 — 파일을 직접 쓰면 폴더 시각은 안 바뀐다)는 남긴다
    /// </summary>
    private static void CleanupEditTemp() => CleanupEditTemp(EditTempRoot, DateTime.UtcNow - EditTempMaxAge);

    /// <summary>
    /// root\&lt;호스트&gt;\&lt;임의 이름&gt; 중 cutoff 보다 오래된 편집 폴더를 지운다. 이 프로세스가 편집 중이거나(ActiveEditDirs)
    /// 다른 인스턴스가 잠금 파일을 열어 둔 폴더는 오래돼 보여도 건너뛴다
    /// </summary>
    internal static void CleanupEditTemp(string root, DateTime cutoff)
    {
        try
        {
            if (!IsSafeTempTree(root)) return;
            foreach (var hostDir in Directory.GetDirectories(root))
            {
                if (!IsSafeTempDir(hostDir)) continue;
                foreach (var d in Directory.GetDirectories(hostDir))
                    if (IsSafeTempDir(d) && !IsEditDirHeld(d) && Directory.GetLastWriteTimeUtc(d) < cutoff && LatestFileWriteUtc(d) < cutoff && !IsEditDirLocked(d))
                        ForceDeleteDir(d);
            }
        }
        catch { }
    }

    private static DateTime LatestFileWriteUtc(string dir)
    {
        try
        {
            if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                return DateTime.MaxValue;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            return Directory.EnumerateFiles(dir, "*", opts)
                .Select(f => File.GetLastWriteTimeUtc(RawPath.Exact(f))).DefaultIfEmpty(DateTime.MinValue).Max();
        }
        catch { return DateTime.MaxValue; }   // 못 읽으면 지우지 않는다
    }

    /// <summary>하루 지난 끌어내기 임시 폴더 정리 (다른 드라이브로 복사된 경우 남는다)</summary>
    private static void CleanupDragTemp() => CleanupDragTemp(DragTempRoot, DateTime.UtcNow.AddDays(-1));

    /// <summary>root\&lt;임의 이름&gt; 중 만든 시각과 안의 파일을 쓴 시각이 모두 cutoff 보다 오래된 것을 지운다 (오래 걸리는 받기를 지우지 않게)</summary>
    internal static void CleanupDragTemp(string root, DateTime cutoff)
    {
        try
        {
            if (!IsSafeTempTree(root)) return;
            foreach (var d in Directory.GetDirectories(root))
                if (IsSafeTempDir(d) && Directory.GetCreationTimeUtc(d) < cutoff && LatestFileWriteUtc(d) < cutoff)
                    ForceDeleteDir(d);
        }
        catch { }
    }

    // ===================== 앱 종료가 기다릴 임시 폴더 삭제 =====================

    private static readonly List<Task> PendingTempCleanup = [];

    /// <summary>닫은 패널의 임시 폴더 삭제 — 앱 종료가 짧게 기다린다 (삭제 전에 프로세스가 끝나면 받은 사본이 다음 시작까지 남는다)</summary>
    internal static void TrackTempCleanup(Task cleanup)
    {
        lock (PendingTempCleanup)
        {
            PendingTempCleanup.RemoveAll(t => t.IsCompleted);
            if (!cleanup.IsCompleted) PendingTempCleanup.Add(cleanup);
        }
    }

    /// <summary>아직 끝나지 않은 임시 폴더 삭제들 (없으면 null)</summary>
    internal static Task? PendingTempCleanupTask()
    {
        lock (PendingTempCleanup)
        {
            PendingTempCleanup.RemoveAll(t => t.IsCompleted);
            return PendingTempCleanup.Count == 0 ? null : Task.WhenAll(PendingTempCleanup);
        }
    }
}
