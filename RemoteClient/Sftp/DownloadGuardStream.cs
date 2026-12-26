using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

/// <summary>
/// 받는 파일이 서버가 알린 크기를 넘어 계속 커질 때 이 PC 디스크를 끝까지 채우지 않게 한다 (작다고 알리고 끝없이 보내는 서버).
/// 알린 크기에서 자르지는 않는다 — 자라는 로그와 크기를 0 으로 알리는 /proc 파일은 그대로 받는다.
/// 넘긴 뒤로는 <see cref="CheckEvery"/> 바이트마다 여유 공간을 보고 <see cref="Reserve"/> 보다 적으면 IOException
/// </summary>
internal sealed class DownloadGuardStream(Stream inner, long announced, Func<long?> freeSpace) : Stream
{
    /// <summary>남겨 둘 디스크 여유 공간</summary>
    internal const long Reserve = 1024L * 1024 * 1024;
    internal const long CheckEvery = 16L * 1024 * 1024;

    private readonly long _announced = Math.Max(0, announced);
    private long _written;
    private long _nextCheck = Math.Max(0, announced) + CheckEvery;

    private void Count(int n)
    {
        _written += n;
        if (_written < _nextCheck) return;
        _nextCheck = _written + CheckEvery;
        if (freeSpace() is { } free && free < Reserve)
            throw new IOException(L.F("서버가 알린 크기({0})를 넘어 계속 보내 이 PC 의 디스크 여유 공간이 부족해져 중단했습니다.", SftpPanel.HumanSize(_announced)));
    }

    /// <summary>폴더가 있는 볼륨의 여유 공간 (알 수 없으면 null). 폴더 경로로 물어 네트워크 경로와 폴더에 마운트한 볼륨도 맞게 본다</summary>
    internal static long? FreeSpace(string dir) =>
        GetDiskFreeSpaceExW(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + "\\", out var available, IntPtr.Zero, IntPtr.Zero)
            ? (long)Math.Min(available, long.MaxValue) : null;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string dir, out ulong available, IntPtr total, IntPtr free);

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

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
