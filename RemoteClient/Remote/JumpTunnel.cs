using System;
using System.Collections.Generic;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

/// <summary>
/// 점프 서버(ProxyJump)를 거치는 터널. 점프 서버에 SSH 로 붙어 대상 서버로 가는 로컬 포트 포워딩(127.0.0.1:임의 포트)을 연다.
/// 대상 서버에는 그 로컬 포트로 접속하되, 호스트키는 대상 서버 주소 기준으로 확인한다 (호출하는 쪽).
/// 점프 서버도 Nubis 호스트라 Vault 계정·OTP 입력 창·에이전트·기본 키가 그대로 쓰인다.
/// </summary>
public sealed class JumpTunnel : IDisposable
{
    private readonly SshClient _client;
    private readonly ForwardedPortLocal _forward;

    public string LocalHost => "127.0.0.1";
    public int LocalPort => (int)_forward.BoundPort;
    /// <summary>점프 서버 이름 (안내·오류용)</summary>
    public string JumpName { get; }

    private JumpTunnel(SshClient client, ForwardedPortLocal forward, string name)
    {
        _client = client;
        _forward = forward;
        JumpName = name;
    }

    internal static bool ShouldRetryJumpAddress(JumpFailure kind, bool keyErrorPresent, bool authStarted) =>
        kind == JumpFailure.Network && !keyErrorPresent && !authStarted;

    /// <param name="jump">점프 서버의 접속용 사본 (계정 채워진 것)</param>
    /// <param name="prompter">대화형이면 점프 서버의 인증 질문(OTP 등)을 묻는다. null 이면 비대화형</param>
    /// <param name="verifyHostKey">점프 서버 호스트키 확인 — 거부 사유, 신뢰하면 null</param>
    /// <exception cref="JumpTunnelException">점프 서버 계정 없음·호스트키 거부·인증 실패·연결 실패 (대상 서버의 실패와 구분)</exception>
    /// <exception cref="AuthPromptCancelledException">점프 서버의 인증 질문(OTP 등) 입력을 사용자가 취소함</exception>
    /// <param name="info">점프 서버 인증 구성 정보를 돌려받을 상자 (저장된 비밀번호를 키 암호로 썼는지 등). null 이면 받지 않음</param>
    internal static void ValidateJumpConfig(HostEntry jump, string targetHost, int targetPort)
    {
        // 점프 서버로 지정한 호스트가 지워졌다 — 점프 없이 직접 연결하지 않는다
        if (jump.IsMissingJump)
            throw new JumpTunnelException(L.T("점프 서버로 지정한 호스트가 목록에 없습니다 (삭제됨). 호스트 편집에서 점프 서버를 다시 고르세요."), JumpFailure.Config);
        if (jump.JumpHostId != null || jump.Jump != null)
            throw new JumpTunnelException(L.F("점프 서버 '{0}' 에 또 다른 점프 서버가 지정되어 있습니다. 다중 점프는 지원하지 않습니다.", jump.DisplayName), JumpFailure.Config);
        if (string.IsNullOrWhiteSpace(jump.Username))
            throw new JumpTunnelException(L.F("점프 서버 '{0}' 에 저장된 사용자명이 없습니다 (호스트·Vault 에 계정을 저장하세요).", jump.DisplayName), JumpFailure.Config);
        if (PortForwards.CheckTargetHost(targetHost) is { } hostErr)
            throw new JumpTunnelException(L.F("대상 호스트 주소가 올바르지 않습니다 — {0}", hostErr), JumpFailure.Config);
        if (PortForwards.CheckPort(targetPort, local: false) is { } portErr)
            throw new JumpTunnelException(L.F("대상 포트가 올바르지 않습니다 — {0}", portErr), JumpFailure.Config);
    }

    public static JumpTunnel Open(HostEntry jump, string targetHost, int targetPort, AuthPrompter? prompter, Func<HostEntry, HostKeyEventArgs, string?> verifyHostKey,
        AuthBuildInfo? info = null)
    {
        ValidateJumpConfig(jump, targetHost, targetPort);
        var candidates = SshExec.AddressOrder(jump);
        if (candidates.Count == 0)
            candidates = [jump.Address];

        JumpTunnelException? lastNetEx = null;
        foreach (var addr in candidates)
        {
            var attempt = jump.Clone();
            attempt.OriginalAddress ??= jump.Address;
            attempt.Address = addr;

            ConnectionInfo connInfo;
            try { connInfo = SshAuth.Build(attempt, attempt.Username, attempt.Password, prompter: prompter, info: info); }
            catch (Exception ex) when (ex is SshKeyLoadException or InvalidOperationException or ArgumentException)
            {
                // 점프 서버의 키를 읽지 못함 (키 암호 틀림 등) 또는 비대화형 인증 정보 없음 — 설정 문제라 다시 시도하지 않는다
                throw new JumpTunnelException(L.F("점프 서버 '{0}' — {1}", attempt.DisplayName, ex.Message), JumpFailure.Config, ex);
            }
            SshClient client;
            try { client = new SshClient(connInfo) { KeepAliveInterval = TimeSpan.FromSeconds(30) }; }
            catch { (connInfo as IDisposable)?.Dispose(); throw; }
            string? keyError = null;
            var keyReceived = false;
            var verifyHostKeyThrew = false;
            client.HostKeyReceived += (_, e) =>
            {
                keyReceived = true;
                try
                {
                    e.CanTrust = (keyError = verifyHostKey(attempt, e)) == null;
                }
                catch
                {
                    verifyHostKeyThrew = true;
                    e.CanTrust = false;
                    throw;
                }
            };
            prompter?.Attach(client);
            try { client.Connect(); }
            catch (Exception ex)
            {
                // Detach 는 Dispose 전에 — 닫힌 클라이언트의 ConnectionInfo 에 접근하면 ObjectDisposedException 이 나서 진짜 사유를 덮는다
                prompter?.Detach(client);
                SshAuth.DisposeClient(client);
                // 사용자가 입력 창을 취소함 — 실패가 아니다 (호출하는 쪽이 "취소" 로 처리)
                if (ex is AuthPromptCancelledException || prompter?.Cancelled == true)
                    throw ex as AuthPromptCancelledException ?? new AuthPromptCancelledException(ex.Message);
                var reason = keyError ?? ex.Message;
                // 비밀번호·OTP 답을 보낸 뒤의 끊김·시간 초과(OTP·Push 대기 초과, MaxAuthTries 등)는 네트워크 실패가 아니다 —
                // 다시 시도하면 점프 서버에 비밀번호·새 Push 가 또 나가 계정이 잠길 수 있다.
                // 키를 신뢰했지만 인증을 시작하기 전(호스트키 확인 창을 오래 띄워 키 교환 시간 초과, 공개키만 시도 중 끊김)은 네트워크 실패로 본다.
                // 비대화형(prompter 없음)은 인증 시작 여부를 알 수 없으므로 호스트키를 받은 뒤면 인증 단계로 본다 (예전 방식)
                var authStarted = prompter != null ? prompter.AuthStarted : keyReceived;
                var kind = SshFailure.JumpKind(ex, keyError != null, authStarted);
                var jex = kind switch
                {
                    JumpFailure.HostKey => new JumpTunnelException(L.F("점프 서버 '{0}' ({1}) 호스트키 확인 실패 — {2}", attempt.DisplayName, $"{attempt.Address}:{attempt.Port}", reason), kind, ex),
                    JumpFailure.Auth => new JumpTunnelException(L.F("점프 서버 '{0}' 인증 실패 — {1}", attempt.DisplayName, reason), kind, ex),
                    JumpFailure.AuthPhase => new JumpTunnelException(L.F("점프 서버 '{0}' 인증 중 연결이 끊기거나 시간이 초과되었습니다 — {1}", attempt.DisplayName, reason), kind, ex),
                    _ => new JumpTunnelException(L.F("점프 서버 '{0}' ({1}) 연결 실패 — {2}", attempt.DisplayName, $"{attempt.Address}:{attempt.Port}", reason), kind, ex),
                };
                if (SshFailure.IsNetwork(ex) && !verifyHostKeyThrew && ShouldRetryJumpAddress(kind, keyError != null, authStarted))
                {
                    lastNetEx = jex;
                    continue;
                }
                throw jex;
            }
            prompter?.Detach(client);

            ForwardedPortLocal? forward = null;
            try
            {
                forward = new ForwardedPortLocal("127.0.0.1", 0, PortForwards.NormalizeHost(targetHost), (uint)targetPort);
                // 터널마다 연결은 하나(대상 서버로 가는 SSH 연결)뿐 — 첫 연결을 받으면 바로 리스너를 닫는다.
                // 열어 두면 세션 내내 다른 로컬 프로세스도 이 포트로 점프 서버를 거쳐 대상 서버에 붙을 수 있다
                forward.RequestReceived += (_, _) => CloseListener(forward);
                client.AddForwardedPort(forward);
                forward.Start();
                return new JumpTunnel(client, forward, attempt.DisplayName);
            }
            catch (Exception ex)
            {
                if (forward != null)
                {
                    try { forward.Dispose(); } catch { }
                }
                SshAuth.DisposeClient(client);
                if (ex is JumpTunnelException) throw;
                throw new JumpTunnelException(L.F("점프 서버 '{0}' 터널 시작 실패 — {1}", attempt.DisplayName, ex.Message), JumpFailure.Network, ex);
            }
        }
        throw lastNetEx!;
    }

    /// <summary>ForwardedPort.RaiseClosing (SSH.NET 내부 — CloseListener 가 상태를 Stopping 으로 바꾼 뒤 Stop() 이 Closing 이벤트를 생략하는 누수 방지)</summary>
    internal static readonly System.Reflection.MethodInfo? RaiseClosingMethod =
        typeof(ForwardedPort).GetMethod("RaiseClosing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    /// <summary>ForwardedPortLocal 의 리스너 소켓 필드 (SSH.NET 내부, 업그레이드 시 Review2SshAuthTests 가 확인)</summary>
    internal static readonly System.Reflection.FieldInfo? ListenerField =
        typeof(ForwardedPortLocal).GetField("_listener", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    /// <summary>ForwardedPortLocal 의 상태 필드 (SSH.NET 내부 ForwardedPortStatus, 업그레이드 시 Review2SshAuthTests 가 확인)</summary>
    internal static readonly System.Reflection.FieldInfo? StatusField =
        typeof(ForwardedPortLocal).GetField("_status", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static object? StatusValue(string name) =>
        StatusField?.FieldType.GetField(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(null);

    private static readonly object? StatusStarted = StatusValue("Started");
    private static readonly object? StatusStopping = StatusValue("Stopping");
    private static readonly object? StatusStopped = StatusValue("Stopped");

    /// <summary>상태 필드를 쓸 수 있다 (SSH.NET 내부가 예상과 같음)</summary>
    internal static bool CanReadStatus => StatusField != null && StatusStarted != null && StatusStopping != null && StatusStopped != null;

    /// <summary>포트가 멈추는 중이거나 멈췄다 (Stopping·Stopped) — 못 읽으면 false</summary>
    internal static bool IsStoppingOrStopped(ForwardedPortLocal forward)
    {
        if (!CanReadStatus) return false;
        var cur = StatusField!.GetValue(forward);
        return ReferenceEquals(cur, StatusStopping) || ReferenceEquals(cur, StatusStopped);
    }

    /// <summary>
    /// 리스너만 닫는다 — 이미 받은 연결(채널)은 그대로 둔다. Stop() 은 열린 채널까지 닫으므로 쓰지 않는다.
    /// 포트 상태가 Started 인 채로 리스너 소켓만 Dispose 하면, 이미 완료돼 큐에 있던 Accept 의 다음 StartAccept 가
    /// ObjectDisposedException 을 (상태가 Started 라 무시되지 않고) 스레드 풀에서 던져 프로세스가 종료될 수 있다 (업스트림 StartAccept).
    /// 그래서 먼저 상태를 Stopping 으로 바꾼다 — StartAccept 는 IsStarted 가 아니면 아무것도 하지 않고, 이미 받은 연결의 ProcessAccept 는
    /// 닫는다. 대기 중인 Accept 는 OperationAborted 로 끝나 조용히 멈춘다. 이 포트의 Stop() 은 더는 하지 않는다(이미 Stopping 이라
    /// 아무 일도 하지 않음) — 터널은 SshClient 를 닫을 때 정리된다. 필드를 못 찾으면 예전처럼 열어 둔다 (크래시 위험을 만들지 않음)
    /// </summary>
    internal static void CloseListener(ForwardedPortLocal forward)
    {
        if (!CanReadStatus || ListenerField == null) return;
        try
        {
            // Started 일 때만 바꾼다 (다른 스레드의 Stop 이 이미 Stopping·Stopped 로 보낸 상태를 되돌리지 않게)
            if (ReferenceEquals(StatusField!.GetValue(forward), StatusStarted)) StatusField.SetValue(forward, StatusStopping);
            if (!IsStoppingOrStopped(forward)) return;
            (ListenerField.GetValue(forward) as System.Net.Sockets.Socket)?.Dispose();
        }
        catch { }
    }

    /// <summary>
    /// 곧 Stop() 이 (다른 스레드에서) 상태를 Stopping 으로 바꿀 포트의 리스너를 Stop 이 끝나기 전에 미리 닫는다 —
    /// 곧바로 같은 로컬 포트를 다시 열어도 겹치지 않게. 상태가 Stopping 이 된 것을 확인한 뒤에만 닫는다(그 전에 닫으면 CloseListener 의 크래시 경합).
    /// Stop 이 아직 시작하지 못했으면 waitMs 까지만 기다리고 포기한다 (Stop 이 리스너를 닫는다)
    /// </summary>
    internal static void CloseListenerAfterStopStarted(ForwardedPortLocal forward, int waitMs = 200) =>
        CloseListenersAfterStopStarted([forward], waitMs);

    /// <summary>
    /// 여러 포트의 리스너를 같은 방식으로 닫는다 — 기다림은 포트마다가 아니라 전체에 하나의 기한(waitMs)만 둔다
    /// (포트가 많을 때 호출 스레드가 포트 수 × 200ms 를 막지 않게). 기한까지 Stop 이 시작하지 못한 포트는 포기한다 (Stop 이 리스너를 닫는다)
    /// </summary>
    internal static void CloseListenersAfterStopStarted(IReadOnlyCollection<ForwardedPortLocal> forwards, int waitMs = 200)
    {
        if (forwards.Count == 0 || !CanReadStatus || ListenerField == null) return;
        try
        {
            var pending = new List<ForwardedPortLocal>(forwards);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var spin = new System.Threading.SpinWait();
            while (true)
            {
                // Stopping 이 된 포트부터 닫는다 (그 전에 닫으면 CloseListener 의 크래시 경합)
                for (var i = pending.Count - 1; i >= 0; i--)
                {
                    if (!IsStoppingOrStopped(pending[i])) continue;
                    try { (ListenerField.GetValue(pending[i]) as System.Net.Sockets.Socket)?.Dispose(); } catch { }
                    pending.RemoveAt(i);
                }
                if (pending.Count == 0 || sw.ElapsedMilliseconds >= waitMs) return;
                if (spin.NextSpinWillYield) System.Threading.Thread.Sleep(1); else spin.SpinOnce();
            }
        }
        catch { }
    }

    /// <summary>터널이 살아 있는가 — 리스너를 닫은 뒤에도(첫 연결을 받은 뒤) 연결이 이어지는 동안은 살아 있다</summary>
    public bool IsAlive => _client.IsConnected;

    public void Dispose()
    {
        try { _forward.Stop(); } catch { }
        try { RaiseClosingMethod?.Invoke(_forward, null); } catch { }
        SshAuth.DisposeClient(_client);
        try { _forward.Dispose(); } catch { }
    }
}

/// <summary>점프 서버 단계의 실패 종류</summary>
public enum JumpFailure
{
    /// <summary>점프 서버에 계정이 없음 등 설정 문제</summary>
    Config,
    /// <summary>점프 서버 호스트키가 저장값과 다르거나 거부됨</summary>
    HostKey,
    /// <summary>점프 서버 인증 실패</summary>
    Auth,
    /// <summary>점프 서버에 연결하지 못함 (네트워크, 인증을 시작하기 전 — 호스트키 확인 창 대기 중 키 교환 시간 초과 포함)</summary>
    Network,
    /// <summary>인증을 시작한 뒤(비밀번호·OTP 답을 보냄) 끊김·시간 초과 — 다시 시도하면 비밀번호·Push 가 또 나가므로 자동으로 다시 시도하지 않는다</summary>
    AuthPhase,
}

/// <summary>
/// 점프 서버 단계에서 실패 — 대상 서버의 인증 실패로 오해하지 않게(대상 계정을 다시 묻지 않게) 따로 구분한다.
/// 기존 호출하는 쪽(InvalidOperationException 을 잡는 SFTP 도구 등)이 그대로 동작하도록 InvalidOperationException 을 상속.
/// </summary>
public sealed class JumpTunnelException(string message, JumpFailure kind, Exception? inner = null) : InvalidOperationException(message, inner)
{
    public JumpFailure Kind { get; } = kind;
    public bool IsAuth => Kind == JumpFailure.Auth;
    /// <summary>
    /// 같은 점프 계정으로 더 보내면 안 되는 실패 — 인증 거부, 또는 인증을 시작한 뒤의 끊김·시간 초과(비밀번호·OTP 답을 이미 보냈을 수 있음).
    /// 일괄 실행에서 같은 점프 서버·계정으로 묶인 나머지 서버를 건너뛰는 근거
    /// </summary>
    public bool RejectsAccount => Kind is JumpFailure.Auth or JumpFailure.AuthPhase;
    /// <summary>다시 시도해도 같은 결과이거나 다시 시도하면 위험한 실패 (자동 재연결하지 않음): 계정 없음·호스트키·인증·인증 단계 끊김</summary>
    public bool IsPermanent => Kind != JumpFailure.Network;
}
