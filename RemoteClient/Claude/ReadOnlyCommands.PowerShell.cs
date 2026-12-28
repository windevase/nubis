// PowerShell 제한 문법 판정 — 허용 cmdlet 표·인자 검사
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ PowerShell

    // PowerShell 은 "아는 문법만" 자동 승인한다. 이 판별기는 PowerShell 을 해석하지 않고, 아래 제한 문법에 정확히 맞는 명령만 통과시킨다:
    //   명령 = 문장들을 ; 또는 줄바꿈으로 이은 것. 문장 = 구간들을 | 로 이은 파이프라인 하나 (문장끼리는 데이터를 주고받지 않는다 — 변수가 없다)
    //   첫 구간  = 데이터 원본 cmdlet(PsSources) 또는 Windows 기본 명령 + 인자
    //   | 뒤 구간 = 파이프라인 도구(PsSinks)만 (또는 findstr · find). 데이터 원본·ConvertFrom-* 는 | 뒤에 올 수 없다(파이프 속성 바인딩으로 -ComputerName 등을 채우는 길 차단)
    //   인자 = 맨글자 낱말 · 따옴표 문자열 리터럴($ · 백틱 없는 것) · 쉼표 목록 · -매개변수[:값] 만.
    //   $ ( ) [ ] @ 백틱 & < 과 > 리디렉션(2>$null · >$null · 2>&1 만 예외) 은 어디에도 쓸 수 없다. { } 는 Where-Object · ForEach-Object 의 블록 하나뿐이고,
    //   블록 안은 $_ / $PSItem 의 속성 읽기(.이름 연쇄) · 리터럴 · 비교·논리 연산자만 (메서드 호출 · 괄호 · 중괄호 · 대입 없음).
    // 이 밖의 것은 전부 거부 (= 승인 창). 새 문법을 넓힐 때는 반례 테스트(Audit8PsGrammarTests)를 먼저 추가한다.

    /// <summary>
    /// 첫 구간(데이터 원본)으로 자동 승인하는 cmdlet 허용 목록 (아는 로컬 조회용만). 목록에 없는 cmdlet 은 동사가 Get·Test 여도 자동 승인하지 않는다 —
    /// Get-ClusterLog · Get-SDDCDiagnosticInfo 처럼 인자 없이 파일을 쓰거나 Get-ADDomain 처럼 원격 서버로 인증을 보내는 이름이 계속 있어
    /// 동사 단위 허용 + 이름·매개변수 차단은 새는 곳을 막을 수 없었다.
    /// Test-NetConnection · Test-Connection 은 외부로 트래픽을 보내므로 빼고, ConvertFrom-*(Json · Csv · StringData · Yaml …)는 | 뒤로 오면 파이프 속성 바인딩이 되므로 뺐다
    /// </summary>
    private static readonly HashSet<string> PsSources = new(StringComparer.OrdinalIgnoreCase)
    {
        // 프로세스·서비스·파일·레지스트리
        "Get-Process", "Get-Service", "Get-ChildItem", "Get-Content", "Get-Item", "Get-ItemProperty", "Get-ItemPropertyValue",
        "Get-Location", "Get-PSDrive", "Get-Acl", "Get-FileHash", "Get-AuthenticodeSignature",
        "Test-Path", "Resolve-Path", "Set-Location",
        // 시스템 정보
        "Get-Date", "Get-Uptime", "Get-TimeZone", "Get-Culture", "Get-Host", "Get-ComputerInfo", "Get-HotFix", "Get-CimInstance", "Get-WmiObject",
        "Get-EventLog", "Get-WinEvent", "Get-Counter", "Get-Command", "Get-Help", "Get-Module",
        "Get-ScheduledTask", "Get-ScheduledTaskInfo", "Get-WindowsFeature",
        // 디스크·네트워크
        "Get-Volume", "Get-Disk", "Get-Partition", "Get-PhysicalDisk",
        "Get-NetIPAddress", "Get-NetIPConfiguration", "Get-NetIPInterface", "Get-NetAdapter", "Get-NetAdapterStatistics", "Get-NetRoute",
        "Get-NetTCPConnection", "Get-NetUDPEndpoint", "Get-NetNeighbor", "Get-NetFirewallRule", "Get-NetFirewallProfile",
        "Get-DnsClientServerAddress", "Get-DnsClientCache", "Resolve-DnsName", "Get-SmbShare", "Get-SmbSession",
        // 보안 상태
        "Get-ExecutionPolicy", "Get-MpComputerStatus",
        // 계정
        "Get-LocalUser", "Get-LocalGroup", "Get-LocalGroupMember",
        // IIS
        "Get-Website", "Get-IISSite", "Get-WebBinding",
        // 출력
        "Write-Output", "Write-Host",
    };

    /// <summary>
    /// | 뒤에 올 수 있는 파이프라인 도구. 파일·경로를 받거나 데이터를 만들어 내는 cmdlet 은 없다.
    /// (Get-Member · Out-Host 는 입력을 보여 주기만 해 허용)
    /// </summary>
    private static readonly HashSet<string> PsSinks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Select-Object", "Where-Object", "ForEach-Object", "Sort-Object", "Measure-Object", "Group-Object", "Select-String", "Get-Unique", "Get-Member",
        "Format-Table", "Format-List", "Format-Wide",
        "ConvertTo-Json", "ConvertTo-Csv", "ConvertTo-Html", "ConvertTo-Xml",
        "Out-String", "Out-Null", "Out-Host",
    };

    /// <summary>별칭 → cmdlet (별칭도 cmdlet 과 같은 규칙으로 본다)</summary>
    private static readonly Dictionary<string, string> PsAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dir"] = "Get-ChildItem", ["ls"] = "Get-ChildItem", ["gci"] = "Get-ChildItem",
        ["cat"] = "Get-Content", ["gc"] = "Get-Content", ["type"] = "Get-Content",
        ["ps"] = "Get-Process", ["gps"] = "Get-Process", ["gsv"] = "Get-Service",
        ["gwmi"] = "Get-WmiObject", ["gcim"] = "Get-CimInstance", ["gcm"] = "Get-Command",
        ["select"] = "Select-Object", ["where"] = "Where-Object", ["?"] = "Where-Object", ["sort"] = "Sort-Object",
        ["%"] = "ForEach-Object", ["foreach"] = "ForEach-Object", ["sls"] = "Select-String", ["gu"] = "Get-Unique", ["oh"] = "Out-Host",
        ["ft"] = "Format-Table", ["fl"] = "Format-List", ["fw"] = "Format-Wide",
        ["measure"] = "Measure-Object", ["group"] = "Group-Object",
        ["echo"] = "Write-Output", ["write"] = "Write-Output",
        ["gi"] = "Get-Item", ["gp"] = "Get-ItemProperty", ["gdr"] = "Get-PSDrive", ["gl"] = "Get-Location", ["pwd"] = "Get-Location",
        ["gm"] = "Get-Member", ["cd"] = "Set-Location", ["sl"] = "Set-Location",
    };

    private static readonly string[] PsCommonPathParams = { "path", "literalpath", "lp", "pspath", "filter", "include", "exclude" };

    /// <summary>
    /// 경로·파일 이름이 든 매개변수를 줘도 읽기만 하는 cmdlet 과 그때 허용하는 매개변수 (접두 약어도 허용).
    /// 이 표에 없는 cmdlet 에 path·file·directory·folder·destination·out 류 매개변수가 붙으면 파일을 쓰는 것일 수 있어 거부한다
    /// </summary>
    private static readonly Dictionary<string, string[]> PsReaderParams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Get-ChildItem"] = PsCommonPathParams.Concat(new[] { "directory", "file" }).ToArray(),
        ["Get-Content"] = PsCommonPathParams, ["Get-Item"] = PsCommonPathParams, ["Get-ItemProperty"] = PsCommonPathParams,
        ["Get-ItemPropertyValue"] = PsCommonPathParams, ["Resolve-Path"] = PsCommonPathParams, ["Set-Location"] = PsCommonPathParams,
        ["Get-Acl"] = PsCommonPathParams, ["Get-FileHash"] = PsCommonPathParams,
        ["Test-Path"] = PsCommonPathParams.Concat(new[] { "pathtype" }).ToArray(),
        ["Get-AuthenticodeSignature"] = PsCommonPathParams.Concat(new[] { "filepath" }).ToArray(),
        ["Get-PfxCertificate"] = PsCommonPathParams.Concat(new[] { "filepath" }).ToArray(),
        ["Get-Help"] = new[] { "path" },
        ["Get-Process"] = new[] { "fileversioninfo" },   // 프로세스 실행 파일의 버전 정보를 읽기만 한다
        ["Get-WinEvent"] = new[] { "filterxpath" },   // XPath 질의 문자열 (파일 경로 아님). -Path · -LiteralPath 로 evtx 파일을 읽는 것은 거부
        ["Get-NetRoute"] = new[] { "destinationprefix" },
        ["Get-ScheduledTask"] = new[] { "taskpath" }, ["Get-ScheduledTaskInfo"] = new[] { "taskpath" },
    };

    /// <summary>
    /// 원격 컴퓨터·서버·계정·정책 저장소를 지정하는 매개변수 (접두 약어 · 이어 붙인 이름 포함). 그 서버로 NTLM·LDAP 인증이 나간다.
    /// 밑줄로 시작하는 이름(-__Server 같은 WMI 숨은 매개변수)도 같이 막는다 (PsRemoteParam)
    /// </summary>
    private static readonly string[] PsRemoteParams =
    {
        "computername", "cimsession", "session", "pssession", "pscomputername", "pscredential", "cluster", "connectionbroker", "server", "domain",
        "domaincontroller", "authentication", "credential", "certificatethumbprint", "authority", "hostname", "vmhost", "uri",
        "ipaddress", "policystore", "gposession", "dotserver", "dohserver",
    };

    /// <summary>
    /// 이름 안에 이게 들어 있으면 원격 지정으로 본다 (-PSComputerName · -DotServer · -DohServer · -PSCredential 처럼 앞에 글자가 붙은 이름).
    /// 접두 비교만으로는 -DotServer 같은 이름을 놓친다. uri · domain 처럼 다른 낱말 안에 흔히 들어가는 것은 접두 비교(PsRemoteParams)만 쓴다
    /// </summary>
    private static readonly string[] PsRemoteContains =
    {
        "computer", "session", "server", "credential", "cimsession", "authentication", "authority", "thumbprint", "hostname", "vmhost",
        "policystore", "connectionbroker", "ipaddress", "resourceuri",   // resourceuri 는 -r (-Recurse) 와 겹치지 않게 접두가 아닌 포함으로만
    };

    /// <summary>-IPAddress 가 조회 조건(IP 로 거르기)일 뿐 원격 지정이 아닌 cmdlet</summary>
    private static readonly HashSet<string> PsIpAddressFilterCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-NetIPAddress", "Get-NetNeighbor", "Get-NetRoute",
    };

    /// <summary>cmdlet 매개변수 낱말(-로 시작)의 문법: 이름은 영문자로 시작하는 영숫자, 그 뒤는 끝 또는 :값. 순수 음수(-5)는 값. 그 밖(-Wait.\x.log · -a.b · -__Server · -a=b)은 거부</summary>
    private static readonly Regex PsParamGrammarRx = new(@"^-(?:[A-Za-z][A-Za-z0-9]*(?::.*)?|[0-9]+(?:\.[0-9]+)?)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>공통 매개변수 중 값을 변수에 담는 것 (-OutVariable 등, 별칭 ov/ev/wv/iv/pv/ob 포함) — 변수 대입이 생긴다</summary>
    private static readonly string[] PsCommonVarParams =
    {
        "outvariable", "errorvariable", "warningvariable", "informationvariable", "pipelinevariable", "outbuffer",
        "ov", "ev", "wv", "iv", "pv", "ob",
    };

    /// <summary>값을 파일·경로로 받거나 출력하는 매개변수의 이름 조각 (접두 약어는 아래에서 따로 본다)</summary>
    private static readonly string[] PsWriteNameParts = { "path", "file", "directory", "folder", "destination", "out", "export", "save" };

    /// <summary>접두 약어(-Dest · -Dir · -Pa · -O)가 위 매개변수가 될 수 있는 전체 이름</summary>
    private static readonly string[] PsWriteFullNames = { "path", "file", "directory", "folder", "destination", "output", "pspath", "lp" };

    /// <summary>끝나지 않고 기다리는 매개변수 (Get-Content -Wait · Get-Counter -Continuous). 접두 약어 포함.
    /// -Tail 은 마지막 N 줄을 읽고 끝나므로 허용 (-Wait 과 함께면 -Wait 으로 거부)</summary>
    private static readonly string[] PsWaitParams = { "wait", "continuous" };

    /// <summary>'SELECT * FROM 클래스 [WHERE ...]' — * 는 선택 열에만, WHERE 절에는 * ? 없음</summary>
    private static readonly System.Text.RegularExpressions.Regex WqlSelectStar = new(
        @"^\s*select\s+\*\s+from\s+[A-Za-z0-9_]+(\s+where\s+[^*?]*)?\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Where-Object 의 단순 형태(Where-Object 속성 -eq 값)에서 허용하는 매개변수 — 비교 연산자와 -Property · -Value 만</summary>
    private static readonly HashSet<string> PsWhereParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "eq", "ne", "gt", "ge", "lt", "le", "like", "notlike", "match", "notmatch", "contains", "notcontains", "in", "notin", "not", "property", "value",
    };

    /// <summary>Where-Object { } 블록 안에서 허용하는 연산자</summary>
    private static readonly HashSet<string> PsBlockOps = new(StringComparer.OrdinalIgnoreCase)
    {
        "-eq", "-ne", "-gt", "-ge", "-lt", "-le", "-like", "-notlike", "-match", "-notmatch", "-contains", "-notcontains", "-in", "-notin",
        "-and", "-or", "-not",
    };

    // 블록 안 낱말: $_ · $PSItem 의 속성 읽기 연쇄 / $true · $false · $null / 숫자 (KB·MB 접미사). \d · \w 는 유니코드 숫자·글자까지 맞아 [0-9] · [A-Za-z0-9_] 로 쓴다
    private static readonly Regex PsBlockPropRx = new(@"^\$(?:_|PSItem)(?:\.[A-Za-z_][A-Za-z0-9_]*)*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsBlockPropOnlyRx = new(@"^\$(?:_|PSItem)(?:\.[A-Za-z_][A-Za-z0-9_]*)+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PsBlockLiteralRx = new(@"^(?:\$(?:true|false|null)|[+-]?[0-9]+(?:\.[0-9]+)?(?:kb|mb|gb|tb|pb)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> WinNative = new(StringComparer.OrdinalIgnoreCase)
    {
        "ipconfig", "hostname", "whoami", "systeminfo", "netstat", "tasklist", "query", "quser", "qwinsta", "nslookup",
        "ping", "tracert", "route", "arp", "sc", "reg", "schtasks", "getmac", "driverquery", "w32tm",
        "bcdedit", "cmdkey", "klist", "findstr", "find", "where", "ver", "vol", "net", "manage-bde",
    };

    /// <summary>name 이 가리키는 허용 cmdlet 의 정식 이름 (별칭 포함). 없으면 null</summary>
    private static string? PsResolve(string name)
    {
        if (PsSources.TryGetValue(name, out var s)) return s;
        if (PsSinks.TryGetValue(name, out var k)) return k;
        return PsAliasMap.TryGetValue(name, out var a) ? a : null;
    }

    private static bool PsRemoteParam(string cmdlet, string p)
    {
        if (p == "cn" || p.StartsWith('_') || p.StartsWith("psc", StringComparison.Ordinal)) return true;
        var ipOk = PsIpAddressFilterCmdlets.Contains(cmdlet);   // 이 cmdlet 들의 -IPAddress 는 조회 조건
        if (PsRemoteParams.Any(b => !(ipOk && b == "ipaddress") && (b.StartsWith(p, StringComparison.Ordinal) || p.StartsWith(b, StringComparison.Ordinal)))) return true;
        return PsRemoteContains.Any(b => !(ipOk && b == "ipaddress") && p.Contains(b, StringComparison.Ordinal));
    }

    private static bool PsWriteParam(string p) =>
        PsWriteNameParts.Any(n => p.Contains(n, StringComparison.Ordinal)) || PsWriteFullNames.Any(n => n.StartsWith(p, StringComparison.Ordinal));

    private static bool PsReaderParam(string cmdlet, string p) =>
        PsReaderParams.TryGetValue(cmdlet, out var names) && names.Any(n => n.StartsWith(p, StringComparison.Ordinal));

    /// <summary>-이름 꼴의 낱말(숫자 -5 · 연산자 앞 - 단독은 아님)이면 매개변수 이름(소문자, :값 앞까지)을 돌려준다</summary>
    private static bool PsParamName(string word, out string name)
    {
        name = "";
        if (word.Length < 2 || word[0] != '-' || !(char.IsAsciiLetter(word[1]) || word[1] == '_')) return false;
        var colon = word.IndexOf(':');
        name = (colon < 0 ? word[1..] : word[1..colon]).ToLowerInvariant();
        return true;
    }

    // ---------------------------------------------------------------- PowerShell 낱말 분석

    private enum PsKind { Word, Str, Comma, Redir, Block }

    private sealed class PsTok
    {
        public PsKind Kind;
        public string Text = "";
        public List<PsTok> Inner = new();   // Block 의 안쪽 낱말
    }


    private static bool CheckPowerShell(string command, out string reason)
    {
        reason = "";
        // PowerShell 은 ‘ ’ ‚ ‛ “ ” „ 를 따옴표로, – — ― 를 '-' 로 받아들인다 → 이 판별기와 해석이 갈리므로 거부
        if (command.Any(c => c >= '‐' && c <= '‟')) { reason = "유니코드 따옴표·대시"; return false; }
        if (command.Contains("--%")) { reason = "인자 해석 중단(--%)"; return false; }
        // UNC 경로는 읽기만 해도 그 서버로 NTLM 인증을 보낸다. 문자열 안(작은따옴표 포함)이어도 거부
        if (HasUncPath(command)) { reason = "UNC 경로 (원격 서버로 NTLM 인증 전송)"; return false; }
        // 인증서 개인키(Cert: 드라이브의 PrivateKey 속성). HasPrivateKey(존재 여부)는 허용
        if (PsPrivateKeyRx.IsMatch(command)) { reason = "인증서 개인키(PrivateKey)"; return false; }
        if (!PsLex(command, out var statements, out reason)) return false;
        foreach (var pipeline in statements)
        {
            for (var k = 0; k < pipeline.Count; k++)
                if (!PsCheckStage(pipeline[k], k == 0, out reason)) return false;
            // 구간끼리의 관계 (파일 객체 → Select-String · 속성 이름 · WMI 허용 목록 · 레지스트리 · 이벤트 로그)
            if (!PsPipelineOk(pipeline, out reason)) return false;
        }
        return true;
    }

    /// <summary>한 파이프라인 구간. first 면 데이터 원본(또는 Windows 기본 명령), 아니면 파이프라인 도구</summary>
    private static bool PsCheckStage(List<PsTok> stage, bool first, out string reason)
    {
        reason = "";
        var toks = stage.Where(t => t.Kind != PsKind.Redir).ToList();
        if (toks.Count == 0 || toks[0].Kind != PsKind.Word) { reason = "명령 이름이 아님"; return false; }
        var name = toks[0].Text;
        if (name.Equals("sc", StringComparison.OrdinalIgnoreCase)) { reason = "PowerShell 5.1 의 sc 는 Set-Content 별칭 (sc.exe 로)"; return false; }
        var args = toks.Skip(1).ToList();
        var cmdlet = PsResolve(name);
        if (cmdlet != null)
        {
            if (first && !PsSources.Contains(cmdlet)) { reason = $"첫 구간에 올 수 없는 cmdlet(데이터 원본 아님): {name}"; return false; }
            if (!first && !PsSinks.Contains(cmdlet)) { reason = $"| 뒤에 올 수 없는 cmdlet(파이프라인 도구 아님): {name}"; return false; }
            if (!PsSecretArgsOk(cmdlet, args, first, out reason)) return false;
            return PsCmdletArgsOk(cmdlet, args, out reason);
        }

        var exe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (!WinNative.Contains(exe)) { reason = $"허용 목록에 없는 명령: {name}"; return false; }
        if (!first && !(exe.Equals("findstr", StringComparison.OrdinalIgnoreCase) || exe.Equals("find", StringComparison.OrdinalIgnoreCase)))
        { reason = $"| 뒤에 올 수 없는 명령: {name}"; return false; }
        // 기본 명령의 인자는 글자 그대로만 (쉼표 배열 · 스크립트 블록은 이 판별기가 인자 경계를 알 수 없다)
        if (args.Any(a => a.Kind is PsKind.Comma or PsKind.Block)) { reason = $"기본 명령에 배열·블록 인자: {name}"; return false; }
        var nativeArgs = args.Select(a => a.Text).ToList();
        if (nativeArgs.Any(x => x.Length == 0)) { reason = "빈 인자"; return false; }
        // -옵션=값 낱말은 렉서가 nslookup 용으로만 통과시킨다
        if (!exe.Equals("nslookup", StringComparison.OrdinalIgnoreCase) && args.Any(a => a.Kind == PsKind.Word && PsOptEqValueRx.IsMatch(a.Text)))
        { reason = $"= 가 든 옵션: {name}"; return false; }
        // 인자 안의 큰따옴표: PowerShell 5.1 은 " 가 든 인자를 이스케이프 없이 통째로 감싸 넘겨, 받는 프로그램이 여러 인자로 나눈다
        // (net user 'bob" "pw" "/add' → net.exe 는 bob · pw · /add 를 받음). 판정기가 본 인자 경계와 달라지므로 받지 않는다
        if (nativeArgs.Any(x => x.IndexOf('"') >= 0 || x.IndexOf('\\') >= 0 && x.IndexOf('\'') >= 0))
        { reason = $"기본 명령 인자에 따옴표: {name}"; return false; }
        if (!WinArgsOk(exe, nativeArgs)) { reason = $"쓰기 가능한 옵션: {name}"; return false; }
        // 첫 구간의 findstr · find 에 파일 인자가 없으면 표준 입력을 기다리며 끝나지 않는다 (cmd 경로와 같은 규칙)
        if (first && exe.ToLowerInvariant() is "findstr" or "find" && !WinHasFileOperand(exe, nativeArgs))
        { reason = $"표준 입력 대기: {name}"; return false; }
        if (!WinSecretOk(exe, nativeArgs, out reason)) return false;
        return true;
    }

    /// <summary>cmdlet 별 인자 규칙 (원격·출력 매개변수 · 무한 대기 · 변수 대입 매개변수 · cmdlet 별 문법)</summary>
    private static bool PsCmdletArgsOk(string cmdlet, List<PsTok> args, out string reason)
    {
        reason = "";
        var isWhere = cmdlet.Equals("Where-Object", StringComparison.OrdinalIgnoreCase);
        var isForEach = cmdlet.Equals("ForEach-Object", StringComparison.OrdinalIgnoreCase);
        // 쉼표는 낱말과 낱말 사이에만 (앞·뒤·연속 쉼표 거부)
        for (var k = 0; k < args.Count; k++)
            if (args[k].Kind == PsKind.Comma && (k == 0 || k == args.Count - 1 || args[k - 1].Kind == PsKind.Comma || args[k + 1].Kind == PsKind.Comma))
            { reason = $"쉼표 위치가 잘못됨 ({cmdlet})"; return false; }
        if (args.Any(a => a.Kind == PsKind.Block) && !(isWhere || isForEach)) { reason = $"스크립트 블록은 Where-Object · ForEach-Object 에만 ({cmdlet})"; return false; }
        if (args.Any(a => a.Kind == PsKind.Word && a.Text.StartsWith("--", StringComparison.Ordinal))) { reason = $"-- 로 시작하는 인자: {cmdlet}"; return false; }
        // -로 시작하는 낱말은 매개변수 문법(이름 + 끝 또는 :값)이어야 한다. PowerShell 은 -Wait.\x.log 의 이름을 Wait 로 읽는다
        foreach (var a in args)
            if (a.Kind == PsKind.Word && a.Text.StartsWith('-') && !PsParamGrammarRx.IsMatch(a.Text))
            { reason = $"매개변수 문법이 아닌 - 낱말 {a.Text} ({cmdlet})"; return false; }
        // 쉼표 목록 안의 -낱말(-Pattern foo , -Path:C:\x)도 매개변수로 읽힌다
        for (var k = 0; k < args.Count; k++)
            if (args[k].Kind == PsKind.Comma &&
                ((args[k - 1].Kind == PsKind.Word && args[k - 1].Text.StartsWith('-')) || (args[k + 1].Kind == PsKind.Word && args[k + 1].Text.StartsWith('-'))))
            { reason = $"쉼표 목록 안의 - 낱말 ({cmdlet})"; return false; }
        // 빈 인자('' · "")는 "인자 없음" 과 구분되지 않는 판정이 생길 수 있어 읽기 전용으로 보지 않는다 (sh · 기본 명령과 같은 기준)
        if (args.Any(a => a.Kind == PsKind.Str && a.Text.Length == 0)) { reason = "빈 인자"; return false; }

        if (isForEach)
        {
            // 블록 하나, 안은 $_.속성 읽기 하나뿐 (% Kill · -MemberName · 인자 없는 ForEach-Object 는 메서드 실행·파이프 속성 바인딩)
            if (args.Count == 1 && args[0].Kind == PsKind.Block && args[0].Inner.Count == 1 && args[0].Inner[0].Kind == PsKind.Word && PsBlockPropOnlyRx.IsMatch(args[0].Inner[0].Text))
                return true;
            reason = "ForEach-Object 는 { $_.속성 } 형태만";
            return false;
        }
        if (isWhere)
        {
            if (args.Count == 1 && args[0].Kind == PsKind.Block) return true;
            if (args.Any(a => a.Kind == PsKind.Block)) { reason = "Where-Object 블록 뒤·앞에 다른 인자"; return false; }
            // 단순 형태: Where-Object 속성 -eq 값 / Where-Object -Property 이름 -Match 값. 비교 연산자와 -Property · -Value 외의 매개변수는 거부
            foreach (var a in args.Where(a => a.Kind == PsKind.Word))
                if (PsParamName(a.Text, out var wp) && !PsWhereParams.Contains(wp)) { reason = $"Where-Object 의 허용되지 않는 매개변수 -{wp}"; return false; }
            return true;
        }
        if (cmdlet.Equals("Select-String", StringComparison.OrdinalIgnoreCase)) return PsSelectStringOk(args, out reason);

        if (cmdlet.Equals("Out-String", StringComparison.OrdinalIgnoreCase))
        {
            // 문자열 변환만 (-NoNewline 은 출력 형태가 달라져 거부). 허용: -Width 값 · -Stream (줄 단위로 내보낼 뿐 — 약어는 받지 않음)
            for (var k = 0; k < args.Count; k++)
            {
                if (args[k].Kind == PsKind.Word && args[k].Text.Equals("-Stream", StringComparison.OrdinalIgnoreCase)) continue;
                if (args[k].Kind == PsKind.Word && args[k].Text.Equals("-Width", StringComparison.OrdinalIgnoreCase) && k + 1 < args.Count && args[k + 1].Kind == PsKind.Word)
                { k++; continue; }
                reason = "Out-String 은 -Width · -Stream 만";
                return false;
            }
            return true;
        }
        if (cmdlet.Equals("Out-Null", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Out-Host", StringComparison.OrdinalIgnoreCase) ||
            cmdlet.Equals("Get-Unique", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Count > 0) { reason = $"{cmdlet} 에 인자는 받지 않음"; return false; }
            return true;
        }

        // 부작용이 있는 WMI 클래스: Win32_PingStatus 는 Address 로 지정한 곳에 ICMP 를 보내고, Win32_Product 는 열거만 해도
        // 모든 MSI 패키지의 일관성 검사(복구)를 일으킨다. -Class · -ClassName · 위치 인자 · -Query · -Filter 어디에 있든 (따옴표 문자열 안 포함) 거부
        if ((cmdlet.Equals("Get-CimInstance", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Get-WmiObject", StringComparison.OrdinalIgnoreCase))
            && args.Any(a => a.Text.Contains("Win32_PingStatus", StringComparison.OrdinalIgnoreCase) || a.Text.Contains("Win32_Product", StringComparison.OrdinalIgnoreCase) ||
                                                                      a.Text.Contains("Win32_Environment", StringComparison.OrdinalIgnoreCase)))
        { reason = $"부작용이 있거나 환경 변수를 읽는 WMI 클래스 Win32_PingStatus · Win32_Product · Win32_Environment ({cmdlet})"; return false; }

        // 클래스 이름 와일드카드(Win32_Pro*)로 위 이름 검사를 피하지 못하게: * ? 는 '-Property *' 같은 낱개 '*' 와
        // 'SELECT * FROM 클래스' 형태의 WQL 에서만 허용 (WQL 의 FROM 은 와일드카드를 받지 않는다)
        if ((cmdlet.Equals("Get-CimInstance", StringComparison.OrdinalIgnoreCase) || cmdlet.Equals("Get-WmiObject", StringComparison.OrdinalIgnoreCase))
            && args.Any(a =>
            {
                var t = a.Text.Trim('\'', '"');
                if (t.IndexOf('*') < 0 && t.IndexOf('?') < 0) return false;
                if (t == "*") return false;
                return !WqlSelectStar.IsMatch(t);
            }))
        { reason = $"WMI 클래스 이름에 와일드카드 ({cmdlet})"; return false; }

        foreach (var a in args)
        {
            if (a.Kind != PsKind.Word || !PsParamName(a.Text, out var p)) continue;
            if (PsParamRejected(cmdlet, p, a.Text, out reason)) return false;
        }
        if (cmdlet.Equals("Get-Counter", StringComparison.OrdinalIgnoreCase) && !PsCounterLimitsOk(args, out reason)) return false;
        return true;
    }

    /// <summary>Get-Counter 의 표본 수(-MaxSamples ≤ 60)와 간격(-SampleInterval ≤ 10) 상한. 약어·:값 형태 포함, 값이 숫자가 아니면 거부</summary>
    private static bool PsCounterLimitsOk(List<PsTok> args, out string reason)
    {
        reason = "";
        for (var k = 0; k < args.Count; k++)
        {
            if (args[k].Kind != PsKind.Word || !PsParamName(args[k].Text, out var p)) continue;
            var max = "maxsamples".StartsWith(p, StringComparison.Ordinal) ? 60 : "sampleinterval".StartsWith(p, StringComparison.Ordinal) ? 10 : -1;
            if (max < 0) continue;
            var colon = args[k].Text.IndexOf(':');
            string? val = colon >= 0 && colon < args[k].Text.Length - 1 ? args[k].Text[(colon + 1)..]
                : k + 1 < args.Count && args[k + 1].Kind == PsKind.Word ? args[k + 1].Text : null;
            if (val == null || !IntAtMost(val, max)) { reason = $"Get-Counter 의 {args[k].Text} 값이 없거나 상한({max})을 넘음"; return false; }
        }
        return true;
    }

    /// <summary>0 이상의 십진수 문자열이고 max 이하 (자릿수 9 이하)</summary>
    private static bool IntAtMost(string s, int max) =>
        s.Length is >= 1 and <= 9 && s.All(char.IsAsciiDigit) && int.Parse(s, System.Globalization.CultureInfo.InvariantCulture) <= max;

    /// <summary>매개변수 하나(p 는 소문자 이름)가 거부 대상인가</summary>
    private static bool PsParamRejected(string cmdlet, string p, string raw, out string reason)
    {
        reason = "";
        if (PsRemoteParam(cmdlet, p)) { reason = $"원격 컴퓨터·서버 지정 매개변수 {raw} ({cmdlet})"; return true; }
        if (PsCommonVarParams.Any(v => v.StartsWith(p, StringComparison.Ordinal))) { reason = $"변수에 담는 공통 매개변수 {raw} ({cmdlet})"; return true; }
        if (PsWaitParams.Any(v => v.StartsWith(p, StringComparison.Ordinal))) { reason = $"끝나지 않고 기다리는 매개변수 {raw} ({cmdlet})"; return true; }
        // Get-Help -Online · -ShowWindow 는 창·브라우저를 연다
        if (p.Length >= 2 && ("online".StartsWith(p, StringComparison.Ordinal) || "showwindow".StartsWith(p, StringComparison.Ordinal)))
        { reason = $"창·브라우저를 여는 매개변수 {raw} ({cmdlet})"; return true; }
        // 오프라인 디스크 이미지를 연다 (붙일 수 있다)
        if (cmdlet.Equals("Get-WindowsFeature", StringComparison.OrdinalIgnoreCase) && "vhd".StartsWith(p, StringComparison.Ordinal))
        { reason = $"디스크 이미지를 여는 매개변수 {raw} ({cmdlet})"; return true; }
        if (PsWriteParam(p) && !PsReaderParam(cmdlet, p)) { reason = $"출력·경로 매개변수 {raw} ({cmdlet})"; return true; }
        return false;
    }

    /// <summary>
    /// | 뒤의 Select-String: 파이프 입력만 검색한다. -Path · -LiteralPath (두 번째 위치 인자도 -Path) 로 파일을 읽지 못하게
    /// 정해진 스위치와 -Pattern · -Context 값 하나 + 패턴 위치 인자 하나만 허용 (약어 불가)
    /// </summary>
    private static bool PsSelectStringOk(List<PsTok> args, out string reason)
    {
        reason = "";
        var switches = new[] { "simplematch", "casesensitive", "quiet", "list", "notmatch", "allmatches", "noemphasis" };
        var hasPattern = false;
        var positional = 0;
        for (var k = 0; k < args.Count; k++)
        {
            var a = args[k];
            if (a.Kind == PsKind.Comma) continue;   // 쉼표 목록의 일부 (-Pattern a,b · -Context 2,3) — 앞 낱말과 한 인자
            if (a.Kind == PsKind.Word && PsParamName(a.Text, out var p))
            {
                // -이름:값 형태도 이름으로 본다 (-Path:C:\x · -LiteralPath:값 이 위치 인자로 오인돼 통과하던 우회)
                var colon = a.Text.IndexOf(':');
                var attached = colon >= 0 && colon < a.Text.Length - 1;   // 값이 콜론 뒤에 붙어 있다
                if (switches.Contains(p))
                {
                    if (colon >= 0) { reason = $"Select-String 스위치 매개변수 -{p} 에 콜론 값 지정 불가"; return false; }
                    continue;
                }
                if (p is "pattern" or "context")
                {
                    if (attached)
                    {
                        if (p == "pattern") hasPattern = true;
                        while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;
                        continue;
                    }
                    if (k + 1 >= args.Count || args[k + 1].Kind is PsKind.Comma or PsKind.Block || (args[k + 1].Kind == PsKind.Word && PsParamName(args[k + 1].Text, out _)))
                    { reason = "Select-String 매개변수에 값이 없음"; return false; }
                    if (p == "pattern") hasPattern = true;
                    k++;
                    while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;   // 값 뒤에 쉼표로 이어진 값들
                    continue;
                }
                reason = $"Select-String 의 허용되지 않는 매개변수 -{p} (파일 경로 지정 불가)";
                return false;
            }
            if (a.Kind is PsKind.Word or PsKind.Str)
            {
                positional++;
                while (k + 2 < args.Count && args[k + 1].Kind == PsKind.Comma) k += 2;
                continue;
            }
            reason = "Select-String 의 허용되지 않는 인자";
            return false;
        }
        // 위치 인자 하나는 패턴. 둘째부터는 -Path 라서 거부
        if (positional > 1 || (positional == 1 && hasPattern) || (positional == 0 && !hasPattern))
        { reason = "Select-String 은 패턴 하나만 (파일 경로 지정 불가)"; return false; }
        return true;
    }
}
