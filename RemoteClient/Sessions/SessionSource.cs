using System;
using System.Collections.Generic;

namespace Nubis;

/// <summary>
/// 탭이 저장된 호스트를 다시 볼 수 있게 하는 연결점 (목록에 있는 호스트만).
/// Reload: 지금 저장된 호스트·Vault 기준 접속용 사본 — 다시 연결할 때 바뀐 계정을 반영한다.
/// CredentialSource: 그 계정이 어디서 왔는지 ("Vault 계정 'x'" 등) — 터미널 첫 줄에 보인다.
/// PromptAnswers / RememberAnswer: SSH 인증 질문에 기억해 둔 답 읽기·저장 (HostEntry.PromptAnswers).
/// SaveJumpCredentials: 점프 서버가 비밀번호 변경을 요구해 바꾼 새 비밀번호를 점프 서버 호스트(또는 그 Vault 계정)에 저장 (점프 서버 Id, 사용자명, 비밀번호).
/// </summary>
public sealed record SessionSource(
    Func<HostEntry?> Reload,
    Func<string?> CredentialSource,
    Func<IReadOnlyDictionary<string, string>?>? PromptAnswers = null,
    Action<string, string>? RememberAnswer = null,
    Action<Guid, string, string>? SaveJumpCredentials = null);

/// <summary>동시에 여러 SSH·RDP 탭이 연결할 때 모달 인증·호스트키 창이 겹쳐 뜨지 않도록 직렬화한다</summary>
internal static class SessionPromptGate
{
    public static readonly System.Threading.SemaphoreSlim Gate = new(1, 1);
}
