using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 8차 전수 검수(SSH): 키 암호 ≠ 로그인 비밀번호 · 점프 터널·포워딩 리스너 닫기 경합 · 일괄 실행 같은 계정 묶음 ·
/// 비영어 OTP·새 비밀번호 질문 · 형제 주소 호스트키 형식 · 탭 연결 폴백 계정 · 공인 IP 우선 · 인증 시도 횟수 초과 분류.
/// known_hosts.json 을 쓰므로 병렬 실행하지 않는 collection 에서
/// </summary>
[Collection("settings")]
public class Audit8SshTests
{
    private static HostKeyEventArgs HostKey(string pem, string alg = "rsa-sha2-512")
    {
        var pk = new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(pem)));
        return new HostKeyEventArgs((KeyHostAlgorithm)pk.HostKeyAlgorithms.First(a => a.Name == alg));
    }

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}.test";

    private static string[] Methods(ConnectionInfo ci) => ci.AuthenticationMethods.Select(m => m.Name).ToArray();

    // ----- 1. 키 암호로 쓴 로그인 비밀번호는 서버에 보내지 않는다 -----

    [Fact]
    public void 비밀번호로_키_암호를_풀었으면_비대화형은_키만_시도한다()
    {
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted };
        Assert.Equal(["publickey"], Methods(SshAuth.Build(host, "u", TestKeys.Passphrase)));
    }

    [Fact]
    public void 비밀번호로_키_암호를_풀었으면_대화형은_서버가_묻는_것만_사용자에게_묻는다()
    {
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted };
        var ci = SshAuth.Build(host, "u", TestKeys.Passphrase, prompter: new AuthPrompter(_ => null));
        Assert.Equal(["publickey", "keyboard-interactive"], Methods(ci));   // password 방식은 없다
    }

    [Fact]
    public void 키_암호를_따로_저장했으면_비밀번호는_그대로_서버용이다()
    {
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted, KeyPassphrase = TestKeys.Passphrase };
        Assert.Equal(["publickey", "keyboard-interactive", "password"], Methods(SshAuth.Build(host, "u", "server-pw")));
    }

    [Fact]
    public void 암호가_없는_키는_비밀번호를_키_암호로_쓰지_않으므로_비밀번호도_그대로다()
    {
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.Rsa };
        Assert.Equal(["publickey", "keyboard-interactive", "password"], Methods(SshAuth.Build(host, "u", "server-pw")));
    }

    // ----- 2. 리스너 조기 Dispose 경합 -----

    private static readonly FieldInfo Listener = typeof(ForwardedPortLocal).GetField("_listener", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StartAccept = typeof(ForwardedPortLocal).GetMethod("StartAccept", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static object Status(string name) => JumpTunnel.StatusField!.FieldType.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;

    /// <summary>세션 없이 "Started + 리스너 소켓 있음" 상태의 포트를 만든다 (SSH 연결 없이 경합 조건만 재현)</summary>
    private static (ForwardedPortLocal Port, Socket Sock) StartedPort()
    {
        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        sock.Listen(1);
        var port = new ForwardedPortLocal("127.0.0.1", 0, "h", 22);
        Listener.SetValue(port, sock);
        JumpTunnel.StatusField!.SetValue(port, Status("Started"));
        return (port, sock);
    }

    private static void AssertDisposed(Socket s) => Assert.Throws<ObjectDisposedException>(() => s.Poll(0, SelectMode.SelectRead));

    [Fact]
    public void SSH_NET_내부_상태_필드를_찾는다()
    {
        Assert.True(JumpTunnel.CanReadStatus);
        Assert.NotNull(Listener);
        Assert.NotNull(StartAccept);
    }

    // 리스너만 Dispose 하고 상태가 Started 면 StartAccept 가 ObjectDisposedException 을 던진다 (스레드 풀이면 프로세스 종료) — 문제의 전제
    [Fact]
    public void 상태가_Started_인_채로_리스너만_닫으면_StartAccept_가_예외를_던진다()
    {
        var (port, sock) = StartedPort();
        sock.Dispose();
        var ex = Assert.Throws<TargetInvocationException>(() => StartAccept.Invoke(port, [null]));
        Assert.IsType<ObjectDisposedException>(ex.InnerException);
    }

    [Fact]
    public void CloseListener_는_상태를_먼저_Stopping_으로_바꿔_뒤늦은_StartAccept_가_예외를_던지지_않는다()
    {
        var (port, sock) = StartedPort();
        JumpTunnel.CloseListener(port);
        Assert.True(JumpTunnel.IsStoppingOrStopped(port));
        Assert.False(port.IsStarted);
        AssertDisposed(sock);
        StartAccept.Invoke(port, [null]);   // 이미 완료돼 있던 Accept 의 뒤늦은 재시작 — 아무 일도 하지 않아야 한다
    }

    [Fact]
    public void CloseListener_는_이미_멈춘_포트의_상태를_되돌리지_않는다()
    {
        var port = new ForwardedPortLocal("127.0.0.1", 0, "h", 22);   // Stopped
        JumpTunnel.CloseListener(port);
        Assert.True(JumpTunnel.IsStoppingOrStopped(port));
        Assert.Same(Status("Stopped"), JumpTunnel.StatusField!.GetValue(port));
    }

    [Fact]
    public async Task Stop_이_시작되기_전에는_리스너를_닫지_않고_Stopping_이_되면_닫는다()
    {
        var (port, sock) = StartedPort();
        JumpTunnel.CloseListenerAfterStopStarted(port, waitMs: 30);   // Stop 이 아직 상태를 바꾸지 않음 — 포기
        sock.Poll(0, SelectMode.SelectRead);   // 닫히지 않았다 (닫혔다면 ObjectDisposedException)
        Assert.True(port.IsStarted);

        var closer = Task.Run(() => JumpTunnel.CloseListenerAfterStopStarted(port, waitMs: 5000));
        await Task.Delay(20);
        JumpTunnel.StatusField!.SetValue(port, Status("Stopping"));   // Stop() 이 ToStopping 으로 바꾼 것
        await closer.WaitAsync(TimeSpan.FromSeconds(5));
        AssertDisposed(sock);
    }

    // ----- 3. 일괄 실행: 같은 계정 묶음 -----

    private static HostEntry H(string name, string user = "u", string pw = "pw") => new() { Address = name, Label = name, Username = user, Password = pw, Protocol = Protocol.Ssh };

    private static ExecResult Res(HostEntry h, bool ok = true) => new(h, ok, ok ? 0 : null, ok ? "ok" : "", ok ? "" : "fail", 1);

    [Fact]
    public void 계정_식별_키는_사용자명_비밀번호_키가_같을_때만_같다()
    {
        var a = SshExec.CredentialKey(H("a"));
        Assert.NotNull(a);
        Assert.Equal(a, SshExec.CredentialKey(H("b")));
        Assert.NotEqual(a, SshExec.CredentialKey(H("a", pw: "other")));
        Assert.NotEqual(a, SshExec.CredentialKey(H("a", user: "root")));
        var withKey = H("a");
        withKey.KeyMaterial = TestKeys.Rsa;
        Assert.NotEqual(a, SshExec.CredentialKey(withKey));
        Assert.DoesNotContain("pw", a!);   // 비밀번호가 그대로 남지 않는다
        Assert.Null(SshExec.CredentialKey(H("a", user: "")));
    }

    [Fact]
    public async Task 같은_계정의_첫_서버가_인증_거부면_나머지는_보내지_않는다()
    {
        var hosts = new[] { H("s1"), H("s2"), H("s3"), H("o1", user: "other") };
        var ran = new List<string>();
        var results = await SshExec.RunGroupsAsync(hosts, SshExec.CredentialKey, h =>
        {
            lock (ran) ran.Add(h.Address);
            return Task.FromResult((Res(h, ok: h.Username != "u"), h.Username == "u" ? SshExec.AuthVerdict.Rejected : SshExec.AuthVerdict.Accepted));
        });
        Assert.Equal(["o1", "s1"], ran.OrderBy(x => x).ToArray());
        Assert.False(results[0].Ok);
        Assert.Contains("같은 계정 인증 실패로 건너뜀", results[1].Error);
        Assert.Contains("s1", results[1].Error);
        Assert.Contains("같은 계정 인증 실패로 건너뜀", results[2].Error);
        Assert.True(results[3].Ok);   // 다른 계정은 영향 없음
        Assert.Equal(hosts, results.Select(r => r.Host));   // 입력 순서
    }

    /// <summary>조건이 참이 될 때까지 최대 10초 기다린다 (부하 때 스레드 풀이 밀려 고정 지연이 모자라는 것을 막는다)</summary>
    private static async Task WaitUntil(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(10);
    }

    [Fact]
    public async Task 첫_서버가_성공하면_나머지는_첫_서버가_끝난_뒤_병렬로_실행한다()
    {
        var hosts = Enumerable.Range(1, 5).Select(i => H($"s{i}")).ToArray();
        var started = 0;
        var pilotGate = new TaskCompletionSource();
        var results = Task.Run(() => SshExec.RunGroupsAsync(hosts, SshExec.CredentialKey, async h =>
        {
            var n = Interlocked.Increment(ref started);
            if (n == 1) await pilotGate.Task;
            return (Res(h), SshExec.AuthVerdict.Accepted);
        }));
        await WaitUntil(() => Volatile.Read(ref started) >= 1);
        await Task.Delay(100);   // 더 늘지 않는지 짧게 본다
        Assert.Equal(1, Volatile.Read(ref started));   // 한 대만 먼저 — 나머지는 인증 결과를 기다린다
        pilotGate.SetResult();
        var r = await results;
        Assert.Equal(5, started);
        Assert.All(r, x => Assert.True(x.Ok));
    }

    [Fact]
    public async Task 앞선_서버가_연결_자체에_실패해_인증을_모르면_다음_서버로_확인한다()
    {
        var hosts = Enumerable.Range(1, 6).Select(i => H($"s{i}")).ToArray();
        var order = new List<string>();
        var results = await SshExec.RunGroupsAsync(hosts, SshExec.CredentialKey, h =>
        {
            lock (order) order.Add(h.Address);
            return Task.FromResult(h.Address switch
            {
                "s1" => (Res(h, false), SshExec.AuthVerdict.Unknown),   // 연결 실패
                "s2" => (Res(h, false), SshExec.AuthVerdict.Rejected),  // 인증 거부 → 나머지 건너뜀
                _ => (Res(h), SshExec.AuthVerdict.Accepted),
            });
        });
        Assert.Equal(["s1", "s2"], order);
        Assert.Contains("건너뜀", results[2].Error);
        Assert.Contains("s2", results[5].Error);
    }

    [Fact]
    public async Task 인증을_알_수_없는_채로_상한을_넘으면_나머지는_그대로_실행한다()
    {
        var hosts = Enumerable.Range(1, 6).Select(i => H($"s{i}")).ToArray();
        var ran = 0;
        var results = await SshExec.RunGroupsAsync(hosts, SshExec.CredentialKey, h =>
        {
            Interlocked.Increment(ref ran);
            return Task.FromResult((Res(h, false), SshExec.AuthVerdict.Unknown));   // 전부 닿지 않음 — 인증이 나가지 않았으니 잠금 위험 없음
        });
        Assert.Equal(6, ran);
        Assert.All(results, r => Assert.DoesNotContain("건너뜀", r.Error));
    }

    [Fact]
    public async Task 묶지_않는_서버는_모두_바로_실행한다()
    {
        var hosts = Enumerable.Range(1, 4).Select(i => H($"s{i}")).ToArray();
        var started = 0;
        var gate = new TaskCompletionSource();
        var task = Task.Run(() => SshExec.RunGroupsAsync(hosts, _ => null, async h =>
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return (Res(h), SshExec.AuthVerdict.Rejected);   // 묶지 않으므로 Rejected 여도 건너뛰지 않는다
        }));
        await WaitUntil(() => Volatile.Read(ref started) >= 4);   // 스레드 풀이 밀려도 기다린다
        Assert.Equal(4, Volatile.Read(ref started));
        gate.SetResult();
        Assert.All(await task, r => Assert.True(r.Ok));
    }

    // ----- 6. 탭 연결 폴백 계정 · 7. 공인 IP 우선 -----

    [Fact]
    public async Task 탭_연결이_끊겼고_탭_계정이_설정_계정과_다르면_새_연결로_대신_실행하지_않는다()
    {
        var h = H("127.0.0.1", user: "cfg");
        h.Port = 1;
        using var tab = new SshClient("127.0.0.1", 1, "tabuser", "x");   // 연결 안 된 클라이언트 = 끊긴 탭
        var r = Assert.Single(await SshExec.RunAsync([h], "echo", 5, CancellationToken.None,
            new Dictionary<Guid, (SshClient, string)> { [h.Id] = (tab, "tabuser") }));
        Assert.False(r.Ok);
        Assert.Contains("탭 연결이 끊겨 실행하지 않음", r.Error);
        Assert.DoesNotContain("SSH 연결 실패", r.Error);   // 접속을 시도하지 않았다
    }

    [Fact]
    public async Task 탭_계정이_설정_계정과_같으면_예전처럼_새_연결로_폴백한다()
    {
        var h = H("127.0.0.1", user: "same");
        h.Port = 1;   // 닫힌 포트 — 접속 시도만 확인
        using var tab = new SshClient("127.0.0.1", 1, "same", "x");
        var r = Assert.Single(await SshExec.RunAsync([h], "echo", 5, CancellationToken.None,
            new Dictionary<Guid, (SshClient, string)> { [h.Id] = (tab, "same") }));
        Assert.False(r.Ok);
        Assert.Contains("SSH 연결 실패", r.Error);
    }

    [Fact]
    public void 공인_IP_사용_호스트는_공인_주소를_먼저_시도한다()
    {
        var h = new HostEntry { Address = "10.0.0.1", PrivateIp = "10.0.0.1", PublicIp = "3.3.3.3" };
        Assert.Equal(["10.0.0.1", "3.3.3.3"], SshExec.AddressOrder(h));
        h.UsePublicIp = true;
        Assert.Equal(["3.3.3.3", "10.0.0.1"], SshExec.AddressOrder(h));

        var noPublic = new HostEntry { Address = "10.0.0.2", UsePublicIp = true };
        Assert.Equal(["10.0.0.2"], SshExec.AddressOrder(noPublic));
        var onlyPublic = new HostEntry { Address = "3.3.3.4", PublicIp = "3.3.3.4", UsePublicIp = true };
        Assert.Equal(["3.3.3.4"], SshExec.AddressOrder(onlyPublic));
    }

    // ----- 4. 비영어 OTP·새 비밀번호 질문 -----

    [Theory]
    [InlineData("ワンタイムパスワード:")]
    [InlineData("新しいパスワード:")]
    [InlineData("动态密码:")]
    [InlineData("新密码:")]
    [InlineData("2차 비밀번호:")]
    [InlineData("一次性密码:")]
    [InlineData("确认密码:")]
    [InlineData("パスワードを再入力:")]
    public void 비영어_OTP_새_비밀번호_질문은_로그인_비밀번호가_아니다(string prompt) =>
        Assert.False(KbdAuth.IsPasswordPrompt(prompt));

    [Theory]
    [InlineData("パスワード:")]
    [InlineData("密码:")]
    [InlineData("비밀번호:")]
    [InlineData("Password: ")]
    public void 정상_비밀번호_질문은_계속_로그인_비밀번호다(string prompt) =>
        Assert.True(KbdAuth.IsPasswordPrompt(prompt));

    [Fact]
    public void 비영어_새_비밀번호_변경도_추적한다()
    {
        Assert.True(KbdAuth.IsNewPasswordPrompt("新しいパスワード:"));
        Assert.True(KbdAuth.IsConfirmPasswordPrompt("新しいパスワードを再入力:"));
        Assert.False(KbdAuth.IsNewPasswordPrompt("新しいパスワードを再入力:"));
        Assert.True(KbdAuth.IsNewPasswordPrompt("新密码:"));
        Assert.True(KbdAuth.IsConfirmPasswordPrompt("确认新密码:"));
        var state = new KbdAuth.State();
        Assert.Null(KbdAuth.TrackNewPassword(state, [("新しいパスワード:", "n1")]));
        Assert.Equal("n1", KbdAuth.TrackNewPassword(state, [("新しいパスワードを再入力:", "n1")]));
    }

    [Fact]
    public void 비영어_OTP_질문에는_저장된_비밀번호를_자동으로_넣지_않는다()
    {
        var state = new KbdAuth.State();
        var filled = KbdAuth.AutoFill(["ワンタイムパスワード:", "パスワード:"], "pw", state);
        Assert.Null(filled[0]);
        Assert.Equal("pw", filled[1]);
    }

    // ----- 5. 형제 주소 호스트키 형식 -----

    private static HostEntry TwoAddressHost() =>
        new() { Address = Unique("pub"), PrivateIp = Unique("priv"), Port = 22, Protocol = Protocol.Ssh };

    private const string Ed25519Fp = "ssh-ed25519 SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public void 다른_주소에_다른_형식의_키만_신뢰돼_있으면_자동_신뢰하지_않는다()
    {
        var h = TwoAddressHost();
        var privId = $"{h.PrivateIp}:22";
        var pubId = SshAuth.HostKeyId(h);
        var e = HostKey(TestKeys.Rsa);
        try
        {
            KnownHostStore.Set(privId, Ed25519Fp);
            var (verdict, id, known) = SshAuth.CheckSiblingKeys(h, SshAuth.Fingerprint(e));
            Assert.Equal(SshAuth.SiblingVerdict.OtherType, verdict);
            Assert.Equal(privId, id);
            Assert.Equal(Ed25519Fp, known);

            var err = SshAuth.VerifyAcceptNew(h, e);   // 비대화형은 거부
            Assert.NotNull(err);
            Assert.Contains(privId, err);
            Assert.Null(KnownHostStore.Get(pubId));   // 저장하지 않는다
        }
        finally { KnownHostStore.Remove(privId); KnownHostStore.Remove(pubId); }
    }

    [Fact]
    public void 다른_형식_옆에_같은_형식의_일치가_있으면_일치가_우선이고_불일치는_더_우선이다()
    {
        var h = TwoAddressHost();
        h.PublicIp = Unique("eip");
        var privId = $"{h.PrivateIp}:22";
        var eipId = $"{h.PublicIp}:22";
        var pubId = SshAuth.HostKeyId(h);
        var e = HostKey(TestKeys.Rsa);
        using var other = System.Security.Cryptography.RSA.Create(2048);
        try
        {
            KnownHostStore.Set(privId, Ed25519Fp);
            KnownHostStore.Set(eipId, SshAuth.Fingerprint(e));
            Assert.Equal(SshAuth.SiblingVerdict.Match, SshAuth.CheckSiblingKeys(h, SshAuth.Fingerprint(e)).Verdict);
            Assert.Null(SshAuth.VerifyAcceptNew(h, e));

            KnownHostStore.Remove(pubId);
            KnownHostStore.Set(eipId, SshAuth.Fingerprint(HostKey(other.ExportRSAPrivateKeyPem())));
            Assert.Equal(SshAuth.SiblingVerdict.Mismatch, SshAuth.CheckSiblingKeys(h, SshAuth.Fingerprint(e)).Verdict);
        }
        finally { KnownHostStore.Remove(privId); KnownHostStore.Remove(eipId); KnownHostStore.Remove(pubId); }
    }

    [Fact]
    public void 다른_주소에_다른_형식을_거부한_기록만_있으면_형식_불일치로_보지_않는다()
    {
        var h = TwoAddressHost();
        var privId = $"{h.PrivateIp}:22";
        var pubId = SshAuth.HostKeyId(h);
        try
        {
            KnownHostStore.Set(privId, KnownHostStore.RejectedMark(Ed25519Fp));
            Assert.Equal(SshAuth.SiblingVerdict.Unknown, SshAuth.CheckSiblingKeys(h, SshAuth.Fingerprint(HostKey(TestKeys.Rsa))).Verdict);
        }
        finally { KnownHostStore.Remove(privId); KnownHostStore.Remove(pubId); }
    }

    // ----- 8. 인증 시도 횟수 초과 -----

    [Fact]
    public void 인증_시도_횟수_초과_끊김은_비밀번호_전송_전이어도_영구_실패다()
    {
        var tooMany = new SshConnectionException("The connection was closed by the server: Too many authentication failures (NoMoreAuthenticationMethodsAvailable).",
            DisconnectReason.NoMoreAuthenticationMethodsAvailable);
        Assert.True(SshFailure.IsTooManyAuthFailures(tooMany));
        Assert.True(SshFailure.IsNetwork(tooMany));   // 예전 분류 그대로 — 아래에서 영구로 막는다
        Assert.True(SshFailure.IsPermanent(tooMany, authStarted: false));
        Assert.False(SshFailure.CanTryPublicIp(tooMany, authStarted: false));
        Assert.Equal(JumpFailure.Auth, SshFailure.JumpKind(tooMany, keyRejected: false, authStarted: false));

        // 이유 코드가 다르게 와도 메시지로 알아본다
        var byMessage = new SshConnectionException("Too many authentication failures for root", DisconnectReason.ConnectionLost);
        Assert.True(SshFailure.IsPermanent(byMessage, authStarted: false));
    }

    [Fact]
    public void 평범한_끊김은_공개키_단계에서_여전히_네트워크_실패다()
    {
        var lost = new SshConnectionException("An established connection was aborted by the server.", DisconnectReason.ConnectionLost);
        Assert.False(SshFailure.IsTooManyAuthFailures(lost));
        Assert.False(SshFailure.IsPermanent(lost, authStarted: false));
        Assert.True(SshFailure.CanTryPublicIp(lost, authStarted: false));
        Assert.Equal(JumpFailure.Network, SshFailure.JumpKind(lost, false, false));
    }
}
