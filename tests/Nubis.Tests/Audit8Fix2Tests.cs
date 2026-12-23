using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 8 보완 2: Vault 를 못 읽었을 때의 연결 · MCP 설정 저장 실패 · SFTP 편집 폴더 잠금.
/// 공유 정적 상태(SettingsStore)를 만지므로 다른 테스트와 동시에 돌지 않는다
/// </summary>
[Collection("settings")]
public class Audit8Fix2Tests
{
    // ----- 6. VaultUnavailableException -----

    private static VaultUnavailableException VaultFail(string name) => new(new HostEntry { Label = name, Address = "10.0.0.1" });

    [Fact]
    public void Vault_실패는_알리고_null_로_돌아온다()
    {
        var notified = new List<string>();
        var r = MainWindow.GuardVaultUnavailable<object>(() => throw VaultFail("a"), ex => notified.Add(ex.Message));
        Assert.Null(r);
        Assert.Single(notified);
    }

    [Fact]
    public void 여러_호스트_연결_루프는_첫_Vault_실패에서_끊기지_않는다()
    {
        var opened = new List<string>();
        foreach (var name in new[] { "bad", "ok1", "ok2" })
        {
            var tab = MainWindow.GuardVaultUnavailable<object>(() =>
            {
                if (name == "bad") throw VaultFail(name);
                opened.Add(name);
                return new object();
            }, _ => { });
            Assert.Equal(name != "bad", tab != null);
        }
        Assert.Equal(new[] { "ok1", "ok2" }, opened);
    }

    [Fact]
    public void Vault_실패가_아닌_예외는_그대로_전파한다()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MainWindow.GuardVaultUnavailable<object>(() => throw new InvalidOperationException("x"), _ => { }));
    }

    [Fact]
    public void 알림_처리가_던져도_null_로_돌아온다()
    {
        Assert.Null(MainWindow.GuardVaultUnavailable<object>(() => throw VaultFail("a"), _ => throw new InvalidOperationException()));
    }

    // ----- 8. MCP update_settings 저장 실패 -----

    [Fact]
    public void 설정_저장에_실패하면_false_이고_메모리_값이_되돌아온다()
    {
        var path = Path.Combine(AppPaths.DataDir, "settings.json");
        Assert.True(SettingsStore.UpdateState(_ => { }));   // 파일이 있게
        var before = SettingsStore.Current.HighlightIp;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object> { ["HighlightIp"] = !before }));
        var plan = SettingsCatalog.Plan(SettingsStore.Current, doc.RootElement);
        Assert.Single(plan);
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))   // 다른 프로그램이 잡고 있는 것처럼
            {
                Assert.False(MainWindow.ApplySettingsChanges(plan));
                Assert.NotNull(SettingsStore.LastWriteError);
            }
            Assert.Equal(before, SettingsStore.Current.HighlightIp);   // 저장 못 한 값이 남지 않는다
            Assert.True(MainWindow.ApplySettingsChanges(plan));                // 풀리면 저장된다
            Assert.Equal(!before, SettingsStore.Current.HighlightIp);
        }
        finally { SettingsStore.Update(s => s.HighlightIp = before); }
    }

    // ----- 9. SFTP 편집 폴더 잠금 파일 -----

    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "nubis-audit8fix2-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void 편집_폴더를_잡으면_잠금_파일이_열리고_놓으면_닫힌다()
    {
        var root = TempRoot();
        var dir = Path.Combine(root, "h", "d1");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(SftpPanel.IsEditDirLocked(dir));   // 잠금 파일 없음
            SftpPanel.HoldEditDir(dir);
            Assert.True(File.Exists(Path.Combine(dir, SftpPanel.EditLockName)));
            Assert.True(SftpPanel.IsEditDirLocked(dir));    // 다른 핸들로는 열 수 없다 (다른 인스턴스와 같은 상황)
            Assert.True(SftpPanel.IsEditDirHeld(dir));
            SftpPanel.ReleaseEditDir(dir);
            Assert.False(SftpPanel.IsEditDirLocked(dir));   // 핸들을 놓았다 — 누수 없음
            Assert.False(SftpPanel.IsEditDirHeld(dir));
            File.Delete(Path.Combine(dir, SftpPanel.EditLockName));   // 핸들이 남아 있으면 여기서 실패
        }
        finally { SftpPanel.ReleaseEditDir(dir); try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void 정리는_다른_인스턴스가_잠금_파일을_연_폴더를_건너뛴다()
    {
        var root = TempRoot();
        var host = Path.Combine(root, "h");
        var locked = Path.Combine(host, "locked");
        var held = Path.Combine(host, "held");
        var stale = Path.Combine(host, "stale");
        foreach (var d in new[] { locked, held, stale }) Directory.CreateDirectory(d);
        try
        {
            var longAgo = DateTime.UtcNow.AddDays(-30);
            foreach (var d in new[] { locked, held, stale })
            {
                File.WriteAllText(Path.Combine(d, "f.txt"), "x");
                File.SetLastWriteTimeUtc(Path.Combine(d, "f.txt"), longAgo);
            }
            SftpPanel.HoldEditDir(held);   // 이 프로세스가 편집 중
            using (new FileStream(Path.Combine(locked, SftpPanel.EditLockName), FileMode.Create, FileAccess.ReadWrite, FileShare.None))   // 다른 인스턴스
            {
                foreach (var d in new[] { locked, held, stale }) Directory.SetLastWriteTimeUtc(d, longAgo);
                foreach (var d in new[] { locked, held }) File.SetLastWriteTimeUtc(Path.Combine(d, SftpPanel.EditLockName), longAgo);

                SftpPanel.CleanupEditTemp(root, DateTime.UtcNow - SftpPanel.EditTempMaxAge);

                Assert.True(File.Exists(Path.Combine(locked, "f.txt")));   // 잠금 중 — 지우지 않는다
                Assert.True(File.Exists(Path.Combine(held, "f.txt")));     // 이 프로세스가 편집 중
                Assert.False(Directory.Exists(stale));                     // 잠금 없고 오래됨 — 지운다
            }
            // 다른 인스턴스가 끝났으면(잠금 파일 닫힘) 다음 정리 때 지운다
            File.SetLastWriteTimeUtc(Path.Combine(locked, SftpPanel.EditLockName), DateTime.UtcNow.AddDays(-30));
            Directory.SetLastWriteTimeUtc(locked, DateTime.UtcNow.AddDays(-30));
            SftpPanel.CleanupEditTemp(root, DateTime.UtcNow - SftpPanel.EditTempMaxAge);
            Assert.False(Directory.Exists(locked));
            Assert.True(Directory.Exists(held));
        }
        finally { SftpPanel.ReleaseEditDir(held); try { Directory.Delete(root, true); } catch { } }
    }
}
