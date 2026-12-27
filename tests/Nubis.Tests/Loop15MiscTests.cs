using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프15 misc15: 호스트 편집의 포워딩 규칙을 고치는 동안 규칙이 사라지거나(f-01) 켜지지(f-02) 않음</summary>
[Collection("ui-app")]
public class Loop15ForwardEditorTests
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
            Field("EdForwardList").SetValue(_w, _list);
            Field("EdForwardFormHost").SetValue(_w, new ContentControl());
            Call("LoadForwardEditor", new HostEntry { PortForwards = rules.ToList() });
        }

        private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Any)!;
        private object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Any)!.Invoke(_w, args);
        private PortForwardForm Form => (PortForwardForm)Field("_edForwardForm").GetValue(_w)!;
        private TextBox Box(string name) => (TextBox)typeof(PortForwardForm).GetField(name, Any)!.GetValue(Form)!;

        public string Rules => string.Join(";", ((List<PortForwardRule>)Field("_edForwards").GetValue(_w)!).Select(r => $"{r.Name}:{r.LocalPort}:{(r.Enabled ? "on" : "off")}"));
        public string? SaveError => (string?)Call("CheckEditorForwards", true);
        public string Error => ((TextBlock)typeof(PortForwardForm).GetField("_error", Any)!.GetValue(Form)!).Text;
        public string Port { get => Box("_local").Text; set => Box("_local").Text = value; }
        public string Name { get => Box("_name").Text; set => Box("_name").Text = value; }
        public string TargetPort { set => Box("_port").Text = value; }
        public string Host { set => Box("_host").Text = value; }

        /// <summary>행의 첫 버튼 — 연필 (고치는 중인 행이면 취소)</summary>
        public void Pencil(int row) => Click(row, 0);
        public void Delete(int row) => Click(row, 1);
        public void Submit() => typeof(PortForwardForm).GetMethod("OnAdd", Any)!.Invoke(Form, null);

        private void Click(int row, int button) => Buttons(_list.Children[row])[button].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        private static List<Button> Buttons(DependencyObject d) => LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()
            .SelectMany(c => c is Button b ? new List<Button> { b } : Buttons(c)).ToList();
    }

    private static PortForwardRule A(bool on = true) => new() { LocalPort = 15432, TargetHost = "db1", TargetPort = 5432, Name = "A", Enabled = on };
    private static PortForwardRule B(bool on = true, int port = 16379) => new() { LocalPort = port, TargetHost = "redis", TargetPort = 6379, Name = "B", Enabled = on };

    [Fact]
    public void 고치다가_다른_규칙의_연필을_눌러도_규칙이_사라지지_않는다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(A(), B());
        e.Pencil(0);
        Assert.Equal("A:15432:on;B:16379:on", e.Rules);
        Assert.Null(e.SaveError);   // 바꾼 것이 없으면 그대로 저장해도 된다
        e.Pencil(1);
        Assert.Equal("B", e.Name);
        e.Name = "B2";
        e.Submit();
        Assert.Equal("A:15432:on;B2:16379:on", e.Rules);
        Assert.Null(e.SaveError);
        Assert.Equal("", e.Port);
    });

    [Fact]
    public void 고치던_값이_있으면_다른_연필이_덮어쓰지_않고_안내한다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(A(), B());
        e.Pencil(0);
        e.Name = "A2";
        e.Pencil(1);
        Assert.Equal("A2", e.Name);
        Assert.NotEqual("", e.Error);
        Assert.NotNull(e.SaveError);
        e.Submit();
        Assert.Equal("A2:15432:on;B:16379:on", e.Rules);
        Assert.Null(e.SaveError);
    });

    [Fact]
    public void 새로_적던_값도_연필이_덮어쓰지_않는다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(A());
        e.Port = "18080";
        e.Pencil(0);
        Assert.Equal("18080", e.Port);
        Assert.Equal("", e.Name);
        Assert.NotEqual("", e.Error);
        e.TargetPort = "80";
        e.Submit();
        Assert.Equal("A:15432:on;:18080:on", e.Rules);   // 고치기가 아니라 추가
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 고치기를_취소하면_원래_규칙이_남고_이어_적은_값은_새_규칙이다(bool byClearing) => UiTestHost.Run(_ =>
    {
        var e = new Editor(A(), B());
        e.Pencil(0);
        if (byClearing) e.Port = e.Host = e.TargetPort = e.Name = "";
        else e.Pencil(0);
        Assert.Equal("", e.Port);
        Assert.Equal("A:15432:on;B:16379:on", e.Rules);
        Assert.Null(e.SaveError);
        e.Port = "18080";
        e.TargetPort = "80";
        e.Submit();
        Assert.Equal("A:15432:on;B:16379:on;:18080:on", e.Rules);
    });

    [Fact]
    public void 고치던_규칙을_삭제하면_칸도_비운다() => UiTestHost.Run(_ =>
    {
        var e = new Editor(A(), B());
        e.Pencil(0);
        e.Delete(0);
        Assert.Equal("B:16379:on", e.Rules);
        Assert.Equal("", e.Port);
        Assert.Null(e.SaveError);
    });

    [Theory]
    [InlineData(16379)]
    [InlineData(15432)]   // 같은 로컬 포트를 번갈아 켜는 구성
    public void 꺼_둔_규칙은_고쳐도_꺼진_채로_둔다(int port) => UiTestHost.Run(_ =>
    {
        var e = new Editor(A(), B(on: false, port));
        e.Pencil(1);
        e.Name = "B2";
        e.Submit();
        Assert.Equal("", e.Error);
        Assert.Equal($"A:15432:on;B2:{port}:off", e.Rules);
    });
}

/// <summary>루프15 misc15: 지침 폴더 바로 아래의 파일이 많고 전체 한도를 넘어도 열린 파일을 알림 (b-01 · b-02 · i-04)</summary>
[Collection("settings")]
public sealed class Loop15WalkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop15-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;
    private string Config => Path.Combine(_dir, "home", ".claude");

    public Loop15WalkTests()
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

    private void Fill(string folder, string prefix, string extension, int count)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Config, folder)).FullName;
        for (var i = 0; i < count; i++) File.WriteAllText(Path.Combine(dir, $"{prefix}{i:0000}{extension}"), "내용");
    }

    private string Open(string relative)
    {
        var file = new FileInfo(Path.Combine(Config, relative));
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        file.SetAccessControl(acl);
        return file.FullName;
    }

    private string[] Reported()
    {
        var home = Path.Combine(_dir, "home");
        var data = Path.Combine(home, "Nubis");
        var work = Directory.CreateDirectory(Path.Combine(data, "claude")).FullName;
        return ClaudeWorkFolder.Check(data, work, overridden: false, Config, home).UserConfig.Order().ToArray();
    }

    [Theory]
    [InlineData("agents")]
    [InlineData("commands")]
    [InlineData("rules")]
    public void 바로_아래_파일과_스킬_파일이_서로의_몫을_쓰지_않는다(string folder)
    {
        Fill(folder, "a", ".md", 150);
        for (var s = 0; s < 40; s++) Fill($@"skills\s{s:00}", "f", ".md", 48);   // 폴더까지 1,960개 — 바로 아래 파일까지 같이 세면 한도(2,000)를 넘는다
        var direct = Open($@"{folder}\a0149.md");
        var skill = Open(@"skills\s39\f0047.md");
        Assert.Equal(new[] { direct, skill }.Order(), Reported());
    }

    [Fact]
    public void 기타_파일이_먼저_나와도_실행_파일을_뒤로_미루지_않는다()
    {
        Fill("commands", "a", ".txt", 101);
        Fill("commands", "z", ".ps1", 101);
        Fill(@"skills\s", "f", ".md", 2100);
        var script = Open(@"commands\z0100.ps1");
        Assert.Equal(new[] { script }, Reported());
    }

    [Fact]
    public void 묶음의_순위는_항목을_다_모은_뒤에_정한다()
    {
        Fill("commands", "a", ".txt", 1);
        Fill("commands", "z", ".ps1", 1);
        Fill("rules", "r", ".md", 2100);   // 바로 아래 파일의 한도를 혼자 채운다
        var script = Open(@"commands\z0000.ps1");
        Assert.Equal(new[] { script }, Reported());
    }
}
