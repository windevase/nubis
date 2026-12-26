using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Nubis;

/// <summary>
/// 사용자가 이 앱(WPF 입력 칸 · 터미널 · RDP 화면)에 마지막으로 글자를 친 시각. 시각만 기억하고 무슨 키인지는 남기지 않는다. UI 스레드 전용.
/// Enter 로 창을 확인하거나 단축키를 누른 것은 "치던 글자" 가 끝난 것으로 본다 — 그 동작으로 뜬 창에는 바로 이어서 칠 수 있어야 한다
/// </summary>
internal static class TypingActivity
{
    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    private const int VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_CONTROL = 0x11, VK_MENU = 0x12;
    private const long Never = long.MinValue / 2;

    /// <summary>지금 시각 (ms). 테스트에서 바꾼다</summary>
    internal static Func<long> Now = () => Environment.TickCount64;

    /// <summary>마지막으로 글자를 친 시각 (치던 입력이 끝났으면 아주 먼 과거)</summary>
    internal static long Last { get; private set; } = Never;

    internal static void Note() => Last = Now();

    /// <summary>치던 입력이 끝남 (사용자가 방금 스스로 연결을 시작함 등)</summary>
    internal static void EndFlow() => Last = Never;

    /// <summary>터미널(WebView2 — 키가 이 프로세스의 창 메시지로 오지 않는다)의 입력. ESC 로 시작하는 것(방향키 · 마우스 · 서버의 질의에 대한 xterm 의 자동 응답)은 세지 않는다</summary>
    internal static void NoteTerminal(string data)
    {
        if (data.Length > 0 && data[0] != '\x1b') Note();
    }

    /// <summary>앱 시작 때 한 번 (UI 스레드): 이 스레드의 창(WPF · RDP 컨트롤)에 온 키를 본다</summary>
    internal static void Watch() => ComponentDispatcher.ThreadFilterMessage += OnMessage;

    private static void OnMessage(ref MSG msg, ref bool handled)
    {
        if (msg.message is not (WM_KEYDOWN or WM_SYSKEYDOWN)) return;
        switch (Classify((int)msg.wParam, GetKeyState(VK_CONTROL) < 0, GetKeyState(VK_MENU) < 0, HwndSource.FromHwnd(msg.hwnd) != null))
        {
            case true: Note(); break;
            case false: EndFlow(); break;
        }
    }

    /// <summary>글자를 치는 키면 true, 치던 입력을 끝내는 키(앱 화면의 Enter · Esc · 단축키)면 false, 상관없는 키(Shift 등)면 null</summary>
    internal static bool? Classify(int vk, bool ctrl, bool alt, bool wpf)
    {
        if (vk is 0x10 or VK_CONTROL or VK_MENU or 0x14 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5) return null;   // Shift · Ctrl · Alt · CapsLock · Win
        // 원격 화면 안의 Enter 뒤에는 비밀번호가 이어질 수 있다 (sudo · 로그인)
        if (wpf && (vk is VK_RETURN or VK_ESCAPE || ctrl != alt)) return false;   // Ctrl+Alt 는 AltGr (글자)
        return true;
    }

    /// <summary>
    /// 새 창이 뜨는 지금 기준의 마지막 입력 시각. RDP 화면에 포커스가 있으면 시스템의 마지막 입력 시각도 본다 —
    /// RDP 컨트롤의 입력 창은 mstscax 가 만들어 그 키가 이 스레드의 메시지로 온다는 보장이 없다 (마우스도 섞이지만 잠기는 시간이 짧다)
    /// </summary>
    internal static long Recent()
    {
        var gui = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(0, ref gui) || gui.hwndFocus == IntPtr.Zero) return Last;
        GetWindowThreadProcessId(gui.hwndFocus, out var pid);
        var name = new StringBuilder(64);
        var input = new LASTINPUTINFO { cbSize = Marshal.SizeOf<LASTINPUTINFO>() };
        if (pid != Environment.ProcessId || GetClassName(gui.hwndFocus, name, name.Capacity) == 0 || name.ToString() != "IHWindowClass" || !GetLastInputInfo(ref input)) return Last;
        return Math.Max(Last, Now() - unchecked((uint)Environment.TickCount - input.dwTime));
    }

    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public int cbSize; public uint dwTime; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public int left, top, right, bottom;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
}

/// <summary>
/// 사용자가 부르지 않았는데 뜰 수 있는 입력 창(서버의 인증 질문 · 호스트키 확인)이 다른 곳에 치던 글자를 받지 않게 한다.
/// 질문을 보내는 순간은 서버가 정하므로, 악성 서버가 다른 탭에 sudo 비밀번호를 치는 순간 창을 띄우면 나머지 글자와 Enter 가 그 서버로 갔다.
/// 창이 뜨기 직전까지 글자를 치고 있었을 때만(<see cref="TypingActivity"/>) 그 입력이 <see cref="QuietMs"/> 동안 멈출 때까지 키를 버리고,
/// 그때 입력 칸에 포커스를 준다 (그 전에는 포커스가 없어 한글 조합 입력도 들어가지 않는다).
/// 치고 있지 않았으면 처음부터 받는다 — 창이 뜬 뒤에 시작한 입력은 아무리 빨라도 버리지 않는다.
/// 버린 글자가 있으면 첫 확인을 한 번 붙잡는다 (<see cref="HoldSubmit"/>) — 뒷부분만 든 비밀번호가 제출되지 않게
/// </summary>
internal sealed class TypingGuard
{
    /// <summary>글자 사이가 이보다 벌어지면 치던 입력이 끝난 것으로 본다 (치는 간격보다 길고, 뜬 창을 보고 치기 시작하는 데 걸리는 시간보다 짧게)</summary>
    internal const int QuietMs = 500;
    /// <summary>창이 뜨자마자 온 클릭 · Enter 는 창을 보고 누른 것이 아니다</summary>
    internal const int SubmitGuardMs = 200;

    private long _last;
    private long? _shownAt;
    private bool _accepted, _held;

    /// <param name="lastTyping">이 창이 뜨기 전 마지막으로 글자를 친 시각</param>
    internal TypingGuard(long now, long lastTyping)
    {
        _last = lastTyping;
        Locked = now - lastTyping < QuietMs;
    }

    /// <summary>아직 입력을 받지 않는 중</summary>
    public bool Locked { get; private set; }

    /// <summary>버린 글자가 있다 — 앞부분이 빠진 채 이어 쳤을 수 있다</summary>
    public bool Dropped { get; private set; }

    /// <summary>키가 눌림 — 버려야 하면 true (치는 동안은 멈춤 시간을 다시 잰다)</summary>
    internal bool OnKey(long now)
    {
        if (!Locked || TrySettle(now)) { _accepted = true; return false; }
        _last = now;
        return Dropped = true;
    }

    /// <summary>충분히 조용했으면 잠금을 푼다 (풀려 있으면 true)</summary>
    internal bool TrySettle(long now)
    {
        if (Locked && now - _last >= QuietMs) Locked = false;
        return !Locked;
    }

    /// <summary>창이 화면에 그려짐. 창을 만드는 사이에 다른 곳에 친 글자가 있으면 이제라도 잠근다 (이 창에 이미 치기 시작했으면 그대로)</summary>
    internal void Shown(long now, long lastTyping)
    {
        _shownAt = now;
        if (_accepted) return;
        _last = Math.Max(_last, lastTyping);
        if (now - _last < QuietMs) Locked = true;
    }

    /// <summary>창 안을 마우스로 누름 — 창을 보고 있다는 뜻이므로 바로 받는다</summary>
    internal void OnClick(long now) { if (!JustShown(now)) Locked = false; }

    private bool JustShown(long now) => _shownAt is not { } t || now - t < SubmitGuardMs;

    /// <summary>
    /// 확인(제출)을 지금 받으면 안 되는가. warn: 버린 글자가 있어 처음 한 번 붙잡은 것 — 화면에 알려야 한다 (다시 누르면 받는다)
    /// </summary>
    internal bool HoldSubmit(long now, out bool warn)
    {
        warn = false;
        if (Locked || JustShown(now)) return true;
        if (!Dropped || _held) return false;
        return warn = _held = true;
    }

    /// <inheritdoc cref="HoldSubmit(long, out bool)"/>
    public bool HoldSubmit(out bool warn) => HoldSubmit(TypingActivity.Now(), out warn);

    /// <summary>입력을 받지 않는 동안의 안내</summary>
    public static string LockedText => L.T("다른 곳에 치던 글자가 들어오지 않게 잠시 입력을 받지 않습니다. 잠깐 멈춘 뒤 입력하세요.");
    /// <summary>버린 글자가 있는 채 잠금이 풀린 뒤의 안내</summary>
    public static string DroppedText => L.T("창이 뜰 때 치던 글자는 버렸습니다. 처음부터 입력하세요.");
    /// <summary>첫 확인을 붙잡았을 때의 안내</summary>
    public static string HeldText => L.T("창이 뜰 때 치던 글자 일부를 버렸습니다. 처음부터 다 입력했는지 확인하고 한 번 더 누르세요.");

    /// <summary>
    /// 창에 단다 (표시하기 전). ready: 입력을 받을 수 있을 때 — 여기서 첫 입력 칸에 포커스를 준다 (여러 번 불릴 수 있다).
    /// dropped: 글자를 버렸을 때 (안내 문구 표시용)
    /// </summary>
    public static TypingGuard Attach(Window window, Action ready, Action? dropped = null)
    {
        var guard = new TypingGuard(TypingActivity.Now(), TypingActivity.Recent());
        var timer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        var pressed = new HashSet<Key>();
        void Unlock()
        {
            timer.Stop();
            ready();
        }
        window.PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (e.Key == Key.System && key == Key.F4) return;   // Alt+F4 로 닫기는 막지 않는다
            // 창이 뜨기 전부터 누르고 있던 키의 반복 (Enter 를 누른 채 창이 떠 바로 제출되는 일)
            if (e.IsRepeat && !pressed.Contains(key)) { e.Handled = true; return; }
            pressed.Add(key);
            var wasLocked = guard.Locked;
            if (guard.OnKey(TypingActivity.Now())) { e.Handled = true; dropped?.Invoke(); }
            else if (wasLocked) Unlock();
        };
        window.PreviewTextInput += (_, e) => { if (guard.Locked) e.Handled = true; };
        window.PreviewMouseDown += (_, _) =>
        {
            if (!guard.Locked) return;
            guard.OnClick(TypingActivity.Now());
            if (!guard.Locked) Unlock();
        };
        window.Loaded += (_, _) => { if (!guard.Locked) ready(); };
        window.ContentRendered += (_, _) =>
        {
            var wasLocked = guard.Locked;
            guard.Shown(TypingActivity.Now(), TypingActivity.Recent());
            if (!guard.Locked) { ready(); return; }
            if (!wasLocked) Keyboard.ClearFocus();   // Loaded 에서 준 포커스를 거둔다
            timer.Start();
        };
        timer.Tick += (_, _) => { if (guard.TrySettle(TypingActivity.Now())) Unlock(); };
        window.Closed += (_, _) => timer.Stop();
        return guard;
    }
}
