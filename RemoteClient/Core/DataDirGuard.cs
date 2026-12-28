using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Nubis;

/// <summary>데이터 폴더를 만들거나 열 수 없다 (빠진 USB · 연결되지 않은 드라이브 · 권한 없음)</summary>
public sealed class DataDirUnavailableException(string dir, Exception inner) : IOException(inner.Message, inner)
{
    public string Dir { get; } = dir;
}

/// <summary>
/// NUBIS_DATA_DIR 로 사용자 프로필 밖(C:\... · D:\...)에 둔 데이터 폴더의 권한. 그런 폴더는 상속 권한 때문에 같은 PC 의 다른 사용자가
/// settings.json 을 고쳐 편집기 · kubectl 경로에 자기 프로그램을 넣을 수 있다 (기본 위치 %APPDATA%\Nubis 는 프로필 권한으로 보호돼 건드리지 않는다).
/// - 새 폴더는 현재 사용자 · SYSTEM · Administrators 전용으로 만든다
/// - 이미 있는 폴더는 Nubis 파일만 들어 있을 때 좁힌다 (다른 용도로 함께 쓰는 폴더의 권한은 바꾸지 않는다)
/// - 좁히기 전에 열려 있었다는 것은 <see cref="DataDirTrust"/> 에 영구히 남긴다. 그런 폴더의 settings.json 은 <see cref="SettingsSeal"/> 이 맞을 때만
///   실행 경로 설정을 믿고, Claude 작업 폴더의 내용은 사용자가 확인할 때까지 읽지 않는다 (ClaudeWorkFolder)
/// - 기본 위치가 정션으로 프로필 밖에 있으면 권한은 그대로 두고 확인만 똑같이 한다 (<see cref="PrepareDefault"/>)
/// - 네트워크 폴더(관리 그룹의 권한을 지우게 된다)와 이동식 드라이브(다른 PC 의 내 계정이 열지 못하게 된다)는 좁히지 않는다
/// </summary>
internal static class DataDirGuard
{
    private const int GenericAll = 0x10000000, GenericWrite = 0x40000000, GenericRead = unchecked((int)0x80000000);

    private const int WriteMask = GenericAll | GenericWrite | (int)(FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);

    private const int ReadMask = GenericAll | GenericRead | (int)FileSystemRights.ReadData;

    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>데이터 폴더 바로 아래에 Nubis 가 만드는 것 (이름 앞부분 — .bak · .tmp · .corrupt-* · 회전 로그 포함)</summary>
    private static readonly string[] OwnFiles =
    {
        "hosts.json", "cloud_profiles.json", "known_hosts.json", "vault.json", "login.json", "k8s_clusters.json", "settings.json",
        "claude_audit.log", "error.log", SingleInstance.LockFileName,
    };
    private static readonly string[] OwnDirs = { "users", "claude", "WebView2", SecureTempFile.K8sDirName };

    // 이번 실행에서 Prepare 한 데이터 폴더 (공통 폴더 · 프로필 폴더) — 그 안의 경로는 여기까지 거슬러 올라가며 권한을 본다
    private static readonly HashSet<string> Prepared = new(StringComparer.OrdinalIgnoreCase);

    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User ?? throw new InvalidOperationException("current user SID");
        }
    }

    /// <summary>
    /// 다른 일반 사용자가 아닌지: 현재 사용자 · SYSTEM · Administrators · Domain Admins · 서비스(S-1-5-80-*, TrustedInstaller 포함). CREATOR OWNER · OWNER RIGHTS 는
    /// 소유자를 따로 보므로 믿고, 앱 컨테이너(S-1-15-*)는 사용자 권한도 함께 있어야 접근되므로 다른 사용자로 보지 않는다
    /// </summary>
    internal static bool IsTrusted(SecurityIdentifier sid) =>
        sid == LocalSystem || sid == Administrators || sid == CurrentUser || sid.IsWellKnown(WellKnownSidType.AccountDomainAdminsSid) ||
        sid.Value is "S-1-3-0" or "S-1-3-4" || sid.Value.StartsWith("S-1-15-", StringComparison.Ordinal) ||
        sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal);

    /// <summary>파일 서버(폴더 리디렉션)의 권한은 회사 관리 그룹이 다양하다 — 누구나 해당하는 넓은 그룹만 다른 사용자로 본다</summary>
    private static bool IsBroadGroup(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.WorldSid) || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid) ||
        sid.IsWellKnown(WellKnownSidType.InteractiveSid) || sid.IsWellKnown(WellKnownSidType.AccountDomainUsersSid);

    /// <summary>경로의 드라이브. UNC 와 드라이브를 알 수 없는 장치 경로(\\?\GLOBALROOT\… — 네트워크로 나갈 수 있다)면 null. 볼륨 경로(\\?\Volume{…})는 연결된 드라이브로 본다</summary>
    private static DriveInfo? DriveOf(string full)
    {
        full = NetworkLinkGuard.OnDrive(full);
        if (NetworkLinkGuard.IsDevice(full))
        {
            full = full[4..];
            if (!(full.Length > 1 && char.IsAsciiLetter(full[0]) && full[1] == ':')) return null;
        }
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? null : new DriveInfo(Path.GetPathRoot(full)!);
    }

    /// <summary>드라이브(C:\)의 종류 (테스트에서 바꿔 끼움)</summary>
    internal static Func<string, DriveType> TypeOf = root => new DriveInfo(root).DriveType;

    /// <summary>UNC(null) · 네트워크 드라이브인지</summary>
    private static bool IsNetwork(DriveInfo? drive) => drive == null || TypeOf(drive.Name) == DriveType.Network;

    /// <summary>드라이브 문자(Z:)가 연결된 공유. 연결되어 있지 않으면 null. 서버에 묻지 않는다 (테스트에서 바꿔 끼움)</summary>
    internal static Func<string, string?> ConnectionOf = drive =>
    {
        var name = new StringBuilder(1024);
        var size = name.Capacity;
        return WNetGetConnectionW(drive, name, ref size) == 0 ? name.ToString() : null;
    };

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string local, StringBuilder remote, ref int size);

    /// <summary>네트워크 드라이브로 적은 경로(Z:\a)의 UNC 표기(\\서버\공유\a). 열지 않고 글자로만 바꾼다. 네트워크 드라이브가 아니면 null</summary>
    internal static string? ShareOf(string path)
    {
        try
        {
            return DriveOf(path) is { } drive && IsNetwork(drive) && ConnectionOf(drive.Name[..2]) is { } share && share.StartsWith(@"\\", StringComparison.Ordinal)
                ? share.TrimEnd('\\') + (NetworkLinkGuard.IsDevice(path) ? path[6..] : path[2..]) : null;
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// 다른 사용자가 이 폴더·파일(폴더면 새로 생길 하위 항목 포함)을 고칠 수 있는지: 소유자가 남이거나 쓰기 권한이 있음, 권한이 없는 파일 시스템(FAT · exFAT).
    /// 권한을 읽지 못하면 true. 신뢰 판단은 모두 이 함수를 쓴다 (설정 · Claude 작업 폴더).
    /// 네트워크 경로에서는 넓은 그룹만 다른 사용자로 본다 — 회사의 폴더 리디렉션은 관리 그룹이 다양해 기본 위치를 쓰는 사용자에게 늘 경고가 뜬다.
    /// 링크·정션이면 링크 자신과 가리키는 곳을 모두 본다
    /// </summary>
    internal static bool CanOthersWrite(string path) => Grants(path, WriteMask) || LinkLeadsToOpen(path);

    /// <summary>
    /// path 가 링크·정션이고, 지나가는 링크나 실제 위치를 다른 사용자가 고칠 수 있는지 — 링크의 권한을 읽으면 링크 자신의 것만 나온다.
    /// 클라우드 파일처럼 링크가 아닌 재분석 지점은 false.
    /// 끊긴 링크(대상을 지우거나 옮김)는 읽을 것이 없으니 다른 사용자가 그 자리에 만들 수 있는지만 본다: 대상의 상위 폴더 중 있는 가장 가까운 것을 고칠 수 있으면 true.
    /// 빠진 드라이브는 false: 드라이브 문자는 이 PC 에 디스크를 꽂거나 이미지를 마운트해야 생기고, 생긴 뒤의 점검은 그때의 권한으로 판단한다 (점검한 뒤에 생긴 것은 알지 못한다). 순환 · 풀 수 없는 볼륨 · 답하지 않는 공유는 true
    /// </summary>
    private static bool LinkLeadsToOpen(string path)
    {
        try
        {
            var full = DataDirTrust.KeyOf(path);
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0) return false;
            var links = new List<string>();
            var reachable = Follow(full, links, out var end);
            if (links.Count == 0) return false;
            if (!reachable || links.Any(l => Grants(l, WriteMask))) return true;
            var real = RawPath.Final(full);
            if (!real.Equals(full, StringComparison.OrdinalIgnoreCase) && Exists(real)) return Grants(real, WriteMask);
            // 열지 못했다: 끊긴 링크이거나, 실제 경로를 얻을 수 없는 볼륨에 있다 (드라이브 문자가 없는 프로필 디스크 등 — 링크만 푼 경로로는 보인다)
            if (Exists(end)) return links.Contains(end, StringComparer.OrdinalIgnoreCase) || Grants(end, WriteMask);
            var parent = ClaudeGuard.ExistingParent(end, out _);
            return Directory.Exists(parent) ? Grants(parent, WriteMask) : DriveOf(parent) == null;
        }
        catch { return true; }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// 링크를 끝까지 푼다 (end). 네트워크로 나가게 되면 거기까지의 링크가 모두 이 사용자의 것이고 공유가 제때 답할 때만 true —
    /// 남이 심은 링크를 따라 네트워크로 나가지 않고(자격 증명이 나간다), 꺼진 서버를 기다리느라 화면이 멈추지 않게
    /// </summary>
    /// <param name="wait">false 면 공유의 답을 기다리지 않고 확인만 시작한다 (결과는 쓰지 않는다)</param>
    private static bool Follow(string full, List<string> links, out string end, bool wait = true)
    {
        var last = full;
        var reachable = true;
        NetworkLinkGuard.NetworkTarget(full, links: links, enter: p =>
        {
            last = DataDirTrust.KeyOf(p);   // 링크를 푼 경로는 \ 로 끝날 수 있다
            var drive = DriveOf(p);
            if (!IsNetwork(drive)) return reachable = true;
            if (links.Any(l => Grants(l, WriteMask))) return reachable = false;
            var share = drive != null ? p : NetworkLinkGuard.Unc(p);
            if (share == null) return reachable = false;   // 어디로 가는지 모르는 장치 경로 — 응답을 물을 서버도 모르므로 열지 않는다
            if (wait) return reachable = ShareProbe.Responds(share);
            ShareProbe.Start(share);
            return reachable = false;
        });
        end = last;
        return reachable;
    }

    /// <summary>이 경로의 안을 열어도 되는지 (<see cref="Follow"/>). 로컬이면 늘 true</summary>
    internal static bool CanEnter(string path)
    {
        try { return Follow(DataDirTrust.KeyOf(path), new(), out _); }
        catch { return true; }   // 잘못된 경로 — 여는 쪽이 없는 것으로 본다
    }

    /// <summary>곧 볼 경로들이 가는 네트워크 공유의 응답 확인을 한꺼번에 시작한다 — 하나씩 시작하면 꺼진 공유마다 한도만큼 기다린다. 남이 바꿀 수 있는 링크는 따라가지 않는다</summary>
    internal static void StartProbes(IEnumerable<string> paths)
    {
        foreach (var path in paths.Take(MaxProbes))
            try { Follow(DataDirTrust.KeyOf(path), new(), out _, wait: false); }
            catch { }   // 잘못된 경로 — 볼 때 판단한다
    }

    private const int MaxProbes = 64;

    /// <summary>네트워크 경로인지 (UNC · 드라이브 문자로 연결한 네트워크 폴더 · 드라이브를 알 수 없는 장치 경로)</summary>
    internal static bool OnNetwork(string path)
    {
        try { return IsNetwork(DriveOf(path)); }
        catch { return false; }
    }

    private static bool Grants(string path, int mask) => CheckMemo.Grants(path, mask, ReadGrants);

    private static bool ReadGrants(string path, int mask)
    {
        try
        {
            var full = RawPath.Full(path);
            var drive = DriveOf(full);
            var network = IsNetwork(drive);
            if (!network && drive!.DriveFormat is not ("NTFS" or "ReFS")) return true;
            var native = RawPath.Native(full);
            FileSystemSecurity acl = Directory.Exists(full)
                ? new DirectoryInfo(native).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : new FileInfo(native).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            bool IsOther(SecurityIdentifier sid) => network ? IsBroadGroup(sid) : !IsTrusted(sid);
            // 소유자는 권한 목록과 상관없이 권한을 다시 바꿀 수 있다
            if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || IsOther(owner)) return true;
            foreach (FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (r.AccessControlType == AccessControlType.Allow && ((int)r.FileSystemRights & mask) != 0 && IsOther((SecurityIdentifier)r.IdentityReference))
                    return true;
            return false;
        }
        catch { return true; }
    }

    private static DirectorySecurity PrivateSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { CurrentUser, LocalSystem, Administrators })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// 데이터 폴더를 쓰기 전에: 없으면 전용 권한으로 만들고, 있는데 다른 사용자가 읽거나 쓸 수 있으면 좁힌다.
    /// 쓸 수 있었던 폴더는 좁히기 전에 먼저 기록한다 — 기록하지 못하면 좁히지도 않는다 (좁히면 다음 실행이 심어 둔 것을 알아볼 방법이 없다).
    /// 폴더를 만들지 못하면 예외, 권한을 바꾸지 못한 것(FAT · exFAT · 네트워크 · 이동식 드라이브 · 다른 파일이 섞인 폴더)은 <see cref="IsOpenToOthers"/> 로 남는다.
    /// </summary>
    internal static void Prepare(string dir)
    {
        lock (Prepared) Prepared.Add(DataDirTrust.KeyOf(dir));
        if (!Directory.Exists(dir))
        {
            try { new DirectoryInfo(dir).Create(PrivateSecurity()); }
            catch { Directory.CreateDirectory(dir); }
        }
        else
        {
            var recorded = !CanOthersWrite(dir) || DataDirTrust.MarkExposed(dir);
            if (recorded && Grants(dir, WriteMask | ReadMask) && CanNarrow(dir) && OnlyNubisFiles(dir)) Narrow(dir);
        }
        if (CanOthersWrite(dir)) DataDirTrust.MarkExposed(dir);
        DataDirTrust.NoteArrival(dir, overridden: true);
    }

    /// <summary>
    /// 기본 위치(%APPDATA%\Nubis · 로그인 프로필)를 쓰기 전에. 보통은 옮겨 온 것인지만 본다. 정션 등으로 실제 위치가 프로필 밖이면(<see cref="LeftProfile"/>)
    /// NUBIS_DATA_DIR 폴더처럼 열려 있다는 것을 기록해 설정을 확인하고 시작할 때 알린다. 사용자가 직접 정한 권한이라 좁히지는 않는다
    /// </summary>
    internal static void PrepareDefault(string dir, string? profileDir = null)
    {
        if (LeftProfile(dir, profileDir))
        {
            lock (Prepared) Prepared.Add(DataDirTrust.KeyOf(dir));
            if (Directory.Exists(dir) && CanOthersWrite(dir)) DataDirTrust.MarkExposed(dir);
        }
        DataDirTrust.NoteArrival(dir, overridden: false);
    }

    /// <summary>
    /// 이 경로의 실제 위치가 사용자 프로필 밖의 로컬 디스크인지 — 프로필 권한으로 보호된다고 볼 수 없어 지금 권한을 봐야 한다. 폴더 리디렉션(네트워크)은 해당하지 않는다.
    /// 프로필 폴더 자체가 정션이어도(C:\Users\나 → D:\나) 밖으로 본다: 실제 권한만 확인하므로 제대로 보호된 폴더면 달라지는 것이 없다
    /// </summary>
    internal static bool LeftProfile(string path, string? profileDir = null)
    {
        try
        {
            var profile = profileDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var real = ClaudeWorkFolder.RealPath(path);
            if (profile.Length == 0 || (real + "\\").StartsWith(profile.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            return DriveOf(real) is { } drive ? drive.DriveType != DriveType.Network : NetworkLinkGuard.Unc(real) == null;   // 드라이브를 알 수 없는 장치 경로는 폴더 리디렉션이 아니다
        }
        catch { return true; }
    }

    private static bool CanNarrow(string dir)
    {
        try { return DriveOf(Path.GetFullPath(dir)) is { DriveType: not (DriveType.Network or DriveType.Removable) }; }
        catch { return false; }
    }

    private static void Narrow(string dir)
    {
        try
        {
            // 정션·심볼릭 링크는 다른 곳의 권한을 바꾸게 되므로 건드리지 않는다
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0) new DirectoryInfo(dir).SetAccessControl(PrivateSecurity());
        }
        catch { /* 권한을 바꿀 수 없음 — 호출한 쪽이 다시 확인한다 */ }
    }

    /// <summary>이 폴더에 Nubis 가 만드는 것만 있는지 (비어 있어도 true). 드라이브 루트는 false</summary>
    internal static bool OnlyNubisFiles(string dir)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (Path.GetPathRoot(full) is not { } root || Path.TrimEndingDirectorySeparator(root).Equals(Path.TrimEndingDirectorySeparator(full), StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var d in Directory.EnumerateDirectories(full))
                if (!OwnDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) return false;
            foreach (var f in Directory.EnumerateFiles(full))
            {
                var name = Path.GetFileName(f);
                if (!OwnFiles.Any(o => name.Equals(o, StringComparison.OrdinalIgnoreCase) || name.StartsWith(o + ".", StringComparison.OrdinalIgnoreCase))) return false;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>지금도 다른 사용자가 고칠 수 있는 데이터 폴더인지 (좁히지 못함) — 시작할 때 알린다</summary>
    internal static bool IsOpenToOthers(string dir) => DataDirTrust.WasExposed(dir) && CanOthersWrite(dir);

    /// <summary>지금 다른 사용자가 이 파일·폴더를 고칠 수 있는지: 자신(있으면)과 데이터 폴더까지의 상위 폴더 권한</summary>
    internal static bool IsOpenNow(string path) => OpenPaths(path).Any();

    /// <summary><see cref="IsOpenNow"/> 가 보는 것 중 지금 다른 사용자가 고칠 수 있는 경로</summary>
    internal static IEnumerable<string> OpenPaths(string path)
    {
        var key = DataDirTrust.KeyOf(path);
        if ((File.Exists(key) || Directory.Exists(key)) && CanOthersWrite(key)) yield return key;
        var top = PreparedAbove(key).Select(r => r.Length).DefaultIfEmpty().Min();
        for (var d = Path.GetDirectoryName(key); !string.IsNullOrEmpty(d) && d.Length >= top; d = Path.GetDirectoryName(d))
        {
            var dir = RawPath.Exact(d);   // 잘라 낸 상위 폴더의 끝 공백을 떼고 옆의 폴더를 보지 않게
            if (Directory.Exists(dir) && CanOthersWrite(dir)) yield return dir;
            if (top == 0) break;   // 준비한 데이터 폴더 밖 — 바로 위 폴더만
        }
    }

    /// <summary>이 경로의 상위 폴더 중 이번 실행에서 준비한 데이터 폴더 (공통 폴더 · 프로필 폴더)</summary>
    internal static string[] PreparedAbove(string path)
    {
        var key = DataDirTrust.KeyOf(path);
        lock (Prepared) return Prepared.Where(r => key.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>이 settings.json 을 다른 사용자가 고쳤을 수 있는지: 지금 열려 있거나, 열려 있던 폴더(상위 포함)에 있고 아직 확인하지 않음</summary>
    internal static bool MayBeTampered(string file) => DataDirTrust.NeedsReview(file) || IsOpenNow(file);
}
