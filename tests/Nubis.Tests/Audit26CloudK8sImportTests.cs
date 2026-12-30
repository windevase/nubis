using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public sealed class Audit26CloudK8sImportTests : IDisposable
{
    private readonly string _dir;

    public Audit26CloudK8sImportTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nubis-audit26-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ───────────────────────── ImportText.ReadCappedBytes ─────────────────────────

    [Fact]
    public void ReadCappedBytes_정확한_한도는_허용하고_1바이트_초과는_거부한다()
    {
        var exact = Path.Combine(_dir, "exact.bin");
        var over = Path.Combine(_dir, "over.bin");
        File.WriteAllBytes(exact, new byte[128]);
        File.WriteAllBytes(over, new byte[129]);

        var data = ImportText.ReadCappedBytes(exact, 128, blockUncTarget: true, out var finalPath);
        Assert.Equal(128, data.Length);
        Assert.False(string.IsNullOrEmpty(finalPath));

        Assert.Throws<InvalidDataException>(() => ImportText.ReadCappedBytes(over, 128, blockUncTarget: true, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\.\NUL")]
    [InlineData(@"\\.\pipe\nubis_nonexistent.rdp")]
    [InlineData(@"\??\C:\foo")]
    public void ReadCappedBytes_빈_경로와_장치_경로는_거부한다(string path)
    {
        Assert.Throws<IOException>(() => ImportText.ReadCappedBytes(path, 1024, blockUncTarget: true, out _));
    }

    [Fact]
    public void ReadCappedBytes_디렉터리_정션을_통해_로컬_파일을_읽고_최종_경로를_돌려준다()
    {
        var realDir = Path.Combine(_dir, "real");
        var linkDir = Path.Combine(_dir, "junction");
        Directory.CreateDirectory(realDir);
        var realFile = Path.Combine(realDir, "sample.txt");
        File.WriteAllText(realFile, "hello", new UTF8Encoding(false));

        if (!TryCreateJunction(linkDir, realDir))
            return; // 환경 제약으로 정션 생성 불가 시 건너뜀

        var data = ImportText.ReadCappedBytes(Path.Combine(linkDir, "sample.txt"), 64, blockUncTarget: true, out var finalPath);
        Assert.Equal("hello", Encoding.UTF8.GetString(data));
        Assert.NotNull(finalPath);
        Assert.Contains("real", finalPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadCappedBytes_UNC_대상_심볼릭_링크는_생성_가능할_때_차단한다()
    {
        var link = Path.Combine(_dir, "unc-link.txt");
        try
        {
            File.CreateSymbolicLink(link, @"\\nonexistent.invalid\share\file.txt");
        }
        catch (IOException)
        {
            return; // 비관리자/개발자 모드 꺼짐 환경의 E_ACCESSDENIED 허용
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        Assert.Throws<IOException>(() => ImportText.ReadCappedBytes(link, 1024, blockUncTarget: true, out _));
    }

    // ───────────────────────── RdpFileImport / SshConfigImport / AnsibleInventoryImport / MRemoteNgImport ─────────────────────────

    [Fact]
    public void RdpFileImport_ReadText_한도_경계와_장치_경로_차단()
    {
        var exact = Path.Combine(_dir, "exact.rdp");
        var over = Path.Combine(_dir, "over.rdp");
        File.WriteAllBytes(exact, Encoding.ASCII.GetBytes(new string('a', (int)RdpFileImport.MaxFileBytes)));
        File.WriteAllBytes(over, Encoding.ASCII.GetBytes(new string('a', (int)RdpFileImport.MaxFileBytes + 1)));

        Assert.Equal((int)RdpFileImport.MaxFileBytes, RdpFileImport.ReadText(exact).Length);
        Assert.Throws<InvalidDataException>(() => RdpFileImport.ReadText(over));

        Assert.Throws<IOException>(() => RdpFileImport.ReadText(@"\\.\NUL"));
        Assert.Throws<IOException>(() => RdpFileImport.ReadText(@"\\.\pipe\nubis_nonexistent.rdp"));
        Assert.Throws<IOException>(() => RdpFileImport.ReadText(@"\??\C:\foo"));
    }

    [Fact]
    public void SshConfigImport_ParseFile_및_Include_한도_경계와_장치_경로_차단()
    {
        // 정확히 MaxConfigFileBytes 는 허용
        var exact = Path.Combine(_dir, "exact_ssh");
        var prefix = "Host exact\n  HostName 10.0.0.1\n# ";
        var exactContent = prefix + new string('x', (int)SshConfigImport.MaxConfigFileBytes - prefix.Length);
        File.WriteAllBytes(exact, Encoding.ASCII.GetBytes(exactContent));
        var rExact = SshConfigImport.ParseFile(exact);
        Assert.Single(rExact.Hosts);
        Assert.Empty(rExact.Warnings);

        // MaxConfigFileBytes + 1 은 거부
        var over = Path.Combine(_dir, "over_ssh");
        File.WriteAllBytes(over, Encoding.ASCII.GetBytes(exactContent + "y"));
        var rOver = SshConfigImport.ParseFile(over);
        Assert.Empty(rOver.Hosts);
        Assert.NotEmpty(rOver.Warnings);

        // Include 파일 MaxConfigFileBytes 경계
        var incExact = Path.Combine(_dir, "inc_exact");
        var incOver = Path.Combine(_dir, "inc_over");
        var incPrefix = "Host inc-ok\n  HostName 10.0.0.2\n# ";
        var incContent = incPrefix + new string('z', (int)SshConfigImport.MaxConfigFileBytes - incPrefix.Length);
        File.WriteAllBytes(incExact, Encoding.ASCII.GetBytes(incContent));
        File.WriteAllBytes(incOver, Encoding.ASCII.GetBytes(incContent + "w"));
        var main = Path.Combine(_dir, "main_ssh");
        File.WriteAllText(main, $"Include \"{incExact}\"\nInclude \"{incOver}\"\n", new UTF8Encoding(false));
        var rInc = SshConfigImport.ParseFile(main);
        Assert.Single(rInc.Hosts);
        Assert.Equal("inc-ok", rInc.Hosts[0].Name);
        Assert.Single(rInc.Warnings);

        // 장치 경로 차단
        foreach (var dev in new[] { @"\\.\NUL", @"\\.\pipe\nubis_nonexistent.rdp", @"\??\C:\foo" })
        {
            var rDev = SshConfigImport.ParseFile(dev);
            Assert.Empty(rDev.Hosts);
            Assert.NotEmpty(rDev.Warnings);
        }
    }

    [Fact]
    public void SshConfigImport_Parse_MaxTotalChars_초과_거부()
    {
        var tooLong = new string('#', SshConfigImport.MaxTotalChars + 1);
        var r = SshConfigImport.Parse(tooLong);
        Assert.Empty(r.Hosts);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void AnsibleInventoryImport_ParseFile_및_group_vars_한도_경계와_장치_경로_차단()
    {
        // 인벤토리 파일 정확히 MaxChars 는 허용, +1 은 경고와 함께 빈 결과
        var invExact = Path.Combine(_dir, "inv_exact.ini");
        var invPrefix = "[web]\nweb1 ansible_host=10.0.0.10\n# ";
        var exactContent = invPrefix + new string('a', YamlGuard.MaxChars - invPrefix.Length);
        File.WriteAllBytes(invExact, Encoding.ASCII.GetBytes(exactContent));
        var rExact = AnsibleInventoryImport.ParseFile(invExact);
        Assert.Single(rExact.Hosts);

        var invOver = Path.Combine(_dir, "inv_over.ini");
        File.WriteAllBytes(invOver, Encoding.ASCII.GetBytes(exactContent + "b"));
        var rOver = AnsibleInventoryImport.ParseFile(invOver);
        Assert.Empty(rOver.Hosts);
        Assert.NotEmpty(rOver.Warnings);

        // group_vars/all.yml: 정확히 1MB 는 읽고, 1MB + 1 은 건너뜀
        var gvExactDir = Path.Combine(_dir, "gv_exact");
        var gvOverDir = Path.Combine(_dir, "gv_over");
        Directory.CreateDirectory(Path.Combine(gvExactDir, "group_vars"));
        Directory.CreateDirectory(Path.Combine(gvOverDir, "group_vars"));
        var gvInvExact = Path.Combine(gvExactDir, "hosts.ini");
        var gvInvOver = Path.Combine(gvOverDir, "hosts.ini");
        File.WriteAllText(gvInvExact, "[web]\nweb1\n", new UTF8Encoding(false));
        File.WriteAllText(gvInvOver, "[web]\nweb1\n", new UTF8Encoding(false));

        const int varsMax = 1024 * 1024;
        var gvPrefix = "ansible_user: ops\n# ";
        var gvContent = gvPrefix + new string('c', varsMax - gvPrefix.Length);
        File.WriteAllBytes(Path.Combine(gvExactDir, "group_vars", "all.yml"), Encoding.ASCII.GetBytes(gvContent));
        File.WriteAllBytes(Path.Combine(gvOverDir, "group_vars", "all.yml"), Encoding.ASCII.GetBytes(gvContent + "d"));

        var rGvExact = AnsibleInventoryImport.ParseFile(gvInvExact);
        Assert.Equal("ops", Assert.Single(rGvExact.Hosts).Username);

        var rGvOver = AnsibleInventoryImport.ParseFile(gvInvOver);
        Assert.Null(Assert.Single(rGvOver.Hosts).Username);
        Assert.NotEmpty(rGvOver.Warnings);

        // 장치 경로 차단
        foreach (var dev in new[] { @"\\.\NUL", @"\\.\pipe\nubis_nonexistent.rdp", @"\??\C:\foo" })
        {
            Assert.Throws<IOException>(() => AnsibleInventoryImport.ParseFile(dev));
        }
    }

    [Theory]
    [InlineData(@"\\.\NUL")]
    [InlineData(@"\\.\pipe\nubis_nonexistent.rdp")]
    [InlineData(@"\??\C:\foo")]
    public void MRemoteNgImport_ParseFile_장치_경로는_차단한다(string path)
    {
        var r = MRemoteNgImport.ParseFile(path);
        Assert.Empty(r.Hosts);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void MRemoteNgImport_ParseFile_크기_한도_초과는_거부한다()
    {
        var over = Path.Combine(_dir, "over.xml");
        try
        {
            using (var fs = new FileStream(over, FileMode.Create, FileAccess.Write, FileShare.None))
                fs.SetLength(MRemoteNgImport.MaxFileBytes + 1);

            var r = MRemoteNgImport.ParseFile(over);
            Assert.Empty(r.Hosts);
            Assert.NotEmpty(r.Warnings);
        }
        finally
        {
            try { File.Delete(over); } catch { }
        }
    }

    [Fact]
    public void MRemoteNgImport_ParseFile_UNC_대상_심볼릭_링크는_생성_가능할_때_차단한다()
    {
        var link = Path.Combine(_dir, "mremote-unc-link.xml");
        try
        {
            File.CreateSymbolicLink(link, @"\\nonexistent.invalid\share\confCons.xml");
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        var r = MRemoteNgImport.ParseFile(link);
        Assert.Empty(r.Hosts);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void MRemoteNgImport_ParseFile_디렉터리_정션을_통해_로컬_파일을_읽는다()
    {
        var realDir = Path.Combine(_dir, "mremote-real");
        var linkDir = Path.Combine(_dir, "mremote-junction");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(
            Path.Combine(realDir, "confCons.xml"),
            "<Connections><Node Name=\"web1\" Type=\"Connection\" Hostname=\"10.0.0.5\" Protocol=\"SSH2\" Port=\"22\"/></Connections>",
            new UTF8Encoding(false));

        if (!TryCreateJunction(linkDir, realDir))
            return;

        var r = MRemoteNgImport.ParseFile(Path.Combine(linkDir, "confCons.xml"));
        var h = Assert.Single(r.Hosts);
        Assert.Equal("10.0.0.5", h.Address);
    }

    [Fact]
    public void AnsibleInventoryImport_ParseFile_정션_경로의_실제_폴더_기준으로_group_vars를_읽는다()
    {
        var realDir = Path.Combine(_dir, "ansible-real");
        var linkDir = Path.Combine(_dir, "ansible-junction");
        Directory.CreateDirectory(Path.Combine(realDir, "group_vars"));
        File.WriteAllText(Path.Combine(realDir, "hosts.ini"), "[web]\nweb1\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(realDir, "group_vars", "all.yml"), "ansible_user: ops\n", new UTF8Encoding(false));

        if (!TryCreateJunction(linkDir, realDir))
            return;

        var r = AnsibleInventoryImport.ParseFile(Path.Combine(linkDir, "hosts.ini"));
        Assert.Equal("ops", Assert.Single(r.Hosts).Username);
    }

    [Fact]
    public void ReadCappedBytes_반환된_최종_경로는_비어있지_않은_전체_경로다()
    {
        var file = Path.Combine(_dir, "finalpath.txt");
        File.WriteAllText(file, "ok", new UTF8Encoding(false));
        ImportText.ReadCappedBytes(file, 16, blockUncTarget: true, out var finalPath);
        Assert.False(string.IsNullOrEmpty(finalPath));
        Assert.True(Path.IsPathFullyQualified(finalPath));
    }

    // ───────────────────────── OciProvider ─────────────────────────

    [Fact]
    public void OciProvider_끝_개행이_포함된_프로필과_리전을_거부한다()
    {
        Assert.Equal("DEFAULT", OciProvider.SafeProfileName("prod\n"));
        Assert.False(OciProvider.IsValidRegion("ap-seoul-1\n"));
        Assert.Equal("oci session authenticate --profile-name DEFAULT", OciProvider.BuildLoginCommand("prod\n", "ap-seoul-1\n"));
        Assert.Equal("oci session authenticate --profile-name prod --region ap-seoul-1", OciProvider.BuildLoginCommand("prod", "ap-seoul-1"));
    }

    // ───────────────────────── AzureProvider ─────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData(".contoso.com")]
    [InlineData("contoso.com.")]
    [InlineData("a..b")]
    [InlineData("a.-b.com")]
    [InlineData("{72f988bf-86f1-41af-91ab-2d7cd011db47}")]
    [InlineData("(72f988bf-86f1-41af-91ab-2d7cd011db47)")]
    [InlineData("{0x72f988bf,\n0x86f1,0x41af,{0x91,0xab,0x2d,0x7c,0xd0,0x11,0xdb,0x47}}")]
    [InlineData("72f988bf-86f1-41af-91ab-2d7cd011db47\n")]
    public void AzureProvider_IsTenantIdLike_잘못된_값은_거부한다(string? value)
    {
        Assert.False(AzureProvider.IsTenantIdLike(value));
    }

    [Theory]
    [InlineData("6dae42f8-4368-4678-94ff-3960e28e3630")]
    [InlineData("72f988bf-86f1-41af-91ab-2d7cd011db47")]
    [InlineData("contoso.onmicrosoft.com")]
    public void AzureProvider_IsTenantIdLike_유효한_값은_허용한다(string value)
    {
        Assert.True(AzureProvider.IsTenantIdLike(value));
    }

    [Theory]
    [InlineData("{72f988bf-86f1-41af-91ab-2d7cd011db47}")]
    [InlineData("(72f988bf-86f1-41af-91ab-2d7cd011db47)")]
    [InlineData("{0x72f988bf,\n0x86f1,0x41af,{0x91,0xab,0x2d,0x7c,0xd0,0x11,0xdb,0x47}}")]
    [InlineData("72f988bf-86f1-41af-91ab-\n2d7cd011db47")]
    public void AzureProvider_KubeloginArgs_비표준_GUID_형식은_거부한다(string value)
    {
        var args = AzureProvider.KubeloginArgs(value, value);
        Assert.Equal(new[] { "get-token", "--login", "azurecli", "--server-id", AzureProvider.AksAadServerId }, args);
    }

    [Fact]
    public void AzureProvider_KubeloginArgs_앞뒤_개행은_트림되어_안전한_D형식으로만_전달된다()
    {
        const string canonical = "72f988bf-86f1-41af-91ab-2d7cd011db47";
        Assert.False(AzureProvider.IsTenantIdLike(canonical + "\n"));
        var args = AzureProvider.KubeloginArgs(canonical + "\n", canonical + "\n");
        Assert.Equal(new[] { "get-token", "--login", "azurecli", "--server-id", canonical, "--tenant-id", canonical }, args);
    }

    [Fact]
    public void AzureProvider_KubeloginArgs_표준_D형식_GUID는_허용한다()
    {
        const string canonical = "72f988bf-86f1-41af-91ab-2d7cd011db47";
        var args = AzureProvider.KubeloginArgs(canonical, canonical);
        Assert.Equal(new[] { "get-token", "--login", "azurecli", "--server-id", canonical, "--tenant-id", canonical }, args);
    }

    [Fact]
    public void AzureProvider_LoginCommand_잘못된_테넌트는_예외를_던진다()
    {
        var provider = new AzureProvider();
        var profile = new CloudProfile { TenantId = ".." };
        Assert.Throws<InvalidOperationException>(() => provider.LoginCommand(profile));
    }

    // ───────────────────────── K8sPortForward ─────────────────────────

    [Fact]
    public void K8sPortForward_IsLocalPortFree_반복_호출에도_핸들을_누수하지_않는다()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        for (var i = 0; i < 200; i++)
            Assert.False(K8sPortForward.IsLocalPortFree(port));

        listener.Stop();
        Assert.True(K8sPortForward.IsLocalPortFree(port));
    }

    private static bool TryCreateJunction(string linkPath, string targetDir)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetDir);
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch
        {
            return false;
        }
    }
}
