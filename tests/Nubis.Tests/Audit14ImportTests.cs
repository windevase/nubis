using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit14ImportTests
{
    [Fact]
    public void AnsibleYaml_HostsAliasBomb_StopsWithinBudgetAndWarns()
    {
        var sb = new StringBuilder();
        sb.AppendLine("all:");
        sb.AppendLine("  children:");
        sb.AppendLine("    g0:");
        sb.AppendLine("      hosts: &h");
        for (int i = 0; i < 2000; i++)
            sb.Append("        host").Append(i).AppendLine(":");
        for (int g = 1; g < 1500; g++)
        {
            sb.Append("    g").Append(g).AppendLine(":");
            sb.AppendLine("      hosts: *h");
        }

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void AnsibleYaml_ChildrenAliasBomb_StopsWithinBudgetAndWarns()
    {
        var sb = new StringBuilder();
        sb.AppendLine("all:");
        sb.AppendLine("  children:");
        sb.AppendLine("    g0:");
        sb.AppendLine("      children: &c");
        for (int i = 0; i < 1500; i++)
            sb.Append("        c").Append(i).AppendLine(": {}");
        for (int g = 1; g < 2000; g++)
        {
            sb.Append("    g").Append(g).AppendLine(":");
            sb.AppendLine("      children: *c");
        }

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void AnsibleIni_LinearChain25000Groups_RangeHostsInLeaf_FastBoundedAndInherits()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[g0:vars]");
        sb.AppendLine("ansible_user=chainuser");
        for (int i = 0; i < 24999; i++)
        {
            sb.Append("[g").Append(i).AppendLine(":children]");
            sb.Append("g").Append(i + 1).AppendLine();
        }
        sb.AppendLine("[g24999]");
        sb.AppendLine("h[1:5000]");

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 15000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5000, result.Hosts.Count);
        Assert.All(result.Hosts, h =>
        {
            Assert.Equal("chainuser", h.Username);
            Assert.NotNull(h.Group);
            Assert.True(h.Group!.Split(" / ").Length <= 64, $"Group segments exceeded 64: {h.Group}");
        });
    }

    [Fact]
    public void AnsibleIni_LinearChain25000Groups_HostsSpreadAcrossGroups_FastBoundedAndInherits()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[g0:vars]");
        sb.AppendLine("ansible_user=spreaduser");
        for (int i = 0; i < 24999; i++)
        {
            sb.Append("[g").Append(i).AppendLine(":children]");
            sb.Append("g").Append(i + 1).AppendLine();
        }
        for (int i = 0; i < 5000; i++)
        {
            sb.Append("[g").Append(20000 + i).AppendLine("]");
            sb.Append("h").Append(i + 1).AppendLine();
        }

        var sw = Stopwatch.StartNew();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 15000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5000, result.Hosts.Count);
        Assert.All(result.Hosts, h =>
        {
            Assert.Equal("spreaduser", h.Username);
            Assert.NotNull(h.Group);
            Assert.True(h.Group!.Split(" / ").Length <= 64, $"Group segments exceeded 64: {h.Group}");
        });
    }

    [Fact]
    public void SshConfig_CumulativeIncludeSize_StopsAtMaxTotalCharsAndWarns()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nubis-audit14-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfg = new StringBuilder();
            for (int i = 0; i < 10; i++)
            {
                var filePath = Path.Combine(tempDir, $"inc{i}.conf");
                File.WriteAllText(filePath, "", new UTF8Encoding(false));
                cfg.Append("Include inc").Append(i).AppendLine(".conf");
            }

            var chunk = "#" + new string('a', 1_500_000) + "\nHost after\n  HostName example.com\n";
            var sw = Stopwatch.StartNew();
            var result = SshConfigImport.Parse(cfg.ToString(), tempDir, readFile: _ => chunk);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
            Assert.Contains(result.Warnings, w => w.Contains(SshConfigImport.MaxTotalChars.ToString()));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SshConfig_OversizedDirectContent_StopsImmediatelyAndWarns()
    {
        var huge = "#" + new string('x', SshConfigImport.MaxTotalChars + 10);

        var sw = Stopwatch.StartNew();
        var result = SshConfigImport.Parse(huge);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Empty(result.Hosts);
        Assert.Contains(result.Warnings, w => w.Contains(SshConfigImport.MaxTotalChars.ToString()));
    }

    [Fact]
    public void SshConfig_50kAliasesBy50kNegatedWildcards_CappedFastAndWarns()
    {
        var sb = new StringBuilder();
        sb.Append("Host");
        for (int i = 0; i < 50_000; i++)
            sb.Append(" h").Append(i);
        sb.AppendLine();
        sb.AppendLine("  User testuser");
        sb.Append("Host *");
        for (int i = 0; i < 50_000; i++)
            sb.Append(" !z").Append(i).Append('*');
        sb.AppendLine();
        sb.AppendLine("  Port 2222");

        var sw = Stopwatch.StartNew();
        var result = SshConfigImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.True(result.Hosts.Count <= SshConfigImport.MaxHosts, $"Hosts count: {result.Hosts.Count}");
        Assert.Contains(result.Warnings, w => w.Contains(SshConfigImport.MaxHosts.ToString()));
        Assert.Contains(result.Warnings, w => w.Contains(SshConfigImport.MaxPatternChecks.ToString()));
    }
}
