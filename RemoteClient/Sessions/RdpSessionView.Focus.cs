using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Nubis;

/// <summary>RDP 탭: 연결이 끝났을 때 원격 화면으로 키보드 포커스를 옮길지 판단</summary>
public sealed partial class RdpSessionView
{
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>연결 완료 때 RDP 컨트롤로 포커스를 옮길지: 보이는 탭이고, 이미 이 탭에 포커스가 있었거나 키보드 포커스 소유자가 없을 때만 (다른 곳에서 입력 중이면 빼앗지 않는다)</summary>
    internal static bool ShouldFocusOnConnected(bool visible, bool hadOwnFocus, bool noFocusOwner) => visible && (hadOwnFocus || noFocusOwner);

    /// <summary>
    /// 키보드 포커스를 가진 입력 칸이 없는가. 연결하는 동안에는 원격 화면을 접어 두므로(안내 화면) 이 탭을 열었거나 "다시 연결" 을 누른 포커스는
    /// 갈 곳이 없어 메인 창 자체에 남는다 — 이것은 다른 곳에서 입력 중인 것이 아니다. 검색창·버튼 같은 WPF 요소나,
    /// 보이는 다른 HWND(Claude 패널·터미널의 WebView2, 나란히 보는 다른 RDP)에 있으면 주인이 있는 것으로 본다
    /// </summary>
    /// <param name="focusHwnd">Win32 포커스 창 (GetFocus, 없으면 Zero)</param>
    /// <param name="mainHwnd">메인 창</param>
    /// <param name="focusHwndVisible">focusHwnd 가 보이는가 (접힌 원격 화면·숨은 탭에 남은 포커스는 주인이 아니다)</param>
    /// <param name="wpfOwner">WPF 포커스가 메인 창이 아닌 요소(입력 칸·버튼 등)에 있는가</param>
    internal static bool NoFocusOwner(IntPtr focusHwnd, IntPtr mainHwnd, bool focusHwndVisible, bool wpfOwner) =>
        focusHwnd == IntPtr.Zero || focusHwnd == mainHwnd ? !wpfOwner : !focusHwndVisible;

    /// <summary>
    /// 연결이 끝나 원격 화면을 드러낸 뒤 (Input 우선순위로 — 배치가 끝나기 전에는 방금 드러낸 WindowsFormsHost 안의 컨트롤이 포커스를 받지 못한다)
    /// </summary>
    private void FocusOnConnected()
    {
        if (_closed || _status != SessionStatus.Connected) return;
        var focus = GetFocus();
        var window = Window.GetWindow(this);
        var main = window == null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
        var element = Keyboard.FocusedElement;
        var noOwner = NoFocusOwner(focus, main, focus != IntPtr.Zero && IsWindowVisible(focus),
            wpfOwner: element != null && !ReferenceEquals(element, window));
        if (ShouldFocusOnConnected(IsVisible, HasOwnFocus(), noOwner)) _rdp.Focus();
    }

    private bool HasOwnFocus()
    {
        try { return IsKeyboardFocusWithin || _rdp.ContainsFocus || _wfh.IsKeyboardFocusWithin; } catch { return false; }
    }
}
