using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

/// <summary>
/// 다른 사용자(보통 root) 권한의 SFTP — 터미널이 sudo su - 로 전환했을 때 SFTP 패널이 따라가는 데 쓴다.
/// 터미널의 SSH 연결 위에서 sudo 로 sftp-server 를 실행해 SFTP 를 연다 (SSH.NET 포크의 SftpServerCommand, 다시 인증하지 않음).
///  1) sudo -n 으로 비밀번호 없이 되는지 본다 (NOPASSWD).
///  2) 비밀번호가 필요하면 로그인 비밀번호 → (틀리면·없으면) 사용자 입력으로 sudo -k -S 를 확인한다.
///     확인은 입력을 닫은 채로 해서, 틀려도 1번만 실패한다 (계정 잠금·sudo 실패 누적 방지). 틀리면 같은 연결에서는 누가 부르든
///     (패널 · MCP · 닫을 때의 업로드) 다시 보내지 않는다. 답이 없었던 것은 틀린 것이 아니므로 자동으로만 안 보낸다 (<see cref="Attempts"/>).
///  3) 확인한 비밀번호를 sftp-server 앞에 한 줄 보내 연다. -k 로 sudo 캐시를 무시해 항상 비밀번호를 읽게 한다
///     (캐시가 있으면 sudo 가 묻지 않아 비밀번호 줄이 SFTP 데이터로 들어가 깨진다).
/// sudo 권한 없이 su - (root 비밀번호)로 전환한 경우는 지원하지 않는다 — su 는 비밀번호에 tty 가 필요해 SFTP 데이터가 깨진다.
/// </summary>
public static class SudoSftp
{
    internal const string ServerTag = "NUBIS_SFTP=";
    internal const string HomeTag = "NUBIS_HOME=";

    /// <summary>
    /// sftp-server 위치 찾기: sshd_config 의 Subsystem 경로 → 배포판별 기본 경로. 로그인 셸이 무엇이든 같게 /bin/sh 로 실행한다.
    /// 안의 작은따옴표는 <see cref="Quote"/> 가 처리한다 — 손으로 이스케이프하면 C# 이 먼저 풀어 인용이 깨진다
    /// </summary>
    internal static string FindServerCommand(string tag = ServerTag) => "/bin/sh -c " + Quote(
        "p=$(awk '$1==\"Subsystem\" && $2==\"sftp\" {print $3; exit}' /etc/ssh/sshd_config 2>/dev/null); " +
        "for c in \"$p\" /usr/lib/openssh/sftp-server /usr/libexec/openssh/sftp-server /usr/lib/ssh/sftp-server /usr/libexec/sftp-server /usr/lib/sftp-server; do " +
        $"case \"$c\" in /*) [ -f \"$c\" ] && [ -x \"$c\" ] && {{ printf \"\\n{tag}%s\\n\" \"$c\"; exit 0; }};; esac; done; exit 1");

    /// <summary>sh 작은따옴표 인용</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>사용자 이름으로 쓸 수 있는 값인가 (명령에 들어가므로 엄격하게)</summary>
    public static bool IsValidUser(string user) =>
        user.Length is > 0 and <= 32 && System.Text.RegularExpressions.Regex.IsMatch(user, "^[a-z_][a-z0-9_.-]*\\$?$");

    // 확인도 실제로 쓸 명령(sftp-server)으로 한다 — sudoers 가 sftp-server 에만 NOPASSWD 를 준 경우 "true" 로 물으면
    // 비밀번호가 필요하다고 나와, 비밀번호 줄을 보냈다가 sftp-server 가 그 줄을 SFTP 데이터로 받아 연결이 깨진다.
    // sftp-server 는 입력이 EOF 면 바로 0 으로 끝난다 → 끝 코드 0 = 그 명령을 그 방식으로 실행할 수 있음
    public static string ProbeCommand(string user, string server) => $"sudo -n -u {Quote(user)} {Quote(server)} </dev/null";
    /// <summary>표준 입력: 비밀번호 한 줄 + EOF — 맞으면 sftp-server 가 EOF 를 읽고 0 으로 끝난다</summary>
    public static string CheckPasswordCommand(string user, string server) => $"sudo -k -S -p '' -u {Quote(user)} {Quote(server)}";
    public static string HomeCommand(string user) => HomeCommand(user, HomeTag);

    internal static string HomeCommand(string user, string tag) =>
        "/bin/sh -c " + Quote($"h=$(getent passwd {Quote(user)} | cut -d: -f6) && printf '\\n{tag}%s\\n' \"$h\"");   // fish · csh 는 h=$(…) 를 모른다

    public static string ServerCommand(string server, string user, bool withPassword) =>
        withPassword ? $"sudo -k -S -p '' -u {Quote(user)} {Quote(server)}" : $"sudo -n -u {Quote(user)} {Quote(server)}";

    /// <summary>sudo 오류 메시지를 영문(C 로캘)으로 고정해 서버 로캘과 무관하게 판별한다</summary>
    internal static string WithNeutralLocale(string command) => "env LC_ALL=C " + command;

    /// <summary>비밀번호에 줄바꿈(\r/\n)이 포함됐는가 — sudo -S 에 한 줄로 보낼 수 없음</summary>
    public static bool HasNewline(string? password) =>
        password != null && (password.Contains('\r') || password.Contains('\n'));

    /// <summary>sudo -n 실패가 "비밀번호가 필요함" 때문인가 (그 외는 비밀번호로도 안 됨)</summary>
    public static bool NeedsPassword(string stderr) =>
        stderr.Contains("password is required", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("interactive authentication is required", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("interaction is required", StringComparison.OrdinalIgnoreCase) ||   // sudo-rs 0.2.11+ 의 noninteractive_auth
        stderr.Contains("terminal is required", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("비밀번호가 필요", StringComparison.Ordinal) || stderr.Contains("암호가 필요", StringComparison.Ordinal);

    /// <summary>sudo 비밀번호가 틀려서 실패했나 (그 외 사유는 다른 비밀번호로 다시 해도 소용없음)</summary>
    public static bool IsWrongPassword(string stderr) => SaysWrongPassword(stderr) && !IsExpired(stderr);

    /// <summary>"password is expired" · "Password expired" · "Account expired" · "unable to change expired password". "will expire" 같은 예고는 만료된 것이 아니다</summary>
    private const string ExpiredText = @"(?:\b(?:password|account) (?:(?:is|has) )?expired\b|\bexpired password\b|(?:비밀번호|암호|계정)[가이] 만료)";
    private static readonly Regex ExpiredNotice = new(ExpiredText, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>sudo 가 직접 쓴 만료 글 — 비밀번호를 확인한 뒤에만 나온다</summary>
    private static readonly Regex SudoExpiredNotice = new(@"^sudo: .*?" + ExpiredText, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>sudo · sudo-rs 가 비밀번호를 거절한 글. 만료 안내에도 있는 "try again" 만으로는 보지 않는다</summary>
    private static readonly Regex Refusal = new(@"\bsorry, try again\b|\bincorrect (?:password|authentication) attempt|\bauthentication failed, try again\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 비밀번호는 맞았는데 계정이나 비밀번호가 만료되어 실패했나 — sudo 는 비밀번호를 확인한 뒤에 만료를 본다. 안내가 "…expired, reset your password and try again" 이라
    /// 틀린 것으로 보이기 쉽다. 틀렸다는 글이 먼저 나왔으면 틀린 비밀번호다. sudo 가 쓴 줄이 아니면 비밀번호와 상관없이 늘 나오는 안내문("If your password has expired, …")일 수 있어,
    /// 뒤에 거절된 글이 있으면 틀린 것으로 본다. sudo 가 쓴 만료 글 뒤의 "Sorry, try again" 은 만료도 실패한 시도로 세는 예전 sudo 의 것이다
    /// </summary>
    internal static bool IsExpired(string stderr)
    {
        if (SudoExpiredNotice.Match(stderr) is { Success: true } own) return !SaysWrongPassword(stderr[..own.Index]);
        return ExpiredNotice.Match(stderr) is { Success: true } m && !SaysWrongPassword(stderr[..m.Index]) && !Refusal.IsMatch(stderr, m.Index);
    }

    private static bool SaysWrongPassword(string stderr) =>
        stderr.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("incorrect authentication attempt", StringComparison.OrdinalIgnoreCase) ||   // sudo-rs 의 passwd_tries=1 은 이 글만 쓴다
        stderr.Contains("try again", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("no password was provided", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("다시 시도", StringComparison.Ordinal) ||
        stderr.Contains("잘못된 암호", StringComparison.Ordinal) ||
        stderr.Contains("잘못된 비밀번호", StringComparison.Ordinal) ||
        stderr.Contains("인증 실패", StringComparison.Ordinal) ||
        stderr.Contains("암호가 맞지", StringComparison.Ordinal) ||
        stderr.Contains("비밀번호가 맞지", StringComparison.Ordinal) ||
        stderr.Contains("암호가 제공되지", StringComparison.Ordinal) ||
        stderr.Contains("비밀번호가 제공되지", StringComparison.Ordinal);

    /// <summary>
    /// "account is locked" · "account locked" · "account temporary locked" · "account has been locked" · "account is currently locked out" 등.
    /// 모듈마다 조동사와 부사만 다르다. "will be locked" 같은 예고는 잠긴 것이 아니다
    /// </summary>
    private static readonly Regex LockNotice = new(@"\baccount (?:(?:is|was|has been) )?(?:(?:now|currently|temporarily|temporary) )?locked\b|계정이 잠", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 계정이 잠겨 비밀번호를 확인하지 못했나 (pam_faillock · pam_tally2 · Samba pam_winbind 의 안내) — 맞는 비밀번호도 이렇게 실패한다.
    /// 틀렸다는 글이 먼저 나왔으면 이번에 틀려서 잠긴 것이므로 틀린 비밀번호다. tty 가 없으면 sudo 는 PAM 의 안내(PAM_TEXT_INFO)를
    /// 표준 출력에 쓴다 — 표준 오류의 "try again" 과는 순서를 알 수 없으므로, 거기에 있으면 잠긴 것으로 본다
    /// </summary>
    internal static bool IsLocked(string stderr, string stdout = "")
    {
        return Says(stderr) || Says(stdout);
        static bool Says(string text)
        {
            var m = LockNotice.Match(text);
            return m.Success && !IsWrongPassword(text[..m.Index]);
        }
    }

    /// <summary>sudo 오류(stderr)를 사용자에게 보일 원인으로. stdout 은 계정 잠금 안내를 찾는 데만 쓴다</summary>
    /// <param name="passwordSent">비밀번호를 보낸 명령의 결과인지. sudo -n 은 보내지 않으므로 틀렸다는 글(예전 sudo-rs 의 passwd_tries=1)이 나와도 원문을 보인다</param>
    public static string Explain(string stderr, string stdout = "", bool passwordSent = true)
    {
        var s = stderr.Trim();
        if (s.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase) || s.Contains("may not run sudo", StringComparison.OrdinalIgnoreCase))
            return L.T("이 계정은 sudo 권한이 없습니다. (su 로 전환한 경우 SFTP 는 따라갈 수 없습니다)");
        if (s.Contains("not allowed to execute", StringComparison.OrdinalIgnoreCase))
            return L.T("sudo 설정이 sftp-server 실행을 허용하지 않습니다.");
        if (s.Contains("must have a tty", StringComparison.OrdinalIgnoreCase) || s.Contains("requiretty", StringComparison.OrdinalIgnoreCase))
            return L.T("서버의 sudo 설정(requiretty)이 터미널 없는 실행을 막고 있습니다.");
        if (IsLocked(s, stdout)) return L.T("서버가 계정을 잠가 두어 sudo 비밀번호를 확인하지 못했습니다.");
        if (IsExpired(s)) return L.T("서버의 계정이나 비밀번호가 만료되었거나 서버의 sudo PAM 설정에 문제가 있어 sudo 를 쓸 수 없습니다. 터미널에서 비밀번호를 바꿨으면 다시 연결하세요. 그래도 안 되면 서버 관리자에게 문의하세요.");
        if (passwordSent && IsWrongPassword(s)) return L.T("sudo 비밀번호가 틀렸습니다.");
        if (s.Contains("unknown user", StringComparison.OrdinalIgnoreCase))
            return L.T("서버에 없는 사용자입니다.");
        var first = s.Split('\n')[0].Trim();
        return first.Length > 0 ? L.F("sudo 실패: {0}", first) : L.T("sudo 실패");
    }

    /// <summary>실패 사유 (화면에 보임)</summary>
    public sealed class SudoException(string message) : Exception(message);

    /// <summary>
    /// 사용자 user 권한의 SFTP 를 연다. 터미널 연결(shell) 위에서만 — 공유할 수 없으면 SudoException.
    /// askPassword: sudo 비밀번호 입력 (취소하면 null). 확인된 비밀번호는 cachedPassword 로 돌려준다(재연결용).
    /// </summary>
    public static (SftpClient Client, string Home, string? Password) Open(
        SshClient? shell, string user, string loginPassword, string? cachedPassword, Func<string, string?> askPassword)
    {
        if (!IsValidUser(user)) throw new SudoException(L.F("사용자 이름을 알 수 없습니다: {0}", user));
        if (!SharedSftpClient.Supported || shell is not { IsConnected: true })
            throw new SudoException(L.T("터미널 연결을 공유할 수 없어 다른 사용자 권한으로 열 수 없습니다."));

        return OpenOn(new Server(shell, c => Run(shell, c), (server, pw) => CheckPassword(shell, user, server, pw), (c, preamble) => OpenServer(shell, c, preamble)),
            user, loginPassword, cachedPassword, askPassword);
    }

    /// <summary>서버와 주고받는 동작 (테스트에서 바꿔 끼움)</summary>
    /// <param name="Connection">SSH 연결 — 비밀번호 확인 결과를 연결마다 기억한다</param>
    /// <param name="Run">명령 실행</param>
    /// <param name="Check">(sftp-server 경로, 비밀번호) 확인</param>
    /// <param name="Start">(명령, 먼저 보낼 바이트) 로 SFTP 열기</param>
    internal sealed record Server(object Connection, Func<string, (int Exit, string Output, string Error)> Run,
        Func<string, string, (int Exit, string Output, string Error)> Check, Func<string, byte[]?, SftpClient> Start);

    /// <summary>비밀번호를 확인해 본 결과</summary>
    private enum Attempt
    {
        None,
        /// <summary>통과한 적이 있다</summary>
        Passed,
        /// <summary>맞는지 모른다: 답이 없었거나, 계정이 잠겨 있었거나, 계정 · 비밀번호가 만료됐거나, 통과했던 것이 거절됐다(글 없이 잠긴 계정). 자동으로는 다시 보내지 않고, 사용자가 직접 입력하면 보낸다</summary>
        Unsure,
        /// <summary>틀렸다 — 누가 부르든 다시 보내지 않는다</summary>
        Refused,
    }

    /// <summary>한 연결에서 확인해 본 (사용자, 비밀번호) 의 결과. 비밀번호는 연결마다 다른 키의 해시로만 남긴다</summary>
    private sealed class Attempts
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly Dictionary<string, Attempt> _seen = [];
        private readonly HashSet<string> _passed = [];
        public string Of(string user, string password) => user + ":" + Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(password)));
        public Attempt this[string key] => _seen.GetValueOrDefault(key);
        public void Passed(string key) { _seen[key] = Attempt.Passed; _passed.Add(key); }
        public void Refused(string key) => _seen[key] = _passed.Contains(key) ? Attempt.Unsure : Attempt.Refused;
        /// <summary>맞는지 확인하지 못했다(답이 없음 · 잠긴 계정 · 만료) — 통과한 적이 있는 비밀번호면 그대로 둔다</summary>
        public void Unanswered(string key) { if (this[key] == Attempt.None) _seen[key] = Attempt.Unsure; }
    }

    private static readonly ConditionalWeakTable<object, Attempts> AttemptsOn = new();

    /// <summary>
    /// 비밀번호를 한 번 확인한다. 이 연결에서 이미 거절된 것이면(typed 가 아니면 맞는지 모르는 것도) 보내지 않고 Result 가 null, Before 가 그 까닭.
    /// 동시에 부르면 차례로 — 같은 비밀번호를 겹쳐 보내지 않게
    /// </summary>
    /// <param name="typed">사용자가 방금 직접 입력한 비밀번호</param>
    private static ((int Exit, string Output, string Error)? Result, Attempt Before) CheckOnce(Server on, string user, string server, string password, bool typed)
    {
        var attempts = AttemptsOn.GetOrCreateValue(on.Connection);
        lock (attempts)
        {
            var key = attempts.Of(user, password);
            var before = attempts[key];
            if (before == Attempt.Refused || before == Attempt.Unsure && !typed) return (null, before);
            try
            {
                var r = on.Check(server, password);
                if (r.Exit == 0) attempts.Passed(key);
                else if (IsLocked(r.Error, r.Output) || IsExpired(r.Error)) attempts.Unanswered(key);   // 잠긴 동안의 시도도 실패로 세는 서버가 있다 — 자동으로 되풀이하지 않는다
                else if (IsWrongPassword(r.Error)) attempts.Refused(key);
                return (r, before);
            }
            catch (SshOperationTimeoutException) { attempts.Unanswered(key); throw; }
        }
    }

    /// <summary>채널을 열지 못했을 때 다시 해 보기까지의 시간 (테스트에서 줄임)</summary>
    internal static TimeSpan ChannelRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>첫 명령: 패널이 방금 닫은 SFTP 채널의 자리를 서버가 아직 비우지 않았으면(MaxSessions 2) 한 번 더. 아직 sudo 를 부르기 전이라 실패가 쌓이지 않는다</summary>
    private static (int Exit, string Output, string Error) RunFirst(Server on, string command)
    {
        try { return on.Run(command); }
        catch (SshException ex) when (ex is not (SshConnectionException or SshOperationTimeoutException))
        {
            Thread.Sleep(ChannelRetryDelay);
            return on.Run(command);
        }
    }

    /// <summary>sftp-server 는 입력이 바로 끝나면 아무것도 쓰지 않는다. 다른 글이 섞이면 SFTP 응답으로 읽혀 한참 기다리다 실패하므로 열지 않는다 (글은 보이지 않는다 — 무엇이 들었는지 모른다)</summary>
    private static void RequireQuiet(string output)
    {
        if (output.Length > 0)
            throw new SudoException(L.T("서버가 명령을 실행할 때 안내문을 함께 출력해 sudo 로 SFTP 를 열 수 없습니다. 서버의 PAM 안내문이나 셸 시작 파일(.bashrc 등)의 출력을 확인하세요."));
    }

    private static SudoException NoAnswer() => new(L.T("서버가 제때 응답하지 않아 sudo 로 SFTP 를 열지 못했습니다."));

    internal static (SftpClient Client, string Home, string? Password) OpenOn(
        Server on, string user, string loginPassword, string? cachedPassword, Func<string, string?> askPassword)
    {
        // SSH.NET 의 시간 초과 문구에는 실행한 명령 전체가 들어 있다
        try { return OpenCore(on, user, loginPassword, cachedPassword, askPassword); }
        catch (SshOperationTimeoutException) { throw NoAnswer(); }
    }

    private static (SftpClient Client, string Home, string? Password) OpenCore(
        Server on, string user, string loginPassword, string? cachedPassword, Func<string, string?> askPassword)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var serverTag = $"NUBIS_SFTP_{nonce}=";
        var homeTag = $"NUBIS_HOME_{nonce}=";
        var serverRun = RunFirst(on, FindServerCommand(serverTag));
        var server = ParseServerPath(serverRun.Exit, serverRun.Output, serverTag)
            ?? throw new SudoException(L.T("서버에서 sftp-server 를 찾지 못했습니다."));
        var homeRun = on.Run(HomeCommand(user, homeTag));
        var home = ParseHomePath(homeRun.Exit, homeRun.Output, user, homeTag);

        // 1) 비밀번호 없이
        var probe = on.Run(WithNeutralLocale(ProbeCommand(user, server)));
        if (probe.Exit == 0)
        {
            RequireQuiet(probe.Output);
            return (Start(ServerCommand(server, user, false), null), home, null);
        }
        if (!NeedsPassword(probe.Error)) throw new SudoException(Explain(probe.Error, passwordSent: false));

        // 2) 비밀번호 확인: 저장해 둔 것 → 로그인 비밀번호 → 사용자 입력 (각각 한 번씩만)
        string? password = null;
        string? lastError = null;
        foreach (var candidate in new[] { cachedPassword, loginPassword }.Distinct())
        {
            if (string.IsNullOrEmpty(candidate) || HasNewline(candidate)) continue;
            var (checkedNow, before) = CheckOnce(on, user, server, candidate, typed: false);
            if (checkedNow is not { } r)
            {
                if (before == Attempt.Refused) lastError = "";   // 맞는지 모르는 것은 틀렸다고 하지 않는다
                continue;
            }
            if (r.Exit == 0) { RequireQuiet(r.Output); password = candidate; break; }
            lastError = r.Error;
            if (IsLocked(r.Error, r.Output) || !IsWrongPassword(r.Error)) throw new SudoException(Explain(r.Error, r.Output));
        }
        if (password == null)
        {
            var typed = askPassword(lastError == null ? "" : L.T("sudo 비밀번호가 틀렸습니다."))
                ?? throw new SudoException(L.T("sudo 비밀번호 입력이 취소되었습니다."));
            if (HasNewline(typed)) throw new SudoException(L.T("sudo 비밀번호에 줄바꿈 문자를 사용할 수 없습니다."));
            if (CheckOnce(on, user, server, typed, typed: true).Result is not { } r) throw new SudoException(L.T("sudo 비밀번호가 틀렸습니다."));
            if (r.Exit != 0) throw new SudoException(Explain(r.Error, r.Output));
            RequireQuiet(r.Output);
            password = typed;
        }

        // 3) 확인한 비밀번호를 앞에 보내고 sftp-server 실행
        var preamble = Encoding.UTF8.GetBytes(password + "\n");
        try { return (Start(ServerCommand(server, user, true), preamble), home, password); }
        finally { CryptographicOperations.ZeroMemory(preamble); }

        SftpClient Start(string command, byte[]? first)
        {
            var client = on.Start(WithNeutralLocale(command), first);
            if (client is SharedSftpClient shared) shared.RunAsHome = home;
            return client;
        }
    }

    private static SftpClient OpenServer(SshClient shell, string command, byte[]? preamble)
    {
        try
        {
            return SharedSftpClient.TryOpen(shell, command, preamble)
                ?? throw new SudoException(L.T("터미널 연결이 끊겼습니다."));
        }
        catch (SharedSftpClient.ServerCommandException ex)
        {
            throw StartFailure(ex, preamble);
        }
    }

    /// <summary>sudo sftp-server 를 시작하지 못한 이유. preamble 이 없으면 비밀번호를 보내지 않은 것이다</summary>
    internal static Exception StartFailure(SharedSftpClient.ServerCommandException ex, byte[]? preamble) =>
        ex.ServerError is not { Length: > 0 } && ex.InnerException is SshOperationTimeoutException ? NoAnswer()
            : new SudoException(ex.ServerError is { Length: > 0 } err ? Explain(err, passwordSent: preamble != null) : L.F("sudo 실패: {0}", ex.Message));

    /// <summary>EOF 직전의 마지막 비어 있지 않은 줄만 태그로 파싱해 배너 스푸핑을 막는다</summary>
    internal static string? ParseTaggedLine(int exit, string output, string tag)
    {
        if (exit != 0) return null;
        var last = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .LastOrDefault(l => l.Length > 0);
        if (last == null || !last.StartsWith(tag, StringComparison.Ordinal)) return null;
        var value = last[tag.Length..].Trim();
        if (value.Any(char.IsControl)) return null;
        return value;
    }

    internal static string? ParseServerPath(int exit, string output, string tag = ServerTag)
    {
        var server = ParseTaggedLine(exit, output, tag);
        if (string.IsNullOrEmpty(server) || !server.StartsWith('/')) return null;
        return server;
    }

    internal static string ParseHomePath(int exit, string output, string user, string tag = HomeTag)
    {
        var home = ParseTaggedLine(exit, output, tag);
        if (!string.IsNullOrEmpty(home) && home.StartsWith('/')) return home;
        return user == "root" ? "/root" : "/home/" + user;
    }

    private const long MaxCommandOutputBytes = 64 * 1024;
    private const int RetainOutputBytes = (int)MaxCommandOutputBytes;

    private static (int Exit, string Output, string Error) ExecCapped(SshCommand cmd, Task exec)
    {
        var cap = new CappedProbeOutput(MaxCommandOutputBytes);
        void OnExceeded() { try { cmd.CancelAsync(); } catch { } }
        var outTask = Task.Run(() => cap.Drain(cmd.OutputStream, RetainOutputBytes, OnExceeded));
        var errTask = Task.Run(() => cap.Drain(cmd.ExtendedOutputStream, RetainOutputBytes, OnExceeded));
        try
        {
            // EndExecute 는 쓰지 않는다 — Result 를 만들며 OutputStream 을 같이 읽어 위의 Drain 과 출력을 나눠 가진다 (가끔 출력이 비던 문제)
            exec.GetAwaiter().GetResult();
        }
        catch when (cap.Exceeded)
        {
            // 한도 초과로 취소됨
        }
        finally
        {
            try { cmd.OutputStream.Dispose(); cmd.ExtendedOutputStream.Dispose(); } catch { }
            try { Task.WaitAll([outTask, errTask], TimeSpan.FromSeconds(5)); } catch { }
        }
        var output = outTask.IsCompletedSuccessfully ? Encoding.UTF8.GetString(outTask.Result) : "";
        var error = errTask.IsCompletedSuccessfully ? Encoding.UTF8.GetString(errTask.Result) : "";
        var exit = cap.Exceeded ? -1 : (cmd.ExitStatus ?? -1);
        return (exit, output, error);
    }

    private static (int Exit, string Output, string Error) Run(SshClient shell, string command)
    {
        using var cmd = shell.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(15);
        var exec = SshCommandStart.Run(cmd);
        return ExecCapped(cmd, exec);
    }

    /// <summary>비밀번호 한 줄을 넣고 입력을 닫는다 — 틀리면 sudo 가 다음 줄 대신 EOF 를 읽고 바로 끝난다(실패 1회)</summary>
    private static (int Exit, string Output, string Error) CheckPassword(SshClient shell, string user, string server, string password)
    {
        if (HasNewline(password)) throw new SudoException(L.T("sudo 비밀번호에 줄바꿈 문자를 사용할 수 없습니다."));
        using var cmd = shell.CreateCommand(WithNeutralLocale(CheckPasswordCommand(user, server)));
        cmd.CommandTimeout = TimeSpan.FromSeconds(30);
        var exec = SshCommandStart.Run(cmd);
        var bytes = Encoding.UTF8.GetBytes(password + "\n");
        try
        {
            using var input = cmd.CreateInputStream();
            input.Write(bytes, 0, bytes.Length);
        }
        catch
        {
            // 서버가 채널을 먼저 닫아도 아래에서 오류 출력을 읽어 원인을 돌려준다
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
        return ExecCapped(cmd, exec);
    }
}
