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
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nubis;

// =====================================================================
// Azure: az CLI 로그인 (AzureCliCredential), ARM REST 호출
// =====================================================================
public sealed class AzureProvider : ICloudProvider
{
    private const string Arm = "https://management.azure.com";

    public CloudProvider Kind => CloudProvider.Azure;
    public string AuthHint => L.T("az CLI 로그인 · az login");
    public string LoginCommand(CloudProfile? p)
    {
        var tid = p?.TenantId?.Trim();
        if (string.IsNullOrEmpty(tid)) return "az login";
        if (!IsTenantIdLike(tid)) throw new InvalidOperationException($"Invalid Azure tenant ID: {tid}");
        return $"az login --tenant {tid}";
    }

    // az CLI 로 토큰을 받는 데 수 초가 걸리므로 테넌트별로 만료 5분 전까지 재사용 (동시 콜드 미스는 single-flight)
    private static readonly ConcurrentDictionary<string, AccessToken> TokenCache = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> TokenLocks = new();

    /// <summary>구독 찾기(DiscoverAsync)에서 테넌트 토큰을 동시에 받는 수 (az 프로세스 동시 실행 수)</summary>
    internal const int TenantParallelism = 3;

    /// <summary>
    /// 토큰 캐시 키: 테넌트 + az 설정 폴더 + azureProfile.json 수정 시각.
    /// az login / az logout 은 azureProfile.json 을 다시 쓰므로, 로그인 버튼으로 다른 계정에 로그인하면 키가 바뀌어 이전 계정 토큰을 쓰지 않는다
    /// </summary>
    private static string CacheKey(string? tenant)
    {
        var dir = CloudPaths.Effective(CloudProvider.Azure);
        long stamp = 0;
        try { stamp = File.GetLastWriteTimeUtc(Path.Combine(dir, "azureProfile.json")).Ticks; } catch { }
        return $"{tenant}|{dir}|{stamp}";
    }

    /// <summary>ARM 이 401 로 거부한 토큰은 캐시에서 뺀다 (az 로 다른 계정에 로그인했거나 토큰이 폐기된 경우 — 다음 동기화가 새 토큰을 받게)</summary>
    private static void ForgetTokenOn401(string? tenant, Exception ex)
    {
        if (ex is HttpRequestException && ex.Message.StartsWith("401", StringComparison.Ordinal))
            TokenCache.TryRemove(CacheKey(tenant), out _);
    }

    private static async Task<string> TokenAsync(string? tenant, CancellationToken ct)
    {
        var key = CacheKey(tenant);
        if (TokenCache.TryGetValue(key, out var cached) && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
            return cached.Token;
        var gate = TokenLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (TokenCache.TryGetValue(key, out cached) && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                return cached.Token;
            var cred = new AzureCliCredential(new AzureCliCredentialOptions
            {
                TenantId = string.IsNullOrEmpty(tenant) ? null : tenant,
                ProcessTimeout = TimeSpan.FromSeconds(60),
            });
            var t = await cred.GetTokenAsync(new TokenRequestContext(new[] { Arm + "/.default" }), ct);
            // 로그인할 때마다 키(azureProfile.json 수정 시각)가 바뀌어 이전 키의 토큰이 남으므로, 만료된 항목은 넣을 때 정리한다
            var now = DateTimeOffset.UtcNow;
            foreach (var old in TokenCache)
                if (old.Value.ExpiresOn <= now) TokenCache.TryRemove(old.Key, out _);
            TokenCache[key] = t;
            return t.Token;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 토큰을 못 받은 오류를 안내 문구로. 로그인 안 됨·만료·MFA 필요(CredentialUnavailable / AuthenticationFailed)만 "az 로그인 필요" 로,
    /// az 응답 시간 초과 등 그 밖의 오류는 로그인 문제로 단정하지 않는다
    /// </summary>
    private InvalidOperationException TokenError(CloudProfile? p, Exception ex)
    {
        var detail = CloudProviders.FirstLine(ex.Message);
        var timedOut = ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                       ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
        return !timedOut && ex is CredentialUnavailableException or AuthenticationFailedException
            ? new InvalidOperationException(L.F("az 로그인이 필요합니다 ({0}) — {1}", LoginCommand(p), detail))
            : new InvalidOperationException(L.F("az 에서 토큰을 받지 못했습니다 — {0}", detail));
    }

    /// <summary>az login 후 다른 계정으로 바뀌었을 수 있으므로 캐시 비우기</summary>
    public static void ClearTokenCache() => TokenCache.Clear();

    /// <summary>
    /// 목록 응답의 value 배열. 200 인데 value 가 없거나 배열이 아니면 0개 성공으로 오인하지 않게 예외 (빈 목록 [] 은 정상).
    /// 구독 · VM · NIC 가 0개로 보여 호스트가 지워지는 것을 막는다
    /// </summary>
    internal static IEnumerable<JsonElement> RequireValue(JsonElement r) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray()
            : throw new InvalidOperationException("Azure list: unexpected response (no value array)");

    private const int MaxPages = 1000;

    internal static bool IsTrustedArmUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && u.Host.Equals("management.azure.com", StringComparison.OrdinalIgnoreCase)
        && u.IsDefaultPort;

    private static async Task<List<JsonElement>> ListAsync(string url, string token, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? next = url;
        var pages = 0;
        while (!string.IsNullOrEmpty(next))
        {
            if (!IsTrustedArmUrl(next))
                throw new InvalidOperationException("Azure list: untrusted nextLink URL");
            if (!seen.Add(next) || ++pages > MaxPages)
                throw new InvalidOperationException("Azure list: pagination loop or page limit exceeded");
            var r = await CloudProviders.GetJsonAsync(next, token, ct);
            all.AddRange(RequireValue(r));
            next = r.Str("nextLink");
        }
        return all;
    }

    public async Task<List<CloudCandidate>> DiscoverAsync(CancellationToken ct)
    {
        string home;
        try { home = await TokenAsync(null, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TokenError(null, ex);
        }
        List<string> tenants;
        try { tenants = (await ListAsync($"{Arm}/tenants?api-version=2022-12-01", home, ct)).Select(t => t.Str("tenantId")).ToList(); }
        catch (Exception ex) { ForgetTokenOn401(null, ex); throw; }

        // 테넌트마다 az 프로세스로 토큰을 받는 데 수 초씩 걸리므로 몇 개씩 동시에 받는다.
        // az 는 토큰 캐시 파일을 프로세스 간 잠금으로 다루지만, 동시 실행을 많이 늘리지는 않는다 (TenantParallelism).
        // 결과·건너뛴 사유는 테넌트 순서대로 모아 화면 표시가 매번 같게 한다
        using var gate = new SemaphoreSlim(TenantParallelism);
        var perTenant = await Task.WhenAll(tenants.Select(OneTenantAsync));
        ct.ThrowIfCancellationRequested();
        var list = perTenant.SelectMany(t => t.subs).ToList();
        var skipped = perTenant.Where(t => t.skip != null).Select(t => t.skip!).ToList();

        async Task<(List<CloudCandidate> subs, string? skip)> OneTenantAsync(string tenant)
        {
            await gate.WaitAsync(ct);
            try
            {
                var subs = new List<CloudCandidate>();
                var token = await TokenAsync(tenant, ct);
                foreach (var s in await ListAsync($"{Arm}/subscriptions?api-version=2022-12-01", token, ct))
                {
                    if (s.Str("state").Equals("Disabled", StringComparison.OrdinalIgnoreCase)) continue;
                    subs.Add(new CloudCandidate(s.Str("subscriptionId"), s.Str("displayName"), tenant));
                }
                return (subs, null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // MFA 등으로 테넌트 토큰을 못 받으면 그 테넌트만 건너뛰되, 사유를 모아 둔다
                ForgetTokenOn401(tenant, ex);
                return (new List<CloudCandidate>(), SkippedTenant(tenant, ex.Message));
            }
            finally { gate.Release(); }
        }
        // 찾은 구독이 없는데 건너뛴 테넌트가 있으면 "구독 없음" 으로 보이지 않게 사유와 함께 실패로 알린다
        // (이 목록은 프로필 추가 후보일 뿐 동기화가 아니므로 호스트 삭제와는 무관. 동기화는 구독 단위 FetchAsync 로, 실패하면 예외)
        if (list.Count == 0 && skipped.Count > 0)
            throw new InvalidOperationException(L.F("구독을 찾지 못했습니다 — 토큰을 받지 못해 건너뛴 테넌트 {0}개: {1}", skipped.Count, string.Join(" / ", skipped)));
        return list.GroupBy(c => c.Name).Select(g => g.First()).OrderBy(c => c.DisplayName).ToList();
    }

    /// <summary>건너뛴 테넌트 한 줄 요약 ("테넌트: 사유 첫 줄", 사유는 160자까지)</summary>
    internal static string SkippedTenant(string tenant, string? reason)
    {
        var r = CloudProviders.FirstLine(reason ?? "");
        if (r.Length > 160) r = r[..160] + "…";
        return $"{tenant}: {r}";
    }

    public async Task<CloudFetchResult> FetchAsync(CloudProfile p, CancellationToken ct)
    {
        string token;
        try { token = await TokenAsync(p.TenantId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TokenError(p, ex);
        }

        var sub = $"{Arm}/subscriptions/{Uri.EscapeDataString(p.Name)}";
        // statusOnly=true 는 전원 상태(instanceView)만 주고 네트워크/OS 정보가 빠지므로 전체 목록과 따로 받아 합친다
        var vmsTask = ListAsync($"{sub}/providers/Microsoft.Compute/virtualMachines?api-version=2024-07-01", token, ct);
        var statusTask = ListAsync($"{sub}/providers/Microsoft.Compute/virtualMachines?api-version=2024-07-01&statusOnly=true", token, ct);
        var nicsTask = ListAsync($"{sub}/providers/Microsoft.Network/networkInterfaces?api-version=2024-05-01", token, ct);
        var pipsTask = ListAsync($"{sub}/providers/Microsoft.Network/publicIPAddresses?api-version=2024-05-01", token, ct);
        try { await Task.WhenAll(vmsTask, statusTask, nicsTask, pipsTask); }
        catch (Exception ex)
        {
            ForgetTokenOn401(p.TenantId, ex);
            throw;
        }

        var errors = new List<string>();
        var list = BuildInstances(vmsTask.Result, statusTask.Result, nicsTask.Result, pipsTask.Result, errors);
        return new CloudFetchResult(list, errors);
    }

    /// <summary>객체에 불리언 속성이 true 로 있는지 (객체가 아니거나 속성이 없으면 false — default(JsonElement) 에 TryGetProperty 하면 예외라 먼저 막는다)</summary>
    private static bool IsTrue(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>
    /// VM · 전원 상태 · NIC · 공용 IP 목록 → 인스턴스 (화면·네트워크 무관, 테스트 대상).
    /// properties 가 없는 항목(NIC 참조의 properties 생략 등)이 있어도 그 항목만 비워 두고 구독 전체를 실패시키지 않는다.
    /// vmId 가 빈 VM 은 CloudSync 가 조용히 건너뛰어 그 호스트를 지울 수 있으므로 errors 에 남겨 부분 실패(IsPartial)로 만든다 (항목 자체는 그대로 둔다 — CloudSync 는 빈 ID 를 무시)
    /// </summary>
    internal static List<CloudInstance> BuildInstances(IEnumerable<JsonElement> vms, IEnumerable<JsonElement> statuses,
        IEnumerable<JsonElement> nicList, IEnumerable<JsonElement> pipList, List<string>? errors = null)
    {
        var power = new Dictionary<string, string>();
        foreach (var s in statuses)
        {
            var code = s.Obj("properties").Obj("instanceView").Arr("statuses")
                .Select(x => x.Str("code")).FirstOrDefault(c => c.StartsWith("PowerState/"));
            if (code != null) power[s.Str("id").ToLowerInvariant()] = code["PowerState/".Length..];
        }

        var pips = new Dictionary<string, string>();
        foreach (var x in pipList) pips[x.Str("id").ToLowerInvariant()] = x.Obj("properties").Str("ipAddress");
        var nics = new Dictionary<string, (string priv, string pub)>();
        foreach (var n in nicList)
        {
            string priv = "", pub = "";
            foreach (var cfg in n.Obj("properties").Arr("ipConfigurations"))
            {
                var props = cfg.Obj("properties");
                var primary = IsTrue(props, "primary");
                if (!primary && priv.Length > 0) continue;
                priv = props.Str("privateIPAddress");
                var pipId = props.Obj("publicIPAddress").Str("id").ToLowerInvariant();
                pub = pips.GetValueOrDefault(pipId) ?? "";
            }
            nics[n.Str("id").ToLowerInvariant()] = (priv, pub);
        }

        var result = new List<CloudInstance>();
        foreach (var vm in vms)
        {
            var props = vm.Obj("properties");
            if (props.Str("vmId").Length == 0)
            {
                errors?.Add(L.F("{0}: VM ID(vmId)가 비어 있어 동기화에서 제외했습니다 (삭제 판단 안 함)", vm.Str("name")));
            }
            var state = power.GetValueOrDefault(vm.Str("id").ToLowerInvariant()) ?? "unknown";
            var osType = props.Obj("storageProfile").Obj("osDisk").Str("osType");
            var img = props.Obj("storageProfile").Obj("imageReference");
            var os = img.Str("offer").Length > 0 ? $"{img.Str("offer")} {img.Str("sku")}".Trim() : osType;

            string priv = "", pub = "";
            foreach (var r in props.Obj("networkProfile").Arr("networkInterfaces"))
            {
                var primary = IsTrue(r.Obj("properties"), "primary");
                if (!primary && priv.Length > 0) continue;
                if (nics.TryGetValue(r.Str("id").ToLowerInvariant(), out var ip)) (priv, pub) = ip;
            }

            var tags = vm.Obj("tags");
            var tagName = tags.ValueKind == JsonValueKind.Object
                ? tags.EnumerateObject().FirstOrDefault(t => t.Name.Equals("Name", StringComparison.OrdinalIgnoreCase)).Value
                : default;
            var raw = tagName.ValueKind == JsonValueKind.String ? tagName.GetString() ?? "" : vm.Str("name");
            var (name, purpose) = CloudInstance.SplitName(raw.Length > 0 ? raw : vm.Str("name"));

            result.Add(new CloudInstance(props.Str("vmId"), name, purpose, state, vm.Str("location"),
                priv, pub, (osType + os).Contains("windows", StringComparison.OrdinalIgnoreCase), os));
        }
        return result;
    }

    // ----- 쿠버네티스 (AKS) -----

    private const string AksApi = "2024-09-01";
    /// <summary>AKS AAD 서버 앱 ID (모든 AAD 통합 클러스터 공통) — kubelogin --server-id</summary>
    internal const string AksAadServerId = "6dae42f8-4368-4678-94ff-3960e28e3630";
    /// <summary>listClusterUserCredential 동시 호출 수</summary>
    private const int AksParallelism = 4;

    /// <summary>AKS 목록 한 항목에서 꺼낸 값</summary>
    internal sealed record AksInfo(string Id, string Name, string Location, string Fqdn, string Version, string State, bool Aad, string? ServerAppId = null);

    /// <summary>ARM 리소스 ID 검증 (Bearer 토큰을 보내기 전 경로 조작·임의 URL·교차 구독 POST 차단)</summary>
    internal static bool IsValidAksResourceId(string id, string? expectedSubscriptionId = null)
    {
        if (string.IsNullOrEmpty(id)) return false;
        foreach (var ch in id)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '%' or '?' or '#' or '\\')
                return false;
        }
        if (!id.StartsWith('/') || id.EndsWith('/') || id.Contains("..", StringComparison.Ordinal))
            return false;
        var seg = id[1..].Split('/');
        if (seg.Length != 8) return false;
        foreach (var s in seg)
            if (s.Length == 0 || s is "." or "..") return false;
        if (!seg[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase)
            || !seg[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)
            || !seg[4].Equals("providers", StringComparison.OrdinalIgnoreCase)
            || !seg[5].Equals("Microsoft.ContainerService", StringComparison.OrdinalIgnoreCase)
            || !seg[6].Equals("managedClusters", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(expectedSubscriptionId)
            && !seg[1].Equals(expectedSubscriptionId.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>
    /// 구독의 AKS 클러스터. 목록에는 CA 인증서가 없어 클러스터마다 listClusterUserCredential(자격 증명을 읽는 POST, 리소스는 바뀌지 않음)로
    /// kubeconfig 를 받는다. 그 호출이 실패한 클러스터는 건너뛰고 Errors 에 "이름: 사유" 로 남기며 ProtectedIds 로 그 클러스터만 지우지 않는다
    /// </summary>
    public async Task<ClusterFetchResult> FetchClustersAsync(CloudProfile p, CancellationToken ct)
    {
        string token;
        try { token = await TokenAsync(p.TenantId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw TokenError(p, ex);
        }

        var sub = $"{Arm}/subscriptions/{Uri.EscapeDataString(p.Name)}";
        List<JsonElement> raw;
        try { raw = await ListAsync($"{sub}/providers/Microsoft.ContainerService/managedClusters?api-version={AksApi}", token, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ContainerService 리소스 공급자를 등록하지 않은 구독 = 클러스터가 없는 구독 (오류 아님)
            if (IsProviderNotRegistered(ex.Message)) return ClusterFetchResult.Empty;
            ForgetTokenOn401(p.TenantId, ex);
            throw;
        }

        var invalidErrors = new List<string>();
        var infos = new List<AksInfo>();
        foreach (var r in raw)
        {
            var info = ParseAks(r);
            if (info.Id.Length == 0 || info.Name.Length == 0)
            {
                invalidErrors.Add(L.F("{0}: 클러스터 ID 또는 이름이 비어 있어 동기화에서 제외했습니다 (삭제 판단 안 함)", info.Name.Length > 0 ? info.Name : info.Id));
                continue;
            }
            infos.Add(info);
        }
        // 목록은 다 읽었으므로 kubeconfig 를 못 받은 클러스터(중지·실패 상태, 권한 없음 등)는 그 클러스터만 보호한다 —
        // 프로필 전체를 부분 실패로 만들면 다른 클러스터의 삭제가 영영 반영되지 않는다
        var skipped = new ConcurrentBag<(string id, string error)>();
        var (items, errors) = await CloudProviders.ParallelCollect(infos, AksParallelism, async a =>
        {
            try
            {
                if (!IsValidAksResourceId(a.Id, p.Name))
                    throw new InvalidOperationException("Azure AKS: invalid resource ID");
                var credUrl = $"{Arm}{a.Id}/listClusterUserCredential?api-version={AksApi}";
                if (!Uri.TryCreate(credUrl, UriKind.Absolute, out var credUri)
                    || !IsTrustedArmUrl(credUrl)
                    || !HasExpectedAksCredentialPath(credUri, a.Id))
                    throw new InvalidOperationException("Azure AKS: untrusted credential URL");
                var cred = await CloudProviders.SendJsonAsync(HttpMethod.Post, credUrl, token, null, ct);
                var yaml = CredentialKubeconfig(cred) ?? throw new InvalidOperationException("listClusterUserCredential returned no kubeconfig");
                return (IEnumerable<CloudCluster>)new[] { BuildAksCluster(a, yaml, p.TenantId) };
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                ForgetTokenOn401(p.TenantId, ex);
                skipped.Add((AksClusterId(a.Id), $"{a.Name}: {CloudProviders.FirstLine(ex.Message)}"));
                return Enumerable.Empty<CloudCluster>();
            }
        }, a => a.Name, ct);
        var skippedList = skipped.OrderBy(s => s.error, StringComparer.Ordinal).ToList();
        errors.AddRange(invalidErrors);
        errors.AddRange(skippedList.Select(s => s.error));
        return new ClusterFetchResult(items.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList(), errors)
        {
            ProtectedIds = skippedList.Select(s => s.id).ToList(),
        };
    }

    /// <summary>AKS 리소스 ID → CloudCluster.Id (ARM ID 는 대소문자 구분이 없어 소문자로)</summary>
    internal static string AksClusterId(string resourceId) => "aks:" + resourceId.ToLowerInvariant();

    /// <summary>credUri 의 경로가 유니코드 리소스 그룹을 포함해도 a.Id/listClusterUserCredential 과 정확히 일치하는지 확인</summary>
    internal static bool HasExpectedAksCredentialPath(Uri credUri, string resourceId)
    {
        var path = credUri.GetComponents(UriComponents.Path, UriFormat.Unescaped);
        if (!path.StartsWith('/')) path = "/" + path;
        return string.Equals(path, $"{resourceId}/listClusterUserCredential", StringComparison.Ordinal);
    }

    /// <summary>managedClusters 목록 한 항목 → 값 (화면 무관)</summary>
    internal static AksInfo ParseAks(JsonElement c)
    {
        var props = c.Obj("properties");
        var fqdn = props.Str("fqdn").Trim();
        if (fqdn.Length == 0) fqdn = props.Str("privateFQDN").Trim();
        var version = props.Str("currentKubernetesVersion");
        if (version.Length == 0) version = props.Str("kubernetesVersion");
        var power = props.Obj("powerState").Str("code");
        var state = power.Equals("Stopped", StringComparison.OrdinalIgnoreCase)
            ? "stopped"
            : CloudCluster.NormalizeState(props.Str("provisioningState"));
        var aadProfile = props.Obj("aadProfile");
        var aad = aadProfile.ValueKind == JsonValueKind.Object;
        var serverAppId = aad ? aadProfile.Str("serverAppID") : null;
        return new AksInfo(c.Str("id"), c.Str("name"), c.Str("location"), fqdn, version, state, aad,
            string.IsNullOrWhiteSpace(serverAppId) ? null : serverAppId);
    }

    /// <summary>listClusterUserCredential 응답의 첫 kubeconfig (base64) 를 YAML 로. 없으면 null</summary>
    internal static string? CredentialKubeconfig(JsonElement resp)
    {
        var value = resp.Arr("kubeconfigs").Select(k => k.Str("value")).FirstOrDefault(v => v.Length > 0);
        if (value == null) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value)); }
        catch (FormatException) { throw new InvalidOperationException("listClusterUserCredential returned an invalid kubeconfig"); }
    }

    /// <summary>
    /// 목록 값 + 받은 kubeconfig → CloudCluster. AAD 클러스터는 server·CA 만 꺼내 kubelogin(azurecli) exec 로 다시 만들고 (비밀값 없음),
    /// 로컬 계정 클러스터는 받은 kubeconfig 의 첫 context 만 남긴다 (클라이언트 인증서 포함 — 앱이 암호화해 저장)
    /// </summary>
    internal static CloudCluster BuildAksCluster(AksInfo a, string kubeconfig, string? tenantId = null)
    {
        var endpoint = a.Fqdn.Length > 0 ? OciProvider.WithHttps(a.Fqdn) : "";
        string yaml, context;
        K8sAuthKind auth;
        if (a.Aad)
        {
            var (server, ca) = ClusterOfKubeconfig(kubeconfig);
            if (string.IsNullOrEmpty(server)) server = endpoint;
            if (string.IsNullOrEmpty(server)) throw new InvalidOperationException("kubeconfig has no server");
            if (!Kubeconfig.IsHttpsServerUrl(server))
                throw new FormatException("AKS kubeconfig server must be an https:// URL");
            if (endpoint.Length == 0 || !K8sSync.SameEndpoint(endpoint, server)) endpoint = server;
            context = a.Name;
            yaml = Kubeconfig.BuildExec(context, server, ca, "kubelogin", KubeloginArgs(tenantId, a.ServerAppId));
            auth = K8sAuthKind.Azure;
        }
        else
        {
            // context 이름은 kubeconfig 에 든 그대로 (AKS 는 보통 클러스터 이름) — kubectl --context 와 맞아야 한다
            var doc = Kubeconfig.Load(kubeconfig);
            var contexts = Kubeconfig.ReadContexts(doc);
            if (contexts.Count == 0) throw new InvalidOperationException("kubeconfig has no context");
            context = contexts[0].Name;
            var server = contexts[0].Server?.Trim() ?? "";
            if (!Kubeconfig.IsHttpsServerUrl(server))
                throw new FormatException("AKS kubeconfig server must be an https:// URL");
            if (Kubeconfig.ClusterTransportRisks(doc, context).Count > 0)
                throw new FormatException("AKS kubeconfig contains disallowed cluster transport options");
            // 원격 AKS kubeconfig(로컬 계정)는 로컬 파일 참조 · exec · auth-provider 를 허용하지 않는다
            if (Kubeconfig.FileReferences(doc, context, null).Count > 0)
                throw new FormatException("AKS kubeconfig contains disallowed file references");
            if (Kubeconfig.ContextAuth(doc, context, null).Command != null || Kubeconfig.AuthProviderOf(doc, context) != null)
                throw new FormatException("AKS kubeconfig contains disallowed exec or auth-provider authentication");
            if (endpoint.Length == 0 || !K8sSync.SameEndpoint(endpoint, server)) endpoint = server;
            // context 수와 관계없이 Extract 를 거친다 (파일 참조 · 경로 검사가 같은 규칙으로 — 하나뿐이라고 원문을 그대로 저장하지 않는다)
            yaml = Kubeconfig.Extract(doc, context, null);
            auth = Kubeconfig.DetectAuth(yaml);
        }
        return new CloudCluster(AksClusterId(a.Id), a.Name, a.Location, endpoint, a.Version, a.State,
            auth, yaml, context);
    }

    /// <summary>
    /// kubelogin get-token 인자 (azurecli 모드). 프로필에 테넌트가 있으면 --tenant-id 로 고정한다 —
    /// 없으면 az 의 기본(현재 구독) 테넌트 토큰을 받아, 동기화(프로필 테넌트로 조회)와 다른 테넌트로 인증된다.
    /// GUID·도메인 형식이 아닌 값은 넣지 않는다 (exec 인자라 셸은 거치지 않지만 옵션처럼 보이는 값 차단)
    /// </summary>
    internal static List<string> KubeloginArgs(string? tenantId, string? serverAppId = null)
    {
        var sidTrimmed = serverAppId?.Trim();
        var sid = !string.IsNullOrEmpty(sidTrimmed) && sidTrimmed.Length == 36 && Guid.TryParseExact(sidTrimmed, "D", out _)
            ? sidTrimmed
            : AksAadServerId;
        var args = new List<string> { "get-token", "--login", "azurecli", "--server-id", sid };
        var t = tenantId?.Trim();
        if (!string.IsNullOrEmpty(t) && IsTenantIdLike(t)) args.AddRange(new[] { "--tenant-id", t });
        return args;
    }

    /// <summary>테넌트 ID(GUID) 또는 도메인(contoso.onmicrosoft.com) 형식인지</summary>
    internal static bool IsTenantIdLike(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (s.Length == 36 && Guid.TryParseExact(s, "D", out _)) return true;
        if (s.Length > 253 || !s.Contains('.')) return false;
        foreach (var label in s.Split('.'))
        {
            if (label.Length is < 1 or > 63) return false;
            if (!char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1])) return false;
            for (var i = 1; i < label.Length - 1; i++)
                if (!char.IsAsciiLetterOrDigit(label[i]) && label[i] != '-') return false;
        }
        return true;
    }

    /// <summary>kubeconfig 의 첫 context(없으면 첫 cluster)가 가리키는 cluster 의 server · certificate-authority-data</summary>
    internal static (string? Server, string? CaData) ClusterOfKubeconfig(string yaml)
    {
        var doc = Kubeconfig.Load(yaml);
        var root = doc.Root;

        static YamlNode? Get(YamlMappingNode m, string key) => Kubeconfig.Get(m, key);
        static string? Str(YamlMappingNode m, string key) => Get(m, key) is YamlScalarNode s && !Kubeconfig.IsPlainYamlNull(s) ? s.Value : null;
        static IEnumerable<YamlMappingNode> Items(YamlMappingNode m, string key) =>
            Get(m, key) is YamlSequenceNode seq ? seq.Children.OfType<YamlMappingNode>() : Enumerable.Empty<YamlMappingNode>();

        var clusters = Items(root, "clusters").ToList();
        var ctxItem = Items(root, "contexts").FirstOrDefault(c => Get(c, "context") is YamlMappingNode);
        var ctx = ctxItem != null ? Get(ctxItem, "context") as YamlMappingNode : null;
        var clusterName = ctx != null ? Str(ctx, "cluster") : null;
        var item = clusters.FirstOrDefault(c => clusterName != null && Str(c, "name") == clusterName) ?? clusters.FirstOrDefault();
        if (item == null || Get(item, "cluster") is not YamlMappingNode cm) return (null, null);
        if (Kubeconfig.ClusterMapTransportRisks(cm).Count > 0)
            throw new FormatException("AKS kubeconfig contains disallowed cluster transport options");
        return (Str(cm, "server")?.Trim(), Str(cm, "certificate-authority-data")?.Trim());
    }

    /// <summary>구독에 리소스 공급자가 등록되지 않았다는 ARM 오류인지 (MissingSubscriptionRegistration)</summary>
    internal static bool IsProviderNotRegistered(string? message) =>
        message != null &&
        (message.Contains("MissingSubscriptionRegistration", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("not registered to use namespace", StringComparison.OrdinalIgnoreCase));
}
