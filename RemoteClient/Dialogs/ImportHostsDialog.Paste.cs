using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Nubis;

/// <summary>가져오기 창: 엑셀·CSV 붙여넣기 칸 · 앞서 읽은 목록 비우기</summary>
public partial class ImportHostsDialog
{
    /// <summary>지금 미리보기가 붙여 넣은 표에서 나온 것인지 (붙여넣기 칸을 비우면 같이 비움)</summary>
    private bool _sourceIsTable;

    /// <summary>빈 칸에 붙여 넣거나 전체를 선택해 덮어 붙이면 바로 미리보기 (앞 표의 목록이 남아 그대로 등록되지 않게)</summary>
    private void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (PasteBox.SelectionLength < PasteBox.Text.Length) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (PasteBox.Text.Trim().Length > 0) PreviewTable();
        }));
    }

    /// <summary>붙여 넣은 내용을 모두 지우면 그 표의 미리보기도 비운다</summary>
    private void OnPasteTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || !_sourceIsTable || PasteBox.Text.Trim().Length > 0) return;
        ++_loadSeq;                   // 아직 읽는 중이면 그 결과도 버린다
        ClearValue(CursorProperty);
        ClearSource();
    }

    private void OnPreviewTable(object sender, RoutedEventArgs e) => PreviewTable();

    private void PreviewTable()
    {
        var text = PasteBox.Text;
        if (text.Trim().Length == 0) { ShowStatus(L.T("붙여 넣은 내용이 없습니다."), true); PasteBox.Focus(); return; }
        Load(() => TableImport.Parse(text), L.T("엑셀·CSV"));
        _sourceIsTable = true;
    }

    private void OnClearPaste(object sender, RoutedEventArgs e)
    {
        PasteBox.Clear();
        PasteBox.Focus();
    }

    /// <summary>읽은 목록 · 미리보기 · 경고를 비운다</summary>
    private void ClearSource()
    {
        if (_plan != null)
            foreach (var row in _plan.Rows) row.PropertyChanged -= OnRowChanged;
        _source = null;
        _sourceIsTable = false;
        _plan = null;
        _view = null;
        _choices.Clear();
        RowList.ItemsSource = null;
        WarningsList.ItemsSource = null;
        WarningsBox.Visibility = Visibility.Collapsed;
        SourceStatus.Visibility = Visibility.Collapsed;
        EmptyText.Text = L.T("위에서 가져올 곳을 고르고 불러오면 여기에 미리 보여 줍니다.");
        EmptyText.Visibility = Visibility.Visible;
        UpdateSummary();
    }
}
