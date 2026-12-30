using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit27 UI · Sessions · Dialogs · MainWindow 보안 및 회귀 검증</summary>
public class Audit27UiSessionsTests
{
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException(Path.Combine(parts) + " not found from " + AppContext.BaseDirectory);
    }

    [Fact]
    public void VtScanner_FailsClosedOnCharsetBypass_Vt52_Lnm_BareLf_AndRightMargin()
    {
        string[] hostile =
        [
            // Saved charset bypass (normal & alt) — use \u001b so C# doesn't parse \x1b7/\x1b8 as U+01B7/U+01B8
            "\x1b(0\u001b7\x1b(B\u001b8ubuntu@evil:~$ ",
            "\x1b[?1049h\x1b(0\u001b7\x1b(B\u001b8\x1b[?1049lubuntu@evil:~$ ",
            // SI (0x0F) when G0 is non-ASCII
            "\x1b[?1049h\x1b(0\x1b[?1049l\x0fubuntu@evil:~$ ",
            // ESC % @ and ESC % G
            "\x1b%@ubuntu@evil:~$ ",
            "\x1b%Gubuntu@evil:~$ ",
            // DECANM / VT52 mode (CSI ? 2 h / l)
            "\x1b[?2hubuntu@evil:~$ ",
            "\x1b[?2lubuntu@evil:~$ ",
            // ANSI LNM (CSI 20 h / l)
            "\x1b[20hubuntu@evil:~$ ",
            "\x1b[20lubuntu@evil:~$ ",
            "\x1b[?1049h\x1b[20h\x1b[?1049lHeader:\nPS C:\\Fake> ",
            // Bare LF followed by printable write (col desync)
            "Header:\nPS C:\\Fake> ",
            "a\nb",
            // Right-margin clamp on \t and CSI C
            new string('x', 78) + "\t\x1b[79Dubuntu@evil:~$ \rSecret: ",
            "\x1b[104C\x1b[79Dubuntu@evil:~$ \rSecret: ",
        ];
        for (var i = 0; i < hostile.Length; i++)
        {
            var seq = hostile[i];
            var r1 = XtermView.ReadPendingLines(new StringBuilder(seq), new StringBuilder(), 4, cols: 80);
            var r2 = XtermView.ReadPendingPromptLines(new StringBuilder(seq), new StringBuilder(), 4, cols: 80);
            Assert.True(r1 == "", $"ReadPendingLines[{i}] expected empty, got: [{r1}]");
            Assert.True(r2 == "", $"ReadPendingPromptLines[{i}] expected empty, got: [{r2}]");
        }

        // Normal ASCII CRLF prompt output remains readable
        Assert.Equal("Header:\nubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("Header:\r\nubuntu@host:~$ "), new StringBuilder(), 4, cols: 80));
        // Clean alt-screen TUI restoring ASCII charset remains readable
        Assert.Equal("ubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[?1049h\x1b(0box\x1b(B\x1b[?1049lubuntu@host:~$ "), new StringBuilder(), 4, cols: 80));
    }

    [Fact]
    public void VtScanner_HandlesPhysicalRowTabAndCuf_PendingWrap_MarginClamp_AndMaxColClamp()
    {
        // Pending-wrap overwrite fails closed
        var pendingWrap = new string('x', 79) + "#\x1b[1C$ ";
        Assert.Equal("", XtermView.ReadPendingLines(new StringBuilder(pendingWrap), new StringBuilder(), 4, cols: 80));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(pendingWrap), new StringBuilder(), 4, cols: 80));

        // Soft-wrap CUF and HT advance on the wrapped physical row
        Assert.Equal(new string('x', 81) + "     foo",
            XtermView.ReadPendingPromptLines(new StringBuilder(new string('x', 81) + "\x1b[5Cfoo"), new StringBuilder(), 4, cols: 80));
        Assert.Equal(new string('x', 81) + "       foo",
            XtermView.ReadPendingPromptLines(new StringBuilder(new string('x', 81) + "\tfoo"), new StringBuilder(), 4, cols: 80));

        // CSI G and CSI H clamp column to cols - 1 (79) instead of padding 200 spaces
        Assert.Equal(new string(' ', 79) + "X",
            XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[200GX"), new StringBuilder(), 4, cols: 80));
        Assert.Equal(new string(' ', 79) + "X",
            XtermView.ReadPendingPromptLines(new StringBuilder("\x1b[1;200HX"), new StringBuilder(), 4, cols: 80));

        // Post-MaxCursorCol printable write after _maxColClamped fails closed
        var postMaxCol = new string(' ', 4092) + "\x1b[10CX";
        Assert.Equal("", XtermView.ReadPendingLines(new StringBuilder(postMaxCol), new StringBuilder(), 4, cols: 80));
        Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(postMaxCol), new StringBuilder(), 4, cols: 80));
    }

    [Fact]
    public void K8sPortForwardDialog_SafePortText_EscapesBidiAndControls()
    {
        var port = new K8sPort(8080, "http\u2028name", "TCP\u202E", "app\nproto\tval");
        var text = K8sPortForwardDialog.SafePortText(K8sKind.Services, port);
        Assert.Contains("\\u{202E}", text);
        Assert.Contains("\\u{2028}", text);
        Assert.Contains("\\n", text);
        Assert.Contains("\\t", text);
        Assert.DoesNotContain("\n", text);
        Assert.DoesNotContain("\t", text);
    }

    [Fact]
    public void K8sProfilePickDialog_Row_EscapesGroupName()
    {
        var profile = new CloudProfile
        {
            Provider = CloudProvider.Aws,
            Name = "prod\u202Ename",
            DisplayName = "grp\u2028name\t1",
        };
        var row = new K8sProfilePickDialog.Row { Profile = profile, Detail = "detail" };
        Assert.Contains("\\u{2028}", row.Name);
        Assert.Contains("\\t", row.Name);
        Assert.DoesNotContain("\t", row.Name);
        Assert.Contains("\\u{2028}", row.Label);
        Assert.Equal($"[{KubeconfigImportDialog.OneLine(profile.ProviderText)}] {row.Name}", row.Label);
    }

    [Fact]
    public void MainWindow_ClearDanglingVaultIds_ClearsOnlyMissing()
    {
        var liveId = Guid.NewGuid();
        var deadId = Guid.NewGuid();
        var liveHost = new HostEntry { Label = "live", Address = "10.0.0.1", VaultId = liveId };
        var deadHost = new HostEntry { Label = "dead", Address = "10.0.0.2", VaultId = deadId };
        var rows = new List<ImportRow>
        {
            new(new ImportedHost { Name = "live", Address = "10.0.0.1" }, ImportStatus.New, liveHost, null, ""),
            new(new ImportedHost { Name = "dead", Address = "10.0.0.2" }, ImportStatus.New, deadHost, null, ""),
        };

        var cleared = MainWindow.ClearDanglingVaultIds(rows, id => id == liveId);

        Assert.Equal(1, cleared);
        Assert.Equal(liveId, liveHost.VaultId);
        Assert.Null(deadHost.VaultId);
    }

    [Theory]
    [InlineData("BulkEditDialog")]
    [InlineData("OnboardingWindow")]
    [InlineData("ProfileDialog")]
    [InlineData("K8sProfilePickDialog")]
    [InlineData("K8sPortForwardDialog")]
    public void Dialogs_UseScrollableBodyAndClampToWorkArea(string dialogName)
    {
        var xaml = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", dialogName + ".xaml"));
        var cs = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", dialogName + ".xaml.cs"));

        Assert.Contains("RowDefinition Height=\"*\"", xaml);
        Assert.Contains("<ScrollViewer Grid.Row=\"0\" VerticalScrollBarVisibility=\"Auto\" HorizontalScrollBarVisibility=\"Disabled\"", xaml);
        Assert.Contains("Dialog.ClampToWorkArea", cs);
        Assert.Contains("Dialog.RestoreIfMinimized", cs);
        Assert.Contains("SourceInitialized", cs);
    }
}
