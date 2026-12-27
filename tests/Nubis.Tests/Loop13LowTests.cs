using System;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프13 low13: 쓰다 멈춘 파일의 닫기를 기다리는 시간 (g-01) · git 꼬리가 붙는 PowerShell 프롬프트 (f-01) · '' 와 \u0027 로 적힌 토큰 주소 (c-03)</summary>
public class Loop13LowTests
{
    // ---------- g-01 ----------

    /// <summary>쓰기의 답을 기다린 시간에 닫기의 답을 기다린 시간이 더해지면, 그 사이 닫는 탭이 되돌리기 직전에 연결을 끊어 원본에 새 내용의 앞부분만 남는다</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // 되돌리지 않는 쓰기(새 파일)는 더 기다릴 까닭이 없다
    public async Task 되돌릴_쓰기의_닫기는_멈춘_시간을_처음부터_다시_잰다(bool restores)
    {
        long now = 0;
        // 앱의 2분 → 200ms. 쓰기 150 + 닫기 150 은 합치면 한도를 넘고 따로는 넘지 않는다 (시계는 테스트가 옮긴다)
        var guard = new ServerWriteGuard { StallLimit = TimeSpan.FromMilliseconds(200), Now = () => Volatile.Read(ref now) };
        using var client = new SftpClient("127.0.0.1", "u", "p");   // 연결하지 않는다
        var cut = false;
        Task<bool> closing;
        using (guard.Begin(client, "/d/a"))
        {
            closing = guard.FinishAsync(client);
            Volatile.Write(ref now, 150);
            await SftpRaw.CloseStoppedAsync(client, async () =>
            {
                Volatile.Write(ref now, 300);
                cut = await Task.WhenAny(closing, Task.Delay(restores ? 1500 : 30_000)) == closing;
            }, "/d/a", new SshOperationTimeoutException("write"), restores ? () => { } : null, guard);
        }
        Assert.Equal(!restores, cut);
        Assert.Equal(restores, await closing);
    }

    // ---------- f-01 ----------

    [Theory]
    [InlineData("PS C:\\r (main)> code a.cs\nPS C:\\r (main *)> dotnet test\nERROR x\nPS C:\\r (main *)> git restore .\nPS C:\\r (main)>")]
    [InlineData("PS C:\\r [main ≡]> code a.cs\nPS C:\\r [main ≡ +0 ~1 -0 !]> make\nERROR x\nPS C:\\r [main ≡ +0 ~1 -0 !]> git commit -am x\nPS C:\\r [main ↑1]> git push\nPS C:\\r [main ≡]>")]
    [InlineData("PS C:\\r (main)> code a.cs\nPS C:\\r (main) [+1]> make\nERROR x\nPS C:\\r (main) [+1]> git restore .\nPS C:\\r (main)>")]
    public void git_상태만_달라진_프롬프트는_같은_폴더로_본다(string screen) =>
        Assert.False(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    [Theory]
    [InlineData("PS C:\\r (main)> Get-Content README.md\nERROR x\nPS C:\\> npm install\nmore\nPS C:\\r (main)>")]
    [InlineData("PS C:\\r (main)> Get-Content README.md\nERROR x\nPS C:\\q (main)> npm install\nmore\nPS C:\\r (main)>")]
    public void git_꼬리가_있어도_다른_폴더의_예시_줄은_건너뛴다(string screen) =>
        Assert.True(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    // ---------- c-03 ----------

    private static KubeOutputMask Mask(string server) => KubeOutputMask.For(
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: \"" + server + "\"}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: {}\n");

    [Theory]
    [InlineData("https://tok3n'Val@h.example/", "'https://tok3n''Val@h.example:443/x'", "'https://***@h.example:443/x'")]
    [InlineData("https://tok3n'Val@h.example/", "\"https://tok3n\\u0027Val@h.example:443/x\"", "\"https://***@h.example:443/x\"")]
    public void 이스케이프된_작은따옴표가_든_계정도_가린다(string saved, string printed, string expected)
    {
        var mask = Mask(saved);
        Assert.Equal(expected, mask.Output(printed));
        Assert.Equal(expected, mask.Error(printed));
    }

    [Theory]
    [InlineData("'https://tok3n''Other@h.example/x'")]
    [InlineData("'https://tok3n''Val@h.example.org/x'")]
    [InlineData("'https://git@h.example','','x@h.example'")]
    public void 이스케이프된_작은따옴표를_풀어도_다른_주소는_그대로_둔다(string text) => Assert.Equal(text, Mask("https://tok3n'Val@h.example/").Output(text));
}
