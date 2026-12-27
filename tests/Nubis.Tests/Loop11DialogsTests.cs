using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>19라운드 a-01 ~ a-03: 승인 창과 겹친 입력 창이 먼저 닫힘 · 다른 프로그램을 쓰는 동안의 실행 잠금 · 막힌 승인 창을 고른 직후의 키</summary>
[Collection("ui-app")]
public class Loop11DialogsTests
{
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();

    /// <summary>다른 프로세스의 창 대신 (어느 프로세스의 것도 아닌 핸들)</summary>
    private static readonly IntPtr OtherApp = new(0x7FFFFFF1);

    private static readonly AuthPromptRequest Otp = new("인증", "", [new AuthPromptField("Verification code:", true)]);

    private static IntPtr H(Window w) => new WindowInteropHelper(w).Handle;

    private static void WithOwner(Clock clock, Action<Window, TextBox> act)
    {
        clock.Now = Environment.TickCount64 - 60_000;   // 이때 뜬 창은 뜬 지 오래된 것으로 (Loop10DialogsTests.WithOtp)
        var search = new TextBox();
        var owner = new Window { Width = 1000, Height = 700, Content = search };
        owner.Show();
        owner.Activate();
        search.Focus();
        Pump();
        try { act(owner, search); }
        finally { owner.Close(); }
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

    private static Button Ok(ApprovalDialog d) => Field<Button>(d, "OkButton");

    /// <summary>실제로 ms 동안 메시지를 처리한다</summary>
    private static void Wait(int ms, Func<bool>? until = null)
    {
        for (var end = Environment.TickCount64 + ms; Environment.TickCount64 < end && until?.Invoke() != true; Pump()) Thread.Sleep(20);
    }

    // ---------- a-01 ----------

    [Theory]
    [InlineData("거부")]
    [InlineData("실행")]
    [InlineData("취소")]
    public void 승인_창에_답하기_전에_입력_창이_스스로_닫히면_메인_창으로_돌아온다(string answer) => Run(clock => WithOwner(clock, (owner, search) =>
    {
        // 돌려줄 창이 없으면 Windows 가 무엇을 앞에 둘지는 PC 상태에 따라 다르다(메인 창일 때도 있다) — 늘 다른 프로그램이 앞으로 나오게 한다
        using var other = new HwndSource(new HwndSourceParameters("다른 프로그램") { Width = 100, Height = 100, WindowStyle = unchecked((int)0x90000000) });
        WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
        {
            Approve(owner, d =>
            {
                Assert.True(d.IsActive);
                otp.Close();   // 서버가 연결을 끊음
                Pump();
                Assert.True(d.IsActive);
                d.Closed += (_, _) => SetActiveWindow(other.Handle);
                if (answer == "거부") Click(Descendants(d).OfType<Button>().First(b => b.IsCancel));
                else if (answer == "실행") Click(Ok(d));
                else d.Close();
            });
            Assert.True(owner.IsActive, "메인 창이 활성 창이 아닙니다");
            Assert.True(search.IsKeyboardFocused);
            Assert.Equal(H(owner), GetFocus());
        });
    }));

    [Fact]
    public void 다른_프로그램을_쓰는_동안_입력_창과_승인_창이_모두_닫히면_메인_창을_앞으로_끌어오지_않는다() => Run(clock => WithOwner(clock, (owner, _) =>
    {
        using var other = new HwndSource(new HwndSourceParameters("다른 프로그램") { Width = 100, Height = 100, WindowStyle = unchecked((int)0x90000000) });
        WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
        {
            Approve(owner, d =>
            {
                SetActiveWindow(other.Handle);
                otp.Close();
                Pump();
                Assert.False(d.IsActive);
                d.Close();
            });
            Assert.False(owner.IsActive);
        });
    }));

    // ---------- a-02 ----------

    [Fact]
    public void 다른_프로그램이_앞에_있으면_입력_창이_앱_안에서_활성이어도_승인_창을_활성화하지_않는다() => Run(clock => WithOwner(clock, (owner, _) =>
    {
        WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
        {
            clock.Sync();
            ApprovalDialog.ForegroundWindow = () => OtherApp;
            Assert.True(otp.IsActive);
            Approve(owner, d => { Assert.False(d.ShowActivated); Assert.False(d.IsActive); d.Close(); });
            // 돌아왔을 때 이어서 칠 수 있게 포커스는 입력 창에 남아 있다
            Assert.True(otp.IsActive);
            Assert.Equal(H(otp), GetFocus());
            otp.Close();
        });
    }));

    [Fact]
    public void 실행_잠금은_승인_창이_화면의_맨_앞에_온_뒤부터_흐른다() => Run(clock => WithOwner(clock, (owner, _) => Approve(owner, d =>
    {
        // 앱 안에서는 활성이지만 Windows 가 전면으로 올리지 않은 상태
        Assert.True(d.IsActive);
        ApprovalDialog.ForegroundWindow = () => OtherApp;
        Wait(2500);
        Assert.True(d.IsActive);
        Assert.False(Ok(d).IsEnabled, "보고 있지 않은 동안 잠금이 풀렸습니다");

        // 창을 앞으로 가져온 그 클릭 — Activated 가 다시 오지 않아도 아직 잠겨 있다가, 기다리면 풀린다
        var front = Environment.TickCount64;
        ApprovalDialog.ForegroundWindow = GetActiveWindow;
        Pump();
        Assert.False(Ok(d).IsEnabled);
        Wait(30_000, () => Ok(d).IsEnabled);
        Assert.True(Ok(d).IsEnabled);
        Assert.True(Environment.TickCount64 - front >= 1400, $"{Environment.TickCount64 - front}ms 만에 풀림");
    })));

    // ---------- a-03 ----------

    [Fact]
    public void 막힌_승인_창을_고르고_바로_친_Esc_는_올라온_호스트_키_창의_답이_되지_않는다() => Run(clock => WithOwner(clock, (owner, _) => Approve(owner, approval =>
    {
        var answer = WithDialog<MessageDialog, MessageBoxResult>(
            () => Dialog.AskUnprompted(owner, "처음 보는 서버입니다", "호스트 키 확인", MessageBoxImage.Question), key =>
        {
            clock.Sync();
            SetActiveWindow(H(approval));   // 작업 표시줄 단추 · Alt+Tab
            Pump();
            Assert.True(key.IsActive);
            clock.Now += 30;
            Assert.True(Press(key, System.Windows.Input.Key.Escape), "호스트 키 창이 Esc 를 받았습니다");
            Assert.True(key.IsVisible);
            // 창을 보고 나서 누른 것은 그대로 받는다
            clock.Now += TypingGuard.QuietMs;
            Assert.False(Press(key, System.Windows.Input.Key.Escape));
            Click(Field<Button>(key, "PrimaryButton"));
        });
        Assert.Equal(MessageBoxResult.Yes, answer);
    })));

    [Fact]
    public void 승인_창에_답하고_돌아온_입력_창은_이어_친_글자를_바로_받는다() => Run(clock => WithOwner(clock, (owner, _) =>
        WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
        {
            clock.Sync();
            Approve(owner, d => d.Close());
            Assert.True(otp.IsActive);
            Assert.False(Press(otp, System.Windows.Input.Key.D3));
            otp.Close();
        })));
}
