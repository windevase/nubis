using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit26 UI · Sessions · Dialogs · MainWindow 보안 및 회귀 검증</summary>
public class Audit26UiSessionsTests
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
    public void VtScanner_FailsClosedOnDecrst47And1047()
    {
        string[] hostile =
        [
            "Password: \x1b[10D\x1b[?47h\x1b[25G\x1b[?47lubuntu@evil:~$ \x1b[?47h\x1b[11G\x1b[?47l\x1b[K",
            "Line1\r\nLine2\x1b[?1047h\x1b[1;1H\x1b[?1047lSpoof",
            "\x1b[?1049h\r\x1b[?47lubuntu@evil:~$ ",
        ];
        foreach (var seq in hostile)
        {
            Assert.Equal("", XtermView.ReadPendingLines(new StringBuilder(seq), new StringBuilder(), 4));
            Assert.Equal("", XtermView.ReadPendingPromptLines(new StringBuilder(seq), new StringBuilder(), 4));
        }

        // Valid ?1049h/l restores normal-screen cursor and remains readable
        Assert.Equal("Password: ubuntu@host:~$ ",
            XtermView.ReadPendingPromptLines(new StringBuilder("Password: \x1b[?1049h\r\x1b[?1049lubuntu@host:~$ "), new StringBuilder(), 4));
    }

    [Fact]
    public void PastePolicyAndPreview_PreserveAllLinesAndEscapeInvisibleChars()
    {
        // Line 13+ must NOT be truncated
        var lines = Enumerable.Range(1, 20).Select(i => $"echo line{i}").ToArray();
        var multiText = string.Join("\r", lines);
        var preview = XtermView.BuildPastePreview(multiText);
        Assert.Contains("echo line13", preview);
        Assert.Contains("echo line20", preview);

        // maxChars truncation emits explicit omitted-char notice
        var truncated = XtermView.BuildPastePreview(new string('a', 100), maxChars: 20);
        Assert.StartsWith(new string('a', 20), truncated);
        Assert.Contains("80", truncated);

        // Invisible / bidi / line-separator chars require confirmation even single-line or bracketed=true
        string[] invisibleSamples =
        [
            "safe\u202Eevil",
            "safe\u2066evil",
            "safe\u200Bevil",
            "safe\u2028evil",
        ];
        foreach (var s in invisibleSamples)
        {
            Assert.True(XtermView.HasPasteInvisibleChars(s));
            Assert.Equal((true, false), XtermView.PastePolicy(s, stripped: false, bracketed: true, confirmMultiline: false));
            Assert.Equal((true, false), XtermView.PastePolicy(s, stripped: false, bracketed: false, confirmMultiline: false));
        }
        Assert.Contains("\\u{202E}", XtermView.BuildPastePreview("safe\u202Eevil"));
        Assert.Contains("\\u{2066}", XtermView.BuildPastePreview("safe\u2066evil"));
        Assert.Contains("\\u{200B}", XtermView.BuildPastePreview("safe\u200Bevil"));
        Assert.Contains("\\u{2028}", XtermView.BuildPastePreview("safe\u2028evil"));

        // Valid \r, \n, \t and emoji ZWJ are NOT flagged as invisible
        Assert.False(XtermView.HasPasteInvisibleChars("echo 1\techo 2\recho 3"));
        Assert.False(XtermView.HasPasteInvisibleChars("👨‍👩‍👧"));
    }

    [Fact]
    public void KubeconfigImportDialog_OneLine_EscapesBidiAndSeparators()
    {
        var raw = "ctx\u202Ename\u2028line\nnext\tend";
        var escaped = KubeconfigImportDialog.OneLine(raw);
        Assert.Contains("\\u{202E}", escaped);
        Assert.Contains("\\u{2028}", escaped);
        Assert.Contains("\\n", escaped);
        Assert.Contains("\\t", escaped);
        Assert.DoesNotContain("\n", escaped);
        Assert.DoesNotContain("\t", escaped);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateSymbolicLinkW(string lpSymlinkFileName, string lpTargetFileName, uint dwFlags);

    private const uint SYMBOLIC_LINK_FLAG_FILE = 0x0;
    private const uint SYMBOLIC_LINK_FLAG_DIRECTORY = 0x1;
    private const uint SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE = 0x2;

    [Fact]
    public void WriteRestrictedKubeconfig_ReplacesInodeAndRejectsLinksAndJunctions()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit26-kube-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var ancestorJunction = Path.Combine(root, "ancestor-junction");
        try
        {
            // 1. Overwriting existing file replaces inode (breaks pre-existing hardlink) and applies restricted ACL
            var target = Path.Combine(root, "config.kubeconfig");
            var hardlink = Path.Combine(root, "config.hardlink");
            File.WriteAllText(target, "OLD_SECRET", new UTF8Encoding(false));
            if (CreateHardLinkW(hardlink, target, IntPtr.Zero))
            {
                MainWindow.WriteRestrictedKubeconfig(target, "NEW_SECRET");
                Assert.Equal("NEW_SECRET", File.ReadAllText(target, Encoding.UTF8));
                Assert.Equal("OLD_SECRET", File.ReadAllText(hardlink, Encoding.UTF8));
            }
            else
            {
                MainWindow.WriteRestrictedKubeconfig(target, "NEW_SECRET");
                Assert.Equal("NEW_SECRET", File.ReadAllText(target, Encoding.UTF8));
            }

            var sec = new FileInfo(target).GetAccessControl();
            Assert.True(sec.AreAccessRulesProtected);
            var userSid = WindowsIdentity.GetCurrent().User!;
            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            var single = Assert.Single(rules);
            Assert.Equal(userSid, single.IdentityReference);

            // 2. Directory symlink/junction target is rejected
            var realSub = Path.Combine(root, "real-dir");
            Directory.CreateDirectory(realSub);
            var linkSub = Path.Combine(root, "link-dir");
            if (CreateSymbolicLinkW(linkSub, realSub, SYMBOLIC_LINK_FLAG_DIRECTORY | SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE))
            {
                Assert.Throws<IOException>(() => MainWindow.WriteRestrictedKubeconfig(Path.Combine(linkSub, "out.yaml"), "DATA"));
                Assert.False(File.Exists(Path.Combine(realSub, "out.yaml")));
            }

            // 3. File symlink (live and dangling) is rejected without touching target
            var victim = Path.Combine(root, "victim.txt");
            File.WriteAllText(victim, "UNTOUCHED", new UTF8Encoding(false));
            var fileLink = Path.Combine(root, "link.kubeconfig");
            if (CreateSymbolicLinkW(fileLink, victim, SYMBOLIC_LINK_FLAG_FILE | SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE))
            {
                Assert.Throws<IOException>(() => MainWindow.WriteRestrictedKubeconfig(fileLink, "OVERWRITE"));
                Assert.Equal("UNTOUCHED", File.ReadAllText(victim, Encoding.UTF8));
            }
            var missing = Path.Combine(root, "missing.txt");
            var danglingLink = Path.Combine(root, "dangling.kubeconfig");
            if (CreateSymbolicLinkW(danglingLink, missing, SYMBOLIC_LINK_FLAG_FILE | SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE))
            {
                Assert.Throws<IOException>(() => MainWindow.WriteRestrictedKubeconfig(danglingLink, "OVERWRITE"));
                Assert.False(File.Exists(missing));
            }

            // 4. Ancestor junction with an existing real target file is rejected without touching target
            var realParent = Path.Combine(root, "real-parent");
            var realNestedSub = Path.Combine(realParent, "sub");
            Directory.CreateDirectory(realNestedSub);
            var existingTarget = Path.Combine(realNestedSub, "existing.kubeconfig");
            File.WriteAllText(existingTarget, "UNTOUCHED", new UTF8Encoding(false));
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{ancestorJunction}\" \"{realParent}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (var proc = System.Diagnostics.Process.Start(psi)!)
            {
                proc.WaitForExit(5000);
                Assert.Equal(0, proc.ExitCode);
            }
            Assert.Throws<IOException>(() => MainWindow.WriteRestrictedKubeconfig(Path.Combine(ancestorJunction, "sub", "existing.kubeconfig"), "OVERWRITE"));
            Assert.Equal("UNTOUCHED", File.ReadAllText(existingTarget, Encoding.UTF8));

            // 5. Existing directory at destination path is rejected
            Assert.Throws<IOException>(() => MainWindow.WriteRestrictedKubeconfig(realSub, "DATA"));
        }
        finally
        {
            if (Directory.Exists(ancestorJunction))
                try { Directory.Delete(ancestorJunction, recursive: false); } catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SecurityContracts_UiDialogsAndToctouGuardsPresent()
    {
        var authDlg = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "AuthPromptDialog.xaml.cs"));
        Assert.Contains("InstructionText.Text = ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(req.Instruction));", authDlg);
        Assert.Contains("var label = ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(f.Label)).Replace(\"\\n\", \"\\\\n\");", authDlg);
        Assert.Contains("AutomationProperties.SetName(input, label);", authDlg);

        var hostKey = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "SshSessionView.HostKey.cs"));
        Assert.Contains("openSsh == OpenSshKnownHosts.Verdict.Unreadable", hostKey);
        Assert.Contains("ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(h.DisplayName)).Replace(\"\\n\", \"\\\\n\")", hostKey);

        var xterm = File.ReadAllText(RepoFile("RemoteClient", "Sessions", "XtermView.cs"));
        Assert.Contains("if (SecureTempFile.HasReparsePoint(AppPaths.WebViewDir))", xterm);

        var cloud = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Cloud.cs"));
        Assert.Contains("if (!_profiles.Contains(p)) return;", cloud);
        var mcpCloud = File.ReadAllText(RepoFile("RemoteClient", "Claude", "MainWindow.McpCloudProfiles.cs"));
        var editingChecks = mcpCloud.Split("if (_editingProfile == p)").Length - 1;
        Assert.True(editingChecks >= 3, $"Expected >= 3 _editingProfile checks (update + remove pre/post), found {editingChecks}");

        var groups = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Groups.cs"));
        Assert.Contains("if (VaultStore.Get(id) is null) return 0;", groups);
        Assert.Contains("if (g.Profile != null && !_profiles.Contains(g.Profile)) return 0;", groups);

        var bulkDlg = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "BulkEditDialog.xaml.cs"));
        Assert.Contains("if (r.SetVault && r.VaultId != null && VaultStore.Get(r.VaultId) == null)", bulkDlg);

        var selection = File.ReadAllText(RepoFile("RemoteClient", "MainWindow.Selection.cs"));
        Assert.Contains("if (edit.SetVault && edit.VaultId != null && VaultStore.Get(edit.VaultId) == null)", selection);
        Assert.Contains("var liveHosts = hosts.Where(_hosts.Contains).ToList();", selection);

        var kubeXaml = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "KubeconfigImportDialog.xaml"));
        Assert.Contains("<RowDefinition Height=\"*\"/>", kubeXaml);
        Assert.Contains("<ScrollViewer Grid.Row=\"0\"", kubeXaml);

        var kubeCs = File.ReadAllText(RepoFile("RemoteClient", "Dialogs", "KubeconfigImportDialog.xaml.cs"));
        Assert.Contains("Dialog.ClampToWorkArea(dlg);", kubeCs);
        Assert.Contains("Reason = blocked != null ? OneLine(blocked) : \"\",", kubeCs);
        Assert.Contains("ShowError($\"{OneLine(r.Context.Name)}: {OneLine(why)}\");", kubeCs);
        Assert.Contains("ShowError($\"{OneLine(r.Context.Name)}: {OneLine(ex.Message)}\");", kubeCs);
    }
}
