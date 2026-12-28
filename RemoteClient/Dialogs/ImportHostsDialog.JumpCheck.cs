using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Nubis;

// 창 아래의 합계와 확인이 필요한 줄(ImportRow.NeedsCheck)의 안내, 점프 서버가 다른 지점의 것일 수 있는 줄을 등록하기 전의 확인
public partial class ImportHostsDialog
{
    /// <summary>창 아래의 합계와 등록할 것이 있는지. 갱신 수는 실제로 바뀌는 줄만 센다 — 등록 결과의 수와 같게 (갱신하지 않는 줄 · 값이 이미 같은 줄은 따로)</summary>
    internal static (string Text, bool CanImport) SummaryFor(IReadOnlyList<ImportRow> rows, bool update)
    {
        // 한 번만 훑는다 (체크 하나 바꿀 때마다 불림)
        int added = 0, updated = 0, same = 0, problems = 0;
        foreach (var r in rows)
        {
            if (r.Status is ImportStatus.Duplicate or ImportStatus.Invalid) problems++;
            else if (!r.IsSelected) continue;
            else if (r.Status == ImportStatus.New) added++;
            else if (r.ChangesAnything) updated++;
            else same++;
        }
        var text = L.F("새 호스트 {0}개 추가", added);
        if (!update && updated + same > 0) text += " · " + L.F("이미 있는 호스트 {0}개 건너뜀", updated + same);
        if (update && updated > 0) text += " · " + L.F("이미 있는 호스트 {0}개 갱신", updated);
        if (update && same > 0) text += " · " + L.F("이미 있는 호스트 {0}개 바뀌는 값 없음", same);
        if (problems > 0) text += " · " + L.F("중복·오류 {0}개 제외", problems);
        return (text, added > 0 || (update && updated > 0));
    }

    /// <summary>창 아래에 보일 안내: 고르지 않은 확인 필요 줄 · 고른 줄 가운데 다른 지점의 점프 서버에 연결될 수 있는 줄의 개수 (없으면 "")</summary>
    internal static string AttentionFor(IReadOnlyList<ImportRow> rows)
    {
        if (!rows.Any(r => r.NeedsCheck)) return "";
        var parts = new List<string>();
        if (rows.Count(r => r.NeedsCheck && !r.IsSelected) is > 0 and var left)
            parts.Add(L.F("확인이 필요해 선택하지 않은 줄 {0}개 — '확인 필요' 줄에 마우스를 올려 이유를 보고, 맞는 줄만 선택하세요.", left));
        var risks = JumpRisks(rows.Where(r => r.IsSelected));
        if (risks.Count(r => !r.JumpPortOnly) is > 0 and var risky)
            parts.Add(L.F("선택한 줄 중 점프 서버가 다른 지점의 것일 수 있는 줄 {0}개", risky));
        if (risks.Count(r => r.JumpPortOnly) is > 0 and var ports)
            parts.Add(L.F("선택한 줄 중 점프 서버의 포트가 적은 것과 다를 수 있는 줄 {0}개", ports));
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
    internal static List<string> JumpRiskLines(IEnumerable<ImportRow> selected) => RiskLines(JumpRisks(selected));

    private static List<string> RiskLines(IEnumerable<ImportRow> risks) =>
        risks.GroupBy(r => r.JumpLabel!, StringComparer.Ordinal).Select(g =>
        {
            var names = g.Take(MaxRiskNames).Select(r => McpHelpers.VisibleControlChars(r.NameText));
            return L.F("{0} ← {1}개: {2}", McpHelpers.VisibleControlChars(g.Key), g.Count(), string.Join(", ", names)) +
                   (g.Count() > MaxRiskNames ? " " + L.F("… 외 {0}개", g.Count() - MaxRiskNames) : "");
        }).ToList();

    /// <summary>등록 전 확인 창의 글 (확인할 줄이 없으면 null) — 다른 지점의 것일 수 있는 줄과 포트만 의심스러운 줄을 나눠 적는다</summary>
    internal static string? JumpRiskText(IReadOnlyList<ImportRow> selected)
    {
        var risks = JumpRisks(selected);
        if (risks.Count == 0) return null;
        var (sites, ports) = (risks.Where(r => !r.JumpPortOnly).ToList(), risks.Where(r => r.JumpPortOnly).ToList());
        var parts = new List<string>();
        if (sites.Count > 0) parts.Add(L.F("선택한 줄 중 {0}개는 점프 서버가 다른 지점의 것일 수 있습니다.", sites.Count) + "\n\n" + string.Join("\n", RiskLines(sites)));
        if (ports.Count > 0) parts.Add(L.F("선택한 줄 중 {0}개는 점프 서버의 포트가 적은 것과 다를 수 있습니다.", ports.Count) + "\n\n" + string.Join("\n", RiskLines(ports)));
        parts.Add(sites.Count > 0 ? L.T("점프 서버가 틀리면 다른 지점의 서버에 이 계정으로 로그인하게 됩니다. 모두 맞는 점프 서버입니까?")
            : L.T("점프 서버가 틀리면 다른 서버에 이 계정으로 로그인하게 됩니다. 모두 맞는 점프 서버입니까?"));
        return string.Join("\n\n", parts);
    }

    /// <summary>의심스러운 점프 서버에 연결될 줄이 있으면 등록 전에 확인 (아니오면 false) — "모두 선택" 으로 이유를 보지 않고 고를 수 있다</summary>
    private bool ConfirmJumpRisks(IReadOnlyList<ImportRow> selected) =>
        JumpRiskText(selected) is not { } text
        || Dialog.Show(this, text, L.T("호스트 가져오기"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
}
