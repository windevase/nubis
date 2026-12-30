using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit23CoreLoginVaultTests
{
    private static string MakeTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit23-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SECURITY.md")) &&
                File.Exists(Path.Combine(dir.FullName, "tools", "build-sshnet.ps1")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void SafeFile_KeepCorruptCopy_DoesNotOverwriteSameSecondDifferentContent()
    {
        var dir = MakeTempDir();
        try
        {
            var path = Path.Combine(dir, "hosts.json");
            File.WriteAllText(path, "corrupt-first", Encoding.UTF8);
            var copy1 = SafeFile.KeepCorruptCopy(path);
            Assert.True(File.Exists(copy1));
            Assert.Equal("corrupt-first", File.ReadAllText(copy1, Encoding.UTF8));

            // 같은 초 안에 다른 내용으로 다시 보관해도 기존 사본을 덮어쓰지 않고 -2 를 만든다
            File.WriteAllText(path, "corrupt-second", Encoding.UTF8);
            var copy2 = SafeFile.KeepCorruptCopy(path);
            Assert.True(File.Exists(copy2));
            Assert.NotEqual(copy1, copy2);
            Assert.Equal("corrupt-first", File.ReadAllText(copy1, Encoding.UTF8));
            Assert.Equal("corrupt-second", File.ReadAllText(copy2, Encoding.UTF8));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SafeFile_ReparsePoint_FailsClosedOnWriteReadAndCopy()
    {
        var root = MakeTempDir();
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        try
        {
            // junction 생성 (관리자 권한 불필요)
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);

            var fileInLink = Path.Combine(link, "secret.json");
            var fileInTarget = Path.Combine(target, "secret.json");
            File.WriteAllText(fileInTarget, "[\"ok\"]", Encoding.UTF8);
            File.SetAttributes(fileInTarget, File.GetAttributes(fileInTarget) | FileAttributes.ReadOnly);

            Assert.True(SecureTempFile.HasReparsePoint(fileInLink));

            // TryClearReadOnly 는 조상 junction 을 통해 속성을 해제하지 않는다
            SafeFile.TryClearReadOnly(fileInLink);
            Assert.NotEqual(FileAttributes.None, File.GetAttributes(fileInTarget) & FileAttributes.ReadOnly);

            // WriteDurable 거부
            Assert.Throws<IOException>(() => SafeFile.WriteDurable(fileInLink, Encoding.UTF8.GetBytes("[]"), keepBackup: true));

            // KeepCorruptCopy 거부
            Assert.Throws<IOException>(() => SafeFile.KeepCorruptCopy(fileInLink));

            // LoadProtected / Load 는 읽거나 복사하지 않고 failed=true 로 실패
            SafeFile.ForgetLoadState(fileInLink);
            var lp = SafeFile.LoadProtected(fileInLink, s => JsonSerializer.Deserialize<List<string>>(s), () => new List<string>(), out var lpFailed);
            Assert.True(lpFailed);
            Assert.Empty(lp);
            Assert.Empty(Directory.GetFiles(target, "*.corrupt-*"));

            SafeFile.ForgetLoadState(fileInLink);
            var l = SafeFile.Load(fileInLink, s => JsonSerializer.Deserialize<List<string>>(s), () => new List<string>(), out var lFailed);
            Assert.True(lFailed);
            Assert.Empty(l);

            // ProtectPlainBackup 도 junction 을 건드리지 않는다
            var bakInTarget = SafeFile.BackupPath(fileInTarget);
            File.WriteAllText(bakInTarget, "[\"plain\"]", Encoding.UTF8);
            SafeFile.ProtectPlainBackup(fileInLink);
            Assert.False(SafeFile.IsProtected(File.ReadAllBytes(bakInTarget)));

            // SettingsStore.RecoverOwner 도 junction 을 읽지 않는다
            var settingsBakInTarget = Path.Combine(target, "settings.json.bak");
            File.WriteAllText(settingsBakInTarget, """{"Login":{"OwnerKey":"owner-1"}}""", Encoding.UTF8);
            var settings = new AppSettings();
            SettingsStore.RecoverOwner(settings, Path.Combine(link, "settings.json.bak"));
            Assert.Equal("", settings.Login.OwnerKey);

            // LogFiles.Append / Rotate 도 junction 을 건드리지 않는다
            var logInLink = Path.Combine(link, "error.log");
            var logInTarget = Path.Combine(target, "error.log");
            LogFiles.Append(logInLink, "should-not-write\r\n");
            Assert.False(File.Exists(logInTarget));

            // VaultEntryDialog.ReadImportedKeyFile 도 junction 을 거부한다
            Assert.Throws<IOException>(() => VaultEntryDialog.ReadImportedKeyFile(fileInLink));
        }
        finally
        {
            try
            {
                if (Directory.Exists(link)) Directory.Delete(link, false);
            }
            catch { }
            try
            {
                foreach (var f in Directory.GetFiles(target))
                {
                    try { File.SetAttributes(f, File.GetAttributes(f) & ~FileAttributes.ReadOnly); } catch { }
                }
                Directory.Delete(root, true);
            }
            catch { }
        }
    }

    [Fact]
    public void HostEntry_ResolveVault_And_WithDefaults_LocalAndMayBeIncomplete()
    {
        var hostVaultId = Guid.NewGuid();
        var profileVaultId = Guid.NewGuid();
        var globalVaultId = Guid.NewGuid();
        var existingGlobal = new VaultEntry { Id = globalVaultId, Name = "global-v", Username = "guser", Password = "gp" };
        var profile = new CloudProfile { SshVaultId = profileVaultId, DefaultUsername = "puser" };

        var prevGlobal = SettingsStore.Current.DefaultSshVaultId;
        var prevFailed = VaultStore.LoadFailed;
        try
        {
            SettingsStore.Current.DefaultSshVaultId = globalVaultId;
            VaultStore.ResetForTests();
            VaultStore.Upsert(existingGlobal);

            // Local 은 VaultId 나 기본 Vault 가 있어도 항상 (null, null) / this
            var local = new HostEntry { Protocol = Protocol.Local, VaultId = globalVaultId };
            Assert.Equal((null, null), local.ResolveVault(profile));
            Assert.Same(local, local.WithDefaults(profile));

            // vault.json 이 불완전(LoadFailed=true)일 때 지정된 VaultId/profile VaultId 가 없으면 기본 계정으로 폴백하지 않는다
            VaultStore.LoadFailed = true;

            var hostWithMissingVault = new HostEntry { Protocol = Protocol.Ssh, VaultId = hostVaultId };
            Assert.Equal((null, null), hostWithMissingVault.ResolveVault(profile));

            var hostWithMissingProfileVault = new HostEntry { Protocol = Protocol.Ssh };
            Assert.Equal((null, null), hostWithMissingProfileVault.ResolveVault(profile));
        }
        finally
        {
            VaultStore.LoadFailed = prevFailed;
            SettingsStore.Current.DefaultSshVaultId = prevGlobal;
            VaultStore.ResetForTests();
        }
    }

    [Fact]
    public void AuditLog_Format_HandlesNullTargets()
    {
        var formatted = AuditLog.Format(new DateTime(2026, 12, 30, 12, 0, 0), "run_command", null!, "echo hi", "ok");
        Assert.Contains("run_command", formatted);
        Assert.Contains("대상: \r\n", formatted);
        Assert.Contains("echo hi", formatted);
    }

    [Fact]
    public void LogFiles_Append_WritesAndRotatesOversizedFile()
    {
        var dir = MakeTempDir();
        try
        {
            var log = Path.Combine(dir, "audit.log");
            LogFiles.Append(log, "hello\r\n");
            Assert.Equal("hello\r\n", File.ReadAllText(log));

            // MaxBytes 초과 파일 회전 확인
            using (var fs = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.None))
                fs.SetLength(LogFiles.MaxBytes);

            LogFiles.Append(log, "after-rotate\r\n");
            Assert.True(File.Exists(log + ".1"));
            Assert.Equal("after-rotate\r\n", File.ReadAllText(log));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [InlineData("https://github.com/windevase/nubis/releases", true)]
    [InlineData("https://github.com/windevase/nubis/releases/latest", true)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1.2.3", true)]
    [InlineData("https://github.com/windevase/nubis/releases/download/v1.2.3/Nubis.zip", false)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/", false)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1.2.3/extra", false)]
    [InlineData("https://github.com/windevase/nubis/releases/latest?redirect=1", false)]
    [InlineData("https://user:pass@github.com/windevase/nubis/releases/latest", false)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1%2f..%2fevil", false)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1%5cevil", false)]
    [InlineData("https://github.com/windevase/nubis/releases/tag/v1..2", false)]
    [InlineData("https://github.com/windevase/nubis/issues/1", false)]
    [InlineData("https://github.com:8443/windevase/nubis/releases/latest", false)]
    public void UpdateCheck_IsWebUrl_StrictReleasesValidation(string url, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsWebUrl(url));
    }

    [Theory]
    [InlineData("https://github.com/login/device", true)]
    [InlineData("https://login.microsoftonline.com/common/oauth2/deviceauth", true)]
    [InlineData("https://github.com:8443/login/device", false)]
    [InlineData("https://user:pass@github.com/login/device", false)]
    [InlineData("http://github.com/login/device", false)]
    [InlineData("https://evilgithub.com/login/device", false)]
    public void LoginWindow_IsTrustedLoginUrl_RejectsCustomPortAndUserInfo(string url, bool expected)
    {
        Assert.Equal(expected, LoginWindow.IsTrustedLoginUrl(new Uri(url)));
    }

    [Fact]
    public void DeviceFlow_ParseDeviceCode_ClampsIntervalAndExpiresIn()
    {
        using var lowDoc = JsonDocument.Parse("""{"user_code":"ABCD","device_code":"dev","verification_uri":"https://github.com/login/device","interval":0,"expires_in":-10}""");
        var low = DeviceFlow.ParseDeviceCode(lowDoc.RootElement);
        Assert.Equal(1, low.IntervalSec);
        Assert.Equal(1, low.ExpiresInSec);

        using var highDoc = JsonDocument.Parse("""{"user_code":"ABCD","device_code":"dev","verification_uri":"https://github.com/login/device","interval":999,"expires_in":999999}""");
        var high = DeviceFlow.ParseDeviceCode(highDoc.RootElement);
        Assert.Equal(60, high.IntervalSec);
        Assert.Equal(3600, high.ExpiresInSec);
    }

    [Fact]
    public void VaultEntryDialog_ReadImportedKeyFile_ValidatesSizeAndContent()
    {
        var dir = MakeTempDir();
        try
        {
            var good = Path.Combine(dir, "id_test");
            File.WriteAllBytes(good, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("test-key-body")).ToArray());
            Assert.Equal("test-key-body", VaultEntryDialog.ReadImportedKeyFile(good));

            var big = Path.Combine(dir, "id_big");
            File.WriteAllBytes(big, new byte[VaultEntryDialog.MaxImportedKeyBytes + 1]);
            var bigEx = Assert.Throws<InvalidDataException>(() => VaultEntryDialog.ReadImportedKeyFile(big));
            Assert.Equal("too-large", bigEx.Message);

            var empty = Path.Combine(dir, "id_empty");
            File.WriteAllText(empty, "   \r\n  ", Encoding.UTF8);
            var emptyEx = Assert.Throws<InvalidDataException>(() => VaultEntryDialog.ReadImportedKeyFile(empty));
            Assert.Equal("empty", emptyEx.Message);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void BuildSshNetScript_HasUtf8BomAndValidatesTagAndSha()
    {
        var scriptPath = Path.Combine(FindRepoRoot(), "tools", "build-sshnet.ps1");
        var bytes = File.ReadAllBytes(scriptPath);
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "build-sshnet.ps1 must keep UTF-8 BOM");

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains(@"^[0-9A-Za-z][0-9A-Za-z._-]*$", text);
        Assert.Contains(@"^[0-9a-fA-F]{40}$", text);
        Assert.Contains("$ExpectedSha.ToLowerInvariant()", text);
    }

    [Fact]
    public void SafeFile_LoadMissing_ReparsePointBak_FailsClosedAndLocksUnread()
    {
        var root = MakeTempDir();
        var target = Path.Combine(root, "target");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        var pathInLink = Path.Combine(link, "hosts.json");
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);

            var bakInTarget = SafeFile.BackupPath(Path.Combine(target, "hosts.json"));
            File.WriteAllText(bakInTarget, "[\"from-bak\"]", Encoding.UTF8);

            SafeFile.ForgetLoadState(pathInLink);
            var loaded = SafeFile.LoadProtected(pathInLink, s => JsonSerializer.Deserialize<List<string>>(s), () => new List<string>(), out var failed);
            Assert.True(failed);
            Assert.Empty(loaded);
            Assert.True(SafeFile.IsLockedUnread(pathInLink));
            Assert.False(SafeFile.EnsureOriginalPreserved(pathInLink));
        }
        finally
        {
            SafeFile.ForgetLoadState(pathInLink);
            try { if (Directory.Exists(link)) Directory.Delete(link, false); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void KnownHostStore_TryLoad_DanglingJunction_SetsLoadFailed()
    {
        var prevDir = AppPaths.DataDir;
        var root = MakeTempDir();
        var target = Path.Combine(root, "missing-target");
        var link = Path.Combine(root, "dangling-link");
        Directory.CreateDirectory(target);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);

            // 타깃을 삭제해 dangling junction 을 만든다 (File.Exists 는 false, HasReparsePoint 는 true)
            Directory.Delete(target, true);

            AppPaths.UseDataDir(link);
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            _ = KnownHostStore.Load();
            Assert.True(KnownHostStore.LoadFailed);
        }
        finally
        {
            SafeFile.ForgetLoadState(AppPaths.KnownHostsFile);
            AppPaths.UseDataDir(prevDir);
            try { if (Directory.Exists(link)) Directory.Delete(link, false); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void HostEntry_RdpWithLeftoverKeyPath_StillUsesVaultResolutionAndThrowsWhenIncomplete()
    {
        var rdpVaultId = Guid.NewGuid();
        var profile = new CloudProfile { RdpVaultId = rdpVaultId };
        var prevGlobal = SettingsStore.Current.DefaultRdpVaultId;
        var prevFailed = VaultStore.LoadFailed;
        try
        {
            SettingsStore.Current.DefaultRdpVaultId = null;
            VaultStore.ResetForTests();
            VaultStore.Preload();
            VaultStore.LoadFailed = true;

            var rdp = new HostEntry { Protocol = Protocol.Rdp, KeyPath = @"C:\leftover\id_rsa" };
            Assert.Equal((null, null), rdp.ResolveVault(profile));
            Assert.Throws<VaultUnavailableException>(() => rdp.WithDefaults(profile));
            Assert.Null(rdp.CredentialSourceText(profile));
        }
        finally
        {
            VaultStore.LoadFailed = prevFailed;
            SettingsStore.Current.DefaultRdpVaultId = prevGlobal;
            VaultStore.ResetForTests();
        }
    }

    [Fact]
    public void DeviceFlow_ParseDeviceCode_RejectsNonNumberAndClampsInt64Overflow()
    {
        using var nullDoc = JsonDocument.Parse("""{"user_code":"ABCD","device_code":"dev","verification_uri":"https://github.com/login/device","interval":null,"expires_in":null}""");
        var nullCode = DeviceFlow.ParseDeviceCode(nullDoc.RootElement);
        Assert.Equal(5, nullCode.IntervalSec);
        Assert.Equal(900, nullCode.ExpiresInSec);

        using var strDoc = JsonDocument.Parse("""{"user_code":"ABCD","device_code":"dev","verification_uri":"https://github.com/login/device","interval":"5","expires_in":"120"}""");
        var strCode = DeviceFlow.ParseDeviceCode(strDoc.RootElement);
        Assert.Equal(5, strCode.IntervalSec);
        Assert.Equal(900, strCode.ExpiresInSec);

        using var hugeDoc = JsonDocument.Parse("""{"user_code":"ABCD","device_code":"dev","verification_uri":"https://github.com/login/device","interval":99999999999,"expires_in":99999999999}""");
        var hugeCode = DeviceFlow.ParseDeviceCode(hugeDoc.RootElement);
        Assert.Equal(60, hugeCode.IntervalSec);
        Assert.Equal(3600, hugeCode.ExpiresInSec);

        using var negHugeDoc = JsonDocument.Parse("""{"user_code":"ABCD","device_code":"dev","verification_uri":"https://github.com/login/device","interval":-99999999999,"expires_in":-99999999999}""");
        var negHugeCode = DeviceFlow.ParseDeviceCode(negHugeDoc.RootElement);
        Assert.Equal(1, negHugeCode.IntervalSec);
        Assert.Equal(1, negHugeCode.ExpiresInSec);
    }

    [Fact]
    public void VaultEntryDialog_SourceContract_ClearsOrphanedPassphraseWhenKeyless()
    {
        var path = Path.Combine(FindRepoRoot(), "RemoteClient", "Vault", "VaultEntryDialog.xaml.cs");
        var text = File.ReadAllText(path, Encoding.UTF8);
        Assert.Contains("else if (willHaveKey && newPass.Length > 0) _entry.Passphrase = dropPass ? \"\" : newPass;", text);
        Assert.Contains("if (!willHaveKey) { _entry.ProtectedKey = null; _entry.ProtectedPassphrase = null; publicKey = null; }", text);
    }
}
