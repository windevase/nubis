using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Nubis;

/// <summary>
/// 비밀이 든 임시 파일 (kubectl 이 읽을 복호화한 kubeconfig). 현재 사용자만 접근하도록 상속을 끊은 ACL 로 만들고,
/// 쓰는 동안 읽기 공유로 열어 두어(다른 Nubis 의 정리가 지우지 못하게) Dispose 때 지운다.
/// 앱이 비정상 종료해 남은 파일은 다음 시작 때 CleanupStale 이 지운다.
/// </summary>
public sealed class SecureTempFile : IDisposable
{
    /// <summary>쿠버네티스 임시 kubeconfig 폴더 (데이터 폴더 아래 — ClaudeGuard 가 이 폴더 읽기를 막는다)</summary>
    public static string K8sDir => System.IO.Path.Combine(AppPaths.DataDir, K8sDirName);

    public const string K8sDirName = "k8s-run";

    public string Path { get; }
    private FileStream? _hold;

    private SecureTempFile(string path, FileStream hold)
    {
        Path = path;
        _hold = hold;
    }

    public static SecureTempFile Create(string dir, string content, string extension = ".yaml")
    {
        EnsureDir(dir);
        var path = System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N") + extension);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl, AccessControlType.Allow));
        var bytes = new UTF8Encoding(false).GetBytes(content);
        using (var fs = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security))
            fs.Write(bytes, 0, bytes.Length);
        try
        {
            // 읽기만 공유 — 다른 프로세스(kubectl)는 읽을 수 있고, 지우기는 이 핸들이 닫힐 때까지 실패한다
            var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new SecureTempFile(path, hold);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User ?? throw new InvalidOperationException("current user SID");
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static void EnsureDir(string dir)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var info = new DirectoryInfo(dir);
        if (info.Exists)
        {
            if (IsReparsePoint(dir)) throw new IOException("Temp directory cannot be a reparse point.");
            try { info.SetAccessControl(security); } catch { /* 권한을 바꿀 수 없어도 파일 자체 ACL 은 따로 건다 */ }
        }
        else
        {
            info.Create(security);
            if (IsReparsePoint(dir)) throw new IOException("Temp directory cannot be a reparse point.");
        }
    }

    /// <summary>
    /// 남은 임시 파일을 지운다 (앱 시작 때). 다른 Nubis 가 쓰는 중인 파일은 열려 있어 지워지지 않고 남는다
    /// </summary>
    public static int CleanupStale(string dir)
    {
        if (!Directory.Exists(dir) || IsReparsePoint(dir)) return 0;
        var opts = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var n = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*", opts))
            if (TryDelete(f)) n++;
        return n;
    }

    /// <summary>
    /// 모든 프로필의 남은 임시 파일을 지운다 (앱 시작 때). 지난 실행이 다른 계정 프로필로 비정상 종료했거나 로그인 설정이 바뀌어
    /// 이번에 쓰는 프로필이 달라도, 공통 폴더(rootDir)와 users\* 프로필 폴더의 k8s-run 을 모두 정리한다.
    /// </summary>
    public static int CleanupAllStale(string rootDir, string usersDir)
    {
        var n = 0;
        if (!IsReparsePoint(rootDir))
            try { n += CleanupStale(System.IO.Path.Combine(rootDir, K8sDirName)); } catch { }
        try
        {
            if (Directory.Exists(usersDir) && !IsReparsePoint(usersDir))
            {
                var opts = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var profile in Directory.EnumerateDirectories(usersDir, "*", opts))
                    if (!IsReparsePoint(profile))
                        try { n += CleanupStale(System.IO.Path.Combine(profile, K8sDirName)); } catch { }
            }
        }
        catch { }
        return n;
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return !File.Exists(path); }
        catch { return false; }
    }

    public void Dispose()
    {
        var hold = System.Threading.Interlocked.Exchange(ref _hold, null);
        hold?.Dispose();
        TryDelete(Path);
    }
}
