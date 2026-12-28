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
/// Enter 로 창을 확인하거나 단축키를 누른 것은 "치던 글자" 가 끝난 것으로 본다 — 그 동작으로 뜬 창에는 (보이는 대로) 바로 이어서 칠 수 있어야 한다
/// </summary>
internal static class TypingActivity
{
    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    private const int VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_CONTROL = 0x11, VK_MENU = 0x12;
    internal const long Never = long.MinValue / 2;
    private const int MaxDelayMs = 60_000;

    /// <summary>지금 시각 (ms). 테스트에서 바꾼다</summary>
    internal static Func<long> Now = () => Environment.TickCount64;

    /// <summary>마지막으로 글자를 친 시각 (치던 입력이 끝났으면 아주 먼 과거)</summary>
    internal static long Last { get; private set; } = Never;

    // 마지막 키를 받은 창 (터미널이면 0) 과, 그 창 말고 다른 곳에 마지막으로 친 시각
    private static IntPtr _where;
    private static long _elsewhere = Never;

    private static void Set(IntPtr where, long last)
    {
        if (where != _where) (_where, _elsewhere) = (where, Last);
        Last = last;
    }

    /// <summary>치던 입력이 끝남 (사용자가 방금 스스로 연결을 시작함 등)</summary>
    internal static void EndFlow() => (_where, _elsewhere, Last) = (IntPtr.Zero, Never, Never);

    /// <summary>
    /// 키를 실제로 친 시각. timestamp: 키 메시지의 시각(TickCount) — UI 스레드가 바빴으면 처리하는 지금보다 한참 전이다.
    /// 원격 제어 · 자동화 도구가 엉뚱한 시각을 넣었으면(미래 · 너무 옛날) 지금으로 본다
    /// </summary>
    internal static long TypedAt(int timestamp)
    {
        var now = Now();
        var age = unchecked((int)now - timestamp);
        return age is > 0 and < MaxDelayMs ? now - age : now;
    }

    /// <summary>
    /// 지금 처리하는 키를 실제로 친 시각. WPF 의 KeyEventArgs.Timestamp 는 그 창이 앞서 처리한 메시지의 시각이라(창이 뜬 뒤 첫 키가 창이 뜰 때 친 것으로 보인다)
    /// 키 메시지 자체의 시각을 쓴다. 메시지 없이 코드가 올린 이벤트만 Timestamp 로 본다
    /// </summary>
    internal static long TypedAt(KeyEventArgs e)
    {
        var msg = ComponentDispatcher.CurrentKeyboardMessage;
        return TypedAt(msg.message is WM_KEYDOWN or WM_SYSKEYDOWN ? msg.time : e.Timestamp);
    }

    /// <summary>터미널(WebView2 — 키가 이 프로세스의 창 메시지로 오지 않는다)의 입력. ESC 로 시작하는 것(방향키 · 마우스 · 서버의 질의에 대한 xterm 의 자동 응답)은 세지 않는다</summary>
    internal static void NoteTerminal(string data)
    {
        if (data.Length > 0 && data[0] != '\x1b') Set(IntPtr.Zero, Now());
    }

    /// <summary>앱 시작 때 한 번 (UI 스레드): 이 스레드의 창(WPF · RDP 컨트롤)에 온 키를 본다</summary>
    internal static void Watch() => ComponentDispatcher.ThreadFilterMessage += OnMessage;

    private static void OnMessage(ref MSG msg, ref bool handled)
    {
        if (msg.message is not (WM_KEYDOWN or WM_SYSKEYDOWN)) return;
        switch (Classify((int)msg.wParam, GetKeyState(VK_CONTROL) < 0, GetKeyState(VK_MENU) < 0, HwndSource.FromHwnd(msg.hwnd) != null))
        {
            case true: Set(msg.hwnd, TypedAt(msg.time)); break;
            case false: Set(msg.hwnd, Never); break;   // 다른 곳에 치던 시각(_elsewhere)은 남긴다 — 그 입력의 Enter 만 새 창으로 넘어온 것일 수 있다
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
    /// <param name="except">이 창에 친 것은 뺀다 (0 이면 모두)</param>
    internal static long Recent(IntPtr except = default)
    {
        var last = except != IntPtr.Zero && except == _where ? _elsewhere : Last;
        var gui = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(0, ref gui) || gui.hwndFocus == IntPtr.Zero) return last;
        GetWindowThreadProcessId(gui.hwndFocus, out var pid);
        var name = new StringBuilder(64);
        var input = new LASTINPUTINFO { cbSize = Marshal.SizeOf<LASTINPUTINFO>() };
        if (pid != Environment.ProcessId || GetClassName(gui.hwndFocus, name, name.Capacity) == 0 || name.ToString() != "IHWindowClass" || !GetLastInputInfo(ref input)) return last;
        return Math.Max(last, Now() - unchecked((uint)Environment.TickCount - input.dwTime));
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
/// 그때 입력 칸에 포커스를 준다 (그 전에는 포커스가 창 자체에 있다 — 아무 데도 없으면 키 이벤트가 오지 않아 계속 치고 있는지 알 수 없다).
/// 간격은 키를 처리하는 시각이 아니라 친 시각으로 잰다 — 창을 만드는 동안 쌓인 키는 한꺼번에 늦게 처리된다.
/// 치고 있지 않았어도 창이 그려지기 전이나 그려진 지 <see cref="SubmitGuardMs"/> 안에 친 키는 창을 보고 친 것이 아니므로(터미널에 치기 시작한 키가 새 창으로 온다)
/// 같은 방법으로 이어지는 입력까지 버린다. 그 뒤에 시작한 입력은 아무리 빨라도 버리지 않는다.
/// 버린 글자가 있으면 첫 확인을 한 번 붙잡는다 (<see cref="HoldSubmit"/>) — 뒷부분만 든 비밀번호가 제출되지 않게
/// </summary>
internal sealed class TypingGuard
{
    /// <summary>글자 사이가 이보다 벌어지면 치던 입력이 끝난 것으로 본다 (치는 간격보다 길고, 뜬 창을 보고 치기 시작하는 데 걸리는 시간보다 짧게)</summary>
    internal const int QuietMs = 500;
    /// <summary>창이 그려진 뒤 이 안에 온 키 · 클릭은 창을 보고 누른 것이 아니다 (사람이 보고 반응할 수 없는 시간)</summary>
    internal const int SubmitGuardMs = 200;

    private long _last;        // 치던 입력의 마지막 글자 (다른 곳에 친 것 + 이 창에서 버린 것)
    private long _elsewhere;   // 지금까지 본, 다른 곳에 마지막으로 친 시각
    private long? _shownAt;
    private bool _held;

    /// <param name="lastTyping">이 창이 뜨기 전 마지막으로 글자를 친 시각</param>
    internal TypingGuard(long now, long lastTyping)
    {
        _last = _elsewhere = lastTyping;
        Locked = now - lastTyping < QuietMs;
    }

    /// <summary>아직 입력을 받지 않는 중</summary>
    public bool Locked { get; private set; }

    /// <summary>버린 글자가 있다 — 앞부분이 빠진 채 이어 쳤을 수 있다</summary>
    public bool Dropped { get; private set; }

    /// <summary>
    /// 키가 눌림 — 치던 입력의 이어짐이거나 창을 볼 수 있기 전(<see cref="SubmitGuardMs"/>)에 친 것이면 버린다 (true). 풀려 있었어도 다시 잠근다
    /// </summary>
    /// <param name="typed">친 시각 (<see cref="TypingActivity.TypedAt(KeyEventArgs)"/>)</param>
    /// <param name="elsewhere">이 창 말고 다른 곳에 마지막으로 글자를 친 시각</param>
    internal bool OnKey(long typed, long elsewhere)
    {
        See(elsewhere);
        if (typed - _last >= QuietMs && !JustShown(typed)) return Locked = false;
        _last = Math.Max(_last, typed);
        return Locked = Dropped = true;
    }

    /// <summary>창이 그려졌고 충분히 조용했으면 잠금을 푼다 (풀려 있으면 true)</summary>
    internal bool TrySettle(long now, long elsewhere)
    {
        See(elsewhere);
        if (_shownAt != null && now - _last >= QuietMs) Locked = false;
        return !Locked;
    }

    /// <summary>창이 화면에 그려짐. 창을 만드는 사이에 다른 곳에 친 글자가 있으면 이제라도 잠근다</summary>
    internal void Shown(long now, long elsewhere)
    {
        _shownAt = now;
        See(elsewhere);
        if (now - _last < QuietMs) Locked = true;
    }

    /// <summary>가려져 있던 창이 사용자가 고르지 않았는데 앞으로 나옴 — 새로 뜬 창처럼, 볼 수 있기 전에 누른 키 · 클릭을 받지 않는다</summary>
    internal void Reappeared(long now)
    {
        if (_shownAt != null) _shownAt = now;
    }

    /// <summary>창 안을 마우스로 누름 — 창을 보고 있다는 뜻이므로 바로 받는다</summary>
    internal void OnClick(long clicked, long elsewhere)
    {
        if (JustShown(clicked)) return;
        See(elsewhere);
        Locked = false;
        _last = TypingActivity.Never;
    }

    private void See(long elsewhere)
    {
        if (elsewhere <= _elsewhere) return;
        _elsewhere = elsewhere;
        _last = Math.Max(_last, elsewhere);
    }

    /// <summary>창이 아직 그려지지 않았거나, 그려졌어도 사람이 보고 누른 것일 수 없는 때</summary>
    internal bool JustShown(long now) => _shownAt is not { } t || now - t < SubmitGuardMs;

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

    private static readonly DependencyProperty GuardProperty = DependencyProperty.RegisterAttached("Guard", typeof(TypingGuard), typeof(TypingGuard));

    /// <summary>
    /// 사용자가 다른 창(막힌 승인 창)을 골랐는데 이 창이 대신 앞으로 나왔을 때 부른다. 이 창을 쓰다가 잠시 가려졌던 것(승인 창에 답하고 돌아옴)에는 부르지 않는다 —
    /// 이어 친 글자를 버리게 된다. 보호가 없는 창이면 아무 일도 하지 않는다
    /// </summary>
    internal static void CameForward(Window window) => (window.GetValue(GuardProperty) as TypingGuard)?.Reappeared(TypingActivity.Now());

    /// <summary>
    /// 창에 단다 (표시하기 전). ready: 창이 그려졌고 입력을 받을 수 있을 때 — 여기서 첫 입력 칸에 포커스를 준다 (여러 번 불릴 수 있다).
    /// dropped: 글자를 버렸을 때 (안내 문구 표시용)
    /// </summary>
    public static TypingGuard Attach(Window window, Action ready, Action? dropped = null)
    {
        var guard = new TypingGuard(TypingActivity.Now(), TypingActivity.Recent());
        window.SetValue(GuardProperty, guard);
        var timer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        var pressed = new HashSet<Key>();
        var earlyTouches = new HashSet<StylusDevice>();
        // 포커스가 창 자체에 있는 동안(잠긴 동안)에는 한글 조합이 시작되지 않게 — 조합 중이던 글자가 나중에 입력 칸으로 들어간다
        InputMethod.SetIsInputMethodEnabled(window, false);
        long Elsewhere() => TypingActivity.Recent(new WindowInteropHelper(window).Handle);
        void HoldFocus()
        {
            // 이미 준 포커스를 거둬 창 자체에 둔다 (ClearFocus 로 없애면 키 이벤트가 오지 않는다). 기억된 칸을 먼저 비워야 창에 준 포커스가 그 칸으로 되돌아가지 않는다
            FocusManager.SetFocusedElement(window, null);
            Keyboard.Focus(window);
        }
        void Lock()
        {
            HoldFocus();
            timer.Start();
        }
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
            if (guard.OnKey(TypingActivity.TypedAt(e), Elsewhere()))
            {
                e.Handled = true;
                if (!wasLocked) Lock();
                dropped?.Invoke();
            }
            else if (wasLocked) Unlock();
        };
        window.PreviewTextInput += (_, e) => { if (guard.Locked) e.Handled = true; };
        // 터치 · 펜의 탭은 뗄 때 마우스 누름이 되고 시각도 뗀 때다 — 닿은 때가 창을 보기 전이면 그 접촉에서 나온 누름을 버린다
        window.PreviewStylusDown += (_, e) =>
        {
            if (guard.JustShown(TypingActivity.TypedAt(e.Timestamp))) earlyTouches.Add(e.StylusDevice);
            else earlyTouches.Remove(e.StylusDevice);
        };
        window.PreviewMouseDown += (_, e) =>
        {
            var clicked = TypingActivity.TypedAt(e.Timestamp);
            // 창을 보기 전에 누른 클릭은 버튼까지 가지 않게 한다 — 버튼의 Click 에서 막으면 IsCancel 버튼은 그래도 창을 닫는다
            if (guard.JustShown(clicked) || (e.StylusDevice is { } touch && earlyTouches.Contains(touch))) { e.Handled = true; return; }
            if (!guard.Locked) return;
            guard.OnClick(clicked, Elsewhere());
            if (!guard.Locked) Unlock();
        };
        window.Loaded += (_, _) => HoldFocus();   // 입력 칸의 포커스는 그려진 뒤에 — 그 전의 키는 버리므로 한글 조합도 칸에서 시작되면 안 된다
        window.ContentRendered += (_, _) =>
        {
            guard.Shown(TypingActivity.Now(), Elsewhere());
            if (guard.Locked) Lock(); else ready();
        };
        timer.Tick += (_, _) => { if (guard.TrySettle(TypingActivity.Now(), Elsewhere())) Unlock(); };
        window.Closed += (_, _) => timer.Stop();
        return guard;
    }
}
