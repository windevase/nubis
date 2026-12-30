using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

// MCP 도구: SFTP 전송 (sftp_download · sftp_upload) — 등록은 MainWindow.McpSftp.cs 의 SftpTools
public partial class MainWindow
{
    /// <summary>sftp_download 한 번에 받을 수 있는 전체 크기</summary>
    private const long MaxDownloadBytes = 20L * 1024 * 1024 * 1024;
    /// <summary>받은 뒤에도 남겨 둘 디스크 여유 공간</summary>
    private const long DownloadDiskReserve = 1L * 1024 * 1024 * 1024;

    /// <summary>폴더가 있는 드라이브의 여유 공간 (알 수 없으면 null)</summary>
    private static long? FreeSpace(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { return null; }
    }

    private async Task<string> SftpDownloadAsync(JsonElement a)
    {
        if (McpSftpRules.CollectPaths("path", Arg(a, "path"), "paths", StringListArg(a, "paths"), ignoreCase: false, out var paths) is { } badArgs)
            throw new McpToolException(badArgs);
        var conn = await SftpTargetAsync(a);
        var h = conn.Host;
        var downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var nubisDir = Path.Combine(downloadsDir, "Nubis");
        var root = Path.Combine(nubisDir, SftpPanel.SafeLocalName(h.DisplayName));
        var target = conn.Label;
        var auditTarget = conn.AuditLabel;
        var multi = paths.Count > 1;
        var what = (multi ? $"받기 ({paths.Count}개):{McpSftpRules.ListText(paths, McpSftpRules.MaxMultiPaths)}" : $"받기: {paths[0]}") + $"\n저장 위치: {root}";
        var auditPath = multi ? $"{paths.Count}개: {string.Join(", ", paths)}" : paths[0];
        var ok = await OnUiAsync(() => AskApprovalAsync("sftp_download", L.T("Claude 가 파일 다운로드를 요청합니다"),
            L.T("서버의 파일을 이 PC 로 받습니다. 기존 파일은 덮어쓰지 않습니다(이름 뒤에 번호).") +
            (multi ? L.F("\n받을 항목: {0}개", paths.Count) : "") + conn.Note, new[] { target }, what));
        AuditLog.Write("sftp_download", new[] { auditTarget }, what, ok ? "승인" : "거부");
        if (!ok) throw new McpToolException("사용자가 거부했습니다.");

        var count = 0;
        long bytes = 0;
        var finished = new List<string>();   // 다 받은 항목 "원격 → 로컬"
        var failed = new List<string>();     // 받지 못한 항목 (없음·권한 없음·특수 파일)
        string Progress() =>
            $"중단 전까지 파일 {count}개 받음 ({SftpPanel.HumanSize(bytes)}), 받던 파일은 일부만 저장됐을 수 있음 — 저장 위치 {root}" +
            (multi && finished.Count > 0 ? $"\n다 받은 항목 {finished.Count}개:{McpSftpRules.ListText(finished, 50)}" : "") +
            (failed.Count > 0 ? $"\n받지 못한 항목 {failed.Count}개:{McpSftpRules.ListText(failed, 50)}" : "");
        try
        {
            return await WithSftp(conn, (c, ct) => DownloadCore(c, ct), Progress);
        }
        catch (McpToolException ex)
        {
            AuditLog.Write("sftp_download", new[] { auditTarget }, auditPath, $"실패 (파일 {count}개 받음): {ex.Message}");
            throw;
        }
        catch (OperationCanceledException)
        {
            // 접속 전 취소(Task.Run 의 토큰, WithSftp 첫 ThrowIfCancellationRequested)는 McpToolException 으로 바뀌지 않는다 — 취소 기록을 남긴다
            AuditLog.Write("sftp_download", new[] { auditTarget }, auditPath, $"요청 취소로 중단 (파일 {count}개 받음)");
            throw new McpToolException($"요청이 취소되어 중단했습니다 (파일 {count}개 받음).");
        }
        catch (Exception ex)
        {
            // 접속·인증 실패 등도 '승인' 기록만 남지 않게 결과를 적는다
            AuditLog.Write("sftp_download", new[] { auditTarget }, auditPath, $"실패 (파일 {count}개 받음): {ex.Message}");
            throw;
        }

        string DownloadCore(Renci.SshNet.SftpClient c, CancellationToken ct)
        {
            if (!McpHelpers.VerifyNoLinkSegments(downloadsDir, requireExistingLeaf: false))
                throw new McpToolException("다운로드 저장 폴더 경로에 심볼릭 링크/정션이 있거나 접근할 수 없어 중단했습니다.");
            Directory.CreateDirectory(downloadsDir);
            if (!McpHelpers.TryOpenNonLinkPath(downloadsDir, requireDirectory: true, out var dlFinalRaw, out _) ||
                string.IsNullOrEmpty(dlFinalRaw))
                throw new McpToolException("다운로드 저장 폴더가 심볼릭 링크/정션이거나 접근할 수 없어 중단했습니다.");

            if (!McpHelpers.VerifyNoLinkSegments(nubisDir, requireExistingLeaf: false))
                throw new McpToolException("다운로드 저장 폴더(Nubis)가 심볼릭 링크/정션이거나 접근할 수 없어 중단했습니다.");
            Directory.CreateDirectory(nubisDir);
            string nubisFinal;
            try { nubisFinal = SftpPanel.VerifyDownloadDirectoryContained(nubisDir, dlFinalRaw); }
            catch (IOException ex) { throw new McpToolException(ex.Message); }

            if (!McpHelpers.VerifyNoLinkSegments(root, requireExistingLeaf: false))
                throw new McpToolException("다운로드 저장 폴더가 심볼릭 링크/정션이거나 접근할 수 없어 중단했습니다.");
            Directory.CreateDirectory(root);
            string rootFinalRaw;
            try { rootFinalRaw = SftpPanel.VerifyDownloadDirectoryContained(root, nubisFinal); }
            catch (IOException ex) { throw new McpToolException(ex.Message); }
            var rootFinal = Path.TrimEndingDirectorySeparator(McpHelpers.StripExtendedPrefix(rootFinalRaw)) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            var skipped = new List<string>();
            var renamed = new List<string>();
            string Get(string remote, bool isDir, string local, long size)
            {
                if (!Path.GetFullPath(local).StartsWith(full, StringComparison.OrdinalIgnoreCase)) throw new McpToolException("허용되지 않는 파일 이름이 있어 중단했습니다.");
                if (isDir)
                {
                    Directory.CreateDirectory(local);
                    try { SftpPanel.VerifyDownloadDirectoryContained(local, rootFinal); }
                    catch (IOException ex) { throw new McpToolException(ex.Message); }
                    foreach (var f in c.ListDirectory(remote).Where(f => f.Name is not "." and not ".."))
                    {
                        // Windows 는 대소문자를 구분하지 않고 SafeLocalName 이 다른 이름을 같게 만들 수 있다 (A 와 a, a:b 와 a_b) —
                        // 먼저 받은 파일을 덮어쓰지 않게 이미 있으면 번호를 붙인다 (받는 최상위 폴더는 새로 만든 빈 폴더라 있는 것은 이번에 받은 것)
                        var wanted = Path.Combine(local, SftpPanel.SafeLocalName(f.Name));
                        var childLocal = SftpPanel.UniquePath(wanted, f.IsDirectory);
                        var recordedRename = false;
                        if (childLocal != wanted && f.IsDirectory) { renamed.Add($"{f.FullName} → {Path.GetFileName(childLocal)}"); recordedRename = true; }
                        // 장치·FIFO·소켓은 받지 않는다 (/dev/zero 류는 끝없이 이어지고, FIFO 는 멈춘다)
                        if (!f.IsSymbolicLink && !f.IsDirectory && !f.IsRegularFile) { skipped.Add($"{f.FullName} (일반 파일이 아님)"); continue; }
                        if (!f.IsSymbolicLink)
                        {
                            var savedChild = Get(f.FullName, f.IsDirectory, childLocal, f.Length);
                            if (!recordedRename && savedChild != wanted) renamed.Add($"{f.FullName} → {Path.GetFileName(savedChild)}");
                            continue;
                        }
                        // 심볼릭 링크: 대상을 stat 해서 일반 파일이면 내용을 받고, 폴더 링크는 따라가지 않는다
                        // (순환·받는 폴더 밖(/ 등)으로 이어져 끝없이 받는 일을 막음). 깨진 링크도 건너뛰고 결과에 적는다
                        ct.ThrowIfCancellationRequested();
                        Renci.SshNet.Sftp.SftpFileAttributes? linkTarget;
                        try { linkTarget = c.GetAttributes(f.FullName); }
                        catch (Renci.SshNet.Common.SftpPathNotFoundException) { linkTarget = null; }
                        catch (Renci.SshNet.Common.SftpPermissionDeniedException) { linkTarget = null; }
                        if (linkTarget == null) skipped.Add($"{f.FullName} (깨진 링크 또는 대상 권한 없음)");
                        else if (linkTarget.IsDirectory) skipped.Add($"{f.FullName} (폴더 링크 — 따라가지 않음)");
                        else if (!linkTarget.IsRegularFile) skipped.Add($"{f.FullName} (일반 파일이 아닌 링크 대상)");
                        else
                        {
                            var savedChild = Get(f.FullName, false, childLocal, linkTarget.Size);
                            if (savedChild != wanted) renamed.Add($"{f.FullName} → {Path.GetFileName(savedChild)}");
                        }
                    }
                    return local;
                }
                if (count >= 5000) throw new McpToolException("파일이 5000개를 넘어 중단했습니다.");
                // 전체 크기 상한과 디스크 여유 공간 (서버의 큰 폴더·로그를 통째로 받아 이 PC 디스크를 채우지 않게)
                if (bytes + size > MaxDownloadBytes)
                    throw new McpToolException($"받을 전체 크기가 {SftpPanel.HumanSize(MaxDownloadBytes)} 를 넘어 중단했습니다. 필요한 파일만 골라 받으세요.");
                if (FreeSpace(root) is { } free && free < size + DownloadDiskReserve)
                    throw new McpToolException($"이 PC 디스크 여유 공간이 부족해 중단했습니다 (여유 {SftpPanel.HumanSize(free)}, 받을 파일 {SftpPanel.HumanSize(size)}).");
                ct.ThrowIfCancellationRequested();
                try { SftpPanel.VerifyDownloadDirectoryContained(Path.GetDirectoryName(local)!, rootFinal); }
                catch (IOException ex) { throw new McpToolException(ex.Message); }
                // 목록의 크기는 받는 동안 늘 수 있다 (자라는 로그) — 쓰는 동안에도 남은 한도·여유 공간을 넘으면 멈춘다
                var allowed = MaxDownloadBytes - bytes;
                if (FreeSpace(root) is { } freeNow) allowed = Math.Min(allowed, freeNow - DownloadDiskReserve);
                var part = $"{local}.{Guid.NewGuid().ToString("N")[..8]}.part";
                var partCreated = false;
                string savedPath;
                try
                {
                    using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        partCreated = true;
                        c.DownloadFile(remote, new LimitedWriteStream(new CancellableStream(fs, ct), allowed, () =>
                            $"받는 중 크기 한도(전체 {SftpPanel.HumanSize(MaxDownloadBytes)}) 또는 디스크 여유 공간(1GB 남김)을 넘어 중단했습니다: {remote}"));
                        bytes += fs.Length;
                    }
                    savedPath = SftpPanel.MovePartToUniqueDestination(part, local);
                    partCreated = false;
                }
                catch
                {
                    if (partCreated) try { File.Delete(part); } catch { }
                    throw;
                }
                count++;   // 다 받은 파일만 센다 (실패 메시지의 진행 상황)
                return savedPath;
            }

            // 항목마다: 없음·권한 없음·특수 파일은 그 항목만 빼고 나머지는 받는다 (결과에 따로 적음). 한도·취소·연결 오류는 전체를 멈춘다
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                Renci.SshNet.Sftp.SftpFileAttributes attr;
                try { attr = c.GetAttributes(path); }
                catch (Renci.SshNet.Common.SftpPathNotFoundException) { failed.Add($"{path} (원격 경로가 없음)"); continue; }
                catch (Renci.SshNet.Common.SftpPermissionDeniedException) { failed.Add($"{path} (권한 없음)"); continue; }
                if (!attr.IsDirectory && !attr.IsRegularFile) { failed.Add($"{path} (일반 파일이 아님 — 장치·FIFO·소켓 등)"); continue; }
                var top = SftpPanel.UniquePath(Path.Combine(root, SftpPanel.SafeLocalName(McpHelpers.RemoteFileName(path))), attr.IsDirectory);
                var before = count;
                string savedTop;
                try { savedTop = Get(path, attr.IsDirectory, top, attr.Size); }
                // 여러 항목이면 폴더 안의 권한 없는 파일 등으로 그 항목만 멈추고 다음 항목으로 (한도 · 취소 · 연결 오류는 전체를 멈춤)
                catch (Exception ex) when (multi && ex is Renci.SshNet.Common.SftpPermissionDeniedException or Renci.SshNet.Common.SftpPathNotFoundException)
                {
                    failed.Add($"{path} ({(ex is Renci.SshNet.Common.SftpPermissionDeniedException ? "안의 항목에 권한 없음" : "받는 중 없어진 항목")} — 그 전까지 파일 {count - before}개 받음, 일부는 {top} 에 남음)");
                    continue;
                }
                finished.Add($"{path} → {savedTop}");
            }
            if (finished.Count == 0)
                throw new McpToolException(multi ? "받은 항목이 없습니다:" + McpSftpRules.ListText(failed, 50) : $"받지 못했습니다: {failed[0]}");

            var note = (skipped.Count == 0 ? "" : $", 심볼릭 링크 등 {skipped.Count}개 건너뜀") + (failed.Count == 0 ? "" : $", 받지 못한 항목 {failed.Count}개");
            AuditLog.Write("sftp_download", new[] { auditTarget }, auditPath, $"완료 {count}개 {SftpPanel.HumanSize(bytes)}{note}" +
                (failed.Count == 0 ? "" : " — 받지 못함: " + string.Join(", ", failed)));
            var head = multi
                ? $"받았습니다: 항목 {finished.Count}/{paths.Count}개, 파일 {count}개 ({SftpPanel.HumanSize(bytes)}):{McpSftpRules.ListText(finished, McpSftpRules.MaxMultiPaths)}"
                : $"받았습니다: {count}개 ({SftpPanel.HumanSize(bytes)}) → {finished[0][(paths[0].Length + 3)..]}";
            return head +
                   (failed.Count == 0 ? "" : $"\n받지 못한 항목 {failed.Count}개:{McpSftpRules.ListText(failed, McpSftpRules.MaxMultiPaths)}") +
                   (skipped.Count == 0 ? "" : $"\n건너뛴 심볼릭 링크 등 {skipped.Count}개:\n" + string.Join("\n", skipped.Take(50)) +
                                              (skipped.Count > 50 ? $"\n… 외 {skipped.Count - 50}개" : "")) +
                   (renamed.Count == 0 ? "" : $"\n이 PC 에서 이름이 겹쳐(대소문자·쓸 수 없는 글자) 번호를 붙인 {renamed.Count}개:\n" + string.Join("\n", renamed.Take(50)) +
                                              (renamed.Count > 50 ? $"\n… 외 {renamed.Count - 50}개" : ""));
        }
    }

    /// <summary>
    /// sftp_upload 에서 올릴 로컬 항목 하나 (최상위) — 폴더면 하위 폴더(로컬 절대 경로, 부모가 먼저)와 파일 목록·크기.
    /// Skipped: 훑으면서 건너뛴 항목 수 (정션·심볼릭 링크 폴더 — 따라가지 않음, 열 수 없는 항목)
    /// </summary>
    private sealed record UploadTop(string Local, bool IsDir, List<(string Path, long Size)> Files, List<string> Dirs, int Skipped);

    /// <summary>sftp_upload 승인 전 로컬 검사 (백그라운드 스레드): 절대 경로 · 막힌 경로 · 있는지 · 겹침, 파일마다 막힌 경로와 크기. 5000개를 넘으면 세다가 멈춘다</summary>
    private static List<UploadTop> ScanUploadLocals(IReadOnlyList<string> locals, CancellationToken ct)
    {
        var tops = new List<UploadTop>();
        var counted = 0;
        foreach (var raw in locals)
        {
            if (!Path.IsPathFullyQualified(raw)) throw new McpToolException($"local_path 는 절대 경로여야 합니다: {raw}");
            // 정리한 경로로 다룬다 — "C:\a\.." 의 이름이 ".." 가 되어 원격 지정 폴더 밖(상위)에 쓰이지 않게.
            // 원격 최상위 이름도 이 값에서 구하므로 승인 창에도 정리된 경로가 보인다
            var local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (McpSftpRules.UploadTopName(local) is null)
                throw new McpToolException($"이 경로는 올릴 수 없습니다 (드라이브 루트이거나 이름이 없음): {raw}");
            if (McpHelpers.BlockedUploadReason(local, AppPaths.DataDir, AppPaths.RootDir) is { } why) throw new McpToolException(why);
            var isDir = Directory.Exists(local);
            if (!isDir && !File.Exists(local)) throw new McpToolException($"로컬 경로가 없습니다: {local}");
            var files = new List<(string Path, long Size)>();
            var dirs = new List<string>();
            var skipped = 0;
            if (isDir)
            {
                // 패널과 같은 훑기 — 정션·심볼릭 링크 폴더는 따라가지 않는다 (Directory.Enumerate*(AllDirectories) 는 따라가 순환·밖으로 나감)
                try
                {
                    var scan = SftpPanel.ScanLocalFolder(local, ct, 5000 - counted);
                    foreach (var f in scan.Files) files.Add((f.Local, f.Size));
                    dirs.AddRange(scan.Dirs.Select(d => Path.Combine(local, d.Replace('/', '\\'))));
                    skipped = scan.Skipped;
                    counted += scan.Files.Count + scan.Dirs.Count;   // 폴더도 한도에 포함 (빈 폴더 수만 개로 원격 폴더 만들기·승인 창이 부풀지 않게)
                }
                catch (SftpPanel.LocalScanLimitException) { throw new McpToolException("파일·폴더가 5000개를 넘습니다."); }
            }
            else
            {
                if (++counted > 5000) throw new McpToolException("파일·폴더가 5000개를 넘습니다.");
                files.Add((local, 0L));
            }
            tops.Add(new UploadTop(local, isDir, files, dirs, skipped));
        }
        if (McpSftpRules.LocalPathListProblem(tops.Select(t => Path.GetFullPath(t.Local)).ToList()) is { } overlap) throw new McpToolException(overlap);
        foreach (var t in tops)
            for (var i = 0; i < t.Files.Count; i++)
            {
                if (McpHelpers.BlockedUploadReason(t.Files[i].Path, AppPaths.DataDir, AppPaths.RootDir) is { } blocked) throw new McpToolException(blocked);
                t.Files[i] = (t.Files[i].Path, new FileInfo(t.Files[i].Path).Length);
            }
        return tops;
    }

    private async Task<string> SftpUploadAsync(JsonElement a)
    {
        var conn = await SftpTargetAsync(a);
        var many = StringListArg(a, "local_paths")?.Select(x => x.Trim().Trim('"')).ToList();
        if (McpSftpRules.CollectPaths("local_path", Arg(a, "local_path").Trim().Trim('"'), "local_paths", many, ignoreCase: true, out var locals) is { } badArgs)
            throw new McpToolException(badArgs);
        if (McpSftpRules.ValidateRemotePath(Arg(a, "remote_dir"), out var remoteDir) is { } badRemote)
            throw new McpToolException($"remote_dir: {badRemote}");
        if (McpSftpRules.ResolveConflictMode(Arg(a, "on_conflict"), BoolArg(a, "overwrite"), out var mode) is { } badMode) throw new McpToolException(badMode);
        // 링크(끊긴 링크 포함)를 알아볼 수 없으면 승인 창을 띄우기 전에 거부한다 (UploadDecision 이 링크를 구분해야 함)
        if (!SftpRaw.LStatSupported) throw new McpToolException("이 SSH.NET 버전에서는 심볼릭 링크를 확인할 수 없어 sftp_upload 를 쓸 수 없습니다.");
        // 있는 파일을 덮어쓰는 교체는 링크를 건드리지 않는 posix-rename 이 있어야 한다 (없으면 RenameFile 로 대신하지 않고 거부)
        if (mode == "overwrite" && !SftpRaw.PosixRenameSupported)
            throw new McpToolException("이 SSH.NET 버전에서는 링크를 건드리지 않고 파일을 교체할 수 없어(posix-rename 없음) on_conflict=overwrite 를 쓸 수 없습니다.");

        // UNC 경로는 존재 확인·정규화(FinalPath)만으로도 그 서버에 Windows 자격 증명(NTLM)을 보낼 수 있다.
        // 외부 공유는 BlockedUploadReason 이 허용하지만, 파일 시스템에 닿기 전에 먼저 사용자 승인을 받는다
        var uncLocals = locals.Where(McpImport.IsUncLike).ToList();
        if (uncLocals.Count > 0)
        {
            foreach (var u in uncLocals)
            {
                if (u.Length >= 4 && (u[3] is '\\' or '/') &&
                    ((u[0] is '\\' or '/') && (u[1] is '\\' or '/') && u[2] is '?' or '.' || (u[0] is '\\' or '/') && u[1] == '?' && u[2] == '?'))
                    throw new McpToolException("장치 경로는 업로드할 수 없습니다. 드라이브 경로(C:\\...)나 일반 네트워크 공유 경로를 쓰세요.");
                if (McpHelpers.IsLocalOrAdminUnc(u))
                    throw new McpToolException("이 PC 를 가리키는 네트워크 경로나 관리 공유($)는 업로드할 수 없습니다. 드라이브 경로(C:\\...)를 쓰세요.");
            }
            var uncWhat = string.Join("\n", uncLocals.Select(McpHelpers.VisibleControlChars));
            var uncOk = await OnUiAsync(() => AskApprovalAsync("sftp_upload", L.T("Claude 가 네트워크 경로(UNC) 접근을 요청합니다"),
                L.T("파일 정보를 확인하기 위해 아래 네트워크 경로에 접속합니다. 이 PC 의 Windows 자격 증명(NTLM)이 해당 서버로 전송됩니다. 믿을 수 있는 서버인지 확인하세요."),
                new[] { conn.Label }, uncWhat));
            AuditLog.Write("sftp_upload", new[] { conn.AuditLabel }, $"UNC 사전 확인: {string.Join(", ", uncLocals)}", uncOk ? "승인" : "거부");
            if (!uncOk) throw new McpToolException("사용자가 네트워크 경로(UNC) 접근을 거부했습니다.");
        }

        // 로컬 폴더 훑기·파일마다 검사는 디스크를 오래 읽을 수 있어 UI 스레드에서 돌지 않게 (앞의 await 가 UI 스레드에서 이어질 수 있음)
        var tops = await Task.Run(() => ScanUploadLocals(locals, McpRequest.Token), McpRequest.Token);
        var fileCount = tops.Sum(t => t.Files.Count);
        var total = tops.Sum(t => t.Files.Sum(f => f.Size));

        var target = conn.Label;
        var auditTarget = conn.AuditLabel;
        var multi = tops.Count > 1;
        string TopText(UploadTop t) => $"{t.Local}{(t.IsDir ? $" (폴더, 파일 {t.Files.Count}개)" : "")}";
        var localSkipped = tops.Sum(t => t.Skipped);
        var skipLine = localSkipped > 0 ? "\n" + McpSftpRules.LocalSkipText(localSkipped) : "";
        var modeText = mode switch
        {
            "overwrite" => "\n같은 이름이 있으면 덮어씀 (심볼릭 링크는 덮어쓰지 않음, 폴더는 병합)",
            "skip" => "\n같은 이름이 있으면 건너뜀 (폴더는 병합)",
            _ => "\n같은 이름 파일이 하나라도 있으면 아무것도 올리지 않음 (폴더는 병합)",
        };
        var what = (multi
            ? $"올리기 ({tops.Count}개, 파일 {fileCount}개) — {SftpPanel.HumanSize(total)}:{McpSftpRules.ListText(tops.Select(TopText).ToList(), McpSftpRules.MaxMultiPaths)}"
            : $"올리기: {TopText(tops[0])} — {SftpPanel.HumanSize(total)}") + $"\n원격 폴더: {remoteDir}" + modeText + skipLine;
        var auditLocal = multi ? $"{tops.Count}개: {string.Join(", ", locals)}" : locals[0];
        var modeNote = mode switch
        {
            "overwrite" => L.T("\n원격에 같은 이름 파일이 있으면 덮어씁니다.") +
                           L.T("\n덮어쓸 파일에 setuid/setgid 권한이 있으면 덮어써도 그 권한이 유지됩니다."),
            "skip" => L.T("\n원격에 같은 이름이 있으면 건너뜁니다."),
            _ => L.T("\n원격에 같은 이름 파일이 하나라도 있으면 아무것도 올리지 않습니다."),
        };
        var ok = await OnUiAsync(() => AskApprovalAsync("sftp_upload", L.T("Claude 가 파일 업로드를 요청합니다"),
            L.T("이 PC 의 파일을 서버로 보냅니다. 보내도 되는 파일인지 확인하세요.") + modeNote +
            (localSkipped > 0 ? L.F("\n정션·심볼릭 링크 폴더·파일이나 열 수 없는 항목 {0}개는 건너뜁니다 (링크는 따라가지 않음).", localSkipped) : "") + conn.Note, new[] { target }, what));
        AuditLog.Write("sftp_upload", new[] { auditTarget }, what, ok ? "승인" : "거부");
        if (!ok) throw new McpToolException("사용자가 거부했습니다.");

        var done = 0;
        var planned = 0;
        var overwritten = 0;
        var madeDirs = 0;
        // 중단 시 진행 상황: 덮어쓴 파일(원래 내용은 사라짐) · 새로 만든 폴더까지 알린다
        string Done() => $"올릴 파일 {(planned > 0 ? planned : fileCount)}개 중 {done}개 올림" +
                         (overwritten > 0 ? $"(그중 덮어씀 {overwritten}개)" : "") + (madeDirs > 0 ? $", 폴더 {madeDirs}개 만듦" : "");
        try
        {
            return await WithSftp(conn, (c, ct) => UploadCore(c, ct), () => Done() + ", 올리던 파일은 원격에 일부만 남았을 수 있음");
        }
        catch (McpToolException ex)
        {
            AuditLog.Write("sftp_upload", new[] { auditTarget }, auditLocal, $"실패 ({Done()}): {ex.Message}");
            throw;
        }
        catch (OperationCanceledException)
        {
            AuditLog.Write("sftp_upload", new[] { auditTarget }, auditLocal, $"요청 취소로 중단 ({Done()})");
            throw new McpToolException($"요청이 취소되어 중단했습니다 ({Done()}).");
        }
        catch (Exception ex)
        {
            AuditLog.Write("sftp_upload", new[] { auditTarget }, auditLocal, $"실패 ({Done()}): {ex.Message}");
            throw;
        }

        string UploadCore(Renci.SshNet.SftpClient c, CancellationToken ct)
        {
            // 승인 대기 중 최상위 경로가 링크·정션으로 바뀌었을 수 있다 — 접속 뒤 쓰기 전에 다시 검사 (파일별 핸들 검사는 아래)
            foreach (var t in tops)
                if (McpHelpers.BlockedUploadReason(t.Local, AppPaths.DataDir, AppPaths.RootDir) is { } again) throw new McpToolException(again);

            // 1) 계획: 원격의 지금 상태(LSTAT — 링크를 따라가지 않음)를 보고 항목마다 할 일을 정한다. 이 단계에서는 서버를 바꾸지 않는다 —
            //    거부할 항목(링크 자리 · 종류가 다른 같은 이름)이나 fail 의 같은 이름이 있으면 아무것도 올리기 전에 멈춘다
            var createDirs = new List<string>();
            var jobs = new List<(string Local, string Remote, long Size, bool Overwrite)>();
            var skipped = new List<string>();
            var conflicts = new List<string>();
            var skippedInside = 0;
            var roots = new List<string>();
            static bool Under(List<string> prefixes, string r) => prefixes.Any(p => r.StartsWith(p.TrimEnd('/') + "/", StringComparison.Ordinal));
            void DecideFile(string local, string remote, long size)
            {
                var at = TryLStat(c, remote);
                var (act, why) = McpSftpRules.UploadDecision(mode, false, at != null, at?.IsSymbolicLink == true, at?.IsDirectory == true, at?.IsRegularFile == true);
                switch (act)
                {
                    case McpSftpRules.UploadAction.Create: jobs.Add((local, remote, size, false)); break;
                    case McpSftpRules.UploadAction.Overwrite: jobs.Add((local, remote, size, true)); break;
                    case McpSftpRules.UploadAction.Skip: skipped.Add($"{remote} ({why})"); break;
                    case McpSftpRules.UploadAction.Conflict: conflicts.Add($"{remote} ({why})"); break;
                    default: throw new McpToolException($"{why}: {remote}");
                }
            }
            foreach (var t in tops)
            {
                var root = SftpPanel.Combine(remoteDir, McpSftpRules.UploadTopName(t.Local)
                    ?? throw new McpToolException($"이 경로는 올릴 수 없습니다: {t.Local}"));
                roots.Add($"{t.Local} → {root}");
                if (!t.IsDir) { ct.ThrowIfCancellationRequested(); DecideFile(t.Local, root, t.Files[0].Size); continue; }
                string RemoteOf(string f) => SftpPanel.Combine(root, Path.GetRelativePath(t.Local, f).Replace('\\', '/'));
                var skipDirs = new List<string>();
                var newDirs = new List<string>();
                // 상위 폴더부터 (ScanLocalFolder 의 Dirs 는 부모가 먼저)
                foreach (var d in new[] { t.Local }.Concat(t.Dirs))
                {
                    ct.ThrowIfCancellationRequested();
                    var rd = d == t.Local ? root : RemoteOf(d);
                    if (Under(skipDirs, rd)) continue;
                    if (Under(newDirs, rd)) { createDirs.Add(rd); continue; }   // 새로 만들 폴더 안 — 서버에 물을 필요 없음
                    var at = TryLStat(c, rd);
                    var (act, why) = McpSftpRules.UploadDecision(mode, true, at != null, at?.IsSymbolicLink == true, at?.IsDirectory == true, at?.IsRegularFile == true);
                    switch (act)
                    {
                        case McpSftpRules.UploadAction.Create: createDirs.Add(rd); newDirs.Add(rd); break;
                        case McpSftpRules.UploadAction.Merge: break;
                        case McpSftpRules.UploadAction.Skip: skipped.Add($"{rd}/ ({why} — 안의 파일도 건너뜀)"); skipDirs.Add(rd); break;
                        default: throw new McpToolException($"{why}: {rd}");
                    }
                }
                foreach (var (f, size) in t.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rf = RemoteOf(f);
                    if (Under(skipDirs, rf)) { skippedInside++; continue; }
                    if (Under(newDirs, rf)) { jobs.Add((f, rf, size, false)); continue; }
                    DecideFile(f, rf, size);
                }
            }
            if (conflicts.Count > 0)
                throw new McpToolException($"원격에 같은 이름이 {conflicts.Count}개 있어 아무것도 올리지 않았습니다 (덮어쓰려면 on_conflict=overwrite, 건너뛰려면 skip):" +
                                           McpSftpRules.ListText(conflicts, 30));
            planned = jobs.Count;

            // 2) 실행
            foreach (var d in createDirs)
            {
                ct.ThrowIfCancellationRequested();
                if (TryLStat(c, d) is { } now)
                {
                    if (now.IsDirectory && !now.IsSymbolicLink) continue;
                    throw new McpToolException($"승인 뒤 폴더 자리에 다른 항목이 생겨 중단했습니다: {d}");
                }
                c.CreateDirectory(d);
                madeDirs++;
            }
            long sent = 0;
            var lostSpecial = new List<string>();   // 원본의 특수 권한(setuid·setgid·sticky)을 새 파일에 못 건 파일
            foreach (var (localFile, remote, size, overwrite) in jobs)
            {
                ct.ThrowIfCancellationRequested();
                // 쓰기 직전에 한 번 더 (위 확인과 쓰기 사이에 링크로 바뀐 경우를 좁힌다 — 그 사이 경쟁은 SFTP 로는 완전히 막을 수 없음)
                if (overwrite && OverwriteLinkRefusal(c, remote) is { } link) throw new McpToolException(link);
                // skip: 확인 뒤 생긴 같은 이름도 건너뛴다 (fail · overwrite 의 새 파일은 아래 CREAT|EXCL 이 실패로 막음)
                if (!overwrite && mode == "skip" && TryLStat(c, remote) != null) { skipped.Add($"{remote} (승인 뒤 생김)"); continue; }
                // 승인 뒤 읽기 직전에 다시 검사한다: 파일을 열고 그 핸들의 실제 경로·하드 링크 수로 판단한 뒤 같은 핸들로 읽는다
                // (승인 대기 중 링크로 바꿔치기·id_rsa 하드 링크 차단). 열기는 읽기 시작 직전에 한 번, 교체 업로드가 다시 올릴 때는 다시 연다
                FileStream? first;
                try { first = McpHelpers.OpenUploadFile(localFile, AppPaths.DataDir, AppPaths.RootDir); }
                catch (InvalidOperationException ex) { throw new McpToolException($"{ex.Message} — {localFile}"); }
                Stream OpenLocal()
                {
                    if (first != null) { var s0 = first; first = null; return new CancellableStream(s0, ct); }
                    return new CancellableStream(McpHelpers.OpenUploadFile(localFile, AppPaths.DataDir, AppPaths.RootDir), ct);
                }
                try
                {
                    if (overwrite)
                        // 있는 파일은 임시 이름에 올린 뒤 바꿔치기 (끊겨도 원래 파일은 그대로, 권한 유지) — 패널 업로드 · sftp_write 와 같은 경로.
                        // c.UploadFile(.., canOverride: true) 는 원본을 바로 잘라 쓰고 끊기면 반쪽 파일이 남는다.
                        // rawReplace: 마지막 교체는 REALPATH 없이 — 위 링크 확인 뒤 그 이름이 링크로 바뀌어도 링크가 가리키는 파일이 아니라 링크 자체만 바뀐다
                        SftpPanel.UploadOneAsync(c, OpenLocal, remote, NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, ct, rawReplace: true,
                            onSpecialBitsLost: bits => lostSpecial.Add($"{remote} ({SftpPanel.SpecialBitsText(bits)})")).GetAwaiter().GetResult();
                    else
                    {
                        // 새로 만드는 대상은 "없을 때만" 만든다 (CREAT|EXCL) — 확인 뒤 그 이름에 링크가 생겨도 따라가지 않음.
                        // UploadFile 은 REALPATH 를 거쳐 링크를 따라가므로 쓰지 않는다
                        using var src = OpenLocal();
                        CreateNewRemoteFile(c, remote, src, ct);
                    }
                }
                catch (InvalidOperationException ex) { throw new McpToolException($"{ex.Message} — {localFile}"); }   // 교체 업로드가 다시 열 때의 로컬 검사 거부
                finally { first?.Dispose(); }
                done++;
                sent += size;
                if (overwrite) overwritten++;
            }
            var skipCount = skipped.Count + skippedInside;
            AuditLog.Write("sftp_upload", new[] { auditTarget }, auditLocal,
                $"완료 {done}개 {SftpPanel.HumanSize(sent)} (on_conflict={mode}{(overwritten > 0 ? $", 덮어씀 {overwritten}개" : "")}{(skipCount > 0 ? $", 건너뜀 {skipCount}개" : "")}{(localSkipped > 0 ? $", 로컬 링크·열 수 없는 항목 {localSkipped}개 건너뜀" : "")})");
            return $"올렸습니다: {done}개 ({SftpPanel.HumanSize(sent)})" +
                   (multi ? ":" + McpSftpRules.ListText(roots, McpSftpRules.MaxMultiPaths) : $" → {roots[0][(tops[0].Local.Length + 3)..]}") +
                   (overwritten > 0 ? $"\n덮어쓴 파일 {overwritten}개" : "") +
                   (skipped.Count > 0 ? $"\n건너뛴 항목 {skipped.Count}개:" + McpSftpRules.ListText(skipped, 50) : "") +
                   (skippedInside > 0 ? $"\n건너뛴 폴더 안의 파일 {skippedInside}개" : "") +
                   (localSkipped > 0 ? "\n" + McpSftpRules.LocalSkipText(localSkipped) : "") +
                   (lostSpecial.Count > 0
                       ? $"\nWARNING: the original file's special permission bit(s) could not be set on the new file for {lostSpecial.Count} file(s) (the server refused); rwx permissions, owner and group are unchanged. Restore them manually if needed (chmod):" +
                         McpSftpRules.ListText(lostSpecial, McpSftpRules.MaxMultiPaths)
                       : "");
        }
    }


    /// <summary>
    /// 쓰기 한도가 있는 스트림 (sftp_download): limit 바이트를 넘겨 쓰려 하면 McpToolException.
    /// 목록에 보인 크기와 달리 받는 동안 자라는 파일·끝없는 파일이 이 PC 디스크를 채우지 않게
    /// </summary>
    private sealed class LimitedWriteStream(Stream inner, long limit, Func<string> message) : Stream
    {
        private long _written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_written + count > limit) throw new McpToolException(message());
            inner.Write(buffer, offset, count);
            _written += count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
