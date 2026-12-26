using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Xunit;
using static Nubis.Tests.UiTestHost;

namespace Nubis.Tests;

/// <summary>루프3 dialogs: 인증 창을 만드는 사이에 친 글자 — 실제 창에 실제 키 메시지를 보낸다 (포커스 · 메시지 큐 · 친 시각까지 거친다)</summary>
[Collection("ui-app")]
public class Loop3DialogsTests
{
    private static (string User, string Password, bool Save)? AskCredential(Action<CredentialDialog> act, Action<CredentialDialog>? creating = null) =>
        WithDialog(() => CredentialDialog.Ask(null, "web (10.0.0.1)", "root", canSave: true), act, creating);

    private static string Hint(CredentialDialog w) => Field<TextBlock>(w, "GuardHint") is { Visibility: Visibility.Visible } h ? h.Text : "";

    // ---------- a-01 ----------

    [Fact]
    public void 치는_중에_뜬_창은_쌓인_키를_늦게_처리해도_모두_버린다() => Run(clock =>
    {
        clock.Sync();
        TypingActivity.NoteTerminal("s");
        Assert.Null(AskCredential(w =>
        {
            Assert.True(w.IsVisible);
            Assert.Equal("", Field<PasswordBox>(w, "PassBox").Password);
            Assert.NotEqual("", Hint(w));
            w.Close();
        }, creating: w =>
        {
            clock.Sync();
            TypingActivity.NoteTerminal("1");
            Type(w, "23456");
            clock.Now += TypingGuard.QuietMs + 100;   // 창을 만드느라 이만큼 뒤에야 처리한다
        }));
    });

    [Fact]
    public void 창을_만드는_사이에_치기_시작한_글자도_계속_치는_동안_버리고_알린다() => Run(clock =>
    {
        clock.Sync();
        var r = AskCredential(w =>
        {
            var pass = Field<PasswordBox>(w, "PassBox");
            Assert.Same(w, Keyboard.FocusedElement);   // 포커스가 아무 데도 없으면 키 이벤트가 오지 않아 버린 글자를 셀 수 없다
            Type(w, "2345");
            Pump();
            Assert.Equal(TypingGuard.LockedText, Hint(w));
            clock.Now += 400;
            Type(w, "6789");
            Pump();
            Type(w, "\r");
            Pump();
            Assert.True(w.IsVisible);
            Assert.Equal("", pass.Password);
            clock.Sync();
            clock.Now += 2 * TypingGuard.QuietMs;
            Assert.False(Press(w, Key.Tab));
            Assert.Same(pass, Keyboard.FocusedElement);
            Assert.Equal(TypingGuard.DroppedText, Hint(w));
            pass.Password = "뒷부분만";
            Click(DefaultButton(w));
            Assert.True(w.IsVisible);                  // 첫 확인은 붙잡는다
            Assert.Equal(TypingGuard.HeldText, Hint(w));
            pass.Password = "전체";
            Click(DefaultButton(w));
        }, creating: _ => { clock.Sync(); TypingActivity.NoteTerminal("1"); });
        Assert.Equal("전체", r!.Value.Password);
    });

    [Fact]
    public void 창을_만드는_사이에_치던_글자의_Enter_만_넘어와도_제출되지_않는다() => Run(clock =>
    {
        clock.Sync();
        Assert.Null(AskCredential(w =>
        {
            clock.Now += TypingGuard.SubmitGuardMs + 50;
            Type(w, "\r");
            Pump();
            Assert.True(w.IsVisible);
            Assert.Equal(TypingGuard.LockedText, Hint(w));
            w.Close();
        }, creating: _ => { clock.Sync(); TypingActivity.NoteTerminal("1"); }));
    });

    [Fact]
    public void 인증_질문_창도_만드는_사이에_치던_글자를_받지_않는다() => Run(clock =>
    {
        clock.Sync();
        var req = new AuthPromptRequest("인증", "", [new AuthPromptField("Code:", false)]);
        Assert.Null(WithDialog<AuthPromptDialog, string[]?>(() => AuthPromptDialog.Ask(null, "root@web", req), w =>
        {
            Type(w, "2345");
            Pump();
            Type(w, "\r");
            Pump();
            Assert.True(w.IsVisible);
            Assert.Equal("", ((TextBox)Field<List<Control>>(w, "_inputs")[0]).Text);
            Assert.Contains(TypingGuard.LockedText, Field<TextBlock>(w, "HintText").Text);
            w.Close();
        }, creating: _ => { clock.Sync(); TypingActivity.NoteTerminal("1"); }));
    });

    [Fact]
    public void 치고_있지_않았으면_창을_만드는_사이에_온_키부터_모두_받는다() => Run(clock =>
    {
        clock.Sync();
        var r = AskCredential(w =>
        {
            Type(w, "456");
            Pump();
            Assert.Equal("", Hint(w));
            clock.Now += TypingGuard.SubmitGuardMs;
            Type(w, "\r");
            Pump();
        }, creating: w => { clock.Sync(); Type(w, "123"); });
        Assert.Equal("123456", r!.Value.Password);
    });

    [Fact]
    public void 치던_창이_저절로_닫히고_다음_창이_떠도_이어서_친_글자를_받지_않는다() => Run(clock =>
    {
        clock.Sync();
        AskCredential(w => { Type(w, "12"); Pump(); Assert.Equal("12", Field<PasswordBox>(w, "PassBox").Password); w.Close(); });
        AskCredential(w =>
        {
            Type(w, "34");
            Pump();
            Assert.Equal("", Field<PasswordBox>(w, "PassBox").Password);
            w.Close();
        });
    });

    [Fact]
    public void 호스트키_확인은_늦게_잠겨도_멈춘_뒤에_아니요_에_포커스를_준다() => Run(clock =>
    {
        clock.Sync();
        var r = WithDialog<MessageDialog, MessageBoxResult>(() => Dialog.AskUnprompted(null, "처음 보는 서버", "호스트키", MessageBoxImage.Warning), w =>
        {
            Assert.Same(w, Keyboard.FocusedElement);
            clock.Sync();
            clock.Now += 2 * TypingGuard.QuietMs;
            Assert.False(Press(w, Key.LeftShift));
            Assert.Same(Field<Button>(w, "SecondaryButton"), Keyboard.FocusedElement);
            w.Close();
        }, creating: _ => { clock.Sync(); TypingActivity.NoteTerminal("1"); });
        Assert.Equal(MessageBoxResult.No, r);
    });

    [Fact]
    public void 멈춤은_친_시각으로_재고_창이_그려지기_전에는_풀지_않는다()
    {
        var g = new TypingGuard(now: 1000, lastTyping: 900);
        Assert.False(g.TrySettle(1600, 900));
        Assert.True(g.OnKey(typed: 1500, 900));       // 600ms 쉬었지만 창을 보기 전에 친 키
        g.Shown(1700, 900);
        Assert.True(g.OnKey(typed: 1650, 900));
        Assert.True(g.OnKey(typed: 2100, 900));
        Assert.False(g.OnKey(typed: 2600, 900));
        Assert.True(g.Dropped);
        // 다른 곳에 친 글자가 늦게 알려져도 그때부터 막는다
        g = new TypingGuard(1000, 0);
        g.Shown(1200, 0);
        Assert.False(g.OnKey(1210, 0));
        Assert.True(g.OnKey(1300, elsewhere: 1250));
        Assert.True(g.Locked);
    }

    [Fact]
    public void 키의_시각이_엉뚱하면_지금으로_본다() => Run(clock =>
    {
        int At(long t) => unchecked((int)t);
        Assert.Equal(clock.Now - 700, TypingActivity.TypedAt(At(clock.Now - 700)));
        Assert.Equal(clock.Now, TypingActivity.TypedAt(At(clock.Now + 5000)));
        Assert.Equal(clock.Now, TypingActivity.TypedAt(0));
        clock.Now = int.MaxValue + 100L;               // TickCount 는 24.9일마다 음수로 넘어간다
        Assert.Equal(clock.Now - 700, TypingActivity.TypedAt(At(clock.Now - 700)));
        Assert.Equal(clock.Now - 10, TypingActivity.TypedAt(At(clock.Now - 10)));
    });

    // ---------- a-03 ----------

    [Fact]
    public void 붙여넣기_미리보기는_긴_줄을_자르고_전체_길이를_알린다()
    {
        Assert.Equal("ls\npwd", XtermView.PastePreview(["ls", "pwd"]));
        Assert.Equal(new string('x', 500), XtermView.PastePreview([new string('x', 500)]));
        var cut = XtermView.PastePreview([new string('x', 499) + "😀" + new string('y', 1_000_000)]);
        Assert.StartsWith(new string('x', 499) + "…", cut);   // 글자 가운데를 자르지 않는다
        Assert.Contains(1_000_501.ToString("N0"), cut);
        Assert.True(cut.Length < 600);
        Assert.Equal(13, XtermView.PastePreview([.. System.Linq.Enumerable.Repeat("a", 40)]).Split('\n').Length);
    }
}
