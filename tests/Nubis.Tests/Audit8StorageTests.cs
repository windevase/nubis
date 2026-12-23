using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 8: 저장소 · 로그인 · 프로필 항목 — 공유 정적 상태(SettingsStore · VaultStore · 데이터 폴더)를 만지므로 다른 테스트와 동시에 돌지 않는다
/// </summary>
[Collection("settings")]
public class Audit8StorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nubis-audit8-" + Guid.NewGuid().ToString("N"));

    public Audit8StorageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string TempFile(string name) => Path.Combine(_dir, name);

    private static int Warnings(string needle)
    {
        lock (SafeFile.LoadWarnings) return SafeFile.LoadWarnings.Count(w => w.Contains(needle));
    }

    private static string[]? ReadList(string path) =>
        SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out _);

    // ----- 2. ClaimOwner 가 끝나면 PreviousOwnerKey 를 비운다 -----

    [Fact]
    public void 예전_프로필을_옮겼으면_PreviousOwnerKey_를_비운다()
    {
        var root = Path.Combine(_dir, "claim1");
        var users = Path.Combine(root, "users");
        var old = Path.Combine(users, "github_1");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "hosts.json"), "mine");
        var fresh = Path.Combine(users, "google_9");
        var cfg = new LoginConfig { OwnerKey = "google_9", PreviousOwnerKey = "github_1" };

        Assert.True(Profiles.ClaimOwner(cfg, fresh, root, users, null));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(fresh, "hosts.json")));
        Assert.Equal("", cfg.PreviousOwnerKey);
    }

    [Fact]
    public void 옮길_예전_프로필이_없어도_PreviousOwnerKey_를_비운다()
    {
        var root = Path.Combine(_dir, "claim2");
        var users = Path.Combine(root, "users");
        var cfg = new LoginConfig { OwnerKey = "google_9", PreviousOwnerKey = "github_1" };   // github_1 폴더는 없다

        Assert.True(Profiles.ClaimOwner(cfg, Path.Combine(users, "google_9"), root, users, null));

        Assert.Equal("", cfg.PreviousOwnerKey);
    }

    [Fact]
    public void 옮기지_못했으면_PreviousOwnerKey_를_남겨_다음_실행에서_다시_옮긴다()
    {
        var root = Path.Combine(_dir, "claim3");
        var users = Path.Combine(root, "users");
        var old = Path.Combine(users, "github_1");
        Directory.CreateDirectory(old);
        var hosts = Path.Combine(old, "hosts.json");
        File.WriteAllText(hosts, "mine");
        var cfg = new LoginConfig { OwnerKey = "google_9", PreviousOwnerKey = "github_1" };

        using (new FileStream(hosts, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(Profiles.ClaimOwner(cfg, Path.Combine(users, "google_9"), root, users, null));

        Assert.Equal("github_1", cfg.PreviousOwnerKey);
    }

    [Fact]
    public void 소유자_확정_뒤에는_예전_소유자_폴더가_다시_생겨도_옮기지_않는다()
    {
        var root = Path.Combine(_dir, "claim4");
        var users = Path.Combine(root, "users");
        var old = Path.Combine(users, "github_1");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "hosts.json"), "mine");
        var fresh = Path.Combine(users, "google_9");
        var cfg = new LoginConfig { OwnerKey = "google_9", PreviousOwnerKey = "github_1" };
        Assert.True(Profiles.ClaimOwner(cfg, fresh, root, users, null));

        // 나중에 예전 계정(github_1)으로 따로 쓴 별개 데이터가 생겨도 새 소유자 프로필로 옮겨 가지 않는다
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "hosts.json"), "other-person");
        File.Delete(Path.Combine(fresh, "hosts.json"));
        Assert.True(Profiles.ClaimOwner(cfg, fresh, root, users, null));

        Assert.False(File.Exists(Path.Combine(fresh, "hosts.json")));
        Assert.Equal("other-person", File.ReadAllText(Path.Combine(old, "hosts.json")));
    }

    [Fact]
    public void 공통_설정에_연결된_ClaimOwner_는_비운_값을_settings_json_에도_저장한다()
    {
        var root = Path.Combine(_dir, "claim5");
        var users = Path.Combine(root, "users");
        var fresh = Path.Combine(users, "google_9");
        var before = SettingsStore.Global.Login;
        try
        {
            Assert.True(SettingsStore.UpdateGlobal(s => s.Login = new LoginConfig { OwnerKey = "google_9", PreviousOwnerKey = "github_1" }));
            Assert.True(Profiles.ClaimOwner(SettingsStore.Global.Login, fresh, root, users));

            var saved = SafeFile.Load(Path.Combine(AppPaths.RootDir, "settings.json"), s => JsonSerializer.Deserialize<AppSettings>(s), () => new AppSettings(), restoreBackup: false);
            Assert.Equal("google_9", saved.Login.OwnerKey);
            Assert.Equal("", saved.Login.PreviousOwnerKey);
        }
        finally { SettingsStore.UpdateGlobal(s => s.Login = before); }
    }

    // ----- 3. settings.json 저장 실패를 알린다 -----

    [Fact]
    public void settings_json_을_쓰지_못하면_false_를_돌려주고_되돌린다()
    {
        var path = Path.Combine(AppPaths.RootDir, "settings.json");
        var oldLanguage = SettingsStore.Global.Language;
        try
        {
            Assert.True(SettingsStore.UpdateGlobalState(_ => { }));   // 파일이 있게
            Assert.Null(SettingsStore.LastWriteError);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))   // 다른 프로그램이 잡고 있는 것처럼
            {
                var ok = SettingsStore.UpdateGlobal(s => s.Language = "en", revertOnFailure: s => s.Language = oldLanguage);
                Assert.False(ok);
                Assert.NotNull(SettingsStore.LastWriteError);
                Assert.Equal(oldLanguage, SettingsStore.Global.Language);   // 저장 못 한 값이 메모리에 남지 않는다
                Assert.False(SettingsStore.UpdateGlobalState(s => s.Language = oldLanguage));   // 상태 저장도 false (로그만)
            }
            Assert.True(SettingsStore.UpdateGlobal(s => s.Language = oldLanguage));
            Assert.Null(SettingsStore.LastWriteError);   // 성공하면 지운다
        }
        finally { SettingsStore.Global.Language = oldLanguage; }
    }

    [Fact]
    public void 보안_설정을_저장하지_못하면_Current_값도_원래대로_돌아간다()
    {
        var path = Path.Combine(AppPaths.DataDir, "settings.json");
        var s0 = SettingsStore.Current;
        var before = s0.AutoApproveReadOnly;
        Assert.True(SettingsStore.UpdateState(_ => { }));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ok = SettingsStore.Update(s => s.AutoApproveReadOnly = !before, s => s.AutoApproveReadOnly = before);
            Assert.False(ok);
        }
        Assert.Equal(before, SettingsStore.Current.AutoApproveReadOnly);
    }

    // ----- 4. Vault 를 읽지 못했을 때 다른 계정으로 대체하지 않는다 -----

    [Fact]
    public void vault_json_을_읽지_못했으면_지정한_Vault_계정을_다른_계정으로_대체하지_않는다()
    {
        VaultStore.Preload();   // 처음 읽을 때 LoadFailed 를 덮어쓰지 않게 먼저 읽어 둔다
        var fallback = new VaultEntry { Name = "a8-default-" + Guid.NewGuid().ToString("N")[..6], Username = "other", Password = "other-pw" };
        VaultStore.Upsert(fallback);
        var s = SettingsStore.Current;
        var oldDefault = s.DefaultSshVaultId;
        s.DefaultSshVaultId = fallback.Id;
        try
        {
            var host = new HostEntry { Address = "10.0.0.9", Protocol = Protocol.Ssh, VaultId = Guid.NewGuid() };   // 호스트가 고른 계정은 읽지 못한 목록에 있었다
            // 읽기 실패가 없을 때(정말 지워진 계정): 기존대로 기본 계정이 쓰인다
            Assert.Equal("other", host.WithDefaults(null).Username);

            VaultStore.LoadFailed = true;
            var ex = Assert.Throws<VaultUnavailableException>(() => host.WithDefaults(null));
            Assert.Contains("vault.json", ex.Message);
            Assert.Throws<VaultUnavailableException>(() => host.ForConnection(null));
            // 계정을 지정하지 않은 호스트는 영향 없음
            Assert.Equal("other", new HostEntry { Address = "10.0.0.10", Protocol = Protocol.Ssh }.WithDefaults(null).Username);
            // 화면용 조회(ResolveVault)는 던지지 않는다
            _ = host.ResolveVault(null);
        }
        finally
        {
            VaultStore.LoadFailed = false;
            s.DefaultSshVaultId = oldDefault;
            VaultStore.Remove(fallback.Id);
        }
    }

    // ----- 5. 원본이 없고 .bak 만 있을 때 -----

    [Fact]
    public void 원본이_없고_bak_만_있으면_빈_목록이_아니라_bak_으로_복구하고_알린다()
    {
        var path = TempFile("hosts-missing.json");
        SafeFile.WriteProtected(path, "[\"a\"]");
        SafeFile.WriteProtected(path, "[\"b\"]");   // .bak = a
        File.Delete(path);

        var list = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out var failed);

        Assert.Equal("a", list.Single());
        Assert.False(failed);
        Assert.True(File.Exists(path));   // 원본 자리로 되돌려 쓴다
        Assert.Equal("a", ReadList(path)!.Single());
        Assert.True(Warnings("hosts-missing.json") >= 1);
    }

    [Fact]
    public void 원본도_bak_도_없으면_조용히_빈_목록으로_시작한다()
    {
        var path = TempFile("never-existed.json");
        var list = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out var failed);
        Assert.Empty(list);
        Assert.False(failed);
        Assert.Equal(0, Warnings("never-existed.json"));
    }

    [Fact]
    public void 평문_설정은_원본이_없어도_bak_으로_되돌리지_않는다()
    {
        // settings.json 처럼 restoreBackup=false 인 파일 — 로그인이 켜진 예전 설정이 되살아나 갇히지 않게
        var path = TempFile("settings-missing.json");
        SafeFile.WriteAtomic(path, "[\"a\"]");
        SafeFile.WriteAtomic(path, "[\"b\"]");
        File.Delete(path);
        var list = SafeFile.Load(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out var failed, restoreBackup: false);
        Assert.Empty(list);
        Assert.False(failed);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void known_hosts_원본이_없어도_bak_이_있으면_저장된_호스트키를_잃지_않는다()
    {
        var path = AppPaths.KnownHostsFile;
        var bak = SafeFile.BackupPath(path);
        try
        {
            File.Delete(path); File.Delete(bak);
            KnownHostStore.Set("10.9.9.9:22", "ssh-ed25519 SHA256:first");
            KnownHostStore.Set("10.9.9.9:23", "ssh-ed25519 SHA256:second");   // 두 번째 저장 — 첫 상태가 .bak 이 된다
            File.Delete(path);   // 원본만 사라짐 (Replace 도중 중단 등)

            Assert.Equal("ssh-ed25519 SHA256:first", KnownHostStore.Get("10.9.9.9:22"));
            Assert.Null(KnownHostStore.Get("10.9.9.9:23"));   // .bak 시점의 내용
            Assert.False(KnownHostStore.LoadFailed);
        }
        finally { File.Delete(path); File.Delete(bak); KnownHostStore.Get("x:1"); }
    }

    // ----- 6. 공유 위반은 손상이 아니다 -----

    [Fact]
    public void 다른_프로그램이_파일을_잡고_있으면_원본을_건드리지_않고_failed_를_돌려준다()
    {
        var path = TempFile("locked-hosts.json");
        SafeFile.WriteProtected(path, "[\"orig\"]");
        SafeFile.WriteProtected(path, "[\"orig2\"]");   // .bak = orig
        var bak = SafeFile.BackupPath(path);
        var bakBefore = File.ReadAllBytes(bak);
        var original = File.ReadAllBytes(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var list = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out var failed);
            Assert.True(failed);
            Assert.Empty(list);
            // 읽는 도중 저장은 원본 사본을 만들 수 없어 막힌다
            Assert.False(SafeFile.OriginalPreserved(path));
            Assert.False(SafeFile.EnsureOriginalPreserved(path));
        }

        Assert.Equal(original, File.ReadAllBytes(path));   // 원본은 그대로
        Assert.Equal(bakBefore, File.ReadAllBytes(bak));   // .bak 으로 덮어쓰지 않았다
        Assert.Empty(Directory.GetFiles(_dir, "locked-hosts.json.corrupt-*"));
        Assert.True(Warnings("locked-hosts.json") >= 1);
        // 잠금이 풀리면 원본 사본을 만들 수 있어 저장도 허용된다
        Assert.True(SafeFile.EnsureOriginalPreserved(path));
    }

    [Fact]
    public void 잠깐_잡혀_있다_풀리면_다시_읽어_정상으로_읽는다()
    {
        var path = TempFile("brief-lock.json");
        SafeFile.WriteProtected(path, "[\"ok\"]");
        using var locked = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            locked.Set();
            Thread.Sleep(100);
        });
        holder.Start();
        locked.Wait();

        var list = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out var failed);
        holder.Join();

        Assert.False(failed);
        Assert.Equal("ok", list.Single());
        Assert.Empty(Directory.GetFiles(_dir, "brief-lock.json.corrupt-*"));
    }

    [Fact]
    public void 내용이_깨진_파일은_예전처럼_사본을_보관하고_bak_으로_복구한다()
    {
        var path = TempFile("broken.json");
        SafeFile.WriteProtected(path, "[\"a\"]");
        SafeFile.WriteProtected(path, "[\"b\"]");
        File.WriteAllText(path, "{ not json and not protected");

        var list = SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out var failed);

        Assert.False(failed);
        Assert.Equal("a", list.Single());
        Assert.Single(Directory.GetFiles(_dir, "broken.json.corrupt-*"));
    }

    // ----- 7. cloud_profiles.json 읽기 실패 보호 -----

    [Fact]
    public void cloud_profiles_json_을_읽지_못하면_원본_사본을_남기고_저장하면_LoadFailed_가_풀린다()
    {
        var path = Path.Combine(AppPaths.DataDir, "cloud_profiles.json");
        var bak = SafeFile.BackupPath(path);
        try
        {
            File.Delete(path); File.Delete(bak);
            File.WriteAllText(path, "{ broken profiles");

            var profiles = CloudStore.Load();
            Assert.Empty(profiles);
            Assert.True(CloudStore.LoadFailed);
            var copies = Directory.GetFiles(AppPaths.DataDir, "cloud_profiles.json.corrupt-*");
            Assert.NotEmpty(copies);
            Assert.Contains(copies, c => File.ReadAllText(c) == "{ broken profiles");

            CloudStore.Save(new List<CloudProfile>());   // 사본이 있으므로 저장은 된다
            Assert.False(CloudStore.LoadFailed);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(path)));
        }
        finally
        {
            File.Delete(path); File.Delete(bak);
            foreach (var c in Directory.GetFiles(AppPaths.DataDir, "cloud_profiles.json.corrupt-*")) File.Delete(c);
        }
    }

    // ----- 8. login.json -----

    private static (LoginIdentity who, LoginConfig cfg) Sample() =>
        (new LoginIdentity(LoginProviderKind.GitHub, "octocat", "Octo", "42"),
         new LoginConfig { Provider = LoginProviderKind.GitHub, ClientId = "cid", AllowedAccounts = { "octocat" } });

    [Fact]
    public void login_json_은_직전_기록을_bak_으로_남기지_않고_Clear_는_bak_도_지운다()
    {
        var file = Path.Combine(AppPaths.RootDir, LoginState.FileName);
        var bak = SafeFile.BackupPath(file);
        try
        {
            File.Delete(file); File.Delete(bak);
            var (who, cfg) = Sample();
            LoginState.Save(who, cfg);
            LoginState.Save(who, cfg);   // 두 번째 저장 — 예전에는 직전 기록이 .bak 으로 남았다
            Assert.False(File.Exists(bak));
            Assert.Equal("octocat", LoginState.Load()!.Account);

            // 예전 버전이 남긴 .bak 이 있으면 저장할 때 지운다
            File.WriteAllBytes(bak, File.ReadAllBytes(file));
            LoginState.Save(who, cfg);
            Assert.False(File.Exists(bak));

            File.WriteAllBytes(bak, File.ReadAllBytes(file));
            LoginState.Clear();
            Assert.False(File.Exists(file));
            Assert.False(File.Exists(bak));   // 남아 있으면 로그아웃해도 .bak 으로 복구된다
            Assert.Null(LoginState.Load());
        }
        finally { File.Delete(file); File.Delete(bak); }
    }

    [Fact]
    public void 암호화_표식이_없는_평문_login_json_은_받아들이지_않는다()
    {
        var file = Path.Combine(AppPaths.RootDir, LoginState.FileName);
        var bak = SafeFile.BackupPath(file);
        try
        {
            var (who, cfg) = Sample();
            var plain = JsonSerializer.Serialize(LoginState.Create(who, cfg, false, DateTime.UtcNow));
            File.WriteAllText(file, plain);

            Assert.Null(LoginState.Load());          // 무효 → 다시 로그인
            Assert.Equal(plain, File.ReadAllText(file));   // 읽는 것만으로 암호화해 받아들이지도 않는다
            Assert.False(SafeFile.IsProtected(File.ReadAllBytes(file)));

            // 정상 저장이 평문을 덮어쓴다
            LoginState.Save(who, cfg);
            Assert.True(SafeFile.IsProtected(File.ReadAllBytes(file)));
            Assert.NotNull(LoginState.Load());
        }
        finally { File.Delete(file); File.Delete(bak); }
    }

    // ----- 9. 남은 복호화 kubeconfig 정리 -----

    [Fact]
    public void 시작할_때_공통_폴더와_모든_프로필의_k8s_run_을_정리한다()
    {
        var root = Path.Combine(_dir, "k8s-root");
        var users = Path.Combine(root, "users");
        string[] dirs =
        {
            Path.Combine(root, "k8s-run"),
            Path.Combine(users, "github_1", "k8s-run"),
            Path.Combine(users, "google_9", "k8s-run"),
        };
        foreach (var d in dirs)
        {
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "left.yaml"), "kubeconfig");
        }
        Directory.CreateDirectory(Path.Combine(users, "github_2"));   // k8s-run 이 없는 프로필

        // 다른 Nubis 가 쓰는 중인 파일(열려 있음)은 지워지지 않고 남는다
        using var held = SecureTempFile.Create(dirs[1], "in-use");

        var n = SecureTempFile.CleanupAllStale(root, users);

        Assert.Equal(3, n);   // 공통 · github_1 · google_9 의 left.yaml (열려 있는 held 는 제외)
        Assert.Empty(Directory.GetFiles(dirs[0]));
        Assert.Empty(Directory.GetFiles(dirs[2]));
        Assert.Equal(new[] { held.Path }, Directory.GetFiles(dirs[1]));
    }

    // ----- 10. 예전 폴더의 평문 .bak -----

    [Fact]
    public void 예전_폴더의_평문_bak_도_암호화해_옮기고_예전_파일을_지운다()
    {
        var legacy = Path.Combine(_dir, "legacy");
        var current = Path.Combine(_dir, "current");
        Directory.CreateDirectory(legacy);
        Directory.CreateDirectory(current);
        var src = Path.Combine(legacy, "hosts.json.bak");
        var dst = Path.Combine(current, "hosts.json.bak");
        File.WriteAllText(src, "[\"10.1.2.3\"]");
        File.Copy(src, dst);

        AppPaths.RemoveMigratedPlaintext(src, dst);

        Assert.False(File.Exists(src));
        Assert.True(SafeFile.IsProtected(File.ReadAllBytes(dst)));
        Assert.Equal("[\"10.1.2.3\"]", SafeFile.UnprotectBytes(File.ReadAllBytes(dst)));
        // 목록에 없는 .bak 은 건드리지 않는다
        var other = Path.Combine(legacy, "notes.txt.bak");
        File.WriteAllText(other, "x");
        File.Copy(other, Path.Combine(current, "notes.txt.bak"));
        AppPaths.RemoveMigratedPlaintext(other, Path.Combine(current, "notes.txt.bak"));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void 예전_폴더에_남은_평문_파일을_찾는다_암호화된_것은_제외()
    {
        var legacy = Path.Combine(_dir, "legacy2");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "hosts.json"), "[]");
        File.WriteAllText(Path.Combine(legacy, "vault.json.bak"), "[]");
        File.WriteAllBytes(Path.Combine(legacy, "known_hosts.json"), SafeFile.ProtectBytes("{}"));
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "{}");   // 목록에 없는 파일

        var left = AppPaths.FindPlaintextLeftovers(legacy).Select(Path.GetFileName).OrderBy(x => x).ToList();

        Assert.Equal(new[] { "hosts.json", "vault.json.bak" }, left);
    }
}
