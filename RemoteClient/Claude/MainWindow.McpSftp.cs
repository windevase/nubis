using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nubis;

public partial class MainWindow
{
    // =================== SFTP ===================

    private const string SessionIdHelp =
        "열린 SSH 탭의 session_id (list_sessions). 주면 그 탭의 로그인된 연결로 SFTP 를 연다 — 다시 인증하지 않아 OTP 서버도 되고, " +
        "탭의 SFTP 패널이 sudo 로 다른 사용자(root 등)로 전환돼 있으면 그 권한으로 연다. host 와 함께 주면 같은 호스트여야 한다.";

    /// <summary>SFTP 읽기·전송 도구 등록 (BuildTools 에서). host 또는 session_id 중 하나가 필요</summary>
    private IEnumerable<McpTool> SftpTools()
    {
        yield return new McpTool("sftp_list",
            "SSH 호스트의 원격 폴더 목록 (이름·종류·크기·수정 시각·권한). 승인 규칙은 run_command 와 같다(설정에 따라 읽기 전용 자동 승인, " +
            "단 탭의 sudo 권한으로 열 때는 항상 승인). host 또는 session_id 필요.",
            Schema(new
            {
                host = new { type = "string" },
                session_id = new { type = "integer", description = SessionIdHelp },
                path = new { type = "string", description = "원격 경로 (생략 시 홈)" },
            }),
            a => SftpListAsync(a));

        yield return new McpTool("sftp_read",
            "SSH 호스트의 원격 텍스트 파일을 읽는다 (로그·설정 확인용, 기본 64KB, 최대 1MB). tail=true 면 끝부분. 바이너리 파일은 거부. " +
            "결과 둘째 줄의 mtime_utc · size 는 sftp_write 의 expected_mtime_utc · expected_size 로 쓰고, encoding · eol(줄 끝: LF/CRLF/mixed)은 고칠 때 그대로 맞춘다 (UTF-8 이 아니면 sftp_write 로 고칠 수 없다). " +
            "파일 내용은 원격 출력 표식의 시작·끝 줄 사이에 그대로 있다 (끝 표식 바로 앞의 줄바꿈 하나는 파일 내용이 아님). " +
            "승인 규칙은 run_command 의 cat 과 같다 (자동 승인 설정이 켜져 있어도 로그·지정된 시스템 정보 파일만 자동, 앱 설정 등 그 밖의 파일은 승인).",
            Schema(new
            {
                host = new { type = "string" },
                session_id = new { type = "integer", description = SessionIdHelp },
                path = new { type = "string" },
                max_bytes = new { type = "integer", description = "읽을 최대 바이트 (기본 65536, 최대 1048576)" },
                tail = new { type = "boolean", description = "파일 끝부분을 읽기 (로그)" },
            }, "path"),
            a => SftpReadAsync(a));

        yield return new McpTool("sftp_download",
            "SSH 호스트의 원격 파일·폴더를 이 PC 의 다운로드\\Nubis\\<호스트> 폴더로 받는다 (경로는 앱이 정함, 기존 파일은 덮어쓰지 않음). 항상 사용자 승인. " +
            $"여러 개는 paths 로 한 번에 (승인 한 번, 최대 {McpSftpRules.MaxMultiPaths}개) — 없는 경로 등 받지 못한 항목은 결과에 따로 적는다.",
            Schema(new
            {
                host = new { type = "string" },
                session_id = new { type = "integer", description = SessionIdHelp },
                path = new { type = "string", description = "원격 파일 또는 폴더 (paths 와 둘 중 하나)" },
                paths = new { type = "array", items = new { type = "string" }, description = "원격 파일·폴더 여러 개 (path 와 둘 중 하나)" },
            }),
            a => SftpDownloadAsync(a));

        yield return new McpTool("sftp_upload",
            "이 PC 의 파일·폴더를 SSH 호스트의 원격 폴더로 올린다 (폴더는 하위까지, 원격에 같은 폴더가 있으면 병합). " +
            "같은 이름 파일 처리는 on_conflict: overwrite = 덮어씀, skip = 건너뜀, fail(기본) = 하나라도 있으면 아무것도 올리지 않음 — SFTP 패널의 덮어쓰기/건너뛰기와 같다. " +
            "예전 인자 overwrite=true 는 on_conflict=overwrite 와 같다. 대상(또는 폴더 자리)이 심볼릭 링크면 링크가 가리키는 곳에 쓰게 되므로 쓰지 않는다 (skip 이면 건너뜀, 아니면 거부). " +
            $"여러 개는 local_paths 로 (최대 {McpSftpRules.MaxMultiPaths}개, 승인 한 번). 항상 사용자 승인. Nubis 데이터 폴더와 ~/.ssh, 개인키 파일은 올릴 수 없다.",
            Schema(new
            {
                host = new { type = "string" },
                session_id = new { type = "integer", description = SessionIdHelp },
                local_path = new { type = "string", description = "이 PC 의 파일 또는 폴더 (절대 경로, local_paths 와 둘 중 하나)" },
                local_paths = new { type = "array", items = new { type = "string" }, description = "이 PC 의 파일·폴더 여러 개 (절대 경로)" },
                remote_dir = new { type = "string", description = "올릴 원격 폴더 (절대 경로)" },
                on_conflict = new { type = "string", @enum = McpSftpRules.UploadConflictModes, description = "같은 이름이 있을 때: overwrite / skip / fail (기본 fail)" },
                overwrite = new { type = "boolean", description = "예전 인자 — true 는 on_conflict=overwrite" },
            }, "remote_dir"),
            a => SftpUploadAsync(a));

        yield return new McpTool("sftp_panel_navigate",
            "SSH 탭 왼쪽 SFTP 패널이 보여 주는 폴더를 바꾼다 (패널 경로 칸에 입력하는 것과 같음 — 사용자 화면만 바뀌고 목록은 Claude 에게 돌려주지 않는다, " +
            "목록이 필요하면 sftp_list). 승인 규칙은 sftp_list 와 같다 (패널이 sudo 권한이면 항상 승인). 패널이 열려 있어야 한다 (toggle_sftp_panel). path 는 절대 경로. session_id 생략 시 현재 탭.",
            Schema(new
            {
                session_id = new { type = "integer" },
                path = new { type = "string", description = "표시할 원격 폴더의 절대 경로" },
            }, "path"),
            a => OnUiAsync(() => SftpPanelNavigateAsync(a)));
    }

    /// <summary>
    /// 문자열 목록 인자 (paths · local_paths). 없거나 null 이면 null, 배열이 아니거나 문자열이 아닌 항목이 있으면 오류
    /// (잘못된 값을 말없이 빼고 나머지만 처리하지 않게)
    /// </summary>
    private static List<string>? StringListArg(JsonElement a, string name)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Array) throw new McpToolException($"{name} 는 문자열 배열이어야 합니다.");
        var list = new List<string>();
        foreach (var x in v.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.String) throw new McpToolException($"{name} 의 항목은 모두 문자열이어야 합니다.");
            list.Add(x.GetString() ?? "");
        }
        return list;
    }

    /// <summary>sftp_panel_navigate: 패널의 터미널 따라가기와 같은 경로(FollowAsync)로 이동 — 전송 중이면 끝난 뒤 이동</summary>
    private async Task<string> SftpPanelNavigateAsync(JsonElement a)
    {
        if (McpSftpRules.ValidateRemotePath(Arg(a, "path"), out var path) is { } why) throw new McpToolException($"path: {why}");
        var tab = RequireSession(a, allowCurrent: true);
        if (tab.View is not SshSessionView ssh) throw new McpToolException($"session {tab.Id} 은 SSH 탭이 아닙니다 (SFTP 패널은 SSH 탭에만 있음).");
        var panel = FindSftpPanels(ssh).FirstOrDefault(p => p.Visibility == System.Windows.Visibility.Visible);
        if (panel == null || !panel.IsOpen)
            throw new McpToolException($"session {tab.Id} 의 SFTP 패널이 열려 있지 않습니다. toggle_sftp_panel 로 먼저 여세요.");
        // 패널 목록은 capture_screen 으로 읽을 수 있으므로 sftp_list 와 같은 승인 규칙: 읽기 전용 자동 승인 설정이 꺼져 있거나,
        // 패널이 sudo 권한이거나, 비밀이 든 경로면 승인 창
        var command = $"(SFTP 패널 폴더 이동: {path})";
        var targets = new[] { SessionAuditTarget(tab) };
        var needsApproval = McpSftpRules.PanelNavigateNeedsApproval(SettingsStore.Current.AutoApproveReadOnly, panel.RunAs != null, McpHelpers.IsSensitiveRemotePath(path) || ReadOnlyCommands.ReachesAutomount(path) || McpSftpRules.LooksLikeNetworkPath(path));
        var audit = new McpAudit("sftp_panel_navigate", targets, command, autoApproved: !needsApproval);
        if (needsApproval)
        {
            var ok = await AskApprovalAsync("sftp_panel_navigate", L.T("Claude 가 SFTP 패널 폴더 이동을 요청합니다"),
                L.T("승인하면 SFTP 패널이 아래 폴더의 목록을 보여 줍니다. 화면 캡처로 Claude 가 그 목록을 볼 수 있습니다.") +
                (panel.RunAs is { } ra ? L.F("\n⚠ 이 탭의 SFTP 가 sudo 로 {0} 권한으로 열려 있어, 이 작업도 {0} 권한으로 실행됩니다.", McpHelpers.OneLine(ra)) : ""),
                targets, command);
            if (!ok)
            {
                audit.Denied();
                throw new McpToolException("사용자가 거부했습니다.");
            }
            if (!_tabs.Contains(tab) || !panel.IsOpen)
            {
                audit.Stopped("탭이나 SFTP 패널이 닫힘");
                throw new McpToolException($"승인을 기다리는 사이 session {tab.Id} 탭이나 SFTP 패널이 닫혔습니다.");
            }
        }
        audit.Write("이동 시작");
        // 패널이 sudo 로 다른 사용자(root 등)로 열려 있으면 이동 성공 여부도 알려 주지 않는다 —
        // 승인 없이 그 권한으로만 보이는 폴더가 있는지 Claude 가 알아내지 않게 (목록은 sftp_list 의 승인을 거친다)
        var elevated = panel.RunAs != null;
        await audit.RunAsync(async () => { await panel.FollowAsync(path); return panel.PathBox.Text == path; },
            moved => moved ? "이동함" : "이동하지 못함 (전송 중이면 끝난 뒤 이동)");
        if (elevated || panel.RunAs != null)
            return $"session {tab.Id} 의 SFTP 패널에 {path} 이동을 요청했습니다 (sudo 권한 패널이라 결과는 알려 주지 않음 — 사용자 화면에 표시됨).";
        var now = panel.PathBox.Text;
        return now == path
            ? $"session {tab.Id} 의 SFTP 패널에 {path} 를 표시했습니다."
            : $"session {tab.Id} 의 SFTP 패널이 {path} 로 가지 못했습니다 (지금 표시: {now}). 없는 폴더·권한 없음이거나 전송 중이면 끝난 뒤 이동합니다 — 패널에 오류가 표시됩니다.";
    }

    /// <summary>
    /// SFTP 대상: 호스트 + 여는 방법. Label 은 승인 창·감사 로그의 대상 줄(번역할 말 없음), Note 는 승인 창 설명에 붙일 안내(번역됨),
    /// Open 은 백그라운드 스레드에서 연결을 연다 (새 접속 또는 열린 SSH 탭의 연결 — OperationTimeout 은 Connect 전에 정해짐)
    /// </summary>
    private sealed record SftpTarget(HostEntry Host, string Label, string Note, bool Elevated, Func<Renci.SshNet.SftpClient> Open);

    /// <summary>
    /// SFTP 대상 (SSH 만, 중지 서버 제외). session_id 가 있으면 그 SSH 탭의 로그인된 연결 위에 SFTP 채널을 연다
    /// (다시 인증하지 않음 — OTP 서버도 됨, 탭의 SFTP 가 sudo 로 다른 사용자면 같은 권한). 여는 방법은 여기(승인 전)에서 정한다 —
    /// 승인을 기다리는 사이 탭이 끊기면 새 접속으로 넘어가지 않고 실패한다 (승인 창에 보인 것과 다른 연결·계정을 쓰지 않게)
    /// </summary>
    private async Task<SftpTarget> SftpTargetAsync(JsonElement a)
    {
        var sid = IntArg(a, "session_id");
        var spec = Arg(a, "host");
        return await OnUi(() =>
        {
            string Addrs(HostEntry h) => string.Join(" → ", SshExec.AddressOrder(h));
            if (sid == null)
            {
                if (spec.Trim().Length == 0) throw new McpToolException("host 또는 session_id 가 필요합니다.");
                var h = ResolveOneHost(spec);
                CheckSftpHost(h);
                var conn = WithProfileDefaults(h);
                return new SftpTarget(h, $"[SFTP]  {McpHelpers.OneLine(h.DisplayName)}  ({Addrs(h)})", "", false, () => SshExec.OpenSftp(conn));
            }
            var tab = _tabs.FirstOrDefault(t => t.Id == sid) ?? throw new McpToolException($"session {sid} 탭이 없습니다. list_sessions 로 확인하세요.");
            if (tab.View is not SshSessionView v || tab.Host is not { } th) throw new McpToolException($"session {sid} 는 SSH 탭이 아닙니다.");
            var ep = v.ConnectedEndpoint;
            if (spec.Trim().Length > 0)
            {
                var resolvedHost = ResolveOneHost(spec);
                if (resolvedHost.Id != th.Id)
                    throw new McpToolException($"host '{spec}' 와 session {sid} 의 호스트({McpHelpers.OneLine(th.DisplayName)})가 다릅니다. 하나만 지정하세요.");
                if (!McpHelpers.SessionMatchesHostTarget(ep.Address, ep.Port, ep.JumpHostId, resolvedHost))
                    throw new McpToolException($"session {sid} 이 연결된 대상({ep.Address}:{ep.Port})이 현재 호스트 '{McpHelpers.OneLine(resolvedHost.DisplayName)}' 설정({resolvedHost.PrimaryAddress}:{resolvedHost.Port})과 다릅니다. host 를 빼고 session_id 만 지정하거나 새 탭을 여세요.");
            }
            var saved = _hosts.FirstOrDefault(x => x.Id == th.Id);
            var host = saved != null && saved.Protocol == Protocol.Ssh && McpHelpers.SessionMatchesHostTarget(ep.Address, ep.Port, ep.JumpHostId, saved)
                ? saved
                : v.SnapshotHost();
            if (host.Protocol != Protocol.Ssh) throw new McpToolException($"session {sid} 는 SSH 탭이 아닙니다.");
            var access = v.McpSftpAccess() ?? throw new McpToolException($"session {sid} 탭이 연결된 상태가 아닙니다 (연결 중이거나 끊김).");
            var user = McpHelpers.OneLine(access.User);
            var runAs = access.RunAs is { } r ? McpHelpers.OneLine(r) : null;
            var label = $"[SFTP]  {McpHelpers.OneLine(host.DisplayName)}  ({ep.Address}:{ep.Port}, session {sid}: {user}{(runAs != null ? $" → sudo {runAs}" : "")})";
            var note = L.F("\n열린 터미널 탭(session {0})의 로그인된 연결을 씁니다 (다시 인증하지 않음, 계정 {1}).", sid, user) +
                       (runAs != null ? L.F("\n⚠ 이 탭의 SFTP 가 sudo 로 {0} 권한으로 열려 있어, 이 작업도 {0} 권한으로 실행됩니다.", runAs) : "");
            return new SftpTarget(host, label, note, runAs != null, access.Open);
        });
    }

    private static void CheckSftpHost(HostEntry h)
    {
        if (h.Protocol != Protocol.Ssh) throw new McpToolException($"'{McpHelpers.OneLine(h.DisplayName)}' 는 RDP(Windows) 호스트입니다. SFTP 는 SSH 호스트만 됩니다.");
        if (h.IsStopped) throw new McpToolException($"'{McpHelpers.OneLine(h.DisplayName)}' 는 중지 상태입니다 ({McpHelpers.OneLine(h.CloudState)}).");
    }

    /// <summary>
    /// 원격 읽기 승인 창 (자동 승인할지는 부르는 쪽이 먼저 정한다 — run_command 의 읽기 전용 자동 승인 설정을 따르되 아래 셋과 탭의 sudo 권한은 항상 승인 창).
    /// sensitive: 개인키·/etc/shadow·.env 등 비밀이 든 경로. outside: 파일 내용을 자동 승인으로 읽는 위치(로그·시스템 정보)가 아님.
    /// network: 네트워크 공유(//서버/공유) 모양의 경로. 감사 기록은 시작 줄까지 남긴다 — 끝은 부르는 쪽이 audit 로 남긴다. 거부면 McpToolException
    /// </summary>
    private async Task ApproveRemoteRead(string tool, SftpTarget t, string what, McpAudit audit, bool sensitive = false, bool outside = false, bool network = false)
    {
        var target = t.Label;
        var ok = await OnUiAsync(() => AskApprovalAsync(tool, L.T("Claude 가 원격 파일 읽기를 요청합니다"),
            L.T("승인하면 서버에 SFTP 로 접속해 아래 내용을 읽어 Claude 에게 돌려줍니다 (서버는 바꾸지 않음).") +
            (sensitive ? L.T("\n⚠ 개인키·비밀번호 해시·환경 변수 파일처럼 비밀 정보가 들어 있을 수 있는 경로입니다. 읽은 내용은 Claude 에게 전달됩니다.")
                : outside && SettingsStore.Current.AutoApproveReadOnly ? L.T("\n자동 승인되는 위치(로그·시스템 정보)의 파일이 아니어서 확인합니다. 설정 파일에는 비밀번호가 들어 있을 수 있습니다.") : "") +
            (network ? L.T("\n⚠ 네트워크 공유 모양의 경로입니다. Windows 서버라면 그 공유의 서버로 로그인 계정의 인증 정보가 전송될 수 있습니다.") : "") +
            t.Note,
            new[] { target }, what));
        if (!ok)
        {
            audit.Denied();
            throw new McpToolException("사용자가 거부했습니다.");
        }
        audit.Write("읽기 시작");
    }

    /// <summary>먼저 읽은 결과(실제 경로가 달라 다시 물어야 하면 output 이 null)의 끝 기록</summary>
    private static string ReadDone(string? output) => output != null ? "읽음" : "읽지 않음 (링크를 푼 실제 경로로 다시 승인을 물음)";

    /// <summary>SFTP 작업 하나(요청)의 응답 제한 시간 — 서버가 멈춰도 MCP 요청이 끝없이 걸려 있지 않게 (SharedSftpClient.RequestTimeout 과 같은 값)</summary>
    private static readonly TimeSpan SftpOperationTimeout = SharedSftpClient.RequestTimeout;

    /// <summary>연결 열기 (백그라운드 스레드). 열기 실패는 McpToolException 으로 — 비밀번호는 어떤 메시지에도 들어가지 않는다</summary>
    private static Renci.SshNet.SftpClient OpenSftpClient(SftpTarget t)
    {
        try { return t.Open(); }
        catch (InvalidOperationException ex) { throw new McpToolException(McpSftpOutput.Error(ex)); }
        catch (SudoSftp.SudoException ex) { throw new McpToolException($"탭의 sudo 권한으로 SFTP 를 열지 못했습니다: {McpSftpOutput.Error(ex)}"); }
        catch (SharedSftpClient.ServerCommandException ex) { throw new McpToolException($"탭의 연결에서 SFTP 를 열지 못했습니다: {McpSftpOutput.Error(ex)}"); }
        catch (Renci.SshNet.Common.SshException ex) { throw new McpToolException($"SFTP 를 열지 못했습니다: {McpSftpOutput.Error(ex)}"); }
    }

    /// <summary>SFTP 예외를 MCP 오류 문구로 (progress 를 주면 진행 상황을 붙인다)</summary>
    private static T MapSftpErrors<T>(Func<T> f, CancellationToken ct, Func<string>? progress = null)
    {
        string P() => progress?.Invoke() is { Length: > 0 } s ? $" ({s})" : "";
        try { return f(); }
        catch (Renci.SshNet.Common.SftpPathNotFoundException) { throw new McpToolException("원격 경로가 없습니다." + P()); }
        catch (Renci.SshNet.Common.SftpPermissionDeniedException) { throw new McpToolException("원격 경로에 권한이 없습니다." + P()); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new McpToolException("요청이 취소되어 중단했습니다." + P()); }
        catch (SftpCloseUnansweredException ex) { throw new McpToolException(ex.Message + P()); }
        catch (SftpCreateUnansweredException ex) { throw new McpToolException((ct.IsCancellationRequested ? ex.CancelledMessage : ex.Message) + P()); }
        catch (Renci.SshNet.Common.SshOperationTimeoutException ex)
        {
            throw new McpToolException($"SFTP 서버가 {SftpOperationTimeout.TotalSeconds:0}초 동안 응답하지 않아 중단했습니다." + P(), ex);
        }
        catch (Renci.SshNet.Common.SshException ex) when (progress == null) { throw new McpToolException($"SFTP 오류: {McpSftpOutput.Error(ex)}"); }
        catch (McpToolException ex) when (progress != null) { throw new McpToolException(ex.Message + P(), ex.InnerException); }
        catch (Exception ex) when (progress != null) { throw new McpToolException($"전송 중 오류: {McpSftpOutput.Error(ex)}" + P()); }
    }

    /// <summary>
    /// SFTP 로 접속해 f 실행. Claude 요청이 취소되면(McpRequest.Token) 다음 파일·다음 읽기/쓰기에서 멈춘다.
    /// progress 를 주면 실패·취소 메시지에 진행 상황("파일 10개 중 3개 올림")을 붙인다.
    /// </summary>
    private static async Task<T> WithSftp<T>(SftpTarget t, Func<Renci.SshNet.SftpClient, CancellationToken, T> f, Func<string>? progress = null)
    {
        var ct = McpRequest.Token;
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var c = OpenSftpClient(t);
            using var cut = SshSocket.AbortIfStalledAfter(c, ct);   // 취소했는데 멈춘 서버가 놓아주지 않으면 이 연결을 끊는다 (연결 닫기까지)
            using (c) return MapSftpErrors(() => f(c, ct), ct, progress);
        }, ct);
    }

    /// <summary>링크를 따라가지 않는 속성 (SSH_FXP_LSTAT) — 없으면 null. 상대 경로는 서버 작업 폴더 기준으로 붙인다</summary>
    private static Renci.SshNet.Sftp.SftpFileAttributes? TryLStat(Renci.SshNet.SftpClient c, string path)
    {
        var abs = path.StartsWith('/') ? path : SftpPanel.Combine(c.WorkingDirectory, path);
        try { return SftpRaw.LStat(c, abs); }
        catch (Renci.SshNet.Common.SftpPathNotFoundException) { return null; }
    }

    /// <summary>
    /// 덮어쓰기 전 링크 확인 (sftp_upload · sftp_write): 거부 사유 또는 null. LSTAT 을 못 쓰면 언제나 거부 —
    /// Exists 는 REALPATH·STAT 이라 끊긴 링크를 "없음"으로 보고, 그 경로에 쓰면 링크가 가리키는 파일이 새로 만들어진다
    /// </summary>
    private static string? OverwriteLinkRefusal(Renci.SshNet.SftpClient c, string path)
    {
        if (!SftpRaw.LStatSupported) return McpSftpRules.LinkOverwriteRefusal(path, true, null);
        var attr = TryLStat(c, path);
        return McpSftpRules.LinkOverwriteRefusal(path, attr != null, attr?.IsSymbolicLink);
    }

    private async Task<string> SftpListAsync(JsonElement a)
    {
        var t = await SftpTargetAsync(a);
        var h = t.Host;
        var path = Arg(a, "path");
        var what = $"폴더 목록: {(path.Length > 0 ? McpHelpers.OneLine(path) : "(홈)")}";
        var sensitive = path.Length > 0 && McpHelpers.IsSensitiveRemotePath(path);
        var outside = ReadOnlyCommands.ReachesAutomount(path);   // autofs 의 /net/이름 은 목록만 봐도 그 이름의 서버로 접속한다 (run_command 의 ls 와 같은 규칙)
        // Windows 서버에서 네트워크 공유가 될 수 있는 경로는 실제 경로를 묻는 요청(REALPATH)만으로도 접속하므로 연결 전에 묻는다
        var network = McpSftpRules.LooksLikeNetworkPath(path);
        var preApproved = !SettingsStore.Current.AutoApproveReadOnly || t.Elevated || sensitive || outside || network;
        var audit = new McpAudit("sftp_list", new[] { t.Label }, what, autoApproved: !preApproved);
        if (preApproved)
            await ApproveRemoteRead("sftp_list", t, what, audit, sensitive, outside, network);
        else audit.Write("읽기 시작");

        var (dir, real, output) = await audit.RunAsync(() => WithSftp(t, (c, ct) =>
            {
                var d = SharedSftpClient.FromHome(c, path);
                var r = c.Get(d).FullName;
                if (McpSftpRules.NeedsRealPathApproval(d, r))
                    return (d, r, output: (string?)null);
                return (d, r, output: ListRemoteText(c, h, r.Length > 0 ? r : d, ct));
            }), x => ReadDone(x.output));
        if (output != null) return output;

        // SFTP 채널을 닫은 상태에서 실제 경로 승인을 받는다 (동기 대기 교착 방지)
        var realWhat = $"{what}\n실제 경로: {McpHelpers.OneLine(real)}";
        var realAudit = new McpAudit("sftp_list", new[] { t.Label }, realWhat, autoApproved: false);
        await ApproveRemoteRead("sftp_list", t, realWhat, realAudit, sensitive: true);
        return await realAudit.RunAsync(() => WithSftp(t, (c, ct) =>
        {
            var d2 = SharedSftpClient.FromHome(c, path);
            var r2 = c.Get(d2).FullName;
            if (r2 != real && McpSftpRules.NeedsRealPathApproval(d2, r2))
                throw new McpToolException("승인을 기다리는 동안 원격 폴더의 실제 경로가 바뀌어 목록을 읽지 않았습니다.");
            return ListRemoteText(c, h, r2.Length > 0 ? r2 : d2, ct);
        }), ReadDone);
    }

    /// <summary>폴더 목록 글: 폴더 먼저, 이름순, 500개까지. 원격 목록은 MaxListItems 개까지만 읽는다 (요청 취소도 반영)</summary>
    private static string ListRemoteText(Renci.SshNet.SftpClient c, HostEntry h, string dir, CancellationToken ct)
    {
        var items = SftpListing.Read(c, dir, McpSftpRules.MaxListItems, ct, out var more)
            .OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
        return McpSftpOutput.List(h.DisplayName, dir, McpSftpRules.ListCountText(items.Count, more), items.Take(500).Select(f =>
            new McpSftpOutput.Row(f.IsDirectory ? "dir" : f.IsSymbolicLink ? "link" : "file", Perms(f), f.IsDirectory ? "-" : SftpPanel.HumanSize(f.Length), f.LastWriteTime, f.Name)));
    }

    private static string Perms(Renci.SshNet.Sftp.ISftpFile f) =>
        (f.OwnerCanRead ? "r" : "-") + (f.OwnerCanWrite ? "w" : "-") + (f.OwnerCanExecute ? "x" : "-") +
        (f.GroupCanRead ? "r" : "-") + (f.GroupCanWrite ? "w" : "-") + (f.GroupCanExecute ? "x" : "-") +
        (f.OthersCanRead ? "r" : "-") + (f.OthersCanWrite ? "w" : "-") + (f.OthersCanExecute ? "x" : "-");

    private static string ReadRemoteText(Renci.SshNet.SftpClient c, HostEntry h, string displayPath, string readPath, int max, bool tail)
    {
        var attr = c.GetAttributes(readPath);
        if (attr.IsDirectory) throw new McpToolException("폴더입니다. sftp_list 를 쓰세요.");
        // 장치·FIFO·소켓은 읽지 않는다 (FIFO 는 쓰는 쪽이 없으면 응답 제한 시간까지 멈춘다)
        if (!attr.IsRegularFile) throw new McpToolException("일반 파일이 아닙니다 (장치·FIFO·소켓 등).");
        using var s = c.OpenRead(readPath);
        var size = attr.Size;
        var fromMiddle = tail && size > max;
        if (fromMiddle) s.Seek(size - max, SeekOrigin.Begin);
        var buf = new byte[Math.Min(max, size > 0 ? size : max)];
        var read = 0;
        while (read < buf.Length) { var n = s.Read(buf, read, buf.Length - read); if (n <= 0) break; read += n; }
        var data = buf.AsSpan(0, read);
        if (McpHelpers.LooksBinary(data)) throw new McpToolException($"바이너리 파일로 보입니다 ({SftpPanel.HumanSize(size)}). 필요하면 sftp_download 로 받으세요.");
        // 파일 중간에서 시작하거나(끝 읽기) 중간에서 끊겼으면(앞 읽기) 경계에서 잘린 글자를 버린다. UTF-8 이 아니면 인코딩을 밝힌다
        var (text, encoding, isUtf8) = SftpText.Decode(data, cutStart: fromMiddle, cutEnd: !tail && size > read);
        var cut = size > read ? (tail ? $" (끝 {SftpPanel.HumanSize(read)}만)" : $" (앞 {SftpPanel.HumanSize(read)}만)") : "";
        // 수정 시각·크기: sftp_write 로 고칠 때 expected_mtime_utc · expected_size 로 그대로 넘긴다 (읽은 뒤 바뀌었는지 확인)
        return McpSftpOutput.Read(h.DisplayName, displayPath, SftpPanel.HumanSize(size) + cut,
               $"mtime_utc={McpSftpRules.FormatMtime(attr.LastWriteTimeUtc)} size={size} encoding={encoding} eol={SftpText.Eol(text)}",
               isUtf8 ? "" : "⚠ UTF-8 이 아닌 파일입니다 — 글자가 깨져 보일 수 있고 sftp_write 로는 고칠 수 없습니다 (UTF-8 로 저장되면 원래 글자가 깨짐). 고치려면 서버에서 sed 같은 명령을 쓰거나 받아서 고친 뒤 올리세요.",
               text);
    }

    private async Task<string> SftpReadAsync(JsonElement a)
    {
        var t = await SftpTargetAsync(a);
        var h = t.Host;
        var path = Arg(a, "path");
        // 빈 경로는 승인 창을 띄운 뒤 홈 폴더로 풀려 '폴더입니다' 로 끝난다 — 승인 전에 거른다
        if (path.Trim().Length == 0) throw new McpToolException("path 가 필요합니다 (읽을 원격 파일 경로).");
        var max = Math.Clamp(IntArg(a, "max_bytes") ?? 65536, 1024, 1048576);
        var tail = BoolArg(a, "tail") == true;
        var what = $"파일 읽기: {McpHelpers.OneLine(path)} ({(tail ? "끝 " : "앞 ")}{SftpPanel.HumanSize(max)})";
        // 개인키·/etc/shadow·.env 처럼 비밀이 든 경로는 자동 승인 설정이 켜져 있어도 승인 창
        var sensitive = McpHelpers.IsSensitiveRemotePath(path);
        // 파일 내용은 run_command 의 cat 과 같은 허용 위치만 자동 승인 (비밀 경로 목록에 없다고 통과시키지 않음)
        var outside = !McpSftpRules.ReadAutoApprovable(path);
        var preApproved = !SettingsStore.Current.AutoApproveReadOnly || t.Elevated || sensitive || outside;
        var audit = new McpAudit("sftp_read", new[] { t.Label }, what, autoApproved: !preApproved);
        if (preApproved)
            await ApproveRemoteRead("sftp_read", t, what, audit, sensitive, outside, McpSftpRules.LooksLikeNetworkPath(path));
        else audit.Write("읽기 시작");

        var (real, output) = await audit.RunAsync(() => WithSftp(t, (c, _) =>
            {
                // 승인을 물었든 자동 승인됐든 심볼릭 링크를 따라간 실제 경로로 한 번 더 본다 (/tmp/x → /etc/shadow 같은 우회 방지).
                // 자동 승인으로 왔으면 실제 경로도 허용 위치여야 한다.
                // 요청 경로가 비밀 경로라 이미 물었어도 링크 너머의 실제 경로는 사용자가 못 본 것이므로, 실제 경로가 다르고 비밀 경로면
                // 채널을 닫은 뒤 실제 경로를 보여 주는 승인을 한 번 더 받는다 (거부하면 읽지 않음).
                var at = SharedSftpClient.FromHome(c, path);   // sftp_list 와 같은 기준
                var r = c.Get(at).FullName;
                if (McpSftpRules.ReadNeedsRealPathApproval(path, r, preApproved))
                    return (r, output: (string?)null);
                var readPath = r.Length > 0 ? r : at;
                return (r, output: ReadRemoteText(c, h, path, readPath, max, tail));
            }), x => ReadDone(x.output));
        if (output != null) return output;

        // SFTP 채널을 닫은 상태에서 실제 경로 승인을 받는다 (동기 대기 교착 방지)
        var realShown = real.Length > 0 ? McpHelpers.OneLine(real) : "(확인할 수 없음)";
        var realWhat = $"{what}\n실제 경로: {realShown}";
        var realAudit = new McpAudit("sftp_read", new[] { t.Label }, realWhat, autoApproved: false);
        await ApproveRemoteRead("sftp_read", t, realWhat, realAudit, sensitive: McpHelpers.IsSensitiveRemotePath(real), outside: true);
        return await realAudit.RunAsync(() => WithSftp(t, (c, _) =>
        {
            var at = SharedSftpClient.FromHome(c, path);
            var r2 = c.Get(at).FullName;
            if (r2 != real && McpSftpRules.ReadNeedsRealPathApproval(path, r2, preApproved))
                throw new McpToolException("승인을 기다리는 동안 원격 파일의 실제 경로가 바뀌어 읽지 않았습니다.");
            var readPath = r2.Length > 0 ? r2 : at;
            return ReadRemoteText(c, h, path, readPath, max, tail);
        }), ReadDone);
    }
}
