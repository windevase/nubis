using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

/// <param name="Note">실행 방식 안내 (예: 열린 탭의 연결로 실행) — 오류가 아니므로 stderr 와 따로 보여 준다</param>
public sealed record ExecResult(HostEntry Host, bool Ok, int? ExitCode, string Output, string Error, long ElapsedMs, string? Note = null);

/// <summary>여러 서버에 비대화형 명령을 병렬 실행 (Claude run_command 용)</summary>
public static class SshExec
{
    private const int MaxOutput = 8000;

    /// <summary>
    /// 긴 출력은 앞부분 1/4 과 뒷부분 3/4 만 남긴다 (오류·결과는 보통 끝에 있으므로).
    /// 가운데 생략한 글자 수를 표시한다. 서로게이트 쌍(이모지 등)은 반으로 자르지 않는다.
    /// </summary>
    public static string ClipOutput(string s, int max)
    {
        if (s.Length <= max) return s;
        var head = max / 4;
        var tailStart = s.Length - (max - head);
        if (head > 0 && char.IsHighSurrogate(s[head - 1])) head--;
        if (tailStart < s.Length && char.IsLowSurrogate(s[tailStart])) tailStart++;
        return s[..head] + $"\n... (출력이 길어 가운데 {tailStart - head}자 생략) ...\n" + s[tailStart..];
    }

    /// <param name="shared">호스트 Id → 열린 터미널 탭의 로그인된 연결. 있으면 새로 접속하지 않고 그 연결에 명령 채널만 연다 (OTP 서버도 다시 인증 없이)</param>
    /// <param name="ct">취소하면 아직 시작하지 않은 서버에는 명령을 보내지 않고, 실행 중인 명령에는 중단 신호(SIGTERM)를 보낸다</param>
    public static async Task<List<ExecResult>> RunAsync(IEnumerable<HostEntry> hosts, string command, int timeoutSec, CancellationToken ct,
        IReadOnlyDictionary<Guid, (SshClient Client, string User)>? shared = null)
    {
        using var gate = new SemaphoreSlim(10);
        var list = hosts.ToList();
        // 같은 계정(사용자명 + 비밀번호/키)으로 여러 서버에 동시에 접속하면 비밀번호가 틀렸을 때 서버 수만큼 한꺼번에 실패해 계정이 잠긴다 —
        // 같은 계정 묶음은 한 대를 먼저 실행해 인증을 확인한 뒤 나머지를 (성공이면 병렬로, 실패면 건너뜀) 처리한다.
        // 열린 탭의 연결로 실행하는 서버는 인증을 하지 않으므로 묶지 않는다
        var results = await RunGroupsAsync(list,
            h => shared != null && shared.ContainsKey(h.Id) ? null : CredentialKey(h),
            async h =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    return await Task.Run(() =>
                    {
                        var outcome = new AuthOutcome();
                        if (shared == null || !shared.TryGetValue(h.Id, out var s)) return (RunOne(h, command, timeoutSec, ct, outcome), outcome.Value);
                        if (RunShared(h, s.Client, s.User, command, timeoutSec, ct) is { } r) return (r, AuthVerdict.Unknown);
                        // 탭 계정과 호스트 설정 계정이 다르면 새 연결로 대신 실행하지 않는다 — 승인한 계정(탭)과 다른 계정으로 실행되고,
                        // 설정 계정의 인증이 예고 없이 나간다
                        if (!string.Equals(s.User, h.Username, StringComparison.Ordinal))
                            return (new ExecResult(h, false, null, "",
                                $"탭 연결이 끊겨 실행하지 않음 — 다시 연결 후 재시도하세요 (탭 계정 {s.User} 과 호스트 설정 계정 {h.Username} 이 달라 새 연결로 대신 실행하지 않음).", 0,
                                $"열린 터미널 탭의 연결이 그사이 끊김 — 계정 {s.User}"), AuthVerdict.Unknown);
                        // 승인 창에는 '열린 탭의 연결로 실행' 으로 보였으므로, 그사이 탭 연결이 끊겨 새로 접속했다는 것을 결과에 밝힌다
                        var fresh = RunOne(h, command, timeoutSec, ct, outcome);
                        return (fresh with { Note = "열린 터미널 탭의 연결이 그사이 끊겨 새 연결(호스트 설정 계정)로 실행" }, outcome.Value);
                    }, ct);
                }
                finally { gate.Release(); }
            });
        return results.ToList();
    }

    /// <summary>인증을 시도한 결과 — 같은 계정 묶음의 나머지 서버를 이어서 실행할지 정한다</summary>
    internal enum AuthVerdict
    {
        /// <summary>
        /// 계정이 맞는지 알 수 없다 — 아무 자격도 보내기 전의 실패(연결 실패·호스트키 거부·계정 정보 없음·OTP 질문만 있었음·에이전트 서명 실패).
        /// 묶음은 다음 서버로 확인을 이어 간다 (최대 <see cref="MaxPilots"/> 대 순차)
        /// </summary>
        Unknown,
        /// <summary>인증에 성공함</summary>
        Accepted,
        /// <summary>
        /// 저장된 비밀번호·키를 서버에 실제로 보낸 뒤의 인증 단계 실패 (거부·재질문·시도 횟수 초과 끊김·인증 중 끊김·시간 초과) —
        /// 계정 잠금을 막으려고 같은 계정으로 더 보내지 않고 묶음의 나머지는 건너뛴다
        /// </summary>
        Rejected,
    }

    /// <summary>
    /// 인증 단계 실패를 "계정 거부" 로 볼지 정한다 — 계정 잠금 방지가 우선이다.
    /// 저장된 비밀번호를 서버에 보낸 뒤(<paramref name="passwordSent"/>)의 인증 단계 실패는 원인을 가리지 않고 모두 Rejected:
    /// "Permission denied", 비밀번호 재질문, "Too many authentication failures" 끊김, 인증 단계 중 끊김·시간 초과.
    /// 저장된 키는 서버가 공개키 방식을 허용해 실제로 내밀었거나(Permission denied (…publickey…)) 시도 횟수 초과로 끊겼을 때 보낸 것으로 본다.
    /// 아무 자격도 보내기 전의 실패 — OTP 등 비대화형으로 답할 수 없는 질문, 에이전트 서명 실패·입력 취소, 키를 내밀지 못한 거부 —
    /// 와, 비밀번호를 보낸 뒤에도 서버가 거부가 아닌 추가 입력(OTP)을 요구한 경우는 그 서버만의 사정일 수 있어 Unknown
    /// (호출하는 쪽은 연결 단계 실패에는 이 함수를 부르지 않는다)
    /// </summary>
    internal static AuthVerdict ClassifyAuthFailure(Exception ex, bool passwordSent, bool hasStoredKey)
    {
        if (ex is SshAgentSignException or AuthPromptCancelledException) return AuthVerdict.Unknown;
        // OTP 등 추가 입력 요구는 비밀번호가 거부된 것이 아니다 (비밀번호를 보낸 뒤 OTP 를 물었더라도)
        if (KbdAuth.IsExtraInputRequired(ex.Message)) return AuthVerdict.Unknown;
        if (passwordSent || KbdAuth.IsPasswordAskedAgain(ex.Message)) return AuthVerdict.Rejected;
        if (!hasStoredKey) return AuthVerdict.Unknown;
        if (SshFailure.IsTooManyAuthFailures(ex)) return AuthVerdict.Rejected;
        if (ex is SshAuthenticationException && ex.Message.StartsWith("Permission denied", StringComparison.OrdinalIgnoreCase) && AllowsPublicKey(ex.Message))
            return AuthVerdict.Rejected;
        return AuthVerdict.Unknown;
    }

    private static bool AllowsPublicKey(string message)
    {
        var m = System.Text.RegularExpressions.Regex.Match(message, @"\(([a-z0-9@.,\-]+)\)\s*\.?\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success && m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("publickey", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>RunOne 이 인증 결과를 알려 주는 상자</summary>
    internal sealed class AuthOutcome
    {
        public AuthVerdict Value;
    }

    /// <summary>같은 계정 묶음에서 인증 결과를 알아볼 때까지 차례로 먼저 실행해 보는 서버 수의 상한 (앞선 서버가 연결 자체에 실패한 경우)</summary>
    internal const int MaxPilots = 3;

    /// <summary>
    /// 접속 계정 식별 키 (사용자명 + 비밀번호 + 키 파일·내용·암호 + 점프 서버(호스트 Id + 그 계정)의 해시). 저장된 비밀번호·키가 하나도 없으면 null (묶지 않음 —
    /// 에이전트·기본 키(~/.ssh)로 붙는 서버는 서버마다 사정이 달라 같은 계정이라 할 수 없다).
    /// 같은 값이면 같은 계정으로(같은 점프 서버를 거쳐) 서버에 인증하는 것이다. 비밀번호가 문자열로 남지 않게 해시로만 보관한다
    /// </summary>
    internal static string? CredentialKey(HostEntry h)
    {
        if (string.IsNullOrWhiteSpace(h.Username)) return null;
        var targetStored = !string.IsNullOrEmpty(h.Password) || h.HasKey;
        // 대상에 저장된 자격이 없어도 점프 서버에 저장된 비밀번호·키가 있으면 점프 서버 기준으로 묶는다 (같은 점프 계정의 인증 실패가 서버 수만큼 반복되지 않게)
        var jumpStored = h.Jump is { IsMissingJump: false } jh && (!string.IsNullOrEmpty(jh.Password) || jh.HasKey);
        if (!targetStored && !jumpStored) return null;
        var parts = targetStored
            ? new List<string> { h.Username, h.Password ?? "", h.KeyPath ?? "", h.KeyMaterial ?? "", h.KeyPassphrase ?? "" }
            : new List<string> { "jump-only" };
        // 점프 서버: 같은 점프 서버에 같은 계정으로 인증하는 서버끼리만 묶는다 — 점프 서버 인증이 거부되면 그 뒤 서버도 같은 점프 서버에 같은 실패를 보내게 된다
        if (h.Jump is { } j)
            parts.AddRange(["J", j.Id.ToString("N"), j.IsMissingJump ? "missing" : "", j.Username ?? "", j.Password ?? "", j.KeyPath ?? "", j.KeyMaterial ?? "", j.KeyPassphrase ?? ""]);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\0", parts))));
    }

    /// <summary>
    /// 같은 계정(groupKey)의 서버는 먼저 한 대를 실행해 인증 결과를 본 뒤, 거부됐으면 나머지는 건너뛰고(같은 계정으로 더 보내지 않음),
    /// 성공(또는 인증까지 가지 못한 채 상한을 넘김)이면 나머지를 병렬로 실행한다. groupKey 가 null 이면 묶지 않는다. 결과는 입력 순서대로
    /// </summary>
    internal static async Task<ExecResult[]> RunGroupsAsync(IReadOnlyList<HostEntry> hosts, Func<HostEntry, string?> groupKey,
        Func<HostEntry, Task<(ExecResult Result, AuthVerdict Verdict)>> run)
    {
        var results = new ExecResult[hosts.Count];
        var groups = new List<List<int>>();
        var byKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < hosts.Count; i++)
        {
            var key = groupKey(hosts[i]);
            if (key == null) { groups.Add([i]); continue; }
            if (!byKey.TryGetValue(key, out var g)) { g = []; byKey[key] = g; groups.Add(g); }
            g.Add(i);
        }
        await Task.WhenAll(groups.Select(async g =>
        {
            var next = 0;
            var verdict = AuthVerdict.Unknown;
            HostEntry? pilot = null;
            if (g.Count > 1)
            {
                for (var n = 0; n < MaxPilots && next < g.Count && verdict == AuthVerdict.Unknown; n++)
                {
                    var i = g[next++];
                    var (r, v) = await run(hosts[i]).ConfigureAwait(false);
                    results[i] = r;
                    verdict = v;
                    pilot = hosts[i];
                }
            }
            var rest = g.Skip(next).ToList();
            if (verdict == AuthVerdict.Rejected)
            {
                foreach (var i in rest)
                    results[i] = new ExecResult(hosts[i], false, null, "",
                        $"같은 계정 인증 실패로 건너뜀 — {pilot!.DisplayName} 에서 이 계정(사용자명·비밀번호/키)의 인증이 거부돼, 계정 잠금을 막으려고 같은 계정의 나머지 서버에는 보내지 않았습니다. 계정 정보를 확인한 뒤 다시 실행하세요.", 0);
            }
            else
            {
                await Task.WhenAll(rest.Select(async i => { results[i] = (await run(hosts[i]).ConfigureAwait(false)).Result; })).ConfigureAwait(false);
            }
        })).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// 접속 주소 시도 순서: 기본은 사설 → 공인, 호스트가 "공인 IP 사용"(UsePublicIp)이고 공인 IP 가 있으면 공인 → 사설.
    /// 연결이 안 될 때만 다음 주소로 넘어간다 (인증 실패·호스트키 불일치는 바로 중단)
    /// </summary>
    public static List<string> AddressOrder(HostEntry h)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        static string Key(string? a)
        {
            var s = a ?? "";
            var c = SshAuth.CanonicalHost(s);
            return c.Length > 0 ? c : s.Trim().ToLowerInvariant();
        }
        void Add(string? a)
        {
            if (string.IsNullOrWhiteSpace(a)) return;
            if (seen.Add(Key(a))) list.Add(a);
        }
        var preferPublic = h.HasPublicIp &&
            (!string.IsNullOrWhiteSpace(h.OriginalAddress)
                ? string.Equals(Key(h.Address), Key(h.PublicIp!), StringComparison.Ordinal)
                : h.UsePublicIp);
        if (preferPublic)
        {
            Add(h.PublicIp);
            Add(h.PrivateIp);
            Add(h.OriginalAddress);
            Add(h.Address);
        }
        else
        {
            Add(h.PrivateIp);
            Add(h.Address);
            Add(h.OriginalAddress);
            Add(h.PublicIp);
        }
        return list;
    }

    /// <summary>
    /// 열린 터미널 탭의 SSH 연결 위에 exec 채널을 열어 실행한다. 연결은 터미널 것이라 닫지 않는다.
    /// 탭 연결이 그사이 끊겼으면 null — 호출하는 쪽이 새 연결로 넘어간다 (명령은 아직 실행되지 않았음).
    /// 채널 열기 실패(서버의 세션 수 제한 등)를 포함해 Execute 이후의 오류는 결과로 돌려주고 다시 실행하지 않는다
    /// </summary>
    private static ExecResult? RunShared(HostEntry h, SshClient client, string user, string command, int timeoutSec, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        SshCommand cmd;
        try
        {
            if (!client.IsConnected) return null;
            cmd = client.CreateCommand(command);
        }
        catch { return null; }
        using (cmd)
        {
            var note = $"열린 터미널 탭의 연결로 실행 — 계정 {user}";
            if (ct.IsCancellationRequested) return new ExecResult(h, false, null, "", "취소되어 실행하지 않았습니다.", sw.ElapsedMilliseconds, note);
            try
            {
                var r = ExecCapped(cmd, timeoutSec, ct);
                return new ExecResult(h, r.Failure == null && r.Exit == 0, r.Failure == null ? r.Exit : null, r.Output,
                    JoinError(r.Failure, r.Error), sw.ElapsedMilliseconds, note);
            }
            catch (Exception ex)
            {
                // 채널을 열기 전에 실패했을 수도, 실행 중에 끊겼을 수도 있어 새 연결로 다시 실행하지 않는다 (중복 실행 방지)
                return new ExecResult(h, false, null, "", "실행 중 오류 — " + ex.Message, sw.ElapsedMilliseconds, note);
            }
        }
    }

    internal static string TunnelTargetAddress(HostEntry h) => h.EffectiveAddress;

    private static ExecResult RunOne(HostEntry h, string command, int timeoutSec, CancellationToken ct, AuthOutcome? outcome = null)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (string.IsNullOrWhiteSpace(h.Username) || (string.IsNullOrEmpty(h.Password) && !h.HasKey && !SshAuth.HasDefaultKeyFiles()))
                return new ExecResult(h, false, null, "", "저장된 계정 정보가 없습니다 (호스트 또는 클라우드 프로필 설정에 계정 저장 필요)", sw.ElapsedMilliseconds);

            // 점프 서버(ProxyJump)를 거치면 터널로 EffectiveAddress 에만 (비대화형 — 점프 서버가 OTP 를 요구하면 실패)
            var tunnelAddr = TunnelTargetAddress(h);
            JumpTunnel? tunnel = null;
            try { tunnel = h.Jump is { } jump ? JumpTunnel.Open(jump, tunnelAddr, h.Port, null, SshAuth.VerifyAcceptNew) : null; }
            catch (JumpTunnelException jex)
            {
                // 점프 서버의 인증 거부·인증 단계 끊김 — 같은 점프 서버에 같은 계정으로 가는 묶음의 나머지도 같은 실패를 점프 서버에 보내게 되므로 거부로 알린다
                if (outcome != null && jex.RejectsAccount) outcome.Value = AuthVerdict.Rejected;
                return new ExecResult(h, false, null, "", jex.Message, sw.ElapsedMilliseconds);
            }
            using var tunnelScope = tunnel;

            // 시도 순서: 사설 IP → 공인 IP (호스트가 공인 IP 사용이면 반대). 연결이 안 될 때만 다음 주소로 (인증 실패·호스트키 불일치는 바로 중단)
            SshClient? client = null;
            var errors = new List<string>();
            string usedAddress = "";
            foreach (var addr in tunnel != null ? [tunnelAddr] : AddressOrder(h))
            {
                // 취소됐으면 다음 주소로 접속하지 않는다
                if (ct.IsCancellationRequested) return new ExecResult(h, false, null, "", "취소되어 실행하지 않았습니다.", sw.ElapsedMilliseconds);
                var bannerGen = SshServerOs.ProbeGeneration(h.Id);
                var target = h.Clone();
                target.Address = addr;
                var info = new AuthBuildInfo();
                var c = new SshClient(SshAuth.Build(target, h.Username, h.Password, tunnel: tunnel, info: info));
                string? hostKeyError = null;
                var reachedAuth = false;
                // 비대화형이므로 처음 보는 서버는 저장 후 신뢰(accept-new), 저장값과 다르면 거부.
                // 사본의 주소를 바꿨으므로 원래 호스트의 주소들(Address · PrivateIp · PublicIp)도 같은 서버의 다른 주소로 비교한다
                c.HostKeyReceived += (_, e) =>
                {
                    hostKeyError = SshAuth.VerifyAcceptNew(target, e, OriginalAddresses(h));
                    e.CanTrust = hostKeyError == null;
                    if (e.CanTrust) reachedAuth = true;
                };
                try
                {
                    c.Connect();
                    if (outcome != null) outcome.Value = AuthVerdict.Accepted;
                    if (reachedAuth && hostKeyError == null)
                        SshServerOs.Report(h, c, bannerGen, addr, target.Port, h.JumpHostId);
                    client = c;
                    usedAddress = addr;
                    break;
                }
                catch (Exception ex)
                {
                    // 배너는 인증 전에 받으므로 인증(OTP 요구 등)에서 실패해도 서버 OS 는 기억한다 (호스트키 검증 통과 후에만)
                    if (reachedAuth && hostKeyError == null)
                        SshServerOs.Report(h, c, bannerGen, addr, target.Port, h.JumpHostId);
                    SshAuth.DisposeClient(c);
                    if (hostKeyError != null) return new ExecResult(h, false, null, "", $"{addr}: {hostKeyError}", sw.ElapsedMilliseconds);
                    if (ex is SshAuthenticationException)
                    {
                        // 저장된 비밀번호를 보낸 뒤의 인증 실패는 모두 "계정 거부" — 아무 자격도 보내기 전의 실패(OTP 질문만 등)는 이 서버만의 문제일 수 있다
                        if (outcome != null) outcome.Value = ClassifyAuthFailure(ex, info.PasswordSent, h.HasKey);
                        return new ExecResult(h, false, null, "", $"{addr}: 인증 실패 — {ex.Message}{KeyPassphraseNote(info)}", sw.ElapsedMilliseconds);
                    }
                    // 호스트키를 받은 뒤(인증 단계)의 시간 초과·끊김(인증 시도 횟수 초과 포함)은 다른 주소로 다시 시도하지 않는다 — 같은 계정으로 인증이 한 번 더 나가 잠금 위험.
                    // 저장된 비밀번호를 이미 보냈다면(또는 저장 키로 시도 횟수를 넘겼다면) 같은 계정의 나머지 서버에도 보내지 않는다 (ClassifyAuthFailure)
                    if (SshFailure.IsPermanent(ex, reachedAuth))
                    {
                        if (outcome != null) outcome.Value = ClassifyAuthFailure(ex, info.PasswordSent, h.HasKey);
                        return new ExecResult(h, false, null, "", $"{addr}: 인증 단계에서 실패 — {ex.Message} (다른 주소로 재시도하지 않음){KeyPassphraseNote(info)}", sw.ElapsedMilliseconds);
                    }
                    errors.Add($"{addr} {ex.Message}");
                }
            }
            if (client == null) return new ExecResult(h, false, null, "", "SSH 연결 실패 — " + string.Join(" / ", errors), sw.ElapsedMilliseconds);
            try
            {
                var note = errors.Count > 0 ? $"[{usedAddress} 로 실행 — 앞선 시도 실패: {string.Join(" / ", errors)}]\n" : "";
                // 접속하는 동안 취소됐으면 명령을 보내지 않는다
                if (ct.IsCancellationRequested) return new ExecResult(h, false, null, "", "취소되어 실행하지 않았습니다.", sw.ElapsedMilliseconds);

                using var cmd = client.CreateCommand(command);
                var r = ExecCapped(cmd, timeoutSec, ct);
                try { client.Disconnect(); } catch { }
                return new ExecResult(h, r.Failure == null && r.Exit == 0, r.Failure == null ? r.Exit : null, r.Output,
                    Trim(note + JoinError(r.Failure, r.Error)).Trim(), sw.ElapsedMilliseconds);
            }
            finally
            {
                SshAuth.DisposeClient(client);
            }
        }
        catch (Exception ex)
        {
            return new ExecResult(h, false, null, "", ex.Message, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>호스트의 원래 주소들 — 접속용 사본의 Address 를 바꿔 호스트키를 확인할 때 같은 서버의 다른 주소로 비교한다</summary>
    internal static string?[] OriginalAddresses(HostEntry h) => [h.OriginalAddress, h.Address, h.PrivateIp, h.PublicIp];

    /// <summary>저장된 비밀번호를 키 암호로 썼다면 실패 메시지에 덧붙일 안내 (Claude 가 읽음)</summary>
    internal static string KeyPassphraseNote(AuthBuildInfo info) => info.PasswordUsedAsKeyPassphrase
        ? "\n저장된 비밀번호를 SSH 키의 암호로 사용해 서버 비밀번호로는 보내지 않았습니다. 서버 비밀번호가 따로 있으면 호스트·Vault 에 키 암호를 따로 저장하고 비밀번호 칸에는 서버 비밀번호를 저장하세요."
        : "";

    private static string JoinError(string? failure, string error) =>
        (failure == null ? error : error.Trim().Length > 0 ? failure + "\n" + error : failure).Trim();

    /// <summary>출력(stdout+stderr)이 이만큼을 넘으면 명령을 중단한다 — 결과로는 앞뒤 일부만 돌려주므로 더 받아도 쓸모가 없다</summary>
    internal const long HardCapBytes = 64L * 1024 * 1024;

    /// <summary>
    /// 명령을 실행하며 stdout/stderr 를 흘려 읽는다 (앞·뒷부분만 메모리에 남김 — 큰 출력도 메모리가 일정).
    /// 시간 초과·취소·출력 한도 초과·신호 종료면 Failure 에 사유를 담는다 (앞의 셋은 원격 명령에 중단 신호(SIGTERM)를 보냄).
    /// 그 밖의 오류(연결 끊김 등)는 예외로 던진다
    /// </summary>
    private static (int? Exit, string Output, string Error, string? Failure) ExecCapped(SshCommand cmd, int timeoutSec, CancellationToken ct)
    {
        cmd.CommandTimeout = TimeSpan.FromSeconds(timeoutSec);
        var stdout = new OutputCollector();
        var stderr = new OutputCollector();
        var exceeded = 0;
        // 시간 초과는 SSH.NET 이 원격 명령에 SIGTERM 을 보낸다 (CommandTimeout).
        // 사용자 취소는 토큰을 SSH.NET 에 넘기지 않고 직접 CancelAsync 를 스레드 풀에서 부른다 — 토큰을 넘기면 cts.Cancel() 을 부른 스레드
        // (실행 중 표시줄의 취소 버튼 = UI 스레드)에서 명령마다 CancelAsync 가 신호 응답을 최대 0.5초씩 기다려 서버 수만큼 화면이 멈춘다.
        // CancelAsync 는 이 명령 채널에만 신호를 보내고 닫는다 — 공유한 터미널 탭의 SSH 연결(세션)은 끊지 않는다
        var exec = cmd.ExecuteAsync();
        using var cancelReg = ct.Register(() => Task.Run(() => { try { cmd.CancelAsync(); } catch { } }));
        Task Pump(System.IO.Stream s, OutputCollector c) => Task.Factory.StartNew(() =>
        {
            var buf = new byte[16384];
            try
            {
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    c.Add(buf.AsSpan(0, n));
                    if (stdout.Total + stderr.Total > HardCapBytes && Interlocked.Exchange(ref exceeded, 1) == 0)
                        try { cmd.CancelAsync(); } catch { }
                }
            }
            catch (ObjectDisposedException) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var pumps = new[] { Pump(cmd.OutputStream, stdout), Pump(cmd.ExtendedOutputStream, stderr) };
        string? failure = null;
        int? exit = null;
        try
        {
            exec.GetAwaiter().GetResult();
            exit = cmd.ExitStatus;
            // 신호로 끝나 종료 코드가 없으면 실패로 본다
            if (exit == null) failure = cmd.ExitSignal is { Length: > 0 } sig ? $"신호 {sig} 로 종료됐습니다." : "종료 코드를 받지 못했습니다.";
        }
        catch (SshOperationTimeoutException) { failure = $"{timeoutSec}초 안에 끝나지 않아 중단했습니다 (원격 명령에 중단 신호를 보냄)."; }
        catch (OperationCanceledException) when (Volatile.Read(ref exceeded) == 1)
        {
            failure = $"출력이 {HardCapBytes / 1024 / 1024}MB 를 넘어 중단했습니다 (원격 명령에 중단 신호를 보냄). 출력을 줄이는 명령으로 다시 실행하세요.";
        }
        catch (OperationCanceledException) { failure = "사용자가 취소해 중단했습니다 (원격 명령에 중단 신호를 보냄)."; }
        finally
        {
            // 명령이 끝나면(어떤 경로든) SSH.NET 이 출력 스트림을 닫아 읽기가 끝난다. 혹시 닫히지 않은 경로가 있어도
            // 읽기 스레드가 남지 않게 여기서도 닫는다 (PipeStream 은 닫힌 뒤에도 남은 데이터는 끝까지 읽힌다)
            try { cmd.OutputStream.Dispose(); cmd.ExtendedOutputStream.Dispose(); } catch { }
            try { Task.WaitAll(pumps, TimeSpan.FromSeconds(5)); } catch { }
        }
        return (exit, stdout.Text(MaxOutput), stderr.Text(MaxOutput), failure);
    }

    /// <summary>
    /// 비대화형 SFTP 연결 (Claude sftp_* 도구용). 사설 → 공인 주소 순으로, 연결 실패일 때만 다음 주소.
    /// 인증 실패·호스트키 불일치는 바로 중단한다. 실패하면 사유를 담은 InvalidOperationException.
    /// </summary>
    public static SftpClient OpenSftp(HostEntry h, int timeoutSec = 15)
    {
        if (string.IsNullOrWhiteSpace(h.Username) || (string.IsNullOrEmpty(h.Password) && !h.HasKey && !SshAuth.HasDefaultKeyFiles()))
            throw new InvalidOperationException("저장된 계정 정보가 없습니다 (호스트·Vault·클라우드 프로필 설정에 계정 저장 필요)");
        var errors = new List<string>();
        // 점프 서버를 거치면 터널을 SFTP 클라이언트가 닫힐 때 함께 닫는다
        var tunnelAddr = TunnelTargetAddress(h);
        var tunnel = h.Jump is { } jump ? JumpTunnel.Open(jump, tunnelAddr, h.Port, null, SshAuth.VerifyAcceptNew) : null;
        foreach (var addr in tunnel != null ? [tunnelAddr] : AddressOrder(h))
        {
            var bannerGen = SshServerOs.ProbeGeneration(h.Id);
            var target = h.Clone();
            target.Address = addr;
            TunneledSftpClient c;
            var info = new AuthBuildInfo();
            ConnectionInfo? connInfo = null;
            // 계정 정보(키 읽기 등)에서 실패해도 점프 터널을 남기지 않는다
            // OperationTimeout 은 연결(서브시스템 열기·초기화) 전에 — 기본값 무제한이면 응답 없는 서버에서 스레드가 영원히 멈춘다
            try
            {
                connInfo = SshAuth.Build(target, h.Username, h.Password, timeoutSec, tunnel: tunnel, info: info);
                c = new TunneledSftpClient(connInfo, tunnel) { OperationTimeout = SharedSftpClient.RequestTimeout };
            }
            catch
            {
                (connInfo as IDisposable)?.Dispose();
                tunnel?.Dispose();
                throw;
            }
            string? hostKeyError = null;
            var reachedAuth = false;
            // 사본의 주소를 바꿨으므로 원래 호스트의 주소들도 같은 서버의 다른 주소로 비교한다
            c.HostKeyReceived += (_, e) =>
            {
                hostKeyError = SshAuth.VerifyAcceptNew(target, e, OriginalAddresses(h));
                e.CanTrust = hostKeyError == null;
                if (e.CanTrust) reachedAuth = true;
            };
            try
            {
                c.Connect();
                if (reachedAuth && hostKeyError == null)
                    SshServerOs.Report(h, c, bannerGen, addr, target.Port, h.JumpHostId);
                return c;
            }
            catch (Exception ex)
            {
                if (reachedAuth && hostKeyError == null)
                    SshServerOs.Report(h, c, bannerGen, addr, target.Port, h.JumpHostId);
                SshAuth.DisposeClient(c);
                if (hostKeyError != null) throw new InvalidOperationException($"{addr}: {hostKeyError}");
                if (ex is SshAuthenticationException) throw new InvalidOperationException($"{addr}: 인증 실패 — {ex.Message}{KeyPassphraseNote(info)}");
                // 인증 단계의 시간 초과·끊김은 다른 주소로 다시 시도하지 않는다 (같은 계정으로 인증이 한 번 더 나감)
                if (SshFailure.IsPermanent(ex, reachedAuth))
                    throw new InvalidOperationException($"{addr}: 인증 단계에서 실패 — {ex.Message} (다른 주소로 재시도하지 않음)");
                errors.Add($"{addr} {ex.Message}");
            }
        }
        throw new InvalidOperationException("SFTP 연결 실패 — " + string.Join(" / ", errors));
    }

    /// <summary>점프 서버 터널을 쓰는 SFTP 연결 — 닫을 때 터널과 소유한 ConnectionInfo 도 닫는다</summary>
    private sealed class TunneledSftpClient : SftpClient
    {
        private readonly IDisposable? _ownedInfo;
        private readonly JumpTunnel? _tunnel;

        public TunneledSftpClient(ConnectionInfo info, JumpTunnel? tunnel) : base(info)
        {
            _ownedInfo = info as IDisposable;
            _tunnel = tunnel;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                try { _ownedInfo?.Dispose(); } catch { }
                try { _tunnel?.Dispose(); } catch { }
            }
        }
    }

    private static string Trim(string? s)
    {
        s ??= "";
        return ClipOutput(s, MaxOutput);
    }
}

/// <summary>
/// 명령 출력 수집: 앞부분과 뒷부분만 메모리에 두고 가운데는 버린다 (몇 GB 출력도 메모리 일정).
/// 여러 스레드에서 Add · Text 를 불러도 된다
/// </summary>
internal sealed class OutputCollector(int headBytes = 8 * 1024, int tailBytes = 24 * 1024)
{
    private readonly object _gate = new();
    private readonly byte[] _head = new byte[headBytes];
    private int _headLen;
    private readonly byte[] _tail = new byte[tailBytes];
    private int _tailStart, _tailLen;
    private long _total;

    /// <summary>지금까지 받은 전체 바이트 수</summary>
    public long Total { get { lock (_gate) return _total; } }

    public void Add(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            _total += data.Length;
            var n = Math.Min(data.Length, _head.Length - _headLen);
            if (n > 0) { data[..n].CopyTo(_head.AsSpan(_headLen)); _headLen += n; data = data[n..]; }
            if (data.Length == 0 || _tail.Length == 0) return;
            if (data.Length >= _tail.Length)
            {
                data[^_tail.Length..].CopyTo(_tail);
                _tailStart = 0;
                _tailLen = _tail.Length;
                return;
            }
            // 링 버퍼: 끝 위치부터 쓰고 넘치면 앞으로 감는다. 꽉 차면 가장 오래된 바이트부터 밀려난다
            var end = (_tailStart + _tailLen) % _tail.Length;
            var first = Math.Min(data.Length, _tail.Length - end);
            data[..first].CopyTo(_tail.AsSpan(end));
            data[first..].CopyTo(_tail);
            var len = _tailLen + data.Length;
            if (len > _tail.Length) { _tailStart = (_tailStart + len - _tail.Length) % _tail.Length; len = _tail.Length; }
            _tailLen = len;
        }
    }

    /// <summary>UTF-8 텍스트로 (maxChars 자 근처. 넘치면 앞 1/4 · 뒤 3/4 와 생략 표시)</summary>
    public string Text(int maxChars)
    {
        lock (_gate)
        {
            var tail = new byte[_tailLen];
            var first = Math.Min(_tailLen, _tail.Length - _tailStart);
            Array.Copy(_tail, _tailStart, tail, 0, first);
            Array.Copy(_tail, 0, tail, first, _tailLen - first);
            var skipped = _total - _headLen - _tailLen;
            if (skipped <= 0)
            {
                var all = new byte[_headLen + _tailLen];
                Array.Copy(_head, all, _headLen);
                Array.Copy(tail, 0, all, _headLen, tail.Length);
                return SshExec.ClipOutput(Encoding.UTF8.GetString(all), maxChars);
            }
            // 가운데를 버렸으면 경계에서 잘린 UTF-8 글자를 버린다 (앞부분 끝의 미완성 글자, 뒷부분 맨 앞의 이어지는 바이트)
            var head = Encoding.UTF8.GetString(_head, 0, _headLen).TrimEnd('�');
            var skip = 0;
            while (skip < tail.Length && skip < 3 && (tail[skip] & 0xC0) == 0x80) skip++;
            var tailText = Encoding.UTF8.GetString(tail, skip, tail.Length - skip);
            var headChars = maxChars / 4;
            var tailChars = maxChars - headChars;
            if (head.Length > headChars)
            {
                var k = headChars;
                if (k > 0 && char.IsHighSurrogate(head[k - 1])) k--;
                head = head[..k];
            }
            if (tailText.Length > tailChars)
            {
                var k = tailText.Length - tailChars;
                if (char.IsLowSurrogate(tailText[k])) k++;
                tailText = tailText[k..];
            }
            return head + $"\n... (출력이 길어 가운데 생략 — 전체 {_total:N0}바이트) ...\n" + tailText;
        }
    }
}
