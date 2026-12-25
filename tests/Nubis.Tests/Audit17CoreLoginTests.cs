using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit17CoreLoginTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit17-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    // 1. C1: SafeFile.EnsureOriginalPreserved / Recover — 읽지 못한 .bak 사본 보존

    [Fact]
    public void SafeFile_LoadMissing_UnreadableBak_PreservesBakBeforeOverwrite()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "hosts.json");
        var bak = SafeFile.BackupPath(path);
        var bakBytes = new byte[] { 0x4E, 0x55, 0x42, 0x49, 0x53, 0x01, 0xFF, 0xEE, 0xDD };
        var blockers = new List<string>();
        try
        {
            File.WriteAllBytes(bak, bakBytes);

            // 초 경계에서도 KeepCorruptCopy(bak) 가 확실히 실패하도록 현재·직후 초 이름의 디렉터리를 만든다
            var now = DateTime.Now;
            for (var s = 0; s <= 2; s++)
            {
                var blocker = $"{bak}.corrupt-{now.AddSeconds(s):yyyyMMdd-HHmmss}";
                Directory.CreateDirectory(blocker);
                blockers.Add(blocker);
            }

            var loaded = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<List<string>>(s), () => new List<string>(), out var failed);
            Assert.True(failed);
            Assert.Empty(loaded);

            // 사본 생성에 실패했으므로 EnsureOriginalPreserved 는 false 여야 한다
            Assert.False(SafeFile.EnsureOriginalPreserved(path));

            // 차단을 해제한 뒤에는 .bak.corrupt-* 가 생성되고, 연속 두 번 저장해도 원본 .bak 바이트가 사본에 보존된다
            foreach (var b in blockers) Directory.Delete(b);
            blockers.Clear();

            Assert.True(SafeFile.EnsureOriginalPreserved(path));
            var bakCopies = Directory.GetFiles(dir, Path.GetFileName(bak) + ".corrupt-*");
            Assert.Single(bakCopies);
            Assert.Equal(bakBytes, File.ReadAllBytes(bakCopies[0]));

            SafeFile.WriteProtected(path, "[\"first\"]");
            SafeFile.WriteProtected(path, "[\"second\"]");
            Assert.Equal(bakBytes, File.ReadAllBytes(bakCopies[0]));
        }
        finally
        {
            foreach (var b in blockers) { try { Directory.Delete(b, recursive: true); } catch { } }
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    [Fact]
    public void SafeFile_Recover_CorruptPathAndUnreadableBak_CopiesBothBeforeOverwrite()
    {
        var dir = MakeTempDir();
        var path = Path.Combine(dir, "vault.json");
        var bak = SafeFile.BackupPath(path);
        var bakBytes = new byte[] { 0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC };
        try
        {
            File.WriteAllBytes(path, Array.Empty<byte>());
            File.WriteAllBytes(bak, bakBytes);

            var loaded = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<List<string>>(s), () => new List<string>(), out var failed);
            Assert.True(failed);
            Assert.Empty(loaded);

            var pathCopies = Directory.GetFiles(dir, Path.GetFileName(path) + ".corrupt-*");
            var bakCopies = Directory.GetFiles(dir, Path.GetFileName(bak) + ".corrupt-*");
            Assert.Single(pathCopies);
            Assert.Single(bakCopies);
            Assert.Empty(File.ReadAllBytes(pathCopies[0]));
            Assert.Equal(bakBytes, File.ReadAllBytes(bakCopies[0]));

            // 이후 저장으로 .bak 이 교체되어도 보관된 사본은 그대로 유지된다
            SafeFile.WriteProtected(path, "[\"v1\"]");
            SafeFile.WriteProtected(path, "[\"v2\"]");
            Assert.Equal(bakBytes, File.ReadAllBytes(bakCopies[0]));
        }
        finally
        {
            SafeFile.ForgetLoadState(path);
            TryDelete(dir);
        }
    }

    // 2. C2: 소유자 전환 중 프로필 탐색(.bak 포함), Choose, 연쇄 소유자 변경 PreviousOwnerKey 유지

    [Fact]
    public void Profiles_Choose_UnclaimedOwnerWithExistingPrevious_ReturnsOwnerAndClaimMigrates()
    {
        var prevRoot = AppPaths.RootDir;
        var prevData = AppPaths.DataDir;
        var root = MakeTempDir();
        var users = Path.Combine(root, "users");
        var prevOwnerDir = Path.Combine(users, "github_1");
        var newOwnerDir = Path.Combine(users, "github_2");
        try
        {
            Directory.CreateDirectory(prevOwnerDir);
            File.WriteAllText(Path.Combine(prevOwnerDir, "hosts.json"), "[\"a\"]");

            var cfg = new LoginConfig
            {
                Provider = LoginProviderKind.None,
                OwnerKey = "github_2",
                PreviousOwnerKey = "github_1",
            };

            var chosen = Profiles.Choose(cfg, null, k => Directory.Exists(Path.Combine(users, k)));
            Assert.Equal("github_2", chosen);

            var claimed = Profiles.ClaimOwner(cfg, newOwnerDir, root, users, _ => { });
            Assert.True(claimed);
            Assert.True(File.Exists(Path.Combine(newOwnerDir, "hosts.json")));
            Assert.Equal("", cfg.PreviousOwnerKey);
        }
        finally
        {
            AppPaths.UseDataDir(prevData);
            TryDelete(root);
            _ = prevRoot;
        }
    }

    [Fact]
    public void Profiles_Exists_DetectsBackupOnlyDataFile()
    {
        var dir = MakeTempDir();
        try
        {
            var profileDir = Path.Combine(dir, "github_bakonly");
            Directory.CreateDirectory(profileDir);
            Assert.False(Profiles.ExistsIn(profileDir));

            File.WriteAllText(SafeFile.BackupPath(Path.Combine(profileDir, "hosts.json")), "[\"bak\"]");
            Assert.True(Profiles.ExistsIn(profileDir));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Profiles_NextPreviousOwnerKey_PreservesAWhenBHasNoDataAndADoes()
    {
        // A(데이터 있음) → B(데이터 없음) → C 연쇄 변경 시 PreviousOwnerKey = A 를 유지한다
        var kept = Profiles.NextPreviousOwnerKey("github_b", "github_a", k => k == "github_a");
        Assert.Equal("github_a", kept);

        // B 에 데이터가 있으면 B 로 갱신한다
        var updatedWhenBHasData = Profiles.NextPreviousOwnerKey("github_b", "github_a", k => k is "github_a" or "github_b");
        Assert.Equal("github_b", updatedWhenBHasData);

        // A 에 데이터가 없으면 B 로 갱신한다
        var updatedWhenAEmpty = Profiles.NextPreviousOwnerKey("github_b", "github_a", _ => false);
        Assert.Equal("github_b", updatedWhenAEmpty);

        // PreviousOwnerKey 가 비어 있으면 현재 OwnerKey 를 쓴다
        var initial = Profiles.NextPreviousOwnerKey("github_a", "", k => k == "github_a");
        Assert.Equal("github_a", initial);

        // 현재 OwnerKey 가 비어 있거나 잘못돼도 데이터 있는 PreviousOwnerKey 는 유지한다
        Assert.Equal("github_a", Profiles.NextPreviousOwnerKey("", "github_a", k => k == "github_a"));
        Assert.Equal("github_a", Profiles.NextPreviousOwnerKey("../bad", "github_a", k => k == "github_a"));

        // 둘 다 잘못된 키면 빈 문자열을 돌려준다
        Assert.Equal("", Profiles.NextPreviousOwnerKey("../bad", "..", _ => true));
        Assert.Equal("", Profiles.NextPreviousOwnerKey("", "", _ => true));
    }

    // 3. C3: KnownHostStore.Load() 대소문자 무시 REJECTED 우선 중복 제거

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KnownHostStore_Load_MixedCaseDuplicates_PrefersSingleRejectedEntry(bool trustedFirst)
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        const string lowerKey = "dup.example:22";
        const string upperKey = "DUP.EXAMPLE:22";
        const string trustedFp = "ssh-ed25519 SHA256:trusteddup";
        const string rejectedFp = "REJECTED ssh-ed25519 SHA256:rejecteddup";
        try
        {
            AppPaths.UseDataDir(dir);
            var entries = trustedFirst
                ? new Dictionary<string, string> { [upperKey] = trustedFp, [lowerKey] = rejectedFp }
                : new Dictionary<string, string> { [lowerKey] = rejectedFp, [upperKey] = trustedFp };
            SafeFile.WriteProtected(AppPaths.KnownHostsFile, JsonSerializer.Serialize(entries), keepBackup: false);

            var loaded = KnownHostStore.Load();
            Assert.Single(loaded);
            Assert.Equal(rejectedFp, loaded.Values.Single());
        }
        finally
        {
            KnownHostStore.Remove(lowerKey);
            KnownHostStore.Remove(upperKey);
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }
}
