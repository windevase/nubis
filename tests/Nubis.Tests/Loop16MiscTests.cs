using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Renci.SshNet;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프16 misc16: 포워딩 규칙을 고치는 중에 칸을 비워도 고치기가 풀리지 않음 (f-02 · a-01), 두 번 클릭 (a-02), 남는 안내 문구 (a-03), 닫을 때의 바뀜 판정 (i-05)</summary>
[Collection("ui-app")]
public class Loop16ForwardEditorTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    /// <summary>실제 편집 패널 코드를 창 없이 돌린다</summary>
    private sealed class Editor
    {
        private readonly MainWindow _w = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        private readonly StackPanel _list = new();

        public Editor(params PortForwardRule[] rules)
        {
            GC.SuppressFinalize(_w);
            Set("EdForwardList", _list);
            Set("EdForwardFormHost", new ContentControl());
            // 닫을 때 비교하는 나머지 칸들 (빈 값)
            foreach (var n in new[] { "ProtoRdp", "EdAddress", "EdPort", "EdPublicIp", "EdUsePublic", "EdLabel", "EdGroup", "EdUser", "EdPassword", "EdKey", "EdGateway", "EdTags", "EdNoNla" })
                Set(n, Activator.CreateInstance(Field(n).FieldType)!);
            Call("LoadForwardEditor", new HostEntry { PortForwards = rules.ToList() });
            Set("_editorSnapshot", Call("EditorSnapshot")!);
            Set("_editorOpen", true);
        }

        private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Any)!;
        private void Set(string name, object value) => Field(name).SetValue(_w, value);
        private object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Any)!.Invoke(_w, args);
        private PortForwardForm Form => (PortForwardForm)Field("_edForwardForm").GetValue(_w)!;
        private T Part<T>(string name) => (T)typeof(PortForwardForm).GetField(name, Any)!.GetValue(Form)!;

        public string Rules => string.Join(";", ((List<PortForwardRule>)Field("_edForwards").GetValue(_w)!).Select(r => $"{r.LocalPort}>{r.TargetPort}:{(r.Enabled ? "on" : "off")}"));
        public string? SaveError => (string?)Call("CheckEditorForwards", true);
        public bool Dirty => (bool)Call("IsHostEditorDirty")!;
        public bool Editing => Form.Editing != null;
        public string Error => Part<TextBlock>("_error").Text;
        public string SubmitText => (string)Part<Button>("_add").Content;
        public string Local { get => Part<TextBox>("_local").Text; set => Part<TextBox>("_local").Text = value; }
        public string Target { set => Part<TextBox>("_port").Text = value; }

        public void Submit() => typeof(PortForwardForm).GetMethod("OnAdd", Any)!.Invoke(Form, null);
        public void Pencil(int row) => Button(row, 0).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        /// <summary>마우스를 누른다. 버튼에 닿기 전에 버렸으면(누른 것이 되지 않으면) true</summary>
        public bool Ignores(int row, int button, int clickCount)
        {
            var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
            typeof(MouseButtonEventArgs).GetProperty("ClickCount", Any)!.SetValue(e, clickCount);
            Button(row, button).RaiseEvent(e);
            return e.Handled;
        }

        private Button Button(int row, int index) => Buttons(_list.Children[row])[index];

        private static List<Button> Buttons(DependencyObject d) => LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()
            .SelectMany(c => c is Button b ? new List<Button> { b } : Buttons(c)).ToList();
    }

    /// <summary>이름이 없고 대상이 localhost — 칸에는 포트 두 개만 채워진다</summary>
    private static PortForwardRule Bare(int local = 15432, bool on = true) => new() { LocalPort = local, TargetPort = 5432, Enabled = on };

    [Theory]
    [InlineData(true, "13306")]
    [InlineData(false, "13306")]
    [InlineData(true, "15432")]
    public void 두_포트를_모두_지우고_다시_적어도_그_규칙을_고친다(bool on, string local) => UiTestHost.Run(_ =>
    {
        var e = new Editor(Bare(on: on));
        e.Pencil(0);
        e.Local = "";
        e.Target = "";
        Assert.True(e.Editing);
        Assert.NotNull(e.SaveError);   // 빈 칸인 채로 조용히 저장되지 않는다
        e.Local = local;
        e.Target = "3306";
        e.Submit();
        Assert.Equal("", e.Error);
        Assert.Equal($"{local}>3306:{(on ? "on" : "off")}", e.Rules);
        Assert.Null(e.SaveError);
    });

    [Fact]
    public void 두_번_클릭의_둘째_클릭은_같은_자리에_새로_놓인_버튼을_누르지_않는다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(Bare(), Bare(15433));
        Assert.False(e.Ignores(0, 0, 1));
        e.Pencil(0);
        Assert.True(e.Ignores(0, 0, 2));    // ✕
        Assert.False(e.Ignores(0, 0, 1));   // 따로 누르면 취소된다
        e.Pencil(0);
        Assert.False(e.Editing);
        Assert.True(e.Ignores(0, 0, 2));    // ✕ 를 두 번 눌러 다시 고치기 시작하지 않는다
        Assert.True(e.Ignores(0, 1, 2));    // 삭제하면 다음 줄이 그 자리로 온다
        Assert.False(e.Ignores(0, 1, 1));
    });

    [Fact]
    public void 칸을_비우거나_원래_값으로_되돌리면_안내_문구도_지운다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(Bare(), Bare(15433));
        e.Local = "18080";
        e.Pencil(0);
        Assert.NotEqual("", e.Error);
        e.Local = "";
        Assert.Equal("", e.Error);

        e.Pencil(0);
        e.Local = "18080";
        e.Pencil(1);
        Assert.NotEqual("", e.Error);
        e.Local = "15432";
        Assert.Equal("", e.Error);
        Assert.True(e.Editing);
    });

    [Fact]
    public void 고치던_값이_있으면_닫을_때_바뀐_것으로_보고_취소하면_버튼_글자도_되돌린다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(Bare());
        var add = e.SubmitText;
        e.Pencil(0);
        Assert.False(e.Dirty);   // 바꾼 것이 없다
        Assert.NotEqual(add, e.SubmitText);
        e.Local = "13306";
        Assert.True(e.Dirty);
        e.Pencil(0);   // ✕
        Assert.False(e.Dirty);
        Assert.Equal(add, e.SubmitText);
        e.Pencil(0);   // 다시 연필 — 행도 되돌아와 있다
        Assert.True(e.Editing);
        Assert.Equal("15432", e.Local);
    });
}

/// <summary>루프16 misc16: 서버 모니터가 서버 응답을 기다리는 동안 UI 스레드를 막지 않음 (f-01). 응답 없는 서버는 IsConnected 에서 멈추는 가짜 연결로 흉내 낸다</summary>
[Collection("ui-app")]
public class Loop16MonitorTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    private sealed class StuckClient : SshClient
    {
        private readonly int _ui = Environment.CurrentManagedThreadId;
        public readonly ManualResetEventSlim Entered = new(), Release = new();
        public int Probes;

        public StuckClient() : base("127.0.0.1", "u", "p") =>
            typeof(ConnectionInfo).GetProperty("ServerVersion")!.SetValue(ConnectionInfo, "SSH-2.0-OpenSSH_9.6");

        /// <summary>UI 스레드가 묻는 것(SharedConnection)은 바로 답하고, 상태 명령을 보내려는 스레드는 Release 까지 멈춘다</summary>
        public override bool IsConnected
        {
            get
            {
                if (Environment.CurrentManagedThreadId == _ui) return true;
                Interlocked.Increment(ref Probes);
                Entered.Set();
                Release.Wait();
                return true;
            }
        }
    }

    private static object? Call(object? o, string method, params object?[] args) => typeof(SshSessionView).GetMethod(method, Any)!.Invoke(o, args);

    private sealed class Tab
    {
        public readonly SshSessionView View = (SshSessionView)RuntimeHelpers.GetUninitializedObject(typeof(SshSessionView));

        public Tab(SshClient client)
        {
            GC.SuppressFinalize(View);
            Set("_client", client);
            Set("_authUser", "u");
            Set("_status", SessionStatus.Connected);
            Set("_monOn", true);
            Visible(true);
        }

        public void Set(string field, object? value) => typeof(SshSessionView).GetField(field, Any)!.SetValue(View, value);
        public T Get<T>(string field) => (T)typeof(SshSessionView).GetField(field, Any)!.GetValue(View)!;

        public void Visible(bool on)
        {
            var write = typeof(UIElement).GetMethod("WriteFlag", Any)!;
            write.Invoke(View, [Enum.Parse(write.GetParameters()[0].ParameterType, "IsVisibleCache"), on]);
            Call(View, "UpdateMonitorRunning");
        }

        /// <summary>작업이 끝나고 루프가 그 결과를 처리할 때까지 화면 처리를 돌린다</summary>
        public void Finish(Task probe)
        {
            ((IAsyncResult)probe).AsyncWaitHandle.WaitOne();
            UiTestHost.Pump();
        }
    }

    [Fact]
    public void 응답_없는_서버를_기다리는_동안_UI_스레드로_바로_돌아온다() => UiTestHost.Run(_ =>
    {
        var client = new StuckClient();
        try
        {
            var tab = new Tab(client);   // 루프가 첫 명령까지 동기로 간다 — UI 를 막으면 여기서 돌아오지 않거나 Entered 가 켜지지 않는다
            var probe = tab.Get<Task>("_monProbe");
            Assert.True(client.Entered.Wait(TimeSpan.FromSeconds(60)), "상태 명령이 백그라운드에서 실행되지 않았습니다");
            Assert.False(probe.IsCompleted);

            // 숨겼다 다시 보여도 앞 명령이 끝나기 전에는 새로 보내지 않는다
            tab.Visible(false);
            tab.Visible(true);
            UiTestHost.Pump();
            Assert.Same(probe, tab.Get<Task>("_monProbe"));
            Assert.Equal(1, client.Probes);

            // 기다리는 중에 탭을 닫으면 결과를 버리고 다시 보내지 않는다
            tab.Set("_closed", true);
            Call(tab.View, "CloseMonitor");
            client.Release.Set();
            tab.Finish(probe);
            Assert.Equal(1, client.Probes);
            Assert.Null(tab.Get<string?>("_monError"));
            Assert.Equal(0, tab.Get<int>("_monFailures"));
            Assert.False(tab.Get<bool>("_monLoopActive"));
        }
        finally { client.Release.Set(); }
    });

    [Fact]
    public async Task 실행_전에_취소됐으면_연결을_건드리지_않는다()
    {
        var client = new StuckClient();
        client.Release.Set();
        var probe = (Task<(ServerSample? Sample, string? Error)>)Call(null, "ProbeServerAsync", client, new CancellationToken(true))!;
        Assert.Equal((null, null), await probe);
        Assert.Equal(0, client.Probes);
    }
}

/// <summary>루프16 misc16: ~/.claude/plugins 도 점검하고 Claude 가 고치지 못하게 함 (b-01)</summary>
[Collection("settings")]
public sealed class Loop16PluginTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop16-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;

    public Loop16PluginTests()
    {
        Directory.CreateDirectory(_dir);
        DataDirTrust.StoreDir = Path.Combine(_dir, "store");
        DataDirTrust.ForgetSessionForTests();
    }

    public void Dispose()
    {
        DataDirTrust.StoreDir = _store;
        DataDirTrust.ForgetSessionForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        var file = new FileInfo(path);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(acl);
        return file.FullName;
    }

    [Fact]
    public void 다른_사용자가_고칠_수_있는_플러그인_훅을_알리고_스킬의_몫을_쓰지_않는다()
    {
        var home = Path.Combine(_dir, "home");
        var config = Path.Combine(home, ".claude");
        var work = Directory.CreateDirectory(Path.Combine(home, "Nubis", "claude")).FullName;
        var hook = Open(Path.Combine(config, @"plugins\cache\mk\pp\1.0.0\hooks\hooks.json"));
        var list = Open(Path.Combine(config, @"plugins\installed_plugins.json"));
        var big = Directory.CreateDirectory(Path.Combine(config, @"plugins\marketplaces\mk\big")).FullName;
        for (var i = 0; i < 2100; i++) File.WriteAllText(Path.Combine(big, $"a{i:0000}.md"), "내용");
        var skill = Open(Path.Combine(config, @"skills\s\z.md"));
        for (var i = 0; i < 100; i++) File.WriteAllText(Path.Combine(config, $@"skills\s\a{i:000}.md"), "내용");
        var found = ClaudeWorkFolder.Check(Path.Combine(home, "Nubis"), work, overridden: false, config, home).UserConfig;
        Assert.Equal(new[] { hook, list, skill }.Order(), found.Order());
    }

    [Fact]
    public void 플러그인_폴더의_편집을_막는다() => Assert.Contains("~/.claude/plugins/**", ClaudeGuard.GlobalClaudeSettings);
}
