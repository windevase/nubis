using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit16CoreLoginVaultTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit16-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    // 1. AUDIT-CORE-01: KnownHostStore LockedUnread latch, SessionRejected, mixed-case REJECTED preference

    [Fact]
    public void KnownHostStore_LockedUnread_PersistsAfterFileChange_AndKeepsRejectedInSession()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        const string hostKey = "locked.example:22";
        const string rejectedFp = "REJECTED ssh-ed25519 SHA256:lockedreject";
        const string trustedFp = "ssh-ed25519 SHA256:lockedtrust";
        try
        {
            AppPaths.UseDataDir(dir);
            var khPath = AppPaths.KnownHostsFile;
            SafeFile.WriteProtected(khPath, JsonSerializer.Serialize(new Dictionary<string, string> { [hostKey] = trustedFp }), keepBackup: false);

            // 파일을 배타적으로 잠가 LockedUnread 상태를 만든다
            using (var lockStream = new FileStream(khPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var before = KnownHostStore.Get(hostKey);
                Assert.True(SafeFile.IsLockedUnread(khPath));
                Assert.True(KnownHostStore.LoadFailed);
                Assert.Equal(KnownHostStore.UnavailableMark, before);

                // 잠긴 상태에서 거부 표시를 저장해도 예외 없이 SessionRejected 에 남는다
                KnownHostStore.Set(hostKey, rejectedFp);
                Assert.Equal(rejectedFp, KnownHostStore.Get(hostKey));
                Assert.Equal(rejectedFp, KnownHostStore.Get("LOCKED.EXAMPLE:22"));
                Assert.Equal(rejectedFp, KnownHostStore.Load()[hostKey]);
            }

            // 잠금이 풀리고 파일 내용·크기·수정 시각이 바뀌어도 LockedUnread 래치는 유지된다
            SafeFile.WriteProtected(khPath, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [hostKey] = trustedFp,
                ["other.example:22"] = trustedFp,
            }), keepBackup: false);
            File.SetLastWriteTimeUtc(khPath, DateTime.UtcNow.AddMinutes(2));

            Assert.Equal(KnownHostStore.UnavailableMark, KnownHostStore.Get("other.example:22"));
            Assert.True(KnownHostStore.LoadFailed);
            // SessionRejected 는 여전히 최우선으로 유지된다
            Assert.Equal(rejectedFp, KnownHostStore.Get(hostKey));

            // 비거부 Set 은 LockedUnread 파일 덮어쓰기를 막고 디스크 원본 바이트를 그대로 유지한다
            var diskBefore = File.ReadAllBytes(khPath);
            KnownHostStore.Set("other.example:22", trustedFp);
            Assert.Equal(diskBefore, File.ReadAllBytes(khPath));

            // Remove 는 SessionRejected 항목도 지운다
            KnownHostStore.Remove(hostKey);
            Assert.Equal(KnownHostStore.UnavailableMark, KnownHostStore.Get(hostKey));
        }
        finally
        {
            KnownHostStore.Remove(hostKey);
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    [Fact]
    public void KnownHostStore_MixedCaseDuplicateKeys_PrefersRejected()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        const string lowerKey = "mixed.example:22";
        const string upperKey = "MIXED.EXAMPLE:22";
        const string trustedFp = "ssh-ed25519 SHA256:trustedkey";
        const string rejectedFp = "REJECTED ssh-ed25519 SHA256:rejectedkey";
        try
        {
            AppPaths.UseDataDir(dir);
            var json = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [upperKey] = trustedFp,
                [lowerKey] = rejectedFp,
            });
            SafeFile.WriteProtected(AppPaths.KnownHostsFile, json, keepBackup: false);

            // 대문자 키로 정확히 조회해도 소문자 키의 REJECTED 를 우선한다
            Assert.Equal(rejectedFp, KnownHostStore.Get(upperKey));
            Assert.Equal(rejectedFp, KnownHostStore.Get(lowerKey));
            Assert.Equal(rejectedFp, KnownHostStore.Get("Mixed.Example:22"));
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

    [Fact]
    public void KnownHostStore_NewPersistedRejectedKey_ClearsStaleSessionRejected()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        var khPath = Path.Combine(dir, "known_hosts.json");
        const string hostKey = "rotated.example:22";
        const string rejectedFp1 = "REJECTED ssh-ed25519 SHA256:oldrejected";
        const string rejectedFp2 = "REJECTED ssh-ed25519 SHA256:newrejected";
        try
        {
            AppPaths.UseDataDir(dir);
            SafeFile.WriteProtected(khPath, "{}", keepBackup: false);
            _ = KnownHostStore.Get(hostKey);
            File.SetAttributes(khPath, FileAttributes.ReadOnly);
            KnownHostStore.Set(hostKey, rejectedFp1);
            Assert.Equal(rejectedFp1, KnownHostStore.Get(hostKey));

            // 쓰기가 가능해진 뒤 새 거부 지문을 저장하면 오래된 SessionRejected 가 새 거부 지문을 가리지 않아야 한다
            File.SetAttributes(khPath, FileAttributes.Normal);
            KnownHostStore.Set(hostKey, rejectedFp2);
            Assert.Equal(rejectedFp2, KnownHostStore.Get(hostKey));
            Assert.Equal(rejectedFp2, KnownHostStore.Load()[hostKey]);
        }
        finally
        {
            if (File.Exists(khPath)) File.SetAttributes(khPath, FileAttributes.Normal);
            KnownHostStore.Remove(hostKey);
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    // 2. AUDIT-VAULT-02: VaultStore filters null entries and normalizes null string fields

    [Fact]
    public void VaultStore_FiltersNullEntries_AndNormalizesNullFields()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        var id = Guid.NewGuid();
        try
        {
            AppPaths.UseDataDir(dir);
            VaultStore.ResetForTests();
            var json = $$"""
            [
              null,
              {
                "Id": "{{id}}",
                "Name": null,
                "Username": null,
                "Note": null
              }
            ]
            """;
            SafeFile.WriteProtected(VaultStore.FilePath, json, keepBackup: false);

            var all = VaultStore.All();
            Assert.Single(all);
            Assert.Equal(id, all[0].Id);
            Assert.Equal("", all[0].Name);
            Assert.Equal("", all[0].Username);
            Assert.Equal("", all[0].Note);
        }
        finally
        {
            SafeFile.ForgetLoadState(VaultStore.FilePath);
            VaultStore.ResetForTests();
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    // 3. AUDIT-CORE-03: HostEntry.EffectiveUsername & ResetDetectedOsOnTargetChange

    [Fact]
    public void HostEntry_EffectiveUsername_RespectsHostVaultVsDefaultVaultPrecedence()
    {
        var prevDir = AppPaths.DataDir;
        var prevDefaultSsh = SettingsStore.Current.DefaultSshVaultId;
        var dir = MakeTempDir();
        try
        {
            AppPaths.UseDataDir(dir);
            VaultStore.ResetForTests();

            var hostVault = new VaultEntry { Name = "HostV", Username = "host-vault-user" };
            var defaultVault = new VaultEntry { Name = "DefaultV", Username = "default-vault-user" };
            VaultStore.Upsert(hostVault);
            VaultStore.Upsert(defaultVault);
            SettingsStore.Current.DefaultSshVaultId = defaultVault.Id;

            var profile = new CloudProfile { Name = "P", DefaultUsername = "profile-user" };

            // 호스트에 직접 고른 Vault 가 있으면 호스트 Username 보다 우선
            var withHostVault = new HostEntry { Protocol = Protocol.Ssh, Username = "host-user", VaultId = hostVault.Id };
            Assert.Equal("host-vault-user", withHostVault.EffectiveUsername(profile));

            // 기본 Vault(설정의 DefaultSshVaultId)만 적용되면 호스트 Username 이 우선
            var withHostUser = new HostEntry { Protocol = Protocol.Ssh, Username = "host-user" };
            Assert.Equal("host-user", withHostUser.EffectiveUsername(profile));

            // 호스트 Username 이 비어 있으면 프로필 DefaultUsername 이 설정 기본 Vault 보다 우선 (WithDefaults 와 동일)
            var withoutHostUser = new HostEntry { Protocol = Protocol.Ssh, Username = "" };
            Assert.Equal("profile-user", withoutHostUser.EffectiveUsername(profile));

            // 프로필에 기본 Vault 가 지정되면 비어 있는 호스트 Username 을 기본 Vault 사용자명으로 채운다
            var profileWithVault = new CloudProfile { Name = "PV", DefaultUsername = "profile-user", SshVaultId = defaultVault.Id };
            Assert.Equal("default-vault-user", withoutHostUser.EffectiveUsername(profileWithVault));
            Assert.Equal("host-user", withHostUser.EffectiveUsername(profileWithVault));

            // 프로필이 없으면 설정의 기본 Vault 사용자명 사용
            Assert.Equal("default-vault-user", withoutHostUser.EffectiveUsername(null));
        }
        finally
        {
            SettingsStore.Current.DefaultSshVaultId = prevDefaultSsh;
            SafeFile.ForgetLoadState(VaultStore.FilePath);
            VaultStore.ResetForTests();
            AppPaths.UseDataDir(prevDir);
            TryDelete(dir);
        }
    }

    [Fact]
    public void HostEntry_ResetDetectedOsOnTargetChange_ClearsOsOnlyForNonCloud()
    {
        var direct = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.1",
            Os = "Ubuntu 24.04",
            OsDistro = "ubuntu",
            SshBannerOs = "unix-sh",
        };
        direct.ResetDetectedOsOnTargetChange();
        Assert.Null(direct.SshBannerOs);
        Assert.Null(direct.OsDistro);
        Assert.Null(direct.Os);

        var cloud = new HostEntry
        {
            Protocol = Protocol.Ssh,
            Address = "10.0.0.2",
            CloudProfileId = Guid.NewGuid(),
            Os = "Amazon Linux 2023",
            OsDistro = "amzn",
            SshBannerOs = "unix-sh",
        };
        cloud.ResetDetectedOsOnTargetChange();
        Assert.Null(cloud.SshBannerOs);
        Assert.Null(cloud.OsDistro);
        Assert.Equal("Amazon Linux 2023", cloud.Os);
    }

    // 4. CKI-02: SecureTempFile.Dispose retries deleting after external handle release

    [Fact]
    public void SecureTempFile_Dispose_RetriesDeleteAfterExternalHandleRelease()
    {
        var dir = MakeTempDir();
        try
        {
            var temp = SecureTempFile.Create(dir, "apiVersion: v1\n");
            var path = temp.Path;
            Assert.True(File.Exists(path));

            using (var externalReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // 외부 프로세스가 읽고 있는 동안에는 삭제가 실패한다
                temp.Dispose();
                Assert.True(File.Exists(path));
            }

            // 외부 핸들이 닫힌 뒤 다시 Dispose 하면 파일을 정리한다
            temp.Dispose();
            Assert.False(File.Exists(path));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // 5. AUDIT-LOGIN-04: Profiles.HasUserData checks k8s_clusters.json and .bak files

    [Theory]
    [InlineData("hosts.json")]
    [InlineData("vault.json")]
    [InlineData("cloud_profiles.json")]
    [InlineData("k8s_clusters.json")]
    [InlineData("hosts.json.bak")]
    [InlineData("vault.json.bak")]
    [InlineData("cloud_profiles.json.bak")]
    [InlineData("k8s_clusters.json.bak")]
    public void Profiles_HasUserData_DetectsDataAndBackupFiles(string fileName)
    {
        var dir = MakeTempDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, fileName), "{}", new UTF8Encoding(false));
            Assert.True(Profiles.HasUserData(dir));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Profiles_HasUserData_ReturnsFalseForEmptyOrSettingsOnly()
    {
        var dir = MakeTempDir();
        try
        {
            Assert.False(Profiles.HasUserData(dir));
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{}", new UTF8Encoding(false));
            Assert.False(Profiles.HasUserData(dir));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    // 6. AUDIT-LOGIN-05: AppSettings.Normalize clamps RememberHours/OfflineDays & LoginState.Normalize

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(721, 0)]
    [InlineData(0, 0)]
    [InlineData(720, 720)]
    public void AppSettings_Normalize_ClampsRememberHours(int input, int expected)
    {
        var s = new AppSettings { Login = new LoginConfig { RememberHours = input } };
        s.Normalize();
        Assert.Equal(expected, s.Login.RememberHours);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(31, 0)]
    [InlineData(0, 0)]
    [InlineData(30, 30)]
    public void AppSettings_Normalize_ClampsOfflineDays(int input, int expected)
    {
        var s = new AppSettings { Login = new LoginConfig { OfflineDays = input } };
        s.Normalize();
        Assert.Equal(expected, s.Login.OfflineDays);
    }

    [Fact]
    public void LoginState_Load_NormalizesNullStringFields()
    {
        var loginPath = Path.Combine(AppPaths.RootDir, LoginState.FileName);
        byte[]? prevBytes = File.Exists(loginPath) ? File.ReadAllBytes(loginPath) : null;
        try
        {
            const string json = """
            {
              "Provider": 1,
              "ClientId": null,
              "Account": null,
              "AccountId": null,
              "Org": null,
              "Tenant": null
            }
            """;
            SafeFile.WriteProtected(loginPath, json, keepBackup: false);

            var loaded = LoginState.Load();
            Assert.NotNull(loaded);
            Assert.Equal("", loaded!.ClientId);
            Assert.Equal("", loaded.Account);
            Assert.Equal("", loaded.AccountId);
            Assert.Equal("", loaded.Org);
            Assert.Equal("", loaded.Tenant);
        }
        finally
        {
            if (prevBytes != null) File.WriteAllBytes(loginPath, prevBytes);
            else if (File.Exists(loginPath)) File.Delete(loginPath);
            SafeFile.ForgetLoadState(loginPath);
        }
    }

    [Fact]
    public void KnownHostStore_ReviewFix_SessionRejected_ClearedBySetTrustedWhenUnread_AndCaseInsensitiveLoadOverlay()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        const string lowerKey = "overlay.example:22";
        const string upperKey = "OVERLAY.EXAMPLE:22";
        const string trustedFp = "ssh-ed25519 SHA256:overlaytrust";
        const string rejectedFp = "REJECTED ssh-ed25519 SHA256:overlayreject";
        try
        {
            AppPaths.UseDataDir(dir);
            var khPath = AppPaths.KnownHostsFile;
            SafeFile.WriteProtected(khPath, JsonSerializer.Serialize(new Dictionary<string, string> { [upperKey] = trustedFp }), keepBackup: false);

            using (var lockStream = new FileStream(khPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(KnownHostStore.UnavailableMark, KnownHostStore.Get(upperKey));
                KnownHostStore.Set(lowerKey, rejectedFp);
                Assert.Equal(rejectedFp, KnownHostStore.Get(upperKey));

                // 잠긴 상태에서 다른 대소문자 키로 trusted 를 넣으면 SessionRejected 가 지워진다
                KnownHostStore.Set(upperKey, trustedFp);
                Assert.Equal(trustedFp, KnownHostStore.Get(lowerKey));
                Assert.Equal(trustedFp, KnownHostStore.Get(upperKey));

                // 다시 SessionRejected 를 넣고 Load() 시 대소문자 다른 키를 덮어쓰는지 확인
                KnownHostStore.Set(lowerKey, rejectedFp);
                var loaded = KnownHostStore.Load();
                Assert.Single(loaded);
                Assert.Equal(rejectedFp, loaded[lowerKey]);
            }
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

    [Fact]
    public void KnownHostStore_ReviewFix_MixedCaseDuplicateRejected_ClearedBySetTrustedAndRemove()
    {
        var prevDir = AppPaths.DataDir;
        var dir = MakeTempDir();
        const string lowerKey = "dup.example:22";
        const string upperKey = "DUP.EXAMPLE:22";
        const string trustedFp = "ssh-ed25519 SHA256:duptrust";
        const string rejectedFp = "REJECTED ssh-ed25519 SHA256:dupreject";
        try
        {
            AppPaths.UseDataDir(dir);
            SafeFile.WriteProtected(AppPaths.KnownHostsFile, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [upperKey] = trustedFp,
                [lowerKey] = rejectedFp,
            }), keepBackup: false);

            // 대문자 키가 이미 trusted 여도 소문자 REJECTED 중복 키가 있으면 Set(upperKey, trustedFp) 가 조기 반환하지 않고 정리한다
            KnownHostStore.Set(upperKey, trustedFp);
            Assert.Equal(trustedFp, KnownHostStore.Get(lowerKey));
            Assert.Single(KnownHostStore.Load());

            // 다시 중복 키를 심고 Remove(lowerKey) 로 대문자 키까지 정리되는지 확인
            SafeFile.WriteProtected(AppPaths.KnownHostsFile, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [upperKey] = trustedFp,
                [lowerKey] = rejectedFp,
            }), keepBackup: false);
            File.SetLastWriteTimeUtc(AppPaths.KnownHostsFile, DateTime.UtcNow.AddMinutes(1));
            KnownHostStore.Remove(lowerKey);
            Assert.Null(KnownHostStore.Get(upperKey));
            Assert.Empty(KnownHostStore.Load());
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

    [Fact]
    public void BulkEdit_ReviewFix_ResetsDetectedOsOnPortAndUsePublicIpChange()
    {
        var hPort = new HostEntry
        {
            Label = "h1",
            Protocol = Protocol.Ssh,
            Address = "10.0.0.1",
            Port = 22,
            Os = "Ubuntu 22.04",
            OsDistro = "ubuntu",
            SshBannerOs = SshServerOs.Unix,
        };
        Assert.Equal(1, new BulkEdit { Port = 2222 }.Apply(new[] { hPort }));
        Assert.Equal(2222, hPort.Port);
        Assert.Null(hPort.Os);
        Assert.Null(hPort.OsDistro);
        Assert.Null(hPort.SshBannerOs);

        var hPub = new HostEntry
        {
            Label = "h2",
            Protocol = Protocol.Ssh,
            Address = "10.0.0.2",
            PublicIp = "203.0.113.2",
            UsePublicIp = false,
            Port = 22,
            Os = "Ubuntu 22.04",
            OsDistro = "ubuntu",
            SshBannerOs = SshServerOs.Unix,
        };
        Assert.Equal(1, new BulkEdit { UsePublicIp = true }.Apply(new[] { hPub }));
        Assert.True(hPub.UsePublicIp);
        Assert.Null(hPub.Os);
        Assert.Null(hPub.OsDistro);
        Assert.Null(hPub.SshBannerOs);
    }
}
