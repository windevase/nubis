using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>12라운드 a-01: 터치 · 펜의 탭은 뗄 때 마우스 누름이 된다 — 창이 그려진 직후에 닿은 탭도 버튼을 누르지 않는다</summary>
[Collection("ui-app")]
public class Loop7DialogsTests
{
    // 터치 장치가 없는 PC 에서도 돌게 이벤트만 올린다 (TypingGuard 는 장치를 구분하는 데만 쓴다)
    private static StylusDevice Device() => (StylusDevice)RuntimeHelpers.GetUninitializedObject(typeof(StylusDevice));

    private static int Now => unchecked((int)TypingActivity.Now());

    private static void Touch(Button b, StylusDevice d) => b.RaiseEvent(new StylusDownEventArgs(d, Now) { RoutedEvent = Stylus.PreviewStylusDownEvent });

    /// <summary>손가락을 뗌 — WPF 가 이때의 시각으로 마우스 누름을 만든다. 버려지지 않았으면 클릭까지</summary>
    private static bool Lift(Button b, StylusDevice d)
    {
        var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Now, MouseButton.Left, d) { RoutedEvent = Mouse.PreviewMouseDownEvent };
        b.RaiseEvent(e);
        if (!e.Handled) Click(b);
        return !e.Handled;
    }

    [Fact]
    public void 호스트키_확인은_그려진_직후에_닿은_탭으로_답해지지_않는다() => Run(clock =>
    {
        var r = WithDialog<MessageDialog, MessageBoxResult>(() => Dialog.AskUnprompted(null, "처음 보는 서버", "호스트키", MessageBoxImage.Warning), w =>
        {
            var b = Field<Button>(w, "PrimaryButton");
            var (first, second) = (Device(), Device());
            Touch(b, first);
            clock.Now += TypingGuard.SubmitGuardMs + 50;
            Touch(b, second);                 // 다른 손가락이 나중에 닿아도 첫 접촉은 그대로 버린다
            Assert.False(Lift(b, first));
            Assert.True(w.IsVisible);
            Touch(b, first);                  // 창을 보고 다시 누른 탭은 받는다
            Assert.True(Lift(b, first));
        });
        Assert.Equal(MessageBoxResult.Yes, r);
    });
}
