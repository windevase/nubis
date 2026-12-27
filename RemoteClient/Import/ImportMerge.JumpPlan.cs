using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// ImportMerge: 줄마다 점프 서버를 실제로 연결할지(새 호스트) · 짝지은 호스트를 갱신해도 되는지(이미 있음)를 미리보기에서 한 번만, 같은 판정(JumpPlan)으로 정한다. 미리보기 · 가져오기 창 · MCP 승인 · Apply 가 모두 이 결과(ImportRow)를 쓴다 —
/// 고른 줄만으로 다시 계산하면 비운다고 보인 줄이 연결된다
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
        /// <summary>점프 서버 줄이 이름은 다르고 주소만 같은 목록의 호스트(Listed)와 맞음 — 다른 지점의 배스천일 수 있어 그 호스트의 이름 · 사용자도 바꾸지 않는다</summary>
        public bool OnlyAddress { get; init; }
    }

    /// <summary>등록하거나 갱신할 줄(중복 · 오류가 아닌 줄)의 점프 서버 판정. "이미 있음" 줄도 같은 판정을 써서 KeepNote 가 갱신을 막는다 — 새 줄만 보면 표의 서버가 모두 이미 있을 때 다른 지점의 호스트가 바뀐다</summary>
    private static Dictionary<PlanLine, JumpPlan> PlanJumps(List<PlanLine> lines, Dictionary<PlanLine, ExistingMatch> pairOf, Dictionary<object, HostEntry> existingOf, ExistingIndex index, ImportDefaults d)
    {
        var stands = new StandIns(lines, pairOf);
        var inTable = existingOf.Values.ToHashSet<HostEntry>(ReferenceEqualityComparer.Instance);
        var plans = new Dictionary<PlanLine, JumpPlan>(ReferenceEqualityComparer.Instance);
        foreach (var line in lines)
        {
            if (line.Host is not { } host || line.Duplicate || pairOf[line].TakenBy != null) continue;
            var via = stands.Find(line.Target);
            var reason = via is HostEntry e && line.Picked is not ImportedHost && !inTable.Contains(e) ? L.F("이 표에 점프 서버 줄이 없어 목록의 '{0}' 로 연결합니다.", e.DisplayName) : null;
            // 점프 서버로 적은 줄과 실제로 거칠 줄의 이름이 다르면, 주소만 같은 다른 지점의 배스천일 수 있다 — 적은 줄과 이름까지 같은 호스트가 목록에 있으면 그것이 맞다
            var written = line.Picked as ImportedHost;
            var renamed = via is ImportedHost stand && written != null && !ReferenceEquals(stand, written) && HasOtherName(written, CleanText(stand.Name), stand);
            if (renamed && FindNamed(written!, index, d) is { } named) (via, renamed) = (named, false);
            var listed = via is ImportedHost row ? existingOf.GetValueOrDefault(row) : null;   // 점프 서버가 이미 목록에 있으면 실제로 연결될 호스트
            var otherSites = line.OtherSites || (via == null && line.Target != null) || (via is ImportedHost own && IsOtherJumpSite(own, listed));
            if (ReferenceEquals(via, line.Source)) (via, listed) = (null, null);   // 자기 자신은 거칠 수 없다
            var note = OtherSiteNote(host, index, otherSites, out var sameAsList);
            otherSites |= sameAsList && line.SameTrust == JumpTrust.Other;
            bool onlyIp = false, onlyAddress = false;
            if (via is ImportedHost jump)
            {
                if (IsMaybeOtherBastion(jump, listed) || (written != null && IsMaybeOtherBastion(written, listed)))
                    (onlyIp, onlyAddress, reason) = (true, true, L.F("표의 점프 서버가 목록의 '{0}' 와 이름이 다르고 주소만 같습니다.", listed!.DisplayName));
                else if (renamed && (KnownSite(jump).Ip.Length == 0) != (KnownSite(written!).Ip.Length == 0))
                    (onlyIp, reason) = (true, L.F("표의 '{0}' 줄과 '{1}' 줄은 이름이 다르고 주소만 같습니다.", NameOf(written!), NameOf(jump)));
                else if (renamed && stands.HostOf(written!) is { } dup && index.Candidates(dup, samePublic: false).Count > 1)   // 이름이 다른 배스천이 목록에 따로 있는 주소라 별칭으로 볼 수 없다
                    (onlyIp, reason) = (true, ManyListed(written!));
                else if (stands.IsUnclear(jump))   // 기본으로 고르면 가져올 때마다 같은 배스천이 하나씩 늘어난다
                    (onlyIp, reason) = (true, ManyListed(jump));
            }
            plans[line] = new JumpPlan(via, listed, note, sameAsList, otherSites, onlyIp || line.Trust == JumpTrust.Unsure, reason) { OnlyAddress = onlyAddress };
        }

        // 점프는 한 단계만: 먼저 연결한 쪽이 남는다. 기본으로 체크하지 않는 줄은 나중에 본다 — 등록되지 않을 줄 때문에 등록할 줄의 점프 서버가 비지 않게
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

        static string ManyListed(ImportedHost h) => L.F("표의 '{0}' 줄과 주소가 같은 호스트가 목록에 여럿이라 어느 것인지 알 수 없습니다.", NameOf(h));
    }

    /// <summary>
    /// "이미 있음" 으로 짝지은 호스트(match)를 갱신하지 않을 이유 (갱신해도 되면 null). 다른 지점의 호스트일 수 있으면 이름 · 그룹 · 사용자를 바꾸지 않는다:
    /// 다른 지점의 배스천일 수 있는 호스트(onlyAddress), 그 배스천을 거친다고 적은 줄(이름이 같아도), 점프 서버가 어느 지점의 것인지 확실하지 않은데(비움 · 확인 필요) 이름도 다른 줄
    /// </summary>
    private static string? KeepNote(PlanLine line, HostEntry match, JumpPlan jump, IReadOnlySet<HostEntry> onlyAddress) =>
        match.IsCloud ? null
        : onlyAddress.Contains(match) || ((jump.OtherSites || jump.Unsure) && !IsNamed(match, line.Host!.Label)) ? L.T("이름이 다르고 주소만 같아 다른 지점의 서버일 수 있으므로 갱신하지 않습니다.")
        : jump.OnlyAddress ? L.T("점프 서버가 다른 지점의 것일 수 있으므로 갱신하지 않습니다.") : null;

    /// <summary>
    /// 점프 서버가 될 표의 줄(jump)이 목록의 호스트와 "이미 있음" 으로 맞았지만 이름이 다르고, 공인 IP 를 한쪽만 아는가 —
    /// 사설 IP 만 같은 다른 지점의 배스천일 수 있다. 클라우드 호스트는 이름이 표와 다른 것이 보통이라 보지 않는다
    /// </summary>
    private static bool IsMaybeOtherBastion(ImportedHost jump, HostEntry? listed) =>
        listed is { IsCloud: false } && (KnownSite(jump).Ip.Length > 0) != (KnownSite(listed).Ip.Length > 0) && HasOtherName(jump, listed.Label, null);

    /// <summary>표의 줄(row)과 주소가 같은 다른 줄(other) · 목록의 호스트(other = null)의 이름(name)이 다른가. 이름 칸이 없어 주소를 이름으로 채운 줄은 이름을 모르는 것이라 다르다고 보지 않는다</summary>
    private static bool HasOtherName(ImportedHost row, string name, ImportedHost? other)
    {
        var own = CleanText(row.Name).Trim();
        return !name.Trim().Equals(own, StringComparison.OrdinalIgnoreCase) && !IsUnnamed(row, own) && (other == null || !IsUnnamed(other, name.Trim()));

        static bool IsUnnamed(ImportedHost h, string name) => name.Length == 0 || IsAddressName(name, h.Address) || IsAddressName(name, h.PrivateAddress ?? "");
    }

    /// <summary>점프 서버로 적은 표의 줄과 이름 · 주소 · 포트가 같은 목록의 SSH 호스트. 공인 IP 가 다르거나 그런 호스트가 여럿이면 어느 것인지 몰라 null</summary>
    private static HostEntry? FindNamed(ImportedHost row, ExistingIndex index, ImportDefaults d) =>
        FindListed(row, index, d) is { } e && IsNamed(e, CleanText(row.Name)) && !IsOtherJumpSite(row, e) ? e : null;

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

        /// <summary>이 줄이 목록의 어느 호스트와 같은지 가리지 못해 새 호스트로 둔 줄인가</summary>
        public bool IsUnclear(ImportedHost row) => _lineOf.GetValueOrDefault(row) is { } l && _pairOf.GetValueOrDefault(l).Unclear != null;

        /// <summary>표의 줄을 등록할 때의 호스트 (오류 줄이면 null)</summary>
        public HostEntry? HostOf(ImportedHost row) => _lineOf.GetValueOrDefault(row)?.Host;

        private PlanLine Owner(PlanLine l) => _pairOf[l].TakenBy is { } taken ? _ownerOf.GetValueOrDefault(taken, l) : l;
    }
}
