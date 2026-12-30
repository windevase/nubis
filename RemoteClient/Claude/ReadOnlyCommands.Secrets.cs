// 비밀값을 읽는 조회 판정 — 민감 경로·레지스트리·환경 변수 (자동 승인 제외)
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ 비밀값을 읽는 조회 (자동 승인 제외)
    //
    // 자동 승인(AutoApproveReadOnly)은 "서버를 바꾸지 않는 조회" 이면서 "비밀값을 읽지 않는 조회" 만 대상이다. 읽기 자체는 막지 않고 승인 창으로 보낸다(= false).
    // 경로 판정은 문자열(정규식) 기준이다 — 심볼릭 링크 · 현재 폴더는 알 수 없다. 애매하면 거부 쪽으로 기운다
    // (예: 검색어 'id_rsa' · 'api.key' 도 경로처럼 보여 승인 창으로 간다).

    private const RegexOptions SecOpts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>파일 이름 앞 경계: 이름 맨 앞 · / · = · &lt; 뒤는 맞고 x.env · a-.env 처럼 다른 이름의 일부는 아니다</summary>
    private const string NameLb = @"(?<![\w.\-])";

    /// <summary>비밀값이 든 파일·폴더 경로 (정규화한 소문자 구분 없는 경로, 구분자 /). Windows · Linux 공용</summary>
    private static readonly string[] SecretFileParts =
    {
        @"/etc/(?:g?shadow|sudoers|security/opasswd|master\.passwd)",                     // 비밀번호 해시 · sudo 규칙 (sudoers.d · shadow- 포함)
        @"/etc/ssh/ssh_host_\w*key(?!\.pub)",                                            // 호스트 개인키 (공개키 .pub 제외)
        NameLb + @"\.ssh(?:/(?!(?:known_hosts(?:\.old)?|authorized_keys2?|[^/]+\.pub)$)|$)",   // ~/.ssh 아래 (known_hosts · authorized_keys · *.pub 만 제외)
        NameLb + @"id_(?:rsa|dsa|ecdsa|ed25519)(?:_sk)?(?!\.pub$)",                       // 개인키 파일 이름
        @"\.(?:pem|key|p12|pfx|kdbx|jks|ppk|keytab|tfvars|tfstate)(?!\w)",                // 키 · 인증서 묶음 · 비밀번호 보관함 · Terraform 값/상태
        NameLb + @"\.(?:aws|kube|gnupg|azure|oci)(?:/|$)",                                // 클라우드·쿠버네티스·GPG 자격 폴더
        NameLb + @"\.config/gcloud(?:/|$)",
        NameLb + @"\.docker/config\.json",
        NameLb + @"(?:\.(?:vault-token|git-credentials|netrc|pgpass|my\.cnf|npmrc|pypirc|dockercfg|s3cfg)|_netrc)",
        NameLb + @"\.env(?:\.[^/]*)?$",                                                   // .env · .env.production
        @"[\w\-]\.env$",                                                                  // prod.env
        @"/proc/(?:[^/]+/)+environ(?!\w)",                                                // 프로세스 환경 변수 (cmdline 은 허용)
        @"/var/lib/[^/]+/secrets(?:/|$)", @"/run/secrets(?:/|$)", @"kubernetes\.io~secret",
        @"/etc/kubernetes/(?:[^/]+\.conf(?!\w)|pki(?:/|$))",
        @"/etc/ssl/private(?:/|$)", @"/etc/wireguard(?:/|$)",
        NameLb + @"\.(?:bash_history|zsh_history|mysql_history|psql_history|sh_history|python_history|rediscli_history|node_repl_history|sqlite_history)",   // 셸 기록
        NameLb + @"consolehost_history\.txt", @"/psreadline(?:/|$)",                      // PowerShell 기록
        NameLb + @"(?:auto)?unattend\.xml", NameLb + @"sysprep\.(?:xml|inf)",             // 설치 응답 파일 (관리자 비밀번호가 남는다)
        NameLb + @"system32/config(?:/|$)", @"/repair/(?:sam|system|security)(?!\w)", NameLb + @"ntds\.dit",
        @"/microsoft/(?:credentials|protect|vault)(?:/|$)",
        // 허용 위치 판정(ReadOnlyCommands.ReadAllow.cs) 위에 더하는 이중 방어: 허용 위치 안에서도 거부하는 파일
        @"/var/lib/docker/containers/[^/]+/config\.v2\.json",                            // 컨테이너 환경 변수
        @"htpasswd(?![A-Za-z0-9])", @"smbpasswd", @"(?:secrets|passdb)\.tdb",             // 웹 · Samba 비밀번호 파일
        @"/var/backups/[^/]*(?:shadow|passwd)[^/]*",                                      // 계정 파일 백업
        @"/var/lib/kubelet/pods/(?:[^/]+/)*token(?![A-Za-z0-9])", @"kubernetes\.io~projected",
        NameLb + @"k3s\.yaml", NameLb + @"node-token", @"/var/lib/rancher/k3s/server/(?:token|tls)(?:/|$)",
        NameLb + @"\.config/gh(?:/|$)", NameLb + @"\.terraform\.d/credentials\.tfrc\.json", NameLb + @"\.?terraform\.rc",
        NameLb + @"\.git/config$",                                                        // 원격 주소에 자격이 들어 있을 수 있다
        @"/var/lib/cloud/(?:[^/]+/)*user-data[^/]*",                                      // cloud-init 사용자 데이터 (비밀번호 · 토큰이 흔하다)
        @"/letsencrypt/(?:accounts|keys)(?:/|$)", @"privkey[^/]*",
        NameLb + @"ssh_host_\w*_key(?!\.pub)",                                           // Windows OpenSSH 호스트 개인키 (C:\ProgramData\ssh)
        @"(?:credentials|access_tokens)\.db", @"legacy_credentials", @"application_default_credentials\.json",   // gcloud
        NameLb + @"\.(?:ash_history|zhistory|history|dbshell|irb_history|php_history|rediscli_history|lesshst)", NameLb + @"fish_history",
        NameLb + @"\.envrc",
        NameLb + @"(?:auto)?unattend[\w\-]*\.xml",                                       // Panther\Unattend*.xml · Unattended.xml
        NameLb + @"wp-config\.php", NameLb + @"web\.config", NameLb + @"applicationhost\.config",
        NameLb + @"(?:docker-)?compose[^/]*\.ya?ml",
    };

    /// <summary>레지스트리 경로 (구분자 / 로 정규화한 뒤): SAM · SECURITY 하이브, Winlogon(자동 로그온 평문 비밀번호), 환경 변수 키(Env: 공급자와 같은 값)</summary>
    private static readonly string[] SecretRegParts =
    {
        @"(?<![\w])(?:hklm|hkey_local_machine)[:/]*(?:sam|security)(?!\w)",
        @"currentversion/winlogon(?:/|$)",
        @"(?<![\w])(?:hklm|hkcu|hku|hkey_local_machine|hkey_current_user|hkey_users)[:/]*(?:[^/]+/)*environment(?:/|$)",
    };

    private static readonly Regex SecretFileRx = new(string.Join("|", SecretFileParts.Select(p => "(?:" + p + ")")), SecOpts | RegexOptions.Compiled);
    private static readonly Regex SecretRegRx = new(string.Join("|", SecretRegParts.Select(p => "(?:" + p + ")")), SecOpts | RegexOptions.Compiled);

    /// <summary>정규화한 원격/로컬 경로가 비밀 파일 규칙(SecretFileRx)에 걸리는지 (McpHelpers.IsSensitiveRemotePath 와 공유)</summary>
    internal static bool MatchesSecretFile(string raw, bool windows = false)
    {
        var norm = NormalizeSecretPath(raw, windows);
        return SecretFileRx.IsMatch(norm);
    }

    /// <summary>와일드카드 경로가 비밀 파일과 겹치는지 보기 위한 구체 경로 표본 (집 폴더 · 루트 · Windows 사용자 폴더 아래 포함)</summary>
    private static readonly string[] SecretSamples = BuildSecretSamples();

    private static string[] BuildSecretSamples()
    {
        var list = new List<string>
        {
            "/etc/shadow", "/etc/shadow-", "/etc/gshadow", "/etc/gshadow-", "/etc/sudoers", "/etc/sudoers.d/90-cloud-init-users", "/etc/security/opasswd",
            "/etc/ssh/ssh_host_rsa_key", "/etc/ssh/ssh_host_ecdsa_key", "/etc/ssh/ssh_host_ed25519_key", "/etc/ssh/ssh_host_dsa_key",
            "/proc/1/environ", "/proc/self/environ", "/proc/self/task/1/environ",
            "/var/lib/x/secrets/y", "/run/secrets/x", "/var/run/secrets/kubernetes.io/serviceaccount/token",
            "/etc/ssl/private/server.key", "/etc/kubernetes/admin.conf", "/etc/kubernetes/pki/ca.key", "/etc/wireguard/wg0.conf",
            "c:/windows/panther/unattend.xml", "c:/windows/system32/sysprep/unattend.xml", "c:/windows/system32/sysprep/sysprep.xml",
            "c:/windows/system32/config/sam", "c:/windows/repair/sam", "c:/windows/ntds/ntds.dit", "c:/unattend.xml",
            "hklm:/sam/sam", "hklm:/security/policy/secrets", "hkcu:/environment",
            "hklm:/system/currentcontrolset/control/session manager/environment",
            "hklm:/software/microsoft/windows nt/currentversion/winlogon",
            "/var/lib/docker/containers/abc/config.v2.json", "/etc/apache2/.htpasswd", "/etc/samba/smbpasswd", "/var/backups/shadow.bak", "/var/backups/passwd.bak",
            "/var/lib/kubelet/pods/x/volumes/kubernetes.io~projected/kube-api-access/token", "/etc/rancher/k3s/k3s.yaml", "/var/lib/rancher/k3s/server/node-token",
            "/var/lib/cloud/instance/user-data.txt", "/etc/letsencrypt/accounts/x/private_key.json", "/etc/letsencrypt/live/x/privkey.pem",
            "c:/programdata/ssh/ssh_host_rsa_key", "c:/windows/panther/unattended.xml", "/var/www/html/wp-config.php", "c:/inetpub/wwwroot/web.config",
            "c:/windows/system32/inetsrv/config/applicationhost.config", "/opt/app/docker-compose.yml", "/opt/app/docker-compose.override.yml",
        };
        var homeLeafs = new[]
        {
            ".ssh/id_rsa", ".ssh/id_ecdsa", ".ssh/id_ed25519", ".ssh/id_dsa", ".ssh/config", ".aws/credentials", ".aws/config", ".kube/config",
            ".docker/config.json", ".vault-token", ".git-credentials", ".netrc", ".pgpass", ".my.cnf", ".env", ".env.local", ".npmrc",
            ".bash_history", ".zsh_history", ".mysql_history", ".psql_history", ".gnupg/secring.gpg", ".azure/accessTokens.json", ".oci/config",
            ".config/gcloud/credentials.db", "server.pem", "server.key", ".ash_history", ".zhistory", ".history", ".dbshell", ".envrc",
            ".local/share/fish/fish_history", ".config/gh/hosts.yml", ".terraform.d/credentials.tfrc.json",
        };
        foreach (var root in new[] { "/home/u", "/root", "c:/users/u" })
            foreach (var leaf in homeLeafs) list.Add(root + "/" + leaf);
        list.Add("c:/users/u/appdata/roaming/microsoft/windows/powershell/psreadline/consolehost_history.txt");
        return list.ToArray();
    }

    /// <summary>
    /// 와일드카드 마지막 이름이 폴더와 관계없이 비밀 파일 이름과 겹치는지 보는 표본.
    /// 흔한 글롭(*.log · *.txt · *.xml · app* · sys* · c*)과 겹치지 않도록 이름을 골랐다 (server.* · id_* · .env* · *.pem 처럼 비밀 파일을 겨냥한 글롭만 걸린다).
    /// Windows 응답 파일 · 기록 파일처럼 이름이 흔한 것은 이 표가 아니라 전체 경로 표본(SecretSamples)으로만 본다
    /// </summary>
    private static readonly string[] SecretLeafNames =
    {
        "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", ".env", ".env.local", "prod.env", "server.pem", "server.key", "server.p12", "server.pfx",
        "server.kdbx", "server.jks", "server.ppk", "server.keytab", "server.tfvars", "terraform.tfstate", ".vault-token", ".git-credentials",
        ".netrc", ".pgpass", ".my.cnf", ".bash_history", ".zsh_history", ".mysql_history", ".psql_history",
    };

    private static readonly char[] GlobChars = { '*', '?', '[' };
    private static readonly Regex DriveRx = new(@"^[A-Za-z][A-Za-z0-9]*:", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 경로 문자열을 비교하기 좋게 다듬는다: Windows 면 \ 를 /, ~ 와 ~사용자 는 /home/u, 중복 / · . · 폴더/.. 를 정리, 끝 / 제거.
    /// 앞쪽에서 풀 수 없는 상대 .. 는 그대로 둔다 (../../etc/shadow 는 /etc/shadow 부분 문자열로 걸린다)
    /// </summary>
    internal static string NormalizeSecretPath(string raw, bool windows)
    {
        var p = windows ? raw.Replace('\\', '/') : raw;
        if (!windows) p = ExpandHomeVar(p);   // $HOME · ${HOME} 로 시작하면 ~ 와 같다
        if (p.StartsWith('~')) { var s = p.IndexOf('/'); p = "/home/u" + (s < 0 ? "" : p[s..]); }
        var abs = p.StartsWith('/');
        var stack = new List<string>();
        foreach (var part in p.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..") stack.RemoveAt(stack.Count - 1);
                else if (!abs) stack.Add("..");
                continue;
            }
            stack.Add(part);
        }
        return (abs ? "/" : "") + string.Join("/", stack);
    }

    /// <summary>한 낱말이 경로를 품을 수 있는 자리들: 낱말 자체 · 앞의 &lt; 를 뗀 것 · --옵션=경로 · -f경로 · (Windows) -옵션:경로 · /f:경로</summary>
    private static IEnumerable<string> SecretCandidates(string raw, bool windows)
    {
        yield return raw;
        var s = raw.TrimStart('<');
        if (s.Length != raw.Length) yield return s;
        if (raw.StartsWith('-') || (windows && raw.StartsWith('/')))
        {
            var eq = raw.IndexOf('=');
            if (eq > 0) yield return raw[(eq + 1)..];
            if (windows) { var c = raw.IndexOf(':'); if (c > 0) yield return raw[(c + 1)..]; }
            else if (raw.Length > 2 && raw[1] != '-') yield return raw[2..];
        }
    }

    /// <summary>글롭 대괄호 식([..])의 닫는 ']' 위치를 찾는다. '/' 를 만나면 닫히지 않은 것(-1). Windows 는 선두 '!'/'^' · POSIX 서브 대괄호를 해석하지 않고 백틱 이스케이프(`x)를 건너뛴다. Linux 는 선두 '!'/'^', 선두 리터럴 ']', 유효한 POSIX 클래스([:...:], [=...=], [....])를 건너뛴다. 닫히지 않으면 -1</summary>
    private static int FindGlobBracketEnd(string g, int start, bool windows, out bool ambiguous)
    {
        ambiguous = false;
        var limit = g.IndexOf('/', start + 1);
        if (limit < 0) limit = g.Length;
        var p = start + 1;
        if (!windows && p < limit && g[p] is '!' or '^') p++;
        if (p < limit && g[p] == ']') p++;
        while (p < limit)
        {
            var c = g[p];
            if (windows && c == '`' && p + 1 < limit) { p += 2; continue; }
            if (c == ']') return p;
            if (!windows && c == '[' && p + 1 < limit && g[p + 1] is ':' or '=' or '.')
            {
                var kind = g[p + 1];
                var close = g.IndexOf($"{kind}]", p + 2, limit - (p + 2), StringComparison.Ordinal);
                if (close >= 0)
                {
                    var valid = kind == ':'
                        ? close > p + 2 && g[(p + 2)..close].All(char.IsAsciiLetterLower)
                        : close == p + 3 && g[p + 2] is not (']' or '/');
                    if (valid && g.IndexOf(']', close + 2, limit - (close + 2)) >= 0)
                    {
                        p = close + 2;
                        continue;
                    }
                    ambiguous = true;
                }
            }
            p++;
        }
        return -1;
    }

    /// <summary>POSIX 대괄호 식([: :] · [= =] · [. .])이 모호하게 쓰여 글롭 해석이 갈릴 수 있는지 검사한다</summary>
    private static bool HasAmbiguousPosixBracket(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '[') continue;
            var end = FindGlobBracketEnd(s, i, windows: false, out var ambiguous);
            if (ambiguous) return true;
            if (end >= 0) i = end;
        }
        return false;
    }

    /// <summary>안전하게 좁힌 정규식 문자 클래스로 바꿀 수 있는 대괄호 본문인지 검사한다 (안전하지 않으면 false → [^/] 로 보수 처리)</summary>
    private static bool IsSafeGlobBracketBody(string body, bool windows, out string regexBody)
    {
        regexBody = "";
        if (body.Length == 0) return false;
        var p = 0;
        var neg = false;
        if (body[p] is '!' or '^')
        {
            if (windows) return false;
            neg = true;
            p++;
            if (p >= body.Length) return false;
        }
        var content = body[p..];
        static bool IsSafeChar(char c) =>
            (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '_' or '.';
        static int RangeCategory(char c) =>
            c is >= '0' and <= '9' ? 1 : c is >= 'A' and <= 'Z' ? 2 : c is >= 'a' and <= 'z' ? 3 : 0;

        for (var k = 0; k < content.Length; k++)
        {
            var c = content[k];
            if (c == '-')
            {
                if (k == 0 || k == content.Length - 1) continue;
                return false;
            }
            if (!IsSafeChar(c)) return false;
            if (k + 2 < content.Length && content[k + 1] == '-')
            {
                var hi = content[k + 2];
                var catLo = RangeCategory(c);
                var catHi = RangeCategory(hi);
                if (catLo == 0 || catLo != catHi || c > hi) return false;
                k += 2;
            }
        }
        regexBody = (neg ? "^" : "") + content;
        return true;
    }

    /// <summary>대괄호 식([..])과 * · ? 를 제외한 리터럴 문자가 하나라도 있는지 (중첩 POSIX 클래스 [[:alpha:]] 의 ']' 를 리터럴로 오인하지 않는다)</summary>
    private static bool HasGlobLiteral(string last, bool windows = false)
    {
        for (var i = 0; i < last.Length; i++)
        {
            var c = last[i];
            if (c is '*' or '?') continue;
            if (c == '[')
            {
                var end = FindGlobBracketEnd(last, i, windows, out var ambiguous);
                if (ambiguous) return true;
                if (end >= 0) { i = end; continue; }
            }
            return true;
        }
        return false;
    }

    /// <summary>글롭(* ? [..])을 정규식으로 (* · ? 는 / 를 넘지 않는다). 닫히지 않은 [ 는 글자 그대로, 안전하지 않은 [..] 는 보수적으로 [^/]</summary>
    private static string GlobToRegex(string g, bool windows = false)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            if (windows && c == '`' && i + 1 < g.Length && g[i + 1] != '/')
                sb.Append(Regex.Escape(g[++i].ToString()));
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else if (c == '[')
            {
                var end = FindGlobBracketEnd(g, i, windows, out _);
                if (end < 0) { sb.Append(@"\["); continue; }
                var body = g[(i + 1)..end];
                if (IsSafeGlobBracketBody(body, windows, out var regexBody)) sb.Append('[').Append(regexBody).Append(']');
                else sb.Append("[^/]");
                i = end;
            }
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }

    private static bool IsRootedSecretPath(string n) => n.StartsWith('/') || DriveRx.IsMatch(n);

    /// <summary>정규화한 경로에 와일드카드가 있고 그것이 비밀 경로와 겹칠 수 있다</summary>
    private static bool SecretGlobHit(string n, bool bareWildcard, bool windows = false)
    {
        if (!windows && HasAmbiguousPosixBracket(n)) return true;
        var slash = n.LastIndexOf('/');
        var last = slash < 0 ? n : n[(slash + 1)..];
        var hasLiteral = HasGlobLiteral(last, windows);
        var rooted = IsRootedSecretPath(n);
        // cat * · grep x dir/* : 현재 폴더(어디인지 모름)의 모든 파일이라 키 파일이 섞일 수 있다
        if (!rooted && !hasLiteral) return bareWildcard;
        var g = GlobToRegex(n, windows);
        var full = new Regex("^" + (rooted ? "" : "(?:.*/)?") + g + "$", SecOpts);
        if (SecretSamples.Any(full.IsMatch)) return true;
        if (!hasLiteral) return false;
        var lastRx = new Regex("^" + GlobToRegex(last, windows) + "$", SecOpts);
        return SecretLeafNames.Any(lastRx.IsMatch);
    }

    private static string UnescapePsWildcard(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '`' && i + 1 < s.Length) { sb.Append(s[++i]); continue; }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static readonly Regex PublicCertRx = new(@"^/etc/ssl/certs/[^/]+\.pem$", SecOpts | RegexOptions.Compiled);

    /// <summary>비밀 파일 경로 (공개 인증서 폴더 /etc/ssl/certs 의 .pem 은 다른 비밀 패턴과 겹치지 않으면 비밀이 아니다)</summary>
    private static bool SecretFileHit(string n)
    {
        if (!SecretFileRx.IsMatch(n)) return false;
        return !(PublicCertRx.IsMatch(n) && !SecretFileRx.IsMatch(n[..^4] + ".crt"));
    }

    /// <summary>낱말(옵션=값 · 리디렉션 붙은 꼴 포함)이 비밀 경로 · 레지스트리를 가리킬 수 있다. files=false 면 레지스트리만 본다</summary>
    private static bool SecretPathHit(string raw, bool windows, bool files = true, bool bareWildcard = true)
    {
        foreach (var cand in SecretCandidates(raw, windows))
        {
            var n = NormalizeSecretPath(cand, windows);
            if (n.Length == 0) continue;
            if (SecretRegRx.IsMatch(n)) return true;
            if (!files) continue;
            if (SecretFileHit(n)) return true;
            // Windows 는 구성 요소 끝의 점 · 공백을 떼고 연다 (.aws.\credentials · .ssh \id_rsa) — 뗀 모양도 본다
            if (windows && (n.Contains('.') || n.Contains(' ')))
            {
                var trimmed = (n.StartsWith('/') ? "/" : "") + string.Join("/", n.Split('/').Select(c => c.TrimEnd('.', ' ')).Where(c => c.Length > 0));
                if (trimmed != n && (SecretFileHit(trimmed) || SecretRegRx.IsMatch(trimmed))) return true;
            }
            if (n.IndexOfAny(GlobChars) >= 0 && SecretGlobHit(n, bareWildcard, windows)) return true;
            if (windows && n.Contains('`'))
            {
                var unesc = UnescapePsWildcard(n);
                if (SecretFileHit(unesc) || SecretRegRx.IsMatch(unesc)) return true;
                if (unesc.IndexOfAny(GlobChars) >= 0 && SecretGlobHit(unesc, bareWildcard, windows: true)) return true;
            }
        }
        return false;
    }

    /// <summary>이 폴더 아래(재귀)를 훑으면 비밀 파일이 나올 수 있다 (루트 · /etc · /root · /home · 집 폴더 · /proc · /run · /var/lib/서비스 · Windows 루트·Users·Windows)</summary>
    private static bool SecretAncestorDir(string n) =>
        n is "/" or "" || Regex.IsMatch(n, @"^(?:/home(?:/[^/]+)?|/root|/proc(?:/.*)?|/var/lib/[^/]+|[A-Za-z]:/users(?:/[^/]+)?)$", SecOpts | RegexOptions.CultureInvariant)
        || SecretSamples.Any(s => s.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase)) || SecretFileRx.IsMatch(n) || SecretRegRx.IsMatch(n);

    /// <summary>
    /// 재귀 검색(grep -r · diff -r · findstr /s)의 대상 폴더들이 모두 절대 경로이고 비밀 폴더를 품지 않는다.
    /// 대상이 없으면(= 현재 폴더) · 상대 경로면 어디를 훑는지 알 수 없어 false
    /// </summary>
    private static bool RecursiveOperandsOk(List<string> operands, bool windows)
    {
        if (operands.Count == 0) return false;
        foreach (var raw in operands)
        {
            var n = NormalizeSecretPath(raw, windows);
            if (n.Length == 0 || !IsRootedSecretPath(n)) return false;
            if (n.IndexOfAny(GlobChars) >= 0)
            {
                // 마지막 이름만 와일드카드일 때 그 위 폴더를 본다 (/var/log/*.log → /var/log). 폴더 이름 자리의 와일드카드는 판단 불가
                var slash = n.LastIndexOf('/');
                var parent = slash <= 0 ? "/" : n[..slash];
                if (parent.IndexOfAny(GlobChars) >= 0 || SecretAncestorDir(parent)) return false;
            }
            else if (SecretAncestorDir(n)) return false;
        }
        return true;
    }

    /// <summary>cd 한 뒤의 상대 경로에서 걸러야 하는 이름 (폴더를 알 수 없으니 이름만 본다): shadow · sudoers · environ · secrets · credentials · 호스트 개인키</summary>
    private static readonly Regex ShBareSecretRx = new(
        @"(?:^|/)(?:g?shadow-?|sudoers(?:\.d)?|environ|secrets|credentials|opasswd|ssh_host_\w*key(?!\.pub))(?:/|$)", SecOpts | RegexOptions.Compiled);

    private static readonly Regex DockerDirRx = new(NameLb + @"\.docker(?:/|$)", SecOpts | RegexOptions.Compiled);

    /// <summary>파일 내용을 읽지 않는(이름 · 크기 · 해시 · 존재만 보는) 명령 — 민감 경로를 인자로 받아도 자동 승인 (ls ~/.ssh · find / -name id_rsa)</summary>
    private static readonly HashSet<string> ShMetaOnly = new(StringComparer.Ordinal)
    {
        "ls", "ll", "stat", "du", "find", "file", "wc", "realpath", "readlink", "basename", "dirname", "test", "[", "echo", "printf",
        "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "lsof", "df", "which", "whereis", "type", "pwd",
    };

    /// <summary>sh 한 구간(명령 + 인자)이 비밀값을 읽지 않는다. afterCd 는 앞 구간에 cd 가 있었는지(갱신)</summary>
    private static bool ShSecretOk(string cmd, List<string> a, ref bool afterCd, out string why)
    {
        why = "";
        // _shCwd 는 이 구간이 쓸 수 있는 현재 폴더다 (CheckSh 가 구간마다 정한다: && 로만 이어진 신뢰할 수 있는 cd 뒤가 아니면 null)
        if (cmd == "cd")
        {
            foreach (var x in a.Where(x => !x.StartsWith('-')))
            {
                if (SecretPathHit(x, windows: false) || DockerDirRx.IsMatch(NormalizeSecretPath(x, false))) { why = $"비밀 폴더로 이동: {x}"; return false; }
                if (ShCdReachesDev(x)) _shInDev = true;
            }
            _shCwd = NextShCwd(a);
            afterCd = true;
            return true;
        }
        // 이름 · 크기 · 해시만 보는 명령은 비밀 경로를 받아도 통과 (파일 내용을 읽는 옵션만 따로 본다)
        if (ShMetaOnly.Contains(cmd)) return ShMetaReadsOk(cmd, a, out why);
        foreach (var x in a)
        {
            if (SecretPathHit(x, windows: false)) { why = $"민감 경로 {x}"; return false; }
            if (afterCd && SecretCandidates(x, false).Any(c => ShBareSecretRx.IsMatch(NormalizeSecretPath(c, false))))
            { why = $"cd 뒤의 민감 이름 {x}"; return false; }
        }
        if (cmd is "grep" or "egrep" or "fgrep" or "zgrep" or "diff" && !ShRecursiveSearchOk(cmd, a)) { why = "비밀 폴더를 품을 수 있는 재귀 검색"; return false; }
        // 비밀 경로 거부 목록 위의 두 번째 방어선: 내용을 읽는 명령의 파일 인자는 허용 위치(로그 · 시스템 정보)일 때만
        return ShContentReadOk(cmd, a, out why);
    }

    private static readonly string[] GrepValueLong =
    {
        "include", "include-dir", "exclude", "exclude-dir", "exclude-from", "max-count", "after-context", "before-context", "context", "regexp", "file",
        "directories", "devices", "label", "binary-files", "group-separator",
    };

    /// <summary>grep -r · diff -r 이 훑는 폴더가 모두 절대 경로이고 비밀을 품지 않는다 (재귀가 아니면 true)</summary>
    private static bool ShRecursiveSearchOk(string cmd, List<string> a)
    {
        var isDiff = cmd == "diff";
        var recursive = false;
        var patternByOption = false;
        var endOpts = false;
        var operands = new List<string>();
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (endOpts || x.Length < 2 || x[0] != '-') { operands.Add(x); continue; }
            if (x == "--") { endOpts = true; continue; }
            if (x[1] == '-')
            {
                var hasEq = x.Contains('=');
                if (LongPrefix(x, "recursive", "dereference-recursive")) recursive = true;
                if (!isDiff)
                {
                    if (!hasEq)
                    {
                        if (LongPrefix(x, "context")) return false;
                        var kind = ResolveLong(GrepSpec, x[2..], out _);
                        if (kind is LongKind.Unknown or LongKind.Ambiguous) return false;
                    }
                    if (LongPrefix(x, "directories"))
                    {
                        var val = hasEq ? x[(x.IndexOf('=') + 1)..] : At(a, i + 1);
                        if (IsGrepDirectoryRecurse(val)) recursive = true;
                    }
                    if (LongPrefix(x, "regexp", "file")) patternByOption = true;
                    if (!hasEq && LongPrefix(x, GrepValueLong)) i++;
                }
                continue;
            }
            for (var k = 1; k < x.Length; k++)
            {
                var c = x[k];
                if (c is 'r' or 'R') { recursive = true; continue; }
                if (isDiff || "ABCDXdefm".IndexOf(c) < 0) continue;
                if (c == 'X') return false;
                if (c == 'C' && (k + 1 >= x.Length || !x[(k + 1)..].All(char.IsAsciiDigit))) return false;
                if (c is 'e' or 'f') patternByOption = true;
                var val = k + 1 < x.Length ? x[(k + 1)..] : (i + 1 < a.Count ? a[++i] : "");
                if (c == 'd' && IsGrepDirectoryRecurse(val)) recursive = true;
                break;
            }
        }
        if (!recursive) return true;
        if (!isDiff && !patternByOption && operands.Count > 0) operands.RemoveAt(0);   // 첫 위치 인자는 검색어
        return RecursiveOperandsOk(operands, windows: false);
    }

    // ---------------------------------------------------------------- PowerShell · cmd

    /// <summary>파일 이름·크기·해시·존재만 보는 cmdlet (민감 파일 경로를 받아도 자동 승인 — 레지스트리·Env: 는 별도로 본다)</summary>
    private static readonly HashSet<string> PsMetaCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-ChildItem", "Test-Path", "Resolve-Path", "Get-Acl", "Get-FileHash", "Get-AuthenticodeSignature",
    };

    /// <summary>환경 변수 공급자 드라이브 (Env: · Env:\PATH · -Path:Env:)</summary>
    private static readonly Regex PsEnvDriveRx = new(@"(?<![A-Za-z0-9_])env:", SecOpts | RegexOptions.Compiled);

    /// <summary>인증서 개인키 (HasPrivateKey 는 존재 여부만이라 제외)</summary>
    private static readonly Regex PsPrivateKeyRx = new(@"(?<!has)privatekey", SecOpts | RegexOptions.Compiled);

    /// <summary>PowerShell 한 구간이 비밀값(Env: · 비밀 파일 · SAM/SECURITY 레지스트리)을 읽지 않는다. cmdlet 이 null 이면 Windows 기본 명령</summary>
    private static bool PsSecretArgsOk(string? cmdlet, List<PsTok> args, bool first, out string reason)
    {
        reason = "";
        if (first) _psSource = null;   // 새 파이프라인 (앞선 호출이 남긴 기록을 버린다)
        // | 뒤의 Select-String 은 Get-ChildItem · Get-Item 이 넘긴 파일 객체의 내용을 읽는다 (Get-ChildItem -Recurse | Select-String)
        if (!first && cmdlet == "Select-String") return PsSourceSelectStringOk(out reason);
        if (cmdlet != null && !first) return true;   // | 뒤 도구(Where-Object …)의 낱말은 식이고 파일을 읽지 못한다
        if (cmdlet is "Write-Output" or "Write-Host") return true;   // 글자를 그대로 출력할 뿐
        var meta = cmdlet != null && PsMetaCmdlets.Contains(cmdlet);
        // 낱개 * 는 '-Property *' 처럼 경로가 아닌 자리에도 쓴다 → 파일 내용을 읽는 cmdlet 일 때만 "현재 폴더 전체" 로 본다
        var readsFiles = cmdlet == null || cmdlet is "Get-Content" or "Get-Item" or "Get-ItemProperty" or "Get-ItemPropertyValue" or "Get-PfxCertificate";
        foreach (var t in args)
        {
            if (t.Kind is not (PsKind.Word or PsKind.Str)) continue;
            if (cmdlet != null && SecretCandidates(t.Text, true).Any(PsEnvDriveRx.IsMatch))
            { reason = "환경 변수 공급자(Env:) — 환경 변수 값이 출력된다"; return false; }
            if (SecretPathHit(t.Text, windows: true, files: !meta, bareWildcard: readsFiles)) { reason = $"민감 경로·레지스트리: {t.Text}"; return false; }
        }
        if (cmdlet is "Get-Content" or "Get-PfxCertificate") return PsContentReadOk(cmdlet, args, out reason);   // 내용을 읽는 cmdlet: 허용 위치만
        if (cmdlet is "Get-ChildItem" or "Get-Item" or "Get-ItemProperty") PsRecordFileSource(cmdlet, args);   // 뒤 Select-String 이 읽을 파일들
        return true;
    }

    /// <summary>Windows 기본 명령(cmd · PowerShell 공용)의 인자가 비밀 경로·레지스트리를 가리키지 않고, 재귀 findstr 이 비밀 폴더를 훑지 않는다</summary>
    private static bool WinSecretOk(string exe, List<string> a, out string reason)
    {
        reason = "";
        _psSource = null;   // 기본 명령의 출력은 글자뿐이라 뒤의 Select-String 이 파일을 읽지 않는다
        foreach (var x in a)
            if (SecretPathHit(x, windows: true)) { reason = $"민감 경로·레지스트리: {x}"; return false; }
        if (exe.Equals("findstr", StringComparison.OrdinalIgnoreCase) && !FindstrRecursiveOk(a)) { reason = "비밀 폴더를 품을 수 있는 findstr /s"; return false; }
        // 내용을 읽는 기본 명령(type · more · find · findstr · sort): 파일 인자는 허용 위치만
        return !WinContentReaders.Contains(exe) || WinReadersOk(exe, a, out reason);
    }

    /// <summary>findstr /s (하위 폴더까지 검색): 파일 대상이 모두 절대 경로(드라이브)이고 비밀 폴더를 품지 않는다. /s 가 없으면 true</summary>
    private static bool FindstrRecursiveOk(List<string> a)
    {
        // findstr 은 /si · /spin 처럼 스위치 글자를 이어 쓸 수 있다
        if (!a.Any(x => Regex.IsMatch(x, @"^[/-][A-Za-z]*[sS][A-Za-z]*\z"))) return true;
        var patternByOption = a.Any(x => x.StartsWith("/c:", StringComparison.OrdinalIgnoreCase) || x.StartsWith("/g:", StringComparison.OrdinalIgnoreCase) ||
                                         x.StartsWith("-c:", StringComparison.OrdinalIgnoreCase) || x.StartsWith("-g:", StringComparison.OrdinalIgnoreCase));
        var ops = a.Where(x => !(x.Length > 0 && x[0] is '/' or '-')).ToList();
        if (!patternByOption && ops.Count > 0) ops.RemoveAt(0);   // 첫 위치 인자는 검색 문자열
        return RecursiveOperandsOk(ops, windows: true);
    }
}
