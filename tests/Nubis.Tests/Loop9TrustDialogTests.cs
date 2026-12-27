using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>루프 9 trust b-03: 경고 선택 창은 상세 칸을 끝까지 봐야 위험한 쪽(두 번째 버튼)이 켜진다</summary>
[Collection("ui-app")]
public class Loop9TrustDialogTests
{
    private static readonly string Long = string.Join("\n", Enumerable.Range(1, 400).Select(i => $"file-{i}"));

    private static int Choose(MessageBoxImage icon, string detail, System.Action<MessageDialog> act) =>
        WithDialog(() => Dialog.Choose(null, "확인하세요", "확인", "읽지 않고", "읽고", icon: icon, detail: detail), act);

    [Fact]
    public void 경고_선택_창은_끝까지_봐야_두_번째_버튼이_켜진다() => Run(_ =>
    {
        Assert.Equal(1, Choose(MessageBoxImage.Warning, Long, w =>
        {
            var read = Field<Button>(w, "SecondaryButton");
            Assert.False(read.IsEnabled);
            Assert.True(Field<Button>(w, "PrimaryButton").IsEnabled);   // 안전한 쪽은 바로 고를 수 있다
            Assert.Contains("읽고", (string)Field<Button>(w, "MoreBar").Content);
            Field<ScrollViewer>(w, "Body").ScrollToEnd();
            Pump();
            Assert.True(read.IsEnabled);
            Click(read);
        }));
        Assert.Equal(1, Choose(MessageBoxImage.Warning, "file-1", w => Click(EnabledSecondary(w))));   // 다 보이면 처음부터
        // 경고가 아닌 선택 창은 예전처럼 칸 안에서 스크롤하고 막지 않는다
        Assert.Equal(1, Choose(MessageBoxImage.Question, Long, w =>
        {
            Assert.Equal(220, Field<TextBox>(w, "DetailBox").MaxHeight);
            Click(EnabledSecondary(w));
        }));
    });

    private static Button EnabledSecondary(MessageDialog w)
    {
        var b = Field<Button>(w, "SecondaryButton");
        Assert.True(b.IsEnabled);
        return b;
    }
}
