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

// 원래 파일에 바로 덮어쓰기 (임시 파일 교체가 안 되는 경우) — 중간에 멈추면 원래 내용을 되돌린다
public partial class SftpPanel
{
    /// <summary>바로 덮어쓰기 전에 원래 내용을 메모리에 받아 두는 최대 크기 — 넘으면 되돌리지 못하므로 멈췄을 때 알리기만 한다</summary>
    internal const long OverwriteBackupMax = 32L * 1024 * 1024;

    /// <summary>
    /// 원래 파일을 잘라 바로 덮어쓴다. 여는 순간 원래 내용이 사라지므로, 먼저 원래 내용을 받아 두었다가(<see cref="OverwriteBackupMax"/> 까지)
    /// 취소·실패하면 되돌린다. 되돌렸으면 원래 예외를 그대로, 되돌리지 못했으면 <see cref="SftpPartialOverwriteException"/> 을 던진다
    /// </summary>
    private static async Task OverwriteDirectAsync(SftpClient c, Func<Stream> open, string remote, long oldSize, IProgress<Renci.SshNet.UploadFileProgressReport> progress,
        CancellationToken ct, Action? onRestoring, OverwriteTrace? trace)
    {
        await using var fs = open();   // 로컬 파일을 못 열면 서버 파일을 건드리기 전에 끝난다
        await OverwriteDirectAsync(c, fs, remote, oldSize, progress, ct, onRestoring, trace);
    }

    private static Task OverwriteDirectAsync(SftpClient c, Stream fs, string remote, long oldSize, IProgress<Renci.SshNet.UploadFileProgressReport> progress,
        CancellationToken ct, Action? onRestoring, OverwriteTrace? trace)
    {
        var restorable = false;
        return OverwriteWithRestoreAsync(
            async () =>
            {
                var original = trace?.KnownOriginal;
                if (original == null)
                {
                    trace?.OnStage?.Invoke(oldSize > OverwriteBackupMax ? 0 : oldSize);
                    original = await ReadOriginalAsync(c, remote, oldSize, ct);
                }
                restorable = original != null;
                return original;
            },
            onTruncated =>
            {
                trace?.OnStage?.Invoke(fs.CanSeek ? fs.Length : 0);
                return WriteOverAsync(c, fs, remote, progress, ct, onTruncated, trace?.OnMoved, trace?.OnFinishing,
                    beforeRestore: restorable ? () => onRestoring?.Invoke() : null);   // 닫기를 기다리는 것부터 되돌리기의 일부다
            },
            original => RestoreOriginalAsync(c, original, remote),
            remote, onRestoring, ct, trace, c);
    }

    /// <summary>
    /// 받아 둔 원래 내용을 다시 쓴다. 사용자의 취소와 따로 — 다만 멈춘 채널에서 끝없이 기다리지 않게 제한을 둔다.
    /// 제한은 파일을 연 뒤부터 잰다: 여는 순간 서버가 파일을 비우므로, 여는 답이 늦었다고(그것은 <see cref="SftpRaw.RestoreOpenWait"/> 가 끊는다) 쓰지 않고 멈추면 0바이트로 남는다
    /// </summary>
    internal static async Task RestoreOriginalAsync(SftpClient c, byte[] original, string remote, TimeProvider? clock = null)
    {
        using var limit = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock ?? TimeProvider.System);
        using var ms = new MemoryStream(original, writable: false);
        await WriteOverAsync(c, ms, remote, NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance, limit.Token,
            () => limit.CancelAfter(RestoreTimeout(original.Length)),
            () => limit.CancelAfter(ServerWriteGuard.App.StallLimit),   // 느려도 나아가면 끊지 않는다
            openTimeout: SftpRaw.RestoreOpenWait);
        var size = await Task.Run(() => c.GetAttributes(remote).Size);
        if (size != original.Length) throw new IOException($"restored size {size} != {original.Length}");
    }

    /// <summary>되돌리려고 파일을 연 뒤의 처음 시간 제한 — 30초 + 64KB/s, 적어도 <see cref="ServerWriteGuard.StallLimit"/>: 요청 하나의 제한보다 짧으면
    /// 첫 쓰기의 답이 늦을 뿐인 서버에서 앱이 먼저 멈춰 뒤가 잘린다. 한 조각이라도 나아가면 그때부터는 멈춘 시간으로 잰다</summary>
    internal static TimeSpan RestoreTimeout(long bytes)
    {
        var bySize = TimeSpan.FromSeconds(30 + Math.Max(0, bytes) / (64 * 1024));
        var least = ServerWriteGuard.App.StallLimit;
        return bySize > least ? bySize : least;
    }

    /// <summary>
    /// 바로 덮어쓰기의 순서만 (UI·연결 독립): 원래 내용 받기 → 쓰기 → 원본을 건드린 뒤 실패하면 되돌리기.
    /// 원본을 건드리기 전의 실패·취소, 그리고 되돌리기에 성공한 경우는 원래 예외를 그대로 던진다 (원래 파일은 그대로).
    /// 서버가 닫기에 끝내 답하지 않으면 되돌리지 않는다 (다 쓴 뒤: <see cref="SftpRaw.IsCloseUnanswered"/>, 쓰다 멈춘 뒤: <see cref="SftpStoppedCloseUnansweredException"/>).
    /// 원래 내용을 받아 두지 못했으면 닫기 · 요청 취소로는 멈추지 않는다 (<see cref="OverwriteTrace.EnterNoReturn"/> — 사용자가 누른 취소는 멈춘다).
    /// 쓰기부터 되돌리기까지는 앱이 끝나지 않게 <see cref="ServerWriteGuard"/> 에 알린다 — 앱이 이미 끝나는 중이면 쓰기를 시작하지 않는다
    /// </summary>
    internal static async Task OverwriteWithRestoreAsync(Func<Task<byte[]?>> readOriginal, Func<Action, Task> write, Func<byte[], Task> restore,
        string remote, Action? onRestoring, CancellationToken ct, OverwriteTrace? trace = null, object? connection = null, ServerWriteGuard? guard = null)
    {
        var original = await readOriginal();
        if (trace != null) trace.Original = original;
        ct.ThrowIfCancellationRequested();
        guard ??= ServerWriteGuard.App;
        using var writing = guard.Begin(connection, remote);
        if (original == null) trace?.EnterNoReturn();
        var truncated = false;
        try
        {
            await write(() =>
            {
                truncated = true;
                if (trace != null) trace.Truncated = true;
            });
        }
        catch (Exception ex) when (truncated)
        {
            if (ex is SftpStoppedCloseUnansweredException { InnerException: { } cause }) throw new SftpPartialOverwriteException(remote, cause);
            if (original == null || SftpRaw.IsCloseUnanswered(ex)) throw new SftpPartialOverwriteException(remote, ex);
            try
            {
                onRestoring?.Invoke();
                // 멈춘 시간을 여기서부터 다시 잰다 — '잘라 열기'가 시간 초과로 끝난 길에서는 그 60초에 다시 여는 시간이 더해져 되돌리는 도중에 연결이 끊긴다
                if (connection != null) guard.Moved(connection);
                await restore(original);
                if (trace != null) trace.Restored = true;
            }
            catch { throw new SftpPartialOverwriteException(remote, ex); }
            throw;
        }
    }

    /// <summary>덮어쓰기 전 원래 내용 — 너무 크거나 읽을 수 없으면(쓰기 권한만 있는 파일 등) null. 취소는 예외로 (아직 원본을 건드리지 않았다)</summary>
    private static async Task<byte[]?> ReadOriginalAsync(SftpClient c, string remote, long oldSize, CancellationToken ct)
    {
        if (oldSize > OverwriteBackupMax) return null;
        try
        {
            using var ms = new MemoryStream();
            // 알린 크기보다 커질 수 있다 (자라는 로그) — 받는 동안에도 한도를 본다
            await c.DownloadFileAsync(remote, new BoundedWriteStream(ms, OverwriteBackupMax), null, ct);
            return ms.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is SshConnectionException or SshOperationTimeoutException) { throw; }   // 끊긴 연결로 원본을 건드리지 않는다
        catch { return null; }
    }

    /// <summary>있는 파일(임시 파일·원본)을 잘라 쓴다. onTruncated 는 원래 내용이 사라졌을 수 있는 순간에, onMoved 는 한 조각을 서버가 받을 때마다 (다 쓴 뒤 닫기의 답을 기다리는 동안에도 가끔) 부른다</summary>
    /// <returns>올린 바이트 수 (알 수 없으면 -1)</returns>
    private static async Task<long> WriteOverAsync(SftpClient c, Stream fs, string path, IProgress<Renci.SshNet.UploadFileProgressReport> progress, CancellationToken ct,
        Action? onTruncated, Action? onMoved = null, Action? onSlowClose = null, Action? beforeRestore = null, TimeSpan? openTimeout = null)
    {
        if (SftpRaw.UploadOverwriteSupported && path.StartsWith('/'))
        {
            long sent = 0;
            await SftpRaw.UploadOverwriteAsync(c, fs, path, uploaded =>
            {
                sent = (long)uploaded;
                onMoved?.Invoke();
                ReportUploadProgress(progress, uploaded);
            }, ct, onTruncated, onMoved, onSlowClose, beforeRestore, openTimeout);
            return sent;
        }
        var from = fs.CanSeek ? fs.Position : -1;
        ct.ThrowIfCancellationRequested();
        onTruncated?.Invoke();   // UploadFileAsync 는 언제 잘랐는지 알려 주지 않는다 — 건드린 것으로 본다
        await c.UploadFileAsync(fs, path, true, new MovedProgress(c, progress, onMoved), ct);
        return from < 0 ? -1 : fs.Position - from;
    }

    /// <summary>쓰기가 나아갈 때마다 <see cref="ServerWriteGuard.Moved"/> 도 부른다 (SftpRaw 는 스스로 부른다)</summary>
    private sealed class MovedProgress(SftpClient c, IProgress<Renci.SshNet.UploadFileProgressReport> inner, Action? onMoved) : IProgress<Renci.SshNet.UploadFileProgressReport>
    {
        public void Report(Renci.SshNet.UploadFileProgressReport value)
        {
            ServerWriteGuard.App.Moved(c);
            onMoved?.Invoke();
            inner.Report(value);
        }
    }

    /// <summary>
    /// 바꿔치기가 안 돼 원본에 바로 덮어쓰는 두 번째 전송. 원본을 건드리기 전에(이미 취소됨 · 올릴 내용을 다시 못 열어 거부됨) 실패하면
    /// 원본은 그대로이므로 임시 파일을 지우고 원래 예외를 그대로 던진다. 전송을 시작한 뒤의 실패·취소만 원본이 일부만 덮어써졌을 수 있어
    /// 임시 파일(올릴 내용의 완전한 사본)을 남기고 <see cref="SftpTempKeptException"/>(InnerException = 원래 예외)으로 알린다
    /// </summary>
    /// <param name="originalIntact">이 예외로 끝났을 때 원본이 그대로인가 (되돌렸거나 건드리기 전) — 그러면 임시 파일을 지우고 원래 예외를 던진다</param>
    internal static async Task OverwriteAfterFailedSwapAsync(Func<Stream> open, Func<Stream, Task> upload, Func<Task> removeTemp, string temp, CancellationToken ct,
        Func<Exception, bool>? originalIntact = null)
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
        catch (Exception ex) when (originalIntact?.Invoke(ex) == true)
        {
            await removeTemp();
            throw;
        }
        catch (Exception ex) { throw new SftpTempKeptException(temp, ex is SftpPartialOverwriteException { InnerException: { } cause } ? cause : ex); }
        await removeTemp();
    }
}

/// <summary>
/// 교체 업로드의 두 번째 전송이 실패해 원본이 일부만 덮어써졌을 수 있다 — 올릴 내용의 완전한 사본이 서버의 임시 파일(TempPath)에 남아 있다
/// </summary>
public sealed class SftpTempKeptException : IOException
{
    public string TempPath { get; }

    public SftpTempKeptException(string tempPath, Exception inner)
        : base(L.F("업로드가 중간에 실패해 원래 파일이 비었거나 일부만 덮어써졌을 수 있습니다. 올릴 내용의 완전한 사본이 서버의 {0} 에 남아 있습니다 ({1})", tempPath, inner.Message), inner)
    {
        TempPath = tempPath;
    }
}

/// <summary>원래 파일에 바로 덮어쓰다 멈췄고 원래 내용을 되돌리지도 못했다 — 서버의 파일이 비었거나 일부만 덮어써졌을 수 있다</summary>
public sealed class SftpPartialOverwriteException(string remote, Exception inner)
    : IOException(L.F("업로드가 중간에 멈춰 서버의 원래 파일이 비었거나 일부만 덮어써졌을 수 있습니다: {0} ({1}). 같은 파일을 다시 올리세요.", remote, inner is OperationCanceledException ? L.T("취소") : inner.Message), inner)
{
    public string RemotePath { get; } = remote;
}

/// <summary>limit 바이트를 넘겨 쓰면 IOException 으로 멈추는 쓰기 전용 스트림</summary>
internal sealed class BoundedWriteStream(Stream inner, long limit) : Stream
{
    private long _written;
    private void Count(int n)
    {
        if (_written + n > limit) throw new IOException("limit exceeded");
        _written += n;
    }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) { Count(count); inner.Write(buffer, offset, count); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Count(count); return inner.WriteAsync(buffer, offset, count, cancellationToken); }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Count(buffer.Length); return inner.WriteAsync(buffer, cancellationToken); }
}
