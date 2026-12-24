using System;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>Audit11 UI · Sessions 보안·안정성 수정 검증</summary>
public class Audit11UiSessionsTests
{
    [Fact]
    public void XtermView_PendingCut_StringBuilder_DoesNotSplitSurrogatePair()
    {
        // High surrogate at index 4, low surrogate at index 5 ("😀" = "\uD83D\uDE00")
        var sb = new StringBuilder("abcd\uD83D\uDE00efgh");
        // sb.Length == 10; keep == 5 => raw cut == 5 (points at low surrogate '\uDE00')
        var cut = XtermView.PendingCut(sb, 5);
        Assert.Equal(6, cut);
        Assert.False(char.IsLowSurrogate(sb[cut]));
    }

    [Fact]
    public void XtermView_ShouldConfirmLink_RequiresConfirmForSensitiveUrls()
    {
        Assert.False(XtermView.ShouldConfirmLink("https://example.com/path", requestedConfirm: false));
        Assert.True(XtermView.ShouldConfirmLink("https://example.com/path", requestedConfirm: true));
        Assert.True(XtermView.ShouldConfirmLink("https://user:pass@example.com/", requestedConfirm: false));
        Assert.True(XtermView.ShouldConfirmLink("http://127.0.0.1:8080/", requestedConfirm: false));
        Assert.True(XtermView.ShouldConfirmLink("http://localhost:3000/", requestedConfirm: false));
        Assert.True(XtermView.ShouldConfirmLink("https://bücher.example/", requestedConfirm: false));
        Assert.True(XtermView.ShouldConfirmLink("https://xn--bcher-kva.example/", requestedConfirm: false));
        Assert.True(XtermView.ShouldConfirmLink("https://sub.xn--bcher-kva.example/", requestedConfirm: false));
    }

    [Fact]
    public void RdpDefaults_SafeDefaultsDisableDeviceRedirection()
    {
        var d = new RdpDefaults();
        Assert.False(d.RedirectDrives);
        Assert.False(d.RedirectPrinters);
        Assert.False(d.RedirectSmartCards);
    }

    [Fact]
    public void RdpSessionView_NoNlaWithPassword_EnforcesAuthLevel2AndOmitsWhenZero()
    {
        Assert.Equal(2, RdpSessionView.EffectiveAuthLevel(certWarning: false, credSspOff: true, password: "secret"));
        Assert.Equal(0, RdpSessionView.EffectiveAuthLevel(certWarning: false, credSspOff: true, password: ""));
        Assert.Equal(0, RdpSessionView.EffectiveAuthLevel(certWarning: false, credSspOff: false, password: "secret"));

        Assert.False(RdpSessionView.ShouldSendClearTextPassword(credSspOff: true, authLevel: 0, password: "secret"));
        Assert.True(RdpSessionView.ShouldSendClearTextPassword(credSspOff: true, authLevel: 2, password: "secret"));
        Assert.True(RdpSessionView.ShouldSendClearTextPassword(credSspOff: false, authLevel: 0, password: "secret"));
        Assert.False(RdpSessionView.ShouldSendClearTextPassword(credSspOff: false, authLevel: 2, password: ""));
    }
}
