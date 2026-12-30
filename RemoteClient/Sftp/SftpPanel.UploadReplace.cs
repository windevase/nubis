using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Nubis;

// 파일 하나 올리기 (임시 파일에 쓴 뒤 바꿔치기) — 패널 업로드 · 편집 저장 · MCP sftp_write 가 같이 쓴다
public partial class SftpPanel
{
    /// <summary>
    /// 파일 하나 올리기. 취소·실패 때 서버에 반쯤 쓴 파일이 남지 않게:
    /// - 새 파일: 그대로 올리고, 중간에 멈추면 지운다
    /// - 이미 있는 내 파일: 임시 이름으로 올린 뒤 원래 파일의 권한·그룹을 옮기고 이름을 바꿔 교체한다. 멈추면 원래 파일은 그대로
    /// 임시 파일 방식이 안 되는 경우는 원래 파일에 바로 덮어쓴다 (예전 방식):
    /// - 심볼릭 링크 (이름을 바꾸면 링크가 일반 파일로 바뀜 → 링크가 가리키는 파일에 써야 함)
    /// - 파일은 쓸 수 있지만 폴더에 새 파일을 못 만드는 곳 (예: /etc/app/config.yml), 서버가 EXCL 만들기를 지원하지 않음
    /// - 내 소유가 아닌 파일 (그룹 쓰기 권한으로 고치는 www-data 파일 등 — 바꿔치기하면 소유자가 바뀌고 하드링크·ACL 이 끊김)
    /// - 이름 바꾸기 실패 — 원본을 먼저 지우지 않는다
    /// </summary>
    /// <param name="open">올릴 내용 (부를 때마다 처음부터 읽는 새 스트림 — 교체 실패 때 다시 올린다)</param>
    /// <param name="knownMissing">방금 폴더 목록으로 없다고 확인함 — 다시 묻지 않는다</param>
    /// <param name="onSpecialBitsLost">
    /// 바꿔치기는 했지만 서버가 원래 파일의 setuid/setgid/sticky 비트를 새 파일에 걸어 주지 않았을 때 (잃은 비트 마스크 = <see cref="SpecialSetuid"/> 등의 조합) 부른다.
    /// rwx 는 원본과 같다. 백그라운드 스레드에서 불릴 수 있다
    /// </param>
    /// <param name="rawReplace">
    /// 교체를 REALPATH 없이 한다 (MCP sftp_upload): 원본 속성은 LSTAT 으로 보고(링크면 거부 — 승인 뒤 링크로 바뀐 것), 마지막 바꿔치기는 경로를 그대로 posix-rename
    /// 해서 그사이 그 이름이 링크로 바뀌어도 링크가 가리키는 파일이 아니라 링크 자체만 바뀐다. 원본에 바로 덮어쓰는 경로(교체 미지원 기억 · 임시 파일 생성 실패 ·
    /// 소유자 불일치 · 교체 실패 뒤 2차 전송)도 쓰기 직전에 LSTAT 으로 링크인지 다시 본다.
    /// SftpRaw(LSTAT · posix-rename)를 못 쓰면 RenameFile 로 대신하지 않고 <see cref="McpToolException"/> 으로 거부한다 (MCP 전용 — 메시지는 번역하지 않는 MCP 결과 문구)
    /// </param>
    /// <param name="noFollowSymlink">
    /// 일반 업로드 · 일반 파일 편집 저장에서 링크 따라가기를 막는다: LSTAT 으로 속성을 보고(링크 · 폴더면 <see cref="IOException"/>),
    /// posix-rename 을 쓸 수 있으면 경로를 그대로 교체하며, 직접 덮어쓰기 직전에도 LSTAT 으로 다시 확인한다.
    /// </param>
    /// <param name="allowFallbackOverwrite">
    /// <paramref name="knownMissing"/> 등으로 <c>old == null</c> 일 때 동시 생성 실패(<see cref="StatusCode.Failure"/>)를
    /// 기존 파일 덮어쓰기 경로로 넘겨도 되는가. 미승인 파일 덮어쓰기를 막으려면 <c>false</c>.
    /// </param>
    internal static async Task UploadOneAsync(SftpClient c, Func<Stream> open, string remote, IProgress<Renci.SshNet.UploadFileProgressReport> progress, CancellationToken ct,
        bool knownMissing = false, bool rawReplace = false, Action<uint>? onSpecialBitsLost = null,
        bool noFollowSymlink = false, bool allowFallbackOverwrite = true)
    {
        if (rawReplace && !(SftpRaw.LStatSupported && SftpRaw.PosixRenameSupported && remote.StartsWith('/')))
            throw new McpToolException(McpSftpRules.RawReplaceUnavailableMessage(remote));
        var refuseLink = rawReplace || noFollowSymlink;
        var hasLStat = SftpRaw.LStatSupported && remote.StartsWith('/');
        var old = knownMissing ? null : await Task.Run(() => refuseLink && hasLStat ? TryLStatAttributes(c, remote) : TryGetAttributes(c, remote), ct);
        if (refuseLink && old is { IsSymbolicLink: true })
            throw rawReplace ? new McpToolException(McpSftpRules.LinkChangedMessage(remote)) : new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        ThrowIfNonUploadableTarget(old, remote, rawReplace);
        if (!refuseLink && old == null && hasLStat)
        {
            var lstat = await Task.Run(() => TryLStatAttributes(c, remote), ct);
            if (lstat is { IsSymbolicLink: true })
                throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        }
        if (old == null)
        {
            // 로컬 스트림을 먼저 열어 열기 실패 시 존재하던 원격 파일을 지우지 않게 하고,
            // UploadCreateNewAsync / OpenCreateNewWrite(SSH_FXF_CREAT|EXCL, REALPATH 없음)로 심볼릭 링크/동시 생성 TOCTOU 를 막는다
            var remoteCreated = false;
            var alreadyExists = false;
            SftpException? existsEx = null;
            using (var local = open())
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (SftpRaw.UploadCreateNewSupported && remote.StartsWith('/'))
                    {
                        try
                        {
                            await SftpRaw.UploadCreateNewAsync(
                                c, local, remote,
                                uploaded => ReportUploadProgress(progress, uploaded),
                                ct,
                                onCreated: () => remoteCreated = true);
                            return;
                        }
                        catch (SftpException ex) when (!remoteCreated && !rawReplace && allowFallbackOverwrite && ex is not SftpPermissionDeniedException and not SftpPathNotFoundException && ex.StatusCode == Renci.SshNet.Sftp.StatusCode.Failure)
                        {
                            // knownMissing 이후 동시 생성된 경우 — 지우지 않고 아래에서 재확인 후 원자적 교체 경로로 넘긴다
                            alreadyExists = true;
                            existsEx = ex;
                        }
                    }
                    else if (SftpRaw.OpenCreateNewSupported && remote.StartsWith('/'))
                    {
                        Stream? remoteStream = null;
                        try
                        {
                            remoteStream = await Task.Run(() => SftpRaw.OpenCreateNewWrite(c, remote), ct);
                            remoteCreated = true;
                        }
                        catch (SftpException ex) when (!rawReplace && allowFallbackOverwrite && ex is not SftpPermissionDeniedException and not SftpPathNotFoundException && ex.StatusCode == Renci.SshNet.Sftp.StatusCode.Failure)
                        {
                            // knownMissing 이후 동시 생성된 경우 — 지우지 않고 아래에서 재확인 후 원자적 교체 경로로 넘긴다
                            alreadyExists = true;
                            existsEx = ex;
                        }
                        if (remoteStream != null)
                        {
                            await using (remoteStream)
                            {
                                var buf = new byte[32 * 1024];
                                ulong uploaded = 0;
                                int n;
                                while ((n = await local.ReadAsync(buf, ct)) > 0)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    await remoteStream.WriteAsync(buf.AsMemory(0, n), ct);
                                    uploaded += (ulong)n;
                                    ReportUploadProgress(progress, uploaded);
                                }
                                await remoteStream.FlushAsync(ct);
                            }
                            return;
                        }
                    }
                    else if (rawReplace || !allowFallbackOverwrite)
                    {
                        await Task.Run(() => { using var _ = c.Open(remote, FileMode.CreateNew, FileAccess.Write); }, ct);
                        remoteCreated = true;
                        await UploadStreamAsync(c, local, remote, progress, ct);
                        return;
                    }
                    else
                    {
                        remoteCreated = true;
                        await UploadStreamAsync(c, local, remote, progress, ct);
                        return;
                    }
                }
                catch
                {
                    if (remoteCreated) await Task.Run(() => { RemoveQuietly(c, remote); });
                    throw;
                }
            }
            if (alreadyExists)
            {
                // 동시 생성된 파일을 바로 덮어쓰지 않고 LSTAT/STAT 으로 다시 확인 — 심볼릭 링크로 바뀌었으면 거부하고,
                // 일반 파일이면 아래의 원자적 임시 파일 교체 경로로 내려간다
                old = await Task.Run(() => SftpRaw.LStatSupported && remote.StartsWith('/') ? TryLStatAttributes(c, remote) : TryGetAttributes(c, remote), ct);
                if (old is { IsSymbolicLink: true })
                    throw new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(remote)));
                ThrowIfNonUploadableTarget(old, remote, rawReplace);
                if (old == null)
                    throw (Exception?)existsEx ?? new IOException(FormatRemoteDisplay(remote));
            }
            else
            {
                return;
            }
        }
        // GetAttributes 는 경로를 REALPATH 로 풀어 링크 대상의 속성을 돌려주므로, 여기서 링크로 보이는 것은 대상이 없는(끊긴) 링크뿐이다.
        // 살아 있는 링크는 아래 바꿔치기에서 RenameFile 도 경로를 풀어 대상 파일을 교체하므로 링크는 그대로 남는다
        if (old.IsSymbolicLink)
            throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        // 이 연결의 서버가 바꿔치기(posix-rename)를 못 한다고 이미 확인됐으면 임시 파일에 올렸다가 다시 올리는 2배 전송을 하지 않고 바로 덮어쓴다
        if (IsSwapReplaceUnsupported(c))
        {
            await RefuseIfLinkNowAsync(c, remote, rawReplace, ct, refuseLink);
            await UploadToAsync(c, open, remote, progress, ct);
            return;
        }

        // 살아 있는 심볼릭 링크는 실제 대상 경로(realTarget)로 임시 파일을 만들어 교체해 링크 자체를 유지한다
        var targetPath = remote;
        if (!refuseLink && hasLStat)
        {
            var lstat = await Task.Run(() => TryLStatAttributes(c, remote), ct);
            if (lstat is { IsSymbolicLink: true })
            {
                ISftpFile resolved;
                try { resolved = await Task.Run(() => c.Get(remote), ct); }
                catch (SftpPathNotFoundException ex)
                {
                    throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(remote)), ex);
                }
                if (resolved.IsSymbolicLink)
                    throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(remote)));
                ThrowIfNonUploadableTarget(resolved.Attributes, remote, rawReplace);
                old = resolved.Attributes;
                if (!string.IsNullOrEmpty(resolved.FullName))
                    targetPath = resolved.FullName;
            }
        }

        // 임시 이름은 예측할 수 없게, 이미 있으면 실패하게(심어 둔 링크를 따라가지 않음), 내용을 쓰기 전에 0600 으로
        var temp = UploadTempName(targetPath);
        var created = false;
        var handleModeReady = false;
        var handleModeResult = ModeResult.Mismatch;
        uint lostSpecial = 0;
        try
        {
            if (SftpRaw.SwapHandleSupported && temp.StartsWith('/'))
            {
                try
                {
                    var outcome = await SftpRaw.UploadSwapTempAsync(
                        c, open, temp, old, CanSwapReplace,
                        uploaded => ReportUploadProgress(progress, uploaded),
                        ct,
                        onCreated: () => created = true);
                    if (!outcome.OwnerMatched)
                    {
                        // 내 파일이 아니면 빈 임시 파일만 지우고 원래 파일에 바로 덮어쓴다
                        created = false;
                        await Task.Run(() => { RemoveQuietly(c, temp); });
                    }
                    else
                    {
                        handleModeReady = true;
                        handleModeResult = outcome.ModeResult;
                        lostSpecial = outcome.LostSpecial;
                    }
                }
                catch (SftpException) when (!created)
                {
                    // 폴더에 임시 파일을 만들 수 없음(권한 없음) · 서버가 EXCL 만들기를 지원하지 않음
                    // → 아래에서 원래 파일에 바로 덮어쓴다. 만들기가 실패했으므로 그 이름의 파일은 지우지 않는다
                }
            }
            else
            {
                try
                {
                    await Task.Run(() => CreatePrivate(c, temp), ct);
                    created = true;
                }
                catch (SftpException)
                {
                    // 폴더에 임시 파일을 만들 수 없음(권한 없음) · 서버가 "없을 때만 만들기"(EXCL)를 지원하지 않음(SSH_FX_FAILURE·OP_UNSUPPORTED 등)
                    // → 아래에서 원래 파일에 바로 덮어쓴다. 만들기가 실패했으므로 그 이름의 파일은 지우지 않는다 (남의 것일 수 있음)
                }
                // 내 파일이 아니면(예: www-data 소유 664 파일을 그룹 쓰기로 편집) 바꿔치기하면 소유자가 나로 바뀌고
                // 하드링크·ACL 이 끊긴다 → 빈 임시 파일만 지우고 원래 파일에 바로 덮어쓴다 (예전 방식)
                if (created && !await Task.Run(() => TryMatchOwner(c, temp, old), ct))
                {
                    created = false;
                    await Task.Run(() => { RemoveQuietly(c, temp); });
                }
                if (created) await UploadToAsync(c, open, temp, progress, ct);
            }
        }
        catch (OperationCanceledException)
        {
            if (created) await Task.Run(() => { RemoveQuietly(c, temp); });
            throw;
        }
        catch
        {
            // 직접 만든 임시 파일만 지운다 (만들기에 실패했다면 그 이름의 파일은 남의 것)
            if (created) await Task.Run(() => { RemoveQuietly(c, temp); });
            throw;
        }
        if (!created)
        {
            // 임시 파일을 못 만들었거나 남의 파일 → 원래 파일에 바로 덮어쓰기 (실패해도 다시 시도하지 않음)
            await RefuseIfLinkNowAsync(c, targetPath, rawReplace, ct, refuseLink || targetPath != remote);
            await UploadToAsync(c, open, targetPath, progress, ct);
            return;
        }

        if (ct.IsCancellationRequested)
        {
            await Task.Run(() => RemoveQuietly(c, temp));
            ct.ThrowIfCancellationRequested();
        }

        var replaced = await Task.Run(() =>
        {
            // 원래 파일의 권한(rwx + setuid/setgid/sticky)을 임시 파일에 먼저 맞춘다 — 이름을 바꾸기 전이라 교체되는 순간부터 권한이 원본과 같다.
            // 내용을 쓴 뒤에 맞추는 것이 중요하다 (쓰기가 setuid/setgid 를 지운다). rwx 를 못 맞추면(0600 으로 남음) 바꿔치기하지 않는다 —
            // 서비스가 못 읽는 파일이 되지 않게 원본에 바로 덮어쓴다. 특수 비트만 서버가 거절하면 교체는 하고 알린다.
            // 소유자·그룹은 TryMatchOwner / UploadSwapTempAsync 가 이미 같은 것만 통과시켰다 (달라지면 바로 덮어쓰기로 갔다)
            if (handleModeReady)
            {
                if (handleModeResult == ModeResult.Mismatch) return false;
            }
            else
            {
                try
                {
                    if (ApplyOriginalMode(c, temp, old, out lostSpecial) == ModeResult.Mismatch) return false;
                }
                catch (Exception ex) when (IsFatalSwapException(ex))
                {
                    if (ex is not SshConnectionException) RemoveQuietly(c, temp);
                    throw;
                }
                catch (Exception) { return false; }
            }
            // 교체 직전 임시 파일이 여전히 링크/폴더/특수 파일이 아니고 소유자·그룹이 원본과 같은 일반 파일인지 LSTAT 으로 재확인한다
            if (SftpRaw.LStatSupported && temp.StartsWith('/'))
            {
                try
                {
                    var nowTemp = TryLStatAttributes(c, temp);
                    if (!CanSwapPreRename(old.UserId, old.GroupId, nowTemp)) return false;
                }
                catch (Exception ex) when (IsFatalSwapException(ex))
                {
                    if (ex is not SshConnectionException) RemoveQuietly(c, temp);
                    throw;
                }
                catch (Exception) { return false; }
            }
            try
            {
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                RemoveQuietly(c, temp);
                throw;
            }
            try
            {
                // posix-rename: 원자적 교체 (OpenSSH)
                if ((refuseLink || targetPath != remote) && SftpRaw.PosixRenameSupported && targetPath.StartsWith('/')) SftpRaw.PosixRename(c, temp, targetPath);
                else c.RenameFile(temp, targetPath, true);
                RecordSwapSuccess(c);
                return true;
            }
            catch (Exception ex) when (IsFatalSwapException(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                // 서버가 posix-rename 을 지원하지 않을 때, 또는 일반 실패(SSH_FX_FAILURE)로만 거절하는 서버에서 같은 연결의 교체가 연달아 실패할 때만
                // 이 연결에서는 다음부터 바로 덮어쓴다 — 권한·일시 오류 등은 이 파일만 직접 덮어쓰고 기억하지 않는다
                RecordSwapFailure(c, ex);
                return false;
            }
        }, CancellationToken.None);
        if (replaced)
        {
            if (lostSpecial != 0) onSpecialBitsLost?.Invoke(lostSpecial);
            return;
        }

        // posix-rename 미지원 등으로 교체 실패: 원본은 건드리지 않았으니 원본에 바로 덮어쓰고, 끝나면 임시 파일을 지운다.
        // 이 두 번째 전송이 실패·취소되면 원본이 일부만 덮어써졌을 수 있다 — 임시 파일은 올릴 내용의 완전한 사본이므로 지우지 않고 경로를 알린다.
        // refuseLink 면 덮어쓰기 직전에 링크·폴더·특수 파일인지 다시 보고, 아니면 폴더·특수 파일만 막는다
        try { await RefuseIfLinkNowAsync(c, targetPath, rawReplace, ct, refuseLink || targetPath != remote); }
        catch { await Task.Run(() => RemoveQuietly(c, temp)); throw; }
        await OverwriteAfterFailedSwapAsync(open, fs => UploadStreamAsync(c, fs, targetPath, progress, ct), () => Task.Run(() => RemoveQuietly(c, temp)), temp, ct);
    }

    /// <summary>
    /// 바꿔치기가 안 돼 원본에 바로 덮어쓰는 두 번째 전송. 원본을 건드리기 전에(이미 취소됨 · 올릴 내용을 다시 못 열어 거부됨) 실패하면
    /// 원본은 그대로이므로 임시 파일을 지우고 원래 예외를 그대로 던진다. 전송을 시작한 뒤의 실패·취소만 원본이 일부만 덮어써졌을 수 있어
    /// 임시 파일(올릴 내용의 완전한 사본)을 남기고 <see cref="SftpTempKeptException"/>(InnerException = 원래 예외)으로 알린다
    /// </summary>
    internal static async Task OverwriteAfterFailedSwapAsync(Func<Stream> open, Func<Stream, Task> upload, Func<Task> removeTemp, string temp, CancellationToken ct)
    {
        Stream fs;
        try
        {
            ct.ThrowIfCancellationRequested();
            fs = open();
        }
        catch
        {
            await removeTemp();
            throw;
        }
        try { await using (fs) await upload(fs); }
        catch (Exception ex) { throw new SftpTempKeptException(temp, ex); }
        await removeTemp();
    }

    /// <summary>
    /// 교체(posix-rename) 실패가 "이 서버는 이 방식을 못 한다"는 뜻인가 — SSH.NET 은 확장이 광고되지 않으면 NotSupportedException,
    /// 서버가 SSH_FX_OP_UNSUPPORTED 로 답하면 메시지에 unsupported 가 든 SshException 을 던진다. 권한 없음·경로 없음·연결 끊김 등은 아니다
    /// </summary>
    internal static bool IsFatalSwapException(Exception ex) =>
        ex is OperationCanceledException or SshConnectionException or SshOperationTimeoutException;

    internal static bool IsSwapUnsupportedError(Exception ex) => ex switch
    {
        NotSupportedException => true,
        SftpPermissionDeniedException or SftpPathNotFoundException or SshConnectionException or SshOperationTimeoutException => false,
        SftpException { StatusCode: Renci.SshNet.Sftp.StatusCode.OperationUnsupported } => true,
        SshException e => e.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static Renci.SshNet.Sftp.SftpFileAttributes? TryLStatAttributes(SftpClient c, string path)
    {
        try { return SftpRaw.LStat(c, path); }
        catch (SftpPathNotFoundException) { return null; }
    }

    /// <summary>
    /// 원본에 바로 덮어쓰기 직전의 링크 재확인 (rawReplace) — 위 LSTAT 확인 뒤 그 이름이 링크로 바뀌었으면 UploadFile 이 REALPATH 로 링크를 따라가
    /// 링크가 가리키는 다른 파일을 덮어쓰게 된다. 이 사이의 경쟁은 SFTP 로는 완전히 막을 수 없어 한 번 더 보는 것으로 좁힌다
    /// </summary>
    internal static bool IsNonUploadableTarget(SftpFileAttributes? attr) =>
        attr != null && (attr.IsDirectory || IsSpecialFile(attr.IsSocket, attr.IsNamedPipe, attr.IsCharacterDevice, attr.IsBlockDevice));

    private static void ThrowIfNonUploadableTarget(SftpFileAttributes? attr, string remote, bool rawReplace)
    {
        if (!IsNonUploadableTarget(attr)) return;
        if (rawReplace) throw new McpToolException(McpSftpRules.LinkChangedMessage(remote));
        throw new IOException(attr!.IsDirectory
            ? L.F("업로드 대상이 폴더여서 중단했습니다: {0}", FormatRemoteDisplay(remote))
            : L.F("장치·FIFO·소켓 같은 특수 파일은 열 수 없습니다: {0}", FormatRemoteDisplay(remote)));
    }

    internal static bool IsBrokenSymlinkOnFollow(bool refuseLink, SftpFileAttributes? statAttr) =>
        !refuseLink && statAttr is { IsSymbolicLink: true };

    private static async Task RefuseIfLinkNowAsync(SftpClient c, string remote, bool rawReplace, CancellationToken ct, bool refuseLink = true)
    {
        ct.ThrowIfCancellationRequested();
        var now = await Task.Run(() => refuseLink && SftpRaw.LStatSupported && remote.StartsWith('/') ? TryLStatAttributes(c, remote) : TryGetAttributes(c, remote), ct);
        if (refuseLink && now is { IsSymbolicLink: true })
            throw rawReplace ? new McpToolException(McpSftpRules.LinkChangedMessage(remote)) : new IOException(L.F("업로드 대상이 심볼릭 링크로 바뀌어 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        if (!refuseLink && now == null && SftpRaw.LStatSupported && remote.StartsWith('/'))
        {
            var lstat = await Task.Run(() => TryLStatAttributes(c, remote), ct);
            if (lstat is { IsSymbolicLink: true })
                throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        }
        if (IsBrokenSymlinkOnFollow(refuseLink, now))
            throw new IOException(L.F("업로드 대상이 끊긴 심볼릭 링크라 중단했습니다: {0}", FormatRemoteDisplay(remote)));
        ThrowIfNonUploadableTarget(now, remote, rawReplace);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> NoSwapReplace = new();

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<int>> SwapGenericFailures = new();

    /// <summary>같은 연결에서 교체가 일반 실패(SSH_FX_FAILURE)로 이만큼 연달아 거절되면 "교체 불가"로 기억한다</summary>
    internal const int SwapGenericFailureLimit = 2;

    /// <summary>
    /// 서버가 SSH_FX_FAILURE 로만 알리는 오류 — 권한·경로 없음·끊김·시간 초과·미지원 표시가 아닌 일반 실패 (SSH.NET 은 이를 SshException 그대로 던진다).
    /// 교체(posix-rename)를 일반 실패로만 거절하는 서버가 있어 연달아 나오면 미지원으로 본다
    /// </summary>
    internal static bool IsGenericSwapFailure(Exception ex) =>
        ((ex is SftpException { StatusCode: Renci.SshNet.Sftp.StatusCode.Failure } && ex.GetType() == typeof(SftpException)) ||
         ex.GetType() == typeof(SshException)) &&
        !IsSwapUnsupportedError(ex);

    /// <summary>
    /// 교체 실패를 기록한다: 미지원 오류면 바로, 일반 실패면 연달아 <see cref="SwapGenericFailureLimit"/> 번째에 이 연결을 "교체 불가"로 기억한다.
    /// 그 밖의 오류(권한 없음 등)는 연속 횟수만 끊는다. 기억했으면 true
    /// </summary>
    internal static bool RecordSwapFailure(object connection, Exception ex)
    {
        if (IsSwapUnsupportedError(ex)) { MarkSwapReplaceUnsupported(connection); return true; }
        if (!IsGenericSwapFailure(ex)) { RecordSwapSuccess(connection); return false; }
        var box = SwapGenericFailures.GetOrCreateValue(connection);
        if (Interlocked.Increment(ref box.Value) < SwapGenericFailureLimit) return false;
        MarkSwapReplaceUnsupported(connection);
        return true;
    }

    /// <summary>교체가 성공했거나 일반 실패가 아닌 오류로 끝남 — 일반 실패의 연속 횟수를 0 으로</summary>
    internal static void RecordSwapSuccess(object connection)
    {
        if (SwapGenericFailures.TryGetValue(connection, out var box)) Volatile.Write(ref box.Value, 0);
    }

    /// <summary>이 연결(SftpClient)에서 바꿔치기가 안 된다고 확인했는가 — 연결이 사라지면 기억도 사라진다</summary>
    internal static bool IsSwapReplaceUnsupported(object connection) => NoSwapReplace.TryGetValue(connection, out _);

    /// <summary>이 연결에서는 바꿔치기가 안 된다고 기억한다 (다음 덮어쓰기부터 임시 파일을 거치지 않음)</summary>
    internal static void MarkSwapReplaceUnsupported(object connection) => NoSwapReplace.AddOrUpdate(connection, connection);

    /// <summary>
    /// 실패 · 취소 뒤 정리용 삭제 (오류 무시). 경로를 그대로 지운다(SftpRaw.Remove) — DeleteFile 은 REALPATH 로 링크를 따라가,
    /// 그사이 그 이름이 링크로 바뀌었으면 링크가 가리키는 다른 파일을 지운다. SftpRaw 를 못 쓰는 버전에서만 예전처럼 DeleteFile
    /// </summary>
    private static void RemoveQuietly(SftpClient c, string path)
    {
        try
        {
            if (SftpRaw.Supported && path.StartsWith('/')) SftpRaw.Remove(c, path);
            else c.DeleteFile(path);
        }
        catch { }
    }

    private static async Task UploadToAsync(SftpClient c, Func<Stream> open, string path, IProgress<Renci.SshNet.UploadFileProgressReport> progress, CancellationToken ct)
    {
        await using var fs = open();
        await UploadStreamAsync(c, fs, path, progress, ct);
    }

    private static Task UploadStreamAsync(SftpClient c, Stream fs, string path, IProgress<Renci.SshNet.UploadFileProgressReport> progress, CancellationToken ct) =>
        c.UploadFileAsync(fs, path, true, progress, ct);

    /// <summary>
    /// 바꿔치기 업로드를 해도 되는가 — 방금 만든 임시 파일(소유자 = 접속한 사용자)의 소유자·그룹이 원래 파일과 같을 때만.
    /// 다르면(남의 파일, 그룹을 못 맞춤) 바꿔치기가 소유자를 바꾸고 하드링크·ACL 을 끊으므로 원래 파일에 바로 덮어쓴다
    /// </summary>
    public static bool CanSwapReplace(int oldUserId, int oldGroupId, int tempUserId, int tempGroupId) =>
        oldUserId == tempUserId && oldGroupId == tempGroupId;

    internal static bool CanSwapPreRename(int oldUserId, int oldGroupId, SftpFileAttributes? nowTemp) =>
        nowTemp is { IsSymbolicLink: false, IsDirectory: false } &&
        !IsSpecialFile(nowTemp.IsSocket, nowTemp.IsNamedPipe, nowTemp.IsCharacterDevice, nowTemp.IsBlockDevice) &&
        ((SftpRaw.ModeOf(nowTemp) & 0xF000u) == 0 || nowTemp.IsRegularFile) &&
        CanSwapReplace(oldUserId, oldGroupId, nowTemp.UserId, nowTemp.GroupId);

    internal static bool HasExcessGroupOtherAccess(uint oldMode, uint tempMode) =>
        (tempMode & 0x03Fu & ~oldMode) != 0;

    /// <summary>
    /// 빈 임시 파일의 그룹을 원래 파일에 맞춰 보고(내 파일이면 내가 속한 그룹으로는 바꿀 수 있다), 바꿔치기해도 되는지 돌려준다.
    /// 소유자는 바꾸려 하지 않는다 — 남의 파일이면 바로 덮어쓰기로 간다. 속성을 못 읽으면 false (안전하게 덮어쓰기)
    /// </summary>
    private static bool TryMatchOwner(SftpClient c, string temp, SftpFileAttributes old)
    {
        try
        {
            var a = c.GetAttributes(temp);
            if (a.UserId != old.UserId) return false;
            if (a.GroupId != old.GroupId)
            {
                try { a.GroupId = old.GroupId; c.SetAttributes(temp, a); } catch { }
                a = c.GetAttributes(temp);
            }
            return CanSwapReplace(old.UserId, old.GroupId, a.UserId, a.GroupId) &&
                   !HasExcessGroupOtherAccess(SftpRaw.ModeOf(old), SftpRaw.ModeOf(a));
        }
        catch (SftpException) { return false; }
    }

    /// <summary>권한 값의 비트: setuid · setgid · sticky · rwx 9비트 (파일 종류 비트는 제외한 07777)</summary>
    public const uint SpecialSetuid = 0x800, SpecialSetgid = 0x400, SpecialSticky = 0x200, ModeRwxMask = 0x1FF, ModeSpecialMask = 0xE00, ModeAllMask = 0xFFF;

    /// <summary>임시 파일에 걸 권한 값 — 임시 파일의 종류 비트는 두고 07777 만 원본 것으로</summary>
    public static uint WantedPermissions(uint oldPermissions, uint tempPermissions) =>
        (tempPermissions & ~ModeAllMask) | (oldPermissions & ModeAllMask);

    /// <summary>권한 맞추기 결과: 같음 · rwx 는 같지만 특수 비트를 못 걸었음(교체는 해도 됨, 알림) · rwx 가 다름(교체하면 접근이 바뀜 → 바꿔치기 금지)</summary>
    public enum ModeResult { Exact, SpecialBitsLost, Mismatch }

    /// <summary>
    /// 원본 권한과 임시 파일에 건 뒤 다시 읽은 권한을 비교한다. 서버는 SETSTAT 을 조용히 일부만 적용할 수 있어(예: 그룹이 달라 setgid 를 지움) 되읽어서 본다
    /// </summary>
    public static ModeResult JudgeMode(uint oldPermissions, uint tempAfterPermissions, out uint lostSpecial)
    {
        lostSpecial = 0;
        if ((oldPermissions & ModeRwxMask) != (tempAfterPermissions & ModeRwxMask)) return ModeResult.Mismatch;
        lostSpecial = oldPermissions & ~tempAfterPermissions & ModeSpecialMask;
        return lostSpecial == 0 ? ModeResult.Exact : ModeResult.SpecialBitsLost;
    }

    /// <summary>
    /// 덮어쓸 대상의 원본 권한에 setuid/setgid 가 있으면 승인 창에 경고할 모드 문자열(4자리 8진수, 예: "4755"), 아니면 null.
    /// 파일 종류 비트는 무시한다 (sticky 만 있는 경우는 경고 대상이 아님)
    /// </summary>
    public static string? SetidOverwriteModeText(uint mode) =>
        (mode & (SpecialSetuid | SpecialSetgid)) == 0 ? null : Convert.ToString(mode & ModeAllMask, 8).PadLeft(4, '0');

    /// <summary>잃은 특수 비트 이름 (예: "setuid, sticky") — 화면 문구·MCP 결과에 끼워 넣는 값 (번역 대상 아님)</summary>
    public static string SpecialBitsText(uint bits)
    {
        var names = new System.Collections.Generic.List<string>(3);
        if ((bits & SpecialSetuid) != 0) names.Add("setuid");
        if ((bits & SpecialSetgid) != 0) names.Add("setgid");
        if ((bits & SpecialSticky) != 0) names.Add("sticky");
        return string.Join(", ", names);
    }

    /// <summary>
    /// 임시 파일(내용을 다 쓴 뒤)에 원본의 권한을 걸고 되읽어 확인한다. 전체(07777)를 한 번에 걸어 보고, 서버가 거절하면 rwx 만 다시 건다
    /// (특수 비트만 거절해도 접근 권한은 맞추기 위해). 서버 오류·연결 문제는 예외 그대로 — 부르는 쪽이 교체를 포기한다
    /// </summary>
    private static ModeResult ApplyOriginalMode(SftpClient c, string temp, SftpFileAttributes old, out uint lostSpecial)
    {
        var oldMode = SftpRaw.ModeOf(old);
        var a = c.GetAttributes(temp);
        var cur = SftpRaw.ModeOf(a);
        var want = WantedPermissions(oldMode, cur);
        if ((want & ModeAllMask) != (cur & ModeAllMask))
        {
            try { SftpRaw.SetModeOf(a, want); c.SetAttributes(temp, a); }
            catch (Exception) when ((want & ModeSpecialMask) != 0)
            {
                a = c.GetAttributes(temp);
                SftpRaw.SetModeOf(a, want & ~ModeSpecialMask);
                c.SetAttributes(temp, a);
            }
            a = c.GetAttributes(temp);
        }
        return JudgeMode(oldMode, SftpRaw.ModeOf(a), out lostSpecial);
    }

    /// <summary>교체 업로드용 임시 이름 — 같은 폴더, 매번 다른 임의 접미사 (world-writable 폴더에 미리 심어 둔 이름을 쓰지 않게)</summary>
    public static string UploadTempName(string remote) =>
        $"{remote}.{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}.nubis-upload";

    /// <summary>
    /// 빈 파일을 "없을 때만" 만들고(O_CREAT|O_EXCL — 이미 있거나 링크면 실패) 소유자만 읽고 쓰게(0600) 한다.
    /// 내용은 그 뒤에 쓰므로 umask 권한(0644)으로 내용이 보이는 순간이 없다. 권한 변경 실패는 무시 (파일은 이미 내 것)
    /// </summary>
    internal static readonly System.Reflection.MethodInfo? UploadProgressSetter =
        typeof(Renci.SshNet.UploadFileProgressReport)
            .GetProperty(nameof(Renci.SshNet.UploadFileProgressReport.TotalBytesUploaded))
            ?.GetSetMethod(nonPublic: true);

    internal static void ReportUploadProgress(IProgress<Renci.SshNet.UploadFileProgressReport> progress, ulong uploaded)
    {
        if (UploadProgressSetter == null) return;
        try
        {
            object boxed = default(Renci.SshNet.UploadFileProgressReport);
            UploadProgressSetter.Invoke(boxed, new object[] { uploaded });
            progress.Report((Renci.SshNet.UploadFileProgressReport)boxed);
        }
        catch { }
    }

    private static void CreatePrivate(SftpClient c, string path)
    {
        using (SftpRaw.OpenCreateNewSupported && path.StartsWith('/')
            ? SftpRaw.OpenCreateNewWrite(c, path)
            : c.Open(path, FileMode.CreateNew, FileAccess.Write)) { }
        try
        {
            var a = c.GetAttributes(path);
            a.OwnerCanRead = true; a.OwnerCanWrite = true; a.OwnerCanExecute = false;
            a.GroupCanRead = false; a.GroupCanWrite = false; a.GroupCanExecute = false;
            a.OthersCanRead = false; a.OthersCanWrite = false; a.OthersCanExecute = false;
            c.SetAttributes(path, a);
        }
        catch { }
    }
}

/// <summary>
/// 교체 업로드의 두 번째 전송이 실패해 원본이 일부만 덮어써졌을 수 있다 — 올릴 내용의 완전한 사본이 서버의 임시 파일(TempPath)에 남아 있다
/// </summary>
public sealed class SftpTempKeptException : IOException
{
    public string TempPath { get; }

    public SftpTempKeptException(string tempPath, Exception inner)
        : base(L.F("업로드가 중간에 실패해 원래 파일이 일부만 덮어써졌을 수 있습니다. 올릴 내용의 완전한 사본이 서버의 {0} 에 남아 있습니다 ({1})", tempPath, inner.Message), inner)
    {
        TempPath = tempPath;
    }
}
