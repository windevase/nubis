using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>10라운드 j: 호스트키 확인 창이 그려진 직후의 마우스 클릭이 버튼을 누르지 않는다</summary>
[Collection("ui-app")]
public class Loop6DialogsTests
{
    /// <summary>
    /// 지금(시계 기준) 버튼을 마우스로 누른다 — 창이 버리지 않았으면 클릭까지. WPF 는 PreviewMouseDown 이 처리됨이면 MouseDown 을 만들지 않아 클릭이 되지 않는다.
    /// (따로 만든 데스크톱에는 커서가 없어 실제 마우스 메시지로는 클릭이 되지 않는다)
    /// </summary>
    private static bool MouseClick(Button b)
    {
        var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, unchecked((int)TypingActivity.Now()), MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        b.RaiseEvent(e);
        if (!e.Handled) Click(b);
        return !e.Handled;
    }

    [Theory]
    [InlineData("PrimaryButton", MessageBoxResult.Yes)]
    [InlineData("SecondaryButton", MessageBoxResult.No)]
    public void 호스트키_확인은_그려진_직후의_클릭으로_답해지지_않는다(string button, MessageBoxResult expected) => Run(clock =>
    {
        var r = WithDialog<MessageDialog, MessageBoxResult>(() => Dialog.AskUnprompted(null, "처음 보는 서버", "호스트키", MessageBoxImage.Warning), w =>
        {
            var b = Field<Button>(w, button);
            Assert.False(MouseClick(b));
            clock.Now += TypingGuard.SubmitGuardMs - 1;
            Assert.False(MouseClick(b));
            Assert.True(w.IsVisible);
            clock.Now += 1;
            Assert.True(MouseClick(b));
        });
        Assert.Equal(expected, r);
    });
}
