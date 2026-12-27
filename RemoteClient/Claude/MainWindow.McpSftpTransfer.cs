using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

// MCP 도구: SFTP 받기 (sftp_download) — 등록은 MainWindow.McpSftp.cs 의 SftpTools, 올리기는 MainWindow.McpSftpUpload.cs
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
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Nubis", SftpPanel.SafeLocalName(h.DisplayName));
        var target = conn.Label;
        var multi = paths.Count > 1;
        var shownPaths = paths.Select(McpHelpers.OneLine).ToList();   // 경로에 든 줄바꿈이 승인 창·로그에 다른 줄을 만들지 못하게
        var what = (multi ? $"받기 ({paths.Count}개):{McpSftpRules.ListText(shownPaths, McpSftpRules.MaxMultiPaths)}" : $"받기: {shownPaths[0]}") + $"\n저장 위치: {root}";
        var auditPath = multi ? $"{paths.Count}개: {string.Join(", ", shownPaths)}" : shownPaths[0];
        var ok = await OnUiAsync(() => AskApprovalAsync("sftp_download", L.T("Claude 가 파일 다운로드를 요청합니다"),
            L.T("서버의 파일을 이 PC 로 받습니다. 기존 파일은 덮어쓰지 않습니다(이름 뒤에 번호).") +
            (multi ? L.F("\n받을 항목: {0}개", paths.Count) : "") + conn.Note, new[] { target }, what));
        AuditLog.Write("sftp_download", new[] { target }, what, ok ? "승인" : "거부");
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
            AuditLog.Write("sftp_download", new[] { target }, auditPath, $"실패 (파일 {count}개 받음): {ex.Message}");
            throw;
        }
        catch (OperationCanceledException)
        {
            // 접속 전 취소(Task.Run 의 토큰, WithSftp 첫 ThrowIfCancellationRequested)는 McpToolException 으로 바뀌지 않는다 — 취소 기록을 남긴다
            AuditLog.Write("sftp_download", new[] { target }, auditPath, $"요청 취소로 중단 (파일 {count}개 받음)");
            throw new McpToolException($"요청이 취소되어 중단했습니다 (파일 {count}개 받음).");
        }
        catch (Exception ex)
        {
            // 접속·인증 실패 등도 '승인' 기록만 남지 않게 결과를 적는다
            AuditLog.Write("sftp_download", new[] { target }, auditPath, $"실패 (파일 {count}개 받음): {ex.Message}");
            throw;
        }

        string DownloadCore(Renci.SshNet.SftpClient c, CancellationToken ct)
        {
            Directory.CreateDirectory(root);
            var full = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            var skipped = new List<string>();
            var renamed = new List<string>();
            var lastTop = "";   // 마지막으로 다 받은 항목의 로컬 경로
            var listed = 0;   // 훑은 원격 항목 수 (폴더 포함) — 끝없이 이어지는 목록 · 끝없이 깊은 폴더에서 멈추게
            void Get(string remote, bool isDir, string local, long size)
            {
                if (!Path.GetFullPath(local).StartsWith(full, StringComparison.OrdinalIgnoreCase)) throw new McpToolException("허용되지 않는 파일 이름이 있어 중단했습니다.");
                if (isDir)
                {
                    Directory.CreateDirectory(local);
                    var entries = SftpListing.Read(c, remote, McpSftpRules.MaxListItems - listed, ct, out var more);
                    if (more) throw new McpToolException($"폴더의 항목이 {McpSftpRules.MaxListItems}개를 넘어 중단했습니다. 필요한 파일만 골라 받으세요.");
                    listed += entries.Count;
                    foreach (var f in entries)
                    {
                        // Windows 는 대소문자를 구분하지 않고 SafeLocalName 이 다른 이름을 같게 만들 수 있다 (A 와 a, a:b 와 a_b) —
                        // 먼저 받은 파일을 덮어쓰지 않게 이미 있으면 번호를 붙인다 (받는 최상위 폴더는 새로 만든 빈 폴더라 있는 것은 이번에 받은 것)
                        var wanted = Path.Combine(local, SftpPanel.SafeLocalName(f.Name));
                        var childLocal = SftpPanel.UniquePath(wanted, f.IsDirectory);
                        if (childLocal != wanted) renamed.Add($"{McpSftpOutput.Name(f.FullName)} → {Path.GetFileName(childLocal)}");
                        // 장치·FIFO·소켓은 받지 않는다 (/dev/zero 류는 끝없이 이어지고, FIFO 는 멈춘다)
                        if (!f.IsSymbolicLink && !f.IsDirectory && !f.IsRegularFile) { skipped.Add($"{McpSftpOutput.Name(f.FullName)} (일반 파일이 아님)"); continue; }
                        if (!f.IsSymbolicLink) { Get(f.FullName, f.IsDirectory, childLocal, f.Length); continue; }
                        // 심볼릭 링크: 대상을 stat 해서 일반 파일이면 내용을 받고, 폴더 링크는 따라가지 않는다
                        // (순환·받는 폴더 밖(/ 등)으로 이어져 끝없이 받는 일을 막음). 깨진 링크도 건너뛰고 결과에 적는다
                        ct.ThrowIfCancellationRequested();
                        Renci.SshNet.Sftp.SftpFileAttributes? linkTarget;
                        try { linkTarget = c.GetAttributes(f.FullName); }
                        catch (Renci.SshNet.Common.SftpPathNotFoundException) { linkTarget = null; }
                        catch (Renci.SshNet.Common.SftpPermissionDeniedException) { linkTarget = null; }
                        if (linkTarget == null) skipped.Add($"{McpSftpOutput.Name(f.FullName)} (깨진 링크 또는 대상 권한 없음)");
                        else if (linkTarget.IsDirectory) skipped.Add($"{McpSftpOutput.Name(f.FullName)} (폴더 링크 — 따라가지 않음)");
                        else if (!linkTarget.IsRegularFile) skipped.Add($"{McpSftpOutput.Name(f.FullName)} (일반 파일이 아닌 링크 대상)");
                        else Get(f.FullName, false, childLocal, linkTarget.Size);
                    }
                    return;
                }
                if (count >= 5000) throw new McpToolException("파일이 5000개를 넘어 중단했습니다.");
                // 전체 크기 상한과 디스크 여유 공간 (서버의 큰 폴더·로그를 통째로 받아 이 PC 디스크를 채우지 않게)
                if (bytes + size > MaxDownloadBytes)
                    throw new McpToolException($"받을 전체 크기가 {SftpPanel.HumanSize(MaxDownloadBytes)} 를 넘어 중단했습니다. 필요한 파일만 골라 받으세요.");
                if (FreeSpace(root) is { } free && free < size + DownloadDiskReserve)
                    throw new McpToolException($"이 PC 디스크 여유 공간이 부족해 중단했습니다 (여유 {SftpPanel.HumanSize(free)}, 받을 파일 {SftpPanel.HumanSize(size)}).");
                ct.ThrowIfCancellationRequested();
                // 목록의 크기는 받는 동안 늘 수 있다 (자라는 로그) — 쓰는 동안에도 남은 한도·여유 공간을 넘으면 멈춘다
                var allowed = MaxDownloadBytes - bytes;
                if (FreeSpace(root) is { } freeNow) allowed = Math.Min(allowed, freeNow - DownloadDiskReserve);
                bytes += McpSftpRules.ReceiveFile(local, fs =>
                    c.DownloadFile(remote, new LimitedWriteStream(new CancellableStream(fs, ct), allowed, () =>
                        $"받는 중 크기 한도(전체 {SftpPanel.HumanSize(MaxDownloadBytes)}) 또는 디스크 여유 공간(1GB 남김)을 넘어 중단했습니다: {McpHelpers.OneLine(remote)}")));
                count++;   // 다 받은 파일만 센다 (실패 메시지의 진행 상황)
            }

            // 항목마다: 없음·권한 없음·특수 파일은 그 항목만 빼고 나머지는 받는다 (결과에 따로 적음). 한도·취소·연결 오류는 전체를 멈춘다
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                Renci.SshNet.Sftp.SftpFileAttributes attr;
                var from = SharedSftpClient.FromHome(c, path);   // sftp_list 와 같은 기준
                try { attr = c.GetAttributes(from); }
                catch (Renci.SshNet.Common.SftpPathNotFoundException) { failed.Add($"{McpSftpOutput.Name(path)} (원격 경로가 없음)"); continue; }
                catch (Renci.SshNet.Common.SftpPermissionDeniedException) { failed.Add($"{McpSftpOutput.Name(path)} (권한 없음)"); continue; }
                if (!attr.IsDirectory && !attr.IsRegularFile) { failed.Add($"{McpSftpOutput.Name(path)} (일반 파일이 아님 — 장치·FIFO·소켓 등)"); continue; }
                var top = SftpPanel.UniquePath(Path.Combine(root, SftpPanel.SafeLocalName(McpHelpers.RemoteFileName(path))), attr.IsDirectory);
                var before = count;
                try { Get(from, attr.IsDirectory, top, attr.Size); }
                // 여러 항목이면 폴더 안의 권한 없는 파일 등으로 그 항목만 멈추고 다음 항목으로 (한도 · 취소 · 연결 오류는 전체를 멈춤)
                catch (Exception ex) when (multi && ex is Renci.SshNet.Common.SftpPermissionDeniedException or Renci.SshNet.Common.SftpPathNotFoundException)
                {
                    failed.Add($"{McpSftpOutput.Name(path)} ({(ex is Renci.SshNet.Common.SftpPermissionDeniedException ? "안의 항목에 권한 없음" : "받는 중 없어진 항목")} — 그 전까지 파일 {count - before}개 받음, 일부는 {top} 에 남음)");
                    continue;
                }
                finished.Add($"{McpSftpOutput.Name(path)} → {top}");
                lastTop = top;
            }
            if (finished.Count == 0)
                throw new McpToolException(multi ? "받은 항목이 없습니다:" + McpSftpRules.ListText(failed, 50) : $"받지 못했습니다: {failed[0]}");

            var note = (skipped.Count == 0 ? "" : $", 심볼릭 링크 등 {skipped.Count}개 건너뜀") + (failed.Count == 0 ? "" : $", 받지 못한 항목 {failed.Count}개");
            AuditLog.Write("sftp_download", new[] { target }, auditPath, $"완료 {count}개 {SftpPanel.HumanSize(bytes)}{note}" +
                (failed.Count == 0 ? "" : " — 받지 못함: " + string.Join(", ", failed)));
            var head = multi
                ? $"받았습니다: 항목 {finished.Count}/{paths.Count}개, 파일 {count}개 ({SftpPanel.HumanSize(bytes)}):{McpSftpRules.ListText(finished, McpSftpRules.MaxMultiPaths)}"
                : $"받았습니다: {count}개 ({SftpPanel.HumanSize(bytes)}) → {lastTop}";
            return head +
                   (failed.Count == 0 ? "" : $"\n받지 못한 항목 {failed.Count}개:{McpSftpRules.ListText(failed, McpSftpRules.MaxMultiPaths)}") +
                   // 폴더 안의 이름은 서버가 정한 값 — 원격 출력 표식 안에 넣는다
                   McpSftpOutput.Section($"건너뛴 심볼릭 링크 등 {skipped.Count}개", skipped, 50) +
                   McpSftpOutput.Section($"이 PC 에서 이름이 겹쳐(대소문자·쓸 수 없는 글자) 번호를 붙인 {renamed.Count}개", renamed, 50);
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
