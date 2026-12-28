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

// 업로드 계획 — 올릴 파일·폴더 훑기, 겹치는 이름, 서버의 링크 제외, 덮어쓰기 정책 (대부분 UI 독립)
public partial class SftpPanel
{
    /// <summary>업로드 덮어쓰기 정책: 사용자가 덮어쓰기(choice==0)를 승인하고 사전에 존재하던 파일만 fallback 덮어쓰기를 허용한다</summary>
    internal static (bool KnownMissing, bool AllowFallbackOverwrite) UploadOverwritePolicy(int choice, bool existedBefore)
    {
        var approvedOverwrite = choice == 0 && existedBefore;
        return (!approvedOverwrite, approvedOverwrite);
    }

    /// <summary>
    /// 업로드 계획: 올릴 파일(로컬, 원격 경로, 크기)과 만들 폴더. 폴더는 하위까지 훑는다 (백그라운드 스레드에서).
    /// 폴더 안에서 읽을 수 없는 하위 폴더·파일과 링크(정션·심볼릭 링크) 폴더는 건너뛰고 개수를 Skipped 로 — 하나 때문에 전체가 실패하지 않게
    /// </summary>
    internal static (List<(string Local, string Remote, long Size)> Files, List<string> Dirs, int Skipped) PlanUpload(string[] localPaths, string target, CancellationToken ct)
    {
        var files = new List<(string Local, string Remote, long Size)>();
        var dirs = new List<string>();
        var skipped = 0;
        foreach (var p in localPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (!RawPath.OpensAsTyped(p)) { skipped++; continue; }   // 고른 것이 아니라 끝 점을 뗀 이름의 항목이 올라간다
            // 가운데 이름이 공백으로 끝나면 탐색기가 보여 준 옆의 폴더와 다른 곳일 수 있다 — 그것이 네트워크로 가는 링크면 접속하지 않는다
            if (p.Split('\\', '/').Any(RawPath.IsOddName) && NetworkLinkGuard.NetworkTarget(RawPath.Full(p)) != null) { skipped++; continue; }
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
            var name = Path.GetFileName(full);
            // 드라이브 루트(C:\)는 이름이 비어 대상 폴더에 드라이브 전체가 풀려 올라간다 — 받지 않는다
            if (string.IsNullOrEmpty(name))
                throw new InvalidOperationException(L.F("드라이브 전체는 업로드할 수 없습니다: {0}", p));
            if (ValidateRemoteName(name) is { } bad)
                throw new InvalidOperationException(bad);
            if (IsLocalLink(new DirectoryInfo(full)) || IsLocalLink(new FileInfo(full)))
            {
                skipped++;
                continue;
            }
            if (Directory.Exists(full))
            {
                var root = Combine(target, name);
                dirs.Add(root);
                var scan = ScanLocalFolder(full, ct);
                dirs.AddRange(scan.Dirs.Select(d => Combine(root, d)));
                files.AddRange(scan.Files.Select(f => (f.Local, Combine(root, f.Rel), f.Size)));
                skipped += scan.Skipped;
            }
            else if (File.Exists(full)) files.Add((full, Combine(target, name), new FileInfo(full).Length));
        }
        return (files, dirs, skipped);
    }

    /// <summary>
    /// 서로 다른 로컬 폴더의 같은 이름을 한 번에 올리는 등 원격 경로가 겹치는 파일들 (파일끼리, 또는 파일과 폴더).
    /// 그대로 올리면 뒤 파일이 앞 파일을 덮어 하나만 남는다
    /// </summary>
    internal static List<string> DuplicateTargets(IEnumerable<(string Local, string Remote, long Size)> files, IEnumerable<string> dirs)
    {
        var seen = new HashSet<string>(dirs, StringComparer.Ordinal);
        return files.Where(f => !seen.Add(f.Remote)).Select(f => f.Remote).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>blocked 폴더(서버에서 심볼릭 링크이거나 폴더가 아닌 것)와 그 안의 파일·폴더를 계획에서 뺀다</summary>
    internal static (List<(string Local, string Remote, long Size)> Files, List<string> Dirs) ExcludeUnder(
        List<(string Local, string Remote, long Size)> files, List<string> dirs, IReadOnlyCollection<string> blocked)
    {
        if (blocked.Count == 0) return (files, dirs);
        var set = blocked.ToHashSet(StringComparer.Ordinal);
        bool Under(string path)
        {
            for (var p = path; p.Length > 1; p = ParentPath(p))
                if (set.Contains(p)) return true;
            return false;
        }
        return (files.Where(f => !Under(f.Remote)).ToList(), dirs.Where(d => !Under(d)).ToList());
    }

    /// <summary>올릴 폴더 자리에 이미 있는 심볼릭 링크·폴더 아닌 것 — 따라가지 않고 그 폴더만 건너뛴다 (백그라운드 스레드에서)</summary>
    private static List<string> BlockedUploadDirs(SftpClient c, List<string> dirs, CancellationToken ct)
    {
        if (!SftpRaw.LStatSupported) return [];
        var blocked = new System.Collections.Concurrent.ConcurrentBag<string>();
        try
        {
            Parallel.ForEach(dirs.Where(d => d.StartsWith('/')).Distinct(StringComparer.Ordinal), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, d =>
            {
                if (TryLStatAttributes(c, d) is { } now && (now.IsSymbolicLink || !now.IsDirectory)) blocked.Add(d);
            });
        }
        catch (AggregateException ex) when (ex.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(inner).Throw();
        }
        return blocked.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>올릴 로컬 파일을 열지 못했다 (다른 프로그램이 독점 · 권한 없음 · 사라짐) — 그 파일만 건너뛴다</summary>
    internal sealed class LocalFileUnreadableException(string path, Exception inner) : IOException(inner.Message, inner)
    {
        public string LocalPath { get; } = path;
    }

    /// <summary>
    /// 올릴 로컬 파일을 연다. 다른 프로그램이 쓰는 중이어도(기록 중인 로그 등) 상대가 공유를 허용하면 읽는다 — File.OpenRead 는 쓰는 중인 파일을 못 연다.
    /// 못 열면 <see cref="LocalFileUnreadableException"/>
    /// </summary>
    internal static Stream OpenLocalForUpload(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new LocalFileUnreadableException(path, ex); }
    }

    /// <summary>"안내 (N개): a, b, c ..." 에 넣을 이름 목록 (앞 3개)</summary>
    internal static string FirstNames(IReadOnlyCollection<string> names) => string.Join(", ", names.Take(3)) + (names.Count > 3 ? " ..." : "");

    /// <summary>정션·심볼릭 링크(파일·폴더)인가 — OneDrive 클라우드 파일 같은 다른 재분석 지점은 LinkTarget 이 null 이라 링크가 아니다</summary>
    internal static bool IsLocalLink(FileSystemInfo e) => (e.Attributes & FileAttributes.ReparsePoint) != 0 && e.LinkTarget != null;

    /// <summary>훑기 한도에 이르렀는가 — 파일과 폴더를 합쳐 센다 (이미 모은 개수가 한도 이상이면 하나 더 담을 수 없다)</summary>
    internal static bool LocalScanLimitHit(int files, int dirs, int max) => (long)files + dirs >= max;

    /// <summary>ScanLocalFolder 가 파일·폴더 수 한도(maxFiles)를 넘어 멈췄다</summary>
    public sealed class LocalScanLimitException : Exception;

    /// <summary>
    /// 로컬 폴더를 하위까지 훑는다. Dirs·Files 의 Rel 은 root 기준 "/" 구분 상대 경로 (폴더는 부모가 먼저).
    /// 숨김·시스템 파일도 포함한다. 열 수 없는 하위 폴더(권한 없음)·크기를 못 읽는 파일·링크(정션·심볼릭 링크 폴더·파일 — 순환·밖으로 나감)는
    /// 건너뛰고 Skipped 로 센다. 보통 경로로 열 수 없는 이름(<see cref="RawPath.IsOddName(string)"/>: 끝 점 · 공백, 장치 이름)도 — "d." 를 열면 Windows 가
    /// 옆의 "d" 를 열어, 건너뛴 링크 밖의 파일이 올라가거나 승인 없이 네트워크에 접속한다. root 자체를 못 열면 예외 (사용자가 고른 폴더라 조용히 비우지 않는다).
    /// maxFiles 를 넘는 파일·폴더(합계)를 찾으면 더 훑지 않고 <see cref="LocalScanLimitException"/> (MCP 업로드가 수십만 개를 끝까지 세지 않게)
    /// </summary>
    public static (List<string> Dirs, List<(string Local, string Rel, long Size)> Files, int Skipped) ScanLocalFolder(string root, CancellationToken ct = default,
        int maxFiles = int.MaxValue)
    {
        var dirs = new List<string>();
        var files = new List<(string Local, string Rel, long Size)>();
        var skipped = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        string Rel(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts).ToList(); }
            catch (Exception ex) when (dir != root && ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                skipped++;   // 열 수 없는 하위 폴더 — 원격에 빈 폴더도 만들지 않는다
                continue;
            }
            if (dir != root)
            {
                if (LocalScanLimitHit(files.Count, dirs.Count, maxFiles)) throw new LocalScanLimitException();   // 폴더도 한도에 포함
                dirs.Add(Rel(dir));
            }
            var subdirs = new List<string>();
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (RawPath.IsOddName(e.Name)) { skipped++; continue; }
                try
                {
                    if (e is DirectoryInfo d)
                    {
                        // 정션·심볼릭 링크 폴더는 따라가지 않는다 (OneDrive 클라우드 파일 같은 다른 재분석 지점은 LinkTarget 이 null 이라 그대로 훑는다)
                        if (IsLocalLink(d)) { skipped++; continue; }
                        subdirs.Add(d.FullName);
                    }
                    else if (e is FileInfo f)
                    {
                        // 파일 심볼릭 링크는 따라가지 않는다 (폴더 링크와 같은 이유 — 링크가 가리키는 밖의 파일(비밀 키 등)이 원격에 올라가지 않게). 건너뛴 수에 포함
                        if (IsLocalLink(f)) { skipped++; continue; }
                        if (LocalScanLimitHit(files.Count, dirs.Count, maxFiles)) throw new LocalScanLimitException();
                        files.Add((f.FullName, Rel(f.FullName), f.Length));
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { skipped++; }
            }
            // 이름순으로 훑게 (스택이라 거꾸로 넣는다)
            subdirs.Sort(StringComparer.OrdinalIgnoreCase);
            for (var i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
        return (dirs, files, skipped);
    }
}
