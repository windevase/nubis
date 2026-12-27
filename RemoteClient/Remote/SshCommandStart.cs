using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Nubis;

/// <summary>SSH 명령을 시작하는 한 곳 (run_command · sudo SFTP · 서버 모니터가 함께 쓴다). cmd.ExecuteAsync 를 직접 부르지 않는다</summary>
internal static class SshCommandStart
{
    /// <summary>SshCommand 가 안에 들고 있는 작업 (SSH.NET 내부 필드 — 이름이 바뀌면 null 이고 로그만 한 줄 남는다)</summary>
    private static readonly FieldInfo? TaskField = typeof(SshCommand).GetField("_tcs", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// ExecuteAsync 를 부른다. 채널을 여는 중 탭이 닫히거나 응답이 없으면 Task 를 돌려주지 못하고 던지는데, 안에 만들어 둔 작업은 남아 cmd 를 해제할 때
    /// ObjectDisposedException 으로 끝난다 — 아무도 보지 않아 오류 로그에 "버려진 작업의 예외" 로 남으므로 여기서 본 것으로 한다 (예외는 그대로 던진다)
    /// </summary>
    internal static Task Run(SshCommand cmd)
    {
        try { return cmd.ExecuteAsync(); }
        catch
        {
            if (TaskField?.GetValue(cmd) is TaskCompletionSource<object> abandoned)
                _ = abandoned.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }
}
