using System;
using System.Windows;
using System.Windows.Threading;

namespace Nubis;

/// <summary>
/// 첫 실행 안내(시작하기)와 Claude 안내 연결:
/// - 계정별 프로필마다 처음 한 번 시작하기 창을 띄운다 (Settings 에서 다시 열기)
/// - "직접 하기" 는 해당 화면을 열고, "Claude 에게 묻기" 는 Claude 패널을 열며 안내 질문으로 시작한다
/// - Claude 는 MCP open_app_page 로 같은 화면을 띄우며 안내한다 (OpenAppPage)
/// </summary>
public partial class MainWindow
{
    /// <summary>Claude 패널을 새로 띄울 때 첫 질문으로 넘길 문장 (한 번 쓰고 비움)</summary>
    private string? _pendingClaudePrompt;

    /// <summary>처음 실행이면 시작하기 창 (--connect 로 바로 접속하는 실행은 건너뜀)</summary>
    private void ShowOnboardingIfFirstRun()
    {
        if (SettingsStore.Current.OnboardingShown) return;
        if (Environment.GetCommandLineArgs() is { Length: > 1 } args && Array.Exists(args, a => a.Equals("--connect", StringComparison.OrdinalIgnoreCase))) return;
        SettingsStore.Update(s => s.OnboardingShown = true);
        // 이미 호스트·클라우드 프로필이 있는 사용자(업데이트로 이 설정이 처음 생긴 경우 등)에게는 띄우지 않는다 — Settings 에서 다시 열 수 있음
        if (_hosts.Count > 0 || _profiles.Count > 0) return;
        ShowOnboarding();
    }

    private static bool _claudeFoundCache;
    private static long _claudeFoundCheckedAt;

    private static bool IsClaudeAvailable()
    {
        var now = Environment.TickCount64;
        if (_claudeFoundCheckedAt != 0 && now - _claudeFoundCheckedAt < 10_000)
            return _claudeFoundCache;
        _claudeFoundCache = FindClaude() != null;
        _claudeFoundCheckedAt = now;
        return _claudeFoundCache;
    }

    private void ShowOnboarding()
    {
        if (OnboardingWindow.Show(this, IsClaudeAvailable()) is not { } pick) return;
        if (pick.AskClaude) AskClaude(GuidePrompt(pick.Topic));
        else OpenTopic(pick.Topic);
    }

    private void OnShowOnboarding(object sender, RoutedEventArgs e) => ShowOnboarding();

    private void OpenTopic(OnboardingTopic topic)
    {
        switch (topic)
        {
            case OnboardingTopic.Hosts: OpenAppPage("new_host"); break;
            case OnboardingTopic.Cloud: OpenAppPage("cloud"); break;
            case OnboardingTopic.Vault: OpenAppPage("vault"); break;
            case OnboardingTopic.Login: OpenAppPage("settings_login"); break;
            case OnboardingTopic.Claude: ToggleClaude(true); break;
        }
    }

    /// <summary>안내 질문 (사용자 언어로 — Claude 도 그 언어로 답한다)</summary>
    private static string GuidePrompt(OnboardingTopic topic) => topic switch
    {
        OnboardingTopic.Hosts => L.T("Nubis 에 서버를 처음 추가하려고 해. get_setup_status 로 지금 상태를 보고, 직접 추가하는 방법과 네가 add_host 로 추가해 주는 방법을 알려줘. 필요한 화면은 open_app_page 로 열어 줘."),
        OnboardingTopic.Cloud => L.T("Nubis 로 클라우드 서버를 가져오고 싶어. get_setup_status 로 이 PC 에 어떤 클라우드 인증 프로필이 있는지 보고, 프로필을 추가해 동기화하는 과정을 단계별로 안내해줘. Cloud 화면은 open_app_page 로 열어 줘."),
        OnboardingTopic.Vault => L.T("Nubis Vault 에 서버 계정을 저장하는 방법을 알려줘. 비밀번호와 SSH 키를 어떻게 넣고, 호스트에 어떻게 연결하는지 단계별로. Vault 화면은 open_app_page 로 열어 줘."),
        OnboardingTopic.Login => L.T("Nubis 시작 화면 로그인(SSO) 을 설정하고 싶어. get_setup_status 로 현재 상태를 보고, GitHub · Google · Microsoft 중 하나를 골라 OAuth 앱 등록부터 Client ID 입력, 테스트 로그인까지 한 단계씩 안내해줘. 설정 화면은 open_app_page 로 열어 줘. 값 입력과 저장은 내가 직접 할게."),
        _ => L.T("Nubis 의 Claude 패널로 무엇을 할 수 있는지 get_setup_status 로 내 상태를 보고 예시와 함께 짧게 소개해줘. 위험한 작업은 어떻게 승인되는지도 알려줘."),
    };

    /// <summary>Claude 패널을 열고 질문을 넘긴다 (처음 띄우거나 끝난 claude 를 다시 띄우면 첫 질문으로, 이미 떠 있으면 입력창에 입력만)</summary>
    private void AskClaude(string prompt)
    {
        if (_claudeView is not { Status: SessionStatus.Connected })
        {
            // 아직 시작 전(Connecting)이면 시작할 때 이 질문을 쓰고, 끝난 상태면 이 질문으로 다시 시작한다
            _pendingClaudePrompt = prompt;
            ToggleClaude(true);
            _claudeView?.Reconnect();   // 끝난 상태일 때만 동작한다
            return;
        }
        ToggleClaude(true);
        // 이미 떠 있는 패널은 사용자가 입력하던 글이나 진행 중인 응답이 있을 수 있다 —
        // Enter 까지 보내면 그 글에 이어 붙어 바로 전송되므로, 질문만 입력해 두고 보내기는 사용자가 한다
        Dispatcher.BeginInvoke(() => _claudeView?.SendText(prompt), DispatcherPriority.Input);
    }

    /// <summary>cmd.exe / 명령줄에 그대로 넣어도 안전한 첫 질문 (따옴표·셸 특수 문자 제거)</summary>
    public static string SafePromptArg(string prompt)
    {
        var sb = new System.Text.StringBuilder(prompt.Length);
        foreach (var ch in prompt)
            sb.Append(ch is '"' or '&' or '|' or '<' or '>' or '^' or '%' or '!' or '\r' or '\n' or '`' ? ' ' : ch);
        return sb.ToString().Trim();
    }

    /// <summary>
    /// 앱 화면 열기 (시작하기 버튼 · MCP open_app_page). 알 수 없는 이름이면 false. 이름은 NormalizeAppPage 로 맞춘 뒤 판단한다.
    /// hosts · new_host · cloud · kubernetes · vault · known_hosts · settings · settings_&lt;섹션&gt;(SettingsSectionFor) · onboarding
    /// </summary>
    internal bool OpenAppPage(string page)
    {
        page = NormalizeAppPage(page);
        var section = SettingsSectionFor(page);
        if (section == null && page is not ("hosts" or "new_host" or "cloud" or "kubernetes" or "vault" or "known_hosts" or "settings" or "onboarding"))
            return false;
        SelectHome();
        Dialog.RestoreIfMinimized(this);   // 최대화였으면 최대화로
        Activate();
        switch (page)
        {
            case "hosts": NavHosts.IsChecked = true; break;
            case "new_host": NavHosts.IsChecked = true; OpenEditor(null); break;
            case "cloud": NavCloud.IsChecked = true; break;
            case "kubernetes": NavK8s.IsChecked = true; break;
            case "vault": NavVault.IsChecked = true; break;
            case "known_hosts": NavKnown.IsChecked = true; break;
            case "onboarding": Dispatcher.BeginInvoke(ShowOnboarding, DispatcherPriority.Background); break;
            default: NavSettings.IsChecked = true; break;   // settings · settings_<섹션>
        }
        if (section is { } s)
        {
            // 섹션 제목이 아닌 입력란(클라우드 자동 동기화)은 위의 제목·설명이 보이게 여백을 넉넉히
            var above = s.StartsWith("Sec", StringComparison.Ordinal) ? 8 : 120;
            Dispatcher.BeginInvoke(() => JumpToSettingsSection(s, above), DispatcherPriority.Loaded);
        }
        return true;
    }

    /// <summary>open_app_page 이름 정리: 소문자 · 앞뒤 공백 제거 · 별칭(k8s → kubernetes, settings_lang → settings_language 등)</summary>
    internal static string NormalizeAppPage(string page)
    {
        var p = page.Trim().ToLowerInvariant().Replace('-', '_');
        return p switch
        {
            "k8s" or "kube" => "kubernetes",
            "settings_lang" => "settings_language",
            "settings_ports_default" or "settings_default_ports" => "settings_ports",
            "settings_terminal_use" => "settings_terminal",
            "settings_cloud" or "settings_sync" => "settings_cloud_sync",
            "settings_default_vault" => "settings_vault",
            "settings_fonts" => "settings_font",
            _ => p,
        };
    }

    /// <summary>
    /// Settings 섹션 바로가기 → 스크롤할 요소 이름 (x:Name). 섹션이 아니면 null.
    /// Sec* 는 Settings 위쪽 바로가기 칩 11개와 같은 섹션, cloud_sync 는 칩이 없는 '클라우드 자동 동기화' 의 첫 입력란
    /// </summary>
    internal static string? SettingsSectionFor(string normalizedPage) => normalizedPage switch
    {
        "settings_language" => "SecLang",
        "settings_vault" => "SecVault",
        "settings_cloud_sync" => "CloudSyncStartBox",
        "settings_theme" => "SecTheme",
        "settings_font" => "SecFont",
        "settings_terminal" => "SecTermUse",
        "settings_ssh" => "SecSsh",
        "settings_sftp" => "SecSftp",
        "settings_ports" => "SecPorts",
        "settings_login" => "SecLogin",
        "settings_claude" => "SecClaude",
        "settings_rdp" => "SecRdp",
        _ => null,
    };

    /// <summary>open_app_page 가 아는 화면 이름 (입력 창 종류 제외) — 도구 설명 · 오류 안내용</summary>
    internal static readonly string[] AppPageNames =
    {
        "hosts", "new_host", "cloud", "kubernetes", "vault", "known_hosts", "settings",
        "settings_language", "settings_vault", "settings_cloud_sync", "settings_theme", "settings_font", "settings_terminal",
        "settings_ssh", "settings_sftp", "settings_ports", "settings_login", "settings_claude", "settings_rdp", "onboarding",
    };
}
