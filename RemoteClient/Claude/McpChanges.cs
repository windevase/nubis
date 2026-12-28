using System.Collections.Generic;

namespace Nubis;

/// <summary>변경 목록의 고정 값(없음 · 지움 · 예 …): Ko = 감사 로그·결과, Ui = 승인 창 (번역)</summary>
internal sealed record McpFixed(string Ko, string Ui)
{
    public override string ToString() => Ko;

    public static McpFixed None => new("없음", L.T("없음"));
    public static McpFixed Present => new("있음", L.T("있음"));
    public static McpFixed Cleared => new("지움", L.T("지움"));
    public static McpFixed Deleted => new("(삭제됨)", L.T("(삭제됨)"));
    public static McpFixed YesNo(bool v) => v ? new("예", L.T("예")) : new("아니오", L.T("아니오"));
    /// <summary>NLA 켬/끔</summary>
    public static McpFixed OnOff(bool on) => on ? new("켬", L.T("켬")) : new("끔", L.T("끔"));
    /// <summary>true/false (한국어 원문은 예전 감사 로그와 같은 True/False)</summary>
    public static McpFixed Bool(bool v) => new(v.ToString(), v ? L.T("예") : L.T("아니오"));
    public static McpFixed Count(int n) => new($"{n}개", L.F("{0}개", n));
}

/// <summary>
/// update_host · duplicate_host · cloud_update_profile 의 변경 목록. 같은 줄을 두 벌로 만든다:
/// Text = 한국어 원문 (감사 로그 · Claude 결과 · McpHostRules 의 라벨 판정), Shown = 승인 창 (화면 언어).
/// 값은 한 줄로 정리한다 (이름의 줄바꿈으로 승인 창에 가짜 줄을 만들지 못하게)
/// </summary>
internal sealed class McpChanges
{
    public List<string> Text { get; } = new();
    public List<string> Shown { get; } = new();
    public int Count => Text.Count;

    public void Add(string ko, string ui)
    {
        Text.Add(ko);
        Shown.Add(ui);
    }

    /// <summary>"라벨: 이전 → 이후" (isNew 면 "라벨: 값"). 값이 같으면 넣지 않는다 — force 면 넣는다 (표시는 같아도 id 가 다른 값)</summary>
    public void Note(string label, object? from, object? to, bool isNew = false, bool force = false)
    {
        if (!force && Equals(from, to)) return;
        var ui = McpHostRules.UiLabel(label);
        Add(isNew ? $"{label}: {Ko(to)}" : $"{label}: {Ko(from)} → {Ko(to)}",
            isNew ? $"{ui}: {Ui(to)}" : $"{ui}: {Ui(from)} → {Ui(to)}");
    }

    private static string Ko(object? v) => TextSanitizer.OneLine(v?.ToString());
    private static string Ui(object? v) => v is McpFixed f ? f.Ui : v?.ToString() is { Length: > 0 } s ? TextSanitizer.OneLine(s) : L.T("(빈 값)");
}

/// <summary>목록 파일(hosts.json · cloud_profiles.json) 저장 실패를 MCP 결과·감사 로그에 알리는 문구 — 성공으로 보고하고 재시작하면 사라지던 문제</summary>
internal static class McpSaveNote
{
    public static string Result(bool saved) => saved ? "" :
        "\n⚠ 파일에 저장하지 못했습니다 — 이번 실행의 메모리에만 반영되어 Nubis 를 다시 시작하면 사라질 수 있습니다. 사용자에게 저장 실패(디스크 공간 · 파일 잠금)를 알리세요.";

    public static string Audit(bool saved) => saved ? "" : " (저장 실패 — 메모리에만 반영)";
}
