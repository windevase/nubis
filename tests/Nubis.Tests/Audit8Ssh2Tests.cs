using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 8차 SSH 후속 수정: 키 암호로 쓴 비밀번호의 sudo 전달 차단 · 형제 주소 비교에 원래 주소 목록 · 일괄 실행 묶음(점프 서버 자격 · 명확한 거부만 건너뜀) ·
/// 배너 OS 토큰 · 비영어 OTP·새 비밀번호 질문 · 포워딩 리스너 닫기 공통 기한.
/// known_hosts.json 을 쓰므로 병렬 실행하지 않는 collection 에서
/// </summary>
[Collection("settings")]
public class Audit8Ssh2Tests
{
    private static HostKeyEventArgs HostKey(string pem, string alg = "rsa-sha2-512")
    {
        var pk = new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(pem)));
        return new HostKeyEventArgs((KeyHostAlgorithm)pk.HostKeyAlgorithms.First(a => a.Name == alg));
    }

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}.test";

    // ----- 1. 비밀번호를 키 암호로 썼다는 것을 Build 가 알려 준다 (탭이 sudo 비밀번호로 쓰지 않게) -----

    [Fact]
    public void 비밀번호로_키_암호를_풀었으면_Build_가_알려_준다()
    {
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted };
        var info = new AuthBuildInfo();
        SshAuth.Build(host, "u", TestKeys.Passphrase, info: info);
        Assert.True(info.PasswordUsedAsKeyPassphrase);
        Assert.False(info.PasswordSent);
    }

    [Fact]
    public void 키_암호를_따로_저장했거나_암호_없는_키면_비밀번호를_키_암호로_쓰지_않았다고_알린다()
    {
        var own = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted, KeyPassphrase = TestKeys.Passphrase };
        var info1 = new AuthBuildInfo();
        SshAuth.Build(own, "u", "server-pw", info: info1);
        Assert.False(info1.PasswordUsedAsKeyPassphrase);

        var plain = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.Rsa };
        var info2 = new AuthBuildInfo();
        SshAuth.Build(plain, "u", "server-pw", info: info2);
        Assert.False(info2.PasswordUsedAsKeyPassphrase);

        var noKey = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh };
        var info3 = new AuthBuildInfo();
        SshAuth.Build(noKey, "u", "pw", info: info3);
        Assert.False(info3.PasswordUsedAsKeyPassphrase);
    }

    [Fact]
    public void 키_암호_사용_안내는_서버_비밀번호로_보내지_않았음을_밝힌다()
    {
        var notice = SshAuth.PasswordUsedAsKeyPassphraseNotice();
        Assert.Contains("키의 암호", notice);
        Assert.Contains("서버 비밀번호", notice);
        var info = new AuthBuildInfo();
        Assert.Equal("", SshExec.KeyPassphraseNote(info));
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted };
        SshAuth.Build(host, "u", TestKeys.Passphrase, info: info);
        Assert.Contains("서버 비밀번호로는 보내지 않았습니다", SshExec.KeyPassphraseNote(info));
    }

    // ----- 2. 형제 주소 비교: 사본의 Address 를 바꿔도 원래 주소 목록을 넘기면 후보가 남는다 -----

    [Fact]
    public void 직접_등록_호스트의_Address_를_공인_IP_로_바꾼_사본도_원래_주소의_다른_키를_잡는다()
    {
        var priv = Unique("priv");
        var pub = Unique("pub");
        var original = new HostEntry { Address = priv, PublicIp = pub, Port = 22, Protocol = Protocol.Ssh };   // PrivateIp 없음 (직접 등록)
        var copy = original.Clone();
        copy.Address = pub;
        var privId = $"{priv}:22";
        var pubId = SshAuth.HostKeyId(copy);
        var e = HostKey(TestKeys.Rsa);
        using var other = System.Security.Cryptography.RSA.Create(2048);
        try
        {
            KnownHostStore.Set(privId, SshAuth.Fingerprint(HostKey(other.ExportRSAPrivateKeyPem())));   // 사설 주소에는 다른 키가 신뢰돼 있다

            // 원래 주소 목록 없이는 후보가 전부 빠져 처음 보는 서버가 된다 (예전 동작)
            Assert.Equal(SshAuth.SiblingVerdict.Unknown, SshAuth.CheckSiblingKeys(copy, SshAuth.Fingerprint(e)).Verdict);

            var (verdict, id, _) = SshAuth.CheckSiblingKeys(copy, SshAuth.Fingerprint(e), SshExec.OriginalAddresses(original));
            Assert.Equal(SshAuth.SiblingVerdict.Mismatch, verdict);
            Assert.Equal(privId, id);

            var err = SshAuth.VerifyAcceptNew(copy, e, SshExec.OriginalAddresses(original));
            Assert.NotNull(err);
            Assert.Contains(privId, err);
            Assert.Null(KnownHostStore.Get(pubId));   // 자동 신뢰·저장하지 않는다
        }
        finally { KnownHostStore.Remove(privId); KnownHostStore.Remove(pubId); }
    }

    [Fact]
    public void 원래_주소에_같은_키가_신뢰돼_있으면_바꾼_주소로도_일치한다()
    {
        var priv = Unique("priv");
        var pub = Unique("pub");
        var original = new HostEntry { Address = priv, PublicIp = pub, Port = 22, Protocol = Protocol.Ssh };
        var copy = original.Clone();
        copy.Address = pub;
        var privId = $"{priv}:22";
        var pubId = SshAuth.HostKeyId(copy);
        var e = HostKey(TestKeys.Rsa);
        try
        {
            KnownHostStore.Set(privId, SshAuth.Fingerprint(e));
            Assert.Equal(SshAuth.SiblingVerdict.Match, SshAuth.CheckSiblingKeys(copy, SshAuth.Fingerprint(e), SshExec.OriginalAddresses(original)).Verdict);
            Assert.Null(SshAuth.VerifyAcceptNew(copy, e, SshExec.OriginalAddresses(original)));
        }
        finally { KnownHostStore.Remove(privId); KnownHostStore.Remove(pubId); }
    }

    // ----- 3. 묶음 키에 점프 서버 자격 · 4. 명확한 거부만 건너뜀 -----

    private static HostEntry H(string name, string user = "u", string pw = "pw") => new() { Address = name, Label = name, Username = user, Password = pw, Protocol = Protocol.Ssh };

    private static HostEntry Jump(string pw = "jpw", string user = "ju") => H("jump", user, pw);

    [Fact]
    public void 계정_묶음_키에_점프_서버와_점프_계정이_들어간다()
    {
        var jump = Jump();
        var a = H("a"); a.Jump = jump;
        var b = H("b"); b.Jump = jump;
        Assert.Equal(SshExec.CredentialKey(a), SshExec.CredentialKey(b));   // 같은 점프 서버·같은 계정

        var direct = H("c");
        Assert.NotEqual(SshExec.CredentialKey(a), SshExec.CredentialKey(direct));   // 점프 없이 직접

        var otherJump = Jump(); otherJump.Id = Guid.NewGuid();
        var c = H("c"); c.Jump = otherJump;
        Assert.NotEqual(SshExec.CredentialKey(a), SshExec.CredentialKey(c));   // 다른 점프 서버

        var wrongPw = Jump(pw: "different");
        wrongPw.Id = jump.Id;
        var d = H("d"); d.Jump = wrongPw;
        Assert.NotEqual(SshExec.CredentialKey(a), SshExec.CredentialKey(d));   // 같은 점프 서버라도 점프 계정이 다름
    }

    [Fact]
    public void 저장된_비밀번호도_키도_없는_호스트는_묶지_않는다()
    {
        Assert.Null(SshExec.CredentialKey(H("a", pw: "")));
        var withKey = H("a", pw: "");
        withKey.KeyMaterial = TestKeys.Rsa;
        Assert.NotNull(SshExec.CredentialKey(withKey));
        var withKeyPath = H("a", pw: "");
        withKeyPath.KeyPath = @"C:\keys\id";
        Assert.NotNull(SshExec.CredentialKey(withKeyPath));
    }

    [Fact]
    public void 저장된_비밀번호를_보낸_뒤_Permission_denied_만_거부로_본다()
    {
        var denied = new SshAuthenticationException("Permission denied (publickey,password).");
        Assert.Equal(SshExec.AuthVerdict.Rejected, SshExec.ClassifyAuthFailure(denied, passwordSent: true, hasStoredKey: false));
        // 비밀번호를 보내지 않았고 저장된 키도 없으면 (그 서버가 키만 받는 등) 계정 거부가 아니다
        Assert.Equal(SshExec.AuthVerdict.Unknown, SshExec.ClassifyAuthFailure(denied, passwordSent: false, hasStoredKey: false));
    }

    [Fact]
    public void 저장된_키를_서버가_공개키로_받았다가_거부했을_때만_키_거부로_본다()
    {
        Assert.Equal(SshExec.AuthVerdict.Rejected,
            SshExec.ClassifyAuthFailure(new SshAuthenticationException("Permission denied (publickey)."), passwordSent: false, hasStoredKey: true));
        // 서버가 공개키 방식을 허용하지 않아 키를 내밀지 못함 — 그 서버만의 사정
        Assert.Equal(SshExec.AuthVerdict.Unknown,
            SshExec.ClassifyAuthFailure(new SshAuthenticationException("Permission denied (password)."), passwordSent: false, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Unknown,
            SshExec.ClassifyAuthFailure(new SshAuthenticationException("Permission denied."), passwordSent: false, hasStoredKey: true));
    }

    [Fact]
    public void 대화형_질문_필요_서명_실패_취소_끊김은_계정_거부가_아니다()
    {
        // OTP 를 요구하는 서버 — 비대화형은 답할 수 없다 (그 서버만의 문제일 수 있음)
        Assert.Equal(SshExec.AuthVerdict.Unknown, SshExec.ClassifyAuthFailure(
            new SshAuthenticationException(KbdAuth.NonInteractiveError("Verification code:", false)), passwordSent: true, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Unknown, SshExec.ClassifyAuthFailure(
            new SshAgentSignException("Permission denied (publickey).", new TimeoutException()), passwordSent: true, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Unknown, SshExec.ClassifyAuthFailure(
            new AuthPromptCancelledException("Permission denied (publickey)."), passwordSent: true, hasStoredKey: true));
        // 저장된 비밀번호를 보낸 뒤의 시도 횟수 초과 끊김 · 인증 단계 시간 초과는 거부로 본다 (계정 잠금 방지 — Audit8Ssh3Tests 참고)
        Assert.Equal(SshExec.AuthVerdict.Rejected, SshExec.ClassifyAuthFailure(
            new SshConnectionException("The connection was closed by the server: Too many authentication failures", Renci.SshNet.Messages.Transport.DisconnectReason.NoMoreAuthenticationMethodsAvailable),
            passwordSent: true, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Rejected, SshExec.ClassifyAuthFailure(new TimeoutException("x"), passwordSent: true, hasStoredKey: true));
    }

    [Fact]
    public async Task 첫_서버의_고유_문제는_묶음을_건너뛰지_않고_다음_서버로_확인을_이어_간다()
    {
        var hosts = new[] { H("s1"), H("s2"), H("s3"), H("s4") };
        var order = new List<string>();
        var results = await SshExec.RunGroupsAsync(hosts, SshExec.CredentialKey, h =>
        {
            lock (order) order.Add(h.Address);
            // s1: OTP 요구(Unknown) → 다음 서버로 이어 감, s2: 인증 성공 → 나머지 병렬
            return Task.FromResult((new ExecResult(h, true, 0, "ok", "", 1), h.Address == "s1" ? SshExec.AuthVerdict.Unknown : SshExec.AuthVerdict.Accepted));
        });
        Assert.Equal("s1", order[0]);
        Assert.Equal("s2", order[1]);
        Assert.All(results, r => Assert.DoesNotContain("건너뜀", r.Error));
        Assert.Equal(4, order.Count);
    }

    // ----- 5. 배너 OS 토큰: 옛 "unix" 는 sh 로 인정하지 않는다 -----

    [Fact]
    public void 새_배너_토큰만_sh_로_확인된_것으로_본다()
    {
        Assert.Equal("unix-sh", SshServerOs.Unix);
        Assert.Equal(SshServerOs.Unix, SshServerOs.Classify("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13"));
        Assert.False(McpHelpers.ShellNotKnownSh(null, SshServerOs.Unix));
        // 예전 버전이 Bitvise 등까지 넓게 저장한 "unix" — 다음 접속에서 다시 판정될 때까지 승인 필요
        Assert.True(McpHelpers.ShellNotKnownSh(null, SshServerOs.LegacyUnix));
        Assert.True(McpHelpers.ShellNotKnownSh("", "unix"));
        // 클라우드 Os 가 있으면 배너와 무관하게 sh
        Assert.False(McpHelpers.ShellNotKnownSh("Ubuntu 22.04", "unix"));
        Assert.True(McpHelpers.ShellNotKnownSh("Windows Server 2022", SshServerOs.Unix));
    }

    [Fact]
    public void 로고_판정은_옛_토큰과_새_토큰을_같게_본다()
    {
        Assert.True(SshServerOs.IsUnixToken("unix"));
        Assert.True(SshServerOs.IsUnixToken("unix-sh"));
        Assert.False(SshServerOs.IsUnixToken("windows"));
        Assert.False(SshServerOs.IsUnixToken(null));
        foreach (var banner in new[] { SshServerOs.Unix, SshServerOs.LegacyUnix })
        {
            Assert.Equal(ServerOsKind.Ubuntu, ServerOsKind.Resolve("ubuntu debian", "Linux/UNIX", banner));
            Assert.Equal(ServerOsKind.Linux, ServerOsKind.Resolve(null, "Linux/UNIX", banner));
            Assert.Null(ServerOsKind.Resolve(null, null, banner));
        }
        Assert.Equal(ServerOsKind.Windows, ServerOsKind.Resolve(null, null, SshServerOs.Windows));
    }

    // ----- 8. 비영어 OTP·새 비밀번호 질문 표 -----

    [Theory]
    [InlineData("OTP비밀번호:")]
    [InlineData("OTP密码:")]
    [InlineData("動態密碼:")]
    [InlineData("2단계 인증 비밀번호:")]
    [InlineData("Einmalpasswort:")]
    [InlineData("Neues Passwort:")]
    [InlineData("Nouveau mot de passe :")]
    [InlineData("Nueva contraseña:")]
    [InlineData("Passwort wiederholen:")]
    [InlineData("Confirmez le mot de passe :")]
    public void 붙여_쓴_OTP_와_번체_독일어_프랑스어_스페인어_질문은_로그인_비밀번호가_아니다(string prompt) =>
        Assert.False(KbdAuth.IsPasswordPrompt(prompt));

    [Theory]
    [InlineData("Password:")]
    [InlineData("パスワード:")]
    [InlineData("密码:")]
    [InlineData("비밀번호:")]
    [InlineData("Passwort:")]
    [InlineData("Mot de passe :")]
    [InlineData("Contraseña:")]
    public void 대조군_비밀번호_질문은_계속_로그인_비밀번호다(string prompt) =>
        Assert.True(KbdAuth.IsPasswordPrompt(prompt));

    [Theory]
    [InlineData("Neues Passwort:", true)]
    [InlineData("Nouveau mot de passe :", true)]
    [InlineData("Nueva contraseña:", true)]
    [InlineData("Neues Passwort wiederholen:", false)]
    public void 독일어_프랑스어_스페인어_새_비밀번호_질문도_추적한다(string prompt, bool isNew) =>
        Assert.Equal(isNew, KbdAuth.IsNewPasswordPrompt(prompt));

    [Fact]
    public void OTP_질문에는_저장된_비밀번호를_자동으로_넣지_않는다()
    {
        var state = new KbdAuth.State();
        var filled = KbdAuth.AutoFill(["OTP비밀번호:", "Einmalpasswort:", "Passwort:"], "pw", state);
        Assert.Null(filled[0]);
        Assert.Null(filled[1]);
        Assert.Equal("pw", filled[2]);
    }

    // ----- 9. 포트 여러 개의 리스너 닫기는 전체에 하나의 기한 -----

    private static readonly FieldInfo Listener = typeof(ForwardedPortLocal).GetField("_listener", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static object Status(string name) => JumpTunnel.StatusField!.FieldType.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;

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
    public void 멈추기_시작하지_않은_포트가_여럿이어도_기다림은_포트_수만큼_늘지_않는다()
    {
        var ports = Enumerable.Range(0, 8).Select(_ => StartedPort()).ToList();
        var sw = Stopwatch.StartNew();
        JumpTunnel.CloseListenersAfterStopStarted(ports.Select(p => p.Port).ToList(), waitMs: 2000);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 12000, $"8개 포트 기다림 {sw.ElapsedMilliseconds}ms — 포트마다 2000ms 씩이면 16000ms");
        foreach (var (port, sock) in ports)
        {
            sock.Poll(0, SelectMode.SelectRead);   // 닫히지 않았다 (닫혔다면 ObjectDisposedException)
            Assert.True(port.IsStarted);
        }
    }

    [Fact]
    public void 멈추기_시작한_포트는_기한_안에_모두_닫고_아직인_포트는_두지_않는다()
    {
        var a = StartedPort();
        var b = StartedPort();
        var c = StartedPort();
        JumpTunnel.StatusField!.SetValue(a.Port, Status("Stopping"));
        JumpTunnel.StatusField!.SetValue(c.Port, Status("Stopping"));
        JumpTunnel.CloseListenersAfterStopStarted([a.Port, b.Port, c.Port], waitMs: 50);
        AssertDisposed(a.Sock);
        AssertDisposed(c.Sock);
        b.Sock.Poll(0, SelectMode.SelectRead);   // 아직 멈추기 시작하지 않은 포트의 리스너는 그대로
        b.Sock.Dispose();
    }
}
