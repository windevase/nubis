using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace Nubis;

/// <summary>호스트 목록을 다시 만들 때 보던 위치 유지 (MainWindow.Hosts.cs RebuildRows 에서 부른다)</summary>
public partial class MainWindow
{
    /// <summary>
    /// 화면 맨 위에 보이던 줄. 픽셀 오프셋만 되살리면, 가상화 목록이 아직 그리지 않은 줄의 높이를 평균으로 어림하므로
    /// 새 목록의 같은 오프셋이 다른 줄이 되어 보던 카드가 밀렸다 — 바로 이어 클릭하면 엉뚱한 호스트를 누르게 된다.
    /// Hosts 가 비어 있으면 그룹 머리글. Y = 목록 위쪽에서 그 줄까지의 거리
    /// </summary>
    internal sealed record ScrollAnchor(string GroupKey, IReadOnlyList<HostEntry> Hosts, double Y);

    // 되살리기를 기다리는 위치 (새 목록이 배치되기 전에 또 새로 고치면 이어 쓴다)
    private ScrollAnchor? _scrollAnchor;
    private int _scrollRestoreId;

    private ScrollAnchor? CaptureScrollAnchor(ScrollViewer sv)
    {
        if (FindVisual<VirtualizingStackPanel>(HostRows) is not { } panel) return null;
        ScrollAnchor? top = null;
        foreach (var c in panel.Children.OfType<ListBoxItem>())
        {
            // 재사용을 기다리는(화면에 없는) 컨테이너는 제외
            var item = HostRows.ItemContainerGenerator.ItemFromContainer(c);
            if (item is not (HostGroup or CardRow) || !c.IsVisible) continue;
            var y = c.TransformToAncestor(sv).Transform(new Point()).Y;
            if (y + c.ActualHeight <= 8 || (top != null && y >= top.Y)) continue;   // 8 = 목록 위 여백에 걸친 만큼은 안 보이는 것으로
            top = item is CardRow r ? new ScrollAnchor(r.GroupKey, r.Hosts, y) : new ScrollAnchor(((HostGroup)item).Key, Array.Empty<HostEntry>(), y);
        }
        return top;
    }

    /// <summary>새 줄 목록에서 보던 줄. 그룹이 접혔거나 그 호스트가 없어졌으면 그룹 머리글, 그룹도 없으면 -1</summary>
    internal static int FindAnchorRow(IReadOnlyList<object> rows, ScrollAnchor anchor)
    {
        var header = -1;
        var best = -1;
        var bestRank = int.MaxValue;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i] is HostGroup g) { if (g.Key == anchor.GroupKey) header = i; continue; }
            if (rows[i] is not CardRow r || r.GroupKey != anchor.GroupKey) continue;
            // 줄의 첫 카드가 있는 줄을 먼저, 없어졌으면 다음 카드
            for (var k = 0; k < anchor.Hosts.Count && k < bestRank; k++)
                if (r.Hosts.Contains(anchor.Hosts[k])) { best = i; bestRank = k; }
        }
        return best >= 0 ? best : header;
    }

    /// <summary>그 호스트가 있는 카드 줄 (CardRows 순번). 같은 그룹의 줄을 먼저, 없으면 처음 나온 줄, 없으면 -1</summary>
    internal static int FindCardRow(List<CardRow> rows, HostEntry h, string? groupKey)
    {
        var same = groupKey == null ? -1 : rows.FindIndex(r => r.GroupKey == groupKey && r.Hosts.Contains(h));
        return same >= 0 ? same : rows.FindIndex(r => r.Hosts.Contains(h));
    }

    private void RestoreScroll(ScrollViewer sv, ScrollAnchor? anchor, double offset)
    {
        _scrollAnchor = anchor;
        var id = ++_scrollRestoreId;
        Dispatcher.BeginInvoke(() =>
        {
            if (id != _scrollRestoreId) return;   // 그 사이 또 새로 고침 — 마지막 것만
            _scrollAnchor = null;
            if (anchor == null || HostRows.ItemsSource is not List<object> rows || FindAnchorRow(rows, anchor) is not (>= 0 and var index))
            {
                sv.ScrollToVerticalOffset(offset);
                return;
            }
            // 높이를 어림한 위치라 한 번에 맞지 않을 수 있다 — 그 줄을 화면에 올린 뒤 실제 위치를 재서 차이만큼 옮긴다
            HostRows.UpdateLayout();
            HostRows.ScrollIntoView(rows[index]);
            for (var i = 0; i < 4; i++)
            {
                HostRows.UpdateLayout();
                if (HostRows.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement c) break;
                // 접힌 그룹의 머리글로 대신 맞출 때는 위로 넘어간 만큼을 따르지 않고 머리글이 보이게
                var want = rows[index] is HostGroup && anchor.Hosts.Count > 0 ? 0 : anchor.Y;
                var diff = c.TransformToAncestor(sv).Transform(new Point()).Y - want;
                if (Math.Abs(diff) < 1) break;
                sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset + diff));
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>카드 폭: 기본 290, 목록이 그보다 좁으면(좌우 여백 44 · 카드 간격 12 를 뺀 자리) 그 폭 (최소 160)</summary>
    internal static double CardWidthFor(double listWidth) => Math.Clamp(Math.Floor(listWidth - 44 - 12), 160, CardSlotWidth - 12);

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindVisual<T>(c) is { } found) return found;
        }
        return null;
    }
}
