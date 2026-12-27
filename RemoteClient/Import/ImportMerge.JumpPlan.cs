using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// ImportMerge: 줄마다 점프 서버를 실제로 연결할지(새 호스트) · 짝지은 호스트를 갱신해도 되는지(이미 있음)를 미리보기에서 한 번만, 같은 판정(JumpPlan)으로 정한다. 미리보기 · 가져오기 창 · MCP 승인 · Apply 가 모두 이 결과(ImportRow)를 쓴다 —
/// 고른 줄만으로 다시 계산하면 비운다고 보인 줄이 연결된다.
/// <para>지키는 규칙 (Loop18ImportTests · Loop19ImportTests · Loop20ImportTests · Loop21ImportTests · Loop22ImportTests · Loop23ImportTests 가 무작위 표로 확인한다. 새 갈래가 나오면 예외를 더하지 말고 이 규칙 가운데 무엇이 깨졌는지 본다):</para>
/// <list type="number">
/// <item>신원: 목록의 호스트를 갱신하려면 이름이 같거나, 이름이 달라도 다른 지점이라는 의심이 없어야 한다. 점프 서버를 적은 줄은 그 점프 서버가 목록의 이 호스트가 있는 지점의 것이라고 볼 수 있을 때(JumpProof.Sure)만 의심이 없다 — 찾지 못함 · 여러 곳 · 확인 필요는 물론, 어느 서버인지는 알아도 주소가 같은 다른 지점의 배스천이 목록에 따로 있거나(근거가 확실해졌다고 풀리지 않는다) 점프 서버 줄 자신이 모름이면 "모름" 이다. 공인 IP 까지 같으면 이름이 달라도 같은 서버다(IsSameServer)</item>
/// <item>이름: IP 는 이름이 아니다. 이름 · 주소 칸의 값은 ImportMerge.Identity.cs 의 함수로만 가리고, 짝짓기 · 점프 서버 찾기 · 갱신 판정이 아래 표를 똑같이 따른다. 이름을 모르는 줄 · 호스트는 이름이 같다는 근거로도, 이름으로 적은 점프 서버로도 쓰지 않는다 — 사설 IP 로 적은 점프 서버는 무엇으로 찾았든 다른 지점의 것인지 본다</item>
/// <item>근거의 단조성: 표에서 배스천 줄을 빼거나 그 주소가 틀려 점프 서버를 찾지 못하게 됐다고 이름이 다른 호스트의 갱신이 풀리지 않는다 (이름으로 적은 점프 서버가 목록에 그 이름으로 있으면 그것을 적은 것으로 본다)</item>
/// <item>종류 무관: 점프 서버를 쓰지 않는 RDP 줄도 적은 점프 서버를 SSH 줄과 같은 방법으로 판정한다 (근거로만 쓰고 연결 · 중복 판정에는 쓰지 않는다)</item>
/// <item>다른 지점일 수 있는 배스천(IsMaybeOtherBastion): 이름이 다르거나 없는 줄은 그 배스천을 갱신하지 않고, 그 배스천을 거친다고 적은 줄은 이름이 같아도 갱신하지 않는다. 연결할 때는 체크를 끈다. 사설 IP 로 적은 점프 서버가 여러 곳이라 어느 배스천인지 몰라도 그 사설 IP 의 그런 배스천은 모두 갱신하지 않는다 — 다른 지점이라는 근거가 늘었다고 풀리지 않는다</item>
/// <item>키(JumpSites.KeyOf): 사설 · 공인 IP 가 같은 배스천 줄들은 등록 여부와 관계없이 한 키를 쓰되, 위의 배스천끼리는 키를 나눠 쓰지 않는다 — 나눠 쓰면 주소로 적은 점프 서버가 하나로 가려진 것처럼 보인다</item>
/// <item>한 판정: 갱신은 KeepNote, 연결은 PlanJumps 한 곳에서만 정한다</item>
/// <item>점프 서버의 포트: 적었으면 그 포트의 서버만이다. 적지 않으면 SSH 기본 포트(설정의 기본 포트, 없으면 22)의 서버다. 그런 서버가 없는데 포트가 다른 서버가 둘 이상이면 비운다 (AddressMap — 표와 목록이 같은 규칙). 표에는 하나뿐이어도 목록에 그 주소의 다른 포트가 있으면 연결하되 체크를 끈다(OtherPort). IP 든 호스트명이든 같다 — 이름이 자기 주소인 서버는 이름으로 찾지 않는다(IsOwnAddress). 이름에 포트를 붙여 적었으면 이름 · 포트가 맞는 서버가 먼저이고, 없으면 이름이 같은 서버에 연결하되 체크를 끈다(FindByName · PortDoubt). 자기 주소를 적었으면 다른 줄을 찾지 않는다(IsOwnJump)</item>
/// <item>순서 무관: 여럿이 맞으면 첫 줄 · 목록의 첫 호스트를 고르지 않는다. 같은 서버를 두 줄에 적었으면 중복으로 빠지는 줄의 "모름" 도 등록되는 줄의 것이고, 사설 IP 가 같은 배스천이 또 있으면(Twins — 포트를 적지 않았으면 포트가 다른 것도) 그 점프 서버로 짝을 고르지 않고 지점의 근거로도 쓰지 않는다. 기본 포트의 서버에 연결하는 것과 그 서버의 지점이라고 믿는 것은 다르다</item>
/// <item>중복 등록: 줄과 목록의 호스트가 둘 다 이름이 없고 주소 · 포트가 같은데 공인 IP 나 점프 서버가 달라 짝짓지 못했으면, 새 호스트로 두되 체크를 끄고 알린다. 자기 자신을 적은 줄은 점프 서버를 연결하지 않지만 빈 칸과 같지 않다 — 직접 접속하는 서버라고 적은 것이라, 점프 서버를 거치는 같은 주소의 줄 · 호스트와 짝짓지 못하면 역시 체크를 끄고 알린다 (ImportMerge.JumpIdentity.cs 의 표)</item>
/// <item>이름이 같은 호스트의 점프 서버가 달라 맨 뒤로 미룬 줄이 있으면, 이름이 다른 줄은 그 호스트를 차지하지 않는다 (MatchExisting 의 awaited)</item>
/// </list>
/// <para>이름 칸의 값 (Classify) — 이름의 근거: 글자가 같으면 같은 서버로 보는가(SameName), 라벨: 갱신할 때 붙여 둔 이름을 이 값으로 바꾸는가(IsAddressOnly 가 아님):</para>
/// <code>
/// 값                    종류       이름의 근거  라벨    점프 서버로 적었을 때 찾는 법
/// (빈 칸)               Empty      아님         그대로  -
/// 10.0.0.10 · 1.1.1.1   Ipv4       아님         그대로  주소(·포트)로. 사설 IP 면 다른 지점의 것인지 본다(ByPrivateIp)
/// fd00::a               Ipv6       아님         그대로  〃 (줄인 표기로 견준다 — IpKey)
/// web1.corp.com         HostName   맞음         그대로  주소(·포트)로. 자기 주소와 같은 글자일 때만 HostName 이다
/// web1 · 7              Name       맞음         바꿈    이름 → 주소로. 숫자뿐인 값은 IP 가 아니다
/// </code>
/// <para>사설 IP 를 주소로 적지 않은 줄 · 호스트(공인 IP · 호스트명만 있는 NAT)의 이름이 사설 IP 면 그 서버의 사설 IP 다 (WithNamedPrivateIp · NamedPrivateIp) —
/// 같은 사설 IP 를 주소로 가진 배스천과 공인 IP 가 어긋나면 여러 곳이다. 접속 주소로 적은 서버가 먼저다</para>
/// </summary>
public static partial class ImportMerge
{
    /// <summary>
    /// 한 줄의 점프 서버 판정. Via = 실제로 거칠 줄 · 호스트 (표기가 가리키는 줄이 중복이면 그 줄과 이름 · 주소가 같은 목록의 호스트나 그 대신 등록되는 줄, 없거나 자기 자신이면 null), Listed = Via 와 같은 목록의 호스트,
    /// SiteNote · SameAsList = OtherSiteNote 의 결과, OtherSites = 어느 곳의 것인지 몰라 비움, Dropped = 한 단계 규칙으로 비움, Unsure = 다른 지점의 것일 수 있음, Reason = 그 이유
    /// </summary>
    private sealed record JumpPlan(object? Via, HostEntry? Listed, string? SiteNote, bool SameAsList, bool OtherSites, bool Unsure, string? Reason)
    {
        public bool Dropped { get; set; }
        /// <summary>적은 점프 서버로 이 줄이 어느 지점의 서버인지 알 수 있는가 (KeepNote 가 쓴다)</summary>
        public JumpProof Proof { get; set; }
        /// <summary>Unsure 의 까닭이 점프 서버의 포트뿐이다 (다른 지점의 것이라는 근거는 없음)</summary>
        public bool PortOnly { get; init; }
    }

    /// <summary>
    /// 줄에 적은 점프 서버가 그 줄의 지점을 얼마나 밝혀 주는가: None = 적지 않음(자기 자신을 적은 것 포함), Sure = 어느 서버인지 확실하고 다른 지점의 것이라는 근거가 없음,
    /// Unknown = 찾지 못함 · 여러 곳에 있음 · 다른 지점의 것일 수 있음, OtherBastion = 이름이 다르거나 없고 주소만 같은 목록의 호스트와 맞음 (다른 지점의 배스천일 수 있음)
    /// </summary>
    private enum JumpProof { None, Sure, Unknown, OtherBastion }

    /// <summary>적은 점프 서버를 따라간 결과 (PlanJumps 의 JumpPlan 이 되기 전). OtherBastion = 다른 지점의 배스천일 수 있는 Listed (어느 것인지 모르면 null — StandIns.UnclearOf 의 후보들) 와 맞음</summary>
    private readonly record struct JumpRoute(object? Via, HostEntry? Listed, bool OtherSites, bool Unsure, string? Reason, bool OtherBastion, bool Self);

    /// <summary>등록하거나 갱신할 줄(중복 · 오류가 아닌 줄)의 점프 서버 판정. "이미 있음" 줄도 같은 판정을 써서 KeepNote 가 갱신을 막는다 — 새 줄만 보면 표의 서버가 모두 이미 있을 때 다른 지점의 호스트가 바뀐다</summary>
    private static Dictionary<PlanLine, JumpPlan> PlanJumps(List<PlanLine> lines, Dictionary<PlanLine, ExistingMatch> pairOf, Dictionary<object, HostEntry> existingOf, ExistingIndex index, ImportDefaults d, out IReadOnlySet<HostEntry> otherBastions)
    {
        var stands = new StandIns(lines, pairOf);
        var inTable = existingOf.Values.ToHashSet<HostEntry>(ReferenceEqualityComparer.Instance);
        var plans = new Dictionary<PlanLine, JumpPlan>(ReferenceEqualityComparer.Instance);
        var suspects = new HashSet<HostEntry>(ReferenceEqualityComparer.Instance);
        otherBastions = suspects;
        var looked = new HashSet<string>(StringComparer.Ordinal);
        ILookup<string, HostEntry>? maybeOthers = null;
        var doubted = new List<PlanLine>();   // 자신과 같은 서버인 중복 줄이 모르는 점프 서버를 적은 줄
        // 주소가 같은 줄이 둘 이상 등록되거나 갱신되는 주소 — 어느 배스천인지 모르는 줄이 그 가운데 있으면, 다른 줄과 같은 서버이거나 다른 배스천을 거치는 서버일 수 있어 체크를 끈다 (중복으로 빼지 않는 대신)
        var crowded = lines.Where(l => l is { Host: not null, Duplicate: false }).GroupBy(l => Key(l.Host!)).Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var vias = new List<(JumpPlan Plan, PlanLine Via)>();   // 표의 줄을 거치는 줄
        foreach (var line in lines)
        {
            if (line.Host is not { } host) continue;
            var r = Follow(line);
            // 사설 IP 로 적었는데 어느 배스천인지 모르면(여러 곳 · 포트만 다른 배스천이 또 있음) 그 사설 IP 의 다른 지점일 수 있는 배스천을 모두 의심한다
            if (line.JumpWritten && !r.Self && (r.Via == null || r.OtherSites || line.JumpTwins)
                && IpKey(ParseJumpSpec(CleanText(line.Source.JumpHost)).Host) is var lan && IsPrivateIp(lan) && looked.Add(lan)) suspects.UnionWith(MaybeOthersAt(lan));
            if (r.OtherBastion) suspects.UnionWith(r.Listed != null ? new[] { r.Listed } : stands.UnclearOf((ImportedHost)r.Via!)!);   // 등록되지 않는 중복 줄이 적은 점프 서버도 근거다
            if (line.Duplicate)
            {
                // 같은 서버를 두 줄에 적고 한 줄에만 점프 서버를 적어도 판정이 줄 순서에 달려 있지 않게, 이름이 같거나 없는 중복 줄의 모름은 대신 등록되는 줄의 것이다
                if (stands.Find(line.Source) is ImportedHost stand && (HasSameName(line.Source, CleanText(stand.Name)) || IsUnnamed(line.Source) || IsUnnamed(stand)) && stands.LineOf(stand) is { } own && pairOf.TryGetValue(own, out var pair) && ProofOf(line, r, line.OtherSites, pair.Match) is JumpProof.Unknown or JumpProof.OtherBastion) doubted.Add(own);
                continue;
            }
            if (pairOf[line].TakenBy != null) continue;
            var linked = host.Protocol == Protocol.Ssh ? r : default;   // RDP 줄은 연결하지 않는다
            var note = OtherSiteNote(host, index, linked.OtherSites, out var sameAsList);
            var otherSites = linked.OtherSites || (host.Protocol == Protocol.Ssh && sameAsList && line.SameTrust == JumpTrust.Other);
            // 점프 서버만 달라 짝짓지 못한 이름 없는 서버 — 배스천의 주소 표기를 바꾼 같은 표일 수 있다. 다른 서버라면 적은 점프 서버가 맞으므로 비우지는 않는다
            if (!sameAsList && pairOf[line].Match == null && UnnamedTwin(host) is { } twin)
                (sameAsList, note) = (true, L.F("목록의 '{0}' 와 주소가 같고 점프 서버가 다른데 둘 다 이름이 없습니다. 같은 서버일 수 있으니 다른 서버일 때만 등록하세요.", twin.DisplayName));
            // 자기 자신을 적은 줄은 점프 서버를 거치는 호스트와 이름이 같을 때만 맞춘다 — 빈 칸이었다면 맞았을 호스트가 있으면 알리고 체크를 끈다 (표의 다른 이름의 줄과 맞은 호스트는 빼고)
            if (!sameAsList && line.OwnJump && pairOf[line].Match == null && ListedAt(line, host) is { } direct)
                (sameAsList, note) = (true, L.F("점프 서버 칸에 이 서버 자신을 적어 직접 접속하는 서버로 보았는데, 점프 서버를 거치는 '{0}' 가 목록에 같은 주소로 있습니다. 같은 서버일 수 있으니 다른 서버일 때만 등록하세요.", direct.DisplayName));
            var proof = ProofOf(line, r, otherSites, pairOf[line].Match);
            // 포트가 의심스러운 점프 서버는 연결할 때만 체크를 끈다 — 어느 지점의 서버인지는 달라지지 않으므로 갱신의 근거(Proof)는 그대로다
            var (site, port) = (linked.Unsure || (host.Protocol == Protocol.Ssh && line is { JumpTwins: true, Target: HostEntry } && crowded.Contains(Key(host))), host.Protocol == Protocol.Ssh && line.OtherPort != PortDoubt.None);
            var plan = plans[line] = new JumpPlan(linked.Via, linked.Listed, note, sameAsList, otherSites, site || port, linked.Reason) { Proof = proof, PortOnly = port && !site };
            if (proof == JumpProof.Sure && r.Via is ImportedHost jump && stands.LineOf(jump) is { } jumpLine) vias.Add((plan, jumpLine));
        }
        foreach (var own in doubted)
            if (plans.GetValueOrDefault(own) is { Proof: JumpProof.None or JumpProof.Sure } p) p.Proof = JumpProof.Unknown;
        // 점프 서버 줄 자신이 어느 지점의 것인지 모르면 그것을 거친다고 적은 줄도 모른다 (목록의 호스트와 같은 서버임이 분명한 줄은 빼고)
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (plan, via) in vias)
            {
                if (plan.Proof != JumpProof.Sure || plans.GetValueOrDefault(via)?.Proof is not (JumpProof.Unknown or JumpProof.OtherBastion)) continue;
                if (pairOf[via].Match is { } known && IsSameServer(via.Source, known)) continue;
                (plan.Proof, changed) = (JumpProof.Unknown, true);
            }
        }

        // 점프는 한 단계만: 먼저 연결한 쪽이 남는다. 기본으로 체크하지 않는 줄은 나중에 본다 — 등록되지 않을 줄 때문에 등록할 줄의 점프 서버가 비지 않게.
        // "이미 있음" 줄은 점프 서버를 바꾸지 않으므로 세지 않는다
        var kept = new HashSet<object>(ReferenceEqualityComparer.Instance);    // 점프가 남는 줄
        var used = new HashSet<object>(ReferenceEqualityComparer.Instance);    // 다른 줄의 점프 서버가 된 줄 · 호스트
        foreach (var line in lines.Where(l => plans.ContainsKey(l) && pairOf[l].Match == null).OrderBy(l => plans[l].Unsure || plans[l].SameAsList || l.SameName || pairOf[l].Unclear != null))
        {
            var p = plans[line];
            if (p.Via == null || p.OtherSites) continue;
            if (kept.Contains(p.Via) || (p.Listed ?? p.Via as HostEntry)?.JumpHostId != null || used.Contains(line.Source)) p.Dropped = true;
            else
            {
                kept.Add(line.Source);
                used.Add(p.Via);
            }
        }
        return plans;

        JumpProof ProofOf(PlanLine line, JumpRoute r, bool otherSites, HostEntry? match) => !line.JumpWritten || r.Self ? JumpProof.None : r.OtherBastion ? JumpProof.OtherBastion
            : line.Target == null || r.OtherSites || otherSites || r.Unsure || line.JumpTwins || IsListedElsewhere(r, match) ? JumpProof.Unknown : JumpProof.Sure;

        // 이 사설 IP 를 쓰는 목록의 배스천 가운데, 이름이 다르거나 없는 표의 줄과 맞은 다른 지점일 수 있는 것
        IEnumerable<HostEntry> MaybeOthersAt(string ip) => (maybeOthers ??= pairOf
            .Where(x => x.Value.Match is { Protocol: Protocol.Ssh } m && IsMaybeOtherBastion(x.Key.Source, m))
            .SelectMany(x => Addresses(x.Value.Match!).Append(NamedPrivateIp(x.Value.Match!)).Append(x.Key.Source.PrivateAddress).Select(IpKey).Distinct().Select(a => (Ip: a, Host: x.Value.Match!)))
            .ToLookup(x => x.Ip, x => x.Host, StringComparer.Ordinal))[ip];

        // 이 줄과 주소 · 포트 · 종류가 같고 둘 다 이름이 없는 목록의 호스트 (표의 다른 줄과 맞은 호스트는 이 줄의 서버가 아니다)
        HostEntry? UnnamedTwin(HostEntry host) => !IsUnnamed(host.Label) ? null
            : index.Candidates(host, samePublic: false).FirstOrDefault(e => IsUnnamed(e.Label) && !inTable.Contains(e));

        // 자기 자신을 적은 줄과 주소 · 포트 · 종류가 같은 목록의 호스트 (다른 곳의 서버는 빼고). 표의 다른 줄과 맞은 호스트는 그 줄과 이름까지 같을 때만 — 한 서버를 두 줄에 적은 표다
        HostEntry? ListedAt(PlanLine line, HostEntry host) => index.Candidates(host, samePublic: false)
            .FirstOrDefault(e => !IsOtherSite(SiteOf(line.Source), host.Label, host.Address, e) && (!inTable.Contains(e) || IsNamed(e, host.Label) || (IsUnnamed(e.Label) && IsUnnamed(host.Label))));

        // 점프 서버와 주소가 같은 다른 서버(다른 지점의 배스천)가 목록에 따로 있는가 — 있으면 짝지은 호스트(match)가 어느 배스천의 지점에 있는지 모른다. 목록에서 이미 바로 그 점프 서버를 거치는 호스트는 분명하다
        bool IsListedElsewhere(JumpRoute r, HostEntry? match)
        {
            if (match == null) return false;   // 갱신할 호스트가 없는 줄
            var known = r.Listed ?? r.Via as HostEntry;
            if (known != null && match.JumpHostId == known.Id) return false;
            var row = r.Via as ImportedHost;
            if ((known ?? (row == null ? null : stands.HostOf(row))) is not { } jump) return false;
            var site = KnownSite(jump).Ip;
            return new[] { jump.Address, row?.PrivateAddress, NamedPrivateIp(jump) }.Where(a => a != null).Distinct().SelectMany(a => index.SshAt(a!, jump.Port)).Any(o => !ReferenceEquals(o, known) && !IsSame(o, KnownSite(o).Ip));

            // 공인 IP 까지 같거나, 이름이 같고 공인 IP 가 어긋나지 않으면 같은 배스천을 (다른 포트로) 한 번 더 등록한 것이다
            bool IsSame(HostEntry o, string ip) => ip.Length > 0 && site.Length > 0 ? ip == site : IsNamed(o, jump.Label);
        }

        JumpRoute Follow(PlanLine line)
        {
            var via = stands.Find(line.Target);
            var reason = via is HostEntry e && line.Picked is not ImportedHost && !inTable.Contains(e) ? L.F("이 표에 점프 서버 줄이 없어 목록의 '{0}' 로 연결합니다.", e.DisplayName) : null;
            // 점프 서버로 적은 줄과 실제로 거칠 줄의 이름이 다르면, 주소만 같은 다른 지점의 배스천일 수 있다 — 적은 줄과 이름까지 같은 호스트가 목록에 있으면 그것이 맞다
            var written = line.Picked as ImportedHost;
            var renamed = via is ImportedHost stand && written != null && !ReferenceEquals(stand, written) && !HasSameName(written, CleanText(stand.Name));
            if (renamed && FindNamed(written!, index, d) is { } named) (via, renamed) = (named, false);
            var listed = via is ImportedHost row ? existingOf.GetValueOrDefault(row) : null;   // 점프 서버가 이미 목록에 있으면 실제로 연결될 호스트
            var otherSites = line.OtherSites || (via == null && line.Target != null) || (via is ImportedHost own && IsOtherJumpSite(own, listed));
            var self = ReferenceEquals(via, line.Source);
            if (self) (via, listed) = (null, null);   // 자기 자신은 거칠 수 없다
            bool onlyIp = false, onlyAddress = false;
            if (via is ImportedHost jump)
            {
                if (IsMaybeOtherBastion(jump, listed) || (written != null && IsMaybeOtherBastion(written, listed)))
                    (onlyIp, onlyAddress, reason) = (true, true, IsUnnamed(jump) || (written != null && IsUnnamed(written))
                        ? L.F("표의 점프 서버 줄에 이름이 없고 목록의 '{0}' 와 주소만 같습니다.", listed!.DisplayName) : L.F("표의 점프 서버가 목록의 '{0}' 와 이름이 다르고 주소만 같습니다.", listed!.DisplayName));
                else if (renamed && (KnownSite(jump).Ip.Length == 0) != (KnownSite(written!).Ip.Length == 0))
                    (onlyIp, reason) = (true, IsUnnamed(written!) || IsUnnamed(jump)
                        ? L.F("표의 '{0}' 줄과 '{1}' 줄은 주소만 같고 이름이 없는 줄이 있습니다.", NameOf(written!), NameOf(jump)) : L.F("표의 '{0}' 줄과 '{1}' 줄은 이름이 다르고 주소만 같습니다.", NameOf(written!), NameOf(jump)));
                else if (renamed && stands.HostOf(written!) is { } dup && index.Candidates(dup, samePublic: false).Count > 1)   // 이름이 다른 배스천이 목록에 따로 있는 주소라 별칭으로 볼 수 없다
                    (onlyIp, reason) = (true, ManyListed(written!));
                else if (stands.UnclearOf(jump) != null)   // 기본으로 고르면 가져올 때마다 같은 배스천이 하나씩 늘어난다
                    (onlyIp, onlyAddress, reason) = (true, IsUnnamed(jump) && stands.UnclearOf(jump)!.Any(e => IsUnnamed(e.Label) && IsMaybeOtherBastion(jump, e)), ManyListed(jump));
            }
            if (!onlyIp) reason = line.OtherPort switch
            {
                PortDoubt.InList => L.T("목록에 주소가 같고 포트가 다른 SSH 서버가 또 있습니다. 점프 서버의 포트를 적으면 그 서버로 연결합니다."),
                PortDoubt.InTable => L.T("표에 주소가 같고 포트가 다른 SSH 서버가 또 있습니다. 점프 서버의 포트를 적으면 그 서버로 연결합니다."),
                PortDoubt.Written => L.T("점프 서버로 적은 이름의 서버 가운데 적은 것과 포트가 다른 것이 있습니다. 연결할 서버의 포트를 확인하세요."),
                _ => reason,
            };
            return new JumpRoute(via, listed, otherSites, onlyIp || line.Trust == JumpTrust.Unsure, reason, onlyAddress, self);
        }

        static string ManyListed(ImportedHost h) => L.F("표의 '{0}' 줄과 주소가 같은 호스트가 목록에 여럿이라 어느 것인지 알 수 없습니다.", NameOf(h));
    }

    /// <summary>
    /// 점프 서버가 될 표의 줄(jump)이 목록의 호스트와 "이미 있음" 으로 맞았지만 이름이 다르거나 없고, 공인 IP 를 한쪽만 아는가 —
    /// 사설 IP 만 같은 다른 지점의 배스천일 수 있다. 클라우드 호스트는 이름이 표와 다른 것이 보통이라 보지 않는다
    /// </summary>
    private static bool IsMaybeOtherBastion(ImportedHost jump, HostEntry? listed) =>
        listed is { IsCloud: false } && (KnownSite(jump).Ip.Length > 0) != (KnownSite(listed).Ip.Length > 0) && !HasSameName(jump, listed.Label);

    /// <summary>점프 서버로 적은 표의 줄과 이름 · 주소 · 포트가 같은 목록의 SSH 호스트. 공인 IP 가 다르거나 그런 호스트가 여럿이면 어느 것인지 몰라 null</summary>
    private static HostEntry? FindNamed(ImportedHost row, ExistingIndex index, ImportDefaults d) =>
        FindListed(row, index, d) is { } e && HasSameName(row, e.Label) && !IsOtherJumpSite(row, e) ? e : null;

    private static string NameOf(ImportedHost h) => TruncateSpec(CleanText(h.Name).Trim());

    /// <summary>중복이라 등록하지 않는 줄 → 그 대신 등록되는 줄</summary>
    private sealed class StandIns
    {
        private readonly Dictionary<object, PlanLine> _lineOf = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, List<PlanLine>> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<HostEntry, PlanLine> _ownerOf = new(ReferenceEqualityComparer.Instance);   // 목록의 호스트 → 그것과 "이미 있음" 으로 맞은 줄
        private readonly Dictionary<PlanLine, ExistingMatch> _pairOf;

        public StandIns(List<PlanLine> lines, Dictionary<PlanLine, ExistingMatch> pairOf)
        {
            _pairOf = pairOf;
            foreach (var l in lines)
            {
                _lineOf.TryAdd(l.Source, l);
                if (l.Host == null || l.Duplicate) continue;
                if (pairOf[l].Match is { } m) _ownerOf.TryAdd(m, l);
                if (!_byKey.TryGetValue(Key(l.Host), out var same)) _byKey[Key(l.Host)] = same = new List<PlanLine>(1);
                same.Add(l);
            }
        }

        /// <summary>점프 서버로 고른 줄 대신 실제로 등록되는 줄 (중복이 아니면 그대로). 공인 IP 가 다른 여러 줄과 겹쳐 어느 것인지 모르면 null</summary>
        public object? Find(object? target)
        {
            if (target is not ImportedHost || !_lineOf.TryGetValue(target, out var line) || line.Host == null) return target;
            if (!line.Duplicate) return Owner(line).Source;
            var site = SiteOf(line.Source).Ip;
            var same = _byKey.GetValueOrDefault(Key(line.Host)) ?? new List<PlanLine>();
            var here = site.Length == 0 ? same : same.Where(l => SiteOf(l.Source).Ip == site).ToList();
            if (here.Count == 0) here = same.Where(l => SiteOf(l.Source).Ip.Length == 0).ToList();
            var found = here.Select(Owner).Distinct(ReferenceEqualityComparer.Instance).Take(2).ToList();
            return found.Count == 1 ? ((PlanLine)found[0]!).Source : null;
        }

        /// <summary>이 줄이 목록의 어느 호스트와 같은지 가리지 못해 새 호스트로 둔 줄이면 그 후보들 (아니면 null)</summary>
        public IReadOnlyList<HostEntry>? UnclearOf(ImportedHost row) => _lineOf.GetValueOrDefault(row) is { } l ? _pairOf.GetValueOrDefault(l).Unclear : null;

        /// <summary>표의 줄을 등록할 때의 호스트 (오류 줄이면 null)</summary>
        public HostEntry? HostOf(ImportedHost row) => _lineOf.GetValueOrDefault(row)?.Host;

        /// <summary>표의 줄에 해당하는 미리보기 줄</summary>
        public PlanLine? LineOf(ImportedHost row) => _lineOf.GetValueOrDefault(row);

        private PlanLine Owner(PlanLine l) => _pairOf[l].TakenBy is { } taken ? _ownerOf.GetValueOrDefault(taken, l) : l;
    }
}
