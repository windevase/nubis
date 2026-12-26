using System.Windows;
using System.Windows.Input;

namespace Nubis;

/// <summary>한 줄 입력 대화상자 (새 폴더, 이름 변경 등)</summary>
public partial class PromptDialog : Window
{
    private bool _allowEmpty;
    private PromptDialog() => InitializeComponent();

    /// <param name="fileName">파일 이름이면 true — 확장자 앞까지만 선택해 둔다. 탭·그룹 이름("10.0.0.5" 등)은 전체 선택</param>
    public static string? Ask(Window? owner, string title, string label, string initial = "", bool allowEmpty = false, bool fileName = false)
    {
        var dlg = new PromptDialog { _allowEmpty = allowEmpty };
        if (owner != null && owner.IsLoaded) dlg.Owner = owner;
        else
        {
            // 주인 창이 없으면 작업 표시줄에 보이게 (다른 창 뒤에 숨지 않게)
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowInTaskbar = true;
        }
        dlg.TitleText.Text = title;
        dlg.LabelText.Text = label;
        dlg.InputBox.Text = initial;
        dlg.Loaded += (_, _) =>
        {
            dlg.InputBox.Focus();
            dlg.InputBox.Select(0, SelectLength(initial, fileName));
        };
        // 주인 창이 최소화돼 있으면 CenterOwner 가 화면 밖(-32000) 기준이 되므로 먼저 되돌린다 (MessageDialog 와 같음)
        Dialog.RestoreIfMinimized(dlg.Owner);
        return dlg.ShowDialog() == true ? dlg.InputBox.Text.Trim() : null;
    }

    /// <summary>처음에 선택해 둘 글자 수: 파일 이름은 확장자 앞까지, 그 밖은 전체</summary>
    internal static int SelectLength(string initial, bool fileName)
    {
        var dot = fileName ? initial.LastIndexOf('.') : -1;
        return dot > 0 ? dot : initial.Length;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!_allowEmpty && string.IsNullOrWhiteSpace(InputBox.Text)) { InputBox.Focus(); return; }
        DialogResult = true;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
