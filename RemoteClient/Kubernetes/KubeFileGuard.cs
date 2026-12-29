using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// kubeconfig 가 가리키는 로컬 파일(tokenFile · client-key · certificate-authority 등) 검사와 확인 문구 (화면 무관, Audit8KubeFileRefTests).
/// 악성 kubeconfig 가 `tokenFile: ~/.ssh/id_rsa` 처럼 비밀 파일을 가리키고 server 를 공격자 주소로 두면 kubectl 이 그 내용을 서버로 보낸다 —
/// 그래서 민감한 경로는 가져오기를 거부하고, 거부되지 않은 파일 참조도 가져오기 전에 사용자에게 보이고 확인받는다
/// </summary>
public static class KubeFileGuard
{
    /// <summary>환경 변수 표기: %X% · $X · ${X} · $(X). 풀지 않고 거부한다 (검사한 경로와 실제로 읽는 경로가 어긋나지 않게)</summary>
    private static readonly Regex EnvNotation = new(@"%[^%\\/\s]+%|\$[A-Za-z_{(]", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SecretDirs = new(StringComparer.OrdinalIgnoreCase) { ".ssh", ".aws", ".azure", ".oci", ".tccli", ".gnupg", ".docker" };
    private static readonly HashSet<string> KeyFileNames = new(StringComparer.OrdinalIgnoreCase) { "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "id_ed25519_sk", "id_ecdsa_sk" };
    private static readonly HashSet<string> SecretFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vault-token", ".git-credentials", ".netrc", "_netrc", ".npmrc", ".pypirc", ".pgpass", ".my.cnf", "credentials.tfrc.json",
    };
    private static readonly string[] SecretExtensions = { ".ppk", ".kdbx", ".tfstate", ".tfvars", ".jks", ".keystore", ".keytab" };
    private static readonly string[] TokenOnlySecretExtensions = { ".pem", ".key", ".pfx", ".p12" };

    public static bool HasEnvNotation(string path) => EnvNotation.IsMatch(path);

    /// <summary>
    /// 파일 참조 하나 검사. raw 는 kubeconfig 원문, path 는 ~ · 상대 경로를 푼 경로. 읽으면 안 되는 이유(화면 문구) 또는 null.
    /// 거부: 환경 변수 표기 · UNC·장치 경로 · 상대 경로(기준 폴더 모름) · Nubis 데이터 폴더 · .ssh/.aws/.azure/.oci 폴더 · .config\gcloud · .docker\config.json ·
    /// id_rsa 등 개인키 이름 · .vault-token · .git-credentials · .netrc · Windows 자격 증명 저장소(Microsoft\Credentials · Protect).
    /// Windows 경로라 대소문자는 구분하지 않는다. 링크·단축 이름은 최종 경로(FinalPath)로도 본다.
    /// field 가 tokenFile 이면 허용 목록도 적용한다 — 해석된 최종 경로가 kubeconfig 파일이 있는 폴더(baseDir) · ~/.kube · ~/.minikube 아래일 때만 읽는다
    /// (tokenFile 내용은 토큰으로 서버에 그대로 가므로, 인증서 필드와 달리 "그 밖의 모든 파일" 을 열어 두지 않는다)
    /// </summary>
    public static string? Blocked(string raw, string path, string dataDir, string? rootDir, string? field = null, string? baseDir = null, IReadOnlyCollection<string>? allowedDirs = null)
    {
        if (HasEnvNotation(raw) || HasEnvNotation(path))
            return L.T("환경 변수 표기(%X% · $X)가 든 경로는 읽지 않습니다. 실제 경로로 바꿔 주세요.");
        var tPath = path.Trim();
        if (McpImport.IsUncLike(tPath) || McpHelpers.IsDevicePathPrefix(tPath))
            return L.T("네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다.");
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        // UNC·장치 경로 · 상대 경로 · 데이터 폴더 · ~/.ssh — MCP 가져오기와 같은 기본 검사 (여는 순간 접속이 일어나지 않게 FinalPath 보다 먼저)
        if (McpK8sRules.BlockedReferencedFile(path, dataDir, rootDir, sshDir) is { } basic) return Localize(basic);
        string full;
        try { full = Path.GetFullPath(tPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return L.T("잘못된 경로입니다."); }
        if (McpImport.IsUncLike(full) || McpHelpers.IsDevicePathPrefix(full))
            return L.T("네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다.");
        if (!McpHelpers.TryResolveLocalLinks(full, out var resolved, out var rawTarget))
            return L.T("잘못된 경로입니다.");
        if (rawTarget != null)
            return L.T("네트워크 경로(UNC)·장치 경로로 이어지는 링크는 읽지 않습니다.");
        var final = McpHelpers.FinalPath(resolved);
        if (McpImport.IsUncLike(final) || McpHelpers.IsDevicePathPrefix(final))
            return L.T("네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다.");
        var isTokenFile = field == "tokenFile";
        var reason = SegmentReason(full, isTokenFile) ?? (final.Equals(full, StringComparison.OrdinalIgnoreCase) ? null : SegmentReason(final, isTokenFile));
        if (reason != null) return reason;
        var customCloudReason = CustomCloudPathReason(full, final);
        if (customCloudReason != null) return customCloudReason;
        if (isTokenFile && !TokenFileAllowed(full, final, baseDir, allowedDirs))
            return L.T("tokenFile 은 kubeconfig 파일이 있는 폴더, ~/.kube, ~/.minikube 안의 파일만 읽습니다.");
        return null;
    }

    /// <summary>tokenFile 허용 폴더: kubeconfig 파일이 있는 폴더(드라이브 루트·사용자 프로필 등 넓은 폴더 제외) · 다중 KUBECONFIG 폴더 · ~/.kube · ~/.minikube</summary>
    private static bool TokenFileAllowed(string full, string final, string? baseDir, IReadOnlyCollection<string>? allowedDirs = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> { Path.Combine(home, ".kube"), Path.Combine(home, ".minikube") };
        if (!string.IsNullOrWhiteSpace(baseDir)) roots.Add(baseDir);
        if (allowedDirs != null)
            foreach (var d in allowedDirs)
                if (!string.IsNullOrWhiteSpace(d)) roots.Add(d);
        foreach (var root in roots)
        {
            string d;
            try { d = Path.GetFullPath(root); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (IsBroadContainerDir(d)) continue;
            var dFinal = McpHelpers.FinalPath(d);
            if (IsBroadContainerDir(dFinal)) continue;
            // 이름 경로와 최종 경로(링크를 푼 실제 위치)가 모두 허용 폴더 안이어야 한다 — 폴더 안 링크로 밖의 파일을 가리키는 것을 막는다
            if ((IsUnder(full, d) || IsUnder(full, dFinal)) && (IsUnder(final, d) || IsUnder(final, dFinal))) return true;
        }
        return false;
    }

    internal static bool IsBroadContainerDir(string dir)
    {
        var d = dir.TrimEnd('\\', '/');
        if (d.Length == 0) return true;
        if (Path.GetPathRoot(dir) is { } pr && string.Equals(pr.TrimEnd('\\', '/'), d, StringComparison.OrdinalIgnoreCase)) return true;
        var temp = Path.GetTempPath().TrimEnd('\\', '/');
        var tempFinal = temp.Length > 0 ? McpHelpers.FinalPath(temp).TrimEnd('\\', '/') : "";
        if ((temp.Length > 0 && MatchesOrUnder(temp, d)) || (tempFinal.Length > 0 && MatchesOrUnder(tempFinal, d))) return true;
        foreach (var special in new[]
                 {
                     Environment.SpecialFolder.UserProfile,
                     Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.Windows,
                     Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86,
                 })
        {
            var s = Environment.GetFolderPath(special).TrimEnd('\\', '/');
            if (s.Length > 0 && MatchesOrUnder(s, d)) return true;
        }
        return false;
    }

    internal static string? ExpandLocalCloudPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var p = raw.Trim().Trim('"').Trim();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (p == "~") p = home;
        else if (p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            p = Path.Combine(home, p[2..].TrimStart('/', '\\'));
        p = Environment.ExpandEnvironmentVariables(p).Trim();
        if (p.Length == 0 || !Path.IsPathFullyQualified(p)) return null;
        if (McpImport.IsUncLike(p) || McpHelpers.IsDevicePathPrefix(p)) return null;
        try { return Path.GetFullPath(p); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool IsUnder(string p, string dir)
    {
        var d = dir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return p.StartsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesOrUnder(string p, string target) =>
        p.TrimEnd('\\', '/').Equals(target.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) || IsUnder(p, target);

    /// <summary>
    /// 사용자 지정 OCI 설정 파일 · 설정 폴더(기본 ~/.oci 가 아닌 부모 폴더) · 설정 파일의 key_file/security_token_file 경로 목록.
    /// live OCI_CLI_CONFIG_FILE · CloudPaths["Oci"] · ~/.oci/config 를 확인하며, UNC·장치 경로·넓은 폴더는 건너뛴다.
    /// </summary>
    internal static List<string> CustomOciProtectedPaths()
    {
        var result = new List<string>();
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var defaultOciDir = Path.Combine(home, ".oci").TrimEnd('\\', '/');
            var candidates = new List<string?>
            {
                Environment.GetEnvironmentVariable("OCI_CLI_CONFIG_FILE"),
                Path.Combine(home, ".oci", "config"),
            };
            try
            {
                if (SettingsStore.Current.CloudPaths.TryGetValue(nameof(CloudProvider.Oci), out var ociSetting))
                    candidates.Insert(1, ociSetting);
            }
            catch { }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? p)
            {
                if (string.IsNullOrWhiteSpace(p) || IsBroadContainerDir(p) || McpImport.IsUncLike(p) || McpHelpers.IsDevicePathPrefix(p)) return;
                if (added.Add(p)) result.Add(p);
            }
            foreach (var raw in candidates)
            {
                var cfgFull = ExpandLocalCloudPath(raw);
                if (cfgFull == null || IsBroadContainerDir(cfgFull) || !seen.Add(cfgFull)) continue;
                var cfgFinal = McpHelpers.FinalPath(cfgFull);
                if (McpImport.IsUncLike(cfgFinal) || McpHelpers.IsDevicePathPrefix(cfgFinal)) continue;

                Add(cfgFull);
                Add(cfgFinal);

                var cfgDir = Path.GetDirectoryName(cfgFull);
                if (!string.IsNullOrEmpty(cfgDir) && !IsBroadContainerDir(cfgDir) &&
                    !string.Equals(cfgDir.TrimEnd('\\', '/'), defaultOciDir, StringComparison.OrdinalIgnoreCase))
                    Add(cfgDir);
                var cfgFinalDir = Path.GetDirectoryName(cfgFinal);
                if (!string.IsNullOrEmpty(cfgFinalDir) && !IsBroadContainerDir(cfgFinalDir) &&
                    !string.Equals(cfgFinalDir.TrimEnd('\\', '/'), defaultOciDir, StringComparison.OrdinalIgnoreCase))
                    Add(cfgFinalDir);

                try
                {
                    if (!File.Exists(cfgFinal)) continue;
                    if (new FileInfo(cfgFinal).Length > 2 * 1024 * 1024) continue;
                    var baseDir = cfgDir ?? Path.GetDirectoryName(cfgFinal) ?? home;
                    var sections = OciConfig.ParseIniOrdered(File.ReadAllLines(cfgFinal));
                    foreach (var (_, map) in sections)
                    {
                        foreach (var key in new[] { "key_file", "security_token_file" })
                        {
                            if (!map.TryGetValue(key, out var val) || string.IsNullOrWhiteSpace(val)) continue;
                            var trimmedVal = val.Trim().Trim('"', '\'').Trim();
                            if (trimmedVal.Length == 0 || McpImport.IsUncLike(trimmedVal) || McpHelpers.IsDevicePathPrefix(trimmedVal)) continue;
                            var expanded = OciConfig.ExpandPath(trimmedVal, baseDir);
                            var secretFull = ExpandLocalCloudPath(expanded);
                            if (secretFull == null || IsBroadContainerDir(secretFull)) continue;
                            var secretFinal = McpHelpers.FinalPath(secretFull);
                            Add(secretFull);
                            Add(secretFinal);
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// 사용자 지정 OCI 설정 폴더(기본 ~/.oci 가 아닌 부모 폴더) 또는 설정 파일의 key_file/security_token_file 경로인지 검사.
    /// live OCI_CLI_CONFIG_FILE · CloudPaths["Oci"] · ~/.oci/config 를 확인하며, UNC·장치 경로·넓은 폴더는 건너뛴다.
    /// </summary>
    internal static bool IsCustomOciSecretPath(string full, string final)
    {
        foreach (var p in CustomOciProtectedPaths())
            if (MatchesOrUnder(full, p) || MatchesOrUnder(final, p)) return true;
        return false;
    }

    /// <summary>설정의 사용자 지정 CloudPaths 항목 · 유효 기본 경로 · live 클라우드 환경변수(및 AWS 설정 파일 옆 credentials · OCI key_file/security_token_file)와 같거나 그 아래 경로인지 검사</summary>
    private static string? CustomCloudPathReason(string full, string final)
    {
        if (IsCustomOciSecretPath(full, final))
            return L.T("클라우드 자격 증명 경로의 파일은 인증 파일로 읽지 않습니다.");
        try
        {
            var candidates = new List<(bool IsAws, string? Value)>();
            foreach (var (key, val) in SettingsStore.Current.CloudPaths)
                candidates.Add((key.Equals(nameof(CloudProvider.Aws), StringComparison.OrdinalIgnoreCase), val));
            foreach (var provider in Enum.GetValues<CloudProvider>())
                candidates.Add((provider == CloudProvider.Aws, CloudPaths.Effective(provider)));
            candidates.Add((true, Environment.GetEnvironmentVariable("AWS_CONFIG_FILE")));
            candidates.Add((false, Environment.GetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE")));
            candidates.Add((false, Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")));
            candidates.Add((false, Environment.GetEnvironmentVariable("CLOUDSDK_CONFIG")));
            candidates.Add((false, Environment.GetEnvironmentVariable("AZURE_CONFIG_DIR")));
            candidates.Add((false, Environment.GetEnvironmentVariable("OCI_CLI_CONFIG_FILE")));

            foreach (var (isAws, val) in candidates)
            {
                var cp = ExpandLocalCloudPath(val);
                if (cp == null || IsBroadContainerDir(cp)) continue;
                var cpFinal = McpHelpers.FinalPath(cp);
                if (MatchesOrUnder(full, cp) || MatchesOrUnder(final, cp) ||
                    MatchesOrUnder(full, cpFinal) || MatchesOrUnder(final, cpFinal))
                    return L.T("클라우드 자격 증명 경로의 파일은 인증 파일로 읽지 않습니다.");
                if (isAws)
                {
                    foreach (var dir in new[] { Path.GetDirectoryName(cp), Path.GetDirectoryName(cpFinal) })
                    {
                        if (string.IsNullOrEmpty(dir) || IsBroadContainerDir(dir) || McpImport.IsUncLike(dir) || McpHelpers.IsDevicePathPrefix(dir)) continue;
                        var creds = Path.Combine(dir, "credentials");
                        var credsFinal = McpHelpers.FinalPath(creds);
                        if (MatchesOrUnder(full, creds) || MatchesOrUnder(final, creds) ||
                            MatchesOrUnder(full, credsFinal) || MatchesOrUnder(final, credsFinal))
                            return L.T("클라우드 자격 증명 경로의 파일은 인증 파일로 읽지 않습니다.");
                    }
                }
            }
            foreach (var kp in KubeconfigImport.DefaultPaths)
            {
                var cp = ExpandLocalCloudPath(kp);
                if (cp == null || IsBroadContainerDir(cp)) continue;
                var cpFinal = McpHelpers.FinalPath(cp);
                if (McpImport.IsUncLike(cpFinal) || McpHelpers.IsDevicePathPrefix(cpFinal)) continue;
                if (MatchesOrUnder(full, cp) || MatchesOrUnder(final, cp) ||
                    MatchesOrUnder(full, cpFinal) || MatchesOrUnder(final, cpFinal))
                    return L.T("클라우드 자격 증명 경로의 파일은 인증 파일로 읽지 않습니다.");
            }
            var kuberc = Environment.GetEnvironmentVariable("KUBERC");
            if (!string.IsNullOrWhiteSpace(kuberc) && !kuberc.Trim().Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                var cp = ExpandLocalCloudPath(kuberc);
                if (cp != null && !IsBroadContainerDir(cp))
                {
                    var cpFinal = McpHelpers.FinalPath(cp);
                    if (!IsBroadContainerDir(cpFinal) && !McpImport.IsUncLike(cpFinal) && !McpHelpers.IsDevicePathPrefix(cpFinal) &&
                        (MatchesOrUnder(full, cp) || MatchesOrUnder(final, cp) ||
                         MatchesOrUnder(full, cpFinal) || MatchesOrUnder(final, cpFinal)))
                        return L.T("클라우드 자격 증명 경로의 파일은 인증 파일로 읽지 않습니다.");
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>경로 조각으로 보는 민감 위치 검사 (디렉터리 · 파일 이름 · 확장자 · 연속 조각)</summary>
    private static string? SegmentReason(string p, bool isTokenFile = false)
    {
        // Windows 는 조각 끝의 점·공백을 무시한다 (".ssh." 도 .ssh)
        var seg = p.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.TrimEnd(' ', '.')).ToArray();
        if (seg.Length == 0) return null;
        var name = seg[^1];
        foreach (var s in seg)
            if (SecretDirs.Contains(s)) return L.F("{0} 폴더의 파일은 인증 파일로 읽지 않습니다.", s);
        if (KeyFileNames.Contains(name)) return L.T("SSH 개인키 파일은 인증 파일로 읽지 않습니다.");
        if (SecretFileNames.Contains(name)) return L.F("{0} 파일은 인증 파일로 읽지 않습니다.", name);
        var lowerName = name.ToLowerInvariant();
        if (SecretExtensions.Any(ext => lowerName.EndsWith(ext, StringComparison.Ordinal)) ||
            (isTokenFile && TokenOnlySecretExtensions.Any(ext => lowerName.EndsWith(ext, StringComparison.Ordinal))))
            return L.F("{0} 파일은 인증 파일로 읽지 않습니다.", name);
        for (var i = 0; i + 1 < seg.Length; i++)
        {
            var a = seg[i];
            var b = seg[i + 1];
            if (a.Equals(".config", StringComparison.OrdinalIgnoreCase) && b.Equals("gcloud", StringComparison.OrdinalIgnoreCase))
                return L.T(".config\\gcloud 폴더(클라우드 자격 증명)의 파일은 인증 파일로 읽지 않습니다.");
            if (a.Equals(".config", StringComparison.OrdinalIgnoreCase) && b.Equals("gh", StringComparison.OrdinalIgnoreCase))
                return L.F("{0} 폴더의 파일은 인증 파일로 읽지 않습니다.", @".config\gh");
            if (a.Equals("roaming", StringComparison.OrdinalIgnoreCase) && b.Equals("gcloud", StringComparison.OrdinalIgnoreCase) &&
                i > 0 && seg[i - 1].Equals("appdata", StringComparison.OrdinalIgnoreCase))
                return L.T(".config\\gcloud 폴더(클라우드 자격 증명)의 파일은 인증 파일로 읽지 않습니다.");
            if (a.Equals(".kube", StringComparison.OrdinalIgnoreCase) &&
                (b.Equals("config", StringComparison.OrdinalIgnoreCase) || b.Equals("kuberc", StringComparison.OrdinalIgnoreCase)) &&
                i + 2 == seg.Length)
                return L.F("{0} 파일은 인증 파일로 읽지 않습니다.", $@".kube\{b}");
            if (a.Equals(".kube", StringComparison.OrdinalIgnoreCase) && b.Equals("http-cache", StringComparison.OrdinalIgnoreCase))
                return L.F("{0} 폴더의 파일은 인증 파일로 읽지 않습니다.", @".kube\http-cache");
            if (i + 2 < seg.Length && a.Equals(".kube", StringComparison.OrdinalIgnoreCase) &&
                b.Equals("cache", StringComparison.OrdinalIgnoreCase) && seg[i + 2].Equals("oidc-login", StringComparison.OrdinalIgnoreCase))
                return L.F("{0} 폴더의 파일은 인증 파일로 읽지 않습니다.", @".kube\cache\oidc-login");
            if (a.Equals(".docker", StringComparison.OrdinalIgnoreCase) && b.Equals("config.json", StringComparison.OrdinalIgnoreCase) && i + 2 == seg.Length)
                return L.T(".docker\\config.json(레지스트리 자격 증명)은 인증 파일로 읽지 않습니다.");
            if (a.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) &&
                (b.Equals("Credentials", StringComparison.OrdinalIgnoreCase) || b.Equals("Protect", StringComparison.OrdinalIgnoreCase)))
                return L.T("Windows 자격 증명 저장소(Microsoft\\Credentials · Protect)의 파일은 인증 파일로 읽지 않습니다.");
        }
        return null;
    }

    /// <summary>McpK8sRules.BlockedReferencedFile 의 이유(Claude 용 한국어)를 화면 문구로 (번역 대상)</summary>
    private static string Localize(string why) => why switch
    {
        "네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다." => L.T("네트워크 경로(UNC)·장치 경로의 인증 파일은 읽지 않습니다."),
        "상대 경로 인증 파일은 kubeconfig 파일 위치를 알 때만 읽습니다." => L.T("상대 경로 인증 파일은 kubeconfig 파일 위치를 알 때만 읽습니다."),
        "잘못된 경로입니다." => L.T("잘못된 경로입니다."),
        "네트워크 경로(UNC)의 인증 파일은 읽지 않습니다." => L.T("네트워크 경로(UNC)의 인증 파일은 읽지 않습니다."),
        "네트워크 경로(UNC)·장치 경로로 이어지는 링크는 읽지 않습니다." => L.T("네트워크 경로(UNC)·장치 경로로 이어지는 링크는 읽지 않습니다."),
        "네트워크 경로로 이어지는 링크는 읽지 않습니다." => L.T("네트워크 경로로 이어지는 링크는 읽지 않습니다."),
        "Nubis 데이터 폴더(계정·Vault·설정)의 파일은 인증 파일로 읽지 않습니다." => L.T("Nubis 데이터 폴더(계정·Vault·설정)의 파일은 인증 파일로 읽지 않습니다."),
        "Nubis 임시 폴더(편집·전송 중인 파일)의 파일은 인증 파일로 읽지 않습니다." => L.T("Nubis 임시 폴더(편집·전송 중인 파일)의 파일은 인증 파일로 읽지 않습니다."),
        "~/.ssh 폴더(개인키)의 파일은 인증 파일로 읽지 않습니다." => L.T("~/.ssh 폴더(개인키)의 파일은 인증 파일로 읽지 않습니다."),
        "드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요." => L.T("드라이브·루트 기준 상대 경로(C:x · \\x)는 읽지 않습니다. 전체 경로로 적어 주세요."),
        _ => why,
    };

    /// <summary>가져오기 확인 머리글 — 파일 참조가 있을 때 (UI 확인 창 · MCP 승인 창 공용)</summary>
    public static string ConfirmHeader() =>
        L.T("⚠ 이 kubeconfig 는 다음 로컬 파일을 읽어 해당 클러스터 서버로 보냅니다 (tokenFile 의 내용은 토큰으로 그대로 전송됩니다). 서버 주소와 파일이 모두 아는 것인지 확인하세요.");

    /// <summary>확인 창 한 번에 보이는 파일 줄 수 상한 — 넘으면 일부를 숨기지 않고 가져오기를 거부한다 (TooManyReason)</summary>
    public const int MaxConfirmLines = 30;

    /// <summary>화면에 보일 경로: 전체 경로로 정규화한 것 (.. 등을 풀어 실제로 읽을 위치를 보인다). 정규화할 수 없으면 그대로</summary>
    private static string Shown(string p)
    {
        try { return Path.IsPathFullyQualified(p) ? Path.GetFullPath(p) : p; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return p; }
    }

    /// <summary>
    /// 확인 문구에 보일 줄들: (필드 · 해석된 경로 · 서버) 가 같은 것은 한 줄로 합치고(Contexts 에 합친 context 수), tokenFile 줄을 맨 위에 둔다
    /// (내용이 토큰으로 그대로 전송되는 가장 위험한 필드). 순서는 그 밖에는 원래 순서
    /// </summary>
    public static List<(KubeFileRef Ref, int Contexts)> Distinct(IEnumerable<KubeFileRef> refs)
    {
        var map = new Dictionary<(string, string, string), (KubeFileRef Ref, HashSet<string> Contexts)>();
        var order = new List<(string, string, string)>();
        foreach (var r in refs)
        {
            var key = (r.Field, Shown(r.Path).ToLowerInvariant(), r.Server ?? "");
            if (!map.TryGetValue(key, out var e)) { map[key] = e = (r, new HashSet<string>(StringComparer.Ordinal)); order.Add(key); }
            e.Contexts.Add(r.Context);
        }
        return order.Select(k => (map[k].Ref, map[k].Contexts.Count))
                    .OrderBy(x => x.Ref.Field == "tokenFile" ? 0 : 1)
                    .ToList();
    }

    /// <summary>
    /// 확인 창에 다 보일 수 없을 만큼 파일 참조가 많으면 가져오기를 거부하는 이유 (null 이면 괜찮음). 일부를 "… 외 N개" 로 숨기면
    /// 숨겨진 줄에 tokenFile 이 들어 있어도 사용자가 알 수 없다 — 그래서 자르지 않고 거부한다
    /// </summary>
    public static string? TooManyReason(IEnumerable<KubeFileRef> refs)
    {
        var n = Distinct(refs).Count;
        return n > MaxConfirmLines
            ? L.F("파일 참조가 너무 많습니다 ({0}개 — 한 번에 {1}개까지 확인할 수 있습니다). 가져올 context 를 나눠서 가져오세요.", n, MaxConfirmLines)
            : null;
    }

    /// <summary>확인 문구의 파일 한 줄: "context · 필드: 경로 → 서버". 보이지 않는 문자는 드러내고, 경로는 전체 경로로 정규화해 보인다</summary>
    public static string ConfirmLine(KubeFileRef r, int contexts = 1)
    {
        static string One(string v) => McpHelpers.VisibleControlChars(v).Replace("\n", "\\n").Replace("\t", "\\t");
        var line = $"{One(r.Context)} · {r.Field}: {One(Shown(r.Path))} → {(r.Server is { Length: > 0 } s ? One(s) : "?")}";
        return contexts > 1 ? line + " " + L.F("(외 context {0}개 동일)", contexts - 1) : line;
    }

    /// <summary>
    /// 확인 문구 본문: 머리글 + 중복을 합친 파일 줄들 (tokenFile 먼저). 자르지 않는다 — 호출하는 쪽이 먼저 TooManyReason 으로 거부한다.
    /// 참조가 없으면 빈 문자열
    /// </summary>
    public static string ConfirmText(IReadOnlyList<KubeFileRef> refs)
    {
        if (refs.Count == 0) return "";
        var sb = new StringBuilder(ConfirmHeader());
        foreach (var (r, n) in Distinct(refs)) sb.Append('\n').Append(ConfirmLine(r, n));
        return sb.ToString();
    }
}
