using System.Windows;
using System.Windows.Input;

namespace Nubis;

public partial class CredentialDialog : Window
{
    private readonly TypingGuard _guard;
    private string _password = "";

    private CredentialDialog(string target, string? user, bool canSave)
    {
        InitializeComponent();
        TargetText.Text = target;
        UserBox.Text = user ?? "";
        SaveBox.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
        if (!canSave) SaveBox.IsChecked = false;
        // 앞 탭의 창이 닫히길 기다리다 뜨거나 Claude 의 다시 연결로 뜰 수 있다 — 그때 다른 곳에 글자를 치고 있었으면 그 글자가 이 서버의 비밀번호로
        // 들어가지 않게 입력이 잠시 멈춘 뒤에 포커스를 준다 (TypingGuard). 치고 있지 않았으면 바로 받는다
        ContentRendered += (_, _) => Activate();
        _guard = TypingGuard.Attach(this,
            ready: () =>
            {
                if (_guard!.Dropped) Hint(TypingGuard.DroppedText);
                if (UserBox.IsKeyboardFocusWithin || PassBox.IsKeyboardFocusWithin) return;
                if (string.IsNullOrWhiteSpace(UserBox.Text)) Keyboard.Focus(UserBox);
                else Keyboard.Focus(PassBox);
            },
            dropped: () => Hint(TypingGuard.LockedText));
        Closed += (_, _) => PassBox.Clear();
    }

    private void Hint(string text)
    {
        GuardHint.Text = text;
        GuardHint.Visibility = Visibility.Visible;
    }

    /// <param name="canSave">"이 호스트에 저장" 체크박스 표시 (저장된 호스트일 때)</param>
    public static (string User, string Password, bool Save)? Ask(Window? owner, string target, string? user, bool canSave = false)
    {
        var dlg = new CredentialDialog(target, user, canSave);
        if (owner != null && owner.IsLoaded) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Dialog.RestoreIfMinimized(dlg.Owner);
        return dlg.ShowDialog() == true ? (dlg.UserBox.Text.Trim(), dlg._password, canSave && dlg.SaveBox.IsChecked == true) : null;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_guard.HoldSubmit(out var warn))
        {
            if (warn) Hint(TypingGuard.HeldText);
            return;
        }
        if (string.IsNullOrWhiteSpace(UserBox.Text)) { UserBox.Focus(); return; }
        // 창이 닫힐 때(Closed) 비밀번호 칸을 비우고, 그것은 ShowDialog 가 돌아오기 전이다 — 값은 닫기 전에 꺼내 둔다
        _password = PassBox.Password;
        DialogResult = true;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
