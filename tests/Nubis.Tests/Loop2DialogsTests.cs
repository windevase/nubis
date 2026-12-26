using System;
using System.Linq;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>루프2 dialogs: 인증 창 입력(실제 창) · 치던 글자 막기 · 경고 창 상세 칸 · 종료 중 토스트 · 다시 시작 막기 · 승인할 명령 길이</summary>
[Collection("ui-app")]
public class Loop2DialogsTests
{
    private static AuthPromptRequest Otp() => new("인증", "", [new AuthPromptField("Password:", true), new AuthPromptField("Code:", false)]);

    private static (string User, string Password, bool Save)? AskCredential(Action<CredentialDialog> act) =>
        WithDialog(() => CredentialDialog.Ask(null, "web (10.0.0.1)", "root", canSave: true), act);

    private static bool HintShown(CredentialDialog w) => Field<TextBlock>(w, "GuardHint").Visibility == Visibility.Visible;

    // ---------- a1-07: 입력한 값이 실제로 돌아온다 (닫힐 때 칸을 비우는 것이 ShowDialog 가 돌아오기 전이다) ----------

    [Fact]
    public void 계정_창은_입력한_비밀번호를_돌려준다() => Run(clock =>
    {
        PasswordBox? box = null;
        var r = AskCredential(w =>
        {
            box = Field<PasswordBox>(w, "PassBox");
            box.Password = "p@ss 한글";
            clock.Now += TypingGuard.SubmitGuardMs;
            Click(DefaultButton(w));
        });
        Assert.Equal(("root", "p@ss 한글", true), r);
        Assert.Equal("", box!.Password);   // 닫힌 창에는 남지 않는다
    });

    [Fact]
    public void 인증_질문_창은_칸마다_답을_돌려준다() => Run(clock =>
    {
        var r = WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(null, "root@web", Otp()), w =>
        {
            var inputs = Field<System.Collections.Generic.List<Control>>(w, "_inputs");
            ((PasswordBox)inputs[0]).Password = "비밀 1";
            ((TextBox)inputs[1]).Text = "123456";
            clock.Now += TypingGuard.SubmitGuardMs;
            Click(DefaultButton(w));
        });
        Assert.Equal(new[] { "비밀 1", "123456" }, r);
    });

    [Fact]
    public void 취소하면_답이_없다() => Run(_ =>
    {
        Assert.Null(AskCredential(w => { Field<PasswordBox>(w, "PassBox").Password = "x"; w.Close(); }));
        Assert.Null(WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(null, "root@web", Otp()), w => w.Close()));
    });

    // ---------- a1-01: 창을 보고(그려지고 SubmitGuardMs 뒤) 시작한 입력은 버리지 않는다 ----------

    [Theory]
    [InlineData(TypingGuard.SubmitGuardMs, 150)]
    [InlineData(300, 300)]
    [InlineData(500, 150)]
    public void 치고_있지_않았으면_창을_보자마자_빠르게_쳐도_모두_받는다(int start, int gap) => Run(clock => AskCredential(w =>
    {
        Assert.Same(Field<PasswordBox>(w, "PassBox"), FocusManager.GetFocusedElement(w));
        clock.Now += start;
        for (var i = 0; i < 12; i++, clock.Now += gap) Assert.False(Press(w), $"{i + 1}번째 글자를 버림");
        Assert.False(HintShown(w));
        w.Close();
    }));

    [Fact]
    public void 다른_곳에_치던_글자는_버리고_멈춘_뒤에_받으며_첫_확인을_한_번_붙잡는다() => Run(clock =>
    {
        TypingActivity.NoteTerminal("s");
        clock.Now += 100;
        var r = AskCredential(w =>
        {
            var pass = Field<PasswordBox>(w, "PassBox");
            Assert.NotSame(pass, FocusManager.GetFocusedElement(w));
            for (var i = 0; i < 12; i++, clock.Now += 150) Assert.True(Press(w), $"{i + 1}번째 글자가 샘");
            Assert.True(Press(w, Key.Enter));
            Assert.True(HintShown(w));
            clock.Now += TypingGuard.QuietMs;
            Assert.False(Press(w));
            Assert.Same(pass, FocusManager.GetFocusedElement(w));
            Assert.Equal(TypingGuard.DroppedText, Field<TextBlock>(w, "GuardHint").Text);
            pass.Password = "뒷부분만";
            Click(DefaultButton(w));
            Assert.True(w.IsVisible);   // 앞이 빠진 비밀번호가 바로 나가지 않는다
            Assert.Equal(TypingGuard.HeldText, Field<TextBlock>(w, "GuardHint").Text);
            pass.Password = "전체";
            Click(DefaultButton(w));
        });
        Assert.Equal("전체", r!.Value.Password);
    });

    [Fact]
    public void 창이_뜨기_직전에만_치고_뜬_뒤에_다시_시작하면_모두_받는다() => Run(clock => AskAfterTyping(clock, 200, w =>
    {
        clock.Now += 300;   // 마지막 글자에서 500ms
        for (var i = 0; i < 12; i++, clock.Now += 150) Assert.False(Press(w));
        Assert.False(HintShown(w));
        w.Close();
    }));

    private static void AskAfterTyping(Clock clock, int ago, Action<CredentialDialog> act)
    {
        TypingActivity.NoteTerminal("a");
        clock.Now += ago;
        AskCredential(act);
    }

    [Fact]
    public void 뜨자마자_온_확인은_받지_않는다() => Run(clock =>
    {
        var r = AskCredential(w =>
        {
            Field<PasswordBox>(w, "PassBox").Password = "x";
            Click(DefaultButton(w));
            Assert.True(w.IsVisible);
            Assert.False(HintShown(w));
            clock.Now += TypingGuard.SubmitGuardMs;
            Click(DefaultButton(w));
        });
        Assert.Equal("x", r!.Value.Password);
    });

    [Fact]
    public void 호스트키_확인은_치던_키로_답해지지_않는다() => Run(clock =>
    {
        TypingActivity.NoteTerminal("\r");
        var r = WithDialog<MessageDialog, MessageBoxResult>(() => Dialog.AskUnprompted(null, "처음 보는 서버", "호스트키", MessageBoxImage.Warning), w =>
        {
            Assert.True(Press(w, Key.Enter));
            clock.Now += TypingGuard.QuietMs;
            Assert.False(Press(w, Key.Tab));
            Click(Field<Button>(w, "PrimaryButton"));
        });
        Assert.Equal(MessageBoxResult.Yes, r);
    });

    [Fact]
    public void 치던_입력이_멈출_때까지만_버린다()
    {
        var g = new TypingGuard(now: 1000, lastTyping: 900);
        g.Shown(1010, 900);
        Assert.True(g.OnKey(1050, 900));
        Assert.True(g.OnKey(1500, 900));         // 앞 키에서 450ms — 아직 치는 중
        Assert.False(g.TrySettle(1999, 900));
        Assert.True(g.TrySettle(2000, 900));
        Assert.False(g.OnKey(2001, 900));
        Assert.False(new TypingGuard(1000, 500).Locked);
        // 창을 만드는 사이에 다른 곳에 친 글자
        g = new TypingGuard(1000, 0);
        g.Shown(1200, elsewhere: 1100);
        Assert.True(g.Locked);
        g.OnClick(1300, 1100);                         // 뜨자마자 온 클릭은 창을 보고 누른 것이 아니다
        Assert.True(g.Locked);
        g.OnClick(1400, 1100);
        Assert.False(g.Locked);
        Assert.False(g.OnKey(1410, 1100));       // 창을 눌렀으면 바로 받는다
        // 이 창에 이미 치기 시작했으면 그 글자 때문에 잠기지 않는다
        g = new TypingGuard(1000, 0);
        g.Shown(1100, 0);
        Assert.False(g.OnKey(1300, 0));
        Assert.True(g.TrySettle(1400, 0));
        Assert.False(g.OnKey(1410, 0));
    }

    [Theory]
    [InlineData(0x41, false, false, true, true)]     // a
    [InlineData(0xE5, false, false, true, true)]     // 한글 입력기
    [InlineData(0x41, true, true, true, true)]       // AltGr
    [InlineData(0x0D, false, false, true, false)]    // 앱 화면의 Enter = 연결 · 확인 → 바로 뜨는 창에 이어서 칠 수 있다
    [InlineData(0x52, true, false, true, false)]     // 단축키
    [InlineData(0x0D, false, false, false, true)]    // 원격 화면의 Enter (뒤에 비밀번호가 이어질 수 있다)
    [InlineData(0x10, false, false, true, null)]     // Shift
    [InlineData(0xA2, true, false, true, null)]
    public void 치던_글자로_보는_키(int vk, bool ctrl, bool alt, bool wpf, bool? expected) =>
        Assert.Equal(expected, TypingActivity.Classify(vk, ctrl, alt, wpf));

    [Fact]
    public void 서버_질의에_대한_터미널의_자동_응답은_친_글자가_아니다() => Run(clock =>
    {
        var never = TypingActivity.Last;
        TypingActivity.NoteTerminal("\x1b[24;80R");
        TypingActivity.NoteTerminal("");
        Assert.Equal(never, TypingActivity.Last);
        TypingActivity.NoteTerminal("가");
        Assert.Equal(clock.Now, TypingActivity.Last);
    });

    // ---------- a1-02 ----------

    [Fact]
    public void 경고_확인은_상세_칸도_끝까지_봐야_예가_켜진다() => Run(_ =>
    {
        var detail = string.Join("\n", Enumerable.Range(1, 400).Select(i => $"cluster-{i}"));
        var r = WithDialog<MessageDialog, MessageBoxResult>(
            () => Dialog.Show(null, "지울까요?", "확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, detail), w =>
        {
            var yes = Field<Button>(w, "PrimaryButton");
            Assert.False(yes.IsEnabled);
            Assert.Equal(Visibility.Visible, Field<Button>(w, "MoreBar").Visibility);
            Field<ScrollViewer>(w, "Body").ScrollToEnd();
            Pump();
            Assert.True(yes.IsEnabled);
            Click(yes);
        });
        Assert.Equal(MessageBoxResult.Yes, r);
        // 오류 상세(확인만 있는 창)는 예전처럼 칸 안에서 스크롤한다
        WithDialog<MessageDialog, MessageBoxResult>(() => Dialog.Show(null, "실패", "오류", MessageBoxButton.OK, MessageBoxImage.Error, detail), w =>
        {
            Assert.Equal(220, Field<TextBox>(w, "DetailBox").MaxHeight);
            Click(Field<Button>(w, "PrimaryButton"));
        });
    });

    // ---------- i-01 ----------

    [Fact]
    public void 종료_중에는_토스트_창을_띄우지_않는다() => Run(_ =>
    {
        var items = (System.Collections.ICollection)typeof(Toast).GetField("Items", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var anchor = new Grid();
        var main = new Window { Content = anchor, ShowInTaskbar = false };
        main.Show();
        try
        {
            Toast.Attach(main, anchor);
            Toast.Show("저장했습니다");
            Assert.Single(items);
            Toast.Stop();
            Assert.Empty(items);
            Toast.Show("올리는 중");
            Assert.Empty(items);
        }
        finally { Toast.Stop(); main.Close(); }
    });

    // ---------- d-05 ----------

    [Fact]
    public void SFTP_편집_때문에_다시_시작하지_않을_때는_호스트_편집을_버리지_않는다()
    {
        var told = 0;
        Assert.True(MainWindow.RestartBlocked(2, n => told = n, () => throw new InvalidOperationException("편집 패널을 닫으면 안 된다")));
        Assert.Equal(2, told);
        Assert.False(MainWindow.RestartBlocked(0, _ => Assert.Fail("알릴 것이 없다"), () => true));
        Assert.True(MainWindow.RestartBlocked(0, _ => Assert.Fail("알릴 것이 없다"), () => false));
    }

    // ---------- a1-03 · a1-06 ----------

    [Fact]
    public void 승인_창에서_확인할_수_없을_만큼_긴_명령은_거부한다()
    {
        Assert.Null(McpHelpers.TooLongToApprove(string.Join("\n", Enumerable.Repeat("echo a", SftpWriteDiff.MaxLines))));
        Assert.NotNull(McpHelpers.TooLongToApprove(string.Join("\n", Enumerable.Repeat("echo a", SftpWriteDiff.MaxLines + 1))));
        Assert.NotNull(McpHelpers.TooLongToApprove(new string('a', SftpWriteDiff.MaxChars + 1)));
    }

    [Theory]
    [InlineData("S-1-5-21-1-2-3-512", true)]     // Domain Admins — 도메인 PC 의 관리자
    [InlineData("S-1-5-80-1-2-3-4-5", true)]     // 서비스
    [InlineData("S-1-5-21-1-2-3-513", false)]    // Domain Users
    [InlineData("S-1-5-21-1-2-3-1105", false)]   // 다른 사용자
    [InlineData("S-1-1-0", false)]
    public void 시작_알림과_Claude_패널은_같은_주체를_믿는다(string sid, bool trusted) =>
        Assert.Equal(trusted, DataDirGuard.IsTrusted(new SecurityIdentifier(sid)));
}
