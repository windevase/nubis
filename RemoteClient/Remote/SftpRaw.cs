using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

/// <summary>
/// 경로를 서버에서 해석(REALPATH)하지 않고 그대로 보내는 SFTP 삭제·이름 바꾸기.
///
/// SSH.NET 의 SftpClient.DeleteFile / RenameFile 은 먼저 GetCanonicalPath(SSH_FXP_REALPATH)를 부르는데,
/// OpenSSH 의 realpath 는 심볼릭 링크를 따라간다 → 링크를 지우면 링크가 가리키는 원본이 지워지고,
/// 링크 이름을 바꾸면 원본이 옮겨진다. 링크 자체를 다루려면 SSH_FXP_REMOVE / SSH_FXP_RENAME 에 경로를 그대로 넣어야 한다.
///
/// SSH.NET 은 이 API 를 공개하지 않아 SftpClient 의 internal 속성 SftpSession(ISftpSession)을 리플렉션으로 꺼내
/// RequestRemove / RequestRename 을 직접 부른다. SharedSftpClient · SudoSftp 가 만드는 클라이언트도 모두 SftpClient 라 그대로 된다.
/// SSH.NET 이 바뀌어 찾지 못하면 <see cref="Supported"/> 가 false 이고, 링크 작업은 거부한다
/// (DeleteFile / RenameFile 로 대신하면 원본이 지워지므로 절대 대신하지 않는다).
/// </summary>
public static class SftpRaw
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static readonly PropertyInfo? SessionProperty = typeof(SftpClient).GetProperty("SftpSession", Any);
    private static readonly FieldInfo? SessionField = typeof(SftpClient).GetField("_sftpSession", Any);
    private static readonly Type? SessionType = typeof(SftpClient).Assembly.GetType("Renci.SshNet.Sftp.ISftpSession");
    private static readonly MethodInfo? RemoveMethod = SessionType?.GetMethod("RequestRemove", new[] { typeof(string) });
    private static readonly MethodInfo? RenameMethod = SessionType?.GetMethod("RequestRename", new[] { typeof(string), typeof(string) });

    private static readonly MethodInfo? PosixRenameMethod = SessionType?.GetMethod("RequestPosixRename", new[] { typeof(string), typeof(string) });
    private static readonly MethodInfo? LStatMethod = SessionType?.GetMethod("RequestLStat", new[] { typeof(string) });
    private static readonly MethodInfo? FStatMethod = SessionType?.GetMethod("RequestFStat", new[] { typeof(byte[]) });
    private static readonly MethodInfo? FSetStatMethod = SessionType?.GetMethod("RequestFSetStat", new[] { typeof(byte[]), typeof(Renci.SshNet.Sftp.SftpFileAttributes) });
    private static readonly MethodInfo? RmDirMethod = SessionType?.GetMethod("RequestRmDir", new[] { typeof(string) });
    private static readonly MethodInfo? MkDirMethod = SessionType?.GetMethod("RequestMkDir", new[] { typeof(string) });
    private static readonly Type? FileStreamType = typeof(SftpClient).Assembly.GetType("Renci.SshNet.Sftp.SftpFileStream");
    private static readonly MethodInfo? FileStreamOpenMethod =
        SessionType != null && FileStreamType != null
            ? FileStreamType.GetMethod(
                "Open",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { SessionType, typeof(string), typeof(FileMode), typeof(FileAccess), typeof(int), typeof(bool) },
                null)
            : null;

    private static readonly Type? FlagsType = typeof(SftpClient).Assembly.GetType("Renci.SshNet.Sftp.Flags");
    private static readonly MethodInfo? OpenAsyncMethod =
        SessionType != null && FlagsType != null
            ? SessionType.GetMethod("RequestOpenAsync", new[] { typeof(string), FlagsType, typeof(CancellationToken) })
            : null;
    private static readonly MethodInfo? WriteAsyncMethod =
        SessionType?.GetMethod("RequestWriteAsync", new[] { typeof(byte[]), typeof(ulong), typeof(byte[]), typeof(int), typeof(int), typeof(CancellationToken) });
    private static readonly MethodInfo? CloseAsyncMethod =
        SessionType?.GetMethod("RequestCloseAsync", new[] { typeof(byte[]), typeof(CancellationToken) });
    private static readonly MethodInfo? OptimalWriteLengthMethod =
        SessionType?.GetMethod("CalculateOptimalWriteLength", new[] { typeof(uint), typeof(byte[]) });
    private static readonly object? WriteCreateNewFlags =
        FlagsType != null && Enum.IsDefined(FlagsType, "Write") && Enum.IsDefined(FlagsType, "CreateNew")
            ? Enum.ToObject(FlagsType, Convert.ToUInt32(Enum.Parse(FlagsType, "Write")) | Convert.ToUInt32(Enum.Parse(FlagsType, "CreateNew")))
            : null;

    /// <summary>동시 파이프라인 쓰기 요청 최대 개수</summary>
    internal const int MaxConcurrentWrites = 32;

    /// <summary>REALPATH 없이 SSH_FXP_OPEN(CREAT|EXCL|WRITE) 으로 새 파일을 열고 파이프라인 쓰기를 할 수 있는가</summary>
    public static bool UploadCreateNewSupported =>
        (SessionProperty?.GetMethod != null || SessionField != null) &&
        OpenAsyncMethod != null && WriteAsyncMethod != null && CloseAsyncMethod != null &&
        OptimalWriteLengthMethod != null && WriteCreateNewFlags != null;

    /// <summary>단일 핸들 기반 교체 업로드(CREAT|EXCL + FSTAT/FSETSTAT + 파이프라인 쓰기)를 쓸 수 있는가</summary>
    public static bool SwapHandleSupported =>
        UploadCreateNewSupported &&
        FStatMethod?.ReturnType == typeof(Renci.SshNet.Sftp.SftpFileAttributes) &&
        FSetStatMethod != null;

    internal readonly record struct SwapHandleOutcome(bool Created, bool OwnerMatched, SftpPanel.ModeResult ModeResult, uint LostSpecial);

    /// <summary>
    /// 경로를 REALPATH 로 풀지 않고 SSH_FXP_OPEN(CREAT|EXCL|WRITE) 으로 임시 파일 핸들을 한 번만 연 뒤,
    /// 같은 핸들로 0600 설정 → 소유자/그룹 확인(필요 시 그룹 맞추기) → 파이프라인 쓰기 → 원본 권한 적용·재확인을 수행한다.
    /// 파일이 생성되기 전(RequestOpenAsync 실패)에는 <paramref name="onCreated"/> 가 호출되지 않는다.
    /// </summary>
    internal static async Task<SwapHandleOutcome> UploadSwapTempAsync(
        SftpClient client,
        Func<Stream> open,
        string tempPath,
        Renci.SshNet.Sftp.SftpFileAttributes old,
        Func<int, int, int, int, bool> canSwap,
        Action<ulong>? onProgress,
        CancellationToken ct,
        Action? onCreated = null)
    {
        RequireAbsolute(tempPath);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(canSwap);
        if (!SwapHandleSupported)
            throw new NotSupportedException("ISftpSession handle-based swap upload methods are not available in this SSH.NET version.");
        var session = (SessionProperty?.GetMethod != null ? SessionProperty.GetValue(client) : SessionField!.GetValue(client))
                      ?? throw new SshConnectionException("Client not connected.");

        byte[]? handle = null;
        try
        {
            Task<byte[]> openTask;
            try
            {
                openTask = (Task<byte[]>)OpenAsyncMethod!.Invoke(session, new object[] { tempPath, WriteCreateNewFlags!, ct })!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            handle = await openTask.ConfigureAwait(false);
            onCreated?.Invoke();

            // 내용을 쓰기 전에 같은 핸들로 0600 적용 (비권한 비트는 보존)
            try
            {
                var initAttr = InvokeFStat(session, handle);
                var initMode = ModeOf(initAttr);
                SetModeOf(initAttr, (initMode & ~SftpPanel.ModeAllMask) | 0x180u);
                InvokeFSetStat(session, handle, initAttr);
            }
            catch { }

            // 같은 핸들로 소유자·그룹 확인 및 그룹 맞추기
            bool ownerMatched;
            try
            {
                var a = InvokeFStat(session, handle);
                if (a.UserId != old.UserId)
                {
                    ownerMatched = false;
                }
                else
                {
                    if (a.GroupId != old.GroupId)
                    {
                        try
                        {
                            a.GroupId = old.GroupId;
                            InvokeFSetStat(session, handle, a);
                        }
                        catch { }
                        a = InvokeFStat(session, handle);
                    }
                    ownerMatched = canSwap(old.UserId, old.GroupId, a.UserId, a.GroupId) &&
                                   !SftpPanel.HasExcessGroupOtherAccess(ModeOf(old), ModeOf(a));
                }
            }
            catch (SftpException)
            {
                ownerMatched = false;
            }
            if (!ownerMatched)
                return new SwapHandleOutcome(Created: true, OwnerMatched: false, ModeResult: SftpPanel.ModeResult.Mismatch, LostSpecial: 0);

            await using (var input = open())
            {
                await WriteHandlePipelinedAsync(client, session, handle, input, onProgress, ct).ConfigureAwait(false);
            }

            // 내용을 다 쓴 뒤 같은 핸들로 원본 권한 적용·재확인
            SftpPanel.ModeResult modeResult;
            uint lostSpecial = 0;
            try
            {
                var oldMode = ModeOf(old);
                var a = InvokeFStat(session, handle);
                var cur = ModeOf(a);
                var want = SftpPanel.WantedPermissions(oldMode, cur);
                if ((want & SftpPanel.ModeAllMask) != (cur & SftpPanel.ModeAllMask))
                {
                    try { SetModeOf(a, want); InvokeFSetStat(session, handle, a); }
                    catch (Exception) when ((want & SftpPanel.ModeSpecialMask) != 0)
                    {
                        a = InvokeFStat(session, handle);
                        SetModeOf(a, want & ~SftpPanel.ModeSpecialMask);
                        InvokeFSetStat(session, handle, a);
                    }
                    a = InvokeFStat(session, handle);
                }
                modeResult = SftpPanel.JudgeMode(oldMode, ModeOf(a), out lostSpecial);
            }
            catch (Exception)
            {
                modeResult = SftpPanel.ModeResult.Mismatch;
                lostSpecial = 0;
            }
            var closing = handle;
            handle = null;
            await InvokeCloseAsync(session, closing).ConfigureAwait(false);
            return new SwapHandleOutcome(Created: true, OwnerMatched: true, ModeResult: modeResult, LostSpecial: lostSpecial);
        }
        finally
        {
            if (handle != null)
            {
                try
                {
                    await InvokeCloseAsync(session, handle).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private static async Task InvokeCloseAsync(object session, byte[] handle)
    {
        Task closeTask;
        try
        {
            closeTask = (Task)CloseAsyncMethod!.Invoke(session, new object[] { handle, CancellationToken.None })!;
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
        await closeTask.ConfigureAwait(false);
    }

    private static Renci.SshNet.Sftp.SftpFileAttributes InvokeFStat(object session, byte[] handle)
    {
        try { return (Renci.SshNet.Sftp.SftpFileAttributes)FStatMethod!.Invoke(session, new object[] { handle })!; }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static void InvokeFSetStat(object session, byte[] handle, Renci.SshNet.Sftp.SftpFileAttributes attributes)
    {
        try { FSetStatMethod!.Invoke(session, new object[] { handle, attributes }); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static async Task WriteHandlePipelinedAsync(
        SftpClient client,
        object session,
        byte[] handle,
        Stream input,
        Action<ulong>? onProgress,
        CancellationToken ct)
    {
        uint optimal;
        try
        {
            optimal = (uint)OptimalWriteLengthMethod!.Invoke(session, new object[] { client.BufferSize, handle })!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
        var chunkSize = (int)Math.Max(1u, Math.Min(optimal == 0 ? 32768u : optimal, 1024u * 1024u));

        await PipelineWriteAsync(
            input,
            chunkSize,
            MaxConcurrentWrites,
            (serverOffset, buffer, count, token) =>
            {
                try
                {
                    return (Task)WriteAsyncMethod!.Invoke(session, new object[] { handle, serverOffset, buffer, 0, count, token })!;
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
            },
            onProgress,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 경로를 REALPATH 로 풀지 않고 SSH_FXP_OPEN(CREAT|EXCL|WRITE) 으로 새 파일을 연 뒤,
    /// 최대 <see cref="MaxConcurrentWrites"/>개의 동시 RequestWriteAsync 요청을 파이프라인으로 보낸다.
    /// 파일이 생성되기 전(RequestOpenAsync 실패)에는 <paramref name="onCreated"/> 가 호출되지 않는다.
    /// </summary>
    internal static async Task UploadCreateNewAsync(
        SftpClient client,
        Stream input,
        string path,
        Action<ulong>? onProgress,
        CancellationToken ct,
        Action? onCreated = null)
    {
        RequireAbsolute(path);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(input);
        if (!UploadCreateNewSupported)
            throw new NotSupportedException("ISftpSession async pipelined write methods are not available in this SSH.NET version.");
        var session = (SessionProperty?.GetMethod != null ? SessionProperty.GetValue(client) : SessionField!.GetValue(client))
                      ?? throw new SshConnectionException("Client not connected.");

        byte[]? handle = null;
        try
        {
            Task<byte[]> openTask;
            try
            {
                openTask = (Task<byte[]>)OpenAsyncMethod!.Invoke(session, new object[] { path, WriteCreateNewFlags!, ct })!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            handle = await openTask.ConfigureAwait(false);
            onCreated?.Invoke();

            await WriteHandlePipelinedAsync(client, session, handle, input, onProgress, ct).ConfigureAwait(false);
            var closing = handle;
            handle = null;
            await InvokeCloseAsync(session, closing).ConfigureAwait(false);
        }
        finally
        {
            if (handle != null)
            {
                try
                {
                    await InvokeCloseAsync(session, handle).ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// 입력 스트림을 최대 <paramref name="maxInFlight"/>개의 동시 비동기 쓰기 작업으로 파이프라인 전송한다.
    /// 각 청크 버퍼는 해당 쓰기 작업이 완료된 뒤에만 재사용된다.
    /// </summary>
    internal static async Task PipelineWriteAsync(
        Stream input,
        int chunkSize,
        int maxInFlight,
        Func<ulong, byte[], int, CancellationToken, Task> writeAsync,
        Action<ulong>? onProgress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(writeAsync);
        if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
        if (maxInFlight <= 0) throw new ArgumentOutOfRangeException(nameof(maxInFlight));

        var capacity = Math.Min(maxInFlight, MaxConcurrentWrites);
        var freeBuffers = new Queue<byte[]>(capacity);
        var active = new List<(Task Task, byte[] Buffer, int Length)>(capacity);
        ulong offset = 0;
        ulong completed = 0;
        Exception? firstError = null;

        byte[] RentBuffer() => freeBuffers.Count > 0 ? freeBuffers.Dequeue() : new byte[chunkSize];

        async Task DrainOneAsync()
        {
            var finished = await Task.WhenAny(active.Select(a => a.Task)).ConfigureAwait(false);
            for (var i = active.Count - 1; i >= 0; i--)
            {
                if (active[i].Task != finished) continue;
                var item = active[i];
                active.RemoveAt(i);
                try
                {
                    await item.Task.ConfigureAwait(false);
                    completed += (ulong)item.Length;
                    onProgress?.Invoke(completed);
                }
                catch (Exception ex)
                {
                    firstError ??= ex;
                }
                finally
                {
                    freeBuffers.Enqueue(item.Buffer);
                }
                break;
            }
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (firstError != null) ExceptionDispatchInfo.Capture(firstError).Throw();

                var buf = RentBuffer();
                int n;
                try
                {
                    n = await input.ReadAsync(buf.AsMemory(0, chunkSize), ct).ConfigureAwait(false);
                }
                catch
                {
                    freeBuffers.Enqueue(buf);
                    throw;
                }
                if (n <= 0)
                {
                    freeBuffers.Enqueue(buf);
                    break;
                }

                Task writeTask;
                try
                {
                    writeTask = writeAsync(offset, buf, n, ct);
                }
                catch
                {
                    freeBuffers.Enqueue(buf);
                    throw;
                }
                offset += (ulong)n;
                active.Add((writeTask, buf, n));

                if (active.Count >= maxInFlight)
                    await DrainOneAsync().ConfigureAwait(false);
            }

            while (active.Count > 0)
                await DrainOneAsync().ConfigureAwait(false);

            if (firstError != null) ExceptionDispatchInfo.Capture(firstError).Throw();
        }
        finally
        {
            if (active.Count > 0)
            {
                try { await Task.WhenAll(active.Select(a => a.Task)).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    /// <summary>REALPATH 없이 SSH_FXP_OPEN(CREAT|EXCL|WRITE) 으로 새 파일 스트림을 열 수 있는가</summary>
    public static bool OpenCreateNewSupported =>
        (SessionProperty?.GetMethod != null || SessionField != null) && FileStreamOpenMethod != null;

    /// <summary>
    /// 경로를 REALPATH 로 풀지 않고 SSH_FXP_OPEN(CREAT|EXCL|WRITE) 으로 새 파일을 연다.
    /// 이미 파일이나 심볼릭 링크가 있으면 서버가 실패로 돌려준다.
    /// </summary>
    internal static Stream OpenCreateNewWrite(SftpClient client, string path)
    {
        RequireAbsolute(path);
        ArgumentNullException.ThrowIfNull(client);
        if (!OpenCreateNewSupported)
            throw new NotSupportedException("SftpFileStream.Open internal method is not available in this SSH.NET version.");
        var session = (SessionProperty?.GetMethod != null ? SessionProperty.GetValue(client) : SessionField!.GetValue(client))
                      ?? throw new SshConnectionException("Client not connected.");
        var bufferSize = (int)Math.Clamp(client.BufferSize, 4096u, 1024u * 1024u);
        try
        {
            return (Stream)FileStreamOpenMethod!.Invoke(null, new object[] { session, path, FileMode.CreateNew, FileAccess.Write, bufferSize, false })!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    /// <summary>리플렉션 대상이 모두 있는가 (SSH.NET 업데이트로 내부 구조가 바뀌었는지 테스트가 확인)</summary>
    public static bool Supported =>
        (SessionProperty?.GetMethod != null || SessionField != null) && RemoveMethod != null && RenameMethod != null;

    /// <summary>LStat 을 쓸 수 있는가 (없으면 링크 여부를 알 수 없음 — 쓰는 쪽은 덮어쓰기를 거부한다)</summary>
    public static bool LStatSupported =>
        (SessionProperty?.GetMethod != null || SessionField != null) && LStatMethod?.ReturnType == typeof(Renci.SshNet.Sftp.SftpFileAttributes);

    /// <summary>RemoveDirectory 를 쓸 수 있는가 (없으면 MCP 폴더 삭제는 거부 — DeleteDirectory 는 REALPATH 로 링크를 따라간다)</summary>
    public static bool RmDirSupported => (SessionProperty?.GetMethod != null || SessionField != null) && RmDirMethod != null;

    /// <summary>CreateDirectory(SSH_FXP_MKDIR) 를 쓸 수 있는가</summary>
    public static bool MkDirSupported => (SessionProperty?.GetMethod != null || SessionField != null) && MkDirMethod != null;

    /// <summary>
    /// 경로를 그대로 SSH_FXP_MKDIR — SftpClient.CreateDirectory 는 먼저 REALPATH 로 경로를 풀어,
    /// 부모/대상이 심볼릭 링크로 바뀌면 의도치 않은 위치에 폴더를 만들 수 있다
    /// </summary>
    public static void CreateDirectory(SftpClient client, string path)
    {
        RequireAbsolute(path);
        if (!MkDirSupported) throw new NotSupportedException("SSH_FXP_MKDIR is not available in this SSH.NET version.");
        Invoke(MkDirMethod, Session(client), path);
    }

    /// <summary>
    /// 경로를 그대로 SSH_FXP_RMDIR — SftpClient.DeleteDirectory 는 먼저 REALPATH 로 경로를 풀어,
    /// 목록을 읽은 뒤 폴더가 (빈 폴더를 가리키는) 링크로 바뀌었으면 링크가 가리키는 다른 폴더를 지운다. 링크면 서버가 거부한다(ENOTDIR)
    /// </summary>
    public static void RemoveDirectory(SftpClient client, string path)
    {
        RequireAbsolute(path);
        if (!RmDirSupported) throw new NotSupportedException("SSH_FXP_RMDIR is not available in this SSH.NET version.");
        Invoke(RmDirMethod, Session(client), path);
    }

    /// <summary>
    /// 경로를 그대로 SSH_FXP_LSTAT — 링크면 링크 자체의 속성(IsSymbolicLink)을 돌려준다.
    /// SftpClient.Get/GetAttributes 는 REALPATH·STAT 으로 링크를 따라가 링크인지 알 수 없다. 없으면 SftpPathNotFoundException
    /// </summary>
    public static Renci.SshNet.Sftp.SftpFileAttributes LStat(SftpClient client, string path)
    {
        RequireAbsolute(path);
        ArgumentNullException.ThrowIfNull(client);
        if (!LStatSupported) throw new NotSupportedException("SSH_FXP_LSTAT is not available in this SSH.NET version.");
        var session = (SessionProperty?.GetMethod != null ? SessionProperty.GetValue(client) : SessionField!.GetValue(client))
                      ?? throw new SshConnectionException("Client not connected.");
        try { return (Renci.SshNet.Sftp.SftpFileAttributes)LStatMethod!.Invoke(session, new object[] { path })!; }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static readonly PropertyInfo? PermissionsProperty = typeof(Renci.SshNet.Sftp.SftpFileAttributes).GetProperty("Permissions", Any);

    /// <summary>SftpFileAttributes.Permissions(파일 종류 + setuid/setgid/sticky + rwx 비트 전체)를 읽고 쓸 수 있는가 (없으면 rwx 9비트만 다룬다)</summary>
    public static bool PermissionsSupported => PermissionsProperty is { CanRead: true, CanWrite: true } p && p.PropertyType == typeof(uint);

    /// <summary>
    /// 속성의 권한 값 — <see cref="PermissionsSupported"/> 면 전체(07777 + 종류 비트), 아니면 rwx 9비트 (0777).
    /// SSH.NET 의 공개 속성(OwnerCanRead 등)은 rwx 9비트만 다뤄 setuid/setgid/sticky 를 볼 수 없다
    /// </summary>
    public static uint ModeOf(Renci.SshNet.Sftp.SftpFileAttributes a)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (PermissionsSupported) return (uint)PermissionsProperty!.GetValue(a)!;
        uint m = 0;
        if (a.OwnerCanRead) m |= 0x100; if (a.OwnerCanWrite) m |= 0x80; if (a.OwnerCanExecute) m |= 0x40;
        if (a.GroupCanRead) m |= 0x20; if (a.GroupCanWrite) m |= 0x10; if (a.GroupCanExecute) m |= 0x8;
        if (a.OthersCanRead) m |= 0x4; if (a.OthersCanWrite) m |= 0x2; if (a.OthersCanExecute) m |= 0x1;
        return m;
    }

    /// <summary>속성의 권한 값을 바꾼다 (<see cref="ModeOf"/> 의 반대). SETSTAT 으로 보내려면 이어서 SftpClient.SetAttributes 를 부른다</summary>
    public static void SetModeOf(Renci.SshNet.Sftp.SftpFileAttributes a, uint mode)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (PermissionsSupported) { PermissionsProperty!.SetValue(a, mode); return; }
        a.OwnerCanRead = (mode & 0x100) != 0; a.OwnerCanWrite = (mode & 0x80) != 0; a.OwnerCanExecute = (mode & 0x40) != 0;
        a.GroupCanRead = (mode & 0x20) != 0; a.GroupCanWrite = (mode & 0x10) != 0; a.GroupCanExecute = (mode & 0x8) != 0;
        a.OthersCanRead = (mode & 0x4) != 0; a.OthersCanWrite = (mode & 0x2) != 0; a.OthersCanExecute = (mode & 0x1) != 0;
    }

    /// <summary>PosixRename 을 쓸 수 있는가 (없으면 호출하는 쪽이 RenameFile 로 대신한다)</summary>
    public static bool PosixRenameSupported => (SessionProperty?.GetMethod != null || SessionField != null) && PosixRenameMethod != null;

    /// <summary>
    /// 경로를 그대로 posix-rename@openssh.com (원자적 교체) — SftpClient.RenameFile(..., true) 는 먼저 두 경로를 REALPATH 로 풀어
    /// 그사이 대상 이름이 링크로 바뀌면 링크가 가리키는 파일을 교체한다. 이쪽은 마지막 요소가 링크면 링크 자체가 바뀐다.
    /// 서버가 확장을 지원하지 않으면 NotSupportedException
    /// </summary>
    public static void PosixRename(SftpClient client, string oldPath, string newPath)
    {
        RequireAbsolute(oldPath);
        RequireAbsolute(newPath);
        if (!PosixRenameSupported) throw new NotSupportedException("RequestPosixRename is not available in this SSH.NET version.");
        Invoke(PosixRenameMethod, Session(client), oldPath, newPath);
    }

    /// <summary>경로를 그대로 SSH_FXP_REMOVE — 링크면 링크 자체만 지운다 (원본은 그대로)</summary>
    public static void Remove(SftpClient client, string path)
    {
        RequireAbsolute(path);
        Invoke(RemoveMethod, Session(client), path);
    }

    /// <summary>경로를 그대로 SSH_FXP_RENAME — 링크면 링크 자체의 이름만 바꾼다 (원본은 그대로)</summary>
    public static void Rename(SftpClient client, string oldPath, string newPath)
    {
        RequireAbsolute(oldPath);
        RequireAbsolute(newPath);
        Invoke(RenameMethod, Session(client), oldPath, newPath);
    }

    /// <summary>
    /// 이름 바꾸기를 SftpRaw 로 해야 하는가 — 링크는 언제나(못 쓰면 거부), 링크가 아닌 항목도 쓸 수 있으면 항상.
    /// RenameFile 은 REALPATH 로 경로를 풀어, 목록을 읽은 뒤 그 이름이 링크로 바뀌었으면 링크가 가리키는 원본을 옮긴다
    /// </summary>
    public static bool UseRawRename(bool isLink, bool supported) => isLink || supported;

    /// <summary>폴더 트리 삭제(<see cref="DeleteTree"/>)에 필요한 SftpRaw 기능을 모두 쓸 수 있는가</summary>
    public static bool TreeDeleteSupported => Supported && LStatSupported && RmDirSupported;

    /// <summary>트리 삭제에서 항목 하나를 어떻게 지울지</summary>
    public enum TreeStep
    {
        /// <summary>안으로 들어가 내용을 지운 뒤 폴더를 지운다</summary>
        Recurse,
        /// <summary>REMOVE 로 그 이름만 지운다 (일반 파일 · 링크)</summary>
        Remove,
        /// <summary>그사이 없어졌다 — 할 일 없음</summary>
        Gone,
    }

    /// <summary>
    /// 항목 하나를 지우는 방법. 목록에서 본 종류(listedDir · listedLink)가 아니라 지우기 직전 LSTAT 결과(nowExists · nowIsLink · nowIsDir)로 정한다 —
    /// 목록을 읽은 뒤 폴더가 링크로 바뀌었으면 링크만 지우고 안으로 들어가지 않는다 (링크가 가리키는 폴더의 내용이 지워지지 않게).
    /// 목록에서 링크·파일로 본 항목은 LSTAT 없이 바로 REMOVE (nowExists 는 폴더일 때만 본다)
    /// </summary>
    public static TreeStep DecideTreeStep(bool listedDir, bool listedLink, bool nowExists, bool nowIsLink, bool nowIsDir)
    {
        if (listedLink || !listedDir) return TreeStep.Remove;
        if (!nowExists) return TreeStep.Gone;
        return !nowIsLink && nowIsDir ? TreeStep.Recurse : TreeStep.Remove;
    }

    /// <summary>서버가 돌려준 이름이 하위 경로로 쓸 수 없을 때 (비정상 서버 — '/' 가 든 이름)</summary>
    public sealed class UnsafeNameException(string message, string name) : IOException(message)
    {
        /// <summary>서버가 돌려준 원래 이름 (MCP 쪽이 보이지 않는 문자를 드러내 자기 문구로 쓴다)</summary>
        public string Name { get; } = name;
    }

    /// <summary>트리 삭제 도중 폴더가 폴더가 아니게(링크 등) 바뀌었거나 목록이 다른 곳을 열어 중단했다</summary>
    public sealed class TreeChangedException(string message, string path) : IOException(message)
    {
        /// <summary>중단한 폴더의 요청 경로</summary>
        public string Path { get; } = path;
    }

    /// <summary>서버가 돌려준 디렉터리 항목 이름이 하위 경로로 안전한가</summary>
    internal static bool IsSafeRemoteEntryName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        name is not "." and not ".." &&
        !name.Contains('/') &&
        !name.Contains('\0');

    /// <summary>
    /// 목록 항목의 경로 — 요청 경로 아래로 직접 만든다. SftpFile.FullName 은 서버가 REALPATH 로 푼 폴더 기준이라
    /// 목록을 읽는 사이 폴더가 링크로 바뀌면 링크 너머(/etc 등)의 경로가 된다. 빈 이름 · "." · ".." · '/' · '\0' 는 거부
    /// </summary>
    public static string ChildPath(string dir, string? name)
    {
        if (name != null && name.Contains('/')) throw new UnsafeNameException(L.F("서버가 '/' 가 든 이름을 돌려줘 중단했습니다: {0}", name.Replace('\n', ' ').Replace('\r', ' ').Replace('\0', ' ')), name);
        if (!IsSafeRemoteEntryName(name)) throw new UnsafeNameException(L.F("서버가 허용되지 않는 이름을 돌려줘 중단했습니다: {0}", (name ?? "").Replace('\n', ' ').Replace('\r', ' ').Replace('\0', ' ')), name ?? "");
        return SftpPanel.Combine(dir, name!);
    }

    /// <summary>트리 삭제 중 폴더를 몇 개 지울 때마다 다시 LSTAT 으로 확인하는가 (항목 수 기준)</summary>
    public const int RecheckEvery = 50;

    /// <summary>이번 항목(processed 번째, 1부터)을 처리한 뒤 폴더를 다시 확인할 때인가</summary>
    public static bool RecheckDue(int processed) => processed > 0 && processed % RecheckEvery == 0;

    /// <summary>LSTAT 결과가 "링크가 아닌 폴더"인가 — 아니면(없어짐 · 링크 · 파일) 트리 삭제는 더 지우지 않고 멈춘다</summary>
    public static bool IsPlainDirectory(bool exists, bool isLink, bool isDir) => exists && !isLink && isDir;

    /// <summary>
    /// 폴더 목록의 항목이 기대한 폴더에서 나온 것인가. ListDirectory 는 경로를 REALPATH 로 풀어 열므로, 목록을 읽는 사이 폴더가 링크로 바뀌면
    /// 항목의 FullName 이 링크 너머의 폴더 기준이 된다. expectedParent 는 이 폴더의 서버 쪽 실제 경로(첫 목록에서 정한 값 + 지나온 이름들)
    /// </summary>
    public static bool ListingEntryMatches(string expectedParent, string fullName, string name) =>
        string.Equals(fullName, SftpPanel.Combine(expectedParent, name), StringComparison.Ordinal);

    internal static string NormalizeCanon(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var trimmed = path.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    internal static string? TryCanonicalPath(SftpClient c, string path)
    {
        try { return NormalizeCanon(c.Get(path).FullName); }
        catch (Renci.SshNet.Common.SftpPathNotFoundException) { return null; }
    }

    private static void RequirePlainDirectory(SftpClient c, string path, string? canon)
    {
        Renci.SshNet.Sftp.SftpFileAttributes? now = null;
        try { now = LStat(c, path); }
        catch (Renci.SshNet.Common.SftpPathNotFoundException) { }
        if (!IsPlainDirectory(now != null, now?.IsSymbolicLink == true, now?.IsDirectory == true))
            throw new TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", path.Replace('\n', ' ').Replace('\r', ' ')), path);
        if (canon != null)
        {
            var actual = TryCanonicalPath(c, path);
            if (!string.Equals(actual, canon, StringComparison.Ordinal))
                throw new TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", path.Replace('\n', ' ').Replace('\r', ' ')), path);
        }
    }

    /// <summary>
    /// 패널 삭제와 MCP sftp_delete 가 같이 쓰는 안전한 재귀 삭제: 링크는(폴더를 가리키는 링크 포함) 안으로 들어가지 않고 링크 자체만 지운다.
    /// 일반 파일도 REMOVE 로 경로를 그대로 지운다. 폴더는 들어가기 직전에 LSTAT 으로 다시 보고(<see cref="DecideTreeStep"/>),
    /// 하위 경로는 요청 경로 아래로 만들며(<see cref="ChildPath"/>), 빈 폴더도 RMDIR 로 지운다 (DeleteDirectory 는 REALPATH 로 링크를 따라감).
    /// SFTP 로는 완전히 막을 수 없는 "목록 읽은 뒤 폴더가 링크로 바뀌는" 경쟁은 좁힌다 — 목록 직후 · <see cref="RecheckEvery"/>개마다 · RMDIR 직전에 폴더를
    /// 다시 LSTAT 해 링크 아닌 폴더인지 보고, 목록 항목의 FullName 이 기대한 폴더에서 나왔는지 본다. 어긋나면 <see cref="TreeChangedException"/> 으로 멈춘다.
    /// 항목마다 취소를 보고, beforeDelete(한도 검사) → 지움 → deleted(개수) 순으로 부른다. <see cref="TreeDeleteSupported"/> 가 아니면 호출하지 않는다
    /// </summary>
    public const int MaxTreeDepth = 256;

    public static void DeleteTree(SftpClient c, string path, bool isDir, bool isLink, System.Threading.CancellationToken ct,
        Action? beforeDelete = null, Action? deleted = null, string? expectedCanon = null, string? expectedParentCanon = null) =>
        DeleteTreeCore(c, path, null, isDir, isLink, ct, beforeDelete, deleted, 0, expectedCanon, expectedParentCanon);

    internal static List<(T Entry, string Child)> ValidateListingChildren<T>(string path, IEnumerable<T> entries, Func<T, string> nameOf)
    {
        var list = new List<(T Entry, string Child)>();
        foreach (var e in entries)
            list.Add((e, ChildPath(path, nameOf(e))));
        return list;
    }

    // canon: 이 폴더의 서버 쪽 실제 경로. 맨 위 폴더는 사전 REALPATH(없으면 첫 항목의 FullName)에서 알아낸다 (요청 경로의 앞쪽에 링크가 있어도 정상이므로 요청 경로와 직접 비교하지 않는다)
    private static void DeleteTreeCore(SftpClient c, string path, string? canon, bool isDir, bool isLink, System.Threading.CancellationToken ct,
        Action? beforeDelete, Action? deleted, int depth, string? expectedCanon = null, string? expectedParentCanon = null)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxTreeDepth)
            throw new IOException(L.F("폴더 깊이가 최대 한도({0})를 넘어 중단했습니다: {1}", MaxTreeDepth, path.Replace('\n', ' ').Replace('\r', ' ')));
        var step = TreeStep.Remove;
        if (isDir && !isLink)
        {
            Renci.SshNet.Sftp.SftpFileAttributes? now = null;
            try { now = LStat(c, path); }
            catch (Renci.SshNet.Common.SftpPathNotFoundException) { }
            step = DecideTreeStep(true, false, now != null, now?.IsSymbolicLink == true, now?.IsDirectory == true);
        }
        switch (step)
        {
            case TreeStep.Gone: return;
            case TreeStep.Remove:
                if (depth == 0)
                {
                    if (expectedCanon != null)
                        throw new TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", path.Replace('\n', ' ').Replace('\r', ' ')), path);
                    if (expectedParentCanon != null)
                    {
                        var parent = SftpPanel.ParentPath(path);
                        var actualParent = TryCanonicalPath(c, parent);
                        if (!string.Equals(actualParent, NormalizeCanon(expectedParentCanon), StringComparison.Ordinal))
                            throw new TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", parent.Replace('\n', ' ').Replace('\r', ' ')), parent);
                    }
                }
                beforeDelete?.Invoke();
                Remove(c, path);
                deleted?.Invoke();
                return;
        }
        if (canon == null)
        {
            canon = TryCanonicalPath(c, path);
            if (expectedCanon != null && !string.Equals(canon, NormalizeCanon(expectedCanon), StringComparison.Ordinal))
                throw new TreeChangedException(L.F("지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", path.Replace('\n', ' ').Replace('\r', ' ')), path);
        }
        var entries = c.ListDirectory(path).Where(f => f.Name is not "." and not "..").ToList();
        RequirePlainDirectory(c, path, canon);   // 목록을 읽는 사이 링크로 바뀌었거나 실제 경로가 바뀌었으면 그 목록은 다른 곳의 것
        var validated = ValidateListingChildren(path, entries, f => f.Name);
        if (canon == null && validated.Count > 0)
        {
            var fn = validated[0].Entry.FullName;
            var cut = fn.LastIndexOf('/');
            canon = cut <= 0 ? "/" : fn[..cut];
        }
        var processed = 0;
        foreach (var v in validated)
        {
            if (canon != null && !ListingEntryMatches(canon, v.Entry.FullName, v.Entry.Name))
                throw new TreeChangedException(L.F("폴더 목록이 요청한 폴더가 아닌 곳의 것이라 중단했습니다: {0}", path.Replace('\n', ' ').Replace('\r', ' ')), path);
            DeleteTreeCore(c, v.Child, canon == null ? null : SftpPanel.Combine(canon, v.Entry.Name),
                v.Entry.IsDirectory && !v.Entry.IsSymbolicLink, v.Entry.IsSymbolicLink, ct, beforeDelete, deleted, depth + 1);
            if (RecheckDue(++processed)) RequirePlainDirectory(c, path, canon);
        }
        ct.ThrowIfCancellationRequested();
        RequirePlainDirectory(c, path, canon);   // RMDIR 직전 — 그사이 링크로 바뀌었어도 RMDIR 은 링크를 거부하지만 위 항목들은 이미 지운 뒤라 여기서도 알린다
        beforeDelete?.Invoke();
        RemoveDirectory(c, path);
        deleted?.Invoke();
    }

    private static object Session(SftpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Supported) throw new NotSupportedException(L.T("이 버전에서는 심볼릭 링크 자체를 지우거나 이름을 바꿀 수 없어 작업하지 않았습니다 (링크가 가리키는 원본이 대신 바뀌는 것을 막기 위함)."));
        var session = SessionProperty?.GetMethod != null ? SessionProperty.GetValue(client) : SessionField!.GetValue(client);
        return session ?? throw new SshConnectionException("Client not connected.");
    }

    // 상대 경로는 서버의 작업 폴더 기준이 되어 의도와 다른 곳을 가리킬 수 있다 — 패널은 항상 절대 경로를 쓴다
    private static void RequireAbsolute(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/')
            throw new ArgumentException("SFTP path must be absolute: " + path, nameof(path));
    }

    private static void Invoke(MethodInfo? method, object session, params object[] args)
    {
        try { method!.Invoke(session, args); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            // SftpPathNotFoundException · SftpPermissionDeniedException 등 원래 예외를 그대로 올린다
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
