using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 저장 최적화: 클라우드 동기화가 호스트를 실제로 바꿨는지 판정(CloudSyncChange) ·
/// 같은 내용이면 k8s_clusters.json 을 다시 쓰지 않는 K8sStore.ReplaceAll
/// </summary>
[Collection("settings")]
public class SaveDebounceTests
{
    private static CloudInstance Inst(string id, string name = "web", string state = "running", string ip = "10.0.0.1",
        string pub = "", string region = "ap-northeast-2", string purpose = "", string os = "Linux") =>
        new(id, name, purpose, state, region, ip, pub, false, os);

    private static CloudFetchResult R(params CloudInstance[] items) => new(items.ToList(), new List<string>());

    private static bool Changed(CloudProfile p, List<HostEntry> hosts, CloudFetchResult r)
    {
        var before = CloudSyncChange.Snapshot(hosts, p.Id);
        var removedHosts = new List<HostEntry>();
        CloudSync.ApplyResult(p, r, hosts, removedHosts);
        return removedHosts.Count > 0 || !CloudSyncChange.Same(before, CloudSyncChange.Snapshot(hosts, p.Id));
    }

    [Fact]
    public void 처음_추가는_변경_같은_결과_다시_반영은_변경_없음()
    {
        var p = new CloudProfile();
        var hosts = new List<HostEntry>();
        Assert.True(Changed(p, hosts, R(Inst("i-1"), Inst("i-2"))));
        Assert.False(Changed(p, hosts, R(Inst("i-1"), Inst("i-2"))));
        Assert.False(Changed(p, hosts, R(Inst("i-1"), Inst("i-2"))));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("state")]
    [InlineData("ip")]
    [InlineData("public")]
    [InlineData("region")]
    [InlineData("purpose")]
    [InlineData("os")]
    public void 동기화가_갱신하는_필드가_바뀌면_변경(string what)
    {
        var p = new CloudProfile();
        var hosts = new List<HostEntry>();
        Changed(p, hosts, R(Inst("i-1")));
        var next = what switch
        {
            "name" => Inst("i-1", name: "web2"),
            "state" => Inst("i-1", state: "stopped"),
            "ip" => Inst("i-1", ip: "10.0.0.9"),
            "public" => Inst("i-1", pub: "3.3.3.3"),
            "region" => Inst("i-1", region: "us-east-1"),
            "purpose" => Inst("i-1", purpose: "api"),
            _ => Inst("i-1", os: "Ubuntu"),
        };
        Assert.True(Changed(p, hosts, R(next)));
    }

    [Fact]
    public void 서버가_사라져_제거되면_변경_유예_중에는_변경_없음()
    {
        var p = new CloudProfile();
        var hosts = new List<HostEntry>();
        Changed(p, hosts, R(Inst("i-1"), Inst("i-2")));
        // 첫 번째 미확인: 호스트는 남기고 횟수만 올린다 (호스트는 그대로 → 저장 대상은 프로필뿐)
        Assert.False(Changed(p, hosts, R(Inst("i-1"))));
        Assert.Equal(1, p.PendingRemoval);
        // 두 번째 미확인: 제거
        Assert.True(Changed(p, hosts, R(Inst("i-1"))));
        Assert.Single(hosts);
    }

    [Fact]
    public void 다른_프로필의_호스트는_판정에_섞이지_않는다()
    {
        var p = new CloudProfile();
        var other = new CloudProfile();
        var hosts = new List<HostEntry>();
        Changed(p, hosts, R(Inst("i-1")));
        var before = CloudSyncChange.Snapshot(hosts, p.Id);
        Changed(other, hosts, R(Inst("o-1")));
        Assert.True(CloudSyncChange.Same(before, CloudSyncChange.Snapshot(hosts, p.Id)));
    }

    [Fact]
    public void 호스트_수가_같아도_객체가_바뀌면_다르다()
    {
        var p = new CloudProfile();
        var a = new HostEntry { CloudProfileId = p.Id, CloudInstanceId = "i-1", Address = "10.0.0.1" };
        var b = new HostEntry { CloudProfileId = p.Id, CloudInstanceId = "i-1", Address = "10.0.0.1" };
        Assert.False(CloudSyncChange.Same(CloudSyncChange.Snapshot(new[] { a }, p.Id), CloudSyncChange.Snapshot(new[] { b }, p.Id)));
    }

    // ----- K8sStore.ReplaceAll -----

    private static K8sCluster K(string name, string cloudId = "eks:a") =>
        new() { Name = name, Source = K8sSource.Cloud, CloudProfileId = Guid.Parse("11111111-1111-1111-1111-111111111111"), CloudClusterId = cloudId, Kubeconfig = "kc-" + cloudId };

    [Fact]
    public void 내용이_같은_클러스터_목록은_같다고_본다()
    {
        var a = new List<K8sCluster> { K("prod") };
        var b = a.Select(c => c.Clone()).ToList();
        Assert.True(K8sStore.SameContent(a, b));
        b[0].Endpoint = "https://changed";
        Assert.False(K8sStore.SameContent(a, b));
        Assert.False(K8sStore.SameContent(a, new List<K8sCluster>()));
    }

    [Fact]
    public void ReplaceAll_같은_내용이면_저장하지_않고_다르면_저장한다()
    {
        K8sStore.ResetForTests();
        K8sStore.ReplaceAll(new List<K8sCluster>());   // 다른 테스트가 남긴 것이 있어도 빈 목록에서 시작
        try
        {
            var first = new List<K8sCluster> { K("prod") };
            Assert.True(K8sStore.ReplaceAll(first));        // 처음(빈 목록 → 1개)은 저장
            var same = K8sStore.All().Select(c => c.Clone()).ToList();
            Assert.False(K8sStore.ReplaceAll(same));        // 그대로 → 건너뜀
            var changed = K8sStore.All().Select(c => c.Clone()).ToList();
            changed[0].Version = "1.99";
            Assert.True(K8sStore.ReplaceAll(changed));      // 바뀜 → 저장
            Assert.Equal("1.99", K8sStore.All().Single().Version);
        }
        finally
        {
            K8sStore.ReplaceAll(new List<K8sCluster>());
            K8sStore.ResetForTests();
        }
    }
}
