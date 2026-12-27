using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Nubis;

/// <summary>
/// ImportMerge: 이름 · 주소 칸의 값이 무엇인지(빈 값 · IPv4 · IPv6 · 호스트명 · 이름)를 정하는 단 한 곳. 짝짓기 · 점프 서버 찾기 · 갱신 판정은 모두 여기의 함수만 쓴다 —
/// 규칙이 흩어지면 한 단계에서는 이름이 같다고 보고 다른 단계에서는 이름을 모른다고 본다. 규칙 표는 ImportMerge.JumpPlan.cs 머리말에 있다
/// </summary>
public static partial class ImportMerge
{
    /// <summary>이름 칸에 적힌 값의 종류. HostName = 자기 주소와 같은 호스트명 · 도메인 (서버를 구별하므로 이름이기도 하다)</summary>
    private enum IdKind { Empty, Ipv4, Ipv6, HostName, Name }

    /// <summary>이름 칸의 값을 분류한다. addresses = 그 서버의 주소들 (호스트명과 이름은 글자만으로 가릴 수 없다)</summary>
    private static IdKind Classify(string? name, params string?[] addresses)
    {
        var key = HostKey(CleanText(name));
        return key.Length == 0 ? IdKind.Empty
            : IsIpLiteral(key) ? key.Contains(':') ? IdKind.Ipv6 : IdKind.Ipv4
            : addresses.Any(a => HostKey(a) == key) ? IdKind.HostName : IdKind.Name;
    }

    private static IdKind KindOf(ImportedHost h) => Classify(h.Name, h.Address, h.PrivateAddress, h.PrivateIp, h.PublicIp, h.SharedPublicIp);

    // ───────── 주소 키 ─────────

    /// <summary>주소 키: 비교용 주소 (소문자, IPv6 는 줄인 표기로)</summary>
    private static string IpKey(string? address)
    {
        var s = (address ?? "").Trim();
        return s.Contains(':') && IPAddress.TryParse(s, out var ip) ? ip.ToString() : s.ToLowerInvariant();
    }

    /// <summary>포트 · 괄호가 붙어 있을 수 있는 값의 주소 키 ("Host:22" → "host", "[FD00::A]:22" → "fd00::a")</summary>
    private static string HostKey(string? value) => IpKey(SplitHostPort(value ?? "").Host);

    private static string PortKey(string ip, int port) => ip + "|" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>IP 를 그대로 적은 값인가 ("10.0.0.10" · "fe80::1"). "7" 처럼 숫자뿐인 값은 아니다 (IPAddress 는 0.0.0.7 로 읽는다)</summary>
    private static bool IsIpLiteral(string s) => IPAddress.TryParse(s, out _) && (s.Contains(':') || s.Count(c => c == '.') == 3);

    internal static bool IsPublicIp(string address) => IsIpLiteral(address) && !WinRmPolicy.IsPrivateOrLocal(IPAddress.Parse(address));

    private static bool IsPrivateIp(string address) => IsIpLiteral(address) && !IsPublicIp(address);

    // ───────── 이름 ─────────

    /// <summary>두 이름의 글자가 같은가 (앞뒤 공백 · 대소문자 · IPv6 표기 무시, 빈 이름은 같지 않음). IP 도 같은 글자면 같다 — 이름이 같다는 근거로는 SameName 을 쓴다</summary>
    private static bool SameText(string a, string b) => a.AsSpan().Trim() is { Length: > 0 } x && (x.Equals(b.AsSpan().Trim(), StringComparison.OrdinalIgnoreCase) || (x.Contains(':') && b.Contains(':') && IpKey(a) == IpKey(b)));

    /// <summary>적힌 이름의 글자가 같은가 (빈 값끼리도 같다) — 이름이 같은 서버라는 근거가 아니라, 한 서버를 여러 줄에 적은 표인지 볼 때 쓴다</summary>
    private static bool SameLabel(string a, string b) => SameText(a, b) || (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b));

    /// <summary>두 이름이 같은 서버라고 볼 근거가 되는가: 글자가 같고 이름을 아는 값이다. IP 는 이름이 아니므로 어느 이름과도 같다고 보지 않는다. 호스트명은 이름이다</summary>
    private static bool SameName(string a, string b) => SameText(a, b) && !IsUnnamed(a);

    /// <summary>이름을 모르는 값인가 — 비었거나 IP 다. 사설 IP 는 지점마다 겹치므로 서버를 구별하는 근거가 아니다 (주소로 채운 이름끼리 같아도 이름이 같은 것이 아니다)</summary>
    private static bool IsUnnamed(string? name) => Classify(name) is IdKind.Empty or IdKind.Ipv4 or IdKind.Ipv6;

    private static bool IsUnnamed(ImportedHost h) => IsUnnamed(h.Name);

    /// <summary>
    /// 사람이 붙인 이름이 없는 줄인가 — 이름을 모르거나, 이름이 자기 호스트명이다 (이름 칸이 비어 파서가 주소로 채운 줄 · HostName 없는 ssh_config 의 Host 를 구별할 수 없다).
    /// 붙여 둔 이름을 주소로 덮지 않을 때 쓴다
    /// </summary>
    private static bool IsAddressOnly(ImportedHost h) => KindOf(h) != IdKind.Name;

    /// <summary>표의 줄과 목록의 호스트 · 다른 줄의 이름(name)이 같은가 (SameName)</summary>
    private static bool HasSameName(ImportedHost row, string name) => SameName(CleanText(row.Name), name);

    /// <summary>목록의 호스트 이름이 이 이름과 같은가 (SameName)</summary>
    private static bool IsNamed(HostEntry e, string name) => SameName(e.Label, name);

    /// <summary>이름이 주소 그 자체인지 ("host:2222" · "[v6]" 처럼 포트 · 괄호가 붙은 형태 포함 — 이름 쪽에 괄호 · 포트가 있어도)</summary>
    private static bool IsAddressName(string name, string address) => HostKey(address) is { Length: > 0 } a && HostKey(name) == a;

    /// <summary>
    /// 이름이 자기 주소(IP · 접속하는 호스트명)인가 — 점프 서버를 이름으로 찾는 색인에 넣지 않고 주소 · 포트로만 찾는다. 이름으로 찾으면 적은 포트를 보지 않아
    /// 같은 도메인의 다른 포트(NAT 뒤의 다른 서버)에 로그인한다. 짝짓기 · 갱신에서는 호스트명도 이름이다(SameName)
    /// </summary>
    private static bool IsOwnAddress(ImportedHost h) =>
        IsAddressName(CleanText(h.Name), h.Address) || IsOwnIp(CleanText(h.Name), h.PrivateAddress, h.PrivateIp, h.PublicIp, h.SharedPublicIp);

    /// <summary>목록의 호스트 이름이 자기 주소인가 (위와 같은 규칙)</summary>
    private static bool IsOwnAddress(HostEntry e, IReadOnlySet<string> sharedIps) =>
        Addresses(e, sharedIps).Any(a => IsAddressName(e.Label, a)) || IsOwnIp(e.Label, e.PublicIp, e.SharedPublicIp);

    private static bool IsOwnIp(string name, params string?[] addresses) => HostKey(name) is var ip && IsIpLiteral(ip) && addresses.Any(a => HostKey(a) == ip);

    // ───────── 이름으로 적힌 사설 IP ─────────

    /// <summary>
    /// 사설 IP 를 주소로 적지 않은(공인 IP · 호스트명만 있는 NAT) 줄의 이름이 사설 IP 면 그것이 그 서버의 사설 IP 다 — PrivateAddress 로 옮겨,
    /// 같은 사설 IP 를 주소로 가진 다른 지점의 배스천과 함께 본다
    /// </summary>
    private static ImportedHost WithNamedPrivateIp(ImportedHost h) =>
        h is { PrivateAddress: null, SharedPublicIp: null, PrivateIp: null, PublicIp: null } && !IsPrivateIp(HostKey(h.Address)) && HostKey(CleanText(h.Name)) is var ip && IsPrivateIp(ip)
            ? h with { PrivateAddress = ip } : h;

    /// <summary>목록의 호스트에 사설 IP 가 없고(공인 IP · 호스트명만) 이름이 사설 IP 면 그 사설 IP (위와 같은 규칙), 아니면 null</summary>
    private static string? NamedPrivateIp(HostEntry e) =>
        HostKey(e.Label) is var ip && IsPrivateIp(ip) && !Addresses(e).Any(a => IsPrivateIp(IpKey(a))) ? ip : null;
}
