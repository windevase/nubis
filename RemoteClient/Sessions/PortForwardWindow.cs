using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Nubis;

/// <summary>
/// SSH 탭의 포워딩 창 (도구 막대 버튼): 지금 걸린 포워딩 — 상태 · 로컬 주소 복사 · 브라우저로 열기 · 켜기/끄기 · 이 탭에서만 임시 추가.
/// 터미널(WebView2)은 HWND 라 창 안 WPF 오버레이가 그 아래로 숨으므로 명령 팔레트처럼 소유된 별도 창으로 띄운다.
/// AllowsTransparency 를 쓰지 않는다 (모서리 · 테두리는 Windows 11 DWM). 다른 곳을 누르면 닫힌다
/// </summary>
internal sealed class PortForwardWindow : Window
{
    private static PortForwardWindow? _current;
    private static readonly Color DwmBorder = Color.FromRgb(0x3A, 0x3E, 0x48);

    private SshSessionView? _view;
    private readonly Border _frame;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _empty;
    private readonly PortForwardForm _form;
    private bool _closing, _closed;

    // 버튼을 눌러 닫을 때: 마우스를 누르는 순간 창이 비활성화돼 먼저 닫히고, 이어지는 버튼 클릭(Toggle)이 다시 열어 버린다 —
    // 방금 비활성화로 닫힌 같은 탭의 Toggle 은 다시 열지 않는다 (탭을 붙잡지 않게 약한 참조)
    private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(600);
    private static WeakReference<SshSessionView>? _lastDeactivatedView;
    private static long _lastDeactivatedTick;

    /// <summary>방금(<see cref="ReopenGuard"/> 안에) 비활성화로 닫힌 창이 같은 탭의 것이었는가 — Toggle 이 다시 열지 않을 때</summary>
    internal static bool IsReopenClick(bool sameView, long lastDeactivatedTick, long nowTick) =>
        sameView && nowTick - lastDeactivatedTick >= 0 && nowTick - lastDeactivatedTick < (long)ReopenGuard.TotalMilliseconds;

    /// <summary>열려 있으면 닫고, 아니면 이 탭의 창을 연다</summary>
    public static void Toggle(Window owner, FrameworkElement anchor, SshSessionView view)
    {
        if (_current == null && _lastDeactivatedView is { } last &&
            IsReopenClick(last.TryGetTarget(out var lv) && ReferenceEquals(lv, view), _lastDeactivatedTick, Environment.TickCount64))
        {
            _lastDeactivatedView = null;
            return;
        }
        if (_current is { } open)
        {
            var same = ReferenceEquals(open._view, view);
            open.CloseOnce();
            if (same) return;
        }
        var w = new PortForwardWindow(owner, view);
        _current = w;
        w.Place(anchor);
        w.Show();
        w.Activate();
    }

    /// <summary>이 탭의 창이 열려 있으면 목록을 다시 그린다 (상태가 바뀜)</summary>
    public static void RefreshFor(SshSessionView view)
    {
        if (_current is { _closed: false } w && ReferenceEquals(w._view, view)) w.Refresh();
    }

    /// <summary>이 탭의 창이 열려 있으면 닫는다 (탭을 닫음 — 닫힌 탭에 임시 포워딩을 추가하지 못하게)</summary>
    public static void CloseFor(SshSessionView view)
    {
        if (_current is { _closed: false } w && ReferenceEquals(w._view, view)) w.CloseOnce();
    }

    private PortForwardWindow(Window owner, SshSessionView view)
    {
        _view = view;
        Owner = owner;
        var res = Application.Current.Resources;
        Title = L.T("포트 포워딩");
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        Background = (Brush)res["OverlayBg"];
        Foreground = (Brush)res["Text"];
        FontFamily = (FontFamily)res["UiFont"];
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var header = new TextBlock { Text = L.F("포트 포워딩 — {0}", view.HostDisplayName), Style = (Style)res["TextBodyStrong"], TextTrimming = TextTrimming.CharacterEllipsis };
        var sub = new TextBlock
        {
            Text = L.T("이 탭의 SSH 연결로 이 PC 의 127.0.0.1 에만 엽니다 (다른 PC 는 쓸 수 없음). 탭을 닫거나 연결이 끊기면 닫히고, 다시 연결되면 다시 열립니다."),
            Style = (Style)res["TextCaption"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 12),
        };
        _empty = new TextBlock
        {
            Text = L.T("이 호스트에 저장된 포워딩이 없습니다. 아래에서 이 탭에만 임시로 추가하거나, 호스트 편집의 '포트 포워딩' 에 저장하세요."),
            Style = (Style)res["TextCaption"],
            Foreground = (Brush)res["TextTertiary"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        };
        var addLabel = new TextBlock { Text = L.T("이 탭에서만 임시 추가 (저장하지 않음)"), Style = (Style)res["FieldLabel"], Margin = new Thickness(0, 14, 0, 8) };
        _form = new PortForwardForm(L.T("열기"))
        {
            Submit = rule => _view?.Forwards.AddTemporary(rule).Error,
        };
        var hint = new TextBlock
        {
            Text = L.T("계속 쓸 규칙은 호스트 편집 → 포트 포워딩에 저장하면 연결할 때마다 자동으로 열립니다."),
            Style = (Style)res["TextCaption"],
            Foreground = (Brush)res["TextTertiary"],
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(sub);
        stack.Children.Add(_empty);
        stack.Children.Add(new ScrollViewer { Content = _rows, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        stack.Children.Add(addLabel);
        stack.Children.Add(_form);
        stack.Children.Add(hint);
        _frame = new Border
        {
            BorderBrush = (Brush)res["StrokeStrong"],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 16),
            Child = stack,
        };
        Content = _frame;
        SourceInitialized += (_, _) =>
        {
            if (WindowBackdrop.RoundCorners(new WindowInteropHelper(this).Handle, DwmBorder)) _frame.BorderThickness = new Thickness(0);
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseOnce(); } };
        Refresh();
    }

    /// <summary>버튼 오른쪽에 (화면 좌표 → DIP). 아래가 모자라면 위로 올린다</summary>
    private void Place(FrameworkElement anchor)
    {
        try
        {
            var device = anchor.PointToScreen(new Point(anchor.ActualWidth + 6, 0));
            var p = device;
            // 앵커(버튼)가 있는 모니터의 작업 영역 안으로 — 주 모니터(SystemParameters.WorkArea)가 아니라
            var area = SystemParameters.WorkArea;
            if (PresentationSource.FromVisual(anchor) is { CompositionTarget: { } ct })
            {
                p = ct.TransformFromDevice.Transform(device);
                area = MonitorWorkAreaDip(device, ct.TransformFromDevice) ?? area;
            }
            Left = p.X;
            Top = p.Y;
            Loaded += (_, _) =>
            {
                var (l, t) = ClampToArea(Left, Top, ActualWidth, ActualHeight, area);
                Left = l;
                Top = t;
            };
        }
        catch (InvalidOperationException) { WindowStartupLocation = WindowStartupLocation.CenterOwner; }
    }

    /// <summary>화면(물리 픽셀) 좌표가 속한 모니터의 작업 영역을 DIP 로. 모니터 정보를 못 읽으면 null</summary>
    private static Rect? MonitorWorkAreaDip(Point devicePoint, Matrix fromDevice)
    {
        try
        {
            var wa = System.Windows.Forms.Screen.FromPoint(
                new System.Drawing.Point((int)Math.Round(devicePoint.X), (int)Math.Round(devicePoint.Y))).WorkingArea;
            return new Rect(fromDevice.Transform(new Point(wa.Left, wa.Top)), fromDevice.Transform(new Point(wa.Right, wa.Bottom)));
        }
        catch { return null; }
    }

    /// <summary>창(폭 · 높이)이 area 를 벗어나면 안쪽으로 (아래 · 오른쪽 여백 8). 위 · 왼쪽 가장자리는 area 안으로</summary>
    internal static (double Left, double Top) ClampToArea(double left, double top, double width, double height, Rect area)
    {
        if (top + height > area.Bottom) top = Math.Max(area.Top, area.Bottom - height - 8);
        if (left + width > area.Right) left = Math.Max(area.Left, area.Right - width - 8);
        return (left, top);
    }

    /// <param name="force">모양이 같아도 행을 다시 만든다 (켜기/끄기가 거부돼 스위치 표시를 되돌릴 때)</param>
    private void Refresh(bool force = false)
    {
        if (_view == null) return;
        var items = _view.Forwards.Items;
        _empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 포워딩으로 연결이 들어올 때마다 불린다 — 행을 다시 만들면 누르던 버튼(복사 · 끄기)의 클릭과 키보드 포커스가 사라지므로,
        // 행의 모양(버튼 구성)이 그대로면 상태 문구만 고친다
        var shapes = items.Select(RowShape).ToList();
        if (!force && shapes.SequenceEqual(_shapes))
        {
            for (var i = 0; i < items.Count; i++) SetRowState((PortForwardRow)_rows.Children[i], items[i]);
            return;
        }
        _shapes = shapes;
        _rows.Children.Clear();
        foreach (var f in items) _rows.Children.Add(BuildRow(f));
    }

    private List<string> _shapes = [];

    /// <summary>행의 주소 · 이름 · 버튼 구성을 정하는 값들 — 연결 수 · 오류 문구처럼 상태 문구만 바뀌면 같다</summary>
    internal static string RowShape(ActiveForward f) =>
        string.Join("\n", f.Id, f.State == ForwardState.Open, f.Temporary, f.Enabled, f.LocalAddress, f.Rule.TargetHost, f.Rule.TargetPort, f.Rule.Name);

    private static void SetRowState(PortForwardRow row, ActiveForward f)
    {
        var temp = f.Temporary ? L.T("임시") + " · " : "";
        switch (f.State)
        {
            case ForwardState.Open:
                var conn = f.Connections > 0 ? L.F("열림 · 연결 {0}번", f.Connections) : L.T("열림");
                row.SetState(PortForwardRowState.Open, temp + (f.Error != null ? conn + " · " + L.F("마지막 연결 실패: {0}", f.Error) : conn));
                break;
            case ForwardState.Waiting:
                row.SetState(PortForwardRowState.Waiting, temp + L.T("SSH 가 연결되면 열립니다"));
                break;
            case ForwardState.Failed:
                row.SetState(PortForwardRowState.Failed, temp + (f.Error ?? L.T("열지 못했습니다")));
                break;
            default:
                row.SetState(PortForwardRowState.Off, temp + L.T("꺼짐"));
                break;
        }
    }

    private PortForwardRow BuildRow(ActiveForward f)
    {
        var view = _view!;
        var r = f.Rule;
        var row = new PortForwardRow(f.LocalAddress, PortForwards.TargetAddress(r.TargetHost, r.TargetPort), r.Name);
        SetRowState(row, f);
        if (f.State == ForwardState.Open)
        {
            row.AddAction("", L.F("{0} 복사", f.LocalAddress), () =>
            {
                try
                {
                    Clipboard.SetText(f.LocalAddress);
                    Toast.Show(L.F("{0} 을(를) 복사했습니다", f.LocalAddress), ToastKind.Success);
                }
                catch (Exception ex) { Toast.Show(L.F("복사하지 못했습니다: {0}", ex.Message), ToastKind.Error); }
            });
            if (PortForwards.BrowserUrl(r) is { } url)
                row.AddAction("", L.F("브라우저로 열기 ({0})", url), () =>
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
                    catch (Exception ex) { Toast.Show(L.F("브라우저를 열지 못했습니다: {0}", ex.Message), ToastKind.Error); }
                });
        }
        if (f.Temporary)
            row.AddAction("", L.T("이 임시 포워딩 닫기"), () => view.Forwards.Remove(f));
        else
            row.AddToggle(f.Enabled, L.T("이 탭에서 켜기/끄기"), on =>
            {
                if (view.Forwards.SetEnabled(f, on) is { } err)
                {
                    Toast.Show(err, ToastKind.Warning);
                    Refresh(force: true);
                }
            });
        return row;
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        // 직접 닫는 중(Esc · 같은 버튼 Toggle)이 아닐 때만 — 바깥을 눌러 닫힌 것이라면 이어지는 버튼 클릭이 다시 열지 않게 기록
        if (!_closing && _view != null)
        {
            _lastDeactivatedView = new WeakReference<SshSessionView>(_view);
            _lastDeactivatedTick = Environment.TickCount64;
        }
        CloseOnce();
    }

    private void CloseOnce()
    {
        if (_closing) return;
        _closing = true;
        // Deactivated 처리 중에 바로 Close 하면 WPF 가 예외를 낼 수 있어 한 박자 늦춘다
        Dispatcher.BeginInvoke(() => { if (!_closed) Close(); }, DispatcherPriority.Normal);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _closing = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closed = true;
        if (ReferenceEquals(_current, this)) _current = null;
        _rows.Children.Clear();
        _form.Submit = null;
        _view = null;   // 닫힌 탭(세션 뷰)을 붙잡지 않게
    }
}
