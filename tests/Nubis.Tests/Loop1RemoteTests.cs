using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프1 remote: 연결이 끊긴 뒤 닫힌 OTP·비밀번호 변경 창 · tarpit 서버의 연결 제한 · 서버가 실제로 허용한 인증 방식으로 안내 ·
/// 이미 아는 호스트키 형식 먼저 협상 · 호스트 인증서 지문 · cmd 여러 줄 명령.
/// known_hosts · 기본 키 폴더 · 에이전트 파이프를 바꾸므로 병렬 실행하지 않는 collection 에서
/// </summary>
[Collection("settings")]
public sealed class Loop1RemoteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests.loop1remote", Guid.NewGuid().ToString("N"));
    private readonly string? _oldKeyDir = SshAuth.DefaultKeyDir, _oldPipe = SshAgent.PipeOverride, _oldKnownHosts = OpenSshKnownHosts.FilePath;

    public Loop1RemoteTests()
    {
        Directory.CreateDirectory(_dir);
        SshAuth.DefaultKeyDir = _dir;
        SshAgent.PipeOverride = "nubis-tests-no-agent-" + Guid.NewGuid().ToString("N");
        OpenSshKnownHosts.FilePath = Path.Combine(_dir, "known_hosts");
    }

    public void Dispose()
    {
        SshAuth.DefaultKeyDir = _oldKeyDir;
        SshAgent.PipeOverride = _oldPipe;
        OpenSshKnownHosts.FilePath = _oldKnownHosts;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static HostEntry Host(string? address = null) =>
        new() { Address = address ?? $"h-{Guid.NewGuid():N}.test", Port = 22, Protocol = Protocol.Ssh };

    // ----- remote-01: 연결이 끊긴 뒤 닫힌 입력 창 -----

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static object? Field(object o, string name)
    {
        var f = o.GetType().GetField(name, Private);
        Assert.NotNull(f);   // SSH.NET 업그레이드로 이름이 바뀌면 이 재현을 다시 만들어야 한다
        return f!.GetValue(o);
    }

    /// <summary>서버의 질문이 온 것처럼 SSH.NET 의 처리기를 부른다 — 답은 SSH.NET 이 스레드 풀에서 처리한다</summary>
    private static void RaiseServerRequest(AuthenticationMethod method, string handler, string messageType, Action<object>? fill = null)
    {
        var type = typeof(SshClient).Assembly.GetType("Renci.SshNet.Messages.Authentication." + messageType, throwOnError: true)!;
        var msg = Activator.CreateInstance(type, nonPublic: true)!;
        fill?.Invoke(msg);
        var args = Activator.CreateInstance(typeof(MessageEventArgs<>).MakeGenericType(type), msg);
        method.GetType().GetMethod(handler, Private)!.Invoke(method, [null, args]);
    }

    private static void RaiseKbdPrompt(AuthenticationMethod kbd) =>
        RaiseServerRequest(kbd, "Session_UserAuthenticationInformationRequestReceived", "InformationRequestMessage", msg =>
        {
            msg.GetType().GetProperty("Instruction")!.SetValue(msg, "");
            msg.GetType().GetProperty("Prompts")!.SetValue(msg, new List<AuthenticationPrompt> { new(0, false, "Verification code: ") });
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 연결이_끊긴_뒤_OTP_창에_답하거나_취소해도_앱이_종료되지_않는다(bool answer)
    {
        using var opened = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var saved = new List<string>();
        AuthPromptRequest? asked = null;
        var prompter = new AuthPrompter(r =>
        {
            asked = r;
            opened.Set();
            release.Wait();
            return answer ? ["123456"] : null;
        }, remember: (q, _) => saved.Add(q));
        var client = new SshClient(SshAuth.Build(Host(), "u", "", prompter: prompter));
        prompter.Attach(client);
        var kbd = client.ConnectionInfo.AuthenticationMethods.OfType<KeyboardInteractiveAuthenticationMethod>().Single();
        RaiseKbdPrompt(kbd);
        Assert.True(opened.Wait(10_000));
        Assert.False(asked!.Ended.IsCancellationRequested);

        // 연결이 끊겨 Connect 가 실패했을 때 호출부가 하는 정리
        prompter.Detach(client);
        SshAuth.DisposeClient(client);
        Assert.True(asked.Ended.IsCancellationRequested);   // 떠 있는 창을 닫게 하는 신호

        // 여기가 null 이면 창이 닫히는 순간 스레드 풀에서 NullReferenceException 이 나 프로세스(테스트 호스트)가 종료된다
        Assert.NotNull(Field(kbd, "_authenticationCompleted"));
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => Field(kbd, "_exception") != null, 10_000));
        Thread.Sleep(100);   // catch 안의 Set() 까지 지나가게

        Assert.IsType<SshConnectionException>(Field(kbd, "_exception"));
        Assert.False(prompter.Cancelled);        // 끊김이 "입력을 취소했습니다" 로 보이지 않게
        Assert.False(prompter.AnsweredByUser);
        Assert.Empty(saved);
    }

    [Fact]
    public void 연결이_끊긴_뒤_비밀번호_변경_창을_닫아도_앱이_종료되지_않는다()
    {
        using var opened = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var prompter = new AuthPrompter(_ => { opened.Set(); release.Wait(); return ["new-pw", "new-pw"]; });
        var client = new SshClient(SshAuth.Build(Host(), "u", "old-pw", prompter: prompter));
        prompter.Attach(client);
        var wrapper = client.ConnectionInfo.AuthenticationMethods.Single(m => m.Name == "password");
        var pw = wrapper.GetType().GetFields(Private).Select(f => f.GetValue(wrapper)).OfType<PasswordAuthenticationMethod>().Single();
        // 처리기는 _session.UnRegisterMessage 부터 부르므로 연결하지 않은 Session 을 넣어 둔다
        var sessionField = pw.GetType().GetField("_session", Private)!;
        sessionField.SetValue(pw, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(sessionField.FieldType));
        var factory = sessionField.FieldType.GetField("_sshMessageFactory", Private)!;
        factory.SetValue(sessionField.GetValue(pw), Activator.CreateInstance(factory.FieldType, nonPublic: true));
        factory.FieldType.GetMethod("EnableAndActivateMessage")!.Invoke(factory.GetValue(sessionField.GetValue(pw)), ["SSH_MSG_USERAUTH_PASSWD_CHANGEREQ"]);
        RaiseServerRequest(pw, "Session_UserAuthenticationPasswordChangeRequiredReceived", "PasswordChangeRequiredMessage");
        Assert.True(opened.Wait(10_000));

        prompter.Detach(client);
        SshAuth.DisposeClient(client);
        Assert.NotNull(Field(pw, "_authenticationCompleted"));
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => Field(pw, "_exception") != null, 10_000));
        Thread.Sleep(100);
        Assert.IsType<SshConnectionException>(Field(pw, "_exception"));
        Assert.Null(prompter.NewPassword);   // 서버에 가지 못한 새 비밀번호를 저장하지 않는다
        Assert.False(prompter.Cancelled);
    }

    [Fact]
    public void 연결이_끝난_뒤에_차례가_온_질문은_창을_띄우지_않고_다시_Attach_하면_묻는다()
    {
        var shown = 0;
        var prompter = new AuthPrompter(_ => { shown++; return null; });
        using var client = new SshClient(new ConnectionInfo("127.0.0.1", 22, "u", new PasswordAuthenticationMethod("u", "p")));
        prompter.Attach(client);
        prompter.Detach(client);
        Assert.Null(prompter.Ask(new AuthPromptRequest("t", "", [])));
        Assert.Equal(0, shown);
        prompter.Attach(client);
        prompter.Ask(new AuthPromptRequest("t", "", []));
        Assert.Equal(1, shown);
    }

    // ----- remote-02: 배너 전에 줄을 흘려 보내는 서버 -----

    private static async Task Tarpit(TcpListener listener, CancellationToken stop)
    {
        try
        {
            using var c = await listener.AcceptTcpClientAsync(stop);
            while (!stop.IsCancellationRequested)
            {
                await c.GetStream().WriteAsync("xx\r\n"u8.ToArray(), stop);
                await Task.Delay(200, stop);
            }
        }
        catch { }
    }

    private static void WithTarpit(int timeoutSec, Action<SshClient> body)
    {
        using var stop = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Tarpit(listener, stop.Token);
        try
        {
            var ci = new ConnectionInfo("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "u", new PasswordAuthenticationMethod("u", "p"))
            {
                Timeout = TimeSpan.FromSeconds(timeoutSec),
            };
            using var client = new SshClient(ci);
            body(client);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            server.Wait(5000);
        }
    }

    [Fact]
    public void 배너_전에_줄을_흘려_보내는_서버도_연결_시간_제한에_걸린다() => WithTarpit(2, client =>
    {
        var sw = Stopwatch.StartNew();
        var connect = Task.Run(() => SshConnect.Connect(client));
        Assert.True(Task.WaitAny([connect], 15_000) == 0, "연결 제한 2초가 듣지 않음");
        Assert.IsType<SshOperationTimeoutException>(connect.Exception!.InnerException);
        Assert.True(SshFailure.IsNetwork(connect.Exception.InnerException!));   // 다른 주소로 넘어갈 수 있는 실패
        Assert.True(sw.Elapsed.TotalSeconds > 1);
    });

    [Fact]
    public void 연결_중에_취소하면_제한_시간을_기다리지_않는다() => WithTarpit(60, client =>
    {
        using var cts = new CancellationTokenSource();
        var connect = Task.Run(() => SshConnect.Connect(client, cts.Token));
        Thread.Sleep(500);
        Assert.False(connect.IsCompleted);
        cts.Cancel();
        Assert.True(Task.WaitAny([connect], 10_000) == 0);
        Assert.True(connect.IsCanceled || connect.Exception?.InnerException is OperationCanceledException);
    });

    // ----- remote-03 · sec-input-04: 실패 안내 -----

    [Fact]
    public void 키만_거부됐고_비밀번호도_허용하는_서버를_키_전용이라고_안내하지_않는다()
    {
        // SSH.NET 의 메시지에는 마지막에 실패한 방식의 이름만 들어 있다
        const string msg = "Permission denied (publickey).";
        string[] allowed = ["publickey", "password"];
        var noKey = KbdAuth.FailureHint(msg, hasKey: false, hasPassword: false, serverAllowed: allowed);
        Assert.Contains("비밀번호를 입력", noKey);
        Assert.DoesNotContain("키 인증만", noKey);
        var withKey = KbdAuth.FailureHint(msg, hasKey: true, hasPassword: false, serverAllowed: allowed);
        Assert.Contains("authorized_keys", withKey);
        Assert.DoesNotContain("키 인증만", withKey);
        // 서버가 정말 키만 허용하면 예전 안내 그대로
        Assert.Contains("키 인증만", KbdAuth.FailureHint(msg, false, false, serverAllowed: ["publickey"]));
        // "No suitable …" 의 괄호 안은 서버의 실제 목록
        Assert.Contains("키 인증만", KbdAuth.FailureHint("No suitable authentication method found to complete authentication (publickey).", false, false, serverAllowed: ["password"]));
        // 인증 실패가 아닌 메시지는 목록이 있어도 안내하지 않는다
        Assert.Null(KbdAuth.FailureHint("서명 실패", true, false, serverAllowed: allowed));
    }

    [Fact]
    public void 서버가_보낸_허용_방식은_가장_나중에_시도한_방식의_응답에서_읽고_이상한_이름은_거른다()
    {
        var info = new AuthBuildInfo();
        var ci = SshAuth.Build(Host(), "u", "pw", info: info);
        Assert.Empty(info.ServerAllowedMethods);
        var set = typeof(AuthenticationMethod).GetProperty("AllowedAuthentications")!;
        set.SetValue(ci.AuthenticationMethods[0], new[] { "publickey" });
        Assert.Equal(["publickey"], info.ServerAllowedMethods);
        set.SetValue(ci.AuthenticationMethods[1], new[] { "publickey", "password", "\u001b[2J", "", new string('a', 5000) });
        Assert.Equal(["publickey", "password"], info.ServerAllowedMethods);
    }

    [Theory]
    [InlineData("Permission denied (publickey).", "publickey")]
    [InlineData("Permission denied (publickey,gssapi-with-mic) . \r\n", "publickey|gssapi-with-mic")]
    [InlineData("a (x) b (password)", "password")]
    [InlineData("Permission denied (a b).", null)]
    [InlineData("Permission denied ().", null)]
    [InlineData("Permission denied", null)]
    [InlineData("password)", null)]
    [InlineData("", null)]
    public void 메시지_끝_괄호의_방식_목록(string message, string? expected) =>
        Assert.Equal(expected, AuthMethodList.FromMessage(message) is { } m ? string.Join("|", m) : null);

    [Fact]
    public void 서버가_공백을_많이_넣은_방식_목록에도_안내가_멈추지_않는다()
    {
        var msg = "No suitable authentication method found to complete authentication (a)" + new string(' ', 200_000) + "x).";
        var sw = Stopwatch.StartNew();
        Assert.Null(KbdAuth.FailureHint(msg, false, false));
        SshExec.ClassifyAuthFailure(new SshAuthenticationException("Permission denied (a)" + new string(' ', 200_000) + "x)."), false, true);
        Assert.True(sw.ElapsedMilliseconds < 10_000, $"{sw.ElapsedMilliseconds}ms");
    }

    // ----- remote-04: 이미 아는 형식의 호스트키를 먼저 -----

    private static string[] Algorithms(HostEntry h, IEnumerable<string?>? original = null) =>
        SshAuth.Build(h, "u", "pw", originalAddresses: original).HostKeyAlgorithms.Keys.ToArray();

    private static string KnownHostsLine(string host, string type, string marker = "")
    {
        var name = Encoding.ASCII.GetBytes(type);
        byte[] blob = [0, 0, 0, (byte)name.Length, .. name, 0, 0, 0, 1, 7];
        return $"{marker}{host} {type} {Convert.ToBase64String(blob)}\n";
    }

    private static string[] DefaultOrder() =>
        new ConnectionInfo("h", 22, "u", new PasswordAuthenticationMethod("u", "p")).HostKeyAlgorithms.Keys.ToArray();

    [Fact]
    public void 처음_보는_서버는_기본_순서_그대로_협상한다() => Assert.Equal(DefaultOrder(), Algorithms(Host()));

    [Fact]
    public void Nubis_에_저장된_형식을_먼저_협상한다()
    {
        var h = Host();
        var id = SshAuth.HostKeyId(h);
        try
        {
            KnownHostStore.Set(id, "ssh-rsa SHA256:abc");
            // OpenSSH 에 다른 형식이 있어도 확인은 Nubis 저장값으로 하므로 그 형식이 먼저
            File.WriteAllText(OpenSshKnownHosts.FilePath!, KnownHostsLine(h.Address, "ecdsa-sha2-nistp256"));
            var algs = Algorithms(h);
            var rsa = DefaultOrder().Where(a => KnownHostStore.KeyType(a) == "ssh-rsa").ToArray();
            Assert.Equal(rsa, algs[..rsa.Length]);
            Assert.Equal(DefaultOrder().Order(), algs.Order());   // 빠지거나 늘어난 형식이 없다

            KnownHostStore.Set(id, KnownHostStore.RejectedMark("ssh-rsa SHA256:abc"));   // 거부한 키의 형식은 앞세우지 않는다
            Assert.Equal(DefaultOrder(), Algorithms(h));
        }
        finally { KnownHostStore.Remove(id); }
    }

    [Fact]
    public void OpenSSH_known_hosts_에_있는_형식을_먼저_협상하고_폐기된_키는_보지_않는다()
    {
        var h = Host();
        File.WriteAllText(OpenSshKnownHosts.FilePath!,
            KnownHostsLine("other.test", "ssh-rsa") + KnownHostsLine(h.Address, "ssh-rsa", "@revoked ") + KnownHostsLine(h.Address, "ecdsa-sha2-nistp256"));
        Assert.Equal(["ecdsa-sha2-nistp256"], OpenSshKnownHosts.TrustedTypes(h.Address, 22));
        Assert.Equal("ecdsa-sha2-nistp256", KnownHostStore.KeyType(Algorithms(h)[0]));

        // 점프 터널을 거쳐도 로컬 포트가 아니라 대상 주소·포트 기준
        h.Port = 2222;
        Assert.Equal(DefaultOrder(), Algorithms(h));
    }

    [Fact]
    public void 같은_서버의_다른_주소에_저장된_형식을_먼저_협상하고_양쪽에_다_있는_형식이_가장_먼저다()
    {
        var original = Host();
        var copy = Host();   // 접속용 사본 — 주소를 공인 IP 로 바꿈
        var id = SshAuth.HostKeyId(original);
        try
        {
            KnownHostStore.Set(id, "ssh-rsa SHA256:abc");
            Assert.Equal(DefaultOrder(), Algorithms(copy));
            Assert.Equal("ssh-rsa", KnownHostStore.KeyType(Algorithms(copy, [original.Address])[0]));

            File.WriteAllText(OpenSshKnownHosts.FilePath!, KnownHostsLine(copy.Address, "ecdsa-sha2-nistp256") + KnownHostsLine(copy.Address, "ssh-rsa"));
            var types = Algorithms(copy, [original.Address]).Select(KnownHostStore.KeyType).Distinct().ToArray();
            Assert.Equal(["ssh-rsa", "ecdsa-sha2-nistp256"], types[..2]);
        }
        finally { KnownHostStore.Remove(id); }
    }

    // ----- remote-09: 호스트 인증서 -----

    [Theory]
    [InlineData("ssh-ed25519-cert-v01@openssh.com", "ssh-ed25519")]
    [InlineData("ecdsa-sha2-nistp384-cert-v01@openssh.com", "ecdsa-sha2-nistp384")]
    [InlineData("rsa-sha2-256-cert-v01@openssh.com", "ssh-rsa")]
    [InlineData("ssh-rsa-cert-v01@openssh.com", "ssh-rsa")]
    [InlineData("rsa-sha2-512", "ssh-rsa")]
    [InlineData("ssh-ed25519", "ssh-ed25519")]
    [InlineData("x509", "x509")]
    public void 호스트_인증서의_지문_형식은_안의_키_형식이다(string algorithm, string expected) =>
        Assert.Equal(expected, KnownHostStore.KeyType(algorithm));

    [Fact]
    public void 예전에_인증서_형식으로_저장된_값도_같은_키로_본다()
    {
        Assert.Equal("ssh-ed25519 SHA256:abc", KnownHostStore.Normalize("ssh-ed25519-cert-v01@openssh.com SHA256:abc"));
        Assert.Equal("REJECTED ssh-ed25519 SHA256:abc", KnownHostStore.Normalize("REJECTED ssh-ed25519-cert-v01@openssh.com SHA256:abc"));
    }

    // ----- remote-12: cmd 여러 줄 -----

    [Theory]
    [InlineData("net stop X\nnet start X")]
    [InlineData("net stop X\r\nnet start X\r\n")]
    [InlineData("a\rb")]
    public void cmd_모드의_여러_줄_명령은_첫_줄만_실행하지_않고_거부한다(string command)
    {
        Assert.True(WinRm.IsMultiLineCmd(command));
        Assert.Throws<WinRmFatalException>(() => WinRm.BuildCommand(command, powershell: false));
        Assert.Equal("powershell.exe", WinRm.BuildCommand(command, powershell: true).Exe);
    }

    [Fact]
    public void cmd_모드의_앞뒤_빈_줄은_떼고_실행한다() =>
        Assert.Equal("ipconfig /all", WinRm.BuildCommand("\r\nipconfig /all\n", powershell: false).Exe);
}
