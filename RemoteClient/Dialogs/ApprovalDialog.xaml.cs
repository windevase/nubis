using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;

namespace Nubis;

/// <summary>Claude 가 서버에 명령을 보내기 전 사용자 승인. 거부가 기본(Esc).</summary>
public partial class ApprovalDialog : Window
{
    // 실수로 승인하기 쉬운 위험 명령은 경고 표시.
    // NonBacktracking: 입력 길이에 비례하는 시간만 쓴다 — 되돌아가는 방식은 "dd dd dd …" 30KB 에 3초 넘게 UI 가 멈췄다.
    // 이 방식은 앞뒤 보기(lookaround)를 못 쓰므로 앞 경계는 (?:^|[^\w-]) 로 적는다 (있는지만 보므로 결과는 같다)
    private static readonly Regex Dangerous = new(
        @"(?:^|[^\w-])(?:rm\s+(-\w+\s+)*-\w*[rRf]|rm\s+.*--(recursive|force)|rd\s+/s|rmdir\s+/s|find\s.*-delete|shred|wipefs|format\s+[a-z]:|Clear-Content|Clear-Disk|Remove-Partition|mkfs|dd\s+(?:[^\s|;&]+\s+)*?(?:if|of)=|shutdown|reboot|halt|poweroff|init\s+[06]|systemctl\s+(?:-\S+\s+)*(stop|restart|disable|mask|kill)|systemctl\s+(?:[^\s|;&]+\s+)*--now|" +
        @"kill(all)?\s|pkill|userdel|chmod\s+-R|chown\s+-R|iptables|firewall-cmd|truncate|>\s*/dev/sd|Remove-Item|rmdir|del\s+/[sq]|" +
        @"Stop-Computer|Restart-Computer|Format-Volume|Stop-Service|Restart-Service|Stop-Process|DROP\s+(TABLE|DATABASE)|DELETE\s+FROM|TRUNCATE\s+TABLE|" +
        // 저장소·컨테이너·서비스·클러스터를 지우거나 멈추는 명령
        @"(?:lv|vg|pv)remove|diskpart|/proc/sysrq-trigger|(?:docker|podman)\s+(?:(?:container|image|volume|network|system|builder)\s+)?(?:rm|rmi|prune)\b|" +
        @"git\s+clean\s+(?:[^\s|;&]+\s+)*(?:-\w*f|--force)|git\s+reset\s+(?:[^\s|;&]+\s+)*--hard|reg(?:\.exe)?\s+delete|taskkill\s+(?:[^\s|;&]+\s+)*[/-]f\b|net1?\s+stop|" +
        @"sc(?:\.exe)?\s+(?:\\\\\S+\s+)?(?:delete|stop)\b|service\s+\S+\s+(?:stop|restart)\b|kubectl\s+(?:-\S+\s+(?:[^\s|;&-]\S*\s+)?)*delete\b|helm\s+(?:-\S+\s+(?:[^\s|;&-]\S*\s+)?)*(?:uninstall|delete)\b|crontab\s+(?:[^\s|;&]+\s+)*-\w*r\b)|" +
        // 받아 온 내용을 바로 셸로 실행 (curl … | sh · base64 -d | bash · iwr … | iex · bash <(curl …)) · SSH 로그인 키 바꾸기
        @"\|\s*(?:sudo\s+(?:-\S+\s+)*)?(?:/(?:usr/)?(?:local/)?bin/)?(?:ba|z|da|k|a)?sh(?:$|[\s;|&)])|\|\s*(?:iex|Invoke-Expression)\b|(?:ba|z|da|k|a)?sh\s+<\(|" +
        @"(?:>|\btee\s)[^|;&\n]*authorized_keys",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    /// <summary>
    /// 명령어로서의 passwd · chpasswd (비밀번호 변경). /etc/passwd 같은 경로(앞이 /)·getent passwd(조회 대상 이름)·passwd.txt 는 제외하고,
    /// /usr/bin/passwd 처럼 시스템 실행 파일 폴더의 경로로 부른 것은 포함한다.
    /// 맨 앞의 (?=…) 는 passwd 가 실제로 있는 자리에서만 뒤로 되짚게 한다 — 없으면 "-a -a -a …" 같은 긴 입력에서 자리마다 되짚어 느려진다
    /// </summary>
    private static readonly Regex DangerousPasswd = new(
        @"(?=(?:/(?:usr/)?(?:local/)?s?bin/)?(?:ch)?passwd(?![\w/.\-]))(?<!\bgetent\s+(?:-\S+\s+)*)(?<![\w/.\-])(?:/(?:usr/)?(?:local/)?s?bin/)?(?:ch)?passwd(?![\w/.\-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>서비스 중단·데이터 삭제 가능성이 있는 명령인지 (경고 표시용)</summary>
    internal static bool IsDangerous(string command) => Dangerous.IsMatch(command) || DangerousPasswd.IsMatch(command);

    private readonly ScrollEndWatcher _scroll;
    private bool _delayDone;   // 1.5초 잠금이 풀렸는지

    /// <summary>실행 버튼: 1.5초 잠금이 풀리고, 설명 · 대상 · 명령을 끝까지 내려 봤을 때만 (다 보이는 짧은 요청은 스크롤 없이 바로)</summary>
    private void UpdateOk() => OkButton.IsEnabled = _delayDone && _scroll.EndReached;

    private void UpdateMoreBar()
    {
        var show = !_scroll.EndReached && _scroll.LinesBelow > 0;
        if (show) MoreBar.Content = L.F("▼ 아래에 더 있습니다 (약 {0}줄) — 끝까지 내려 확인해야 실행할 수 있습니다", _scroll.LinesBelow);
        MoreBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        UpdateOk();
    }

    private void OnMoreBelow(object sender, RoutedEventArgs e) => _scroll.PageDown();

    private void OnPreviewKeys(object sender, KeyEventArgs e)
    {
        if (_scroll.HandleKey(e.Key, CommandBox.IsKeyboardFocusWithin)) e.Handled = true;
    }

    private ApprovalDialog()
    {
        InitializeComponent();
        _scroll = new ScrollEndWatcher(Body);
        _scroll.Changed += UpdateMoreBar;
        // 창이 뜨자마자 반사적으로/겹친 클릭으로 승인되지 않도록 잠시 실행 버튼을 잠근다.
        // 잠금은 창이 활성화될 때마다 다시 건다 — 다른 프로그램에서 입력 중일 때 활성화 없이(ShowActivated=false) 맨 위에 뜬 창을
        // 무심코 클릭하면, 그 클릭이 창을 활성화하는 순간 잠금이 시작돼 같은 클릭으로 승인되지 않는다.
        // 활성화만으로는 모자란다: Windows 가 전면으로 올리기를 거부한 창도 앱 안에서는 활성이고, 나중에 정말 앞으로 올 때 Activated 가 다시 오지 않는다 —
        // 잠금 시간은 이 창이 화면의 맨 앞(전면)일 때만 흐르고, 전면이 아니었으면 처음부터 다시 센다
        var remain = 3;
        var away = false;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        void Lock()
        {
            timer.Stop();
            remain = 3;
            away = false;
            _delayDone = false;
            UpdateOk();
            OkButton.Content = L.F("실행 ({0})", remain);
        }
        Lock();
        timer.Tick += (_, _) =>
        {
            if (ForegroundWindow() != new System.Windows.Interop.WindowInteropHelper(this).Handle)
            {
                if (remain != 3) OkButton.Content = L.F("실행 ({0})", remain = 3);
                away = true;
                return;
            }
            if (away) { away = false; return; }   // 앞으로 온 지 0.5초가 안 됐을 수 있다 — 다음부터 센다
            if (--remain > 0) { OkButton.Content = L.F("실행 ({0})", remain); return; }
            timer.Stop();
            OkButton.Content = L.T("실행");
            _delayDone = true;
            UpdateOk();
        };
        Activated += (_, _) =>
        {
            Lock();
            timer.Start();
            EnsureTopmost();
            // 사용자가 돌아왔으므로 작업 표시줄 깜박임을 멈춘다 (모달이라 소유 창 대신 이 창이 활성화돼 TIMERNOFG 로는 안 멈출 수 있음)
            if (Owner != null) StopFlash(Owner);
            // 다른 모달 창에 막혀 있는데 작업 표시줄 단추 · Alt+Tab 으로 이 창을 골랐다 — 누를 수 없는 이 창이 답해야 할 창을 가리므로 그 창에 넘긴다.
            // 활성화를 처리하는 중에 다른 창을 활성화하지 않게 한 박자 늦춘다
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (!IsActive || AnswerableOver(hwnd) is not { } modal) return;
                Give(modal);
                PlaceBelowModal(hwnd);
                TypingGuard.CameForward(modal);   // 이 창을 거부하려고 바로 누른 Esc 가 방금 올라온 그 창(호스트 키 확인 등)의 답이 되지 않게
            });
        };
        Deactivated += (_, _) => Lock();
        Closed += (_, _) => timer.Stop();
        SourceInitialized += (_, _) =>
            System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(OnEnabledChanged);
    }

    /// <summary>
    /// 이 창이 열려 있는 동안 다른 모달 창(서버가 묻는 계정 · OTP · 호스트 키 확인 등)이 뜨면 그 창이 이 창을 비활성으로 만든다.
    /// 그동안 맨 위(Topmost)를 내려놓는다 — 그대로 두면 답해야 할 창이 뒤에 가려지고, 거부하려고 누른 Esc 를 보이지 않는 그 창이 받아
    /// 보지도 못한 호스트 키가 거부로 기록된다. 그 창이 닫히면(취소 · 예외 포함) WPF 가 다시 활성으로 돌리므로 그때 맨 위로 되돌린다
    /// </summary>
    private IntPtr OnEnabledChanged(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != 0x000A /* WM_ENABLE */) return IntPtr.Zero;
        Topmost = wParam != IntPtr.Zero;
        // 맨 위를 내려도 이 창은 보통 창들 가운데서는 맨 앞이다. 사용자가 다른 프로그램을 쓰고 있어 새 창이 활성화되지 못하면 여전히 뒤에 있을 수 있으므로,
        // 새 창이 화면에 나온 뒤 그 바로 아래로 옮긴다
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, Topmost ? EnsureTopmost : () => PlaceBelowModal(hwnd));
        return IntPtr.Zero;
    }

    /// <summary>
    /// 활성 창이 아닐 때 켠 Topmost 는 Windows 가 활성 창 뒤로 바꿔 버려 속성만 켜지고 창은 그대로일 수 있다 — 메시지 처리가 끝난 뒤와 활성화될 때 다시 적용한다
    /// </summary>
    private void EnsureTopmost()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && Topmost && IsWindowEnabled(hwnd)) SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, KeepPlace);
    }

    private const uint KeepPlace = 0x0001 | 0x0002 | 0x0010 | 0x0200;   // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER

    private static void PlaceBelowModal(IntPtr hwnd)
    {
        if (AnswerableOver(hwnd) is { } modal)
            SetWindowPos(hwnd, new System.Windows.Interop.WindowInteropHelper(modal).Handle, 0, 0, 0, 0, KeepPlace);
    }

    /// <summary>hwnd 를 비활성으로 만든 모달 창 — 지금 답할 수 있는 창. hwnd 가 막혀 있지 않으면(그 창이 닫혔으면) null</summary>
    private static Window? AnswerableOver(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsWindowEnabled(hwnd) || Application.Current == null) return null;
        foreach (Window w in Application.Current.Windows)
        {
            var h = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (h != IntPtr.Zero && h != hwnd && w.IsVisible && IsWindowEnabled(h)) return w;   // 막히지 않은 창은 모달 창뿐이다
        }
        return null;
    }

    /// <summary>
    /// 키보드를 이 창에 넘긴다. Activate(SetForegroundWindow)는 Windows 의 포그라운드 잠금에 걸리면 아무 일도 하지 않으므로, 그때는 앱 안의 활성 창만 바꾼다
    /// (다른 프로그램을 쓰는 중이면 그 프로그램에서 포커스를 빼앗지 않는다)
    /// </summary>
    private static void Give(Window modal)
    {
        if (!modal.Activate()) SetActiveWindow(new System.Windows.Interop.WindowInteropHelper(modal).Handle);
    }

    /// <summary>화면의 전면 창 (어느 프로그램의 것이든, 없으면 0). 테스트에서 바꾼다 — 따로 만든 데스크톱에는 전면 창이 없다</summary>
    internal static Func<IntPtr> ForegroundWindow = GetForegroundWindow;

    /// <summary>
    /// 사용자가 이 앱을 쓰는 중인가. Window.IsActive 는 스레드 안의 활성 상태라, 다른 프로그램을 쓰는 동안 떠서 전면으로 오지 못한 창도 활성으로 보인다.
    /// 전면 창이 없으면(창이 바뀌는 순간) 다른 프로그램을 쓰는 중으로 보지 않는다 — 실행 버튼의 잠금은 따로 이 창이 전면인지 본다
    /// </summary>
    private static bool AppInFront()
    {
        var front = ForegroundWindow();
        if (front == IntPtr.Zero) return true;
        GetWindowThreadProcessId(front, out var pid);
        return pid == Environment.ProcessId;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    /// <summary>
    /// 승인 창의 대상 표시: 항목마다 제어 문자·폭 없는 문자를 드러내고(VisibleControlChars), 항목 안의 줄바꿈·줄/문단 구분자도
    /// \n · \u{2028} 로 바꿔 한 항목이 여러 대상처럼 보이지 않게 한다 (호스트 이름은 클라우드 태그 등 외부 값)
    /// </summary>
    internal static string TargetsDisplay(IReadOnlyList<string> targets) =>
        string.Join("\n", targets.Select(t => McpHelpers.OneLine(t)));

    /// <summary>VisibleControlChars 가 그대로 두는 줄 구분자(U+2028)·문단 구분자(U+2029)도 드러낸다 — WPF 는 이것을 줄바꿈으로 그린다</summary>
    internal static string ShowSeparators(string text) =>
        text.Replace("\u2028", "\\u{2028}").Replace("\u2029", "\\u{2029}");

    /// <summary>뒤에 기다리는 다른 승인 요청 수 표시 (0 이면 숨김). 창이 열려 있는 동안 바뀌면 다시 부른다</summary>
    public void SetWaiting(int count)
    {
        QueueText.Text = count > 0 ? L.F("승인 대기 {0}건 더 있음", count) : "";
        QueueText.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        QueuePill.Visibility = QueueText.Visibility;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO info);

    /// <summary>작업 표시줄 버튼을 사용자가 창으로 돌아올 때까지 깜박인다 (FLASHW_ALL | FLASHW_TIMERNOFG)</summary>
    private static void Flash(Window w)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var info = new FLASHWINFO { hwnd = hwnd, dwFlags = 3 | 12, uCount = uint.MaxValue, dwTimeout = 0 };
            info.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(info);
            FlashWindowEx(ref info);
        }
        catch { }
    }

    /// <summary>깜박임 멈춤 (FLASHW_STOP)</summary>
    private static void StopFlash(Window w)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            var info = new FLASHWINFO { hwnd = hwnd, dwFlags = 0 };
            info.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(info);
            FlashWindowEx(ref info);
        }
        catch { }
    }

    /// <summary>대상이 이보다 많으면 명령을 대상보다 위에 보인다</summary>
    private const int ManyTargets = 8;

    /// <param name="tool">요청한 MCP 도구 이름 (배지로 표시, 생략 가능)</param>
    /// <param name="waiting">이 창 뒤에 기다리는 승인 요청 수</param>
    /// <param name="opened">창을 만든 직후(표시 전) 호출 — 호출한 쪽이 이 창을 기억해 대기 수를 갱신하거나 취소 때 닫는다</param>
    public static bool Ask(Window owner, string title, string description, IReadOnlyList<string> targets, string command,
        string? tool = null, int waiting = 0, Action<ApprovalDialog>? opened = null)
    {
        var dlg = new ApprovalDialog { Owner = owner };
        dlg.TitleText.Text = title;
        if (!string.IsNullOrEmpty(tool))
        {
            dlg.ToolText.Text = tool;
            dlg.ToolBadge.Visibility = Visibility.Visible;
        }
        dlg.SetWaiting(waiting);
        // 설명에도 제어·양방향 문자를 드러낸다 (줄바꿈·탭은 그대로 — 설명은 여러 줄)
        dlg.DescText.Text = McpHelpers.VisibleControlChars(description);
        dlg.TargetsLabel.Text = L.F("대상 {0}개", targets.Count);
        dlg.TargetsText.Text = TargetsDisplay(targets);
        // 보이지 않는 제어 문자(Ctrl-U·ESC 시퀀스 등)는 \xNN 으로 드러낸다 — 화면에 보이는 명령과 실제로 실행되는 명령이 달라지는 것을 사용자가 알아보게
        var visible = ShowSeparators(McpHelpers.VisibleControlChars(command));
        dlg.CommandBox.Text = visible;
        var lines = visible.Count(c => c == '\n') + 1;
        // 길거나 여러 줄이면 분량을 적어 둔다 — 화면에 보이는 것이 전부가 아님을 알아보게
        if (lines > 1 || visible.Length > 300) dlg.CommandLabel.Text = L.F("명령 · {0}줄 · {1:N0}자", lines, visible.Length);
        if (targets.Count > ManyTargets)
        {
            // 대상이 많으면 명령이 한참 아래로 밀리므로 명령을 먼저 보인다
            dlg.BodyPanel.Children.Remove(dlg.TargetsSection);
            dlg.BodyPanel.Children.Add(dlg.TargetsSection);
        }
        var warnings = new List<string>();
        // 제어 문자를 뺀 형태로도 검사한다 ("r\x15m -rf" 처럼 끼워 넣어 경고를 피하지 못하게)
        var stripped = new string(command.Where(ch => !char.IsControl(ch) || ch is '\n' or '\t').ToArray());
        if (IsDangerous(command) || IsDangerous(stripped))
            warnings.Add(L.T("⚠ 서비스 중단·데이터 삭제가 될 수 있는 명령이 포함되어 있습니다. 대상과 명령을 다시 확인하세요."));
        if (visible != command.Replace("\r\n", "\n"))
            warnings.Add(L.F("⚠ 보이지 않는 제어 문자가 포함되어 있습니다 ({0} 처럼 표시). 터미널에서 입력한 줄을 지우거나 다른 명령으로 바꿀 수 있습니다.", @"\x15"));
        if (warnings.Count > 0)
        {
            dlg.WarnText.Text = string.Join("\n", warnings);
            dlg.WarnBox.Visibility = Visibility.Visible;
            dlg.MarkRisky();
        }
        if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
        var ownerHwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
        if (AppInFront() && (owner.IsActive || owner.OwnedWindows.Cast<Window>().Any(w => w.IsActive)))
        {
            // 계정 · OTP 창 같은 모달 창에 답하던 중이면 그 창을 활성인 채로 둔다 — WPF 는 이 창이 닫힐 때 지금의 활성 창으로 돌려주는데,
            // 막혀 있는 메인 창을 활성화해 두면 이어 친 비밀번호가 메인 창의 칸에 그대로 보였다
            if (AnswerableOver(ownerHwnd) == null) owner.Activate();
        }
        else
        {
            // 사용자가 다른 프로그램에서 입력 중이면 키 입력을 빼앗지 않는다 — 창은 위에 띄우되 활성화하지 않고 작업 표시줄을 깜박인다
            dlg.ShowActivated = false;
            Flash(owner);
        }
        opened?.Invoke(dlg);
        var active = false;
        dlg.Closing += (_, _) => active = dlg.IsActive && AppInFront();
        var ok = dlg.ShowDialog() == true;
        if (owner.IsVisible) ReturnFocus(owner, ownerHwnd, active);
        return ok;
    }

    /// <summary>승인 창이 닫힌 뒤 키보드를 지금 답할 수 있는 창에 둔다. active: 닫힐 때 사용자가 승인 창을 쓰고 있었다</summary>
    private static void ReturnFocus(Window owner, IntPtr ownerHwnd, bool active)
    {
        var modal = AnswerableOver(ownerHwnd);
        // 다른 프로그램을 쓰는 동안 떴던 창은 닫힐 때 돌려줄 활성 창이 없고 메인 창은 막혀 있어, 답할 창이 남아 있어도 포커스가 사라진다 — 그 창으로 넘긴다.
        // 이 창(또는 메인 창)이 활성이었을 때만: 사용자가 다른 프로그램에 있으면(요청 취소로 닫힘 등) 앞으로 끌어오지 않는다
        if (modal != null && (active || owner.IsActive)) { Give(modal); return; }
        // 이 창이 뜰 때 답하던 입력 창이 그 사이 스스로 닫혔으면(서버가 연결을 끊음 등) WPF 가 돌려줄 창이 없어 다른 프로그램이 앞으로 나온다 — 메인 창으로 돌아간다.
        // 앱의 다른 창이 활성이면 그대로 둔다. 메인 창이 아직 막혀 있으면(Windows 파일 창 등) 건드리지 않는다
        if (modal == null && !IsWindowEnabled(ownerHwnd)) return;
        if (modal == null && active && !Application.Current.Windows.Cast<Window>().Any(w => w.IsActive)) { Give(owner); return; }
        // 다른 프로그램을 쓰는 동안 앱 안에서만 활성이던 창은 이 창이 막았다 푸는 사이 포커스만 잃고, 돌아와도 활성화가 다시 오지 않는다 — 전면을 빼앗지 않고 포커스만 되돌린다
        var target = modal ?? owner;
        if (target.IsActive && GetFocus() == IntPtr.Zero) SetFocus(new System.Windows.Interop.WindowInteropHelper(target).Handle);
    }

    /// <summary>
    /// 위험 표시: 테두리 · 제목 타일을 빨강으로, 실행 버튼을 빨강 채움(DangerFilledButton)으로 — 평소 승인과 한눈에 구별되게.
    /// 버튼 잠금(1.5초) · 키보드 동작은 그대로 (실행은 기본 버튼이 아니므로 Enter 로 승인되지 않는다)
    /// </summary>
    private void MarkRisky()
    {
        Frame.BorderBrush = (System.Windows.Media.Brush)FindResource("Danger");
        IconTile.Background = (System.Windows.Media.Brush)FindResource("DangerSubtle");
        IconGlyph.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
        OkButton.Style = (Style)FindResource("DangerFilledButton");
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
