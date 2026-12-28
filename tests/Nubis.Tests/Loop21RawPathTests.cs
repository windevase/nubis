using System;
using System.IO;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프21 path21: 디스크를 보지 않는 경로 정리 (RawPath.Full · Long) · 볼륨 이름과 심볼릭 링크의 판정</summary>
[Collection("settings")]
public sealed class Loop21RawPathTests : IDisposable
{
    private readonly Func<string, bool> _symlink = NetworkLinkGuard.IsSymlink;
    private readonly Func<string, string?> _volume = NetworkLinkGuard.VolumeRoot;

    public void Dispose() => (NetworkLinkGuard.IsSymlink, NetworkLinkGuard.VolumeRoot) = (_symlink, _volume);

    [Theory]
    [InlineData(@"\\srv\s\a~b\..\ABCDEF~1\x", @"\\srv\s\ABCDEF~1\x")]
    [InlineData(@"//srv/s/a~b/./x", @"\\srv\s\a~b\x")]
    [InlineData(@"\\srv\s\..\..\a~b", @"\\srv\s\a~b")]
    [InlineData(@"C:/a~b/x. ", @"C:\a~b\x")]
    [InlineData(@"\\?\C:\a~b\..\x", @"\\?\C:\a~b\..\x")]   // 이름을 그대로 여는 경로는 .NET 도 정리하지 않는다
    [InlineData("C:\\\uE000~\\..\\\uE001~", "C:\\\uE001~")]
    public void Full_은_글자로만_정리한다(string path, string expected) => Assert.Equal(expected, RawPath.Full(path));

    [Theory]
    [InlineData(@"..\a~b", @"C:\d~1\e", @"C:\d~1\a~b")]
    [InlineData(@"\a~b", @"C:\d~1\e", @"C:\a~b")]
    [InlineData(@"\\srv\s\a~b", @"C:\d~1", @"\\srv\s\a~b")]
    [InlineData(@"..\..\..\a~b", @"\\srv\s\d~1", @"\\srv\s\a~b")]
    public void Full_은_기준_폴더에도_디스크를_보지_않는다(string path, string dir, string expected) => Assert.Equal(expected, RawPath.Full(path, dir));

    [Theory]
    [InlineData(@"C:\a\..\b.\c ")]
    [InlineData(@"C:\a\nul")]
    [InlineData(@"\\srv\s\a\..\b")]
    [InlineData(@"\\.\C:\a\..\b")]
    [InlineData(@"a\..\b")]
    [InlineData(@"C:/x//y/")]
    public void 물결표가_없으면_GetFullPath_와_같다(string path) => Assert.Equal(Path.GetFullPath(path), RawPath.Full(path));

    [Fact]
    public void 잘못된_경로는_GetFullPath_와_같은_예외()
    {
        Assert.Throws<ArgumentException>(() => RawPath.Full(""));
        Assert.Throws<ArgumentException>(() => RawPath.Full("C:\\a~\0"));
        Assert.Throws<ArgumentException>(() => RawPath.Full("x", "relative~"));
    }

    [Fact]
    public void 연결된_곳이_없는_볼륨의_안쪽은_열지_않고_맨_위로_가는_마운트_지점은_지나간다()
    {
        const string volume = @"\\?\Volume{0f}\";
        NetworkLinkGuard.VolumeRoot = _ => null;
        Assert.Equal(volume + @"x\f", NetworkLinkGuard.NetworkTarget(@"C:\a\p\f", p => p == @"C:\a\p" ? volume + "x" : null));
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\a\p\f", p => p == @"C:\a\p" ? volume : null));
        Assert.False(DataDirGuard.CanEnter(volume + "x"));
        Assert.True(DataDirGuard.OnNetwork(volume + "x"));

        // 드라이브 문자 없이 폴더에 연결된 볼륨: 그 폴더(마운트 지점)를 거친 경로로 본다
        NetworkLinkGuard.VolumeRoot = v => v == volume ? @"C:\mnt\" : null;
        Assert.Equal(@"\\srv\s\f", NetworkLinkGuard.NetworkTarget(@"C:\a\p\f", p => p switch { @"C:\a\p" => volume + "x", @"C:\mnt" => volume, @"C:\mnt\x" => @"\??\UNC\srv\s", _ => null }));
    }

    [Fact]
    public void 심볼릭_링크를_지나면_상대_링크의_기준은_가리키는_곳이다()
    {
        string? Links(string p) => p switch { @"C:\x\s" => @"\??\C:\deep\a\b", @"C:\deep\a\b\q" => @"..\evil", @"C:\deep\a\evil" => @"\??\UNC\srv\s", _ => null };
        NetworkLinkGuard.IsSymlink = p => p == @"C:\x\s";
        Assert.Equal(@"\\srv\s", NetworkLinkGuard.NetworkTarget(@"C:\x\s\q", Links));
        NetworkLinkGuard.IsSymlink = _ => false;
        Assert.Null(NetworkLinkGuard.NetworkTarget(@"C:\x\s\q", Links));   // 정션이면 C:\x\evil
    }

    [Fact]
    public void 볼륨의_맨_위로_가는_심볼릭_링크는_그_드라이브로_바꿔_본다()
    {
        NetworkLinkGuard.VolumeRoot = _ => @"D:\";
        NetworkLinkGuard.IsSymlink = p => p == @"C:\x\s";
        string? Links(string p) => p switch { @"C:\x\s" => @"\??\Volume{0f}\", @"D:\a\q" => @"..\..\evil", @"D:\evil" => @"\??\UNC\srv\s", _ => null };
        Assert.Equal(@"\\srv\s", NetworkLinkGuard.NetworkTarget(@"C:\x\s\a\q", Links));
    }
}
