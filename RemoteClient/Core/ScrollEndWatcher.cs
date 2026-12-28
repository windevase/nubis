using System;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nubis;

/// <summary>
/// 확인 창 본문을 끝까지 봤는지 지켜본다 (승인 창 · 경고 확인 창). 본문이 창보다 길면 "아래에 더 있음" 을 보이고,
/// 끝까지 내려 보기 전에는 승인하지 못하게 하는 데 쓴다 — 긴 명령 뒤쪽에 숨긴 줄을 못 본 채 승인하지 않게.
/// 다 보이면 처음부터 EndReached = true
/// </summary>
internal sealed class ScrollEndWatcher
{
    private const double LineHeight = 19;   // 명령 · 대상 한 줄 높이 (남은 줄 수 어림)
    private readonly ScrollViewer _body;

    public ScrollEndWatcher(ScrollViewer body)
    {
        _body = body;
        body.ScrollChanged += (_, e) =>
        {
            // 안쪽 입력 칸(TextBox)의 ScrollViewer 가 올려 보내는 같은 이벤트는 무시
            if (!ReferenceEquals(e.OriginalSource, body)) return;
            EndReached = Next(EndReached, e.VerticalOffset, e.ViewportHeight, e.ExtentHeight, e.ExtentHeightChange, e.ViewportHeightChange);
            LinesBelow = LinesLeft(e.VerticalOffset, e.ViewportHeight, e.ExtentHeight);
            Changed?.Invoke();
        };
    }

    /// <summary>한 번이라도 끝까지 내려 봤는지 (내용이 다 보이면 true)</summary>
    public bool EndReached { get; private set; }

    /// <summary>아래에 가려진 줄 수 (어림)</summary>
    public int LinesBelow { get; private set; }

    public event Action? Changed;

    /// <summary>한 화면 아래로 ("아래에 더 있음" 을 눌렀을 때)</summary>
    public void PageDown() => _body.PageDown();

    /// <summary>
    /// 끝까지 봤는지의 다음 상태. 한 번 끝에 닿으면 위로 되돌려도 유지하되, 그 뒤 내용이 길어지거나(긴 글은 나눠서 그려진다)
    /// 보이는 높이가 줄어(창 높이를 화면에 맞춰 줄임) 다시 가려지면 다시 봐야 한다
    /// </summary>
    internal static bool Next(bool reached, double offset, double viewport, double extent, double extentChange, double viewportChange)
    {
        if (viewport <= 0) return false;   // 아직 그려지기 전
        if (offset + viewport >= extent - 1) return true;
        return reached && extentChange <= 0.5 && viewportChange >= -0.5;
    }

    internal static int LinesLeft(double offset, double viewport, double extent)
    {
        var left = extent - offset - viewport;
        return left <= 1 ? 0 : (int)Math.Ceiling(left / LineHeight);
    }

    /// <summary>
    /// 키보드로 본문 넘기기 (PageUp/Down · Home/End · ↑↓). 읽기 전용 글상자에 포커스가 있으면 ↑↓ · Home/End 는 글상자의 커서 이동에 맡긴다.
    /// 처리했으면 true
    /// </summary>
    public bool HandleKey(Key key, bool inTextBox)
    {
        if (_body.ScrollableHeight <= 0 || Keyboard.Modifiers != ModifierKeys.None) return false;
        switch (key)
        {
            case Key.PageDown: _body.PageDown(); return true;
            case Key.PageUp: _body.PageUp(); return true;
            case Key.End when !inTextBox: _body.ScrollToEnd(); return true;
            case Key.Home when !inTextBox: _body.ScrollToHome(); return true;
            case Key.Down when !inTextBox: _body.LineDown(); return true;
            case Key.Up when !inTextBox: _body.LineUp(); return true;
        }
        return false;
    }
}
