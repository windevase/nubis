using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프28 path28: 링크 대상을 Windows 와 다르게 읽던 것 — 절대 대상의 .. · / (b-01), 짝 없는 대리 글자 (b-02), NUL (b-03).
/// 다시 깐 서버의 낡은 배포판 (f-01 · g-01 · c-01), 자동 승인 판정의 연결과 감사 문구 (g-02 · i-01), kubectl 파일 인자의 안내 (a-01 · a-02).
/// 네트워크 링크는 바꿔 끼운 것이거나 192.0.2.x 로 가며, 검사 함수의 반환값만 본다. 실제로 여는 것은 이 PC 안의 링크뿐이다
/// </summary>
[Collection("settings")]
public sealed class PathLoop54Tests : IDisposable
{
    private const string Share = @"\\192.0.2.154\s", NtShare = @"\??\UNC\192.0.2.154\s";

    private readonly string _dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "Nubis.Tests", "path28-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<string> _made = new();
    private readonly Func<string, string?> _readLink = NetworkLinkGuard.ReadLink;

    public PathLoop54Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        NetworkLinkGuard.ReadLink = _readLink;
        // 링크부터 하나씩 — 한꺼번에 지우면 정션의 대상(192.0.2.x)에 접속하려 한다
        foreach (var link in Enumerable.Reverse(_made))
            try { Directory.Delete(link); } catch { }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Plain(string p) => p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p[4..] : p;

    private static Func<string, string?> Links(params (string Path, string Target)[] links) =>
        p => links.FirstOrDefault(l => l.Path.Equals(Plain(p), StringComparison.OrdinalIgnoreCase)).Target;

    // ----- b-01 · b-03: 바꿔 끼운 링크 -----

    [Theory]
    [InlineData(@"\??\C:\d\T\..\f")]
    [InlineData(@"\??\C:\d\T\.\..\f")]
    [InlineData(@"\??\C:\d\T\x\..\..\f")]
    [InlineData(@"\??\C:\d\.\f")]
    [InlineData(@"\??\C:\d\..")]
    [InlineData(@"\??\C:\d\T\a/../../f")]
    [InlineData(@"\??\C:/d/f")]
    [InlineData(@"T\a/../../f")]
    [InlineData("../f")]
    [InlineData("C:/e")]
    [InlineData("//192.0.2.154/s")]   // 상대 표시로만 나올 수 있는 글자 — 어디인지 몰라도 로컬은 아니다
    [InlineData("T\\a\0b")]
    [InlineData("\\??\\C:\\d\\T\\a\0b")]
    [InlineData("f\0")]
    public void b01_b03_정해진_모양이_아닌_링크_대상은_로컬로_보지_않는다(string target)
    {
        foreach (var rest in new[] { "", @"\g" })
        {
            var to = NetworkLinkGuard.NetworkTarget(@"C:\d\A" + rest, Links((@"C:\d\A", target), (@"C:\d\T", NtShare)));
            Assert.NotNull(to);
            Assert.True(NetworkLinkGuard.IsDevice(to), to);   // 어디인지 모르는 경로 — 업로드는 승인도 묻지 않고 거부한다
            Assert.Null(NetworkLinkGuard.Unc(to));
        }
    }

    [Fact]
    public void b01_풀지_않는_경로에_적힌_점도_접지_않는다() =>
        // \\?\ 로 적은 경로의 .. 는 Windows 도 접지 않는다 — 링크 A 를 푼 뒤에 T 를 지워 버리면 안 된다
        Assert.NotNull(NetworkLinkGuard.NetworkTarget(@"\\?\C:\d\A\T\..\f", Links((@"C:\d\A", @"\??\C:\e"), (@"C:\e\T", NtShare))));

    [Theory]
    [InlineData(@"\??\C:\Users\me\repo", @"C:\Users\me\repo")]
    [InlineData(@"\??\C:\Users\me\repo\", @"C:\Users\me\repo\")]
    [InlineData(@"\??\D:\", @"D:\")]
    [InlineData(@"\??\C:\e\..b\a..b\...c", @"C:\e\..b\a..b\...c")]
    [InlineData(@"..\x", @"C:\x")]
    [InlineData(@"..\..\x", @"C:\x")]
    [InlineData(@".\x", @"C:\d\x")]
    [InlineData(@"T\..\M", @"C:\d\M")]   // 상대 대상의 .. 는 Windows 도 글자로 접는다 — T 를 지나지 않는다
    [InlineData(@"\e\x", @"C:\e\x")]
    public void b01_정상_링크는_그대로_푼다(string target, string end)
    {
        var seen = "";
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\d\A", Links((@"C:\d\A", target), (@"C:\d\T", NtShare)), enter: p => { seen = p; return true; }));
        Assert.Equal(end, seen);
    }

    // ----- b-02 -----

    /// <summary>REPARSE_DATA_BUFFER. symlink 가 아니면 정션</summary>
    private static byte[] Data(string target, bool symlink, bool relative = false)
    {
        var name = MemoryMarshal.AsBytes(target.AsSpan()).ToArray();
        var data = new List<byte>();
        void U16(int v) => data.AddRange(BitConverter.GetBytes((ushort)v));
        data.AddRange(BitConverter.GetBytes(symlink ? 0xA000000Cu : 0xA0000003u));
        U16((symlink ? 12 : 8) + 2 * (name.Length + 2));
        U16(0);
        U16(0); U16(name.Length); U16(name.Length + 2); U16(name.Length);
        if (symlink) data.AddRange(BitConverter.GetBytes(relative ? 1 : 0));
        foreach (var part in new[] { name, new byte[2], name, new byte[2] }) data.AddRange(part);   // 실제 이름, 보여 주기용 이름
        return data.ToArray();
    }

    [Theory]
    [InlineData("\uD800")]
    [InlineData("M\uD800\\L")]
    [InlineData("\uDC00x")]
    [InlineData("a\0b")]
    [InlineData("한글 😀")]
    public void b02_링크_대상의_글자를_바꾸지_않고_읽는다(string name)
    {
        Assert.Equal(name, ReparsePoint.Parse(Data(name, symlink: true, relative: true)));
        Assert.Equal(@"\??\C:\" + name, ReparsePoint.Parse(Data(@"\??\C:\" + name, symlink: true)));
        Assert.Equal(@"\??\C:\" + name, ReparsePoint.Parse(Data(@"\??\C:\" + name, symlink: false)));
    }

    [Fact]
    public void b03_확인하다가_실패한_경로는_로컬이_아니다()
    {
        var file = Path.Combine(_dir, "a~b");
        File.WriteAllText(file, "x");
        Assert.Equal(file, McpHelpers.FinalPath(file));
        NetworkLinkGuard.ReadLink = p => Plain(p) == file ? throw new ArgumentException("x") : null;
        Assert.True(McpImport.IsUncLike(McpHelpers.FinalPath(file)));
        Assert.True(NetworkLinkGuard.IsDevice(McpSftpRules.UploadNetworkTarget(file)!));
        Assert.NotNull(ImportPathGuard.ForBase(_dir)(file));
        Assert.NotNull(McpHelpers.BlockedUploadReason(file, AppPaths.DataDir));
        Assert.False(Kubectl.CommandExists(file));
    }

    // ----- 실제 링크 -----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>링크를 만든다 (대상 글자를 그대로 쓴다). 권한이 없으면 false</summary>
    private bool Make(string name, string target, bool symlink, bool relative = false)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        _made.Add(path);
        var data = Data(target, symlink, relative);
        using var h = CreateFileW(path, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (!h.IsInvalid && DeviceIoControl(h, 0x000900A4 /* FSCTL_SET_REPARSE_POINT */, data, data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero)) return true;
        var error = Marshal.GetLastWin32Error();
        Assert.True(symlink && error is 1314 or 5, $"{name}: {new Win32Exception(error).Message}");
        TestEnvironment.CannotRun("심볼릭 링크를 만들 권한이 없음");
        return false;
    }

    /// <summary>검사하는 모든 입구가 path(폴더 링크) 안의 파일을 열지 않고 거부한다</summary>
    private void AssertRefused(string path)
    {
        var file = Path.Combine(path, "x.exe");
        Assert.NotNull(NetworkLinkGuard.NetworkTarget(file));
        Assert.True(McpImport.IsUncLike(McpHelpers.FinalPath(file)));
        Assert.NotNull(ImportPathGuard.ForBase(_dir)(file));
        Assert.NotNull(KubeFileGuard.Blocked(file, file, AppPaths.DataDir, AppPaths.RootDir, "client-certificate", _dir));
        Assert.NotNull(McpSftpRules.UploadNetworkTarget(file));
        Assert.NotNull(McpSftpRules.UnapprovedNetworkReason(file, []));
        Assert.NotNull(KubectlArgs.FileArgReason(file, []));
        Assert.False(Kubectl.CommandExists(file));
    }

    [Fact]
    public void b01_b03_실제_정션을_모든_입구가_거부한다()
    {
        Make("T", NtShare, symlink: true);   // 권한이 없으면 보통 폴더로 남는다 — 아래 정션은 그래도 거부해야 한다
        Make("Dots", $@"\??\{_dir}\T\..\f", symlink: false);
        Make("Slash", $@"\??\{_dir}\T\a/../../f", symlink: false);
        Make("Zero", $"\\??\\{_dir}\\T\\a\0b", symlink: false);
        foreach (var name in new[] { "Dots", "Slash", "Zero" })
        {
            var path = Path.Combine(_dir, name);
            AssertRefused(path);
            Assert.NotNull(McpHelpers.BlockedUploadReason(Path.Combine(path, "a.txt"), AppPaths.DataDir));
        }
    }

    [Fact]
    public void b02_짝_없는_대리_글자인_이름의_네트워크_링크를_알아낸다()
    {
        if (!Make("\uD800", NtShare, symlink: true)) return;
        Directory.CreateDirectory(Path.Combine(_dir, "M\uD800"));
        if (!Make("M\uD800\\L", NtShare, symlink: true)) return;
        Make("A", $@"\??\{_dir}\{'\uD800'}", symlink: false);
        Make("B", "\uD800", symlink: true, relative: true);
        Make("C", $@"\??\{_dir}\M{'\uD800'}\L", symlink: false);
        foreach (var name in new[] { "A", "B", "C" })
        {
            Assert.Equal(Share + @"\x.exe", NetworkLinkGuard.NetworkTarget(Path.Combine(_dir, name, "x.exe")));
            AssertRefused(Path.Combine(_dir, name));
        }
    }

    [Fact]
    public void ssh_config_의_Include_도_따라가지_않는다()
    {
        Make("T", Path.Combine(@"\??\" + _dir, "real"), symlink: false);
        File.WriteAllText(Path.Combine(_dir, "inc"), "Host included\n  HostName 192.0.2.1\n");
        // 접으면 옆의 보통 파일 inc 로 보인다
        Make("Dots", $@"\??\{_dir}\T\..", symlink: false);
        var config = Path.Combine(_dir, "config");
        File.WriteAllText(config, "Include ./Dots/inc\nHost own\n  HostName 192.0.2.2\n");
        Assert.NotNull(ImportPathGuard.ForBase(_dir)(Path.Combine(_dir, "Dots", "inc")));
        Assert.Equal(["own"], SshConfigImport.ParseFile(config).Hosts.Select(h => h.Name));
    }

    /// <summary>Windows 가 여는 이 PC 안의 링크는 막지 않고, 같은 곳으로 푼다</summary>
    [Fact]
    public void 이_PC_안의_링크는_Windows_와_같게_푼다()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub", "in"));
        Directory.CreateDirectory(Path.Combine(_dir, "M"));
        File.WriteAllText(Path.Combine(_dir, "M", "f"), "x");
        var tail = _dir[2..];   // \Users\…
        var up = string.Concat(Enumerable.Repeat(@"..\", _dir.Count(c => c == '\\') + 1));   // sub 아래의 링크에서 드라이브 루트까지
        (string Name, string Target, bool Relative)[] links =
        [
            ("abs", $@"\??\{_dir}\M", false), ("abs-end", $@"\??\{_dir}\M\", false), ("root", tail + @"\M", true),
            ("up", @"..\M", true), ("gone", @"nope\..\..\M", true), ("dot", @".\..\M", true), ("in", @"in\..\..\M", true),
            ("top", up + tail[1..] + @"\M", true), ("over", @"..\..\" + up + tail[1..] + @"\M", true), ("root-dots", tail + @"\nope\..\M", true),
            ("abs-dots", $@"\??\{_dir}\sub\..\M", false), ("abs-dot", $@"\??\{_dir}\.\M", false), ("abs-slash", $@"\??\{_dir}/M", false),
            ("slash", "../M", true), ("zero", "..\\M\0", true), ("abs-zero", $"\\??\\{_dir}\\M\0", false),
        ];
        var opened = new List<string>();
        foreach (var (name, target, relative) in links)
        {
            if (!Make(@"sub\" + name, target, symlink: true, relative)) return;
            var file = Path.Combine(_dir, "sub", name, "f");
            var end = "";
            var to = NetworkLinkGuard.NetworkTarget(file, enter: p => { end = p; return true; });
            if (!File.Exists(file)) continue;
            opened.Add(name);
            Assert.True(to == null, name);
            Assert.True(File.Exists(end), $"{name}: {end}");
            Assert.Equal(Path.Combine(_dir, "M", "f"), McpHelpers.FinalPath(file), ignoreCase: true);
        }
        Assert.Equal("abs abs-end root up gone dot in top root-dots", string.Join(' ', opened));
        if (Make(@"sub\J", $@"\??\{_dir}\M", symlink: false)) Assert.Null(ImportPathGuard.ForBase(_dir)(Path.Combine(_dir, "sub", "J", "f")));
    }

    // ----- f-01 · g-01 · c-01: 저장된 배포판 -----

    private const string FreeBsdBanner = "SSH-2.0-OpenSSH_9.7 FreeBSD-20240806";

    [Theory]
    [InlineData(FreeBsdBanner, "freebsd")]
    [InlineData("SSH-2.0-OpenSSH_9.6 NetBSD_Secure_Shell-20231220-hpn13v14-lpk", "netbsd")]
    [InlineData("SSH-2.0-OpenSSH_9.9 OpenBSD", "openbsd")]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13", "ubuntu")]
    [InlineData("SSH-2.0-OpenSSH_9.6", null)]
    public void f01_배너의_OS_이름(string banner, string? expected) => Assert.Equal(expected, ServerOsKind.FromBanner(banner));

    [Fact]
    public void f01_배너가_리눅스가_아니라고_하면_저장된_배포판을_바꾼다()
    {
        var h = new HostEntry { Address = "10.0.0.5", Port = 22, OsDistro = "ubuntu debian", SshBannerOs = SshServerOs.Unix };
        var generation = SshServerOs.ProbeGeneration(h.Id);
        Assert.True(SshServerOs.ShouldApplyDistro(h, "10.0.0.5", 22, null, ServerOsKind.FromBanner(FreeBsdBanner)!, false, generation));
        // 배포판이 다른 정도의 배너 짐작 · 이미 아는 BSD 파생판은 덮지 않는다
        Assert.False(ServerOsKind.ShouldStore("linuxmint ubuntu debian", "ubuntu", fromOsRelease: false));
        Assert.False(ServerOsKind.ShouldStore("ghostbsd freebsd", "freebsd", fromOsRelease: false));
        // SFTP 가 보여 준 os-release 가 배너와 어긋나면 배너를 따른다
        Assert.False(ServerOsKind.AgreesWithBanner("ubuntu debian", FreeBsdBanner));
        Assert.True(ServerOsKind.AgreesWithBanner("freebsd", FreeBsdBanner));
        Assert.True(ServerOsKind.AgreesWithBanner("linuxmint ubuntu debian", "SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13"));
        Assert.True(ServerOsKind.AgreesWithBanner("rocky rhel", null));
    }

    [Fact]
    public void f01_Windows_배너면_저장된_배포판을_버린다()
    {
        var h = new HostEntry { Address = "10.0.0.5", OsDistro = "ubuntu debian", SshBannerOs = SshServerOs.Unix };
        Assert.False(SshServerOs.ApplyBanner(h, SshServerOs.Unix));
        Assert.Equal("ubuntu debian", h.OsDistro);
        Assert.True(SshServerOs.ApplyBanner(h, SshServerOs.Windows));
        Assert.Equal((SshServerOs.Windows, null), (h.SshBannerOs, h.OsDistro));
        Assert.False(SshServerOs.ApplyBanner(h, SshServerOs.Windows));
        Assert.True(SshServerOs.ApplyBanner(h, null));   // 알 수 없는 배너는 예전 판정을 지운다
        Assert.Null(h.SshBannerOs);
    }

    [Theory]
    [InlineData("ubuntu debian", null, SshServerOs.Unix, true)]
    [InlineData("ubuntu debian", "Linux/UNIX", SshServerOs.Unix, true)]
    [InlineData("ubuntu debian", null, SshServerOs.Windows, false)]
    [InlineData("ubuntu debian", "FreeBSD 14", SshServerOs.Unix, false)]
    [InlineData("ubuntu debian", "Windows Server 2022", null, false)]
    [InlineData(null, "Ubuntu 22.04", SshServerOs.Windows, false)]
    public void f01_서로_어긋나면_리눅스로_확인된_것이_아니다(string? distro, string? cloudOs, string? banner, bool expected) =>
        Assert.Equal(expected, ServerOsKind.IsConfirmedLinux(distro, cloudOs, banner, seen: true));

    [Fact]
    public void g01_로그인하는_동안_점프_서버가_바뀌면_배포판을_버린다()
    {
        var (jump, moved) = (Guid.NewGuid(), Guid.NewGuid());
        var h = new HostEntry { Address = "10.0.0.5", Port = 22, JumpHostId = jump };
        var generation = SshServerOs.ProbeGeneration(h.Id);
        Assert.True(SshServerOs.ShouldApplyDistro(h, "10.0.0.5", 22, jump, "ubuntu debian", true, generation));
        h.JumpHostId = moved;
        // 세대가 같아도(무효화를 놓쳐도) 점프 서버가 다르면 다른 서버다
        Assert.False(SshServerOs.ShouldApplyDistro(h, "10.0.0.5", 22, jump, "ubuntu debian", true, generation));
        Assert.False(SshServerOs.SameEndpoint(h, "10.0.0.5", 22, jump));
        Assert.True(SshServerOs.SameEndpoint(h, "10.0.0.5", 22, moved));
        // 접속을 시작할 때의 세대로 견준다
        h.ResetDetectedOsOnTargetChange();
        h.JumpHostId = jump;
        Assert.False(SshServerOs.ShouldApplyDistro(h, "10.0.0.5", 22, jump, "ubuntu debian", true, generation));
    }

    [Fact]
    public void g01_탭은_접속을_시작할_때의_세대와_대상을_넘긴다()
    {
        // 실제 로그인이 있어야 불리는 코드라 소스로 본다
        if (TestEnvironment.Source("Sessions", "SshSessionView.Connect.cs") is not { } connect || TestEnvironment.Source("Sessions", "SshSessionView.Sftp.cs") is not { } sftp) return;
        Assert.Contains("ProbeDistroAfterSftpAsync(connected, bannerAddr, bannerPort, bannerJump, bannerGen, gen)", connect);
        Assert.True(connect.IndexOf("bannerGen = SshServerOs.ProbeGeneration", StringComparison.Ordinal) < connect.IndexOf("await Task.Run", connect.IndexOf("bannerGen =", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.Contains("SshServerOs.ProbeDistro(_host.Id, address, port, jumpHostId, probeGen, client)", sftp);
    }

    // ----- i-01 · g-02: 자동 승인 판정에 리눅스 확인이 들어가는지 -----

    /// <summary>이번 실행에서 접속해 distro 를 읽은 서버 (배너에는 OS 이름이 없음)</summary>
    private static HostEntry Server(string? distro, string? banner = SshServerOs.Unix)
    {
        var h = new HostEntry { Address = "10.0.0.5", OsDistro = distro, SshBannerOs = banner };
        SshServerOs.NoteBanner(h.Id, h.Address, h.Port, null, "SSH-2.0-OpenSSH_9.6");
        if (distro != null) SshServerOs.NoteOsRelease(h.Id, h.Port, null, "SSH-2.0-OpenSSH_9.6", distro);
        return h;
    }

    [Fact]
    public void i01_run_command_는_모든_대상이_리눅스일_때만_ps_e_를_자동_승인한다()
    {
        static bool Auto(string command, params HostEntry[] ssh) => McpHelpers.IsReadOnlyOnAll(command, ssh, [], useCmd: false, knownHosts: null);
        var (ubuntu, bsd, unknown) = (Server("ubuntu debian"), Server("freebsd"), Server(null));
        Assert.True(Auto("ps -ef", ubuntu, Server("rocky rhel")));
        foreach (var other in new[] { bsd, unknown })
        {
            Assert.False(Auto("ps -ef", other));
            Assert.False(Auto("ps -ef", ubuntu, other));
            Assert.False(Auto("ps -ef", other, ubuntu));
            Assert.True(Auto("uptime", ubuntu, other));
        }
        Assert.False(Auto("uptime", ubuntu, Server("ubuntu", banner: null)));   // sh 인지 모르는 서버
        Assert.False(McpHelpers.IsReadOnlyOnAll("uptime", [ubuntu], [new HostEntry { Protocol = Protocol.Rdp }], useCmd: true, knownHosts: null));
    }

    [Fact]
    public void i01_터미널_입력도_그_탭의_배포판으로_판정한다()
    {
        Assert.True(McpHelpers.IsReadOnlyInSession("ps -ef", CommandShell.Sh, "ubuntu debian", true, null, SshServerOs.Unix, null));
        Assert.False(McpHelpers.IsReadOnlyInSession("ps -ef", CommandShell.Sh, "freebsd", true, null, SshServerOs.Unix, null));
        Assert.False(McpHelpers.IsReadOnlyInSession("ps -ef", CommandShell.Sh, null, true, null, SshServerOs.Unix, null));
        Assert.True(McpHelpers.IsReadOnlyInSession("uptime", CommandShell.Sh, null, true, null, SshServerOs.Unix, null));
    }

    [Fact]
    public void i01_g02_두_도구가_그_판정과_같은_기록_문구를_쓴다()
    {
        // 창과 서버가 있어야 불리는 코드라 소스로 본다
        if (TestEnvironment.Source("Claude", "MainWindow.McpRunCommand.cs") is not { } run || TestEnvironment.Source("Claude", "MainWindow.McpTerminal.cs") is not { } terminal) return;
        Assert.Contains("McpHelpers.IsReadOnlyOnAll(command, linux, windows, useCmd, knownHosts)", run);
        Assert.Contains("McpHelpers.IsReadOnlyInSession(t, shell, distro,", terminal);
        foreach (var source in new[] { run, terminal }) Assert.DoesNotContain("ReadOnlyCommands.IsReadOnly(", source);
        // 승인 뒤의 네 기록(시작 · 취소 · 오류 · 끝)이 모두 같은 접두어로 시작한다
        Assert.Contains("approval = McpHelpers.ApprovalForAudit(autoApproved)", run);
        Assert.Equal(4, run.Split("auditLabels, command, $\"{approval}·실행").Length - 1);
        Assert.DoesNotContain("\"승인·", run);
        Assert.Equal(("자동 승인(읽기 전용)", "승인"), (McpHelpers.ApprovalForAudit(true), McpHelpers.ApprovalForAudit(false)));
    }

    [Fact]
    public void i01_비밀번호_없이_시작한_sudo_의_실패는_틀렸다고_하지_않는다()
    {
        const string oneTry = "sudo: maximum 1 incorrect authentication attempts";
        var ex = new SharedSftpClient.ServerCommandException("x", oneTry, new Exception("y"));
        Assert.Contains(oneTry, SudoSftp.StartFailure(ex, null).Message);
        Assert.Equal(L.T("sudo 비밀번호가 틀렸습니다."), SudoSftp.StartFailure(ex, [1]).Message);
    }

    // ----- a-01 · a-02 -----

    [Fact]
    public void a01_patch_file_의_대괄호는_이름_그대로다()
    {
        var file = Path.Combine(_dir, "[prod]", "p.yaml");
        Assert.Null(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file", file]));
        Assert.Contains("[ 가 없는 이름", KubectlArgs.FileArgReason(file, []));
        // 보호 폴더는 그대로 막는다
        Assert.NotNull(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file", @".kube\config"]));
        Assert.NotNull(KubectlArgs.Validate(["patch", "deploy", "a", "--patch-file", @".[k]ube\..\.kube\config"]));
    }

    [Theory]
    [InlineData("HTTPS://example.com/a.yaml", true)]
    [InlineData("Http://example.com/a.yaml", true)]
    [InlineData("file://c/a.yaml", true)]
    [InlineData("https://example.com/a.yaml", false)]
    [InlineData("http://x/../../.kube/config", false)]
    public void a02_주소를_거부하는_이유를_맞게_알린다(string value, bool list)
    {
        var why = KubectlArgs.FileArgReason(value, [], list);
        Assert.NotNull(why);
        Assert.Contains("(URL)", why);
        Assert.Contains("(URL)", KubectlArgs.FileArgReason(value, [@"C:\x"], list: false));
    }
}
