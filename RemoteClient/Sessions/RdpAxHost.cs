using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Nubis;

/// <summary>
/// mstsc.exe 와 같은 엔진인 Windows 내장 RDP ActiveX(mstscax.dll)를 WinForms 컨트롤로 감싼다.
/// interop 어셈블리(aximp) 없이 CLSID 로 직접 생성하고, 속성은 IDispatch(dynamic)로 다룬다.
/// </summary>
public sealed class RdpAxHost : AxHost
{
    // MsRdpClient10NotSafeForScripting (Windows 10 이상 기본 포함)
    private const string Clsid = "a0c63c30-f08d-4ab4-907c-34905d770c7d";

    private readonly EventSink _sink;
    private ConnectionPointCookie? _cookie;

    public event Action? Connecting;
    public event Action? Connected;
    public event Action? LoginComplete;
    public event Action<int>? Disconnected;
    public event Action<int>? FatalError;
    public event Action? LeftFullScreen;
    /// <summary>네트워크가 끊겨 컨트롤이 스스로 다시 연결하는 중 (사유 코드, 시도 횟수)</summary>
    public event Action<int, int>? AutoReconnecting;
    /// <summary>자동 재연결 성공</summary>
    public event Action? AutoReconnected;

    // 지금 탭이 연결을 시작한 세션인가. 풀에서 재사용한 컨트롤에 이전 세션의 늦은 OnDisconnected 가 도착해도
    // 새 탭이 "연결 종료" 로 바뀌지 않게, 연결을 시작한 뒤의 첫 OnDisconnected 만 전달한다.
    private bool _sessionActive;

    // 반납할 때 연결을 끊었고 그 OnDisconnected 가 아직 오지 않았다. Connected 속성이 먼저 0 이 되고 이벤트가 뒤에 올 수 있어,
    // 이 사이에 다른 탭이 컨트롤을 가져가 BeginSession 하면 이전 세션의 이벤트가 새 세션의 끊김으로 처리되고
    // 새 세션의 진짜 끊김은 버려진다 → 이벤트가 올 때까지(최대 StaleWait) 풀에서 내주지 않는다.
    private bool _staleDisconnectPending;
    private DateTime _releasedAt;
    private static readonly TimeSpan StaleWait = TimeSpan.FromSeconds(10);

    /// <summary>OnFatalError 를 받은 컨트롤 — 내부 상태를 믿을 수 없으므로 다시 쓰지 않고 풀에도 넣지 않는다</summary>
    public bool Faulted { get; private set; }

    /// <summary>Connect() 직전에 부른다 (이 뒤의 OnDisconnected 만 탭에 전달)</summary>
    public void BeginSession() => _sessionActive = true;

    /// <summary>Connect() 가 동기 예외로 실패했을 때 세션 활성 플래그를 내린다 (반납 시 늦은 끊김 대기에 걸리지 않게)</summary>
    public void CancelSession() => _sessionActive = false;

    internal bool SessionActive => _sessionActive;
    internal bool StaleDisconnectPending => _staleDisconnectPending;

    /// <summary>반납 시 세션 활성 상태를 끄고, 활성 세션이었으면 Connected 값과 무관하게 늦은 OnDisconnected 대기 플래그를 세운다</summary>
    internal void MarkReleased()
    {
        var wasActive = _sessionActive;
        _sessionActive = false;   // 이제부터 오는 OnDisconnected 는 이전 세션 것 — 다음 탭에 전달하지 않는다
        if (wasActive) _staleDisconnectPending = true;   // Connected 가 먼저 0 이 된 경우에도 이벤트가 올 때까지 다른 탭에 내주지 않는다
    }

    public RdpAxHost() : base(Clsid)
    {
        _sink = new EventSink(this);
    }

    /// <summary>IMsRdpClient (IDispatch) — Server, AdvancedSettings9, Connect() 등</summary>
    public dynamic Ocx => GetOcx() ?? throw new InvalidOperationException(L.T("RDP 컨트롤이 아직 생성되지 않았습니다."));

    /// <summary>
    /// IMsRdpExtendedSettings.Property 설정 (DesktopScaleFactor 등). 이 인터페이스는 IDispatch 로 노출되지 않아
    /// dynamic 으로는 부를 수 없으므로 QueryInterface 로 얻는다. 지원하지 않거나 값이 거부되면 false.
    /// </summary>
    public bool TrySetExtendedProperty(string name, object value)
    {
        try
        {
            if (GetOcx() is not IMsRdpExtendedSettings ext) return false;
            ext.set_Property(name, ref value);
            return true;
        }
        catch { return false; }
    }

    [ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMsRdpExtendedSettings
    {
        // vtable 순서: propput Property → propget Property (mstsax.idl)
        void set_Property([MarshalAs(UnmanagedType.BStr)] string bstrPropertyName, [In] ref object pValue);
        object get_Property([MarshalAs(UnmanagedType.BStr)] string bstrPropertyName);
    }

    /// <summary>
    /// IMsRdpClientNonScriptable — 원격 세션에 키(스캔코드)를 보내는 공식 SendKeys 가 여기에 있다 (IDispatch 로는 노출되지 않음).
    /// vtable 순서는 mstsax.idl: IMsTscNonScriptable 의 10개 → NotifyRedirectDeviceChange → SendKeys
    /// </summary>
    [ComImport, Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMsRdpClientNonScriptable
    {
        void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string v);
        void put_PortablePassword([MarshalAs(UnmanagedType.BStr)] string v);
        [return: MarshalAs(UnmanagedType.BStr)] string get_PortablePassword();
        void put_PortableSalt([MarshalAs(UnmanagedType.BStr)] string v);
        [return: MarshalAs(UnmanagedType.BStr)] string get_PortableSalt();
        void put_BinaryPassword([MarshalAs(UnmanagedType.BStr)] string v);
        [return: MarshalAs(UnmanagedType.BStr)] string get_BinaryPassword();
        void put_BinarySalt([MarshalAs(UnmanagedType.BStr)] string v);
        [return: MarshalAs(UnmanagedType.BStr)] string get_BinarySalt();
        void ResetPassword();
        void NotifyRedirectDeviceChange(IntPtr wParam, IntPtr lParam);
        void SendKeys(int numKeys, [MarshalAs(UnmanagedType.LPArray)] short[] pbArrayKeyUp, [MarshalAs(UnmanagedType.LPArray)] int[] plKeyData);
    }

    /// <summary>공식 키 전송 인터페이스 (없으면 null)</summary>
    public IMsRdpClientNonScriptable? NonScriptable
    {
        get { try { return GetOcx() as IMsRdpClientNonScriptable; } catch { return null; } }
    }

    protected override void CreateSink()
    {
        try { _cookie = new ConnectionPointCookie(GetOcx()!, _sink, typeof(IMsTscAxEvents)); }
        catch { _cookie = null; }
    }

    protected override void DetachSink()
    {
        try { _cookie?.Disconnect(); } catch { }
        _cookie = null;
    }

    /// <summary>IMsRdpClientTransportSettings2 의 게이트웨이 자격·쿠키·사전인증 필드를 지운다 (속성 미지원 구형 OS 대비 개별 가드)</summary>
    internal static void ClearGatewayCredentials(dynamic ts)
    {
        try { ts.GatewayPassword = ""; } catch { }
        try { ts.GatewayUsername = ""; } catch { }
        try { ts.GatewayDomain = ""; } catch { }
        try { ts.GatewayEncryptedOtpCookie = ""; } catch { }
        try { ts.GatewayEncryptedOtpCookieSize = 0u; } catch { }
        try { ts.GatewayEncryptedAuthCookie = ""; } catch { }
        try { ts.GatewayEncryptedAuthCookieSize = 0u; } catch { }
        try { ts.GatewayPreAuthRequirement = 0u; } catch { }
        try { ts.GatewayPreAuthServerAddr = ""; } catch { }
        try { ts.GatewayAuthCookieServerAddr = ""; } catch { }
        try { ts.GatewayAuthLoginPage = ""; } catch { }
    }

    /// <summary>풀에 보관할 컨트롤의 RD 게이트웨이 자격·설정·대상 호스트·비밀번호를 초기화한다</summary>
    internal void ScrubPooledState()
    {
        Exception? first = null;
        var ocx = Ocx;
        dynamic? ts = null;
        try { ts = ocx.TransportSettings2; ClearGatewayCredentials(ts); } catch (Exception ex) { first ??= ex; }
        if (ts != null)
        {
            try { ts.GatewayUsageMethod = 0u; } catch (Exception ex) { first ??= ex; }
            try { ts.GatewayProfileUsageMethod = 1u; } catch (Exception ex) { first ??= ex; }
            try { ts.GatewayHostname = ""; } catch (Exception ex) { first ??= ex; }
        }
        try { ocx.Server = ""; } catch (Exception ex) { first ??= ex; }
        try { ocx.UserName = ""; } catch (Exception ex) { first ??= ex; }
        try { ocx.Domain = ""; } catch (Exception ex) { first ??= ex; }
        try { ocx.AdvancedSettings9.ClearTextPassword = ""; } catch (Exception ex) { first ??= ex; }
        try { ocx.AdvancedSettings9.RedirectClipboard = false; } catch (Exception ex) { first ??= ex; }
        try { ocx.AdvancedSettings9.EnableAutoReconnect = false; } catch (Exception ex) { first ??= ex; }
        try { NonScriptable?.ResetPassword(); } catch (Exception ex) { first ??= ex; }
        if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    /// <summary>이벤트 구독 해제 (풀에 반납할 때 이전 탭과의 연결을 끊는다)</summary>
    public void ClearHandlers()
    {
        Connecting = null; Connected = null; LoginComplete = null; Disconnected = null; FatalError = null; LeftFullScreen = null;
        AutoReconnecting = null; AutoReconnected = null;
    }

    /// <summary>
    /// 탭을 닫을 때 정리. 이벤트 연결(COM → 관리 객체 → COM 순환 참조)을 먼저 끊고, 컨트롤을 해제한 뒤
    /// 남은 COM 참조를 모두 놓아 RDP 엔진의 스레드·핸들이 정리되게 한다.
    /// </summary>
    public void Shutdown()
    {
        object? ocx = null;
        try { ocx = GetOcx(); } catch { }
        DetachSink();
        ClearHandlers();
        _sessionActive = false;
        try { Dispose(); } catch { }
        try { if (ocx != null && Marshal.IsComObject(ocx)) Marshal.FinalReleaseComObject(ocx); } catch { }
    }

    [ComImport, Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IMsTscAxEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(3)] void OnLoginComplete();
        [DispId(4)] void OnDisconnected(int discReason);
        [DispId(6)] void OnLeaveFullScreenMode();
        [DispId(10)] void OnFatalError(int errorCode);
        // mstsax.idl: OnAutoReconnecting(long disconnectReason, long attemptCount, [out] AutoReconnectContinueState*) — 0 = 자동으로 계속
        [DispId(17)] void OnAutoReconnecting(int disconnectReason, int attemptCount, out int pArcContinueStatus);
        [DispId(33)] void OnAutoReconnected();
    }

    // ---------------------------------------------------------------
    // 컨트롤 풀: 연결해 본 mstscax 인스턴스를 해제할 때마다 핸들 약 60개·스레드 2~3개가 남는다
    // (Windows RDP 컨트롤 동작, Nubis 없이도 재현). 같은 인스턴스로 재연결하면 늘지 않으므로
    // 닫은 탭의 컨트롤은 연결만 끊어 보관했다가 다음 RDP 탭에서 다시 쓴다.
    // ---------------------------------------------------------------
    private const int MaxPooled = 3;
    private static readonly Stack<RdpAxHost> Pool = new();

    public static RdpAxHost Acquire()
    {
        var skipped = new List<RdpAxHost>();
        RdpAxHost? found = null;
        while (Pool.Count > 0)
        {
            var ax = Pool.Pop();
            // 끊기가 끝내 끝나지 않는 컨트롤은 풀 자리를 영원히 막아, 그 뒤 반납되는 컨트롤이 모두 해제(핸들·스레드 누수)된다 → 버린다
            if (ax.IsDeadInPool(out var state)) { ax.Shutdown(); continue; }
            if (state == 0 && !ax._staleDisconnectPending)
            {
                ax._staleDisconnectPending = false;
                found = ax;
                break;
            }
            skipped.Add(ax);   // 아직 연결을 끊는 중 — 다음에 쓴다
        }
        foreach (var s in skipped) Pool.Push(s);
        return found ?? new RdpAxHost();
    }

    public static void Release(RdpAxHost ax)
    {
        // 같은 컨트롤을 두 번 반납하면 풀에 두 번 들어가 두 탭이 한 컨트롤을 나눠 갖는다 — 이미 풀에 있으면 무시
        if (Pool.Contains(ax)) return;
        ax.ClearHandlers();
        ax.MarkReleased();
        try { if ((bool)ax.Ocx.FullScreen) ax.Ocx.FullScreen = false; } catch { }
        ax._releasedAt = DateTime.UtcNow;
        var ocxFailed = false;   // Ocx 접근 예외 — 상태를 알 수 없는 컨트롤은 풀에 넣지 않고 해제한다
        var connected = 0;
        try
        {
            connected = (int)ax.Ocx.Connected;
            if (connected != 0)
            {
                ax.Ocx.Disconnect();
            }
        }
        catch { ocxFailed = true; }
        // 풀에 보관하는 동안 이전 탭의 비밀번호·RD 게이트웨이 자격·쿠키·대상 정보가 컨트롤에 남지 않게 지운다
        // (연결이 막 끊기는 중이면 일부 설정이 거부될 수 있어 best-effort 로 시도하고, 끊김 완료(OnDisconnected)에서 다시 지운다)
        if (!ocxFailed && connected == 0)
        {
            try { ax.ScrubPooledState(); } catch { ocxFailed = true; }
        }
        else
        {
            try { ax.ScrubPooledState(); } catch { }
        }
        if (ocxFailed || ax.IsDisposed || ax.Faulted) { ax.Shutdown(); return; }
        // 상한 검사 전에 풀의 죽은 항목을 먼저 비운다 — 안 그러면 죽은 항목이 자리를 막아 정상 컨트롤이 해제(핸들·스레드 누수)된다
        PruneDeadPooled();
        if (Pool.Count >= MaxPooled) { ax.Shutdown(); return; }
        Pool.Push(ax);   // 부모에서 떼어도 WinForms 주차 창이 핸들을 유지한다
    }

    /// <summary>풀에 있는 컨트롤이 더 쓸 수 없는가 (해제됨·오류·Ocx 접근 불가·끊기가 끝내 안 끝남). state 는 읽은 연결 상태</summary>
    private bool IsDeadInPool(out int state)
    {
        state = 0;
        if (IsDisposed || Faulted) return true;
        if (_staleDisconnectPending && DateTime.UtcNow - _releasedAt >= StaleWait) return true;
        try { state = (int)Ocx.Connected; } catch { return true; }
        return IsStuck(state, DateTime.UtcNow - _releasedAt);
    }

    /// <summary>풀에서 죽은 항목을 해제하고 나머지는 원래 순서대로 남긴다</summary>
    private static void PruneDeadPooled()
    {
        if (Pool.Count == 0) return;
        var alive = new List<RdpAxHost>(Pool.Count);   // 스택 꼭대기부터
        foreach (var p in Pool.ToArray())
        {
            if (p.IsDeadInPool(out _)) { try { p.Shutdown(); } catch { } }
            else alive.Add(p);
        }
        Pool.Clear();
        for (var i = alive.Count - 1; i >= 0; i--) Pool.Push(alive[i]);
    }

    /// <summary>
    /// 연결이 끊긴(Connected = 0) 풀의 컨트롤을 다시 내줘도 되는가. 반납 때 끊은 연결의 OnDisconnected 를 아직 못 받았으면
    /// 기다린다 — 단 이벤트가 끝내 오지 않는 경우 풀 자리를 계속 차지하지 않게 StaleWait 가 지나면 내준다.
    /// </summary>
    internal static bool IsReusable(bool staleDisconnectPending, TimeSpan sinceRelease) =>
        !staleDisconnectPending || sinceRelease >= StaleWait;

    private static readonly TimeSpan StuckWait = TimeSpan.FromSeconds(60);

    /// <summary>반납한 지 StuckWait 가 지나도 아직 연결 상태(Connected ≠ 0)인 컨트롤 — 풀에서 빼고 해제한다</summary>
    internal static bool IsStuck(int connectedState, TimeSpan sinceRelease) =>
        connectedState != 0 && sinceRelease >= StuckWait;

    [ClassInterface(ClassInterfaceType.None)]
    public sealed class EventSink : IMsTscAxEvents
    {
        private readonly RdpAxHost _owner;
        public EventSink(RdpAxHost owner) => _owner = owner;
        public void OnConnecting() { if (_owner._sessionActive) _owner.Connecting?.Invoke(); }
        public void OnConnected()
        {
            if (!_owner._sessionActive)
            {
                try
                {
                    if (_owner.GetOcx() is { } ocx && (int)((dynamic)ocx).Connected != 0)
                    {
                        _owner._staleDisconnectPending = true;
                        _owner._releasedAt = DateTime.UtcNow;
                        ((dynamic)ocx).Disconnect();
                    }
                }
                catch { _owner.Faulted = true; }
                return;
            }
            _owner.Connected?.Invoke();
        }
        public void OnLoginComplete()
        {
            if (!_owner._sessionActive)
            {
                try
                {
                    if (_owner.GetOcx() is { } ocx && (int)((dynamic)ocx).Connected != 0)
                    {
                        _owner._staleDisconnectPending = true;
                        _owner._releasedAt = DateTime.UtcNow;
                        ((dynamic)ocx).Disconnect();
                    }
                }
                catch { _owner.Faulted = true; }
                return;
            }
            _owner.LoginComplete?.Invoke();
        }
        public void OnDisconnected(int discReason)
        {
            if (!_owner._sessionActive)
            {
                _owner._staleDisconnectPending = false;   // 반납 때 끊은 이전 세션의 이벤트 — 이제 다시 내줘도 된다
                try { _owner.ScrubPooledState(); }
                catch { _owner.Faulted = true; }
                return;
            }
            _owner._sessionActive = false;
            _owner.Disconnected?.Invoke(discReason);
        }
        public void OnAutoReconnecting(int disconnectReason, int attemptCount, out int pArcContinueStatus)
        {
            if (!_owner._sessionActive)
            {
                pArcContinueStatus = 1;   // autoReconnectContinueStop — 반납된 컨트롤은 자동 재연결하지 않는다
                return;
            }
            pArcContinueStatus = 0;   // autoReconnectContinueAutomatic — 컨트롤이 알아서 계속 시도 (기존 동작 그대로)
            _owner.AutoReconnecting?.Invoke(disconnectReason, attemptCount);
        }
        public void OnAutoReconnected()
        {
            if (!_owner._sessionActive)
            {
                try
                {
                    if (_owner.GetOcx() is { } ocx && (int)((dynamic)ocx).Connected != 0)
                    {
                        _owner._staleDisconnectPending = true;
                        _owner._releasedAt = DateTime.UtcNow;
                        ((dynamic)ocx).Disconnect();
                    }
                }
                catch { _owner.Faulted = true; }
                return;
            }
            _owner.AutoReconnected?.Invoke();
        }
        public void OnFatalError(int errorCode)
        {
            _owner.Faulted = true;
            _owner._sessionActive = false;
            _owner.FatalError?.Invoke(errorCode);
        }
        public void OnLeaveFullScreenMode() => _owner.LeftFullScreen?.Invoke();
    }
}
