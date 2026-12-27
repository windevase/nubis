using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

// 바꿔치기(posix-rename)가 안 되는 연결 · 파일의 기억 — 임시 파일에 올렸다가 원본에 또 올리는 2배 전송을 되풀이하지 않게
public partial class SftpPanel
{
    /// <summary>
    /// 교체(posix-rename) 실패가 "이 서버는 이 방식을 못 한다"는 뜻인가 — SSH.NET 은 확장이 광고되지 않으면 NotSupportedException,
    /// 서버가 SSH_FX_OP_UNSUPPORTED 로 답하면 메시지에 unsupported 가 든 SshException 을 던진다. 권한 없음·경로 없음·연결 끊김 등은 아니다
    /// </summary>
    internal static bool IsSwapUnsupportedError(Exception ex) => ex switch
    {
        NotSupportedException => true,
        SftpPermissionDeniedException or SftpPathNotFoundException or SshConnectionException or SshOperationTimeoutException => false,
        SftpException { StatusCode: Renci.SshNet.Sftp.StatusCode.OperationUnsupported } => true,
        SshException e => e.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static readonly ConditionalWeakTable<object, object> NoSwapReplace = new();

    /// <summary>한 연결에서 교체가 일반 실패로 거절된 기록 (자기 자신을 잠그고 쓴다)</summary>
    private sealed class SwapFailures
    {
        /// <summary>연달아 실패한 수 — 같은 파일은 한 번만, 링크를 따라간 교체는 세지 않는다</summary>
        public int Run;
        public readonly HashSet<string> RunFiles = new(StringComparer.Ordinal);
        /// <summary>파일마다 실패한 수 — <see cref="SwapGenericFailureLimit"/> 부터는 그 파일만 바로 덮어쓴다</summary>
        public readonly Dictionary<string, int> ByFile = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<object, SwapFailures> SwapGenericFailures = new();

    /// <summary>
    /// 교체가 일반 실패(SSH_FX_FAILURE)로 이만큼 거절되면 "교체 불가"로 기억한다 — 서로 다른 파일이 연달아면 그 연결을, 같은 파일이면 그 파일만
    /// (다른 파일 시스템을 가리키는 링크 · 컨테이너에 하나만 마운트된 파일은 서버가 멀쩡해도 늘 실패한다)
    /// </summary>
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
    /// 교체 실패를 기록한다: 미지원 오류면 바로, 일반 실패면 서로 다른 파일이 연달아 <see cref="SwapGenericFailureLimit"/> 번째에 이 연결을 "교체 불가"로 기억한다.
    /// 그 밖의 오류(권한 없음 등)는 연속 횟수만 끊는다. 연결을 기억했으면 true (파일만 기억한 것은 false)
    /// </summary>
    /// <param name="file">교체하려던 파일 (null 이면 매번 다른 파일로 센다)</param>
    /// <param name="viaLink">링크를 따라간 교체 — 그 파일의 실패로만 센다</param>
    internal static bool RecordSwapFailure(object connection, Exception ex, string? file = null, bool viaLink = false)
    {
        if (IsSwapUnsupportedError(ex)) { MarkSwapReplaceUnsupported(connection); return true; }
        if (!IsGenericSwapFailure(ex)) { RecordSwapSuccess(connection, file); return false; }
        var f = SwapGenericFailures.GetOrCreateValue(connection);
        lock (f)
        {
            if (file != null) f.ByFile[file] = f.ByFile.GetValueOrDefault(file) + 1;
            if (viaLink || (file != null && !f.RunFiles.Add(file))) return false;
            if (++f.Run < SwapGenericFailureLimit) return false;
        }
        MarkSwapReplaceUnsupported(connection);
        return true;
    }

    /// <summary>교체가 성공했거나 일반 실패가 아닌 오류로 끝남 — 연속 횟수와 그 파일의 실패 횟수를 0 으로 (다른 파일의 기억은 그대로)</summary>
    internal static void RecordSwapSuccess(object connection, string? file = null)
    {
        if (!SwapGenericFailures.TryGetValue(connection, out var f)) return;
        lock (f)
        {
            f.Run = 0;
            f.RunFiles.Clear();
            if (file != null) f.ByFile.Remove(file);
        }
    }

    /// <summary>이 연결(SftpClient)에서, 또는 그 연결의 이 파일만 바꿔치기가 안 된다고 확인했는가 — 연결이 사라지면 기억도 사라진다</summary>
    internal static bool IsSwapReplaceUnsupported(object connection, string? file = null)
    {
        if (NoSwapReplace.TryGetValue(connection, out _)) return true;
        if (file == null || !SwapGenericFailures.TryGetValue(connection, out var f)) return false;
        lock (f) return f.ByFile.GetValueOrDefault(file) >= SwapGenericFailureLimit;
    }

    /// <summary>지금 그 이름이 링크인가 (모르면 false)</summary>
    private static bool IsLinkNow(SftpClient c, string path)
    {
        try { return SftpRaw.LStat(c, path).IsSymbolicLink; }
        catch { return false; }
    }

    /// <summary>이 연결에서는 바꿔치기가 안 된다고 기억한다 (다음 덮어쓰기부터 임시 파일을 거치지 않음)</summary>
    internal static void MarkSwapReplaceUnsupported(object connection) => NoSwapReplace.AddOrUpdate(connection, connection);
}
