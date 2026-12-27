using System;
using System.Linq;

namespace Nubis;

/// <summary>ImportMerge: 주소 칸 읽기 (포트 나누기) · 등록할 수 있는 주소인지 검사</summary>
public static partial class ImportMerge
{
    /// <summary>
    /// 주소 칸에 포트가 붙어 온 경우("host:2222" · "[v6]:22" · "[v6]")를 나눈다. 콜론이 여럿인 IPv6 는 그대로.
    /// 이렇게 하지 않으면 "host:2222" 가 주소로 등록돼 접속할 수 없다 (':' 는 IPv6 때문에 주소 글자로 허용됨)
    /// </summary>
    public static (string Host, int? Port) SplitHostPort(string address)
    {
        var span = (address ?? "").AsSpan().Trim();
        if (span.Length > MaxMetadataLength)
            return (span[..MaxMetadataLength].ToString(), null);
        var s = span.ToString();
        if (s.StartsWith('[') && s.IndexOf(']') is var close && close > 0)
        {
            var rest = s[(close + 1)..];
            var host6 = s[1..close].Trim();
            if (rest.Length == 0) return (host6, null);
            if (rest[0] == ':' && int.TryParse(rest[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p6) && p6 is >= 1 and <= 65535)
                return (host6, p6);
            return (s, null);
        }
        var colon = s.IndexOf(':');
        if (colon > 0 && colon == s.LastIndexOf(':') &&
            int.TryParse(s[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535)
            return (s[..colon], p);
        return (s, null);
    }

    /// <summary>등록할 수 없는 줄의 이유 (주소 · 포트 · 종류), 괜찮으면 null</summary>
    private static string? AddressError(ImportedHost h)
    {
        var address = SplitHostPort(h.Address).Host;
        return InferProtocol(h) == Protocol.Local ? L.T("SSH 또는 RDP 서버만 가져올 수 있습니다.")
            : address.Length == 0 ? L.T("주소가 없습니다.")
            : !IsValidAddress(address) ? L.T("주소 형식이 올바르지 않습니다.")
            // 콜론이 하나뿐이면 IPv6 가 아니라 포트를 읽지 못한 "host:99999" · "host:ssh" 같은 값 (그대로 두면 접속할 수 없는 호스트가 생김)
            : address.Count(c => c == ':') == 1 ? L.T("주소 뒤의 포트 형식이 올바르지 않습니다.")
            // 괄호가 남아 있으면 SplitHostPort 가 읽지 못한 "[v6]:0" · "[v6]:99999" · "[v6]x" (괄호째 등록되면 접속할 수 없음)
            : address.IndexOfAny(new[] { '[', ']' }) >= 0 ? L.T("주소 뒤의 포트 형식이 올바르지 않습니다.")
            : (h.Port is < 1 or > 65535) ? L.T("포트는 1~65535 사이여야 합니다.")
            : null;
    }

    /// <summary>이름이 주소 그 자체인지 ("host:2222" · "[v6]" 처럼 포트 · 괄호가 붙은 형태 포함 — 이름 쪽에 괄호 · 포트가 있어도)</summary>
    private static bool IsAddressName(string name, string address)
    {
        var a = address.Trim();
        if (a.Length == 0) return false;
        return name.Equals(a, StringComparison.OrdinalIgnoreCase)
            || SplitHostPort(name).Host.Equals(SplitHostPort(a).Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>IP 를 그대로 적은 값인가 ("10.0.0.10" · "fe80::1"). "7" 처럼 숫자뿐인 이름은 아니다</summary>
    private static bool IsIpLiteral(string s) => System.Net.IPAddress.TryParse(s, out _) && (s.Contains(':') || s.Count(c => c == '.') == 3);

    /// <summary>
    /// 이름을 모르는 줄인가 — 이름 칸이 비어 파서가 주소로 채웠거나, 이름 칸에 자기 주소를 적었다. 사설 IP 는 지점마다 겹치므로
    /// 이런 이름은 서버를 구별하는 근거가 아니다 (주소로 채운 이름끼리 같아도 이름이 같은 것이 아니다)
    /// </summary>
    private static bool IsUnnamed(ImportedHost h) => CleanText(h.Name).Trim() is var name
        && (name.Length == 0 || new[] { h.Address, h.PrivateAddress, h.PrivateIp, h.PublicIp, h.SharedPublicIp }.Any(a => IsAddressName(name, a ?? "")));

    /// <summary>표의 줄과 목록의 호스트 · 다른 줄의 이름(name)이 같은가. 이름을 모르는 줄(IsUnnamed)은 어느 이름과도 같다고 보지 않는다</summary>
    private static bool HasSameName(ImportedHost row, string name) => CleanText(row.Name).Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase) && !IsUnnamed(row);

    /// <summary>이름이 자기 IP 일 뿐인가 — 점프 서버를 이름으로 찾을 때 쓰지 않는다. 이름으로 찾으면 사설 IP 로 적은 점프 서버가 다른 지점의 것인지 보지 않게 된다 (주소로는 찾는다)</summary>
    private static bool IsOwnIp(string name, params string?[] addresses) =>
        IpKey(SplitHostPort(name).Host) is var ip && IsIpLiteral(ip) && addresses.Any(a => a != null && IpKey(SplitHostPort(a).Host) == ip);

    /// <summary>
    /// IP · 호스트명에 쓸 수 있는 글자만 (공백·@·/ 등이 있으면 잘못 읽은 값). "-" 처럼 글자가 없거나 '-' 로 시작하면 주소가 아니다.
    /// 숫자와 점만 있으면 0~255 네 묶음이어야 한다 ("10.6.0.999" · "10.0.0" 은 오타)
    /// </summary>
    public static bool IsValidAddress(string address) =>
        address.Length is > 0 and <= 253 && address.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':' or '%' or '[' or ']')
        && address[0] != '-' && address.Any(char.IsAsciiLetterOrDigit)
        && (!address.Contains('.') || !address.All(c => char.IsAsciiDigit(c) || c == '.') || IsIpv4(address));

    private static bool IsIpv4(string address) =>
        address.Split('.') is { Length: 4 } parts && parts.All(p => p.Length is > 0 and <= 3 && int.Parse(p, System.Globalization.CultureInfo.InvariantCulture) <= 255);
}
