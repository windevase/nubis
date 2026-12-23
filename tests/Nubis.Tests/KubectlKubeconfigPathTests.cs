using System;
using System.IO;
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class KubectlKubeconfigPathTests
{
    [Fact]
    public void UsableKubeconfig_널_빈값은_쓰지_않는다()
    {
        Assert.False(Kubectl.UsableKubeconfig(null));
        Assert.False(Kubectl.UsableKubeconfig(""));
        Assert.False(Kubectl.UsableKubeconfig("   "));
    }

    [Fact]
    public void UsableKubeconfig_파일이_있을_때만_쓴다()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".yaml");
        Assert.False(Kubectl.UsableKubeconfig(path));
        File.WriteAllText(path, "x");
        try { Assert.True(Kubectl.UsableKubeconfig(path)); }
        finally { File.Delete(path); }
        Assert.False(Kubectl.UsableKubeconfig(path));
    }
}
