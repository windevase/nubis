// PowerShell: 객체 안에 비밀(스크립트 본문 · IIS 연결 비밀번호)이 든 원본은 속성 이름을 명시한 조회만 자동 승인
using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // '*' 를 적지 않아도 모든 속성을 내는 도구가 있다: ConvertTo-Csv · Html · Xml, 정해진 보기가 없는 객체의 Format-List, Get-Member(NoteProperty 값).
    // Get-Command 의 결과에는 스크립트 · 함수 본문(ScriptContents · Definition)이, IIS 사이트에는 "다음 계정으로 연결" 비밀번호가 들어 있다.
    // 막을 속성을 나열하면 Module → Definition, Collection → virtualDirectory → password 처럼 돌아가는 길이 남으므로, 아래 원본은 아는 속성 이름만 받는다.

    /// <summary>Get-Command · Get-Module 뒤에서 읽어도 되는 속성 (모듈 ↔ 명령으로 서로 건너가므로 한 목록)</summary>
    private static readonly HashSet<string> PsCommandProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "CommandType", "Version", "Source", "ModuleName", "Path", "Extension", "Visibility", "DisplayName", "HelpUri", "HelpFile", "Verb", "Noun", "DLL",
        "ImplementingType", "DefaultParameterSet", "ParameterSets", "Parameters", "OutputType", "Options", "RemotingCapability", "PSSnapIn", "FileVersionInfo",
        "ResolvedCommand", "ReferencedCommand", "Module",
        "ModuleType", "ModuleBase", "RootModule", "Guid", "Author", "CompanyName", "Copyright", "Description", "Prefix", "Tags", "ProjectUri", "LicenseUri",
        "PowerShellVersion", "ClrVersion", "DotNetFrameworkVersion", "CompatiblePSEditions", "HelpInfoUri", "NestedModules", "RequiredModules",
        "ExportedCommands", "ExportedFunctions", "ExportedCmdlets", "ExportedAliases", "ExportedVariables",
        "Count", "Length", "Group", "Keys", "Values",
    };

    /// <summary>Get-Website · Get-IISSite 뒤에서 읽어도 되는 속성. Collection 은 bindings 바로 뒤에서만 (사이트의 Collection 은 응용 프로그램 → 가상 폴더의 비밀번호로 이어진다)</summary>
    private static readonly HashSet<string> PsIisProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "Id", "State", "PhysicalPath", "ApplicationPool", "ServerAutoStart", "EnabledProtocols", "Limits", "LogFile",
        "Bindings", "Protocol", "BindingInformation", "SslFlags", "CertificateHash", "CertificateStoreName", "Host", "EndPoint",
        "Count", "Length", "Group", "Values",
    };

    private static readonly Dictionary<string, HashSet<string>> PsNamedPropSources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Get-Command"] = PsCommandProps, ["Get-Module"] = PsCommandProps,
        ["Get-Website"] = PsIisProps, ["Get-IISSite"] = PsIisProps,
    };

    /// <summary>
    /// 값이 다시 객체인 속성: 표 · 목록 · Csv 에서는 이름만 나오지만 ConvertTo-Json · ConvertTo-Xml 은 안쪽까지 직렬화한다
    /// (실측: Get-Command 함수 | Select-Object Module | ConvertTo-Json 에 모듈 본문이 나온다)
    /// </summary>
    private static readonly HashSet<string> PsNestedProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Module", "ResolvedCommand", "ReferencedCommand", "Parameters", "ParameterSets", "NestedModules", "RequiredModules",
        "ExportedCommands", "ExportedFunctions", "ExportedCmdlets", "ExportedAliases", "ExportedVariables", "Group", "Values", "Bindings", "Limits", "LogFile",
    };

    private static readonly string[] PsFormatListParams = { "property", "groupby", "view", "showerror", "displayerror", "force", "expand", "inputobject" };

    /// <summary>
    /// 첫 구간이 PsNamedPropSources 일 때 | 뒤 k 번째 구간 검사. names 는 PsSinkPropsOk 가 뽑은 속성 이름 자리의 낱말, chains 는 블록 안의 $_ 뒤 속성 연쇄(a.b)
    /// </summary>
    private static bool PsNamedPropsOk(List<List<PsTok>> pipeline, List<string?> cmdlets, int k, List<PsTok> args, out string reason)
    {
        reason = "";
        var src = cmdlets[0];
        if (src == null || !PsNamedPropSources.TryGetValue(src, out var allowed)) return true;
        var cmdlet = cmdlets[k]!;
        if (cmdlet.StartsWith("ConvertTo-", StringComparison.Ordinal))
        {
            // 앞에서 속성을 골라 새 객체로 만든 경우만. 이름은 그 Select-Object 구간에서 이미 보았다
            if (!PsProjectedBefore(pipeline, cmdlets, k)) { reason = $"{src} 의 결과를 {cmdlet} 로 통째로 펼침 — 앞에 Select-Object 로 속성 이름을 명시해야 함"; return false; }
            if (cmdlet is "ConvertTo-Json" or "ConvertTo-Xml" && pipeline.Take(k).Skip(1).Any(s => PsPropNameTokens(s).Any(PsNestedProps.Contains)))
            { reason = $"{cmdlet} 은 안쪽 객체까지 펼친다 (Module · Group · Bindings …)"; return false; }
            return true;
        }
        if (cmdlet == "Get-Member" && allowed == PsIisProps) { reason = $"{src} | Get-Member 는 속성 값까지 보여 준다"; return false; }
        if (cmdlet == "Format-List" && !PsFormatNamed(args) && !PsProjectedBefore(pipeline, cmdlets, k) && !PsModuleView(src, cmdlets, k))
        { reason = $"{src} | Format-List 는 속성 이름을 명시해야 함 (이름이 없으면 모든 속성이 나온다)"; return false; }
        if (cmdlet == "Select-Object" && !PsSelectExplicit(args) && args.Any(a => a.Kind == PsKind.Word && PsParamName(a.Text, out var p) && p.Length >= 3 && "excludeproperty".StartsWith(p, StringComparison.Ordinal)))
        { reason = "-ExcludeProperty 만 쓴 Select-Object (PowerShell 7 은 나머지 속성을 모두 고른다)"; return false; }

        IEnumerable<string> names;
        if (args.Any(a => a.Kind == PsKind.Block))
            names = args.Where(a => a.Kind == PsKind.Block).SelectMany(b => b.Inner).Where(t => t.Kind == PsKind.Word && PsBlockPropRx.IsMatch(t.Text))
                .Select(t => t.Text.IndexOf('.') is var dot and >= 0 ? t.Text[(dot + 1)..] : "").Where(n => n.Length > 0);
        else if (cmdlet == "Where-Object") names = PsWhereSimpleNames(args);
        else if (PsPropSinks.Contains(cmdlet)) names = PsPropNameTokens(args).Where(n => !n.All(char.IsAsciiDigit));   // -First 5 의 값
        else return true;
        foreach (var n in names)
        {
            var parts = n.Split('.');
            for (var i = 0; i < parts.Length; i++)
            {
                if (allowed.Contains(parts[i])) continue;
                if (allowed == PsIisProps && i > 0 && parts[i].Equals("Collection", StringComparison.OrdinalIgnoreCase) && parts[i - 1].Equals("Bindings", StringComparison.OrdinalIgnoreCase)) continue;
                reason = $"{src} 뒤에서 허용 목록에 없는 속성: {n}";
                return false;
            }
        }
        return true;
    }

    /// <summary>Get-Module 결과 그대로의 Format-List 는 정해진 보기(이름 · 경로 · 설명 · 내보낸 명령)만 낸다 (실측). 사이에서 다른 객체로 바뀔 수 있으면 아니다</summary>
    private static bool PsModuleView(string src, List<string?> cmdlets, int k) =>
        src.Equals("Get-Module", StringComparison.OrdinalIgnoreCase) && cmdlets.Take(k).Skip(1).All(c => c is "Where-Object" or "Sort-Object");

    /// <summary>Format-List 가 속성 이름을 명시했는가 (-Property 값 또는 위치 인자). -GroupBy · -View · -Expand 의 값은 속성 목록이 아니다. 모르는 매개변수가 있으면 false</summary>
    private static bool PsFormatNamed(List<PsTok> args)
    {
        var named = false;
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind == PsKind.Comma) continue;
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p)) { named = true; continue; }
            var m = PsFormatListParams.Where(n => n.StartsWith(p, StringComparison.Ordinal)).ToList();
            if (m.Count != 1 || m[0] == "inputobject") return false;
            if (m[0] is "force" or "showerror" or "displayerror") continue;
            var colon = args[k].Text.IndexOf(':');
            var attached = colon >= 0 && colon < args[k].Text.Length - 1;
            if (m[0] == "property") { named |= attached; continue; }   // 떨어진 값은 다음 낱말에서 센다
            if (!attached) k++;
            while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;   // 쉼표로 이어진 값도 속성 목록이 아니다
        }
        return named;
    }

    /// <summary>블록 없는 Where-Object 에서 속성 이름이 될 수 있는 낱말</summary>
    private static List<string> PsWhereSimpleNames(List<PsTok> args)
    {
        var names = new List<string>();
        // 단순 형태: 속성 이름은 -Property 값, 없으면 첫 위치 인자 (첫 낱말이 연산자면 어디든 올 수 있어 전부 본다)
        var words = args.Where(a => a.Kind is PsKind.Word or PsKind.Str).ToList();
        var hasProp = false;
        for (var k = 0; k < words.Count; k++)
        {
            if (words[k].Kind != PsKind.Word || !PsParamName(words[k].Text, out var p) || !"property".StartsWith(p, StringComparison.Ordinal)) continue;
            hasProp = true;
            var colon = words[k].Text.IndexOf(':');
            if (colon >= 0 && colon < words[k].Text.Length - 1) names.Add(words[k].Text[(colon + 1)..]);
            else if (k + 1 < words.Count) names.Add(words[k + 1].Text);
        }
        if (!hasProp && words.Count > 0)
        {
            if (words[0].Kind == PsKind.Word && words[0].Text.StartsWith('-')) names.AddRange(words.Select(w => w.Text));
            else names.Add(words[0].Text);
        }
        return names;
    }
}
