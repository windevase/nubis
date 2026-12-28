using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Nubis;

public partial class MainWindow
{
    // =================== MCP 승인 창 (요청 취소 반영) ===================

    /// <summary>
    /// ApprovalDialog.Ask + Claude 요청 취소 처리. UI 스레드에서 호출.
    /// Claude 에서 Esc 등으로 요청을 취소하면(notifications/cancelled) 열려 있는 이 승인 창을 거부로 닫고,
    /// 승인 직후라도 취소됐으면 실행하지 않는다 — 취소된 요청이 나중에 승인돼 명령·입력·전송이 실행되는 일을 막는다.
    /// 취소면 감사 로그를 남기고 McpToolException, 아니면 승인 여부를 돌려준다 (승인·거부 감사 로그는 호출한 쪽이 남긴다).
    /// 승인 창은 한 번에 하나만 띄운다 (_approvalGate): 다른 요청의 승인 창이 열려 있으면 그 창이 닫힐 때까지 비동기로 기다린다.
    /// 예전에는 두 번째 요청의 모달 창이 첫 창 위에 겹쳐 떠(중첩 메시지 루프), 첫 창을 승인해도 두 번째 창에 답할 때까지 실행되지 않았다.
    /// 기다리는 중에도 요청 취소를 반영한다.
    /// auditCommand · auditTargets: 취소를 감사 로그에 남길 때 command · targets 대신 쓸 문구 — 거부 때의 로그 줄과 같은 값을 넘긴다
    /// (승인 창에는 번역된 문구 · 파일 내용 · 비밀 값이 보이지만 로그는 한국어 원문이고 내용 · 비밀을 남기지 않는다). 창과 로그가 같으면 생략.
    /// </summary>
    private async Task<bool> AskApprovalAsync(string tool, string title, string description, IReadOnlyList<string> targets, string command,
        string? auditCommand = null, IReadOnlyList<string>? auditTargets = null)
    {
        void Cancelled(bool approved) => ThrowCancelled(tool, auditTargets ?? targets, auditCommand ?? command, approved);
        var ct = McpRequest.Token;
        if (ct.IsCancellationRequested) Cancelled(false);
        // 게이트를 기다리는 요청 수 — 열려 있는 승인 창에 "N건 더 있음" 으로 보여 준다
        SetApprovalWaiting(+1);
        try { await _approvalGate.WaitAsync(ct); }
        catch (OperationCanceledException) { SetApprovalWaiting(-1); Cancelled(false); }
        SetApprovalWaiting(-1);
        // Claude 가 RDP 에 입력하는 중이면 그 입력이 끝난 뒤 승인 창을 띄운다 — 입력 중에 모달 창이 뜨면 RDP 포커스를 빼앗아 남은 입력이 버려지고,
        // 사용자가 승인 창에 누른 키는 입력 중 키 차단에 막히며 Esc 가 엉뚱한 입력을 멈춘다. 창이 떠 있는 동안에는 새 RDP 입력도 기다린다.
        // (RDP 입력·캡처는 이 잠금을 쥔 채 승인을 묻지 않으므로 교착은 없다)
        try { await _rdpInputSection.WaitAsync(ct); }
        catch (OperationCanceledException) { _approvalGate.Release(); Cancelled(false); }
        try { return ShowApproval(tool, title, description, targets, command, Cancelled, ct); }
        finally { _rdpInputSection.Release(); _approvalGate.Release(); }
    }

    /// <summary>승인 창을 한 번에 하나만 띄우기 위한 게이트 (UI 스레드에서만 사용)</summary>
    private readonly SemaphoreSlim _approvalGate = new(1, 1);

    // 게이트를 기다리는 승인 요청 수 · 지금 열려 있는 승인 창 (UI 스레드에서만 사용)
    private int _approvalWaiting;
    private ApprovalDialog? _openApproval;

    private void SetApprovalWaiting(int delta)
    {
        _approvalWaiting = Math.Max(0, _approvalWaiting + delta);
        try { _openApproval?.SetWaiting(_approvalWaiting); } catch (InvalidOperationException) { }
    }

    private bool ShowApproval(string tool, string title, string description, IReadOnlyList<string> targets, string command,
        Action<bool> cancelled, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) cancelled(false);

        // Ask 가 창을 만들면(표시 전) opened 콜백으로 이번 창을 받아 둔다 — 취소 때 이 창만 거부로 닫는다
        ApprovalDialog? mine = null;
        using var reg = ct.CanBeCanceled
            ? ct.Register(() => Dispatcher.InvokeAsync(() => { try { mine?.Close(); } catch (InvalidOperationException) { } }))
            : default;

        bool ok;
        try
        {
            ok = ApprovalDialog.Ask(this, title, description, targets, command, tool, _approvalWaiting, d =>
            {
                mine = d;
                _openApproval = d;
                // 창을 만드는 사이에 취소됐으면 (Register 콜백이 mine 이 null 일 때 돌았을 수 있음) 뜨자마자 닫는다
                if (ct.IsCancellationRequested) d.Loaded += (_, _) => { try { d.Close(); } catch (InvalidOperationException) { } };
            });
        }
        finally
        {
            if (_openApproval == mine) _openApproval = null;
        }
        if (ct.IsCancellationRequested) cancelled(ok);
        return ok;
    }

    private static void ThrowCancelled(string tool, IReadOnlyList<string> targets, string command, bool approved)
    {
        AuditLog.Write(tool, targets, command, approved ? "승인했으나 요청이 취소되어 실행 안 함" : "요청 취소");
        throw new McpToolException("Claude 쪽에서 요청이 취소되어 실행하지 않았습니다.");
    }

    /// <summary>
    /// 취소 토큰을 보는 스트림 래퍼 — SFTP 업로드·다운로드가 파일 하나를 읽고 쓰는 도중에도 요청 취소로 멈추게 한다.
    /// SSH.NET 의 UploadFile/DownloadFile 은 호출한 스레드에서 이 스트림을 읽고 쓰므로 예외가 그대로 호출자에게 온다.
    /// </summary>
    private sealed class CancellableStream(Stream inner, CancellationToken ct) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);

        public override int Read(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            return inner.Read(buffer, offset, count);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            inner.Write(buffer, offset, count);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
