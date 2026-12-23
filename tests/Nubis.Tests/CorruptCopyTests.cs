using System;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>읽지 못하는 파일의 .corrupt 사본: 같은 내용이면 새로 만들지 않고, 기존 사본은 지우지 않는다</summary>
public class CorruptCopyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nubis-corrupt-" + Guid.NewGuid().ToString("N"));

    public CorruptCopyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string[] Copies(string path) =>
        Directory.GetFiles(_dir, Path.GetFileName(path) + ".corrupt-*");

    [Fact]
    public void 같은_내용이면_사본을_다시_만들지_않는다()
    {
        var path = Path.Combine(_dir, "hosts.json");
        File.WriteAllText(path, "깨진 내용");
        var first = SafeFile.KeepCorruptCopy(path);
        var second = SafeFile.KeepCorruptCopy(path);
        Assert.Equal(first, second);
        Assert.Single(Copies(path));
        Assert.Equal("깨진 내용", File.ReadAllText(path));   // 원본은 그대로
    }

    [Fact]
    public void 내용이_다르면_바뀐_내용의_사본을_보관한다()
    {
        var path = Path.Combine(_dir, "vault.json");
        File.WriteAllText(path, "aaa");
        File.WriteAllText($"{path}.corrupt-20200101-000000", "aaa");
        File.WriteAllText(path, "bbb");
        var b = SafeFile.KeepCorruptCopy(path);
        Assert.NotEqual($"{path}.corrupt-20200101-000000", b);
        Assert.Equal("bbb", File.ReadAllText(b));
        Assert.Equal(2, Copies(path).Length);
    }

    [Fact]
    public void 기존_사본은_지우지_않는다()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "원본");
        // 서로 다른 내용의 옛 사본 5개 — 어느 것이 유일한 백업일지 모르므로 하나도 지우지 않는다
        for (var i = 1; i <= 5; i++)
            File.WriteAllText($"{path}.corrupt-2020010{i}-000000", "옛 사본 " + i);
        SafeFile.KeepCorruptCopy(path);
        Assert.Equal(6, Copies(path).Length);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void 같은_내용_사본이_오래된_것이어도_그것을_지우지_않는다()
    {
        var path = Path.Combine(_dir, "known_hosts.json");
        File.WriteAllText(path, "같은 내용");
        File.WriteAllText($"{path}.corrupt-20200101-000000", "같은 내용");
        for (var i = 2; i <= 6; i++)
            File.WriteAllText($"{path}.corrupt-2020010{i}-000000", "다른 " + i);
        var kept = SafeFile.KeepCorruptCopy(path);
        Assert.EndsWith("20200101-000000", kept);
        Assert.Equal(6, Copies(path).Length);   // 새로 만들지도, 지우지도 않음
        Assert.True(File.Exists(kept));
    }
}
