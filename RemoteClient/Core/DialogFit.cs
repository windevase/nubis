using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nubis;

/// <summary>
/// 대화상자를 화면(모니터 작업 영역) 안에 맞춘다: &lt;Window l:DialogFit.Enabled="True"&gt;.
/// 내용이 길거나 화면이 작으면(1080p · 150% 배율이면 작업 영역 높이가 약 680) SizeToContent 창이 화면보다 커져
/// 맨 아래 버튼 줄이 화면 밖으로 나갔다. 창 높이를 작업 영역으로 제한하고, 넘친 창은 작업 영역 안으로 옮긴다.
/// 창 쪽 XAML 은 본문만 ScrollViewer 로 감싸고(행 높이 *) 버튼 줄은 그 밖(행 높이 Auto)에 둔다 — 그래야 버튼이 늘 보인다.
/// XAML 에 MaxHeight 를 적어 두었으면 그 값과 작업 영역 중 작은 쪽을 쓴다.
/// </summary>
public static class DialogFit
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(DialogFit), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool value) => o.SetValue(EnabledProperty, value);

    /// <summary>테스트용: 실제 모니터 대신 쓸 작업 영역 (물리 픽셀)</summary>
    internal static Int32Rect? WorkAreaOverride { get; set; }

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window w || !(bool)e.NewValue) return;
        var designMax = double.PositiveInfinity;
        var monitor = IntPtr.Zero;

        // 이벤트는 모두 이 창 자신의 것이라 창과 함께 사라진다 (해제할 것 없음)
        void Limit(IntPtr near)
        {
            monitor = MonitorFromWindow(near, MONITOR_DEFAULTTONEAREST);
            if (WorkAreaOf(monitor) is { } work)
                w.MaxHeight = MaxHeightFor(work.Height, VisualTreeHelper.GetDpi(w).DpiScaleY, designMax, w.MinHeight);
        }
        void KeepInside()
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero || w.WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var r)) return;
            if (WorkAreaOf(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)) is not { } work) return;
            var top = ClampTop(r.Top, r.Bottom - r.Top, work.Y, work.Height);
            if (top != r.Top) SetWindowPos(hwnd, IntPtr.Zero, r.Left, top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        w.SourceInitialized += (_, _) =>
        {
            designMax = w.MaxHeight;
            // 아직 자리를 잡기 전일 수 있으므로 주인 창이 있는 모니터를 기준으로 (주인 창 가운데에 뜬다)
            var owner = w.Owner != null ? new WindowInteropHelper(w.Owner).Handle : IntPtr.Zero;
            Limit(owner != IntPtr.Zero ? owner : new WindowInteropHelper(w).Handle);
        };
        w.Loaded += (_, _) => KeepInside();
        // 오류 문구가 생기는 등으로 창이 아래로 길어지면 버튼이 화면 밖으로 나가지 않게 올린다
        // (SizeChanged 때는 아직 HWND 크기가 바뀌기 전이라 배치가 끝난 뒤에)
        w.SizeChanged += (_, a) =>
        {
            if (w.IsLoaded && a.HeightChanged && a.NewSize.Height > a.PreviousSize.Height)
                w.Dispatcher.BeginInvoke(KeepInside, System.Windows.Threading.DispatcherPriority.Loaded);
        };
        w.DpiChanged += (_, _) => { Limit(new WindowInteropHelper(w).Handle); };
        w.LocationChanged += (_, _) =>
        {
            // 다른 모니터로 끌어 옮기면 그 모니터의 작업 영역으로
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd != IntPtr.Zero && w.IsLoaded && MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) != monitor) Limit(hwnd);
        };
    }

    /// <summary>창 최대 높이(DIP): 작업 영역 높이(물리 픽셀 ÷ 배율)와 XAML 에 적은 값 중 작은 쪽, 창 최소 높이보다는 작지 않게</summary>
    internal static double MaxHeightFor(double workHeightPx, double dpiScale, double designMax, double minHeight)
    {
        if (!(workHeightPx > 0)) return designMax;
        if (!(dpiScale > 0)) dpiScale = 1;
        return Math.Max(minHeight, Math.Min(designMax, Math.Floor(workHeightPx / dpiScale)));
    }

    /// <summary>창 위쪽 좌표: 아래로 넘치면 올리고, 그래도 넘치면 작업 영역 맨 위에 (위쪽이 가려지지 않게)</summary>
    internal static int ClampTop(int top, int height, int workTop, int workHeight) =>
        Math.Max(workTop, Math.Min(top, workTop + workHeight - height));

    private static Int32Rect? WorkAreaOf(IntPtr monitor)
    {
        if (WorkAreaOverride is { } fake) return fake;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        var r = info.rcWork;
        return r.Bottom > r.Top && r.Right > r.Left ? new Int32Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : null;
    }

    private const int MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
