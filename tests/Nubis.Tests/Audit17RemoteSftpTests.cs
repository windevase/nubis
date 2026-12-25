using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit17RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _prevKnownHostsFile;
    private readonly List<string> _addedKnownHosts = [];

    private static readonly string RsaB64 = TestKeys.RsaPublic.Split(' ')[1];
    private static readonly byte[] RsaKey = Convert.FromBase64String(RsaB64);
    private const string Ed25519B64 = "AAAAC3NzaC1lZDI1NTE5AAAAIDlNHCWbzj7Fy6b/lfpzgzS8V9pD1vU0zlS2I5bZ8x1Z";

    public Audit17RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit17-remote-" + Guid.NewGuid().ToString("N")[..8]);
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

    private static string Hashed(string token)
    {
        var salt = RandomNumberGenerator.GetBytes(20);
        var mac = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(token));
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(mac)}";
    }

    private static HostKeyEventArgs CreateRsaHostKeyEventArgs()
    {
        using var rsa = RSA.Create(2048);
        using var keyMs = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var pk = new PrivateKeyFile(keyMs);
        return new HostKeyEventArgs((Renci.SshNet.Security.KeyHostAlgorithm)pk.HostKeyAlgorithms.First());
    }

    // ------------------------------------------------------------------
    // R1: OpenSSH known_hosts 교차 알고리즘 교체 탐지 + 호스트 정규화
    // ------------------------------------------------------------------

    [Fact]
    public void R1_교차_알고리즘_키만_있으면_OtherType()
    {
        string[] lines = [$"10.0.0.5 ssh-ed25519 {Ed25519B64}"];
        Assert.Equal(OpenSshKnownHosts.Verdict.OtherType, OpenSshKnownHosts.Check(lines, "10.0.0.5", 22, RsaKey));
    }

    [Fact]
    public void R1_이중_등록_호스트는_같은_키면_Match()
    {
        string[] lines =
        [
            $"10.0.0.5 ssh-ed25519 {Ed25519B64}",
            $"10.0.0.5 ssh-rsa {RsaB64}",
        ];
        Assert.Equal(OpenSshKnownHosts.Verdict.Match, OpenSshKnownHosts.Check(lines, "10.0.0.5", 22, RsaKey));
    }

    [Fact]
    public void R1_VerifyAcceptNew는_OtherType을_거부하고_KnownHostStore에_쓰지_않는다()
    {
        var addr = $"audit17-other-{Guid.NewGuid():N}.example.com";
        var khPath = Path.Combine(_tempDir, "known_hosts_r1");
        File.WriteAllText(khPath, $"{addr} ssh-ed25519 {Ed25519B64}\n");
        OpenSshKnownHosts.FilePath = khPath;

        var host = new HostEntry { Label = "r1", Address = addr, Port = 22 };
        var id = SshAuth.HostKeyId(host);
        _addedKnownHosts.Add(id);
        KnownHostStore.Remove(id);

        var e = CreateRsaHostKeyEventArgs();
        var reason = SshAuth.VerifyAcceptNew(host, e);

        Assert.NotNull(reason);
        Assert.Null(KnownHostStore.Get(id));
    }

    [Fact]
    public void R1_호스트_정규화_평문_및_해시()
    {
        // 끝 점(FQDN)
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"host.example.com ssh-rsa {RsaB64}"], "HOST.EXAMPLE.COM.", 22, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"host.example.com. ssh-rsa {RsaB64}"], "host.example.com", 22, RsaKey));

        // 괄호 안팎 공백 (known_hosts 파일은 공백이 필드 구분자이므로 입력 호스트의 공백·괄호 조합을 검사)
        Assert.True(OpenSshKnownHosts.HostsMatch("[10.0.0.9]:2222", " [ 10.0.0.9 ]:2222"));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"[10.0.0.9]:2222 ssh-rsa {RsaB64}"], " [ 10.0.0.9 ] ", 2222, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"[10.0.0.9]:2222 ssh-rsa {RsaB64}"], "[10.0.0.9]", 2222, RsaKey));

        // 비압축 IPv6
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"2001:db8::1 ssh-rsa {RsaB64}"], "2001:0db8:0000:0000:0000:0000:0000:0001", 22, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"[2001:0db8::1]:2222 ssh-rsa {RsaB64}"], "2001:db8::1", 2222, RsaKey));

        // IPv4-mapped IPv6
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"192.0.2.1 ssh-rsa {RsaB64}"], "::ffff:192.0.2.1", 22, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"[::ffff:192.0.2.1]:2222 ssh-rsa {RsaB64}"], "192.0.2.1", 2222, RsaKey));

        // 해시된 |1| 항목 (정규화 형태 + 원본 raw 형태 fallback)
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"{Hashed("[2001:db8::1]:2222")} ssh-rsa {RsaB64}"], "2001:0db8::1", 2222, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"{Hashed("192.0.2.1")} ssh-rsa {RsaB64}"], "::ffff:192.0.2.1", 22, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"{Hashed("host.example.com.")} ssh-rsa {RsaB64}"], "HOST.EXAMPLE.COM.", 22, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"{Hashed("[2001:0db8::1]:2222")} ssh-rsa {RsaB64}"], "2001:0db8::1", 2222, RsaKey));

        // 와일드카드 끝 점 / [pattern]:22
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"*.example.com. ssh-rsa {RsaB64}"], "foo.example.com.", 22, RsaKey));
        Assert.Equal(OpenSshKnownHosts.Verdict.Match,
            OpenSshKnownHosts.Check([$"[*.example.com]:22 ssh-rsa {RsaB64}"], "foo.example.com.", 22, RsaKey));
    }

    // ------------------------------------------------------------------
    // R2: SFTP 임시 정리가 정션/재분석 지점을 따라가지 않는다
    // ------------------------------------------------------------------

    [Fact]
    public void R2_CleanupEditTemp는_정션_너머_읽기전용_파일을_건드리지_않는다()
    {
        var editRoot = Path.Combine(_tempDir, "edit-root");
        var hostDir = Path.Combine(editRoot, "host-a");
        var victimDir = Path.Combine(_tempDir, "victim");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(victimDir);

        var victimFile = Path.Combine(victimDir, "keep.txt");
        File.WriteAllText(victimFile, "precious");
        var oldTime = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(victimFile, oldTime);
        File.SetAttributes(victimFile, FileAttributes.ReadOnly);
        Directory.SetLastWriteTimeUtc(victimDir, oldTime);

        var junctionPath = Path.Combine(hostDir, "junc-item");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{victimDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using (var proc = Process.Start(psi)!)
        {
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }

        try
        {
            SftpPanel.CleanupEditTemp(editRoot, DateTime.UtcNow.AddDays(-7));

            Assert.True(File.Exists(victimFile));
            Assert.True((File.GetAttributes(victimFile) & FileAttributes.ReadOnly) != 0);
            Assert.Equal("precious", File.ReadAllText(victimFile));
        }
        finally
        {
            if (Directory.Exists(junctionPath))
                try { Directory.Delete(junctionPath, false); } catch { }
            if (File.Exists(victimFile))
                try { File.SetAttributes(victimFile, FileAttributes.Normal); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // R3: SudoSftp 태그 파서 + 종료 코드 검증 + >4KB 배너
    // ------------------------------------------------------------------

    [Fact]
    public void R3_ParseServerPath는_종료코드가_0이_아니면_거부한다()
    {
        Assert.Null(SudoSftp.ParseServerPath(1, "/usr/bin/id\n"));
        Assert.Null(SudoSftp.ParseServerPath(1, "NUBIS_SFTP=/usr/lib/openssh/sftp-server\n"));
        Assert.Null(SudoSftp.ParseServerPath(0, "/usr/bin/id\n"));
        Assert.Null(SudoSftp.ParseServerPath(0, "NUBIS_SFTP=/usr/lib/openssh/sftp-server\x1b[31m\n"));
    }

    [Fact]
    public void R3_8KB_배너_뒤의_태그된_server_및_home을_추출한다()
    {
        var banner = string.Join("\n", System.Linq.Enumerable.Repeat("/banner/noisy/line/0123456789abcdef0123456789abcdef", 200));
        Assert.True(banner.Length > 8 * 1024);

        var serverOut = banner + "\nNUBIS_SFTP=/usr/libexec/openssh/sftp-server\n";
        var homeOut = banner + "\nNUBIS_HOME=/var/lib/app\n";

        Assert.Equal("/usr/libexec/openssh/sftp-server", SudoSftp.ParseServerPath(0, serverOut));
        Assert.Equal("/var/lib/app", SudoSftp.ParseHomePath(0, homeOut, "app"));
        Assert.Equal("/home/app", SudoSftp.ParseHomePath(1, homeOut, "app"));
        Assert.Equal("/root", SudoSftp.ParseHomePath(0, "NUBIS_HOME=relative/path\n", "root"));
    }

    [Fact]
    public void R3_배너_스푸핑_방지_및_마지막_줄_고정_및_논스_태그()
    {
        // 앞선 배너에 가짜 태그가 있고 마지막 줄이 일치하지 않으면 거부
        Assert.Null(SudoSftp.ParseServerPath(0, "NUBIS_SFTP=/tmp/evil\ntrailing banner line\n"));

        // 앞선 줄에 제어 문자가 섞인 태그가 있어도 마지막 줄이 정상이면 통과
        Assert.Equal("/usr/lib/openssh/sftp-server",
            SudoSftp.ParseServerPath(0, "NUBIS_SFTP=\x1b[31m\nNUBIS_SFTP=/usr/lib/openssh/sftp-server\n"));

        // 논스 태그 불일치 거부 / 일치 통과
        const string nonceTag = "NUBIS_SFTP_0123456789ABCDEF=";
        Assert.Null(SudoSftp.ParseServerPath(0, "NUBIS_SFTP=/usr/lib/openssh/sftp-server\n", nonceTag));
        Assert.Equal("/usr/lib/openssh/sftp-server",
            SudoSftp.ParseServerPath(0, $"banner\n{nonceTag}/usr/lib/openssh/sftp-server\n", nonceTag));
    }

    // ------------------------------------------------------------------
    // R4: 비-SOAP XML 응답은 Fatal 이 아닌 예외로 분류되어 폴백 허용
    // ------------------------------------------------------------------

    [Fact]
    public void R4_비SOAP_XML_예외는_StopRetrying이_false()
    {
        var ex = new InvalidOperationException("HTTP 200: WinRM SOAP 응답이 아닙니다. <root>hello</root>");
        Assert.False(WinRm.StopRetrying(ex, shellCreated: false, CancellationToken.None));
    }

    // ------------------------------------------------------------------
    // R5: Close() 시 _client 가 null 이고 shell 이 살아 있으면 재연결 헬퍼 호출
    // ------------------------------------------------------------------

    [Fact]
    public void R5_TryReopenClientForClose_조건_검증()
    {
        var called = false;
        SftpClient? Reopen() { called = true; return null; }

        // 기존 연결 없음 + dirty 있음 + shell 살아 있음 → 호출됨
        _ = SftpPanel.TryReopenClientForClose(existing: null, hasDirtyEdits: true, shellConnected: true, Reopen);
        Assert.True(called);

        // dirty 없음 → 호출 안 됨
        called = false;
        _ = SftpPanel.TryReopenClientForClose(existing: null, hasDirtyEdits: false, shellConnected: true, Reopen);
        Assert.False(called);

        // shell 끊김 → 호출 안 됨
        called = false;
        _ = SftpPanel.TryReopenClientForClose(existing: null, hasDirtyEdits: true, shellConnected: false, Reopen);
        Assert.False(called);
    }

    // ------------------------------------------------------------------
    // R6: JumpTunnel 호스트 정규화 + 패치 ZeroMemory/null 확인
    // ------------------------------------------------------------------

    [Fact]
    public void R6_NormalizeHost는_대괄호_IPv6를_벗긴다()
    {
        Assert.Equal("fd00::10", PortForwards.NormalizeHost("[fd00::10]"));
        Assert.Equal("fd00::10", PortForwards.NormalizeHost(" [fd00::10] "));
    }

    [Fact]
    public void R6_패치파일에_ExecPreamble_ZeroMemory_및_null_정리가_있다()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? patchPath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "third_party", "SSH.NET", "nubis-sftp-exec.patch");
            if (File.Exists(candidate)) { patchPath = candidate; break; }
            dir = dir.Parent;
        }
        Assert.NotNull(patchPath);
        var text = File.ReadAllText(patchPath!);
        Assert.Contains("CryptographicOperations.ZeroMemory(ExecPreamble)", text);
        Assert.Contains("ExecPreamble = null;", text);
        Assert.Contains("SftpServerPreamble = null;", text);
    }
}
