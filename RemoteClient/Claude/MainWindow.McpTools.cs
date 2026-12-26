using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace Nubis;

/// <summary>
/// Claude 패널 MCP 도구 (2차): Vault 목록, 호스트 추가·수정·삭제, 접속 진단, 출력 기다리기, SFTP, 클라우드 동기화.
/// 보안 원칙:
/// - 호스트 추가·수정·삭제는 항상 승인 (주소를 바꾸고 Vault 계정을 붙여 open_session 하면 계정이 다른 서버로 갈 수 있음)
/// - Claude 는 비밀번호를 넣거나 읽지 못한다 (Vault 계정 연결만)
/// - 원격 파일 읽기는 run_command 와 같은 규칙(승인, 설정 시 읽기 전용 자동 승인), 파일 전송은 항상 승인
/// </summary>
public partial class MainWindow
{
    // =================== MCP 도구 ===================

    /// <summary>UI 스레드에서 실행하고 결과 반환 (MCP 요청은 백그라운드 스레드에서 들어옴)</summary>
    private Task<T> OnUiAsync<T>(Func<Task<T>> f) => Dispatcher.InvokeAsync(f).Task.Unwrap();
    private Task<T> OnUi<T>(Func<T> f) => Dispatcher.InvokeAsync(f).Task;

    private static string Arg(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // 숫자 인자는 숫자 문자열("10")도 받고, 잘못된 값이면 예외 없이 null (McpHelpers.NumberArg)
    private static int? IntArg(JsonElement a, string name) =>
        McpHelpers.NumberArg(a, name) is { } d ? (int)Math.Clamp(d, int.MinValue, int.MaxValue) : null;

    private static double? NumArg(JsonElement a, string name) => McpHelpers.NumberArg(a, name);

    private static bool? BoolArg(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;

    private static List<string> ListArg(JsonElement a, string name)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out var v)) return new();
        if (v.ValueKind == JsonValueKind.String) return new() { v.GetString() ?? "" };
        // 문자열이 아닌 항목(숫자·객체)은 GetString 이 예외를 던져 도구 전체가 "실행 중 오류" 로 끝나므로 건너뛴다
        return v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
            : new();
    }

    private string GroupLabel(HostEntry h)
    {
        if (h.CloudProfileId is { } id && _profiles.FirstOrDefault(p => p.Id == id) is { } p) return $"[{p.ProviderText}] {p.GroupName}";
        return string.IsNullOrWhiteSpace(h.Group) ? "Hosts" : h.Group;
    }

    /// <summary>
    /// list_hosts 한 줄. 이름·그룹·용도·OS 는 클라우드 태그 등 외부 값이라 한 줄로 정리한다 (줄바꿈으로 가짜 호스트 줄·지시문을 끼우지 못하게)
    /// </summary>
    private string HostLine(HostEntry h) =>
        $"{h.Id.ToString()[..8]} | {One(h.DisplayName)} | {One(GroupLabel(h))} | {h.ProtocolText.ToLowerInvariant()} {One(h.PrimaryAddress)}:{h.Port}" +
        (h.HasPublicIp ? $" (공인 {One(h.PublicIp)}{(h.UsePublicIp ? ", 기본 접속" : "")})" : "") +
        $" | {(h.IsCloud ? One(h.CloudState) : "-")} | {One(h.Purpose)} | {One(h.Os)}" +
        // 접속해 알아낸 배포판 (있을 때만, OS 칸 뒤 [ ] — os-release ID·ID_LIKE 소문자 낱말)
        (string.IsNullOrWhiteSpace(h.OsDistro) ? "" : $" [{One(h.OsDistro)}]") +
        // 있을 때만 붙인다 (대부분의 호스트는 줄 길이 그대로)
        (h.Favorite ? " | ★즐겨찾기" : "") +
        (h.JumpHostId != null ? $" | 점프 {JumpName(h.JumpHostId)}" : "") +
        (h.RdpGateway != null ? $" | 게이트웨이 {One(h.RdpGateway)}" : "") +
        (h.TagsText.Length > 0 ? $" | 태그 {One(h.TagsText)}" : "") +
        // 실제로 쓰이는 Vault 계정과 출처 (직접/프로필 기본/설정 기본, HostEntry.ResolveVault)
        McpHostParity.AccountSuffix(h, h.CloudProfileId is { } pid ? _profiles.FirstOrDefault(p => p.Id == pid) : null);

    private static string One(string? s) => TextSanitizer.OneLine(s);

    /// <summary>
    /// 호스트 지정 해석: "group:이름"(그룹·클라우드 프로필 전체), ID(앞 8자리 가능), 정확한 이름, IP, 그다음 부분 일치.
    /// </summary>
    private List<HostEntry> ResolveHosts(string spec)
    {
        spec = spec.Trim();
        if (spec.Length == 0) return new();

        if (spec.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
        {
            var g = spec[6..].Trim();
            // "[AWS] IM" 처럼 정확히 쓴 그룹이 있으면 그것만, 없을 때만 "IM" 으로 끝나는 그룹(여러 클라우드 가능)
            var exactGroup = _hosts.Where(h => GroupLabel(h).Equals(g, StringComparison.OrdinalIgnoreCase)).ToList();
            return exactGroup.Count > 0 ? exactGroup
                : _hosts.Where(h => GroupLabel(h).EndsWith("] " + g, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var exact = _hosts.Where(h =>
            h.Id.ToString().StartsWith(spec, StringComparison.OrdinalIgnoreCase) && spec.Length >= 8 ||
            h.DisplayName.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
            h.Address.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
            spec.Equals(h.PrivateIp, StringComparison.OrdinalIgnoreCase) ||
            spec.Equals(h.PublicIp, StringComparison.OrdinalIgnoreCase) ||
            spec.Equals(h.CloudInstanceId, StringComparison.OrdinalIgnoreCase)).ToList();
        // IP 로 지정하면 주소가 일치하는 호스트를 우선한다 — 클라우드 계정 사용자가 인스턴스 이름을 다른 서버의 IP 로 지어
        // 두 호스트가 모두 "정확히 일치" 가 되는 것을 막는다 (이름은 공격자가 정할 수 있고 주소는 클라우드가 정한다)
        if (exact.Count > 1 && System.Net.IPAddress.TryParse(spec, out _))
        {
            var byAddress = exact.Where(h => h.Address.Equals(spec, StringComparison.OrdinalIgnoreCase) ||
                                             spec.Equals(h.PrivateIp, StringComparison.OrdinalIgnoreCase) ||
                                             spec.Equals(h.PublicIp, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byAddress.Count > 0) return byAddress;
        }
        if (exact.Count > 0) return exact;

        return _hosts.Where(h => h.DisplayName.Contains(spec, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private SessionTab? FindSession(JsonElement a)
    {
        var id = IntArg(a, "session_id");
        return id == null ? _tabs.FirstOrDefault(t => t.IsSelected) : _tabs.FirstOrDefault(t => t.Id == id);
    }

    private static object Schema(object properties, params string[] required) =>
        new { type = "object", properties, required };

    private IEnumerable<McpTool> BuildTools()
    {
        foreach (var t in HostQueryTools()) yield return t;

        yield return new McpTool("list_sessions",
            "앱에 열려 있는 세션 탭 목록. active=현재 사용자가 보고 있는 탭.",
            Schema(new { }),
            _ => OnUi(() =>
            {
                if (_tabs.Count == 0) return "열린 세션이 없습니다.";
                var sb = new StringBuilder("session_id | 제목 | 종류 | 호스트 | 상태 | active\n");
                foreach (var t in _tabs)
                    sb.AppendLine($"{t.Id} | {McpHelpers.OneLine(t.Title)} | {(t.K8sClusterId != null ? (t.K8sPod ? "k8s-pod" : "k8s-cluster") : t.Protocol.ToString().ToLowerInvariant())} | " +
                                  $"{(SessionEndpointText(t) is { } ep ? ep : t.K8sClusterId is { } cid ? "k8s:" + McpHelpers.OneLine(K8sStore.Get(cid)?.Name ?? "?") : "local")} | {t.Status} | {(t.IsSelected ? "active" : "")}");
                return sb.ToString();
            }));

        yield return new McpTool("open_session",
            "호스트에 SSH 또는 RDP 세션 탭을 열고 앱 화면에 표시한다. host 는 이름, IP, id 중 하나. 이름이 여러 개 일치하면 후보를 돌려준다. " +
            "바로 send_to_terminal 을 쓸 거면 wait_connected_sec 로 연결이 끝날 때까지 기다린다 (연결 중인 탭에는 입력할 수 없음). " +
            "등록하지 않은 서버는 host 대신 target_address(+ protocol · port · username)로 빠른 연결한다 (화면 검색창의 빠른 접속과 같음, 목록에 저장하지 않음). " +
            "빠른 연결은 설정의 기본 Vault 계정이 쓰일 수 있어 항상 사용자 승인을 받는다. host 와 target_address 중 하나만 지정.",
            Schema(new
            {
                host = new { type = "string", description = "등록된 호스트 이름, IP 또는 id" },
                address = new { type = "string", @enum = new[] { "default", "private", "public" }, description = "등록된 호스트(host)의 접속 주소: 호스트 설정(기본) / 사설 IP / 공인 IP(EIP). 빠른 연결에는 쓰지 않음" },
                target_address = new { type = "string", description = "빠른 연결: 등록하지 않은 서버의 IP 또는 호스트명 (포트·사용자명은 따로)" },
                protocol = new { type = "string", @enum = new[] { "ssh", "rdp" }, description = "빠른 연결 프로토콜 (기본 ssh)" },
                port = new { type = "integer", description = "빠른 연결 포트 (생략 시 설정의 기본 포트)" },
                username = new { type = "string", description = "빠른 연결 사용자명 (생략 시 설정의 기본 Vault 계정이 있으면 그 계정, 없으면 접속할 때 묻는다)" },
                wait_connected_sec = new { type = "number", description = "연결 완료(또는 실패)까지 기다릴 최대 초 (기본 0 = 기다리지 않음, 최대 60)" },
            }),
            a => OnUiAsync(async () =>
            {
                var ct = McpRequest.Token;
                var waitConnected = Math.Clamp(NumArg(a, "wait_connected_sec") ?? 0, 0, 60);
                if (Has(a, "target_address"))
                {
                    var quick = await OpenQuickSessionAsync(a);
                    var h = quick.Host!;
                    return await AfterOpenSessionAsync(quick,
                        $"빠른 연결 세션을 열었습니다: session_id={quick.Id}, {McpHostParity.QuickTargetLabel(h)} (목록에 등록하지 않음).", waitConnected, ct);
                }
                if (Has(a, "protocol") || Has(a, "port") || Has(a, "username"))
                    throw new McpToolException("protocol · port · username 은 빠른 연결(target_address)에만 씁니다. 등록된 호스트를 바꾸려면 update_host 를 쓰세요.");
                var spec = Arg(a, "host");
                if (spec.Trim().Length == 0) throw new McpToolException("host(등록된 호스트) 또는 target_address(빠른 연결)가 필요합니다.");
                var found = ResolveHosts(spec);
                if (found.Count == 0) throw new McpToolException($"'{spec}' 와 일치하는 호스트가 없습니다. list_hosts 로 검색하세요.");
                if (found.Count > 1)
                    throw new McpToolException($"'{spec}' 와 일치하는 호스트가 {found.Count}개입니다. 하나를 id 로 지정하세요.\n" +
                                               string.Join("\n", found.Take(15).Select(HostLine)));
                var mode = Arg(a, "address");
                if (mode == "public" && !found[0].HasPublicIp) throw new McpToolException($"'{found[0].DisplayName}' 에는 공인 IP 가 없습니다.");
                // 새 탭이 선택되며 진행 중인 RDP 입력을 끊지 않게 — 기다린 뒤 잠금 안에서 다시 확인하고 연다
                var tab = await UnderRdpInputSectionAsync(() =>
                {
                    if (!_hosts.Contains(found[0])) throw new McpToolException($"'{found[0].DisplayName}' 이 기다리는 사이 목록에서 지워졌습니다.");
                    if (mode == "public" && !found[0].HasPublicIp) throw new McpToolException($"'{found[0].DisplayName}' 의 공인 IP 가 기다리는 사이 없어졌습니다.");
                    try { return ConnectCore(found[0], mode switch { "public" => true, "private" => false, _ => null }); }
                    catch (Exception ex) when (ex is not McpToolException)
                    {
                        AuditLog.Write("open_session", new[] { $"{McpHelpers.VisibleControlChars(found[0].DisplayName)}  ({found[0].ProtocolText} {found[0].Address}:{found[0].Port})" },
                            "(탭 열기)", "실패: " + ex.GetType().Name);
                        throw new McpToolException($"탭을 열지 못했습니다: {ex.Message}");
                    }
                });
                // 승인 없이 접속(저장된 계정으로 로그인)하는 동작이라 감사 로그에는 남긴다 — 어떤 서버에 언제 Claude 가 탭을 열었는지 추적용
                AuditLog.Write("open_session",
                    new[] { $"{McpHelpers.VisibleControlChars(found[0].DisplayName)}  ({found[0].ProtocolText} {tab.Host?.Address ?? found[0].Address}:{tab.Host?.Port ?? found[0].Port})" },
                    $"(탭 열기: session {tab.Id}{(mode is "public" or "private" ? $", {mode} 주소" : "")})", "실행");
                return await AfterOpenSessionAsync(tab,
                    $"세션을 열었습니다: session_id={tab.Id}, {found[0].DisplayName} ({found[0].ProtocolText} {found[0].Address}:{found[0].Port}).", waitConnected, ct);
            }));

        foreach (var t in TerminalReadTools()) yield return t;

        yield return new McpTool("close_session",
            "세션 탭을 닫는다 (SSH/RDP 연결 종료, 로컬 터미널 종료). Claude 가 연 탭을 정리할 때 사용. " +
            "연결 중인 탭, 또는 SFTP 로 편집 중인 파일이 있는 탭(끊긴 탭 포함)은 닫으면 실행 중인 프로그램이 끝나거나 이후 저장분이 올라가지 않아 앱이 사용자 승인을 받는다 (그 밖의 끊긴 탭은 바로 닫음).",
            Schema(new { session_id = new { type = "integer" } }, "session_id"),
            a => OnUiAsync(async () =>
            {
                var tab = FindSession(a) ?? throw new McpToolException("세션을 찾을 수 없습니다. list_sessions 로 확인하세요.");
                var title = tab.Title;
                var target = SessionAuditTarget(tab);
                // 연결된 탭을 닫으면 SSH 는 원격 포그라운드 프로세스에 SIGHUP, 로컬은 프로세스 종료 — 항상 승인 (사용자의 탭 닫기 확인 설정과 무관).
                // SFTP 로 편집 중인 파일이 있으면 끊긴 탭이어도 승인 (닫은 뒤 편집기에서 저장한 내용은 올라가지 않음 — close_sessions 와 같은 기준)
                var live = tab.Status != SessionStatus.Disconnected;
                var editing = SftpEditingCount(tab);
                var command = editing > 0 ? $"(탭 닫기 · 편집 중 파일 {editing}개)" : "(탭 닫기)";
                var ask = live || editing > 0;
                if (ask)
                {
                    var desc = (live ? L.T("연결을 끊고 탭을 닫습니다. 터미널에서 실행 중인 프로그램은 종료될 수 있습니다.") : L.T("끊긴 탭을 닫습니다.")) +
                               (editing > 0 ? "\n" + L.F("SFTP 로 편집 중인 파일 {0}개는 닫은 뒤 저장해도 서버에 올라가지 않습니다.", editing) : "");
                    if (!await AskApprovalAsync("close_session", L.T("Claude 가 세션 탭 닫기를 요청합니다"), desc, new[] { SessionTargetForUser(tab) },
                            editing > 0 ? L.F("(탭 닫기 · 편집 중 파일 {0}개)", editing) : L.T("(탭 닫기)")))
                    {
                        AuditLog.Write("close_session", new[] { target }, command, "거부");
                        throw new McpToolException("사용자가 탭 닫기를 거부했습니다.");
                    }
                }
                if (!_tabs.Contains(tab))
                {
                    if (ask) AuditLog.Write("close_session", new[] { target }, command, "승인 후 취소 (대기 중 탭 닫힘)");
                    return $"session {tab.Id} ({title}) 은 이미 닫혀 있습니다.";
                }
                // 끊긴 탭으로 승인받았는데 기다리는 동안 다시 연결됐으면 닫지 않는다 (사용자가 본 것과 다름)
                if (!live && tab.Status != SessionStatus.Disconnected)
                {
                    AuditLog.Write("close_session", new[] { target }, command, ask ? "승인 후 취소 (대기 중 다시 연결됨)" : "취소 (다시 연결됨)");
                    throw new McpToolException($"session {tab.Id} 이 그사이 다시 연결돼 닫지 않았습니다. 다시 요청하면 연결된 탭으로 승인을 받습니다.");
                }
                CloseTab(tab);
                AuditLog.Write("close_session", new[] { target }, command, ask ? "승인·실행" : "실행(끊긴 탭)");
                return $"session {tab.Id} ({title}) 을 닫았습니다." + (editing > 0 ? $" SFTP 로 편집 중이던 파일 {editing}개는 더 이상 자동 업로드되지 않습니다." : "");
            }));

        yield return new McpTool("diagnostics",
            "Nubis 자체 상태 진단: 메모리(전체 GC 후 관리 힙), 프로세스 핸들·스레드 수, 열린 세션 수. 성능·누수 점검용.",
            Schema(new { }),
            async _ =>
            {
                await Task.Run(() =>
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                });
                return await OnUi(() =>
                {
                    using var p = System.Diagnostics.Process.GetCurrentProcess();
                    p.Refresh();
                    return $"managed_heap_mb={GC.GetTotalMemory(false) / 1048576.0:0.0} private_mb={p.PrivateMemorySize64 / 1048576.0:0.0} " +
                           $"working_set_mb={p.WorkingSet64 / 1048576.0:0.0} handles={p.HandleCount} threads={p.Threads.Count} " +
                           $"gdi={GetGuiResources(p.Handle, 0)} user={GetGuiResources(p.Handle, 1)} " +
                           $"sessions={_tabs.Count} ssh={_tabs.Count(t => t.Protocol == Protocol.Ssh)} rdp={_tabs.Count(t => t.Protocol == Protocol.Rdp)} " +
                           $"local={_tabs.Count(t => t.Protocol == Protocol.Local)} hosts={_hosts.Count}";
                });
            });

        foreach (var t in ExtraTools()) yield return t;
        foreach (var t in SetupTools()) yield return t;
        // 이 PC 의 클라우드·온프레미스 출처 찾기 · 클라우드 프로필 추가/로그인 · 호스트 가져오기
        foreach (var t in CloudDiscoveryTools()) yield return t;
        foreach (var t in ImportTools()) yield return t;
        // UI 에서 손으로 하는 동작을 Claude 도 (각 파일이 자기 도구를 정의)
        foreach (var t in HostMoreTools()) yield return t;
        foreach (var t in SessionTools()) yield return t;
        foreach (var t in SftpWriteTools()) yield return t;
        foreach (var t in CloudProfileTools()) yield return t;
        foreach (var t in VaultTools()) yield return t;
        foreach (var t in K8sTools()) yield return t;
        // SSH 탭의 로컬 포트 포워딩 (MainWindow.McpPortForward.cs)
        foreach (var t in PortForwardTools()) yield return t;

        yield return new McpTool("get_settings",
            "Nubis 앱 설정(터미널 테마·글꼴·구문 강조·기본 포트·보안 옵션)의 현재 값과 바꿀 수 있는 값 범위를 보여준다.",
            Schema(new { }),
            _ => OnUi(() => SettingsCatalog.Describe(SettingsStore.Current)));

        yield return new McpTool("update_settings",
            "Nubis 앱 설정을 바꾼다. changes 에 {\"키\": 값} 형식 (키는 get_settings 참고, 여러 개 한 번에 가능). " +
            "화면 설정은 바로 적용되고, 보안 설정(RdpCertWarning, SshHostKeyPrompt, ConfirmMultilinePaste, AutoApproveReadOnly)은 사용자 승인 창을 거친다. " +
            "AutoApproveReadOnly 는 끄기만 가능하다. 값이 하나라도 잘못되면 아무것도 바꾸지 않는다. " +
            "기본 포트(DefaultSshPort/DefaultRdpPort)를 바꾸면 포트를 따로 지정하지 않은 클라우드 프로필의 호스트 중 이전 기본 포트를 쓰던 것도 함께 바뀌며(승인), " +
            "move_cloud_hosts=false 면 기본 포트만 바꾸고 그 호스트들의 포트는 그대로 둔다 (설정 화면의 '기본 포트만 바꾸기').",
            Schema(new
            {
                changes = new { type = "object", description = "예: {\"TerminalTheme\": \"dracula\", \"FontSize\": 15}", additionalProperties = true },
                move_cloud_hosts = new { type = "boolean", description = "기본 포트 변경 때 이전 기본 포트를 쓰던 클라우드 호스트의 포트도 함께 바꿀지 (기본 true)" },
            }, "changes"),
            a => OnUiAsync(() => UpdateSettingsFromClaude(a)));

        yield return new McpTool("capture_screen",
            "세션 탭 화면을 캡처해 이미지로 반환한다. RDP(Windows 원격 데스크톱) 화면을 볼 때 사용 — 에러 창, 설치 화면, 서비스 관리자 등. " +
            "SSH 터미널 내용은 read_terminal 이 더 정확하다. session_id 생략 시 현재 탭. 대상 탭이 가려져 있으면 그 탭으로 전환한 뒤 캡처한다.",
            Schema(new
            {
                session_id = new { type = "integer" },
                max_width = new { type = "integer", description = "이미지 최대 가로 픽셀 (기본 1600, 작을수록 토큰 절약)" },
            }),
            a => OnUiAsync(async () => (object)await CaptureSessionAsync(FindSession(a), IntArg(a, "max_width") ?? 1600)));

        // RDP 화면 조작 (클릭·끌기·스크롤·키 조합·글자 입력 — MainWindow.McpRdpInput.cs)
        foreach (var t in RdpInputTools()) yield return t;

        yield return new McpTool("run_command",
            "여러 서버에 같은 명령을 병렬 실행하고 서버별 출력·종료 코드를 반환한다. " +
            "리눅스(SSH 호스트)는 SSH 로 셸 명령을, Windows(RDP 호스트)는 WinRM(5986 HTTPS 우선, 실패 시 사설 주소일 때만 5985 HTTP)으로 PowerShell(기본) 또는 cmd 명령을 실행한다. " +
            "리눅스와 Windows 는 명령 문법이 다르므로 섞지 말고 OS 별로 나눠 호출할 것 (list_hosts 의 프로토콜 ssh/rdp 로 구분). " +
            "targets 항목은 호스트 이름·IP·id 또는 'group:그룹이름'(그룹 전체). 중지된 서버는 제외된다. " +
            "실행 전에 앱이 사용자 승인 창을 띄우며, 거부되면 실행하지 않는다. " +
            "OS 가 Windows 로 보이거나 아직 모르는 SSH 호스트(Windows OpenSSH 일 수 있음 — 한 번 접속하면 서버 배너로 판별해 기억)는 읽기 전용 명령이어도 승인을 받는다. " +
            "SSH 호스트의 탭이 앱에 열려 연결돼 있으면 새로 접속하지 않고 그 탭의 로그인된 연결로 실행한다 — OTP·Push 를 요구하는 서버는 먼저 open_session 으로 탭을 열어 사용자가 인증을 마치게 한 뒤 run_command 를 쓸 것. 비대화형이므로 sudo 비밀번호 입력·확인 프롬프트 등 대화형 명령은 쓰지 말 것.",
            Schema(new
            {
                targets = new { type = "array", items = new { type = "string" }, description = "대상 호스트 목록" },
                command = new { type = "string", description = "실행할 명령 (리눅스: sh, Windows: PowerShell 또는 cmd)" },
                windows_shell = new { type = "string", @enum = new[] { "powershell", "cmd" }, description = "Windows 대상 명령 해석기 (기본 powershell)" },
                timeout_sec = new { type = "integer", description = "서버당 제한 시간 (기본 60초)" },
            }, "targets", "command"),
            RunCommandAsync);

        yield return SendToTerminalTool();
    }

    // =================== 설정 변경 (update_settings) ===================

    private async Task<string> UpdateSettingsFromClaude(JsonElement a)
    {
        var changesArg = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("changes", out var c) ? c : default;
        List<SettingsCatalog.Change> plan;
        try { plan = SettingsCatalog.Plan(SettingsStore.Current, changesArg); }
        catch (ArgumentException ex) { throw new McpToolException(ex.Message); }
        if (plan.Count == 0) return "이미 요청한 값과 같아 바뀐 설정이 없습니다.";

        var lines = plan.Select(p => p.Text).ToList();
        var command = string.Join("\n", lines);
        // 기본 포트는 클라우드 호스트 포트도 함께 바꾸는 경로로, 나머지는 한 번에 저장
        var ports = plan.Where(p => SettingsCatalog.PortKeys.Contains(p.Def.Key)).ToList();
        int Port(string key, Protocol proto) => ports.FirstOrDefault(p => p.Def.Key == key)?.New as int? ?? HostEntry.PreferredPort(proto);
        var (newSsh, newRdp) = (Port(nameof(AppSettings.DefaultSshPort), Protocol.Ssh), Port(nameof(AppSettings.DefaultRdpPort), Protocol.Rdp));
        // 기본 포트 변경이 클라우드 호스트 포트를 한꺼번에 바꾸면(다음 접속이 다른 포트로 감) 보안 설정처럼 승인을 받는다
        // move_cloud_hosts=false 면 설정 화면의 "기본 포트만 바꾸기" 와 같게 클라우드 호스트 포트는 그대로 둔다
        var moveCloudHosts = BoolArg(a, "move_cloud_hosts") ?? true;
        var affected = ports.Count > 0 ? CountDefaultPortMoves(newSsh, newRdp) : 0;
        var portMoves = McpHostParity.PortMoves(moveCloudHosts, affected);
        if (affected > 0)
            command += moveCloudHosts ? $"\n(클라우드 호스트 {affected}개의 포트도 함께 바꿈)" : $"\n(클라우드 호스트 {affected}개의 포트는 그대로 — 기본 포트만)";
        var security = plan.Any(p => p.Def.Security);
        if (security || portMoves > 0)
        {
            // 승인 창은 사용자 화면이므로 번역한다 (감사 로그는 한국어 원문)
            var shown = string.Join("\n", plan.Select(p => L.IsEnglish ? p.NeutralText : p.Text));
            var desc = security
                ? L.T("아래 Nubis 설정을 바꿉니다. 보안에 영향을 주는 항목이 포함되어 있습니다.")
                : L.T("아래 Nubis 설정을 바꿉니다.");
            if (portMoves > 0) desc += "\n" + L.F("포트를 따로 지정하지 않은 클라우드 호스트 {0}개의 접속 포트도 함께 바뀝니다.", portMoves);
            else if (affected > 0) desc += "\n" + L.F("포트를 따로 지정하지 않은 클라우드 호스트 {0}개는 지금 포트를 그대로 씁니다 (기본 포트만 바꿈).", affected);
            if (!await AskApprovalAsync("update_settings",
                    security ? L.T("Claude 가 보안 설정 변경을 요청합니다") : L.T("Claude 가 설정 변경을 요청합니다"),
                    desc, new[] { L.T("Nubis 설정") }, shown))
            {
                AuditLog.Write("update_settings", new[] { "Nubis 설정" }, command, "거부");
                throw new McpToolException("사용자가 설정 변경을 거부했습니다.");
            }
            // 승인을 기다리는 동안 동기화 등으로 함께 바뀔 호스트가 늘었으면 사용자가 본 수와 달라지므로 반영하지 않는다
            if (moveCloudHosts && ports.Count > 0 && CountDefaultPortMoves(newSsh, newRdp) > portMoves)
            {
                AuditLog.Write("update_settings", new[] { "Nubis 설정" }, command, "승인 후 취소 (대기 중 포트가 바뀔 클라우드 호스트가 늘어남)");
                throw new McpToolException("승인을 기다리는 동안 포트가 함께 바뀔 클라우드 호스트가 늘어나 바꾸지 않았습니다. 다시 요청하세요.");
            }
        }

        var others = plan.Except(ports).ToList();
        if (others.Count > 0 && !ApplySettingsChanges(others))
        {
            // settings.json 에 쓰지 못함 — 메모리 값은 되돌렸다. 바뀐 것처럼 성공·변경으로 알리거나 기록하지 않는다
            var reason = SettingsStore.LastWriteError ?? "알 수 없음";
            AuditLog.Write("update_settings", new[] { "Nubis 설정" }, command, "실패: 저장하지 못함 (" + reason + ")");
            throw new McpToolException($"settings.json 에 저장하지 못해 설정을 바꾸지 않았습니다: {reason}");
        }
        var note = "";
        var hostsSaved = true;
        if (ports.Count > 0)
        {
            if (!ApplyDefaultPorts(newSsh, newRdp, moveCloudHosts, out var moved, out hostsSaved))
            {
                // settings.json 에 쓰지 못함 — 기본 포트 값은 되돌렸고 클라우드 호스트 포트는 건드리지 않았다. 바꾼 것처럼 알리거나 기록하지 않는다
                var portReason = SettingsStore.LastWriteError ?? "알 수 없음";
                AuditLog.Write("update_settings", new[] { "Nubis 설정" }, command, "실패: 기본 포트를 저장하지 못함 (" + portReason + ")");
                throw new McpToolException($"settings.json 에 저장하지 못해 기본 포트를 바꾸지 않았습니다 (클라우드 호스트 포트도 그대로): {portReason}"
                    + (others.Count > 0 ? "\n포트가 아닌 다른 설정은 이미 바뀌었습니다." : ""));
            }
            if (moved > 0) note = $"\n클라우드 호스트 {moved}개의 포트도 새 기본 포트로 바꿨습니다.";
            else if (!moveCloudHosts && affected > 0) note = $"\n클라우드 호스트 {affected}개의 포트는 그대로 두었습니다 (기본 포트만 바꿈).";
        }
        if (SettingsPage.Visibility == Visibility.Visible) RefreshSettingsPage();
        AfterClaudeSettingsChange(plan);   // 최근 접속 표시 · 클라우드 자동 동기화 타이머 (MainWindow.McpVault.cs)
        AuditLog.Write("update_settings", new[] { "Nubis 설정" }, command, (security || portMoves > 0 ? "승인·변경" : "변경") + McpSaveNote.Audit(hostsSaved));
        if (plan.Any(p => p.Def.Key == nameof(AppSettings.TerminalGpu))) note += "\nGPU 가속은 앱을 다시 시작해야 적용됩니다.";
        return "설정을 바꿨습니다:\n" + command + note + McpSaveNote.Result(hostsSaved);
    }

    /// <summary>
    /// 설정 변경 목록을 한 번에 저장 (UI 독립 — Audit8Fix2Tests). 저장에 실패하면 false 이고 메모리 값은 변경 전(Old)으로 되돌린다 —
    /// 저장되지 않은 값이 이번 실행에만 적용돼 있으면 안 된다 (Claude 가 "바꿨다" 고 보고하고 재시작하면 원래대로 돌아가므로)
    /// </summary>
    internal static bool ApplySettingsChanges(IReadOnlyList<SettingsCatalog.Change> changes) =>
        SettingsStore.Update(
            s => { foreach (var c in changes) c.Def.Set(s, c.New); },
            revertOnFailure: s => { foreach (var c in changes) c.Def.Set(s, c.Old); });

    /// <summary>
    /// 기본 포트를 (ssh, rdp) 로 바꾸면 ApplyDefaultPorts 가 함께 바꿀 클라우드 호스트 수 (바꾸지 않고 세기만).
    /// 판단 기준은 ApplyDefaultPorts 와 같다: 프로필에 포트 지정이 없고, 이전 기본 포트를 쓰던 호스트.
    /// </summary>
    private int CountDefaultPortMoves(int ssh, int rdp)
    {
        // ApplyDefaultPorts 가 실제로 고르는 목록(CloudHostsOnDefaultPorts)을 그대로 세어 승인 창의 수와 바뀌는 수가 어긋나지 않게 한다
        var (oldSsh, oldRdp) = (HostEntry.PreferredPort(Protocol.Ssh), HostEntry.PreferredPort(Protocol.Rdp));
        return CloudHostsOnDefaultPorts(oldSsh, oldRdp, ssh != oldSsh, rdp != oldRdp).Count();
    }

    // =================== MCP 도구 (2차) ===================
    private IEnumerable<McpTool> ExtraTools()
    {
        // ---------- Vault ----------
        yield return new McpTool("list_vault",
            "Vault 계정 목록 (이름 · 사용자명 · 로그인 방식 · 직접 연결한 호스트 수 · 기본 계정으로 쓰는 호스트 수 · 설정의 SSH/RDP 기본 계정 여부 · 메모). " +
            "비밀번호·키 내용은 절대 포함하지 않는다. add_host / update_host 의 vault 인자에 이름을 넘겨 호스트에 연결한다.",
            Schema(new { }),
            _ => OnUi(() =>
            {
                var all = VaultStore.All();
                if (all.Count == 0) return "Vault 에 저장된 계정이 없습니다. 사용자에게 Nubis 의 Vault 메뉴에서 계정을 추가해 달라고 안내하세요.";
                var s = SettingsStore.Current;
                // 기본 계정(클라우드 프로필·설정)으로 쓰는 호스트 수 — 호스트마다 프로필 목록을 훑지 않게 사전으로
                var profiles = _profiles.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
                var viaDefault = _hosts.Select(h => h.ResolveVault(h.CloudProfileId is { } pid ? profiles.GetValueOrDefault(pid) : null))
                    .Where(r => r.id != null && r.source is "profile" or "default").GroupBy(r => r.id!.Value).ToDictionary(g => g.Key, g => g.Count());
                var sb = new StringBuilder("id | 이름 | 사용자명 | 로그인 방식 | 직접 연결 호스트 | 기본 계정으로 쓰는 호스트 | 설정 기본 | 메모\n");
                foreach (var v in all)
                {
                    var def = (s.DefaultSshVaultId == v.Id, s.DefaultRdpVaultId == v.Id) switch
                    {
                        (true, true) => "SSH, RDP",
                        (true, false) => "SSH",
                        (false, true) => "RDP",
                        _ => "-",
                    };
                    var note = string.IsNullOrWhiteSpace(v.Note) ? "-" : McpHelpers.VisibleControlChars(v.Note.Trim()).Replace("\n", " ");
                    sb.AppendLine($"{v.Id.ToString()[..8]} | {McpHelpers.VisibleControlChars(v.Name)} | {(v.Username.Length > 0 ? McpHelpers.VisibleControlChars(v.Username) : "-")} | {v.MethodsText}{(v.KeyType.Length > 0 ? $" ({v.KeyType})" : "")} | " +
                                  $"{_hosts.Count(h => h.VaultId == v.Id)} | {viaDefault.GetValueOrDefault(v.Id)} | {def} | {note}");
                }
                return sb.ToString();
            }));

        // ---------- 호스트 관리 ----------
        yield return new McpTool("add_host",
            "호스트(SSH/RDP 서버)를 새로 등록한다. 비밀번호는 넣을 수 없다 — 계정은 vault 로 Vault 계정을 연결하거나, 비워 두면 접속할 때 앱이 묻는다. " +
            "등록 전에 앱이 사용자 승인을 받는다.",
            Schema(new
            {
                address = new { type = "string", description = "IP 또는 호스트명" },
                protocol = new { type = "string", @enum = new[] { "ssh", "rdp" }, description = "기본 ssh" },
                label = new { type = "string", description = "호스트 이름 (목록에 보이는 표시 이름. 비우면 주소)" },
                tags = new { type = "object", additionalProperties = new { type = "string" }, description = "사용자 태그 {\"키\": \"값\"} — 키는 자유 (예: {\"용도\": \"웹\", \"env\": \"prod\"}). 목록 카드·검색·list_hosts 에 보인다. 키 40자·값 200자·30개까지" },
                group = new { type = "string" },
                port = new { type = "integer", description = "생략하면 설정의 기본 포트" },
                username = new { type = "string" },
                vault = new { type = "string", description = "Vault 계정 이름 또는 id" },
                public_ip = new { type = "string" },
                use_public_ip = new { type = "boolean" },
                favorite = new { type = "boolean", description = "즐겨찾기" },
                jump_host = new { type = "string", description = "SSH 만: 거쳐 갈 점프 서버(ProxyJump) — 목록의 다른 SSH 호스트 이름·id. 한 단계만 (점프 서버가 다시 점프를 거치면 불가)" },
                rdp_gateway = new { type = "string", description = "RDP 만: RD 게이트웨이 \"호스트\" 또는 \"호스트:포트\"" },
                rdp_disable_nla = new { type = "boolean", description = "RDP 만: NLA(CredSSP) 끄기 — Microsoft Entra ID(Azure AD) 가입 PC 에 같은 테넌트에 가입하지 않은 이 PC 에서 접속할 때 (사용자명 AzureAD\\사용자@도메인). 필요할 때만" },
            }, "address"),
            a => OnUiAsync(() => AddHostFromClaude(a)));

        yield return new McpTool("update_host",
            "등록된 호스트 1개의 설정을 바꾼다 (넘긴 항목만). host 는 이름·IP·id. 클라우드 동기화 호스트는 주소·공인 IP·그룹을 바꿀 수 없다 (프로토콜은 가능, 동기화가 유지). " +
            "비밀번호·키 파일 경로는 넣거나 바꿀 수 없고 clear_password · clear_key_path 로 지우기만 할 수 있다. 변경 전에 앱이 사용자 승인을 받는다 (즐겨찾기만 바꿀 때는 제외). " +
            "프로토콜을 바꾸면 다른 프로토콜 전용 값(SSH 점프 서버 · 키 파일 경로 / RDP 게이트웨이 · NLA)은 지워진다.",
            Schema(new
            {
                host = new { type = "string", description = "대상 호스트 (이름·IP·id, 정확히 1개여야 함)" },
                address = new { type = "string", description = "새 주소 (직접 등록한 호스트만)" },
                protocol = new { type = "string", @enum = new[] { "ssh", "rdp" } },
                label = new { type = "string", description = "호스트 이름 (목록에 보이는 표시 이름 — 용도가 아님)" },
                tags = new { type = "object", additionalProperties = new { type = "string" }, description = "사용자 태그 {\"키\": \"값\"} — 키는 자유 (예: {\"용도\": \"Rocky Linux 9.3\"}). 넘긴 키만 바꾸고, 값이 빈 문자열이면 그 태그를 지운다. 클라우드 호스트도 가능하며 동기화가 덮어쓰지 않는다" },
                replace_tags = new { type = "boolean", description = "true = tags 에 없는 기존 태그는 모두 지운다 (tags 없이 true 면 태그 전체 삭제)" },
                group = new { type = "string", description = "그룹 (직접 등록한 호스트만)" },
                port = new { type = "integer" },
                username = new { type = "string", description = "빈 문자열 = 지우기 (Vault 계정의 사용자명을 따름)" },
                vault = new { type = "string", description = "Vault 계정 이름 또는 id (list_vault). \"none\" = 연결 해제" },
                public_ip = new { type = "string", description = "빈 문자열 = 지우기" },
                use_public_ip = new { type = "boolean" },
                favorite = new { type = "boolean", description = "즐겨찾기. 이것만 바꾸면 승인 창 없이 반영된다 (감사 로그는 남음)" },
                jump_host = new { type = "string", description = "SSH 만: 점프 서버(ProxyJump) 호스트 이름·id. \"none\" = 해제. 자기 자신·다른 점프를 거치는 호스트는 불가 (한 단계만)" },
                rdp_gateway = new { type = "string", description = "RDP 만: RD 게이트웨이 \"호스트\" 또는 \"호스트:포트\". 빈 문자열 = 지우기 (직접 연결)" },
                rdp_disable_nla = new { type = "boolean", description = "RDP 만: NLA(CredSSP) 끄기(true)/켜기(false) — Entra ID(Azure AD) 가입 PC 에 AzureAD\\사용자@도메인 으로 접속할 때 필요할 수 있다. 끄면 접속 전 인증 없이 로그인 화면까지 연결된다" },
                clear_prompt_answers = new { type = "boolean", description = "true = 서버 인증 질문(OTP 방식 선택 등)에 기억해 둔 답을 모두 지운다. 답 내용은 보여주지 않는다" },
                clear_password = new { type = "boolean", description = "true = 호스트에 직접 저장된 비밀번호를 지운다 (되돌릴 수 없음, 넣기는 불가). 지우면 Vault·기본 계정이 있으면 그것으로, 없으면 접속할 때 묻는다" },
                clear_key_path = new { type = "boolean", description = "true = 호스트에 적은 SSH 키 파일 경로를 지운다 (파일 자체는 그대로, 넣기는 불가)" },
            }, "host"),
            a => OnUiAsync(() => UpdateHostFromClaude(a)));

        yield return new McpTool("delete_host",
            "호스트를 목록에서 지운다 (여러 개 가능, 'group:이름' 은 허용하지 않음). 클라우드 호스트는 클라우드 서버는 그대로 두고 다음 동기화에서도 숨긴다. " +
            "삭제 전에 앱이 사용자 승인을 받는다.",
            Schema(new { hosts = new { type = "array", items = new { type = "string" }, description = "이름·IP·id 목록" } }, "hosts"),
            a => OnUiAsync(() => DeleteHostsFromClaude(a)));

        // ---------- 접속 진단 ----------
        yield return new McpTool("test_connection",
            "등록된 호스트에 접속이 안 될 때 원인을 찾는다: 주소별(사설 → 공인) DNS 조회, TCP 포트 연결(SSH 는 서버 배너까지), RDP 호스트는 WinRM(5986/5985)도 확인. " +
            "로그인은 하지 않으며 서버를 바꾸지 않는다. ports 로 확인할 포트를 직접 지정할 수 있다(최대 10개).",
            Schema(new
            {
                host = new { type = "string", description = "호스트 이름·IP·id" },
                ports = new { type = "array", items = new { type = "integer" }, description = "확인할 포트 (생략 시 프로토콜 기본)" },
                timeout_sec = new { type = "integer", description = "포트당 제한 시간 (기본 4초)" },
            }, "host"),
            TestConnectionAsync);

        // ---------- 출력 기다리기 ----------
        yield return WaitForOutputTool();

        // ---------- SFTP (읽기·전송: MainWindow.McpSftp.cs, 쓰기: SftpWriteTools) ----------
        foreach (var t in SftpTools()) yield return t;

        // ---------- 클라우드 ----------
        yield return new McpTool("cloud_sync",
            "클라우드 프로필의 서버 목록을 다시 조회해 호스트 목록에 반영한다 (조회 API 만 사용, 클라우드 리소스는 바꾸지 않음). " +
            "profile 은 그룹 이름·프로필 이름 또는 'all'. 생략하면 프로필 목록만 보여준다.",
            Schema(new { profile = new { type = "string" } }),
            CloudSyncAsync);
    }
}
