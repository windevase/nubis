using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Nubis;

// Cloud 화면: 클라우드 동기화 (버튼 · 자동 동기화 · 전체 동기화 · 프로필 동기화와 취소)
public partial class MainWindow
{
    private async void OnGroupSync(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is HostGroup { Profile: { } p }) await SyncOrCancelAsync(p);
    }

    private async void OnProfileSync(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CloudProfile p) await SyncOrCancelAsync(p);
    }

    /// <summary>동기화 버튼: 동기화 중이면 취소, 아니면 동기화</summary>
    private async Task SyncOrCancelAsync(CloudProfile p)
    {
        if (p.IsSyncing && _syncCancels.TryGetValue(p, out var cts))
        {
            cts.Cancel();
            return;
        }
        await SyncProfileAsync(p);
    }

    private async void OnSyncAll(object sender, RoutedEventArgs e) => await SyncAllAsync();

    private System.Windows.Threading.DispatcherTimer? _cloudSyncTimer;

    /// <summary>설정의 자동 동기화: 앱 시작 때 한 번 · N분마다 (Settings 에서 바꾸면 다시 부른다)</summary>
    private void StartCloudAutoSync(bool startup = false)
    {
        var s = SettingsStore.Current;
        _cloudSyncTimer?.Stop();
        // hosts.json 을 읽지 못해 빈 목록으로 시작했으면 자동 동기화가 클라우드 호스트만으로 원본을 덮어쓰지 않게 건너뛴다
        // (설정을 켜 둔 사용자가 왜 동기화가 안 되는지 알 수 있게 시작할 때 Cloud 화면에 알린다)
        if (HostStore.LoadFailed)
        {
            if (startup && (s.CloudSyncOnStart || s.CloudSyncIntervalMinutes > 0))
                foreach (var sec in _sections)
                    sec.Message = L.T("hosts.json 을 읽지 못해 이번 실행에서는 자동 동기화를 하지 않습니다. (동기화 버튼으로 직접 동기화할 수 있습니다)");
            return;
        }
        if (s.CloudSyncIntervalMinutes > 0)
        {
            _cloudSyncTimer ??= new System.Windows.Threading.DispatcherTimer();
            _cloudSyncTimer.Interval = TimeSpan.FromMinutes(Math.Max(5, s.CloudSyncIntervalMinutes));
            _cloudSyncTimer.Tick -= OnCloudSyncTick;
            _cloudSyncTimer.Tick += OnCloudSyncTick;
            _cloudSyncTimer.Start();
        }
        if (startup && s.CloudSyncOnStart) _ = SyncAllAsync();
    }

    private async void OnCloudSyncTick(object? sender, EventArgs e) => await SyncAllAsync();

    private bool _syncingAll;

    private async Task SyncAllAsync()
    {
        if (_profiles.Count == 0 || _syncingAll) return;
        _syncingAll = true;
        SyncAllButton.IsEnabled = false;
        SyncAllText.Text = L.T("동기화 중...");
        try
        {
            using var gate = new System.Threading.SemaphoreSlim(4);
            await Task.WhenAll(_profiles.ToList().Select(async p =>
            {
                await gate.WaitAsync();
                try { await SyncProfileAsync(p); } finally { gate.Release(); }
            }));
        }
        finally
        {
            _syncingAll = false;
            SyncAllButton.IsEnabled = true;
            SyncAllText.Text = L.T("전체 동기화");
            // 프로필마다 미뤄 둔 목록 다시 만들기를 끝에서 한 번만 (저장은 디바운스 타이머가 이어서 한 번에 쓴다)
            if (_syncRefreshPending)
            {
                _syncRefreshPending = false;
                RefreshHosts();
            }
        }
    }

    // 전체 동기화 중 프로필이 끝날 때마다 목록을 다시 만들지 않고 끝에서 한 번 만들기 위한 표시 (UI 스레드에서만)
    private bool _syncRefreshPending;

    /// <summary>프로필 하나의 동기화 전체 제한 시간 — SDK 호출 하나가 멈춰도 _syncingAll 이 영영 true 로 남지 않게</summary>
    internal static readonly TimeSpan ProfileSyncTimeout = TimeSpan.FromMinutes(10);

    // 진행 중인 프로필 동기화 (UI 스레드에서만 접근). 이미 동기화 중인 프로필을 다시 부르면 같은 작업을 기다린다
    private readonly Dictionary<CloudProfile, Task> _syncTasks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CloudProfile, System.Threading.CancellationTokenSource> _syncCancels = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// 프로필의 인스턴스를 조회해 호스트 목록에 반영 (조회는 백그라운드, 반영은 UI 스레드).
    /// 이미 동기화 중이면 바로 돌아가지 않고 진행 중인 동기화가 끝날 때까지 기다린다 (MCP cloud_sync 등이 이전 결과를 보고하지 않도록).
    /// cancel 은 이 호출이 새로 시작하는 동기화에만 연결된다 — 다른 쪽이 시작한 진행 중 동기화는 취소하지 않는다
    /// (기다리기만 그만두려면 호출하는 쪽에서 WaitAsync(cancel)).
    /// </summary>
    private Task SyncProfileAsync(CloudProfile p, System.Threading.CancellationToken cancel = default)
    {
        if (_syncTasks.TryGetValue(p, out var running)) return running;
        if (!_profiles.Contains(p)) return Task.CompletedTask;   // 이미 제거된 프로필 (MCP 가 목록을 잡은 뒤 제거 등)
        var task = SyncProfileCoreAsync(p, cancel);
        // 첫 await 전에 끝난 경우(예외 등)는 등록하지 않는다 — 끝난 작업이 남아 다음 동기화를 막지 않도록
        if (!task.IsCompleted) _syncTasks[p] = task;
        return task;
    }

    private async Task SyncProfileCoreAsync(CloudProfile p, System.Threading.CancellationToken cancel)
    {
        // 동기화 버튼(취소) · 프로필 제거 · 이 동기화를 시작한 MCP 요청의 취소 · 전체 제한 시간 중 하나라도 오면 취소.
        // 제한 시간은 따로 둬서(timeout) 사용자 취소와 시간 초과를 메시지로 구분한다 (timeout 이 울렸으면 시간 초과)
        using var timeout = new System.Threading.CancellationTokenSource(ProfileSyncTimeout);
        using var cts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancel, timeout.Token);
        _syncCancels[p] = cts;
        p.IsSyncing = true;
        // 리전·영역을 모두 도는 조회는 수 초~수십 초 걸리므로 진행 중임을 상태 줄(프로필 행 · 그룹 헤더)에 보여 준다
        p.StatusText = L.T("서버 목록을 조회하는 중...");
        // 호스트 목록을 다시 만들어야 하는지 (서버가 바뀌었거나 처음 동기화) — 바뀐 게 없으면 목록 재구성을 건너뛴다
        var needRefresh = false;
        try
        {
            var provider = CloudProviders.Get(p.Provider);
            var fetch = Task.Run(() => provider.FetchAsync(p, cts.Token));
            CloudFetchResult fetched;
            // 취소 토큰을 무시하는 SDK 호출도 있어, 취소하면 결과를 기다리지 않고 바로 끝낸다 (늦게 온 결과는 버림)
            // 조회가 끝나 반영을 기다리는 사이(디스패처 대기열)에 취소가 와도 결과를 버린다 — 취소 후 반영되지 않게.
            // 아래 반영 부분은 await 없이 UI 스레드에서 한 번에 끝나므로 취소로 반쯤 반영되는 일은 없다
            try
            {
                fetched = await fetch.WaitAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                _ = fetch.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                if (_profiles.Contains(p))
                {
                    p.StatusText = timeout.IsCancellationRequested
                        ? L.F("시간 초과 ({0}분) — 동기화를 중단했습니다 (변경 없음)", (int)ProfileSyncTimeout.TotalMinutes)
                        : L.T("동기화를 취소했습니다 (변경 없음)");
                    p.LastResult = "";
                }
                return;
            }
            if (!_profiles.Contains(p)) { needRefresh = true; return; }   // 조회 중 제거됨

            // 반영 전 주소: 주소가 바뀐 서버 수를 알려 주기 위해 (Id 가 겹치는 이상한 데이터에도 예외 없이)
            // 사설 주소만이 아니라 공인 IP 도 비교한다 (공인 IP 로 접속하는 서버를 껐다 켜 공인 IP 만 바뀐 경우)
            var beforeAddress = new Dictionary<Guid, string>();
            foreach (var h in _hosts.Where(h => h.CloudProfileId == p.Id)) beforeAddress.TryAdd(h.Id, CloudSync.AddressKey(h));
            // 주소가 없어 등록하지 못할 새 서버 수 (반영 전에 센다 — 반영 뒤에는 등록 여부로 구별할 수 없다)
            var unaddressed = CloudSync.CountUnaddressedNew(p, fetched.Items, _hosts);
            var firstSync = p.LastSync == null;   // 처음 동기화하면 서버가 없는 프로필 그룹이 사라지므로 목록을 다시 만든다 (RefreshHosts)
            var beforeSnap = CloudSyncChange.Snapshot(_hosts, p.Id);
            var removedHosts = new List<HostEntry>();
            // 실제 조회 실패가 있으면 지우지 않고, 권한 거부 리전만 있으면 그 리전 서버만 남긴다 (CloudSync.ApplyResult)
            var (added, _, removed) = CloudSync.ApplyResult(p, fetched, _hosts, removedHosts);
            var addressChanged = _hosts.Count(h => h.CloudProfileId == p.Id && beforeAddress.TryGetValue(h.Id, out var a) && a != CloudSync.AddressKey(h));
            // 저장·목록 재구성은 실제로 바뀐 게 있을 때만. 프로필(LastSync · 미확인 횟수 · 숨긴 인스턴스)은 매번 바뀌므로
            // 바로 쓰지 않고 디바운스로 묶는다 (전체 동기화면 프로필 수만큼 쓰지 않고 끝난 뒤 한 번에).
            // 저장·갱신 표시는 Apply 직후에 — 아래 문구 만들기에서 예외가 나도 반영된 변경이 저장에서 빠지지 않게
            var hostsChanged = removedHosts.Count > 0 || !CloudSyncChange.Same(beforeSnap, CloudSyncChange.Snapshot(_hosts, p.Id));
            if (hostsChanged) SaveHostsSoon();
            SaveProfilesSoon();
            needRefresh = hostsChanged || firstSync;

            var parts = new List<string>();
            if (added + removed > 0) parts.Add(L.F("추가 {0} · 제거 {1}", added, removed));
            if (addressChanged > 0) parts.Add(L.F("주소 변경 {0}", addressChanged));
            if (fetched.IsPartial) parts.Add(L.T("일부 조회 실패"));
            p.LastResult = parts.Count > 0 ? string.Join(" · ", parts) : L.T("변경 없음");

            var status = new List<string>();
            // 실패한 리전·영역을 모두 보여 준다 (그룹 헤더에서는 잘리므로 툴팁으로 전체 확인)
            var errors = string.Join(" · ", fetched.Errors.Select(e => CloudProviders.FirstLine(e)));
            if (fetched.HasUnexpectedErrors)
                status.Add(L.F("일부 조회 실패 {0}건 — 이번엔 삭제하지 않음: {1}", fetched.Errors.Count, errors));
            else if (fetched.IsPartial)
                status.Add(fetched.DeniedScopes.Count > 0
                    ? L.F("권한이 없어 조회하지 못한 컴파트먼트 {0}개 — 그 컴파트먼트의 서버는 그대로 둠: {1}", fetched.DeniedCompartments.Count, errors)
                    : L.F("권한이 없어 조회하지 못한 리전 {0}개 — 그 리전 서버는 그대로 둠: {1}", fetched.DeniedRegions.Count, errors));
            if (unaddressed > 0)
                status.Add(L.F("주소를 알 수 없어 등록하지 못한 서버 {0}개 — 네트워크(IP) 조회 권한을 확인하세요", unaddressed));
            // 사라진 서버는 두 번 연속 안 보여야 지운다 (CloudSync 유예) — 첫 번째에는 남겨 두고 알린다
            if (p.PendingRemoval > 0)
                status.Add(L.F("클라우드 목록에 없는 서버 {0}개 — 다음 동기화에서도 없으면 제거", p.PendingRemoval));
            if (removedHosts.Count > 0)
            {
                status.Add(L.F("클라우드에서 사라져 제거된 호스트: {0}", NameList(removedHosts.Select(h => h.Label))));
                // 제거된 서버를 점프 호스트로 쓰던 호스트: 같은 인스턴스의 중복 호스트가 지워진 경우면 남은 호스트로 옮기고,
                // 서버 자체가 사라졌으면 점프 지정을 그대로 둔다 — 지우면 다음 접속이 점프 없이 직접 연결을 시도하므로,
                // 접속 때 "삭제된 점프 서버" 오류(AttachJump → JumpTunnel)가 나게 두고 여기서 다시 지정하라고 알린다
                var dangling = CloudJumpFix.Apply(_hosts, removedHosts);
                if (dangling.Count > 0)
                    status.Add(L.F("주의: 제거된 서버를 점프 호스트로 쓰던 호스트 {0}개 — 호스트 편집에서 점프 호스트를 다시 지정하세요: {1}",
                        dangling.Count, NameList(dangling.Select(h => h.DisplayName))));
            }
            // 클러스터도 동기화하는 프로필 (Kubernetes 페이지에서 클러스터를 찾은 프로필) — 실패해도 VM 결과는 그대로
            if (p.SyncClusters)
            {
                // 클러스터 조회는 수 초~수십 초 걸린다 — VM 결과는 먼저 화면에 반영하고 상태 문구도 단계에 맞춘다 (전체 동기화 중이면 끝에서 한 번)
                if (needRefresh)
                {
                    if (_syncingAll) _syncRefreshPending = true; else RefreshHosts();
                    needRefresh = false;
                }
                p.StatusText = L.T("클러스터 목록을 조회하는 중...");
                if (await SyncProfileClustersAsync(p, cts.Token) is { } k8s) status.Add(k8s);
            }
            p.StatusText = string.Join("  ·  ", status);
        }
        catch (Exception ex)
        {
            p.StatusText = L.F("실패: {0}", CloudProviders.FirstLine(ex.Message));
            p.LastResult = "";   // 이전 동기화 결과가 이번 결과처럼 보이지 않도록
        }
        finally
        {
            _syncCancels.Remove(p);
            _syncTasks.Remove(p);
            p.IsSyncing = false;
            // 서버 수·동기화 결과 문구는 싸게(메모리만) 갱신, 비싼 목록 재구성은 바뀐 게 있을 때만 — 전체 동기화 중이면 끝에서 한 번
            UpdateProfileCounts();
            if (needRefresh)
            {
                if (_syncingAll) _syncRefreshPending = true;
                else RefreshHosts();
            }
        }
    }
}

/// <summary>
/// 동기화가 프로필의 호스트를 실제로 바꿨는지 판정 (UI 와 무관, SaveDebounceTests).
/// 바뀐 게 없는 자동 동기화가 hosts.json 전체 저장 · 목록 재구성을 하지 않게 한다.
/// 호스트는 저장되는 형태(JSON) 전체로 비교하므로 CloudSync.Apply 가 새 필드를 갱신해도 따로 맞출 것이 없다.
/// </summary>
internal static class CloudSyncChange
{
    internal readonly struct HostSnap
    {
        public HostSnap(HostEntry host)
        {
            Host = host;
            // 저장되는 모든 필드를 그대로 비교한다 (필드 목록을 손으로 적으면 동기화가 새 필드를 갱신할 때 빠뜨려 저장이 누락된다).
            // 직렬화만이라 DPAPI·디스크 쓰기(저장 비용의 대부분)보다 훨씬 싸다
            Fields = System.Text.Json.JsonSerializer.Serialize(host);
        }

        public HostEntry Host { get; }
        public string Fields { get; }
    }

    /// <summary>프로필의 클라우드 호스트(순서 포함) 상태를 복사해 둔다</summary>
    public static List<HostSnap> Snapshot(IEnumerable<HostEntry> hosts, Guid profileId)
    {
        var list = new List<HostSnap>();
        foreach (var h in hosts)
            if (h.CloudProfileId == profileId) list.Add(new HostSnap(h));
        return list;
    }

    /// <summary>두 스냅샷이 같은지 — 호스트 객체(추가·제거·순서)와 동기화가 갱신하는 필드가 모두 같을 때만 true</summary>
    public static bool Same(IReadOnlyList<HostSnap> a, IReadOnlyList<HostSnap> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i].Host, b[i].Host) || !a[i].Fields.Equals(b[i].Fields)) return false;
        return true;
    }
}

/// <summary>동기화로 지워진 호스트를 점프 호스트로 쓰던 호스트 정리 (UI 와 무관, 테스트 대상)</summary>
internal static class CloudJumpFix
{
    /// <summary>
    /// removed 중 같은 프로필·인스턴스의 호스트가 목록(hosts)에 남아 있으면(중복 정리) 점프 지정을 그 호스트로 옮긴다.
    /// 옮길 곳이 없는(서버가 사라진) 점프 지정은 그대로 두고, 그런 호스트를 돌려준다 (화면에 다시 지정 안내).
    /// </summary>
    public static List<HostEntry> Apply(IReadOnlyList<HostEntry> hosts, IReadOnlyCollection<HostEntry> removed)
    {
        var dangling = new List<HostEntry>();
        if (removed.Count == 0) return dangling;
        var removedById = new Dictionary<Guid, HostEntry>();
        foreach (var r in removed) removedById.TryAdd(r.Id, r);
        foreach (var h in hosts)
        {
            if (h.JumpHostId is not { } j || !removedById.TryGetValue(j, out var gone)) continue;
            var keep = gone.CloudInstanceId == null ? null : hosts.FirstOrDefault(x =>
                x.CloudProfileId == gone.CloudProfileId && x.CloudInstanceId == gone.CloudInstanceId &&
                x.Protocol == Protocol.Ssh && !ReferenceEquals(x, h) && !removedById.ContainsKey(x.Id));
            if (keep != null) h.JumpHostId = keep.Id;
            else dangling.Add(h);
        }
        return dangling;
    }
}
