using System;
using System.Collections.Generic;
using System.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Nubis;

/// <summary>
/// 원격 폴더 목록을 정한 수까지만 읽는다. SftpClient.ListDirectory 는 서버가 "끝" 이라고 할 때까지 모두 메모리에 모으므로
/// 항목이 끝없이 이어지는 폴더(악성 서버)·수십만 개 폴더에서 메모리가 고갈되고 요청 취소도 듣지 않는다.
/// 백그라운드 스레드에서만 부른다 (동기 대기). 응답 하나하나의 제한 시간은 SftpClient.OperationTimeout 그대로
/// </summary>
public static class SftpListing
{
    /// <summary>"." · ".." 를 뺀 항목을 max 개까지. more = 더 있어서 멈췄는가</summary>
    public static List<ISftpFile> Read(SftpClient c, string path, int max, CancellationToken ct, out bool more) =>
        Take(c.ListDirectoryAsync(path, ct), f => f.Name is not "." and not "..", max, ct, out more);

    /// <summary>비동기 목록에서 keep 인 것을 max 개까지 모으고, 하나라도 더 있으면 more = true 로 멈춘다 (나머지는 읽지 않음)</summary>
    internal static List<T> Take<T>(IAsyncEnumerable<T> source, Func<T, bool> keep, int max, CancellationToken ct, out bool more)
    {
        more = false;
        var list = new List<T>();
        var e = source.GetAsyncEnumerator(ct);
        try
        {
            while (e.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                ct.ThrowIfCancellationRequested();
                if (!keep(e.Current)) continue;
                if (list.Count >= max) { more = true; break; }
                list.Add(e.Current);
            }
        }
        finally { e.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        return list;
    }
}
