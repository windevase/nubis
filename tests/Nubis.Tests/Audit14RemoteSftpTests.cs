using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("ssh-agent")]
public class Audit14RemoteSftpTests : IDisposable
{
    private readonly string _tempDir;

    public Audit14RemoteSftpTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit14-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ===================== Fix 1: SftpPanel.NormalizeNavigateTarget =====================

    [Theory]
    [InlineData("", "", "/home/ubuntu", "/home/ubuntu")]
    [InlineData("   ", "/var/log", "/home/ubuntu", "/home/ubuntu")]
    [InlineData("", "", "", "/")]
    [InlineData("", "", "   ", "/")]
    [InlineData("logs", "/var", "/home/ubuntu", "/var/logs")]
    [InlineData("docs", "", "/home/ubuntu", "/home/ubuntu/docs")]
    [InlineData("~", "/var/log", "/home/ubuntu", "/home/ubuntu")]
    [InlineData("~/app", "/var/log", "/home/ubuntu", "/home/ubuntu/app")]
    [InlineData("/etc/../var/log", "", "/home/ubuntu", "/var/log")]
    [InlineData("relative", "", "home/ubuntu", "/home/ubuntu/relative")]
    [InlineData("/", "/var/log", "/home/ubuntu", "/")]
    public void NormalizeNavigateTarget_항상_유효한_절대_경로를_돌려준다(string path, string cwd, string home, string expected)
    {
        var result = SftpPanel.NormalizeNavigateTarget(path, cwd, home);
        Assert.StartsWith("/", result);
        Assert.Equal(expected, result);
    }

    // ===================== Fix 2: SftpPanel.PlanUpload =====================

    [Fact]
    public void PlanUpload_드라이브_루트는_거부한다()
    {
        var root = Path.GetPathRoot(_tempDir)!;
        Assert.Throws<InvalidOperationException>(() =>
            SftpPanel.PlanUpload([root], "/tmp", CancellationToken.None));
    }

    [Fact]
    public void PlanUpload_상위_경로_세그먼트를_정규화한다()
    {
        var realDir = Path.Combine(_tempDir, "real-folder");
        var subDir = Path.Combine(realDir, "sub");
        Directory.CreateDirectory(subDir);
        var filePath = Path.Combine(realDir, "hello.txt");
        File.WriteAllText(filePath, "hello");

        var unnormalized = Path.Combine(subDir, "..");
        var (files, dirs, skipped) = SftpPanel.PlanUpload([unnormalized], "/remote", CancellationToken.None);

        Assert.Equal(0, skipped);
        Assert.Contains("/remote/real-folder", dirs);
        Assert.Contains("/remote/real-folder/sub", dirs);
        var uploaded = Assert.Single(files);
        Assert.Equal(Path.GetFullPath(filePath), uploaded.Local);
        Assert.Equal("/remote/real-folder/hello.txt", uploaded.Remote);
        Assert.Equal(5, uploaded.Size);
    }

    [Fact]
    public void PlanUpload_최상위_정션은_건너뛴다()
    {
        var targetDir = Path.Combine(_tempDir, "target");
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(Path.Combine(targetDir, "secret.txt"), "secret");

        var junctionPath = Path.Combine(_tempDir, "junction-link");
        using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }))
        {
            Assert.NotNull(proc);
            proc.WaitForExit(10_000);
            Assert.Equal(0, proc.ExitCode);
        }

        try
        {
            var (files, dirs, skipped) = SftpPanel.PlanUpload([junctionPath], "/remote", CancellationToken.None);
            Assert.Empty(files);
            Assert.Empty(dirs);
            Assert.Equal(1, skipped);
        }
        finally
        {
            try { Directory.Delete(junctionPath, recursive: false); } catch { }
        }
    }

    [Fact]
    public void PlanUpload_일반_파일을_정상적으로_계획한다()
    {
        var filePath = Path.Combine(_tempDir, "data.bin");
        File.WriteAllBytes(filePath, new byte[12]);

        var (files, dirs, skipped) = SftpPanel.PlanUpload([filePath], "/srv/upload", CancellationToken.None);

        Assert.Empty(dirs);
        Assert.Equal(0, skipped);
        var f = Assert.Single(files);
        Assert.Equal(Path.GetFullPath(filePath), f.Local);
        Assert.Equal("/srv/upload/data.bin", f.Remote);
        Assert.Equal(12, f.Size);
    }

    // ===================== Fix 3: SudoSftp.WithNeutralLocale & Korean phrases =====================

    [Fact]
    public void WithNeutralLocale_LC_ALL_C_접두어를_붙인다()
    {
        Assert.Equal(
            "env LC_ALL=C sudo -n -u 'root' '/usr/lib/openssh/sftp-server' </dev/null",
            SudoSftp.WithNeutralLocale(SudoSftp.ProbeCommand("root", "/usr/lib/openssh/sftp-server")));
        Assert.Equal(
            "env LC_ALL=C sudo -k -S -p '' -u 'root' '/usr/lib/openssh/sftp-server'",
            SudoSftp.WithNeutralLocale(SudoSftp.CheckPasswordCommand("root", "/usr/lib/openssh/sftp-server")));
        Assert.Equal(
            "env LC_ALL=C sudo -k -S -p '' -u 'root' '/usr/lib/openssh/sftp-server'",
            SudoSftp.WithNeutralLocale(SudoSftp.ServerCommand("/usr/lib/openssh/sftp-server", "root", withPassword: true)));
        Assert.Equal(
            "env LC_ALL=C sudo -n -u 'root' '/usr/lib/openssh/sftp-server'",
            SudoSftp.WithNeutralLocale(SudoSftp.ServerCommand("/usr/lib/openssh/sftp-server", "root", withPassword: false)));
    }

    [Theory]
    [InlineData("죄송합니다. 다시 시도하십시오.", true)]
    [InlineData("sudo: 잘못된 암호입니다", true)]
    [InlineData("sudo: 잘못된 비밀번호", true)]
    [InlineData("sudo: 인증 실패", true)]
    [InlineData("암호가 맞지 않습니다.", true)]
    [InlineData("비밀번호가 맞지 않습니다.", true)]
    [InlineData("sudo: 암호가 제공되지 않았습니다", true)]
    [InlineData("sudo: 비밀번호가 제공되지 않았습니다", true)]
    [InlineData("ubuntu is not in the sudoers file.", false)]
    [InlineData("sudo: sorry, you must have a tty to run sudo", false)]
    public void IsWrongPassword_한국어_오류_문구를_구분한다(string stderr, bool expected)
    {
        Assert.Equal(expected, SudoSftp.IsWrongPassword(stderr));
    }

    [Fact]
    public void Explain_한국어_비밀번호_오류를_안내한다()
    {
        var msg = SudoSftp.Explain("죄송합니다. 다시 시도하십시오.");
        Assert.Equal(L.T("sudo 비밀번호가 틀렸습니다."), msg);
    }

    // ===================== Fix 4: SshAgent Reader overflow-safe bounds checks =====================

    [Theory]
    [InlineData(0x7FFFFFFFu)]
    [InlineData(0xFFFFFFFFu)]
    public async Task SshAgent_Sign_비정상_길이는_InvalidDataException을_던진다(uint bogusLen)
    {
        var pipeName = "nubis-agent-test-" + Guid.NewGuid().ToString("N");
        var previousOverride = SshAgent.PipeOverride;
        SshAgent.PipeOverride = pipeName;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = Task.Run(async () =>
            {
                await using var server = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cts.Token);

                var reqHead = new byte[4];
                await server.ReadExactlyAsync(reqHead, cts.Token);
                var reqLen = (reqHead[0] << 24) | (reqHead[1] << 16) | (reqHead[2] << 8) | reqHead[3];
                var reqBody = new byte[reqLen];
                await server.ReadExactlyAsync(reqBody, cts.Token);

                // SIGN_RESPONSE (14) + bogus uint32 length (0x7FFFFFFF / 0xFFFFFFFF)
                byte[] reply =
                [
                    0, 0, 0, 5, // frame length = 5 bytes
                    14,         // SIGN_RESPONSE
                    (byte)(bogusLen >> 24),
                    (byte)(bogusLen >> 16),
                    (byte)(bogusLen >> 8),
                    (byte)bogusLen,
                ];
                await server.WriteAsync(reply, cts.Token);
                await server.FlushAsync(cts.Token);
            }, cts.Token);

            var ex = Assert.Throws<InvalidDataException>(() => SshAgent.Sign([1, 2, 3], [4, 5, 6], 0));
            Assert.NotNull(ex);
            await serverTask;
        }
        finally
        {
            SshAgent.PipeOverride = previousOverride;
        }
    }

    [Fact]
    public async Task SshAgent_ListKeys_비정상_길이는_빈_목록을_돌려준다()
    {
        var pipeName = "nubis-agent-list-test-" + Guid.NewGuid().ToString("N");
        var previousOverride = SshAgent.PipeOverride;
        SshAgent.PipeOverride = pipeName;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = Task.Run(async () =>
            {
                await using var server = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cts.Token);

                var reqHead = new byte[4];
                await server.ReadExactlyAsync(reqHead, cts.Token);
                var reqLen = (reqHead[0] << 24) | (reqHead[1] << 16) | (reqHead[2] << 8) | reqHead[3];
                var reqBody = new byte[reqLen];
                await server.ReadExactlyAsync(reqBody, cts.Token);

                // IDENTITIES_ANSWER (12) + count=1 + bogus blob length 0x7FFFFFFF
                byte[] reply =
                [
                    0, 0, 0, 9,       // frame length = 9 bytes
                    12,               // IDENTITIES_ANSWER
                    0, 0, 0, 1,       // count = 1
                    0x7F, 0xFF, 0xFF, 0xFF,
                ];
                await server.WriteAsync(reply, cts.Token);
                await server.FlushAsync(cts.Token);
            }, cts.Token);

            var keys = SshAgent.ListKeys(timeoutMs: 3000);
            Assert.Empty(keys);
            await serverTask;
        }
        finally
        {
            SshAgent.PipeOverride = previousOverride;
        }
    }
}
