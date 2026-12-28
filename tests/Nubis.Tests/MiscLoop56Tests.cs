using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프29 miscE29: MCP 감사 기록의 시작 · 끝과 승인 방법 (g-01 · g-02 · c-03), 다시 깐 서버의 낡은 배포판 (c-01 · c-02 · f-01 · f-02),
/// 확인하지 못한 경로는 로컬이 아니다 (i-01)
/// </summary>
[Collection("settings")]
public sealed class MiscLoop56Tests
{
    // ----- g-01 · g-02 · c-03: 감사 기록 -----

    private const string Auto = "자동 승인(읽기 전용)";

    /// <summary>이 대상으로 남은 기록의 결과 칸 (순서대로)</summary>
    private static List<string> Outcomes(Action<string> act)
    {
        var target = "t-" + Guid.NewGuid().ToString("N");
        act(target);
        var lines = File.ReadAllLines(AuditLog.FilePath);
        return Enumerable.Range(1, lines.Length - 1).Where(i => lines[i].Contains(target)).Select(i => lines[i - 1].Split(" | ", 2)[1]).ToList();
    }

    private static McpAudit New(string target, bool auto) => new("sftp_read", [target], "파일 읽기: /var/log/x", auto);

    [Theory]
    [InlineData(true, Auto + "·실행 안 함 (주소가 바뀜)")]
    [InlineData(false, "승인 후 취소 (주소가 바뀜)")]
    public void g01_c03_재확인에서_멈춘_기록은_승인_방법을_지어내지_않는다(bool auto, string expected) =>
        Assert.Equal([expected], Outcomes(t => New(t, auto).Stopped("주소가 바뀜")));

    [Theory]
    [InlineData(true, Auto)]
    [InlineData(false, "승인")]
    public void g02_어떻게_끝나도_승인_방법과_함께_한_줄이_남는다(bool auto, string how)
    {
        List<string> Run(Func<Task<int>> work) => Outcomes(t =>
        {
            try { New(t, auto).RunAsync(work, n => $"읽음 {n}").GetAwaiter().GetResult(); } catch (Exception) { }
        });
        Assert.Equal([$"{how}·읽음 3"], Run(() => Task.FromResult(3)));
        Assert.Equal([$"{how}·실패: 원격 경로에 권한이 없습니다."], Run(() => throw new McpToolException("원격 경로에 권한이 없습니다.")));
        Assert.Equal([$"{how}·실패: 연결 거부"], Run(() => Task.FromException<int>(new InvalidOperationException("연결 거부"))));
        Assert.Equal([$"{how}·시간 초과: 응답 없음"], Run(() => throw new McpToolException("응답 없음", new SshOperationTimeoutException("x"))));
        Assert.StartsWith($"{how}·요청 취소로 중단: ", Assert.Single(Run(() => Task.FromCanceled<int>(new CancellationToken(true)))));
    }

    [Fact]
    public void g02_예외는_그대로_올린다()
    {
        var thrown = new McpToolException("x");
        Outcomes(t => Assert.Same(thrown, Assert.ThrowsAny<Exception>(() => New(t, true).RunAsync<int>(() => throw thrown, _ => "").GetAwaiter().GetResult())));
    }

    [Fact]
    public void g02_요청이_취소됐으면_바뀐_예외도_취소로_적고_한_일을_밝힌다()
    {
        // SFTP 취소는 McpToolException 으로 바뀌어 온다
        Assert.Equal("요청 취소로 중단", McpAudit.EndText(new McpToolException("요청이 취소되어 중단했습니다."), cancelled: true));
        Assert.Equal(["승인·실패 (파일 3개 받음): 끊김"], Outcomes(t => New(t, false).Failed(new IOException("끊김"), "파일 3개 받음")));
    }

    [Fact]
    public void c03_실행_단계가_있는_도구는_공용_기록을_쓴다()
    {
        // 승인 창과 서버 · 클러스터가 있어야 불리는 코드라 소스로 본다. 직접 적으면 자동 승인이 "승인" 으로 남거나 끝이 빠진다
        var direct = new Dictionary<string, (string File, string[] Tools)>
        {
            ["k8s"] = ("MainWindow.McpK8s.cs", ["run_kubectl"]),
            ["manage"] = ("MainWindow.McpK8sManage.cs", ["test_k8s_cluster"]),
            ["forward"] = ("MainWindow.McpPortForward.cs", ["add_port_forward"]),
            ["sftp"] = ("MainWindow.McpSftp.cs", ["sftp_list", "sftp_read", "sftp_panel_navigate"]),
            ["terminal"] = ("MainWindow.McpTerminal.cs", ["send_to_terminal"]),
        };
        foreach (var (file, tools) in direct.Values)
        {
            if (TestEnvironment.Source("Claude", file) is not { } source) return;
            foreach (var tool in tools)
            {
                Assert.DoesNotContain($"AuditLog.Write(\"{tool}\"", source);
                Assert.Contains($"new McpAudit(\"{tool}\"", source);
            }
        }
        var k8s = TestEnvironment.Source("Claude", "MainWindow.McpK8s.cs")!;
        Assert.DoesNotContain("승인 후 취소", k8s);
        Assert.Equal(2, k8s.Split("audit.Stopped(staleWhy)").Length - 1);
        // 목록 · 읽기의 첫 시도와 실제 경로를 다시 승인받은 시도가 모두 끝을 남긴다
        var sftp = TestEnvironment.Source("Claude", "MainWindow.McpSftp.cs")!;
        Assert.Equal(sftp.Split("WithSftp(t, ").Length - 1, sftp.Split("udit.RunAsync(() => WithSftp(t, ").Length - 1);
    }

    // ----- c-01 · f-01: 저장된 배포판만으로는 리눅스로 확인되지 않는다 -----

    private const string Plain = "SSH-2.0-OpenSSH_9.6", UbuntuBanner = "SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13";

    private static HostEntry Saved(string? distro, string? cloudOs = null) =>
        new() { Address = "10.0.0.5", OsDistro = distro, SshBannerOs = SshServerOs.Unix, Os = cloudOs, CloudProfileId = cloudOs == null ? null : Guid.NewGuid() };

    private static bool PsAuto(HostEntry h, string command = "ps -ef") => McpHelpers.IsReadOnlyOnAll(command, [h], [], useCmd: false, knownHosts: null);

    private static void Connect(HostEntry h, string banner, string? osRelease = null)
    {
        SshServerOs.NoteBanner(h.Id, h.Address, h.Port, h.JumpHostId, banner);
        if (osRelease != null) SshServerOs.NoteOsRelease(h.Id, h.Port, h.JumpHostId, banner, osRelease);
    }

    [Fact]
    public void f01_배너에_이름이_없는_OS_로_다시_깔면_옛_배포판을_믿지_않는다()
    {
        var h = Saved("ubuntu debian");
        Assert.False(PsAuto(h));                    // 앱을 켠 뒤 아직 접속하지 않음 — 그사이 다시 깔았을 수 있다
        Connect(h, Plain);                          // OpenBSD: 배너에 이름이 없고 os-release 도 없다
        Assert.False(PsAuto(h));
        Assert.True(PsAuto(h, "ps aux"));           // 배포판과 상관없는 조회는 그대로 자동
        Assert.True(PsAuto(h, "uptime"));
    }

    [Theory]   // 정상 리눅스 서버: 무엇을 하면 ps -ef 가 다시 자동이 되는가
    [InlineData("ubuntu debian", null, UbuntuBanner, null, true)]                       // Ubuntu · Debian: 아무 명령이나 한 번
    [InlineData("rocky rhel", null, Plain, "rocky rhel", true)]                         // 배너에 이름이 없는 배포판: 터미널 탭 한 번
    [InlineData("rocky rhel", null, Plain, null, false)]                                // run_command 만 쓰면 승인
    [InlineData("amzn fedora", "Amazon Linux 2023", null, null, true)]                  // 클라우드가 배포판을 알려 주면 접속하지 않아도
    [InlineData("amzn fedora", "Linux/UNIX", Plain, null, false)]
    [InlineData("pfsense", "Ubuntu 22.04", UbuntuBanner, null, false)]                  // 모르는 배포판은 클라우드 글로 넘어가지 않는다
    public void f01_정상_서버는_이번_실행에서_한_번_보면_다시_자동이다(string distro, string? cloudOs, string? banner, string? osRelease, bool expected)
    {
        var h = Saved(distro, cloudOs);
        if (banner != null) Connect(h, banner, osRelease);
        Assert.Equal(expected, PsAuto(h));
    }

    [Fact]
    public void f01_서버가_바뀐_신호가_있으면_이번에_본_것도_버린다()
    {
        var h = Saved("rocky rhel");
        Connect(h, Plain, "rocky rhel");
        Assert.True(SshServerOs.MarkProbed(h.Id, h.Address, h.Port));
        Connect(h, Plain);
        Assert.True(PsAuto(h));                     // 같은 배너로 다시 접속 — 유지
        Assert.False(SshServerOs.MarkProbed(h.Id, h.Address, h.Port));

        Connect(h, "SSH-2.0-OpenSSH_9.9");          // 앱을 켜 둔 채 다시 깔았다
        Assert.False(PsAuto(h));
        SshServerOs.NoteOsRelease(h.Id, h.Port, null, Plain, "rocky rhel");   // 옛 연결에서 늦게 온 결과
        Assert.False(PsAuto(h));
        Assert.True(SshServerOs.MarkProbed(h.Id, h.Address, h.Port));         // os-release 를 다시 읽는다

        Connect(h, "SSH-2.0-OpenSSH_9.9", "rocky rhel");
        Assert.True(PsAuto(h));
        h.Port = 2222;                              // 다른 서버를 가리키게 바꿈
        Assert.False(PsAuto(h));
        h.Port = 22;
        h.JumpHostId = Guid.NewGuid();
        Assert.False(PsAuto(h));
        h.JumpHostId = null;
        Assert.True(PsAuto(h));
        SshServerOs.ForgetProbes(h.Id);
        Assert.False(PsAuto(h));
    }

    [Fact]
    public void f01_신뢰하던_호스트키가_바뀌거나_지워지면_다시_확인한다()
    {
        var key = $"{Guid.NewGuid():N}:22";
        var h = Saved("rocky rhel");
        KnownHostStore.Set(key, "ssh-ed25519 SHA256:old");
        Connect(h, Plain, "rocky rhel");
        KnownHostStore.Set(key, "ssh-ed25519 SHA256:old");
        KnownHostStore.Set("new-" + key, "ssh-ed25519 SHA256:other");   // 처음 보는 서버
        Assert.True(PsAuto(h));
        KnownHostStore.Set(key, "ssh-ed25519 SHA256:new");
        Assert.False(PsAuto(h));                    // 같은 배너의 다른 OS 로 다시 깔았어도
        Connect(h, Plain, "rocky rhel");
        KnownHostStore.Remove(key);
        Assert.False(PsAuto(h));
        KnownHostStore.Remove("new-" + key);
    }

    [Fact]
    public void f01_터미널도_저장된_배포판만으로는_확인하지_않는다()
    {
        Assert.False(McpHelpers.IsReadOnlyInSession("ps -ef", CommandShell.Sh, "ubuntu debian", false, null, SshServerOs.Unix, null));
        if (TestEnvironment.Source("Claude", "MainWindow.McpTerminal.cs") is { } terminal)
            Assert.Contains("IsReadOnlyInSession(t, shell, distro, SshServerOs.LinuxSeen(storedHost),", terminal);
    }

    // ----- c-02 · f-02 -----

    [Theory]
    [InlineData("freebsd", UbuntuBanner, true)]
    [InlineData("ghostbsd freebsd", "SSH-2.0-OpenSSH_9.2p1 Debian-2+deb12u3", true)]
    [InlineData("linuxmint ubuntu debian", UbuntuBanner, false)]
    [InlineData("rocky rhel", UbuntuBanner, false)]
    public void f02_리눅스라는_배너는_저장된_BSD_를_바꾼다(string saved, string banner, bool replaced) =>
        Assert.Equal(replaced, ServerOsKind.ShouldStore(saved, ServerOsKind.FromBanner(banner), fromOsRelease: false));

    // ----- i-01 -----

    [Fact]
    public void i01_경로를_정리하지_못하면_로컬이라고_하지_않는다()
    {
        const string path = "C:\\a\0b\\c";
        Assert.Throws<ArgumentException>(() => NetworkLinkGuard.NetworkTarget(path));
        Assert.False(NetworkLinkGuard.StaysLocal(path));
    }
}
