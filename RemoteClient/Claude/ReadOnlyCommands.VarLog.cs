// /var/log 안의 파일 이름 판정 — 로그 모양 이름만 자동으로 읽는다
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    /// <summary>
    /// /var/log 안에서 로그로 보는 이름 (맨 뒤의 번호 · 날짜 · old · 압축은 떼고 본다): *.log · *.out · *.err · access_log 꼴 · 배포판이 정한 이름(syslog · messages · secure …) ·
    /// 메일의 mail.err 꼴 · 삼바의 log.smbd · 감사 · 접속 기록 JSON(eve.json) · PostgreSQL 의 csv. 그 밖의 이름(env · shadow · token.jwt · kube.config)은 앱이 둔 설정이나 키일 수 있다.
    /// 로그 내용에 찍힌 비밀(cloud-init-output.log 의 초기 비밀번호 등)은 이름으로 알 수 없다 — docs/guide 의 한계
    /// </summary>
    private static readonly Regex VarLogNameRx = new(
        @"^(?:.*\.(?:log|out|err|stdout|stderr)|(?:.+[._-])?logs?|(?:mail|news|kern|daemon|cron|auth|user|syslog)\.(?:crit|warn|warning|notice|info|debug)" +
        @"|syslog|messages|secure|maillog|mail|cron|spooler|boot|dmesg|debug|daemon|kern|warn|localmessages|faillog|lastlog|wtmp|btmp|tallylog|sulog|udev|xferlog" +
        @"|mainlog|rejectlog|paniclog|sar?[0-9]{2}|access|error|stdout|stderr|current|log\.(?:smbd|nmbd|winbindd|wb-[a-z0-9-]+)" +
        @"|(?:.+[._-])?logs?(?:[._-][0-9]+)*\.(?:json|jsonl|ndjson|csv|txt)|(?:eve|app|access|errors?|audit|events?)(?:[._-][0-9]+)*\.(?:json|jsonl|ndjson)" +
        @"|postgresql(?:-[a-z]{3})?(?:[._-][0-9]+)*\.csv)" +
        @"(?:[._-](?:[0-9][0-9TZ]*|old|bak|prev|current))*(?:\.(?:gz|bz2|xz|zst|lz4|z))?\z", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>
    /// 로그가 아니라 설정 · 비밀값 파일인 이름 (config.yml · credentials.json · dump.sql.gz · token). 재귀 검색 대상과 와일드카드는 이 목록으로 거르고,
    /// 이름을 그대로 적은 파일에는 로그 이름 규칙(VarLogNameRx) 앞의 두 번째 방어선이다. 로그 형태 이름(password-reset.log)은 해당 없다
    /// </summary>
    private static readonly Regex VarLogNotLogRx = new(
        @"^(?:.*\.(?:ya?ml|sql|dump|conf|cnf|cfg|ini|env|properties|toml)|(?:.*[._-])?(?:tokens?|credentials?|secrets?|passwords?|passwd|passphrase|api[_-]?key|private[_-]?key|kubeconfig|user-data)(?:\.(?:json|txt|xml))?" +
        @"|(?:.*[._-])?(?:config|settings)\.(?:json|xml))(?:\.(?:gz|bz2|xz|bak|old|orig|save|[0-9]+))*$", ReadOpts | RegexOptions.IgnoreCase);

    /// <summary>와일드카드가 로그가 아닌 이름으로 펼쳐질 수 있는지 보는 표본 (글자가 하나라도 든 와일드카드만: config.* · cred*)</summary>
    private static readonly string[] VarLogNotLogSamples =
    {
        "config.yml", "config.yaml", "config.json", "credentials", "credentials.json", "secrets.json", "secret", "token", "dump.sql", "password", "user-data",
        "env", "shadow", "token.jwt", "kube.config", "vault.json", "authorized_keys", "settings.py", "config.php", "service-account.json", "users.json", "history",
    };

    /// <summary>
    /// 설정 · 비밀값 이름이거나 설치 기록 폴더 안: 자동 설치 응답 파일(계정 해시 · 키)이 함께 있다 (autoinstall-user-data). 그 안의 *.log 는 로그 이름 규칙으로 허용된다
    /// </summary>
    private static bool VarLogNotLog(string n)
    {
        if (n == "/var/log/installer" || n.StartsWith("/var/log/installer/", StringComparison.Ordinal)) return true;
        var last = n[(n.LastIndexOf('/') + 1)..];
        if (VarLogNotLogRx.IsMatch(last)) return true;   // *.yml 처럼 끝이 정해진 와일드카드 포함
        if (last.IndexOfAny(GlobChars) < 0 || !last.Any(char.IsAsciiLetterOrDigit) || VarLogGlobOk(last)) return false;
        var rx = new Regex("^" + GlobToRegex(last) + "$", RegexOptions.CultureInvariant);
        return VarLogNotLogSamples.Any(rx.IsMatch);
    }

    /// <summary>앞이나 뒤의 고정된 글자만으로 로그 이름인 와일드카드 (syslog* · access.log.* · *.log.gz)</summary>
    private static bool VarLogGlobOk(string last)
    {
        var head = last[..last.IndexOfAny(GlobChars)].TrimEnd('.', '_', '-');
        var tail = last[(last.LastIndexOfAny(GlobChars) + 1)..];
        return VarLogNameRx.IsMatch(head) || VarLogNameRx.IsMatch("x" + tail);
    }

    /// <summary>
    /// 재귀가 아닌 읽기: 이름을 그대로 적었으면 로그 모양 이름만. 여러 파일을 훑는 와일드카드(* · app*)는 설정 · 비밀값 이름의 표본으로 펼쳐지지 않으면 허용한다 —
    /// 폴더를 통째로 훑는 조회(cat /var/log/* · grep -r … /var/log)는 어떤 이름이 있는지 알 수 없다 (docs/guide 의 한계)
    /// </summary>
    private static bool VarLogNameOk(string n)
    {
        if (VarLogNotLog(n)) return false;
        var last = n[(n.LastIndexOf('/') + 1)..];
        return last.IndexOfAny(GlobChars) >= 0 ? VarLogGlobOk(last) || VarLogBroadGlobRx.IsMatch(last) : VarLogNameRx.IsMatch(last);
    }

    /// <summary>여러 파일을 훑는 와일드카드: * · app* · [0-9][0-9]* · *.gz · *.1. 한 파일을 돌려 적은 꼴(appsettings.jso[n] · gcp-key.* · wallet.da?)은 아니다</summary>
    private static readonly Regex VarLogBroadGlobRx = new(@"^(?:[^.]*\*[^.]*|\*\.(?:[0-9]+|gz|bz2|xz|zst|lz4))\z", ReadOpts);
}
