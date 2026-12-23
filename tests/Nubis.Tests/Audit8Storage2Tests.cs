using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 전수 검수 8 저장소 2차 재검증 보완 — 공유 정적 상태(SettingsStore · VaultStore · 데이터 폴더)를 만지므로 다른 테스트와 동시에 돌지 않는다
/// </summary>
[Collection("settings")]
public class Audit8Storage2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nubis-audit8s2-" + Guid.NewGuid().ToString("N"));

    public Audit8Storage2Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string TempFile(string name) => Path.Combine(_dir, name);

    private static string[]? ReadList(string path, out bool failed) =>
        SafeFile.LoadProtected(path, s => JsonSerializer.Deserialize<string[]>(s), () => Array.Empty<string>(), out failed);

    // ----- 1. 원본 손상 + .bak 잠김 -----

    [Fact]
    public void 원본이_손상됐고_bak_이_잠겨_있으면_빈_목록으로_시작하고_저장을_막는다()
    {
        var path = TempFile("corrupt-locked-bak.json");
        SafeFile.WriteProtected(path, "[\"a\"]");
        SafeFile.WriteProtected(path, "[\"b\"]");   // .bak = a (유일한 정상 사본)
        File.WriteAllText(path, "{ not json");        // 원본 손상
        var bak = SafeFile.BackupPath(path);
        var bakBefore = File.ReadAllBytes(bak);

        using (new FileStream(bak, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var list = ReadList(path, out var failed);
            Assert.True(failed);
            Assert.Empty(list!);
        }

        // 잠금이 풀려도 이번 실행에서는 저장하지 않는다 (저장하면 File.Replace 가 손상본을 .bak 에 덮는다)
        Assert.False(SafeFile.EnsureOriginalPreserved(path));
        Assert.True(SafeFile.IsLockedUnread(path));
        Assert.Equal(bakBefore, File.ReadAllBytes(bak));
        Assert.Equal("{ not json", File.ReadAllText(path));
        Assert.Contains("잠가", SafeFile.BlockedSaveMessage(path, "generic"));

        // 다시 시작(상태 초기화)하면 .bak 으로 복구된다
        SafeFile.ForgetLoadState(path);
        var again = ReadList(path, out var failed2);
        Assert.False(failed2);
        Assert.Equal(new[] { "a" }, again);
    }

    [Fact]
    public void 원본이_손상됐고_bak_이_정상이면_그대로_복구한다()
    {
        var path = TempFile("corrupt-ok-bak.json");
        SafeFile.WriteProtected(path, "[\"a\"]");
        SafeFile.WriteProtected(path, "[\"b\"]");
        File.WriteAllText(path, "{ not json");

        var list = ReadList(path, out var failed);

        Assert.False(failed);
        Assert.Equal(new[] { "a" }, list);
        Assert.False(SafeFile.IsLockedUnread(path));
    }

    // ----- 3. 기본 포트 저장 실패 -----

    [Fact]
    public void 기본_포트_저장에_실패하면_false_이고_메모리_값이_되돌아온다()
    {
        var path = Path.Combine(AppPaths.DataDir, "settings.json");
        Assert.True(SettingsStore.UpdateState(_ => { }));   // 파일이 있게
        var (ssh, rdp) = (SettingsStore.Current.DefaultSshPort, SettingsStore.Current.DefaultRdpPort);
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(MainWindow.SaveDefaultPortSettings(2222, 33890));
                Assert.NotNull(SettingsStore.LastWriteError);
            }
            Assert.Equal(ssh, SettingsStore.Current.DefaultSshPort);   // 저장 못 한 값이 이번 실행에 남지 않는다
            Assert.Equal(rdp, SettingsStore.Current.DefaultRdpPort);

            Assert.True(MainWindow.SaveDefaultPortSettings(2222, 33890));   // 풀리면 저장된다
            Assert.Equal(2222, SettingsStore.Current.DefaultSshPort);
            Assert.Equal(33890, SettingsStore.Current.DefaultRdpPort);
        }
        finally { SettingsStore.Update(s => { s.DefaultSshPort = ssh; s.DefaultRdpPort = rdp; }); }
    }

    // ----- 4. 프로필·설정 기본 Vault 계정 (불완전한 Vault) -----

    private static string NewName(string p) => p + Guid.NewGuid().ToString("N")[..6];

    private sealed class VaultIncomplete : IDisposable
    {
        private readonly Guid? _sshDefault, _rdpDefault;
        private readonly bool _failed, _recovered;

        public VaultIncomplete(bool recovered)
        {
            VaultStore.Preload();   // 먼저 적재해 두어야 아래 상태 값이 적재로 덮이지 않는다
            _failed = VaultStore.LoadFailed;
            _recovered = VaultStore.LoadRecovered;
            _sshDefault = SettingsStore.Current.DefaultSshVaultId;
            _rdpDefault = SettingsStore.Current.DefaultRdpVaultId;
            VaultStore.LoadFailed = !recovered;
            VaultStore.LoadRecovered = recovered;
        }

        public void Dispose()
        {
            VaultStore.LoadFailed = _failed;
            VaultStore.LoadRecovered = _recovered;
            SettingsStore.Current.DefaultSshVaultId = _sshDefault;
            SettingsStore.Current.DefaultRdpVaultId = _rdpDefault;
        }
    }

    [Theory]
    [InlineData(true)]    // .bak 으로 복구
    [InlineData(false)]   // 읽지 못함
    public void 불완전한_Vault_에서_프로필_기본_계정을_못_찾으면_다음_순위로_넘어가지_않는다(bool recovered)
    {
        using var _ = new VaultIncomplete(recovered);
        var other = new VaultEntry { Name = NewName("a8s2-other-"), Username = "other-user", Password = "pw" };
        VaultStore.Upsert(other);
        try
        {
            SettingsStore.Current.DefaultSshVaultId = other.Id;   // 넘어갈 수 있는 다음 순위(설정 기본 계정)
            var profile = new CloudProfile { SshVaultId = Guid.NewGuid(), RdpVaultId = Guid.NewGuid() };
            var ssh = new HostEntry { Address = "10.0.0.1", Protocol = Protocol.Ssh };
            var rdp = new HostEntry { Address = "10.0.0.2", Protocol = Protocol.Rdp };
            // Upsert 가 LoadFailed 를 풀었을 수 있으니 상태를 다시 맞춘다
            VaultStore.LoadFailed = !recovered;
            VaultStore.LoadRecovered = recovered;

            Assert.Throws<VaultUnavailableException>(() => ssh.WithDefaults(profile));
            Assert.Throws<VaultUnavailableException>(() => rdp.WithDefaults(profile));
        }
        finally { VaultStore.Remove(other.Id); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 불완전한_Vault_에서_설정_기본_계정을_못_찾으면_접속하지_않는다(bool recovered)
    {
        using var _ = new VaultIncomplete(recovered);
        SettingsStore.Current.DefaultSshVaultId = Guid.NewGuid();
        SettingsStore.Current.DefaultRdpVaultId = Guid.NewGuid();

        Assert.Throws<VaultUnavailableException>(() => new HostEntry { Address = "10.0.0.1", Protocol = Protocol.Ssh }.WithDefaults(null));
        Assert.Throws<VaultUnavailableException>(() => new HostEntry { Address = "10.0.0.2", Protocol = Protocol.Rdp }.WithDefaults(null));
        // 프로필이 있어도 (프로필 기본 계정 지정 없음) 설정 기본 계정 확인이 막힌다
        Assert.Throws<VaultUnavailableException>(() => new HostEntry { Address = "10.0.0.1", Protocol = Protocol.Ssh }.WithDefaults(new CloudProfile()));
    }

    [Fact]
    public void 기본_계정이_지정되지_않았으면_불완전한_Vault_여도_그대로_접속한다()
    {
        using var _ = new VaultIncomplete(recovered: true);
        SettingsStore.Current.DefaultSshVaultId = null;
        SettingsStore.Current.DefaultRdpVaultId = null;

        var host = new HostEntry { Address = "10.0.0.1", Protocol = Protocol.Ssh, Username = "me" };
        Assert.Equal("me", host.WithDefaults(new CloudProfile()).Username);
        Assert.Equal("me", host.WithDefaults(null).Username);
    }

    [Fact]
    public void 호스트에_직접_적은_비밀번호나_프로필_기본_사용자명이_있으면_기본_계정을_보지_않는다()
    {
        using var _ = new VaultIncomplete(recovered: true);
        SettingsStore.Current.DefaultSshVaultId = Guid.NewGuid();

        var own = new HostEntry { Address = "10.0.0.1", Protocol = Protocol.Ssh, Username = "u", Password = "pw" };
        Assert.Equal("u", own.WithDefaults(null).Username);

        var profile = new CloudProfile { DefaultUsername = "prof-user" };
        var plain = new HostEntry { Address = "10.0.0.2", Protocol = Protocol.Ssh };
        Assert.Equal("prof-user", plain.WithDefaults(profile).Username);
    }

    [Fact]
    public void 온전한_Vault_에서는_없는_기본_계정을_건너뛴다()
    {
        VaultStore.Preload();
        var (failed, recovered) = (VaultStore.LoadFailed, VaultStore.LoadRecovered);
        var def = SettingsStore.Current.DefaultSshVaultId;
        try
        {
            VaultStore.LoadFailed = false;
            VaultStore.LoadRecovered = false;
            SettingsStore.Current.DefaultSshVaultId = Guid.NewGuid();   // 지워진 계정
            var profile = new CloudProfile { SshVaultId = Guid.NewGuid() };

            var c = new HostEntry { Address = "10.0.0.1", Protocol = Protocol.Ssh, Username = "me" }.WithDefaults(profile);   // 던지지 않는다
            Assert.Equal("me", c.Username);
        }
        finally
        {
            VaultStore.LoadFailed = failed;
            VaultStore.LoadRecovered = recovered;
            SettingsStore.Current.DefaultSshVaultId = def;
        }
    }

    // ----- 5. settings.json 잠김 알림 -----

    [Fact]
    public void settings_json_이_잠겨_읽지_못하면_저장을_막고_실행당_한_번_알린다()
    {
        var path = Path.Combine(AppPaths.DataDir, "settings.json");
        Assert.True(SettingsStore.UpdateState(_ => { }));
        SettingsStore.ResetSaveBlockedForTests();
        var raised = 0;
        void Handler() => raised++;
        SettingsStore.SaveBlocked += Handler;
        try
        {
            // 시작 때 다른 프로그램이 잠가 읽지 못한 것으로 기록한다
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                SafeFile.Load(path, s => JsonSerializer.Deserialize<AppSettings>(s), () => new AppSettings(), out _, restoreBackup: false);
            Assert.True(SafeFile.IsLockedUnread(path));
            Assert.False(SettingsStore.SaveBlockedSeen);

            Assert.False(SettingsStore.UpdateState(s => s.FontSize = s.FontSize));
            Assert.True(SettingsStore.SaveBlockedSeen);
            Assert.Equal(1, raised);
            Assert.Contains("잠가", SettingsStore.LastWriteError);

            // 같은 실행에서 다시 막혀도 알림은 한 번
            Assert.False(SettingsStore.UpdateState(s => s.FontSize = s.FontSize));
            Assert.Equal(1, raised);
        }
        finally
        {
            SettingsStore.SaveBlocked -= Handler;
            SafeFile.ForgetLoadState(path);
            SettingsStore.ResetSaveBlockedForTests();
            Assert.True(SettingsStore.UpdateState(_ => { }));   // 다른 테스트를 위해 저장이 되는 상태로
        }
    }

    [Fact]
    public void 일반_저장_실패는_잠금_알림을_만들지_않는다()
    {
        var path = Path.Combine(AppPaths.DataDir, "settings.json");
        Assert.True(SettingsStore.UpdateState(_ => { }));
        SettingsStore.ResetSaveBlockedForTests();
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))   // 읽기 실패 기록 없이 쓸 때만 잠김
            Assert.False(SettingsStore.UpdateState(s => s.FontSize = s.FontSize));
        Assert.False(SettingsStore.SaveBlockedSeen);
        Assert.True(SettingsStore.UpdateState(_ => { }));
    }

    // ----- 6. 예전 폴더의 평문 login.json -----

    [Fact]
    public void 예전_폴더의_login_json_은_복사_암호화하지_않고_예전_파일만_지운다()
    {
        var legacy = Path.Combine(_dir, "login-legacy");
        var current = Path.Combine(_dir, "login-current");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "login.json"), "{\"Account\":\"someone\"}");
        File.WriteAllText(Path.Combine(legacy, "login.json.bak"), "{\"Account\":\"older\"}");
        File.WriteAllText(Path.Combine(legacy, "hosts.json"), "[]");

        AppPaths.MigrateFiles(legacy, current);

        Assert.False(File.Exists(Path.Combine(current, "login.json")));
        Assert.False(File.Exists(Path.Combine(current, "login.json.bak")));
        Assert.False(File.Exists(Path.Combine(legacy, "login.json")));
        Assert.False(File.Exists(Path.Combine(legacy, "login.json.bak")));
        // 다른 파일은 그대로 옮긴다
        Assert.True(SafeFile.IsProtected(File.ReadAllBytes(Path.Combine(current, "hosts.json"))));
    }

    // ----- 8. 원본 없음 + .bak 손상 -----

    [Fact]
    public void 원본이_없고_bak_이_손상됐으면_bak_의_corrupt_사본을_남긴다()
    {
        var path = TempFile("missing-corrupt-bak.json");
        var bak = SafeFile.BackupPath(path);
        File.WriteAllText(bak, "{ not json");

        var list = ReadList(path, out var failed);

        Assert.True(failed);
        Assert.Empty(list!);
        var copies = Directory.GetFiles(_dir, Path.GetFileName(bak) + ".corrupt-*");
        Assert.Single(copies);
        Assert.Equal("{ not json", File.ReadAllText(copies[0]));

        // 다시 읽어도 사본이 늘지 않는다 (내용이 같으면 새로 만들지 않음)
        SafeFile.ForgetLoadState(path);
        ReadList(path, out _);
        Assert.Single(Directory.GetFiles(_dir, Path.GetFileName(bak) + ".corrupt-*"));
    }

    // ----- 9. 잠금 차단 문구 · 알림 한 번 -----

    [Fact]
    public void 잠금으로_막힌_저장은_원인에_맞는_문구를_쓰고_알림은_파일별_한_번만_낸다()
    {
        var path = TempFile("blocked-notice.json");
        SafeFile.WriteProtected(path, "[\"a\"]");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            _ = ReadList(path, out _);
        Assert.True(SafeFile.IsLockedUnread(path));

        var message = SafeFile.BlockedSaveMessage(path, "원본 사본도 만들지 못해");
        Assert.DoesNotContain("원본 사본", message);
        Assert.Contains("blocked-notice.json", message);
        Assert.Contains("다시 시작", message);

        Assert.True(SafeFile.ShouldNotifySaveFailure(path));
        Assert.False(SafeFile.ShouldNotifySaveFailure(path));   // 종료 때 같은 알림이 거듭 뜨지 않는다
        var other = TempFile("blocked-notice-2.json");
        Assert.True(SafeFile.ShouldNotifySaveFailure(other));   // 잠금이 아닌 실패는 항상 알린다
        Assert.True(SafeFile.ShouldNotifySaveFailure(other));

        SafeFile.ForgetLoadState(path);
        SafeFile.ForgetBlockedNotice(path);
        Assert.Equal("원본 사본도 만들지 못해", SafeFile.BlockedSaveMessage(path, "원본 사본도 만들지 못해"));
    }

    // ----- 10. 점프 서버 Vault 실패 토스트의 호스트 이름 -----

    [Fact]
    public void Vault_확인_실패_알림은_계정을_확인하지_못한_호스트_이름을_쓴다()
    {
        var target = new HostEntry { Label = "target-host", Address = "10.0.0.1" };
        var jump = new HostEntry { Label = "jump-host", Address = "10.0.0.2" };
        var ex = new VaultUnavailableException(jump);

        Assert.Equal("jump-host", ex.HostName);
        Assert.Equal("jump-host", MainWindow.VaultUnavailableHostName(ex, target));
        Assert.Contains("jump-host", ex.Message);
    }

    // ----- 11. 계정 프로필 소유자 전환 때 k8s_clusters.json -----

    [Fact]
    public void ClaimLegacy_는_k8s_clusters_json_과_bak_도_프로필로_옮긴다()
    {
        var root = Path.Combine(_dir, "k8s-root");
        var profile = Path.Combine(_dir, "k8s-profile");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, K8sStore.FileName), "cur");
        File.WriteAllText(Path.Combine(root, K8sStore.FileName + ".bak"), "old");

        Assert.Equal(1, Profiles.ClaimLegacy(root, profile));

        Assert.Equal("cur", File.ReadAllText(Path.Combine(profile, K8sStore.FileName)));
        Assert.Equal("old", File.ReadAllText(Path.Combine(profile, K8sStore.FileName + ".bak")));
        Assert.False(File.Exists(Path.Combine(root, K8sStore.FileName)));
        Assert.False(File.Exists(Path.Combine(root, K8sStore.FileName + ".bak")));
    }
}
