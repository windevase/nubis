// PowerShell 파이프라인 단위 검사 — 파일 객체 → Select-String · 속성 이름(Get-Process 의 StartInfo 등) · WMI 허용 목록 · 레지스트리·공급자 경로 · 이벤트 로그
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // 구간(PsCheckStage)별 검사는 "이 cmdlet 에 이 인자가 되는가" 만 본다. 여기서는 한 파이프라인 안의 구간끼리의 관계(첫 구간이 만드는 객체 · 뒤 구간이 읽는 속성)를 본다.
    // 모르면 거부 (= 승인 창).

    /// <summary>FileInfo 를 내는 첫 구간. Select-String 이 파이프로 FileInfo 를 받으면 그 파일의 내용을 읽는다</summary>
    private static readonly HashSet<string> PsFileObjectSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-ChildItem", "Get-Item", "Get-ItemProperty", "Resolve-Path",
    };

    /// <summary>레지스트리 드라이브 · 공급자 드라이브(IIS: · Variable: · Function: · WSMan:). 앞이 영숫자·_ 가 아닐 때의 `이름:` (따옴표 안 · -Path:HKLM:\x 포함)</summary>
    private static readonly Regex PsProviderDriveRx = new(@"(?<![A-Za-z0-9_])(?:hklm|hkcu|hkcr|hku|hkcc|iis|variable|function|wsman):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>속성 이름 안에 이게 들어 있으면 비밀(프로세스 환경 변수 · 암호 · 토큰 · IIS 앱 풀 계정 …)을 펼칠 수 있어 거부. key 는 KeyName 등에 흔해 제외 (apikey · accesskey · secretkey 만)</summary>
    private static readonly string[] PsSecretPropParts =
    {
        "startinfo", "environment", "password", "secret", "token", "credential", "privatekey", "connectionstring",
        "apikey", "accesskey", "secretkey", "processmodel", "virtualdirector",
    };

    /// <summary>password · privatekey 가 들어 있어도 비밀이 아닌 속성 이름 (Get-LocalUser 의 메타데이터 · 인증서 HasPrivateKey 는 개인키 존재 여부일 뿐)</summary>
    private static readonly Regex PsSafePasswordPropRx = new(
        @"password(?:lastset|expires|required|changeabledate|changeable|expired|neverexpires|age)|hasprivatekey",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>속성 이름을 인자로 받는 | 뒤 도구 (Where-Object · ForEach-Object 는 따로)</summary>
    private static readonly HashSet<string> PsPropSinks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Select-Object", "Sort-Object", "Group-Object", "Measure-Object", "Format-Table", "Format-List", "Format-Wide",
        "ConvertTo-Json", "ConvertTo-Csv", "ConvertTo-Html", "ConvertTo-Xml",
    };

    /// <summary>한 파이프라인 전체 검사 (구간별 검사 PsCheckStage 를 모두 통과한 뒤 부른다)</summary>
    private static bool PsPipelineOk(List<List<PsTok>> pipeline, out string reason)
    {
        reason = "";
        var cmdlets = pipeline.Select(PsStageCmdlet).ToList();
        var src = cmdlets[0];
        for (var k = 0; k < pipeline.Count; k++)
        {
            var cmdlet = cmdlets[k];
            if (cmdlet == null) continue;   // Windows 기본 명령 (다른 검사 담당)
            var args = pipeline[k].Where(t => t.Kind != PsKind.Redir).Skip(1).ToList();
            // 파일 객체를 Select-String 에 파이프하면 그 파일 내용을 검색한다 (Get-ChildItem C:\x\id_rsa | Select-String .)
            if (k > 0 && cmdlet == "Select-String" && src != null && PsFileObjectSources.Contains(src))
            { reason = $"파일 객체를 Select-String 으로 파이프하면 파일 내용을 읽는다 ({src})"; return false; }
            if (k == 0 && !PsSourceExtraOk(cmdlet, args, out reason)) return false;
            if (k > 0 && !PsSinkPropsOk(cmdlet, src, args, out reason)) return false;
        }
        return true;
    }

    /// <summary>구간의 cmdlet 정식 이름 (별칭 해석). cmdlet 이 아니면 null</summary>
    private static string? PsStageCmdlet(List<PsTok> stage)
    {
        var first = stage.FirstOrDefault(t => t.Kind != PsKind.Redir);
        return first is { Kind: PsKind.Word } ? PsResolve(first.Text) : null;
    }

    // ---------------------------------------------------------------- 첫 구간(데이터 원본)

    private static bool PsSourceExtraOk(string cmdlet, List<PsTok> args, out string reason)
    {
        reason = "";
        var texts = args.Where(a => a.Kind is PsKind.Word or PsKind.Str).Select(a => a.Text).ToList();
        if (cmdlet is "Write-Output" or "Write-Host") return true;   // 글자를 그대로 출력할 뿐
        // 공급자 한정 경로(Registry:: · Environment:: · FileSystem:: · Certificate:: · Variable:: …) 는 공급자 이름을 앞에 붙여 어느 저장소든 연다
        if (args.Any(a => a.Kind == PsKind.Str && a.Text.Contains("::", StringComparison.Ordinal)))
        { reason = "공급자 한정 경로(X::)"; return false; }
        // 레지스트리·IIS·변수·함수·WSMan 드라이브 (Test-Path 는 존재 확인만이라 허용)
        if (!cmdlet.Equals("Test-Path", StringComparison.OrdinalIgnoreCase) && texts.Any(t => PsProviderDriveRx.IsMatch(t)))
        { reason = "레지스트리·공급자 드라이브(HKLM: · HKCU: · IIS: · Variable: · Function: · WSMan:) 는 자동 승인하지 않음"; return false; }
        if (cmdlet is "Get-CimInstance" or "Get-WmiObject") return PsWmiOk(cmdlet, args, out reason);
        if (cmdlet is "Get-WinEvent" or "Get-EventLog") return PsEventLogOk(args, out reason);
        return true;
    }

    // ---------------------------------------------------------------- WMI/CIM 허용 목록

    private static readonly HashSet<string> PsWmiClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Win32_OperatingSystem", "Win32_ComputerSystem", "Win32_ComputerSystemProduct", "Win32_Processor", "Win32_BIOS", "Win32_BaseBoard",
        "Win32_PhysicalMemory", "Win32_LogicalDisk", "Win32_DiskDrive", "Win32_DiskPartition", "Win32_Volume", "Win32_NetworkAdapter",
        "Win32_NetworkAdapterConfiguration", "Win32_Service", "Win32_Process", "Win32_QuickFixEngineering", "Win32_TimeZone", "Win32_LocalTime",
        "Win32_UTCTime", "Win32_PageFileUsage", "Win32_VideoController", "Win32_Share", "Win32_StartupCommand",
    };

    private static readonly string[] PsWmiClassPrefixes = { "Win32_PerfFormattedData_", "Win32_PerfRawData_" };

    private static bool PsWmiClassAllowed(string c)
    {
        if (!Regex.IsMatch(c, @"^[A-Za-z][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)) return false;
        if (PsWmiClasses.Contains(c)) return true;
        return PsWmiClassPrefixes.Any(p => c.Length > p.Length && c.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>WQL: select (* | 열 목록) from 클래스 [where 조건]. JOIN · ASSOCIATORS · REFERENCES · WITHIN · GROUP 등은 거부</summary>
    private static readonly Regex PsWqlRx = new(
        @"^\s*select\s+(?:\*|[A-Za-z_][A-Za-z0-9_]*(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*)*)\s+from\s+([A-Za-z][A-Za-z0-9_]*)(?:\s+where\s+([^*?;]*))?\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PsWqlBadWordRx = new(@"\b(?:associators|references|join|within|group|having|isa|union)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] PsWmiCimParams =
        { "classname", "class", "query", "namespace", "filter", "property", "keyonly", "shallow", "erroraction", "warningaction", "informationaction", "verbose", "debug", "ea", "wa", "infa", "vb", "db" };
    private static readonly string[] PsWmiWmiParams =
        { "class", "query", "namespace", "filter", "property", "amended", "directread", "erroraction", "warningaction", "informationaction", "verbose", "debug", "ea", "wa", "infa", "vb", "db" };
    private static readonly HashSet<string> PsWmiSwitches = new(StringComparer.Ordinal) { "keyonly", "shallow", "amended", "directread", "verbose", "debug", "vb", "db" };

    /// <summary>접두 약어를 정식 이름으로. 정확히 하나로 정해지지 않으면 null (-Class · -ClassName 은 같은 매개변수)</summary>
    private static string? PsWmiResolveParam(string p, string[] names)
    {
        if (names.Contains(p)) return p == "classname" ? "class" : p;
        var m = names.Where(n => n.StartsWith(p, StringComparison.Ordinal)).Select(n => n == "classname" ? "class" : n).Distinct().ToList();
        return m.Count == 1 ? m[0] : null;
    }

    /// <summary>
    /// Get-CimInstance · Get-WmiObject: 클래스는 허용 목록(PsWmiClasses · 성능 카운터 접두)만, -Query 는 위 WQL 형태만(클래스 추출), -Namespace 는 root\cimv2 만.
    /// 알 수 없는 매개변수는 거부 (-List · -EnableAllPrivileges · -QueryDialect …)
    /// </summary>
    private static bool PsWmiOk(string cmdlet, List<PsTok> args, out string reason)
    {
        reason = "";
        var names = cmdlet.Equals("Get-CimInstance", StringComparison.OrdinalIgnoreCase) ? PsWmiCimParams : PsWmiWmiParams;
        string? cls = null, query = null, ns = null;
        var positional = 0;
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            string? name = null;
            var values = new List<PsTok>();
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                name = PsWmiResolveParam(p, names);
                if (name == null) { reason = $"알 수 없거나 모호한 WMI 매개변수 {a.Text}"; return false; }
                if (PsWmiSwitches.Contains(name)) continue;
                var colon = a.Text.IndexOf(':');
                if (colon >= 0 && colon < a.Text.Length - 1) values.Add(new PsTok { Kind = PsKind.Str, Text = a.Text[(colon + 1)..] });
                else
                {
                    if (k + 1 >= args.Count || args[k + 1].Kind is not (PsKind.Word or PsKind.Str) || (args[k + 1].Kind == PsKind.Word && args[k + 1].Text.StartsWith('-') && PsParamName(args[k + 1].Text, out _)))
                    { reason = $"WMI 매개변수 {a.Text} 에 값이 없음"; return false; }
                    values.Add(args[++k]);
                }
            }
            else if (a.Kind is PsKind.Word or PsKind.Str)
            {
                if (++positional > 1) { reason = "WMI 위치 인자가 둘 이상"; return false; }
                name = "class";
                values.Add(a);
            }
            else { reason = "WMI 인자 형태"; return false; }

            // 쉼표로 이어진 값 (-Property Caption,Version)
            var chained = false;
            while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma && (args[k + 2].Kind is PsKind.Word or PsKind.Str))
            { values.Add(args[k + 2]); k += 2; chained = true; }
            if (k + 1 < args.Count && args[k + 1].Kind == PsKind.Comma) { reason = "WMI 인자의 쉼표 위치"; return false; }

            switch (name)
            {
                case "class":
                    if (cls != null || query != null || chained) { reason = "WMI 클래스 지정이 둘 이상"; return false; }
                    cls = values[0].Text;
                    break;
                case "query":
                    if (query != null || cls != null || chained) { reason = "WMI 질의 지정이 둘 이상"; return false; }
                    query = values[0].Text;
                    break;
                case "namespace":
                    if (ns != null || chained) { reason = "WMI 네임스페이스 지정이 둘 이상"; return false; }
                    ns = values[0].Text;
                    break;
                // filter · property · 공통 매개변수 값: 클래스를 바꾸지 못한다
            }
        }
        if (ns != null && !ns.Replace('/', '\\').Trim('\\').Equals("root\\cimv2", StringComparison.OrdinalIgnoreCase))
        { reason = $"WMI 네임스페이스는 root\\cimv2 만: {ns}"; return false; }
        if (cls == null && query == null) { reason = "WMI 클래스가 없음"; return false; }
        if (query != null)
        {
            var m = PsWqlRx.Match(query);
            if (!m.Success) { reason = "허용되지 않는 WQL 형태"; return false; }
            if (m.Groups[2].Success && PsWqlBadWordRx.IsMatch(m.Groups[2].Value)) { reason = "WQL 조건의 허용되지 않는 키워드"; return false; }
            cls = m.Groups[1].Value;
        }
        if (!PsWmiClassAllowed(cls!)) { reason = $"허용 목록에 없는 WMI 클래스: {cls}"; return false; }
        return true;
    }

    // ---------------------------------------------------------------- 이벤트 로그

    /// <summary>
    /// Get-WinEvent · Get-EventLog: PowerShell 스크립트 블록 로그(Microsoft-Windows-PowerShell/Operational · Windows PowerShell · PowerShellCore/Operational) 는 비밀이 흔해 거부.
    /// 이름에 powershell 이 있는 값은 어디에 있든 거부, 와일드카드로 그 로그를 고르지 못하게 -FilterXPath 값 밖의 * ? 도 거부, -FilterXml 거부
    /// </summary>
    private static bool PsEventLogOk(List<PsTok> args, out string reason)
    {
        reason = "";
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            if (a.Kind is not (PsKind.Word or PsKind.Str)) continue;
            if (a.Text.Contains("powershell", StringComparison.OrdinalIgnoreCase)) { reason = "PowerShell 이벤트 로그(스크립트 블록 로그에 비밀이 흔함)"; return false; }
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                if (p.Length >= 7 && "filterxml".StartsWith(p, StringComparison.Ordinal)) { reason = "-FilterXml 은 자동 승인하지 않음"; return false; }
                if (p.Length >= 7 && "filterxpath".StartsWith(p, StringComparison.Ordinal))
                {
                    // XPath 의 * 는 질의 문법 — 값은 와일드카드 검사에서 뺀다 (값 안의 powershell 은 위에서 이미 봄)
                    var colon = a.Text.IndexOf(':');
                    if (!(colon >= 0 && colon < a.Text.Length - 1) && k + 1 < args.Count && (args[k + 1].Kind is PsKind.Word or PsKind.Str))
                    {
                        if (args[k + 1].Text.Contains("powershell", StringComparison.OrdinalIgnoreCase)) { reason = "PowerShell 이벤트 로그"; return false; }
                        k++;
                    }
                    continue;
                }
            }
            if (a.Text.IndexOfAny(new[] { '*', '?' }) >= 0) { reason = "이벤트 로그 이름·공급자의 와일드카드"; return false; }
        }
        return true;
    }

    // ---------------------------------------------------------------- | 뒤 구간: 속성 이름

    private static bool PsSinkPropsOk(string cmdlet, string? src, List<PsTok> args, out string reason)
    {
        reason = "";
        if (cmdlet.Equals("ForEach-Object", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Where-Object", StringComparison.OrdinalIgnoreCase))
        {
            var names = new List<string>();
            foreach (var b in args.Where(a => a.Kind == PsKind.Block))
                foreach (var w in b.Inner.Where(t => t.Kind == PsKind.Word && PsBlockPropRx.IsMatch(t.Text)))
                    names.AddRange(w.Text.Split('.').Skip(1));
            if (cmdlet.Equals("Where-Object", StringComparison.OrdinalIgnoreCase) && !args.Any(a => a.Kind == PsKind.Block))
            {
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
            }
            return PsPropNamesOk(names, src, wildcards: false, out reason);
        }
        if (!PsPropSinks.Contains(cmdlet)) return true;
        if (!PsPropNamesOk(PsPropNameTokens(args), src, wildcards: true, out reason)) return false;
        if ((cmdlet is "ConvertTo-Json" or "ConvertTo-Xml") && !PsDepthOk(args, out reason)) return false;
        return true;
    }

    /// <summary>인자 중 속성 이름이 될 수 있는 낱말들 (-이름 낱말은 제외, -Property:값 의 값은 포함)</summary>
    private static List<string> PsPropNameTokens(List<PsTok> args)
    {
        var list = new List<string>();
        foreach (var a in args)
        {
            if (a.Kind is not (PsKind.Word or PsKind.Str)) continue;
            if (a.Kind == PsKind.Word && a.Text.StartsWith('-'))
            {
                var colon = a.Text.IndexOf(':');
                if (colon >= 0 && colon < a.Text.Length - 1) list.Add(a.Text[(colon + 1)..]);
                continue;
            }
            list.Add(a.Text);
        }
        return list;
    }

    /// <summary>속성 이름들이 비밀을 펼치지 않는가. wildcards 면 부분 와일드카드(Start*)는 거부, 낱개 * 는 Get-Process 뒤에서만 거부</summary>
    private static bool PsPropNamesOk(List<string> names, string? src, bool wildcards, out string reason)
    {
        reason = "";
        foreach (var n in names)
        {
            var low = PsSafePasswordPropRx.Replace(n.ToLowerInvariant(), "");
            var hit = PsSecretPropParts.FirstOrDefault(part => low.Contains(part, StringComparison.Ordinal));
            if (hit != null) { reason = $"비밀을 펼칠 수 있는 속성 이름({hit}): {n}"; return false; }
            if (!wildcards || n.IndexOfAny(new[] { '*', '?' }) < 0) continue;
            if (n != "*") { reason = $"속성 이름의 부분 와일드카드: {n}"; return false; }
            if (string.Equals(src, "Get-Process", StringComparison.OrdinalIgnoreCase)) { reason = "Get-Process 의 모든 속성(*) 은 StartInfo(환경 변수)까지 펼친다"; return false; }
        }
        return true;
    }

    /// <summary>ConvertTo-Json · ConvertTo-Xml 의 -Depth (접두 약어 포함)는 2 이하의 숫자만. 깊게 들어가면 StartInfo.EnvironmentVariables 같은 안쪽 속성까지 직렬화된다</summary>
    private static bool PsDepthOk(List<PsTok> args, out string reason)
    {
        reason = "";
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p) || !"depth".StartsWith(p, StringComparison.Ordinal)) continue;
            var colon = args[k].Text.IndexOf(':');
            string? val = colon >= 0 && colon < args[k].Text.Length - 1 ? args[k].Text[(colon + 1)..]
                : (k + 1 < args.Count && (args[k + 1].Kind is PsKind.Word or PsKind.Str)) ? args[k + 1].Text : null;
            if (val == null || !IntAtMost(val, 2)) { reason = "-Depth 는 2 이하의 숫자만"; return false; }
        }
        return true;
    }
}
