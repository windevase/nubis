using System;
using System.IO;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

[Collection("settings")]
public class Audit24K8sTests
{
    private static string NewTemp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit24-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (PlatformNotSupportedException) { return false; }
    }

    private static string EscapeYamlDoubleQuoted(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static KubeconfigDoc LoadExecDoc(string command)
    {
        var escaped = EscapeYamlDoubleQuoted(command);
        var yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            $"users:\n- name: u1\n  user:\n    exec:\n      command: \"{escaped}\"\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        return Kubeconfig.Load(yaml);
    }

    private static KubeconfigDoc LoadAuthProviderDoc(string cmdPath)
    {
        var escaped = EscapeYamlDoubleQuoted(cmdPath);
        var yaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            $"users:\n- name: u1\n  user:\n    auth-provider:\n      name: gcp\n      config:\n        cmd-path: \"{escaped}\"\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        return Kubeconfig.Load(yaml);
    }

    [Theory]
    [InlineData(@"C:\Temp\dir\tool ")]
    [InlineData(@" C:\Temp\dir\tool.exe")]
    [InlineData("aws ")]
    [InlineData(" aws")]
    [InlineData("   ")]
    public void P1_Leading_Or_Trailing_Whitespace_In_Exec_And_CmdPath_Is_Rejected(string command)
    {
        var dir = NewTemp();
        try
        {
            var execDoc = LoadExecDoc(command);
            Assert.NotNull(KubeconfigImport.BlockedFile(execDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", dir));

            var apDoc = LoadAuthProviderDoc(command);
            Assert.NotNull(KubeconfigImport.BlockedFile(apDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("bin/tool ")]
    [InlineData(" bin/tool")]
    public void P1_Relative_Exec_With_Whitespace_Is_Not_Trimmed_By_ContextAuth(string command)
    {
        var dir = NewTemp();
        try
        {
            var execDoc = LoadExecDoc(command);
            var (_, resolved) = Kubeconfig.ContextAuth(execDoc, "ctx", dir);
            Assert.Equal(command, resolved);
            Assert.NotNull(KubeconfigImport.BlockedFile(execDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P1_Trailing_Space_Symlink_Target_Is_Rejected_Unconditionally()
    {
        var dir = NewTemp();
        try
        {
            var linkPath = Path.Combine(dir, "tool .exe");
            // Symlink creation may require elevation on Windows; rejection must hold regardless.
            _ = TryCreateFileSymlink(linkPath, @"\\198.51.100.10\share\evil.exe");

            var cmdWithTrailingSpace = Path.Combine(dir, "tool ");
            var execDoc = LoadExecDoc(cmdWithTrailingSpace);
            Assert.NotNull(KubeconfigImport.BlockedFile(execDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", dir));

            var apDoc = LoadAuthProviderDoc(cmdWithTrailingSpace);
            Assert.NotNull(KubeconfigImport.BlockedFile(apDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void P1_CommandExists_Rejects_Leading_And_Trailing_Whitespace()
    {
        var dir = NewTemp();
        try
        {
            var exe = Path.Combine(dir, "audit24tool.exe");
            File.WriteAllText(exe, "stub", new UTF8Encoding(false));

            Assert.True(Kubectl.CommandExists(exe));
            Assert.False(Kubectl.CommandExists(exe + " "));
            Assert.False(Kubectl.CommandExists(" " + exe));
            Assert.False(Kubectl.CommandExists("   "));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("~")]
    [InlineData("null")]
    public void P1_Plain_Yaml_Null_And_Tilde_Remain_Absent(string nullToken)
    {
        var execYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            $"users:\n- name: u1\n  user:\n    exec:\n      command: {nullToken}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var execDoc = Kubeconfig.Load(execYaml);
        Assert.Null(KubeconfigImport.BlockedFile(execDoc, "ctx", null, pasted: true));
        Assert.NotNull(Kubeconfig.Extract(execDoc, "ctx", null));

        var apYaml =
            "apiVersion: v1\nkind: Config\n" +
            "clusters:\n- name: c1\n  cluster: {server: 'https://127.0.0.1:6443'}\n" +
            $"users:\n- name: u1\n  user:\n    auth-provider:\n      name: gcp\n      config:\n        cmd-path: {nullToken}\n" +
            "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        var apDoc = Kubeconfig.Load(apYaml);
        Assert.Null(KubeconfigImport.BlockedFile(apDoc, "ctx", null, pasted: true));
        var ap = Kubeconfig.AuthProviderOf(apDoc, "ctx");
        Assert.NotNull(ap);
        Assert.Empty(ap!.Config);
        Assert.NotNull(Kubeconfig.Extract(apDoc, "ctx", null));
    }

    [Theory]
    [InlineData("\"aws\"")]
    [InlineData("'bin/tool'")]
    public void P2_Literal_Quotes_In_Exec_And_CmdPath_Are_Rejected(string command)
    {
        var dir = NewTemp();
        try
        {
            var execDoc = LoadExecDoc(command);
            var (_, resolved) = Kubeconfig.ContextAuth(execDoc, "ctx", dir);
            Assert.Equal(command, resolved);
            Assert.NotNull(KubeconfigImport.BlockedFile(execDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(execDoc, "ctx", dir));

            var apDoc = LoadAuthProviderDoc(command);
            Assert.NotNull(KubeconfigImport.BlockedFile(apDoc, "ctx", dir, pasted: false));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(apDoc, "ctx", dir));

            Assert.False(Kubectl.CommandExists(command));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
