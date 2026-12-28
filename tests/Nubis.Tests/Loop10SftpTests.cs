using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프10 SFTP — 파일을 여는 답이 늦은 서버: 되돌리기가 원본을 비운 채 끝나지 않고, 남았을 수 있는 빈 파일을 알린다</summary>
public class Loop10SftpTests
{
    private static readonly byte[] Old = [.. Enumerable.Repeat((byte)'o', 450)];
    private static readonly byte[] New = [.. Enumerable.Range(0, 100_000).Select(i => (byte)i)];

    [Fact]
    public async Task 되돌리려고_여는_답이_제한보다_늦어도_원래_내용을_다시_쓴다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = New;
        var clock = new Loop7SftpTests.ManualClock();
        s.OpenAnswer = () => { clock.Advance(SftpPanel.RestoreTimeout(Old.Length) + TimeSpan.FromSeconds(10)); return Task.CompletedTask; };
        await SftpPanel.RestoreOriginalAsync(c, Old, "/d/a", clock);
        Assert.Equal(Old, s.Files["/d/a"]);
    }

    [Fact]
    public async Task 되돌리다_연_뒤에_멈추면_제한이_끊는다()
    {
        var (c, s) = FakeSftp.Create();
        s.Files["/d/a"] = Old;
        var clock = new Loop7SftpTests.ManualClock();
        s.WriteError = () => { clock.Advance(TimeSpan.FromHours(1)); return null!; };
        var big = new byte[FakeSftp.Chunk * (SftpRaw.MaxConcurrentWrites + 8)];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SftpPanel.RestoreOriginalAsync(c, big, "/d/a", clock));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 새_파일을_여는_답이_없으면_지우지_않고_남았을_수_있다고_알린다(bool mcp)
    {
        var (c, s) = FakeSftp.Create();
        s.OpenAnswer = () => Task.FromException(new SshOperationTimeoutException("open"));
        var ex = await Assert.ThrowsAsync<SftpCreateUnansweredException>(() => mcp ? McpCreate(c, "/d/new")
            : SftpPanel.UploadOneAsync(c, () => new MemoryStream(New, writable: false), "/d/new", NoProgress<UploadFileProgressReport>.Instance, CancellationToken.None, noFollowSymlink: true));
        Assert.Contains("/d/new", ex.Message);
        Assert.Contains("/d/new", s.Files.Keys);   // 늦게 온 거절이면 남의 파일이다 — 지우지 않는다
        Assert.Equal(ex.Message, McpError(ex, cancelled: false));
        Assert.Equal(ex.CancelledMessage, McpError(ex, cancelled: true));
    }

    private static Task McpCreate(SftpClient c, string path) => Task.Run(() =>
    {
        var create = typeof(MainWindow).GetMethod("CreateNewRemoteFile", BindingFlags.Static | BindingFlags.NonPublic, [typeof(SftpClient), typeof(string), typeof(Stream), typeof(CancellationToken)])!;
        try { create.Invoke(null, [c, path, new MemoryStream(New, writable: false), CancellationToken.None]); }
        catch (TargetInvocationException ex) { ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); }
    });

    private static string McpError(Exception ex, bool cancelled)
    {
        var map = typeof(MainWindow).GetMethod("MapSftpErrors", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
        Func<int> fail = () => throw ex;
        var outer = Assert.Throws<TargetInvocationException>(() => map.Invoke(null, [fail, new CancellationToken(cancelled), null]));
        return Assert.IsType<McpToolException>(outer.InnerException).Message;
    }
}

/// <summary>실제 패널의 상태 줄 — 서버의 답을 기다리는 동안과 끝난 뒤의 문구</summary>
[Collection("settings")]
public class Loop10SftpStatusTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>연결된 것으로 보이는 클라이언트 (요청은 FakeSftp 로)</summary>
    private sealed class LiveClient() : SftpClient("127.0.0.1", "u", "p")
    {
        public override bool IsConnected => true;
    }

    private static (SftpPanel, FakeSftp, SftpClient, List<string> Texts) Open()
    {
        var (c, s) = FakeSftp.Create();
        var live = new LiveClient();
        var session = typeof(SftpClient).GetField("_sftpSession", Any)!;
        session.SetValue(live, session.GetValue(c));
        var panel = new SftpPanel(() => null);
        typeof(SftpPanel).GetField("_client", Any)!.SetValue(panel, live);
        var texts = new List<string>();
        var line = UiTestHost.Field<TextBlock>(panel, "TransferText");
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(line, (_, _) => texts.Add(line.Text));
        return (panel, s, live, texts);
    }

    private static Task Call(SftpPanel p, string method, params object?[] args) => (Task)typeof(SftpPanel).GetMethod(method, Any)!.Invoke(p, args)!;

    /// <summary>UI 스레드를 돌리며 끝나기를 기다린다</summary>
    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = Task.WhenAny(task, Task.Delay(TimeSpan.FromMinutes(2))).ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        Assert.True(task.IsCompleted, "끝나지 않았습니다");
        task.GetAwaiter().GetResult();
    }

    private static List<string> SaveEdit(Action<FakeSftp, Func<string, bool>> prepare)
    {
        List<string> result = [];
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "s10-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            UiTestHost.Run(_ =>
            {
                var (panel, s, c, texts) = Open();
                s.Files["/d/app.conf"] = new byte[450];
                SftpPanel.MarkSwapReplaceUnsupported(c);
                var local = Path.Combine(dir, "app.conf");
                File.WriteAllBytes(local, new byte[100_000]);
                var at = c.GetAttributes("/d/app.conf");
                var type = typeof(SftpPanel).GetNestedType("EditSession", BindingFlags.NonPublic)!;
                var edit = Activator.CreateInstance(type)!;
                var hash = Convert.ToHexString(SHA256.HashData(new byte[450]));
                void Set(string name, object value) => type.GetProperty(name)!.SetValue(edit, value);
                Set("Remote", "/d/app.conf");
                Set("Local", local);
                Set("OpenedHash", hash);
                var server = new EditServerState(at.LastWriteTimeUtc, at.Size, hash);
                // 앞 저장이 멈춰 원래 내용을 이미 받아 둔 상태 (FakeSftp 는 내려받기를 못 한다)
                server.Failed(new byte[10], "x", new OverwriteTrace { Original = new byte[450], Truncated = true }, approved: false);
                Set("Server", server);
                UiTestHost.Field<IDictionary>(panel, "_edits")["/d/app.conf"] = edit;
                prepare(s, text => panel.Dispatcher.Invoke(() => texts.Contains(text)));
                Pump(Call(panel, "SyncEditAsync", edit));
                result = texts;
            });
        }
        finally { Directory.Delete(dir, true); }
        return result;
    }

    [Fact]
    public void 편집_저장에서_닫기의_답이_늦으면_마무리_중이라고_보이고_결과가_덮는다()
    {
        var waiting = L.F("서버가 저장을 마무리하는 중: {0}", "app.conf");
        var texts = SaveEdit((s, shown) => s.CloseAnswer = () => Task.Run(async () =>
        {
            for (var i = 0; i < 600 && !shown(waiting); i++) await Task.Delay(50);   // 안내가 보여야 답한다
        }));
        Assert.Equal(waiting, texts[^2]);
        Assert.Contains("→ 서버에 올림: app.conf", texts[^1]);
    }

    [Fact]
    public void 편집_저장이_멈춰_되돌리는_동안_보이고_실패_문구가_덮는다()
    {
        var writes = 0;
        var texts = SaveEdit((s, _) => s.WriteError = () => ++writes == 2 ? new SshException("no space") : null!);
        Assert.Contains(L.F("원래 내용으로 되돌리는 중: {0}", "app.conf"), texts);
        Assert.Contains("no space", texts[^1]);
    }

    [Fact]
    public void 취소한_뒤_여는_답이_없으면_실패가_아니라_취소로_보이고_빈_파일을_알린다()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "s10-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            UiTestHost.Run(_ =>
            {
                var (panel, s, _, texts) = Open();
                var local = Path.Combine(dir, "new.txt");
                File.WriteAllBytes(local, new byte[100]);
                s.OpenAnswer = () => Task.Run(() =>
                {
                    panel.Dispatcher.Invoke(() => typeof(SftpPanel).GetMethod("OnCancelTransfer", Any)!.Invoke(panel, [panel, new System.Windows.RoutedEventArgs()]));
                    throw new SshOperationTimeoutException("open");
                });
                Pump(Call(panel, "UploadAsync", new[] { local }, "/d"));
                Assert.Contains(new SftpCreateUnansweredException("/d/new.txt").CancelledMessage, texts);
                Assert.DoesNotContain(texts, t => t.StartsWith(L.F("업로드 실패: {0}", "")));
                Assert.Contains("/d/new.txt", s.Files.Keys);
            });
        }
        finally { Directory.Delete(dir, true); }
    }
}
