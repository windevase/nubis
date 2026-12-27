using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// ImportMerge: 점프 서버 칸이 이 줄 자신을 적은 것인가(ReadJumpCell) · 앞 줄과의 중복과 목록의 호스트와의 짝짓기에 쓸 식별값(JumpIdsOf)을 정하는 단 한 곳. Plan 과 Apply 가 같이 쓴다.
/// <para>세 판정은 서로 다른 물음이다 — 한 값을 다른 곳에 쓰면 회귀가 난다 (Loop21 · Loop22 · Loop23ImportTests):</para>
/// <code>
/// 점프 서버 칸                              칸의 뜻(JumpCell)  중복 판정(Seen)      짝짓기(Match)
/// 빈 칸                                     Other              null                 null (어느 호스트와도 맞음)
/// 찾지 못함 · 여러 곳                       Other              null                 null
/// 자기 주소(·포트) · 자기 이름 · 이름으로   Own                "own"                "own" (점프 서버 없는 호스트가 먼저, 있는 호스트는 이름이 같을 때만)
///   찾은 줄 · 호스트가 자기와 같은 서버
/// 함께 적힌 공인 IP (자기 줄만 찾음)        Unknown            null                 null — 표에 없는 배스천의 NAT 주소다. "찾지 못함" 과 같다
/// 다른 서버                                 Other              그 서버의 값         그 서버의 값
/// 〃, 사설 IP 가 같은 배스천이 또 있음      Other              "?" + 그 서버의 값   null (어느 배스천인지 모르므로 견주지 않음)
/// </code>
/// <para>불변식: ① 같은 서버를 적은 두 줄(IsSameRow)이 저마다 자신을 어떻게 적었든(이름 · 주소 · 앞 줄의 별칭) 같은 값이라 하나만 등록된다. ② 사설 IP 가 같아도 공인 IP 가 다른 두 배스천은 자기 자신이 아니다.
/// ③ 같은 표를 다시 가져오면 같은 줄이 계속 늘어나지 않는다 — 자신을 적은 줄은 점프 서버를 거치는 같은 주소의 줄 · 호스트와 짝짓지 못하면 체크를 끄고 알린다. (이름이 다르면 점프 서버를 거치는 줄과 자신을 적은 줄은 서로 다른 서버로 본다)</para>
/// </summary>
public static partial class ImportMerge
{
    /// <summary>점프 서버 칸의 뜻: Other = 다른 서버(비었거나 찾지 못한 것 포함), Own = 이 줄 자신, Unknown = 찾은 것이 이 줄뿐이지만 자신을 적은 것이 아님</summary>
    private enum JumpCell { Other, Own, Unknown }

    /// <summary>자기 자신을 적은 줄의 식별값 — 아무것도 거치지 않는 서버</summary>
    private const string OwnJumpId = "own";

    /// <summary>점프 서버 칸을 읽는다. find = 표 · 목록에서 찾기 (ResolveJumpTarget)</summary>
    private static (JumpPick Pick, JumpCell Cell) ReadJumpCell(ImportedHost row, string spec, ImportDefaults d, Func<JumpPick> find)
    {
        if (IsOwnJump(row, spec, d)) return (new JumpPick(row, false, IsPrivateIp(ParseJumpSpec(spec).Host)), JumpCell.Own);
        var pick = find();
        if (!(pick.Target is ImportedHost t ? IsSameRow(t, row, d) : pick.Target is HostEntry e && IsSameHost(e, row, d))) return (pick, JumpCell.Other);
        return IsNatAddress(row, spec) ? (default, JumpCell.Unknown) : (pick, JumpCell.Own);
    }

    /// <summary>두 줄이 같은 서버인가: 종류 · 주소 · 포트가 같고 공인 IP 가 어긋나지 않음. 공인 IP 를 한쪽만 알면 이름이 다르지 않을 때만 — 이름도 다르면 다른 지점의 서버일 수 있다 (IsMaybeOtherBastion 과 같은 기준)</summary>
    private static bool IsSameRow(ImportedHost a, ImportedHost b, ImportDefaults d)
    {
        if (ReferenceEquals(a, b)) return true;
        return EndpointKey(a, d) == EndpointKey(b, d) && SameSiteOrName(SiteOf(a).Ip, SiteOf(b).Ip, CleanText(a.Name), CleanText(b.Name));
    }

    /// <summary>점프 서버로 찾은 목록의 호스트가 이 줄과 같은 서버인가 (IsSameRow 와 같은 기준)</summary>
    private static bool IsSameHost(HostEntry e, ImportedHost row, ImportDefaults d) =>
        Key(e) == EndpointKey(row, d) && SameSiteOrName(SiteOf(e).Ip, SiteOf(row).Ip, e.Label, CleanText(row.Name));

    private static bool SameSiteOrName(string a, string b, string nameA, string nameB) =>
        a == b || ((a.Length == 0 || b.Length == 0) && (SameName(nameA, nameB) || IsUnnamed(nameA) || IsUnnamed(nameB)));

    /// <summary>이 줄이 등록될 때의 Key (종류 · 접속 주소 · 포트)</summary>
    private static string EndpointKey(ImportedHost h, ImportDefaults d)
    {
        var (address, port) = SplitHostPort(h.Address);
        var proto = InferProtocol(h);
        return Key(proto, address, h.Port ?? port ?? (proto == Protocol.Rdp ? d.RdpPort : d.SshPort));
    }

    /// <summary>적은 IP 가 이 줄에 함께 적힌 공인 IP 일 뿐 접속하는 주소 · 사설 IP · 이 서버의 외부 포트는 아닌가 — 그 공인 IP 뒤의 배스천을 적은 것이다</summary>
    private static bool IsNatAddress(ImportedHost row, string spec)
    {
        var (host, port) = ParseJumpSpec(spec);
        return IsPublicIp(host) && !new[] { SplitHostPort(row.Address).Host, row.PrivateIp, row.PrivateAddress }.Any(a => IpKey(a) == IpKey(host))
            && (port == null || port != row.OuterPort);
    }

    /// <summary>
    /// 점프 서버 칸의 IP(·포트)가 이 SSH 줄 자신의 것인가 — 주소가 같은 다른 줄을 점프 서버로 고르지 않게 찾기 전에 본다. 포트를 적지 않았으면 기본 포트를 적은 것이다.
    /// 함께 적힌 공인 IP 는 배스천의 것(NAT)일 수 있어 보지 않는다
    /// </summary>
    private static bool IsOwnJump(ImportedHost h, string spec, ImportDefaults d)
    {
        var (host, port) = ParseJumpSpec(spec);
        if (InferProtocol(h) != Protocol.Ssh || !IsIpLiteral(host)) return false;
        var (address, addrPort) = SplitHostPort(h.Address);
        var own = h.Port ?? addrPort ?? d.SshPort;
        return (port == null ? own == d.SshPort || own == 22 : own == port) && new[] { address, h.PrivateIp }.Any(a => IpKey(a) == IpKey(host));
    }

    /// <summary>한 줄의 점프 서버 식별값. Seen = 앞 줄과 같은 서버인지(중복) 볼 값, Match = 목록의 호스트와 짝지을 때 쓸 값 (null = 구별하지 않음). 위의 표</summary>
    private readonly record struct JumpIds(string? Seen, string? Match);

    /// <summary>
    /// 위의 표대로 식별값을 정한다. 사설 IP 가 같은 배스천 가운데 어느 것인지 모르는 점프 서버(twins)를 중복 판정에서까지 "적지 않음" 으로 보면 다른 배스천을 적은 앞 줄과 중복이 되어 고를 수도 없다 —
    /// 목록의 배스천이면 "어느 것인지 모름" 이라는 따로인 값을 쓴다 (표의 줄이면 앞 줄도 같은 줄을 고른다)
    /// </summary>
    private static JumpIds JumpIdsOf(object? target, bool twins, bool own, ExistingIndex index, ImportDefaults d)
    {
        if (own) return new(OwnJumpId, OwnJumpId);
        if (JumpId(target, index, d) is not { } id) return default;
        return !twins ? new(id, id) : new(target is HostEntry ? "?" + id : id, null);
    }

    /// <summary>
    /// 점프 서버 식별값 — 주소 · 포트가 같아도 서로 다른 점프 서버를 거치면 다른 서버로 본다 (사이트마다 겹치는 사설 IP).
    /// 목록에 이미 있는 서버면 그 Id, 새로 추가될 서버면 주소 키. 점프 서버를 찾지 못했으면 null (= 구별하지 않음)
    /// </summary>
    private static string? JumpId(object? target, ExistingIndex index, ImportDefaults d)
    {
        if (target is HostEntry e) return e.Id.ToString("N");
        if (target is not ImportedHost h) return null;
        var (address, addrPort) = SplitHostPort(h.Address);
        // 다른 지점의 배스천일 수 있으면(공인 IP 가 다름 · 이름이 다르고 한쪽만 공인 IP 를 앎) 그 호스트를 거치는 목록의 서버와 같다고 보지 않는다 (그 서버의 이름 · 사용자를 바꾸지 않게)
        if (FindListed(h, index, d) is { } listed && !IsOtherJumpSite(h, listed) && !IsMaybeOtherBastion(h, listed)) return listed.Id.ToString("N");
        return "new:" + Key(Protocol.Ssh, address, h.Port ?? addrPort ?? d.SshPort) + "|" + SiteOf(h).Ip;
    }

    /// <summary>
    /// 한 서버를 두 줄에 적고 한 줄에만 자기 자신을 적은 것일 수 있는 줄들: 이름 · 종류 · 주소 · 포트가 같고 공인 IP 가 어긋나지 않는 다른 줄이 있는데 둘 중 하나가 자기 자신을 적었고,
    /// 그 줄이 앞에 있거나 이미 목록에 있다. 중복으로 빼면 고를 수도 없으므로 체크만 끈다
    /// </summary>
    private static HashSet<PlanLine> SameButOwnJump(IReadOnlyList<PlanLine> active, Dictionary<PlanLine, ExistingMatch> pairOf)
    {
        var result = new HashSet<PlanLine>(ReferenceEqualityComparer.Instance);
        foreach (var g in active.GroupBy(l => (Key(l.Host!), l.Host!.Label.ToLowerInvariant())).Where(g => g.Any(l => l.OwnJump) && g.Skip(1).Any()))
        {
            var before = new List<(string Site, bool Own)>();
            foreach (var x in g.Where(l => pairOf[l].Match != null).Concat(g.Where(l => pairOf[l].Match == null)))
            {
                var site = SiteOf(x.Source).Ip;
                if (before.Exists(b => (x.OwnJump || b.Own) && (site.Length == 0 || b.Site.Length == 0 || b.Site == site))) result.Add(x);
                before.Add((site, x.OwnJump));
            }
        }
        return result;
    }

    /// <summary>새로 추가될 점프 서버의 식별값에서 공인 IP 를 뺀다 (JumpId 의 "new:주소 키|공인 IP")</summary>
    private static string? WithoutSite(string? jumpId) =>
        jumpId?.StartsWith("new:", StringComparison.Ordinal) == true ? jumpId[..jumpId.LastIndexOf('|')] : jumpId;
}
