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

    private static readonly char[] PsWildcardMetaChars = { '*', '?', '[', ']', '`' };

    /// <summary>속성 이름 안에 이게 들어 있으면 비밀(프로세스 환경 변수 · 암호 · 토큰 · IIS 앱 풀 계정 …)을 펼칠 수 있어 거부. key 는 KeyName 등에 흔해 제외 (apikey · accesskey · secretkey 만)</summary>
    private static readonly string[] PsSecretPropParts =
    {
        "startinfo", "environment", "password", "secret", "token", "credential", "privatekey", "connectionstring",
        "apikey", "accesskey", "secretkey", "processmodel", "virtualdirector",
        "scriptcontents", "scriptblock", "definition",   // Get-Command 로 가져온 스크립트(.ps1)·함수의 본문 (ExternalScript.ScriptContents · FunctionInfo.ScriptBlock · Definition)
        "exportedfunctions", "exportedcommands", "exportedworkflows", "exportedvariables", "nestedmodules", "requiredmodules", "onremove", "sessionstate", "privatedata",
    };

    /// <summary>
    /// 뒤에서 낱개 '*' (Format-List * · Select-Object *) 로 모든 속성을 펼치면 안 되는 첫 구간 cmdlet:
    /// Get-Process(StartInfo 환경 변수) · Get-Command(스크립트 본문) · Get-Website/Get-IISSite/Get-WebApplication(앱 풀 계정 · 가상 디렉터리) · Get-Item(공급자 항목 — 파일이 아닌 저장소일 수도 있음)
    /// </summary>
    private static readonly HashSet<string> PsStarUnsafeSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-Process", "Get-Command", "Get-Module", "Get-Website", "Get-IISSite", "Get-WebApplication", "Get-Item",
    };

    /// <summary>1단계 속성만 직렬화·출력해도 비밀(ScriptContents · Definition · 앱 풀 계정 · 공급자 항목)을 노출할 수 있는 원본 cmdlet</summary>
    private static readonly HashSet<string> PsDepth1UnsafeSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-Command", "Get-Module", "Get-Website", "Get-IISSite", "Get-WebApplication", "Get-Item",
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
            if (k > 0 && cmdlet is "ConvertTo-Json" or "ConvertTo-Xml" && !PsConvertDeepOk(pipeline, cmdlets, k, args, out reason)) return false;
            if (k > 0 && src != null && PsDepth1UnsafeSources.Contains(src) && !PsProjectedBefore(pipeline, cmdlets, k))
            {
                if (cmdlet is "ConvertTo-Xml" or "ConvertTo-Csv")
                { reason = $"{src} 결과를 속성 지정 없이 {cmdlet} 로 직렬화할 수 없음"; return false; }
                if (cmdlet is "Format-List" or "ConvertTo-Html" && !PsExplicitSinkPropsOk(cmdlet, args))
                { reason = $"{src} 뒤의 {cmdlet} 은 와일드카드 없는 속성 이름을 명시해야 함"; return false; }
            }
        }
        return true;
    }

    /// <summary>Format-List · ConvertTo-Html 에 와일드카드 없는 명시적 속성 이름이 하나 이상 주어졌는가</summary>
    private static bool PsExplicitSinkPropsOk(string cmdlet, List<PsTok> args)
    {
        var isHtml = cmdlet.Equals("ConvertTo-Html", StringComparison.OrdinalIgnoreCase);
        var valueParams = isHtml
            ? new[] { "property", "body", "head", "title", "as", "cssuri", "cu", "postcontent", "precontent", "erroraction", "warningaction", "informationaction", "ea", "wa", "infa" }
            : new[] { "property", "groupby", "expand", "erroraction", "warningaction", "informationaction", "ea", "wa", "infa" };
        var switchParams = isHtml
            ? new[] { "fragment", "verbose", "debug", "vb", "db" }
            : new[] { "showerror", "displayerror", "force", "verbose", "debug", "vb", "db" };
        var rejectedParams = isHtml
            ? new[] { "inputobject" }
            : new[] { "view", "inputobject" };
        var names = valueParams.Concat(switchParams).Concat(rejectedParams).ToArray();
        var valueSet = valueParams.ToHashSet(StringComparer.Ordinal);
        var switchSet = switchParams.ToHashSet(StringComparer.Ordinal);
        var props = 0;
        bool NameOk(PsTok t) => t.Kind is PsKind.Word or PsKind.Str && t.Text.Length > 0 && t.Text.IndexOfAny(PsWildcardMetaChars) < 0;
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            if (a.Kind == PsKind.Comma) continue;
            if (a.Kind is not (PsKind.Word or PsKind.Str)) return false;
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                var m = names.Contains(p) ? p : names.Where(n => n.StartsWith(p, StringComparison.Ordinal)).Take(2).ToList() is { Count: 1 } one ? one[0] : null;
                if (m == null || (!valueSet.Contains(m) && !switchSet.Contains(m))) return false;
                if (switchSet.Contains(m))
                {
                    if (a.Text.IndexOf(':') >= 0) return false;
                    continue;
                }
                var colon = a.Text.IndexOf(':');
                var attached = colon >= 0 && colon < a.Text.Length - 1;
                if (attached)
                {
                    if (m == "property") { if (!NameOk(new PsTok { Kind = PsKind.Str, Text = a.Text[(colon + 1)..] })) return false; props++; }
                }
                else
                {
                    if (k + 1 >= args.Count || args[k + 1].Kind is not (PsKind.Word or PsKind.Str)) return false;
                    var v = args[++k];
                    if (v.Kind == PsKind.Word && PsParamName(v.Text, out _)) return false;
                    if (m == "property") { if (!NameOk(v)) return false; props++; }
                }
                if (m == "property")
                {
                    while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma)
                    {
                        if (!NameOk(args[k + 2])) return false;
                        props++;
                        k += 2;
                    }
                }
                else
                {
                    while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma && args[k + 2].Kind is PsKind.Word or PsKind.Str)
                        k += 2;
                }
                continue;
            }
            if (!NameOk(a)) return false;
            props++;
        }
        return props > 0;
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
        // Get-Command · Get-Help 에 스크립트·배치 파일 경로를 주면 그 파일의 본문(ScriptContents · 주석 도움말)을 읽을 수 있다
        if (cmdlet is "Get-Command" or "Get-Help" && args.Any(PsPathLikeArg))
        { reason = $"{cmdlet} 에 경로 모양의 인자(\\ / : · .ps1 .psm1 .psd1 .bat .cmd)는 자동 승인하지 않음"; return false; }
        if (cmdlet is "Get-CimInstance" or "Get-WmiObject") return PsWmiOk(cmdlet, args, out reason);
        if (cmdlet is "Get-WinEvent" or "Get-EventLog") return PsEventLogOk(cmdlet, args, out reason);
        return true;
    }

    private static readonly Regex PsScriptExtRx = new(@"\.(?:ps1|psm1|psd1|bat|cmd)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>인자(또는 -이름:값 의 값)가 경로 모양인가 — \ / : 가 있거나 스크립트·배치 확장자(.ps1 .psm1 .psd1 .bat .cmd)가 들어 있음</summary>
    private static bool PsPathLikeArg(PsTok a)
    {
        if (a.Kind is not (PsKind.Word or PsKind.Str)) return false;
        var t = a.Text;
        if (a.Kind == PsKind.Word && t.StartsWith('-'))
        {
            var colon = t.IndexOf(':');
            if (colon < 0) return false;   // 값 없는 매개변수 이름
            t = t[(colon + 1)..];
        }
        return t.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || PsScriptExtRx.IsMatch(t);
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
                if (PsWmiSwitches.Contains(name))
                {
                    if (a.Text.IndexOf(':') >= 0) { reason = $"WMI 스위치 매개변수에 콜론 값({a.Text})"; return false; }
                    continue;
                }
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
    /// 이름에 powershell 이 있는 값은 어디에 있든 거부, 와일드카드로 그 로그를 고르지 못하게 -FilterXPath 값 밖의 * ? 도 거부, -FilterXml 거부.
    /// 또한 Get-WinEvent 는 명시적인 로그/공급자 선택(-LogName · -ListLog · -ProviderName · -ListProvider 또는 위치 로그 이름)이 있어야 하며,
    /// Get-EventLog 는 -LogName · 위치 로그 이름 · -List 중 하나가 있어야 한다.
    /// </summary>
    private static bool PsEventLogOk(string cmdlet, List<PsTok> args, out string reason)
    {
        reason = "";
        var hasLogSelection = false;
        var hasList = false;
        var isWinEvent = cmdlet.Equals("Get-WinEvent", StringComparison.OrdinalIgnoreCase);
        static bool IsPsEventLog(string s) => s.Replace("`", "", StringComparison.Ordinal).Contains("powershell", StringComparison.OrdinalIgnoreCase);
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            if (a.Kind is not (PsKind.Word or PsKind.Str)) continue;
            if (IsPsEventLog(a.Text)) { reason = "PowerShell 이벤트 로그(스크립트 블록 로그에 비밀이 흔함)"; return false; }
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                if (p.Length >= 7 && "filterxml".StartsWith(p, StringComparison.Ordinal)) { reason = "-FilterXml 은 자동 승인하지 않음"; return false; }
                var colon = a.Text.IndexOf(':');
                var hasInlineVal = colon >= 0 && colon < a.Text.Length - 1;
                if (p.Length >= 7 && "filterxpath".StartsWith(p, StringComparison.Ordinal))
                {
                    // XPath 의 * 는 질의 문법 — 값은 와일드카드 검사에서 뺀다 (값 안의 powershell 은 위에서 이미 봄)
                    if (!hasInlineVal && k + 1 < args.Count && (args[k + 1].Kind is PsKind.Word or PsKind.Str))
                    {
                        if (IsPsEventLog(args[k + 1].Text)) { reason = "PowerShell 이벤트 로그"; return false; }
                        k++;
                        if (k + 1 < args.Count && args[k + 1].Kind == PsKind.Comma) { reason = "-FilterXPath 에 배열 인자는 허용하지 않음"; return false; }
                    }
                    continue;
                }
                if (isWinEvent && (
                    "logname".StartsWith(p, StringComparison.Ordinal) ||
                    (p.Length >= 5 && "listlog".StartsWith(p, StringComparison.Ordinal)) ||
                    "providername".StartsWith(p, StringComparison.Ordinal) ||
                    (p.Length >= 5 && "listprovider".StartsWith(p, StringComparison.Ordinal))))
                {
                    var val = hasInlineVal ? a.Text[(colon + 1)..] : (k + 1 < args.Count && args[k + 1].Kind is PsKind.Word or PsKind.Str ? args[++k].Text : "");
                    if (IsPsEventLog(val)) { reason = "PowerShell 이벤트 로그(스크립트 블록 로그에 비밀이 흔함)"; return false; }
                    if (val.IndexOfAny(PsWildcardMetaChars) >= 0) { reason = "이벤트 로그 이름·공급자의 와일드카드"; return false; }
                    if (!string.IsNullOrWhiteSpace(val)) hasLogSelection = true;
                    continue;
                }
                if (!isWinEvent && "logname".StartsWith(p, StringComparison.Ordinal))
                {
                    var val = hasInlineVal ? a.Text[(colon + 1)..] : (k + 1 < args.Count && args[k + 1].Kind is PsKind.Word or PsKind.Str ? args[++k].Text : "");
                    if (IsPsEventLog(val)) { reason = "PowerShell 이벤트 로그(스크립트 블록 로그에 비밀이 흔함)"; return false; }
                    if (val.IndexOfAny(PsWildcardMetaChars) >= 0) { reason = "이벤트 로그 이름·공급자의 와일드카드"; return false; }
                    if (!string.IsNullOrWhiteSpace(val)) hasLogSelection = true;
                    continue;
                }
                if (!isWinEvent && "list".StartsWith(p, StringComparison.Ordinal))
                {
                    if (colon >= 0) { reason = $"Get-EventLog -List 스위치에 콜론 값({a.Text})"; return false; }
                    hasList = true;
                    continue;
                }
                // 다른 값 매개변수의 다음 인자를 위치 로그 이름으로 오인하지 않도록 소비한다
                if (!hasInlineVal && k + 1 < args.Count && args[k + 1].Kind is PsKind.Word or PsKind.Str &&
                    !(args[k + 1].Kind == PsKind.Word && PsParamName(args[k + 1].Text, out _)))
                {
                    var next = args[++k].Text;
                    if (IsPsEventLog(next)) { reason = "PowerShell 이벤트 로그(스크립트 블록 로그에 비밀이 흔함)"; return false; }
                    if (next.IndexOfAny(PsWildcardMetaChars) >= 0) { reason = "이벤트 로그 이름·공급자의 와일드카드"; return false; }
                }
                while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma && args[k + 2].Kind is PsKind.Word or PsKind.Str)
                {
                    k += 2;
                    var next = args[k].Text;
                    if (IsPsEventLog(next)) { reason = "PowerShell 이벤트 로그(스크립트 블록 로그에 비밀이 흔함)"; return false; }
                    if (next.IndexOfAny(PsWildcardMetaChars) >= 0) { reason = "이벤트 로그 이름·공급자의 와일드카드"; return false; }
                }
                continue;
            }
            if (a.Text.IndexOfAny(PsWildcardMetaChars) >= 0) { reason = "이벤트 로그 이름·공급자의 와일드카드"; return false; }
            if (!string.IsNullOrWhiteSpace(a.Text)) hasLogSelection = true;
        }
        if (isWinEvent && !hasLogSelection)
        {
            reason = "Get-WinEvent 는 -LogName · -ListLog · -ProviderName · -ListProvider 등 명시적인 대상 로그 지정이 필요함";
            return false;
        }
        if (!isWinEvent && !hasLogSelection && !hasList)
        {
            reason = "Get-EventLog 는 -LogName · 위치 로그 이름 · -List 지정이 필요함";
            return false;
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
            return PsPropNamesOk(names, src, wildcards: true, out reason);
        }
        if (!PsPropSinks.Contains(cmdlet)) return true;
        return PsPropNamesOk(PsPropNameTokens(args), src, wildcards: true, out reason);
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
            var low = PsSafePasswordPropRx.Replace(n.Replace("`", "", StringComparison.Ordinal).ToLowerInvariant(), "");
            var hit = PsSecretPropParts.FirstOrDefault(part => low.Contains(part, StringComparison.Ordinal));
            if (hit != null) { reason = $"비밀을 펼칠 수 있는 속성 이름({hit}): {n}"; return false; }
            if (!wildcards || n.IndexOfAny(PsWildcardMetaChars) < 0) continue;
            if (n != "*") { reason = $"속성 이름의 부분 와일드카드: {n}"; return false; }
            if (src != null && PsStarUnsafeSources.Contains(src)) { reason = $"{src} 의 모든 속성(*) 은 StartInfo(환경 변수)·스크립트 본문 등 비밀이 될 수 있는 속성까지 펼친다"; return false; }
        }
        return true;
    }

    // ---------------------------------------------------------------- ConvertTo-Json · ConvertTo-Xml (깊이 직렬화)

    /// <summary>
    /// ConvertTo-Json · ConvertTo-Xml 은 속성을 안쪽까지 직렬화한다 — Get-Process | ConvertTo-Json 은 속성 이름을 하나도 안 줘도 StartInfo.Environment(환경 변수 값)까지 낸다
    /// (PowerShell 5.1 실측: Json 은 -Depth 1 에서도 환경 변수 값이 나옴, Xml 은 -Depth 3 부터 나옴).
    /// 그래서 앞 구간이 Select-Object 로 속성 이름을 명시(와일드카드 없음)해 객체를 평평하게 만든 경우만 (-Depth 는 2 이하), 아니면 ConvertTo-Xml 의 -Depth 1 이하만 허용한다.
    /// ConvertTo-Csv · ConvertTo-Html 은 1단계 속성을 ToString 으로만 바꿔(실측: 환경 변수 값 안 나옴) 이 검사 대상이 아니다
    /// </summary>
    private static bool PsConvertDeepOk(List<List<PsTok>> pipeline, List<string?> cmdlets, int k, List<PsTok> args, out string reason)
    {
        reason = "";
        if (!PsDepthFind(args, out var depth)) { reason = "-Depth 값이 숫자가 아님"; return false; }
        if (PsProjectedBefore(pipeline, cmdlets, k))
        {
            if (depth > 2) { reason = "-Depth 는 2 이하의 숫자만"; return false; }
            return true;
        }
        if (cmdlets[k] == "ConvertTo-Json") { reason = "ConvertTo-Json 은 앞에 Select-Object 로 속성 이름을 명시해야 함 (Get-Process 는 -Depth 1 에서도 환경 변수 값이 나옴)"; return false; }
        if (depth == null || depth > 1) { reason = "ConvertTo-Xml 은 앞에 Select-Object 로 속성 이름을 명시하거나 -Depth 1 이하여야 함"; return false; }
        return true;
    }

    /// <summary>-Depth (접두 약어 포함) 값. 없으면 null. 값이 없거나 숫자가 아니면(자릿수 9 초과 포함) false</summary>
    private static bool PsDepthFind(List<PsTok> args, out int? depth)
    {
        depth = null;
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p) || !"depth".StartsWith(p, StringComparison.Ordinal)) continue;
            var colon = args[k].Text.IndexOf(':');
            string? val = colon >= 0 && colon < args[k].Text.Length - 1 ? args[k].Text[(colon + 1)..]
                : (k + 1 < args.Count && (args[k + 1].Kind is PsKind.Word or PsKind.Str)) ? args[k + 1].Text : null;
            if (val == null || !IntAtMost(val, 999_999_999)) return false;
            depth = Math.Max(depth ?? 0, int.Parse(val, System.Globalization.CultureInfo.InvariantCulture));
        }
        return true;
    }

    /// <summary>
    /// k 번째 구간으로 들어오는 객체가 "평평한가" — 바로 앞(거르기만 하는 Where-Object · Sort-Object · Get-Unique 는 건너뜀)이
    /// 속성 이름을 명시한 Select-Object 이거나, 평평한 결과를 내는 Measure-Object · Get-Member 면 true. 그 밖(원본 cmdlet · Group-Object · ForEach-Object …)은 false
    /// </summary>
    private static bool PsProjectedBefore(List<List<PsTok>> pipeline, List<string?> cmdlets, int k)
    {
        var projected = false;
        var wrappedRaw = false;
        for (var j = 1; j < k; j++)
        {
            var c = cmdlets[j];
            if (c == null) return false;
            if (c is "Where-Object" or "Sort-Object" or "Get-Unique") continue;
            if (c is "Measure-Object" or "Get-Member") { projected = true; wrappedRaw = false; continue; }
            if (c == "Group-Object") { if (!projected) wrappedRaw = true; projected = false; continue; }
            if (c != "Select-Object") return false;
            if (wrappedRaw || !PsSelectExplicit(pipeline[j].Where(t => t.Kind != PsKind.Redir).Skip(1).ToList())) return false;
            projected = true;
        }
        return projected;
    }

    /// <summary>Select-Object 가 속성 이름을 명시했는가: -Property · 위치 인자로 이름 하나 이상, 와일드카드(* ?) 없음, -ExpandProperty · -InputObject · 알 수 없거나 모호한 매개변수 없음</summary>
    private static bool PsSelectExplicit(List<PsTok> args)
    {
        var names = new[] { "property", "expandproperty", "excludeproperty", "first", "last", "skip", "skiplast", "index", "unique", "wait", "inputobject" };
        var props = 0;
        bool NameOk(PsTok t) => t.Kind is PsKind.Word or PsKind.Str && t.Text.Length > 0 && t.Text.IndexOfAny(PsWildcardMetaChars) < 0;
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            if (a.Kind == PsKind.Comma) continue;
            if (a.Kind is not (PsKind.Word or PsKind.Str)) return false;
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                var m = names.Contains(p) ? p : names.Where(n => n.StartsWith(p, StringComparison.Ordinal)).Take(2).ToList() is { Count: 1 } one ? one[0] : null;
                if (m == null || m is "expandproperty" or "inputobject") return false;
                if (m is "unique" or "wait")
                {
                    if (a.Text.IndexOf(':') >= 0) return false;
                    continue;
                }
                var colon = a.Text.IndexOf(':');
                var attached = colon >= 0 && colon < a.Text.Length - 1;
                if (attached)
                {
                    if (m == "property") { if (!NameOk(new PsTok { Kind = PsKind.Str, Text = a.Text[(colon + 1)..] })) return false; props++; }
                }
                else
                {
                    if (k + 1 >= args.Count || args[k + 1].Kind is not (PsKind.Word or PsKind.Str)) return false;
                    var v = args[++k];
                    if (v.Kind == PsKind.Word && PsParamName(v.Text, out _)) return false;
                    if (m == "property") { if (!NameOk(v)) return false; props++; }
                }
                if (m != "property")   // -ExcludeProperty a,b · -Index 1,2 : 쉼표로 이어진 값은 속성 이름으로 세지 않는다
                    while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;
                continue;
            }
            if (!NameOk(a)) return false;
            props++;
        }
        return props > 0;
    }
}
