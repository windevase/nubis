using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Nubis;

// MCP 호스트 도구(add_host · update_host · get_host · list_hosts · open_session 빠른 연결 등)의 UI 와 무관한 판단 — 테스트 대상

/// <summary>add_host / update_host 의 UI 와 무관한 판정 (테스트 대상)</summary>
internal static class McpHostRules
{
    // 변경 목록 줄의 머리말 (ApplyHostArgs 의 Note 라벨) — 위험 판정·즐겨찾기만 판정·원본 반영·대기 중 변경 감지가 이 문자열에 기댄다.
    // 라벨은 여기 한곳에만 쓰고 ApplyHostArgs · ApplyChanges · StaleFields · 테스트가 같은 상수·목록(ScalarLabels · AllLabels)을 쓴다
    public const string ProtocolLabel = "프로토콜";
    public const string AddressLabel = "주소";
    public const string PortLabel = "포트";
    public const string NameLabel = "이름";
    public const string GroupLabel = "그룹";
    public const string UsernameLabel = "사용자명";
    public const string PublicIpLabel = "공인 IP";
    public const string UsePublicIpLabel = "공인 IP 로 접속";
    public const string VaultLabel = "Vault 계정";
    public const string FavoriteLabel = "즐겨찾기";
    public const string JumpLabel = "점프 서버";
    public const string GatewayLabel = "RD 게이트웨이";
    /// <summary>RDP NLA(CredSSP) — 끄면 접속 전 인증 없이 원격 로그인 화면까지 연결되므로 위험 변경으로 본다</summary>
    public const string NlaLabel = "NLA(CredSSP)";
    public const string AnswersLabel = "기억한 인증 답";
    public const string TagLabel = "태그";
    /// <summary>저장된 SSH 포트 포워딩 규칙 (SSH 가 아닌 프로토콜로 바꾸면 지운다 — 편집 창과 같음)</summary>
    public const string ForwardsLabel = "포트 포워딩";

    /// <summary>변경 목록 라벨 → 승인 창 문구 (감사 로그·판정은 한국어 라벨 그대로). 모르는 라벨은 그대로</summary>
    public static string UiLabel(string label) => label switch
    {
        ProtocolLabel => L.T("프로토콜"),
        AddressLabel => L.T("주소"),
        PortLabel => L.T("포트"),
        NameLabel => L.T("이름"),
        GroupLabel => L.T("그룹"),
        UsernameLabel => L.T("사용자명"),
        PublicIpLabel => L.T("공인 IP"),
        UsePublicIpLabel => L.T("공인 IP 로 접속"),
        VaultLabel => L.T("연결할 Vault 계정"),
        FavoriteLabel => L.T("즐겨찾기"),
        JumpLabel => L.T("점프 서버"),
        GatewayLabel => L.T("RD 게이트웨이"),
        AnswersLabel => L.T("기억한 인증 답"),
        ForwardsLabel => L.T("포트 포워딩"),
        McpHostParity.PasswordLabel => L.T("저장된 비밀번호"),
        McpHostParity.KeyPathLabel => L.T("키 파일 경로"),
        _ when label.StartsWith(TagLabel + " ", StringComparison.Ordinal) => L.F("태그 {0}", label[(TagLabel.Length + 1)..]),
        _ => label,
    };

    /// <summary>이름·그룹·사용자명 등 문자열 인자의 길이 상한</summary>
    public const int MaxTextLength = 200;
    /// <summary>주소(address · public_ip) 길이 상한 (DNS 이름 최대 길이)</summary>
    public const int MaxAddressLength = 255;
    /// <summary>connect_hosts 한 번에 열 수 있는 탭 수 상한</summary>
    public const int MaxConnectPerCall = 30;

    /// <summary>
    /// 주소 인자 검사: ASCII 영숫자 · . _ : - 만 (MainWindow QuickRegex 와 같은 규칙, IPv6 는 콜론으로 허용), '@'·공백·비ASCII 동형 문자 거부,
    /// 길이 255 상한. 올바르면 null, 아니면 오류 문구. allowEmpty 는 public_ip 지우기용
    /// </summary>
    public static string? AddressError(string field, string value, bool allowEmpty = false)
    {
        if (value.Length == 0) return allowEmpty ? null : $"{field} 가 올바르지 않습니다.";
        if (value.Length > MaxAddressLength) return $"{field} 가 너무 깁니다 (최대 {MaxAddressLength}자).";
        foreach (var ch in value)
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or ':' or '-'))
                return $"{field} 는 영문·숫자와 . _ : - 만 쓸 수 있습니다 (비ASCII 문자·@·공백 불가).";
        if (HasPortSuffix(value)) return $"{field} 에는 포트를 붙이지 않습니다 ('{value}'). 포트는 port 인자로 따로 넘기세요.";
        return null;
    }

    /// <summary>
    /// 주소에 포트가 붙어 있는가 ("host:2222"). 콜론이 정확히 하나면 IPv6 일 수 없다 — 그대로 저장하면 "host:2222" 라는 이름의 22번 포트로 접속을 시도한다.
    /// MCP 주소 인자와 편집 창(SaveEditor)이 같이 쓴다
    /// </summary>
    public static bool HasPortSuffix(string address) => address.Count(c => c == ':') == 1;

    /// <summary>문자열 인자 길이 검사 (기본 200자). 올바르면 null</summary>
    public static string? LengthError(string field, string value, int max = MaxTextLength) =>
        value.Length > max ? $"{field} 가 너무 깁니다 (최대 {max}자)." : null;

    /// <summary>
    /// 편집 창(SaveEditor)과 같게: SSH 가 아닌 호스트면 저장된 포트 포워딩 규칙을 지운다. 지운 규칙 수 (지운 것이 없으면 0)
    /// </summary>
    public static int ClearForwardsIfNotSsh(HostEntry h)
    {
        if (h.Protocol == Protocol.Ssh || h.PortForwards == null) return 0;
        var n = h.PortForwards.Count;
        h.PortForwards = null;
        return n;
    }

    /// <summary>
    /// 저장된 포트 포워딩 규칙 요약 (승인 창·감사 로그·get_host): "2개 — 127.0.0.1:15432 → db:5432 (prod-db), 127.0.0.1:8080 → localhost:80 (꺼짐)".
    /// 앞의 max 개만 보이고 나머지는 "외 N개". 규칙이 없으면 null. ui = 승인 창용 (화면 언어)
    /// </summary>
    public static string? ForwardsSummary(IReadOnlyCollection<PortForwardRule>? rules, int max = 5, bool ui = false)
    {
        if (rules is not { Count: > 0 }) return null;
        var shown = rules.Take(max).Select(r =>
        {
            var extra = new List<string>();
            if (!string.IsNullOrWhiteSpace(r.Name)) extra.Add(TextSanitizer.OneLine(r.Name.Trim()));
            if (!r.Enabled) extra.Add(ui ? L.T("꺼짐") : "꺼짐");
            // hosts.json 을 손으로 고친 값일 수 있어 대상 호스트도 보이게 바꿔 넣는다
            return TextSanitizer.OneLine(PortForwards.Describe(r)) + (extra.Count > 0 ? $" ({string.Join(", ", extra)})" : "");
        });
        return (ui ? L.F("{0}개", rules.Count) : $"{rules.Count}개") + $" — {string.Join(", ", shown)}" +
               (rules.Count > max ? " " + (ui ? L.F("외 {0}개", rules.Count - max) : $"외 {rules.Count - max}개") : "");
    }

    /// <summary>두 태그 묶음 사이에 값이 달라진 키 (대소문자 무시)</summary>
    public static List<string> ChangedTagKeys(IReadOnlyDictionary<string, string>? before, IReadOnlyDictionary<string, string>? after)
    {
        var b = before == null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(before, StringComparer.OrdinalIgnoreCase);
        var a = after == null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(after, StringComparer.OrdinalIgnoreCase);
        return b.Keys.Union(a.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(k => b.GetValueOrDefault(k) != a.GetValueOrDefault(k)).ToList();
    }

    /// <summary>changes(ApplyHostArgs 의 변경 목록)에 label 항목이 있는가 ("라벨: 이전 → 이후" 형식의 머리말 비교)</summary>
    public static bool HasChange(IEnumerable<string> changes, string label) =>
        changes.Any(c => c.StartsWith(label + ":", StringComparison.Ordinal));

    /// <summary>접속 대상(프로토콜·주소·포트) 한 묶음의 라벨</summary>
    private static readonly string[] TargetLabels = { ProtocolLabel, AddressLabel, PortLabel };

    /// <summary>한 필드씩 독립적으로 비교(StaleFields)·반영(ApplyChanges)하는 라벨과 그 필드 접근 — 비교와 반영이 같은 표를 쓴다</summary>
    private sealed record FieldRule(string Label, Func<HostEntry, HostEntry, bool> Differs, Action<HostEntry, HostEntry> CopyTo);

    private static readonly FieldRule[] FieldRules =
    {
        new(NameLabel, (a, b) => a.Label != b.Label, (o, c) => o.Label = c.Label),
        new(GroupLabel, (a, b) => a.Group != b.Group, (o, c) => o.Group = c.Group),
        new(UsernameLabel, (a, b) => a.Username != b.Username, (o, c) => o.Username = c.Username),
        new(PublicIpLabel, (a, b) => a.PublicIp != b.PublicIp, (o, c) => o.PublicIp = c.PublicIp),
        new(UsePublicIpLabel, (a, b) => a.UsePublicIp != b.UsePublicIp, (o, c) => o.UsePublicIp = c.UsePublicIp),
        new(VaultLabel, (a, b) => a.VaultId != b.VaultId, (o, c) => o.VaultId = c.VaultId),
        new(FavoriteLabel, (a, b) => a.Favorite != b.Favorite, (o, c) => o.Favorite = c.Favorite),
        new(JumpLabel, (a, b) => a.JumpHostId != b.JumpHostId, (o, c) => o.JumpHostId = c.JumpHostId),
        new(GatewayLabel, (a, b) => a.RdpGateway != b.RdpGateway, (o, c) => o.RdpGateway = c.RdpGateway),
        new(NlaLabel, (a, b) => a.RdpDisableNla != b.RdpDisableNla, (o, c) => o.RdpDisableNla = c.RdpDisableNla),
    };

    /// <summary>호스트 필드 값을 비교·반영하는 라벨 전부 (접속 대상 3개 + 독립 필드). StaleFields 가 대기 중 변경을 감지하고 ApplyChanges 가 반영하는 대상</summary>
    public static IReadOnlyList<string> ScalarLabels { get; } = TargetLabels.Concat(FieldRules.Select(r => r.Label)).ToArray();

    /// <summary>ScalarLabels 가 아닌 라벨 (규칙·비밀번호·키 경로·기억한 답 지우기). 태그는 "태그 키" 형태라 따로 본다</summary>
    public static IReadOnlyList<string> OtherLabels { get; } = new[] { ForwardsLabel, McpHostParity.PasswordLabel, McpHostParity.KeyPathLabel, AnswersLabel };

    /// <summary>ApplyHostArgs 가 Note 하는 고정 라벨 전부 (태그 제외)</summary>
    public static IReadOnlyList<string> AllLabels { get; } = ScalarLabels.Concat(OtherLabels).ToArray();

    /// <summary>
    /// 이 요청이 바꾸는 값이 접속 대상(어느 서버로 접속하는가)에 기대는 라벨 — 사용자명 · Vault 계정 · 비밀번호 · 키 파일 · 점프 서버 · RD 게이트웨이 · NLA.
    /// 승인 창에서 사용자가 본 것은 옛 접속 대상 기준이라, 대기 중 접속 대상이 바뀌었으면 이 값들만 바꾸는 요청도 다른 서버에 계정·경로를 붙이게 된다
    /// </summary>
    private static readonly string[] TargetDependentLabels =
    {
        UsernameLabel, PublicIpLabel, UsePublicIpLabel, VaultLabel, McpHostParity.PasswordLabel, McpHostParity.KeyPathLabel, JumpLabel, GatewayLabel, NlaLabel,
    };

    /// <summary>
    /// 승인을 기다리는 동안 원본(current)의 접속 대상·필드가 요청 시점(snapshot)과 달라졌는데 이 요청이 그 필드를 덮어쓰려 하면, 그 필드 이름들.
    /// 비어 있으면 안전하게 반영 가능. 요청이 건드리지 않는 필드의 변경(대기 중 다른 경로가 바꾼 값)은 무시한다.
    /// 프로토콜·주소·포트는 접속 대상 한 묶음 — 하나라도 요청에 있으면 셋 모두 비교한다.
    /// 접속 대상이 바뀌었으면 접속 대상을 건드리지 않는 요청이라도 사용자명·Vault·비밀번호·키·점프·게이트웨이·NLA 를 바꾸면 취소한다
    /// (다른 서버에 승인받지 않은 계정·경로가 붙는 것을 막는다). 태그는 요청이 바꾼 키마다 값을 비교한다
    /// </summary>
    public static List<string> StaleFields(HostEntry snapshot, HostEntry current, IReadOnlyCollection<string> changes)
    {
        var stale = new List<string>();
        var targetMoved = snapshot.Protocol != current.Protocol
            || snapshot.Address != current.Address
            || snapshot.Port != current.Port
            || !string.Equals(snapshot.PublicIp, current.PublicIp, StringComparison.OrdinalIgnoreCase)
            || snapshot.UsePublicIp != current.UsePublicIp
            || snapshot.JumpHostId != current.JumpHostId
            || !string.Equals(snapshot.RdpGateway, current.RdpGateway, StringComparison.OrdinalIgnoreCase);
        if (targetMoved && (TargetLabels.Any(l => HasChange(changes, l)) || TargetDependentLabels.Any(l => HasChange(changes, l))))
            stale.Add("접속 대상(프로토콜·주소·포트)");
        var credMoved = snapshot.VaultId != current.VaultId
            || snapshot.ProtectedPassword != current.ProtectedPassword
            || snapshot.KeyPath != current.KeyPath
            || snapshot.Username != current.Username;
        if (credMoved && (TargetLabels.Any(l => HasChange(changes, l)) ||
            HasChange(changes, PublicIpLabel) || HasChange(changes, UsePublicIpLabel) ||
            HasChange(changes, JumpLabel) || HasChange(changes, GatewayLabel)))
            stale.Add("저장된 계정 정보");
        foreach (var rule in FieldRules)
            if (rule.Differs(snapshot, current) && HasChange(changes, rule.Label)) stale.Add(rule.Label);
        foreach (var key in ChangedTagKeys(snapshot.Tags, current.Tags))
            if (HasChange(changes, $"{TagLabel} {key}")) stale.Add($"{TagLabel} {key}");
        return stale;
    }

    /// <summary>
    /// update_host 승인 뒤: 요청에서 실제로 바뀐 항목(changes)만 사본(copy)에서 원본(original)으로 반영한다 — 승인을 기다리는 동안
    /// 다른 경로가 바꾼 다른 필드는 되돌리지 않게. changes 에 있는 모든 라벨은 반드시 반영된다 (ApplyHostArgs 의 Note 라벨과 1:1).
    /// 프로토콜을 바꿔 ApplyHostArgs 가 정리한 프로토콜 전용 값(점프 서버·RD 게이트웨이·NLA·포트 포워딩·키 파일 경로)도 같이 반영되고,
    /// 반영한 뒤 원본의 최종 프로토콜 기준으로 한 번 더 정리한다 (SSH 가 아니면 점프 서버·포트 포워딩, RDP 가 아니면 RD 게이트웨이·NLA).
    /// tagsBefore · pwBefore · keyBefore 는 요청 시점의 원본 값 (태그는 바뀐 키만, 비밀번호·키 경로는 그사이 새로 저장된 값을 지우지 않기 위해).
    /// 반환: 사용자에게 알릴 "지우지 않았음"·"정리했음" 안내 (없으면 빈 목록)
    /// </summary>
    public static List<string> ApplyChanges(HostEntry original, HostEntry copy, IReadOnlyCollection<string> changes,
        IReadOnlyDictionary<string, string>? tagsBefore, string? pwBefore, string? keyBefore)
    {
        var kept = new List<string>();
        bool Changed(string label) => HasChange(changes, label);
        var targetChanged = false;
        // 주소·포트·프로토콜은 접속 대상을 정하는 한 묶음 — 하나라도 바뀌었으면 셋을 함께 (한쪽만 옛 값이면 엉뚱한 서버·포트로 이어질 수 있음)
        var addressBefore = original.Address;
        if (TargetLabels.Any(Changed))
        {
            if (original.Address != copy.Address || original.Port != copy.Port || original.Protocol != copy.Protocol)
                targetChanged = true;
            original.Protocol = copy.Protocol; original.Address = copy.Address; original.Port = copy.Port;
        }
        var jumpBefore = original.JumpHostId;
        var publicIpBefore = original.PublicIp;
        var usePublicIpBefore = original.UsePublicIp;
        foreach (var rule in FieldRules)
            if (Changed(rule.Label)) rule.CopyTo(original, copy);
        if (original.JumpHostId != jumpBefore ||
            original.UsePublicIp != usePublicIpBefore ||
            !string.Equals(original.PublicIp, publicIpBefore, StringComparison.OrdinalIgnoreCase))
            targetChanged = true;
        if (targetChanged)
            original.ResetDetectedOsOnTargetChange(addressBefore, publicIpBefore);
        // 위에서 반영한 프로토콜이 SSH 가 아니면 포트 포워딩 규칙도 지운다 (편집 창과 같음). 승인 창에 보인 개수와 달라도
        // (대기 중 편집 창에서 규칙을 바꿈) SSH 가 아닌 호스트의 규칙은 쓰이지 않으므로 같이 지운다
        ClearForwardsIfNotSsh(original);
        // 태그는 요청에서 바뀐 키만 원본에 반영 (대기 중 다른 경로로 바뀐 다른 키는 유지)
        var tagKeys = ChangedTagKeys(tagsBefore, copy.Tags);
        if (tagKeys.Count > 0)
        {
            var merged = original.Tags == null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(original.Tags, StringComparer.OrdinalIgnoreCase);
            foreach (var key in tagKeys)
            {
                if (copy.Tags != null && copy.Tags.TryGetValue(key, out var v)) merged[key] = v;
                else merged.Remove(key);
            }
            original.Tags = merged.Count > 0 ? merged : null;
        }
        // 기억한 답 지우기는 승인 시점의 답 전체를 지운다 (대기 중 새로 기억한 답 포함 — 사용자가 지우기를 승인했으므로)
        if (copy.PromptAnswers == null && Changed(AnswersLabel)) original.PromptAnswers = null;
        // 비밀번호 · 키 파일 경로는 승인한 지우기만. 승인을 기다리는 동안 사용자가 새로 저장한 값(접속 때 입력·편집 창)은
        // 승인 창에 보인 값이 아니므로 지우지 않는다
        if (Changed(McpHostParity.PasswordLabel))
        {
            if (original.ProtectedPassword == pwBefore) original.ProtectedPassword = null;
            else kept.Add("대기 중 새로 저장된 비밀번호는 지우지 않았습니다.");
        }
        if (Changed(McpHostParity.KeyPathLabel))
        {
            if (original.KeyPath == keyBefore) original.KeyPath = null;
            else kept.Add("대기 중 새로 저장된 키 파일 경로는 지우지 않았습니다.");
        }
        // 원본의 최종 프로토콜 기준 정리: 사본은 요청 시점의 프로토콜로 정리됐지만, 대기 중 원본의 프로토콜이 바뀌었을 수 있다
        // (요청이 접속 대상을 건드리지 않은 경우). 프로토콜에 맞지 않는 값이 남지 않게 한다 (편집 창과 같은 규칙)
        if (original.Protocol != Protocol.Ssh && original.JumpHostId != null)
        { original.JumpHostId = null; kept.Add("이 호스트는 SSH 가 아니라 점프 서버 설정을 지웠습니다."); }
        if (original.Protocol != Protocol.Rdp && (original.RdpGateway != null || original.RdpDisableNla))
        { original.RdpGateway = null; original.RdpDisableNla = false; kept.Add("이 호스트는 RDP 가 아니라 RD 게이트웨이·NLA 설정을 지웠습니다."); }
        if (original.PrivateIp != null && !original.IsCloud) original.PrivateIp = original.Address;
        return kept;
    }

    private static readonly string[] RiskyLabels = { "주소", "공인", "Vault", "포트", JumpLabel, GatewayLabel, NlaLabel };

    /// <summary>접속 대상·계정·경로를 바꾸는 변경 (승인 창에 경고)</summary>
    public static bool IsRisky(string change) =>
        // "포트 포워딩" 은 "포트" 로 시작하지만 규칙을 지우기만 하므로(노출이 줄어듦) 위험 변경이 아니다
        !change.StartsWith(ForwardsLabel, StringComparison.Ordinal) && RiskyLabels.Any(l => change.StartsWith(l, StringComparison.Ordinal));

    /// <summary>즐겨찾기만 바꾸는 변경인가 (승인 생략 대상). 빈 목록은 false</summary>
    public static bool IsFavoriteOnly(IReadOnlyCollection<string> changes) =>
        changes.Count > 0 && changes.All(c => c.StartsWith(FavoriteLabel + ":", StringComparison.Ordinal));

    /// <summary>
    /// target 의 점프 서버로 jump 를 쓸 수 없으면 이유, 쓸 수 있으면 null. 편집 창(OnPickJump)과 같은 규칙:
    /// 둘 다 SSH, 자기 자신 불가, 한 단계만 (jump 가 다시 점프 서버를 거치면 불가 — 이미 지정된 점프 서버는 그대로 허용)
    /// </summary>
    public static string? JumpError(HostEntry target, HostEntry jump)
    {
        if (target.Protocol != Protocol.Ssh) return "점프 서버는 SSH 호스트에만 지정할 수 있습니다.";
        if (jump.Id == target.Id || ReferenceEquals(jump, target)) return "자기 자신을 점프 서버로 지정할 수 없습니다.";
        if (jump.Protocol != Protocol.Ssh) return $"'{jump.DisplayName}' 은 SSH 호스트가 아니라 점프 서버로 쓸 수 없습니다.";
        if (jump.JumpHostId != null && jump.Id != target.JumpHostId)
            return $"'{jump.DisplayName}' 도 점프 서버를 거쳐 접속합니다. 점프 서버는 한 단계만 지원합니다.";
        return null;
    }

    /// <summary>
    /// 승인 뒤 점프 서버 재확인: 승인을 기다리는 동안 점프 서버가 지워졌거나(jump = null) 쓸 수 없게 됐으면 오류 문구, 괜찮으면 null.
    /// target 은 이미 새 점프 id 가 들어간 사본이라 JumpError 의 "이미 지정된 점프는 허용" 에 걸려 중첩을 놓친다 — 여기서 직접 본다.
    /// allowNested = 요청할 때 이미 중첩이던 점프를 그대로 복사하는 경우 (duplicate_host)
    /// </summary>
    public static string? JumpRecheckError(HostEntry target, HostEntry? jump, bool allowNested = false)
    {
        if (jump == null) return "승인을 기다리는 동안 점프 서버로 고른 호스트가 목록에서 지워져 반영하지 않았습니다.";
        var err = JumpError(target, jump) ??
                  (jump.JumpHostId != null && !allowNested ? $"'{jump.DisplayName}' 도 점프 서버를 거쳐 접속합니다. 점프 서버는 한 단계만 지원합니다." : null);
        return err != null ? "승인을 기다리는 동안 점프 서버 설정이 바뀌었습니다: " + err : null;
    }

    /// <summary>
    /// set_group_defaults · cloud_update_profile 에서 "직접 고른 Vault 지정 해제 · 직접 적은 계정 지우기" 는 새 Vault 계정을 지정할 때만 쓰인다.
    /// 지정하는 계정이 없는데 넘기면 조용히 무시되고 지운 것처럼 보고되므로 오류로 알린다. 괜찮으면 null
    /// </summary>
    public static string? ClearOwnError(bool assignsVault, params (string Name, bool Given)[] flags)
    {
        var given = flags.Where(f => f.Given).Select(f => f.Name).ToList();
        return assignsVault || given.Count == 0 ? null
            : $"{string.Join(" · ", given)} 는 새 Vault 계정을 지정할 때(ssh_vault · rdp_vault 에 계정 이름)만 씁니다. " +
              "호스트에 직접 적은 사용자명·비밀번호·키만 지우려면 bulk_update_hosts 의 clear_own_credentials 를 쓰세요.";
    }

    /// <summary>
    /// RD 게이트웨이 값 검사: "" 이면 null(지우기), "host" 또는 "host:port" ("[IPv6]:port" 포함).
    /// 공백·제어 문자·경로·계정 구분자(/ \ @ ; 등)는 거부 — 게이트웨이 칸에 다른 값을 끼워 넣지 못하게
    /// </summary>
    public static string? NormalizeGateway(string value, out string? error)
    {
        error = null;
        var v = value.Trim();
        if (v.Length == 0) return null;
        if (v.Length > 255 || McpHelpers.HasInvisibleChars(v)) { error = "rdp_gateway 가 올바르지 않습니다."; return null; }
        foreach (var ch in v)
            // ASCII 만 — 유니코드 글자(키릴 'о' 등)로 승인 창에서 다른 게이트웨이처럼 보이게 꾸미지 못하게
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or ':' or '[' or ']'))
            { error = $"rdp_gateway 에 쓸 수 없는 문자가 있습니다: '{ch}' (\"호스트\" 또는 \"호스트:포트\")"; return null; }

        string host;
        string? port = null;
        if (v.StartsWith('['))
        {
            var close = v.IndexOf(']');
            if (close < 2) { error = "rdp_gateway 의 IPv6 주소 형식이 올바르지 않습니다."; return null; }
            host = v[1..close];
            var rest = v[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':') { error = "rdp_gateway 형식이 올바르지 않습니다."; return null; }
                port = rest[1..];
            }
            if (!System.Net.IPAddress.TryParse(host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            { error = "rdp_gateway 의 IPv6 주소가 올바르지 않습니다."; return null; }
        }
        else
        {
            if (v.Contains('[') || v.Contains(']') || v.Count(c => c == ':') > 1) { error = "rdp_gateway 형식이 올바르지 않습니다 (IPv6 는 [주소]:포트)."; return null; }
            var colon = v.IndexOf(':');
            host = colon < 0 ? v : v[..colon];
            if (colon >= 0) port = v[(colon + 1)..];
            if (host.Length == 0 || host.StartsWith('.') || host.StartsWith('-')) { error = "rdp_gateway 의 호스트가 올바르지 않습니다."; return null; }
        }
        if (port != null && !(int.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535))
        { error = "rdp_gateway 의 포트는 1~65535 입니다."; return null; }
        return v;
    }
}

/// <summary>MCP 호스트 도구의 UI 와 무관한 판단 (테스트 대상)</summary>
internal static class McpHostParity
{
    // update_host 변경 목록 줄의 머리말 (원본 반영 판정이 이 문자열에 기댄다)
    public const string PasswordLabel = "저장된 비밀번호";
    public const string KeyPathLabel = "키 파일 경로";

    /// <summary>HostEntry.ResolveVault 의 출처 → MCP 결과 표시 (번역하지 않음)</summary>
    public static string VaultSourceText(string? source) => source switch
    {
        "host" => "직접",
        "profile" => "프로필 기본",
        "default" => "설정 기본",
        _ => "",
    };

    /// <summary>list_hosts 줄 끝에 붙는 계정 표시 (실제로 쓰이는 Vault 계정이 있을 때만): " | 계정 이름(직접)"</summary>
    public static string AccountSuffix(HostEntry h, CloudProfile? p)
    {
        var (id, source) = h.ResolveVault(p);
        return id != null && VaultStore.Get(id) is { } v ? $" | 계정 {TextSanitizer.OneLine(v.Name)}({VaultSourceText(source)})" : "";
    }

    /// <summary>
    /// 사용자가 고른 카드: Ctrl/Shift+클릭 다중 선택이 있으면 그것(화면 순서), 없으면 키보드로 고른 카드 1개.
    /// 목록에서 사라진 호스트는 뺀다. Kind = "multi" · "highlighted" · "none"
    /// </summary>
    public static (List<HostEntry> Hosts, string Kind) Picked(IReadOnlyList<HostEntry> selectedOrdered, HostEntry? highlighted, ICollection<HostEntry> all)
    {
        var sel = selectedOrdered.Where(all.Contains).Distinct().ToList();
        if (sel.Count > 0) return (sel, "multi");
        if (highlighted != null && all.Contains(highlighted)) return (new List<HostEntry> { highlighted }, "highlighted");
        return (new List<HostEntry>(), "none");
    }

    public static string PickedHeader(int count, string kind) => kind switch
    {
        "multi" => $"선택 {count}개 (Ctrl/Shift+클릭으로 여러 개 고른 카드)",
        "highlighted" => "선택 1개 (키보드·클릭으로 고른 카드 — 여러 개 선택은 없음)",
        _ => "선택 0개 (사용자가 고른 카드가 없습니다)",
    };

    /// <summary>호스트가 속한 화면 그룹의 접힘 상태 저장 키 (RefreshHosts 와 같은 규칙: 클라우드 "C:프로필 id", 직접 등록 "L:정규화한 그룹 이름")</summary>
    public static string GroupStateKey(HostEntry h, bool profileExists, IReadOnlyDictionary<string, string> canon)
    {
        if (h.CloudProfileId is { } pid && profileExists) return "C:" + pid;
        var g = string.IsNullOrWhiteSpace(h.Group) ? "" : h.Group.Trim();
        return "L:" + (canon.TryGetValue(g, out var n) ? n : g);
    }

    /// <summary>저장된 접힘 상태: 클라우드 그룹은 기본 접힘(펼친 것만 기억), 직접 등록 그룹은 기본 펼침(접은 것만 기억)</summary>
    public static bool IsCollapsedState(string key, IReadOnlySet<string> collapsedLocal, IReadOnlySet<string> expandedCloud) =>
        key.StartsWith("C:", StringComparison.Ordinal) ? !expandedCloud.Contains(key) : collapsedLocal.Contains(key);

    /// <summary>update_settings: 기본 포트 변경 때 함께 옮길 클라우드 호스트 수 (move_cloud_hosts=false 면 0 — UI "기본 포트만 바꾸기")</summary>
    public static int PortMoves(bool moveCloudHosts, int affected) => moveCloudHosts ? affected : 0;

    /// <summary>빠른 연결 승인 창·감사 로그의 대상 표시: "SSH user@host:port"</summary>
    public static string QuickTargetLabel(HostEntry h) =>
        $"{h.ProtocolText} {(h.Username.Length > 0 ? TextSanitizer.OneLine(h.Username) + "@" : "")}{PortForwards.TargetAddress(h.Address, h.Port)}";

    /// <summary>JSON 객체에서 몇 개 속성을 뺀 사본 (duplicate_host 가 원본 지정·이름·그룹을 빼고 update_host 인자 처리에 넘길 때)</summary>
    public static JsonElement Without(JsonElement a, params string[] names)
    {
        if (a.ValueKind != JsonValueKind.Object) return a;
        var dict = new Dictionary<string, JsonElement>();
        foreach (var p in a.EnumerateObject())
            if (!names.Contains(p.Name, StringComparer.Ordinal)) dict[p.Name] = p.Value.Clone();
        return JsonSerializer.SerializeToElement(dict);
    }

    /// <summary>
    /// get_host 결과. 비밀번호(암호문 포함)·키 파일 경로·기억한 답 내용은 넣지 않고 있음/없음·개수만.
    /// jump = 점프 서버 표시 이름 (없으면 null), jumpUsers = 이 호스트를 점프 서버로 쓰는 호스트 수
    /// </summary>
    public static string Detail(HostEntry h, CloudProfile? p, string group, string? jump, int jumpUsers, IReadOnlyCollection<int> sessions)
    {
        static string V(string? s) => string.IsNullOrWhiteSpace(s) ? "-" : TextSanitizer.OneLine(s.Trim());
        var sb = new StringBuilder();
        sb.AppendLine($"id: {h.Id}");
        sb.AppendLine($"이름: {V(h.DisplayName)}" + (h.Label.Trim().Length == 0 ? " (이름 없음 — 주소로 표시)" : ""));
        sb.AppendLine($"그룹: {V(group)}");
        sb.AppendLine($"접속: {h.ProtocolText} {V(h.PrimaryAddress)}:{h.Port}" +
                      (h.HasPublicIp ? $" (공인 {V(h.PublicIp)}{(h.UsePublicIp ? ", 공인으로 접속" : ", 사설로 접속")})" : ""));
        if (h.IsCloud)
        {
            sb.AppendLine("클라우드: " + (p != null ? $"[{p.ProviderText}] {V(p.GroupName)} (프로필 {V(p.Name)})" : "(프로필 없음)") +
                          $" · 인스턴스 {V(h.CloudInstanceId)} · 리전 {V(h.CloudRegion)} · 상태 {V(h.CloudState)}");
        }
        if (!string.IsNullOrWhiteSpace(h.Os) || !string.IsNullOrWhiteSpace(h.Purpose))
            sb.AppendLine($"OS: {V(h.Os)} · 용도(클라우드 태그): {V(h.Purpose)}");
        // 접속해 알아낸 배포판 (os-release ID·ID_LIKE 낱말 — 소문자·숫자·._- 만 저장) · 화면의 OS 로고
        if (!string.IsNullOrWhiteSpace(h.OsDistro)) sb.AppendLine($"Linux 배포판(접속 때 /etc/os-release 또는 SSH 배너로 판별): {V(h.OsDistro)}");
        if (ServerOsKind.DisplayName(h.OsKind) is { } osLogo) sb.AppendLine($"OS 로고: {osLogo}");

        // ----- 계정 (값은 넣지 않음) -----
        var (vid, source) = h.ResolveVault(p);
        sb.AppendLine($"사용자명(호스트에 적은 값): {V(h.Username)}");
        sb.AppendLine("Vault 계정: " + (VaultStore.Get(vid) is { } v
            ? $"{V(v.Name)} ({VaultSourceText(source)})" + (v.Username.Length > 0 ? $" · 사용자 {V(v.Username)}" : "")
            : "없음"));
        if (h.VaultId != null && VaultStore.Get(h.VaultId) == null)
            sb.AppendLine("  직접 고른 Vault 계정이 지워져 있음 (호스트 값 → 기본 계정 순으로 쓰임)");
        sb.AppendLine($"접속 계정 출처: {(McpHelpers.CredentialSourceForAudit(h, p) is { } cred ? V(cred) : "없음 (접속할 때 묻는다)")}");
        var hasPw = !string.IsNullOrEmpty(h.ProtectedPassword);
        var hasKey = !string.IsNullOrWhiteSpace(h.KeyPath);
        sb.AppendLine($"{McpHostParity.PasswordLabel}: {(hasPw ? "있음" : "없음")} · {KeyPathLabel}: {(hasKey ? "있음" : "없음")}" +
                      (source == "host" && (hasPw || hasKey) ? " (직접 고른 Vault 계정이 우선이라 지금은 쓰이지 않음)" : ""));
        sb.AppendLine($"기억한 인증 답: {h.PromptAnswers?.Count ?? 0}개");

        // ----- 경로 · 프로토콜 전용 -----
        if (h.Protocol == Protocol.Ssh)
        {
            sb.AppendLine($"점프 서버: {jump ?? "없음"}");
            sb.AppendLine($"{McpHostRules.ForwardsLabel}(저장된 규칙): {McpHostRules.ForwardsSummary(h.PortForwards) ?? "없음"}");
            if (!string.IsNullOrWhiteSpace(h.SshBannerOs)) sb.AppendLine($"서버 OS(SSH 배너로 판별): {V(h.SshBannerOs)}");
        }
        if (h.Protocol == Protocol.Rdp)
        {
            sb.AppendLine($"RD 게이트웨이: {(h.RdpGateway != null ? V(h.RdpGateway) : "없음")}");
            sb.AppendLine($"NLA(CredSSP): {(h.RdpDisableNla ? "끔" : "켬")}");
        }
        if (jumpUsers > 0) sb.AppendLine($"이 호스트를 점프 서버로 쓰는 호스트: {jumpUsers}개");
        sb.AppendLine($"태그: {(h.TagsText.Length > 0 ? TextSanitizer.OneLine(h.TagsText) : "없음")}");
        sb.AppendLine($"즐겨찾기: {(h.Favorite ? "예" : "아니오")}");
        sb.AppendLine($"마지막 접속: {(h.LastConnected is { } last ? last.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "없음")}");
        sb.Append($"열린 탭: {(sessions.Count > 0 ? string.Join(", ", sessions.Select(s => "session " + s)) : "없음")}");
        return sb.ToString();
    }
}
