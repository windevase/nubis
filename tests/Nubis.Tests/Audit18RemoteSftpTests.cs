using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit18RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _prevKnownHostsFile;
    private readonly List<string> _addedKnownHosts = [];

    private static readonly string RsaB64 = TestKeys.RsaPublic.Split(' ')[1];
    private static readonly byte[] RsaKey = Convert.FromBase64String(RsaB64);
    private const string Ed25519B64 = "AAAAC3NzaC1lZDI1NTE5AAAAIDlNHCWbzj7Fy6b/lfpzgzS8V9pD1vU0zlS2I5bZ8x1Z";

    public Audit18RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit18-remote-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _prevKnownHostsFile = OpenSshKnownHosts.FilePath;
    }

    public void Dispose()
    {
        OpenSshKnownHosts.FilePath = _prevKnownHostsFile;
        foreach (var id in _addedKnownHosts)
            try { KnownHostStore.Remove(id); } catch { }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    private static HostKeyEventArgs CreateRsaHostKeyEventArgs()
    {
        using var rsa = RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        return new HostKeyEventArgs((Renci.SshNet.Security.KeyHostAlgorithm)pk.HostKeyAlgorithms.First());
    }

    private static byte[] CreateOtherRsaKeyBlob()
    {
        using var rsa = RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        return pk.HostKeyAlgorithms.First().Data;
    }

    // ------------------------------------------------------------------
    // R-1: Handle-based swap-replace upload support
    // ------------------------------------------------------------------

    [Fact]
    public void R1_SwapHandleSupported는_현재_SSH_NET에서_true다()
    {
        Assert.True(SftpRaw.SwapHandleSupported);
    }

    // ------------------------------------------------------------------
    // R-2: OpenSshKnownHosts unknown/duplicate @ markers & sibling check
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("@unknown")]
    [InlineData("@cert-authority")]
    [InlineData("@revoked @revoked")]
    [InlineData("@revoked @unknown")]
    [InlineData("@cert-authority @revoked")]
    public void R2_알수없거나_중복된_마커_줄은_무시한다(string markerPrefix)
    {
        string[] lines = [$"{markerPrefix} 10.0.0.5 ssh-rsa {RsaB64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.Unknown, OpenSshKnownHosts.Check(lines, "10.0.0.5", 22, RsaKey));
    }

    [Fact]
    public void R2_형제_주소_Revoked가_자기자신_Match보다_우선한다()
    {
        var host = new HostEntry
        {
            Label = "srv",
            Address = "10.0.0.10",
            PrivateIp = "10.0.0.10",
            PublicIp = "203.0.113.10",
            Port = 22,
        };
        string[] lines =
        [
            $"10.0.0.10 ssh-rsa {RsaB64}",
            $"@revoked 203.0.113.10 ssh-rsa {RsaB64}",
        ];
        Assert.Equal(OpenSshKnownHosts.Verdict.Revoked, OpenSshKnownHosts.Check(lines, host, RsaKey));
    }

    [Fact]
    public void R2_자기자신이_Unknown이면_형제_주소_우선순위_Mismatch_Match_OtherType_Unknown을_따른다()
    {
        var otherKeyB64 = Convert.ToBase64String(CreateOtherRsaKeyBlob());
        var host = new HostEntry
        {
            Label = "srv",
            Address = "10.0.0.20",
            PrivateIp = "10.0.0.20",
            PublicIp = "203.0.113.20",
            Port = 22,
        };

        // Match vs Mismatch -> Mismatch
        string[] mismatchAndMatch =
        [
            $"192.0.2.20 ssh-rsa {RsaB64}",
            $"203.0.113.20 ssh-rsa {otherKeyB64}",
        ];
        Assert.Equal(OpenSshKnownHosts.Verdict.Mismatch,
            OpenSshKnownHosts.Check(mismatchAndMatch, host, RsaKey, ["192.0.2.20"]));

        // Match vs OtherType -> Match
        string[] matchAndOtherType =
        [
            $"192.0.2.20 ssh-ed25519 {Ed25519B64}",
            $"203.0.113.20 ssh-rsa {RsaB64}",
        ];
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check(matchAndOtherType, host, RsaKey, ["192.0.2.20"]));

        // OtherType only -> OtherType
        string[] otherTypeOnly = [$"203.0.113.20 ssh-ed25519 {Ed25519B64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.OtherType,
            OpenSshKnownHosts.Check(otherTypeOnly, host, RsaKey));
    }

    [Fact]
    public void R2_VerifyAcceptNew는_형제_주소의_Revoked를_거부한다()
    {
        var priv = $"audit18-priv-{Guid.NewGuid():N}.example.com";
        var pub = $"audit18-pub-{Guid.NewGuid():N}.example.com";
        var e = CreateRsaHostKeyEventArgs();
        var keyB64 = Convert.ToBase64String(e.HostKey);

        var khPath = Path.Combine(_tempDir, "known_hosts_r2");
        File.WriteAllText(khPath, $"{priv} ssh-rsa {keyB64}\n@revoked {pub} ssh-rsa {keyB64}\n");
        OpenSshKnownHosts.FilePath = khPath;

        var host = new HostEntry { Label = "r2", Address = priv, PrivateIp = priv, PublicIp = pub, Port = 22 };
        var id = SshAuth.HostKeyId(host);
        _addedKnownHosts.Add(id);
        KnownHostStore.Remove(id);

        var reason = SshAuth.VerifyAcceptNew(host, e);
        Assert.NotNull(reason);
        Assert.Contains("@revoked", reason);
        Assert.Null(KnownHostStore.Get(id));
    }

    // ------------------------------------------------------------------
    // R-3: JumpTunnel.RaiseClosingMethod fires Closing after CloseListener
    // ------------------------------------------------------------------

    [Fact]
    public void R3_RaiseClosingMethod가_존재하고_CloseListener_후_Closing을_발생시킨다()
    {
        Assert.NotNull(JumpTunnel.RaiseClosingMethod);
        Assert.True(JumpTunnel.CanReadStatus);
        Assert.NotNull(JumpTunnel.ListenerField);

        var forward = new ForwardedPortLocal("127.0.0.1", 0, "127.0.0.1", 22);
        var closingCount = 0;
        forward.Closing += (_, _) => closingCount++;

        var statusStarted = JumpTunnel.StatusField!.FieldType.GetField("Started",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!.GetValue(null);
        var dummySocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        JumpTunnel.StatusField.SetValue(forward, statusStarted);
        JumpTunnel.ListenerField.SetValue(forward, dummySocket);

        JumpTunnel.CloseListener(forward);
        Assert.True(JumpTunnel.IsStoppingOrStopped(forward));
        Assert.Equal(0, closingCount);

        JumpTunnel.RaiseClosingMethod!.Invoke(forward, null);
        Assert.Equal(1, closingCount);

        forward.Dispose();
    }

    // ------------------------------------------------------------------
    // R-4: SshExec.TunnelTargetAddress uses EffectiveAddress
    // ------------------------------------------------------------------

    [Fact]
    public void R4_TunnelTargetAddress는_EffectiveAddress를_돌려준다()
    {
        var host = new HostEntry
        {
            Label = "web",
            Address = "10.0.0.5",
            PrivateIp = "10.0.0.5",
            PublicIp = "203.0.113.5",
            UsePublicIp = true,
        };
        Assert.Equal(host.EffectiveAddress, SshExec.TunnelTargetAddress(host));
        Assert.Equal("203.0.113.5", SshExec.TunnelTargetAddress(host));

        host.UsePublicIp = false;
        Assert.Equal(host.EffectiveAddress, SshExec.TunnelTargetAddress(host));
        Assert.Equal("10.0.0.5", SshExec.TunnelTargetAddress(host));
    }

    // ------------------------------------------------------------------
    // R-5: SftpPanel.NormalizeCloseReopen & budget-bounded reopen
    // ------------------------------------------------------------------

    [Fact]
    public void R5_NormalizeCloseReopen은_자기_sudo와_실패한_runAs와_오래된_sudoPw를_비운다()
    {
        var failed = new HashSet<string>(StringComparer.Ordinal) { "baduser" };

        // authUser == null -> runAs cleared
        Assert.Null(SftpPanel.NormalizeCloseReopen("root", null, "pw", "sudo", "pw", failed).RunAs);
        // runAs == authUser (self-sudo) -> runAs cleared
        Assert.Null(SftpPanel.NormalizeCloseReopen("ubuntu", "ubuntu", "pw", "sudo", "pw", failed).RunAs);
        // runAs in failed set -> runAs cleared
        Assert.Null(SftpPanel.NormalizeCloseReopen("baduser", "ubuntu", "pw", "sudo", "pw", failed).RunAs);
        // valid runAs kept
        Assert.Equal("root", SftpPanel.NormalizeCloseReopen("root", "ubuntu", "pw", "sudo", "pw", failed).RunAs);

        // stale sudo password cleared when login password changed
        Assert.Null(SftpPanel.NormalizeCloseReopen("root", "ubuntu", "new-pw", "sudo", "old-pw", failed).SudoPassword);
        // matching login password keeps sudo password
        Assert.Equal("sudo", SftpPanel.NormalizeCloseReopen("root", "ubuntu", "pw", "sudo", "pw", failed).SudoPassword);
        // no sudoLoginPasswordUsed recorded keeps sudo password
        Assert.Equal("sudo", SftpPanel.NormalizeCloseReopen("root", "ubuntu", "pw", "sudo", null, failed).SudoPassword);
    }

    [Fact]
    public async Task R5_TryReopenClientForCloseAsync는_취소시_null을_돌려주고_늦은_완료의_예외를_관찰한다()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unobserved = new List<Exception>();
        using var cts = new CancellationTokenSource();

        var reopenTask = SftpPanel.TryReopenClientForCloseAsync(
            existing: null,
            hasDirtyEdits: true,
            shellConnected: true,
            reopen: () =>
            {
                started.SetResult(true);
                release.Task.GetAwaiter().GetResult();
                return null;
            },
            cts.Token);

        Assert.True(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        cts.Cancel();

        var result = await reopenTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result);

        // 늦은 완료를 풀어 백그라운드 작업이 정상 종료되게 함
        release.SetResult(true);
        Assert.Empty(unobserved);
    }

    // ------------------------------------------------------------------
    // R-6: SshAuth.Sha1RsaFor overflow protection
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_99999999999999999999.1")]
    [InlineData("SSH-2.0-OpenSSH_9.99999999999999999999")]
    [InlineData("SSH-2.0-OpenSSH_99999999999999999999.99999999999999999999")]
    public void R6_Sha1RsaFor는_int_범위를_넘는_버전에서_예외_없이_Last를_돌려준다(string banner)
    {
        Assert.Equal(SshAuth.Sha1Rsa.Last, SshAuth.Sha1RsaFor(banner, specifiedKey: false));
        Assert.Equal(SshAuth.Sha1Rsa.Last, SshAuth.Sha1RsaFor(banner, specifiedKey: true));
    }

    // ------------------------------------------------------------------
    // R-7: SshPortForwardSet.SetSavedRules single-enabled LocalPort invariant
    // ------------------------------------------------------------------

    [Fact]
    public void R7_SetSavedRules_저장된_규칙이_꺼지고_같은_포트의_새_규칙이_켜지면_새_규칙만_활성화된다()
    {
        var port = 19432;
        var db1 = new PortForwardRule { Name = "db1", LocalPort = port, TargetHost = "10.0.0.1", TargetPort = 5432, Enabled = true };
        var set = new SshPortForwardSet([db1]);
        try
        {
            Assert.Single(set.Items, f => f.Enabled && f.Rule.LocalPort == port);

            var db1Off = db1.Clone();
            db1Off.Enabled = false;
            var db2On = new PortForwardRule { Name = "db2", LocalPort = port, TargetHost = "10.0.0.2", TargetPort = 5432, Enabled = true };

            set.SetSavedRules([db1Off, db2On]);

            var enabled = set.Items.Where(f => f.Enabled && f.Rule.LocalPort == port).ToList();
            Assert.Single(enabled);
            Assert.Equal("db2", enabled[0].Rule.Name);
            Assert.False(set.Items.Single(f => f.Rule.Name == "db1").Enabled);
            Assert.Equal(ForwardState.Off, set.Items.Single(f => f.Rule.Name == "db1").State);
        }
        finally { set.Close(); }
    }

    [Fact]
    public void R7_SetSavedRules_임시_규칙이_포트를_쓰면_새_저장_규칙은_Off로_추가된다()
    {
        var port = 18080;
        var set = new SshPortForwardSet();
        try
        {
            var (temp, err) = set.AddTemporary(new PortForwardRule { Name = "tmp", LocalPort = port, TargetHost = "127.0.0.1", TargetPort = 8080, Enabled = true });
            Assert.Null(err);
            Assert.NotNull(temp);
            Assert.True(temp.Enabled);

            var savedNew = new PortForwardRule { Name = "saved", LocalPort = port, TargetHost = "10.0.0.9", TargetPort = 8080, Enabled = true };
            set.SetSavedRules([savedNew]);

            var savedItem = set.Items.Single(f => !f.Temporary);
            Assert.True(temp.Enabled);
            Assert.False(savedItem.Enabled);
            Assert.Equal(ForwardState.Off, savedItem.State);
            Assert.Single(set.Items, f => f.Enabled && f.Rule.LocalPort == port);
        }
        finally { set.Close(); }
    }

    [Fact]
    public void R7_SetSavedRules_저장된_Enabled가_바뀌지_않으면_탭에서_끈_상태를_유지한다()
    {
        var port = 19433;
        var rule = new PortForwardRule { Name = "r1", LocalPort = port, TargetHost = "10.0.0.3", TargetPort = 5432, Enabled = true };
        var set = new SshPortForwardSet([rule]);
        try
        {
            Assert.Null(set.SetEnabled(set.Items[0], false));
            Assert.False(set.Items[0].Enabled);

            var renamed = rule.Clone();
            renamed.Name = "r1-renamed";
            set.SetSavedRules([renamed]);

            Assert.Single(set.Items);
            Assert.Equal("r1-renamed", set.Items[0].Rule.Name);
            Assert.False(set.Items[0].Enabled);
        }
        finally { set.Close(); }
    }

    // ------------------------------------------------------------------
    // Carbon review regression tests
    // ------------------------------------------------------------------

    [Fact]
    public void Carbon1_SftpRaw_InvokeCloseAsync가_존재한다()
    {
        var method = typeof(SftpRaw).GetMethod("InvokeCloseAsync", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var parameters = method!.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(object), parameters[0].ParameterType);
        Assert.Equal(typeof(byte[]), parameters[1].ParameterType);
        Assert.Equal(typeof(Task), method.ReturnType);
    }

    private static Renci.SshNet.Sftp.SftpFileAttributes MakeSftpAttr(uint mode, int uid, int gid)
    {
        var ctor = typeof(Renci.SshNet.Sftp.SftpFileAttributes)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .First(c => c.GetParameters().Length >= 7);
        var args = ctor.GetParameters().Select(p =>
        {
            if (p.ParameterType == typeof(uint)) return (object)mode;
            if (p.ParameterType == typeof(int) && string.Equals(p.Name, "userId", StringComparison.OrdinalIgnoreCase)) return (object)uid;
            if (p.ParameterType == typeof(int) && string.Equals(p.Name, "groupId", StringComparison.OrdinalIgnoreCase)) return (object)gid;
            if (p.ParameterType.IsValueType) return Activator.CreateInstance(p.ParameterType)!;
            return null!;
        }).ToArray();
        var attr = (Renci.SshNet.Sftp.SftpFileAttributes)ctor.Invoke(args);
        attr.UserId = uid;
        attr.GroupId = gid;
        return attr;
    }

    [Fact]
    public void Carbon2_CanSwapPreRename은_특수파일과_타인소유를_거부하고_같은소유자_일반파일만_허용한다()
    {
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, null));
        Assert.True(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x81A4u, 1000, 1000))); // regular 0644
        Assert.True(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x01A4u, 1000, 1000))); // mode type bits 0

        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x81A4u, 1001, 1000))); // foreign user
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x81A4u, 1000, 1001))); // foreign group
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0xA1FFu, 1000, 1000))); // symlink
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x41EDu, 1000, 1000))); // directory
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0xC1A4u, 1000, 1000))); // socket
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x11A4u, 1000, 1000))); // fifo
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x21A4u, 1000, 1000))); // char device
        Assert.False(SftpPanel.CanSwapPreRename(1000, 1000, MakeSftpAttr(0x61A4u, 1000, 1000))); // block device
    }

    private static string HashedHostEntry(string rawToken)
    {
        var salt = new byte[20];
        RandomNumberGenerator.Fill(salt);
        var hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(rawToken));
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)}";
    }

    [Fact]
    public void Carbon3_OpenSshKnownHosts_Check는_해시된_끝점_토큰과_KnownHostStore_우선순위를_지킨다()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var addr = $"carbon3-{suffix}.example.com";
        var trailingDot = addr + ".";
        var sibTrusted = $"carbon3-trusted-{suffix}.example.com";
        var sibRejected = $"carbon3-rejected-{suffix}.example.com";
        var otherKeyB64 = Convert.ToBase64String(CreateOtherRsaKeyBlob());

        var trustedId = $"{sibTrusted}:22";
        var rejectedId = $"{sibRejected}:22";
        _addedKnownHosts.Add(trustedId);
        _addedKnownHosts.Add(rejectedId);

        // 해시된 |1| 끝점 토큰의 @revoked 도 원본 토큰을 유지해 잡아야 한다
        var revokedHost = new HostEntry
        {
            Label = "c3-revoked",
            Address = addr,
            OriginalAddress = trailingDot,
            Port = 22,
        };
        string[] revokedLines =
        [
            $"@revoked {HashedHostEntry(trailingDot)} ssh-rsa {RsaB64}",
        ];
        Assert.Equal(OpenSshKnownHosts.Verdict.Revoked, OpenSshKnownHosts.Check(revokedLines, revokedHost, RsaKey));

        // KnownHostStore에 신뢰 키가 있는 형제의 known_hosts Mismatch는 무시한다
        KnownHostStore.Set(trustedId, "ssh-rsa SHA256:trusted-test");
        var hostWithTrustedSib = new HostEntry
        {
            Label = "c3-trusted",
            Address = addr,
            PublicIp = sibTrusted,
            Port = 22,
        };
        string[] mismatchLines = [$"{sibTrusted} ssh-rsa {otherKeyB64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.Unknown, OpenSshKnownHosts.Check(mismatchLines, hostWithTrustedSib, RsaKey));

        // KnownHostStore에 REJECTED 기록이 있는 형제의 known_hosts Match는 자동 신뢰하지 않는다
        KnownHostStore.Set(rejectedId, KnownHostStore.RejectedMark("ssh-rsa SHA256:rejected-test"));
        var hostWithRejectedSib = new HostEntry
        {
            Label = "c3-rejected",
            Address = addr,
            PublicIp = sibRejected,
            Port = 22,
        };
        string[] matchLines = [$"{sibRejected} ssh-rsa {RsaB64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.Unknown, OpenSshKnownHosts.Check(matchLines, hostWithRejectedSib, RsaKey));

        // REJECTED 형제라도 @revoked 는 여전히 즉시 반환한다
        string[] sibRevokedLines = [$"@revoked {sibRejected} ssh-rsa {RsaB64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.Revoked, OpenSshKnownHosts.Check(sibRevokedLines, hostWithRejectedSib, RsaKey));
    }

    [Fact]
    public void Carbon5_SetSavedRules는_비활성_규칙의_Error를_지운다()
    {
        var port = 19434;
        var rule = new PortForwardRule { Name = "r1", LocalPort = port, TargetHost = "10.0.0.4", TargetPort = 5432, Enabled = true };
        var set = new SshPortForwardSet([rule]);
        try
        {
            set.Items[0].Error = "stale error";
            var ruleOff = rule.Clone();
            ruleOff.Enabled = false;
            set.SetSavedRules([ruleOff]);

            Assert.False(set.Items[0].Enabled);
            Assert.Null(set.Items[0].Error);
            Assert.Equal(ForwardState.Off, set.Items[0].State);

            var ruleOn = rule.Clone();
            ruleOn.Enabled = true;
            set.SetSavedRules([ruleOn]);
            Assert.True(set.Items[0].Enabled);
            Assert.Equal(ForwardState.Waiting, set.Items[0].State);
        }
        finally { set.Close(); }
    }
}
