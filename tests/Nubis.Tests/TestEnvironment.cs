using System;
using System.IO;
using Xunit.Sdk;

namespace Nubis.Tests;

/// <summary>
/// 환경(심볼릭 링크 권한 · 정션 · ssh-keygen)이 없어 확인을 건너뛰는 테스트용. 건너뛴 사실이 조용히 "통과" 로 묻히지 않게 한다:
/// 평소에는 경고를 남기고 반환하지만, CI 처럼 NUBIS_REQUIRE_FULL_TESTS=1 이면 실패시킨다 (보안 테스트가 실제로 돌았는지 보장)
/// </summary>
internal static class TestEnvironment
{
    internal const string RequireVariable = "NUBIS_REQUIRE_FULL_TESTS";

    /// <summary>건너뛰어도 되는 환경이면 반환 (호출한 쪽은 바로 return). 건너뛸 수 없는 환경이면 예외</summary>
    internal static void CannotRun(string reason) =>
        CannotRun(reason, Environment.GetEnvironmentVariable(RequireVariable) == "1");

    /// <summary>
    /// RemoteClient 아래의 소스 파일 내용 — 화면 · 연결이 있어야 불리는 코드가 어떤 판정을 쓰는지 볼 때만 (동작으로 볼 수 있으면 그렇게 한다).
    /// 빌드한 것만 옮겨 와 소스가 없으면 <see cref="CannotRun(string)"/> 뒤 null (부른 쪽은 바로 return). 소스는 있는데 그 파일만 없으면 예외
    /// </summary>
    internal static string? Source(params string[] parts) => Source(AppContext.BaseDirectory, Environment.GetEnvironmentVariable(RequireVariable) == "1", parts);

    internal static string? Source(string from, bool required, params string[] parts)
    {
        for (var dir = new DirectoryInfo(from); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "RemoteClient", "Nubis.csproj")))
                return File.ReadAllText(Path.Combine([dir.FullName, "RemoteClient", .. parts]));
        CannotRun("소스 트리가 없습니다: " + string.Join('/', parts), required);
        return null;
    }

    /// <summary>필수 여부를 인자로 받는 형태 — 프로세스 전체 환경 변수를 바꾸지 않고도 시험할 수 있다</summary>
    internal static void CannotRun(string reason, bool required)
    {
        if (required)
            throw new XunitException($"필요한 환경이 없어 테스트를 건너뛸 수 없습니다 ({RequireVariable}=1): {reason}");
        Console.Error.WriteLine($"[테스트 건너뜀] {reason}");
    }
}
