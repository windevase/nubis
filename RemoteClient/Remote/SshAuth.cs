using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Nubis;

/// <summary>서버가 묻는 인증 질문 (keyboard-interactive 의 OTP·비밀번호 변경 등) 한 묶음</summary>
public sealed record AuthPromptRequest(string Title, string Instruction, IReadOnlyList<AuthPromptField> Fields)
{
    /// <summary>입력 창이 채운다: 질문별 "이 답 기억하기" 체크 (CanRemember 인 질문만)</summary>
    public bool[] Remember { get; } = new bool[Fields.Count];
}

/// <param name="Secret">입력값을 가린다 (서버가 화면 표시(echo)를 끈 질문)</param>
/// <param name="CanRemember">"이 답 기억하기" 를 보여준다 (화면에 보이는 질문만 — OTP 코드처럼 가려지는 값은 기억하지 않음)</param>
public sealed record AuthPromptField(string Label, bool Secret, bool CanRemember = false);

/// <summary>
/// 대화형 연결(SSH 탭·SFTP 패널)에서 서버의 인증 질문에 사용자가 답하게 한다.
/// ask 는 SSH.NET 의 백그라운드 스레드에서 호출되므로 창은 호출하는 쪽이 UI 스레드로 넘겨 띄운다. null 이면 취소.
/// 이 객체가 없는 비대화형 연결(run_command·SFTP 도구)은 비밀번호로 답할 수 없는 질문을 받으면 바로 실패한다.
/// </summary>
/// <param name="remembered">호스트에 기억해 둔 답 (질문 → 답). 화면에 보이는 질문에만 쓴다</param>
/// <param name="remember">"이 답 기억하기" 를 고른 답 저장 (null 이면 체크박스를 보이지 않음)</param>
public sealed class AuthPrompter(Func<AuthPromptRequest, string[]?> ask, Action<string>? banner = null,
    IReadOnlyDictionary<string, string>? remembered = null, Action<string, string>? remember = null)
{
    /// <summary>인증 단계 대기 시간 — 사용자가 OTP 등을 입력하는 동안 연결 타임아웃(15초)에 걸리지 않게</summary>
    public static readonly TimeSpan AuthTimeout = TimeSpan.FromMinutes(3);

    private TimeSpan? _origTimeout;

    internal string[]? Ask(AuthPromptRequest r) => ask(r);
    internal Action<string>? Banner => banner;
    internal string? Remembered(string prompt) =>
        !SkipRemembered && remembered != null && remembered.TryGetValue(prompt, out var a) ? a : null;
    internal const int MaxRememberedPerSession = 16;
    internal int RememberedSavedCount { get; set; }
    internal Action<string, string>? RememberAnswer => remember;

    /// <summary>
    /// 이번 시도에서 서버의 호스트키를 받았거나 인증 질문을 받음 — 이 뒤의 끊김·시간 초과(Push·OTP 대기 초과, LoginGraceTime,
    /// MaxAuthTries)는 네트워크 오류로 보지 않는다. 공인 IP 재시도·자동 재연결이 비밀번호와 새 Push 를 다시 보내 계정이 잠기지 않게.
    /// </summary>
    public bool ReachedAuth { get; internal set; }

    /// <summary>인증을 실제로 시작함 (keyboard-interactive 질문을 받았거나 password 방식으로 비밀번호를 보냄)</summary>
    public bool AuthStarted { get; internal set; }

    /// <summary>이번 시도에서 호스트에 기억해 둔 답을 썼음 — 실패했으면 다음 시도는 기억한 답 없이 묻는다</summary>
    public bool UsedRemembered { get; internal set; }

    /// <summary>기억해 둔 답을 쓰지 않고 사용자에게 묻는다 (직전 시도가 기억한 답으로 실패한 경우 탭이 켠다)</summary>
    public bool SkipRemembered { get; set; }

    internal void MarkAuthStarted() => AuthStarted = ReachedAuth = true;

    /// <summary>서버 요구로 비밀번호를 바꿨으면 새 비밀번호 (연결 후 저장값 갱신용)</summary>
    public string? NewPassword { get; internal set; }

    /// <summary>
    /// 마지막으로 받은 인증 질문에 저장된 비밀번호로만 답했음 — 이 상태로 인증이 실패했으면
    /// 다음 질문(OTP 등)까지 가지 못하고 저장된 비밀번호가 거부된 것이다.
    /// </summary>
    public bool LastAnsweredWithSavedPassword { get; internal set; }

    /// <summary>
    /// 사용자가 입력 창에서 서버의 질문(OTP·인증 코드 등)에 직접 답했음 — 이 뒤의 인증 실패는 비밀번호보다 입력한 값(OTP 만료·오타)일 가능성이 크다.
    /// KbdAuth.FailureHint 의 answeredPrompt 로 넘겨 "비밀번호가 틀렸다" 로만 안내하지 않게 한다.
    /// </summary>
    public bool AnsweredByUser { get; internal set; }

    /// <summary>
    /// 사용자가 인증 입력 창(OTP·비밀번호 변경)을 취소했음 — 인증 실패가 아니므로 계정을 다시 묻지 않는다.
    /// SSH.NET 이 예외 종류를 바꿔 전달하더라도 알 수 있게 예외(AuthPromptCancelledException)와 별도로 둔다.
    /// </summary>
    public bool Cancelled { get; internal set; }

    private EventHandler<HostKeyEventArgs>? _hostKeyHandler;

    /// <summary>
    /// Connect 전에 호출. 키 교환이 끝나 호스트키를 받은 뒤(= TCP 연결·키 교환 타임아웃은 그대로 둔 채)
    /// 인증 단계의 대기 시간만 늘린다. SSH.NET 은 인증 응답을 ConnectionInfo.Timeout 만큼만 기다린다.
    /// </summary>
    public void Attach(BaseClient client)
    {
        var ci = client.ConnectionInfo;
        _origTimeout = ci.Timeout;
        if (_hostKeyHandler != null) client.HostKeyReceived -= _hostKeyHandler;
        _hostKeyHandler = (_, _) =>
        {
            ReachedAuth = true;
            if (ci.Timeout < AuthTimeout) ci.Timeout = AuthTimeout;
        };
        client.HostKeyReceived += _hostKeyHandler;
    }

    /// <summary>
    /// Connect 뒤(성공·실패 모두) 호출 — 채널 열기 등 이후 동작의 타임아웃을 원래대로.
    /// 호스트키 이벤트 처리기도 뗀다 — 연결 뒤 키 재교환(rekey) 때 다시 3분으로 늘리지 않게.
    /// </summary>
    public void Detach(BaseClient client)
    {
        if (_hostKeyHandler != null)
        {
            client.HostKeyReceived -= _hostKeyHandler;
            _hostKeyHandler = null;
        }
        if (_origTimeout is { } t) client.ConnectionInfo.Timeout = t;
    }
}

/// <summary>사용자가 서버의 인증 질문(OTP·비밀번호 변경) 입력 창을 취소함 — 인증 실패와 구분한다</summary>
public sealed class AuthPromptCancelledException(string message) : SshAuthenticationException(message);

/// <summary>
/// 로컬 SSH 키를 읽지 못함 (키 암호가 틀림·파일 없음·지원하지 않는 형식) — 다시 시도해도 같으므로 자동 재연결하지 않는다.
/// 기존 호출하는 쪽(InvalidOperationException·Exception 을 잡는 곳)이 그대로 동작하도록 InvalidOperationException 을 상속.
/// </summary>
public sealed class SshKeyLoadException(string message, Exception inner) : InvalidOperationException(message, inner);

/// <summary>
/// ssh-agent 가 서명하지 못함 (하드웨어 키(FIDO) 터치 대기 초과·확인 거부·에이전트 응답 없음).
/// 에이전트의 TimeoutException 이 그대로 나가면 네트워크 실패로 분류돼 공인 IP 재시도·자동 재연결로 터치 요청이 반복된다 —
/// 인증 실패(SshAuthenticationException)로 바꿔 다시 시도하지 않게 한다.
/// </summary>
public sealed class SshAgentSignException(string message, Exception inner) : SshAuthenticationException(message, inner);

/// <summary>연결 실패 분류 (UI·SSH.NET 연결과 무관, 테스트 대상)</summary>
public static class SshFailure
{
    /// <summary>네트워크 계층 실패로 보이는가 (연결 거부·시간 초과·끊김)</summary>
    public static bool IsNetwork(Exception ex) =>
        ex is System.Net.Sockets.SocketException or SshOperationTimeoutException or SshConnectionException or TimeoutException ||
        ex.InnerException is System.Net.Sockets.SocketException;

    /// <summary>
    /// 다시 시도해도 같거나, 다시 시도하면 위험한 실패 (자동 재연결·공인 IP 재시도 하지 않음):
    /// 인증 실패·입력 취소·로컬 키 오류, 그리고 비밀번호·keyboard-interactive 답을 실제로 보낸 뒤(authStarted)의 모든 실패 —
    /// 그 뒤의 시간 초과·끊김을 다시 시도하면 비밀번호와 새 Push·OTP 요청이 또 나가 계정이 잠길 수 있다.
    /// 공개키만 써 본 시도(재부팅 중 pam_nologin, 인증 중 VPN 순단 등)의 끊김·시간 초과는 네트워크 실패로 보고 다시 시도해도 된다
    /// (인증 실패 SshAuthenticationException 은 여전히 다시 시도하지 않는다).
    /// </summary>
    public static bool IsPermanent(Exception ex, bool authStarted) =>
        authStarted || ex is SshAuthenticationException or SshKeyLoadException || IsTooManyAuthFailures(ex);

    /// <summary>
    /// 서버가 인증 시도 횟수 초과(MaxAuthTries — "Too many authentication failures")로 끊음. 비밀번호를 보내기 전
    /// (키 여러 개·RSA 알고리즘별 시도로 횟수를 다 씀)에도 올 수 있고, 네트워크 문제가 아니라 다시 해도 같은 결과다 —
    /// 다른 주소·자동 재연결로 반복하면 실패 횟수만 쌓여 계정(IP) 잠금으로 이어질 수 있다.
    /// </summary>
    public static bool IsTooManyAuthFailures(Exception ex) =>
        ex is SshConnectionException ce &&
        (ce.DisconnectReason == Renci.SshNet.Messages.Transport.DisconnectReason.NoMoreAuthenticationMethodsAvailable ||
         ce.Message.Contains("too many authentication failures", StringComparison.OrdinalIgnoreCase));

    /// <summary>사설 IP 실패 뒤 공인 IP 로 한 번 더 시도해도 되는가 (비밀번호·OTP 를 보내기 전의 네트워크 실패만)</summary>
    public static bool CanTryPublicIp(Exception ex, bool authStarted) => !IsPermanent(ex, authStarted) && IsNetwork(ex);

    /// <summary>
    /// 점프 서버 연결 실패의 종류 — 인증을 시작한 뒤(비밀번호·OTP 답을 보냄, 비대화형은 호스트키를 받은 뒤)의 실패는 네트워크 실패로 보지 않는다
    /// </summary>
    public static JumpFailure JumpKind(Exception ex, bool keyRejected, bool authStarted) =>
        keyRejected ? JumpFailure.HostKey
        : ex is SshAuthenticationException || IsTooManyAuthFailures(ex) ? JumpFailure.Auth
        : ex is SshKeyLoadException ? JumpFailure.Config
        : authStarted ? JumpFailure.AuthPhase
        : JumpFailure.Network;
}

/// <summary>Build 가 인증 구성에 대해 알려 주는 값 (호출하는 쪽이 만들어 넘기고, 연결을 시도한 뒤 읽는다)</summary>
public sealed class AuthBuildInfo
{
    /// <summary>
    /// 저장된 비밀번호가 SSH 키의 암호로 쓰였다 (따로 저장한 키 암호가 없었음) — 서버 비밀번호로는 보내지 않았다.
    /// 이 값은 서버의 sudo 비밀번호도 아니므로 sudo -S 로 보내지 않는다
    /// </summary>
    public bool PasswordUsedAsKeyPassphrase { get; internal set; }

    /// <summary>이번 연결에서 저장된 비밀번호를 서버에 실제로 보냈다 (keyboard-interactive 자동 응답 또는 password 방식)</summary>
    public bool PasswordSent { get; internal set; }
}

public static class SshAuth
{
    /// <summary>
    /// 키 / 비밀번호 / keyboard-interactive 인증을 담은 ConnectionInfo.
    /// prompter 가 있으면(대화형) 비밀번호로 답할 수 없는 질문(OTP 등)을 사용자에게 묻고,
    /// 비밀번호가 없어도 keyboard-interactive 를 시도한다 (키 + OTP 를 요구하는 서버).
    /// </summary>
    /// <param name="tunnel">점프 서버 터널을 거치면 그 로컬 포트로 접속 (호스트키는 호출하는 쪽이 대상 서버 기준으로 확인)</param>
    /// <param name="info">인증 구성 정보를 돌려받을 상자 (비밀번호를 키 암호로 썼는지, 비밀번호를 서버에 보냈는지)</param>
    public static ConnectionInfo Build(HostEntry host, string user, string password, int timeoutSec = 15, AuthPrompter? prompter = null, JumpTunnel? tunnel = null, AuthBuildInfo? info = null)
    {
        // 순서가 시도 순서다 (SSH.NET 은 서버가 허용한 것 중 이 목록 순서대로 시도). OpenSSH 와 같이 키 → keyboard-interactive → password.
        // password 를 먼저 하면, 2단계 인증(PAM 의 OTP·Push 등)을 keyboard-interactive 로만 받는 서버에서 password 방식이
        // 다음 질문에 답하지 못해 실패하고, 그 실패 때문에 이어지는 keyboard-interactive 까지 거부된다 (OpenSSH 는 되는데 Nubis 만 실패).
        var methods = new List<AuthenticationMethod>();
        // ssh-rsa(SHA-1) 서명을 낼지는 서버 배너(ServerVersion)를 보고 정한다 — 배너는 인증 전에 받으므로 키 목록을 인증할 때 고른다
        ConnectionInfo? ciRef = null;
        string? ServerVersion() => ciRef?.ServerVersion;
        PrivateKeyFile? key = null;
        List<IDisposable>? ownedKeys = null;
        try
        {
            var (loadedKey, keyPassphraseIsLoginPassword) = LoadKey(host, password);
            key = loadedKey;
            // 로그인 비밀번호로 키의 암호를 풀었으면 그 값은 서버의 비밀번호가 아니다 (키 암호와 로그인 비밀번호는 다른 비밀) —
            // keyboard-interactive 자동 응답·password 방식으로 서버에 보내지 않는다 (대화형은 서버가 물으면 사용자에게, 비대화형은 키만)
            var loginPassword = keyPassphraseIsLoginPassword ? "" : password;
            if (info != null) info.PasswordUsedAsKeyPassphrase = keyPassphraseIsLoginPassword;
            if (key != null)
            {
                // 지정한 키: SHA-2 서명 먼저, ssh-rsa(SHA-1)는 옛 서버용으로 맨 뒤 (SSH.NET 기본 순서는 ssh-rsa 가 처음).
                // rsa-sha2 를 모르는 옛 OpenSSH(7.2 미만)면 ssh-rsa 를 먼저 (모르는 알고리즘 시도로 실패 횟수를 쓰지 않게)
                var keyMethod = new PrivateKeyAuthenticationMethod(user, new AlgorithmSource(key.HostKeyAlgorithms.ToList(), specifiedKey: true, ServerVersion, [key]));
                key = null;
                methods.Add(keyMethod);
            }
            else
            {
                // 키를 지정하지 않았으면 OpenSSH 처럼 ssh-agent 의 키 → ~/.ssh 기본 키 순으로.
                // 같은 키(에이전트에 올린 id_rsa 등)를 두 번 내밀지 않고, rsa-sha2 를 아는 OpenSSH(7.2+)에는 ssh-rsa(SHA-1)를 내밀지 않아 공개키 시도 횟수를 줄인다 —
                // 서버의 MaxAuthTries(기본 6)를 공개키 시도로 다 써 버리면 비밀번호·OTP 까지 가지 못하고 끊긴다.
                // 옛 OpenSSH·다른 SSH 서버(네트워크 장비 등)는 ssh-rsa 만 받을 수 있어 남겨 둔다 (2차 점검에서 빼 버려 기본 id_rsa 로 붙던 옛 서버가 안 되던 문제)
                var algs = new List<HostAlgorithm>();
                ownedKeys = new List<IDisposable>();
                if (SshAgent.KeySource() is { } agent) algs.AddRange(agent.HostKeyAlgorithms);
                foreach (var k in LoadDefaultKeys())
                {
                    if (k is IDisposable d) ownedKeys.Add(d);
                    algs.AddRange(k.HostKeyAlgorithms);
                }
                if (PickAlgorithms(algs, Sha1Rsa.Last).Count > 0)
                {
                    var keyMethod = new PrivateKeyAuthenticationMethod(user, new AlgorithmSource(algs, specifiedKey: false, ServerVersion, ownedKeys));
                    ownedKeys = null;
                    methods.Add(keyMethod);
                }
                else
                {
                    foreach (var d in ownedKeys) d.Dispose();
                    ownedKeys = null;
                }
            }
            var state = new KbdAuth.State();
            if (!string.IsNullOrEmpty(loginPassword) || prompter != null)
            {
                var kbd = new KeyboardInteractiveAuthenticationMethod(user);
                kbd.AuthenticationPrompt += (_, e) => Answer(e, loginPassword, state, prompter, info);
                methods.Add(kbd);
            }
            if (!string.IsNullOrEmpty(loginPassword))
            {
                var pw = new PasswordAuthenticationMethod(user, loginPassword);
                pw.PasswordExpired += (_, e) => e.NewPassword = System.Text.Encoding.UTF8.GetBytes(AskNewPassword(prompter));
                methods.Add(new PasswordUnlessSent(pw, state, prompter, info));
            }
            if (methods.Count == 0) throw new InvalidOperationException("인증 정보(비밀번호 또는 키)가 없습니다.");
            var ci = new OwnedConnectionInfo(tunnel?.LocalHost ?? host.Address, tunnel?.LocalPort ?? host.Port, user, methods.ToArray()) { Timeout = TimeSpan.FromSeconds(timeoutSec) };
            ciRef = ci;
            if (prompter?.Banner is { } banner)
                ci.AuthenticationBanner += (_, e) => { if (!string.IsNullOrWhiteSpace(e.BannerMessage)) banner(e.BannerMessage); };
            return ci;
        }
        catch
        {
            if (key != null) try { key.Dispose(); } catch { }
            if (ownedKeys != null)
                foreach (var d in ownedKeys)
                    try { d.Dispose(); } catch { }
            DisposeMethods(methods);
            throw;
        }
    }

    private static void DisposeMethods(IEnumerable<AuthenticationMethod> methods)
    {
        foreach (var m in methods)
        {
            if (m is PrivateKeyAuthenticationMethod pk)
            {
                foreach (var ks in pk.KeyFiles)
                    if (ks is IDisposable kd)
                        try { kd.Dispose(); } catch { }
            }
            if (m is IDisposable md)
                try { md.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 인증 수단과 개인키 리소스를 소유하고 Dispose 시 함께 해제하는 ConnectionInfo.
    /// (SharedSftpClient 는 터미널의 ConnectionInfo 를 빌려 쓰므로 절대 해제하지 않는다)
    /// </summary>
    internal sealed class OwnedConnectionInfo : ConnectionInfo, IDisposable
    {
        private readonly IReadOnlyList<AuthenticationMethod> _ownedMethods;
        private int _disposed;

        public OwnedConnectionInfo(string host, int port, string username, AuthenticationMethod[] authenticationMethods)
            : base(host, port, username, authenticationMethods)
        {
            _ownedMethods = authenticationMethods;
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
            DisposeMethods(_ownedMethods);
        }
    }

    /// <summary>
    /// 클라이언트를 닫고, 소유한 ConnectionInfo 가 있으면 함께 해제한다.
    /// SharedSftpClient 는 터미널의 ConnectionInfo 를 빌려 쓰므로 절대 해제하지 않는다.
    /// </summary>
    internal static void DisposeClient(BaseClient? client)
    {
        if (client == null) return;
        IDisposable? ownedInfo = null;
        if (client is not SharedSftpClient)
            try { ownedInfo = client.ConnectionInfo as IDisposable; } catch { }
        try { client.Dispose(); } catch { }
        try { ownedInfo?.Dispose(); } catch { }
    }

    /// <summary>
    /// 서버 요구로 비밀번호를 바꾼 뒤 이 탭이 쓸 값. 저장된 비밀번호를 쓰던 경우면 새 값으로 저장(Save)하지만,
    /// 그 비밀번호가 SSH 키의 암호로 쓰이던 값(<paramref name="usedAsKeyPassphrase"/>)이면 덮어쓰지 않고 그대로 둔다 (KeptKeyPassphrase) —
    /// 새 서버 비밀번호로 덮어쓰면 다음 연결에서 키를 열 수 없다
    /// </summary>
    internal static (string Password, bool Save, bool KeptKeyPassphrase) AfterPasswordChange(string password, string newPassword, bool usedAsKeyPassphrase,
        bool canSave, string savedPassword, bool save)
    {
        if (usedAsKeyPassphrase) return (password, save, true);
        if (canSave && password == savedPassword && !string.IsNullOrEmpty(savedPassword)) save = true;
        return (newPassword, save, false);
    }

    /// <summary>
    /// 공개키 인증에 내밀 서명 알고리즘 목록 — 읽을 때(= SSH.NET 이 인증할 때, 서버 배너를 받은 뒤) 서버에 맞춰 PickAlgorithms 로 정리한다.
    /// 배너를 아직 모르면 ssh-rsa 를 맨 뒤에 둔다 (옛 서버 호환)
    /// </summary>
    private sealed class AlgorithmSource(IReadOnlyList<HostAlgorithm> algs, bool specifiedKey, Func<string?> serverVersion, IReadOnlyList<IDisposable> ownedKeys) : IPrivateKeySource, IDisposable
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms => PickAlgorithms(algs, Sha1RsaFor(serverVersion(), specifiedKey));

        public void Dispose()
        {
            foreach (var d in ownedKeys)
                try { d.Dispose(); } catch { }
        }
    }

    /// <summary>ssh-rsa(SHA-1) 서명을 어떻게 낼지</summary>
    public enum Sha1Rsa
    {
        /// <summary>내밀지 않음 (rsa-sha2 를 아는 서버)</summary>
        Drop,
        /// <summary>SHA-2 서명을 다 시도한 뒤 맨 뒤에 (서버를 모를 때)</summary>
        Last,
        /// <summary>SHA-2 보다 먼저 (rsa-sha2 를 모르는 옛 서버)</summary>
        First,
    }

    private static readonly Regex OpenSshVersion = new(@"OpenSSH_(?:for_Windows_)?(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 서버 배너(예: "SSH-2.0-OpenSSH_9.6p1", "SSH-2.0-OpenSSH_for_Windows_9.5")로 ssh-rsa 정책을 정한다.
    /// OpenSSH 7.2 이상은 rsa-sha2-256/512 공개키 인증을 받으므로 ssh-rsa 가 필요 없고(8.8 부터는 기본으로 거부), 7.2 미만은 ssh-rsa 만 안다.
    /// 다른 SSH 서버(dropbear·네트워크 장비 등)·배너를 모를 때는 SHA-2 를 먼저 시도하고 ssh-rsa 를 맨 뒤에.
    /// 지정한 키(specifiedKey)는 rsa-sha2 를 아는 서버에도 맨 뒤에 남긴다 (사용자가 고른 키라 시도 하나를 더 써도 된다 — 기존 동작)
    /// </summary>
    public static Sha1Rsa Sha1RsaFor(string? serverVersion, bool specifiedKey)
    {
        var m = serverVersion == null ? Match.Empty : OpenSshVersion.Match(serverVersion);
        if (!m.Success) return Sha1Rsa.Last;
        if (!int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor))
            return Sha1Rsa.Last;
        var knowsSha2 = major > 7 || (major == 7 && minor >= 2);
        return !knowsSha2 ? Sha1Rsa.First : specifiedKey ? Sha1Rsa.Last : Sha1Rsa.Drop;
    }

    /// <summary>예전 호출 형태: allowSha1Rsa 면 ssh-rsa 를 맨 뒤로, 아니면 뺀다</summary>
    public static List<HostAlgorithm> PickAlgorithms(IEnumerable<HostAlgorithm> algs, bool allowSha1Rsa) =>
        PickAlgorithms(algs, allowSha1Rsa ? Sha1Rsa.Last : Sha1Rsa.Drop);

    /// <summary>
    /// 공개키 인증에서 시도할 (서명 알고리즘, 공개키) 목록 정리 — 순서 유지, 같은 알고리즘·같은 공개키 blob 은 한 번만
    /// (ssh-agent 와 ~/.ssh 에 같은 키가 있을 때). ssh-rsa·ssh-rsa 인증서(SHA-1 서명)는 policy 에 따라 빼거나 맨 뒤·맨 앞으로.
    /// SSH.NET 은 알고리즘마다 서버에 한 번씩 물어 실패 횟수가 쌓이므로(MaxAuthTries) 중복을 줄여야 비밀번호까지 간다.
    /// </summary>
    public static List<HostAlgorithm> PickAlgorithms(IEnumerable<HostAlgorithm> algs, Sha1Rsa policy)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<HostAlgorithm>();
        var sha1 = new List<HostAlgorithm>();
        foreach (var a in algs)
        {
            byte[] data;
            try { data = a.Data; }
            catch { continue; }
            if (!seen.Add(a.Name + " " + Convert.ToBase64String(data))) continue;
            if (a.Name is "ssh-rsa" or "ssh-rsa-cert-v01@openssh.com")
            {
                if (policy != Sha1Rsa.Drop) sha1.Add(a);
                continue;
            }
            result.Add(a);
        }
        if (policy == Sha1Rsa.First) result.InsertRange(0, sha1);
        else result.AddRange(sha1);
        return result;
    }

    /// <summary>
    /// password 방식: 같은 연결에서 keyboard-interactive 로 이미 이 비밀번호를 보냈다가 실패했으면 다시 보내지 않고 멈춘다.
    /// 그대로 두면 2단계 인증 서버에서 Push 시간 초과·OTP 오류 뒤 같은 비밀번호가 password 방식으로 한 번 더 나가
    /// (그 서버에서는 성공할 수 없음) 실패 횟수만 두 배로 쌓여 계정이 빨리 잠긴다.
    /// keyboard-interactive 를 허용하지 않는 서버(password 만)에서는 그대로 password 방식으로 보낸다.
    /// </summary>
    private sealed class PasswordUnlessSent(PasswordAuthenticationMethod inner, KbdAuth.State state, AuthPrompter? prompter, AuthBuildInfo? info) : AuthenticationMethod(inner.Username)
    {
        public override string Name => inner.Name;

        public override AuthenticationResult Authenticate(Session session)
        {
            if (state.PasswordUsed)
                throw new SshAuthenticationException("Permission denied (keyboard-interactive).");
            prompter?.MarkAuthStarted();   // 비밀번호를 보낸다 — 이 뒤의 실패는 다시 시도하지 않는다
            if (info != null) info.PasswordSent = true;
            var result = inner.Authenticate(session);
            AllowedAuthentications = inner.AllowedAuthentications;
            return result;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    internal const int MaxKbdPrompts = 16;
    internal const int MaxKbdRounds = 16;
    internal const int MaxKbdInstructionLength = 4096;
    internal const int MaxKbdPromptLength = 512;

    internal static string SanitizePromptText(string? s, int maxLen, bool allowNewline = false)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new System.Text.StringBuilder(Math.Min(s.Length, maxLen));
        for (var i = 0; i < s.Length; i++)
        {
            if (sb.Length >= maxLen) break;
            var ch = s[i];
            if (ch is '\u2028' or '\u2029')
            {
                sb.Append(allowNewline ? '\n' : ' ');
                continue;
            }
            if (McpHelpers.IsInvisibleFormatChar(s, i))
                continue;
            if (char.IsControl(ch))
            {
                if (allowNewline && ch is '\n' or '\t') sb.Append(ch);
                else if (ch == '\r') continue;
                else sb.Append(' ');
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>keyboard-interactive 질문 응답: 로그인 비밀번호 질문은 저장된 비밀번호로(한 번만), 나머지는 사용자에게</summary>
    private static void Answer(AuthenticationPromptEventArgs e, string password, KbdAuth.State state, AuthPrompter? prompter, AuthBuildInfo? info = null)
    {
        prompter?.MarkAuthStarted();
        if (++state.Rounds > MaxKbdRounds)
            throw new SshAuthenticationException("Too many keyboard-interactive authentication rounds from server.");
        if (e.Prompts.Count > MaxKbdPrompts)
            throw new SshAuthenticationException("Too many authentication prompts from server.");
        var prompts = e.Prompts.OrderBy(p => p.Id).ToList();
        var promptTexts = prompts.Select(p => SanitizePromptText(p.Request, MaxKbdPromptLength)).ToList();
        var instruction = SanitizePromptText(e.Instruction, MaxKbdInstructionLength, allowNewline: true);
        var auto = KbdAuth.AutoFill(promptTexts, password, state);
        for (var i = 0; i < prompts.Count; i++)
            if (auto[i] != null) { prompts[i].Response = auto[i]; if (info != null) info.PasswordSent = true; }

        // 호스트에 기억해 둔 답 ("Choose [1] Push, or [2] TOTP" 같은 고정 선택). KbdAuth.CanRemember 참고 —
        // 예전에 저장된 OTP 같은 값은 쓰지 않고, 같은 인증 교환에서 같은 질문이 다시 나오면 사용자에게 묻는다
        var memo = new string?[prompts.Count];
        if (prompter != null)
            for (var i = 0; i < prompts.Count; i++)
                if (auto[i] == null && prompter.Remembered(promptTexts[i]) is { } a &&
                    KbdAuth.CanRemember(promptTexts[i], prompts[i].IsEchoed, a) &&
                    state.UsedRemembered.Add(promptTexts[i]))
                {
                    prompts[i].Response = memo[i] = a;
                    prompter.UsedRemembered = true;
                }
        var restIndices = Enumerable.Range(0, prompts.Count).Where(i => auto[i] == null && memo[i] == null).ToList();

        if (prompter != null)
        {
            // OpenSSH 처럼 서버의 질문을 터미널에 보여준다 — 어느 단계에서 실패했는지 알 수 있게 (비밀번호·가려진 값은 쓰지 않음)
            prompter.LastAnsweredWithSavedPassword = restIndices.Count == 0 && auto.Any(x => x != null) && memo.All(x => x == null);
            if (prompter.Banner is { } show)
            {
                var lines = new List<string>();
                if (!string.IsNullOrWhiteSpace(instruction)) lines.Add(instruction);
                for (var i = 0; i < prompts.Count; i++)
                    lines.Add(promptTexts[i] + "  " + (auto[i] != null ? L.T("(비밀번호로 답함)")
                        : memo[i] != null ? (memo[i]!.Length == 0 ? L.T("(기억한 답: 빈 값)") : L.F("(기억한 답: {0})", memo[i]!))
                        : L.T("(입력 창)")));
                if (lines.Count > 0) show(string.Join("\n", lines));
            }
        }
        if (restIndices.Count == 0) return;

        if (prompter == null)
            throw new SshAuthenticationException(KbdAuth.NonInteractiveError(promptTexts[restIndices[0]], state.PasswordUsed));

        var canRemember = prompter.RememberAnswer != null && prompter.RememberedSavedCount < AuthPrompter.MaxRememberedPerSession;
        var req = new AuthPromptRequest(L.T("서버가 추가 인증을 요구합니다"), instruction,
            restIndices.Select(i => new AuthPromptField(promptTexts[i], !prompts[i].IsEchoed, canRemember)).ToList());
        var answers = prompter.Ask(req);
        if (answers == null)
        {
            prompter.Cancelled = true;
            throw new AuthPromptCancelledException(L.T("인증 입력이 취소되었습니다."));
        }
        prompter.AnsweredByUser = true;
        var answered = new List<(string Prompt, string Answer)>();
        for (var idx = 0; idx < restIndices.Count; idx++)
        {
            var i = restIndices[idx];
            var answer = idx < answers.Length ? answers[idx] : "";
            prompts[i].Response = answer;
            answered.Add((promptTexts[i], answer));
            if (req.Remember[idx] && prompter.RememberedSavedCount < AuthPrompter.MaxRememberedPerSession &&
                KbdAuth.CanRemember(promptTexts[i], prompts[i].IsEchoed, answer))
            {
                prompter.RememberedSavedCount++;
                prompter.RememberAnswer?.Invoke(promptTexts[i], answer);
            }
        }
        // PAM 이 keyboard-interactive 로 비밀번호 변경을 요구함 ("New password:" → "Retype new password:") —
        // 두 값이 같으면 연결 성공 뒤 저장된 비밀번호를 새 값으로 갱신하도록 기록 (질문이 여러 번에 나뉘어 와도 State 가 이어 준다)
        if (KbdAuth.TrackNewPassword(state, answered) is { } newPassword) prompter.NewPassword = newPassword;
    }

    /// <summary>서버가 비밀번호 만료를 알림 (SSH_MSG_USERAUTH_PASSWD_CHANGEREQ) — 대화형이면 새 비밀번호를 받는다</summary>
    private static string AskNewPassword(AuthPrompter? prompter)
    {
        if (prompter == null)
            throw new SshAuthenticationException("비밀번호가 만료되어 서버가 변경을 요구합니다 — 비대화형 연결에서는 변경할 수 없습니다. 앱에서 직접 접속해 변경하세요.");
        var instruction = L.T("비밀번호가 만료되어 서버가 변경을 요구합니다.");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var a = prompter.Ask(new AuthPromptRequest(L.T("비밀번호 변경"), instruction,
                [new AuthPromptField(L.T("새 비밀번호"), true), new AuthPromptField(L.T("새 비밀번호 확인"), true)]));
            if (a == null)
            {
                prompter.Cancelled = true;
                throw new AuthPromptCancelledException(L.T("비밀번호 변경이 취소되었습니다."));
            }
            if (a.Length >= 2 && a[0].Length > 0 && a[0] == a[1])
            {
                prompter.NewPassword = a[0];
                return a[0];
            }
            instruction = a.Length >= 2 && a[0].Length == 0
                ? L.T("새 비밀번호를 입력하세요.")
                : L.T("두 비밀번호가 같지 않습니다. 다시 입력하세요.");
        }
        // 입력이 세 번 맞지 않음 — 서버가 비밀번호를 거부한 것이 아니므로 인증 실패(계정 다시 묻기)가 아니라 취소로 처리한다
        prompter.Cancelled = true;
        throw new AuthPromptCancelledException(L.T("새 비밀번호가 확인 값과 세 번 일치하지 않아 비밀번호 변경을 취소했습니다."));
    }

    /// <summary>
    /// 개인키: Vault 키 내용이 있으면 그것, 없으면 키 파일. 키에 암호가 걸려 있으면
    /// Vault 에 저장한 키 암호 → (없으면) 비밀번호 순으로 쓴다.
    /// PasswordWasPassphrase: 로그인 비밀번호로 키의 암호를 풀었음 (암호 걸린 키였고 따로 저장한 키 암호가 없었음)
    /// </summary>
    private static (PrivateKeyFile? Key, bool PasswordWasPassphrase) LoadKey(HostEntry host, string password)
    {
        // 키 암호가 틀림·파일 없음 등은 연결 실패가 아니다 — 구분해서 자동 재연결하지 않게
        try { return LoadKeyCore(host, password); }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new SshKeyLoadException(L.T("SSH 키에 암호가 걸려 있는데 키 암호(또는 비밀번호)가 저장되어 있지 않습니다."), ex);
        }
        catch (Exception ex) when (ex is not SshKeyLoadException)
        {
            throw new SshKeyLoadException(L.F("SSH 키를 읽지 못했습니다 — {0}", ex.Message), ex);
        }
    }

    /// <summary>
    /// 로컬 키 파일을 크기 상한과 경로 안전 검사(장치 경로·UNC·심볼릭 링크/정션 거부, 핸들 최종 경로 재확인)를 거쳐 읽는다.
    /// </summary>
    internal static byte[] ReadCappedKeyFileBytes(string path, int maxBytes = VaultEntryDialog.MaxImportedKeyBytes)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (string.IsNullOrWhiteSpace(path))
            throw new System.IO.InvalidDataException("키 파일 경로가 비어 있습니다.");
        if (McpHelpers.IsDevicePathPrefix(path))
            throw new System.IO.InvalidDataException("장치 경로에서는 SSH 키를 읽을 수 없습니다.");
        if (McpImport.IsUncLike(path))
            throw new System.IO.InvalidDataException("네트워크(UNC) 경로에서는 SSH 키를 읽을 수 없습니다.");
        var fullPath = System.IO.Path.GetFullPath(path);
        if (McpHelpers.IsDevicePathPrefix(fullPath))
            throw new System.IO.InvalidDataException("장치 경로에서는 SSH 키를 읽을 수 없습니다.");
        if (McpImport.IsUncLike(fullPath))
            throw new System.IO.InvalidDataException("네트워크(UNC) 경로에서는 SSH 키를 읽을 수 없습니다.");
        if (!McpHelpers.VerifyNoLinkSegments(fullPath, requireExistingLeaf: true))
            throw new System.IO.InvalidDataException("심볼릭 링크 또는 정션 경로에서는 SSH 키를 읽을 수 없습니다.");

        using var fs = new System.IO.FileStream(fullPath, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
        var finalPath = McpHelpers.FinalPathOfHandle(fs.SafeFileHandle);
        if (string.IsNullOrEmpty(finalPath) || McpHelpers.IsDevicePathPrefix(finalPath) || McpImport.IsUncLike(finalPath))
            throw new System.IO.InvalidDataException("키 파일의 실제 경로가 안전하지 않아 읽을 수 없습니다.");

        var initialCapacity = Math.Min(maxBytes, 1024 * 1024);
        if (fs.CanSeek)
        {
            if (fs.Length > maxBytes)
                throw new System.IO.InvalidDataException($"SSH 키 파일이 최대 크기({maxBytes}바이트)를 초과했습니다.");
            if (fs.Length > 0)
                initialCapacity = (int)fs.Length;
        }
        var chunk = new byte[Math.Min(maxBytes, 81920)];
        using var ms = new System.IO.MemoryStream(initialCapacity);
        try
        {
            long total = 0;
            int n;
            while ((n = fs.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += n;
                if (total > maxBytes)
                    throw new System.IO.InvalidDataException($"SSH 키 파일이 최대 크기({maxBytes}바이트)를 초과했습니다.");
                ms.Write(chunk, 0, n);
            }
            return ms.ToArray();
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(chunk);
            if (ms.TryGetBuffer(out var seg) && seg.Array != null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(seg.Array);
        }
    }

    private static (PrivateKeyFile? Key, bool PasswordWasPassphrase) LoadKeyCore(HostEntry host, string password)
    {
        if (!string.IsNullOrEmpty(host.KeyMaterial))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(host.KeyMaterial);
            try
            {
                var ownPassphrase = !string.IsNullOrEmpty(host.KeyPassphrase);
                var key = OpenKey(bytes, ownPassphrase ? host.KeyPassphrase : password, out var usedPass);
                return (key, usedPass && !ownPassphrase);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }
        }
        if (string.IsNullOrWhiteSpace(host.KeyPath)) return (null, false);
        var fileBytes = ReadCappedKeyFileBytes(host.KeyPath);
        try
        {
            var ownFilePass = !string.IsNullOrEmpty(host.KeyPassphrase);
            var fileKey = OpenKey(fileBytes, ownFilePass ? host.KeyPassphrase : password, out var filePass);
            return (fileKey, filePass && !ownFilePass);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(fileBytes);
        }
    }

    /// <summary>
    /// 키 열기: 먼저 암호 없이, 암호가 걸렸으면 pass 로. SSH.NET 은 OpenSSH·PKCS#1·PuTTY 형식에서만 "암호 필요"
    /// (SshPassPhraseNullOrEmptyException)를 알려 주고, 암호 걸린 PKCS#8("BEGIN ENCRYPTED PRIVATE KEY")은 다른 예외를 내서
    /// Vault 에 키 암호까지 저장한 PKCS#8 키가 "키를 읽지 못했습니다" 로 실패하던 문제 — 그 형식은 처음부터 암호로 연다.
    /// </summary>
    /// <param name="usedPass">pass 로 키를 풀었음 (암호가 걸린 키였음)</param>
    internal static bool IsEncryptedPkcs8(ReadOnlySpan<byte> bytes) =>
        bytes.IndexOf("-----BEGIN ENCRYPTED PRIVATE KEY-----"u8) >= 0;

    private static PrivateKeyFile OpenKey(byte[] bytes, string? pass, out bool usedPass)
    {
        usedPass = false;
        var encryptedPkcs8 = IsEncryptedPkcs8(bytes);
        if (encryptedPkcs8)
        {
            if (string.IsNullOrEmpty(pass)) throw new SshPassPhraseNullOrEmptyException("Private key is encrypted but passphrase is empty.");
            var k = new PrivateKeyFile(new System.IO.MemoryStream(bytes), pass);
            usedPass = true;
            return k;
        }
        try { return new PrivateKeyFile(new System.IO.MemoryStream(bytes)); }
        catch (SshPassPhraseNullOrEmptyException) when (!string.IsNullOrEmpty(pass))
        {
            var k = new PrivateKeyFile(new System.IO.MemoryStream(bytes), pass);
            usedPass = true;
            return k;
        }
    }

    /// <summary>기본 키 폴더 (null 이면 %USERPROFILE%\.ssh). 테스트가 빈 폴더로 바꾼다</summary>
    public static string? DefaultKeyDir { get; set; }

    /// <summary>OpenSSH 가 키를 지정하지 않았을 때 시도하는 기본 키 (이 순서)</summary>
    public static readonly string[] DefaultKeyNames = ["id_ed25519", "id_ecdsa", "id_rsa"];

    /// <summary>기본 키 파일이나 ssh-agent 키가 하나라도 있는가 (비밀번호가 없어도 먼저 키로 시도해 볼지)</summary>
    public static bool HasDefaultKeyFiles()
    {
        var dir = DefaultKeyDir ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (DefaultKeyNames.Any(n => System.IO.File.Exists(System.IO.Path.Combine(dir, n)))) return true;
        // UI 스레드에서도 불린다 — 에이전트 파이프가 없으면 묻지 않고, 있어도 짧게만 기다린다 (잠긴·확인 대기 에이전트에 멈추지 않게)
        return SshAgent.PipeExists() && SshAgent.ListKeys(SshAgent.ListTimeoutMs).Count > 0;
    }

    /// <summary>
    /// 호스트·Vault 에 키가 없을 때 OpenSSH 처럼 ~/.ssh 의 기본 키를 시도한다 (ssh host 는 되는데 Nubis 는 비밀번호를 묻는 차이 방지).
    /// 암호가 걸린 키·읽을 수 없는 키는 건너뛴다 (묻지 않음 — 쓰려면 호스트나 Vault 에 키와 암호를 지정).
    /// </summary>
    public static IPrivateKeySource[] LoadDefaultKeys() => LoadDefaultKeys(null);

    /// <param name="encrypted">암호가 걸려 건너뛴 기본 키 파일 이름(id_ed25519 등)을 담는다 — 실패 안내용</param>
    public static IPrivateKeySource[] LoadDefaultKeys(ICollection<string>? encrypted)
    {
        var dir = DefaultKeyDir ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var keys = new List<IPrivateKeySource>();
        foreach (var name in DefaultKeyNames)
        {
            var path = System.IO.Path.Combine(dir, name);
            if (!System.IO.File.Exists(path)) continue;
            byte[]? bytes = null;
            try
            {
                bytes = ReadCappedKeyFileBytes(path);
                // 암호 걸린 PKCS#8 은 SSH.NET 이 "암호 필요" 예외를 내지 않으므로 먼저 본다 (OpenKey 와 같은 판단)
                if (IsEncryptedPkcs8(bytes))
                {
                    encrypted?.Add(name);
                    continue;
                }
                keys.Add(new PrivateKeyFile(new System.IO.MemoryStream(bytes)));
            }
            catch (SshPassPhraseNullOrEmptyException) { encrypted?.Add(name); }
            catch { /* 읽을 수 없거나 지원하지 않는 형식 */ }
            finally
            {
                if (bytes != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }
        }
        return keys.ToArray();
    }

    /// <summary>
    /// 암호가 걸려 자동으로 시도하지 못한 기본 키(~/.ssh/id_*) 중 ssh-agent 에도 올라가 있지 않은 것의 이름.
    /// 키 인증이 실패했을 때 "기본 키가 있는데 왜 안 쓰나" 를 안내하는 데 쓴다 (SkippedKeysHint). 에이전트 확인은 짧게만 기다린다.
    /// </summary>
    public static List<string> SkippedEncryptedDefaultKeys()
    {
        var names = new List<string>();
        foreach (var k in LoadDefaultKeys(names)) (k as IDisposable)?.Dispose();
        if (names.Count == 0) return names;
        var dir = DefaultKeyDir ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var agentBlobs = SshAgent.PipeExists()
            ? SshAgent.ListKeys(SshAgent.ListTimeoutMs).Select(k => Convert.ToBase64String(k.Blob)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        if (agentBlobs.Count == 0) return names;
        // 같은 이름의 .pub 공개키가 에이전트에 있으면 에이전트로 이미 시도한 키 — 안내에서 뺀다
        return names.Where(n =>
        {
            try
            {
                var pubBytes = ReadCappedKeyFileBytes(System.IO.Path.Combine(dir, n + ".pub"));
                var parts = System.Text.Encoding.UTF8.GetString(pubBytes).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return !(parts.Length >= 2 && agentBlobs.Contains(parts[1]));
            }
            catch { return true; }   // .pub 가 없거나 읽지 못함 — 알 수 없으니 안내한다
        }).ToList();
    }

    /// <summary>건너뛴 암호 걸린 기본 키 안내 (없으면 null)</summary>
    public static string? SkippedKeysHint(IReadOnlyCollection<string> names) =>
        names.Count == 0 ? null
        : L.F("~/.ssh 의 {0} 은(는) 암호가 걸려 있어 자동으로 시도하지 않았습니다. 쓰려면 ssh-agent 에 올리거나(ssh-add) 호스트·Vault 에 키와 키 암호를 등록하세요.",
            string.Join(", ", names));

    /// <summary>
    /// 저장된 비밀번호를 SSH 키의 암호로 썼고 서버 비밀번호로는 보내지 않았다는 안내 — 키 암호와 서버 비밀번호가 같은 값인데
    /// 서버가 비밀번호 인증만 받으면 로그인이 안 되므로, 실패 메시지의 "비밀번호가 틀렸거나 잠김" 안내만으로는 원인을 알 수 없다
    /// </summary>
    public static string PasswordUsedAsKeyPassphraseNotice() =>
        L.T("저장된 비밀번호를 SSH 키의 암호로 사용해 서버 비밀번호로는 보내지 않았습니다. 서버 비밀번호가 따로 있으면 호스트·Vault 에 키 암호를 따로 저장하고, 비밀번호 칸에는 서버 비밀번호를 저장하세요.");

    /// <summary>호스트키·핀 저장소 키 비교용 호스트 정규화 (공백·외부 대괄호 제거, 소문자화)</summary>
    internal static string CanonicalHost(string? host)
    {
        var h = (host ?? "").Trim();
        if (h.Length >= 2 && h[0] == '[' && h[^1] == ']')
        {
            var inner = h[1..^1];
            if (!inner.Contains('[') && !inner.Contains(']'))
                h = inner.Trim();
        }
        if (h.Contains(':') && !h.Contains('[') && !h.Contains(']') &&
            System.Net.IPAddress.TryParse(h, out var ip6) && ip6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return (ip6.IsIPv4MappedToIPv6 ? ip6.MapToIPv4() : ip6).ToString().ToLowerInvariant();
        var trimmed = h.TrimEnd('.');
        if (trimmed.Length > 0) h = trimmed;
        return h.ToLowerInvariant();
    }

    public static string HostKeyId(HostEntry h) => $"{CanonicalHost(h.Address)}:{h.Port}";
    /// <summary>
    /// 저장·비교용 호스트키 지문 "키형식 SHA256:...". 형식은 협상된 서명 알고리즘(HostKeyName = rsa-sha2-512 등)이 아니라 키 형식(ssh-rsa)으로 —
    /// 같은 RSA 키라도 서버·SSH.NET 버전에 따라 rsa-sha2-512 / rsa-sha2-256 / ssh-rsa 로 달라져 "키가 바뀌었다" 로 보이던 문제.
    /// </summary>
    public static string Fingerprint(HostKeyEventArgs e) => $"{KnownHostStore.KeyType(e.HostKeyName)} SHA256:{e.FingerPrintSHA256}";

    /// <summary>같은 서버의 다른 주소에 저장된 호스트키와 비교한 결과</summary>
    public enum SiblingVerdict
    {
        /// <summary>다른 주소에 저장된 같은 형식의 키가 없음</summary>
        Unknown,
        /// <summary>다른 주소에 같은 키가 신뢰돼 있음</summary>
        Match,
        /// <summary>다른 주소에 같은 형식의 다른 키가 신뢰돼 있음 (중간자 공격일 수 있음)</summary>
        Mismatch,
        /// <summary>사용자가 다른 주소에서 이 키를 거부함</summary>
        Rejected,
        /// <summary>
        /// 다른 주소에는 신뢰한 키가 있지만 지금 키와 형식이 달라 같은 서버인지 비교할 수 없음 (ed25519 ↔ rsa 등).
        /// 처음 보는 서버처럼 자동 신뢰하면 형식을 바꿔 내미는 중간자 공격을 통과시키므로, 비대화형은 거부하고 대화형은 항상 확인 창을 띄운다.
        /// 같은 형식의 일치(Match)가 다른 주소에 있으면 그쪽이 우선한다
        /// </summary>
        OtherType,
    }

    /// <summary>
    /// 호스트의 다른 주소(기본 주소·사설 IP·공인 IP)에 저장된 호스트키와 비교한다. 호스트키는 "주소:포트" 별로 저장되므로
    /// 사설 IP 로 신뢰한 서버에 공인 IP 로 처음 접속하면(VPN 이 꺼져 공인 IP 재시도 등) 다른 키가 와도 처음 보는 서버로 자동 신뢰되던 문제를 막는다.
    /// 우선순위: Rejected > Mismatch > Match > OtherType > Unknown. 형식이 다른 키(ed25519 와 rsa)는 값을 비교할 수 없으므로
    /// 다른 주소에 신뢰한 키만 있고 형식이 다르면 OtherType (자동 신뢰하지 않음).
    /// </summary>
    /// <param name="originalAddresses">
    /// 접속용 사본의 Address 를 다른 주소(공인 IP 등)로 바꿔 넘기는 호출부가, 바꾸기 전 원래 호스트의 주소 후보(원래 Address · PrivateIp · PublicIp)를 넘긴다.
    /// 직접 등록한 호스트는 PrivateIp 가 비어 있어 Address 를 공인 IP 로 바꾸면 원래 주소(사설)가 후보에서 사라져,
    /// 그 주소에 저장된 키와 다른 키가 와도 처음 보는 서버로 자동 신뢰되던 문제를 막는다. null 이면 h 의 주소만 본다
    /// </param>
    public static (SiblingVerdict Verdict, string? Id, string? Known) CheckSiblingKeys(HostEntry h, string fp, IEnumerable<string?>? originalAddresses = null)
    {
        var verdict = SiblingVerdict.Unknown;
        string? hitId = null, hitKnown = null;
        var addrs = new List<string>();
        var self = CanonicalHost(h.Address);
        var seen = new HashSet<string>(StringComparer.Ordinal) { self };
        // 접속용 사본(ForConnection)이면 바뀌기 전 Address(OriginalAddress)도 후보 — 호출부가 원래 주소 목록을 따로 넘기지 않아도 사설 주소가 빠지지 않는다
        var candidates = new List<string?> { h.Address, h.OriginalAddress, h.PrivateIp, h.PublicIp };
        if (originalAddresses != null) candidates.AddRange(originalAddresses);
        foreach (var a in candidates)
        {
            if (string.IsNullOrWhiteSpace(a)) continue;
            var canon = CanonicalHost(a);
            if (canon.Length == 0 || !seen.Add(canon)) continue;
            addrs.Add(canon);
        }
        var type = FingerprintType(fp);
        foreach (var a in addrs)
        {
            var id = $"{a}:{h.Port}";
            var known = KnownHostStore.Get(id);
            if (known == null || known == KnownHostStore.UnavailableMark) continue;
            SiblingVerdict v;
            if (KnownHostStore.IsRejected(known))
            {
                if (known != KnownHostStore.RejectedMark(fp)) continue;   // 다른 키를 거부한 기록은 신뢰한 키가 아니다
                v = SiblingVerdict.Rejected;
            }
            else if (FingerprintType(known) != type) v = SiblingVerdict.OtherType;
            else v = known == fp ? SiblingVerdict.Match : SiblingVerdict.Mismatch;
            if (VerdictRank(v) > VerdictRank(verdict)) (verdict, hitId, hitKnown) = (v, id, known);
        }
        return (verdict, hitId, hitKnown);
    }

    /// <summary>판정 우선순위 (큰 쪽이 이김): Rejected > Mismatch > Match > OtherType > Unknown</summary>
    private static int VerdictRank(SiblingVerdict v) => v switch
    {
        SiblingVerdict.Rejected => 4,
        SiblingVerdict.Mismatch => 3,
        SiblingVerdict.Match => 2,
        SiblingVerdict.OtherType => 1,
        _ => 0,
    };

    /// <summary>지문 "형식 SHA256:..." 의 형식 부분</summary>
    private static string FingerprintType(string fp)
    {
        var sp = fp.IndexOf(' ');
        return sp > 0 ? fp[..sp] : "";
    }

    /// <summary>
    /// 비대화형 연결용 호스트키 확인 (ssh 의 accept-new 와 같음): 처음 보는 서버는 저장 후 신뢰, 저장값과 다르면 거부.
    /// 처음 보는 주소라도 같은 서버의 다른 주소에 저장된 키와 다르면(또는 거기서 거부한 키면) 거부한다.
    /// 거부 사유를 반환하고, 신뢰하면 null. (SFTP 패널 화면에도 보이므로 번역한다)
    /// </summary>
    public static string? VerifyAcceptNew(HostEntry h, HostKeyEventArgs e) => VerifyAcceptNew(h, e, null);

    /// <param name="originalAddresses">사본의 Address 를 바꿔 넘긴 호출부가 원래 호스트의 주소 후보를 넘긴다 (<see cref="CheckSiblingKeys"/>)</param>
    public static string? VerifyAcceptNew(HostEntry h, HostKeyEventArgs e, IEnumerable<string?>? originalAddresses)
    {
        var id = HostKeyId(h);
        var fp = Fingerprint(e);
        var known = KnownHostStore.Get(id);
        // OpenSSH known_hosts 참고: 폐기(@revoked)된 키는 Nubis 에 저장된 키와 같아도 항상 거부
        var openSsh = OpenSshKnownHosts.Check(h, e.HostKey, originalAddresses);
        if (openSsh == OpenSshKnownHosts.Verdict.Revoked)
            return L.F("OpenSSH known_hosts 에 폐기(@revoked)된 호스트키입니다 ({0}).", fp);
        if (known == null)
        {
            // 처음 보는 서버: 같은 키면 신뢰, 다른 키면 거부 (비대화형이라 묻지 않는다)
            var (sibling, siblingId, siblingKnown) = CheckSiblingKeys(h, fp, originalAddresses);
            if (sibling == SiblingVerdict.Rejected)
                return L.F("같은 서버의 다른 주소({0})에서 사용자가 거부한 호스트키입니다. 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.", siblingId!);
            if (sibling == SiblingVerdict.Mismatch)
                return L.F("호스트키가 같은 서버의 다른 주소({0})에 저장된 값과 다릅니다 ({1} → {2}). 중간자 공격일 수 있어 자동으로 신뢰하지 않았습니다. 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.",
                    siblingId!, siblingKnown!, fp);
            if (sibling == SiblingVerdict.OtherType)
                return L.F("같은 서버의 다른 주소({0})에는 다른 형식의 호스트키가 신뢰돼 있어({1} → {2}) 같은 서버인지 확인할 수 없습니다. 중간자 공격일 수 있어 자동으로 신뢰하지 않았습니다. 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.",
                    siblingId!, siblingKnown!, fp);
            if (openSsh == OpenSshKnownHosts.Verdict.Unreadable)
                return L.F("OpenSSH known_hosts 파일을 읽을 수 없어({0}) 호스트키를 자동으로 신뢰하지 않았습니다. 파일 권한·잠금·심볼릭 링크를 확인하거나 앱에서 직접 접속해 키를 확인·신뢰하세요.", fp);
            if (sibling == SiblingVerdict.Match)
            {
                KnownHostStore.Set(id, fp);
                return null;
            }
            if (openSsh == OpenSshKnownHosts.Verdict.Mismatch)
                return L.F("호스트키가 OpenSSH known_hosts 에 저장된 값과 다릅니다 ({0}). 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.", fp);
            if (openSsh == OpenSshKnownHosts.Verdict.OtherType)
                return L.F("OpenSSH known_hosts 에 이미 다른 형식의 호스트키가 등록돼 있어({0}) 같은 서버인지 확인할 수 없습니다. 중간자 공격일 수 있어 자동으로 신뢰하지 않았습니다. 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.", fp);
            if (openSsh != OpenSshKnownHosts.Verdict.Match && SettingsStore.Current.SshHostKeyPrompt)
                return L.F("호스트키 확인 설정이 켜져 있어 처음 보는 서버의 키({0})를 자동으로 신뢰하지 않았습니다. 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.", fp);
            KnownHostStore.Set(id, fp);
            return null;
        }
        if (KnownHostStore.IsRejected(known))
            return L.T("사용자가 이 서버의 호스트키를 거부한 적이 있습니다. 앱에서 직접 접속해 키를 확인·신뢰한 뒤 다시 시도하세요.");
        return known == fp ? null : L.F("호스트키가 저장된 값과 다릅니다 ({0} → {1}). Known Hosts 에서 확인 후 삭제하세요.", known, fp);
    }
}

/// <summary>
/// 흔한 SSH.NET·소켓 예외 → 사용자에게 보일 한 줄 설명 (화면 표시용, 번역됨). 호출하는 쪽이 "연결 실패: " 등을 앞에 붙인다.
/// 이 앱이 만든 예외(키 읽기·입력 취소·에이전트 서명)는 이미 설명 문구라 그대로. 모르는 예외는 원래 메시지 첫 줄.
/// </summary>
public static class SshErrors
{
    public static string Describe(Exception ex)
    {
        // AggregateException·TargetInvocationException 등 감싼 예외는 안쪽을 본다
        while (ex is AggregateException { InnerException: { } a }) ex = a;
        while (ex is System.Reflection.TargetInvocationException { InnerException: { } t }) ex = t;
        var first = FirstLine(ex.Message);
        switch (ex)
        {
            case SshKeyLoadException or AuthPromptCancelledException or SshAgentSignException:
                return first;
            case SshPassPhraseNullOrEmptyException:
                return L.T("SSH 키에 암호가 걸려 있는데 키 암호(또는 비밀번호)가 저장되어 있지 않습니다.");
            case SshAuthenticationException:
                return L.F("인증에 실패했습니다 ({0}).", first);
            case SftpPermissionDeniedException:
                return L.T("원격 경로에 권한이 없습니다.");
            case SftpPathNotFoundException:
                return L.T("원격 경로가 없습니다.");
            case SshOperationTimeoutException or TimeoutException:
                return L.T("서버 응답 시간이 초과되었습니다.");
            case SshConnectionException ce:
                return ce.DisconnectReason switch
                {
                    Renci.SshNet.Messages.Transport.DisconnectReason.KeyExchangeFailed =>
                        L.F("키 교환에 실패했습니다 — 호스트키를 신뢰하지 않았거나 서버와 맞는 암호화 방식이 없습니다 ({0}).", first),
                    Renci.SshNet.Messages.Transport.DisconnectReason.HostKeyNotVerifiable =>
                        L.T("호스트키를 확인할 수 없어 연결을 끊었습니다."),
                    Renci.SshNet.Messages.Transport.DisconnectReason.TooManyConnections =>
                        L.T("서버의 동시 접속 수가 가득 찼습니다. 잠시 뒤 다시 시도하세요."),
                    Renci.SshNet.Messages.Transport.DisconnectReason.ProtocolVersionNotSupported =>
                        L.T("SSH 서버가 아니거나 지원하지 않는 SSH 버전입니다."),
                    Renci.SshNet.Messages.Transport.DisconnectReason.ConnectionLost =>
                        L.T("서버와의 연결이 끊겼습니다."),
                    _ => ex.InnerException is System.Net.Sockets.SocketException se ? Socket(se) : L.F("서버가 연결을 끊었습니다 ({0}).", first),
                };
            case System.Net.Sockets.SocketException se:
                return Socket(se);
        }
        if (ex.InnerException is System.Net.Sockets.SocketException inner) return Socket(inner);
        return first;
    }

    private static string Socket(System.Net.Sockets.SocketException se) => se.SocketErrorCode switch
    {
        System.Net.Sockets.SocketError.ConnectionRefused => L.T("서버가 연결을 거부했습니다 (포트가 닫혔거나 SSH 서비스가 꺼져 있음)."),
        System.Net.Sockets.SocketError.TimedOut => L.T("연결 시간이 초과되었습니다 (주소·방화벽·보안 그룹·VPN 을 확인하세요)."),
        System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData or System.Net.Sockets.SocketError.TryAgain =>
            L.T("서버 주소를 찾을 수 없습니다 (DNS 이름을 확인하세요)."),
        System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkDown =>
            L.T("서버에 닿을 수 없습니다 (네트워크·VPN·라우팅을 확인하세요)."),
        System.Net.Sockets.SocketError.ConnectionReset or System.Net.Sockets.SocketError.ConnectionAborted =>
            L.T("서버와의 연결이 끊겼습니다."),
        _ => FirstLine(se.Message),
    };

    private static string FirstLine(string s) => s.Split('\n')[0].TrimEnd('\r');
}

/// <summary>keyboard-interactive 응답 판단 (UI·SSH.NET 과 무관, 테스트 대상)</summary>
public static class KbdAuth
{
    public sealed class State
    {
        /// <summary>이번 연결에서 저장된 비밀번호를 이미 답했음 — 또 물으면 틀렸다는 뜻이라 같은 값을 다시 보내지 않는다(계정 잠금 방지)</summary>
        public bool PasswordUsed;
        /// <summary>keyboard-interactive 라운드(호출) 횟수 — 끝없이 묻는 서버를 막는다</summary>
        public int Rounds;
        /// <summary>이번 인증 교환에서 이미 자동 입력한 기억된 답의 질문 문구 — 같은 질문을 다시 물으면 사용자에게 확인한다</summary>
        public HashSet<string> UsedRemembered { get; } = new(StringComparer.Ordinal);
        /// <summary>keyboard-interactive 비밀번호 변경에서 "New password:" 에 답한 값 (확인 질문과 같으면 새 비밀번호로 확정)</summary>
        public string? PendingNewPassword;
    }

    private static readonly Regex PasswordWord = new(@"password|passwd|passwort|kennwort|mot de passe|contraseña|비밀\s*번호|암호|パスワード|密码|密碼",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 새 비밀번호·확인 입력, OTP·토큰·인증 코드처럼 로그인 비밀번호가 아닌 질문
    // OTP 는 한글·한자와 붙여 쓴 경우("OTP비밀번호:", "OTP密码:")도 — \b 는 한글·한자도 낱말 문자로 봐서 맞지 않으므로 알파벳 경계로 본다.
    // TOTP · HOTP · mOTP 처럼 한 글자 접두가 붙은 이름("TOTP 비밀번호:", "mOTP password:")도 일회용 코드다
    private static readonly Regex NotLoginPassword = new(
        @"\bnew\b|re-?enter|re-?type|again|confirm|repeat|verif|(?<![a-z])[tmh]?otp(?![a-z])|one[- ]?time|token|\bcode\b|passcode|\bpin\b|2fa|mfa|duo|authenticator|" +
        @"einmal|\bneue[snm]?\b|wiederhol|bestätig|nouveau|nouvelle|ressaisi|répét|\bnuev[ao]\b|repit|" +
        @"새\s*(비밀|암호)|다시|확인|변경|일회용|인증\s*(번호|코드)|토큰|보안\s*코드|2차|\d\s*단계|이중\s*인증|" +
        @"ワンタイム|新しい|再入力|確認|动态|動態|一次性|新密|确认|再次",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 기억한 답을 쓰거나 저장해도 되는가: 화면에 보이는 질문의 답, 또는 가려진 질문이라도 빈 답("Press enter ...")만.
    /// 가려진 질문의 실제 값(OTP 코드·비밀번호)은 기억하지 않는다.
    /// </summary>
    public static bool CanUseRemembered(bool echoed, string answer) => echoed || answer.Length == 0;

    // OTP·토큰·인증 코드·PIN·비밀번호처럼 답이 비밀인 질문 (화면에 보이게 묻더라도 — Duo 의 "Passcode or option (1-3):" 등)
    private static readonly Regex SecretPrompt = new(
        @"\b[tmh]?otp\b|one[- ]?time|token|\bcode\b|passcode|\bpin\b|2fa|mfa|authenticator|verif|" +
        @"password|passwd|passwort|kennwort|일회용|인증\s*(번호|코드)|토큰|보안\s*코드|비밀\s*번호|암호|パスワード|密码|密碼",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LongDigits = new(@"\d{6,}", RegexOptions.CultureInvariant);
    private static readonly Regex ShortOption = new(@"^\d{1,2}$", RegexOptions.CultureInvariant);
    // 선택지 단어 ("push"·"sms"·"phone" — Duo 의 "Passcode or option" 에 숫자 대신 넣는 말). 글자만, 8자 이하
    private static readonly Regex OptionWord = new(@"^[A-Za-z]{1,8}$", RegexOptions.CultureInvariant);
    // 선택지를 고르라는 질문 — 이런 질문에서만 선택지 단어를 기억한다 ("Enter OTP:"·"Password:" 의 글자 답은 기억하지 않음)
    private static readonly Regex OptionPrompt = new(@"\boption|\bchoose|\bchoice|\bselect|\bmethod|\[\d\]|\(\d+\s*-\s*\d+\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PasswordOnlyPrompt = new(@"password|passwd|passwort|kennwort|비밀\s*번호|암호|パスワード|密码|密碼", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 이 질문의 답을 기억하거나, 기억한 답을 써도 되는가. CanUseRemembered 에 더해
    /// 6자리 이상 숫자(OTP 코드)는 기억하지 않고, OTP·토큰·코드·비밀번호를 묻는 질문은 짧은 선택지 번호("1" = Push 등)와
    /// 선택지를 고르라는 질문의 짧은 선택지 단어("push"·"sms" 등, 비밀번호 질문 제외)만 기억한다.
    /// </summary>
    public static bool CanRemember(string prompt, bool echoed, string answer)
    {
        if (!CanUseRemembered(echoed, answer)) return false;
        if (answer.Length == 0) return true;   // "Press enter to continue"
        if (LongDigits.IsMatch(answer)) return false;
        if (!SecretPrompt.IsMatch(prompt)) return true;
        var a = answer.Trim();
        return ShortOption.IsMatch(a) ||
               (OptionWord.IsMatch(a) && OptionPrompt.IsMatch(prompt) && !PasswordOnlyPrompt.IsMatch(prompt));
    }

    private static readonly Regex NewWord = new(@"\bnew\b|\bneue[snm]?\b|nouveau|nouvelle|\bnuev[ao]\b|새\s*(비밀|암호)|新しい|新密", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ConfirmWord = new(@"re-?enter|re-?type|again|confirm|repeat|verify|wiederhol|bestätig|ressaisi|répét|repit|다시|확인|再入力|確認|确认|再次", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>새 비밀번호를 묻는 질문인가 ("New password:", "새 비밀번호:") — 확인 질문은 제외</summary>
    public static bool IsNewPasswordPrompt(string request) =>
        PasswordWord.IsMatch(request) && NewWord.IsMatch(request) && !ConfirmWord.IsMatch(request);

    /// <summary>새 비밀번호 확인 질문인가 ("Retype new password:", "새 비밀번호 확인:")</summary>
    public static bool IsConfirmPasswordPrompt(string request) =>
        PasswordWord.IsMatch(request) && ConfirmWord.IsMatch(request);

    /// <summary>
    /// 사용자가 답한 질문들로 keyboard-interactive 비밀번호 변경을 추적한다. 새 비밀번호와 확인 값이 같으면 그 값, 아니면 null.
    /// 질문이 한 번에 오든 여러 번에 나뉘어 오든(State 에 이어 둠) 동작한다.
    /// </summary>
    public static string? TrackNewPassword(State state, IReadOnlyList<(string Prompt, string Answer)> answered)
    {
        string? confirmed = null;
        foreach (var (prompt, answer) in answered)
        {
            if (IsConfirmPasswordPrompt(prompt))
            {
                if (state.PendingNewPassword is { Length: > 0 } pending && answer == pending) confirmed = answer;
            }
            else if (IsNewPasswordPrompt(prompt)) state.PendingNewPassword = answer;
        }
        return confirmed;
    }

    /// <summary>로그인 비밀번호를 묻는 질문인가 ("Password:", "(current) UNIX password:", "비밀번호:")</summary>
    public static bool IsPasswordPrompt(string request) =>
        PasswordWord.IsMatch(request) && !NotLoginPassword.IsMatch(request);

    /// <summary>
    /// 질문별 자동 응답. 비밀번호 질문 하나에만, 연결당 한 번만 저장된 비밀번호를 넣는다. null 이면 사용자에게 물어야 하는 질문.
    /// </summary>
    public static string?[] AutoFill(IReadOnlyList<string> requests, string password, State state)
    {
        var result = new string?[requests.Count];
        if (string.IsNullOrEmpty(password) || state.PasswordUsed) return result;
        for (var i = 0; i < requests.Count; i++)
        {
            if (!IsPasswordPrompt(requests[i])) continue;
            result[i] = password;
            state.PasswordUsed = true;
            break;
        }
        return result;
    }

    /// <summary>NonInteractiveError 의 머리말 — 저장된 비밀번호를 보냈는데 서버가 비밀번호를 다시 물음 (비밀번호가 거부된 것)</summary>
    internal const string PasswordAskedAgainPrefix = "서버가 비밀번호를 다시 요구했습니다";
    /// <summary>NonInteractiveError 의 머리말 — OTP 등 비대화형으로 답할 수 없는 추가 입력을 요구함 (비밀번호가 거부된 것은 아님)</summary>
    internal const string ExtraInputPrefix = "서버가 추가 인증 입력을 요구합니다";

    /// <summary>예외 메시지가 "비밀번호를 다시 요구" 인가 (비대화형에서 같은 비밀번호를 다시 보내지 않고 멈춘 경우)</summary>
    internal static bool IsPasswordAskedAgain(string? message) =>
        message != null && message.StartsWith(PasswordAskedAgainPrefix, StringComparison.Ordinal);

    /// <summary>예외 메시지가 "OTP 등 추가 입력 요구" 인가</summary>
    internal static bool IsExtraInputRequired(string? message) =>
        message != null && message.StartsWith(ExtraInputPrefix, StringComparison.Ordinal);

    /// <summary>비대화형 연결에서 답할 수 없는 질문을 받았을 때의 오류 (Claude 가 읽음)</summary>
    public static string NonInteractiveError(string request, bool passwordUsed)
    {
        var q = request.Trim();
        if (passwordUsed && IsPasswordPrompt(q))
            return $"{PasswordAskedAgainPrefix} (\"{q}\") — 저장된 비밀번호가 틀렸을 수 있습니다. 계정 잠금을 막기 위해 다시 보내지 않았습니다.";
        return $"{ExtraInputPrefix} (\"{q}\") — OTP 등은 비대화형 연결(run_command·SFTP 도구)에서 답할 수 없습니다. 앱에서 이 서버의 SSH 탭을 열어(open_session) 인증을 마치면, run_command 는 그 탭의 연결로 다시 인증 없이 실행합니다.";
    }

    /// <summary>
    /// 인증 실패 메시지("Permission denied (publickey,password).")에서 서버가 허용하는 방식을 읽어
    /// 사용자에게 보일 원인 안내를 만든다. 알 수 없으면 null.
    /// </summary>
    /// <param name="answeredPrompt">사용자가 입력 창에서 서버 질문(OTP 등)에 답했음 (AuthPrompter.AnsweredByUser) — 비밀번호보다 입력값을 먼저 의심하게 안내</param>
    public static string? FailureHint(string message, bool hasKey, bool hasPassword, bool answeredPrompt = false)
    {
        var m = Regex.Match(message, @"\(([a-z0-9@.,\-]+)\)\s*\.?\s*$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var allowed = m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant()).ToHashSet();
        var pubkey = allowed.Contains("publickey");
        var pass = allowed.Contains("password") || allowed.Contains("keyboard-interactive");

        if (!pubkey && !pass)
            return L.F("서버가 이 앱이 지원하지 않는 인증 방식만 허용합니다 ({0}).", string.Join(", ", allowed));
        if (pubkey && !pass)
            return hasKey
                ? L.T("서버가 SSH 키 인증만 허용하는데 등록된 키를 받아들이지 않았습니다. 사용자명과 서버의 authorized_keys 를 확인하세요.")
                : L.T("서버가 SSH 키 인증만 허용합니다. Vault 에 SSH 키를 등록해 이 호스트에 연결하세요.");
        if (answeredPrompt && allowed.Contains("keyboard-interactive"))
            return L.T("서버가 입력한 인증 값(OTP·인증 코드 등)을 받아들이지 않았습니다. 코드가 만료되지 않았는지, 비밀번호가 맞는지 확인하세요. 여러 번 실패하면 계정이 잠길 수 있습니다.");
        if (!hasPassword && !hasKey)
            return L.T("서버가 비밀번호 인증을 요구합니다. 비밀번호를 입력하세요.");
        return L.T("사용자명 또는 비밀번호가 틀렸거나 계정이 잠겼을 수 있습니다. 여러 번 실패하면 서버가 계정을 잠글 수 있으니 확인 후 다시 시도하세요.");
    }
}
