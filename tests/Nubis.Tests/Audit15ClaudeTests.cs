using System;
using System.IO;
using System.Text.RegularExpressions;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class Audit15ClaudeTests
{
    [Theory]
    [InlineData(".")]
    [InlineData("uploads")]
    [InlineData("relative/path")]
    public void ValidateRemotePath_상대경로_거부(string path)
    {
        var err = McpSftpRules.ValidateRemotePath(path, out var normalized);
        Assert.NotNull(err);
        Assert.Equal("", normalized);
    }

    [Theory]
    [InlineData("/var/www/uploads/../../../root/.ssh")]
    [InlineData("/var/www/../etc")]
    [InlineData("/var/www/./uploads")]
    public void ValidateRemotePath_경로탐색_점조각_거부(string path)
    {
        var err = McpSftpRules.ValidateRemotePath(path, out var normalized);
        Assert.NotNull(err);
        Assert.Equal("", normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/var/www/\nuploads")]
    [InlineData("/var/www/\ruploads")]
    [InlineData("/var/www/\0uploads")]
    [InlineData("/var/www/\u202euploads")]
    public void ValidateRemotePath_빈값_및_제어문자_거부(string? path)
    {
        var err = McpSftpRules.ValidateRemotePath(path, out var normalized);
        Assert.NotNull(err);
        Assert.Equal("", normalized);
    }

    [Theory]
    [InlineData("/var/www/uploads/", "/var/www/uploads")]
    [InlineData("/var/www//uploads///", "/var/www/uploads")]
    [InlineData("/", "/")]
    [InlineData("  /tmp/test/  ", "/tmp/test")]
    public void ValidateRemotePath_유효한_절대경로_정규화(string path, string expected)
    {
        var err = McpSftpRules.ValidateRemotePath(path, out var normalized);
        Assert.Null(err);
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void SftpUpload_스키마_remote_dir_설명_절대경로_포함()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? sourcePath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "RemoteClient", "Claude", "MainWindow.McpSftp.cs");
            if (File.Exists(candidate))
            {
                sourcePath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(sourcePath);

        var source = File.ReadAllText(sourcePath!);
        var match = Regex.Match(
            source,
            @"new McpTool\(""sftp_upload""[\s\S]*?remote_dir\s*=\s*new\s*\{\s*type\s*=\s*""string"",\s*description\s*=\s*""([^""]*)""",
            RegexOptions.CultureInvariant);

        Assert.True(match.Success, "sftp_upload 의 remote_dir 스키마 정의를 찾을 수 없습니다.");
        Assert.Contains("절대 경로", match.Groups[1].Value);
    }
}
