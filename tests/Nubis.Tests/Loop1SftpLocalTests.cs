using System;
using System.IO;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프1 SFTP — 이 PC 쪽: 연결 프로그램 판정 · 실행 경로 · 임시 폴더 권한과 정리 (sftp-08·10·12, sec-input-01·03, sec-secrets-03)</summary>
public class Loop1SftpLocalTests
{
    private static string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "loop1-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void 테스트의_임시_폴더는_사용자의_TEMP_가_아니다()
    {
        Assert.NotEqual("", TestDataDir.UserTemp);
        var user = Path.Combine(TestDataDir.UserTemp, "Nubis");
        foreach (var d in new[] { SftpPanel.NubisTempRoot, SftpPanel.EditTempRoot, SftpPanel.OpenTempRoot, SftpPanel.DragTempRoot })
        {
            Assert.False(SftpPanel.IsUnder(d, user));
            Assert.NotEqual(user, d, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("\"C:\\Windows\\pyw.exe\" \"%L\" %*", true)]
    [InlineData("C:\\Program Files\\nodejs\\node.exe \"%1\"", true)]
    [InlineData("\"C:\\Python\\python3.12.exe\" \"%1\"", true)]
    [InlineData("cmd /c start \"\" \"%1\"", true)]
    [InlineData("\"C:\\Program Files\\AutoHotkey\\v2\\AutoHotkey64.exe\" \"%1\"", true)]
    [InlineData("C:\\Windows\\System32\\WScript.exe \"%1\" %*", true)]
    [InlineData("\"%1\" %*", true)]
    [InlineData("\"C:\\Program Files\\Notepad++\\notepad++.exe\" \"%1\"", false)]
    [InlineData("\"C:\\Tools\\node\\viewer.exe\" \"%1\"", false)]
    [InlineData("C:\\Windows\\system32\\NOTEPAD.EXE %1", false)]
    [InlineData("rundll32.exe \"C:\\Program Files\\Windows Photo Viewer\\PhotoViewer.dll\", ImageView_Fullscreen %1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void 연결_프로그램이_파일을_실행하는지_본다(string? command, bool expected) => Assert.Equal(expected, SftpPanel.IsScriptHostCommand(command));

    [Fact]
    public void PATHEXT_에_있는_확장자를_찾는다()
    {
        Assert.True(SftpPanel.IsInPathExt(".xyz", ".COM;.EXE; .XYZ ;"));
        Assert.False(SftpPanel.IsInPathExt(".xy", ".COM;.EXE;.XYZ"));
        Assert.False(SftpPanel.IsInPathExt(".exe", null));
    }

    [Fact]
    public void 메모장과_탐색기는_전체_경로로_실행한다()
    {
        foreach (var p in new[] { SftpPanel.NotepadPath, SftpPanel.ExplorerPath })
        {
            Assert.True(Path.IsPathFullyQualified(p));
            Assert.True(File.Exists(p), p);
        }
    }

    [Fact]
    public void 이미_보호된_임시_폴더는_권한을_다시_걸지_않는다()
    {
        var root = NewDir();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        bool Private() => SftpPanel.HasPrivateAcl(new DirectoryInfo(root).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access), identity.User);
        Assert.False(Private());   // 상속받은 권한
        SftpPanel.EnsureProtectedTempRoot(root, Path.Combine(root, "sftp", "h"));
        Assert.True(Private());

        // 다른 계정의 권한이 더해지면 다시 건다
        var info = new DirectoryInfo(root);
        var sec = info.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
        sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(sec);
        Assert.False(Private());
        SftpPanel.EnsureProtectedTempRoot(root, root);
        Assert.True(Private());
        Directory.Delete(root, true);
    }

    private static string Copy(string dir, DateTime timeUtc)
    {
        Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "shadow");
        File.WriteAllText(f, "root:x");
        File.SetLastWriteTimeUtc(f, timeUtc);
        File.SetAttributes(f, FileAttributes.ReadOnly);
        Directory.SetCreationTimeUtc(dir, timeUtc);
        Directory.SetLastWriteTimeUtc(dir, timeUtc);
        return dir;
    }

    [Fact]
    public void 오래된_열기_사본만_지운다()
    {
        var root = NewDir();
        var now = DateTime.UtcNow;
        var old = Copy(Path.Combine(root, "host", "a"), now - TimeSpan.FromHours(3));
        var fresh = Copy(Path.Combine(root, "host", "b"), now - TimeSpan.FromMinutes(5));
        SftpPanel.CleanupOpenTemp(root, now);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
        RemoveTree(root);
    }

    [Fact]
    public void 오래된_끌어내기_사본만_지운다()
    {
        var root = NewDir();
        var now = DateTime.UtcNow;
        var old = Copy(Path.Combine(root, "a"), now.AddDays(-2));
        var fresh = Copy(Path.Combine(root, "b"), now.AddHours(-1));
        var stillWriting = Copy(Path.Combine(root, "c"), now.AddDays(-2));
        File.WriteAllText(Path.Combine(stillWriting, "part"), "x");
        SftpPanel.CleanupDragTemp(root, now.AddDays(-1));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(stillWriting));
        RemoveTree(root);
    }

    /// <summary>읽기 전용 파일이 든 폴더까지 지운다 (Copy 가 읽기 전용 파일을 남긴다)</summary>
    private static void RemoveTree(string root)
    {
        TestDataDir.ClearReadOnly(new DirectoryInfo(root));
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task 시작할_때_열기와_끌어내기_사본도_정리한다()
    {
        // TEMP 를 테스트 폴더로 바꿨으므로(TestDataDir) 사용자의 %TEMP%\Nubis 는 건드리지 않는다 — 아니면 여기서 멈춘다
        테스트의_임시_폴더는_사용자의_TEMP_가_아니다();
        var past = DateTime.UtcNow.AddDays(-2);
        var id = Guid.NewGuid().ToString("N")[..8];
        var open = Copy(Path.Combine(SftpPanel.OpenTempRoot, "h" + id, "a"), past);
        var drag = Copy(Path.Combine(SftpPanel.DragTempRoot, id), past);
        var edit = Copy(Path.Combine(SftpPanel.EditTempRoot, "h" + id, "a"), past);   // 편집본은 7일
        await SftpPanel.CleanupTempOnStartup();
        Assert.False(Directory.Exists(open));
        Assert.False(Directory.Exists(drag));
        Assert.True(Directory.Exists(edit));
    }

    [Fact]
    public async Task 끝나지_않은_임시_폴더_삭제만_종료가_기다린다()
    {
        var tcs = new TaskCompletionSource();
        SftpPanel.TrackTempCleanup(tcs.Task);
        var pending = SftpPanel.PendingTempCleanupTask();
        Assert.NotNull(pending);
        Assert.False(pending!.IsCompleted);
        tcs.SetResult();
        await pending;
        Assert.Null(SftpPanel.PendingTempCleanupTask());
    }
}
