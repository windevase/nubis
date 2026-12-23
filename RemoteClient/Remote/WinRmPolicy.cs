using System;
using System.Net;

namespace Nubis;

/// <summary>5985(HTTP) 자동 폴백을 허용할 주소 판단</summary>
public enum HttpFallback
{
    /// <summary>사설·루프백·링크로컬 IP 리터럴이거나 사용자가 포트를 5985 로 지정했다</summary>
    Allowed,
    /// <summary>호스트 이름 — 미리 해석하지 않고, 실제로 연결된 원격 엔드포인트 IP 로 연결 직후 판단한다</summary>
    CheckEndpoint,
    /// <summary>공인 IP 리터럴</summary>
    Denied,
}

/// <summary>
/// WinRM 5986(HTTPS) → 5985(HTTP + NTLM 메시지 암호화) 폴백 정책 (UI 와 무관한 순수 함수).
/// HTTP 는 서버 인증서 검증이 없어 공인망에서는 중간자·다운그레이드 위험이 크므로,
/// 자동 폴백은 사설/루프백/링크로컬 주소에서만 한다. 사용자가 호스트 포트를 5985 로 직접 지정했으면 그 의사를 존중한다.
/// </summary>
internal static class WinRmPolicy
{
    /// <summary>오류 메시지 (MCP 결과에만 나가므로 번역하지 않는다)</summary>
    internal const string PublicBlockedMessage =
        "공인 주소로는 HTTPS(5986)만 자동으로 씁니다. HTTP(5985)를 쓰려면 호스트 포트를 5985 로 지정하세요";

    /// <summary>
    /// IPv4: 10/8 · 172.16/12 · 192.168/16 · 100.64/10(CGNAT) · 127/8 · 169.254/16.
    /// IPv6: ::1 · fc00::/7 · fe80::/10. IPv4-mapped IPv6 (::ffff:a.b.c.d) 는 IPv4 로 판단한다. 그 밖(전환 주소 포함)은 공인으로 본다
    /// </summary>
    internal static bool IsPrivateOrLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || b[0] == 127
                || (b[0] == 169 && b[1] == 254);
        if (b.Length == 16)
            return IPAddress.IsLoopback(ip)
                || (b[0] & 0xFE) == 0xFC
                || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);
        return false;
    }

    /// <summary>
    /// 이 주소로 5985 폴백을 해도 되는지. hostPort 는 호스트에 저장된 포트 —
    /// WinRM 포트는 고정(5986/5985)이라 호스트 포트는 RDP 등 다른 용도인데, 이것을 5985 로 둔 것을 "HTTP 를 쓰겠다" 는 명시 지정으로 본다
    /// </summary>
    internal static HttpFallback Decide(string addr, int hostPort)
    {
        if (hostPort == WinRm.HttpPort) return HttpFallback.Allowed;
        var a = (addr ?? "").Trim();
        if (a.Length > 2 && a[0] == '[' && a[^1] == ']') a = a[1..^1];
        if (!IPAddress.TryParse(a, out var ip)) return HttpFallback.CheckEndpoint;
        return IsPrivateOrLocal(ip) ? HttpFallback.Allowed : HttpFallback.Denied;
    }

    /// <summary>호스트 이름으로 연결한 뒤 실제 원격 IP 가 공인이면 막는다 (이름이 가리키는 곳이 DNS 로 바뀌는 경우 포함)</summary>
    internal static void EnsureRemoteAllowed(IPAddress? remote)
    {
        if (remote == null || !IsPrivateOrLocal(remote))
            throw new WinRmHttpPolicyException(PublicBlockedMessage);
    }
}

/// <summary>5985 정책으로 막은 연결. 치명 오류가 아니라 다음 주소로 넘어갈 수 있다</summary>
internal sealed class WinRmHttpPolicyException : InvalidOperationException
{
    public WinRmHttpPolicyException(string message) : base(message) { }
}
