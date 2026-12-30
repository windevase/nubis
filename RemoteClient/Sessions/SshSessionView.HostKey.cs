using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Nubis;

/// <summary>SSH 탭: 호스트키 확인 (대상 서버·점프 서버)</summary>
public sealed partial class SshSessionView
{
    private enum HostKeyDecision { Trusted, AcceptedAfterPrompt, Rejected }

    private void OnHostKey(object? sender, HostKeyEventArgs e)
    {
        // _host.Address 는 공인 IP 재시도 때 바뀌므로, 원래 주소(사설 등)에 저장된 키와도 비교하도록 원래 주소 목록을 넘긴다
        var d = CheckHostKey(_host, e, HostAddresses());
        if (d == HostKeyDecision.AcceptedAfterPrompt) _hostKeyAccepted = true;
        if (d == HostKeyDecision.Rejected) _hostKeyRejected = true;
        e.CanTrust = d != HostKeyDecision.Rejected;
    }

    /// <summary>
    /// 점프 서버 호스트키 확인 — 대상 서버와 같은 정책(설정 SshHostKeyPrompt, 바뀐 키 경고·거부 기록)을 점프 서버 자신의 주소:포트 기준으로.
    /// JumpTunnel.Open 의 verifyHostKey (거부 사유, 신뢰하면 null)
    /// </summary>
    private string? VerifyJumpHostKey(HostEntry jump, HostKeyEventArgs e) =>
        CheckHostKey(jump, e) == HostKeyDecision.Rejected ? L.T("호스트키를 신뢰하지 않았습니다.") : null;

    /// <summary>대화형 호스트키 확인 (h = 대상 서버 또는 점프 서버). SSH.NET 의 백그라운드 스레드에서 호출되므로 창은 Dispatcher 로</summary>
    /// <param name="originalAddresses">같은 서버의 원래 주소들 (대상 서버만 — 접속용 사본의 Address 를 바꿔 쓰는 경우). 점프 서버는 null</param>
    private HostKeyDecision CheckHostKey(HostEntry h, HostKeyEventArgs e, System.Collections.Generic.IEnumerable<string?>? originalAddresses = null)
    {
        var key = SshAuth.HostKeyId(h);
        var fp = SshAuth.Fingerprint(e);
        var known = KnownHostStore.Get(key);

        // OpenSSH 의 known_hosts 를 참고 — 폐기(@revoked)된 키는 Nubis 에 저장된 키와 같아도 항상 거부한다
        var openSsh = OpenSshKnownHosts.Check(h, e.HostKey, originalAddresses);
        if (openSsh == OpenSshKnownHosts.Verdict.Revoked)
        {
            _term.Info(L.F("OpenSSH known_hosts 에 폐기(@revoked)된 호스트키라 연결하지 않습니다: {0}", fp), "31");
            return HostKeyDecision.Rejected;
        }
        if (known == fp) return HostKeyDecision.Trusted;

        // 일치·불일치는 Nubis 가 처음 보는 서버일 때만 참고 — ssh 로 이미 신뢰한 키면 묻지 않고, 다른 키면 바뀐 키처럼 경고.
        // Nubis 가 아는 서버는 저장된 값(또는 거부 기록) 기준으로 판단한다
        if (known != null && (!KnownHostStore.IsRejected(known) || openSsh == OpenSshKnownHosts.Verdict.Match))
            openSsh = OpenSshKnownHosts.Verdict.Unknown;

        // 이 주소로는 처음이지만 같은 서버의 다른 주소(사설·공인 IP)에 저장된 키가 있으면 OpenSSH 보다 먼저 비교한다
        // (사설 IP 로 신뢰한 서버에 공인 IP 로 재시도할 때 다른 키를 처음 보는 서버처럼 자동 신뢰하거나 OpenSSH 로 덮지 않게)
        var sibling = known == null
            ? SshAuth.CheckSiblingKeys(h, fp, originalAddresses) : (SshAuth.SiblingVerdict.Unknown, null, null);
        if (sibling.Verdict == SshAuth.SiblingVerdict.Match)
        {
            KnownHostStore.Set(key, fp);
            _term.Info(L.F("같은 서버의 다른 주소({0})에서 신뢰한 호스트키: {1}", sibling.Id, fp));
            return HostKeyDecision.Trusted;
        }
        // 비교한 저장값이 어느 주소의 것인지 확인 창에 함께 보인다 (이 주소에는 저장된 값이 없다)
        var knownFrom = key;
        if (sibling.Verdict == SshAuth.SiblingVerdict.Mismatch)
        {
            known = sibling.Known;          // 아래에서 "바뀐 키" 경고로 묻는다
            knownFrom = $"{key} ← {sibling.Id}";
            openSsh = OpenSshKnownHosts.Verdict.Unknown;
        }
        else if (sibling.Verdict == SshAuth.SiblingVerdict.Rejected)
        {
            known = KnownHostStore.RejectedMark(fp);   // 전에 거부한 키 — 다시 묻는다
            if (openSsh == OpenSshKnownHosts.Verdict.Match) openSsh = OpenSshKnownHosts.Verdict.Unknown;
        }
        else if (sibling.Verdict == SshAuth.SiblingVerdict.OtherType)
        {
            openSsh = OpenSshKnownHosts.Verdict.Unknown;
        }

        if (known == null && sibling.Verdict == SshAuth.SiblingVerdict.Unknown && openSsh == OpenSshKnownHosts.Verdict.Match)
        {
            KnownHostStore.Set(key, fp);
            _term.Info(L.F("OpenSSH known_hosts 에서 신뢰한 호스트키: {0} {1}", key, fp));
            return HostKeyDecision.Trusted;
        }

        // 다른 주소에 신뢰한 키가 있는데 형식만 다름 · OpenSSH known_hosts 에 다른 형식의 키가 있음 — 같은 서버인지 확인할 수 없으므로 설정(SshHostKeyPrompt)과 무관하게 항상 묻는다
        var openSshOtherType = openSsh == OpenSshKnownHosts.Verdict.OtherType;
        var otherType = sibling.Verdict == SshAuth.SiblingVerdict.OtherType || openSshOtherType;

        // 처음 보는 서버: 설정이 꺼져 있으면(기본) 확인 없이 저장하고 접속 (ssh 의 StrictHostKeyChecking=accept-new)
        // 저장된 키와 다른 경우(중간자 공격 가능)·다른 주소의 키와 형식이 다른 경우와 사용자가 전에 거부한 키는 아래에서 항상 묻는다
        if (known == null && openSsh == OpenSshKnownHosts.Verdict.Unknown && !otherType && !SettingsStore.Current.SshHostKeyPrompt)
        {
            KnownHostStore.Set(key, fp);
            _term.Info(L.F("새 호스트키 저장: {0} {1}", key, fp));
            return HostKeyDecision.Trusted;
        }
        // 사용자가 전에 거부한 키는 "아직 신뢰 안 함" 으로 보고 다시 묻는다
        if (known != null && KnownHostStore.IsRejected(known)) known = null;

        var (title, msg, detail, icon) = openSsh == OpenSshKnownHosts.Verdict.Unreadable
            ? (L.T("OpenSSH known_hosts 를 읽을 수 없습니다"),
               L.T("OpenSSH(known_hosts) 파일을 읽을 수 없어(잠금 또는 링크/리파스 포인트) 폐기(@revoked)된 키와 이전에 저장한 키를 확인할 수 없습니다.\n그래도 이 키를 신뢰하고 접속할까요?"),
               $"{key}\n{fp}", MessageBoxImage.Warning)
            : openSsh == OpenSshKnownHosts.Verdict.Mismatch
            ? (L.T("호스트키가 바뀌었습니다"),
               L.T("OpenSSH(known_hosts)에 저장된 이 서버의 키와 다릅니다. 서버를 다시 설치했거나 IP 가 다른 서버로 바뀐 경우가 아니라면 중간자 공격일 수 있습니다.\n그래도 이 키를 신뢰하고 접속할까요?"),
               $"{key}\n{fp}", MessageBoxImage.Warning)
            : openSshOtherType
            ? (L.T("호스트키 형식이 다릅니다"),
               L.T("OpenSSH(known_hosts)에 이미 다른 형식의 호스트키가 등록돼 있어 같은 서버인지 확인할 수 없습니다. 서버의 키 종류가 바뀌었거나 다른 서버(중간자 공격)일 수 있습니다.\n그래도 이 키를 신뢰하고 접속할까요?"),
               $"{key}\n{fp}", MessageBoxImage.Warning)
            : otherType
            ? (L.T("호스트키 형식이 다릅니다"),
               L.F("같은 서버의 다른 주소({0})에는 다른 형식의 호스트키가 신뢰돼 있어 같은 서버인지 확인할 수 없습니다. 서버의 키 종류가 바뀌었거나 다른 서버(중간자 공격)일 수 있습니다.\n그래도 이 키를 신뢰하고 접속할까요?", sibling.Id),
               L.F("{0}\n다른 주소의 저장값: {1}\n현재 값:   {2}", key, sibling.Known, fp), MessageBoxImage.Warning)
            : known == null
            ? (L.T("처음 접속하는 서버입니다"),
               L.F("{0} 서버의 호스트키를 신뢰하고 저장할까요?\n다음 접속부터는 묻지 않습니다.", ApprovalDialog.ShowSeparators(McpHelpers.VisibleControlChars(h.DisplayName)).Replace("\n", "\\n")),
               $"{key}\n{fp}", MessageBoxImage.Question)
            : (L.T("호스트키가 바뀌었습니다"),
               L.T("저장된 값과 다릅니다. 서버를 다시 설치했거나 IP 가 다른 서버로 바뀐 경우가 아니라면 중간자 공격일 수 있습니다.\n그래도 새 키로 교체하고 접속할까요?"),
               L.F("{0}\n저장된 값: {1}\n현재 값:   {2}", knownFrom, known, fp), MessageBoxImage.Warning);

        var ok = AskSerialized<bool?>(() =>
        {
            if (_closed) return null;
            var res = Dialog.Show(Window.GetWindow(this), msg, title, MessageBoxButton.YesNo, icon, detail);
            return _closed ? null : res == MessageBoxResult.Yes;
        });
        if (ok == true)
        {
            KnownHostStore.Set(key, fp);
            return HostKeyDecision.AcceptedAfterPrompt;
        }
        // 거부한 키는 기록해 둔다 — Claude 일괄 실행·SFTP 의 "처음 보는 키 자동 신뢰" 가 이 키를 받아들이지 않도록.
        // 단 창이 닫혀 취소된 경우(ok == null)는 사용자가 거부한 것이 아니므로 기록하지 않는다
        if (ShouldRecordRejectedHostKey(ok, KnownHostStore.Get(key))) KnownHostStore.Set(key, KnownHostStore.RejectedMark(fp));
        return HostKeyDecision.Rejected;
    }

    /// <summary>호스트키를 REJECTED 로 기록할지: 사용자가 명시적으로 거부(false)했고 기존 저장값이 없을 때만</summary>
    internal static bool ShouldRecordRejectedHostKey(bool? accepted, string? existingKnown) =>
        accepted == false && existingKnown == null;
}
