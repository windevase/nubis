using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Nubis;

// 패널 아래 상태 줄 — 전송 진행 · 결과 · 잠깐 알림
public partial class SftpPanel
{
    // ===================== 전송 상태 표시 =====================

    /// <summary>상태 줄 표시 번호 — 몇 초 뒤 숨길 때 그 사이 더 새 결과·알림이 떴으면 숨기지 않는다</summary>
    private int _statusSeq;

    /// <summary>전송 시작 시각 (Stopwatch 타임스탬프) — 오래 걸린 전송만 완료 토스트를 띄운다</summary>
    private long _transferStarted;
    /// <summary>이보다 오래 걸린 전송이 끝나면 토스트로도 알린다 (짧은 전송은 아래 상태 줄로 충분)</summary>
    private static readonly TimeSpan ToastAfter = TimeSpan.FromSeconds(3);

    private CancellationToken BeginTransfer(string text, long total)
    {
        _busy = true;
        _statusSeq++;
        _cts = new CancellationTokenSource();
        _transferStarted = Stopwatch.GetTimestamp();
        TransferBar.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Visible;
        TransferProgress.Visibility = Visibility.Visible;
        SetStatusIcon(null);
        TransferText.Text = text;
        TransferText.ToolTip = null;
        TransferProgress.IsIndeterminate = total == 0;
        TransferProgress.Value = 0;
        return _cts.Token;
    }

    /// <summary>
    /// 상태 줄 왼쪽 아이콘: null = 전송 중(동기화 · 강조색), 그 밖에는 결과 종류별 아이콘 · 색.
    /// 붓은 리소스 참조로 — 같은 붓을 매번 새로 만들지 않는다
    /// </summary>
    private void SetStatusIcon(ToastKind? kind)
    {
        var (glyph, brush) = kind switch
        {
            null => ("", "Accent"),               // Sync
            ToastKind.Success => ("", "Success"), // CheckMark
            ToastKind.Warning => ("", "Warning"), // Warning
            ToastKind.Error => ("", "Danger"),    // Error
            _ => ("", "TextSecondary"),           // Info
        };
        TransferIcon.Text = glyph;
        TransferIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void SetProgress(long done, long total)
    {
        TransferProgress.IsIndeterminate = false;
        TransferProgress.Value = total > 0 ? Math.Min(1.0, (double)done / total) : 1;
    }

    /// <param name="result">상태 줄에 남길 결과 문구 (null = 바로 숨김)</param>
    /// <param name="kind">결과 종류 — 상태 줄 아이콘. 실패는 토스트로도, 성공은 오래 걸린 전송만 토스트로도 알린다</param>
    private async void EndTransfer(string? result, ToastKind kind = ToastKind.Info)
    {
        var elapsed = Stopwatch.GetElapsedTime(_transferStarted);
        _busy = false;
        _cts?.Dispose();
        _cts = null;
        CancelButton.Visibility = Visibility.Collapsed;
        TransferProgress.IsIndeterminate = false;
        // 전송 중 sudo 전환에 실패하는 등 미뤄 둔 알림 (SftpPanel.RunAs.cs)
        result = AppendNotice(result, _pendingNotice);
        _pendingNotice = null;
        // 전송 중에 터미널이 이동한 폴더로 — 전송 뒤 새로고침(NavigateAsync(_cwd))보다 나중에 돌아 마지막 이동이 이기게
        if (_pendingFollow is { } follow)
        {
            _pendingFollow = null;
            _ = Dispatcher.InvokeAsync(async () => { if (!_busy && !_closed) await NavigateAsync(follow, fromFollow: true); }, DispatcherPriority.Background);
        }
        var seq = ++_statusSeq;
        if (result == null) { TransferBar.Visibility = Visibility.Collapsed; return; }
        SetStatusIcon(kind);
        TransferText.Text = result;
        TransferText.ToolTip = result;
        TransferProgress.Value = 1;
        // 가득 찬 진행 막대는 성공한 전송에만 — 실패 · 취소 · 안내(편집 중 등)에서 "완료"로 보이지 않게
        TransferProgress.Visibility = kind == ToastKind.Success ? Visibility.Visible : Visibility.Collapsed;
        if (!_closed && (kind is ToastKind.Error or ToastKind.Warning || (kind == ToastKind.Success && elapsed >= ToastAfter)))
            Toast.Show(result, kind, kind == ToastKind.Error ? 6000 : 4000);
        await Task.Delay(6000);
        if (!_busy && seq == _statusSeq) TransferBar.Visibility = Visibility.Collapsed;
    }

    private void OnCancelTransfer(object sender, RoutedEventArgs e)
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;   // 다시 눌러도 '되돌리는 중' 같은 뒤의 문구를 덮지 않게
        TransferText.Text = L.T("취소하는 중...");   // 서버의 답을 기다리느라 바로 끝나지 않을 수 있다. Cancel 이 끝내는 결과 문구를 덮지 않게 먼저
        cts.Cancel();
    }

    /// <summary>
    /// 아래 상태 줄에 잠깐 알림. 전송 중이면 기본은 버리고(진행 표시를 가리지 않게),
    /// keepIfBusy 면 전송이 끝날 때 결과 문구에 붙인다 (자동 업로드 실패처럼 놓치면 안 되는 알림)
    /// </summary>
    /// <param name="kind">알림 종류 — 상태 줄 아이콘. 경고 · 실패는 토스트로도 띄운다 (편집기에서 저장하느라 패널을 안 보고 있을 때도 알게)</param>
    /// <param name="untilReplaced">몇 초 뒤 숨기지 않는다 — 끝나면 반드시 다른 문구로 덮는 '…하는 중' 에만</param>
    private async void ShowStatus(string text, bool keepIfBusy = false, ToastKind kind = ToastKind.Info, bool untilReplaced = false)
    {
        var toast = (kind is ToastKind.Error or ToastKind.Warning) && !_closed;
        if (_busy)
        {
            if (keepIfBusy && !(_pendingNotice?.Contains(text, StringComparison.Ordinal) ?? false))
                _pendingNotice = AppendNotice(_pendingNotice, text);
            if (toast && keepIfBusy) Toast.Show(text, kind, 6000);   // 상태 줄은 진행 표시 중 — 토스트로는 바로 알린다
            return;
        }
        var seq = ++_statusSeq;
        TransferBar.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Collapsed;
        // 알림에는 진행 막대를 보이지 않는다 (가득 찬 막대가 전송 완료처럼 보이지 않게)
        TransferProgress.Visibility = Visibility.Collapsed;
        TransferProgress.IsIndeterminate = false;
        TransferProgress.Value = 1;
        SetStatusIcon(kind);
        if (toast) Toast.Show(text, kind, 6000);
        TransferText.Text = text;
        TransferText.ToolTip = text;
        if (untilReplaced) return;
        await Task.Delay(7000);
        if (!_busy && seq == _statusSeq) TransferBar.Visibility = Visibility.Collapsed;
    }
}
