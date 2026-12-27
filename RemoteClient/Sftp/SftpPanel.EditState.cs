using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// 파일 하나 올리기(<see cref="SftpPanel.UploadOneAsync"/>)가 원래 파일에 바로 덮어쓴 기록 — 부르는 쪽이 넘기면 채운다.
/// 실패했을 때 서버의 파일이 그대로인지 · 되돌렸는지 · 내가 자른 채로 남았는지를 예외 종류로 짐작하지 않게
/// </summary>
internal sealed class OverwriteTrace
{
    /// <summary>앞서 멈춘 업로드 때 받아 둔 진짜 원래 내용 — 있으면 서버(잘려 있음)에서 다시 받지 않고, 실패하면 이것으로 되돌린다</summary>
    public byte[]? KnownOriginal { get; init; }
    /// <summary>전송 단계(임시 파일 올리기 · 원래 내용 받기 · 원본에 쓰기)를 시작할 때 그 단계의 바이트 수로 — 시간 제한을 단계마다 새로 재게</summary>
    public Action<long>? OnStage { get; init; }
    /// <summary>원본에 바로 쓰는 중에 한 조각을 서버가 받을 때마다 — 나아가고 있으면 시간 제한으로 끊지 않게 (임시 파일에 올릴 때는 부르지 않는다: 끊겨도 원본은 그대로)</summary>
    public Action? OnMoved { get; init; }
    /// <summary>내용을 다 보냈는데 서버의 닫기 답이 바로 오지 않을 때 (느린 NFS · EFS — 길면 수 분) 한 번. 백그라운드 스레드에서 불린다</summary>
    public Action? OnFinishing { get; init; }
    /// <summary>덮어쓰기 전의 내용 (너무 크거나 못 읽었으면 null)</summary>
    public byte[]? Original { get; set; }
    /// <summary>원본을 잘랐거나 잘랐을 수 있음 — 없던 파일을 만들다 멈췄고 지우지 못한 것도 (그때 <see cref="Original"/> 은 null)</summary>
    public bool Truncated { get; set; }
    /// <summary>실패한 뒤 <see cref="Original"/> 로 되돌리는 데 성공함</summary>
    public bool Restored { get; set; }

    private readonly object _gate = new();
    private bool _stopped, _noReturn;

    /// <summary>
    /// 되돌릴 원래 내용 없이(32MB 넘음 · 읽을 수 없음) 원본을 자르기 직전에 부른다. 이 뒤로 <see cref="Stop"/> 은 멈추지 않는다.
    /// 이미 멈추라고 했으면 예외 — 원본은 그대로다
    /// </summary>
    internal void EnterNoReturn()
    {
        lock (_gate)
        {
            if (_stopped) throw new OperationCanceledException();
            _noReturn = true;
        }
    }

    /// <summary>
    /// 탭 · 앱을 닫거나 요청이 취소돼 이 파일을 멈춘다. 되돌릴 수 없는 덮어쓰기에 들어갔으면 멈추지 않고 false —
    /// 멈추면 서버의 파일이 잘린 채 남으므로 이 파일까지는 끝까지 쓴다
    /// </summary>
    internal bool Stop(System.Threading.CancellationTokenSource file)
    {
        lock (_gate)
        {
            if (_noReturn) return false;
            _stopped = true;
        }
        try { file.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    /// <summary>ct 가 취소되면 이 파일을 <see cref="Stop"/> 한다</summary>
    internal System.Threading.CancellationTokenRegistration StopOn(System.Threading.CancellationToken ct, System.Threading.CancellationTokenSource file) => ct.Register(() => Stop(file));
}

/// <summary>
/// 편집 중인 파일이 서버에 어떤 상태로 있다고 알고 있는가 (UI · 연결 독립).
/// 서버 파일이 바뀌어 있어도 그것이 이 앱이 올리다 멈춘 흔적이면 "다른 사람이 고쳤다"고 보지 않게, 멈춘 업로드의 내용을 기억한다
/// </summary>
internal sealed class EditServerState(DateTime mtimeUtc, long size, string hash)
{
    /// <summary>서버 내용과 견주려고 받아 보는 · 기억하는 최대 크기 (넘으면 견주지 않고 묻는다)</summary>
    internal const long CompareMax = SftpPanel.OverwriteBackupMax;
    /// <summary>기억하는 멈춘 업로드 내용의 전체 크기 — 넘으면 오래된 것부터 버린다 (마지막 하나는 남긴다)</summary>
    internal const long SentMax = CompareMax * 2;

    public DateTime MtimeUtc { get; private set; } = mtimeUtc;
    public long Size { get; private set; } = size;
    /// <summary>서버에 있다고 아는 내용의 해시 (받았거나 올린 것)</summary>
    public string Hash { get; private set; } = hash;
    /// <summary>충돌 창에서 올리지 않기로 한 저장분 — 같은 내용으로 다시 묻지 않는다. 서버에 있는 내용(<see cref="Hash"/>)과는 다르다</summary>
    public string? DeclinedHash { get; private set; }
    /// <summary>내가 원본에 쓰다 멈췄고 되돌리지 못함 — 서버의 파일이 잘려 있을 수 있다</summary>
    public bool Damaged { get; private set; }
    /// <summary>멈춘 덮어쓰기 전의 내용 (있으면)</summary>
    public byte[]? Original { get; private set; }
    private readonly List<(string Hash, byte[] Data)> _sent = [];

    /// <summary>이 PC 의 내용이 서버에 없음 (올리지 않기로 한 것도 포함). 서버 파일이 잘려 있을 수 있으면 원래 내용으로 돌려놓은 저장도 올려야 한다</summary>
    public bool Unsent(string localHash) => Damaged || localHash != Hash;
    /// <summary>올릴 저장분인가 — 올리지 않기로 한 내용은 빼고</summary>
    public bool NeedsUpload(string localHash) => Unsent(localHash) && localHash != DeclinedHash;
    public bool ChangedOnServer(DateTime mtime, long bytes) => mtime != MtimeUtc || bytes != Size;

    /// <summary>바뀐 서버 파일의 내용을 받아 견줘 볼 만한가 — 크기로 보아 내가 올린 것일 수 있을 때만</summary>
    public bool WorthComparing(long remoteSize, long localLength) =>
        remoteSize <= CompareMax &&
        (remoteSize == localLength || Known().Any(k => k.Length == remoteSize) ||
         (Damaged && (remoteSize < localLength || Known().Any(k => k.Length > remoteSize))));

    /// <summary>바뀐 서버 내용이 누구 것인가</summary>
    internal enum Origin
    {
        /// <summary>내가 올린 것이라고 볼 수 없음 — 덮어쓰기 전에 묻는다</summary>
        Foreign,
        /// <summary>내가 올리다 멈춘 것(앞부분) · 결과를 못 들었지만 올라간 앞 저장분 · 되돌린 원래 내용 — 묻지 않고 올린다</summary>
        Mine,
        /// <summary>지금 올리려는 내용과 같음 — 다시 올릴 필요 없음</summary>
        SameAsLocal,
    }

    public Origin Judge(byte[] remote, byte[] local)
    {
        if (remote.AsSpan().SequenceEqual(local)) return Origin.SameAsLocal;
        foreach (var k in Known())
            if (Damaged ? k.AsSpan().StartsWith(remote) : k.AsSpan().SequenceEqual(remote)) return Origin.Mine;
        return Damaged && local.AsSpan().StartsWith(remote) ? Origin.Mine : Origin.Foreign;
    }

    private IEnumerable<byte[]> Known() => Original is { } o ? _sent.Select(s => s.Data).Append(o) : _sent.Select(s => s.Data);

    public void Decline(string localHash) => DeclinedHash = localHash;

    /// <summary>올렸음 (또는 이미 올라가 있음을 확인함)</summary>
    public void Uploaded(DateTime mtime, long bytes, string localHash)
    {
        (MtimeUtc, Size) = (mtime, bytes);
        _sent.Clear();
        Settled(localHash);
    }

    /// <summary>올렸지만 그 뒤의 시각 · 크기를 읽지 못함 — 다음 저장 때 서버 내용이 이것과 같으면 묻지 않는다</summary>
    public void UploadedUnseen(byte[] data, string localHash)
    {
        _sent.Clear();
        Remember(data, localHash);
        Settled(localHash);
    }

    private void Settled(string localHash)
    {
        Hash = localHash;
        DeclinedHash = null;
        Damaged = false;
        Original = null;
    }

    /// <summary>올리다 실패함. 원본을 건드렸는지는 trace 로 안다</summary>
    /// <param name="approved">서버의 파일이 바뀌어 있었고 사용자가 덮어쓰기로 함 — trace.Original 이 그 바뀐 내용이다</param>
    public void Failed(byte[] data, string localHash, OverwriteTrace trace, bool approved)
    {
        Remember(data, localHash);
        if (!trace.Truncated) return;
        // 이미 잘려 있던 파일을 받아 둔 것은 원래 내용이 아니다 — 그것으로 되돌려도 잘린 그대로다
        var genuine = trace.KnownOriginal != null || !Damaged;
        if (genuine || approved) Original = trace.Original;
        Damaged = !trace.Restored || !genuine;
    }

    /// <summary>되돌린 뒤 읽은 서버의 시각 · 크기 — 되돌리기로 바뀐 수정 시각을 다음 저장 때 남이 고친 것으로 보지 않게</summary>
    public void Restored(DateTime mtime, long bytes, string? originalHash)
    {
        (MtimeUtc, Size) = (mtime, bytes);
        if (Damaged) return;
        if (originalHash != null) Hash = originalHash;
        Original = null;
    }

    private void Remember(byte[] data, string localHash)
    {
        if (data.Length > CompareMax) return;
        _sent.RemoveAll(s => s.Hash == localHash);
        _sent.Add((localHash, data));
        while (_sent.Count > 1 && _sent.Sum(s => (long)s.Data.Length) > SentMax) _sent.RemoveAt(0);
    }
}
