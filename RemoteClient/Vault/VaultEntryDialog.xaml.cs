using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace Nubis;

/// <summary>
/// Vault 계정 추가·수정 (사용자명 + 비밀번호 및/또는 SSH 키).
/// 수정할 때 저장된 비밀 값은 화면에 보여주지 않으며, 칸을 비워 두면 기존 값을 유지한다.
/// </summary>
public partial class VaultEntryDialog : Window
{
    private readonly VaultEntry _entry;
    private readonly bool _isNew;

    private VaultEntryDialog(VaultEntry entry, bool isNew)
    {
        InitializeComponent();
        _entry = entry;
        _isNew = isNew;
        TitleText.Text = isNew ? L.T("새 Vault 계정") : L.T("Vault 계정 수정");
        NameBox.Text = entry.Name;
        UserBox.Text = entry.Username;
        NoteBox.Text = entry.Note;
        if (entry.HasPassword)
        {
            PasswordLabel.Text = L.T("비밀번호 (저장됨 — 비워 두면 그대로)");
            ClearPasswordBox.Visibility = Visibility.Visible;
        }
        if (entry.HasKey)
        {
            KeyLabel.Text = L.T("SSH 개인키 (저장됨 — 비워 두면 그대로)");
            ClearKeyBox.Visibility = Visibility.Visible;
            if (entry.PublicKey is { Length: > 0 } pub) KeyBox.Tag = L.F("저장된 키: {0}...", pub[..Math.Min(pub.Length, 52)]);
        }
        SourceInitialized += (_, _) => Dialog.ClampToWorkArea(this);
        Loaded += (_, _) => { Dialog.ClampToWorkArea(this); NameBox.Focus(); };
        Closed += (_, _) =>
        {
            PasswordBox.Clear();
            PassphraseBox.Clear();
            KeyBox.Clear();
            _importedKey = null;
        };
    }

    /// <summary>새 계정을 만들어 저장하면 그 항목, 취소하면 null</summary>
    public static VaultEntry? Create(Window? owner) => Create(owner, "", "");

    /// <summary>이름·사용자명을 미리 채운 새 계정 창 (Claude 의 open_app_page vault_new — 비밀 값은 사용자가 직접 입력)</summary>
    public static VaultEntry? Create(Window? owner, string name, string username)
    {
        var entry = new VaultEntry { Name = name, Username = username };
        return Show(owner, new VaultEntryDialog(entry, true)) ? entry : null;
    }

    /// <summary>기존 계정 수정 (저장하면 true)</summary>
    public static bool Edit(Window? owner, VaultEntry entry) => Show(owner, new VaultEntryDialog(entry, false));

    private static bool Show(Window? owner, VaultEntryDialog dlg)
    {
        if (owner != null && owner.IsLoaded) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true;
    }

    internal const int MaxImportedKeyBytes = 64 * 1024;

    internal static string ReadImportedKeyFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new IOException("Refusing to read an empty key path.");
        var trimmed = path.Trim();
        if (McpHelpers.IsDevicePathPrefix(trimmed) || McpImport.IsUncLike(trimmed))
            throw new IOException("Refusing to read a key from a device or network path.");
        string fullPath;
        try { fullPath = Path.GetFullPath(trimmed); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new IOException("Invalid key file path.", ex);
        }
        if (McpHelpers.IsDevicePathPrefix(fullPath) || McpImport.IsUncLike(fullPath))
            throw new IOException("Refusing to read a key from a device or network path.");
        if (!McpHelpers.VerifyNoLinkSegments(fullPath, requireExistingLeaf: true))
            throw new IOException("Refusing to read through a link or reparse point.");
        if ((File.GetAttributes(fullPath) & FileAttributes.Directory) != 0)
            throw new IOException("Refusing to read a directory.");
        var buf = new byte[MaxImportedKeyBytes + 1];
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var final = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
            if (string.IsNullOrWhiteSpace(final) || McpHelpers.IsDevicePathPrefix(final) || McpImport.IsUncLike(final))
                throw new IOException("Refusing to read through an unsafe resolved path.");
            var total = 0;
            while (total < buf.Length)
            {
                var read = fs.Read(buf, total, buf.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > MaxImportedKeyBytes)
                throw new InvalidDataException("too-large");
            var text = SafeFile.StrictUtf8.GetString(buf, 0, total).TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("empty");
            return text;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(buf);
        }
    }

    internal static bool HasUnsafeDisplayChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (McpHelpers.HasInvisibleChars(text)) return true;
        foreach (var ch in text)
            if (char.IsControl(ch)) return true;
        return false;
    }

    internal static string StripUnsafeChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var len = char.IsSurrogatePair(text, i) ? 2 : 1;
            var slice = text.Substring(i, len);
            if (!char.IsControl(text[i]) && !McpHelpers.HasInvisibleChars(slice))
                sb.Append(slice);
            if (len == 2) i++;
        }
        return sb.ToString();
    }

    private void OnImportKey(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("SSH 개인키 선택"),
            Filter = L.T("모든 파일|*.*|PuTTY 키 (*.ppk)|*.ppk|PEM (*.pem)|*.pem"),
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var text = ReadImportedKeyFile(dlg.FileName);
            // 파일에서 읽은 개인키는 화면에 펼쳐 보이지 않는다 (화면 공유·녹화·어깨 너머로 새지 않게). 칸에 직접 붙여 넣으면 그 값이 우선
            KeyBox.Text = "";
            _importedKey = text;
            _keyTagBeforeImport ??= KeyBox.Tag;
            KeyBox.Tag = L.F("파일에서 가져옴: {0} (내용은 표시하지 않음)", Path.GetFileName(dlg.FileName));
            ClearKeyBox.IsChecked = false;
            if (NameBox.Text.Trim().Length == 0)
            {
                var suggested = StripUnsafeChars(Path.GetFileNameWithoutExtension(dlg.FileName)).Trim();
                if (suggested.Length > 0) NameBox.Text = suggested;
            }
            ErrorText.Visibility = Visibility.Collapsed;
            Dialog.ClampToWorkArea(this);
        }
        catch (InvalidDataException ex) when (ex.Message == "too-large")
        {
            ShowError(L.T("개인키 파일로 보기에는 너무 큽니다 (64KB 초과)."));
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or IOException or UnauthorizedAccessException)
        {
            ShowError(L.F("개인키를 읽을 수 없습니다: {0}", Path.GetFileName(dlg.FileName)));
        }
    }

    /// <summary>"파일에서 가져오기" 로 읽은 개인키 (KeyBox 에는 보이지 않음)</summary>
    private string? _importedKey;
    /// <summary>가져오기 전 키 칸 안내 문구 (가져온 키를 버리면 되돌린다)</summary>
    private object? _keyTagBeforeImport;

    /// <summary>키 칸에 직접 입력·붙여 넣으면 파일에서 가져온 키는 버린다</summary>
    private void OnKeyTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (KeyBox.Text.Length == 0 || _importedKey == null) return;
        _importedKey = null;
        // 안내 문구도 되돌린다 — 그대로 두면 칸을 다시 비웠을 때 "파일에서 가져옴" 이 보여 키가 들어간 것으로 착각한다
        if (_keyTagBeforeImport != null) KeyBox.Tag = _keyTagBeforeImport;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
        Dialog.ClampToWorkArea(this);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var username = UserBox.Text.Trim();
        var note = NoteBox.Text.Trim();
        // 이름이 비었으면 이유를 보여 준다 (포커스만 옮기면 저장이 왜 안 되는지 알 수 없다)
        if (name.Length == 0) { NameBox.Focus(); ShowError(L.T("이름을 입력하세요.")); return; }
        if (HasUnsafeDisplayChars(name)) { NameBox.Focus(); ShowError(L.T("이름·사용자명·메모에 보이지 않는 문자나 제어 문자를 넣을 수 없습니다.")); return; }
        if (HasUnsafeDisplayChars(username)) { UserBox.Focus(); ShowError(L.T("이름·사용자명·메모에 보이지 않는 문자나 제어 문자를 넣을 수 없습니다.")); return; }
        if (HasUnsafeDisplayChars(note)) { NoteBox.Focus(); ShowError(L.T("이름·사용자명·메모에 보이지 않는 문자나 제어 문자를 넣을 수 없습니다.")); return; }
        // 같은 이름의 계정이 둘이면 고르는 창·호스트 카드에서 구분할 수 없다 (예전부터 같은 이름이던 계정은 이름을 바꿀 때만 검사)
        if ((_isNew || !string.Equals(name, _entry.Name.Trim(), StringComparison.CurrentCultureIgnoreCase)) && VaultStore.NameTaken(name, _entry.Id))
        {
            NameBox.Focus();
            ShowError(L.F("같은 이름의 Vault 계정 '{0}' 이(가) 이미 있습니다. 다른 이름을 쓰세요.", name));
            return;
        }

        // 저장 후 상태 계산 (입력 > 지우기 > 기존 값)
        var newPassword = PasswordBox.Password;
        var clearingKey = ClearKeyBox.IsChecked == true;
        var imported = clearingKey ? null : _importedKey;
        var keyText = KeyBox.Text.Trim();
        if (keyText.Length == 0 && imported != null) keyText = imported.Trim();
        if (imported != null && keyText.Length == 0)
        {
            ShowError(L.F("개인키를 읽을 수 없습니다: {0}", L.T("(빈 값)")));
            return;
        }
        var newPass = PassphraseBox.Password;
        var clearPassword = ClearPasswordBox.IsChecked == true && newPassword.Length == 0;
        var clearKey = clearingKey && keyText.Length == 0;
        var willHavePassword = newPassword.Length > 0 || (_entry.HasPassword && !clearPassword);
        var willHaveKey = keyText.Length > 0 || (_entry.HasKey && !clearKey);
        if (!willHavePassword && !willHaveKey) { PasswordBox.Focus(); ShowError(L.T("비밀번호나 SSH 키 중 하나는 있어야 합니다.")); return; }

        string? publicKey = _entry.PublicKey;
        // 암호가 걸리지 않은 키에 키 암호를 넣었으면 저장하지 않는다 (쓰이지 않는 값이 남아 목록에 "키 암호 저장" 으로 보이지 않게)
        var dropPass = false;
        if (willHaveKey && (keyText.Length > 0 || newPass.Length > 0))
        {
            // 키를 바꾸지 않고 키 암호만 바꾸는 경우도 기존 키로 검사.
            // 새 키를 넣었으면 예전 키의 암호를 이어 쓰지 않는다 (새 키에는 맞지 않거나, 암호 없는 키에 남아 "키 암호 저장" 으로 보임)
            var material = keyText.Length > 0 ? keyText + "\n" : _entry.Key;
            var pass = newPass.Length > 0 || keyText.Length > 0 ? newPass : _entry.Passphrase;
            if (pass.Length > 0 && VaultStore.TryReadUnencryptedPublicKey(material) is { } plainPub)
            {
                publicKey = plainPub;
                dropPass = true;
            }
            else try { publicKey = VaultStore.ReadPublicKey(material, pass); }
            catch (Exception ex)
            {
                ShowError(ex is Renci.SshNet.Common.SshPassPhraseNullOrEmptyException
                    ? L.T("암호가 걸린 키입니다. 키 암호를 입력하세요.")
                    : L.F("개인키를 읽을 수 없습니다: {0}", ex.Message));
                return;
            }
        }

        if (newPassword.Length > 0) _entry.Password = newPassword;
        else if (clearPassword) _entry.ProtectedPassword = null;
        if (keyText.Length > 0) { _entry.Key = keyText + "\n"; _entry.Passphrase = dropPass ? "" : newPass; }   // 새 키: 키 암호도 새로 (비우면 지움)
        else if (willHaveKey && newPass.Length > 0) _entry.Passphrase = dropPass ? "" : newPass;
        if (!willHaveKey) { _entry.ProtectedKey = null; _entry.ProtectedPassphrase = null; publicKey = null; }
        _entry.PublicKey = willHaveKey ? publicKey : null;

        _entry.Name = name;
        _entry.Username = username;
        _entry.Note = note;
        PasswordBox.Clear();
        PassphraseBox.Clear();
        KeyBox.Clear();
        _importedKey = null;
        DialogResult = true;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
