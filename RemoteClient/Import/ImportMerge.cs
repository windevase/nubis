using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 가져온 서버(ImportedHost) → HostEntry 변환 · 기존 목록과의 중복 판정 · 등록. UI 와 무관 (ImportMergeTests).
/// 비밀번호·키는 어떤 경우에도 넣지 않는다 — 계정은 Vault 로 지정한다.
/// </summary>
public static partial class ImportMerge
{
    /// <summary>ImportedHost 를 새 HostEntry 로 (주소·포트 검사는 하지 않음 — Plan 이 한다)</summary>
    public static HostEntry ToHostEntry(ImportedHost h, ImportDefaults d)
    {
        var proto = InferProtocol(h);
        var (address, addrPort) = SplitHostPort(h.Address);
        // 모든 파서의 공통 출구 — 이름·그룹·사용자명·OS·게이트웨이의 제어·양방향 문자는 여기서 지운다
        // (승인 창·감사 로그·목록에서 줄을 속이거나 글자 순서를 뒤집지 못하게)
        var name = CleanText(h.Name).Trim();
        var vault = proto == Protocol.Rdp ? d.RdpVaultId : d.SshVaultId;
        // 사설 · 공인 IP 를 둘 다 읽은 줄: 호스트 편집기와 같이 Address = 사설, PublicIp = 공인. 공인 쪽을 고른 줄은 공인 IP 로 접속하게 한다
        var privateIp = h.PrivateIp is { } pv && IsValidAddress(pv) ? pv : null;
        var publicIp = privateIp != null ? address : h.PublicIp is { } pb && IsValidAddress(pb) ? pb : null;
        return new HostEntry
        {
            Label = name.Length > 0 ? name : address,
            Address = privateIp ?? address,
            PublicIp = publicIp,
            UsePublicIp = privateIp != null,
            SharedPublicIp = privateIp == null && publicIp == null ? h.SharedPublicIp : null,
            Protocol = proto,
            Port = h.Port ?? addrPort ?? (proto == Protocol.Rdp ? d.RdpPort : d.SshPort),
            Group = ResolveGroup(CleanText(h.Group), d),
            // Vault 를 지정하면 계정은 Vault 가 정한다 (호스트에 따로 적지 않음)
            Username = vault == null ? CleanText(h.Username).Trim() : "",
            VaultId = vault,
            Os = string.IsNullOrWhiteSpace(h.Os) ? null : CleanText(h.Os).Trim(),
            // RDP 전용 값은 RDP 호스트에만 (호스트 편집기 · MCP 와 같은 규칙)
            RdpGateway = proto == Protocol.Rdp && !string.IsNullOrWhiteSpace(h.RdpGateway) ? CleanText(h.RdpGateway).Trim() : null,
            RdpDisableNla = proto == Protocol.Rdp && h.RdpDisableNla,
        };
    }

    /// <summary>이름·그룹·사용자명·메모 등 사람이 읽는 메타데이터 필드 최대 길이</summary>
    public const int MaxMetadataLength = 1024;

    /// <summary>
    /// 이름·그룹·사용자명처럼 사람이 읽는 값에서 제어 문자(줄바꿈·탭 등)는 공백으로, 보이지 않는 서식·양방향 문자는 지운다.
    /// 길이는 <see cref="MaxMetadataLength"/> 자로 제한한다. 아무것도 걸리지 않으면 같은 문자열을 그대로 돌려준다 (수천 줄 가져오기에서 할당을 피함)
    /// </summary>
    public static string CleanText(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length > MaxMetadataLength) s = s.Substring(0, MaxMetadataLength);
        if (!McpHelpers.HasInvisibleChars(s)) return s;
        var sb = new System.Text.StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c < 0x20 || c is >= '\x7f' and <= '\x9f')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            else if (!McpHelpers.IsInvisibleFormatChar(s, i)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string CapMetadata(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.Length > MaxMetadataLength ? s.Substring(0, MaxMetadataLength) : s;

    private static string TruncateSpec(string s) =>
        s.Length > 256 ? s.Substring(0, 256) + "…" : s;

    /// <summary>종류: 출처에 있으면 그대로, 없으면 OS 에 Windows 가 있거나 포트가 3389 면 RDP, 아니면 SSH</summary>
    public static Protocol InferProtocol(ImportedHost h)
    {
        if (h.Protocol is { } p) return p;
        if (IsWindowsOs(CapMetadata(h.Os)) || (h.Port ?? SplitHostPort(h.Address).Port) == 3389) return Protocol.Rdp;
        return Protocol.Ssh;
    }

    private static readonly Regex WindowsOsRx = new(
        @"windows|윈도|(?<![a-z])win\s*(server|svr)?[\s_-]*\d|(?<![a-z])win$|(?<![a-z])w2k",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>OS 설명이 Windows 인지 ("Windows Server 2022" · "윈도우" · "Win2019" · "WIN 2016" · "w2k12"). 모든 가져오기가 같이 쓴다</summary>
    internal static bool IsWindowsOs(string? os) => !string.IsNullOrEmpty(os) && WindowsOsRx.IsMatch(os.Trim());

    /// <summary>그룹: "모두 이 그룹으로" 가 우선, 아니면 "앞에 붙일 이름 / 가져온 그룹"</summary>
    public static string ResolveGroup(string? group, ImportDefaults d)
    {
        if (d.GroupOverride != null) return CleanText(d.GroupOverride).Trim();
        var p = CleanText(d.GroupPrefix).Trim();
        var g = CleanText(group).Trim();
        if (p.Length > 0 && g.Length > 0) return $"{p} / {g}";
        return p.Length > 0 ? p : g;
    }

    /// <summary>미리보기: 줄마다 상태(새 호스트 / 이미 있음 / 중복 / 오류)와 등록할 HostEntry 를 만든다</summary>
    public static ImportPlan Plan(IEnumerable<ImportedHost> hosts, IReadOnlyList<HostEntry> existing, ImportDefaults d)
    {
        // 여러 서버가 함께 쓰는 공인 IP 는 저장하지도, 같은 서버인지 볼 때 쓰지도 않는다
        var origins = hosts.ToList();
        var (list, sharedNotes, sharedIps) = DropSharedPublicIps(origins, existing, d);
        list = list.ConvertAll(WithNamedPrivateIp);
        var rows = new List<ImportRow>();
        var likelySame = new List<ImportRow>();   // 이름 · 주소 · 포트가 같고 공인 IP 만 다른 줄
        var seen = new SeenRows();
        // 종류|주소|포트(|공인 IP) → 처음 나온 줄 (중복 줄의 이름으로 점프 서버를 적었으면 실제로 등록될 첫 줄로)
        var firstByKey = new Dictionary<string, (int Order, ImportedHost Host)>(StringComparer.Ordinal);

        // 점프 서버를 찾을 수 있는지 미리 보기 위한 이름·주소 (가져온 것 + 기존 SSH 호스트)
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addrs = new JumpAddressSet();
        // 가져온 SSH 호스트 색인 (점프 서버가 또 점프 서버를 거치는지 미리 보기 위함) — 이름 · 주소 · 주소|포트
        var (jumpNames, jumpAddrs) = (new SiteMap<ImportedHost>(), new AddressMap<ImportedHost>(d.SshPort));
        for (var i = 0; i < list.Count; i++)
        {
            var h = list[i];
            // 점프 서버는 SSH 호스트만 될 수 있다 (등록할 때도 SSH 만 찾음) — RDP 항목 이름으로 "찾음" 이라 미리 보이지 않게
            // 주소가 잘못돼 등록되지 않을 줄도 점프 서버가 될 수 없다
            if (InferProtocol(h) != Protocol.Ssh || AddressError(h) != null) continue;
            var cleanName = CleanText(h.Name).Trim();
            if (cleanName.Length > 0 && !IsOwnAddress(h)) { names.Add(cleanName); AddNamed(jumpNames, cleanName, KnownSite(h), h, ServerId.Of(h, origins[i], d), JumpPortsOf(h, d)); }
            if (!string.IsNullOrWhiteSpace(h.Address))
            {
                var (ha, hp) = SplitHostPort(h.Address);
                if (IsValidAddress(ha))
                {
                    var pp = h.Port ?? hp ?? d.SshPort;
                    addrs.Add(ha, pp);
                    firstByKey.TryAdd(Key(Protocol.Ssh, ha, pp) + "|" + SiteOf(h).Ip, (firstByKey.Count, h));
                    jumpAddrs.Add(ha, pp, KnownSite(h), h, cleanName);
                }
            }
        }
        // 고르지 않은 쪽(사설 · 공인) IP 로 적은 점프 서버도 찾는다. 접속 주소로 쓰는 줄이 먼저이고, 여러 서버가 같은 공인 IP 면 넣지 않는다.
        // 사설 IP 는 겹쳐도 넣는다 — 어느 곳의 것인지는 SiteMap 이 가리고, 빼면 목록에 있는 다른 지점의 배스천을 고르게 된다
        var others = new IpOwners();
        var jumpRows = list.Where(h => InferProtocol(h) == Protocol.Ssh && AddressError(h) == null).Select(h => (Host: h, Pair: PairOf(h))).ToList();
        foreach (var (_, p) in jumpRows)
            if (p is { Private: not null, PublicFirst: false }) others.Add(p.Public, p.Private);
        foreach (var (h, p) in jumpRows)
        {
            var hidden = h.PrivateAddress != null ? IpKey(h.PrivateAddress) : p.PublicFirst ? p.Private : p.Private != null && !others.IsShared(p.Public) ? p.Public : null;
            if (hidden == null) continue;
            var port = h.Port ?? SplitHostPort(h.Address).Port ?? d.SshPort;
            // 외부 포트로 접속하는 줄의 사설 IP 에는 내부 포트가 열려 있다 ("10.0.0.10:22")
            var ports = h.PublicPort == true || h.PrivateAddress != null ? new[] { h.PrivatePort ?? d.SshPort, port }.Distinct().ToArray() : new[] { port };
            foreach (var pp in ports) addrs.Add(hidden, pp);
            jumpAddrs.AddHidden(hidden, ports, KnownSite(h), h, HostKey(h.Address));
        }
        // 사설 IP 로 등록하는 줄도 공인 IP · 외부 포트로 적은 점프 서버("1.1.1.1:10022")가 될 수 있다
        foreach (var (h, _) in jumpRows)
        {
            if (h.OuterPort is not { } outer || SiteOf(h).Ip is not { Length: > 0 } ip) continue;
            addrs.AddPort(ip, outer);
            jumpAddrs.AddPort(ip, outer, KnownSite(h), h);
        }
        var existingSsh = new SshLookup(existing, sharedIps, d);
        foreach (var e in existing.Where(x => x.Protocol == Protocol.Ssh))
        {
            if (!string.IsNullOrWhiteSpace(e.Label) && !IsOwnAddress(e, sharedIps)) names.Add(e.Label.Trim());
            foreach (var a in Addresses(e, sharedIps)) addrs.Add(a, e.Port);
            if (NamedPrivateIp(e) is { } lan) foreach (var pp in new[] { d.SshPort, e.Port }) addrs.Add(lan, pp);
        }
        // 기존 목록 대조용 색인 (줄마다 목록 전체를 훑지 않게 — 수백~수천 대 가져오기)
        var index = new ExistingIndex(existing, sharedIps);

        // 점프 서버는 표 전체를 보고 고른다 (여러 지점의 줄이 같은 배스천을 가리키면 어느 지점의 것인지 모른다).
        // RDP 줄은 점프 서버에 연결하지 않지만, 적은 점프 서버는 어느 지점의 서버인지 알려 주는 근거다 — SSH 줄과 같은 방법으로 따로 판정해 갱신을 막는 데만 쓴다 (SSH 줄의 연결 판정은 바꾸지 않게)
        var picks = new JumpPick[list.Count];
        var rdpPicks = new Dictionary<int, JumpPick>();
        var cells = new JumpCell[list.Count];   // 점프 서버 칸의 뜻 — 여기서 한 번만 정한다 (ImportMerge.JumpIdentity.cs)
        for (var i = 0; i < list.Count; i++)
        {
            var spec = CleanText(list[i].JumpHost).Trim();
            if (spec.Length == 0 || AddressError(list[i]) != null || !CanResolveJump(spec, names, addrs)) continue;
            var row = list[i];
            (var pick, cells[i]) = ReadJumpCell(row, spec, d, () => ResolveJumpTarget(spec, KnownSite(row).Ip, row.JumpAliasFirst, jumpNames, jumpAddrs, existingSsh));
            if (InferProtocol(row) == Protocol.Ssh) picks[i] = pick;
            else rdpPicks[i] = pick;
        }
        var listedOf = new Dictionary<ImportedHost, HostEntry?>(ReferenceEqualityComparer.Instance);   // 두 JumpSites 가 함께 쓴다
        HostEntry? ListedOf(ImportedHost h) => listedOf.TryGetValue(h, out var known) ? known : listedOf[h] = FindListed(h, index, d) is { } e && !IsOtherJumpSite(h, e) ? e : null;
        JumpSites SitesOf(JumpPick[] p) => new(origins, list, p, existing, sharedIps, ListedOf);
        var jumpSites = SitesOf(picks);
        var allPicks = rdpPicks.Count == 0 ? picks : picks.Select((p, i) => rdpPicks.GetValueOrDefault(i, p)).ToArray();
        JumpSites? rdpSites = null;   // 목록에 같은 주소의 호스트가 있는 RDP 줄(갱신할 수 있는 줄)이 있을 때만 만든다

        // 1) 줄마다 오류 · 점프 서버 · 앞 줄과의 중복을 먼저 정하고
        var lines = new List<PlanLine>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var h = list[i];
            if (AddressError(h) is { } error)
            {
                lines.Add(new PlanLine(h, null, error, new List<string>(), null, null, false, false, false, false, null));
                continue;
            }
            var host = ToHostEntry(h, d);
            var notes = new List<string>();
            var (ssh, jumpCandidate) = (host.Protocol == Protocol.Ssh, false);
            if (McpHelpers.HasInvisibleChars(CapMetadata(h.Name)) || McpHelpers.HasInvisibleChars(CapMetadata(h.Group)) || McpHelpers.HasInvisibleChars(CapMetadata(h.Username)))
                notes.Add(L.T("이름·그룹·사용자명의 제어 문자·보이지 않는 문자를 지웠습니다."));
            var own = cells[i] == JumpCell.Own;
            var jumpSpec = own ? "" : CleanText(h.JumpHost).Trim();
            if (jumpSpec.Length > 0)
            {
                jumpCandidate = cells[i] != JumpCell.Unknown && CanResolveJump(jumpSpec, names, addrs);
                if (ssh && !jumpCandidate) notes.Add(L.F("점프 서버 '{0}' 를 찾지 못해 비워 둡니다.", TruncateSpec(jumpSpec)));
            }

            var sites = ssh || !jumpCandidate || index.Candidates(host, samePublic: false).Count == 0 ? jumpSites : rdpSites ??= SitesOf(allPicks);
            var target = jumpCandidate ? allPicks[i].Target : null;
            var trust = jumpCandidate ? sites.Judge(i) : JumpTrust.Exact;
            var otherSites = trust == JumpTrust.Other;
            if (target is ImportedHost t)
            {
                otherSites |= IsOtherJumpSite(t, FindListed(t, index, d));
                var (ta, tp) = SplitHostPort(t.Address);
                var targetKey = Key(Protocol.Ssh, ta, t.Port ?? tp ?? d.SshPort) + "|";
                // 공인 IP 가 적히지 않은 줄은 같은 주소의 어느 줄과도 중복이다 — 둘 중 먼저 나온 줄이 등록된다
                var same = new[] { targetKey, targetKey + SiteOf(t).Ip }.Where(firstByKey.ContainsKey).Select(k => firstByKey[k]).ToList();
                if (same.Count > 0) target = same.MinBy(x => x.Order).Host;
                // 대신 등록되는 줄의 이름이 다르면 다른 지점의 배스천일 수 있다 — 적은 줄과 이름까지 같은 호스트가 목록에 있으면 그 호스트를 거치는 서버로 본다 (PlanJumps 의 연결과 같게)
                if (target is ImportedHost stand && !ReferenceEquals(stand, t) && !HasSameName(t, CleanText(stand.Name)) && FindNamed(t, index, d) is { } named) target = named;
            }
            var twins = jumpCandidate && allPicks[i].Twins;
            if (own) notes.Add(L.T("점프 서버 칸에 이 서버 자신이 적혀 있어 무시합니다."));
            var (jumpId, matchId) = ssh ? JumpIdsOf(target, twins, own, index, d) : default;

            // 다른 점프 서버를 거치거나 공인 IP 가 다르면 주소가 같아도 다른 서버
            var duplicate = !seen.TryAdd(Key(host), SiteOf(h).Ip, jumpId);
            var sameName = !duplicate && seen.SameNameBefore(Key(host), host.Label, jumpId);
            // 점프 서버까지 공인 IP 만 다른 줄 (VIP 마다 배스천도 적은 표) — 다른 지점의 표와 구별할 수 없어 체크는 두고 알리기만 한다
            var maybeSame = !duplicate && seen.SameNameBefore("vip:" + Key(host), host.Label, WithoutSite(jumpId)) && SiteOf(h).Ip.Length > 0;
            // 체크를 끈 "같은 서버일 수 있는" 줄을 사용자가 고르면 다른 서버라는 뜻이다 — 점프 서버도 다른 지점의 것일 수 있다
            var sameTrust = jumpCandidate ? sites.Judge(i, maybeSame: true) : JumpTrust.Exact;
            if (sameName) (trust, otherSites) = (sameTrust, otherSites || sameTrust == JumpTrust.Other);
            lines.Add(new PlanLine(h, host, null, notes, target, matchId, duplicate, sameName, sameName || maybeSame, otherSites, sharedNotes[i], trust, sameTrust)
            {
                Picked = jumpCandidate ? allPicks[i].Target : null, JumpWritten = jumpSpec.Length > 0, JumpTwins = twins, OwnJump = own, OtherPort = jumpCandidate ? allPicks[i].OtherPort : PortDoubt.None,
            });
        }

        // 2) 새로 넣거나 갱신할 줄만 목록의 호스트와 짝지은 뒤 (한 호스트는 한 줄에만)
        var active = lines.Where(l => l is { Host: not null, Duplicate: false }).ToList();
        var pairs = MatchExisting(active.Select(l => (l.Host!, l.JumpId)).ToList(), index);
        var pairOf = new Dictionary<PlanLine, ExistingMatch>(ReferenceEqualityComparer.Instance);
        var existingOf = new Dictionary<object, HostEntry>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < active.Count; i++)
        {
            pairOf[active[i]] = pairs[i];
            if ((pairs[i].Match ?? pairs[i].TakenBy) is { } m) existingOf[active[i].Source] = m;
        }

        var sameButJump = SameButOwnJump(active, pairOf);
        var jumpPlans = PlanJumps(lines, pairOf, existingOf, index, d, out var otherBastions);

        // 3) 줄 순서대로 미리보기를 만든다
        foreach (var line in lines)
        {
            var (h, target, notes) = (line.Source, line.LinkTarget, line.Notes);
            var rdpJump = line.JumpWritten && line.Host is { Protocol: not Protocol.Ssh };
            if (line.Host is not { } host)
            {
                rows.Add(new ImportRow(h, ImportStatus.Invalid, null, null, line.Error!));
                continue;
            }
            if (line.Duplicate)
            {
                rows.Add(new ImportRow(h, ImportStatus.Duplicate, host, null, L.T("앞 줄과 주소·포트·종류가 같아 건너뜁니다.")) { JumpTarget = target, JumpTwins = line.JumpTwins });
                continue;
            }
            if (pairOf[line].TakenBy is { } taken)
            {
                rows.Add(new ImportRow(h, ImportStatus.Duplicate, host, null, L.F("앞의 다른 줄이 이미 목록의 '{0}' 와 같아 건너뜁니다.", taken.DisplayName)) { JumpTarget = target, JumpTwins = line.JumpTwins });
                continue;
            }
            if (pairOf[line].Match is { } match)
            {
                notes.Insert(0, match.IsCloud
                    ? L.F("클라우드 동기화 호스트 '{0}' 와 같아 바꾸지 않습니다.", match.DisplayName)
                    : L.F("목록의 '{0}' 와 같습니다.", match.DisplayName));
                var keep = KeepNote(line, match, jumpPlans[line].Proof, otherBastions);
                if (keep != null) notes.Insert(1, keep);
                else if (rdpJump) notes.Add(L.T("RDP 는 점프 서버를 쓰지 않아 무시합니다."));   // 갱신을 막은 줄에서는 무시한 것이 아니다
                rows.Add(new ImportRow(h, ImportStatus.Existing, host, match, string.Join(" ", notes))
                {
                    JumpTarget = target, JumpTwins = line.JumpTwins, OwnJump = line.OwnJump,
                    Update = match.IsCloud ? null : keep != null ? KeepAsIs(match) : PlanUpdate(match, h, d),
                });
                continue;
            }
            if (rdpJump) notes.Add(L.T("RDP 는 점프 서버를 쓰지 않아 무시합니다."));
            if (line.SharedIpNote != null) notes.Add(line.SharedIpNote);
            var jump = jumpPlans[line];
            var unclear = pairOf[line].Unclear;
            if (unclear != null) notes.Add(L.F("목록에 주소가 같은 호스트가 {0}개('{1}' 등) 있어 어느 것과 같은지 알 수 없습니다. 모두와 다른 서버일 때만 등록하세요.", unclear.Count, unclear[0].DisplayName));
            else if (jump.SiteNote != null) notes.Add(jump.SiteNote);
            if (unclear == null && line.MaybeSame && !jump.SameAsList) notes.Add(L.T("앞 줄과 이름·주소·포트가 같고 공인 IP 만 다릅니다. 같은 서버일 수 있으니 다른 서버일 때만 등록하세요."));
            else if (unclear == null && sameButJump.Contains(line) && !jump.SameAsList) notes.Add(L.T("다른 줄과 이름·주소·포트가 같고 한 줄의 점프 서버 칸에 이 서버 자신이 적혀 있습니다. 같은 서버일 수 있으니 다른 서버일 때만 등록하세요."));
            var jumpSpec = TruncateSpec(CapMetadata(h.JumpHost).Trim());
            if (jump.OtherSites) notes.Insert(0, L.F("점프 서버 '{0}' 에 맞는 서버가 여러 곳에 있어 비워 둡니다.", jumpSpec));
            else if (jump.Dropped) notes.Add(L.F("점프 서버는 한 단계만 지원합니다. 이미 점프 서버를 거치거나 다른 호스트의 점프 서버로 쓰이는 호스트가 있어 {0} 의 점프 설정은 비웁니다.", host.DisplayName));
            else if (jump.Via == null && target != null) notes.Add(L.F("점프 서버 '{0}' 를 찾지 못해 비워 둡니다.", jumpSpec));   // 이 줄과 중복인 줄을 적음
            else if (jump.Unsure)
            {
                if (jump.Reason != null) notes.Insert(0, jump.Reason);
                notes.Insert(0, jump.PortOnly ? L.F("점프 서버 '{0}' 의 포트가 연결할 서버의 포트와 다를 수 있습니다. 맞는 서버일 때만 등록하세요.", jumpSpec)
                    : L.F("점프 서버 '{0}' 가 다른 지점의 것일 수 있습니다. 같은 지점의 점프 서버가 맞을 때만 등록하세요.", jumpSpec));
            }
            var linked = jump.Via != null && !jump.OtherSites && !jump.Dropped;
            rows.Add(new ImportRow(h, ImportStatus.New, host, null, string.Join(" ", notes))
            {
                JumpTarget = target, JumpTwins = line.JumpTwins, OwnJump = line.OwnJump, JumpLabel = linked ? JumpLabel(jump.Listed ?? jump.Via!, d, jump.PortOnly) : "",
                JumpAmbiguous = jump.OtherSites, JumpDropped = jump.Dropped, JumpUnsure = linked && jump.Unsure, JumpPortOnly = linked && jump.PortOnly, MatchUnclear = unclear != null,
            });
            if (line.SameName || sameButJump.Contains(line) || jump.SameAsList || unclear != null) likelySame.Add(rows[^1]);
        }
        var rowOf = new Dictionary<object, ImportRow>(ReferenceEqualityComparer.Instance);
        foreach (var r in rows) rowOf.TryAdd(r.Source, r);
        for (var i = 0; i < rows.Count; i++)
        {
            rows[i].Origin = origins[i];
            if (rows[i].Status != ImportStatus.New) continue;   // 등록하면서 점프 서버를 연결하는 것은 새 줄뿐이다
            var via = jumpPlans[lines[i]].Via ?? rows[i].JumpTarget;
            rows[i].JumpHost = via as HostEntry;
            if (via is ImportedHost) rows[i].JumpRow = rowOf.GetValueOrDefault(via);
        }
        // 고른 줄의 점프 서버가 되는 줄은 고른 채로 둔다 (빼면 그 줄의 점프 설정이 비게 된다). 점프 서버가 의심스러워 고르지 않은 줄(JumpUnsure)은 세지 않는다
        foreach (var r in likelySame) r.LikelySame = true;
        var jumps = rows.Where(r => r is { Status: ImportStatus.New, LikelySame: false, JumpUnsure: false, JumpLabel.Length: > 0, JumpRow: not null })
            .Select(r => r.JumpRow!).ToHashSet();
        foreach (var r in likelySame.Where(jumps.Contains)) r.LikelySame = false;
        return new ImportPlan(rows, d) { SharedIps = sharedIps };
    }

    /// <summary>미리보기를 만드는 동안의 한 줄 (Host 가 null 이면 오류 줄)</summary>
    private sealed record PlanLine(ImportedHost Source, HostEntry? Host, string? Error, List<string> Notes, object? Target, string? JumpId, bool Duplicate, bool SameName, bool MaybeSame, bool OtherSites, string? SharedIpNote, JumpTrust Trust = JumpTrust.Exact, JumpTrust SameTrust = JumpTrust.Exact)
    {
        /// <summary>점프 서버 표기가 가리킨 바로 그 줄 · 호스트 (Target 은 그 줄과 중복인 줄 가운데 먼저 나온 줄)</summary>
        public object? Picked { get; init; }
        /// <summary>점프 서버 칸에 값이 있음 (찾지 못했거나 RDP 라 쓰지 않아도)</summary>
        public bool JumpWritten { get; init; }
        /// <summary>점프 서버가 사설 IP 가 같은 배스천 가운데 하나라, 어느 것을 거치는 서버인지 견주는 데 쓰지 않음 (JumpPick.Twins)</summary>
        public bool JumpTwins { get; init; }
        /// <summary>점프 서버 칸에 이 줄 자신을 적음</summary>
        public bool OwnJump { get; init; }
        /// <summary>점프 서버의 포트가 의심스러운 까닭 (JumpPick.OtherPort)</summary>
        public PortDoubt OtherPort { get; init; }
        /// <summary>실제로 연결할 수 있는 점프 서버. RDP 줄의 Target 은 어느 지점의 서버인지 보는 근거일 뿐이라 null</summary>
        public object? LinkTarget => Host is { Protocol: Protocol.Ssh } ? Target : null;
    }

    /// <summary>
    /// 고른 줄을 호스트 목록에 반영한다 (목록을 바꾼다 — 저장은 호출한 쪽에서).
    /// 새 호스트는 추가, 이미 있는 호스트는 updateExisting 이면 이름·그룹·사용자명만 갱신 (Vault·클라우드 값 등은 그대로, 클라우드 호스트는 항상 건너뜀).
    /// 등록 직전에 목록과 다시 대조하므로 미리보기 뒤에 목록이 바뀌어도 중복 등록하지 않는다. 미리보기의 상태와 달라진 줄은 건너뛴다 —
    /// "새 호스트" 로 본 줄이 그사이 생긴 호스트를 덮어쓰거나, "갱신" 으로 본 줄이 (대상의 주소가 바뀌어) 새 호스트로 추가되지 않게.
    /// Skipped = 미리보기 줄 중 추가·갱신되지 않은 줄 (체크 안 함 · 중복 · 오류 · 바뀐 값 없음 포함).
    /// </summary>
    public static ImportApplyResult Apply(ImportPlan plan, IEnumerable<ImportRow> selected, List<HostEntry> existing, bool updateExisting)
    {
        var picked = new HashSet<ImportRow>(selected, ReferenceEqualityComparer.Instance);
        var warnings = new List<string>();
        var added = new List<(ImportRow Row, HostEntry Host)>();
        int addCount = 0, updateCount = 0;
        var updatedIds = new List<Guid>();
        var index = new ExistingIndex(existing, plan.SharedIps);
        // 목록의 같은 호스트는 목록을 바꾸기 전에 미리보기와 같은 방법 · 같은 줄로 모두 짝짓는다 —
        // 추가하는 동안 "새 서버" 가 "있는 서버" 로 바뀌거나, 다른 점프 서버 뒤의 이름까지 같은 서버가 방금 추가한 호스트와 맞지 않게
        var active = plan.Rows.Where(r => r is { Host: not null, Status: ImportStatus.New or ImportStatus.Existing }).ToList();
        var pairs = MatchExisting(active.Select(r => (r.Host!, JumpIdsOf(r.JumpTarget, r.JumpTwins, r.OwnJump, index, plan.Defaults).Match)).ToList(), index);
        // 가져온 줄 → 목록의 호스트 (이미 있던 것 · 방금 추가한 것). 점프 서버는 미리보기에서 보인 바로 그 줄로 연결한다
        var registered = new Dictionary<object, HostEntry>(ReferenceEqualityComparer.Instance);

        for (var i = 0; i < active.Count; i++)
        {
            var row = active[i];
            var match = pairs[i].Match ?? pairs[i].TakenBy;
            if (match != null) registered[row.Source] = match;
            if (!picked.Contains(row)) continue;

            // 새 호스트로 보였는데 그사이 같은 주소의 호스트가 여럿 생겨 어느 것과 같은지 모르게 된 줄도 추가하지 않는다
            if (!ReferenceEquals(match, row.Existing) || (pairs[i].Unclear != null && !row.MatchUnclear)) continue;   // 미리보기 뒤 목록이 바뀜 (새 호스트 줄은 Existing 이 null)
            if (match != null)
            {
                if (updateExisting && !match.IsCloud && UpdateExisting(match, row, plan.Defaults))
                {
                    updateCount++;
                    updatedIds.Add(match.Id);
                }
                continue;
            }
            var host = row.Host!.Clone();
            host.Id = Guid.NewGuid();
            host.ProtectedPassword = null;
            host.KeyPath = null;
            host.JumpHostId = null;
            existing.Add(host);
            registered[row.Source] = host;
            added.Add((row, host));
            addCount++;
        }

        // 점프 서버는 모두 추가한 뒤에 연결 (가져온 순서와 무관하게 찾도록). 미리보기 · 승인 창에 보인 서버에만 연결한다 —
        // 그 줄을 고르지 않았을 때 목록에 있는 같은 이름의 다른 서버를 거치게 하지 않는다
        var byId = new Dictionary<Guid, HostEntry>();
        foreach (var e in existing) byId.TryAdd(e.Id, e);
        // 점프 서버는 한 단계만 지원 (McpHostRules.JumpError) — 점프 서버가 또 점프 서버를 거치거나(체인),
        // 이미 다른 호스트의 점프 서버인 호스트에 점프를 달거나, A↔B 순환이 되면 그 호스트의 점프를 비운다. 먼저 연결한 쪽이 남는다
        var usedAsJump = new HashSet<Guid>();
        var fresh = added.Select(x => x.Host.Id).ToHashSet();
        foreach (var (row, host) in added)
        {
            var spec = CleanText(row.Source.JumpHost).Trim();
            if (spec.Length == 0 || row.OwnJump || host.Protocol != Protocol.Ssh) continue;
            // 미리보기 · 승인 창에서 비운다고 한 줄은 앞 줄을 고르지 않아 연결할 수 있게 됐어도 비운다 (보인 것과 결과가 언제나 같게)
            if (row.JumpDropped)
            {
                warnings.Add(L.F("{0}: 점프 서버는 한 단계만 지원해 미리보기에 보인 대로 점프 서버 '{1}' 를 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
                continue;
            }
            HostEntry? jump = null;
            var otherSites = row.JumpAmbiguous;
            if (!otherSites && row.JumpRow is { } jumpRow)
            {
                // 중복 줄이면 JumpRow 는 그 대신 등록되는 줄이다
                var t = jumpRow.Source;
                registered.TryGetValue(t, out jump);
                if (jump == null)
                {
                    warnings.Add(L.F("{0}: 점프 서버 '{1}' 를 함께 등록하지 않아 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
                    continue;
                }
                // 미리보기 뒤 목록이 바뀐 경우: 승인 창에 보인 것과 이름이 다른 호스트로 연결하지 않는다
                if (!fresh.Contains(jump.Id) && jump.Id != jumpRow.Existing?.Id && !SameLabel(jump.Label, (jumpRow.Existing ?? jumpRow.Host)?.Label ?? ""))
                {
                    warnings.Add(L.F("{0}: 미리보기 뒤에 호스트 목록이 바뀌어 점프 서버 '{1}' 를 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
                    continue;
                }
                otherSites = IsOtherJumpSite(t, jump);
            }
            else if (row.JumpHost is { } e) byId.TryGetValue(e.Id, out jump);
            if (otherSites)
                warnings.Add(L.F("{0}: 점프 서버 '{1}' 에 맞는 서버가 여러 곳에 있어 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
            else if (jump == null || jump.Id == host.Id || jump.Protocol != Protocol.Ssh)
                warnings.Add(L.F("{0}: 점프 서버 '{1}' 를 찾지 못해 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
            else if (McpHostRules.JumpError(host, jump) != null)
                warnings.Add(L.F("{0}: 점프 서버 '{1}' 도 점프 서버를 거쳐 접속합니다. 점프 서버는 한 단계만 지원해 비워 두었습니다.", host.DisplayName, TruncateSpec(spec)));
            else if (usedAsJump.Contains(host.Id))
                warnings.Add(L.F("{0}: 이 호스트가 이미 다른 호스트의 점프 서버라 점프 서버 '{1}' 를 지정하지 않았습니다 (점프 서버는 한 단계만 지원).", host.DisplayName, TruncateSpec(spec)));
            else
            {
                host.JumpHostId = jump.Id;
                usedAsJump.Add(jump.Id);
            }
        }

        return new ImportApplyResult(addCount, updateCount, plan.Rows.Count - addCount - updateCount, warnings)
        {
            AddedIds = added.Select(x => x.Host.Id).ToList(),
            UpdatedIds = updatedIds.Distinct().ToList(),
        };
    }

    /// <summary>목록에서 같은 호스트 (주소 대소문자 무시 + 포트 + 종류). 클라우드 호스트는 사설·공인 IP 도 비교</summary>
    public static HostEntry? FindExisting(IEnumerable<HostEntry> existing, Protocol protocol, string address, int port)
    {
        var ip = IpKey(address);
        return existing.FirstOrDefault(e => e.Protocol == protocol && e.Port == port && Addresses(e).Any(a => IpKey(a) == ip));
    }

    /// <summary>호스트의 주소들. 여러 서버가 함께 쓰는 공인 IP(shared)는 그 주소로 접속하는 호스트일 때만 넣는다</summary>
    private static IEnumerable<string> Addresses(HostEntry e, IReadOnlySet<string>? shared = null)
    {
        foreach (var a in new[] { e.Address, e.PrivateIp })
            if (!string.IsNullOrWhiteSpace(a)) yield return a.Trim();
        if (e.HasPublicIp && (e.UsePublicIp || shared?.Contains(IpKey(e.PublicIp)) != true)) yield return e.PublicIp!.Trim();
    }

    /// <summary>같은 서버인지 볼 때의 키 — 실제로 접속할 주소 (공인 IP 를 고른 줄은 공인 IP)</summary>
    private static string Key(HostEntry h) => Key(h.Protocol, h.EffectiveAddress, h.Port);

    private static string Key(Protocol p, string address, int port) => $"{p}|{IpKey(address)}|{port}";
}
