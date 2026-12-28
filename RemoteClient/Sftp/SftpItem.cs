using System;
using System.Windows;
using System.Windows.Media;

namespace Nubis;

/// <summary>SFTP 목록의 한 줄</summary>
public sealed class SftpItem
{
    // 행 아이콘 · 이름 색 (기본값은 디자인 토큰과 같은 값 — 앱 리소스가 없는 테스트에서도 쓰이게). EnsureStatics 가 토큰 값으로 맞춘다
    private static Brush DirBrush = Frozen(Color.FromRgb(0xF5, 0xB7, 0x40));    // Warning (노랑 폴더)
    private static Brush FileBrush = Frozen(Color.FromRgb(0xA0, 0xA6, 0xB4));   // TextSecondary
    private static Brush LinkBrush = Frozen(Color.FromRgb(0x5B, 0x93, 0xFF));   // Info (파랑 링크)
    private static Brush NameDefaultBrush = Frozen(Color.FromRgb(0xED, 0xEF, 0xF4));   // TextPrimary
    private static Brush HiddenNameBrush = Frozen(Color.FromRgb(0x71, 0x77, 0x89));    // TextTertiary (숨김 파일)
    private static bool _themed;
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    /// <summary>
    /// 붓(정적 필드)을 UI 스레드에서 먼저 만든다 — 항목은 백그라운드에서 만들므로, 그쪽에서 처음 만들면 SolidColorBrush 가
    /// 스레드 풀 스레드에 Dispatcher(숨은 메시지 창 포함)를 새로 만들어 남긴다.
    /// 색은 앱 리소스(Tokens.xaml)에서 한 번 읽어 고정(Freeze)한 사본을 쓴다 — 행마다 리소스를 찾지 않게
    /// </summary>
    internal static void EnsureStatics()
    {
        if (_themed) return;
        _themed = true;
        DirBrush = Themed("Warning", DirBrush);
        FileBrush = Themed("TextSecondary", FileBrush);
        LinkBrush = Themed("Info", LinkBrush);
        NameDefaultBrush = Themed("TextPrimary", NameDefaultBrush);
        HiddenNameBrush = Themed("TextTertiary", HiddenNameBrush);
    }

    private static Brush Themed(string key, Brush fallback) =>
        Application.Current?.TryFindResource(key) is SolidColorBrush b ? Frozen(b.Color) : fallback;

    public required string Name { get; init; }
    public required string FullName { get; init; }
    public bool IsDir { get; init; }
    public bool IsLink { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string Perms { get; init; } = "";
    /// <summary>소켓·FIFO·장치 파일 (링크면 가리키는 대상 기준) — 열기·편집·다운로드하지 않는다 (/dev/zero 처럼 끝없이 읽히거나 멈춤)</summary>
    public bool IsSpecial { get; init; }

    public string Glyph => IsDir ? "" : IsLink ? "" : "";
    public Brush GlyphBrush => IsDir ? DirBrush : IsLink ? LinkBrush : FileBrush;
    /// <summary>이름 글자색 — 숨김 파일(점으로 시작)은 흐리게</summary>
    public Brush NameBrush => SftpPanel.IsHiddenName(Name) ? HiddenNameBrush : NameDefaultBrush;
    public string SizeText => IsDir ? "" : SftpPanel.HumanSize(Size);
    public string ModifiedText => Modified == default ? "" : Modified.ToString("yyyy-MM-dd HH:mm");
    public string ToolTipText => $"{FullName}\n{Perms}  {(IsDir ? L.T("폴더") : SftpPanel.HumanSize(Size))}";
}
