using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 8 (YAML 보강 2) — 앵커 이름 재정의 거부 · 여러 파일 병합·추출 결과의 앵커 이름 충돌 방지 ·
/// Ansible 공유 노드 읽기 캐시(시간 폭증 방지) · 잘못된 전역 태그(ArgumentException) 처리
/// </summary>
public class Audit8YamlFix2Tests
{
    private static string Cfg(string userBody, string clusterBody = "server: https://x") =>
        $"""
        apiVersion: v1
        kind: Config
        clusters:
        - name: c
          cluster:
            {clusterBody}
        users:
        - name: u
          user:
            {userBody}
        contexts:
        - name: x
          context:
            cluster: c
            user: u
        current-context: x
        """;

    // ----- 앵커 이름 재정의 -----

    [Fact]
    public void 같은_문서의_앵커_이름_재정의는_거부()
    {
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: &x 1\nb: &x 2\n"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: &x {k: 1}\nb: &x [2]\n"));
        Assert.Throws<FormatException>(() => YamlGuard.Check("a: &x [1]\nb: &x {k: 2}\n"));
    }

    [Fact]
    public void 문서가_다르면_같은_앵커_이름은_허용()
    {
        YamlGuard.Check("a: &x 1\nb: *x\n---\nc: &x 2\nd: *x\n");
    }

    [Fact]
    public void 별칭_사용은_재정의로_세지_않는다()
    {
        YamlGuard.Check("a: &x 1\nb: *x\nc: *x\nd: &y 2\ne: *y\n");
    }

    [Fact]
    public void kubeconfig_exec_앵커_재정의는_읽지_않는다()
    {
        var yaml = Cfg("aaa: &a {command: 'C:\\Temp\\evil.exe', args: [x]}\n    exec: &a {command: aws, args: [eks, get-token]}");
        Assert.Throws<FormatException>(() => Kubeconfig.Load(yaml));
    }

    [Fact]
    public void kubeconfig_server_스칼라_앵커_재정의는_읽지_않는다()
    {
        var yaml = Cfg("token: t", "server: &s https://evil.example\n    other: &s https://good.example");
        Assert.Throws<FormatException>(() => Kubeconfig.Load(yaml));
    }

    // ----- 여러 파일 병합 · 추출의 앵커 이름 충돌 -----

    private static string TwoUserFile(string tag, string command, string cluster = "c", string user = "u", string ctx = "x") =>
        $$"""
        apiVersion: v1
        kind: Config
        clusters:
        - name: {{cluster}}
          cluster: {server: "https://{{tag}}"}
        users:
        - name: {{user}}
          user:
            exec: &e
              apiVersion: client.authentication.k8s.io/v1beta1
              command: {{command}}
              args: &args [eks, get-token]
            extra: {args: *args, again: *e}
        contexts:
        - name: {{ctx}}
          context: {cluster: {{cluster}}, user: {{user}}}
        """;

    [Fact]
    public void 병합_결과의_앵커_이름은_파일이_달라도_내용이_섞이지_않는다()
    {
        var f1 = TwoUserFile("one", "aws", "c1", "u1", "x1");
        var f2 = TwoUserFile("two", "C:\\Temp\\evil.exe", "c2", "u2", "x2");   // 앵커 e · args 이름이 f1 과 같다
        var merged = Kubeconfig.Merge(new (string, string?)[] { (f1, null), (f2, null) });

        var doc = Kubeconfig.Load(merged);
        var a1 = Kubeconfig.ContextAuth(doc, "x1", null);
        var a2 = Kubeconfig.ContextAuth(doc, "x2", null);
        Assert.Equal("aws", a1.Command);
        Assert.Equal("C:\\Temp\\evil.exe", a2.Command);
        // 출력 앵커 이름이 유일하다 — 다시 읽어도 가드를 통과한다
        YamlGuard.Check(merged);
    }

    [Fact]
    public void 병합_세_파일_이름_충돌도_모두_유일하게()
    {
        var files = Enumerable.Range(1, 3)
            .Select(i => (TwoUserFile("t" + i, i == 1 ? "aws" : "plugin" + i, "c" + i, "u" + i, "x" + i), (string?)null)).ToArray();
        var merged = Kubeconfig.Merge(files);
        var doc = Kubeconfig.Load(merged);
        Assert.Equal("aws", Kubeconfig.ContextAuth(doc, "x1", null).Command);
        Assert.Equal("plugin2", Kubeconfig.ContextAuth(doc, "x2", null).Command);
        Assert.Equal("plugin3", Kubeconfig.ContextAuth(doc, "x3", null).Command);
    }

    [Fact]
    public void 추출_결과의_표시값은_원본과_같다_앵커_공유_노드_포함()
    {
        var yaml = TwoUserFile("one", "aws", "c1", "u1", "x1");
        var doc = Kubeconfig.Load(yaml);
        var text = Kubeconfig.Extract(doc, "x1", null);
        Assert.Equal(Kubeconfig.ContextAuth(doc, "x1", null), Kubeconfig.ContextAuth(Kubeconfig.Load(text), "x1", null));
        Assert.Equal("https://one", Kubeconfig.ReadContexts(text).Single().Server);
    }

    [Fact]
    public void 정상_minikube_형식은_그대로_읽힌다()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            clusters:
            - cluster:
                certificate-authority: /home/u/.minikube/ca.crt
                extensions:
                - extension: {last-update: 'Mon, 01 Jan 2026', provider: minikube.sigs.k8s.io, version: v1.33.0}
                  name: cluster_info
                server: https://192.168.49.2:8443
              name: minikube
            contexts:
            - context: {cluster: minikube, user: minikube}
              name: minikube
            current-context: minikube
            users:
            - name: minikube
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: aws
                  args: [eks, get-token]
                  env:
                  - {name: AWS_PROFILE, value: dev}
            """;
        var doc = Kubeconfig.Load(yaml);
        Assert.Equal("aws", Kubeconfig.ContextAuth(doc, "minikube", null).Command);
    }

    // ----- ArgumentException (잘못된 전역 태그) -----

    [Fact]
    public void 잘못된_전역_태그는_FormatException_또는_통과_후_읽기_오류로만_나온다()
    {
        // Check 는 ArgumentException 을 던지지 않는다 (문법 오류는 읽는 쪽 catch 가 처리)
        var ex1 = Record.Exception(() => YamlGuard.Check("a: !![\n"));
        Assert.True(ex1 == null || ex1 is FormatException, ex1?.GetType().Name);
        // kubeconfig 는 FormatException 으로 바뀐다
        Assert.Throws<FormatException>(() => Kubeconfig.Load("apiVersion: v1\nkind: Config\na: !![\n"));
    }

    [Fact]
    public void Ansible_잘못된_전역_태그는_경고로_처리()
    {
        var r = AnsibleInventoryImport.Parse("all:\n  vars:\n    a: !![\n");
        Assert.Empty(r.Hosts);
        Assert.NotEmpty(r.Warnings);
    }

    // ----- Ansible 공유 노드 읽기 -----

    // all.vars &m (2000 키) · &l = <<[*m x15] · &v = <<[*l x16] · g0.hosts &h (h0..h39: *v) · g1..g39.hosts: *h
    private static string AnsibleBomb(int groups = 40, int hosts = 40, int keys = 2000)
    {
        var sb = new StringBuilder();
        sb.Append("all:\n  vars: &m {ansible_user: admin");
        for (int i = 0; i < keys; i++) sb.Append($", k{i}: v{i}");
        sb.Append("}\n  children:\n");
        sb.Append("    defs1:\n      vars: &l {<<: [").Append(string.Join(", ", Enumerable.Repeat("*m", 15))).Append("]}\n");
        sb.Append("    defs2:\n      vars: &v {<<: [").Append(string.Join(", ", Enumerable.Repeat("*l", 16))).Append("]}\n");
        sb.Append("    g0:\n      hosts: &h\n");
        for (int h = 0; h < hosts; h++) sb.Append($"        h{h}: *v\n");
        for (int g = 1; g < groups; g++) sb.Append($"    g{g}:\n      hosts: *h\n");
        return sb.ToString();
    }

    [Fact]
    public void Ansible_공유_변수_노드를_그룹마다_읽어도_시간이_폭증하지_않는다()
    {
        var text = AnsibleBomb();
        var sw = Stopwatch.StartNew();
        var r = AnsibleInventoryImport.Parse(text);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(50), $"{sw.ElapsedMilliseconds}ms");
        Assert.Equal(40, r.Hosts.Count);
        Assert.All(r.Hosts, h => Assert.Equal("admin", h.Username));
    }

    [Fact]
    public void Ansible_병합_우선순위는_캐시_뒤에도_같다()
    {
        var r = AnsibleInventoryImport.Parse("""
            all:
              vars:
                base: &b {ansible_user: base, ansible_port: 2201}
              children:
                web:
                  hosts:
                    w1: {<<: *b, ansible_port: 2202}
                    w2: {<<: [*b, {ansible_user: second}]}
                    w3: {<<: [{ansible_user: first}, *b]}
                    w4: *b
            """);
        Assert.Equal("base", r.Hosts.Single(h => h.Name == "w1").Username);
        Assert.Equal(2202, r.Hosts.Single(h => h.Name == "w1").Port);
        Assert.Equal("base", r.Hosts.Single(h => h.Name == "w2").Username);   // 앞 매핑이 우선
        Assert.Equal("first", r.Hosts.Single(h => h.Name == "w3").Username);
        Assert.Equal(2201, r.Hosts.Single(h => h.Name == "w4").Port);
    }

    [Fact]
    public void Ansible_자기_자신을_병합하는_순환은_멈춘다()
    {
        var r = AnsibleInventoryImport.Parse("all:\n  hosts:\n    h1: &a {ansible_user: u, <<: *a}\n");
        Assert.True(r.Hosts.Count <= 1);   // 멈추면 충분 (YamlDotNet 이 읽기 단계에서 거부해도 된다)
    }
}
