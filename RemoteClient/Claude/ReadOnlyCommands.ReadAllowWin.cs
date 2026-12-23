// 파일 내용을 읽는 명령의 "허용 위치" 판정 — Windows 경로 · type/findstr/find/sort · PowerShell(Get-Content · Get-ChildItem | Select-String)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ---------------------------------------------------------------- Windows

    private static readonly Regex WinDriveRx = new(@"^[A-Za-z]:/", ReadOpts);
    private static readonly Regex Win83Rx = new(@"~[0-9]", ReadOpts);
    private static readonly Regex WinDevNameRx = new(@"^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>로그 폴더 (대소문자 무시): Windows\Logs · System32\LogFiles · inetpub\logs · ProgramData 아래 이름이 Log/Logs 인 폴더 구성 요소가 있는 곳</summary>
    private static readonly Regex WinLogDirRx = new(
        @"^c:/(?:windows/logs|windows/system32/logfiles|inetpub/logs|programdata/(?:[^/]+/)*logs?)(?:/|$)", ReadOpts | RegexOptions.IgnoreCase);

    private static readonly Regex WinHostsRx = new(@"^c:/windows/system32/drivers/etc/hosts$", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>
    /// Windows 경로의 모양 검사 + 정규화(/ 구분, 소문자 구분 없음). 거부: UNC · 장치 경로, 드라이브 문자 뒤 외의 :(대체 데이터 스트림 · PSDrive · 드라이브 상대),
    /// % 변수, 8.3 짧은 이름(~숫자), 끝이 점·공백인 구성 요소(Windows 가 떼어 버린다), 예약 장치 이름(con · nul · com1 …)
    /// </summary>
    private static bool WinPathShape(string raw, out string n)
    {
        n = "";
        if (raw.Length == 0) return false;
        var t = raw.Replace('\\', '/');
        if (t.Contains('%') || t.StartsWith("//", StringComparison.Ordinal)) return false;
        var colons = t.Count(c => c == ':');
        if (colons > 1) return false;
        if (colons == 1 && !(t.Length > 2 && char.IsAsciiLetter(t[0]) && t[1] == ':' && t[2] == '/')) return false;
        foreach (var part in t.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..") continue;
            if (part.EndsWith('.') || part.EndsWith(' ') || Win83Rx.IsMatch(part) || WinDevNameRx.IsMatch(part)) return false;
        }
        n = NormalizeSecretPath(raw, windows: true);
        return n.Length > 0;
    }

    /// <summary>Windows: 파일 내용을 읽어도 되는 위치인가. 로그 폴더 · hosts · 로그 형태 이름(어디든). 상대 경로는 로그 형태 이름만</summary>
    internal static bool ReadAllowedWindows(string raw)
    {
        if (!WinPathShape(raw, out var n) || SecretPathHit(n, windows: true) || !GlobShapeOk(n)) return false;
        if (WinDriveRx.IsMatch(n) && (WinLogDirRx.IsMatch(n) || WinHostsRx.IsMatch(n))) return true;
        return LogNameRx.IsMatch(n[(n.LastIndexOf('/') + 1)..]);
    }

    /// <summary>Windows 재귀 검색(findstr /s · Get-ChildItem -Recurse | Select-String) 대상: 위의 로그 폴더 하위만</summary>
    private static bool RecursiveAllowedWindows(string raw) =>
        WinPathShape(raw, out var n) && !SecretPathHit(n, windows: true) && GlobShapeOk(n) && WinDriveRx.IsMatch(n) && WinLogDirRx.IsMatch(n);

    // ---------------------------------------------------------------- Windows: 내용을 읽는 기본 명령의 인자 분류

    private static readonly Regex FindstrSwitchRx = new(@"^[/-](?:[bBeElLrRsSiIxXvVnNmMoOpPyY]+|(?:[cCgGfFdDaA]):.*|off(?:line)?)$", ReadOpts | RegexOptions.IgnoreCase);
    private static readonly Regex FindSwitchRx = new(@"^/(?:v|c|n|i|off|offline)$", ReadOpts | RegexOptions.IgnoreCase);

    private static bool LooksLikePath(string x) => x.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '.' }) >= 0;

    private static readonly HashSet<string> WinContentReaders = new(StringComparer.OrdinalIgnoreCase) { "type", "more", "findstr", "find", "sort" };

    /// <summary>type · more · find · findstr · sort 의 파일 인자. 읽을 수 없는 모양(findstr /d:)이면 null</summary>
    private static List<string>? WinReaderPaths(string exe, List<string> a, out bool recursive)
    {
        recursive = false;
        var paths = new List<string>();
        var positional = new List<string>();
        var patternByOpt = false;
        var bareSwitch = false;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x == "<") { if (i + 1 < a.Count) paths.Add(a[++i]); continue; }
            if (x.Length > 1 && x[0] == '<') { paths.Add(x[1..]); continue; }
            // 스위치는 정확한 모양만 스위치로 본다 — 따옴표를 벗긴 검색 문자열(findstr "/x" 파일)을 스위치로 오인하면 다음 낱말(파일)이 검색어 자리가 되어 검사를 건너뛴다
            var isSwitch = exe switch
            {
                "findstr" => FindstrSwitchRx.IsMatch(x),
                "find" => FindSwitchRx.IsMatch(x),
                "sort" or "more" => x.Length > 1 && x[0] == '/',
                _ => false,
            };
            if (exe == "more" && x.Length > 1 && x[0] == '+' && x[1..].All(char.IsAsciiDigit)) continue;
            if (!isSwitch) { positional.Add(x); continue; }
            if (exe == "sort") { if (x.Length == 2 && char.ToLowerInvariant(x[1]) is 'm' or 'l' or 't') i++; continue; }
            if (exe == "find") { bareSwitch = true; continue; }
            if (exe != "findstr") continue;
            var body = x[1..];
            var colon = body.IndexOf(':');
            var name = (colon < 0 ? body : body[..colon]).ToLowerInvariant();
            var val = colon < 0 ? null : body[(colon + 1)..];
            if (name == "d") return null;   // 검색 폴더 지정: 어디를 훑는지 판단하지 않는다
            if (name is "c" or "g") patternByOpt = true;
            if (name is "g" or "f") paths.Add(val ?? "");
            if (colon < 0) bareSwitch = true;
            if (colon < 0 && body.Any(ch => ch is 's' or 'S')) recursive = true;
        }
        // 첫 위치 인자는 검색 문자열. 단 따옴표를 벗긴 낱말이라 findstr "/i" 파일 의 "/i" 가 스위치로 보였을 수 있다 —
        // 그러면 첫 위치 인자가 실제로는 파일이므로, 경로처럼 생겼으면 검색어로 빼지 않고 파일로 검사한다
        if (exe is "findstr" or "find" && !patternByOpt && positional.Count > 0 && !(bareSwitch && LooksLikePath(positional[0]))) positional.RemoveAt(0);
        paths.AddRange(positional);
        return paths;
    }

    private static bool WinReadersOk(string exe, List<string> a, out string reason)
    {
        reason = "";
        var paths = WinReaderPaths(exe.ToLowerInvariant(), a, out var recursive);
        if (paths == null) { reason = "findstr /d: 폴더 지정"; return false; }
        foreach (var p in paths)
        {
            if (!ReadAllowedWindows(p)) { reason = $"파일 내용을 읽는데 허용 위치(로그 폴더 · 로그 형태 이름)가 아님: {p}"; return false; }
            if (recursive && !RecursiveAllowedWindows(p)) { reason = $"재귀 검색은 로그 폴더 하위만: {p}"; return false; }
        }
        return true;
    }

    // ---------------------------------------------------------------- PowerShell: Get-Content · Get-ChildItem | Select-String

    private enum PsPk { Path, Value, Switch, Reject }

    private sealed class PsParamSpec
    {
        public string[] Path = Array.Empty<string>(), Value = Array.Empty<string>(), Switch = Array.Empty<string>(), Reject = Array.Empty<string>();
        public string[] RecurseAliases = Array.Empty<string>();
    }

    private const string PsCommonValue = "erroraction warningaction informationaction progressaction errorvariable warningvariable informationvariable outvariable outbuffer pipelinevariable";

    private static readonly PsParamSpec PsGetContentSpec = new()
    {
        Path = S("path literalpath"),
        Value = S("totalcount readcount tail head first last filter include exclude delimiter encoding " + PsCommonValue),
        Switch = S("force raw asbytestream wait usetransaction verbose debug"), Reject = S("stream credential"),
    };

    private static readonly PsParamSpec PsGetChildItemSpec = new()
    {
        Path = S("path literalpath"), Value = S("filter include exclude depth attributes " + PsCommonValue),
        Switch = S("recurse force name directory file hidden readonly system followsymlink usetransaction verbose debug ad af ah ar as"), RecurseAliases = S("r s"),
    };

    private static readonly PsParamSpec PsGetItemSpec = new()
    {
        Path = S("path literalpath"), Value = S("filter include exclude " + PsCommonValue), Switch = S("force usetransaction verbose debug"),
    };

    private static readonly PsParamSpec PsGetItemPropertySpec = new()
    {
        Path = S("path literalpath"), Value = S("name filter include exclude " + PsCommonValue), Switch = S("force usetransaction verbose debug"),
    };

    private static readonly Regex PsProviderPathRx = new(@"^(?:[A-Za-z]{2,}:|registry::)", ReadOpts | RegexOptions.IgnoreCase);

    private static readonly PsParamSpec PsPfxSpec = new()
    {
        Path = S("filepath path literalpath"), Value = S("password " + PsCommonValue), Switch = S("verbose debug"), Reject = S("credential"),
    };

    private static PsPk ResolvePsParam(PsParamSpec sp, string p, out string full)
    {
        full = p;
        if (p is "ea" or "wa" or "ia") return PsPk.Value;
        if (p is "vb" or "db") return PsPk.Switch;
        if (p == "pspath") return PsPk.Path;
        if (sp.RecurseAliases.Contains(p)) { full = "recurse"; return PsPk.Switch; }
        var all = sp.Path.Select(n => (n, k: PsPk.Path)).Concat(sp.Value.Select(n => (n, k: PsPk.Value)))
            .Concat(sp.Switch.Select(n => (n, k: PsPk.Switch))).Concat(sp.Reject.Select(n => (n, k: PsPk.Reject))).ToList();
        foreach (var (n, k) in all) if (n == p) { full = n; return k; }
        var cands = all.Where(c => c.n.StartsWith(p, StringComparison.Ordinal)).ToList();
        if (cands.Count == 0) return PsPk.Switch;   // 모르는 이름: 값이 없는 것으로 보고 다음 낱말을 경로 후보로 검사한다 (엄격한 쪽)
        if (cands.Count > 1) return PsPk.Reject;     // 모호한 약어는 PowerShell 도 실행하지 않는다
        full = cands[0].n;
        return cands[0].k;
    }

    /// <summary>cmdlet 인자에서 경로 낱말(-Path · -LiteralPath 값과 위치 인자)을 뽑는다. false 면 허용하지 않는 매개변수(-Stream 등) 또는 모호한 약어</summary>
    private static bool PsFileOperands(List<PsTok> args, PsParamSpec sp, List<string> paths, out bool recurse, out string reason)
    {
        recurse = false;
        reason = "";
        for (var i = 0; i < args.Count; i++)
        {
            var t = args[i];
            if (t.Kind is not (PsKind.Word or PsKind.Str)) continue;
            if (t.Kind == PsKind.Word && PsParamName(t.Text, out var p))
            {
                var kind = ResolvePsParam(sp, p, out var full);
                if (kind == PsPk.Reject) { reason = $"허용하지 않거나 모호한 매개변수 {t.Text}"; return false; }
                if (full == "recurse") recurse = true;
                if (kind == PsPk.Switch) continue;
                var colon = t.Text.IndexOf(':');
                string? val = colon >= 0 && colon < t.Text.Length - 1 ? t.Text[(colon + 1)..] : null;
                if (val == null && i + 1 < args.Count && args[i + 1].Kind is PsKind.Word or PsKind.Str &&
                    !(args[i + 1].Kind == PsKind.Word && PsParamName(args[i + 1].Text, out _)))
                    val = args[++i].Text;
                if (kind == PsPk.Path && val != null) paths.Add(val);
                while (i + 2 < args.Count && args[i + 1].Kind == PsKind.Comma)   // 쉼표로 이어진 값들
                {
                    i += 2;
                    if (kind == PsPk.Path && args[i].Kind is PsKind.Word or PsKind.Str) paths.Add(args[i].Text);
                }
                continue;
            }
            paths.Add(t.Text);   // 위치 인자 = 경로
        }
        return true;
    }

    /// <summary>앞 구간이 Get-ChildItem · Get-Item 이면 그 경로 인자 (뒤의 Select-String 이 파이프로 받은 파일 객체의 내용을 읽는다)</summary>
    private sealed class PsFileSource
    {
        public List<string> Paths = new();
        public bool Recurse;
        public bool Unknown;
    }

    [ThreadStatic] private static PsFileSource? _psSource;

    private static bool PsContentReadOk(string cmdlet, List<PsTok> args, out string reason)
    {
        reason = "";
        var spec = cmdlet == "Get-PfxCertificate" ? PsPfxSpec : PsGetContentSpec;
        var paths = new List<string>();
        if (!PsFileOperands(args, spec, paths, out _, out reason)) return false;
        foreach (var p in paths)
            if (!ReadAllowedWindows(p)) { reason = $"파일 내용을 읽는데 허용 위치(로그 폴더 · 로그 형태 이름)가 아님: {p}"; return false; }
        return true;
    }

    private static void PsRecordFileSource(string cmdlet, List<PsTok> args)
    {
        var src = new PsFileSource();
        var spec = cmdlet == "Get-ChildItem" ? PsGetChildItemSpec : cmdlet == "Get-Item" ? PsGetItemSpec : PsGetItemPropertySpec;
        if (PsFileOperands(args, spec, src.Paths, out var rec, out _)) src.Recurse = rec;
        else src.Unknown = true;
        // 레지스트리 · 인증서 저장소 같은 다른 공급자의 항목은 파일 객체가 아니라 Select-String 이 내용을 읽지 않는다 (Get-ItemProperty 만 이 경우가 흔하다)
        if (cmdlet == "Get-ItemProperty" && !src.Unknown && src.Paths.Count > 0 && src.Paths.All(x => PsProviderPathRx.IsMatch(x))) return;
        _psSource = src;
    }

    private static bool PsSourceSelectStringOk(out string reason)
    {
        reason = "";
        var src = _psSource;
        if (src == null) return true;
        if (src.Unknown || src.Paths.Count == 0) { reason = "Get-ChildItem | Select-String: 어느 폴더의 파일 내용을 검색하는지 알 수 없음"; return false; }
        foreach (var p in src.Paths)
        {
            if (!ReadAllowedWindows(p)) { reason = $"Get-ChildItem | Select-String 이 파일 내용을 읽는데 허용 위치가 아님: {p}"; return false; }
            if (src.Recurse && !RecursiveAllowedWindows(p)) { reason = $"재귀 검색은 로그 폴더 하위만: {p}"; return false; }
        }
        return true;
    }
}
