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
        try
        {
            using (var fs = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security))
                fs.Write(bytes, 0, bytes.Length);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
        FileStream? hold = null;
        try
        {
            // 읽기만 공유 — 다른 프로세스(kubectl)는 읽을 수 있고, 지우기는 이 핸들이 닫힐 때까지 실패한다
            hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (HasReparsePoint(path) || McpHelpers.IsLinkHandle(hold.SafeFileHandle, out var isDir) || isDir)
                throw new IOException("Temp file became a link or directory.");
            return new SecureTempFile(path, hold);
        }
        catch
        {
            hold?.Dispose();
            if (!HasReparsePoint(path)) TryDelete(path);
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

    internal static bool HasReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch { return true; }
        var root = System.IO.Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return true;
        var rest = full.Length > root.Length ? full[root.Length..] : "";
        var cur = root;
        foreach (var part in rest.Split(new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            cur = System.IO.Path.Combine(cur, part);
            try
            {
                if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }
        return false;
    }

    private static void EnsureDir(string dir)
    {
        var full = System.IO.Path.GetFullPath(dir);
        if (HasReparsePoint(full)) throw new IOException("Temp directory cannot be a reparse point.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var info = new DirectoryInfo(full);
        if (info.Exists)
        {
            try { info.SetAccessControl(security); } catch { /* 권한을 바꿀 수 없어도 파일 자체 ACL 은 따로 건다 */ }
        }
        else
        {
            var root = System.IO.Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) throw new IOException("Temp directory cannot be a reparse point.");
            var rest = full.Length > root.Length ? full[root.Length..] : "";
            var parts = rest.Split(new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            var cur = root;
            for (var i = 0; i < parts.Length; i++)
            {
                cur = System.IO.Path.Combine(cur, parts[i]);
                var seg = new DirectoryInfo(cur);
                if (!seg.Exists)
                {
                    if (i == parts.Length - 1) seg.Create(security);
                    else seg.Create();
                }
                if (HasReparsePoint(cur)) throw new IOException("Temp directory cannot be a reparse point.");
            }
            if (HasReparsePoint(full)) throw new IOException("Temp directory cannot be a reparse point.");
        }
    }

    /// <summary>
    /// 남은 임시 파일을 지운다 (앱 시작 때). 다른 Nubis 가 쓰는 중인 파일은 열려 있어 지워지지 않고 남는다
    /// </summary>
    public static int CleanupStale(string dir)
    {
        if (!Directory.Exists(dir) || HasReparsePoint(dir)) return 0;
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
        if (!HasReparsePoint(rootDir))
            try { n += CleanupStale(System.IO.Path.Combine(rootDir, K8sDirName)); } catch { }
        try
        {
            if (Directory.Exists(usersDir) && !HasReparsePoint(usersDir))
            {
                var opts = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var profile in Directory.EnumerateDirectories(usersDir, "*", opts))
                    if (!HasReparsePoint(profile))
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
        if (!HasReparsePoint(Path)) TryDelete(Path);
    }
}
