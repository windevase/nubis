using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace Nubis;

/// <summary>점프 서버 고르기 창의 한 줄. CanPick 이 false 면 Reason 에 이유</summary>
internal sealed record JumpChoice(Guid Id, string Name, string Detail, bool CanPick, string? Reason);

/// <summary>
/// 호스트 편집의 점프 서버(ProxyJump) 고르기 — 검색 칸 + 가상화 목록.
/// 예전에는 모든 SSH 호스트를 메뉴 항목으로 만들어, 호스트가 수천 개면 버튼을 누를 때 앱이 몇 초 멈췄다
/// </summary>
public partial class JumpPickerDialog : Window
{
    private readonly IReadOnlyList<JumpChoice> _all;
    private Guid? _picked;

    private JumpPickerDialog(IReadOnlyList<JumpChoice> choices, Guid? current)
    {
        InitializeComponent();
        _all = choices;
        Reload(current);
        Loaded += (_, _) => FilterBox.Focus();
    }

    /// <summary>
    /// 고를 수 있는 SSH 호스트 (그룹 · 이름 순, 편집 중인 호스트 자신은 제외).
    /// 점프 서버는 한 단계만 지원(AttachJump) — 자기도 점프 서버를 거치는 호스트는 점프 서버로 쓰면 그 점프 없이 직접 붙어
    /// 연결되지 않으므로 고르지 못하게 한다 (이미 지정돼 있으면 그대로 고를 수 있다)
    /// </summary>
    internal static List<JumpChoice> Choices(IEnumerable<HostEntry> hosts, HostEntry? editing, Guid? current) =>
        hosts.Where(h => h.Protocol == Protocol.Ssh && !ReferenceEquals(h, editing))
            .OrderBy(h => h.Group, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(h =>
            {
                var nested = h.JumpHostId != null && h.Id != current;
                return new JumpChoice(h.Id, h.DisplayName, h.Address + (h.Group.Length > 0 ? $"  · {h.Group}" : ""), !nested,
                    nested ? L.T("이 호스트도 점프 서버를 거쳐 접속합니다. 점프 서버는 한 단계만 지원합니다.") : null);
            }).ToList();

    /// <summary>검색어(공백으로 나눈 단어가 모두 이름 · 주소 · 그룹에 있는 것)로 거르기</summary>
    internal static List<JumpChoice> Filter(IReadOnlyList<JumpChoice> all, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return all.Where(c => words.All(w => c.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || c.Detail.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    private void Reload(Guid? select)
    {
        var q = FilterBox.Text.Trim();
        var items = Filter(_all, q);
        HostList.ItemsSource = items;
        // 지금 쓰는 호스트만 미리 고른다. 검색어를 입력했으면 첫 결과를 골라 "검색 → Enter" 로 바로 고를 수 있게 (VaultPickerDialog 와 같음)
        HostList.SelectedItem = items.FirstOrDefault(c => c.Id == select && c.CanPick) ?? (q.Length > 0 ? items.FirstOrDefault(c => c.CanPick) : null);
        if (HostList.SelectedItem != null) HostList.ScrollIntoView(HostList.SelectedItem);
        EmptyText.Text = _all.Count == 0 ? L.T("점프 서버로 쓸 SSH 호스트가 없습니다") : L.T("검색 결과가 없습니다");
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>골랐으면 true 와 고른 호스트 Id (null = 없음, 바로 연결), 취소하면 false</summary>
    public static bool Pick(Window owner, IEnumerable<HostEntry> hosts, HostEntry? editing, Guid? current, out Guid? picked)
    {
        var dlg = new JumpPickerDialog(Choices(hosts, editing, current), current) { Owner = owner };
        var ok = dlg.ShowDialog() == true;
        picked = dlg._picked;
        return ok;
    }

    private void OnFilterChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        Reload((HostList.SelectedItem as JumpChoice)?.Id);

    /// <summary>검색 칸에서 ↑↓ 로 목록 이동 (고를 수 없는 호스트는 건너뜀), Enter 로 선택</summary>
    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Up) || HostList.ItemsSource is not List<JumpChoice> items) return;
        e.Handled = true;
        var step = e.Key == Key.Down ? 1 : -1;
        for (var i = HostList.SelectedIndex < 0 && step < 0 ? items.Count - 1 : HostList.SelectedIndex + step; i >= 0 && i < items.Count; i += step)
        {
            if (!items[i].CanPick) continue;
            HostList.SelectedIndex = i;
            HostList.ScrollIntoView(items[i]);
            return;
        }
    }

    private void OnNone(object sender, RoutedEventArgs e) { _picked = null; DialogResult = true; }

    private void OnOk(object sender, RoutedEventArgs e) => Accept(HostList.SelectedItem as JumpChoice);

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e) => Accept((e.OriginalSource as FrameworkElement)?.DataContext as JumpChoice);

    private void Accept(JumpChoice? c)
    {
        if (c is not { CanPick: true }) return;
        _picked = c.Id;
        DialogResult = true;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
