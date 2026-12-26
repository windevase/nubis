using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Nubis;

// MCP 도구: sftp_write (원격 텍스트 파일 저장) — 등록 · 공통 흐름은 MainWindow.McpSftpWrite.cs, 비교 · 인코딩 판단은 SftpWriteDiff · SftpText
public partial class MainWindow
{
    private async Task<string> SftpWriteAsync(JsonElement a)
    {
        var path = WritePathArg(a);
        if (path == "/") throw new McpToolException("path: 파일 경로가 필요합니다.");
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("content", out var cv) || cv.ValueKind != JsonValueKind.String)
            throw new McpToolException("content 가 필요합니다 (문자열).");
        var content = cv.GetString() ?? "";
        var expectedText = Arg(a, "expected_mtime_utc");
        var expectedMtime = McpSftpRules.ParseMtime(expectedText);
        if (expectedText.Trim().Length > 0 && expectedMtime == null)
            throw new McpToolException($"expected_mtime_utc 를 해석할 수 없습니다: {expectedText} (sftp_read 결과의 mtime_utc 를 그대로 주세요)");
        var expectedSize = NumArg(a, "expected_size") is { } es ? (long?)Math.Max(-1, (long)es) : null;
        var createOnly = BoolArg(a, "create") == true;
        var newBytes = Encoding.UTF8.GetBytes(content);
        if (newBytes.Length > MaxSftpWriteBytes) throw new McpToolException($"content 가 {SftpPanel.HumanSize(MaxSftpWriteBytes)} 를 넘습니다 ({SftpPanel.HumanSize(newBytes.Length)}). sftp_upload 를 쓰세요.");
        // 새 파일은 서버를 보지 않아도 승인 창에 다 보일 수 있는지 안다 — 접속 전에 거부
        if (createOnly && SftpWriteDiff.Build(path, null, newBytes).TooLarge is { } tooLargeNew) throw new McpToolException(tooLargeNew);
        var sensitive = McpHelpers.IsSensitiveRemotePath(path);
        var t = await SftpTargetAsync(a);
        return await SftpWriteOpAsync("sftp_write", t, L.T("Claude 가 원격 파일 쓰기를 요청합니다"),
            createOnly ? L.T("승인하면 서버에 아래 내용으로 새 파일을 만듭니다.") : L.T("승인하면 서버의 파일을 아래 내용으로 바꿉니다 (임시 파일에 쓴 뒤 바꿔치기, 권한 유지)."),
            (c, _) =>
            {
                var attr = TryLStat(c, path);
                if (McpSftpRules.LinkOverwriteRefusal(path, attr != null, attr?.IsSymbolicLink) is { } link) throw new McpToolException(link);
                // 있는 파일을 덮어쓰려면 링크를 건드리지 않는 교체(posix-rename)가 필요하다 — 없으면 승인 전에 거부 (RenameFile 로 대신하지 않음)
                if (attr != null && !SftpRaw.PosixRenameSupported) throw new McpToolException(McpSftpRules.RawReplaceUnavailableMessage(path));
                if (attr is { IsDirectory: true }) throw new McpToolException($"폴더입니다: {path}");
                if (attr is { IsRegularFile: false }) throw new McpToolException($"일반 파일이 아닙니다 (장치·FIFO·소켓 등): {path}");
                // 탭의 sudo 권한으로 열었으면 승인 전이므로 지금 수정 시각 · 크기를 알려 주지 않는다 (승인 없이 다른 사용자 권한의 정보가 새지 않게)
                if (McpSftpRules.WriteConflict(attr != null, attr?.LastWriteTimeUtc, attr?.Size, expectedMtime, expectedSize, createOnly, showActual: !t.Elevated) is { } conflict)
                    throw new McpToolException(conflict);
                var note = LinkedParentNote(c, path);
                var parent = c.GetAttributes(SftpPanel.ParentPath(path));
                if (!parent.IsDirectory) throw new McpToolException($"상위 경로가 폴더가 아닙니다: {SftpPanel.ParentPath(path)}");
                // 이전 내용 (승인 창의 비교용 — Claude 에게는 돌려주지 않음). 다 읽어 비교할 수 없거나 UTF-8 이 아니면 쓰지 않는다
                // (비교하지 못한 채 승인받지 않게, 저장하면서 바꾸지 않은 글자까지 깨지지 않게)
                byte[]? old = null;
                var bytes = newBytes;
                if (attr != null)
                {
                    // 목록의 크기는 읽는 동안 자랄 수 있다 (자라는 로그) — 한도 + 1 바이트까지만 읽는다
                    if (attr.Size <= MaxSftpWriteBytes)
                    {
                        using var s = c.OpenRead(path);
                        old = McpSftpRules.ReadAtMost(s, MaxSftpWriteBytes);
                    }
                    if (SftpText.WriteRefusal(old, path, MaxSftpWriteBytes) is { } refusal) throw new McpToolException(refusal);
                    // 원래 파일에 UTF-8 BOM 이 있었으면 유지한다 (sftp_read 결과에는 BOM 이 보이지 않아 말없이 지워지지 않게)
                    if (old.AsSpan().StartsWith(Utf8Bom) && !bytes.AsSpan().StartsWith(Utf8Bom)) bytes = [.. Utf8Bom, .. bytes];
                }
                var diff = SftpWriteDiff.Build(path, old, bytes);
                if (diff.TooLarge is { } tooLarge) throw new McpToolException(tooLarge);
                var warn = sensitive ? L.T("\n⚠ 비밀 정보나 시스템 설정이 들어 있을 수 있는 경로입니다.") : "";
                // 원본 모드는 위의 LSTAT 결과를 그대로 쓴다 (setuid/setgid 파일은 덮어써도 권한이 유지되므로 승인 때 알린다)
                if (attr != null && SftpPanel.SetidOverwriteModeText(SftpRaw.ModeOf(attr)) is { } setidMode)
                    warn += L.F("\n대상 파일에 setuid/setgid 권한이 있습니다 (모드 {0}) — 덮어써도 이 권한이 유지됩니다.", setidMode);
                if (diff.FormatChanged) warn += L.T("\n⚠ 줄 끝(CRLF/LF)·파일 끝 줄바꿈·BOM 이 바뀝니다 — 아래에 표시했습니다.");
                if (diff.ChangedLines > 8) warn += L.F("\n바뀌는 줄 {0}개를 아래 칸에 모두 표시했습니다 — 스크롤해 끝까지 확인하세요.", diff.ChangedLines);
                return ((Exists: attr != null, Mtime: attr?.LastWriteTimeUtc, Size: attr?.Size, Bytes: bytes, diff.Audit), diff.Display, warn + note);
            },
            (c, ct, info) =>
            {
                // 승인을 기다리는 사이 바뀌었는지 다시 본다 (승인 창에 보인 기준과 같아야 씀)
                var now = TryLStat(c, path);
                if (McpSftpRules.LinkOverwriteRefusal(path, now != null, now?.IsSymbolicLink) is { } link) throw new McpToolException(link);
                if (now != null && !now.IsRegularFile) throw new McpToolException($"승인을 기다리는 사이 일반 파일이 아니게 됐습니다: {path}");
                if (McpSftpRules.WriteConflict(now != null, now?.LastWriteTimeUtc, now?.Size, info.Mtime, info.Size, !info.Exists) is { } changed)
                    throw new McpToolException("승인을 기다리는 사이 서버 파일이 바뀌어 쓰지 않았습니다. " + changed);
                using var timeout = new CancellationTokenSource(SftpPanel.EditUploadTimeout(info.Bytes.Length));
                var trace = new OverwriteTrace();
                using var stop = trace.StopOn(ct, timeout);   // 요청 취소 · 앱 닫기 — 멈추면 잘린 채 남는 쓰기는 끝까지
                uint lostSpecial = 0;
                if (!info.Exists)
                    CreateNewRemoteFile(c, path, info.Bytes, timeout.Token);
                else
                    // 있는 내 파일은 임시 이름에 쓴 뒤 바꿔치기 (끊겨도 원래 파일은 그대로, 권한·그룹 유지) — 패널 편집 저장과 같은 경로.
                    // rawReplace: 마지막 교체는 REALPATH 없이, 원본에 바로 덮어쓰기 직전에는 링크 재확인 (위 확인 뒤 링크로 바뀌어도 링크가 가리키는 파일을 덮어쓰지 않게)
                    SftpPanel.UploadOneAsync(c, () => new MemoryStream(info.Bytes, writable: false), path,
                        NoProgress<UploadFileProgressReport>.Instance, timeout.Token, rawReplace: true, onSpecialBitsLost: bits => lostSpecial = bits, trace: trace).GetAwaiter().GetResult();
                var after = c.GetAttributes(path);
                var modeWarning = lostSpecial != 0
                    ? $"\nWARNING: the original file's {SftpPanel.SpecialBitsText(lostSpecial)} permission bit(s) could not be set on the new file (the server refused); rwx permissions, owner and group are unchanged. Restore it manually if needed (chmod)."
                    : "";
                return ($"저장했습니다: {path} ({SftpPanel.HumanSize(after.Size)})\nmtime_utc={McpSftpRules.FormatMtime(after.LastWriteTimeUtc)} size={after.Size}" + modeWarning,
                        $"{(info.Exists ? "덮어씀" : "새 파일")} {after.Size} B");
            },
            auditWhat: info => info.Audit);
    }

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// 새 파일 만들기: "없을 때만" 연다 (SSH_FXF_CREAT|EXCL — 승인 뒤 그 이름으로 링크나 파일이 생겼으면 따라가거나 덮어쓰지 않고 실패).
    /// 쓰다가 실패 · 취소되면 방금 만든 파일을 SftpRaw.Remove 로 지운다 (DeleteFile 은 REALPATH 로 링크를 따라감).
    /// 만들기부터 지우기까지는 앱 종료 · 탭 닫기가 기다린다 (<see cref="ServerWriteGuard"/>) — 앞부분만 있는 파일이 남지 않게
    /// </summary>
    private static void CreateNewRemoteFile(SftpClient c, string path, byte[] bytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        CreateNewRemoteFile(c, path, ms, ct);
    }

    /// <summary>CreateNewRemoteFile 의 스트림 버전 (sftp_upload 의 새 파일 — UploadFile 은 REALPATH 를 거쳐 CREAT|EXCL 이 아님)</summary>
    private static void CreateNewRemoteFile(SftpClient c, string path, Stream source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var writing = ServerWriteGuard.App.Begin(c, path, newFile: true);
        var s = SftpRaw.OpenCreateNewSupported && path.StartsWith('/')
            ? SftpRaw.OpenCreateNewWrite(c, path)
            : c.Open(path, FileMode.CreateNew, FileAccess.Write);
        try
        {
            try
            {
                var buf = new byte[32 * 1024];
                int n;
                while ((n = source.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    s.Write(buf, 0, n);
                    ServerWriteGuard.App.Moved(c);
                }
            }
            finally { s.Dispose(); }
        }
        catch
        {
            try { SftpRaw.Remove(c, path); } catch { }
            throw;
        }
    }
}
