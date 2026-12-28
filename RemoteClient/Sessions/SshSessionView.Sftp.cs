using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Renci.SshNet;

namespace Nubis;

/// <summary>SSH 탭: SFTP 패널 열기·닫기와 터미널 현재 폴더·사용자(sudo) 따라가기</summary>
public sealed partial class SshSessionView
{
    /// <summary>패널을 연 뒤, 패널이 열리기 전에 알아낸 터미널 현재 폴더가 있으면 그리로</summary>
    private async System.Threading.Tasks.Task OpenSftpAsync(SftpPanel panel)
    {
        await panel.OpenAsync();
        // 패널이 열리기 전에 터미널에서 Ctrl+클릭한 경로가 있으면 현재 폴더 대신 그 경로로
        if (_pendingReveal is { } reveal)
        {
            _pendingReveal = null;
            await RevealPathAsync(panel, reveal);
            return;
        }
        if (!SettingsStore.Current.SftpFollowTerminal) return;
        // 터미널이 이미 다른 사용자(sudo su -)로 전환된 뒤에 패널을 연 경우
        var screen = await _term.ReadPromptScreenAsync(8);
        // 터미널이 다른 서버·컨테이너에 들어가 있으면 그 폴더·사용자를 따라가지 않는다 (SshSessionView.Follow.cs)
        if (CheckOtherHost(screen)) return;
        if (TerminalCwd.CursorLineHasText(screen) && FollowPromptUser(screen, _userSwitch.Ever)) return;
        var known = _lastCwd ?? _promptCwd;
        if (OtherShellUser(screen) is { } user)
        {
            NotifyOtherUser(user);   // 다른 사용자의 셸 — 그 사용자의 ~ 는 패널의 홈이 아니다 (SshSessionView.User.cs)
            known = null;
        }
        if ((known ?? await TerminalCwdAsync()) is { } cwd) await AutoFollowAsync(panel, cwd);
    }

    /// <summary>
    /// 다시 연결된 뒤 sudo 사용자였던 패널: 새 연결로 다시 읽어(이때 로그인 계정으로 연결되며 Home 이 로그인 계정 홈으로 바뀐다)
    /// 그 홈으로 옮긴다. 앞 폴더(/root 등)를 못 읽어 오류가 잠깐 보여도 홈으로 옮기면 사라진다.
    /// </summary>
    private static async System.Threading.Tasks.Task RefreshSftpToHomeAsync(SftpPanel panel)
    {
        await panel.RefreshAsync();
        await panel.FollowAsync(panel.Home);
    }

    /// <summary>패널이 열리는 중에 Ctrl+클릭한 경로 — 열린 뒤 보여 준다 (UI 스레드에서만)</summary>
    private string? _pendingReveal;

    /// <summary>터미널에서 경로를 Ctrl+클릭함: SFTP 패널을 열고(닫혀 있으면) 그 경로를 보여 준다</summary>
    private void OnPathClicked(string clicked)
    {
        if (_closed) return;
        if (_sftp is { IsVisible: true, IsOpen: true } panel) { _ = RevealPathAsync(panel, clicked); return; }
        _pendingReveal = clicked;   // 홈 폴더(~ 경로)를 알려면 패널이 열려 있어야 한다 — 열린 뒤 OpenSftpAsync 가 이어서
        if (_sftp is not { IsVisible: true }) ToggleSftp(true);
        else if (_sftp is { IsOpen: false } existing && _sftpOpening?.IsCompleted != false)
            _sftpOpening = OpenSftpAsync(existing);
    }

    private async System.Threading.Tasks.Task RevealPathAsync(SftpPanel panel, string clicked)
    {
        if (!panel.IsOpen || TerminalLinks.NormalizeRemotePath(clicked, panel.Home) is not { } path) return;
        // 다른 서버에 들어간 터미널의 경로를 이 서버에서 열지 않는다 (같은 경로의 다른 파일을 고치게 된다)
        var screen = await _term.ReadPromptScreenAsync(8);
        if (CheckOtherHost(screen))
        {
            if (_closed) return;
            // exit 를 쳐서 나온 것 같으면 누른 경로는 열되, 어느 서버의 파일인지 알린다
            if (!_userSwitch.ExitTyped)
            {
                ShowOtherHostNotice(_otherHost ?? "");
                return;
            }
            ShowMaybeBackNotice();
        }
        // 다른 사용자(root)의 셸에 보이는 ~ 를 패널 사용자의 홈으로 열지 않는다
        if (clicked.TrimStart().StartsWith('~') && OtherShellUser(screen) is { } user)
        {
            NotifyOtherUser(user, always: true);
            return;
        }
        await panel.RevealAsync(path);
    }

    /// <summary>터미널 현재 폴더: OSC 7 로 받은 값, 없으면 화면 프롬프트에서 읽기</summary>
    private async System.Threading.Tasks.Task<string?> TerminalCwdAsync()
    {
        var screen = await _term.ReadPromptScreenAsync(8);
        if (CheckOtherHost(screen)) return null;   // 다른 서버의 폴더
        var otherUser = OtherShellUser(screen);
        if (_lastCwd != null && (otherUser == null || _cwdSinceEnter)) return _lastCwd;
        if (otherUser != null) return TerminalCwd.AbsoluteFolder(screen);
        if (_sftp is not { IsOpen: true } panel) return _promptCwd;   // 홈 폴더를 아직 모름
        if (!TerminalCwd.CursorLineHasText(screen)) return _promptCwd;
        return await CheckedFolderAsync(screen, panel) is { } checkedFolder
            ? checkedFolder.Folder
            : CwdFromPrompt(screen, panel.Home, _promptCwd ?? panel.Home, _promptCwd);
    }

    /// <summary>
    /// 화면 프롬프트의 폴더. 프롬프트는 보이는데 폴더를 알아낼 수 없으면(cd - 등) null — 전에 알던 폴더(known)를 지금 폴더처럼 돌려주지 않는다.
    /// 호스트 없는 다른 셸의 프롬프트("➜  nginx" · "$")도 마찬가지. 프롬프트가 보이지 않으면(명령 실행 중) known
    /// </summary>
    internal static string? CwdFromPrompt(string screen, string home, string? current, string? known) =>
        TerminalCwd.Resolve(screen, home, current) ?? (TerminalCwd.PromptUser(screen) != null || ShellPrompt.LooksHostless(screen) ? null : known);

    /// <summary>Enter 친 뒤: OSC 7 을 보내지 않는 셸(대부분의 서버 기본 bash)이면 새 프롬프트가 그려지길 기다린다</summary>
    private void OnCommandEntered()
    {
        // OSC 7 로 폴더를 받는 셸이어도 프롬프트는 본다 — sudo su - 같은 사용자 전환은 프롬프트로만 알 수 있다
        if (!SettingsStore.Current.SftpFollowTerminal || _sftp is not { IsVisible: true, IsOpen: true }) return;
        _watchingPrompt = true;
        _term.WatchPrompt();
    }

    /// <summary>
    /// 출력이 그려질 때마다 (첫 Enter 줄 ~ 커서 줄). 새 프롬프트가 보이면 그 폴더로 따라간다.
    /// 감시는 마지막 Enter 뒤 일정 시간 이어진다 — 앞 명령의 프롬프트가 오기 전에 다음 cd 를 친 경우도 마지막 프롬프트까지 따라간다.
    /// </summary>
    private void OnPromptScreen(string screen)
    {
        if (!_watchingPrompt || _sftp == null) return;
        // 화면이 그대로인데 다시 오는 경우(벨 등) — 같은 cd 를 이미 옮긴 폴더 기준으로 한 번 더 계산하지 않게
        if (screen == _lastPromptScreen) return;
        _lastPromptScreen = screen;
        // 커서가 빈 줄(명령 출력 뒤)이면 아직 새 프롬프트가 아니다 — 출력에 섞인 "root@db:~#" 를 사용자 전환·폴더 이동으로 오해하지 않게
        if (!TerminalCwd.CursorLineHasText(screen)) return;
        if (TerminalCwd.PromptUser(screen) != null) _promptSeq++;
        // 패널의 사용자를 바꾸는 중 — 홈이 아직 앞 사용자의 것이다. 전환이 끝나면 이어서 본다 (SwitchSftpUserAsync)
        if (_switchingUser) { _screenWhileSwitching = screen; return; }
        if (CheckOtherHost(screen)) return;   // ssh 로 들어간 다른 서버 · 컨테이너의 프롬프트
        if (FollowPromptUser(screen, _userSwitch.Armed)) return;
        if (FollowOtherUser(screen)) return;   // 패널과 다른 사용자의 셸
        // 명령을 치는 중·출력 중인 화면으로 "돌아왔다"고 보지 않는다 (OSC 7 만 쓰는 셸은 폴더를 셸이 알려 준다)
        if (TerminalCwd.PromptUser(screen) == null) return;
        var back = LeaveOtherUser();
        if (_lastCwd != null) return;   // 셸이 OSC 7 로 폴더를 알려줌 — 프롬프트로 계산하지 않는다
        _ = FollowPromptFolderAsync(screen, _sftp, back);
    }

    /// <summary>
    /// 새 프롬프트마다 하나씩 느는 번호 — 서버에 물어보는 사이 더 새 프롬프트가 왔는지 가린다. 화면 글자로 비교하면
    /// 기다리는 동안 다음 명령을 치기만 해도 결과가 버려져 패널이 옛 폴더에 남는다
    /// </summary>
    private int _promptSeq;

    /// <param name="back">다른 사용자의 셸에서 돌아왔다 — 폴더가 전과 같아도 패널을 다시 그 폴더로</param>
    private async Task FollowPromptFolderAsync(string screen, SftpPanel panel, bool back)
    {
        string? cwd;
        var seq = _promptSeq;
        if (await CheckedFolderAsync(screen, panel) is { } checkedFolder)
        {
            // 서버에 물어보는 사이 새 프롬프트가 왔거나 다시 연결됐으면 그쪽이 맞다
            if (_closed || seq != _promptSeq) return;
            cwd = checkedFolder.Folder;
        }
        else cwd = TerminalCwd.Resolve(screen, panel.Home, _promptCwd ?? panel.Home);
        if (cwd == null) return;   // 아직 명령 실행 중 · 폴더를 알 수 없음
        if (cwd == _promptCwd && !back) return;   // 폴더 그대로 (패널에서 직접 옮겨 둔 위치는 건드리지 않음)
        _promptCwd = cwd;
        if (_lastCwd == null && SettingsStore.Current.SftpFollowTerminal && panel.IsVisible) await AutoFollowAsync(panel, cwd);
    }

    /// <param name="Folder">고른 폴더 (알 수 없으면 null)</param>
    private readonly record struct PickedFolder(string? Folder);

    /// <summary>서버에 물어 고른 폴더 — 같은 프롬프트가 Enter 마다 다시 그려져도 다시 묻지 않게 (첫째 후보 · 패널 사용자 → 폴더)</summary>
    private (string First, string? RunAs, string Folder)? _pickedFolder;

    /// <summary>
    /// "u@web:~/repo (main)$" 처럼 폴더 이름과 git 브랜치 같은 꼬리를 글자만으로 구별할 수 없는 프롬프트: 서버에 실제로 있는 폴더로 정한다.
    /// 그런 프롬프트가 아니면 null, 물어봐도 알 수 없으면 Folder = null (따라가지 않음)
    /// </summary>
    private async Task<PickedFolder?> CheckedFolderAsync(string screen, SftpPanel panel)
    {
        if (TerminalCwd.Ambiguous(screen, panel.Home) is not { } candidates) return null;
        if (!candidates.Paths.All(p => MayAutoFollow(p, panel.Home))) return new(null);   // 있는지 묻기만 해도 다른 서버로 접속할 수 있는 경로
        var runAs = panel.RunAs;
        if (_pickedFolder is { } known && known.First == candidates.Paths[0] && known.RunAs == runAs) return new(known.Folder);
        var folder = await panel.PickFolderAsync(candidates);
        if (folder != null) _pickedFolder = (candidates.Paths[0], runAs, folder);
        return new(folder);
    }

    private FrameworkElement BuildToolStrip()
    {
        var res = Application.Current.Resources;
        var sftpButton = new Button
        {
            Style = (Style)res["IconButton"],
            Content = "",
            FontSize = 15,
            Width = 30,
            Height = 30,
            Margin = new Thickness(0, 6, 0, 0),
            ToolTip = L.T("SFTP 파일 (업로드·다운로드)"),
        };
        sftpButton.Click += (_, _) => ToggleSftp();
        var panel = new StackPanel();
        panel.Children.Add(sftpButton);
        panel.Children.Add(BuildForwardButton());
        panel.Children.Add(BuildMonitorButton());
        return new Border
        {
            Width = 36,
            Background = (System.Windows.Media.Brush)res["SidebarBg"],
            BorderBrush = (System.Windows.Media.Brush)res["Line"],
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = panel,
        };
    }

    /// <summary>SFTP 패널이 지금 여는(또는 마지막으로 연) 작업 — 배포판 읽기 · 서버 모니터가 패널보다 먼저 채널을 차지하지 않게 기다린다</summary>
    private Task? _sftpOpening;
    /// <summary>OS 배포판 읽기 (돌고 있으면) — 그 순간 패널이 채널을 못 열면 끝나길 기다렸다 다시 연다 (SftpPanel.TransientChannels)</summary>
    private Task? _distroProbe;

    /// <summary>같은 연결에서 잠깐 쓰는 채널 — 서버 모니터 명령 · OS 배포판 읽기 (UI 스레드)</summary>
    private Task?[] TransientChannels() => [_monProbe, _distroProbe];

    /// <summary>
    /// OS 로고용 배포판 읽기 (SshServerOs.ProbeDistro — 같은 연결에 SFTP 채널을 잠깐 열어 /etc/os-release 만). 패널이 채널을 먼저 연 뒤에 —
    /// 세션 수 제한(MaxSessions)이 작은 서버에서 잠깐 여는 채널 때문에 패널이 별도 연결(OTP 재입력 · 점프 서버 호스트는 실패)로 밀려나지 않게
    /// </summary>
    /// <param name="probeGen">접속을 시작할 때의 SshServerOs.ProbeGeneration (주소 · 포트 · 점프 서버도 그때의 것)</param>
    private async Task ProbeDistroAfterSftpAsync(SshClient client, string address, int port, Guid? jumpHostId, int probeGen, int gen)
    {
        if (_sftpOpening is { } opening)
        {
            try { await opening; } catch { }
        }
        if (_closed || gen != _gen) return;
        _distroProbe = SshServerOs.ProbeDistro(_host.Id, address, port, jumpHostId, probeGen, client);
    }

    /// <param name="focusTerminal">닫을 때 터미널에 포커스를 줄지 (Claude 가 고르지 않은 탭의 패널을 닫을 때는 false)</param>
    public void ToggleSftp(bool? open = null, bool focusTerminal = true)
    {
        var isOpen = _sftpColumn.Width.Value > 0;
        var want = open ?? !isOpen;
        if (want == isOpen) return;
        if (want)
        {
            if (_sftp == null)
            {
                _sftp = new SftpPanel(() => _authUser != null ? (_host, _authUser, _authPassword ?? "") : null, TerminalCwdAsync, () => _client);
                _sftp.SudoLoginPassword = () => SudoLoginPassword;
                _sftp.SiblingAddresses = () => HostAddresses();
                _sftp.CloseRequested += () => ToggleSftp(false);
                _sftp.TransientChannels = TransientChannels;
                Grid.SetColumn(_sftp, 1);
                ((Grid)Content).Children.Add(_sftp);
            }
            _sftp.Visibility = Visibility.Visible;
            _sftpColumn.MinWidth = 260;
            _sftpColumn.Width = new GridLength(_sftpWidth);
            _splitter.Visibility = Visibility.Visible;
            _sftpOpening = OpenSftpAsync(_sftp);
        }
        else
        {
            _sftpWidth = _sftpColumn.ActualWidth > 0 ? _sftpColumn.ActualWidth : _sftpWidth;
            _sftpColumn.MinWidth = 0;
            _sftpColumn.Width = new GridLength(0);
            _splitter.Visibility = Visibility.Collapsed;
            if (_sftp != null) _sftp.Visibility = Visibility.Collapsed;
            if (focusTerminal) _term.FocusTerminal();
        }
    }
}
