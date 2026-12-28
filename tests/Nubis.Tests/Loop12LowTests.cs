using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls.Primitives;
using Nubis;
using Renci.SshNet.Common;
using Xunit;
using Xunit.Sdk;

namespace Nubis.Tests;

/// <summary>루프12 low12: 되돌리기 직전의 멈춘 시간 (g-01) · ' 가 든 토큰 주소 (c-01) · 출력에 섞인 PowerShell 예시 줄 (f-01) · 소스 없이 도는 테스트 (i-01)</summary>
[Collection("ui-app")]
public class Loop12LowTests
{
    // ---------- g-01 ----------

    /// <summary>'잘라 열기'의 답이 60초를 넘어 실패하고 다시 여는 답도 늦은 경우 — 그 사이 닫는 탭이 두 시간을 더해 멈춘 쓰기로 보고 끊으면 원본이 0바이트로 남는다</summary>
    [Fact]
    public async Task 되돌리기를_시작하면_멈춘_시간을_처음부터_다시_잰다()
    {
        long now = 0;
        // 앱의 2분 → 200ms. 쓰기 150 + 되돌리기 150 은 합치면 한도를 넘고 따로는 넘지 않는다 (시계는 테스트가 옮긴다)
        var guard = new ServerWriteGuard { StallLimit = TimeSpan.FromMilliseconds(200), Now = () => Volatile.Read(ref now) };
        var connection = new object();
        Task<bool>? closing = null;
        var cut = false;
        await Assert.ThrowsAsync<SshOperationTimeoutException>(() => SftpPanel.OverwriteWithRestoreAsync(
            () => Task.FromResult<byte[]?>([1]),
            truncated =>
            {
                truncated();
                closing = guard.FinishAsync(connection);
                Volatile.Write(ref now, 150);
                throw new SshOperationTimeoutException("open");
            },
            async _ =>
            {
                Volatile.Write(ref now, 300);
                cut = await Task.WhenAny(closing!, Task.Delay(1500)) == closing;
            },
            "/d/a", null, default, null, connection, guard));
        Assert.False(cut);
        Assert.True(await closing!);
    }

    // ---------- c-01 ----------

    private static KubeOutputMask Mask(string server) => KubeOutputMask.For(
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: \"" + server + "\"}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: {}\n");

    [Theory]
    [InlineData("https://tok3n'Val@h.example", "https://***@h.example")]
    [InlineData("https://tok3n'Val@h.example:443/x", "https://***@h.example:443/x")]
    [InlineData("'https://tok3n'Val@h.example'", "'https://***@h.example'")]
    [InlineData("https://tok3n%27Val@h.example:443/x", "https://***@h.example:443/x")]
    [InlineData("'https://git@b.example','https://tok3n'Val@h.example'", "'https://git@b.example','https://***@h.example'")]
    [InlineData("https://tok3n'Val@h.example,'admin@corp.com'", "https://***@h.example,'admin@corp.com'")]
    public void 작은따옴표가_든_토큰_주소도_표기와_관계없이_가린다(string printed, string expected)
    {
        var mask = Mask("https://tok3n'Val@h.example/");
        Assert.Equal(expected, mask.Output(printed));
        Assert.DoesNotContain("tok3n", mask.Error(printed));
        Assert.DoesNotContain("Val@", mask.Error(printed));
    }

    [Theory]
    [InlineData("https://git@h.example/", "'https://git@h.example:6443','x@h.example'")]
    [InlineData("https://tok3n'Val@h.example/", "'https://git@h.example','x@h.example'")]
    [InlineData("https://tok3n'Val@h.example/", "https://tok3n'Val@h.example.org/x")]
    [InlineData("https://tok3n'Val@h.example/", "https://tok3n'Other@h.example/x")]
    public void 작은따옴표를_건너_읽어도_다른_주소는_그대로_둔다(string saved, string text) => Assert.Equal(text, Mask(saved).Output(text));

    // ---------- f-01 ----------

    [Theory]
    [InlineData("PS C:\\work> Get-Content README.md\nERROR x\nPS C:\\> npm install\nmore\nPS C:\\work>")]                    // 문서의 예시
    [InlineData("PS C:\\work> type rec.txt\nERROR x\nPS D:\\app> dir\nPS D:\\app> exit\nPS C:\\work>")]                      // 다른 PC 의 작업 기록
    [InlineData("PS C:\\work> ssh win\nPS C:\\Users\\me> .\\run.ps1\nERROR x\nPS C:\\Users\\me> exit\nPS C:\\work>")]
    [InlineData("(venv) PS C:\\work> kubectl logs p\nERROR x\nPS C:\\> npm install\n(venv) PS C:\\work>")]
    public void 출력에_섞인_PowerShell_예시_줄을_마지막_명령으로_보지_않는다(string screen) =>
        Assert.True(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    [Theory]
    [InlineData("PS C:\\w> make\nERROR x\nPS C:\\w> cd s\nPS C:\\w\\s> dir\nPS C:\\w\\s> cd..\nPS C:\\w>")]
    [InlineData("PS C:\\w> make\nERROR x\nPS C:\\w> D:\nPS D:\\> npm ci; Set-Location C:\\w\nok\nPS C:\\w>")]
    [InlineData("PS C:\\w> make\nERROR x\nPS C:\\w> pushd D:\\\nPS D:\\> popd\nPS C:\\w>")]
    [InlineData("PS C:\\a> make\nERROR x\nPS C:\\a> .\\go.ps1\nPS C:\\b>")]                                                  // 지금 폴더의 줄이 없으면 가장 가까운 줄
    public void 폴더를_옮긴_명령은_지금_폴더가_아니어도_마지막_명령이다(string screen) =>
        Assert.False(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    // ---------- i-01 ----------

    /// <summary>kubeconfig 를 읽는 동안에는 '가져오기'를 누를 수 없다 (창을 띄우지 않으므로 이 PC 의 kubeconfig 는 읽지 않는다)</summary>
    [Fact]
    public void kubeconfig_를_읽는_동안에는_가져오기_버튼이_꺼진다() => UiTestHost.Run(_ =>
    {
        var dialog = (KubeconfigImportDialog)Activator.CreateInstance(typeof(KubeconfigImportDialog), nonPublic: true)!;
        try
        {
            var ok = UiTestHost.Field<ButtonBase>(dialog, "OkButton");
            var set = typeof(KubeconfigImportDialog).GetMethod("SetLoading", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.True(ok.IsEnabled);
            set.Invoke(dialog, [true]);
            Assert.False(ok.IsEnabled);
            set.Invoke(dialog, [false]);
            Assert.True(ok.IsEnabled);
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void 소스가_없으면_건너뛰고_필수_환경이면_실패한다()
    {
        var outside = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Null(TestEnvironment.Source(outside, required: false, "Nubis.csproj"));
        Assert.Throws<XunitException>(() => TestEnvironment.Source(outside, required: true, "Nubis.csproj"));
    }
}
