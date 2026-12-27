using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>17라운드 a-01 · a-02: 계정 · OTP · 호스트 키 창과 Claude 승인 창이 겹쳤을 때 키보드는 늘 지금 답할 수 있는 창에 있다</summary>
[Collection("ui-app")]
public class Loop10DialogsTests
{
    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    private static readonly AuthPromptRequest Otp = new("인증", "", [new AuthPromptField("Verification code:", true)]);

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

    /// <summary>
    /// 사용자가 창을 골라 활성이 된 상태를 만든다. Window.Activate(SetForegroundWindow)는 포그라운드 잠금에 걸리면 아무 일도 하지 않아 PC 상태에 따라 결과가 다르다 —
    /// SetActiveWindow 는 같은 스레드의 창이면 늘 된다
    /// </summary>
    private static void Pick(IntPtr h)
    {
        SetActiveWindow(h);
        Assert.Equal(h, GetActiveWindow());
    }

    /// <summary>실제로 포커스를 가진 창에 키를 넣는다 (사용자가 이어서 친 키가 가는 곳)</summary>
    private static void TypeToFocus(params int[] keys)
    {
        var focus = GetFocus();
        Assert.NotEqual(IntPtr.Zero, focus);
        foreach (var vk in keys)
        {
            Assert.True(PostMessage(focus, 0x100, vk, 0x00010001));
            Assert.True(PostMessage(focus, 0x101, vk, unchecked((nint)0xC0010001)));
        }
        Pump();
    }

    private static bool Approve(Window owner, Action<ApprovalDialog> act)
    {
        Exception? error = null;
        var ok = ApprovalDialog.Ask(owner, "서버에서 명령 실행", "설명", ["web-01 (10.0.0.5)"], "ls", "run_command", 0, d =>
            d.ContentRendered += (_, _) => d.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try { act(d); }
                catch (Exception ex) { error = ex; }
                finally { if (d.IsVisible) d.Close(); }
            }));
        Pump();
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return ok;
    }

    /// <summary>메인 창(글자 칸에 포커스)에 OTP 창을 띄우고, 입력을 받기 시작한 뒤 act 를 부른다</summary>
    private static void WithOtp(Clock clock, Action<Window, TextBox, AuthPromptDialog, PasswordBox> act)
    {
        // 창이 뜬 지 오래 — 창이 뜰 때 치던 글자로 보지 않게. 띄운 뒤 시계만 앞으로 돌리면 안 된다: 키 메시지의 시각은 실제 시계라
        // 창을 띄운 지 실제로 SubmitGuardMs 가 안 지났으면(빠를 때) 글자를 모두 버린다
        clock.Now = Environment.TickCount64 - 60_000;
        var search = new TextBox();
        var owner = new Window { Width = 1000, Height = 700, Content = search };
        owner.Show();
        owner.Activate();
        search.Focus();
        Pump();
        try
        {
            WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
            {
                clock.Sync();
                var box = Descendants(otp).OfType<PasswordBox>().Single();
                Pump();
                Assert.True(box.IsKeyboardFocused);
                act(owner, search, otp, box);
                otp.Close();
            });
        }
        finally { owner.Close(); }
    }

    private static void AssertTypingGoesToOtp(TextBox search, AuthPromptDialog otp, PasswordBox box)
    {
        Assert.True(otp.IsActive, "입력 창이 활성 창이 아닙니다");
        Assert.True(box.IsKeyboardFocused);
        var guard = Field<TypingGuard>(otp, "_guard");
        var locked = guard.Locked;
        TypeToFocus('3', '4', '5');
        Assert.Equal("", search.Text);
        Assert.True(box.Password.Length == 3, $"입력 창에 {box.Password.Length}글자 (Locked={guard.Locked}, 치기 전 {locked}, Dropped={guard.Dropped}, " +
            $"마지막 입력 {TypingActivity.Now() - TypingActivity.Last}ms 전)");
        box.Clear();
    }

    [Fact]
    public void 입력_창_위에_뜬_승인_창이_닫히면_이어_친_글자는_입력_창으로_간다() => Run(clock => WithOtp(clock, (owner, search, otp, box) =>
    {
        // 거부(Esc) · 실행 · Claude 의 취소(Close)
        Assert.False(Approve(owner, d => { Assert.True(d.IsActive); TypeToFocus(0x1B); Assert.False(d.IsVisible); }));
        AssertTypingGoesToOtp(search, otp, box);

        Assert.True(Approve(owner, d => Click(Field<Button>(d, "OkButton"))));
        AssertTypingGoesToOtp(search, otp, box);

        Assert.False(Approve(owner, d => d.Close()));
        AssertTypingGoesToOtp(search, otp, box);
    }));

    [Fact]
    public void 다른_프로그램을_쓰는_동안_뜬_승인_창에_답해도_입력_창으로_돌아온다() => Run(clock => WithOtp(clock, (owner, search, otp, box) =>
    {
        // 앱의 창이 아닌 창이 활성 — 승인 창은 활성화하지 않고 뜬다
        var other = new HwndSource(new HwndSourceParameters("다른 프로그램") { Width = 100, Height = 100, WindowStyle = unchecked((int)0x90000000) });
        Pick(other.Handle);
        Pump();
        Assert.False(otp.IsActive);
        Approve(owner, d =>
        {
            Assert.False(d.IsActive);
            Pick(H(d));
            other.Dispose();
            Pump();
            Assert.True(d.IsActive);
        });
        AssertTypingGoesToOtp(search, otp, box);
    }));

    [Fact]
    public void 다른_프로그램을_쓰는_동안_승인_창이_취소로_닫히면_입력_창을_앞으로_끌어오지_않는다() => Run(clock => WithOtp(clock, (owner, search, otp, box) =>
    {
        using var other = new HwndSource(new HwndSourceParameters("다른 프로그램") { Width = 100, Height = 100, WindowStyle = unchecked((int)0x90000000) });
        Pick(other.Handle);
        Pump();
        Approve(owner, d => { Assert.False(d.IsActive); d.Close(); });
        Assert.False(otp.IsActive);
        Assert.False(owner.IsActive);
    }));

    [Fact]
    public void 입력_창이_없으면_승인_창이_닫힌_뒤_메인_창의_원래_칸으로_돌아간다() => Run(clock =>
    {
        clock.Sync();
        var search = new TextBox();
        var owner = new Window { Width = 1000, Height = 700, Content = search };
        owner.Show();
        owner.Activate();
        search.Focus();
        Pump();
        try
        {
            Approve(owner, d => d.Close());
            Assert.True(owner.IsActive);
            Assert.True(IsWindowEnabled(H(owner)));
            Assert.True(search.IsKeyboardFocused);
        }
        finally { owner.Close(); }
    });

    [Fact]
    public void 입력_창이_떠_있을_때_승인_창을_앞으로_골라도_입력_창이_위에서_키를_받는다() => Run(clock =>
    {
        clock.Sync();
        var owner = new Window { Width = 1000, Height = 700 };
        owner.Show();
        owner.Activate();
        Pump();
        try
        {
            Approve(owner, approval =>
            {
                WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
                {
                    Pick(H(approval));   // 작업 표시줄 단추 · Alt+Tab 으로 승인 창을 고름
                    Assert.True(approval.IsActive);
                    Assert.True(IsAbove(approval, otp));
                    Pump();
                    Assert.True(IsAbove(otp, approval), "입력 창이 승인 창 뒤에 있습니다");
                    Assert.True(otp.IsActive);
                    otp.Close();
                });
                Pump();
                Assert.True(approval.IsActive);
                Assert.True(approval.Topmost);
            });
        }
        finally { owner.Close(); }
    });
}
