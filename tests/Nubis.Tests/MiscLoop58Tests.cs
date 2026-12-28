using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프30 miscF30: 이번 실행에서 리눅스로 본 기록(LinuxSeen)의 견고성 (findings29 c-01 · c-03 · c-04 · j-10), 클러스터 찾기의 끝 기록 (c-02),
/// 살아남은 변이의 반례 (i-01 · i-02)
/// </summary>
[Collection("settings")]
public sealed class MiscLoop58Tests
{
    private const string Plain = "SSH-2.0-OpenSSH_9.6", Rocky = "ID=\"rocky\"\nID_LIKE=\"rhel centos fedora\"\n";

    private static HostEntry Host() => new() { Address = "10.0.0.5", OsDistro = "rocky rhel", SshBannerOs = SshServerOs.Unix };
    private static void Banner(HostEntry h, string banner = Plain) => SshServerOs.NoteBanner(h.Id, h.Address, h.Port, h.JumpHostId, banner);
    private static bool Mark(HostEntry h) => SshServerOs.MarkProbed(h.Id, h.Address, h.Port);
    private static void Probe(HostEntry h, int epoch, Func<string?> read, string banner = Plain) =>
        SshServerOs.RunProbe(h.Id, h.Address, h.Port, h.JumpHostId, SshServerOs.ProbeGeneration(h.Id), epoch, banner, read);

    // ----- c-01 -----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void c01_읽지_못하면_다음_접속에서_다시_읽는다(bool throws)
    {
        var h = Host();
        Banner(h);
        Assert.True(Mark(h));
        Probe(h, SshServerOs.SeenEpoch, () => throws ? throw new IOException("끊김") : null);
        Assert.False(SshServerOs.LinuxSeen(h));
        Banner(h);
        Assert.True(Mark(h));
        Probe(h, SshServerOs.SeenEpoch, () => Rocky);
        Assert.True(SshServerOs.LinuxSeen(h));
        Assert.False(Mark(h));   // 끝까지 읽었으면 다시 읽지 않는다
    }

    [Fact]
    public void c01_늘_실패하는_서버는_정해진_횟수만_읽는다()
    {
        var h = Host();
        Banner(h);
        var reads = 0;
        for (var i = 0; i < 10; i++)
            if (Mark(h)) Probe(h, SshServerOs.SeenEpoch, () => { reads++; return null; });
        Assert.Equal(SshServerOs.MaxProbeTries, reads);
        SshServerOs.ForgetProbes(h.Id);
        Assert.True(Mark(h));
    }

    [Fact]
    public void c01_읽었지만_쓸_수_없는_내용이면_다시_읽지_않는다()
    {
        var h = Host();
        Banner(h);
        Assert.True(Mark(h));
        Probe(h, SshServerOs.SeenEpoch, () => "");
        Assert.False(Mark(h));
    }

    // ----- c-01 (시나리오 2) · c-04 -----

    [Fact]
    public void c04_호스트키가_바뀌기_전에_맺은_연결의_결과는_버리고_다시_읽는다()
    {
        var h = Host();
        Banner(h);
        var old = SshServerOs.SeenEpoch;
        SshServerOs.ForgetSeen();
        Banner(h);                       // 새 서버 — 배너 글은 같다
        Assert.True(Mark(h));
        Probe(h, old, () => Rocky);      // 옛 연결에서 늦게 온 결과
        Assert.False(SshServerOs.LinuxSeen(h));
        Assert.True(Mark(h));            // "읽어 봄" 만 남아 다시 못 읽는 일이 없다
        Probe(h, SshServerOs.SeenEpoch, () => Rocky);
        Assert.True(SshServerOs.LinuxSeen(h));
    }

    // ----- c-03 -----

    [Theory]
    [InlineData(null, false, OpenSshKnownHosts.Verdict.Unknown, false)]                        // 처음 보는 서버
    [InlineData("ssh-ed25519 SHA256:old", false, OpenSshKnownHosts.Verdict.Unknown, true)]     // 이 주소 · 다른 주소의 값과 다름
    [InlineData(null, true, OpenSshKnownHosts.Verdict.Unknown, true)]                          // 다른 주소에 다른 형식
    [InlineData(null, false, OpenSshKnownHosts.Verdict.Mismatch, true)]
    public void c03_신뢰하던_키와_다른_키인지_가린다(string? known, bool otherType, OpenSshKnownHosts.Verdict openSsh, bool expected) =>
        Assert.Equal(expected, SshSessionView.ReplacesTrustedKey(known, otherType, openSsh));

    [Fact]
    public void c03_바뀐_키를_받아들이면_본_기록을_버린다()
    {
        // 확인 창이 있어야 불리는 코드라 소스로 본다
        if (TestEnvironment.Source("Sessions", "SshSessionView.HostKey.cs") is not { } source) return;
        var accepted = source[source.IndexOf("if (ok == true)", StringComparison.Ordinal)..];
        var forget = accepted.IndexOf("if (replaces) SshServerOs.ForgetSeen();", StringComparison.Ordinal);
        Assert.InRange(forget, 0, accepted.IndexOf("KnownHostStore.Set(key, fp);", StringComparison.Ordinal));
    }

    // ----- j-10 -----

    [Theory]
    [InlineData("10.0.0.9", "", false)]          // 사설 IP 가 바뀜
    [InlineData("10.0.0.5", "203.0.113.9", false)]   // 공인 IP 가 바뀜
    [InlineData("10.0.0.5", "203.0.113.5", true)]
    public void j10_동기화로_주소가_바뀌면_같은_배너여도_다시_확인한다(string privateIp, string publicIp, bool kept)
    {
        var p = new CloudProfile { Provider = CloudProvider.Aws };
        var hosts = new List<HostEntry>();
        CloudInstance Inst(string priv, string pub) => new("i-1", "web", "", "running", "r", priv, pub, false, "Linux/UNIX");
        CloudSync.Apply(p, [Inst("10.0.0.5", "203.0.113.5")], hosts);
        var h = Assert.Single(hosts);
        Banner(h);
        Assert.True(SshServerOs.NoteOsRelease(h.Id, h.Port, h.JumpHostId, Plain, "rocky rhel"));
        CloudSync.Apply(p, [Inst(privateIp, publicIp)], hosts);
        Banner(h);
        Assert.Equal(kept, SshServerOs.LinuxSeen(h));
    }

    // ----- c-02 -----

    [Theory]
    [InlineData(null, "잠김", true, "요청 취소·목록 저장 실패: 잠김")]
    [InlineData("끊김", null, true, "요청 취소·오류: 끊김")]
    [InlineData(null, "잠김", false, "목록 저장 실패: 잠김")]
    [InlineData("끊김", null, false, "오류: 끊김")]
    [InlineData(null, null, true, "요청 취소로 중단 (끝난 프로필은 반영, 클러스터 3개)")]
    [InlineData(null, null, false, "클러스터 3개 (새로 1개)")]
    public void c02_취소됐어도_저장하지_못한_것을_반영이라고_적지_않는다(string? error, string? saveError, bool cancelled, string expected) =>
        Assert.Equal(expected, MainWindow.FindOutcome(new(1, 3, 1, [], saveError, error), cancelled));

    // ----- i-01 · i-02: 지금 코드는 맞고, 느슨하게 바꾸면 잡는다 -----

    [Theory]
    [InlineData("Get-Process | Select-Object Name.Foo")]
    [InlineData("Get-Process | Select-Object Id.Foo")]
    [InlineData("Get-Process | ForEach-Object { $_.Id.Foo }")]
    [InlineData("Get-Process | Select-Object Foo.Name")]
    public void i01_연쇄_속성은_모든_마디가_허용_목록에_있어야_한다(string command)
    {
        Assert.False(ReadOnlyCommands.IsReadOnly(command, CommandShell.PowerShell));
        Assert.True(ReadOnlyCommands.IsReadOnly("Get-Process | Select-Object Name", CommandShell.PowerShell));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void i02_배너가_같아도_포트나_점프_서버가_바뀌면_다시_확인한다(bool port)
    {
        var h = Host();
        Banner(h);
        Assert.True(SshServerOs.NoteOsRelease(h.Id, h.Port, h.JumpHostId, Plain, "rocky rhel"));
        Banner(h);
        Assert.True(SshServerOs.LinuxSeen(h));
        if (port) h.Port = 2222; else h.JumpHostId = Guid.NewGuid();
        Banner(h);
        Assert.False(SshServerOs.LinuxSeen(h));
    }
}
