using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 8차 SSH 3차 수정: 인증 단계 실패(비밀번호를 보낸 뒤) 거부 판정 · ForConnection 사본의 원래 주소로 형제 호스트키 비교 ·
/// 키 암호로 쓴 비밀번호 보호 · 점프 서버 기준 묶음 · 덮어쓰기 직전 링크 재확인용 문구 · 교체 일반 실패 기억 · TOTP/HOTP/mOTP 질문.
/// known_hosts.json 을 쓰므로 병렬 실행하지 않는 collection 에서
/// </summary>
[Collection("settings")]
public class Audit8Ssh3Tests
{
    private static HostKeyEventArgs HostKey(string pem, string alg = "rsa-sha2-512")
    {
        var pk = new PrivateKeyFile(new MemoryStream(Encoding.UTF8.GetBytes(pem)));
        return new HostKeyEventArgs((KeyHostAlgorithm)pk.HostKeyAlgorithms.First(a => a.Name == alg));
    }

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}.test";

    // ----- 0. 비밀번호를 보낸 뒤의 인증 단계 실패는 모두 거부 -----

    private static SshExec.AuthVerdict Classify(Exception ex, bool passwordSent, bool hasStoredKey = false) =>
        SshExec.ClassifyAuthFailure(ex, passwordSent, hasStoredKey);

    [Fact]
    public void 비밀번호를_다시_요구하면_거부다()
    {
        // 실제 예외 문구 (KbdAuth.NonInteractiveError) — 같은 비밀번호를 한 번 보냈는데 서버가 또 묻는다
        var reasked = new SshAuthenticationException(KbdAuth.NonInteractiveError("Password:", passwordUsed: true));
        Assert.StartsWith("서버가 비밀번호를 다시 요구했습니다", reasked.Message);
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(reasked, passwordSent: true));
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(reasked, passwordSent: false));   // 문구만으로도
    }

    [Fact]
    public void OTP_질문만_있었으면_거부가_아니다()
    {
        var otp = new SshAuthenticationException(KbdAuth.NonInteractiveError("Verification code:", passwordUsed: false));
        Assert.StartsWith("서버가 추가 인증 입력을 요구합니다", otp.Message);
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(otp, passwordSent: false));
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(otp, passwordSent: false, hasStoredKey: true));
        // 비밀번호를 보내고 OTP 를 물은 서버 — 비밀번호가 거부된 것이 아니다
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(otp, passwordSent: true));
    }

    [Fact]
    public void 비밀번호를_보낸_뒤_시도_횟수_초과_끊김과_인증_단계_끊김_시간_초과는_거부다()
    {
        var tooMany = new SshConnectionException("The connection was closed by the server: Too many authentication failures",
            Renci.SshNet.Messages.Transport.DisconnectReason.NoMoreAuthenticationMethodsAvailable);
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(tooMany, passwordSent: true));
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(new SshOperationTimeoutException("Socket read operation has timed out"), passwordSent: true));
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(new SshConnectionException("closed", Renci.SshNet.Messages.Transport.DisconnectReason.ConnectionLost), passwordSent: true));
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(new SshAuthenticationException("Permission denied (keyboard-interactive)."), passwordSent: true));
    }

    [Fact]
    public void 아무_자격도_보내기_전의_실패는_거부가_아니다()
    {
        var tooMany = new SshConnectionException("The connection was closed by the server: Too many authentication failures",
            Renci.SshNet.Messages.Transport.DisconnectReason.NoMoreAuthenticationMethodsAvailable);
        // 에이전트·기본 키만 있는 호스트 — 비밀번호도 저장된 키도 보내지 않았다 (키 여러 개로 횟수를 다 씀)
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(tooMany, passwordSent: false, hasStoredKey: false));
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(new SshOperationTimeoutException("x"), passwordSent: false, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(new SshConnectionException("closed", Renci.SshNet.Messages.Transport.DisconnectReason.ConnectionLost), passwordSent: false));
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(new SshAgentSignException("agent", new TimeoutException()), passwordSent: false, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(new AuthPromptCancelledException("cancel"), passwordSent: true));
        Assert.Equal(SshExec.AuthVerdict.Unknown, Classify(new SshAuthenticationException("Permission denied (password)."), passwordSent: false, hasStoredKey: true));
    }

    [Fact]
    public void 저장된_키로_시도_횟수를_넘겨_끊기면_거부다()
    {
        var tooMany = new SshConnectionException("The connection was closed by the server: Too many authentication failures",
            Renci.SshNet.Messages.Transport.DisconnectReason.NoMoreAuthenticationMethodsAvailable);
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(tooMany, passwordSent: false, hasStoredKey: true));
        Assert.Equal(SshExec.AuthVerdict.Rejected, Classify(new SshAuthenticationException("Permission denied (publickey)."), passwordSent: false, hasStoredKey: true));
    }

    // ----- 1. ForConnection 사본의 원래 Address 가 형제 주소 후보에 남는다 -----

    [Fact]
    public void ForConnection_사본은_바꾸기_전_Address_를_OriginalAddress_로_남긴다()
    {
        var h = new HostEntry { Address = "a-" + Guid.NewGuid().ToString("N"), PublicIp = "p-" + Guid.NewGuid().ToString("N"), UsePublicIp = true, Port = 22, Protocol = Protocol.Ssh };
        var copy = h.ForConnection(null);
        Assert.Equal(h.PublicIp, copy.Address);
        Assert.Equal(h.Address, copy.OriginalAddress);
        Assert.Null(h.OriginalAddress);   // 저장 호스트는 건드리지 않는다
        // 바꿀 것이 없으면 원본 그대로 — OriginalAddress 도 비어 있다
        Assert.Null(new HostEntry { Address = "x", Port = 22, Protocol = Protocol.Ssh }.ForConnection(null).OriginalAddress);
    }

    [Fact]
    public void ForConnection_사본으로_원래_주소의_다른_키를_원래_주소_목록_없이도_잡는다()
    {
        var a = Unique("a");
        var p = Unique("p");
        var h = new HostEntry { Address = a, PublicIp = p, UsePublicIp = true, Port = 22, Protocol = Protocol.Ssh };   // PrivateIp 없음 (직접 등록)
        var copy = h.ForConnection(null);
        var aId = $"{a}:22";
        var pId = SshAuth.HostKeyId(copy);
        var e = HostKey(TestKeys.Rsa);
        using var other = System.Security.Cryptography.RSA.Create(2048);
        try
        {
            KnownHostStore.Set(aId, SshAuth.Fingerprint(HostKey(other.ExportRSAPrivateKeyPem())));
            // 인자 없이 (탭 · 점프 · SFTP · SshExec 가 부르는 기본 후보)
            var (verdict, id, _) = SshAuth.CheckSiblingKeys(copy, SshAuth.Fingerprint(e));
            Assert.Equal(SshAuth.SiblingVerdict.Mismatch, verdict);
            Assert.Equal(aId, id);
            Assert.NotNull(SshAuth.VerifyAcceptNew(copy, e));
            Assert.Null(KnownHostStore.Get(pId));

            // SshExec 처럼 사본을 한 번 더 복제해 주소를 바꿔도 (원래 목록은 호스트에서)
            var target = copy.Clone();
            target.Address = p;
            Assert.NotNull(SshAuth.VerifyAcceptNew(target, e, SshExec.OriginalAddresses(copy)));
            Assert.NotNull(SshAuth.VerifyAcceptNew(target, e));   // 복제본도 OriginalAddress 를 이어받는다
        }
        finally { KnownHostStore.Remove(aId); KnownHostStore.Remove(pId); }
    }

    [Fact]
    public void ForConnection_사본에_원래_주소의_같은_키가_있으면_일치다()
    {
        var a = Unique("a");
        var p = Unique("p");
        var h = new HostEntry { Address = a, PublicIp = p, UsePublicIp = true, Port = 22, Protocol = Protocol.Ssh };
        var copy = h.ForConnection(null);
        var e = HostKey(TestKeys.Rsa);
        try
        {
            KnownHostStore.Set($"{a}:22", SshAuth.Fingerprint(e));
            Assert.Equal(SshAuth.SiblingVerdict.Match, SshAuth.CheckSiblingKeys(copy, SshAuth.Fingerprint(e)).Verdict);
            Assert.Null(SshAuth.VerifyAcceptNew(copy, e));
        }
        finally { KnownHostStore.Remove($"{a}:22"); KnownHostStore.Remove(SshAuth.HostKeyId(copy)); }
    }

    // ----- 3. 키 암호로 쓰던 비밀번호는 새 서버 비밀번호로 덮어쓰지 않는다 -----

    [Fact]
    public void 키_암호로_쓰던_비밀번호는_서버가_비밀번호_변경을_요구해도_그대로다()
    {
        // 실제 Build 가 알려 주는 값으로: 암호 걸린 키 + 비밀번호 = 키 암호
        var host = new HostEntry { Address = "h", Port = 22, Protocol = Protocol.Ssh, KeyMaterial = TestKeys.RsaEncrypted };
        var info = new AuthBuildInfo();
        SshAuth.Build(host, "u", TestKeys.Passphrase, info: info);
        Assert.True(info.PasswordUsedAsKeyPassphrase);

        var r = SshAuth.AfterPasswordChange(TestKeys.Passphrase, "new-server-pw", info.PasswordUsedAsKeyPassphrase, canSave: true, savedPassword: TestKeys.Passphrase, save: false);
        Assert.Equal(TestKeys.Passphrase, r.Password);   // 키 암호 유지
        Assert.False(r.Save);                              // 저장칸을 덮어쓰지 않는다
        Assert.True(r.KeptKeyPassphrase);
    }

    [Fact]
    public void 서버_비밀번호로_쓰던_비밀번호는_바뀌면_새_값으로_저장한다()
    {
        var r = SshAuth.AfterPasswordChange("old", "new", usedAsKeyPassphrase: false, canSave: true, savedPassword: "old", save: false);
        Assert.Equal("new", r.Password);
        Assert.True(r.Save);
        Assert.False(r.KeptKeyPassphrase);
        // 저장된 값이 아니었거나(입력한 계정) 저장할 수 없으면 저장하지 않는다
        Assert.False(SshAuth.AfterPasswordChange("typed", "new", false, true, "saved", false).Save);
        Assert.False(SshAuth.AfterPasswordChange("old", "new", false, false, "old", false).Save);
        Assert.False(SshAuth.AfterPasswordChange("", "new", false, true, "", false).Save);
    }

    // ----- 4. 점프 서버 기준 묶음 -----

    private static HostEntry H(string name, string user = "u", string pw = "pw") => new() { Address = name, Label = name, Username = user, Password = pw, Protocol = Protocol.Ssh };

    [Fact]
    public void 대상에_저장된_자격이_없어도_점프_서버에_저장된_비밀번호가_있으면_점프_기준으로_묶는다()
    {
        var jump = H("jump", "ju", "jpw");
        var a = H("a", pw: ""); a.Jump = jump;
        var b = H("b", user: "other", pw: ""); b.Jump = jump;
        Assert.NotNull(SshExec.CredentialKey(a));
        Assert.Equal(SshExec.CredentialKey(a), SshExec.CredentialKey(b));   // 대상 사용자명이 달라도 같은 점프 계정

        var otherJump = H("jump2", "ju", "jpw"); otherJump.Id = Guid.NewGuid();
        var c = H("c", pw: ""); c.Jump = otherJump;
        Assert.NotEqual(SshExec.CredentialKey(a), SshExec.CredentialKey(c));
        var wrongPw = H("jump", "ju", "different"); wrongPw.Id = jump.Id;
        var d = H("d", pw: ""); d.Jump = wrongPw;
        Assert.NotEqual(SshExec.CredentialKey(a), SshExec.CredentialKey(d));

        // 대상에 저장된 자격이 있으면 예전처럼 대상 계정이 키에 들어간다 (점프 서버가 같아도 대상 계정이 다르면 다른 묶음)
        var e1 = H("e1", pw: "x"); e1.Jump = jump;
        var e2 = H("e2", pw: "y"); e2.Jump = jump;
        Assert.NotEqual(SshExec.CredentialKey(e1), SshExec.CredentialKey(e2));
        Assert.NotEqual(SshExec.CredentialKey(a), SshExec.CredentialKey(e1));
    }

    [Fact]
    public void 대상도_점프_서버도_저장된_자격이_없으면_묶지_않는다()
    {
        var noCred = H("jump", "ju", pw: "");
        var a = H("a", pw: ""); a.Jump = noCred;
        Assert.Null(SshExec.CredentialKey(a));
        var missing = H("gone", "ju", "jpw"); missing.IsMissingJump = true;
        var b = H("b", pw: ""); b.Jump = missing;
        Assert.Null(SshExec.CredentialKey(b));   // 지워진 점프 서버는 접속하지 않으므로 묶을 이유가 없다
        Assert.Null(SshExec.CredentialKey(H("c", user: "", pw: "pw")));
    }

    [Fact]
    public void 점프_서버_인증_거부와_인증_단계_끊김은_계정_거부이고_네트워크_실패는_아니다()
    {
        Assert.True(new JumpTunnelException("x", JumpFailure.Auth).RejectsAccount);
        Assert.True(new JumpTunnelException("x", JumpFailure.AuthPhase).RejectsAccount);
        Assert.False(new JumpTunnelException("x", JumpFailure.Network).RejectsAccount);
        Assert.False(new JumpTunnelException("x", JumpFailure.HostKey).RejectsAccount);
        Assert.False(new JumpTunnelException("x", JumpFailure.Config).RejectsAccount);
    }

    // ----- 2 · 5. 덮어쓰기 거부 문구 (MCP 결과용 한국어 원문, 원격 경로 기준) -----

    [Fact]
    public void 링크로_바뀐_덮어쓰기_거부_문구는_원격_경로를_담고_로컬_경로나_번역에_의존하지_않는다()
    {
        var msg = McpSftpRules.LinkChangedMessage("/etc/app/config.yml");
        Assert.Contains("/etc/app/config.yml", msg);
        Assert.Contains("링크로 바뀌어", msg);
        Assert.DoesNotContain(" — ", msg);   // 예전에는 호출부가 로컬 경로를 " — {localFile}" 로 붙였다
        // 제어 문자가 든 경로는 드러낸다
        Assert.Contains("\\x01", McpSftpRules.LinkChangedMessage("/tmp/a\u0001b"));
        Assert.Contains("/tmp/x", McpSftpRules.RawReplaceUnavailableMessage("/tmp/x"));
    }

    [Fact]
    public async Task 링크를_건드리지_않는_교체를_쓸_수_없으면_RenameFile_로_대신하지_않고_거부한다()
    {
        // 절대 경로가 아니면 rawReplace 를 쓸 수 없다 — SftpClient 에 닿기 전에 MCP 오류로 거부 (null 연결로도 확인됨)
        var ex = await Assert.ThrowsAsync<McpToolException>(() =>
            SftpPanel.UploadOneAsync(null!, () => new MemoryStream(), "relative/path.txt", NoProgress<Renci.SshNet.UploadFileProgressReport>.Instance,
                CancellationToken.None, rawReplace: true));
        Assert.Contains("relative/path.txt", ex.Message);
    }

    // ----- 6. 교체를 일반 실패로만 거절하는 서버 -----

    [Fact]
    public void 교체가_일반_실패로_연달아_두_번_거절되면_교체_불가로_기억한다()
    {
        var conn = new object();
        var generic = new SshException("Failure");
        Assert.True(SftpPanel.IsGenericSwapFailure(generic));
        Assert.False(SftpPanel.RecordSwapFailure(conn, generic));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(conn));
        Assert.True(SftpPanel.RecordSwapFailure(conn, generic));
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(conn));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(new object()));   // 다른 연결에는 영향 없음
    }

    [Fact]
    public void 일반_실패_사이에_성공이나_다른_오류가_끼면_연속이_아니다()
    {
        var generic = new SshException("Failure");
        var c1 = new object();
        SftpPanel.RecordSwapFailure(c1, generic);
        SftpPanel.RecordSwapSuccess(c1);
        Assert.False(SftpPanel.RecordSwapFailure(c1, generic));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(c1));

        var c2 = new object();
        SftpPanel.RecordSwapFailure(c2, generic);
        SftpPanel.RecordSwapFailure(c2, new SftpPermissionDeniedException("denied"));   // 권한 오류는 기억하지 않고 연속도 끊는다
        Assert.False(SftpPanel.RecordSwapFailure(c2, generic));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(c2));

        // 권한 · 경로 없음 · 끊김은 아무리 반복해도 기억하지 않는다
        var c3 = new object();
        for (var i = 0; i < 5; i++)
        {
            Assert.False(SftpPanel.RecordSwapFailure(c3, new SftpPermissionDeniedException("denied")));
            Assert.False(SftpPanel.RecordSwapFailure(c3, new SftpPathNotFoundException("gone")));
            Assert.False(SftpPanel.RecordSwapFailure(c3, new SshConnectionException("closed")));
        }
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(c3));
        Assert.False(SftpPanel.IsGenericSwapFailure(new SftpPermissionDeniedException("denied")));
        Assert.False(SftpPanel.IsGenericSwapFailure(new SshException("Operation unsupported")));
    }

    [Fact]
    public void 미지원_오류는_한_번에_기억한다()
    {
        var conn = new object();
        Assert.True(SftpPanel.RecordSwapFailure(conn, new NotSupportedException("posix-rename not supported")));
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(conn));
    }

    // ----- 7. TOTP · HOTP · mOTP 는 로그인 비밀번호가 아니다 -----

    [Theory]
    [InlineData("TOTP 비밀번호:")]
    [InlineData("HOTP password:")]
    [InlineData("mOTP 비밀번호:")]
    [InlineData("Enter TOTP password:")]
    [InlineData("totp password: ")]
    [InlineData("OTP password:")]
    [InlineData("OTP비밀번호:")]
    public void 일회용_코드_이름이_붙은_질문은_로그인_비밀번호가_아니다(string prompt) =>
        Assert.False(KbdAuth.IsPasswordPrompt(prompt));

    [Theory]
    [InlineData("Password:")]
    [InlineData("비밀번호:")]
    [InlineData("(current) UNIX password:")]
    [InlineData("Hotpot password:")]       // hotp 뒤에 글자가 이어지는 다른 낱말
    [InlineData("Photp password:")]        // 앞에 글자가 붙은 다른 낱말
    public void 대조군_보통_비밀번호_질문은_그대로_로그인_비밀번호다(string prompt) =>
        Assert.True(KbdAuth.IsPasswordPrompt(prompt));
}
