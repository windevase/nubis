using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Nubis;

/// <summary>
/// WinRM(WS-Management) 원격 명령 실행. 5986(HTTPS) 우선, 실패하면 5985(HTTP + NTLM 메시지 암호화)로 재시도 —
/// 단 5985 폴백은 사설·루프백·링크로컬 주소에서만 (<see cref="WinRmPolicy"/>).
/// PowerShell Invoke-Command 와 달리 로컬 TrustedHosts 설정이 필요 없다.
/// </summary>
public static class WinRm
{
    public const int HttpsPort = 5986;
    public const int HttpPort = 5985;
    private const int MaxOutput = 8000;
    /// <summary>Receive 한 번이 서버에서 기다리는 최대 시간(초). 남은 제한 시간이 이보다 짧으면 그만큼만</summary>
    internal const int MaxReceiveWaitSec = 20;
    /// <summary>셸 삭제 한 번(재시도 포함 각각)의 제한 시간</summary>
    private static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(10);
    internal const string ShellCleanupFailedNote = "원격 셸 정리 실패(유휴 제한까지 남을 수 있음)";

    /// <summary>
    /// 응답 하나를 메모리에 받는 최대 크기. 정상 응답은 MaxEnvelopeSize(512000) 안이다 —
    /// HttpClient 기본값(2GB)이면 잘못된 서버·중간자가 끝없는 본문으로 메모리를 채울 수 있다
    /// </summary>
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly XNamespace S = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Rsp = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell";
    private static readonly XNamespace Wsman = "http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd";
    private const string ShellUri = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";
    private const string DoneState = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/CommandState/Done";

    /// <summary>여러 Windows 서버에 병렬 실행 (같은 계정 묶음은 1대 먼저 확인해 AD 계정 잠금 방지)</summary>
    public static async Task<List<ExecResult>> RunAsync(IEnumerable<HostEntry> hosts, string command, bool powershell, int timeoutSec, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(10);
        var list = hosts.ToList();
        var results = await SshExec.RunGroupsAsync(list, CredentialKey, async h =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var outcome = new SshExec.AuthOutcome();
                var r = await RunOneAsync(h, command, powershell, timeoutSec, ct, outcome);
                return (r, outcome.Value);
            }
            finally { gate.Release(); }
        });
        return results.ToList();
    }

    /// <summary>같은 WinRM 계정(대소문자 무시 사용자명 + 비밀번호)을 묶는 SHA-256 키. 자격이 없으면 null</summary>
    internal static string? CredentialKey(HostEntry h)
    {
        if (string.IsNullOrWhiteSpace(h.Username) || string.IsNullOrEmpty(h.Password)) return null;
        var payload = h.Username.Trim().ToLowerInvariant() + "\0" + h.Password;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public static Task<ExecResult> RunOneAsync(HostEntry h, string command, bool powershell, int timeoutSec, CancellationToken ct) =>
        RunOneAsync(h, command, powershell, timeoutSec, ct, null);

    internal static Task<ExecResult> RunOneAsync(HostEntry h, string command, bool powershell, int timeoutSec, CancellationToken ct, SshExec.AuthOutcome? outcome) =>
        RunOneCoreAsync(h, command, powershell, timeoutSec, ct, outcome, httpPortOverride: null, connectTimeoutOverride: null);

    internal static async Task<ExecResult> RunOneCoreAsync(HostEntry h, string command, bool powershell, int timeoutSec, CancellationToken ct, SshExec.AuthOutcome? outcome, int? httpPortOverride, TimeSpan? connectTimeoutOverride)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(h.Username) || string.IsNullOrEmpty(h.Password))
            return new ExecResult(h, false, null, "", "저장된 계정 정보가 없습니다 (호스트 또는 클라우드 프로필 설정에 계정 저장 필요)", sw.ElapsedMilliseconds);

        var cred = ToCredential(h.Username, h.Password);
        var errors = new List<string>();
        // 시도 순서: 주소마다 5986 → 5985. 주소는 SshExec.AddressOrder (기본 사설 → 공인, UsePublicIp 면 공인 먼저)
        var anyHttpsPinned = AnyHttpsPinned(h);
        foreach (var addr in SshExec.AddressOrder(h))
        foreach (var https in new[] { true, false })
        {
            var isLoopbackOverride = !https && httpPortOverride.HasValue && IPAddress.TryParse(addr, out var parsedAddr) && IPAddress.IsLoopback(parsedAddr);
            if (httpPortOverride.HasValue && (https || !isLoopbackOverride)) continue;
            var httpPort = isLoopbackOverride ? httpPortOverride!.Value : HttpPort;
            var where = $"{addr}:{(https ? HttpsPort : httpPort)}";
            // 이 호스트의 어느 주소든 HTTPS 인증서를 이미 고정(저장)했으면 HTTP(5985)로 내려가지 않는다 —
            // 중간자가 5986 만 막아 HTTP+NTLM 으로 유도해 NTLM 교환을 가로채는 것(다운그레이드) 방지
            if (!https && anyHttpsPinned)
            {
                errors.Add($"{where} 건너뜀 (이 주소는 HTTPS 인증서가 저장돼 있어 HTTP 로 내려가지 않음)");
                continue;
            }
            // 공인 IP 리터럴에는 HTTP 로 내려가지 않는다.
            // 호스트 이름은 미리 해석하지 않고 연결한 원격 IP 로 HttpEncryptedTransport 가 판단한다
            var fallback = https ? HttpFallback.Allowed : WinRmPolicy.Decide(addr);
            if (fallback == HttpFallback.Denied)
            {
                errors.Add($"{where} 건너뜀 ({WinRmPolicy.PublicBlockedMessage})");
                continue;
            }
            Transport? t = null;
            var shellCreated = false;
            var cleanupFailed = false;
            // 셸 삭제까지 실패했으면 결과 끝에 알린다 (서버에 유휴 제한까지 셸이 남을 수 있음)
            string CleanupNote() => cleanupFailed ? "\n" + ShellCleanupFailedNote : "";
            try
            {
                t = https
                    ? new HttpsTransport(h, addr, cred)
                    : new HttpEncryptedTransport(addr, cred, fallback == HttpFallback.CheckEndpoint, isLoopbackOverride ? httpPort : HttpPort, connectTimeoutOverride);
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(connectTimeoutOverride ?? CommandPhaseTimeout(timeoutSec));
                    await t.ConnectAsync(connectCts.Token);
                }
                var (code, stdout, stderr) = await ExecuteAsync(t, command, powershell, timeoutSec, () =>
                {
                    shellCreated = true;
                    if (outcome != null) outcome.Value = SshExec.AuthVerdict.Accepted;
                }, () => cleanupFailed = true, ct);
                if (outcome != null) outcome.Value = SshExec.AuthVerdict.Accepted;
                var note = errors.Count > 0 ? $"[{where} 로 실행 — 앞선 시도 실패: {string.Join(" / ", errors)}]\n" : "";
                return new ExecResult(h, code == 0, code, Trim(stdout), Trim(note + stderr + CleanupNote()).Trim(), sw.ElapsedMilliseconds);
            }
            catch (Exception ex) when (StopRetrying(ex, shellCreated, ct))
            {
                if (ex is WinRmAuthException && outcome != null) outcome.Value = SshExec.AuthVerdict.Rejected;
                // 다른 포트·주소로 넘어가지 않는 오류:
                // - 인증서 지문 불일치: 5985(HTTP+NTLM)로 넘어가면 중간자가 NTLM 교환을 받게 된다
                // - 인증 실패: 로그온 실패가 쌓여 계정 잠금 정책에 걸리는 것 방지
                // - WS-Man 오류(Access denied 등)·셸 생성 이후 오류: 재시도해도 같거나 중복 실행 위험
                // - 사용자 취소
                var msg = ct.IsCancellationRequested ? "취소되었습니다." : Describe(ex);
                var note = errors.Count > 0 ? $" [앞선 시도 실패: {string.Join(" / ", errors)}]" : "";
                // 시간 초과·출력 한도로 멈췄으면 그때까지 받은 출력은 stdout 으로 (오류 메시지에 섞지 않는다)
                if (ex is WinRmStoppedException stopped && !ct.IsCancellationRequested)
                    return new ExecResult(h, false, null, stopped.Stdout, Trim(($"{where}: {msg}{note}\n" + stopped.Stderr + CleanupNote()).Trim()), sw.ElapsedMilliseconds);
                return new ExecResult(h, false, null, "", $"{where}: {msg}{note}{CleanupNote()}", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                // 연결·TLS·셸 생성 실패 → 다음 포트, 그다음 공인 IP 로
                errors.Add($"{where} {Describe(ex)}");
            }
            finally
            {
                t?.Dispose();
            }
        }
        return new ExecResult(h, false, null, "", "WinRM 연결 실패 — " + string.Join(" / ", errors), sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// 이 오류로 다른 포트·주소 재시도를 멈춰야 하는지.
    /// 연결·TLS 실패(인증서 불일치 제외)만 다음 후보로 넘어간다.
    /// </summary>
    internal static bool StopRetrying(Exception ex, bool shellCreated, CancellationToken ct) =>
        shellCreated || ct.IsCancellationRequested || ex is WinRmFatalException;   // Cert·Auth·Fault 는 모두 WinRmFatalException

    /// <summary>WinRM HTTPS 인증서 고정 키 (정규화된 호스트 사용)</summary>
    internal static string PinKey(string addr) => $"winrm:{SshAuth.CanonicalHost(addr)}:{HttpsPort}";

    /// <summary>이 주소의 WinRM HTTPS 인증서 지문이 저장돼 있다 (거부 표시 포함)</summary>
    internal static bool HttpsPinned(string addr) => KnownHostStore.Get(PinKey(addr)) != null;

    /// <summary>호스트의 모든 주소 후보 중 하나라도 WinRM HTTPS 인증서가 고정(또는 거부 표시)되어 있는가</summary>
    internal static bool AnyHttpsPinned(HostEntry h)
    {
        foreach (var a in new[] { h.OriginalAddress, h.Address, h.PrivateIp, h.PublicIp })
            if (!string.IsNullOrWhiteSpace(a) && HttpsPinned(a))
                return true;
        return false;
    }

    /// <summary>
    /// 접속 주소 또는 같은 호스트의 형제 주소에 저장된 WinRM HTTPS 인증서와 지문을 비교한다.
    /// 허용되면 null, 불일치·거부·저장소 확인 불가면 (저장값, 받은값, 충돌한 known_hosts id) 를 돌려준다.
    /// </summary>
    internal static (string Known, string Got, string Id)? CheckPinOrSibling(HostEntry h, string host, string fp)
    {
        var canonHost = SshAuth.CanonicalHost(host);
        var id = PinKey(canonHost);
        var known = KnownHostStore.Get(id);
        if (known != null)
            return known == fp ? null : (known, fp, id);

        var seen = new HashSet<string>(StringComparer.Ordinal) { canonHost };
        foreach (var sib in new[] { h.OriginalAddress, h.Address, h.PrivateIp, h.PublicIp })
        {
            if (string.IsNullOrWhiteSpace(sib)) continue;
            var canonSib = SshAuth.CanonicalHost(sib);
            if (canonSib.Length == 0 || !seen.Add(canonSib)) continue;
            var sibId = PinKey(canonSib);
            var sibKnown = KnownHostStore.Get(sibId);
            if (sibKnown == null) continue;
            if (sibKnown == KnownHostStore.UnavailableMark) return (sibKnown, fp, sibId);
            if (KnownHostStore.IsRejected(sibKnown))
            {
                if (sibKnown == KnownHostStore.RejectedMark(fp)) return (sibKnown, fp, sibId);
                continue;
            }
            if (sibKnown != fp) return (sibKnown, fp, sibId);
        }
        return null;
    }

    /// <summary>WinRM 응답으로 확인된 인증서 지문을 저장한다. 그 사이 다른 곳에서 저장했으면 덮어쓰지 않는다</summary>
    internal static void CommitPin(string id, string fingerprint)
    {
        if (KnownHostStore.Get(id) == null) KnownHostStore.Set(id, fingerprint);
    }

    /// <summary>
    /// WinRM 접속 호스트를 정규화하고 검증한다.
    /// 단일 외부 [...] 는 내부가 유효한 IPv6 리터럴일 때만 벗긴다.
    /// 빈 값·잘못된 구문·경로/사용자정보/쿼리/프래그먼트 구분자·공백·제어 문자·IP가 아닌 콜론은 WinRmFatalException 으로 거부한다(5985 폴백 차단).
    /// </summary>
    internal static string NormalizeAndValidateHost(string host)
    {
        var h = (host ?? "").Trim();
        if (h.Length == 0)
            throw new WinRmFatalException("WinRM 호스트 주소가 비어 있습니다.");

        foreach (var ch in h)
        {
            if (ch is '/' or '\\' or '?' or '#' or '@' || char.IsWhiteSpace(ch) || char.IsControl(ch))
                throw new WinRmFatalException($"잘못된 WinRM 호스트 주소입니다: {host}");
        }

        if (h.Length >= 2 && h[0] == '[' && h[^1] == ']')
        {
            var inner = h[1..^1];
            if (!inner.Contains('[') && !inner.Contains(']') &&
                IPAddress.TryParse(inner, out var ip6) && ip6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return inner;
            throw new WinRmFatalException($"잘못된 WinRM 호스트 주소입니다: {host}");
        }

        foreach (var ch in h)
        {
            if (ch is '[' or ']')
                throw new WinRmFatalException($"잘못된 WinRM 호스트 주소입니다: {host}");
        }

        if (IPAddress.TryParse(h, out _))
            return h;

        if (h.Contains(':'))
            throw new WinRmFatalException($"잘못된 WinRM 호스트 주소입니다: {host}");

        return h;
    }

    internal static Uri BuildEndpointUri(string scheme, string normalizedHost, int expectedPort)
    {
        var raw = $"{scheme}://{UrlHost(normalizedHost)}:{expectedPort}/wsman";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != expectedPort ||
            uri.AbsolutePath != "/wsman" ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new WinRmFatalException($"잘못된 WinRM 엔드포인트 주소입니다: {raw}");
        }
        return uri;
    }

    /// <summary>URL 에 넣을 호스트: IPv6 리터럴은 [ ] 로 감싼다 (영역 ID "%12" 는 .NET Uri 가 그대로 받아들임)</summary>
    internal static string UrlHost(string host) =>
        !host.Contains(':') || host.StartsWith('[') ? host : "[" + host + "]";

    internal static XDocument ParseSoap(string body)
    {
        if (body.Length > 0 && body[0] == '\uFEFF') body = body[1..];
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxResponseBytes,
        };
        using var sr = new StringReader(body);
        using var reader = XmlReader.Create(sr, settings);
        return XDocument.Load(reader);
    }

    private static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        if (ex is TaskCanceledException or OperationCanceledException) return "응답 없음(시간 초과)";
        return ex is WinRmFatalException ? ex.Message : CloudProviders_FirstLine(inner.Message);
    }

    private static string CloudProviders_FirstLine(string s) => (s ?? "").Split('\n')[0].Trim();

    /// <summary>
    /// HTTP 5985 에서 암호화되지 않은 응답. 서명·암호화가 없어 중간자가 꾸며 넣은 결과일 수 있으므로 WinRM 응답으로 받아들이지 않는다:
    /// 성공(2xx)인데 평문이면 중단(WinRmFatalException), 오류 페이지는 XML 로 해석되지 않게 앞에 설명을 붙여 '해석할 수 없는 응답' 으로 처리
    /// </summary>
    internal static string UnencryptedBody(byte[] raw, HttpStatusCode code)
    {
        if ((int)code is >= 200 and < 300)
            throw new WinRmFatalException("HTTP 5985 응답이 암호화되어 있지 않아 받아들이지 않았습니다 (중간자 가능성).");
        return "암호화되지 않은 응답: " + Encoding.UTF8.GetString(raw);
    }

    internal static NetworkCredential ToCredential(string user, string password)
    {
        var slash = user.IndexOf('\\');
        if (slash > 0) return new NetworkCredential(user[(slash + 1)..], password, user[..slash]);
        var at = user.IndexOf('@');
        if (at > 0) return new NetworkCredential(user[..at], password, user[(at + 1)..]);
        return new NetworkCredential(user, password, "");
    }

    private static string Trim(string s) =>
        SshExec.ClipOutput(s, MaxOutput);

    // ------------------------------------------------------------------
    // WS-Management 셸: Create → Command → Receive(반복) → Signal → Delete
    // ------------------------------------------------------------------
    private static async Task<(int code, string stdout, string stderr)> ExecuteAsync(
        Transport t, string command, bool powershell, int timeoutSec, Action onShellCreated, Action onCleanupFailed, CancellationToken ct)
    {
        var (exe, arguments, skipCmdShell) = BuildCommand(command, powershell);

        // 1) 셸 생성
        using var createCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        createCts.CancelAfter(CommandPhaseTimeout(timeoutSec));
        var created = await t.SendAsync(Envelope(t.Url, "http://schemas.xmlsoap.org/ws/2004/09/transfer/Create", null,
            "<w:OptionSet><w:Option Name=\"WINRS_NOPROFILE\">TRUE</w:Option><w:Option Name=\"WINRS_CODEPAGE\">65001</w:Option></w:OptionSet>",
            "<rsp:Shell><rsp:InputStreams>stdin</rsp:InputStreams><rsp:OutputStreams>stdout stderr</rsp:OutputStreams></rsp:Shell>"), createCts.Token);
        var shellId = created.Descendants(Rsp + "ShellId").FirstOrDefault()?.Value
                      ?? created.Descendants(Wsman + "Selector").FirstOrDefault(e => (string?)e.Attribute("Name") == "ShellId")?.Value
                      ?? throw new WinRmFatalException("셸 생성 응답에 ShellId 가 없습니다.");
        onShellCreated();
        try
        {
            // 2) 명령 실행
            using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cmdCts.CancelAfter(CommandPhaseTimeout(timeoutSec));
            var cmdResp = await t.SendAsync(Envelope(t.Url, "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Command", shellId,
                "<w:OptionSet><w:Option Name=\"WINRS_CONSOLEMODE_STDIN\">TRUE</w:Option>" +
                $"<w:Option Name=\"WINRS_SKIP_CMD_SHELL\">{(skipCmdShell ? "TRUE" : "FALSE")}</w:Option></w:OptionSet>",
                $"<rsp:CommandLine><rsp:Command>{Xml(exe)}</rsp:Command>" +
                (arguments != null ? $"<rsp:Arguments>{Xml(arguments)}</rsp:Arguments>" : "") +
                "</rsp:CommandLine>"), cmdCts.Token);
            var commandId = cmdResp.Descendants(Rsp + "CommandId").FirstOrDefault()?.Value
                            ?? throw new WinRmFatalException("명령 실행 응답에 CommandId 가 없습니다.");

            // 3) 출력 수신 (Done 이 올 때까지)
            // 앞·뒷부분만 메모리에 남긴다 (큰 출력도 메모리 일정)
            var stdout = new OutputCollector();
            var stderr = new OutputCollector();
            int? exitCode = null;
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
            string Out() => stdout.Text(MaxOutput);
            string Err() => SshExec.ClipOutput(CleanClixml(stderr.Text(MaxOutput * 4)), MaxOutput);
            while (exitCode == null)
            {
                // 멈추면 아래 finally 의 셸 삭제가 실행 중인 명령을 끝낸다
                if (DateTime.UtcNow > deadline)
                    throw new WinRmStoppedException($"{timeoutSec}초 안에 끝나지 않아 중단했습니다 (원격 셸 삭제).", Out(), Err());
                if (stdout.Total + stderr.Total > SshExec.HardCapBytes)
                    throw new WinRmStoppedException($"출력이 {SshExec.HardCapBytes / 1024 / 1024}MB 를 넘어 중단했습니다 (원격 셸 삭제). 출력을 줄이는 명령으로 다시 실행하세요.", Out(), Err());
                XDocument recv;
                try
                {
                    // 서버 대기 시간도 남은 제한 시간을 넘기지 않게 (고정 20초면 제한이 짧을 때 최대 20초 더 걸린다)
                    var remaining = deadline - DateTime.UtcNow;
                    using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    recvCts.CancelAfter(ReceivePhaseTimeout(remaining));
                    recv = await t.SendAsync(Envelope(t.Url, "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Receive", shellId, null,
                        $"<rsp:Receive><rsp:DesiredStream CommandId=\"{Xml(commandId)}\">stdout stderr</rsp:DesiredStream></rsp:Receive>",
                        ReceiveWaitSec(remaining)), recvCts.Token);
                }
                catch (WinRmFaultException f) when (f.IsOperationTimeout) { continue; }   // 아직 출력 없음
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new WinRmStoppedException($"{timeoutSec}초 안에 끝나지 않아 중단했습니다 (원격 셸 삭제).", Out(), Err());
                }

                foreach (var s in recv.Descendants(Rsp + "Stream"))
                {
                    if (string.IsNullOrEmpty(s.Value)) continue;
                    var bytes = Convert.FromBase64String(s.Value);
                    ((string?)s.Attribute("Name") == "stderr" ? stderr : stdout).Add(bytes);
                }
                var state = recv.Descendants(Rsp + "CommandState").FirstOrDefault();
                if (state != null && (string?)state.Attribute("State") == DoneState)
                    exitCode = int.TryParse(state.Element(Rsp + "ExitCode")?.Value, out var c) ? c : -1;   // 종료 코드 없음 = 알 수 없음(실패 취급)
            }

            return (exitCode.Value, Out(), Err());
        }
        finally
        {
            // 4) 셸 삭제 (실패해도 오류로 올리지 않는다 — 서버가 유휴 시간 후 정리. 실패는 결과에 표시)
            if (!await DeleteShellAsync(t, shellId)) onCleanupFailed();
        }
    }

    /// <summary>Receive 의 서버 대기 시간(초): 남은 제한 시간 올림, 1 ~ MaxReceiveWaitSec</summary>
    internal static int ReceiveWaitSec(TimeSpan remaining) =>
        (int)Math.Clamp(Math.Ceiling(remaining.TotalSeconds), 1, MaxReceiveWaitSec);

    /// <summary>Create/Command 요청의 제한 시간: 최소 15초</summary>
    internal static TimeSpan CommandPhaseTimeout(int timeoutSec) =>
        TimeSpan.FromSeconds(Math.Max(timeoutSec, 15));

    /// <summary>Receive 요청의 제한 시간: 남은 제한 시간 + 서버 TimedOut 응답 여유 5초</summary>
    internal static TimeSpan ReceivePhaseTimeout(TimeSpan remaining) =>
        (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) + TimeSpan.FromSeconds(5);

    internal static (bool IsMultipart, string Boundary) ParseMultipartContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return (false, "Encrypted Boundary");
        var parts = contentType.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (false, "Encrypted Boundary");
        var media = parts[0];
        var isMultipart = string.Equals(media, "multipart/encrypted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(media, "multipart/x-multi-encrypted", StringComparison.OrdinalIgnoreCase);
        if (!isMultipart) return (false, "Encrypted Boundary");
        var boundary = "Encrypted Boundary";
        for (var i = 1; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;
            var key = parts[i][..eq].Trim();
            if (!string.Equals(key, "boundary", StringComparison.OrdinalIgnoreCase)) continue;
            var val = parts[i][(eq + 1)..].Trim().Trim('"');
            if (val.Length > 0) boundary = val;
        }
        return (true, boundary);
    }

    internal static string DecryptMultipart(
        byte[] raw,
        HttpStatusCode code,
        string? contentType,
        Func<ReadOnlyMemory<byte>, byte[]> unwrap)
    {
        var (isMultipart, boundary) = ParseMultipartContentType(contentType);
        if (!isMultipart) return UnencryptedBody(raw, code);

        var delim = Encoding.ASCII.GetBytes("--" + boundary);
        var closeDelim = Encoding.ASCII.GetBytes("--" + boundary + "--");
        var octetMarker = Encoding.ASCII.GetBytes("application/octet-stream");
        var pos = 0;
        var chunkCount = 0;
        string? declaredCharset = null;
        using var allPlain = new MemoryStream();

        while (true)
        {
            var metaStart = IndexOfBytes(raw, delim, pos);
            if (metaStart < 0)
            {
                if (chunkCount > 0) break;
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답 — 경계 없음)");
            }
            if (StartsWithBytes(raw, closeDelim, metaStart)) break;
            metaStart += delim.Length;
            metaStart = SkipLineEnding(raw, metaStart);

            var dataBoundary = IndexOfBytes(raw, delim, metaStart);
            if (dataBoundary < 0)
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답 — 데이터 파트 없음)");
            if (StartsWithBytes(raw, closeDelim, dataBoundary))
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답 — 데이터 파트 없음)");

            var metaHeader = Encoding.ASCII.GetString(raw, metaStart, dataBoundary - metaStart);
            int? expectedChunkLen = null;
            var origMatch = Regex.Match(metaHeader, @"OriginalContent\s*:\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (origMatch.Success)
            {
                var origVal = origMatch.Groups[1].Value;
                var charsetMatch = Regex.Match(origVal, @"charset\s*=\s*""?\s*(utf-16be|utf-16le|utf-16)(?=$|[;\s""])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (charsetMatch.Success)
                    declaredCharset = charsetMatch.Groups[1].Value.ToLowerInvariant();
                var lenMatch = Regex.Match(origVal, @"Length\s*=\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (lenMatch.Success && int.TryParse(lenMatch.Groups[1].Value, out var parsedLen))
                    expectedChunkLen = parsedLen;
            }

            var partStart = SkipLineEnding(raw, dataBoundary + delim.Length);
            var nextDelim = IndexOfBytes(raw, delim, partStart);
            var markerIdx = IndexOfBytes(raw, octetMarker, partStart);
            if (markerIdx < 0 || (nextDelim >= 0 && markerIdx >= nextDelim))
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답 — octet-stream 없음)");
            var payloadStart = markerIdx + octetMarker.Length;
            var nlIdx = SkipOptionalHorizontalWhitespaceAndLineEnding(raw, payloadStart);
            if (nlIdx < 0)
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답)");
            payloadStart = nlIdx;

            var nextBoundary = IndexOfBytes(raw, delim, payloadStart);
            if (nextBoundary < 0)
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답 — 닫는 경계 없음)");
            if (nextBoundary < payloadStart + 4)
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답)");

            var payload = raw.AsMemory(payloadStart, nextBoundary - payloadStart);
            var sigLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Span[..4]);
            if (sigLen <= 0 || sigLen > payload.Length - 4)
                throw new WinRmFatalException("응답 복호화 실패 (손상된 응답)");

            var chunkPlain = unwrap(payload[4..]);
            if (expectedChunkLen.HasValue && chunkPlain.Length != expectedChunkLen.Value)
                throw new WinRmFatalException("응답 복호화 실패 (복호화 길이 불일치)");

            allPlain.Write(chunkPlain, 0, chunkPlain.Length);
            chunkCount++;
            pos = nextBoundary;
        }

        if (chunkCount == 0)
            throw new WinRmFatalException("응답 복호화 실패 (손상된 응답 — 암호화된 파트 없음)");

        var bytes = allPlain.ToArray();
        Encoding enc;
        var offset = 0;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            enc = Encoding.BigEndianUnicode;
            offset = 2;
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            enc = Encoding.Unicode;
            offset = 2;
        }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            enc = Encoding.UTF8;
            offset = 3;
        }
        else
        {
            enc = declaredCharset switch
            {
                "utf-16be" => Encoding.BigEndianUnicode,
                "utf-16" or "utf-16le" => Encoding.Unicode,
                _ => Encoding.UTF8,
            };
        }
        return enc.GetString(bytes, offset, bytes.Length - offset);
    }

    private static bool StartsWithBytes(byte[] hay, byte[] needle, int offset)
    {
        if (offset < 0 || offset + needle.Length > hay.Length) return false;
        for (var i = 0; i < needle.Length; i++)
            if (hay[offset + i] != needle[i]) return false;
        return true;
    }

    private static int SkipLineEnding(byte[] data, int index)
    {
        if (index + 1 < data.Length && data[index] == '\r' && data[index + 1] == '\n') return index + 2;
        if (index < data.Length && data[index] == '\n') return index + 1;
        return index;
    }

    private static int SkipOptionalHorizontalWhitespaceAndLineEnding(byte[] data, int index)
    {
        while (index < data.Length && (data[index] == ' ' || data[index] == '\t' || data[index] == ';')) index++;
        if (index + 1 < data.Length && data[index] == '\r' && data[index + 1] == '\n') return index + 2;
        if (index < data.Length && data[index] == '\n') return index + 1;
        return -1;
    }

    private static int IndexOfBytes(byte[] hay, byte[] needle, int from = 0)
    {
        for (var i = from; i <= hay.Length - needle.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Length && ok; j++) ok = hay[i + j] == needle[j];
            if (ok) return i;
        }
        return -1;
    }

    /// <summary>
    /// 셸 삭제. 취소·HTTP 시간 초과 뒤에는 5985 의 NTLM 연결(연결 단위 인증)이 끊겨 있어 401·연결 오류가 나므로,
    /// 새로 인증하고 한 번 더 시도한다. WS-Man 오류(셸이 이미 없음 등)는 서버가 답한 것이라 다시 시도하지 않는다.
    /// 성공 여부만 돌려준다 (예외를 던지지 않음)
    /// </summary>
    private static Task<bool> DeleteShellAsync(Transport t, string shellId) =>
        DeleteWithRenewAsync(
            ct => t.SendAsync(Envelope(t.Url, "http://schemas.xmlsoap.org/ws/2004/09/transfer/Delete", shellId, null, ""), ct),
            t.RenewAsync, DeleteTimeout);

    /// <summary>
    /// <see cref="DeleteShellAsync"/> 의 시도·재시도 로직. <paramref name="send"/> 가 401·연결 오류·시간 초과로 실패하면
    /// <paramref name="renew"/>(새 인증) 뒤 한 번 더 보낸다. WS-Man 오류는 다시 시도하지 않고 실패로 본다. 예외를 던지지 않는다
    /// </summary>
    internal static async Task<bool> DeleteWithRenewAsync(Func<CancellationToken, Task> send, Func<CancellationToken, Task<bool>> renew, TimeSpan attemptTimeout)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var cts = new CancellationTokenSource(attemptTimeout);
                if (attempt > 0) await renew(cts.Token);   // HTTPS 는 갱신할 것 없음 — 같은 전송으로 한 번 더
                await send(cts.Token);
                return true;
            }
            catch (WinRmFaultException) { return false; }
            catch { /* 401·연결 오류·시간 초과 — 다음 시도 */ }
        }
        return false;
    }

    /// <summary>CreateProcess 명령줄 최대 길이(32767)에서 실행 파일 이름 등 여유를 뺀 값</summary>
    internal const int MaxProcessCommandLine = 32000;
    /// <summary>cmd.exe 명령줄 최대 길이</summary>
    internal const int MaxCmdCommandLine = 8191;

    /// <summary>
    /// 실행할 명령 (실행 파일, 인수, WINRS_SKIP_CMD_SHELL).
    /// PowerShell 은 cmd.exe 를 거치지 않고 powershell.exe 를 바로 실행한다 — cmd.exe 를 거치면 명령줄이 8191 자로 제한되는데,
    /// -EncodedCommand(UTF-16 base64)는 스크립트 길이의 약 2.7배라 3000 자 정도의 스크립트도 넘친다.
    /// 일반 명령(cmd 모드)은 기존대로 cmd.exe 로 실행(파이프·리디렉션·내장 명령 사용).
    /// 너무 길면 서버에 보내기 전에 WinRmFatalException.
    /// </summary>
    internal static (string Exe, string? Arguments, bool SkipCmdShell) BuildCommand(string command, bool powershell)
    {
        if (!powershell)
        {
            if (command.Length > MaxCmdCommandLine)
                throw new WinRmFatalException($"명령이 너무 깁니다 ({command.Length}자, cmd.exe 한도 {MaxCmdCommandLine}자). PowerShell 모드를 쓰거나 명령을 나누세요.");
            return (command, null, false);
        }
        var script = "$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;\n" + command;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}";
        if (args.Length > MaxProcessCommandLine)
            throw new WinRmFatalException($"스크립트가 너무 깁니다 (인코딩 후 {args.Length}자, 한도 약 {MaxProcessCommandLine}자). 스크립트를 나누거나 서버에 파일로 올려 실행하세요.");
        return ("powershell.exe", args, true);
    }

    private static string Xml(string s) => System.Security.SecurityElement.Escape(s) ?? "";

    internal static string Envelope(string url, string action, string? shellId, string? options, string body, int operationTimeoutSec = MaxReceiveWaitSec) =>
        "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" " +
        "xmlns:a=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" " +
        "xmlns:w=\"http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd\" " +
        "xmlns:p=\"http://schemas.microsoft.com/wbem/wsman/1/wsman.xsd\" " +
        "xmlns:rsp=\"http://schemas.microsoft.com/wbem/wsman/1/windows/shell\">" +
        "<s:Header>" +
        $"<a:To>{Xml(url)}</a:To>" +
        "<a:ReplyTo><a:Address s:mustUnderstand=\"true\">http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>" +
        $"<w:ResourceURI s:mustUnderstand=\"true\">{ShellUri}</w:ResourceURI>" +
        $"<a:Action s:mustUnderstand=\"true\">{action}</a:Action>" +
        "<w:MaxEnvelopeSize s:mustUnderstand=\"true\">512000</w:MaxEnvelopeSize>" +
        $"<a:MessageID>uuid:{Guid.NewGuid().ToString().ToUpperInvariant()}</a:MessageID>" +
        "<w:Locale xml:lang=\"en-US\" s:mustUnderstand=\"false\"/>" +
        "<p:DataLocale xml:lang=\"en-US\" s:mustUnderstand=\"false\"/>" +
        $"<w:OperationTimeout>PT{operationTimeoutSec}S</w:OperationTimeout>" +
        (shellId != null ? $"<w:SelectorSet><w:Selector Name=\"ShellId\">{Xml(shellId)}</w:Selector></w:SelectorSet>" : "") +
        (options ?? "") +
        "</s:Header>" +
        $"<s:Body>{body}</s:Body></s:Envelope>";

    private static readonly Regex ClixmlHeader = new(@"^#< CLIXML\r?\n?", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex ClixmlObjs = new(@"<Objs\b[^>]*>(?:.*?</Objs>|.*\z)", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ClixmlLeadingTail = new(@"\A(?:(?!<Objs\b).)*?</Objs>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ClixmlTruncationMarker = new(@"\r?\n(\.\.\. \(출력이 길어 가운데 [^\r\n]*\) \.\.\.)\r?\n", RegexOptions.CultureInvariant);
    private static readonly Regex ClixmlString = new(@"<S\s+S=""([^""]*)"">(.*?)</S>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>PowerShell 이 stderr 로 내보내는 CLIXML 을 사람이 읽을 수 있는 텍스트로</summary>
    internal static string CleanClixml(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        if (!s.Contains("#< CLIXML", StringComparison.Ordinal) &&
            !s.Contains("<Objs", StringComparison.OrdinalIgnoreCase) &&
            !s.Contains("</Objs>", StringComparison.OrdinalIgnoreCase))
            return s;

        var markerMatch = ClixmlTruncationMarker.Match(s);
        if (markerMatch.Success)
        {
            var head = CleanClixmlPart(s[..markerMatch.Index], isTruncatedTail: false);
            var tail = CleanClixmlPart(s[(markerMatch.Index + markerMatch.Length)..], isTruncatedTail: true);
            return $"{head}\n{markerMatch.Groups[1].Value}\n{tail}".Trim();
        }
        return CleanClixmlPart(s, isTruncatedTail: false);
    }

    private static string CleanClixmlPart(string s, bool isTruncatedTail)
    {
        var text = ClixmlHeader.Replace(s, "");
        if (isTruncatedTail)
            text = ClixmlLeadingTail.Replace(text, ExtractClixmlStrings);
        text = ClixmlObjs.Replace(text, ExtractClixmlStrings);
        return text.Trim();
    }

    private static string ExtractClixmlStrings(Match m)
    {
        var sb = new StringBuilder();
        foreach (Match sm in ClixmlString.Matches(m.Value))
        {
            var stream = sm.Groups[1].Value;
            var decoded = WebUtility.HtmlDecode(
                sm.Groups[2].Value
                    .Replace("_x000D__x000A_", "\n", StringComparison.Ordinal)
                    .Replace("_x000A_", "\n", StringComparison.Ordinal));
            if (string.Equals(stream, "Error", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(decoded);
            }
            else if (!string.IsNullOrEmpty(decoded))
            {
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
                sb.Append(decoded);
                if (!decoded.EndsWith('\n')) sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // 전송 계층
    // ------------------------------------------------------------------
    private abstract class Transport : IDisposable
    {
        public abstract string Url { get; }
        public abstract Task ConnectAsync(CancellationToken ct);
        protected abstract Task<(HttpStatusCode code, string body)> PostAsync(string soap, CancellationToken ct);

        /// <summary>
        /// 연결이 끊긴 뒤(취소·시간 초과) 다시 보내기 전에 인증 상태를 새로 만든다. 갱신할 것이 없으면 false (HTTPS 는 HttpClient 가 알아서 인증)
        /// </summary>
        public virtual Task<bool> RenewAsync(CancellationToken ct) => Task.FromResult(false);

        /// <summary>서버가 정상 WS-Man(SOAP) 응답을 돌려줬을 때 한 번 부른다 (401·해석 불가 응답에는 부르지 않음)</summary>
        protected virtual void OnWsManVerified() { }

        public async Task<XDocument> SendAsync(string soap, CancellationToken ct)
        {
            var (code, body) = await PostAsync(soap, ct);
            if (code == HttpStatusCode.Unauthorized) throw new WinRmAuthException("인증 실패 (401) — 계정/비밀번호 또는 WinRM 인증 설정 확인");
            XDocument doc;
            try { doc = ParseSoap(body); }
            // WinRM 이 아닌 응답(다른 서비스·프록시 오류 페이지 등)은 연결 실패처럼 다음 포트로 넘어갈 수 있게 Fatal 이 아닌 예외로
            catch { throw new InvalidOperationException($"HTTP {(int)code}: 응답을 해석할 수 없습니다. {CloudProviders_FirstLine(body)}"); }
            // SOAP 봉투로 답한 경우만 WinRM 으로 확인 — XML 을 돌려주는 다른 TLS 서비스의 인증서를 고정해 5985 를 영구히 막지 않게
            if (doc.Root?.Name != S + "Envelope")
                throw new InvalidOperationException($"HTTP {(int)code}: WinRM SOAP 응답이 아닙니다. {CloudProviders_FirstLine(body)}");
            OnWsManVerified();
            var fault = doc.Descendants(S + "Fault").FirstOrDefault();
            if (fault != null) throw new WinRmFaultException(fault);
            return doc;
        }

        public abstract void Dispose();
    }

    /// <summary>5986: TLS 가 암호화를 맡으므로 HttpClient 의 NTLM/Negotiate 인증을 그대로 사용</summary>
    private sealed class HttpsTransport : Transport
    {
        private readonly HttpClient _http;
        private readonly HostEntry _entry;
        private readonly string _host;
        private readonly Uri _uri;
        /// <summary>처음 본 인증서 지문 — WinRM 응답으로 확인된 뒤에야 저장한다 (WinRM 이 아닌 TLS 리스너가 5985 폴백을 영구 차단하지 않게)</summary>
        private volatile string? _pendingFingerprint;
        /// <summary>저장된 지문과 다른 인증서를 받았으면 (저장된 지문, 받은 지문, 충돌 id)</summary>
        private (string Known, string Got, string Id)? _certMismatch;
        public override string Url { get; }

        public HttpsTransport(HostEntry entry, string host, NetworkCredential cred)
        {
            _entry = entry;
            _host = NormalizeAndValidateHost(host);
            _uri = BuildEndpointUri("https", _host, HttpsPort);
            Url = _uri.AbsoluteUri;
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                Credentials = new CredentialCache { { _uri, "Negotiate", cred }, { _uri, "NTLM", cred } },
                UseProxy = false,   // TCP 확인은 직접 연결이므로 SOAP 도 시스템 프록시를 타지 않게
                PreAuthenticate = true,
                MaxConnectionsPerServer = 1,
                AllowAutoRedirect = false,   // WinRM 은 리디렉션을 쓰지 않는다
                // WinRM HTTPS 리스너는 자체 서명뿐 아니라 CA 서명 인증서도 지문을 고정한다:
                // 그래야 known_hosts 의 거부 항목과 5986 → 5985 다운그레이드 차단(HttpsPinned)이 CA 서명 서버에도 똑같이 동작한다
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                        cert != null && PinCertificate(_host, cert),
                },
            };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxResponseBytes };
        }

        private bool PinCertificate(string host, System.Security.Cryptography.X509Certificates.X509Certificate cert)
        {
            var fp = "x509 SHA256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cert.GetRawCertData()));
            var mismatch = CheckPinOrSibling(_entry, host, fp);
            if (mismatch is { } m)
            {
                // 바뀌었거나(또는 사용자가 거부한 키이거나 형제 주소와 충돌하면) 거부 → PostAsync 에서 WinRmCertException 으로 바꿔 5985 로 넘어가지 않게 한다
                _certMismatch = m;
                return false;
            }
            if (KnownHostStore.Get(PinKey(host)) == null)
                _pendingFingerprint = fp;   // 저장은 WinRM 응답 확인 후 (OnWsManVerified)
            return true;
        }

        protected override void OnWsManVerified()
        {
            var fp = _pendingFingerprint;
            if (fp == null) return;
            _pendingFingerprint = null;
            CommitPin(PinKey(_host), fp);
        }

        public override async Task ConnectAsync(CancellationToken ct)
        {
            // 연결/TLS/인증 확인: 빈 Identify 요청 대신 셸 생성에서 확인되므로 여기서는 TCP 만 빠르게 확인
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(_host, HttpsPort, cts.Token);
        }

        protected override async Task<(HttpStatusCode, string)> PostAsync(string soap, CancellationToken ct)
        {
            using var content = new StringContent(soap, Encoding.UTF8);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml;charset=UTF-8");
            HttpResponseMessage resp;
            try { resp = await _http.PostAsync(_uri, content, ct); }
            catch (HttpRequestException) when (_certMismatch is { } m)
            {
                throw new WinRmCertException(
                    $"WinRM HTTPS 인증서가 저장된 것과 다릅니다 — 중간자 공격일 수 있어 연결을 중단했습니다 (HTTP 5985 로도 넘어가지 않음). " +
                    $"저장됨 {m.Known} / 받은 값 {m.Got}. 서버 인증서를 새로 만든 것이 확실하면 설정의 known_hosts 에서 '{m.Id}' 항목을 지운 뒤 다시 시도하세요.");
            }
            using (resp)
                return (resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
        }

        public override void Dispose() => _http.Dispose();
    }

    /// <summary>
    /// 5985: HTTP 이므로 WinRM 이 요구하는 메시지 암호화를 직접 수행.
    /// NTLM 핸드셰이크 후 각 SOAP 메시지를 NegotiateAuthentication.Wrap 으로 암호화해 multipart/encrypted 로 전송.
    /// NTLM 은 연결 단위 인증이라 HTTP 연결 하나를 계속 재사용한다.
    /// </summary>
    private sealed class HttpEncryptedTransport : Transport
    {
        private const string Boundary = "Encrypted Boundary";
        private const string Protocol = "application/HTTP-SPNEGO-session-encrypted";
        private readonly string _host;
        private readonly NetworkCredential _cred;
        private readonly Uri _uri;
        private HttpClient _http;
        private NegotiateAuthentication _auth;
        public override string Url { get; }

        /// <summary>연결된 원격 IP 가 사설/루프백/링크로컬인지 확인한다 (호스트 이름으로 접속할 때)</summary>
        private readonly bool _requirePrivateRemote;
        private readonly int _port;
        private readonly TimeSpan _connectTimeout;

        public HttpEncryptedTransport(string host, NetworkCredential cred, bool requirePrivateRemote = false, int port = HttpPort, TimeSpan? connectTimeout = null)
        {
            _host = NormalizeAndValidateHost(host);
            _cred = cred;
            _requirePrivateRemote = requirePrivateRemote;
            _port = port;
            _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15);
            _uri = BuildEndpointUri("http", _host, _port);
            Url = _uri.AbsoluteUri;
            _http = NewHttp();
            _auth = NewAuth();
        }

        private HttpClient NewHttp()
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                MaxConnectionsPerServer = 1,
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                UseCookies = false,
                AllowAutoRedirect = false,   // WinRM 은 리디렉션을 쓰지 않는다 (다른 주소·공인망으로 NTLM 이 넘어가지 않게)
                UseProxy = false,   // TCP 확인은 직접 연결이므로 SOAP 도 시스템 프록시를 타지 않게
            };
            if (_requirePrivateRemote)
                handler.ConnectCallback = async (ctx, token) =>
                {
                    if (ctx.DnsEndPoint.Port != _port)
                        throw new WinRmFatalException($"예상하지 않은 WinRM HTTP 포트입니다: {ctx.DnsEndPoint.Port}");
                    // 기본 연결과 같게 직접 연결하되, 연결된 원격 IP 가 공인이면 NTLM 을 보내기 전에 끊는다
                    var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        cts.CancelAfter(TimeSpan.FromSeconds(5));
                        await socket.ConnectAsync(ctx.DnsEndPoint, cts.Token);
                        WinRmPolicy.EnsureRemoteAllowed((socket.RemoteEndPoint as IPEndPoint)?.Address);
                        return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                };
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxResponseBytes };
        }

        private NegotiateAuthentication NewAuth() => new(new NegotiateAuthenticationClientOptions
        {
            Package = "NTLM",
            Credential = _cred,
            TargetName = $"HTTP/{_host}",
            RequiredProtectionLevel = ProtectionLevel.EncryptAndSign,
        });

        /// <summary>
        /// 새 HTTP 연결 + 새 NTLM 핸드셰이크. NTLM 은 연결 하나에만 인증되므로 요청이 취소·시간 초과로 끊기면
        /// 다음 요청이 나가는 새 연결은 인증이 안 돼 401 이 된다 (셸 삭제가 이 경우)
        /// </summary>
        public override async Task<bool> RenewAsync(CancellationToken ct)
        {
            var oldHttp = _http;
            var oldAuth = _auth;
            _http = NewHttp();
            _auth = NewAuth();
            oldHttp.Dispose();
            oldAuth.Dispose();
            await ConnectAsync(ct);
            return true;
        }

        public override async Task ConnectAsync(CancellationToken ct)
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(_connectTimeout);
            var token = connectCts.Token;
            // 1) NEGOTIATE → 401 + CHALLENGE
            var blob = _auth.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out var status);
            if (blob == null || status is not (NegotiateAuthenticationStatusCode.ContinueNeeded or NegotiateAuthenticationStatusCode.Completed))
                throw new AuthenticationException($"NTLM 초기화 실패: {status}");
            using var r1 = await PostRawAsync(null, "Negotiate " + Convert.ToBase64String(blob), token);
            var challengeHeader = r1.Headers.WwwAuthenticate
                .FirstOrDefault(h => (string.Equals(h.Scheme, "Negotiate", StringComparison.OrdinalIgnoreCase) || string.Equals(h.Scheme, "NTLM", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrEmpty(h.Parameter))
                ?.Parameter;
            if (r1.StatusCode != HttpStatusCode.Unauthorized || string.IsNullOrEmpty(challengeHeader))
                throw new AuthenticationException($"NTLM 챌린지를 받지 못했습니다 (HTTP {(int)r1.StatusCode})");

            // 2) AUTHENTICATE (빈 본문) → 인증 완료
            blob = _auth.GetOutgoingBlob(Convert.FromBase64String(challengeHeader), out status);
            if (blob == null || status != NegotiateAuthenticationStatusCode.Completed)
                throw new AuthenticationException($"NTLM 인증 생성 실패: {status}");
            using var r2 = await PostRawAsync(null, "Negotiate " + Convert.ToBase64String(blob), token);
            if (r2.StatusCode == HttpStatusCode.Unauthorized)
                throw new WinRmAuthException("인증 실패 (401) — 계정/비밀번호 확인");
        }

        private async Task<HttpResponseMessage> PostRawAsync(HttpContent? content, string? authorization, CancellationToken ct)
        {
            // 요청(본문 포함)은 보내고 나면 Dispose — 응답 본문은 SendAsync 가 기본값(ResponseContentRead)으로 이미 다 받아 둔다
            using var req = new HttpRequestMessage(HttpMethod.Post, _uri) { Content = content ?? new ByteArrayContent(Array.Empty<byte>()) };
            if (authorization != null) req.Headers.TryAddWithoutValidation("Authorization", authorization);
            if (content == null) req.Content.Headers.ContentLength = 0;
            return await _http.SendAsync(req, ct);
        }

        protected override async Task<(HttpStatusCode, string)> PostAsync(string soap, CancellationToken ct)
        {
            var plain = Encoding.UTF8.GetBytes(soap);
            var wrapped = new ArrayBufferWriter<byte>();
            if (_auth.Wrap(plain, wrapped, true, out var encrypted) != NegotiateAuthenticationStatusCode.Completed || !encrypted)
                throw new WinRmFatalException("메시지 암호화 실패");

            // NTLM Wrap 결과 = 서명(16바이트) + 암호문. WinRM 형식은 [서명 길이(LE 4바이트)][서명][암호문]
            const int sigLen = 16;
            var body = new List<byte>();
            body.AddRange(Encoding.ASCII.GetBytes(
                $"--{Boundary}\r\n\tContent-Type: {Protocol}\r\n\tOriginalContent: type=application/soap+xml;charset=UTF-8;Length={plain.Length}\r\n" +
                $"--{Boundary}\r\n\tContent-Type: application/octet-stream\r\n"));
            var len = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, sigLen);
            body.AddRange(len);
            body.AddRange(wrapped.WrittenSpan.ToArray());
            body.AddRange(Encoding.ASCII.GetBytes($"--{Boundary}--\r\n"));

            var content = new ByteArrayContent(body.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/encrypted;protocol=\"{Protocol}\";boundary=\"{Boundary}\"");
            using var resp = await PostRawAsync(content, null, ct);
            var raw = await resp.Content.ReadAsByteArrayAsync(ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized) return (resp.StatusCode, "");
            return (resp.StatusCode, Decrypt(raw, resp.StatusCode, resp.Content.Headers.ContentType?.ToString()));
        }

        private string Decrypt(byte[] raw, HttpStatusCode code, string? contentType) =>
            DecryptMultipart(raw, code, contentType, token =>
            {
                var plain = new ArrayBufferWriter<byte>();
                if (_auth.Unwrap(token.Span, plain, out var wasEncrypted) != NegotiateAuthenticationStatusCode.Completed || !wasEncrypted)
                    throw new WinRmFatalException("응답 복호화 실패");
                return plain.WrittenSpan.ToArray();
            });

        public override void Dispose()
        {
            _auth.Dispose();
            _http.Dispose();
        }
    }
}

/// <summary>인증 이후 단계의 오류 — 다른 포트로 재시도해도 의미가 없음</summary>
public class WinRmFatalException(string message) : Exception(message);

/// <summary>인증 실패 (401) — 계정 잠금 방지를 위해 다른 포트로 재시도하지 않음</summary>
public sealed class WinRmAuthException(string message) : WinRmFatalException(message);

/// <summary>HTTPS 인증서 지문이 저장된 것과 다름 — 중간자에게 NTLM 을 넘기지 않도록 5985·다른 주소로 재시도하지 않음</summary>
public sealed class WinRmCertException(string message) : WinRmFatalException(message);

/// <summary>셸 생성 뒤 시간 초과·출력 한도로 멈춤 — 그때까지 받은 출력을 함께 담는다</summary>
public sealed class WinRmStoppedException(string message, string stdout, string stderr) : WinRmFatalException(message)
{
    public string Stdout { get; } = stdout;
    public string Stderr { get; } = stderr;
}

public sealed class WinRmFaultException : WinRmFatalException
{
    public bool IsOperationTimeout { get; }

    public WinRmFaultException(XElement fault) : base(Describe(fault))
    {
        // w:TimedOut / 2150858793 = 수신 대기 시간 초과 (출력이 아직 없음) — 다시 Receive 하면 됨
        IsOperationTimeout = fault.ToString().Contains("TimedOut") || fault.ToString().Contains("2150858793");
    }

    private static string Describe(XElement fault)
    {
        var text = fault.Descendants().FirstOrDefault(e => e.Name.LocalName == "Text")?.Value
                   ?? fault.Descendants().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value
                   ?? fault.Value;
        return "WinRM 오류: " + text.Trim();
    }
}
