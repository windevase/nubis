using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Nubis;

// 확인이 필요한 줄(ImportRow.NeedsCheck)의 합계 안내와, 점프 서버가 다른 지점의 것일 수 있는 줄을 등록하기 전의 확인
public partial class ImportHostsDialog
{
    /// <summary>창 아래에 보일 안내: 고르지 않은 확인 필요 줄 · 고른 줄 가운데 다른 지점의 점프 서버에 연결될 수 있는 줄의 개수 (없으면 "")</summary>
    internal static string AttentionFor(IReadOnlyList<ImportRow> rows)
    {
        if (!rows.Any(r => r.NeedsCheck)) return "";
        var parts = new List<string>();
        if (rows.Count(r => r.NeedsCheck && !r.IsSelected) is > 0 and var left)
            parts.Add(L.F("확인이 필요해 선택하지 않은 줄 {0}개 — '확인 필요' 줄에 마우스를 올려 이유를 보고, 맞는 줄만 선택하세요.", left));
        if (JumpRisks(rows.Where(r => r.IsSelected)).Count is > 0 and var risky)
            parts.Add(L.F("선택한 줄 중 점프 서버가 다른 지점의 것일 수 있는 줄 {0}개", risky));
        return string.Join("\n", parts);
    }

    private void ShowAttention(IReadOnlyList<ImportRow> rows)
    {
        AttentionText.Text = AttentionFor(rows);
        AttentionText.Visibility = AttentionText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>등록하면 의심스러운 점프 서버에 실제로 연결될 줄 (점프 서버 줄을 함께 고르지 않은 줄은 비워지므로 뺀다)</summary>
    private static List<ImportRow> JumpRisks(IEnumerable<ImportRow> selected)
    {
        var picked = selected.ToHashSet();
        return picked.Where(r => r.JumpUnsure && !r.LosesJump(picked)).ToList();
    }

    private const int MaxRiskNames = 10;   // 확인 창에서 점프 서버마다 이름을 적을 줄 수

    /// <summary>확인 창에 보일 줄 — 점프 서버마다 하나 (모두 보인다): "점프 서버 (주소) ← 12개: 이름, 이름 … 외 2개"</summary>
    internal static List<string> JumpRiskLines(IEnumerable<ImportRow> selected) =>
        JumpRisks(selected).GroupBy(r => r.JumpLabel!, StringComparer.Ordinal).Select(g =>
        {
            var names = g.Take(MaxRiskNames).Select(r => McpHelpers.VisibleControlChars(r.NameText));
            return L.F("{0} ← {1}개: {2}", McpHelpers.VisibleControlChars(g.Key), g.Count(), string.Join(", ", names)) +
                   (g.Count() > MaxRiskNames ? " " + L.F("… 외 {0}개", g.Count() - MaxRiskNames) : "");
        }).ToList();

    /// <summary>다른 지점의 것일 수 있는 점프 서버에 연결될 줄이 있으면 등록 전에 확인 (아니오면 false) — "모두 선택" 으로 이유를 보지 않고 고를 수 있다</summary>
    private bool ConfirmJumpRisks(IReadOnlyList<ImportRow> selected)
    {
        var count = JumpRisks(selected).Count;
        if (count == 0) return true;
        var text = L.F("선택한 줄 중 {0}개는 점프 서버가 다른 지점의 것일 수 있습니다.", count) + "\n\n" + string.Join("\n", JumpRiskLines(selected)) + "\n\n" +
                   L.T("점프 서버가 틀리면 다른 지점의 서버에 이 계정으로 로그인하게 됩니다. 모두 맞는 점프 서버입니까?");
        return Dialog.Show(this, text, L.T("호스트 가져오기"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }
}
