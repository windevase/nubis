using System;
using System.Collections.Generic;
using System.Linq;

namespace Nubis;

/// <summary>
/// ImportMerge: 새로 등록할 줄마다 점프 서버를 실제로 연결할지 미리보기에서 한 번만 정한다. 미리보기 · 가져오기 창 · MCP 승인 · Apply 가 모두 이 결과(ImportRow)를 쓴다 —
/// 고른 줄만으로 다시 계산하면 비운다고 보인 줄이 연결된다
/// </summary>
public static partial class ImportMerge
{
    /// <summary>
    /// 한 줄의 점프 서버 판정. Via = 실제로 거칠 줄 · 호스트 (표기가 가리키는 줄이 중복이면 그 대신 등록되는 줄, 없거나 자기 자신이면 null), Listed = Via 와 같은 목록의 호스트,
    /// SiteNote · SameAsList = OtherSiteNote 의 결과, OtherSites = 어느 곳의 것인지 몰라 비움, Dropped = 한 단계 규칙으로 비움, Unsure = 다른 지점의 것일 수 있음, Reason = 그 이유
    /// </summary>
    private sealed record JumpPlan(object? Via, HostEntry? Listed, string? SiteNote, bool SameAsList, bool OtherSites, bool Unsure, string? Reason)
    {
        public bool Dropped { get; set; }
    }

    /// <summary>새로 등록할 줄(중복 · 이미 있음 · 오류가 아닌 줄)의 점프 서버 판정</summary>
    private static Dictionary<PlanLine, JumpPlan> PlanJumps(List<PlanLine> lines, Dictionary<PlanLine, ExistingMatch> pairOf, Dictionary<object, HostEntry> existingOf, ExistingIndex index)
    {
        var stands = new StandIns(lines, pairOf);
        var inTable = existingOf.Values.ToHashSet<HostEntry>(ReferenceEqualityComparer.Instance);
        var plans = new Dictionary<PlanLine, JumpPlan>(ReferenceEqualityComparer.Instance);
        foreach (var line in lines)
        {
            if (line.Host is not { } host || line.Duplicate || pairOf[line] is not { Match: null, TakenBy: null }) continue;
            var via = stands.Find(line.Target);
            var listed = via is ImportedHost row ? existingOf.GetValueOrDefault(row) : null;   // 점프 서버가 이미 목록에 있으면 실제로 연결될 호스트
            var otherSites = line.OtherSites || (via == null && line.Target != null) || (via is ImportedHost own && IsOtherJumpSite(own, listed));
            if (ReferenceEquals(via, line.Source)) (via, listed) = (null, null);   // 자기 자신은 거칠 수 없다
            var note = OtherSiteNote(host, index, otherSites, out var sameAsList);
            otherSites |= sameAsList && line.SameTrust == JumpTrust.Other;
            var onlyIp = via is ImportedHost jump && IsMaybeOtherBastion(jump, listed);
            var reason = onlyIp ? L.F("표의 점프 서버가 목록의 '{0}' 와 이름이 다르고 주소만 같습니다.", listed!.DisplayName)
                : via is HostEntry e && !inTable.Contains(e) ? L.F("이 표에 점프 서버 줄이 없어 목록의 '{0}' 로 연결합니다.", e.DisplayName) : null;
            plans[line] = new JumpPlan(via, listed, note, sameAsList, otherSites, onlyIp || line.Trust == JumpTrust.Unsure, reason);
        }

        // 점프는 한 단계만: 먼저 연결한 쪽이 남는다. 기본으로 체크하지 않는 줄은 나중에 본다 — 등록되지 않을 줄 때문에 등록할 줄의 점프 서버가 비지 않게
        var kept = new HashSet<object>(ReferenceEqualityComparer.Instance);    // 점프가 남는 줄
        var used = new HashSet<object>(ReferenceEqualityComparer.Instance);    // 다른 줄의 점프 서버가 된 줄 · 호스트
        foreach (var line in lines.Where(plans.ContainsKey).OrderBy(l => plans[l].Unsure || plans[l].SameAsList || l.SameName))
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
    }

    /// <summary>
    /// 점프 서버가 될 표의 줄(jump)이 목록의 호스트와 "이미 있음" 으로 맞았지만 이름이 다르고, 표에는 있는 공인 IP 가 목록에는 없는가 —
    /// 사설 IP 만 같은 다른 지점의 배스천일 수 있다. 클라우드 호스트는 이름이 표와 다른 것이 보통이라 보지 않는다
    /// </summary>
    private static bool IsMaybeOtherBastion(ImportedHost jump, HostEntry? listed)
    {
        var name = CleanText(jump.Name).Trim();
        return listed is { IsCloud: false } && KnownSite(jump).Ip.Length > 0 && KnownSite(listed).Ip.Length == 0
            && !listed.Label.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) && !IsAddressName(name, jump.Address) && !IsAddressName(name, jump.PrivateAddress ?? "");
    }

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

        private PlanLine Owner(PlanLine l) => _pairOf[l].TakenBy is { } taken ? _ownerOf.GetValueOrDefault(taken, l) : l;
    }
}
