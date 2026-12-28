using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>
/// 21라운드 a-01 · a-02: 승인 창이 닫힌 뒤 키보드가 가는 곳의 상태표(ApprovalFocus) — 창이 뜰 때 사용자가 있던 곳 × 입력 창 × 닫는 법 × 잇달아 뜨는 승인 창.
/// "다른 프로그램" 은 앱의 창이 아닌 창(<see cref="Other"/>)으로 대신한다 — 따로 만든 데스크톱에는 전면 창도 다른 프로그램도 없다
/// </summary>
[Collection("ui-app")]
public class Loop12DialogsTests
{
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr h, IntPtr parent);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr h, bool enable);

    private static readonly IntPtr OtherApp = new(0x7FFFFFF1);
    private static readonly AuthPromptRequest Otp = new("인증", "", [new AuthPromptField("Verification code:", true)]);

    private static IntPtr H(Window w) => new WindowInteropHelper(w).Handle;

    /// <summary>다른 프로그램의 창. 이 창이 활성이면(또는 <see cref="InFront"/> 이면) 전면이 다른 프로세스의 것으로 보인다</summary>
    private sealed class Other : IDisposable
    {
        private readonly HwndSource _w = new(new HwndSourceParameters("다른 프로그램") { Width = 100, Height = 100, WindowStyle = unchecked((int)0x90000000) });

        public Other() => ApprovalFocus.ForegroundWindow = () => InFront || Active ? OtherApp : GetActiveWindow();

        /// <summary>앱의 창이 스레드 안에서 활성이어도 전면은 다른 프로그램</summary>
        public bool InFront;
        public IntPtr Handle => _w.Handle;
        public bool Active => GetActiveWindow() == _w.Handle;
        public void Pick() { SetActiveWindow(_w.Handle); Pump(); Assert.True(Active); }
        /// <summary>
        /// window 를 쓰다가 그 창이 사라지면 이 창이 앞으로 나온다 — 실제 데스크톱에서 Windows 가 하는 일이지만 화면에 없는 데스크톱에서는 숨긴 창이 그대로 활성으로 남는다.
        /// 모달 창이 이 창을 막지도 못하게 한다 (정말 다른 프로그램의 창처럼)
        /// </summary>
        public void Behind(Window window)
        {
            EnableWindow(_w.Handle, true);
            HwndSource.FromHwnd(H(window))!.AddHook((IntPtr h, int msg, IntPtr _, IntPtr pos, ref bool _) =>
            {
                if (msg == 0x0047 /* WM_WINDOWPOSCHANGED */ && (Marshal.ReadInt32(pos, 32) & 0x0080 /* SWP_HIDEWINDOW */) != 0 && GetActiveWindow() == h) SetActiveWindow(_w.Handle);
                return IntPtr.Zero;
            });
        }
        public void Dispose() => _w.Dispose();
    }

    private static void Ask(Window owner, Other other, Action<ApprovalDialog> act)
    {
        Exception? error = null;
        ApprovalDialog.Ask(owner, "서버에서 명령 실행", "설명", ["web-01 (10.0.0.5)"], "ls", "run_command", 0, d =>
            d.ContentRendered += (_, _) => d.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try { other.Behind(d); act(d); }
                catch (Exception ex) { error = ex; }
                finally { if (d.IsVisible) d.Close(); }
            }));
        Pump();
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    // ---------- 표 전체 ----------

    public static IEnumerable<object[]> Table() =>
        from at in new[] { "메인", "다른 앱", "다른 앱(메인이 스레드 활성)" }
        from input in new[] { "없음", "아래에 남음", "아래에서 닫힘", "위에 떠 있음" }
        from how in input == "위에 떠 있음" ? new[] { "취소" } : new[] { "거부", "실행", "취소" }
        select new object[] { at, input, how };

    // ---------- 앱의 WPF 가 아닌 창 (RDP 전체 화면) ----------

    /// <summary>
    /// 23라운드 a-01: RDP 컨트롤의 전체 화면 창(UIMainClass)은 이 프로세스의 것이지만 WPF 창 목록에 없다. 답한 뒤 그 창으로 돌아가야 하고 뒤에 있던 다른 프로그램이 덮으면 안 된다
    /// </summary>
    [Theory]
    [InlineData("없음", "거부")]
    [InlineData("없음", "실행")]
    [InlineData("없음", "취소")]
    [InlineData("위에 떠 있음", "취소")]
    public void RDP_전체_화면에서_답하면_전체_화면으로_돌아간다(string input, string how) => Run(clock => WithOwner(clock, (owner, other) =>
    {
        using var full = new HwndSource(new HwndSourceParameters("전체 화면") { Width = 1200, Height = 800, WindowStyle = unchecked((int)0x90000000) });
        for (var i = 0; i < 2; i++)   // 잇달아 온 승인 요청도 같다
        {
            SetActiveWindow(full.Handle);
            Pump();
            Assert.False(owner.IsActive);
            Ask(owner, other, d =>
            {
                Assert.False(d.ShowActivated);   // 원격 화면에 치던 키를 빼앗지 않는다
                Assert.Equal(full.Handle, GetActiveWindow());
                Assert.True(Above(full.Handle, H(owner)), "메인 창이 전체 화면을 덮었습니다");
                if (input == "위에 떠 있음")
                {
                    SetActiveWindow(H(d));
                    WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
                    {
                        other.Behind(otp);
                        SetActiveWindow(H(otp));
                        d.Close();
                        Pump();
                        otp.Close();
                    });
                    return;
                }
                if (how != "취소") SetActiveWindow(H(d));
                Pump();
                if (how == "거부") Click(Descendants(d).OfType<Button>().First(b => b.IsCancel));
                else if (how == "실행") Click(Field<Button>(d, "OkButton"));
                else d.Close();
            });
            Assert.False(other.Active, "뒤에 있던 다른 프로그램이 앞으로 나왔습니다");
            Assert.Equal(full.Handle, GetActiveWindow());
            Assert.True(Above(full.Handle, H(owner)), "메인 창이 전체 화면을 덮었습니다");
        }
    }, _ => { }));

    [Fact]
    public void 승인_창이_떠_있는_동안_전체_화면이_끝났으면_메인_창으로_간다() => Run(clock => WithOwner(clock, (owner, other) =>
    {
        var full = new HwndSource(new HwndSourceParameters("전체 화면") { Width = 1200, Height = 800, WindowStyle = unchecked((int)0x90000000) });
        SetActiveWindow(full.Handle);
        Pump();
        Ask(owner, other, d =>
        {
            SetActiveWindow(H(d));
            full.Dispose();
            Pump();
            Click(Descendants(d).OfType<Button>().First(b => b.IsCancel));
        });
        Assert.False(other.Active, "뒤에 있던 다른 프로그램이 앞으로 나왔습니다");
        Assert.True(owner.IsActive);
    }, _ => { }));

    /// <summary>루프14 a-01: 연결을 유지한 채 전체 화면만 끝나면 RDP 컨트롤은 그 창을 없애지 않고 메인 창의 자식으로 넣는다 (보이고 막혀 있지 않지만 활성화할 수 없다)</summary>
    [Theory]
    [InlineData("거부")]
    [InlineData("실행")]
    public void 전체_화면만_끝나_그_창이_메인_창의_자식이_되어도_메인_창으로_간다(string how) => Run(clock => WithOwner(clock, (owner, other) =>
    {
        using var full = new HwndSource(new HwndSourceParameters("전체 화면") { Width = 1200, Height = 800, WindowStyle = unchecked((int)0x90000000) });
        SetActiveWindow(full.Handle);
        Pump();
        Ask(owner, other, d =>
        {
            SetActiveWindow(H(d));
            SetWindowLong(full.Handle, -16 /* GWL_STYLE */, 0x50000000 /* WS_CHILD | WS_VISIBLE */);
            SetParent(full.Handle, H(owner));
            Pump();
            Assert.True(d.IsActive);
            Click(how == "거부" ? Descendants(d).OfType<Button>().First(b => b.IsCancel) : Field<Button>(d, "OkButton"));
        });
        Assert.False(other.Active, "뒤에 있던 다른 프로그램이 앞으로 나왔습니다");
        Assert.True(owner.IsActive);
        Assert.NotEqual(IntPtr.Zero, GetFocus());
    }, _ => { }));

    [Theory]
    [MemberData(nameof(Table))]
    public void 승인_창이_닫히면_키보드는_사용자가_있던_곳으로_간다(string at, string input, string how) => Run(clock =>
    {
        clock.Now = Environment.TickCount64 - 60_000;   // 이때 뜬 창은 뜬 지 오래된 것으로 (Loop10DialogsTests.WithOtp)
        var here = at == "메인";
        var search = new TextBox();
        var owner = new Window { Width = 1000, Height = 700, Content = search };
        owner.Show();
        using var other = new Other();
        owner.Activate();
        search.Focus();
        Pump();
        void Leave(Window current)
        {
            if (here) return;
            // 보통은 앱에 활성 창이 없다. 앞선 승인 창이 고르지 않은 채 닫히면 Windows 가 메인 창을 스레드 안에서만 활성으로 만든다 —
            // 그때 WPF 는 다음 승인 창이 닫힐 때 메인 창으로 돌려준다 (실제 데스크톱에서 6번 중 1번)
            if (at == "다른 앱") other.Pick(); else other.InFront = true;
            Assert.Equal(at != "다른 앱", current.IsActive);
        }
        void Come(Window w)
        {
            if (here) return;
            other.InFront = false;
            SetActiveWindow(H(w));
            Pump();
        }
        void Finish(ApprovalDialog d)
        {
            if (how != "취소") Come(d);
            if (how == "거부") Click(Descendants(d).OfType<Button>().First(b => b.IsCancel));
            else if (how == "실행") Click(Field<Button>(d, "OkButton"));
            else d.Close();
        }
        try
        {
            void Approval(AuthPromptDialog? below)
            {
                Leave(below ?? owner);
                Ask(owner, other, d =>
                {
                    Assert.Equal(here, d.ShowActivated);
                    if (input == "아래에서 닫힘") { below!.Close(); Pump(); }
                    if (input != "위에 떠 있음") { Finish(d); return; }
                    WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
                    {
                        other.Behind(otp);
                        Come(otp);
                        d.Close();
                        Pump();
                        otp.Close();
                    });
                });
                var picked = how != "취소" || input == "위에 떠 있음";
                if (input == "아래에 남음" && (here || picked))
                {
                    Assert.True(below!.IsActive, "입력 창이 활성 창이 아닙니다");
                    Assert.Equal(H(below), GetFocus());
                    return;
                }
                if (here)
                {
                    Assert.True(owner.IsActive, "메인 창이 활성 창이 아닙니다");
                    Assert.True(search.IsKeyboardFocused);
                    Assert.Equal(H(owner), GetFocus());
                }
                else if (picked)
                {
                    Assert.False(owner.IsActive, "메인 창이 앞으로 나왔습니다");
                    Assert.True(other.Active, "하던 프로그램으로 돌아가지 않았습니다");
                }
                if (input == "아래에 남음") return;
                // 잇달아 온 승인 요청 — 하던 프로그램에서 키를 빼앗지 않는다
                Ask(owner, other, d => Assert.Equal(here, d.ShowActivated));
            }

            if (input.StartsWith("아래", StringComparison.Ordinal))
                WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp => { Approval(otp); otp.Close(); });
            else Approval(null);
        }
        finally { owner.Close(); }
    });

    [Theory]
    // 쓰고 있지 않던 창이 닫힌 것은 아무것도 바꾸지 않는다
    [InlineData(true, false, false, ApprovalFocus.Target.Stay)]
    [InlineData(true, false, true, ApprovalFocus.Target.Stay)]
    [InlineData(false, false, false, ApprovalFocus.Target.Stay)]
    [InlineData(false, false, true, ApprovalFocus.Target.Stay)]
    // 답을 기다리는 입력 창이 있으면 그 창
    [InlineData(true, true, true, ApprovalFocus.Target.Modal)]
    [InlineData(false, true, true, ApprovalFocus.Target.Modal)]
    // 없으면 승인 창이 뜰 때 있던 곳
    [InlineData(true, true, false, ApprovalFocus.Target.Owner)]
    [InlineData(false, true, false, ApprovalFocus.Target.Elsewhere)]
    public void 돌려줄_곳은_기록만으로_정한다(bool here, bool used, bool modal, object expected) =>
        Assert.Equal(expected, ApprovalFocus.Decide(here, used, modal));

    // ---------- 닫히는 사이에 떠남 ----------

    [Fact]
    public void 승인_요청이_취소된_뒤_다른_프로그램으로_갔으면_입력_창이_닫혀도_메인_창을_끌어오지_않는다() => Run(clock => WithOwner(clock, (owner, other) => Ask(owner, other, d =>
        WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(owner, "root@db-01", Otp), otp =>
        {
            Assert.True(otp.IsActive);
            d.Close();
            other.Behind(otp);
            other.Pick();
            otp.Close();   // 서버가 연결을 끊음
        })), other => Assert.True(other.Active)));

    [Fact]
    public void 최소화된_메인_창은_활성화하지_않고_되살린다() => Run(clock => WithOwner(clock, (owner, other) =>
    {
        owner.WindowState = WindowState.Minimized;
        other.Pick();
        Ask(owner, other, d =>
        {
            Assert.Equal(WindowState.Normal, owner.WindowState);
            Assert.False(d.ShowActivated);
            Assert.True(other.Active);
            Assert.True(Above(other.Handle, H(owner)), "되살아난 메인 창이 쓰던 프로그램을 덮었습니다");   // 23라운드 j-03
        });
    }, other => Assert.True(other.Active)));

    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
    /// <summary>a 가 b 보다 위에 있나 (Z 순서)</summary>
    private static bool Above(IntPtr a, IntPtr b)
    {
        for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2 /* GW_HWNDNEXT */))
        {
            if (h == a) return true;
            if (h == b) return false;
        }
        throw new InvalidOperationException("창이 없습니다");
    }

    private static void WithOwner(Clock clock, Action<Window, Other> act, Action<Other> after)
    {
        clock.Now = Environment.TickCount64 - 60_000;
        var owner = new Window { Width = 1000, Height = 700, Content = new TextBox() };
        owner.Show();
        using var other = new Other();
        owner.Activate();
        Pump();
        try { act(owner, other); after(other); }
        finally { owner.Close(); }
    }
}
