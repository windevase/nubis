using System;
using System.IO;
using System.Linq;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>RDP 전수 검수 8차 수정: 포커스 · NLA 저장 · .rdp 가져오기 확인 · Default.rdp 캐시 · 게이트웨이 실패</summary>
[Collection("RdpDefaultsCache")]
public class Audit8RdpTests
{
    [Theory]
    [InlineData(true, true, false, true)]    // 이미 이 탭에 포커스
    [InlineData(true, false, true, true)]    // 포커스 소유자 없음
    [InlineData(true, false, false, false)]  // 다른 곳(Claude 패널 등)에서 입력 중
    [InlineData(false, true, true, false)]   // 숨은 탭
    public void FocusOnConnected_DoesNotStealFocus(bool visible, bool own, bool none, bool expected) =>
        Assert.Equal(expected, RdpSessionView.ShouldFocusOnConnected(visible, own, none));

    [Fact]
    public void SaveOnLogin_SkippedWhenNlaOff()
    {
        Assert.True(RdpSessionView.ShouldSaveOnLogin(false));
        Assert.False(RdpSessionView.ShouldSaveOnLogin(true));
    }

    [Fact]
    public void GatewayFailure_FatalWhenGatewayInUse()
    {
        var none = new RdpDefaults();
        Assert.False(RdpSessionView.GatewayFailureIsFatal(none, null));
        Assert.True(RdpSessionView.GatewayFailureIsFatal(none, "gw.example.com"));
        var withDefault = RdpDefaults.Parse("gatewayhostname:s:gw.example.com\ngatewayusagemethod:i:1");
        Assert.True(RdpSessionView.GatewayFailureIsFatal(withDefault, null));
        var unused = RdpDefaults.Parse("gatewayhostname:s:gw.example.com\ngatewayusagemethod:i:0");
        Assert.False(RdpSessionView.GatewayFailureIsFatal(unused, null));
    }

    [Fact]
    public void RdpRiskLines_ListsGatewayAndNlaOffOnly()
    {
        ImportRow Row(string name, string? gw, bool noNla, ImportStatus st = ImportStatus.New, Protocol p = Protocol.Rdp)
        {
            var src = new ImportedHost { Name = name, Address = "10.0.0.1", Protocol = p };
            var host = new HostEntry { Label = name, Address = "10.0.0.1", Protocol = p, RdpGateway = gw, RdpDisableNla = noNla };
            return new ImportRow(src, st, host, null, "");
        }
        var rows = new[] { Row("plain", null, false), Row("gw", "evil.example.com", false), Row("nonla", null, true), Row("dup", "x.example.com", false, ImportStatus.Existing) };
        var lines = ImportHostsDialog.RdpRiskLines(rows);
        Assert.Equal(2, lines.Count);
        Assert.Contains("evil.example.com", lines[0]);
        Assert.StartsWith("nonla", lines[1]);
    }

    [Fact]
    public void Load_CachesAndReloadsOnChange_ConservativeOnReadFailure()
    {
        var old = RdpDefaults.RecheckInterval;
        RdpDefaults.RecheckInterval = TimeSpan.Zero;
        var dir = Path.Combine(Path.GetTempPath(), "nubis-audit8-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Default.rdp");
        try
        {
            RdpDefaults.ResetCache();
            Assert.True(RdpDefaults.Load(path).RedirectClipboard);   // 없으면 mstsc 기본값

            File.WriteAllText(path, "redirectclipboard:i:0\n", new UTF8Encoding(false));
            var a = RdpDefaults.Load(path);
            Assert.False(a.RedirectClipboard);
            Assert.Same(a, RdpDefaults.Load(path));                  // 같은 파일 → 같은 객체 (다시 읽지 않음)

            File.WriteAllText(path, "redirectclipboard:i:1\nredirectprinters:i:0\n", new UTF8Encoding(false));
            Assert.True(RdpDefaults.Load(path).RedirectClipboard);   // 바뀌면 다시 읽음

            RdpDefaults.ResetCache();
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var c = RdpDefaults.Load(path);                       // 읽기 실패 → 리디렉션 전부 끔
                Assert.False(c.RedirectClipboard);
                Assert.False(c.RedirectPrinters);
                Assert.False(c.RedirectSmartCards);
                Assert.False(c.RedirectDrives);
            }
            // 잠금이 풀리면 다음 호출에서 다시 읽는다 (실패 결과를 캐시하지 않음)
            Assert.True(RdpDefaults.Load(path).RedirectClipboard);
        }
        finally
        {
            RdpDefaults.RecheckInterval = old;
            RdpDefaults.ResetCache();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
