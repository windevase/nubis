using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Nubis;

/// <summary>
/// 값을 바꾸는 MCP 도구(호스트 · 그룹 · 클라우드 프로필)의 엄격한 인자 읽기 (테스트 대상).
/// MainWindow.Arg 는 문자열이 아닌 값을 "" 로 돌려주는데, 이 도구들에서 "" 는 "지우기" 라 group: 2024 처럼 따옴표 없이 온 값이
/// 그룹·사용자명·Vault 연결을 지웠다 — 여기서는 넘긴 값의 형식이 다르면 McpToolException
/// </summary>
internal static class McpArgs
{
    /// <summary>값을 넘겼는지 (null 은 넘기지 않은 것)</summary>
    public static bool Has(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    /// <summary>문자열 인자. 없으면 "", 문자열이 아니면 오류</summary>
    public static string Text(JsonElement a, string name)
    {
        if (!Has(a, name)) return "";
        var v = a.GetProperty(name);
        return v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : throw new McpToolException($"{name} 은(는) 문자열이어야 합니다 (숫자로 된 이름도 따옴표로 감싸세요).");
    }

    /// <summary>켬/끔 인자. 없으면 null, true/false 가 아니면("true" 문자열 포함) 오류</summary>
    public static bool? Bool(JsonElement a, string name)
    {
        if (!Has(a, name)) return null;
        var v = a.GetProperty(name);
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : throw new McpToolException($"{name} 은(는) true 또는 false 여야 합니다 (따옴표 없이).");
    }

    /// <summary>켬/끔 인자 (없으면 false)</summary>
    public static bool Flag(JsonElement a, string name) => Bool(a, name) == true;

    /// <summary>문자열 하나 또는 문자열 배열 (빈 문자열은 뺌). 문자열이 아닌 항목은 조용히 빼지 않고 오류 — 대상 일부만 처리되지 않게</summary>
    public static List<string> List(JsonElement a, string name) => RawList(a, name).Where(x => x.Trim().Length > 0).ToList();

    /// <summary>List 와 같지만 공백만 있는 항목은 남긴다 (kubectl 인자처럼 공백에 뜻이 있을 수 있는 목록)</summary>
    public static List<string> RawList(JsonElement a, string name)
    {
        if (!Has(a, name)) return new();
        var v = a.GetProperty(name);
        var items = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : new List<JsonElement> { v };
        if (items.Any(x => x.ValueKind != JsonValueKind.String))
            throw new McpToolException($"{name} 은(는) 문자열 배열이어야 합니다 (숫자로 된 이름도 따옴표로 감싸세요).");
        return items.Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
    }
}
