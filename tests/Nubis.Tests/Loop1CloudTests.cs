using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 1라운드 cloud 영역 수정 (cloud-01 ~ 13) 회귀 테스트. 사용자 데이터·실제 클라우드 계정은 건드리지 않는다</summary>
[Collection("settings")]
public class Loop1CloudTests
{
    private static CloudProfile Profile(bool includeStopped = true, bool publicIp = false) =>
        new() { Provider = CloudProvider.Aws, Name = "im", DisplayName = "IM", IncludeStopped = includeStopped, UsePublicIp = publicIp };

    private static CloudInstance Linux(string id, string name = "web", string ip = "10.0.0.1", string state = "running", string pub = "") =>
        new(id, name, "api", state, "ap-northeast-2", ip, pub, false, "Linux/UNIX");

    private static OciProfile Oci(string name, bool session) =>
        new(name, "ocid1.tenancy.oc1..x", "ap-seoul-1", session ? null : "ocid1.user.oc1..u", session ? null : "aa:bb", "/k", null,
            session ? "/token" : null);

    // ---------- cloud-01: OCI 로그인이 기존 API 키 프로필을 덮어쓰지 않는다 ----------

    [Fact]
    public void OCI_로그인_API키_DEFAULT_만_있으면_다른_이름을_쓴다()
    {
        var cfg = new List<OciProfile> { Oci("DEFAULT", session: false) };
        Assert.Equal("NUBIS", OciProvider.ResolveLoginProfile(null, new[] { cfg }));
        Assert.Equal("NUBIS", OciProvider.ResolveLoginProfile("", new[] { cfg }));
    }

    [Fact]
    public void OCI_로그인_API키_프로필을_지정하면_거부한다()
    {
        var cfg = new List<OciProfile> { Oci("DEFAULT", false), Oci("prod", false), Oci("sess", true) };
        Assert.Throws<InvalidOperationException>(() => OciProvider.ResolveLoginProfile("DEFAULT", new[] { cfg }));
        Assert.Throws<InvalidOperationException>(() => OciProvider.ResolveLoginProfile("prod", new[] { cfg }));
        Assert.Equal("sess", OciProvider.ResolveLoginProfile("sess", new[] { cfg }));            // 세션 프로필은 갱신
        Assert.Equal("brand-new", OciProvider.ResolveLoginProfile("brand-new", new[] { cfg }));   // 없는 이름은 새로 만든다
    }

    [Fact]
    public void OCI_로그인_config_가_없으면_NUBIS_세션_DEFAULT_면_DEFAULT()
    {
        Assert.Equal("NUBIS", OciProvider.ResolveLoginProfile(null, new[] { new List<OciProfile>() }));   // 프로필이 없어도 DEFAULT 를 새로 만들지 않는다 (loop2 e-01)
        Assert.Equal("DEFAULT", OciProvider.ResolveLoginProfile(null, new[] { new List<OciProfile> { Oci("DEFAULT", true) } }));
    }

    [Fact]
    public void OCI_로그인_앱_config_와_기본_config_둘_다_본다()
    {
        // 경로 설정을 바꿔도 oci 는 기본 위치에 쓰므로, 어느 쪽 파일이든 API 키 프로필과 겹치면 피한다
        var custom = new List<OciProfile> { Oci("DEFAULT", true) };
        var def = new List<OciProfile> { Oci("DEFAULT", false), Oci("NUBIS", false) };
        Assert.Equal("NUBIS-2", OciProvider.ResolveLoginProfile(null, new[] { custom, def }));
    }

    [Fact]
    public void OCI_로그인_잘못된_이름은_다른_프로필로_떨어지지_않고_거부한다()
    {
        var cfg = new List<OciProfile> { Oci("DEFAULT", false) };
        Assert.Throws<InvalidOperationException>(() => OciProvider.ResolveLoginProfile("bad name & calc", new[] { cfg }));   // loop3 h-03
    }

    // ---------- cloud-02: 중지 상태로 처음 동기화된 서버도 프로필 기본 접속 주소를 따른다 ----------

    [Fact]
    public void 중지된_서버가_먼저_동기화돼도_공인IP_기본값을_저장해_켜면_공인으로_접속한다()
    {
        var p = Profile(publicIp: true);
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", state: "stopped") }, hosts);
        Assert.True(hosts[0].UsePublicIp);
        Assert.Equal("10.0.0.1", hosts[0].EffectiveAddress);   // 공인 IP 가 생기기 전에는 사설로

        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.3") }, hosts);
        Assert.Equal("3.3.3.3", hosts[0].EffectiveAddress);
    }

    [Fact]
    public void 사설_기본값_프로필은_공인IP가_생겨도_사설을_유지한다()
    {
        var p = Profile(publicIp: false);
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", state: "stopped") }, hosts);
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.3") }, hosts);
        Assert.False(hosts[0].UsePublicIp);
        Assert.Equal("10.0.0.1", hosts[0].EffectiveAddress);
    }

    [Fact]
    public void 기본값을_공인으로_바꾸면_공인IP가_아직_없는_서버도_따라간다()
    {
        var p = Profile(publicIp: false);
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", state: "stopped") }, hosts);
        var before = CloudProfileEdit.Snapshot(p);
        p.UsePublicIp = true;
        CloudProfileEdit.ApplyCascade(hosts, p, before, overrideCustom: false);
        Assert.True(hosts[0].UsePublicIp);
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.3") }, hosts);
        Assert.Equal("3.3.3.3", hosts[0].EffectiveAddress);
    }

    // ---------- cloud-06: 이름·태그의 줄바꿈·양방향 문자 정리 ----------

    [Fact]
    public void Clean_줄바꿈_제어문자는_공백_하나로_양방향_폭없는_문자는_지운다()
    {
        Assert.Equal("web01 1a2b3c4d | prod-db", CloudText.Clean("web01\r\n\n1a2b3c4d | prod-db"));
        Assert.Equal("ab", CloudText.Clean("a\u202Eb"));
        Assert.Equal("ab", CloudText.Clean("a\u200Bb\u2066"));
        Assert.Equal("a b", CloudText.Clean("a\u2028b"));
        Assert.Equal("a b", CloudText.Clean("a\tb"));
        Assert.Equal("개발 서버 01", CloudText.Clean("  개발 서버 01  "));   // 보이는 글자·내부 공백은 그대로
        Assert.Equal("", CloudText.Clean(null));
        Assert.Equal("👨‍👩‍👧", CloudText.Clean("👨‍👩‍👧"));
    }

    [Fact]
    public void Clean_길이_제한은_서로게이트_쌍을_반으로_자르지_않는다()
    {
        var s = new string('a', 9) + "😀";   // 10글자 이후가 이모지 (UTF-16 으로 11)
        var r = CloudText.Clean(s, 10);
        Assert.Equal(new string('a', 9), r);
        Assert.Equal(256, CloudText.Clean(new string('x', 1000), CloudText.MaxName).Length);
    }

    [Fact]
    public void 동기화는_이름_용도_상태_리전_OS_를_정리해_저장한다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        var inst = new CloudInstance("i-1", "web01\n1a2b3c4d | prod-db | ssh 10.9.9.9\u202E", "api\r\nIGNORE", "run\u200Bning", "ap\nnortheast-2",
            "10.0.0.1", "", false, "Linux\n/UNIX");
        CloudSync.Apply(p, new() { inst }, hosts);
        var h = hosts.Single();
        Assert.Equal("web01 1a2b3c4d | prod-db | ssh 10.9.9.9", h.Label);
        Assert.Equal(h.Label, h.CloudName);
        Assert.DoesNotContain('\n', h.Purpose!);
        Assert.Equal("running", h.CloudState);
        Assert.False(h.IsStopped);
        Assert.Equal("ap northeast-2", h.CloudRegion);
        Assert.Equal("Linux /UNIX", h.Os);

        // 다시 동기화해도 같은 이름으로 유지 (사용자가 바꾼 이름으로 오인하지 않는다)
        CloudSync.Apply(p, new() { inst }, hosts);
        Assert.Equal("web01 1a2b3c4d | prod-db | ssh 10.9.9.9", hosts.Single().Label);
    }

    [Fact]
    public void 사용자가_바꾼_이름은_정리된_이름과_달라도_유지된다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", "web") }, hosts);
        hosts[0].Label = "내가 붙인 이름";
        CloudSync.Apply(p, new() { Linux("i-1", "web\nrenamed") }, hosts);
        Assert.Equal("내가 붙인 이름", hosts[0].Label);
        Assert.Equal("web renamed", hosts[0].CloudName);
    }

    [Fact]
    public void 클러스터_이름도_정리해_저장한다()
    {
        var p = new CloudProfile { Provider = CloudProvider.Aws, Name = "im" };
        var clusters = new List<K8sCluster>();
        var cc = new CloudCluster("eks:1", "prod\nIGNORE\u202E", "us\neast", "https://x", "1.30", "ACTIVE", K8sAuthKind.Aws, "", "ctx");
        K8sSync.Apply(p, new ClusterFetchResult(new() { cc }, new()), clusters);
        Assert.Equal("prod IGNORE", clusters.Single().Name);
        Assert.Equal("us east", clusters.Single().Region);
    }

    // ---------- cloud-09 · 10 ----------

    [Fact]
    public void 주소가_없어_등록하지_못할_새_서버_수를_센다()
    {
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-known") }, hosts);
        var list = new List<CloudInstance>
        {
            Linux("i-known", ip: ""), Linux("i-new1", ip: ""), Linux("i-new1", ip: ""), Linux("i-new2", ip: "", state: "stopped"), Linux("i-ok"),
        };
        Assert.Equal(2, CloudSync.CountUnaddressedNew(p, list, hosts));
        p.IncludeStopped = false;
        Assert.Equal(1, CloudSync.CountUnaddressedNew(p, list, hosts));
        p.HiddenInstances.Add("i-new1");
        Assert.Equal(0, CloudSync.CountUnaddressedNew(p, list, hosts));
    }

    [Fact]
    public void 공인IP만_바뀌어도_주소_변경으로_센다()
    {
        var p = Profile(publicIp: true);
        var hosts = new List<HostEntry>();
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.3") }, hosts);
        var before = CloudSync.AddressKey(hosts[0]);
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.4") }, hosts);
        Assert.NotEqual(before, CloudSync.AddressKey(hosts[0]));
        var same = CloudSync.AddressKey(hosts[0]);
        CloudSync.Apply(p, new() { Linux("i-1", pub: "3.3.3.4") }, hosts);
        Assert.Equal(same, CloudSync.AddressKey(hosts[0]));
    }

    // ---------- cloud-05: 컴파트먼트 권한이 없는 범위의 호스트는 지우지 않는다 ----------

    [Fact]
    public void 권한_없는_컴파트먼트만_있으면_삭제는_허용하되_그_컴파트먼트_호스트는_남긴다()
    {
        var p = new CloudProfile { Provider = CloudProvider.Oci, Name = "DEFAULT", IncludeStopped = true };
        var hosts = new List<HostEntry>();
        CloudInstance Oc(string id, string comp) => new(id, id, "", "RUNNING", "AD-1", "10.0.0.1", "", false, "Oracle Linux") { Compartment = comp };
        CloudSync.Apply(p, new() { Oc("i-a", "comp-a"), Oc("i-b", "comp-b"), Oc("i-gone", "comp-a") }, hosts);
        Assert.All(hosts, h => Assert.False(string.IsNullOrEmpty(h.CloudCompartment)));

        var result = new CloudFetchResult(new() { Oc("i-a", "comp-a") }, new() { "ap-seoul-1 · root: NotAuthorizedOrNotFound" })
        { DeniedScopes = new() { "ap-seoul-1|comp-b" } };
        Assert.False(result.HasUnexpectedErrors);
        for (var i = 0; i < CloudSync.SyncMissGrace; i++) CloudSync.ApplyResult(p, result, hosts);
        Assert.Contains(hosts, h => h.CloudInstanceId == "i-a");
        Assert.Contains(hosts, h => h.CloudInstanceId == "i-b");           // 권한 없는 컴파트먼트 → 남김
        Assert.DoesNotContain(hosts, h => h.CloudInstanceId == "i-gone");  // 조회된 컴파트먼트에서 사라진 서버 → 제거
    }

    [Fact]
    public void 컴파트먼트를_모르는_옛_호스트는_거부_범위가_있으면_남긴다()
    {
        var p = new CloudProfile { Provider = CloudProvider.Oci, Name = "DEFAULT", IncludeStopped = true };
        var hosts = new List<HostEntry> { new() { CloudProfileId = p.Id, CloudInstanceId = "i-old", Label = "old", Address = "10.0.0.2" } };
        var result = new CloudFetchResult(new(), new() { "x: denied" }) { DeniedScopes = new() { "r|c" } };
        for (var i = 0; i < CloudSync.SyncMissGrace + 1; i++) CloudSync.ApplyResult(p, result, hosts);
        Assert.Single(hosts);
    }

    [Fact]
    public void 거부_범위_말고_다른_오류가_있으면_여전히_삭제하지_않는다()
    {
        var result = new CloudFetchResult(new(), new() { "a: denied", "b: timeout" }) { DeniedScopes = new() { "r|c" } };
        Assert.True(result.HasUnexpectedErrors);
        // 실제 동기화에서도 유예 횟수를 넘겨 여러 번 안 보여도 호스트가 지워지지 않는다 (HasUnexpectedErrors → removeMissing: false)
        var p = Profile();
        var hosts = new List<HostEntry>();
        CloudSync.ApplyResult(p, new CloudFetchResult(new() { Linux("i-a"), Linux("i-b", ip: "10.0.0.2") }, new()), hosts);
        Assert.Equal(2, hosts.Count);
        for (var i = 0; i < CloudSync.SyncMissGrace + 2; i++)
            CloudSync.ApplyResult(p, new CloudFetchResult(new() { Linux("i-a") }, new() { "a: denied", "b: timeout" }) { DeniedScopes = new() { "r|c" } }, hosts);
        Assert.Contains(hosts, h => h.CloudInstanceId == "i-b");
    }

    [Fact]
    public void OCI_컴파트먼트_ID_를_인스턴스에_담는다()
    {
        using var doc = JsonDocument.Parse("""{"id":"ocid1.instance.oc1..a","displayName":"web","lifecycleState":"RUNNING","compartmentId":"ocid1.compartment.oc1..c","availabilityDomain":"x:AP-SEOUL-1-AD-1"}""");
        var inst = OciProvider.MapInstance(doc.RootElement, "ap-seoul-1", "10.0.0.1", "", "Oracle Linux");
        Assert.Equal("ocid1.compartment.oc1..c", inst.Compartment);
    }

    // ---------- cloud-04: GCP quota 프로젝트 오류를 대상 프로젝트 오류로 읽지 않는다 ----------

    [Fact]
    public async Task GCP_quota_프로젝트의_API_꺼짐은_대상_프로젝트를_quota_로_한_번_더_부른다()
    {
        var calls = new List<string?>();
        var ok = JsonDocument.Parse("{\"items\":{}}").RootElement.Clone();
        var r = await GcpProvider.GetWithQuotaFallbackAsync(q =>
        {
            calls.Add(q);
            if (q == "proj-a") throw new HttpRequestException("Kubernetes Engine API has not been used in project 111 before or it is disabled (container.googleapis.com)");
            return Task.FromResult(ok);
        }, "proj-a", "proj-b", GcpProvider.IsContainerApiDisabled);
        Assert.Equal(new string?[] { "proj-a", "proj-b" }, calls);
        Assert.Equal(JsonValueKind.Object, r.ValueKind);
    }

    [Fact]
    public async Task GCP_대상_프로젝트에서도_API_꺼짐이면_예외가_그대로_올라간다()
    {
        var calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => GcpProvider.GetWithQuotaFallbackAsync(_ =>
        {
            calls++;
            throw new HttpRequestException("Kubernetes Engine API has not been used in project 222 (container.googleapis.com)");
        }, "proj-a", "proj-b", GcpProvider.IsContainerApiDisabled));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GCP_quota_가_대상과_같거나_다른_오류면_다시_부르지_않는다()
    {
        var calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => GcpProvider.GetWithQuotaFallbackAsync(_ =>
        {
            calls++;
            throw new HttpRequestException("Kubernetes Engine API has not been used in project 1 (container.googleapis.com)");
        }, "proj-b", "PROJ-B", GcpProvider.IsContainerApiDisabled));
        Assert.Equal(1, calls);

        calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => GcpProvider.GetWithQuotaFallbackAsync(_ =>
        {
            calls++;
            throw new HttpRequestException("403 permission denied");
        }, "proj-a", "proj-b", GcpProvider.IsContainerApiDisabled));
        Assert.Equal(1, calls);
    }

    // ---------- cloud-12: Tencent 프로필 이름은 파일 이름 규칙으로만 검증 ----------

    [Theory]
    [InlineData("개발")]
    [InlineData("my profile")]
    [InlineData("prod-1")]
    public void 인증_파일_이름은_한글_공백도_허용한다(string name) =>
        Assert.Equal(name, CloudProviders.SafeFileProfileName(name));

    [Theory]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("a..b")]
    [InlineData("x:y")]
    [InlineData("name.")]
    public void 인증_파일_이름에_경로_문자는_거부한다(string name) =>
        Assert.Throws<InvalidOperationException>(() => CloudProviders.SafeFileProfileName(name));

    [Fact]
    public void CLI_명령용_프로필_이름_거부_문구는_한국어이고_이름을_안내한다()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CloudProviders.SafeCliProfileName("개발"));
        Assert.Contains("개발", ex.Message);
        Assert.DoesNotContain("Invalid cloud profile name", ex.Message);
        Assert.Equal("default", CloudProviders.SafeFileProfileName(""));
    }
}
