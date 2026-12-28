using System;
using System.Collections.Generic;
using System.DirectoryServices.Protocols;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

/// <summary>Active Directory 가져오기 옵션</summary>
/// <param name="Domain">도메인 DNS 이름 (corp.example.com)</param>
/// <param name="Server">도메인 컨트롤러 주소 (없으면 도메인 이름 = DNS 가 DC 로 풀어 줌). "host:port" 로 포트를 고정할 수 있다</param>
/// <param name="Username">"user@domain" · "DOMAIN\user" · "user" (UseCurrentUser 면 무시)</param>
/// <param name="Password">비밀번호 — 어디에도 기록하지 않는다</param>
/// <param name="UseCurrentUser">현재 Windows 사용자로 연결 (Negotiate)</param>
/// <param name="SearchBase">검색 기준 DN (없으면 도메인 루트)</param>
/// <param name="ServersOnly">Windows Server 와 Windows 가 아닌 OS(리눅스 등)만</param>
/// <param name="SkipDisabled">사용 안 함 계정 제외</param>
/// <param name="ActiveWithinDays">최근 N일 안에 로그온한 컴퓨터만 (lastLogonTimestamp — 복제 지연으로 최대 14일 오차)</param>
/// <param name="ResolveIp">DNS 이름을 IP 로 바꿔 등록</param>
public sealed record AdImportOptions(string Domain, string? Server, string? Username, string? Password, bool UseCurrentUser,
    string? SearchBase, bool ServersOnly, bool SkipDisabled, int? ActiveWithinDays, bool ResolveIp);

/// <summary>
/// Active Directory(사내 AD · Microsoft Entra Domain Services)의 컴퓨터 개체를 가져온다.
/// 연결: LDAPS 636 만 쓴다 (인증서는 시스템 기본 검증 — 끄지 않는다). 636 에 닿지 않거나 TLS 가 실패해도 389 로 알아서 낮추지 않는다 —
/// 389 는 서버 인증서가 없어, 636 을 막은 중간자가 DC 행세를 하며 Windows 인증(NTLM)을 받을 수 있다. 대신 무엇을 확인할지 오류로 안내한다.
/// 사용자가 서버 칸에 "dc:389" 처럼 포트를 직접 적었을 때만 LDAP 389 + Negotiate 서명·암호화로 연결하고 그 사실을 경고로 남긴다.
/// 평문 389 로 단순 바인드(비밀번호 그대로 전송)는 절대 하지 않는다.
/// 인증 실패는 다른 포트로 다시 시도하지 않는다 (계정 잠금 방지).
/// 사용자에게 보이는 오류는 InvalidOperationException(메시지는 번역됨)으로 던진다. 비밀번호는 메시지 · 경고 어디에도 넣지 않는다.
/// </summary>
public static partial class ActiveDirectoryImport
{
    private const int PageSize = 500;
    private const int MaxPages = 200;
    private const int MaxHosts = 10_000;
    private const int DnsParallel = 16;
    private static readonly TimeSpan TcpProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LdapTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(5);

    private static readonly string[] Attributes =
        { "name", "dNSHostName", "operatingSystem", "operatingSystemVersion", "description", "distinguishedName" };

    // LDAP 결과 코드: 서버에 닿지 않음 / 연결 오류 (인증 전 단계)
    private const int LdapServerDown = 81;
    private const int LdapConnectError = 91;
    private const int LdapInvalidCredentials = 49;
    /// <summary>LDAP_REFERRAL — 검색 기준이 이 서버(도메인) 밖이라 다른 서버로 안내함</summary>
    private const int LdapReferral = 10;

    /// <summary>이 PC 가 도메인에 가입돼 있으면 그 도메인 이름 (아니면 null) — 입력란 기본값용</summary>
    public static string? CurrentDomain()
    {
        try
        {
            var d = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
        }
        catch (NetworkInformationException) { }
        catch (PlatformNotSupportedException) { }

        // 도메인 계정으로 로그인했으면 NetBIOS 도메인 이름 (로컬 계정이면 컴퓨터 이름, Entra 가입이면 "AzureAD")
        var ud = Environment.UserDomainName;
        if (!string.IsNullOrWhiteSpace(ud)
            && !string.Equals(ud, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ud, "AzureAD", StringComparison.OrdinalIgnoreCase))
            return ud;
        return null;
    }

    /// <summary>AD 에서 컴퓨터 개체를 읽어 ImportedHost 목록으로</summary>
    public static async Task<ImportResult> FetchAsync(AdImportOptions o, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(o);
        var domain = (o.Domain ?? "").Trim();
        if (domain.Length == 0) throw new InvalidOperationException(L.T("도메인을 입력하세요."));
        if (!o.UseCurrentUser)
        {
            if (string.IsNullOrWhiteSpace(o.Username)) throw new InvalidOperationException(L.T("사용자 이름을 입력하세요."));
            // 빈 비밀번호의 단순 바인드는 AD 가 '인증 없는 익명 바인드'로 성공 처리하므로 미리 막는다
            if (string.IsNullOrEmpty(o.Password)) throw new InvalidOperationException(L.T("비밀번호를 입력하세요."));
        }

        var (host, fixedPort) = SplitServer(string.IsNullOrWhiteSpace(o.Server) ? domain : o.Server.Trim());
        var baseDn = string.IsNullOrWhiteSpace(o.SearchBase) ? DomainToBaseDn(domain) : o.SearchBase.Trim();
        long? since = o.ActiveWithinDays is int days && days > 0 ? DateTime.UtcNow.AddDays(-days).ToFileTimeUtc() : null;
        var filter = BuildFilter(o.ServersOnly, o.SkipDisabled, since);

        var result = ImportResult.Empty();
        List<Dictionary<string, string?>> entries;
        using (var conn = await ConnectAsync(host, fixedPort, domain, o, result.Warnings, ct).ConfigureAwait(false))
        {
            try
            {
                entries = await Task.Run(() => Search(conn, baseDn, filter, result.Warnings, ct), ct).ConfigureAwait(false);
            }
            catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.NoSuchObject)
            {
                throw new InvalidOperationException(L.F("검색 기준 DN 을 찾을 수 없습니다: {0}", baseDn), ex);
            }
            // 검색 기준 DN 이 이 도메인 밖(다른 도메인 · 포리스트)이면 DC 가 다른 서버로 안내(referral)한다 — 따라가지 않으므로
            // 원문("A referral was returned from the server") 대신 무엇을 고칠지 알려 준다
            catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.Referral)
            {
                throw new InvalidOperationException(ReferralMessage(baseDn, domain), ex);
            }
            catch (DirectoryOperationException ex)
            {
                throw new InvalidOperationException(L.F("AD 검색에 실패했습니다: {0}", ex.Message), ex);
            }
            catch (LdapException ex) when (ex.ErrorCode == LdapReferral)
            {
                throw new InvalidOperationException(ReferralMessage(baseDn, domain), ex);
            }
            catch (LdapException ex)
            {
                throw new InvalidOperationException(L.F("AD 검색에 실패했습니다: {0}", ex.Message), ex);
            }
        }

        var skipped = 0;
        foreach (var e in entries)
        {
            var h = MapComputer(e);
            if (h == null) skipped++;
            else result.Hosts.Add(h);
        }
        if (skipped > 0) result.Warnings.Add(L.F("이름이 없는 항목 {0}개를 건너뛰었습니다.", skipped));

        if (o.ResolveIp && result.Hosts.Count > 0)
        {
            var failed = await ResolveAsync(result.Hosts, ct).ConfigureAwait(false);
            if (failed > 0) result.Warnings.Add(L.F("{0}대는 IP 를 찾지 못해 DNS 이름을 그대로 두었습니다.", failed));
        }

        result.Hosts.Sort((a, b) =>
        {
            var g = string.Compare(a.Group ?? "", b.Group ?? "", StringComparison.CurrentCultureIgnoreCase);
            return g != 0 ? g : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });
        if (result.Hosts.Count == 0) result.Warnings.Add(L.T("조건에 맞는 컴퓨터가 없습니다."));
        return result;
    }

    private static bool IsSslPort(int port) => port is 636 or 3269;

    private static bool IsConnectError(LdapException ex) => ex.ErrorCode is LdapServerDown or LdapConnectError;

    /// <summary>
    /// 연결 · 바인드. 포트는 하나만 시도한다: 서버 칸에 적은 포트, 없으면 636 (LDAPS).
    /// 636 · 3269 가 아닌 포트는 서명·암호화 LDAP 로 연결하고 경고를 남긴다. 실패하면 다른 포트로 넘어가지 않고 오류
    /// </summary>
    private static async Task<LdapConnection> ConnectAsync(string host, int? fixedPort, string domain, AdImportOptions o,
        List<string> warnings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var port = fixedPort ?? LdapsPort;
        var ssl = IsSslPort(port);
        if (!await CanConnectAsync(host, port, ct).ConfigureAwait(false))
            throw new InvalidOperationException(ConnectFailureMessage(host, port, tlsFailed: false));

        var conn = Create(host, port, ssl, domain, o);
        LdapException? err;
        try
        {
            err = await Task.Run(() =>
            {
                try { conn.Bind(); return (LdapException?)null; }
                catch (LdapException ex) { return ex; }
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            conn.Dispose();
            throw;
        }

        if (err == null)
        {
            if (!ssl) warnings.Add(PlainPortWarning(port));
            return conn;
        }
        conn.Dispose();

        // TCP 는 열렸는데 서버 다운 = LDAPS 면 대부분 TLS 핸드셰이크(인증서 없음 · 신뢰 · 이름 불일치) 실패
        if (IsConnectError(err)) throw new InvalidOperationException(ConnectFailureMessage(host, port, tlsFailed: ssl), err);
        if (err.ErrorCode == LdapInvalidCredentials)
            throw new InvalidOperationException(L.T("AD 로그인에 실패했습니다. 사용자 이름과 비밀번호를 확인하세요. (계정 잠금을 막기 위해 다시 시도하지 않았습니다)"), err);
        throw new InvalidOperationException(L.F("AD 연결에 실패했습니다: {0}", err.Message), err);
    }

    private const int LdapsPort = 636;

    /// <summary>LDAPS 가 아닌 포트로 연결했을 때의 경고 (서명 · 암호화는 하지만 서버를 인증서로 확인하지 못함)</summary>
    internal static string PlainPortWarning(int port) =>
        L.F("LDAP {0} 포트(서명 · 암호화)로 연결했습니다. 이 방식은 서버를 인증서로 확인하지 않으므로 믿을 수 있는 사내망에서만 쓰세요.", port);

    /// <summary>조회 전 승인 창에 넣을 경고: server(없으면 domain)에 LDAPS 가 아닌 포트를 적었을 때만, 아니면 null</summary>
    internal static string? PlainPortNotice(string? server, string domain) =>
        SplitServer(string.IsNullOrWhiteSpace(server) ? domain : server).Port is { } port && !IsSslPort(port)
            ? L.F("⚠ LDAP {0} 포트로 연결합니다. 이 방식은 서버가 진짜 도메인 컨트롤러인지 인증서로 확인하지 않으므로, 믿을 수 있는 사내망에서 직접 지정한 서버일 때만 승인하세요.", port)
            : null;

    /// <summary>연결 실패 안내 — 무엇을 확인해야 하는지, LDAPS 를 쓰지 않는 도메인이면 어떻게 하는지</summary>
    internal static string ConnectFailureMessage(string host, int port, bool tlsFailed)
    {
        var shownHost = host.Contains(':') ? "[" + host + "]" : host;
        var endpoint = shownHost + ":" + port.ToString(CultureInfo.InvariantCulture);
        if (!IsSslPort(port)) return L.F("AD 서버 {0} 에 연결할 수 없습니다 (포트 {1}).", host, port);
        var main = tlsFailed
            ? L.F("{0} 의 LDAPS 인증서를 확인할 수 없습니다. 도메인 컨트롤러(Entra Domain Services 는 보안 LDAP)에 LDAPS 인증서가 있는지, 이 PC 가 그 인증서를 신뢰하는지, 서버 주소가 인증서 이름과 같은지 확인하세요.", endpoint)
            : L.F("{0} (LDAPS)에 연결할 수 없습니다. 도메인 컨트롤러 주소와 DNS · VPN 연결, 방화벽이 {1} 포트를 허용하는지, 도메인 컨트롤러에 LDAPS 가 켜져 있는지 확인하세요.", endpoint, port);
        return main + "\n" + L.F("LDAPS 를 쓰지 않는 사내 도메인이면 도메인 컨트롤러 칸에 {0} 처럼 포트를 붙여 적으세요. 서명 · 암호화된 LDAP 로 연결하지만 서버를 인증서로 확인하지 않으므로 믿을 수 있는 망에서만 쓰세요.", shownHost + ":389");
    }

    private static LdapConnection Create(string host, int port, bool ssl, string domain, AdImportOptions o)
    {
        var id = new LdapDirectoryIdentifier(host, port, false, false);
        LdapConnection conn;
        if (o.UseCurrentUser)
        {
            // 자격 증명 없이 Negotiate = 현재 Windows 사용자 (Kerberos / NTLM)
            conn = new LdapConnection(id) { AuthType = AuthType.Negotiate };
        }
        else if (ssl)
        {
            // TLS(인증서 검증 완료) 안에서만 단순 바인드 — Entra DS 보안 LDAP 처럼 Kerberos 가 닿지 않는 곳에서도 동작.
            // 사용자 이름은 UPN 또는 DOMAIN\user 그대로 보낸다 (AD 는 둘 다 받는다)
            var user = o.Username!.Trim();
            if (!user.Contains('@') && !user.Contains('\\')) user = user + "@" + domain;
            conn = new LdapConnection(id, new NetworkCredential(user, o.Password), AuthType.Basic);
        }
        else
        {
            // 389 는 Negotiate(비밀번호를 보내지 않음) + 서명 · 암호화만
            conn = new LdapConnection(id, MakeNegotiateCredential(o.Username!.Trim(), o.Password, domain), AuthType.Negotiate);
        }

        conn.Timeout = LdapTimeout;
        conn.AutoBind = false;
        var so = conn.SessionOptions;
        so.ProtocolVersion = 3;
        so.ReferralChasing = ReferralChasingOptions.None;
        if (ssl) so.SecureSocketLayer = true;   // 인증서 검증 콜백을 두지 않는다 = 시스템 기본 검증
        else { so.Signing = true; so.Sealing = true; }
        return conn;
    }

    private static NetworkCredential MakeNegotiateCredential(string user, string? password, string domain)
    {
        var bs = user.IndexOf('\\');
        if (bs > 0) return new NetworkCredential(user.Substring(bs + 1), password, user.Substring(0, bs));
        if (user.Contains('@')) return new NetworkCredential(user, password);   // UPN 은 도메인 없이
        return new NetworkCredential(user, password, domain);
    }

    private static async Task<bool> CanConnectAsync(string host, int port, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TcpProbeTimeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }

    private static List<Dictionary<string, string?>> Search(LdapConnection conn, string baseDn, string filter, List<string> warnings, CancellationToken ct)
    {
        var list = new List<Dictionary<string, string?>>();
        var seenCookies = new HashSet<string>(StringComparer.Ordinal);
        var req = new SearchRequest(baseDn, filter, SearchScope.Subtree, Attributes);
        var page = new PageResultRequestControl(PageSize);
        req.Controls.Add(page);

        for (var pages = 0; ; pages++)
        {
            ct.ThrowIfCancellationRequested();
            if (pages >= MaxPages)
            {
                warnings.Add(L.F("AD 검색 페이지가 {0}개를 넘어 나머지 결과는 건너뛰었습니다.", MaxPages));
                break;
            }
            var resp = (SearchResponse)conn.SendRequest(req, LdapTimeout);
            foreach (SearchResultEntry e in resp.Entries)
            {
                if (list.Count >= MaxHosts)
                {
                    warnings.Add(L.F("호스트가 {0}개를 넘어 나머지는 가져오지 않았습니다.", MaxHosts));
                    return list;
                }
                list.Add(ReadEntry(e));
            }

            PageResultResponseControl? next = null;
            foreach (var c in resp.Controls)
                if (c is PageResultResponseControl p) next = p;
            if (next == null || next.Cookie == null || next.Cookie.Length == 0) break;
            var cookieKey = Convert.ToBase64String(next.Cookie);
            if (!seenCookies.Add(cookieKey))
            {
                warnings.Add(L.T("AD 페이징 쿠키가 반복되어 검색을 중단했습니다."));
                break;
            }
            page.Cookie = next.Cookie;
        }
        return list;
    }

    private static Dictionary<string, string?> ReadEntry(SearchResultEntry e)
    {
        var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (string an in e.Attributes.AttributeNames)
        {
            var attr = e.Attributes[an];
            if (attr == null || attr.Count == 0) continue;
            var values = attr.GetValues(typeof(string));
            if (values.Length > 0) d[an] = values[0] as string;
        }
        if (!d.TryGetValue("distinguishedName", out var dn) || string.IsNullOrEmpty(dn)) d["distinguishedName"] = e.DistinguishedName;
        return d;
    }

    /// <summary>DNS 이름 → IP (IPv4 우선, 동시 16개, 개별 시간 제한). 실패한 대수를 돌려준다 (주소는 DNS 이름 그대로)</summary>
    private static async Task<int> ResolveAsync(List<ImportedHost> hosts, CancellationToken ct)
    {
        var failed = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = DnsParallel, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, hosts.Count), options, async (i, token) =>
        {
            var h = hosts[i];
            if (IPAddress.TryParse(h.Address, out _)) return;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(DnsTimeout);
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(h.Address, cts.Token).ConfigureAwait(false);
                var ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                         ?? addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal);
                if (ip != null) hosts[i] = h with { Address = ip.ToString() };   // 서로 다른 인덱스만 쓰므로 안전
                else Interlocked.Increment(ref failed);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { Interlocked.Increment(ref failed); }
            catch (SocketException) { Interlocked.Increment(ref failed); }
            catch (ArgumentException) { Interlocked.Increment(ref failed); }
        }).ConfigureAwait(false);
        return failed;
    }
}
