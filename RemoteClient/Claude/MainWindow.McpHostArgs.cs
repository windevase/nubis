using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Nubis;

// MCP 호스트 도구 공통: add_host · update_host · duplicate_host 의 인자 반영(ApplyHostArgs)과 승인 창·결과용 호스트 표시
public partial class MainWindow
{
    private static bool Has(JsonElement a, string name) => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    /// <summary>add/update 공통: 인자를 사본에 적용하고 바뀐 내용 목록(감사 로그용 한국어 · 승인 창용 번역)을 돌려준다</summary>
    private McpChanges ApplyHostArgs(HostEntry h, JsonElement a, bool isNew)
    {
        var changes = new McpChanges();
        var protocolChanged = false;
        void Note(string label, object? from, object? to) => changes.Note(label, from, to, isNew);
        // 이름이 아니라 id 로 비교하는 값(Vault 계정 · 점프 서버): 표시가 같은 다른 대상으로 바꿔도 빠지지 않게 넣고, 표시가 같으면 구별할 값을 덧붙인다
        void NoteRef(string label, Guid? fromId, object from, string fromDetail, Guid? toId, object to, string toDetail)
        {
            if (fromId == toId) return;
            if (Equals(from.ToString(), to.ToString()))
                (from, to) = ($"{from} [{fromDetail}]", $"{to} [{toDetail}]");
            changes.Note(label, from, to, isNew, force: true);
        }

        if (Has(a, "protocol"))
        {
            var p = McpArgs.Text(a, "protocol").ToLowerInvariant() switch
            {
                "ssh" => Protocol.Ssh,
                "rdp" => Protocol.Rdp,
                _ => throw new McpToolException("protocol 은 ssh 또는 rdp 입니다."),
            };
            // 클라우드 호스트도 편집 창처럼 바꿀 수 있다 — 동기화는 새 호스트에만 OS 로 프로토콜을 정하고 기존 호스트의 값은 유지한다 (CloudSync.Apply)
            Note(McpHostRules.ProtocolLabel, h.ProtocolText, p == Protocol.Ssh ? "SSH" : "RDP");
            if (isNew || p != h.Protocol)
            {
                protocolChanged = !isNew;
                var oldDefault = HostEntry.PreferredPort(h.Protocol);
                var oldPort = h.Port;
                h.Protocol = p;
                if (!Has(a, "port") && (isNew || h.Port == oldDefault)) h.Port = HostEntry.PreferredPort(p);
                // 프로토콜을 바꾸며 기본 포트로 따라 바뀐 포트도 승인 창·결과에 보인다 (조용히 바뀌지 않게)
                if (!isNew && h.Port != oldPort) Note(McpHostRules.PortLabel, oldPort, h.Port);
            }
        }
        if (Has(a, "address"))
        {
            var addr = McpArgs.Text(a, "address").Trim();
            if (McpHostRules.AddressError("address", addr) is { } addrErr) throw new McpToolException(addrErr);
            if (h.IsCloud) throw new McpToolException("클라우드 동기화 호스트의 주소는 동기화로만 바뀝니다.");
            Note(McpHostRules.AddressLabel, h.Address, addr);
            h.Address = addr;
        }
        if (Has(a, "port"))
        {
            var port = IntArg(a, "port") ?? 0;
            if (port is < 1 or > 65535) throw new McpToolException("port 는 1~65535 입니다.");
            Note(McpHostRules.PortLabel, h.Port, port);
            h.Port = port;
        }
        // 이름·그룹·사용자명에 보이지 않는 제어·양방향 문자(U+202E 등)를 넣으면 목록·승인 창에서 다른 서버처럼 보이게 꾸밀 수 있다 → 거부
        string Visible(string field)
        {
            var v = McpArgs.Text(a, field).Trim();
            if (McpHelpers.HasInvisibleChars(v)) throw new McpToolException($"{field} 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(v)}");
            if (McpHostRules.LengthError(field, v) is { } lenErr) throw new McpToolException(lenErr);
            return v;
        }
        if (Has(a, "label")) { var v = Visible("label"); Note(McpHostRules.NameLabel, h.Label, v); h.Label = v; }
        var replaceTags = McpArgs.Flag(a, "replace_tags");
        if (Has(a, "tags") || replaceTags)
        {
            var updates = new List<KeyValuePair<string, string?>>();
            if (Has(a, "tags"))
            {
                var t = a.GetProperty("tags");
                if (t.ValueKind != JsonValueKind.Object) throw new McpToolException("tags 는 {\"키\": \"값\"} 객체입니다 (값이 빈 문자열·null 이면 그 태그를 지움).");
                foreach (var p in t.EnumerateObject())
                    updates.Add(new(p.Name, p.Value.ValueKind switch
                    {
                        JsonValueKind.String => p.Value.GetString(),
                        JsonValueKind.Null => null,
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => p.Value.GetRawText(),
                        _ => throw new McpToolException($"태그 '{p.Name}' 의 값은 문자열이어야 합니다."),
                    }));
            }
            var tagChanges = new List<HostTags.Change>();
            try { h.Tags = HostTags.Apply(h.Tags, updates, replaceTags, tagChanges); }
            catch (ArgumentException ex) { throw new McpToolException(ex.Message); }
            foreach (var c in tagChanges) Note($"{McpHostRules.TagLabel} {c.Key}", c.From ?? (object)McpFixed.None, c.To ?? (object)McpFixed.None);
        }
        if (Has(a, "group"))
        {
            if (h.IsCloud) throw new McpToolException("클라우드 호스트의 그룹은 클라우드 프로필입니다 (group 을 바꿀 수 없음).");
            var v = Visible("group"); Note(McpHostRules.GroupLabel, h.Group, v); h.Group = v;
        }
        if (Has(a, "username")) { var v = Visible("username"); Note(McpHostRules.UsernameLabel, h.Username, v); h.Username = v; }
        if (Has(a, "public_ip"))
        {
            var v = McpArgs.Text(a, "public_ip").Trim();
            if (McpHostRules.AddressError("public_ip", v, allowEmpty: true) is { } ipErr) throw new McpToolException(ipErr);
            if (h.IsCloud) throw new McpToolException("클라우드 호스트의 공인 IP 는 동기화로만 바뀝니다.");
            Note(McpHostRules.PublicIpLabel, h.PublicIp, v.Length > 0 ? v : null);
            h.PublicIp = v.Length > 0 ? v : null;
            // 편집 창과 같게: 공인 IP 를 지우면 "공인 IP 로 접속" 도 끈다 — 남겨 두면 나중에 공인 IP 만 다시 적어도 접속 주소가 말없이 바뀐다
            if (h.PublicIp == null && h.UsePublicIp)
            {
                Note(McpHostRules.UsePublicIpLabel, McpFixed.Bool(true), McpFixed.Bool(false));
                h.UsePublicIp = false;
            }
        }
        if (Has(a, "use_public_ip"))
        {
            var v = McpArgs.Flag(a, "use_public_ip");
            if (v && !h.HasPublicIp) throw new McpToolException("공인 IP 가 없는 호스트입니다.");
            Note(McpHostRules.UsePublicIpLabel, McpFixed.Bool(h.UsePublicIp), McpFixed.Bool(v));
            h.UsePublicIp = v;
        }
        if (Has(a, "vault"))
        {
            var spec = McpArgs.Text(a, "vault").Trim();
            var v = spec.Length == 0 || spec.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : ResolveVault(spec);
            var old = VaultStore.Get(h.VaultId);
            static string Detail(VaultEntry? e, Guid? id) => (string.IsNullOrWhiteSpace(e?.Username) ? "" : e.Username + ", ") + "id " + id?.ToString()[..8];
            NoteRef(McpHostRules.VaultLabel,
                h.VaultId, old?.Name ?? (object)(h.VaultId != null ? McpFixed.Deleted : McpFixed.None), Detail(old, h.VaultId),
                v?.Id, v?.Name ?? (object)McpFixed.None, Detail(v, v?.Id));
            h.VaultId = v?.Id;
        }
        if (Has(a, "favorite"))
        {
            var v = McpArgs.Flag(a, "favorite");
            Note(McpHostRules.FavoriteLabel, McpFixed.YesNo(h.Favorite), McpFixed.YesNo(v));
            h.Favorite = v;
        }
        // 편집 창과 같게: 프로토콜을 바꾸면 다른 프로토콜 전용 값(점프 서버 = SSH, RD 게이트웨이 = RDP)은 지운다
        if (h.Protocol != Protocol.Ssh && h.JumpHostId != null && !Has(a, "jump_host"))
        {
            Note(McpHostRules.JumpLabel, JumpLabelOf(h.JumpHostId), McpFixed.None);
            h.JumpHostId = null;
        }
        if (h.Protocol != Protocol.Rdp && h.RdpGateway != null && !Has(a, "rdp_gateway"))
        {
            Note(McpHostRules.GatewayLabel, h.RdpGateway, McpFixed.None);
            h.RdpGateway = null;
        }
        // 포트 포워딩(ssh -L)도 SSH 전용 — 편집 창처럼 지운다 (규칙 내용은 승인 창 아래 요약·get_host 에, 여기는 개수만)
        if (h.PortForwards is { Count: > 0 } fwds && h.Protocol != Protocol.Ssh)
            Note(McpHostRules.ForwardsLabel, McpFixed.Count(fwds.Count), McpFixed.None);
        McpHostRules.ClearForwardsIfNotSsh(h);
        if (h.Protocol != Protocol.Rdp && h.RdpDisableNla && !Has(a, "rdp_disable_nla"))
        {
            Note(McpHostRules.NlaLabel, McpFixed.OnOff(false), McpFixed.OnOff(true));
            h.RdpDisableNla = false;
        }
        if (Has(a, "rdp_disable_nla"))
        {
            var v = McpArgs.Flag(a, "rdp_disable_nla");
            if (v && h.Protocol != Protocol.Rdp) throw new McpToolException("rdp_disable_nla 는 RDP 호스트에만 지정할 수 있습니다.");
            Note(McpHostRules.NlaLabel, McpFixed.OnOff(!h.RdpDisableNla), McpFixed.OnOff(!v));
            h.RdpDisableNla = v;
        }
        if (Has(a, "jump_host"))
        {
            var spec = McpArgs.Text(a, "jump_host").Trim();
            if (McpHelpers.HasInvisibleChars(spec)) throw new McpToolException($"jump_host 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(spec)}");
            HostEntry? jump = null;
            if (spec.Length > 0 && !spec.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                jump = ResolveOneHost(spec);
                if (McpHostRules.JumpError(h, jump) is { } err) throw new McpToolException(err);
            }
            // 이름과 주소가 같고 포트만 다른 점프 서버가 있을 수 있어 표시가 같으면 포트·id 를 붙인다
            string Detail(Guid? id) => (_hosts.FirstOrDefault(x => x.Id == id) is { } x ? $"{x.Address}:{x.Port}, " : "") + "id " + id?.ToString()[..8];
            NoteRef(McpHostRules.JumpLabel, h.JumpHostId, JumpLabelOf(h.JumpHostId), Detail(h.JumpHostId), jump?.Id, JumpLabelOf(jump?.Id), Detail(jump?.Id));
            h.JumpHostId = jump?.Id;
        }
        if (Has(a, "rdp_gateway"))
        {
            var raw = McpArgs.Text(a, "rdp_gateway");
            if (McpHelpers.HasInvisibleChars(raw.Trim())) throw new McpToolException($"rdp_gateway 에 보이지 않는 제어 문자·양방향 문자가 있습니다: {McpHelpers.VisibleControlChars(raw)}");
            var gw = McpHostRules.NormalizeGateway(raw, out var err);
            if (err != null) throw new McpToolException(err);
            if (gw != null && h.Protocol != Protocol.Rdp) throw new McpToolException("rdp_gateway 는 RDP 호스트에만 지정할 수 있습니다.");
            Note(McpHostRules.GatewayLabel, h.RdpGateway ?? (object)McpFixed.None, gw ?? (object)McpFixed.None);
            h.RdpGateway = gw;
        }
        // 저장된 비밀번호 · 키 파일 경로는 지우기만 (넣기는 불가). 값·경로는 승인 창·결과·감사 로그에 넣지 않는다.
        // 편집 창과 같게 SSH 가 아닌 프로토콜로 바꾸면 키 파일 경로도 지운다 (남아 있으면 기본 Vault 계정이 쓰이지 않음 — ResolveVault)
        var clearKey = McpArgs.Flag(a, "clear_key_path");
        if (McpArgs.Flag(a, "clear_password") && !string.IsNullOrEmpty(h.ProtectedPassword))
        {
            Note(McpHostParity.PasswordLabel, McpFixed.Present, McpFixed.Cleared);
            h.ProtectedPassword = null;
        }
        if ((clearKey || protocolChanged && h.Protocol != Protocol.Ssh) && !string.IsNullOrWhiteSpace(h.KeyPath))
        {
            Note(McpHostParity.KeyPathLabel, McpFixed.Present, McpFixed.Cleared);
            h.KeyPath = null;
        }
        if (McpArgs.Flag(a, "clear_prompt_answers") && h.PromptAnswers is { Count: > 0 } answers)
        {
            // 답 내용(OTP 방식 선택 등)은 승인 창·결과·감사 로그에 넣지 않고 개수만
            Note(McpHostRules.AnswersLabel, McpFixed.Count(answers.Count), McpFixed.Cleared);
            h.PromptAnswers = null;
        }
        return changes;
    }

    /// <summary>점프 서버 표시 이름 (결과·감사 로그용). 목록에 없으면 "(삭제된 호스트)"</summary>
    private string JumpName(Guid? id) => JumpLabelOf(id).ToString()!;

    /// <summary>점프 서버 표시 — 고정 값(없음 · 삭제된 호스트)은 승인 창에서 번역되게 McpFixed 로</summary>
    private object JumpLabelOf(Guid? id) =>
        id is not { } j ? McpFixed.None
        : _hosts.FirstOrDefault(x => x.Id == j) is { } x ? $"{TextSanitizer.OneLine(x.DisplayName)} ({TextSanitizer.OneLine(x.Address)})"
        : new McpFixed("(삭제된 호스트)", L.T("(삭제된 호스트)"));

    /// <summary>호스트 요약 한 줄. ui = 승인 창용 (화면 언어), 아니면 감사 로그·결과용 한국어. 이름 등 외부 값은 한 줄로 정리한다</summary>
    private string HostSummary(HostEntry h, bool ui = false)
    {
        static string V(string? s) => string.IsNullOrEmpty(s) ? "-" : TextSanitizer.OneLine(s);
        var name = V(h.Label);
        var group = V(GroupLabel(h));
        var user = V(h.Username);
        var vault = VaultStore.Get(h.VaultId) is { } v ? TextSanitizer.OneLine(v.Name) : ui ? L.T("없음") : "없음";
        var parts = new List<string>
        {
            $"{h.ProtocolText} {V(h.Address)}:{h.Port}" + (!h.HasPublicIp ? ""
                : ui ? " (" + L.F("공인 {0}", V(h.PublicIp)) + (h.UsePublicIp ? ", " + L.T("공인으로 접속") : "") + ")"
                : $" (공인 {V(h.PublicIp)}{(h.UsePublicIp ? ", 공인으로 접속" : "")})"),
            ui ? L.F("이름 {0}", name) : $"이름 {name}",
            ui ? L.F("그룹 {0}", group) : $"그룹 {group}",
            ui ? L.F("사용자 {0}", user) : $"사용자 {user}",
            $"Vault {vault}",
        };
        if (h.TagsText.Length > 0) parts.Add(ui ? L.F("태그 {0}", V(h.TagsText)) : $"태그 {V(h.TagsText)}");
        if (h.JumpHostId != null)
        {
            var jump = JumpLabelOf(h.JumpHostId);
            parts.Add(ui ? L.F("점프 서버 {0}", jump is McpFixed f ? f.Ui : jump) : $"점프 서버 {jump}");
        }
        if (McpHostRules.ForwardsSummary(h.PortForwards, ui: ui) is { } fwd) parts.Add($"{(ui ? L.T("포트 포워딩") : McpHostRules.ForwardsLabel)} {fwd}");
        if (h.RdpGateway != null) parts.Add(ui ? L.F("RD 게이트웨이 {0}", V(h.RdpGateway)) : $"RD 게이트웨이 {V(h.RdpGateway)}");
        if (h.RdpDisableNla) parts.Add(ui ? L.T("NLA 끔") : "NLA 끔");
        if (h.Favorite) parts.Add(ui ? L.T("즐겨찾기") : "즐겨찾기");
        return string.Join(" · ", parts);
    }
}
