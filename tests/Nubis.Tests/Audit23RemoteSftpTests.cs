using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit23RemoteSftpTests
{
    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Repository file not found: " + Path.Combine(relativeParts));
    }

    private static byte[] BuildEncryptedChunk(string boundary, string originalContent, byte[] plaintext, byte xorKey = 0x5A)
    {
        const int sigLen = 16;
        using var ms = new MemoryStream();
        var header = Encoding.ASCII.GetBytes(
            $"--{boundary}\r\n\tContent-Type: application/HTTP-SPNEGO-session-encrypted\r\n\tOriginalContent: {originalContent}\r\n" +
            $"--{boundary}\r\n\tContent-Type: application/octet-stream\r\n");
        ms.Write(header);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, sigLen);
        ms.Write(lenBuf);
        ms.Write(new byte[sigLen]); // fake signature
        var cipher = new byte[plaintext.Length];
        for (var i = 0; i < plaintext.Length; i++) cipher[i] = (byte)(plaintext[i] ^ xorKey);
        ms.Write(cipher);
        return ms.ToArray();
    }

    private static byte[] FakeUnwrap(ReadOnlyMemory<byte> token, byte xorKey = 0x5A)
    {
        var cipher = token.Span[16..];
        var plain = new byte[cipher.Length];
        for (var i = 0; i < cipher.Length; i++) plain[i] = (byte)(cipher[i] ^ xorKey);
        return plain;
    }

    // ------------------------------------------------------------------
    // 1. SFTP Edit UID/GID/mode swap & post-dialog TOCTOU
    // ------------------------------------------------------------------

    [Fact]
    public void HasEditMetadataChanged_DetectsUidGidModeDriftEvenWhenMtimeAndSizeMatch()
    {
        var t = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x81A4u, t, 100, 1000, 1000, 0x81A4u));
        // File type bits masked out by ModeAllMask
        Assert.False(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t, 100, 1000, 1000, 0x81A4u));
        // UID changed
        Assert.True(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t, 100, 0, 1000, 0x01A4u));
        // GID changed
        Assert.True(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t, 100, 1000, 0, 0x01A4u));
        // Mode changed (including special bits)
        Assert.True(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t, 100, 1000, 1000, 0x09A4u));
        Assert.True(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t, 100, 1000, 1000, 0x01FFu));
        // Mtime or size changed
        Assert.True(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t.AddSeconds(1), 100, 1000, 1000, 0x01A4u));
        Assert.True(SftpPanel.HasEditMetadataChanged(t, 100, 1000, 1000, 0x01A4u, t, 101, 1000, 1000, 0x01A4u));
    }

    [Fact]
    public void SftpEdit_TracksOwnerModeAndGuardsRemoteMissingRecheck()
    {
        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));
        Assert.Contains("public int RemoteUserId { get; set; }", source);
        Assert.Contains("public int RemoteGroupId { get; set; }", source);
        Assert.Contains("public uint RemoteMode { get; set; }", source);
        Assert.Contains("if (isRemoteMissing && (recheckAttr != null || recheckIsLink))", source);
        Assert.Contains("knownMissing: isRemoteMissing,", source);
        Assert.Contains("allowFallbackOverwrite: !isRemoteMissing,", source);
        Assert.Contains("HasEditMetadataChanged(", source);
    }

    // ------------------------------------------------------------------
    // 2. RunAs deferred mutation, stale _sudoPassword, Close snapshot
    // ------------------------------------------------------------------

    [Fact]
    public void RunAs_DoesNotMutateRunAsBeforeOpenSucceeds_AndClearsStaleSudoPassword()
    {
        var runAsSource = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.RunAs.cs"));
        Assert.Contains("await ClientCoreAsync(useTargetRunAs: true, targetRunAs: user);", runAsSource);
        Assert.DoesNotContain("_runAs = user;", runAsSource);
        Assert.Contains("if (cachedPassword != null)", runAsSource);
        Assert.Contains("_sudoPassword = null;", runAsSource);
        Assert.Contains("_sudoLoginPasswordUsed = null;", runAsSource);

        var xamlSource = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.xaml.cs"));
        Assert.Contains("if (_client != null)", xamlSource);
        Assert.Contains("if (c != null && !ReferenceEquals(c, _client)) SshAuth.DisposeClient(c);", xamlSource);
        Assert.Contains("runAs = _runAs;", xamlSource);
        Assert.Contains("runAsFailed = new HashSet<string>(_runAsFailed, StringComparer.Ordinal);", xamlSource);
        Assert.Contains("if (_closed || gen != Volatile.Read(ref _sessionGen)) throw new OperationCanceledException();", xamlSource);
        Assert.Contains("if (_closed || gen != System.Threading.Volatile.Read(ref _sessionGen))", runAsSource);
        Assert.Contains("if (IsOpen) ShowStatus(ex.Message, kind: ToastKind.Warning); else ShowMessage(ex.Message);", runAsSource);
        var sameUserIdx = runAsSource.IndexOf("if (user == auth.User)", StringComparison.Ordinal);
        var openRunAsEndIdx = runAsSource.IndexOf("var gen = System.Threading.Volatile.Read(ref _sessionGen);", sameUserIdx, StringComparison.Ordinal);
        Assert.True(sameUserIdx >= 0 && openRunAsEndIdx > sameUserIdx);
        Assert.Contains("UpdateRunAsBadge();", runAsSource[sameUserIdx..openRunAsEndIdx]);
    }

    // ------------------------------------------------------------------
    // 3. Post-dialog CanExecuteConfirmedAction revalidation
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(false, 1, 1, null, null, true)]
    [InlineData(false, 3, 3, "root", "root", true)]
    [InlineData(true, 1, 1, null, null, false)]
    [InlineData(false, 1, 2, null, null, false)]
    [InlineData(false, 1, 1, "root", "app", false)]
    [InlineData(false, 1, 1, null, "root", false)]
    [InlineData(false, 1, 1, "root", null, false)]
    public void CanExecuteConfirmedAction_RejectsClosedGenOrRunAsMismatch(
        bool closed, int capturedGen, int currentGen, string? capturedRunAs, string? currentRunAs, bool expected)
    {
        Assert.Equal(expected, SftpPanel.CanExecuteConfirmedAction(closed, capturedGen, currentGen, capturedRunAs, currentRunAs));
    }

    [Fact]
    public void DialogCallSites_RevalidateSessionGenAndRunAs()
    {
        var edit = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Edit.cs"));
        var transfer = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.Transfer.cs"));
        var fileOps = File.ReadAllText(FindRepoFile("RemoteClient", "Sftp", "SftpPanel.FileOps.cs"));

        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs)", edit);
        var innerCheckIdx = edit.IndexOf("CanExecuteConfirmedAction(_closed, innerGen, Volatile.Read(ref _sessionGen), innerRunAs, _runAs) ||", StringComparison.Ordinal);
        var innerAuthCheckIdx = innerCheckIdx >= 0 ? edit.IndexOf("!string.Equals(innerAuthUser ?? \"\", _getAuth()?.User ?? \"\", StringComparison.Ordinal) ||", innerCheckIdx, StringComparison.Ordinal) : -1;
        var innerRefCheckIdx = innerAuthCheckIdx >= 0 ? edit.IndexOf("!ReferenceEquals(_client, c)", innerAuthCheckIdx, StringComparison.Ordinal) : -1;
        Assert.Contains("CanExecuteConfirmedAction(_closed, innerGen, Volatile.Read(ref _sessionGen), innerRunAs, _runAs) ||", edit);
        Assert.Contains("!string.Equals(innerAuthUser ?? \"\", _getAuth()?.User ?? \"\", StringComparison.Ordinal) ||", edit);
        Assert.Contains("!ReferenceEquals(_client, c)", edit);
        Assert.True(innerCheckIdx >= 0 && innerAuthCheckIdx > innerCheckIdx && innerAuthCheckIdx - innerCheckIdx < 160 && innerRefCheckIdx > innerAuthCheckIdx && innerRefCheckIdx - innerAuthCheckIdx < 140);
        Assert.Contains("!ReferenceEquals(capturedClient, c)", edit);
        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs) || !ReferenceEquals(_client, c)", transfer);
        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs) ||\r\n            !string.Equals(_cwd, target, StringComparison.Ordinal)", transfer);
        Assert.Contains("await UploadAsync(dlg.FileNames, target);", transfer);
        Assert.Contains("internal static bool CanExecuteConfirmedAction(", fileOps);
        // EditFileAsync revalidates immediately after ClientAsync() before overwriting innerGen/innerRunAs
        var clientAsyncIdx = edit.IndexOf("var c = await ClientAsync();", StringComparison.Ordinal);
        var innerGenIdx = edit.IndexOf("var innerGen = Volatile.Read(ref _sessionGen);", StringComparison.Ordinal);
        var postClientCheckIdx = edit.IndexOf("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs)", clientAsyncIdx, StringComparison.Ordinal);
        Assert.True(clientAsyncIdx >= 0 && postClientCheckIdx > clientAsyncIdx && postClientCheckIdx < innerGenIdx);
        // OnDownloadClick and OpenFileAsync also revalidate after dialogs
        var dlClickIdx = transfer.IndexOf("private async void OnDownloadClick", StringComparison.Ordinal);
        var openFileIdx = transfer.IndexOf("private async Task OpenFileAsync", StringComparison.Ordinal);
        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs)", transfer[dlClickIdx..openFileIdx]);
        var dlAsyncIdx = transfer.IndexOf("private async Task DownloadAsync", StringComparison.Ordinal);
        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs)", transfer[openFileIdx..dlAsyncIdx]);
        // UploadAsync and DownloadCoreAsync capture sessionGen/runAs before RunTrackedTransferAsync and revalidate right after ClientAsync()
        var uploadStart = transfer.IndexOf("private async Task UploadAsync", StringComparison.Ordinal);
        var uploadTracked = transfer.IndexOf("await RunTrackedTransferAsync(", uploadStart, StringComparison.Ordinal);
        var uploadClient = transfer.IndexOf("var c = await ClientAsync();", uploadTracked, StringComparison.Ordinal);
        var uploadPlan = transfer.IndexOf("PlanUpload(", uploadClient, StringComparison.Ordinal);
        Assert.Contains("var capturedGen = Volatile.Read(ref _sessionGen);", transfer[uploadStart..uploadTracked]);
        Assert.Contains("var capturedRunAs = _runAs;", transfer[uploadStart..uploadTracked]);
        Assert.DoesNotContain("var capturedGen = Volatile.Read(ref _sessionGen);", transfer[uploadClient..uploadPlan]);
        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs) || !ReferenceEquals(_client, c)", transfer[uploadClient..uploadPlan]);
        Assert.Contains("EndTransfer(_closed ? null : L.T(\"세션이나 권한이 바뀌어 업로드를 중단했습니다.\"), ToastKind.Warning);", transfer[uploadClient..uploadPlan]);

        var dlCoreStart = transfer.IndexOf("private Task<List<string>?> DownloadCoreAsync", StringComparison.Ordinal);
        var dlCoreTracked = transfer.IndexOf("return RunTrackedTransferAsync<List<string>?>(", dlCoreStart, StringComparison.Ordinal);
        var dlCoreClient = transfer.IndexOf("var c = await ClientAsync();", dlCoreTracked, StringComparison.Ordinal);
        var dlCoreFiles = transfer.IndexOf("var files = new List<", dlCoreClient, StringComparison.Ordinal);
        Assert.Contains("var capturedGen = Volatile.Read(ref _sessionGen);", transfer[dlCoreStart..dlCoreTracked]);
        Assert.Contains("var capturedRunAs = _runAs;", transfer[dlCoreStart..dlCoreTracked]);
        Assert.Contains("CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedRunAs, _runAs) || !ReferenceEquals(_client, c)", transfer[dlCoreClient..dlCoreFiles]);
        Assert.Contains("EndTransfer(_closed ? null : L.T(\"세션이나 권한이 바뀌어 다운로드를 중단했습니다.\"), ToastKind.Warning);", transfer[dlCoreClient..dlCoreFiles]);

        var enJson = File.ReadAllText(FindRepoFile("RemoteClient", "Lang", "en", "audit23-remote.json"));
        Assert.Contains("\"세션이나 권한이 바뀌어 다운로드를 중단했습니다.\": \"Download aborted because the session or privilege changed.\"", enJson);
    }

    // ------------------------------------------------------------------
    // 4. WinRM HTTP 5985 DecryptMultipart
    // ------------------------------------------------------------------

    [Fact]
    public void DecryptMultipart_SingleChunkUtf8_Succeeds()
    {
        const string boundary = "Encrypted Boundary";
        var plain = Encoding.UTF8.GetBytes("<s:Envelope>hello</s:Envelope>");
        var chunk = BuildEncryptedChunk(boundary, $"type=application/soap+xml;charset=UTF-8;Length={plain.Length}", plain);
        var tail = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");
        var raw = new byte[chunk.Length + tail.Length];
        chunk.CopyTo(raw, 0);
        tail.CopyTo(raw, chunk.Length);

        var ct = $"multipart/encrypted;protocol=\"application/HTTP-SPNEGO-session-encrypted\";boundary=\"{boundary}\"";
        var result = WinRm.DecryptMultipart(raw, HttpStatusCode.OK, ct, t => FakeUnwrap(t));
        Assert.Equal("<s:Envelope>hello</s:Envelope>", result);
    }

    [Fact]
    public void DecryptMultipart_MultiChunkUtf16_UnwrapsAllPartsAndDecodesUnicode()
    {
        const string boundary = "CustomBound42";
        var part1 = Encoding.Unicode.GetBytes("<s:Envelope>");
        var part2 = Encoding.Unicode.GetBytes("한글</s:Envelope>");
        var c1 = BuildEncryptedChunk(boundary, $"type=application/soap+xml;charset=UTF-16;Length={part1.Length}", part1);
        var c2 = BuildEncryptedChunk(boundary, $"type=application/soap+xml;charset=UTF-16;Length={part2.Length}", part2);
        var tail = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");
        using var ms = new MemoryStream();
        ms.Write(c1);
        ms.Write(c2);
        ms.Write(tail);

        var calls = 0;
        var ct = $"multipart/x-multi-encrypted; protocol=\"application/HTTP-SPNEGO-session-encrypted\"; boundary=\"{boundary}\"";
        var result = WinRm.DecryptMultipart(ms.ToArray(), HttpStatusCode.OK, ct, t =>
        {
            calls++;
            return FakeUnwrap(t);
        });
        Assert.Equal(2, calls);
        Assert.Equal("<s:Envelope>한글</s:Envelope>", result);
    }

    [Fact]
    public void DecryptMultipart_NonMultipart_Routes200ToFatalAndNon2xxToUnencryptedBody()
    {
        var raw = Encoding.UTF8.GetBytes("plain error body");
        Assert.Throws<WinRmFatalException>(() =>
            WinRm.DecryptMultipart(raw, HttpStatusCode.OK, "text/plain", t => FakeUnwrap(t)));

        var nonFatal = WinRm.DecryptMultipart(raw, HttpStatusCode.BadGateway, "text/html", t => FakeUnwrap(t));
        Assert.StartsWith("암호화되지 않은 응답:", nonFatal);
        Assert.Contains("plain error body", nonFatal);
    }

    [Fact]
    public void DecryptMultipart_LengthMismatch_ThrowsFatal()
    {
        const string boundary = "Encrypted Boundary";
        var plain = Encoding.UTF8.GetBytes("hello");
        var chunk = BuildEncryptedChunk(boundary, "type=application/soap+xml;charset=UTF-8;Length=99", plain);
        var tail = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");
        var raw = new byte[chunk.Length + tail.Length];
        chunk.CopyTo(raw, 0);
        tail.CopyTo(raw, chunk.Length);

        var ct = $"multipart/encrypted;boundary=\"{boundary}\"";
        Assert.Throws<WinRmFatalException>(() =>
            WinRm.DecryptMultipart(raw, HttpStatusCode.OK, ct, t => FakeUnwrap(t)));
    }

    [Fact]
    public void DecryptMultipart_BomUtf16Le_Utf16Be_AndUtf8_RoundTripThroughParseSoap()
    {
        const string boundary = "Encrypted Boundary";
        const string xml = "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body>한글</s:Body></s:Envelope>";
        var ct = $"multipart/encrypted;protocol=\"application/HTTP-SPNEGO-session-encrypted\";boundary=\"{boundary}\"";
        var tail = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");

        byte[] WrapSingle(string origContent, byte[] payload)
        {
            var chunk = BuildEncryptedChunk(boundary, origContent, payload);
            var raw = new byte[chunk.Length + tail.Length];
            chunk.CopyTo(raw, 0);
            tail.CopyTo(raw, chunk.Length);
            return raw;
        }

        // UTF-16LE with BOM
        byte[] utf16LeBytes = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(xml)];
        var leText = WinRm.DecryptMultipart(WrapSingle($"type=application/soap+xml;charset=UTF-16LE;Length={utf16LeBytes.Length}", utf16LeBytes), HttpStatusCode.OK, ct, t => FakeUnwrap(t));
        Assert.Equal("한글", WinRm.ParseSoap(leText).Root?.Value);

        // UTF-16BE with BOM (0xFE 0xFF) and charset=UTF-16BE
        byte[] utf16BeBytes = [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(xml)];
        var beText = WinRm.DecryptMultipart(WrapSingle($"type=application/soap+xml;charset=UTF-16BE;Length={utf16BeBytes.Length}", utf16BeBytes), HttpStatusCode.OK, ct, t => FakeUnwrap(t));
        Assert.Equal("한글", WinRm.ParseSoap(beText).Root?.Value);

        // UTF-16BE without BOM (charset=UTF-16BE honored)
        var utf16BeNoBom = Encoding.BigEndianUnicode.GetBytes(xml);
        var beNoBomText = WinRm.DecryptMultipart(WrapSingle($"type=application/soap+xml;charset=UTF-16BE;Length={utf16BeNoBom.Length}", utf16BeNoBom), HttpStatusCode.OK, ct, t => FakeUnwrap(t));
        Assert.Equal("한글", WinRm.ParseSoap(beNoBomText).Root?.Value);

        // UTF-8 with BOM
        byte[] utf8BomBytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(xml)];
        var u8Text = WinRm.DecryptMultipart(WrapSingle($"type=application/soap+xml;charset=UTF-8;Length={utf8BomBytes.Length}", utf8BomBytes), HttpStatusCode.OK, ct, t => FakeUnwrap(t));
        Assert.Equal("한글", WinRm.ParseSoap(u8Text).Root?.Value);

        // ParseSoap itself strips leading '\uFEFF'
        Assert.Equal("한글", WinRm.ParseSoap("\uFEFF" + xml).Root?.Value);
    }

    [Fact]
    public void DecryptMultipart_MalformedCrossBoundaryAndZeroChunk_ThrowsFatal()
    {
        const string boundary = "Encrypted Boundary";
        var ct = $"multipart/encrypted;boundary=\"{boundary}\"";

        // Zero-chunk closing delimiter only
        var zeroChunk = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");
        Assert.Throws<WinRmFatalException>(() =>
            WinRm.DecryptMultipart(zeroChunk, HttpStatusCode.OK, ct, t => FakeUnwrap(t)));

        // First data part lacks application/octet-stream before next boundary, while a later part contains it
        var validTail = BuildEncryptedChunk(boundary, "type=application/soap+xml;charset=UTF-8;Length=1", Encoding.UTF8.GetBytes("x"));
        var crossBoundary = Encoding.ASCII.GetBytes(
            $"--{boundary}\r\n\tContent-Type: application/HTTP-SPNEGO-session-encrypted\r\n\tOriginalContent: type=application/soap+xml;charset=UTF-8;Length=1\r\n" +
            $"--{boundary}\r\n\tContent-Type: text/plain\r\nno-octet-here\r\n");
        using var ms = new MemoryStream();
        ms.Write(crossBoundary);
        ms.Write(validTail);
        ms.Write(Encoding.ASCII.GetBytes($"--{boundary}--\r\n"));

        Assert.Throws<WinRmFatalException>(() =>
            WinRm.DecryptMultipart(ms.ToArray(), HttpStatusCode.OK, ct, t => FakeUnwrap(t)));
    }

    [Fact]
    public async Task WinRm_RunOneAsync_StalledLoopbackListener_TimesOut()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                await Task.Delay(Timeout.Infinite, acceptCts.Token);
            }
            catch { }
        });

        var host = new HostEntry
        {
            Label = "loopback-stall",
            Address = "127.0.0.1",
            Username = "user",
            Password = "pw",
        };
        var result = await WinRm.RunOneCoreAsync(
            host, "echo ok", powershell: false, timeoutSec: 1, CancellationToken.None, outcome: null,
            httpPortOverride: port, connectTimeoutOverride: TimeSpan.FromMilliseconds(500));

        acceptCts.Cancel();
        await acceptTask;

        Assert.False(result.Ok);
        Assert.Contains("시간 초과", result.Error);
    }

    // ------------------------------------------------------------------
    // 5. WinRM ExecuteAsync deadlines & partial output
    // ------------------------------------------------------------------

    [Fact]
    public void WinRm_TimeoutsAndPartialOutputPreservation()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), WinRm.CommandPhaseTimeout(5));
        Assert.Equal(TimeSpan.FromSeconds(45), WinRm.CommandPhaseTimeout(45));
        Assert.Equal(TimeSpan.FromSeconds(15), WinRm.ReceivePhaseTimeout(TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(5), WinRm.ReceivePhaseTimeout(TimeSpan.FromSeconds(-3)));

        var source = File.ReadAllText(FindRepoFile("RemoteClient", "Remote", "WinRm.cs"));
        Assert.Contains("Timeout = Timeout.InfiniteTimeSpan", source);
        Assert.DoesNotContain("Timeout = TimeSpan.FromSeconds(60)", source);
        Assert.Contains("catch (OperationCanceledException) when (!ct.IsCancellationRequested)", source);
        Assert.Contains("throw new WinRmStoppedException($\"{timeoutSec}초 안에 끝나지 않아 중단했습니다 (원격 셸 삭제).\", Out(), Err());", source);
    }

    // ------------------------------------------------------------------
    // 6. SharedSftpClient.TryOpen unconditional ZeroMemory
    // ------------------------------------------------------------------

    [Fact]
    public void SharedSftpClient_TryOpen_ZeroesPreambleOnEarlyReturn()
    {
        var preamble = Encoding.UTF8.GetBytes("super-secret-sudo-password\n");
        var result = SharedSftpClient.TryOpen(null, "sudo -S -p '' sftp-server", preamble);
        Assert.Null(result);
        Assert.All(preamble, b => Assert.Equal(0, b));
    }
}
