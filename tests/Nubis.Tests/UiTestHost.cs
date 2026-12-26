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
        var saved = TypingActivity.Now;
        TypingActivity.Now = () => clock.Now;
        TypingActivity.EndFlow();
        try { body(clock); }
        finally { TypingActivity.EndFlow(); TypingActivity.Now = saved; }
    });

    public sealed class Clock { public long Now = 1_000_000; }

    /// <summary>show(모달 창을 띄우고 닫힐 때까지 기다린다)가 띄운 T 창이 화면에 그려지면 act 를 부른다. act 가 실패하면 창을 닫고 그 예외를 올린다</summary>
    public static TResult WithDialog<T, TResult>(Func<TResult> show, Action<T> act) where T : Window
    {
        Exception? error = null;
        var acted = false;
        RoutedEventHandler loaded = (s, _) =>
        {
            if (s is not T w || acted) return;
            acted = true;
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

    /// <summary>창에 키 누름을 보낸다. 창이 버렸으면 true</summary>
    public static bool Press(Window w, Key key = Key.A)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        w.RaiseEvent(e);
        return e.Handled;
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
