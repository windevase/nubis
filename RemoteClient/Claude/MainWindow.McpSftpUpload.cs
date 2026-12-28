using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

// MCP 도구: SFTP 올리기 (sftp_upload) — 등록은 MainWindow.McpSftp.cs 의 SftpTools
public partial class MainWindow
{
    /// <summary>
    /// sftp_upload 에서 올릴 로컬 항목 하나 (최상위) — 폴더면 하위 폴더(로컬 절대 경로, 부모가 먼저)와 파일 목록·크기.
    /// Skipped: 훑으면서 건너뛴 항목 수 (정션·심볼릭 링크 폴더 — 따라가지 않음, 열 수 없는 항목 · 보통 경로로 열 수 없는 이름)
    /// </summary>
    private sealed record UploadTop(string Local, bool IsDir, List<(string Path, long Size)> Files, List<string> Dirs, int Skipped);

    /// <summary>sftp_upload 승인 전 로컬 검사 (백그라운드 스레드): 절대 경로 · 막힌 경로 · 있는지 · 겹침, 파일마다 막힌 경로와 크기. 5000개를 넘으면 세다가 멈춘다</summary>
    /// <param name="approvedNetworks">사용자가 접속을 승인한 네트워크 경로 — 그 밖의 네트워크로 이어지는 항목은 열지 않고 거부한다</param>
    private static List<UploadTop> ScanUploadLocals(IReadOnlyList<string> locals, IReadOnlyCollection<string> approvedNetworks, CancellationToken ct)
    {
        var tops = new List<UploadTop>();
        var counted = 0;
        foreach (var raw in locals)
        {
            ct.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(raw)) throw new McpToolException($"local_path 는 절대 경로여야 합니다: {raw}");
            // 정리한 경로로 다룬다 — "C:\a\.." 의 이름이 ".." 가 되어 원격 지정 폴더 밖(상위)에 쓰이지 않게.
            // 원격 최상위 이름도 이 값에서 구하므로 승인 창에도 정리된 경로가 보인다
            var local = Path.TrimEndingDirectorySeparator(RawPath.Long(raw));
            if (McpSftpRules.UploadTopName(local) is null)
                throw new McpToolException($"이 경로는 올릴 수 없습니다 (드라이브 루트이거나 이름이 없음): {raw}");
            if (McpSftpRules.UnapprovedNetworkReason(local, approvedNetworks) is { } network) throw new McpToolException(network);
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
        if (McpSftpRules.LocalPathListProblem(tops.Select(t => RawPath.Long(t.Local)).ToList()) is { } overlap) throw new McpToolException(overlap);
        foreach (var t in tops)
            for (var i = 0; i < t.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();   // 파일마다 몇 ms 걸려 수천 개면 십여 초다
                if ((McpSftpRules.UnapprovedNetworkReason(t.Files[i].Path, approvedNetworks) ?? McpHelpers.BlockedUploadReason(t.Files[i].Path, AppPaths.DataDir, AppPaths.RootDir)) is { } blocked) throw new McpToolException(blocked);
                t.Files[i] = (t.Files[i].Path, new FileInfo(t.Files[i].Path).Length);
            }
        return tops;
    }

    private async Task<string> SftpUploadAsync(JsonElement a)
    {
        var conn = await SftpTargetAsync(a);
        var many = StringListArg(a, "local_paths")?.Select(x => RawPath.Trim(x).Trim('"')).ToList();
        if (McpSftpRules.CollectPaths("local_path", RawPath.Trim(Arg(a, "local_path")).Trim('"'), "local_paths", many, ignoreCase: true, out var locals) is { } badArgs)
            throw new McpToolException(badArgs);
        if (McpSftpRules.ValidateRemotePath(Arg(a, "remote_dir"), out var remoteDir) is { } badRemote)
            throw new McpToolException($"remote_dir: {badRemote}");
        if (McpSftpRules.ResolveConflictMode(Arg(a, "on_conflict"), BoolArg(a, "overwrite"), out var mode) is { } badMode) throw new McpToolException(badMode);
        // 링크(끊긴 링크 포함)를 알아볼 수 없으면 승인 창을 띄우기 전에 거부한다 (UploadDecision 이 링크를 구분해야 함)
        if (!SftpRaw.LStatSupported) throw new McpToolException("이 SSH.NET 버전에서는 심볼릭 링크를 확인할 수 없어 sftp_upload 를 쓸 수 없습니다.");
        // 있는 파일을 덮어쓰는 교체는 링크를 건드리지 않는 posix-rename 이 있어야 한다 (없으면 RenameFile 로 대신하지 않고 거부)
        if (mode == "overwrite" && !SftpRaw.PosixRenameSupported)
            throw new McpToolException("이 SSH.NET 버전에서는 링크를 건드리지 않고 파일을 교체할 수 없어(posix-rename 없음) on_conflict=overwrite 를 쓸 수 없습니다.");

        // 네트워크 경로(UNC, 그리로 가는 로컬 링크 아래)는 존재 확인만으로도 그 서버에 Windows 자격 증명(NTLM)을 보낼 수 있다.
        // 외부 공유는 BlockedUploadReason 이 허용하지만, 파일 시스템에 닿기 전에 먼저 사용자 승인을 받는다
        var networks = await Task.Run(() => locals.Select(l => (Local: l, Target: McpSftpRules.UploadNetworkTarget(l) ?? "")).Where(n => n.Target.Length > 0).ToList(), McpRequest.Token);
        McpAudit? uncApproved = null;   // 네트워크 접근을 승인받았으면 그 확인의 끝도 남긴다
        if (networks.Count > 0)
        {
            foreach (var (u, to) in networks)
            {
                if (!McpImport.IsUncLike(u))
                {
                    if (NetworkLinkGuard.IsDevice(to)) throw new McpToolException($"어디로 이어지는지 알 수 없는 링크 아래의 경로는 업로드할 수 없습니다: {McpHelpers.OneLine(u)}");
                    if (McpHelpers.IsLocalOrAdminUnc(to)) throw new McpToolException("이 PC 를 가리키는 네트워크 경로나 관리 공유($)로 이어지는 링크는 업로드할 수 없습니다.");
                    continue;
                }
                if (u.Length >= 4 && (u[3] is '\\' or '/') &&
                    ((u[0] is '\\' or '/') && (u[1] is '\\' or '/') && u[2] is '?' or '.' || (u[0] is '\\' or '/') && u[1] == '?' && u[2] == '?'))
                    throw new McpToolException("장치 경로는 업로드할 수 없습니다. 드라이브 경로(C:\\...)나 일반 네트워크 공유 경로를 쓰세요.");
                if (McpHelpers.IsLocalOrAdminUnc(u))
                    throw new McpToolException("이 PC 를 가리키는 네트워크 경로나 관리 공유($)는 업로드할 수 없습니다. 드라이브 경로(C:\\...)를 쓰세요.");
            }
            var shown = networks.Select(n => McpHelpers.OneLine(McpImport.IsUncLike(n.Local) ? n.Local : $"{n.Local} → {n.Target}")).ToList();
            var uncAudit = $"UNC 사전 확인: {string.Join(", ", shown)}";
            var uncOk = await OnUiAsync(() => AskApprovalAsync("sftp_upload", L.T("Claude 가 네트워크 경로(UNC) 접근을 요청합니다"),
                L.T("파일 정보를 확인하기 위해 아래 네트워크 경로에 접속합니다. 이 PC 의 Windows 자격 증명(NTLM)이 해당 서버로 전송됩니다. 믿을 수 있는 서버인지 확인하세요."),
                new[] { conn.Label }, string.Join("\n", shown), auditCommand: uncAudit));
            AuditLog.Write("sftp_upload", new[] { conn.Label }, uncAudit, uncOk ? "승인" : "거부");
            if (!uncOk) throw new McpToolException("사용자가 네트워크 경로(UNC) 접근을 거부했습니다.");
            uncApproved = new McpAudit("sftp_upload", new[] { conn.Label }, uncAudit, autoApproved: false);
        }

        // 로컬 폴더 훑기·파일마다 검사는 디스크를 오래 읽을 수 있어 UI 스레드에서 돌지 않게 (앞의 await 가 UI 스레드에서 이어질 수 있음)
        var approvedNetworks = networks.Select(n => n.Target).ToList();
        Task<List<UploadTop>> Scan() => Task.Run(() => ScanUploadLocals(locals, approvedNetworks, McpRequest.Token), McpRequest.Token);
        var tops = uncApproved == null ? await Scan() : await uncApproved.RunAsync(Scan, _ => "확인함");
        var fileCount = tops.Sum(t => t.Files.Count);
        var total = tops.Sum(t => t.Files.Sum(f => f.Size));

        var target = conn.Label;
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
        AuditLog.Write("sftp_upload", new[] { target }, what, ok ? "승인" : "거부");
        if (!ok) throw new McpToolException("사용자가 거부했습니다.");
        var audit = new McpAudit("sftp_upload", new[] { target }, auditLocal, autoApproved: false);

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
        catch (Exception ex)
        {
            // 접속·인증 실패도, 접속 전 취소(Task.Run 의 토큰 — McpToolException 으로 바뀌지 않는다)도 '승인' 기록만 남지 않게 결과를 적는다
            audit.Failed(ex, Done());
            if (ex is not OperationCanceledException) throw;
            throw new McpToolException($"요청이 취소되어 중단했습니다 ({Done()}).");
        }

        string UploadCore(Renci.SshNet.SftpClient c, CancellationToken ct)
        {
            // 승인 대기 중 최상위 경로가 링크·정션으로 바뀌었을 수 있다 — 접속 뒤 쓰기 전에 다시 검사 (파일별 핸들 검사는 아래)
            foreach (var t in tops)
                if ((McpSftpRules.UnapprovedNetworkReason(t.Local, approvedNetworks) ?? McpHelpers.BlockedUploadReason(t.Local, AppPaths.DataDir, AppPaths.RootDir)) is { } again) throw new McpToolException(again);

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
                FileStream? first = McpSftpRules.OpenApprovedUpload(localFile, approvedNetworks);
                // 요청 취소 · 앱 닫기로 이 파일을 멈추는 토큰 — 원본에 바로 쓰는데 되돌릴 내용이 없으면(32MB 넘음) 멈추지 않고 이 파일까지는 끝까지 쓴다
                using var file = new CancellationTokenSource();
                var trace = new OverwriteTrace();
                using var stop = trace.StopOn(ct, file);
                Stream OpenLocal()
                {
                    if (first != null) { var s0 = first; first = null; return new CancellableStream(s0, file.Token); }
                    return new CancellableStream(McpSftpRules.OpenApprovedUpload(localFile, approvedNetworks), file.Token);
                }
                try
                {
                    if (overwrite)
                        // 있는 파일은 임시 이름에 올린 뒤 바꿔치기 (끊겨도 원래 파일은 그대로, 권한 유지) — 패널 업로드 · sftp_write 와 같은 경로.
                        // c.UploadFile(.., canOverride: true) 는 원본을 바로 잘라 쓰고 끊기면 반쪽 파일이 남는다.
                        // rawReplace: 마지막 교체는 REALPATH 없이 — 위 링크 확인 뒤 그 이름이 링크로 바뀌어도 링크가 가리키는 파일이 아니라 링크 자체만 바뀐다
                        SftpPanel.UploadOneAsync(c, OpenLocal, remote, NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, file.Token, rawReplace: true, trace: trace,
                            onSpecialBitsLost: bits => lostSpecial.Add($"{remote} ({SftpPanel.SpecialBitsText(bits)})")).GetAwaiter().GetResult();
                    else
                    {
                        // 새로 만드는 대상은 "없을 때만" 만든다 (CREAT|EXCL) — 확인 뒤 그 이름에 링크가 생겨도 따라가지 않음.
                        // UploadFile 은 REALPATH 를 거쳐 링크를 따라가므로 쓰지 않는다
                        using var src = OpenLocal();
                        CreateNewRemoteFile(c, remote, src, file.Token);
                    }
                }
                catch (InvalidOperationException ex) { throw new McpToolException($"{ex.Message} — {localFile}"); }
                finally { first?.Dispose(); }
                done++;
                sent += size;
                if (overwrite) overwritten++;
            }
            var skipCount = skipped.Count + skippedInside;
            audit.Write($"완료 {done}개 {SftpPanel.HumanSize(sent)} (on_conflict={mode}{(overwritten > 0 ? $", 덮어씀 {overwritten}개" : "")}{(skipCount > 0 ? $", 건너뜀 {skipCount}개" : "")}{(localSkipped > 0 ? $", 로컬 링크·열 수 없는 항목 {localSkipped}개 건너뜀" : "")})");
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
}
