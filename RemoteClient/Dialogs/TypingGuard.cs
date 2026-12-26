using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Nubis;

/// <summary>
/// 사용자가 부르지 않았는데 뜨는 입력 창(서버의 인증 질문 · 호스트키 확인)이 다른 곳에 치던 글자를 받지 않게 한다.
/// 질문을 보내는 순간은 서버가 정하므로, 악성 서버가 다른 탭에 sudo 비밀번호를 치는 순간 창을 띄우면 나머지 글자와 Enter 가 그 서버로 갔다.
/// 창이 뜬 뒤 키 입력이 <see cref="QuietMs"/> 동안 멈출 때까지 키를 버리고, 그때 입력 칸에 포커스를 준다
/// (그 전에는 입력 칸에 포커스가 없어 한글 조합 입력도 들어가지 않는다)
/// </summary>
internal sealed class TypingGuard
{
    /// <summary>이만큼 키 입력이 없으면 치던 입력이 끝난 것으로 본다 (비밀번호를 치는 글자 사이 간격보다 넉넉히 길게)</summary>
    internal const int QuietMs = 700;

    private long _last;

    internal TypingGuard(long now) => _last = now;

    /// <summary>아직 입력을 받지 않는 중</summary>
    public bool Locked { get; private set; } = true;

    /// <summary>키가 눌림 — 버려야 하면 true (누르는 동안은 멈춤 시간을 다시 잰다)</summary>
    internal bool OnKey(long now)
    {
        if (!Locked || TrySettle(now)) return false;
        _last = now;
        return true;
    }

    /// <summary>충분히 조용했으면 잠금을 푼다 (풀려 있으면 true)</summary>
    internal bool TrySettle(long now)
    {
        if (Locked && now - _last >= QuietMs) Locked = false;
        return !Locked;
    }

    /// <summary>창에 단다 (표시하기 전). ready: 잠금이 풀렸을 때 한 번 — 여기서 첫 입력 칸에 포커스를 준다. dropped: 글자를 버렸을 때 (안내 문구 표시용)</summary>
    public static TypingGuard Attach(Window window, Action ready, Action? dropped = null)
    {
        var guard = new TypingGuard(Environment.TickCount64);
        var timer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        void Unlock()
        {
            timer.Stop();
            window.PreviewKeyDown -= OnKeyDown;
            window.PreviewTextInput -= OnText;
            ready();
        }
        void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.System && e.SystemKey == Key.F4) return;   // Alt+F4 로 닫기는 막지 않는다
            if (!guard.OnKey(Environment.TickCount64)) { Unlock(); return; }
            e.Handled = true;
            dropped?.Invoke();
        }
        void OnText(object sender, TextCompositionEventArgs e) { if (guard.Locked) e.Handled = true; }
        window.PreviewKeyDown += OnKeyDown;
        window.PreviewTextInput += OnText;
        window.ContentRendered += (_, _) =>
        {
            guard._last = Environment.TickCount64;
            timer.Start();
        };
        timer.Tick += (_, _) => { if (guard.TrySettle(Environment.TickCount64)) Unlock(); };
        window.Closed += (_, _) => timer.Stop();
        return guard;
    }
}
