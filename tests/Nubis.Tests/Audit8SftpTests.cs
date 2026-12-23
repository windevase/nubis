using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>8차 검수 — SFTP: 링크를 따라가지 않는 삭제·이름 바꾸기 판단, MCP 업로드·읽기·쓰기 승인 보강, 편집 임시 폴더 정리, 교체 업로드 기억</summary>
public class Audit8SftpTests
{
    // ---- 1·2: 패널 삭제 · 이름 바꾸기 ----

    [Theory]
    [InlineData(true, false, true, false, true, SftpRaw.TreeStep.Recurse)]     // 폴더 그대로 → 안으로 들어감
    [InlineData(true, false, true, true, false, SftpRaw.TreeStep.Remove)]      // 목록 뒤 폴더가 링크로 바뀜 → 링크만 지움
    [InlineData(true, false, true, true, true, SftpRaw.TreeStep.Remove)]       // 폴더를 가리키는 링크 (LSTAT 는 링크로 봄)
    [InlineData(true, false, true, false, false, SftpRaw.TreeStep.Remove)]     // 일반 파일로 바뀜 → 그 이름만 지움
    [InlineData(true, false, false, false, false, SftpRaw.TreeStep.Gone)]      // 그사이 없어짐
    [InlineData(false, true, false, false, false, SftpRaw.TreeStep.Remove)]    // 목록에서 링크 → LSTAT 없이 REMOVE
    [InlineData(false, false, false, false, false, SftpRaw.TreeStep.Remove)]   // 목록에서 일반 파일
    [InlineData(true, true, true, false, true, SftpRaw.TreeStep.Remove)]       // 목록에서 링크로 보였으면 폴더 플래그와 무관하게 링크만
    public void 삭제_단계는_지우기_직전_LSTAT_로_정한다(bool listedDir, bool listedLink, bool nowExists, bool nowLink, bool nowDir, SftpRaw.TreeStep expected) =>
        Assert.Equal(expected, SftpRaw.DecideTreeStep(listedDir, listedLink, nowExists, nowLink, nowDir));

    [Fact]
    public void 하위_경로는_요청_경로_아래로_조립하고_슬래시가_든_이름은_거부한다()
    {
        Assert.Equal("/a/b/c", SftpRaw.ChildPath("/a/b", "c"));
        Assert.Equal("/c", SftpRaw.ChildPath("/", "c"));
        Assert.Throws<SftpRaw.UnsafeNameException>(() => SftpRaw.ChildPath("/a", "../etc"));
        Assert.Throws<SftpRaw.UnsafeNameException>(() => SftpRaw.ChildPath("/a", "x/y"));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]    // 링크는 못 쓰는 버전이어도 SftpRaw 로 (거부됨)
    [InlineData(false, true, true)]    // 링크 아닌 항목도 쓸 수 있으면 항상 SftpRaw
    [InlineData(false, false, false)]  // 못 쓰는 버전의 일반 파일만 예전 방식
    public void 이름_바꾸기는_SftpRaw_를_쓸_수_있으면_항상_쓴다(bool isLink, bool supported, bool expected) =>
        Assert.Equal(expected, SftpRaw.UseRawRename(isLink, supported));

    [Fact]
    public void 이_SSH_NET_은_트리_삭제에_필요한_기능을_모두_갖고_있다() => Assert.True(SftpRaw.TreeDeleteSupported);

    // ---- 4: 로컬 폴더 훑기 ----

    [Fact]
    public void 로컬_훑기는_정션을_따라가지_않고_개수를_센다()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit8-" + Guid.NewGuid().ToString("N")[..8]);
        var outside = Path.Combine(root, "outside");
        var top = Path.Combine(root, "top");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(top, "sub"));
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "x");
        File.WriteAllText(Path.Combine(top, "a.txt"), "a");
        File.WriteAllText(Path.Combine(top, "sub", "b.txt"), "b");
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(top, "jn")}\" \"{outside}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi)!) { p.WaitForExit(10000); Assert.Equal(0, p.ExitCode); }

            var scan = SftpPanel.ScanLocalFolder(top);
            Assert.Equal(1, scan.Skipped);
            Assert.DoesNotContain(scan.Files, f => f.Local.Contains("secret.txt"));
            Assert.Equal(new[] { "a.txt", "sub/b.txt" }, scan.Files.Select(f => f.Rel).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Assert.Equal(new[] { "sub" }, scan.Dirs);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void 로컬_훑기는_파일_수_한도를_넘으면_멈춘다()
    {
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit8-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(root, $"f{i}.txt"), "x");
            Assert.Equal(5, SftpPanel.ScanLocalFolder(root, default, 5).Files.Count);
            Assert.Throws<SftpPanel.LocalScanLimitException>(() => SftpPanel.ScanLocalFolder(root, default, 4));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void 건너뛴_수_안내는_0이면_비어_있다()
    {
        Assert.Equal("", McpSftpRules.LocalSkipText(0));
        Assert.Contains("3개", McpSftpRules.LocalSkipText(3));
    }

    // ---- 5: sftp_read 실제 경로 ----

    [Theory]
    [InlineData("/tmp/x", "/etc/shadow", true)]                    // 링크 너머가 비밀 경로
    [InlineData("/home/u/.ssh/id_rsa", "/root/.ssh/id_rsa", true)] // 요청 경로도 비밀이라 이미 물었어도 실제 경로는 다시
    [InlineData("/etc/shadow", "/etc/shadow", false)]              // 같으면 이미 본 경로
    [InlineData("/etc/shadow/", "/etc/shadow", false)]             // 끝의 '/' 차이는 무시
    [InlineData("/tmp/a", "/var/log/a.log", false)]                // 실제 경로가 비밀이 아님
    [InlineData("/tmp/a", "", false)]
    public void 실제_경로가_다르고_비밀이면_한_번_더_승인한다(string requested, string real, bool expected) =>
        Assert.Equal(expected, McpSftpRules.NeedsRealPathApproval(requested, real));

    // ---- 6: sudo 탭 승인 전 실패 문구 ----

    [Fact]
    public void sudo_탭의_승인_전_실패_사유는_하나로_뭉친다()
    {
        var a = McpSftpRules.PreApprovalFailure(true, "원격 경로가 없습니다: /root/x");
        var b = McpSftpRules.PreApprovalFailure(true, "이미 있습니다 (폴더): /root/y");
        Assert.Equal(a, b);
        Assert.DoesNotContain("/root", a);
        Assert.Equal("이미 있습니다 (폴더): /root/y", McpSftpRules.PreApprovalFailure(false, "이미 있습니다 (폴더): /root/y"));
    }

    // ---- 7: 이전 내용 읽기 상한 ----

    [Fact]
    public void 읽기는_한도_바이트까지만_읽고_넘으면_null()
    {
        Assert.Equal(10, McpSftpRules.ReadAtMost(new MemoryStream(new byte[10]), 10)!.Length);
        Assert.Empty(McpSftpRules.ReadAtMost(new MemoryStream(), 10)!);
        Assert.Null(McpSftpRules.ReadAtMost(new MemoryStream(new byte[11]), 10));
        Assert.Equal(300000, McpSftpRules.ReadAtMost(new MemoryStream(new byte[300000]), 300000)!.Length);
    }

    [Fact]
    public void 끝없는_스트림도_한도_바로_위에서_멈춘다()
    {
        var endless = new CountingEndlessStream();
        Assert.Null(McpSftpRules.ReadAtMost(endless, 1024 * 1024));
        Assert.True(endless.Total <= 1024 * 1024 + 1, $"한도보다 많이 읽음: {endless.Total}");
    }

    private sealed class CountingEndlessStream : Stream
    {
        public long Total;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Total += count; return count; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- 8: 편집 임시 폴더 정리 ----

    [Fact]
    public void 정리는_주어진_루트의_오래된_편집_폴더만_지운다_실제_임시_폴더는_건드리지_않는다()
    {
        // CleanupTempOnStartup 은 개발 PC 의 실제 %TEMP%\Nubis\sftp-edit 를 정리하므로 테스트에서 부르지 않는다 — 루트를 받는 내부 메서드를 임시 폴더로
        var root = Path.Combine(Path.GetTempPath(), "nubis-audit8-clean-" + Guid.NewGuid().ToString("N"));
        try
        {
            var host = Path.Combine(root, "h");
            var old = Path.Combine(host, "old");
            var fresh = Path.Combine(host, "fresh");
            Directory.CreateDirectory(old);
            Directory.CreateDirectory(fresh);
            File.WriteAllText(Path.Combine(old, "a.txt"), "x");
            File.WriteAllText(Path.Combine(fresh, "b.txt"), "y");
            var longAgo = DateTime.UtcNow.AddDays(-30);
            File.SetLastWriteTimeUtc(Path.Combine(old, "a.txt"), longAgo);
            Directory.SetLastWriteTimeUtc(old, longAgo);

            SftpPanel.CleanupEditTemp(root, DateTime.UtcNow - SftpPanel.EditTempMaxAge);

            Assert.False(Directory.Exists(old));    // 보존 기간을 넘긴 폴더는 지운다
            Assert.True(Directory.Exists(fresh));   // 최근 폴더는 남긴다
            Assert.Equal(TimeSpan.FromDays(7), SftpPanel.EditTempMaxAge);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---- 9: 교체 업로드 ----

    [Fact]
    public void 바꿔치기_불가는_연결별로_기억한다()
    {
        var a = new object();
        var b = new object();
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(a));
        SftpPanel.MarkSwapReplaceUnsupported(a);
        SftpPanel.MarkSwapReplaceUnsupported(a);   // 두 번 표시해도 안전
        Assert.True(SftpPanel.IsSwapReplaceUnsupported(a));
        Assert.False(SftpPanel.IsSwapReplaceUnsupported(b));
    }

    [Fact]
    public void 두_번째_전송이_실패하면_임시_파일_경로를_알린다()
    {
        var ex = new SftpTempKeptException("/srv/app/c.yml.ab12.nubis-upload", new IOException("연결 끊김"));
        Assert.Equal("/srv/app/c.yml.ab12.nubis-upload", ex.TempPath);
        Assert.Contains("/srv/app/c.yml.ab12.nubis-upload", ex.Message);
        Assert.Contains("연결 끊김", ex.Message);
        Assert.IsType<IOException>(ex.InnerException);
    }
}
