using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>16라운드 a-01: Claude 승인 창이 떠 있는 동안 뜬 계정 · OTP · 호스트 키 창은 승인 창보다 위에 보이고, 닫히면 승인 창이 다시 맨 위가 된다</summary>
[Collection("ui-app")]
public class Loop9DialogsTests
{
    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private static IntPtr H(Window w) => new WindowInteropHelper(w).Handle;

    private static bool IsAbove(Window upper, Window lower)
    {
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2 /* GW_HWNDNEXT */))
        {
            if (h == H(upper)) return true;
            if (h == H(lower)) return false;
        }
        throw new InvalidOperationException("창을 찾지 못했습니다");
    }

    /// <summary>창 스타일의 실제 값 (WS_EX_TOPMOST) — WPF 속성만 바뀌고 창은 그대로인 경우를 놓치지 않게</summary>
    private static bool IsTopmost(Window w) => (GetWindowLong(H(w), -20) & 8) != 0;

    /// <summary>승인 창을 띄우고 그 안(중첩 메시지 루프)에서 act 를 부른 뒤 닫는다</summary>
    private static void WithApproval(Action<Window, ApprovalDialog> act)
    {
        var owner = new Window { Width = 1000, Height = 700 };
        owner.Show();
        owner.Activate();
        Pump();
        Exception? error = null;
        var acted = false;
        try
        {
            var ok = ApprovalDialog.Ask(owner, "서버에서 명령 실행", "설명", ["web-01 (10.0.0.5)"], "ls", "run_command", 0, d =>
                d.ContentRendered += (_, _) => d.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    try { Assert.True(IsTopmost(d)); act(owner, d); acted = true; }
                    catch (Exception ex) { error = ex; }
                    finally { d.Close(); }
                }));
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            Assert.True(acted);
            Assert.False(ok);
        }
        finally { owner.Close(); }
    }

    private static void AssertRestored(ApprovalDialog approval)
    {
        Pump();
        Assert.True(IsWindowEnabled(H(approval)));
        Assert.True(IsTopmost(approval));
    }

    private static Action<Window> SeenThenClose(ApprovalDialog approval) => w =>
    {
        Assert.True(IsAbove(w, approval), "입력 창이 승인 창 뒤에 있습니다");
        Assert.False(IsTopmost(approval));
        w.Close();
    };

    [Fact]
    public void 승인_창_위로_입력_창이_연달아_떠도_모두_보이고_닫히면_승인_창이_맨_위로_돌아온다() => Run(_ => WithApproval((owner, approval) =>
    {
        Assert.Null(WithDialog<CredentialDialog, (string, string, bool)?>(() => CredentialDialog.Ask(owner, "db-01", "root", true), SeenThenClose(approval)));
        AssertRestored(approval);

        var otp = new AuthPromptRequest("인증", "", [new AuthPromptField("Verification code:", true)]);
        Assert.Null(WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", otp), SeenThenClose(approval)));
        AssertRestored(approval);

        // 보고 닫은 호스트 키 창은 그대로 "아니요" — 거부로 기록된다
        var key = WithDialog<MessageDialog, MessageBoxResult>(
            () => Dialog.AskUnprompted(owner, "신뢰할까요?", "처음 접속하는 서버입니다", MessageBoxImage.Question, "ssh-ed25519 SHA256:abc"), SeenThenClose(approval));
        Assert.Equal(MessageBoxResult.No, key);
        Assert.True(SshSessionView.ShouldRecordRejectedHostKey(key == MessageBoxResult.Yes, null));
        AssertRestored(approval);
    }));

    [Fact]
    public void 입력_창_위에_다른_창이_겹쳤다_닫혀도_바깥_창이_닫힐_때까지_승인_창은_내려가_있다() => Run(_ => WithApproval((owner, approval) =>
    {
        WithDialog<CredentialDialog, (string, string, bool)?>(() => CredentialDialog.Ask(owner, "db-01", "root"), outer =>
        {
            var inner = new Window { Owner = outer, Content = "시험", Width = 200, Height = 100 };
            inner.ContentRendered += (_, _) => inner.Close();
            inner.ShowDialog();
            Pump();
            SeenThenClose(approval)(outer);
        });
        AssertRestored(approval);
    }));

    [Fact]
    public void 입력_창을_띄우다_예외가_나도_승인_창이_맨_위로_돌아온다() => Run(_ => WithApproval((owner, approval) =>
    {
        var lowered = false;
        var broken = new Window { Owner = owner, Content = "시험", Width = 200, Height = 100 };
        broken.SourceInitialized += (_, _) => { lowered = !IsTopmost(approval); throw new InvalidOperationException("시험"); };
        Assert.Throws<InvalidOperationException>(() => broken.ShowDialog());
        Assert.True(lowered);
        AssertRestored(approval);
    }));

    [Fact]
    public void 활성화되지_못하고_승인_창_아래에_뜬_창도_위로_온다() => Run(_ => WithApproval((owner, approval) =>
    {
        // 다른 프로그램을 쓰는 중이면 Windows 가 새 창의 활성화를 막아 승인 창 아래에 남을 수 있다 — 같은 순서를 만들어 둔다
        var w = new Window { Owner = owner, Content = "시험", Width = 200, Height = 100, ShowActivated = false };
        var above = false;
        w.Loaded += (_, _) => w.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => SetWindowPos(H(approval), IntPtr.Zero, 0, 0, 0, 0, 0x13));
        w.ContentRendered += (_, _) => w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => { above = IsAbove(w, approval); w.Close(); });
        w.ShowDialog();
        Assert.True(above);
        AssertRestored(approval);
    }));

    [Fact]
    public void Claude_가_요청을_취소해_승인_창이_닫혀도_호스트_키_창은_남아_답을_받는다() => Run(_ => WithApproval((owner, approval) =>
    {
        var r = WithDialog<MessageDialog, MessageBoxResult>(
            () => Dialog.AskUnprompted(owner, "신뢰할까요?", "처음 접속하는 서버입니다", MessageBoxImage.Question), w =>
            {
                Assert.True(IsAbove(w, approval));
                approval.Close();
                Pump();
                Assert.True(w.IsVisible);
                Field<System.Windows.Controls.Button>(w, "PrimaryButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            });
        Assert.Equal(MessageBoxResult.Yes, r);
    }));
}
