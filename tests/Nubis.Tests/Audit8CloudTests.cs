using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8 — 클라우드: GCP ADC 직접 로드 · Azure VM 매핑(properties 없는 NIC 참조) · 목록 응답 최상위 키 검증 (가짜 값만 사용)</summary>
public class Audit8CloudTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // 리소스 ID 자리표시자(@VM@ 등)를 채워 JSON 으로 — 보간 문자열은 JSON 중괄호와 겹쳐 쓰기 불편하다
    private static JsonElement JF(string json) => J(json
        .Replace("@VM@", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Compute/virtualMachines/vm1")
        .Replace("@NA@", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Network/networkInterfaces/nic-a")
        .Replace("@NB@", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Network/networkInterfaces/nic-b")
        .Replace("@PIP@", "/subscriptions/s/resourceGroups/rg/providers/Microsoft.Network/publicIPAddresses/pip1"));

    // 실제 값이 아닌 자리표시자로 만든 authorized_user ADC
    private const string FakeAdc = """
        {"type":"authorized_user","client_id":"fake.apps.googleusercontent.com","client_secret":"fake-secret","refresh_token":"fake-refresh","quota_project_id":"fake-proj"}
        """;

    [Fact]
    public async Task GcpLoadCredential_MissingFile_ThrowsInvalidOperation()
    {
        var path = Path.Combine(Path.GetTempPath(), "nubis-adc-missing-" + Guid.NewGuid().ToString("N") + ".json");
        await Assert.ThrowsAsync<InvalidOperationException>(() => GcpProvider.LoadCredentialAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task GcpLoadCredential_FailureIsNotCached_LoginLaterIsPickedUp()
    {
        // 정적 캐시(GetApplicationDefaultAsync)였다면 첫 실패가 프로세스 수명 동안 남아 두 번째도 실패한다
        var path = Path.Combine(Path.GetTempPath(), "nubis-adc-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => GcpProvider.LoadCredentialAsync(path, CancellationToken.None));
            File.WriteAllText(path, FakeAdc);
            var cred = await GcpProvider.LoadCredentialAsync(path, CancellationToken.None);
            Assert.Equal("fake-proj", cred.QuotaProject);

            // 다른 계정으로 다시 로그인 — 같은 프로세스에서 새 파일 내용이 반영된다
            File.WriteAllText(path, FakeAdc.Replace("fake-proj", "other-proj"));
            var again = await GcpProvider.LoadCredentialAsync(path, CancellationToken.None);
            Assert.Equal("other-proj", again.QuotaProject);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public async Task GcpLoadCredential_BrokenJson_ThrowsInvalidOperation()
    {
        var path = Path.Combine(Path.GetTempPath(), "nubis-adc-bad-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ not json");
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => GcpProvider.LoadCredentialAsync(path, CancellationToken.None));
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void GcpRequireItems_MissingOrNotObject_Throws_EmptyScopesOk()
    {
        Assert.Throws<InvalidOperationException>(() => GcpProvider.RequireItems(J("{}")));
        Assert.Throws<InvalidOperationException>(() => GcpProvider.RequireItems(J("""{"items":[]}""")));
        Assert.Throws<InvalidOperationException>(() => GcpProvider.RequireItems(J("[]")));
        var items = GcpProvider.RequireItems(J("""{"items":{"zones/a":{"warning":{"code":"NO_RESULTS_ON_PAGE"}}}}"""));
        Assert.Equal(JsonValueKind.Object, items.ValueKind);
    }

    [Fact]
    public void AzureRequireValue_MissingThrows_EmptyArrayOk()
    {
        Assert.Throws<InvalidOperationException>(() => AzureProvider.RequireValue(J("{}")));
        Assert.Throws<InvalidOperationException>(() => AzureProvider.RequireValue(J("""{"value":{}}""")));
        Assert.Throws<InvalidOperationException>(() => AzureProvider.RequireValue(J("""{"error":{"code":"x"}}""")));
        Assert.Empty(AzureProvider.RequireValue(J("""{"value":[]}""")));
        Assert.Single(AzureProvider.RequireValue(J("""{"value":[{"id":"a"}]}""")));
    }

    [Fact]
    public void AzureBuildInstances_NicRefWithoutProperties_DoesNotFailWholeSubscription()
    {
        // 첫 NIC 참조에는 properties 가 없고 두 번째는 primary — 예전에는 default(JsonElement).TryGetProperty 로 예외
        var vm = JF("""
            {"id":"@VM@","name":"vm1","location":"koreacentral","tags":{"Name":"web01:frontend"},
             "properties":{"vmId":"guid-1","storageProfile":{"osDisk":{"osType":"Linux"},"imageReference":{"offer":"UbuntuServer","sku":"22_04"}},
               "networkProfile":{"networkInterfaces":[{"id":"@NA@"},{"id":"@NB@","properties":{"primary":true}}]}}}
            """);
        var status = JF("""{"id":"@VM@","properties":{"instanceView":{"statuses":[{"code":"ProvisioningState/succeeded"},{"code":"PowerState/running"}]}}}""");
        var nicAJson = JF("""{"id":"@NA@","properties":{"ipConfigurations":[{"properties":{"privateIPAddress":"10.0.0.4","primary":true}}]}}""");
        // properties 자체가 없는 IP 구성 · properties 없는 NIC 도 건너뛴다
        var nicBJson = JF("""
            {"id":"@NB@","properties":{"ipConfigurations":[{},{"properties":{"privateIPAddress":"10.0.0.5","primary":true,"publicIPAddress":{"id":"@PIP@"}}}]}}
            """);
        var nicNoProps = J("""{"id":"/subscriptions/s/nic-none"}""");
        var pip = JF("""{"id":"@PIP@","properties":{"ipAddress":"20.1.2.3"}}""");

        var list = AzureProvider.BuildInstances(new[] { vm }, new[] { status }, new[] { nicAJson, nicBJson, nicNoProps }, new[] { pip, pip });

        var inst = Assert.Single(list);
        Assert.Equal("web01", inst.Name);
        Assert.Equal("frontend", inst.Purpose);
        Assert.Equal("running", inst.State);
        Assert.Equal("10.0.0.5", inst.PrivateIp);
        Assert.Equal("20.1.2.3", inst.PublicIp);
        Assert.False(inst.IsWindows);
        Assert.Equal("UbuntuServer 22_04", inst.Os);
    }

    [Fact]
    public void AzureBuildInstances_VmWithoutProperties_StillListed()
    {
        var vm = J("""{"id":"/subscriptions/s/vm2","name":"vm2","location":"eastus"}""");
        var inst = Assert.Single(AzureProvider.BuildInstances(new[] { vm }, Array.Empty<JsonElement>(), Array.Empty<JsonElement>(), Array.Empty<JsonElement>()));
        Assert.Equal("vm2", inst.Name);
        Assert.Equal("unknown", inst.State);
        Assert.Equal("", inst.PrivateIp);
    }
}
