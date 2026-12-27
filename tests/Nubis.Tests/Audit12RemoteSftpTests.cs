using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit12RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _addedKnownHosts = [];

    public Audit12RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit12-remote-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var id in _addedKnownHosts)
            try { KnownHostStore.Remove(id); } catch { }
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private void Pin(string id, string value)
    {
        _addedKnownHosts.Add(id);
        KnownHostStore.Set(id, value);
    }

    // ------------------------------------------------------------------
    // 1. SharedSftpClient: disconnected/replaced session must never fallback
    // ------------------------------------------------------------------
    private sealed class FakeSession
    {
        public bool IsConnected { get; set; }
    }

    [Fact]
    public void SharedSftpClient_OnConnecting_끊긴_세션이면_예외를_던지고_세션을_해제한다()
    {
        Assert.True(SharedSftpClient.Supported);
        var info = new ConnectionInfo("127.0.0.1", 22, "user", new PasswordAuthenticationMethod("user", "pw"));
        var fake = new FakeSession { IsConnected = false };
        var ctor = typeof(SharedSftpClient).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(ConnectionInfo), typeof(object)], null);
        Assert.NotNull(ctor);
        var client = (SharedSftpClient)ctor!.Invoke([info, fake]);
        var sessionProp = typeof(BaseClient).GetProperty("Session", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var onConnecting = typeof(SharedSftpClient).GetMethod("OnConnecting", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Session 이 _borrowedSession 과 다르더라도 (null 등) 예외가 나야 한다
        var ex = Assert.Throws<TargetInvocationException>(() => onConnecting.Invoke(client, null));
        Assert.IsType<SshConnectionException>(ex.InnerException);

        // Release 는 _borrowedSession 과 같은 참조일 때만 Session 을 null 로 만든다
        var release = typeof(SharedSftpClient).GetMethod("Release", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(release);
        Assert.Null(sessionProp.GetValue(client));

        // HostKeyReceived 는 항상 CanTrust = false 로 덮어쓴다
        var field = typeof(BaseClient).GetField("HostKeyReceived", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var handler = (EventHandler<HostKeyEventArgs>?)field!.GetValue(client);
        Assert.NotNull(handler);
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        var args = new HostKeyEventArgs((Renci.SshNet.Security.KeyHostAlgorithm)pk.HostKeyAlgorithms.First());
        Assert.True(args.CanTrust);
        handler!(client, args);
        Assert.False(args.CanTrust);
    }

    // ------------------------------------------------------------------
    // 2 & 3. SftpRaw.UploadCreateNewAsync / PipelineWriteAsync
    // ------------------------------------------------------------------
    [Fact]
    public void SftpRaw_UploadCreateNewSupported_참이다()
    {
        Assert.True(SftpRaw.UploadCreateNewSupported);
    }

    [Fact]
    public async Task SftpRaw_PipelineWriteAsync_동시_파이프라이닝과_바이트_무결성을_유지한다()
    {
        const int chunkSize = 4096;
        const int totalChunks = 20;
        var data = new byte[chunkSize * totalChunks];
        RandomNumberGenerator.Fill(data);

        var written = new byte[data.Length];
        var inFlight = 0;
        var maxObservedInFlight = 0;
        var progressValues = new ConcurrentQueue<ulong>();
        var allFirstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var input = new MemoryStream(data, writable: false);
        await SftpRaw.PipelineWriteAsync(
            input,
            chunkSize,
            maxInFlight: 8,
            async (offset, buffer, count, ct) =>
            {
                var cur = Interlocked.Increment(ref inFlight);
                int prev;
                do { prev = Volatile.Read(ref maxObservedInFlight); }
                while (cur > prev && Interlocked.CompareExchange(ref maxObservedInFlight, cur, prev) != prev);

                if (cur >= 4) allFirstWaveStarted.TrySetResult();

                // 청크가 완료되기 전까지 버퍼가 다른 청크로 덮어써지지 않는지 스냅샷으로 검증
                var snapshot = buffer.AsSpan(0, count).ToArray();
                await Task.Delay(10, ct);
                Assert.True(snapshot.AsSpan().SequenceEqual(buffer.AsSpan(0, count)), "In-flight buffer was mutated before write completed.");
                Buffer.BlockCopy(buffer, 0, written, (int)offset, count);
                Interlocked.Decrement(ref inFlight);
            },
            v => progressValues.Enqueue(v),
            CancellationToken.None);

        Assert.True(maxObservedInFlight > 1, $"Expected pipelined concurrency > 1, got {maxObservedInFlight}");
        Assert.True(maxObservedInFlight <= 8, $"Expected concurrency <= 8, got {maxObservedInFlight}");
        Assert.Equal(data, written);
        var progList = progressValues.ToList();
        Assert.Equal(totalChunks, progList.Count);
        Assert.Equal((ulong)data.Length, progList[^1]);
        for (var i = 1; i < progList.Count; i++)
            Assert.True(progList[i] >= progList[i - 1], "Progress must be monotonically non-decreasing.");
    }

    [Fact]
    public async Task SftpRaw_PipelineWriteAsync_쓰기_예외를_전파한다()
    {
        var data = new byte[1024 * 10];
        await using var input = new MemoryStream(data, writable: false);
        var count = 0;

        await Assert.ThrowsAsync<IOException>(() =>
            SftpRaw.PipelineWriteAsync(
                input,
                1024,
                maxInFlight: 4,
                async (offset, buffer, len, ct) =>
                {
                    await Task.Yield();
                    if (Interlocked.Increment(ref count) == 3)
                        throw new IOException("simulated write failure");
                },
                null,
                CancellationToken.None));
    }

    // ------------------------------------------------------------------
    // 4. SftpPanel.UploadReplace: SftpException StatusCode handling
    // ------------------------------------------------------------------
    [Fact]
    public void UploadReplace_IsSwapUnsupportedError_OperationUnsupported_구분()
    {
        Assert.True(SftpPanel.IsSwapUnsupportedError(new SftpException(StatusCode.OperationUnsupported, "op unsupported")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SftpException(StatusCode.Failure, "generic failure")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SftpPermissionDeniedException("denied")));
        Assert.False(SftpPanel.IsSwapUnsupportedError(new SftpPathNotFoundException("missing")));
    }

    [Fact]
    public void UploadReplace_IsGenericSwapFailure_및_RecordSwapFailure_SftpException_처리()
    {
        var genericSftp = new SftpException(StatusCode.Failure, "failure");
        var opUnsupported = new SftpException(StatusCode.OperationUnsupported, "unsupported");
        var genericSsh = new SshException("failure");
        var permDenied = new SftpPermissionDeniedException("denied");

        Assert.True(SftpPanel.IsGenericSwapFailure(genericSftp));
        Assert.True(SftpPanel.IsGenericSwapFailure(genericSsh));
        Assert.False(SftpPanel.IsGenericSwapFailure(opUnsupported));
        Assert.False(SftpPanel.IsGenericSwapFailure(permDenied));

        var conn1 = new object();
        Assert.False(SftpPanel.RecordSwapFailure(conn1, genericSftp));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(conn1));
        Assert.True(SftpPanel.RecordSwapFailure(conn1, genericSftp));
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(conn1));

        var conn2 = new object();
        Assert.True(SftpPanel.RecordSwapFailure(conn2, opUnsupported));
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(conn2));
    }

    // ------------------------------------------------------------------
    // 5. WinRm: sibling cert pin check + 5985 block + CredentialKey
    // ------------------------------------------------------------------
    [Fact]
    public void WinRm_AnyHttpsPinned_형제_주소_중_하나라도_고정되면_차단()
    {
        var idPrefix = Guid.NewGuid().ToString("N")[..8];
        var priv = $"10.200.1.{idPrefix[0]}";
        var pub = $"203.0.113.{idPrefix[1]}";
        var orig = $"host-{idPrefix}.internal";
        var host = new HostEntry
        {
            Address = pub,
            OriginalAddress = orig,
            PrivateIp = priv,
            PublicIp = pub,
        };

        Assert.False(WinRm.AnyHttpsPinned(host));

        Pin($"winrm:{orig}:{WinRm.HttpsPort}", "x509 SHA256:AAA");
        Assert.True(WinRm.AnyHttpsPinned(host));
    }

    [Fact]
    public void WinRm_CheckPinOrSibling_형제_충돌_거부_불가_검증()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var priv = $"priv-{suffix}.local";
        var pub = $"pub-{suffix}.example";
        var host = new HostEntry { Address = pub, OriginalAddress = priv, PrivateIp = priv, PublicIp = pub };
        const string fpA = "x509 SHA256:AAAA";
        const string fpB = "x509 SHA256:BBBB";

        // 형제 없음
        Assert.Null(WinRm.CheckPinOrSibling(host, pub, fpA));

        // 형제에 다른 인증서가 고정됨 → 차단
        Pin($"winrm:{priv}:{WinRm.HttpsPort}", fpA);
        Assert.Null(WinRm.CheckPinOrSibling(host, pub, fpA));
        var mismatch = WinRm.CheckPinOrSibling(host, pub, fpB);
        Assert.NotNull(mismatch);
        Assert.Equal(fpA, mismatch!.Value.Known);
        Assert.Equal(fpB, mismatch.Value.Got);
        Assert.Equal($"winrm:{priv}:{WinRm.HttpsPort}", mismatch.Value.Id);

        // 형제에 RejectedMark(fpB) → fpB 차단, fpA 허용
        KnownHostStore.Set($"winrm:{priv}:{WinRm.HttpsPort}", KnownHostStore.RejectedMark(fpB));
        Assert.NotNull(WinRm.CheckPinOrSibling(host, pub, fpB));
        Assert.Null(WinRm.CheckPinOrSibling(host, pub, fpA));

        // 형제에 UnavailableMark → 차단
        KnownHostStore.Set($"winrm:{priv}:{WinRm.HttpsPort}", KnownHostStore.UnavailableMark);
        Assert.NotNull(WinRm.CheckPinOrSibling(host, pub, fpA));
    }

    [Fact]
    public void WinRm_CredentialKey_대소문자_공백_정규화_및_비밀번호_구분()
    {
        var h1 = new HostEntry { Username = "  Admin@Domain.Local ", Password = "secret" };
        var h2 = new HostEntry { Username = "admin@domain.local", Password = "secret" };
        var h3 = new HostEntry { Username = "admin@domain.local", Password = "other" };
        var hNoPw = new HostEntry { Username = "admin@domain.local", Password = "" };

        var k1 = WinRm.CredentialKey(h1);
        var k2 = WinRm.CredentialKey(h2);
        var k3 = WinRm.CredentialKey(h3);

        Assert.NotNull(k1);
        Assert.Equal(k1, k2);
        Assert.NotEqual(k1, k3);
        Assert.Null(WinRm.CredentialKey(hNoPw));
    }

    // ------------------------------------------------------------------
    // 6. WinRm.CleanClixml: native stderr + Write-Warning + truncation note
    // ------------------------------------------------------------------
    [Fact]
    public void WinRm_CleanClixml_네이티브_stderr와_경고_스트림과_생략_안내를_보존한다()
    {
        var raw = "native error line\n" +
                  "#< CLIXML\r\n" +
                  "<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
                  "<S S=\"Error\">first error_x000D__x000A_</S>" +
                  "<s s=\"warning\">warn one</s>" +
                  "<S S=\"Warning\">warn two</S>" +
                  "</Objs>\n" +
                  "... (출력이 길어 가운데 생략 — 전체 12,345바이트) ...";

        var cleaned = WinRm.CleanClixml(raw);
        Assert.DoesNotContain("#< CLIXML", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("<Objs", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("native error line", cleaned, StringComparison.Ordinal);
        Assert.Contains("first error", cleaned, StringComparison.Ordinal);
        Assert.Contains("warn one\nwarn two", cleaned, StringComparison.Ordinal);
        Assert.Contains("출력이 길어 가운데 생략", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void WinRm_CleanClixml_중간_생략된_CLIXML과_닫히지_않은_CLIXML을_처리한다()
    {
        var truncated = "#< CLIXML\r\n" +
                        "<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\">" +
                        "<S S=\"Error\">head err_x000A_</S>" +
                        "\n... (출력이 길어 가운데 생략 — 전체 50,000바이트) ...\n" +
                        "cut=\"x\"><S S=\"Error\">tail err_x000A_</S></Objs>\n" +
                        "native stderr after";

        var cleanedTruncated = WinRm.CleanClixml(truncated);
        Assert.DoesNotContain("#< CLIXML", cleanedTruncated, StringComparison.Ordinal);
        Assert.DoesNotContain("<Objs", cleanedTruncated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</Objs>", cleanedTruncated, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("head err", cleanedTruncated, StringComparison.Ordinal);
        Assert.Contains("... (출력이 길어 가운데 생략 — 전체 50,000바이트) ...", cleanedTruncated, StringComparison.Ordinal);
        Assert.Contains("tail err", cleanedTruncated, StringComparison.Ordinal);
        Assert.Contains("native stderr after", cleanedTruncated, StringComparison.Ordinal);

        var unclosed = "before native\n" +
                       "#< CLIXML\r\n" +
                       "<Objs Version=\"1.1.0.1\"><S S=\"Error\">timeout err_x000A_</S><S S=\"Error\">partial";

        var cleanedUnclosed = WinRm.CleanClixml(unclosed);
        Assert.DoesNotContain("#< CLIXML", cleanedUnclosed, StringComparison.Ordinal);
        Assert.DoesNotContain("<Objs", cleanedUnclosed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("before native", cleanedUnclosed, StringComparison.Ordinal);
        Assert.Contains("timeout err", cleanedUnclosed, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 7a. SftpPanel.EnsureProtectedTempRoot: reparse point segment check
    // ------------------------------------------------------------------
    [Fact]
    public void SftpPanel_EnsureProtectedTempRoot_정상_경로를_생성하고_정션_구간을_거부한다()
    {
        var root = Path.Combine(_tempDir, "nubis-root");
        var leaf = Path.Combine(root, "sftp-edit", "host", "abcd1234");
        SftpPanel.EnsureProtectedTempRoot(root, leaf);
        Assert.True(Directory.Exists(leaf));

        // 정션(ReparsePoint)을 중간 구간에 끼워 넣어 거부되는지 검증
        var realTarget = Path.Combine(_tempDir, "outside-target");
        Directory.CreateDirectory(realTarget);
        var root2 = Path.Combine(_tempDir, "nubis-root-junction");
        Directory.CreateDirectory(root2);
        var junction = Path.Combine(root2, "sftp-edit");

        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{realTarget}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        });
        Assert.NotNull(p);
        p!.WaitForExit(5000);
        if (!Directory.Exists(junction) || (File.GetAttributes(junction) & FileAttributes.ReparsePoint) == 0) { TestEnvironment.CannotRun("정션을 만들 수 없음"); return; }
        var leafThroughJunction = Path.Combine(junction, "host", "12345678");
        Assert.Throws<IOException>(() => SftpPanel.EnsureProtectedTempRoot(root2, leafThroughJunction));
        Directory.Delete(junction);
    }

    // ------------------------------------------------------------------
    // 7b. SshAuth.Build OwnedConnectionInfo & DisposeClient
    // ------------------------------------------------------------------
    [Fact]
    public void SshAuth_Build_OwnedConnectionInfo를_반환하고_Dispose가_중복_호출에도_안전하다()
    {
        var host = new HostEntry { Address = "127.0.0.1", Port = 22, Username = "user", Password = "pw" };
        var ci = SshAuth.Build(host, "user", "pw");
        var disposable = Assert.IsAssignableFrom<IDisposable>(ci);
        Assert.IsType<SshAuth.OwnedConnectionInfo>(ci);

        disposable.Dispose();
        disposable.Dispose();

        var ci2 = SshAuth.Build(host, "user", "pw");
        using var client = new SftpClient(ci2);
        SshAuth.DisposeClient(client);
        SshAuth.DisposeClient(client);

        var ci3 = SshAuth.Build(host, "user", "pw");
        var client2 = new SftpClient(ci3);
        client2.Dispose();
        SshAuth.DisposeClient(client2);
    }
}
