using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Nubis;

/// <summary>포워딩 하나의 지금 상태</summary>
public enum ForwardState
{
    /// <summary>꺼 둠</summary>
    Off,
    /// <summary>켜져 있지만 SSH 가 연결되지 않음 — 연결되면 연다</summary>
    Waiting,
    /// <summary>127.0.0.1:로컬포트 에서 받는 중</summary>
    Open,
    /// <summary>열지 못함 (로컬 포트 사용 중 등) — Error 에 사유</summary>
    Failed,
}

/// <summary>SSH 탭에 걸린 포워딩 하나 (저장된 규칙 또는 이 탭에서만 임시로 추가한 규칙)</summary>
public sealed class ActiveForward
{
    internal ActiveForward(int id, PortForwardRule rule, bool temporary)
    {
        Id = id;
        Rule = rule;
        Temporary = temporary;
        Enabled = rule.Enabled;
    }

    /// <summary>탭 안에서의 번호 (MCP 가 가리킬 때)</summary>
    public int Id { get; }
    /// <summary>규칙 사본 (저장된 호스트의 값과 따로)</summary>
    public PortForwardRule Rule { get; private set; }
    /// <summary>이 탭에서만 임시로 추가함 (호스트에 저장 안 됨)</summary>
    public bool Temporary { get; }
    /// <summary>이 탭에서 켜 둠 (저장된 규칙의 켜기 값으로 시작, 탭에서 바꾸면 이 탭에만)</summary>
    public bool Enabled { get; internal set; }
    public ForwardState State { get; internal set; }
    /// <summary>열기 실패 사유 또는 마지막 연결(채널) 오류 — 서버가 포워딩을 막았거나 대상에 닿지 못한 경우 등</summary>
    public string? Error { get; internal set; }
    /// <summary>지금까지 받은 연결 수</summary>
    public int Connections { get; internal set; }

    internal ForwardedPortLocal? Port;

    internal void ReplaceRule(PortForwardRule rule) => Rule = rule;

    public string Describe => PortForwards.Describe(Rule);
    public string LocalAddress => PortForwards.LocalAddress(Rule.LocalPort);
}

/// <summary>
/// SSH 탭 하나의 로컬 포트 포워딩 묶음. 탭의 SSH 연결(SshClient)에 ForwardedPortLocal 을 붙인다 — 새로 로그인하지 않는다 (OTP 서버도).
/// 연결되면 켜진 규칙을 열고(Attach), 끊기거나 탭을 닫으면 모두 닫는다(Detach). 다시 연결되면 다시 연다.
/// 로컬 포트가 이미 쓰이면 그 규칙만 Failed 로 두고 나머지는 연다. 바인드는 127.0.0.1 만.
/// 메서드는 어느 스레드에서 불러도 된다 (내부 잠금). 포트 닫기(Stop)는 열린 채널을 기다릴 수 있어 백그라운드에서 한다.
/// </summary>
public sealed class SshPortForwardSet
{
    private readonly object _lock = new();
    private readonly List<ActiveForward> _items = new();
    private SshClient? _client;
    private int _nextId = 1;
    /// <summary>탭이 닫힘 — 더는 포트를 쓰려 하지 않는다 (LocalPortRegistry 희망 목록에서 빠짐)</summary>
    private bool _closed;
    /// <summary>
    /// 백그라운드에서 닫는 중인 포트들. SshClient 의 포워딩 목록(List)은 스레드 안전하지 않아, RemoveForwardedPort 와
    /// Disconnect(목록을 훑으며 Stop)가 겹치면 Disconnect 가 예외로 끝나 세션이 정리되지 않는다 — 연결을 닫는 쪽이 이걸 기다린다
    /// </summary>
    private Task _stopping = Task.CompletedTask;

    /// <summary>목록·상태가 바뀜 (아무 스레드에서나 온다)</summary>
    public event Action? Changed;

    public SshPortForwardSet(IEnumerable<PortForwardRule>? saved = null) => SetSavedRules(saved);

    public IReadOnlyList<ActiveForward> Items { get { lock (_lock) return _items.ToList(); } }
    public int OpenCount { get { lock (_lock) return _items.Count(f => f.State == ForwardState.Open); } }
    public bool IsAttached { get { lock (_lock) return _client != null; } }

    /// <summary>
    /// 저장된 규칙 반영 (탭을 열 때·다시 연결할 때 최신 호스트 값으로). 같은 규칙(로컬 포트·대상)은 이 탭에서 바꾼 켜기 값을 그대로 두고,
    /// 새 규칙은 추가, 사라진 규칙은 닫는다. 임시 규칙은 그대로.
    /// </summary>
    public void SetSavedRules(IEnumerable<PortForwardRule>? saved)
    {
        var stop = new List<ForwardedPortLocal>();
        var client = default(SshClient);
        lock (_lock)
        {
            var want = (saved ?? Enumerable.Empty<PortForwardRule>()).Select(r =>
            {
                var c = r.Clone();
                c.TargetHost = PortForwards.NormalizeHost(c.TargetHost);
                return c;
            }).ToList();
            var keep = new List<ActiveForward>();
            var newlyAdded = new HashSet<ActiveForward>();
            foreach (var r in want)
            {
                if (_items.FirstOrDefault(f => !f.Temporary && f.Rule.Key == r.Key && !keep.Contains(f)) is { } old)
                {
                    var savedEnabledChanged = old.Rule.Enabled != r.Enabled;
                    old.ReplaceRule(r);   // 이름이 바뀌었을 수 있다
                    if (savedEnabledChanged)
                    {
                        old.Enabled = r.Enabled;
                        if (!old.Enabled && old.Port != null) { stop.Add(old.Port); old.Port = null; }
                    }
                    // savedEnabledChanged == false 이면 탭에서 바꾼 켜기 값을 유지
                    keep.Add(old);
                }
                else
                {
                    var added = new ActiveForward(_nextId++, r, temporary: false);
                    newlyAdded.Add(added);
                    keep.Add(added);
                }
            }
            foreach (var gone in _items.Where(f => !f.Temporary && !keep.Contains(f)))
                if (gone.Port != null) { stop.Add(gone.Port); gone.Port = null; }
            var temps = _items.Where(f => f.Temporary).ToList();
            _items.Clear();
            _items.AddRange(keep);
            _items.AddRange(temps);

            // 단일 LocalPort 에 Enabled == true 는 최대 하나만 허용:
            // 임시 규칙 → 기존(유지된) 규칙 → 새로 추가된 규칙 순으로 포트를 선점한다.
            var claimedPorts = new HashSet<int>();
            foreach (var f in temps)
                if (f.Enabled) claimedPorts.Add(f.Rule.LocalPort);
            foreach (var f in keep.Where(f => !newlyAdded.Contains(f)))
                if (f.Enabled && !claimedPorts.Add(f.Rule.LocalPort))
                {
                    f.Enabled = false;
                    if (f.Port != null) { stop.Add(f.Port); f.Port = null; }
                }
            foreach (var f in keep.Where(newlyAdded.Contains))
                if (f.Enabled && !claimedPorts.Add(f.Rule.LocalPort))
                {
                    f.Enabled = false;
                    if (f.Port != null) { stop.Add(f.Port); f.Port = null; }
                }
            client = _client;
            foreach (var f in _items)
            {
                if (!f.Enabled) f.Error = null;
                if (f.Port == null) f.State = !f.Enabled ? ForwardState.Off : (client == null || stop.Count > 0) ? ForwardState.Waiting : f.State;
            }
            if (stop.Count == 0 && client != null)
                foreach (var f in _items.Where(f => f.Enabled && f.Port == null)) OpenLocked(f, client);
            UpdateClaimsLocked();
        }
        if (stop.Count > 0)
        {
            // 같은 LocalPort 를 쓰는 새 규칙을 열기 전에 기존 리스너 소켓을 먼저 닫는다
            StopInBackground(stop, client);
            lock (_lock)
            {
                if (_client != null)
                {
                    foreach (var f in _items.Where(f => f.Enabled && f.Port == null)) OpenLocked(f, _client);
                    UpdateClaimsLocked();
                }
            }
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// SSH 연결이 준비됨 — 켜진 규칙을 모두 연다 (하나가 실패해도 나머지는 연다).
    /// stillValid 는 잠금 안에서 확인한다 — 확인한 뒤 Attach 전에 탭이 닫히거나 끊겨 Detach 가 먼저 지나가면 포트가 열린 채 남으므로
    /// (닫는 쪽은 닫힘 표시를 먼저 하고 Detach 를 부른다). false 면 아무것도 열지 않고 false
    /// </summary>
    public bool Attach(SshClient client, Func<bool>? stillValid = null)
    {
        List<ForwardedPortLocal> stop;
        SshClient? oldClient;
        lock (_lock)
        {
            // 닫힌 탭의 묶음은 다시 열지 않는다 — 열면 LocalPortRegistry 희망 목록에도 없는 포트가 탭 없이 남는다
            if (_closed || stillValid != null && !stillValid()) return false;
            oldClient = _client;
            stop = TakePortsLocked();
            _client = client;
            foreach (var f in _items)
            {
                f.Error = null;
                if (!f.Enabled) f.State = ForwardState.Off;
                else if (stop.Count > 0) f.State = ForwardState.Waiting;
                else OpenLocked(f, client);
            }
            UpdateClaimsLocked();
        }
        if (stop.Count > 0)
        {
            StopInBackground(stop, oldClient);
            lock (_lock)
            {
                if (!_closed && ReferenceEquals(_client, client) && (stillValid?.Invoke() != false))
                {
                    foreach (var f in _items.Where(f => f.Enabled && f.Port == null))
                        OpenLocked(f, client);
                    UpdateClaimsLocked();
                }
            }
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>연결이 끊김·탭 닫힘 — 모두 닫는다. 켜진 규칙은 "연결되면 열림" 으로 남는다</summary>
    public void Detach()
    {
        List<ForwardedPortLocal> stop;
        SshClient? client;
        lock (_lock)
        {
            if (_client == null && _items.All(f => f.Port == null)) return;
            client = _client;
            _client = null;
            stop = TakePortsLocked();
            foreach (var f in _items)
            {
                f.Error = null;   // 끊길 때의 세션 오류도 포트 Exception 으로 온다 — 다시 연결하면 지난 연결의 오류는 의미가 없다
                f.State = f.Enabled ? ForwardState.Waiting : ForwardState.Off;
            }
        }
        StopInBackground(stop, client);
        Changed?.Invoke();
    }

    /// <summary>이 탭에서 켜기/끄기. 켤 때 로컬 포트를 켜 둔 다른 규칙이 있으면 오류 문구</summary>
    public string? SetEnabled(ActiveForward f, bool on)
    {
        ForwardedPortLocal? stop = null;
        SshClient? client;
        lock (_lock)
        {
            if (!_items.Contains(f)) return L.T("이미 목록에서 사라진 포워딩입니다.");
            if (f.Enabled == on) return null;
            if (on && _items.Any(x => x != f && x.Enabled && x.Rule.LocalPort == f.Rule.LocalPort))
                return L.F("로컬 포트 {0} 을(를) 켜 둔 규칙이 둘 이상입니다.", f.Rule.LocalPort);
            f.Enabled = on;
            f.Error = null;
            client = _client;
            if (on)
            {
                if (client != null) OpenLocked(f, client);
                else f.State = ForwardState.Waiting;
            }
            else
            {
                stop = f.Port;
                f.Port = null;
                f.State = ForwardState.Off;
            }
            UpdateClaimsLocked();
        }
        if (stop != null) StopInBackground(new() { stop }, client);
        Changed?.Invoke();
        return null;
    }

    /// <summary>이 탭에서만 임시 추가 (호스트에 저장하지 않음). 연결돼 있으면 바로 연다. 규칙이 잘못됐거나 로컬 포트가 겹치면 (null, 오류)</summary>
    public (ActiveForward? Forward, string? Error) AddTemporary(PortForwardRule rule)
    {
        if (PortForwards.Check(rule) is { } err) return (null, err);
        ActiveForward f;
        lock (_lock)
        {
            if (_items.Count >= PortForwards.MaxRules) return (null, L.F("포트 포워딩은 호스트마다 {0}개까지입니다.", PortForwards.MaxRules));
            if (_items.Any(x => x.Enabled && x.Rule.LocalPort == rule.LocalPort))
                return (null, L.F("로컬 포트 {0} 은(는) 이 탭의 다른 포워딩이 이미 씁니다.", rule.LocalPort));
            // 쿠버네티스 포워딩이 잡은 포트 (kubectl 이 아직 포트를 열기 전이라 소켓 검사로 보이지 않을 수 있다)
            if (LocalPortRegistry.IsReserved(rule.LocalPort)) return (null, ReservedError(rule.LocalPort));
            var r = rule.Clone();
            r.Enabled = true;
            r.TargetHost = PortForwards.NormalizeHost(r.TargetHost);
            f = new ActiveForward(_nextId++, r, temporary: true);
            _items.Add(f);
            if (_client != null) OpenLocked(f, _client);
            else f.State = ForwardState.Waiting;
            UpdateClaimsLocked();
        }
        Changed?.Invoke();
        return (f, null);
    }

    /// <summary>임시 규칙 지우기 (저장된 규칙은 끄기만 — 지우려면 호스트 편집)</summary>
    public bool Remove(ActiveForward f)
    {
        ForwardedPortLocal? stop;
        SshClient? client;
        lock (_lock)
        {
            if (!f.Temporary || !_items.Remove(f)) return false;
            stop = f.Port;
            f.Port = null;
            f.State = ForwardState.Off;
            client = _client;
            UpdateClaimsLocked();
        }
        if (stop != null) StopInBackground(new() { stop }, client);
        Changed?.Invoke();
        return true;
    }

    /// <summary>탭을 닫음 — 모두 닫고 이 탭이 쓰려던 포트를 LocalPortRegistry 에서 뺀다 (쿠버네티스 빈 포트 제안이 다시 고를 수 있게)</summary>
    public void Close()
    {
        lock (_lock) _closed = true;
        Detach();
        LocalPortRegistry.ClearClaims(this);
    }

    public ActiveForward? Find(int id) { lock (_lock) return _items.FirstOrDefault(f => f.Id == id); }

    // ---------- 내부 ----------

    private void OpenLocked(ActiveForward f, SshClient client)
    {
        if (f.Port != null) return;
        var r = f.Rule;
        // 저장된 규칙도 다시 검사 (hosts.json 을 손으로 고친 값 등) — 잘못된 대상·포트로는 열지 않는다
        if (PortForwards.Check(r) is { } bad)
        {
            f.State = ForwardState.Failed;
            f.Error = bad;
            return;
        }
        // 쿠버네티스 포워딩이 잡은 포트는 열지 않는다 — kubectl 이 인증을 마치고 포트를 열기 전이면 여기서 먼저 열어 그쪽이 실패한다
        if (LocalPortRegistry.IsReserved(r.LocalPort))
        {
            f.State = ForwardState.Failed;
            f.Error = ReservedError(r.LocalPort);
            return;
        }
        ForwardedPortLocal? port = null;
        try
        {
            // 127.0.0.1 에만 — 다른 PC 가 이 터널로 서버 뒤에 들어오지 못하게
            port = new ForwardedPortLocal(PortForwards.BindAddress, (uint)r.LocalPort, PortForwards.NormalizeHost(r.TargetHost), (uint)r.TargetPort);
            port.RequestReceived += (_, _) => { lock (_lock) f.Connections++; Changed?.Invoke(); };
            // 연결(채널)마다의 오류 — 서버가 포워딩을 막음(AllowTcpForwarding no), 대상에 닿지 못함 등. 리스너는 계속 받는다.
            // 탭의 SSH 연결 오류(ErrorOccurred)로 번지지 않는다 (ForwardedPort 자체 이벤트)
            port.Exception += (_, e) =>
            {
                lock (_lock) { if (f.Port == port) f.Error = e.Exception.Message; }
                Changed?.Invoke();
            };
            client.AddForwardedPort(port);
            port.Start();
            f.Port = port;
            f.State = ForwardState.Open;
            f.Error = null;
        }
        catch (Exception ex)
        {
            if (port != null)
            {
                try { client.RemoveForwardedPort(port); } catch { }
                try { port.Dispose(); } catch { }
            }
            f.Port = null;
            f.State = ForwardState.Failed;
            f.Error = OpenError(ex, r.LocalPort);
        }
    }

    /// <summary>열기 실패 사유 (로컬 포트 사용 중·권한 없음은 알아보기 쉽게)</summary>
    internal static string OpenError(Exception ex, int localPort)
    {
        var sock = ex as SocketException ?? ex.InnerException as SocketException;
        return sock?.SocketErrorCode switch
        {
            SocketError.AddressAlreadyInUse => L.F("로컬 포트 {0} 이(가) 이미 사용 중입니다.", localPort),
            // Windows 가 예약한 포트 범위(Hyper-V·WSL 등)는 WSAEACCES 로 거부된다
            SocketError.AccessDenied => L.F("로컬 포트 {0} 을(를) 열 권한이 없습니다 (Windows 가 예약한 포트일 수 있음).", localPort),
            _ => ex.Message,
        };
    }

    internal static string ReservedError(int localPort) => L.F("로컬 포트 {0} 은(는) 쿠버네티스 포트 포워딩이 쓰고 있습니다.", localPort);

    /// <summary>켜진 포워딩의 포트를 LocalPortRegistry 에 알린다 (연결 대기 중 포함 — 쿠버네티스 빈 포트 제안이 피하게)</summary>
    private void UpdateClaimsLocked()
    {
        if (_closed) return;
        LocalPortRegistry.SetClaims(this, _items.Where(f => f.Enabled).Select(f => f.Rule.LocalPort));
    }

    private List<ForwardedPortLocal> TakePortsLocked()
    {
        var list = new List<ForwardedPortLocal>();
        foreach (var f in _items)
            if (f.Port != null) { list.Add(f.Port); f.Port = null; }
        return list;
    }

    /// <summary>
    /// Stop 은 열린 채널을 기다릴 수 있어 포트마다 바로 병렬로 백그라운드에서 시작하고, 리스너 소켓은 Stop 이 포트 상태를
    /// Stopping 으로 바꾼 것을 확인하는 즉시 닫는다 (곧바로 다시 연결해 같은 포트를 열어도 겹치지 않게, 새 연결도 받지 않게).
    /// 상태가 Started 인 채로 리스너만 먼저 Dispose 하면 진행 중이던 Accept 완료가 ObjectDisposedException 을 던져 프로세스가 종료될 수 있다.
    /// </summary>
    private void StopInBackground(List<ForwardedPortLocal> ports, SshClient? client)
    {
        if (ports.Count == 0) return;
        var tasks = ports.Select(p => Task.Run(() =>
        {
            // Stop 은 열린 채널을 기다릴 수 있어 잠금 밖에서. 목록에서 빼는 것(이미 멈춰 바로 끝남)은 잠금 안에서 —
            // OpenLocked 의 AddForwardedPort 와 같은 List 를 동시에 고치지 않게
            try { p.Stop(); } catch { }
            if (client != null)
                lock (_lock) { try { client.RemoveForwardedPort(p); } catch { } }
            try { p.Dispose(); } catch { }
        })).ToArray();
        // 포트마다 기다리면 호출 스레드가 최대 포트 수 × 200ms 막힌다 — 전체에 하나의 기한으로
        JumpTunnel.CloseListenersAfterStopStarted(ports);
        var task = Task.WhenAll(tasks);
        lock (_lock) _stopping = _stopping.IsCompleted ? task : Task.WhenAll(_stopping, task);
    }

    /// <summary>닫는 중인 포트 정리가 끝나는 작업 — SshClient 를 Disconnect/Dispose 하기 전에 기다린다</summary>
    public Task Stopping { get { lock (_lock) return _stopping; } }
}
