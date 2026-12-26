using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Nubis;

/// <summary>호스트 목록 그룹 머리글의 키보드 조작 — 접힌 그룹(클라우드 그룹은 처음에 접혀 있음)을 마우스 없이 펼 수 있게</summary>
public partial class MainWindow
{
    /// <summary>키보드 포커스가 그룹 머리글에 있으면 그 그룹 (머리글 안의 동기화 버튼은 제외)</summary>
    private static HostGroup? FocusedGroup() =>
        Keyboard.FocusedElement is PeerBorder { Name: "header", DataContext: HostGroup g } ? g : null;

    /// <summary>Enter · Space = 접기·펼치기, ← = 접기, → = 펼치기, ↑↓ = 이전·다음 머리글 (펼친 그룹에서 ↓ 는 그 그룹의 첫 카드). 처리했으면 true</summary>
    private bool HandleGroupHeaderKey(Key key, HostGroup g)
    {
        switch (key)
        {
            case Key.Enter or Key.Space:
                ToggleGroup(g);
                return true;
            case Key.Left or Key.Right:
                if (g.IsCollapsed == (key == Key.Right)) ToggleGroup(g);
                return true;
            case Key.Down when !g.IsCollapsed && g.Hosts.Count > 0:
                SetHighlight(g.Hosts[0], CardRows().FindIndex(r => r.GroupKey == g.Key));
                _highlightPicked = true;
                HostRows.Focus();
                return true;
            case Key.Up or Key.Down:
                var i = _groups.FindIndex(x => x.Key == g.Key) + (key == Key.Down ? 1 : -1);
                if (i >= 0 && i < _groups.Count) FocusGroupHeader(_groups[i].Key);
                return true;
        }
        return false;
    }

    /// <summary>그 그룹의 머리글로 포커스 (화면 밖이면 스크롤). 목록을 방금 다시 만들었어도 되게 배치가 끝난 뒤에 옮긴다</summary>
    private void FocusGroupHeader(string key) => Dispatcher.BeginInvoke(() =>
    {
        if (HostRows.ItemsSource is not List<object> rows) return;
        var i = rows.FindIndex(r => r is HostGroup g && g.Key == key);
        if (i < 0) return;
        HostRows.UpdateLayout();
        HostRows.ScrollIntoView(rows[i]);
        HostRows.UpdateLayout();
        if (HostRows.ItemContainerGenerator.ContainerFromIndex(i) is { } c) FindVisual<PeerBorder>(c)?.Focus();
    }, DispatcherPriority.Loaded);
}
