using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;

namespace Nubis.Tests;

/// <summary>실제 창을 띄우는 테스트 — 한 UI 스레드와 시계(TypingActivity.Now)를 같이 쓰므로 차례로 돈다</summary>
[CollectionDefinition("ui-app")]
public class UiAppCollection;

/// <summary>
/// 앱 리소스(App.xaml)로 실제 창을 띄워 보는 테스트용 UI 스레드. Application 은 프로세스에 하나뿐이라 테스트가 끝날 때까지 살려 둔다.
/// 창은 따로 만든 데스크톱에 뜬다 — 테스트를 돌리는 사람의 화면에 보이지 않고 키보드 포커스도 빼앗지 않는다
/// </summary>
internal static class UiTestHost
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devmode, int flags, uint access, IntPtr sa);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateThread(IntPtr sa, nuint stack, ThreadProc start, IntPtr arg, uint flags, out uint id);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int apartment);
    private delegate uint ThreadProc(IntPtr arg);
    private static ThreadProc? _proc;   // 스레드가 도는 동안 델리게이트가 수거되지 않게

    private static readonly Lazy<Dispatcher> Ui = new(() =>
    {
        Dispatcher? d = null;
        Exception? error = null;
        using var ready = new ManualResetEventSlim();
        // .NET 의 STA 스레드는 시작하면서 COM 이 숨은 창을 만들어 데스크톱을 바꿀 수 없다 — 스레드를 직접 만들어 데스크톱을 정한 뒤 STA 로 한다
        _proc = _ =>
        {
            try
            {
                var desktop = CreateDesktop("NubisTests-" + Environment.ProcessId, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000 /* GENERIC_ALL */, IntPtr.Zero);
                if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop)) throw new System.ComponentModel.Win32Exception();
                Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 2 /* STA */));
                d = Dispatcher.CurrentDispatcher;
                // Application 생성자가 예약하는 시작 처리(OnStartup: 단일 실행 · 로그인 · 메인 창)는 돌리지 않는다
                var startup = new List<DispatcherOperation>();
                DispatcherHookEventHandler hook = (_, e) => startup.Add(e.Operation);
                d.Hooks.OperationPosted += hook;
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                d.Hooks.OperationPosted -= hook;
                foreach (var op in startup) op.Abort();
                app.InitializeComponent();
                System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += ReleaseModifiers;
                TypingActivity.Watch();   // 앱이 시작할 때처럼 이 스레드의 창에 온 키를 본다
            }
            catch (Exception ex) { error = ex; }
            ready.Set();
            if (error == null) Dispatcher.Run();
            return 0;
        };
        if (CreateThread(IntPtr.Zero, 0, _proc, IntPtr.Zero, 0, out _) == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        ready.Wait();
        if (error != null) ExceptionDispatchInfo.Throw(error);
        return d!;
    });

    /// <summary>UI 스레드에서 실행 (예외는 그대로 올라온다). 시계는 now 로 바꿔 두고 끝나면 되돌린다</summary>
    public static void Run(Action<Clock> body) => Ui.Value.Invoke(() =>
    {
        var clock = new Clock();
        var (saved, front) = (TypingActivity.Now, ApprovalFocus.ForegroundWindow);
        ApprovalFocus.ForegroundWindow = GetActiveWindow;   // 따로 만든 데스크톱에는 전면 창이 없다 — 이 스레드의 활성 창을 전면으로 본다
        TypingActivity.Now = () => clock.Now;
        TypingActivity.EndFlow();
        // 앞 테스트가 Enter 로 창을 닫았으면 그 KEYUP 이 닫힌 창과 함께 사라져, WPF 가 다음 테스트의 첫 Enter 를 누르고 있던 키의 반복으로 본다
        typeof(KeyboardDevice).GetField("_previousKey", Any)!.SetValue(Keyboard.PrimaryDevice, Key.None);
        try { body(clock); }
        finally { TypingActivity.EndFlow(); (TypingActivity.Now, ApprovalFocus.ForegroundWindow) = (saved, front); }
    });

    public sealed class Clock
    {
        public long Now = 1_000_000;
        /// <summary>실제 시계에 맞춘다 (그 뒤로는 다시 멈춰 있다 — 느린 PC 에서도 결과가 같게)</summary>
        public void Sync() => Now = Environment.TickCount64;
    }

    /// <summary>show(모달 창을 띄우고 닫힐 때까지 기다린다)가 띄운 T 창이 화면에 그려지면 act 를 부른다. act 가 실패하면 창을 닫고 그 예외를 올린다</summary>
    /// <param name="creating">창이 아직 그려지기 전(Loaded)에 부른다 — 창을 만드는 사이에 일어난 일</param>
    public static TResult WithDialog<T, TResult>(Func<TResult> show, Action<T> act, Action<T>? creating = null) where T : Window
    {
        Exception? error = null;
        var acted = false;
        RoutedEventHandler loaded = (s, _) =>
        {
            if (s is not T w || acted) return;
            acted = true;
            creating?.Invoke(w);
            w.ContentRendered += (_, _) => w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                try
                {
                    act(w);
                    Assert.False(w.IsVisible, "창이 닫히지 않았습니다");   // 닫히지 않으면 show 가 돌아오지 않아 테스트가 멈춘다
                }
                catch (Exception ex) { error = ex; w.Close(); }
            });
        };
        Shown = loaded;
        Watch();
        try
        {
            var result = show();
            if (error != null) ExceptionDispatchInfo.Throw(error);
            Assert.True(acted, "창이 뜨지 않았습니다");
            return result;
        }
        finally { Shown = null; }
    }

    private static RoutedEventHandler? Shown;
    private static bool _watching;

    private static void Watch()
    {
        if (_watching) return;
        _watching = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) => Shown?.Invoke(s, e)));
    }

    public static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, Any)!.GetValue(o)!;

    public static void Click(ButtonBase b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    public static ButtonBase DefaultButton(DependencyObject root) => Descendants(root).OfType<System.Windows.Controls.Button>().First(b => b.IsDefault);

    /// <summary>지금(시계 기준) 친 키를 창에 바로 올린다 — 포커스 · 메시지 큐를 거치지 않는다 (그것까지 보려면 <see cref="Type"/>). 창이 버렸으면 true</summary>
    public static bool Press(Window w, Key key = Key.A)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w)!, unchecked((int)TypingActivity.Now()), key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        w.RaiseEvent(e);
        return e.Handled;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 실제 키 메시지(WM_KEYDOWN · WM_KEYUP)를 창의 메시지 큐에 넣는다 — 처리(<see cref="Pump"/>)는 하지 않는다. 숫자, 또는 Enter 하나("\r")만
    /// (글자 메시지 WM_CHAR 는 큐의 맨 뒤에 붙어, 숫자와 같이 넣은 Enter 가 글자보다 먼저 처리된다).
    /// 메시지의 시각은 실제 시계이므로 시계를 <see cref="Clock.Sync"/> 로 맞춰 둔다
    /// </summary>
    public static void Type(Window w, string keys)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        foreach (var vk in keys)
        {
            Assert.True(vk is >= '0' and <= '9' || keys == "\r");
            if (!PostMessage(hwnd, 0x100, vk, 0x00010001) || !PostMessage(hwnd, 0x101, vk, unchecked((nint)0xC0010001)))
                throw new System.ComponentModel.Win32Exception();
        }
    }

    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] keys);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);

    /// <summary>
    /// 글자로 바뀌기 직전에 Shift · Ctrl · Alt 를 뗀 상태로 만든다 — 키보드 상태는 데스크톱이 달라도 이어져, 테스트를 돌리는 사람이 Shift 를 누르고 있으면 숫자가 기호로 들어갔다.
    /// 넣을 때(<see cref="Type"/>)가 아니라 꺼낼 때 한다: 그 사이에 누른 것도 이 스레드의 상태에 반영된다
    /// </summary>
    private static void ReleaseModifiers(ref System.Windows.Interop.MSG msg, ref bool handled)
    {
        if (msg.message == 0x100 /* WM_KEYDOWN */) SetModifiers(0);
    }

    /// <summary>이 스레드가 보는 Shift · Ctrl · Alt 의 상태 (0x80 = 눌림)</summary>
    public static void SetModifiers(byte state)
    {
        var keys = new byte[256];
        if (!GetKeyboardState(keys)) return;
        foreach (var vk in new[] { 0x10, 0x11, 0x12, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 }) keys[vk] = state;
        SetKeyboardState(keys);
    }

    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            yield return c;
            foreach (var x in Descendants(c)) yield return x;
        }
    }

    /// <summary>쌓인 화면 처리를 모두 돌린다</summary>
    public static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
