using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>루프14 low14: 포커스만 잃은 전체 화면 (a-02) · 테스트의 키 입력이 실제 키보드의 Shift 에 흔들리지 않음 (i-01)</summary>
[Collection("ui-app")]
public class Loop14LowUiTests
{
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();

    /// <summary>메인 창과 전체 화면 창(WPF 창이 아닌 최상위 창)을 띄우고, 전체 화면이 활성일 때 뜬 승인 창에 act 를 한다</summary>
    private static void AskOverFullScreen(Action<ApprovalDialog, IntPtr> act, Action<IntPtr> after) => Run(clock =>
    {
        clock.Now = Environment.TickCount64 - 60_000;
        var owner = new Window { Width = 1000, Height = 700, Content = new TextBox() };
        owner.Show();
        using var full = new HwndSource(new HwndSourceParameters("전체 화면") { Width = 1200, Height = 800, WindowStyle = unchecked((int)0x90000000) });
        try
        {
            owner.Activate();
            Pump();
            SetActiveWindow(full.Handle);
            Pump();
            Assert.False(owner.IsActive);
            Exception? error = null;
            ApprovalDialog.Ask(owner, "서버에서 명령 실행", "설명", ["web-01 (10.0.0.5)"], "ls", "run_command", 0, d =>
                d.ContentRendered += (_, _) => d.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    try { act(d, full.Handle); }
                    catch (Exception ex) { error = ex; }
                    finally { if (d.IsVisible) d.Close(); }
                }));
            Pump();
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            after(full.Handle);
        }
        finally { owner.Close(); }
    });

    [Fact]
    public void 고르지_않은_승인_창이_취소된_뒤_전체_화면이_포커스를_잃었으면_되돌린다() => AskOverFullScreen((d, full) =>
    {
        Assert.Equal(full, GetActiveWindow());
        SetFocus(IntPtr.Zero);
        d.Close();
    }, full =>
    {
        Assert.Equal(full, GetActiveWindow());
        Assert.Equal(full, GetFocus());
    });

    [Fact]
    public void 테스트의_키_입력은_누르고_있는_Shift_에_흔들리지_않는다() => Run(clock =>
    {
        clock.Sync();
        var box = new TextBox();
        var w = new Window { Width = 300, Height = 200, Content = box };
        w.Show();
        try
        {
            w.Activate();
            box.Focus();
            Pump();
            Type(w, "123");
            SetModifiers(0x80);   // 넣은 뒤 꺼내기 전에 눌렀다
            Pump();
            Assert.Equal("123", box.Text);
        }
        finally { SetModifiers(0); w.Close(); }
    });
}

/// <summary>루프14 low14: 규칙 · 명령 파일이 아주 많아도 스킬을 가리지 않음 (b-01) · 점검의 기억은 그 스레드에서만 (i-02)</summary>
[Collection("settings")]
public sealed class Loop14LowTrustTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop14-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _store = DataDirTrust.StoreDir;

    public Loop14LowTrustTests()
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

    private static string Put(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "내용");
        return path;
    }

    private static string Open(string path)
    {
        var acl = new FileInfo(path).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(acl);
        return path;
    }

    [Theory]
    [InlineData("rules")]
    [InlineData("commands")]
    public void 바로_아래에_파일이_아주_많아도_스킬_안의_열린_파일을_알린다(string many)
    {
        var home = Path.Combine(_dir, "home");
        var config = Path.Combine(home, ".claude");
        var data = Path.Combine(home, "Nubis");
        var work = Path.Combine(data, "claude");
        Directory.CreateDirectory(work);
        for (var i = 0; i < 2100; i++) Put(Path.Combine(config, many, $"f{i:0000}.md"));
        var first = Open(Path.Combine(config, many, "f0000.md"));
        var script = Open(Put(Path.Combine(config, @"skills\s\run.ps1")));
        Assert.Equal(new[] { first, script }.Order(), ClaudeWorkFolder.Check(data, work, overridden: false, config, home).UserConfig.Order());
    }

    [Fact]
    public void 점검의_기억은_다른_스레드에서_보이지_않는다()
    {
        using var memo = CheckMemo.Begin();
        Assert.Equal("a", CheckMemo.Link("p", _ => "a"));
        Assert.True(CheckMemo.Grants("p", 1, (_, _) => true));
        Assert.Equal("a", CheckMemo.Link("p", _ => "b"));   // 이 스레드는 다시 읽지 않는다
        string? link = null;
        var open = true;
        var other = new Thread(() =>
        {
            link = CheckMemo.Link("p", _ => "b");
            open = CheckMemo.Grants("p", 1, (_, _) => false);
        });
        other.Start();
        other.Join();
        Assert.Equal("b", link);
        Assert.False(open);
    }
}
