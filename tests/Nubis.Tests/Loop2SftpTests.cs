using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프2 SFTP — 편집 저장이 멈춘 뒤의 충돌 판단 · 단계별 시간 제한 · 옛 사본 정리 · 못 읽은 링크 (b-01·03·05·06·08·09)</summary>
public class Loop2SftpTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), T1 = T0.AddMinutes(5);
    private static readonly byte[] Old = [1, 2, 3, 4], New = [9, 8, 7, 6, 5, 4];
    private static string H(byte[] b) => Convert.ToHexString(SHA256.HashData(b));
    private static EditServerState State() => new(T0, Old.Length, H(Old));
    private static OverwriteTrace Cut(byte[]? original, bool restored = false, byte[]? known = null) =>
        new() { KnownOriginal = known, Original = original, Truncated = true, Restored = restored };

    // ---------- b-01 ----------

    [Fact]
    public void 내가_쓰다_자른_파일은_남이_고친_것으로_보지_않는다()
    {
        var s = State();
        s.Failed(New, H(New), Cut(Old), approved: false);
        Assert.True(s.Damaged);
        Assert.True(s.ChangedOnServer(T1, 3));
        Assert.True(s.WorthComparing(3, New.Length));
        Assert.Equal(EditServerState.Origin.Mine, s.Judge(New[..3], New));
        Assert.Equal(EditServerState.Origin.Mine, s.Judge([], New));
        Assert.Equal(EditServerState.Origin.Mine, s.Judge(Old[..2], New));               // 되돌리다 끊김
        Assert.Equal(EditServerState.Origin.Mine, s.Judge(New[..3], [0, 0, 0, 0]));      // 그 뒤 다른 내용으로 다시 저장함
        Assert.Equal(EditServerState.Origin.SameAsLocal, s.Judge(New, New));
        Assert.Equal(EditServerState.Origin.Foreign, s.Judge([1, 9], New));              // 그사이 남이 고침
    }

    [Fact]
    public void 자른_적이_없으면_앞부분만_같은_파일은_남의_것이다()
    {
        var s = State();
        Assert.Equal(EditServerState.Origin.Foreign, s.Judge(New[..3], New));
        Assert.False(s.WorthComparing(3, New.Length));
        Assert.False(s.WorthComparing(EditServerState.CompareMax + 1, EditServerState.CompareMax + 1));
        // 교체는 됐는데 응답을 못 들음 — 그 뒤 다른 내용을 저장해도 거짓 충돌이 아니다
        s.Failed(New, H(New), new OverwriteTrace(), approved: false);
        Assert.False(s.Damaged);
        Assert.True(s.WorthComparing(New.Length, 1));
        Assert.Equal(EditServerState.Origin.Mine, s.Judge(New, [0]));
        Assert.Equal(EditServerState.Origin.Foreign, s.Judge(New[..3], [0]));
    }

    [Fact]
    public void 잘린_동안에는_원래_내용으로_되돌린_저장도_올린다()
    {
        var s = State();
        Assert.False(s.NeedsUpload(H(Old)));
        s.Failed(New, H(New), Cut(Old), approved: false);
        Assert.True(s.NeedsUpload(H(Old)));
        s.Uploaded(T1, Old.Length, H(Old));
        Assert.False(s.Damaged);
        Assert.Null(s.Original);
        Assert.False(s.NeedsUpload(H(Old)));
        Assert.False(s.ChangedOnServer(T1, Old.Length));
    }

    [Fact]
    public void 되돌렸으면_바뀐_수정_시각을_새_기준으로_삼는다()
    {
        var s = State();
        s.Failed(New, H(New), Cut(Old, restored: true), approved: false);
        Assert.False(s.Damaged);
        Assert.Equal(EditServerState.Origin.Mine, s.Judge(Old, New));   // 시각을 읽기 전에 끊겨도 내용으로 가린다
        s.Restored(T1, Old.Length, H(Old));
        Assert.False(s.ChangedOnServer(T1, Old.Length));
        Assert.True(s.NeedsUpload(H(New)));
    }

    [Fact]
    public void 잘린_파일로_되돌린_것은_되돌린_것이_아니다()
    {
        var s = State();
        s.Failed(New, H(New), Cut(null), approved: false);                       // 원래 내용을 못 받아 둠
        s.Failed(New, H(New), Cut(New[..2], restored: true), approved: false);   // 재시도: 잘린 것을 "원래 내용"으로 받아 되돌림
        s.Restored(T1, 2, H(New[..2]));
        Assert.True(s.Damaged);
        Assert.Null(s.Original);
        // 진짜 원래 내용으로 되돌리면 풀린다
        var k = State();
        k.Failed(New, H(New), Cut(Old), approved: false);
        k.Failed(New, H(New), Cut(Old, restored: true, known: Old), approved: false);
        Assert.False(k.Damaged);
    }

    [Fact]
    public async Task 덮어쓰기_기록은_자름과_되돌림을_구분한다()
    {
        var ok = new OverwriteTrace();
        await Assert.ThrowsAsync<IOException>(() => SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(Old),
            t => { t(); throw new IOException("x"); }, _ => Task.CompletedTask, "/a", null, default, ok));
        Assert.True(ok is { Truncated: true, Restored: true });
        Assert.Same(Old, ok.Original);
        var bad = new OverwriteTrace();
        await Assert.ThrowsAsync<SftpPartialOverwriteException>(() => SftpPanel.OverwriteWithRestoreAsync(() => Task.FromResult<byte[]?>(Old),
            t => { t(); throw new IOException("x"); }, _ => throw new SshConnectionException("끊김"), "/a", null, default, bad));
        Assert.True(bad is { Truncated: true, Restored: false });
    }

    // ---------- b-05 ----------

    [Fact]
    public void 올리지_않기로_한_저장분은_다시_묻지_않지만_서버에_없는_내용이다()
    {
        var s = State();
        s.Decline(H(New));
        Assert.False(s.NeedsUpload(H(New)));
        Assert.True(s.Unsent(H(New)));
        s.Uploaded(T1, 1, H([1]));
        Assert.True(s.NeedsUpload(H(New)));   // 다른 내용을 올린 뒤 다시 그 내용으로 저장하면 올린다
    }

    // ---------- b-03 ----------

    [Fact]
    public void 되돌리기도_올리기와_같은_속도를_기준으로_기다린다()
    {
        Assert.Equal(ServerWriteGuard.App.StallLimit, SftpPanel.RestoreTimeout(0));
        Assert.Equal(TimeSpan.FromSeconds(30 + 512), SftpPanel.RestoreTimeout(SftpPanel.OverwriteBackupMax));
    }

    // ---------- b-06 ----------

    [Fact]
    public void 저장한_적_없는_사본만_정리_대상이다()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var local = Path.Combine(dir, "app.log");
        File.WriteAllBytes(local, Old);
        File.WriteAllText(Path.Combine(dir, SftpPanel.EditLockName), "");
        Assert.True(SftpPanel.IsPristineCopy(local, H(Old)));
        File.WriteAllText(Path.Combine(dir, ".app.log.swp"), "");   // 편집기의 복구 파일 — 저장하지 않은 내용이 있을 수 있다
        Assert.False(SftpPanel.IsPristineCopy(local, H(Old)));
        File.Delete(Path.Combine(dir, ".app.log.swp"));
        File.WriteAllBytes(local, New);
        Assert.False(SftpPanel.IsPristineCopy(local, H(Old)));
        Assert.False(SftpPanel.IsPristineCopy(Path.Combine(dir, "없음", "x"), H(Old)));
        Directory.Delete(dir, true);
    }

    // ---------- b-08 ----------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void 권한이_없어_못_본_링크는_끊긴_링크와_따로_알린다(int links)
    {
        SftpPanel.PlanEntry Link(string n) => new(n, "/r/" + n, true, false, false, false, false, false, null);
        (List<string> Skipped, List<(string Path, string Reason)> Unreadable) Plan(Exception error)
        {
            var skipped = new List<string>();
            var unreadable = new List<(string Path, string Reason)>();
            SftpPanel.PlanCore(_ => Enumerable.Range(0, links).Select(i => Link("l" + i)), _ => throw error,
                "/r", true, @"C:\t\r", [], [], skipped, default, unreadable: unreadable);
            return (skipped, unreadable);
        }
        var denied = Plan(new SftpPermissionDeniedException("no"));
        Assert.Empty(denied.Skipped);
        Assert.Equal(links, denied.Unreadable.Count);
        var broken = Plan(new SftpPathNotFoundException("없음"));
        Assert.Equal(links, broken.Skipped.Count);
        Assert.Empty(broken.Unreadable);
        Assert.Throws<SshConnectionException>(() => Plan(new SshConnectionException("끊김")));
    }
}
