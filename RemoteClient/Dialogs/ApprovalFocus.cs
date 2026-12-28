using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Nubis;

/// <summary>
/// 승인 창(<see cref="ApprovalDialog"/>) 하나가 떠 있는 동안의 키보드 — 누가 쓰고 있었나를 여기서만 기록하고, 닫힌 뒤 어디로 돌려줄지도 여기서만 정한다.
/// <para><see cref="UserHere"/>: 창이 뜰 때 사용자가 Nubis 를 쓰는 중이었나 (한 번만 정하고 바꾸지 않는다). 활성화해서 띄울지도 이것으로 정한다.</para>
/// <para>_used: 승인 창이 닫힐 때 — 그 위에 입력 창(OTP 등)이 남아 있으면 그 창이 닫힐 때 — 사용자가 그 창을 쓰고 있었나.</para>
/// 어디로: <see cref="Decide"/> 의 표. Window.IsActive 는 스레드 안의 상태라 다른 프로그램을 쓰는 동안에도 참일 수 있으므로 늘 전면 창과 함께 본다
/// </summary>
internal sealed class ApprovalFocus
{
    internal enum Target
    {
        /// <summary>건드리지 않는다 — 사용자가 이미 다른 곳에 있다</summary>
        Stay,
        /// <summary>답을 기다리는 입력 창</summary>
        Modal,
        /// <summary>메인 창</summary>
        Owner,
        /// <summary>승인 창이 뜨기 전에 쓰던 다른 프로그램, 또는 이 앱의 다른 창(<see cref="_ownWindow"/>)</summary>
        Elsewhere,
    }

    /// <param name="here">승인 창이 뜰 때 Nubis 를 쓰는 중이었다</param>
    /// <param name="used">닫힐 때 그 창을 쓰고 있었다</param>
    /// <param name="modal">답할 수 있는 입력 창이 남아 있다 (사용자가 Nubis 의 창을 골라 답한 참이므로, 어디에 있다 왔든 메인 창을 막고 있는 그 창으로 간다)</param>
    internal static Target Decide(bool here, bool used, bool modal) =>
        !used ? Target.Stay : modal ? Target.Modal : here ? Target.Owner : Target.Elsewhere;

    private readonly Window _owner;
    private readonly IntPtr _ownerHwnd;
    private readonly bool _blockedAtOpen;
    /// <summary>승인 창이 뜰 때 전면이던 이 프로세스의 창 가운데 메인 창 · 그 소유 창이 아닌 것 — RDP 컨트롤의 전체 화면 창(UIMainClass) · Windows 파일 창 · 대화상자 위의 대화상자. 없으면 0</summary>
    private readonly IntPtr _ownWindow;
    private bool _used;

    public bool UserHere { get; }

    /// <summary>승인 창을 띄우기 전에 만든다 (메인 창을 되살리거나 활성화하기도 전에)</summary>
    public ApprovalFocus(Window owner)
    {
        _owner = owner;
        _ownerHwnd = Hwnd(owner);
        _blockedAtOpen = !IsWindowEnabled(_ownerHwnd);
        UserHere = AppInFront() && (owner.IsActive || owner.OwnedWindows.Cast<Window>().Any(w => w.IsActive));
        if (!UserHere && AppInFront()) _ownWindow = ForegroundWindow();
    }

    /// <summary>표시하기 직전: 사용자가 Nubis 를 쓰는 중이면 활성화해서, 아니면 키 입력을 빼앗지 않게 활성화하지 않고 띄운다</summary>
    public void Prepare(Window approval)
    {
        // 메인 창을 되살리기 전에 단다 — SW_SHOWNOACTIVATE 도 활성화만 하지 않을 뿐 창을 맨 위로 올린다
        if (!UserHere) HwndSource.FromHwnd(_ownerHwnd)?.AddHook(KeepBehind);
        if (_owner.WindowState == WindowState.Minimized)
        {
            // 최소화된 메인 창의 창은 보이지 않는다. 되살리면서 메인 창이 활성화되지 않게 한다 — 다른 프로그램에 치던 글자가 터미널로 간다
            if (UserHere) _owner.WindowState = WindowState.Normal;
            else ShowWindow(_ownerHwnd, 4 /* SW_SHOWNOACTIVATE */);
        }
        if (!UserHere) approval.ShowActivated = false;
        // 계정 · OTP 창 같은 모달 창에 답하던 중이면 그 창을 활성인 채로 둔다 — WPF 는 승인 창이 닫힐 때 지금의 활성 창으로 돌려주는데,
        // 막혀 있는 메인 창을 활성화해 두면 이어 친 비밀번호가 메인 창의 칸에 그대로 보였다
        else if (AnswerableOver(_ownerHwnd) == null) _owner.Activate();
        Watch(approval);
    }

    /// <summary>
    /// 맨 위(Topmost)로 뜨는 창의 주인 창을 Windows 가 같이 올릴 때가 있다 — 사용자가 쓰는 다른 프로그램(또는 RDP 전체 화면)을 메인 창이 덮지 않게, 딸려 올라오는 것(NOACTIVATE)만 막는다.
    /// 사용자가 메인 창을 직접 고른 것은 활성화하며 올리는 것이라 걸리지 않는다
    /// </summary>
    private IntPtr KeepBehind(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != 0x0046 /* WM_WINDOWPOSCHANGING */ || (AppInFront() && (_ownWindow == IntPtr.Zero || ForegroundWindow() != _ownWindow))) return IntPtr.Zero;
        var flags = Marshal.ReadInt32(lParam, FlagsOffset);
        if ((flags & 0x0010 /* SWP_NOACTIVATE */) != 0) Marshal.WriteInt32(lParam, FlagsOffset, flags | 0x0004 /* SWP_NOZORDER */);
        return IntPtr.Zero;
    }

    private static readonly int FlagsOffset = 2 * IntPtr.Size + 4 * sizeof(int);   // WINDOWPOS: hwnd · hwndInsertAfter · x · y · cx · cy · flags

    /// <summary>
    /// 창이 닫힐 때 사용자가 그 창을 쓰고 있었는지 기록한다. 닫히는 창 위에 입력 창이 남아 있으면(승인 요청이 취소됨) 사용자는 그 창에 답하는 중이고,
    /// 그 창이 기억한 "돌려줄 창" 은 지금 없어지므로 그 창이 닫힐 때의 기록으로 바꾼다
    /// </summary>
    private void Watch(Window window) => window.Closing += OnClosing;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        var window = (Window)sender!;
        if (e.Cancel) return;
        if (AnswerableOver(Hwnd(window)) is { } over)
        {
            _used = over.IsActive && AppInFront();
            Watch(over);
            return;
        }
        _used = window.IsActive && AppInFront();
        // 메인 창을 승인 창보다 먼저 막은 창이 남아 있나 — 그 창이 닫히면 WPF 가 메인 창을 푼다 (승인 창이 막은 것이면 남은 창이 없다)
        var modal = _blockedAtOpen && !IsWindowEnabled(_ownerHwnd);
        // 쓰던 곳이 앱의 다른 창(RDP 전체 화면)이면 그대로 닫는다 — WPF 가 그 창을 풀고 되돌린다. LeaveApp 은 막혀 있는 그 창을 건너뛰고 뒤의 다른 프로그램을 앞으로 놓는다
        if (Decide(UserHere, _used, modal) == Target.Elsewhere && _ownWindow == IntPtr.Zero) LeaveApp(Hwnd(window));
    }

    /// <summary>승인 창이 닫힌 뒤(그 위에 떠 있던 입력 창도 모두 닫힌 뒤) 부른다</summary>
    public void Restore()
    {
        if (!UserHere) HwndSource.FromHwnd(_ownerHwnd)?.RemoveHook(KeepBehind);
        if (!_owner.IsVisible) return;
        var modal = AnswerableOver(_ownerHwnd);
        var to = Decide(UserHere, _used, modal != null);
        // 연결된 채 전체 화면만 끝나면 RDP 컨트롤은 그 창을 없애지 않고 메인 창의 자식으로 넣는다 — 보이고 막혀 있지 않아도 돌아갈 창이 아니다
        var topLevel = _ownWindow != IntPtr.Zero && GetAncestor(_ownWindow, 2 /* GA_ROOT */) == _ownWindow;
        if (_ownWindow != IntPtr.Zero && modal == null && ForegroundWindow() == _ownWindow && (topLevel || to != Target.Elsewhere))
        {
            // 승인 창이 막았다 푸는 사이 포커스만 잃은 채 활성으로 남을 수 있다 (고르지 않은 승인 창이 취소됨)
            if (GetFocus() == IntPtr.Zero) SetFocus(_ownWindow);
            return;
        }
        if (to == Target.Elsewhere && _ownWindow != IntPtr.Zero)
        {
            // 승인 창이 먼저 없어지고 그 위의 입력 창이 나중에 닫히면 WPF 가 돌려줄 창이 없다
            if (topLevel && IsWindowVisible(_ownWindow) && IsWindowEnabled(_ownWindow))
            {
                if (!SetForegroundWindow(_ownWindow)) SetActiveWindow(_ownWindow);
                return;
            }
            to = Target.Owner;   // 그 사이 전체 화면이 끝났다 — 원격 화면은 메인 창 안에 있다
        }
        switch (to)
        {
            case Target.Modal:
                Give(modal!);
                return;
            // 답하던 입력 창이나 승인 창이 먼저 없어졌으면 WPF 가 돌려줄 창이 없어 다른 프로그램이 앞으로 나온다.
            // 앱의 다른 창이 활성이면 그대로 두고, 메인 창이 아직 막혀 있으면(Windows 파일 창 등) 건드리지 않는다
            case Target.Owner when IsWindowEnabled(_ownerHwnd) && !(AppInFront() && Application.Current.Windows.Cast<Window>().Any(w => w.IsActive)):
                Give(_owner);
                return;
        }
        if (modal == null && !IsWindowEnabled(_ownerHwnd)) return;
        // 막힌 메인 창이 활성으로 남았으면 답할 창으로 바꾼다. 다른 프로그램을 쓰는 동안이면 앱 안의 활성 창만 바꾼다
        if (modal != null && _owner.IsActive)
        {
            if (AppInFront()) Give(modal);
            else
            {
                // Windows 가 허용하는 순간이면 SetActiveWindow 도 전면을 가져온다 — 그랬으면 쓰던 프로그램에 돌려준다
                var front = ForegroundWindow();
                SetActiveWindow(Hwnd(modal));
                if (AppInFront()) SetForegroundWindow(front);
            }
            return;
        }
        // 다른 프로그램을 쓰는 동안 앱 안에서만 활성이던 창은 승인 창이 막았다 푸는 사이 포커스만 잃고, 돌아와도 활성화가 다시 오지 않는다 — 전면을 빼앗지 않고 포커스만 되돌린다
        var target = modal ?? _owner;
        if (target.IsActive && GetFocus() == IntPtr.Zero) SetFocus(Hwnd(target));
    }

    /// <summary>
    /// 쓰던 프로그램으로 돌아간다: 앱의 다른 창이 모두 막힌 채로 이 창을 숨기면 Windows 가 바로 아래에 있던 다른 프로그램을 앞으로 놓는다.
    /// WPF 가 닫기 전에 한다 — WPF 는 닫히는 창이 활성이면 창이 뜰 때 스레드 안에서 활성이던 창(다른 프로그램을 쓰는 동안에도 메인 창일 수 있다)을 앞으로 올린다
    /// </summary>
    private static void LeaveApp(IntPtr hwnd)
    {
        var enabled = new List<IntPtr>();
        foreach (Window w in Application.Current.Windows)
        {
            var h = Hwnd(w);
            if (h == IntPtr.Zero || h == hwnd || !IsWindowEnabled(h)) continue;
            EnableWindow(h, false);
            enabled.Add(h);
        }
        try { ShowWindow(hwnd, 0 /* SW_HIDE */); }
        finally { foreach (var h in enabled) EnableWindow(h, true); }
    }

    /// <summary>hwnd 를 비활성으로 만든 모달 창 — 지금 답할 수 있는 창. hwnd 가 막혀 있지 않으면(그 창이 닫혔으면) null</summary>
    public static Window? AnswerableOver(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsWindowEnabled(hwnd) || Application.Current == null) return null;
        foreach (Window w in Application.Current.Windows)
        {
            var h = Hwnd(w);
            if (h != IntPtr.Zero && h != hwnd && w.IsVisible && IsWindowEnabled(h)) return w;   // 막히지 않은 창은 모달 창뿐이다
        }
        return null;
    }

    /// <summary>
    /// 키보드를 이 창에 넘긴다. Activate(SetForegroundWindow)는 Windows 의 포그라운드 잠금에 걸리면 아무 일도 하지 않으므로, 그때는 앱 안의 활성 창만 바꾼다
    /// (다른 프로그램을 쓰는 중이면 그 프로그램에서 포커스를 빼앗지 않는다)
    /// </summary>
    public static void Give(Window window)
    {
        if (!window.Activate()) SetActiveWindow(Hwnd(window));
    }

    /// <summary>화면의 전면 창 (어느 프로그램의 것이든, 없으면 0). 테스트에서 바꾼다 — 따로 만든 데스크톱에는 전면 창이 없다</summary>
    internal static Func<IntPtr> ForegroundWindow = GetForegroundWindow;

    /// <summary>
    /// 전면 창이 이 앱의 것인가. 전면 창이 없으면(창이 바뀌는 순간) 다른 프로그램을 쓰는 중으로 보지 않는다 — 실행 버튼의 잠금은 따로 승인 창이 전면인지 본다
    /// </summary>
    private static bool AppInFront()
    {
        var front = ForegroundWindow();
        if (front == IntPtr.Zero) return true;
        GetWindowThreadProcessId(front, out var pid);
        return pid == Environment.ProcessId;
    }

    private static IntPtr Hwnd(Window w) => new WindowInteropHelper(w).Handle;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr hwnd, bool enable);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
}
