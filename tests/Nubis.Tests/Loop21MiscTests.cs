using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프21 misc21: 시간 초과 · 계정 잠금은 틀린 비밀번호가 아니다 (g-01 · f-01)</summary>
public sealed class Loop21SudoTests : IDisposable
{
    private const string Lock = "The account is locked due to 3 failed logins.\n(10 minutes left to unlock)\n";
    private const string Wrong = "Sorry, try again.\nsudo: no password was provided";
    private readonly object _connection = new();
    private readonly SftpClient _client = new("127.0.0.1", "u", "p");
    private readonly List<string> _sent = [], _asked = [];
    /// <summary>다음 확인의 답 (null 이면 시간 초과). 비면 right 만 통과</summary>
    private readonly Queue<string?> _next = new();

    public void Dispose() => _client.Dispose();

    private string? Open(string login, string? cached = null, string? typed = null)
    {
        static string Tag(string c, string name) => c[c.IndexOf(name, StringComparison.Ordinal)..].Split('=')[0] + "=";
        var server = new SudoSftp.Server(_connection,
            c => c.Contains("NUBIS_SFTP_") ? (0, Tag(c, "NUBIS_SFTP_") + "/usr/lib/sftp-server", "")
                : c.Contains("NUBIS_HOME_") ? (0, Tag(c, "NUBIS_HOME_") + "/srv/deploy", "") : (1, "", "sudo: a password is required"),
            (_, pw) =>
            {
                _sent.Add(pw);
                if (_next.TryDequeue(out var error)) return error == null ? throw new SshOperationTimeoutException("늦음") : (1, "", error);
                return pw == "right" ? (0, "", "") : (1, "", Wrong);
            }, (_, _) => _client);
        return SudoSftp.OpenOn(server, "deploy", login, cached, reason => { _asked.Add(reason); return typed; }).Password;
    }

    private string Fails(string login, string? cached = null, string? typed = null) => Assert.Throws<SudoSftp.SudoException>(() => { Open(login, cached, typed); }).Message;

    [Fact]
    public void 통과한_비밀번호는_시간_초과_뒤에도_자동으로_다시_쓴다()
    {
        Assert.Equal("right", Open("", "right"));
        _next.Enqueue(null);
        Assert.Contains("제때 응답하지 않아", Fails("", "right"));
        Assert.Equal("right", Open("", "right"));   // MCP 처럼 묻지 않는 호출
        Assert.Empty(_asked);
    }

    [Fact]
    public void 답이_없던_비밀번호는_자동으로는_안_보내고_직접_입력하면_보낸다()
    {
        _next.Enqueue(null);
        Fails("right");
        Assert.Contains("취소", Fails("right"));
        Assert.Single(_sent);
        Assert.Equal("right", Open("right", typed: "right"));
        Assert.Equal(new[] { "", "" }, _asked);   // 틀렸다고 하지 않는다
        Assert.Equal("right", Open("right"));     // 통과한 뒤로는 자동으로도
        Assert.Equal(3, _sent.Count);
    }

    [Fact]
    public void 잠긴_계정이면_다른_후보를_보내지_않고_알리며_풀리면_다시_쓴다()
    {
        _next.Enqueue(Lock + Wrong);
        Assert.Contains("잠가", Fails("right", "other"));
        Assert.Equal(new[] { "other" }, _sent);
        Assert.Empty(_asked);
        _next.Enqueue(Lock + Wrong);
        Assert.Contains("잠가", Fails("", typed: "right"));
        Assert.Equal("right", Open("right", typed: "right"));   // 풀린 뒤에도 자동으로는 안 보낸다 (루프22 j-03)
        Assert.Equal("right", Open("right"));
    }

    [Fact]
    public void 통과했던_비밀번호가_거절되면_직접_입력할_때만_다시_보낸다()
    {
        Open("right");
        _next.Enqueue(Wrong);   // 글 없이 잠긴 계정, 또는 그 사이 바뀐 비밀번호
        Fails("right");
        Fails("right");
        Assert.Equal(2, _sent.Count);
        Assert.Equal("right", Open("right", typed: "right"));
    }

    [Fact]
    public void 진짜_거절은_직접_입력해도_다시_보내지_않는다()
    {
        _next.Enqueue(Wrong + "\n" + Lock);   // 이번에 틀려서 잠겼다
        Assert.Contains("틀렸습니다", Fails("bad", typed: "bad"));
        Assert.Contains("틀렸습니다", Fails("", typed: "bad"));
        Assert.Single(_sent);
    }
}

/// <summary>루프21 misc21: 상대 경로의 기준 (a-01 · c-04) · 비밀번호 창이 떠 있는 동안 끊김 (a-02 · f-02) · 다시 연결된 뒤의 옛 결과 (i-01)</summary>
[Collection("settings")]
public class Loop21RunAsTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    [Theory]
    [InlineData("/home/deploy", "", "/home/deploy")]
    [InlineData("/home/deploy", "app.conf", "/home/deploy/app.conf")]
    [InlineData("/home/deploy", "../x", "/home/deploy/../x")]
    [InlineData("/home/deploy", "/etc/hosts", "/etc/hosts")]
    [InlineData("/", "etc", "/etc")]
    [InlineData(null, "app.conf", "app.conf")]   // 로그인 계정: 서버가 푸는 그대로
    [InlineData(null, "", "/home/kk")]
    public void a01_경로는_바꾼_사용자의_홈_기준이다(string? runAsHome, string path, string expected)
    {
        var client = (SharedSftpClient)typeof(SharedSftpClient).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke([new PasswordConnectionInfo("127.0.0.1", "kk", "p"), new object()]);
        var field = typeof(SftpClient).GetField("_sftpSession", Any)!;
        field.SetValue(client, DispatchProxy.Create(field.FieldType, typeof(Loop20RunAsTests.HomeSftp)));
        client.RunAsHome = runAsHome;
        Assert.Equal(expected, SharedSftpClient.FromHome(client, path));
    }

    [Fact]
    public void a01_읽기와_받기도_목록과_같은_기준을_쓴다()
    {
        // 승인 창과 실제 서버가 있어야 불리는 코드라 소스로 본다
        if (TestEnvironment.Source("Claude", "MainWindow.McpSftp.cs") is { } read) Assert.DoesNotContain("c.Get(path)", read);
        if (TestEnvironment.Source("Claude", "MainWindow.McpSftpTransfer.cs") is { } download)
        {
            Assert.Contains("var from = SharedSftpClient.FromHome(c, path)", download);
            Assert.DoesNotContain("c.GetAttributes(path)", download);
            Assert.DoesNotContain("Get(path,", download);
        }
    }

    private static object? Field(SftpPanel p, string name) => typeof(SftpPanel).GetField(name, Any)!.GetValue(p);

    private static bool Switch(SftpPanel panel)
    {
        var t = panel.RunAsAsync("deploy");
        for (var i = 0; !t.IsCompleted; i++) { Assert.True(i < 12_000, "끝나지 않음"); UiTestHost.Pump(); Thread.Sleep(10); }
        return t.Result;
    }

    private sealed class Channel : SftpClient
    {
        public readonly ManualResetEventSlim Closed = new();
        public Channel() : base("127.0.0.1", "u", "p") { }
        public override bool IsConnected => true;
        protected override void Dispose(bool disposing) { base.Dispose(disposing); Closed.Set(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void i01_묻는_사이_다시_연결됐으면_옛_연결에_열린_것을_버린다(bool reconnected) => UiTestHost.Run(_ =>
    {
        // 점프 서버를 거치는 호스트라 별도 연결로는 넘어가지 않는다
        var host = new HostEntry { Address = "127.0.0.1", Jump = new HostEntry { Address = "127.0.0.1" } };
        var opened = new Channel();
        var panel = new SftpPanel(() => (host, "kk", ""));
        panel.OpenSudo = (_, _, _, _, _) =>
        {
            if (reconnected) panel.ResetRunAs();
            return (opened, "/home/deploy", "secret");
        };
        Assert.Equal(!reconnected, Switch(panel));
        Assert.Equal(reconnected ? null : "deploy", panel.RunAs);
        Assert.Equal(reconnected ? null : "secret", panel.CachedSudoPassword);
        Assert.Equal(!reconnected, panel.Home == "/home/deploy");
        Assert.Same(reconnected ? null : opened, Field(panel, "_client"));
        if (reconnected) Assert.True(opened.Closed.Wait(TimeSpan.FromMinutes(1)), "옛 채널을 닫지 않음");
        opened.Dispose();
    });

    [Fact]
    public void a02_묻는_사이_끊기면_별도_로그인으로_넘어가지_않는다() => UiTestHost.Run(_ =>
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var logins = 0;
        var accepting = new Thread(() =>
        {
            try { while (true) { using var s = listener.AcceptSocket(); Interlocked.Increment(ref logins); } }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { }
        }) { IsBackground = true };
        accepting.Start();

        var session = typeof(BaseClient).GetProperty("Session", Any)!;
        using var live = new SshClient("127.0.0.1", "u", "p");
        using var dropped = new SshClient("127.0.0.1", "u", "p");
        session.SetValue(live, DispatchProxy.Create(session.PropertyType, typeof(Loop19MonitorTests.ConnectedSsh)));
        var shell = live;
        var host = new HostEntry { Address = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        var panel = new SftpPanel(() => (host, "kk", "pw"), null, () => shell);
        var asked = 0;
        panel.OpenSudo = (_, _, _, _, _) => { asked++; shell = dropped; throw new SudoSftp.SudoException("취소"); };
        Assert.False(Switch(panel));
        listener.Stop();
        accepting.Join();
        session.SetValue(live, null);
        Assert.Equal(1, asked);
        Assert.Equal(0, logins);
        Assert.Contains("터미널 연결을 기다리는 중", panel.MessageText.Text);
        panel.ResetRunAs();   // 다시 연결되면 다시 전환할 수 있다
        Assert.False(panel.RunAsFailed("deploy"));
    });
}
