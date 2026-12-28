using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// kubeconfig 의 exec 인증에 붙는 환경 변수 규칙 (UI 와 무관, Loop3McpTests): 어떤 이름을 거부하고, 어떤 값을 확인 창에서 숨기는가.
/// 거부는 이름을 하나씩 적는 대신 종류(접두사 · 마지막 낱말 · 포함하는 낱말)로 판단한다 — CLOUDSDK_PYTHON 만 막고 CLOUDSDK_PYTHON_ARGS 를 놓친 적이 있다.
/// 그래도 빠지는 이름이 있을 수 있으므로 값은 기본으로 보이고, 비밀로 보이는 것만 숨겼다고 밝힌다
/// </summary>
internal static class KubeExecEnv
{
    private static readonly Regex NamePattern = new(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// 이름이 <c>[A-Za-z_][A-Za-z0-9_]*</c> 인가. client-go 는 <c>이름=값</c> 을 그대로 환경 블록에 넣으므로
    /// 이름에 <c>=</c>·공백·제어/보이지 않는 문자가 있으면 이름 규칙과 값 검사를 모두 우회할 수 있다 (<c>PATH=C:\x;Z</c>)
    /// </summary>
    public static bool IsValidName(string name) => NamePattern.IsMatch(name);

    // 종류로 묶이지 않는 이름: 실행 파일을 찾는 곳 · 프로필 폴더 · 셸 시작 파일 · 외부 명령
    private static readonly HashSet<string> CodeNames = new(StringComparer.Ordinal)
    {
        "PATH", "PATHEXT", "COMSPEC", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "NODEFAULTCURRENTDIRECTORYINEXEPATH",
        "USERPROFILE", "ALLUSERSPROFILE", "PUBLIC", "HOME", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA", "TEMP", "TMP", "TMPDIR",
        "ENV", "SHELLOPTS", "PROMPT_COMMAND", "PS4", "IFS", "ZDOTDIR", "VISUAL", "LESSOPEN", "LESSCLOSE",
        "CLASSPATH", "VIRTUAL_ENV", "SSLKEYLOGFILE", "KUBECTL_EXTERNAL_DIFF", "CLOUDSDK_ROOT_DIR",
    };

    // 인터프리터 · 런타임 · 로더가 읽는 변수 묶음 (모듈 경로 · 시작 옵션 · 프로파일러 DLL · 엔진 DLL · 인증서 검증 끄기)
    private static readonly string[] CodePrefixes =
    {
        "NODE_", "NPM_", "PERL", "RUBY", "GEM_", "BUNDLE_", "JAVA_", "_JAVA_", "JDK_", "DOTNET_", "COMPLUS_", "CORECLR_", "COR_",
        "LD_", "DYLD_", "OPENSSL_", "GIT_", "SSH_", "BASH", "CONDA_", "PIP_", "PSMODULE", "POWERSHELL_",
        "PROGRAMFILES", "PROGRAMW6432", "COMMONPROGRAM", "AZURE_EXTENSION_", "__",
    };

    // 이름 어디에 있어도 실행 파일 · 코드를 고르는 낱말
    private static readonly string[] CodeParts = { "PYTHON", "EXECUTABLE", "ASKPASS", "PRELOAD", "PROFILER", "STARTUP_HOOK" };

    // 마지막 낱말이 이것이면 다른 명령이나 명령줄 옵션을 받는 변수 (AWS_PAGER · KUBE_EDITOR · …_ARGS · …_OPTIONS)
    private static readonly HashSet<string> CodeLastWords = new(StringComparer.Ordinal)
    {
        "ARGS", "OPTS", "OPTIONS", "FLAGS", "COMMAND", "CMD", "EXE", "EXEC", "BIN", "BINARY", "SHELL", "EDITOR", "PAGER", "BROWSER",
        "INTERPRETER", "LAUNCHER", "WRAPPER", "HOOK", "HOOKS",
    };

    // PYTHON 이 들어가지만 실행되는 코드를 바꾸지 않는 이름 (한글 Windows 에서 출력이 깨지지 않게 흔히 켠다)
    private static readonly HashSet<string> HarmlessPython = new(StringComparer.Ordinal)
        { "PYTHONUTF8", "PYTHONIOENCODING", "PYTHONUNBUFFERED", "PYTHONDONTWRITEBYTECODE" };

    /// <summary>
    /// 이 PC 에서 실행되는 프로그램 · 코드 · 옵션을 바꾸는 환경 변수인가 — 아는 명령(aws · gcloud …)을 승인했는데 다른 코드가 돌게 할 수 있어 받지 않는다.
    /// 값이 빈 …PAGER 는 페이저를 끄는 흔한 설정이라 받는다
    /// </summary>
    public static bool ChangesExecutedCode(string name, string value)
    {
        var n = name.Trim().ToUpperInvariant();
        if (HarmlessPython.Contains(n)) return false;
        var last = n[(n.LastIndexOf('_') + 1)..];
        if (last == "PAGER" && value.Trim().Length == 0) return false;
        return CodeNames.Contains(n) || CodeLastWords.Contains(last) ||
               CodePrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)) || CodeParts.Any(p => n.Contains(p, StringComparison.Ordinal));
    }

    private static readonly char[] BatchChars = { '"', '&', '|', '<', '>', '^', '%', '!', '\r', '\n' };

    /// <summary>
    /// 값이 배치 파일 안에서 명령으로 풀릴 수 있는가 — gcloud 는 gcloud.cmd 이고 <c>IF NOT "%CLOUDSDK_ENCODING%" == ""</c> 처럼 값을 그대로 펼친다.
    /// 어떤 이름을 펼치는지는 버전마다 다르므로 이름이 아니라 CLOUDSDK_ 묶음 전체의 값을 본다 (정상 값에는 이런 글자가 없다).
    /// 그 밖의 이름은 따옴표를 닫고 명령을 잇는 모양만 — 비밀번호 · 프로필 이름 · 주소에 &amp; 나 % 하나쯤은 정상이다.
    /// KUBERNETES_EXEC_INFO 는 JSON 이고 kubectl 이 실행할 때 자기 값으로 덮어쓴다
    /// </summary>
    public static bool ValueRunsInBatch(string name, string value)
    {
        var n = name.Trim().ToUpperInvariant();
        if (n.StartsWith("CLOUDSDK_", StringComparison.Ordinal)) return value.IndexOfAny(BatchChars) >= 0;
        return n != "KUBERNETES_EXEC_INFO" && value.Contains('"') && value.IndexOfAny(['&', '|', '<', '>']) >= 0;
    }

    /// <summary>
    /// 인증 도구의 설정 파일 · 폴더를 가리키는 변수인가 (AWS_CONFIG_FILE · AWS_SHARED_CREDENTIALS_FILE · AZURE_CONFIG_DIR · CLOUDSDK_CONFIG · KUBECONFIG …).
    /// 그 설정이 다른 명령이나 확장을 실행하게 할 수 있다 (aws 의 credential_process, az 의 cliextensions). 정상 사용이 흔해 거부하지 않고 확인 창에 알린다
    /// </summary>
    public static bool PointsToToolConfig(string name, string value)
    {
        var n = name.Trim().ToUpperInvariant();
        var v = value.Trim();
        if (v.Length == 0 || !(n.Contains("CONFIG", StringComparison.Ordinal) || n.Contains("CREDENTIALS", StringComparison.Ordinal))) return false;
        if (UrlStart.IsMatch(v) || v.ToLowerInvariant() is "0" or "1" or "true" or "false") return false;
        return n.EndsWith("CONFIG", StringComparison.Ordinal) || n.EndsWith("_FILE", StringComparison.Ordinal) || n.EndsWith("_DIR", StringComparison.Ordinal) ||
               n.EndsWith("_PATH", StringComparison.Ordinal) || v.IndexOfAny(['\\', '/']) >= 0;
    }

    // 글자 하나 뒤의 :// 는 scheme 이 아니라 드라이브다 (C://Users/x 는 Windows 에서 C:\Users\x 와 같은 파일)
    private static readonly Regex UrlStart = new(@"\A[A-Za-z][A-Za-z0-9+.\-]+://", RegexOptions.CultureInvariant);

    /// <summary>
    /// 확인 창에 보일 값: 프록시 · URL 에 든 계정 · 비밀번호만 <c>***@</c> 로 가린다 (호스트는 남긴다).
    /// 이름이 …_PROXY 가 아니면 가려지는 것이 사용자 정보뿐인 분명한 URL 만 — 그 밖의 값을 가리면 확인해야 할 내용이 숨는다.
    /// 가릴 부분에 <c>\</c> · 공백 · 셸 문자가 있으면 계정 정보인지 알 수 없다 — 프록시는 통째로 <c>***</c>, 그 밖은 원문 (뒤쪽 호스트만 보이면 속는다).
    /// NO_PROXY 는 주소가 아니라 예외 목록이라 프록시로 보지 않는다
    /// </summary>
    public static string ShownValue(string name, string value)
    {
        var n = name.Trim().ToUpperInvariant();
        if (n.EndsWith("_PROXY", StringComparison.Ordinal) && n != "NO_PROXY" && !n.EndsWith("_NO_PROXY", StringComparison.Ordinal)) return KubeUrl.MaskUserInfo(value, ShellChars);
        if (!UrlStart.IsMatch(value)) return value;
        var at = value.IndexOf('@');
        var start = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = value.IndexOfAny(['/', '?', '#'], start);
        return at >= 0 && at == value.LastIndexOf('@') && (end < 0 || at < end) && !KubeUrl.HasUnsafe(value[start..at], ShellChars) ? KubeUrl.MaskUserInfo(value) : value;
    }

    private const string ShellChars = "&|<>^\"";

    private static readonly string[] SecretParts = { "TOKEN", "SECRET", "PASSWORD", "PASSWD", "PASSPHRASE", "CREDENTIAL", "KEY", "COOKIE" };
    private static readonly HashSet<string> SecretWords = new(StringComparer.Ordinal) { "PASS", "PWD", "PAT", "JWT", "OTP", "PIN", "PSK", "SAS", "BEARER", "CRED", "CREDS" };

    /// <summary>
    /// 확인 창에서 값을 숨길 것인가: 비밀로 보이는 이름(TOKEN · SECRET · KEY …)이나 비밀로 보이는 값(JWT · base64 · 긴 무작위 글자).
    /// 단 경로 · URL 모양이거나 <c>\</c> · <c>;</c> 이 든 값, 설정 파일 · 폴더를 가리키는 이름의 값은 언제나 보인다
    /// </summary>
    public static bool HidesValue(string name, string value)
    {
        var v = value.Trim();
        if (v.Length == 0 || LooksLikePathOrUrl(v) || v.IndexOfAny(['\\', ';']) >= 0) return false;
        var n = name.Trim().ToUpperInvariant();
        if (n.EndsWith("_FILE", StringComparison.Ordinal) || n.EndsWith("_FILES", StringComparison.Ordinal) || n.EndsWith("_PATH", StringComparison.Ordinal) ||
            n.EndsWith("_DIR", StringComparison.Ordinal) || n.EndsWith("_HOME", StringComparison.Ordinal) || n.Contains("CONFIG", StringComparison.Ordinal)) return false;
        return SecretParts.Any(p => n.Contains(p, StringComparison.Ordinal)) || n.Split('_').Any(SecretWords.Contains) || LooksLikeSecretValue(v);
    }

    private static readonly Regex Base64Value = new(@"\A[A-Za-z0-9+/_-]{12,}={1,2}\z", RegexOptions.CultureInvariant);

    private static bool LooksLikeSecretValue(string v) =>
        v.StartsWith("eyJ", StringComparison.Ordinal) || Base64Value.IsMatch(v) ||
        (v.Length >= 20 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+') && v.Any(char.IsAsciiDigit) && v.Any(char.IsAsciiLetterUpper) && v.Any(char.IsAsciiLetterLower));

    /// <summary>값이 경로·URL 모양인가 (드라이브 문자 X:\ · X:/ · 구분자로 시작 · ~ 로 시작 · "://" 포함)</summary>
    private static bool LooksLikePathOrUrl(string v) =>
        v.Contains("://", StringComparison.Ordinal) || v[0] is '/' or '\\' or '~' ||
        (v.Length >= 3 && char.IsAsciiLetter(v[0]) && v[1] == ':' && v[2] is '\\' or '/');
}
