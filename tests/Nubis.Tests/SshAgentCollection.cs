using Xunit;

namespace Nubis.Tests;

/// <summary>
/// SshAgent.PipeOverride · SshAuth.DefaultKeyDir 를 바꾸는 테스트. 병렬 실행을 끈다 — collection 이 없는 테스트도 SshAuth.Build 로 에이전트에 묻기 때문에,
/// 같이 돌면 가짜 에이전트가 답할 요청을 가로채 서명이 60초 뒤 시간 초과로 끝난다
/// </summary>
[CollectionDefinition("ssh-agent", DisableParallelization = true)]
public class SshAgentCollection;
