using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Renci.SshNet.Common;

namespace Nubis;

/// <summary>
/// MCP 도구 실행 하나의 감사 기록 — 시작 한 줄과 끝(성공 · 취소 · 시간 초과 · 실패) 한 줄이 모두 같은 승인 방법으로 시작하게 한다.
/// 도구마다 문구를 따로 적으면 자동 승인한 것을 "승인" 으로 적거나, 승인만 남고 실패가 남지 않는 경로가 생긴다.
/// 실행 단계가 있는 새 도구는 <see cref="AuditLog"/> 를 직접 부르지 말고 이것을 쓴다. run_command 는 같은 형식을 직접 적고,
/// open_session · connect_hosts · test_connection 도 <see cref="AuditLog"/> 를 직접 부른다
/// </summary>
internal sealed class McpAudit(string tool, IReadOnlyList<string> targets, string command, bool autoApproved)
{
    /// <summary>사용자가 승인 창에서 거부함</summary>
    public void Denied() => AuditLog.Write(tool, targets, command, "거부");

    /// <summary>승인 방법을 앞에 붙여 한 줄 ("승인·…" / "자동 승인(읽기 전용)·…")</summary>
    public void Write(string outcome) => AuditLog.Write(tool, targets, command, $"{McpHelpers.ApprovalForAudit(autoApproved)}·{outcome}");

    /// <summary>실행 직전의 재확인에서 멈춤 (대상이 바뀜 · 탭이 닫힘). 자동 승인이면 "승인 후" 라고 적지 않는다</summary>
    public void Stopped(string why) =>
        AuditLog.Write(tool, targets, command, autoApproved ? $"{McpHelpers.ApprovalForAudit(true)}·실행 안 함 ({why})" : $"승인 후 취소 ({why})");

    /// <summary>실행하다 끝난 까닭 한 줄. progress 는 그때까지 한 일 ("파일 3개 받음")</summary>
    public void Failed(Exception ex, string? progress = null) =>
        Write(EndText(ex, McpRequest.Token.IsCancellationRequested) + (string.IsNullOrEmpty(progress) ? "" : $" ({progress})") + ": " + ex.Message);

    /// <summary>예외 → 끝난 까닭. SFTP 오류는 McpToolException 으로 바뀌어 오므로 원래 예외(InnerException)도 본다</summary>
    internal static string EndText(Exception ex, bool cancelled) =>
        cancelled || ex is OperationCanceledException ? "요청 취소로 중단"
        : (ex as McpToolException)?.InnerException is SshOperationTimeoutException || ex is SshOperationTimeoutException or TimeoutException ? "시간 초과"
        : "실패";

    /// <summary>실행하고 끝을 한 줄 남긴다 — 어떤 예외로 끝나도 남는다 (예외는 그대로 올린다). 시작 줄은 부르는 쪽이 먼저 남긴다</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> work, Func<T, string> done)
    {
        T result;
        try { result = await work(); }
        catch (Exception ex)
        {
            Failed(ex);
            throw;
        }
        Write(done(result));
        return result;
    }
}
