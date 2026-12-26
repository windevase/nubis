using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit15ImportTests
{
    [Fact]
    public void SshConfig_PercentHAmplification_IsCapped()
    {
        var alias = new string('a', 50_000);
        var hostName = string.Concat(Enumerable.Repeat("%h", 25_000));
        var config = $"Host {alias}\n  HostName {hostName}\n";

        var sw = Stopwatch.StartNew();
        var result = SshConfigImport.Parse(config);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        var host = Assert.Single(result.Hosts);
        Assert.Equal(1024, host.Address.Length);
    }

    [Fact]
    public void SshConfig_IdentityFileFlood_DedupedCappedAndBudgeted()
    {
        var sb = new StringBuilder();
        sb.Append("Host *");
        sb.AppendLine();
        for (int i = 0; i < 10_000; i++)
            sb.Append("  IdentityFile /tmp/key").Append(i).AppendLine();
        for (int i = 0; i < 10_000; i++)
            sb.Append("Host h").Append(i).AppendLine();

        var sw = Stopwatch.StartNew();
        var result = SshConfigImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 30000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.NotEmpty(result.Warnings);
        Assert.NotEmpty(result.Hosts);
        var note = result.Hosts[0].Note;
        Assert.NotNull(note);
        Assert.Contains("... (+9984)", note);
        Assert.Equal(16, note!.Split("IdentityFile: ").Length - 1);
    }

    [Fact]
    public void SshConfig_WildcardBacktracking_HaltsWithinBudget()
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 5_000)) + "b";
        var text = new string('a', 20_000);

        long budget = 1_000;
        var sw = Stopwatch.StartNew();
        var matched = SshConfigImport.WildcardMatch(pattern.AsSpan(), text.AsSpan(), ref budget);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.False(matched);
        Assert.True(budget < 0);

        var config = $"Host {text}\nHost {pattern}\n  User bob\n";
        sw.Restart();
        var result = SshConfigImport.Parse(config);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Single(result.Hosts);
    }

    [Fact]
    public void Ansible_ZeroPaddingBomb_DoesNotOom()
    {
        var pattern = "h[" + new string('0', 100_000) + "1:5000]";

        var sw = Stopwatch.StartNew();
        var (names, port, truncated) = AnsibleInventoryImport.ExpandHostPattern(pattern, AnsibleInventoryImport.MaxHosts);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.True(truncated);
        Assert.Null(port);
        Assert.Single(names);
        Assert.True(names[0].Length <= 1024);
    }

    [Fact]
    public void Ansible_PrefixBomb_DoesNotReplicateMultiMbPrefix()
    {
        var pattern = new string('a', 100_000) + "[1:5000]";

        var sw = Stopwatch.StartNew();
        var (names, _, truncated) = AnsibleInventoryImport.ExpandHostPattern(pattern, AnsibleInventoryImport.MaxHosts);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.True(truncated);
        Assert.Single(names);
        Assert.Equal(1024, names[0].Length);
    }

    [Fact]
    public void Ansible_ParseFile_OversizedFileReturnsWarningWithoutReading()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"nubis-ansible-big-{Guid.NewGuid():N}.ini");
        try
        {
            using (var fs = File.Create(tmp))
                fs.SetLength(YamlGuard.MaxChars + 1L);

            var sw = Stopwatch.StartNew();
            var result = AnsibleInventoryImport.ParseFile(tmp);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
            Assert.Empty(result.Hosts);
            Assert.NotEmpty(result.Warnings);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void TableImport_ManyMatchingColumnsShortRows_BreaksEarlyWithoutHang()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 100_000; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("ip");
        }
        sb.AppendLine();
        for (int r = 0; r < 50_000; r++)
            sb.AppendLine("10.0.0.1");

        var sw = Stopwatch.StartNew();
        var result = TableImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(TableImport.MaxHosts, result.Hosts.Count);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void TableImport_MoreThanMaxHosts_CappedWithWarning()
    {
        var sb = new StringBuilder();
        sb.AppendLine("host");
        for (int i = 0; i < TableImport.MaxHosts + 50; i++)
            sb.Append("10.0.").Append((i >> 8) & 255).Append('.').Append(i & 255).AppendLine();

        var result = TableImport.Parse(sb.ToString());

        Assert.Equal(TableImport.MaxHosts, result.Hosts.Count);
        Assert.Contains(result.Warnings, w => w.Contains(TableImport.MaxHosts.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void MRemoteNg_MoreThanMaxHosts_CappedWithWarning()
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<Connections>");
        for (int i = 0; i < MRemoteNgImport.MaxHosts + 50; i++)
            sb.Append("<Node Name=\"h").Append(i).Append("\" Type=\"Connection\" Protocol=\"SSH2\" Hostname=\"10.0.0.1\" Port=\"22\" />").AppendLine();
        sb.AppendLine("</Connections>");

        var sw = Stopwatch.StartNew();
        var result = MRemoteNgImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(MRemoteNgImport.MaxHosts, result.Hosts.Count);
        Assert.Contains(result.Warnings, w => w.Contains(MRemoteNgImport.MaxHosts.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void ImportMerge_SharedLargeMetadataWithZeroWidthSpace_CappedFast()
    {
        var bigMeta = new string('x', 200_000) + "\u200B" + "tail";
        var hosts = new List<ImportedHost>(5_000);
        for (int i = 0; i < 5_000; i++)
        {
            hosts.Add(new ImportedHost
            {
                Name = $"h{i}",
                Address = $"10.0.{(i >> 8) & 255}.{i & 255}",
                Port = 22,
                Protocol = Protocol.Ssh,
                Group = bigMeta,
                Username = bigMeta,
                Note = bigMeta,
            });
        }

        var sw = Stopwatch.StartNew();
        var plan = ImportMerge.Plan(hosts, Array.Empty<HostEntry>(), new ImportDefaults());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5_000, plan.Rows.Count);
        var first = plan.Rows[0];
        Assert.NotNull(first.Host);
        Assert.True(first.Host!.Username.Length <= ImportMerge.MaxMetadataLength);
        Assert.True(first.Host.Group.Length <= ImportMerge.MaxMetadataLength);
        Assert.True(first.DetailText.Length <= ImportMerge.MaxMetadataLength + 64);
    }

    [Fact]
    public void SshConfig_SharedLongIdentityProxyJumpAndInvalidPort_BoundedFast()
    {
        var longId = "/tmp/" + new string('k', 5_000);
        var longHop = new string('j', 5_000) + "," + new string('m', 5_000);
        var longPort = new string('9', 5_000);
        var sb = new StringBuilder();
        sb.AppendLine("Host *");
        sb.Append("  IdentityFile ").AppendLine(longId);
        sb.Append("  ProxyJump ").AppendLine(longHop);
        sb.Append("  Port ").AppendLine(longPort);
        for (int i = 0; i < 5_000; i++)
            sb.Append("Host h").Append(i).AppendLine();

        var sw = Stopwatch.StartNew();
        var result = SshConfigImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5_000, result.Hosts.Count);
        var first = result.Hosts[0];
        Assert.NotNull(first.Note);
        Assert.True(first.Note!.Length <= ImportMerge.MaxMetadataLength);
        Assert.NotNull(first.JumpHost);
        Assert.True(first.JumpHost!.Length <= 1024);
        Assert.NotEmpty(result.Warnings);
        Assert.All(result.Warnings, w => Assert.True(w.Length <= 512));
    }

    [Fact]
    public void Ansible_OversizedStringAndSharedLongArgsAndPort_BoundedFast()
    {
        var bigText = new string('a', YamlGuard.MaxChars + 1);
        var sw = Stopwatch.StartNew();
        var rejected = AnsibleInventoryImport.Parse(bigText);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Empty(rejected.Hosts);
        Assert.NotEmpty(rejected.Warnings);

        var longArgs = "-J " + new string('j', 5_000) + ",bastion2";
        var longPort = new string('x', 5_000);
        var sb = new StringBuilder();
        sb.AppendLine("[all:vars]");
        sb.Append("ansible_ssh_common_args = \"").Append(longArgs).AppendLine("\"");
        sb.Append("ansible_port = ").AppendLine(longPort);
        sb.AppendLine("[web]");
        sb.AppendLine("h[0001:5000]");

        sw.Restart();
        var result = AnsibleInventoryImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5_000, result.Hosts.Count);
        Assert.NotNull(result.Hosts[0].JumpHost);
        Assert.True(result.Hosts[0].JumpHost!.Length <= ImportMerge.MaxMetadataLength);
        Assert.NotEmpty(result.Warnings);
        Assert.All(result.Warnings, w => Assert.True(w.Length <= 512));
    }

    [Fact]
    public void MRemoteNg_SharedLongContainerDomainAndUser_BoundedFast()
    {
        var longVal = new string('d', 5_000);
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<Connections>");
        sb.Append("<Node Name=\"").Append(longVal).Append("\" Type=\"Container\" Domain=\"").Append(longVal).Append("\" Username=\"").Append(longVal).AppendLine("\">");
        for (int i = 0; i < 5_000; i++)
            sb.Append("<Node Name=\"h").Append(i).Append("\" Type=\"Connection\" Protocol=\"RDP\" Hostname=\"10.0.0.1\" Port=\"3389\" InheritDomain=\"true\" InheritUsername=\"true\" />").AppendLine();
        sb.AppendLine("</Node>");
        sb.AppendLine("</Connections>");

        var sw = Stopwatch.StartNew();
        var result = MRemoteNgImport.Parse(sb.ToString());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5_000, result.Hosts.Count);
        var first = result.Hosts[0];
        Assert.NotNull(first.Group);
        Assert.True(first.Group!.Length <= ImportMerge.MaxMetadataLength);
        Assert.NotNull(first.Username);
        Assert.True(first.Username!.Length <= ImportMerge.MaxMetadataLength);
    }

    [Fact]
    public void ImportMerge_SharedLongJumpNameAddressOs_BoundedFast()
    {
        var longVal = new string('z', 5_000);
        var hosts = new List<ImportedHost>(5_000);
        for (int i = 0; i < 5_000; i++)
        {
            hosts.Add(new ImportedHost
            {
                Name = longVal + i,
                Address = (i & 1) == 0 ? longVal : $"10.0.{(i >> 8) & 255}.{i & 255}",
                Port = 22,
                Protocol = null,
                Os = longVal,
                JumpHost = longVal,
                Group = longVal,
            });
        }

        var sw = Stopwatch.StartNew();
        var plan = ImportMerge.Plan(hosts, Array.Empty<HostEntry>(), new ImportDefaults());
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 10000, $"Elapsed: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5_000, plan.Rows.Count);
        Assert.Equal(ImportStatus.Invalid, plan.Rows[0].Status);
        Assert.Equal(ImportStatus.New, plan.Rows[1].Status);
        Assert.True(plan.Rows[0].Message.Length <= 512);
        Assert.True(plan.Rows[1].Message.Length <= 512);
        Assert.True(plan.Rows[0].NameText.Length <= ImportMerge.MaxMetadataLength);
        Assert.True(plan.Rows[1].GroupText.Length <= ImportMerge.MaxMetadataLength);
    }
}
