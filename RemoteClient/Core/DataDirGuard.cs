using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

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
/// - 다른 사용자가 고칠 수 있었던 settings.json 은 <see cref="SettingsSeal"/> 이 맞을 때만 실행 경로 설정을 믿는다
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

    // 이번 실행에서 (좁히기 전이라도) 다른 사용자가 쓸 수 있었던 폴더 — 그 안의 settings.json 은 이미 바뀌었을 수 있다
    private static readonly HashSet<string> Suspect = new(StringComparer.OrdinalIgnoreCase);

    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User ?? throw new InvalidOperationException("current user SID");
        }
    }

    /// <summary>
    /// 다른 일반 사용자가 아닌지: 현재 사용자 · SYSTEM · Administrators · Domain Admins(도메인 PC 의 관리자) · 서비스(S-1-5-80-*, TrustedInstaller 포함). CREATOR OWNER · OWNER RIGHTS 는 소유자를 따로 보므로 믿고,
    /// 앱 컨테이너(S-1-15-*)는 사용자 권한도 함께 있어야 접근되므로 다른 사용자로 보지 않는다
    /// </summary>
    internal static bool IsTrusted(SecurityIdentifier sid) =>
        sid == LocalSystem || sid == Administrators || sid == CurrentUser || sid.IsWellKnown(WellKnownSidType.AccountDomainAdminsSid) ||
        sid.Value is "S-1-3-0" or "S-1-3-4" || sid.Value.StartsWith("S-1-15-", StringComparison.Ordinal) ||
        sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal);

    /// <summary>누구나 해당하는 넓은 그룹</summary>
    private static bool IsBroadGroup(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.WorldSid) || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid) || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid) ||
        sid.IsWellKnown(WellKnownSidType.InteractiveSid) || sid.IsWellKnown(WellKnownSidType.AccountDomainUsersSid);

    /// <summary>다른 사용자가 이 폴더·파일(폴더면 새로 생길 하위 항목 포함)을 고칠 수 있는지. 권한을 읽지 못하거나 권한이 없는 파일 시스템(FAT)이면 true</summary>
    /// <param name="broadGroupsOnlyOnNetwork">
    /// 네트워크 경로에서는 넓은 그룹만 다른 사용자로 본다 — 회사의 폴더 리디렉션은 관리 그룹이 다양해 기본 위치를 쓰는 사용자에게 늘 경고가 뜬다
    /// </param>
    internal static bool CanOthersWrite(string path, bool broadGroupsOnlyOnNetwork = false) => Grants(path, WriteMask, broadGroupsOnlyOnNetwork);

    private static bool Grants(string path, int mask, bool broadGroupsOnlyOnNetwork = false)
    {
        try
        {
            path = Path.GetFullPath(path);
            var network = path.StartsWith(@"\\", StringComparison.Ordinal);
            if (!network && new DriveInfo(Path.GetPathRoot(path)!).DriveFormat is not ("NTFS" or "ReFS")) return true;
            Func<SecurityIdentifier, bool> other = network && broadGroupsOnlyOnNetwork ? IsBroadGroup : sid => !IsTrusted(sid);
            FileSystemSecurity acl = Directory.Exists(path)
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            // 소유자는 권한 목록과 상관없이 권한을 다시 바꿀 수 있다
            if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || other(owner)) return true;
            foreach (FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (r.AccessControlType == AccessControlType.Allow && ((int)r.FileSystemRights & mask) != 0 && other((SecurityIdentifier)r.IdentityReference))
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
    /// 폴더를 만들지 못하면 예외, 권한을 바꾸지 못한 것(FAT · exFAT · 네트워크 드라이브 · 다른 파일이 섞인 폴더)은 <see cref="IsOpenToOthers"/> 로 남는다.
    /// </summary>
    internal static void Prepare(string dir)
    {
        if (!Directory.Exists(dir))
        {
            try { new DirectoryInfo(dir).Create(PrivateSecurity()); }
            catch { Directory.CreateDirectory(dir); }
        }
        else
        {
            if (CanOthersWrite(dir)) lock (Suspect) Suspect.Add(KeyOf(dir));
            if (Grants(dir, WriteMask | ReadMask) && OnlyNubisFiles(dir)) Narrow(dir);
        }
        if (CanOthersWrite(dir)) lock (Suspect) Suspect.Add(KeyOf(dir));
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

    /// <summary>지금도 다른 사용자가 고칠 수 있는 폴더인지 (좁히지 못함) — 시작할 때 알린다</summary>
    internal static bool IsOpenToOthers(string dir) => WasOpen(dir) && CanOthersWrite(dir);

    /// <summary>이 settings.json 을 다른 사용자가 고쳤을 수 있는지: 폴더가 (좁히기 전에) 열려 있었거나 파일 자체가 열려 있음</summary>
    internal static bool MayBeTampered(string file) =>
        WasOpen(Path.GetDirectoryName(Path.GetFullPath(file)) ?? file) || (File.Exists(file) && CanOthersWrite(file));

    private static bool WasOpen(string dir) { lock (Suspect) return Suspect.Contains(KeyOf(dir)); }

    private static string KeyOf(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
}

/// <summary>
/// 프로그램을 실행하게 하거나 승인을 건너뛰게 하는 설정(편집기 · kubectl · 클라우드 인증 경로 · 읽기 전용 자동 승인)을 이 Windows 사용자가
/// 저장했다는 표시 (DPAPI). 다른 사용자는 만들 수 없어, 다른 사용자가 고칠 수 있는 폴더(FAT USB 포함)에서도 바뀐 값을 알아본다.
/// </summary>
internal static class SettingsSeal
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Nubis.SettingsSeal.v1");

    private static byte[] Digest(AppSettings s) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new object[]
    {
        s.SftpEditor, s.KubectlPath, s.AutoApproveReadOnly,
        s.CloudPaths.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new[] { kv.Key, kv.Value }).ToArray(),
    }));

    internal static string? Create(AppSettings s)
    {
        try { return Convert.ToBase64String(ProtectedData.Protect(Digest(s), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    internal static bool Matches(AppSettings s)
    {
        if (string.IsNullOrEmpty(s.TrustSeal)) return false;
        try { return ProtectedData.Unprotect(Convert.FromBase64String(s.TrustSeal), Entropy, DataProtectionScope.CurrentUser).AsSpan().SequenceEqual(Digest(s)); }
        catch { return false; }
    }

    /// <summary>표시가 맞지 않으면 위 설정을 기본값으로 되돌리고, 되돌린 값(파일의 키 이름 = 값)을 돌려준다</summary>
    internal static List<string> ResetUntrusted(AppSettings s)
    {
        var reset = new List<string>();
        if (Matches(s)) return reset;
        if (s.SftpEditor.Length > 0) { reset.Add($"SftpEditor = {s.SftpEditor}"); s.SftpEditor = ""; }
        if (s.KubectlPath.Length > 0) { reset.Add($"KubectlPath = {s.KubectlPath}"); s.KubectlPath = ""; }
        foreach (var (k, v) in s.CloudPaths) reset.Add($"CloudPaths.{k} = {v}");
        s.CloudPaths.Clear();
        if (s.AutoApproveReadOnly) { reset.Add("AutoApproveReadOnly = true"); s.AutoApproveReadOnly = false; }
        return reset;
    }
}
