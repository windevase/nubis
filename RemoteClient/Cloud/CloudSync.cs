using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Amazon;
using Amazon.EC2;
using Amazon.EC2.Model;
using Amazon.Runtime.CredentialManagement;
using Azure.Core;
using Azure.Identity;
using Google.Apis.Auth.OAuth2;

namespace Nubis;

// =====================================================================
// 저장 + 동기화 병합
// =====================================================================
public static class CloudStore
{
    internal static string FilePath => Path.Combine(AppPaths.DataDir, "cloud_profiles.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// cloud_profiles.json 을 읽지 못해(.bak 복구도 실패) 빈 목록으로 시작했는지. 이 상태에서 저장하면 원본 자리에 새 목록이 쓰이므로
    /// Save 는 읽지 못한 원본의 사본(.corrupt)을 만들지 못했으면 덮어쓰지 않는다 (HostStore 와 같다).
    /// </summary>
    public static bool LoadFailed { get; private set; }

    public static List<CloudProfile> Load()
    {
        var profiles = SafeFile.LoadProtected(FilePath, s => JsonSerializer.Deserialize<List<CloudProfile>>(s, Options), () => new List<CloudProfile>(), out var failed);
        profiles = profiles.Where(p => p != null).ToList();
        foreach (var p in profiles)
        {
            p.Name ??= "";
            p.DisplayName ??= "";
            p.DefaultUsername ??= "";
            p.HiddenInstances = (p.HiddenInstances ?? new()).Where(x => !string.IsNullOrEmpty(x)).ToList();
            p.MissCounts ??= new();
        }
        LoadFailed = failed;
        Saved.Remember(FilePath, Secrets(profiles));
        return profiles;
    }

    // 지운 기본 비밀번호를 .bak 에서도 지우기 위한 기록
    private static readonly SavedSecrets Saved = new();
    private static IEnumerable<(Guid, string?)> Secrets(IEnumerable<CloudProfile> profiles) => profiles.Select(p => (p.Id, p.ProtectedDefaultPassword));

    public static void Save(IEnumerable<CloudProfile> profiles)
    {
        // 읽지 못한 원본의 사본(.corrupt)도 만들지 못했으면 덮어쓰지 않는다 — 덮어쓰면 클라우드 프로필(계정·리전 설정)을 되찾을 길이 없다
        if (!SafeFile.EnsureOriginalPreserved(FilePath))
            throw new IOException(SafeFile.BlockedSaveMessage(FilePath, L.T("cloud_profiles.json 을 읽지 못했고 원본 사본도 만들지 못해, 덮어쓰지 않도록 저장하지 않았습니다. 파일을 복구하거나 다른 곳으로 옮긴 뒤 Nubis 를 다시 시작하세요.")));
        SafeFile.WriteProtected(FilePath, JsonSerializer.Serialize(profiles, Options));
        Saved.AfterSave(FilePath, Secrets(profiles));
        LoadFailed = false;   // 저장했으면 지금 목록이 원본이다 (읽지 못한 원본은 .corrupt 사본에 있다)
    }
}

public static class CloudSync
{
    /// <summary>
    /// 조회 결과(CloudFetchResult)를 그대로 반영. 실제 조회 실패가 있으면 아무것도 지우지 않고,
    /// 권한(SCP·IAM)으로 거부된 리전만 있으면 그 리전(과 리전을 모르는) 호스트는 남기고 나머지 리전에서만 사라진 서버를 지운다.
    /// removedHosts 를 주면 지운 호스트를 담는다 (점프 호스트로 쓰이던 호스트가 지워졌는지 화면에서 알릴 때).
    /// (Apply 오버로드로 두면 호출부의 target-typed new() 가 모호해지므로 이름을 따로 둔다)
    /// </summary>
    public static (int added, int updated, int removed) ApplyResult(CloudProfile p, CloudFetchResult result, List<HostEntry> hosts,
        ICollection<HostEntry>? removedHosts = null) =>
        Apply(p, result.Items, hosts, removeMissing: !result.HasUnexpectedErrors, removedHosts: removedHosts,
            protectedRegions: result.DeniedRegions, missGrace: SyncMissGrace, protectedCompartments: result.DeniedCompartments);

    /// <summary>호스트의 접속 주소 비교용 키 (사설 주소 + 공인 IP) — 동기화로 어느 쪽이 바뀌었는지 센다</summary>
    internal static string AddressKey(HostEntry h) => h.Address + "|" + h.PublicIp;

    /// <summary>
    /// 이번 조회 결과 중 주소(사설·공인)가 하나도 없어 Apply 가 새 호스트로 등록하지 못할 서버 수 (이미 호스트가 있거나 숨긴 인스턴스,
    /// 중지 제외 설정의 중지 서버는 제외). 인스턴스는 보이지만 네트워크 조회 권한이 없을 때 "0대 · 변경 없음" 으로 보이는 것을 알리는 데 쓴다
    /// </summary>
    public static int CountUnaddressedNew(CloudProfile p, IEnumerable<CloudInstance> instances, IEnumerable<HostEntry> hosts)
    {
        var known = new HashSet<string>(hosts.Where(h => h.CloudProfileId == p.Id && h.CloudInstanceId != null).Select(h => h.CloudInstanceId!), StringComparer.Ordinal);
        var counted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in instances)
        {
            if (i.InstanceId.Length == 0 || i.PrivateIp.Length > 0 || i.PublicIp.Length > 0) continue;
            if (known.Contains(i.InstanceId) || p.HiddenInstances.Contains(i.InstanceId)) continue;
            if (!p.IncludeStopped && !i.IsRunning) continue;
            counted.Add(i.InstanceId);
        }
        return counted.Count;
    }

    /// <summary>실제 동기화(ApplyResult)에서 호스트·숨긴 인스턴스를 지우기 전에 필요한 "빠짐없는 조회에서 연속으로 안 보인" 횟수</summary>
    public const int SyncMissGrace = 2;

    /// <summary>
    /// 조회 결과를 호스트 목록에 반영한다. 이름·주소·상태 등 클라우드 정보는 갱신하고,
    /// 사용자가 바꾼 프로토콜·포트·계정은 유지한다. 클라우드에서 사라진 인스턴스는 제거한다 (removeMissing 일 때, protectedRegions 의 호스트 제외).
    /// 조회 결과의 중복 InstanceId 는 첫 번째만 반영하고, 같은 인스턴스를 가리키는 기존 호스트가 여럿이면 첫 번째만 남긴다(삭제 허용 시).
    /// missGrace: 사라진 서버를 지우기 전에 필요한 연속 미확인 횟수 (1 = 바로 지움). 횟수는 p.MissCounts 에 남는다.
    /// </summary>
    public static (int added, int updated, int removed) Apply(CloudProfile p, List<CloudInstance> instances, List<HostEntry> hosts,
        bool removeMissing = true, ICollection<HostEntry>? removedHosts = null, IReadOnlyCollection<string>? protectedRegions = null,
        int missGrace = 1, IReadOnlyCollection<string>? protectedCompartments = null)
    {
        // 이번 조회에 보인 인스턴스는 (부분 조회여도) 존재하는 것이므로 연속 미확인 횟수를 지운다
        var present = new HashSet<string>(instances.Select(i => i.InstanceId).Where(id => id.Length > 0), StringComparer.Ordinal);
        foreach (var id in present) p.MissCounts.Remove(id);

        // 빠짐없는 조회에서 안 보인 인스턴스: 연속 미확인 횟수를 올리고, missGrace 에 이르렀을 때만 지워도 된다고 답한다
        // 같은 Apply() 호출 안에서 중복 ID(HiddenInstances 중복 등)가 두 번 증가하지 않도록 결과를 메모이제이션한다
        var missDecisions = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool MissedEnough(string id)
        {
            if (missDecisions.TryGetValue(id, out var decided)) return decided;
            if (missGrace <= 1) { p.MissCounts.Remove(id); return missDecisions[id] = true; }
            var n = p.MissCounts.GetValueOrDefault(id) + 1;
            if (n >= missGrace) { p.MissCounts.Remove(id); return missDecisions[id] = true; }
            p.MissCounts[id] = n;
            return missDecisions[id] = false;
        }

        var groups = hosts.Where(h => h.CloudProfileId == p.Id && h.CloudInstanceId != null)
            .GroupBy(h => h.CloudInstanceId!).ToList();
        // 같은 프로필·인스턴스로 호스트가 여럿이면 첫 번째만 갱신하고, 나머지는 중복으로 보고 제거 대상 (삭제가 허용될 때만)
        var existing = groups.ToDictionary(g => g.Key, g => g.First());
        var duplicates = new HashSet<HostEntry>(groups.SelectMany(g => g.Skip(1)), ReferenceEqualityComparer.Instance);
        var seen = new HashSet<string>();
        // 조회 결과에 같은 InstanceId 가 두 번 오면(페이지 경계 밀림 등) 첫 번째만 반영
        var processed = new HashSet<string>();
        int added = 0, updated = 0;
        // 숨긴 인스턴스는 인스턴스마다 목록을 훑지 않게 집합으로 (숨긴 수 × 인스턴스 수 → 인스턴스 수)
        var hidden = new HashSet<string>(p.HiddenInstances, StringComparer.Ordinal);

        foreach (var raw in instances)
        {
            if (raw.InstanceId.Length == 0) continue;
            // 이름·태그·상태·리전·OS 는 클라우드 계정 사용자가 정하는 값 — 줄바꿈·양방향 문자 등을 정리해 저장 (프롬프트 인젝션·이름 위장 방지)
            var inst = raw with
            {
                Name = CloudText.Clean(raw.Name, CloudText.MaxName),
                Purpose = CloudText.Clean(raw.Purpose),
                State = CloudText.Clean(raw.State),
                Region = CloudText.Clean(raw.Region),
                Os = CloudText.Clean(raw.Os),
            };
            if (hidden.Contains(inst.InstanceId)) continue;
            if (!processed.Add(inst.InstanceId)) continue;
            // "중지된 서버 제외" 여도 이미 있는 호스트는 지우지 않는다 (호스트별 설정 유지, 목록에서만 숨김). 새로 추가하지는 않는다
            if (!p.IncludeStopped && !inst.IsRunning)
            {
                if (existing.TryGetValue(inst.InstanceId, out var stopped))
                {
                    seen.Add(inst.InstanceId);
                    stopped.CloudState = inst.State;
                }
                continue;
            }
            // 기본 접속 주소는 사설 IP (없으면 공인). 공인 IP 는 따로 저장해 호스트별로 골라 쓴다
            var address = inst.PrivateIp.Length > 0 ? inst.PrivateIp : inst.PublicIp;
            if (address.Length == 0)
            {
                // 주소가 잠깐 없는 서버(할당 해제·IP 교체 중 등): 이미 있는 호스트는 지우지 않고 상태만 갱신 (계정·포트·기억한 답 유지)
                if (existing.TryGetValue(inst.InstanceId, out var noAddr))
                {
                    seen.Add(inst.InstanceId);
                    noAddr.CloudState = inst.State;
                }
                continue;
            }
            seen.Add(inst.InstanceId);

            if (!existing.TryGetValue(inst.InstanceId, out var h))
            {
                h = new HostEntry
                {
                    CloudProfileId = p.Id,
                    CloudInstanceId = inst.InstanceId,
                    Protocol = inst.IsWindows ? Protocol.Rdp : Protocol.Ssh,
                    Port = inst.IsWindows ? p.EffectiveRdpPort : p.EffectiveSshPort,
                };
                // 새 호스트는 프로필 기본값을 따름. 공인 IP 가 지금 없어도(중지·EIP 미연결) 기본값을 저장한다 — 나중에 공인 IP 가 생기면 그대로 공인으로 접속하고, 그동안은 EffectiveAddress 가 사설로 떨어진다
                h.UsePublicIp = p.UsePublicIp;
                hosts.Add(h);
                existing[inst.InstanceId] = h;
                added++;
            }
            else
            {
                // 사설/공인 IP 를 처음 저장하는 경우(이전 버전에서 동기화된 호스트)엔 프로필 기본값으로
                if (h.PrivateIp == null && h.PublicIp == null) h.UsePublicIp = p.UsePublicIp;
                updated++;
            }

            // 사용자가 이름을 바꾼 호스트는 유지 (마지막으로 받은 클라우드 이름과 다르면 사용자가 바꾼 것)
            if (string.IsNullOrWhiteSpace(h.Label) || h.CloudName == null || h.Label == h.CloudName) h.Label = inst.Name;
            h.CloudName = inst.Name;
            // 새 호스트: 프로필 기본 Vault 는 접속 때 적용되므로 여기서 따로 넣지 않는다
            if (h.Address != address) h.SshBannerOs = null;   // 주소가 바뀌면 다음 접속 때 다시 판별
            // 접속하던 주소가 바뀌면 이번 실행에서 리눅스로 본 기록도 버린다 — 새 주소에서 같은 배너를 받으면 확인 없이 이어지지 않게 (OsDistro 는 유지)
            if (h.Address != address || !string.IsNullOrEmpty(h.PublicIp) && h.PublicIp != inst.PublicIp) SshServerOs.ForgetProbes(h.Id);
            // OsDistro(접속해 알아낸 배포판)는 동기화가 덮어쓰지 않는다 — 같은 인스턴스라 주소가 바뀌어도 OS 는 같다.
            // 로고뿐 아니라 ps -e 자동 승인의 근거이기도 하므로(ServerOsKind.IsConfirmedLinux) 지우는 조건을 느슨하게 하지 않는다.
            // 다만 클라우드가 주는 OS 가 다른 종류로 바뀌었으면(Tencent "시스템 재설치" 등 같은 인스턴스에 OS 를 새로 깜) 지워 다음 접속 때 다시 읽는다
            if (ServerOsKind.CloudOsReplaced(h.Os, inst.Os))
            {
                h.OsDistro = null;
                SshServerOs.ForgetProbes(h.Id);   // 이번 실행에서 이미 읽은 주소여도 다음 접속 때 다시 읽게
            }
            h.Address = address;
            h.PrivateIp = inst.PrivateIp.Length > 0 ? inst.PrivateIp : null;
            // EIP 를 떼면 공인 IP 는 사라지지만 사용자가 고른 "공인 IP 로 접속" 은 유지 — 다시 붙이면 그대로 공인으로 (공인 IP 가 없는 동안은 EffectiveAddress 가 사설로)
            h.PublicIp = inst.PublicIp.Length > 0 ? inst.PublicIp : null;
            h.Purpose = inst.Purpose;
            h.CloudState = inst.State;
            h.CloudRegion = inst.Region;
            if (inst.Compartment.Length > 0) h.CloudCompartment = inst.Compartment;
            h.Os = inst.Os;
        }

        // 일부 리전/영역 조회가 실패한 경우(removeMissing=false)엔 "안 보인 서버" 를 지우지 않는다 — 일시 장애로 호스트·저장 계정이 사라지는 것 방지
        // 권한 거부 리전(protectedRegions)의 호스트와 리전을 모르는 호스트는 이번에 보지 못한 것이므로 남긴다
        var denied = protectedRegions is { Count: > 0 }
            ? new HashSet<string>(protectedRegions, StringComparer.OrdinalIgnoreCase)
            : null;
        // 호스트 위치가 가용 영역인 클라우드(Tencent: 리전 ap-seoul → 영역 ap-seoul-1)는 "리전-" 접두어로도 맞춘다.
        // 넓게 맞으면 지우지 않는 쪽이라 안전하다
        bool IsProtected(HostEntry h) => denied != null && (string.IsNullOrEmpty(h.CloudRegion) || denied.Contains(h.CloudRegion) ||
                                                            denied.Any(r => h.CloudRegion.StartsWith(r + "-", StringComparison.OrdinalIgnoreCase)));
        // OCI: 권한이 없어 조회하지 못한 컴파트먼트의 호스트(와 컴파트먼트를 아직 모르는 호스트)도 이번에 보지 못한 것이므로 남긴다
        var deniedCompartments = protectedCompartments is { Count: > 0 }
            ? new HashSet<string>(protectedCompartments, StringComparer.Ordinal)
            : null;
        bool IsProtectedCompartment(HostEntry h) => deniedCompartments != null &&
                                                    (string.IsNullOrEmpty(h.CloudCompartment) || deniedCompartments.Contains(h.CloudCompartment));
        var removed = removeMissing
            ? hosts.RemoveAll(h =>
            {
                if (h.CloudProfileId != p.Id || IsProtected(h) || IsProtectedCompartment(h)) return false;
                if (h.CloudInstanceId != null && seen.Contains(h.CloudInstanceId) && !duplicates.Contains(h)) return false;
                // 조회 결과에 아예 없는 서버는 연속으로 안 보였을 때만 지운다 — 목록 API 가 잠깐 빠뜨린 경우 보호.
                // 중복 호스트·ID 없는 옛 호스트·결과에는 있지만 숨긴 인스턴스의 호스트는 사라진 것이 아니므로 바로 지운다
                if (h.CloudInstanceId != null && !duplicates.Contains(h) && !present.Contains(h.CloudInstanceId) &&
                    !MissedEnough(h.CloudInstanceId)) return false;
                removedHosts?.Add(h);
                return true;
            })
            : 0;

        // 숨긴 인스턴스 목록 정리: 빠짐없이 조회된 경우에만, 클라우드에서 없어진(종료된) 인스턴스 ID 를 뺀다 (목록이 계속 커지지 않게).
        // 인스턴스 ID 는 다시 쓰이지 않으므로 지워도 숨긴 서버가 다시 나타나지 않는다.
        // 잠깐 빠진 것을 종료로 오인해 숨김이 풀리면 다음 동기화에 지운 서버가 다시 생기므로 호스트 삭제와 같은 연속 미확인 기준을 쓴다
        if (removeMissing && denied == null && deniedCompartments == null && p.HiddenInstances.Count > 0)
        {
            p.HiddenInstances.RemoveAll(id => !present.Contains(id) && MissedEnough(id));
        }

        // 남은 호스트·숨긴 인스턴스에 해당하지 않는 횟수는 버린다 (지워졌거나 사용자가 지운 호스트)
        var tracked = new HashSet<string>(p.HiddenInstances);
        foreach (var h in hosts)
            if (h.CloudProfileId == p.Id && h.CloudInstanceId != null) tracked.Add(h.CloudInstanceId);
        foreach (var id in p.MissCounts.Keys.Where(id => !tracked.Contains(id)).ToList()) p.MissCounts.Remove(id);
        p.PendingRemoval = hosts.Count(h => h.CloudProfileId == p.Id && h.CloudInstanceId != null && p.MissCounts.ContainsKey(h.CloudInstanceId));

        p.LastSync = DateTime.Now;
        return (added, updated, removed);
    }
}
