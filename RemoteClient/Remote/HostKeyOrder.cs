using System;
using System.Collections.Generic;
using System.Linq;
using Renci.SshNet;

namespace Nubis;

/// <summary>
/// 이미 아는 형식의 호스트키를 먼저 협상한다 (OpenSSH 와 같음). SSH.NET 의 기본 순서(ed25519 → ecdsa → rsa)를 그대로 쓰면,
/// 키를 여러 개 가진 서버에서 저장된 것과 다른 형식의 키를 받아 정상 서버가 "호스트키가 바뀜·형식이 다름" 으로 거부된다.
/// 순서만 바꾸고 검증 규칙은 그대로다 — 서버가 아는 형식을 내밀지 않으면 다음 형식으로 협상되고 예전처럼 경고·거부된다.
/// </summary>
internal static class HostKeyOrder
{
    public static void PreferKnownTypes(ConnectionInfo ci, HostEntry h, IEnumerable<string?>? originalAddresses)
    {
        try
        {
            var (first, second, third) = KnownTypes(h, originalAddresses);
            if (first.Count + second.Count + third.Count == 0) return;
            int Rank(string algorithm)
            {
                var type = KnownHostStore.KeyType(algorithm);
                return first.Contains(type) ? 0 : second.Contains(type) ? 1 : third.Contains(type) ? 2 : 3;
            }
            // OrderBy 는 안정 정렬 — 같은 묶음 안에서는 SSH.NET 의 기본 순서를 지킨다
            var order = ci.HostKeyAlgorithms.Keys.OrderBy(Rank).ToList();
            for (var i = 0; i < order.Count; i++) ci.HostKeyAlgorithms.SetPosition(order[i], i);
        }
        catch { /* 저장된 키를 읽지 못함 — 기본 순서로 협상하고, 믿을지는 연결 중의 호스트키 확인이 판단한다 */ }
    }

    /// <summary>
    /// 먼저 협상할 키 형식. 이 주소에 저장된 키가 있으면 그 형식만 (확인도 그 값으로만 한다). 처음 보는 주소면
    /// OpenSSH known_hosts 와 같은 서버의 다른 주소 양쪽에 있는 형식 → known_hosts → 다른 주소 순 (확인이 둘 다 보므로 겹치는 것이 먼저).
    /// </summary>
    private static (HashSet<string> First, HashSet<string> Second, HashSet<string> Third) KnownTypes(HostEntry h, IEnumerable<string?>? originalAddresses)
    {
        var known = KnownHostStore.Get(SshAuth.HostKeyId(h));
        if (known != null) return (TrustedType(known) is { } t ? [t] : [], [], []);
        var openSsh = OpenSshKnownHosts.TrustedTypes(h.Address, h.Port);
        var siblings = SshAuth.SiblingIds(h, originalAddresses).Select(KnownHostStore.Get).Select(TrustedType).OfType<string>().ToHashSet();
        return (openSsh.Intersect(siblings).ToHashSet(), openSsh, siblings);
    }

    private static string? TrustedType(string? known) =>
        known == null || known == KnownHostStore.UnavailableMark || KnownHostStore.IsRejected(known) ? null : SshAuth.FingerprintType(known);
}
