using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Nubis;

/// <summary>
/// SSH 서버 배너(ServerVersion, 예: "SSH-2.0-OpenSSH_for_Windows_9.5")로 서버 OS 를 판별해 호스트에 기억한다.
/// 직접 추가한 호스트는 클라우드 동기화 Os 가 없어 셸 종류(sh / Windows cmd·PowerShell)를 모르므로 읽기 전용 자동 승인을 하지 않는데,
/// 한 번 접속해 배너를 보면 그다음부터는 sh 서버로 확인되어 자동 승인할 수 있다.
/// 터미널 탭 접속 때는 Linux 배포판(/etc/os-release)도 읽어 OS 로고(<see cref="ServerOsKind"/>)에 쓴다.
/// </summary>
public static class SshServerOs
{
    public const string Windows = "windows";
    /// <summary>
    /// 배너로 sh 서버(OpenSSH · Dropbear)임을 확인했다는 표시. 값을 예전 "unix" 에서 바꿨다 — 예전 버전은 Bitvise 등 비 OpenSSH 배너까지
    /// 넓게 "unix" 로 저장했으므로, 새 토큰만 sh 로 인정하면(McpHelpers.ShellNotKnownSh) 옛 "unix" 는 다음 접속에서 다시 판정될 때까지
    /// 읽기 전용 자동 승인에 쓰이지 않는다 (별도 마이그레이션 없이)
    /// </summary>
    public const string Unix = "unix-sh";

    /// <summary>예전 버전이 저장한 넓은 판정값 — 자동 승인에는 쓰지 않는다. 로고(ServerOsKind)에서는 <see cref="Unix"/> 와 같게 본다</summary>
    public const string LegacyUnix = "unix";

    /// <summary>배너 판별값이 "Unix 계열" 표시인가 (새 토큰 · 옛 "unix" 둘 다) — 로고처럼 sh 확인이 필요 없는 곳에서</summary>
    public static bool IsUnixToken(string? bannerOs) => bannerOs is Unix or LegacyUnix;

    /// <summary>
    /// 배너 → "windows" / "unix-sh" / null(모름). Unix 는 OpenSSH · Dropbear 처럼 sh 서버로 확인된 배너만 —
    /// Bitvise · freeSSHd · Cisco · MikroTik 등 그 밖의 배너는 Windows 서드파티 SSH 서버일 수 있어 모름(null)으로 두고(항상 승인),
    /// "OpenSSH_for_Windows" · "windows" · WinSSHD · FlowSsh(Bitvise) 는 Windows
    /// </summary>
    public static string? Classify(string? serverVersion)
    {
        if (string.IsNullOrWhiteSpace(serverVersion)) return null;
        if (serverVersion.Contains("windows", StringComparison.OrdinalIgnoreCase) ||
            serverVersion.Contains("WinSSHD", StringComparison.OrdinalIgnoreCase) ||
            serverVersion.Contains("FlowSsh", StringComparison.OrdinalIgnoreCase)) return Windows;
        if (serverVersion.Contains("OpenSSH", StringComparison.OrdinalIgnoreCase) ||
            serverVersion.Contains("dropbear", StringComparison.OrdinalIgnoreCase)) return Unix;
        return null;
    }

    /// <summary>
    /// 판별 결과 알림 (호스트 Id, "windows"/"unix-sh" 또는 알 수 없는 배너면 null, 접속 주소, 포트, 점프 호스트 Id, 판별을 시작할 때의 <see cref="ProbeGeneration"/>) — MainWindow 가 받아 저장된 호스트에 반영한다.
    /// null 도 알린다: 예전 판정이 넓게 "unix" 로 저장한 값을 다음 접속 때 지우거나(알 수 없는 배너) 새 토큰으로 바꿔(OpenSSH · Dropbear) 다시 승인을 받게. 아무 스레드에서나 올 수 있다
    /// </summary>
    public static event Action<Guid, string?, string, int, Guid?, int>? Detected;

    /// <summary>
    /// 배포판 판별 알림 (호스트 Id, 접속한 주소, 포트, 점프 호스트 Id, 배포판 낱말, os-release 에서 읽었는가, 접속을 시작할 때의 <see cref="ProbeGeneration"/>).
    /// 배너 짐작(false)은 저장된 값이 없거나 Linux 가 아니라고 할 때만 쓴다. 받는 쪽은 <see cref="ShouldApplyDistro"/> 로 저장할지 정한다. 아무 스레드에서나 올 수 있다
    /// </summary>
    public static event Action<Guid, string, int, Guid?, string, bool, int>? DistroDetected;

    // 호스트별 무효화 세대 — ForgetProbes(저장된 배포판을 지움: OS 재설치 · 주소·포트 변경)마다 올린다.
    // 그 전에 시작한 판별(옛 OS 의 os-release)이 뒤늦게 끝나도 새로 지운 값을 덮어쓰지 않게
    private static readonly ConcurrentDictionary<Guid, int> Generations = new();

    /// <summary>이 호스트의 지금 무효화 세대 (판별을 시작할 때 기록해 두고 결과를 저장할 때 비교)</summary>
    public static int ProbeGeneration(Guid hostId) => Generations.TryGetValue(hostId, out var g) ? g : 0;

    /// <summary>
    /// 판별 결과를 저장된 호스트에 쓸 것인가 — 판별을 시작한 뒤 무효화되지 않았고(<paramref name="generation"/>),
    /// 저장 규칙(<see cref="ServerOsKind.ShouldStore"/>)에 맞고, 그사이 주소·포트·점프 서버가 바뀌지 않았을 때만(<see cref="SameEndpoint"/>)
    /// </summary>
    public static bool ShouldApplyDistro(HostEntry? h, string address, int port, Guid? jumpHostId, string distro, bool fromOsRelease, int generation) =>
        h != null && ProbeGeneration(h.Id) == generation &&
        ServerOsKind.ShouldStore(h.OsDistro, distro, fromOsRelease) && SameEndpoint(h, address, port, jumpHostId);

    /// <summary>판별한 연결(주소 · 포트 · 점프 서버)이 지금 호스트 설정의 서버인가 — 읽는 사이에 바꿨으면 그 결과는 다른 서버의 것일 수 있다 (점프 서버가 다르면 같은 사설 주소도 다른 서버다)</summary>
    public static bool SameEndpoint(HostEntry h, string address, int port, Guid? jumpHostId) =>
        h.Port == port && h.JumpHostId == jumpHostId &&
        (string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase) || h.AddressCandidates().Contains(address, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// 이 호스트의 "이번 실행에서 읽어 봄" 기록을 지운다 — 저장된 배포판을 지운 경우(클라우드에서 OS 재설치를 알아챔)
    /// 같은 주소·포트로 다시 접속할 때 os-release 를 다시 읽게
    /// </summary>
    public static void ForgetProbes(Guid hostId)
    {
        Generations.AddOrUpdate(hostId, 1, (_, g) => g + 1);   // 이미 시작한 판별의 결과는 버려진다
        Seen.TryRemove(hostId, out _);
        ForgetProbed(hostId);
    }

    private static void ForgetProbed(Guid hostId)
    {
        foreach (var key in Probed.Keys)
            if (key.Item1 == hostId) Probed.TryRemove(key, out _);
        foreach (var key in ProbeRetries.Keys)
            if (key.Item1 == hostId) ProbeRetries.TryRemove(key, out _);
    }

    // 이번 실행에서 그 호스트에 마지막으로 접속해 본 것: 접속한 곳 · 배너 원문 · 리눅스임을 직접 봤는가(배너의 배포판 이름 또는 os-release).
    // 파일에 저장하지 않는다 — 저장한 값은 앱이 꺼진 사이 다시 깐 서버에서 낡는다. Epoch 는 접속했을 때의 SeenEpoch
    private sealed record Sighting(string Address, int Port, Guid? JumpHostId, string Banner, bool Linux, int Epoch);
    private static readonly ConcurrentDictionary<Guid, Sighting> Seen = new();

    // ForgetSeen(호스트키가 바뀜)마다 올리는 세대 — 그 전에 맺은 연결에서 늦게 온 결과가 새 서버의 확인으로 들어가지 않게
    private static int _seenEpoch;
    internal static int SeenEpoch => Volatile.Read(ref _seenEpoch);
    // 연결 → 배너를 적었을 때의 세대. os-release 는 SFTP 패널이 열린 뒤에 읽으므로, 읽기 시작할 때의 세대로는 그사이의 ForgetSeen 을 모른다
    private static readonly ConditionalWeakTable<BaseClient, object> ClientEpochs = new();

    /// <summary>
    /// 이번 실행에서 이 호스트의 지금 설정(주소 · 포트 · 점프 서버)으로 접속해 리눅스임을 직접 봤는가. 저장된 배포판(<see cref="HostEntry.OsDistro"/>)은
    /// 그 뒤로 서버를 다시 깔았을 수 있어 이것만으로는 자동 승인의 근거가 되지 않는다 (<see cref="ServerOsKind.IsConfirmedLinux"/>)
    /// </summary>
    internal static bool LinuxSeen(HostEntry? h) =>
        h != null && Seen.TryGetValue(h.Id, out var s) && s.Linux && s.Epoch == SeenEpoch && SameEndpoint(h, s.Address, s.Port, s.JumpHostId);

    /// <summary>접속해 받은 배너를 기억한다. 배너가 전과 다르면 서버가 바뀐 것이다 — 전에 본 것을 버리고 os-release 도 다시 읽게 한다</summary>
    internal static void NoteBanner(Guid hostId, string address, int port, Guid? jumpHostId, string banner)
    {
        var linux = ServerOsKind.IsKnownLinux(ServerOsKind.FromBanner(banner));
        var epoch = SeenEpoch;
        var changed = false;
        Seen.AddOrUpdate(hostId, _ => new(address, port, jumpHostId, banner, linux, epoch), (_, old) =>
        {
            changed = old.Banner != banner || old.Port != port || old.JumpHostId != jumpHostId || old.Epoch != epoch;
            return new(address, port, jumpHostId, banner, linux || !changed && old.Linux, epoch);
        });
        if (changed) ForgetProbed(hostId);
    }

    /// <summary>
    /// os-release 에서 배포판을 읽었다 — 그사이 다른 배너를 받았거나(다시 깐 서버) 호스트키가 바뀌었으면 옛 연결의 결과라 버리고 false.
    /// epoch 는 그 연결의 배너를 적었을 때의 <see cref="SeenEpoch"/> (없으면 지금)
    /// </summary>
    internal static bool NoteOsRelease(Guid hostId, int port, Guid? jumpHostId, string banner, string distro, int? epoch = null)
    {
        var at = epoch ?? SeenEpoch;
        while (Seen.TryGetValue(hostId, out var s) && s.Epoch == at && s.Banner == banner && s.Port == port && s.JumpHostId == jumpHostId)
            if (Seen.TryUpdate(hostId, s with { Linux = ServerOsKind.IsKnownLinux(distro) }, s)) return true;
        return false;
    }

    /// <summary>신뢰하던 호스트키가 바뀌거나 지워졌다(서버를 다시 깔았을 수 있음) — 이번 실행에서 본 것을 모두 버린다. 드문 일이라 어느 호스트의 키인지 가리지 않는다</summary>
    internal static void ForgetSeen()
    {
        Interlocked.Increment(ref _seenEpoch);   // 비우기 전에 — 옛 연결이 비운 뒤에 다시 적지 못하게
        Seen.Clear();
        Probed.Clear();
        ProbeRetries.Clear();
    }

    /// <summary>배너 판별 결과(Detected · 배너 기반 DistroDetected)를 현재 호스트에 적용해도 되는가</summary>
    internal static bool ShouldApplyBanner(HostEntry? h, string address, int port, Guid? jumpHostId, int generation) =>
        h != null && ProbeGeneration(h.Id) == generation && SameEndpoint(h, address, port, jumpHostId);

    /// <summary>배너 판별 결과를 호스트에 기억한다. 바뀐 것이 있으면 true. Windows 서버면 저장된 배포판은 다시 깔기 전의 것이라 버린다. 알 수 없는 배너(null)면 예전 판정을 지운다</summary>
    internal static bool ApplyBanner(HostEntry h, string? kind)
    {
        var stale = kind == Windows && h.OsDistro != null;
        if (h.SshBannerOs == kind && !stale) return false;
        h.SshBannerOs = kind;
        if (stale)
        {
            h.OsDistro = null;
            ForgetProbes(h.Id);
        }
        return true;
    }

    /// <summary>연결된 클라이언트의 배너를 판별해 알린다 (실패해도 조용히 무시). 서버에 아무것도 보내지 않는다</summary>
    public static void Report(HostEntry host, BaseClient client) =>
        Report(host, client, ProbeGeneration(host.Id), host.Address, host.Port, host.JumpHostId);

    /// <summary>연결 시작 시점의 세대·접속 정보와 현재 호스트가 일치할 때만 배너를 판별해 알린다 (실패해도 조용히 무시)</summary>
    public static void Report(HostEntry host, BaseClient client, int generation, string address, int port, Guid? jumpHostId)
    {
        try
        {
            if (!ShouldApplyBanner(host, address, port, jumpHostId, generation)) return;
            var banner = client.ConnectionInfo?.ServerVersion;
            ClientEpochs.AddOrUpdate(client, SeenEpoch);
            if (!string.IsNullOrEmpty(banner)) NoteBanner(host.Id, address, port, jumpHostId, banner);
            if (!string.IsNullOrEmpty(banner)) Detected?.Invoke(host.Id, Classify(banner), address, port, jumpHostId, generation);
            if (ServerOsKind.FromBanner(banner) is { } distro) DistroDetected?.Invoke(host.Id, address, port, jumpHostId, distro, false, generation);
        }
        catch { }
    }

    // 이번 실행에서 배포판을 읽어 본 호스트·주소·포트 — 접속할 때마다 읽지 않는다 (끝까지 읽었으면 한 번, 읽지 못했으면 MaxProbeTries 번까지. 주소·포트가 바뀌면 다시
    // (같은 주소의 다른 포트는 NAT 뒤 다른 서버일 수 있음), 다음 실행 때도 다시: OS 업그레이드 반영)
    private static readonly ConcurrentDictionary<(Guid, string, int), byte> Probed = new();
    // 끝내지 못한 읽기 횟수 — SFTP 가 늘 막힌 서버에 접속할 때마다 채널을 더 열지 않게 상한을 둔다
    private static readonly ConcurrentDictionary<(Guid, string, int), int> ProbeRetries = new();
    internal const int MaxProbeTries = 3;

    /// <summary>이번 실행에서 처음 읽는 호스트·주소·포트면 기록하고 true</summary>
    internal static bool MarkProbed(Guid hostId, string address, int port) => Probed.TryAdd((hostId, address.ToLowerInvariant(), port), 0);

    /// <summary>읽기를 끝내지 못했거나 결과를 적지 못했다 — 다음 접속 때 다시 읽게 기록을 지운다 (<see cref="MaxProbeTries"/> 번까지)</summary>
    private static void UnmarkProbed(Guid hostId, string address, int port)
    {
        var key = (hostId, address.ToLowerInvariant(), port);
        if (ProbeRetries.AddOrUpdate(key, 1, (_, n) => n + 1) < MaxProbeTries) Probed.TryRemove(key, out _);
    }

    /// <summary>
    /// 배포판을 읽어 볼 서버인가 — 배너가 OpenSSH · Dropbear 인 Unix 서버만. Windows 와 네트워크 장비(Cisco · HUAWEI 등,
    /// 두 번째 채널을 견디지 못하거나 SFTP 가 없는 장비)에는 채널을 열지 않는다
    /// </summary>
    public static bool ShouldProbe(string? serverVersion) => Classify(serverVersion) == Unix;

    /// <summary>
    /// 터미널 탭의 SSH 연결에서 /etc/os-release 를 읽어 배포판을 알린다 (백그라운드, 실패하면 조용히 무시).
    /// 명령을 실행하지 않고 같은 연결에 SFTP 채널을 잠깐 열어 파일만 읽는다 — 재인증 없음, 읽기 전용, 크기 상한
    /// <see cref="ServerOsKind.MaxOsReleaseBytes"/>. <see cref="ShouldProbe"/> 가 아닌 서버 · SFTP 가 막힌 서버(제한 셸 등)는 건너뛰거나 실패로 끝난다.
    /// </summary>
    /// <param name="address">접속한 주소 — 접속하거나 읽는 사이에 호스트의 주소 · 포트 · 점프 서버가 바뀌었으면 받는 쪽이 버린다</param>
    /// <param name="generation">접속을 <b>시작할 때</b>의 <see cref="ProbeGeneration"/> — 로그인(OTP 입력 등)이 끝난 뒤에 읽으면 그사이의 무효화를 모른다</param>
    /// <returns>읽는 작업 (읽지 않으면 null) — 그동안 같은 연결의 SFTP 패널이 채널을 못 열면 이것이 끝나길 기다렸다 다시 연다</returns>
    public static Task? ProbeDistro(Guid hostId, string address, int port, Guid? jumpHostId, int generation, SshClient client)
    {
        if (hostId == Guid.Empty || string.IsNullOrEmpty(address) || !client.IsConnected) return null;
        var banner = client.ConnectionInfo?.ServerVersion;
        if (!ShouldProbe(banner)) return null;
        if (ProbeGeneration(hostId) != generation) return null;   // 어차피 버릴 결과 — "읽어 봄" 으로 적어 새 서버를 못 읽게 하지 않는다
        if (!MarkProbed(hostId, address, port)) return null;
        var epoch = ClientEpochs.TryGetValue(client, out var e) ? (int)e : SeenEpoch;
        return Task.Run(() => RunProbe(hostId, address, port, jumpHostId, generation, epoch, banner!, () => ReadOsRelease(client)));
    }

    /// <summary>os-release 를 읽어 적고 알린다. 읽지 못했거나(null · 예외) 이번 실행에서 본 것으로 적지 못했으면 다음 접속 때 다시 읽는다</summary>
    internal static void RunProbe(Guid hostId, string address, int port, Guid? jumpHostId, int generation, int epoch, string banner, Func<string?> read)
    {
        var done = false;
        try
        {
            if (read() is not { } text) return;
            if (ServerOsKind.ParseOsRelease(text) is not { } distro || !ServerOsKind.AgreesWithBanner(distro, banner))
            {
                done = true;   // 읽었지만 쓸 수 없는 내용 — 다시 읽어도 같다
                return;
            }
            done = ProbeGeneration(hostId) == generation && NoteOsRelease(hostId, port, jumpHostId, banner, distro, epoch);
            DistroDetected?.Invoke(hostId, address, port, jumpHostId, distro, true, generation);
        }
        catch { }
        finally
        {
            if (!done) UnmarkProbed(hostId, address, port);
        }
    }

    private static string? ReadOsRelease(SshClient client)
    {
        using var sftp = SharedSftpClient.TryOpen(client);
        if (sftp == null) return null;
        sftp.OperationTimeout = TimeSpan.FromSeconds(15);
        // /etc/os-release 가 기본, 없으면 규격상 대체 위치 /usr/lib/os-release
        foreach (var path in new[] { "/etc/os-release", "/usr/lib/os-release" })
        {
            try
            {
                using var stream = sftp.OpenRead(path);
                var buf = new byte[ServerOsKind.MaxOsReleaseBytes];
                int total = 0, n;
                while (total < buf.Length && (n = stream.Read(buf, total, buf.Length - total)) > 0) total += n;
                return Encoding.UTF8.GetString(buf, 0, total);
            }
            catch (Exception) when (client.IsConnected && sftp.IsConnected) { }   // 파일 없음 · 권한 없음 → 다음 위치
        }
        return null;
    }

}
