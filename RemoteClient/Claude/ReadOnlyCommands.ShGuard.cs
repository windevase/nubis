// sh 판정 보조 (8차 5회) — 구간 구분자 · cd 신뢰 · /dev 대상 · 표준 입력 대기 · 리디렉션 낱말 · kubectl describe 허용 목록
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

public static partial class ReadOnlyCommands
{
    // ================================================================ $HOME

    /// <summary>$HOME · ${HOME} 로 시작하는 경로(바로 뒤가 끝이거나 /)를 ~ 로 바꾼다. $HOMEX 같은 다른 변수는 그대로 둔다</summary>
    internal static string ExpandHomeVar(string p)
    {
        var len = p.StartsWith("${HOME}", StringComparison.Ordinal) ? 7 : p.StartsWith("$HOME", StringComparison.Ordinal) ? 5 : 0;
        if (len == 0) return p;
        var rest = p[len..];
        return rest.Length == 0 || rest[0] == '/' ? "~" + rest : p;
    }

    // ================================================================ 구간 나누기 (구분자 기록)

    /// <summary>
    /// sh 명령을 (따옴표 안 구분자는 무시하고) 구간으로 나누되, 각 구간 앞의 구분자("" 처음 · "&amp;&amp;" · "||" · ";" · "|")를 함께 돌려준다.
    /// 빈 구간이 끼어 구분자가 겹치면(문법 오류) ";" 로 본다 — 신뢰하지 않는 쪽
    /// </summary>
    private static List<(string Text, string Sep)> SplitShSegments(string s)
    {
        var parts = new List<(string, string)>();
        var sb = new StringBuilder();
        var sep = "";
        char quote = '\0';
        void Cut(string next)
        {
            var t = sb.ToString().Trim();
            sb.Clear();
            if (t.Length > 0) { parts.Add((t, sep)); sep = next; }
            else sep = ";";
        }
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0') { sb.Append(c); if (c == quote) quote = '\0'; continue; }
            if (BothQuotes.IndexOf(c) >= 0) { quote = c; sb.Append(c); continue; }
            var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
            if (two == "&&") { Cut("&&"); i++; continue; }
            if (two == "||") { Cut("||"); i++; continue; }
            if (c == '|') { Cut("|"); continue; }
            if (c is ';' or '\n') { Cut(";"); continue; }
            sb.Append(c);
        }
        var last = sb.ToString().Trim();
        if (last.Length > 0) parts.Add((last, sep));
        return parts;
    }

    // ================================================================ 리디렉션 낱말

    private static readonly Regex RedirWordRx = new(@"^(?:(?:[0-9]|&)?>>?/dev/null|2>&1|1>&2)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RedirOpRx = new(@"^(?:[0-9]|&)?>>?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 따옴표 밖 공백 구분 토큰 중 '>' 를 포함하는 모든 토큰이 독립된 RedirWordRx 이거나
    /// 독립된 RedirOpRx 다음 토큰이 정확히 "/dev/null" 인지 확인한다 (붙여 쓴 리디렉션·변형 거부).
    /// </summary>
    private static bool ShRedirectTokensOk(string seg)
    {
        var bareTokens = StripQuoted(seg).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < bareTokens.Length; i++)
        {
            var tok = bareTokens[i];
            if (!tok.Contains('>')) continue;
            if (RedirWordRx.IsMatch(tok)) continue;
            if (RedirOpRx.IsMatch(tok) && i + 1 < bareTokens.Length && bareTokens[i + 1] == "/dev/null") { i++; continue; }
            return false;
        }
        return true;
    }

    /// <summary>
    /// 버리는 리디렉션(2&gt;&amp;1 · 2&gt;/dev/null · &gt;/dev/null · &gt; /dev/null)은 인자가 아니다 — CheckSh 가 따로 허용하므로 인자 검사에서 뺀다
    /// (systemctl status nginx 2&gt;&amp;1 · hostname 2&gt;/dev/null 이 유닛 이름·알 수 없는 인자로 오인되지 않게)
    /// </summary>
    private static List<string> StripRedirectWords(List<(string Text, bool Quoted)> args)
    {
        var res = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var x = args[i];
            if (!x.Quoted && RedirWordRx.IsMatch(x.Text)) continue;
            if (!x.Quoted && RedirOpRx.IsMatch(x.Text) && i + 1 < args.Count && !args[i + 1].Quoted && args[i + 1].Text == "/dev/null") { i++; continue; }
            res.Add(x.Text);
        }
        return res;
    }

    /// <summary>따옴표 밖에 와일드카드(* ? [)가 든 낱말들 (따옴표를 벗긴 글자, TokensWithQuote 와 같은 규칙으로 나눔)</summary>
    private static HashSet<string> ShBareGlobWords(string seg)
    {
        var res = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        var glob = false;
        char quote = '\0';
        foreach (var c in seg + " ")
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else sb.Append(c); continue; }
            if (BothQuotes.IndexOf(c) >= 0) { quote = c; continue; }
            if (c is ' ' or '\t' or '\n' or '\r') { if (glob) res.Add(sb.ToString()); sb.Clear(); glob = false; continue; }
            if (c is '*' or '?' or '[') glob = true;
            sb.Append(c);
        }
        return res;
    }

    /// <summary>따옴표 안에 ] 가 있다 — 벗긴 글자로는 [ ] 묶음이 어디서 닫히는지 알 수 없다 (/[a']'n]et = net)</summary>
    private static bool ShQuotedClose(string seg) => QuotedRx.Matches(seg).Any(m => m.Value.Contains(']'));

    /// <summary>
    /// 따옴표 밖에서 연 [ ] 묶음 안에 따옴표로 감싼 글자가 있다: ["^"c] 의 ^ 와 [a']'c] 의 ] 는 글자인데 따옴표를 벗기면 묶음의 뜻이 달라져
    /// 펼쳐질 이름을 판정할 수 없다. 묶음 밖의 따옴표(app[1-2]/"my dir")는 해당 없다
    /// </summary>
    private static bool ShQuoteInBracket(string seg)
    {
        char quote = '\0';
        var open = -1;   // 묶음 안에서 지나온 글자 수 (-1 = 묶음 밖)
        foreach (var c in seg)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (BothQuotes.IndexOf(c) >= 0) { if (open >= 0) return true; quote = c; }
            else if (c is ' ' or '\t' or '\n' or '\r' or '/') open = -1;
            else if (open < 0) { if (c == '[') open = 0; }
            else if (c == ']' && open > 0) open = -1;   // 맨 앞의 ] 는 글자
            else if (open > 0 || c is not ('^' or '!')) open++;
        }
        return false;
    }

    // ================================================================ /dev 아래 대상 (메타 명령도 거부)

    [ThreadStatic] private static bool _shInDev;

    /// <summary>
    /// 앞의 cd 들이 옮겼을 수 있는 폴더 (글자 그대로, 와일드카드 포함). 현재 폴더를 확실히 모를 때(_shCwd == null) 상대 경로를 이 모두와 합쳐 본다
    /// (cd /; wc dev/sda · cd /[d]ev &amp;&amp; wc sda). cd 가 실패했을 수도 있어 앞의 후보를 버리지 않는다.
    /// 처음 폴더를 모르는 상대 cd 는 상대 경로 그대로 둔다 (/run 에서 cd shm; wc ../zero)
    /// </summary>
    [ThreadStatic] private static List<string>? _shCdBases;

    /// <summary>현재 폴더(_shCwd)를 알 때, 그것을 글자대로 접기 전의 경로 (cd /var/run &amp;&amp; cd ../dev → /var/run/../dev)</summary>
    [ThreadStatic] private static string? _shCwdRaw;

    /// <summary>
    /// 접은 현재 폴더와 함께 봐야 하는 접기 전 경로 (필요 없으면 null). bash 는 글자대로 접은 폴더가 없으면 적힌 그대로 다시 옮긴다
    /// (cd /var/run/../dev → /var/dev 가 없어 /dev · cd /proc/net/../cwd → /proc/PID/cwd).
    /// .. 뒤에 이름이 더 없으면(cd /srv/app/.. · cd ..) 접은 폴더는 지나온 폴더의 위 폴더라 언제나 있다 → 다시 옮기지 않는다
    /// </summary>
    private static string? ShCwdRetry()
    {
        if (_shCwd == null || _shCwdRaw == null) return null;
        var c = _shCwdRaw.Split('/').Where(x => x.Length > 0 && x != ".").ToList();
        var up = c.IndexOf("..");
        return up >= 0 && c.Skip(up).Any(x => x != "..") ? _shCwdRaw : null;
    }

    /// <summary>cd 의 대상을 후보에 더한다. 후보가 너무 많아 버렸으면 false (글자로 계산한 현재 폴더도 믿지 않는다)</summary>
    private static bool ShAddCdBase(string raw)
    {
        var bases = _shCdBases ??= new List<string>();
        var p = ExpandHomeVar(raw);
        if (p.Contains('$')) return true;   // 모르는 변수는 ShCdReachesDev 가 본다
        foreach (var b in p.StartsWith('/') || p.StartsWith('~') || bases.Count == 0 ? new List<string> { p } : bases.Select(b => b + "/" + p).ToList())
            if (!bases.Contains(b)) bases.Add(b);
        if (bases.Count <= 32) return true;
        bases.Clear();
        _shInDev = true;   // 상대 cd 를 거듭해 후보가 너무 많다 → 어디든 될 수 있다고 본다
        return false;
    }

    private static readonly string[] ProcLinkNames = { "root", "cwd", "exe", "fd", "task", "map_files" };

    /// <summary>
    /// 경로가 장치나 끝나지 않는 파일에 닿을 수 있다: /dev 아래(/dev/null 제외) · /proc/PID/root 같은 링크(ProcLinkRx) · /proc/kmsg · /proc/kcore · 추적 폴더의 trace_pipe.
    /// 조각마다 와일드카드가 그 이름으로 펼쳐질 수 있는지 본다 (/[d]ev/zero · /d*/sda · /???/zero). 링크 뒤의 .. 는 글자대로 접히지 않아
    /// (/var/run/../dev = /dev) .. 바로 뒤의 조각도 맨 앞처럼 보고, /proc · /sys 안에서 .. 로 되돌아온 것(/proc/self/../kmsg)도 그 바로 아래처럼,
    /// /proc 안의 .. 바로 뒤는 PID 폴더 바로 아래처럼도 본다 (/proc/net/../cwd = /proc/PID/cwd). .. 뒤라도 이름을 더 지난 dev 는 보통 폴더다 (../logs/dev/app.log).
    /// Debian 의 /run/shm 은 /dev/shm 링크라 거기서 올라간 곳은 /dev 다 (/run/shm/../zero).
    /// 폴더 자체(/dev · /d*)는 해당 없다. endless=false 면 끝나지 않는 파일(kmsg · kcore · trace_pipe)은 보지 않는다 (내용을 열지 않는 명령)
    /// </summary>
    internal static bool ReachesDevice(string raw, string? cwd = null, bool literalStar = false, bool quotedClose = false, bool endless = true)
    {
        var p = ExpandHomeVar(raw);
        if (!p.StartsWith('/') && !p.StartsWith('~') && cwd != null) p = cwd + "/" + p;
        if (p.StartsWith('~'))
        {
            // bash: ~+ 는 현재 폴더 · ~- 는 직전 폴더 · ~1 은 폴더 스택 → 어디인지 모른다
            if (p.Length > 1 && (p[1] is '+' or '-' || char.IsAsciiDigit(p[1]))) return true;
            var s = p.IndexOf('/');
            var (user, rest) = s < 0 ? (p[1..], "") : (p[1..s], p[s..]);
            // 다른 계정의 홈은 / 일 수 있고(nobody) Debian 의 sys 는 /dev 다. 내 홈(~)은 보통 폴더로 본다 (~/dev/app/*.c)
            if (user.Length > 0 && ReachesDevice((user == "sys" ? "/dev" : "") + rest, null, literalStar, quotedClose, endless)) return true;
            p = "/home/u" + rest;
        }
        var c = p.Split('/').Where(x => x.Length > 0 && x != ".").ToList();
        bool May(int i, string name) => i < c.Count && GlobMayBe(c[i], name, literalStar, quotedClose);
        bool Below(int top, int j) => j == top + 1 || (j > top + 1 && May(j - 1, ".."));   // j 가 top 폴더 바로 아래일 수 있다
        // /proc/PID 의 링크 이름. /proc/net 은 PID 가 아니라 그런 링크가 없다 (wc -l /proc/net/*)
        bool ProcAt(int j) => (c[j] != "net" && ProcLinkNames.Any(x => May(j + 1, x))) || (endless && j == c.Count - 1 && (May(j, "kmsg") || May(j, "kcore")));
        // i 번째가 /dev/shm 으로 가는 링크일 때, 그 뒤의 어떤 조각이 /dev 바로 아래일 수 있다. lo · hi 는 shm 폴더에서 내려간 깊이의 범위 (-1 = /dev)
        bool ClimbsFromShm(int i)
        {
            int lo = 0, hi = 0;
            for (var j = i + 1; j < c.Count && hi >= -1; j++)
            {
                if (c[j] == "..") { lo--; hi--; continue; }
                if (lo <= -1) return true;
                if (May(j, "..")) lo--; else lo++;
                hi++;
            }
            return false;
        }
        for (var i = 0; i < c.Count; i++)
        {
            // shm 이 /run 바로 아래일 수 있다: /run/shm · /var/run/shm · /var/lock/../shm · 폴더를 모르는 상대 경로의 맨 앞
            if (May(i, "shm") && (i == 0 ? !p.StartsWith('/') : May(i - 1, "run") || May(i - 1, "..")) && ClimbsFromShm(i)) return true;
            // 앞 조각이 .. 일 수 있다 → 이 조각이 / 바로 아래일 수 있다
            if (i == 0 ? p.StartsWith('/') : May(i - 1, ".."))
            {
                if (i + 1 < c.Count && May(i, "dev") && !(i + 2 == c.Count && c[i] == "dev" && c[i + 1] == "null")) return true;
                if (May(i, "proc")) for (var j = i + 1; j < c.Count; j++) if ((Below(i, j) && ProcAt(j)) || (May(j - 1, "..") && ProcLinkNames.Any(x => May(j, x)))) return true;
                if (endless && May(i, "sys"))
                {
                    var t = i + 1;
                    while (t < c.Count && !(Below(i, t) && May(t, "kernel"))) t++;
                    for (t++; t < c.Count && !May(t, "tracing");) t++;
                    for (var k = t + 1; k < c.Count; k++) if (May(k, "trace_pipe") || May(k, "trace_pipe_raw")) return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// 인자로 적은 경로를 열지 않는 명령 (이름 · 메타데이터만 보거나, 이름 · 번호 · 하위 명령만 받는다): ls -l /dev/sd* · ls /proc/1234/fd · lsblk /dev/sda · vmstat -p /dev/sda1.
    /// 여기 없는 명령은 모두 ShDevPathsOk 를 거친다 — 여는 명령만 나열했더니 blkid · who · uptime · pgrep -F 가 빠져 있었다(/dev/watchdog 은 열기만 해도 재부팅될 수 있다).
    /// 내용을 읽는 명령(ShReadSpecs)과 last · dmesg · ss 의 파일 옵션은 ReadAllowedLinux 가 같은 규칙(ReachesDevice)으로 본다
    /// </summary>
    private static readonly HashSet<string> ShNoDeviceOpen = new(StringComparer.Ordinal)
    {
        "ls", "ll", "stat", "readlink", "realpath", "basename", "dirname", "test", "[", "which", "whereis", "type", "command", "pwd",
        "echo", "printf", "true", "false", "tr", "seq", "sleep",
        "lsblk", "findmnt", "mount", "swapon", "vmstat", "iostat", "last", "lastb", "dmesg", "ps", "ss",
        "systemctl", "service", "journalctl", "docker", "podman", "kubectl", "rpm", "dpkg", "dpkg-query", "ip",
        "id", "groups", "getent", "pidof", "pstree", "w", "lastlog", "loginctl", "hostnamectl", "timedatectl", "localectl", "pip", "pip3",
        "sysctl", "ethtool", "ifconfig", "arp", "ping", "traceroute", "tracepath", "nslookup", "dig", "host", "chronyc", "lspci", "lsusb", "lscpu", "lsmem",
        "date", "top", "free", "sar", "mpstat", "pidstat",
    };

    /// <summary>프로세스의 root · cwd · fd 는 /dev 의 장치로 이어질 수 있다 (/proc/self/root/dev/zero · /proc/self/fd/0)</summary>
    private static readonly Regex ProcLinkRx = new(@"^/proc/[^/]+/(?:root|cwd|exe|fd|task|map_files)(?:/|$)", ReadOpts);

    /// <summary>df · blkid 의 대상으로 받는 블록 장치 · /dev/shm (오래된 df 는 대상을 열어 본다 — /dev/watchdog 은 열기만 해도 재부팅된다).
    /// /dev/볼륨그룹/논리볼륨 은 이름만으로 문자 장치(/dev/input/event0 · /dev/char/10:130)와 가릴 수 없어, 커널 · udev 가 폴더 이름으로 쓰지 않는 vg… · …-vg · 배포판 설치 기본 이름만 받는다</summary>
    private static readonly Regex DfDeviceRx = new(
        @"^/dev/(?:(?:s|v|xv|h)d[a-z]{1,3}[0-9]{0,3}|nvme[0-9]+n[0-9]+(?:p[0-9]+)?|mmcblk[0-9]+(?:p[0-9]+)?|md[0-9]+(?:p[0-9]+)?|loop[0-9]+(?:p[0-9]+)?|dm-[0-9]+|sr[0-9]+|(?:zram|nbd|rbd|bcache)[0-9]+(?:p[0-9]+)?|root|shm|(?:mapper|md)/[A-Za-z0-9_.+-]+|disk/(?:by-[a-z]+|azure)/[A-Za-z0-9_.:+-]+" +
        @"|(?:vg[0-9]*|vg[_-][A-Za-z0-9_.+-]+|[A-Za-z0-9_.+]+-vg|rhel|centos|rocky|almalinux|fedora|ol)/[A-Za-z0-9_.+-]+)$", ReadOpts);

    private static bool UnderDev(string n) => n.StartsWith("/dev/", StringComparison.Ordinal);

    /// <summary>cd 의 대상이 /dev 이거나 그 아래로 이어질 수 있다 (이후의 상대 경로가 장치가 될 수 있음)</summary>
    private static bool ShCdReachesDev(string raw, bool quotedClose)
    {
        var n = LinuxResolve(raw, _shCwd);
        if (n.Length == 0) return raw.Contains("dev", StringComparison.OrdinalIgnoreCase) || raw.Contains("..", StringComparison.Ordinal);   // $변수가 든 경로
        if (n.StartsWith('/')) return n == "/dev" || UnderDev(n) || ProcLinkRx.IsMatch(n);
        // 현재 폴더를 모르는 상태의 상대 경로: .. 로 올라가거나 dev 라는 이름이면 /dev 에 닿을 수 있다
        return n.StartsWith("..", StringComparison.Ordinal) || n.Split('/').Any(c => c.Equals("dev", StringComparison.OrdinalIgnoreCase) ||
            GlobMayBe(c, "dev", quotedClose: quotedClose) || GlobMayBe(c, "..", quotedClose: quotedClose));
    }

    /// <summary>옵션 묶음에 붙여 쓴 절대 경로의 앞부분</summary>
    private static readonly Regex GluedPathRx = new("^[-+][A-Za-z0-9]+(?=/)", ReadOpts);

    /// <summary>낱말에서 경로일 수 있는 부분: 일반 낱말 · &lt; 를 뗀 것 · --옵션=값 의 값 · -f/경로 · +D/경로 (붙여 쓴 절대 경로). -la 같은 옵션 낱말 자체는 경로가 아니다</summary>
    private static IEnumerable<string> DevCandidates(string x)
    {
        if (!x.StartsWith('-'))
        {
            yield return x;
            if (x.StartsWith('<')) yield return x.TrimStart('<');
            if (x.StartsWith('+') && GluedPathRx.Match(x) is { Success: true } plus) yield return x[plus.Length..];   // lsof +D/경로 · +wD/경로
            yield break;
        }
        if (x.StartsWith("--", StringComparison.Ordinal)) { var eq = x.IndexOf('='); if (eq > 0) yield return x[(eq + 1)..]; yield break; }
        if (GluedPathRx.Match(x) is { Success: true } glued) yield return x[glued.Length..];
    }

    /// <summary>
    /// 경로를 여는 명령은 크기·해시·종류만 보더라도 대상이 /dev 아래(/dev/null 제외)면 거부한다: wc · md5sum 은 /dev/zero 를 끝없이 읽고 /dev/watchdog · /dev/ttyS0 은 열기만 해도 부작용이 있다.
    /// 정규화한 경로로 보므로 /dev/shm/../zero · /dev/zer[o] · /dev/z* 도 걸리고, 폴더 이름을 와일드카드로 적은 것(/[d]ev/zero)은 ReachesDevice 가 본다. 폴더 자체(/dev)는 허용
    /// </summary>
    private static bool ShDevPathsOk(string cmd, List<string> a, HashSet<string> bareGlobs, bool quotedClose, out string why)
    {
        why = "";
        if (ShNoDeviceOpen.Contains(cmd) || ShReadSpecs.ContainsKey(cmd)) return true;
        if (cmd == "pgrep") a = OptionValues(a, "F", "dgGPstuUrO", "pidfile").ToList();   // 나머지는 이름 패턴 (pgrep -f /dev/sda1)
        // du 는 대상의 크기만 보고 내용을 열지 않는다 (du -sh /proc/*). 목록 파일을 읽는 옵션(-X /proc/km*)이나 링크를 따라가는 -L(/proc/PID/root 로 나간다)이 있으면 뺀다
        var endless = cmd != "du" || a.Any(x => ShortHas(x, "XL") || (LongPrefix(x, "exclude-from", "files0-from", "dereference") && x != "--exclude" && !x.StartsWith("--exclude=", StringComparison.Ordinal)));
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var literalStar = !bareGlobs.Contains(x);   // 따옴표 안의 * 는 펼쳐지지 않는다 (Automount.cs 와 같은 기준)
            // du --exclude=/proc/* 는 이름과 비교만 한다. 따옴표가 없어도 셸이 낱말 전체("--exclude=" 로 시작하는 폴더)로 펼치려 해 글자 그대로 남는다
            if (cmd == "du" && IsNamePattern(cmd, a, i)) continue;
            var namePattern = literalStar && IsNamePattern(cmd, a, i);   // find -path "/*/x" 도 이름과 비교만 한다
            foreach (var cand in DevCandidates(x))
            {
                if (cand.Length == 0 || cand == "-") continue;
                var n = LinuxResolve(cand, _shCwd);
                if (cmd is "df" or "blkid" && DfDeviceRx.IsMatch(n)) continue;
                bool bad;
                if (n.Length == 0) bad = cand.Contains('$') && (cand.Contains("..", StringComparison.Ordinal) || cand.Contains("dev", StringComparison.OrdinalIgnoreCase));
                else if (n.StartsWith('/')) bad = (UnderDev(n) && n != "/dev/null") || ProcLinkRx.IsMatch(n);
                else bad = (n.StartsWith("..", StringComparison.Ordinal) && n.Split('/').Any(c => c is "dev" or "proc")) || (!x.StartsWith('-') && _shInDev);   // /dev 안으로 cd 한 뒤의 상대 경로 (cwd 를 모를 때)
                if (!bad && !namePattern)
                {
                    var bases = cand.StartsWith('/') ? null : _shCwd == null ? _shCdBases : ShCwdRetry() is { } retry ? new List<string> { retry } : null;
                    bad = ReachesDevice(cand, _shCwd, literalStar, quotedClose, endless) || (bases != null && bases.Any(b => ReachesDevice(cand, b, literalStar && !b.Contains('*'), quotedClose, endless)));
                }
                if (bad) { why = $"/dev 아래 장치(끝나지 않거나 열면 부작용이 있는 대상): {x}"; return false; }
            }
        }
        return true;
    }

    // ================================================================ 표준 입력을 기다리는 명령

    private static readonly HashSet<string> ShStdinFilters = new(StringComparer.Ordinal)
    {
        "cat", "tac", "head", "tail", "grep", "egrep", "fgrep", "zgrep", "zcat", "bzcat", "xzcat", "wc", "cut", "tr", "column", "nl", "rev",
        "fold", "sort", "uniq", "awk", "gawk", "mawk", "jq", "base64", "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "numfmt",
        "diff", "cmp",
    };

    /// <summary>표준 입력을 읽지 않는 것이 분명한 셸 내장 · 출력 명령 — 파이프 뒤에 와도 된다</summary>
    private static readonly HashSet<string> ShIgnoresStdin = new(StringComparer.Ordinal) { "echo", "printf", "true", "false", "test", "[", "sleep", "clear" };

    /// <summary>awk 프로그램이 BEGIN { … } 하나뿐이다 (입력을 읽지 않고 끝난다)</summary>
    private static bool AwkBeginOnly(List<string> a)
    {
        string? prog = null;
        for (var i = 0; i < a.Count; i++)
        {
            var x = a[i];
            if (x is "-F" or "-v") { i++; continue; }
            if (x.Length > 1 && x[0] == '-') continue;
            prog = x;
            break;
        }
        return prog != null && new AwkSimpleProgram(prog).OnlyBegin();   // 중괄호를 세면 문자열 안의 { } 에 속는다
    }

    /// <summary>
    /// 파이프의 첫 구간(앞이 | 가 아닌 구간)에서 파일 인자가 없는 필터 명령은 표준 입력(터미널)을 기다리며 끝나지 않는다 (cat · grep x · wc -l · tail -n 5 …).
    /// awk 는 BEGIN 만 있으면 · jq 는 -n 이면 (input · inputs 가 없을 때) 입력을 읽지 않는다. 파일 인자 '-' 는 표준 입력이다
    /// </summary>
    private static bool ShWaitsStdin(string cmd, List<string> a)
    {
        if (!ShStdinFilters.Contains(cmd)) return false;
        if (cmd == "tr") return true;   // tr 은 파일을 받지 않는다
        if (cmd == "jq" && a.Any(x => ShortHas(x, "n") || LongPrefix(x, "null-input")) && !a.Any(x => JqInputRx.IsMatch(x))) return false;
        var stdinOnlySpecs = new Dictionary<string, ReadSpec>(StringComparer.Ordinal)
        {
            ["wc"] = new() { LongPath = S("files0-from"), LongFlag = S("bytes chars lines max-line-length words") },
            ["numfmt"] = new()
            {
                ShortValue = "d",
                LongValue = S("delimiters field format from from-unit grouping header padding round suffix to to-unit invalid"),
                LongFlag = S("debug zero-terminated"),
            },
        };
        List<string> operands;
        if (ShReadSpecs.TryGetValue(cmd, out var sp) || stdinOnlySpecs.TryGetValue(cmd, out sp))
            _ = ShReadOperands(sp, a, out _, out operands, out _);
        else
            operands = a.Where(x => !x.StartsWith('-') || x == "-").ToList();
        if (cmd is "awk" or "gawk" or "mawk" && operands.Count == 0 && AwkBeginOnly(a)) return false;
        if (cmd == "diff") return operands.Contains("-");
        if (cmd == "cmp") return operands.Count < 2 || operands.Contains("-");
        return operands.Count == 0 || operands.All(o => o == "-");
    }

    // ================================================================ kubectl describe (허용 목록)

    /// <summary>describe 가 환경 변수·ConfigMap 값을 내지 않는 리소스 종류 (이름 · 단수/복수 · 약칭)</summary>
    // storageclass 는 뺐다: Parameters 를 그대로 찍는다 (glusterfs 의 restuserkey 는 비밀번호)
    // ingress · ingressclass · pv 도 뺐다: 주석(nginx snippet 의 Authorization 헤더)과 FlexVolume · CSI 옵션을 그대로 찍는다. 목록은 kubectl get 으로 본다.
    // service · node · namespace 의 주석도 그대로 나오지만 아주 흔한 조회라 두고 한계로 적었다 (docs/guide)
    private static readonly HashSet<string> KubectlDescribeKinds = new(StringComparer.Ordinal)
    {
        "node", "nodes", "no", "namespace", "namespaces", "ns", "service", "services", "svc",
        "persistentvolumeclaim", "persistentvolumeclaims", "pvc",
        "endpoints", "ep", "event", "events", "ev",
        "networkpolicy", "networkpolicies", "netpol", "resourcequota", "resourcequotas", "quota", "limitrange", "limitranges", "limits",
        "poddisruptionbudget", "poddisruptionbudgets", "pdb", "horizontalpodautoscaler", "horizontalpodautoscalers", "hpa",
        "priorityclass", "priorityclasses", "pc",
    };

    /// <summary>종류 뒤에 적은 판 · 그룹 (svc.v1 · hpa.v2.autoscaling). 다른 그룹의 같은 이름(Knative 의 services.serving.knative.dev)은 spec 의 환경 변수까지 나온다</summary>
    private static readonly Regex KubectlCoreGroupRx = new(@"^(?:v[0-9][a-z0-9]*(?:\.|\z))?(?:(?:networking|discovery|events|scheduling)\.k8s\.io|policy|autoscaling)?\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool KubectlDescribeKindOk(string kind)
    {
        var parts = kind.ToLowerInvariant().Split('.', 2);
        return KubectlDescribeKinds.Contains(parts[0]) && (parts.Length == 1 || KubectlCoreGroupRx.IsMatch(parts[1]));
    }

    /// <summary>
    /// kubectl get 의 기본 표에 비밀이 없는 내장 종류 (단수 · 복수 · 약칭) 와 묶음 all. 표의 칸은 서버가 정하므로 모르는 종류(CRD · 집계 API)는 승인 창으로 —
    /// OpenShift 의 oauthclients 는 SECRET 칸, Harvester 의 settings 는 VALUE 칸(TLS 개인키)에 값이 그대로 나온다
    /// </summary>
    private static readonly HashSet<string> KubectlGetKinds = new(S(
        "all pod pods po service services svc node nodes no namespace namespaces ns event events ev endpoints ep endpointslice endpointslices " +
        "configmap configmaps cm serviceaccount serviceaccounts sa persistentvolume persistentvolumes pv persistentvolumeclaim persistentvolumeclaims pvc " +
        "replicationcontroller replicationcontrollers rc resourcequota resourcequotas quota limitrange limitranges limits componentstatus componentstatuses cs podtemplate podtemplates " +
        "deployment deployments deploy replicaset replicasets rs statefulset statefulsets sts daemonset daemonsets ds controllerrevision controllerrevisions " +
        "job jobs cronjob cronjobs cj horizontalpodautoscaler horizontalpodautoscalers hpa poddisruptionbudget poddisruptionbudgets pdb " +
        "ingress ingresses ing ingressclass ingressclasses networkpolicy networkpolicies netpol role roles rolebinding rolebindings clusterrole clusterroles " +
        "clusterrolebinding clusterrolebindings storageclass storageclasses sc volumeattachment volumeattachments csidriver csidrivers csinode csinodes " +
        "csistoragecapacity csistoragecapacities priorityclass priorityclasses pc runtimeclass runtimeclasses lease leases " +
        "customresourcedefinition customresourcedefinitions crd crds apiservice apiservices certificatesigningrequest certificatesigningrequests csr " +
        "validatingwebhookconfiguration validatingwebhookconfigurations mutatingwebhookconfiguration mutatingwebhookconfigurations " +
        "validatingadmissionpolicy validatingadmissionpolicies validatingadmissionpolicybinding validatingadmissionpolicybindings " +
        "flowschema flowschemas prioritylevelconfiguration prioritylevelconfigurations"), StringComparer.Ordinal);

    /// <summary>get 에 적을 수 있는 내장 그룹 (deployments.apps · ing.v1.networking.k8s.io). 다른 그룹의 같은 이름은 다른 종류다 (services.serving.knative.dev)</summary>
    private static readonly Regex KubectlGetGroupRx = new(@"^(?:v[0-9][a-z0-9]*(?:\.|\z))?(?:apps|batch|policy|autoscaling|extensions|" +
        @"(?:networking|rbac\.authorization|storage|scheduling|coordination|discovery|events|node|admissionregistration|apiextensions|apiregistration|certificates|" +
        @"flowcontrol\.apiserver|metrics)\.k8s\.io)?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool KubectlGetKindOk(string kind)
    {
        var parts = kind.ToLowerInvariant().Split('.', 2);
        return KubectlGetKinds.Contains(parts[0]) && (parts.Length == 1 || KubectlGetGroupRx.IsMatch(parts[1]));
    }

    /// <summary>
    /// kubectl get · describe 는 허용한 리소스 종류만: 첫 위치 인자가 종류(쉼표 목록 · 종류.그룹)이거나, 모든 위치 인자가 종류/이름 꼴. 이름에는 , · / 가 없어야 한다.
    /// operands 는 ShOptionsOk 가 옵션 값을 뗀 낱말이고 맨 앞이 하위 명령이다
    /// </summary>
    private static bool KubectlKindsOk(List<string> operands, string sub, Func<string, bool> kindOk)
    {
        if (operands.Count < 2 || operands[0] != sub) return false;
        var pos = operands.Skip(1).ToList();
        if (pos[0].Contains('/')) return pos.All(p => p.Split('/').Length == 2 && p.Split('/')[1].Length > 0 && !p.Contains(',') && kindOk(p.Split('/')[0]));
        return pos[0].Split(',').All(kindOk) && pos.Skip(1).All(n => !n.Contains(',') && !n.Contains('/'));
    }
}
