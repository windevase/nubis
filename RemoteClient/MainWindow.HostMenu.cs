using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Nubis;

/// <summary>호스트 카드 우클릭 메뉴 · 카드 위 버튼의 동작 (MainWindow.Hosts.cs 에서 분리)</summary>
public partial class MainWindow
{
    /// <summary>카드(또는 공유 우클릭 메뉴의 대상 카드)의 호스트</summary>
    private static HostEntry? HostOf(object sender)
    {
        // 메뉴를 연 호스트를 먼저 — 메뉴가 떠 있는 사이 목록이 다시 만들어지면(자동 동기화 · Claude 의 변경) 카드의 DataContext 는 끊긴다
        if (sender is MenuItem { Parent: ContextMenu menu })
            return menu.Tag as HostEntry ?? (menu.PlacementTarget as FrameworkElement)?.DataContext as HostEntry;
        return (sender as FrameworkElement)?.DataContext as HostEntry;
    }

    /// <summary>메뉴 · 카드 버튼으로 실행할 호스트. 메뉴가 떠 있는 사이 목록에서 사라졌으면 알리고 null</summary>
    private HostEntry? ActionHostOf(object sender)
    {
        if (HostOf(sender) is not { } h) return null;
        if (_hosts.Contains(h)) return h;
        Toast.Show(L.F("'{0}' 호스트는 목록에서 지워졌습니다.", h.DisplayName), ToastKind.Warning);
        return null;
    }

    private void OnEditHost(object sender, RoutedEventArgs e) { if (ActionHostOf(sender) is { } h) OpenEditor(h); }
    private void OnMenuConnect(object sender, RoutedEventArgs e) { if (ActionHostOf(sender) is { } h) Connect(h); }
    private void OnMenuConnectPublic(object sender, RoutedEventArgs e) { if (ActionHostOf(sender) is { } h) Connect(h, usePublic: true); }
    private void OnMenuConnectPrivate(object sender, RoutedEventArgs e) { if (ActionHostOf(sender) is { } h) Connect(h, usePublic: false); }

    /// <summary>공유 우클릭 메뉴: 공인 IP 가 있는 호스트에만 "공인/사설 IP 로 연결" 표시</summary>
    private void OnHostMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: HostEntry h } } menu) return;
        menu.Tag = h;   // 실행할 호스트를 잡아 둔다 (HostOf — 닫히면 OnSharedMenuClosed 가 비운다)
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.Visibility = (item.Tag as string) switch
            {
                "public" => h.HasPublicIp && !h.UsePublicIp ? Visibility.Visible : Visibility.Collapsed,
                "private" => h.HasPublicIp && h.UsePublicIp ? Visibility.Visible : Visibility.Collapsed,
                _ => Visibility.Visible,
            };
            if ((item.Tag as string) == "fav") item.Header = h.Favorite ? L.T("즐겨찾기 해제") : L.T("즐겨찾기에 추가");
            if ((item.Tag as string) == "public") item.Header = L.F("공인 IP로 연결 ({0})", h.PublicIp);
            if ((item.Tag as string) == "private") item.Header = L.F("사설 IP로 연결 ({0})", h.PrimaryAddress);
        }
    }
    private void OnMenuEdit(object sender, RoutedEventArgs e) { if (ActionHostOf(sender) is { } h) OpenEditor(h); }

    private void OnMenuFavorite(object sender, RoutedEventArgs e)
    {
        if (ActionHostOf(sender) is not { } h) return;
        h.Favorite = !h.Favorite;
        SaveHosts();
        RefreshHosts();
    }

    private void OnMenuDelete(object sender, RoutedEventArgs e) { if (ActionHostOf(sender) is { } h) DeleteHost(h); }
}
