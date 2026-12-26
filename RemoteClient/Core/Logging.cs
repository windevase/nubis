using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nubis;

/// <summary>로그 파일이 너무 커지지 않도록 일정 크기를 넘으면 .1 로 넘긴다 (기본은 최근 2개 유지)</summary>
public static class LogFiles
{
    public const long MaxBytes = 5 * 1024 * 1024;

    /// <summary>.1 로 넘기지 못해 남겨 둔 시각 이름 파일의 최대 개수</summary>
    internal const int MaxStamped = 5;

    /// <param name="keep">넘긴 파일을 몇 개까지 둘지 (.1 이 가장 최근)</param>
    public static void Rotate(string path, int keep = 1)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < MaxBytes) return;
            // 먼저 시각 이름으로 옮긴다 — 로그 자체가 잠겨 옮길 수 없으면 여기서 끝나, 예전 파일(.1 · .2 …)만 밀려 사라지지 않는다
            var stamped = $"{path}.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
            File.Move(path, stamped, overwrite: false);
            try
            {
                for (var i = keep - 1; i >= 1; i--)
                    if (File.Exists($"{path}.{i}")) File.Move($"{path}.{i}", $"{path}.{i + 1}", overwrite: true);
                File.Move(stamped, path + ".1", overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // .1 이 뷰어 등에 잠겨 있으면(열린 방식에 따라 접근 거부로도 온다) 시각 이름 그대로 두고, 오래된 것부터 지운다
                PruneStamped(path);
            }
        }
        catch { }
    }

    private static void PruneStamped(string path)
    {
        var full = Path.GetFullPath(path);
        var name = Path.GetFileName(full);
        var stamped = Directory.GetFiles(Path.GetDirectoryName(full)!, name + ".*.bak")
            .Where(f => Path.GetFileName(f) is var n && n.Length == name.Length + 19 && n.AsSpan(name.Length + 1, 14).IndexOfAnyExceptInRange('0', '9') < 0)
            .OrderByDescending(f => f, StringComparer.Ordinal);
        foreach (var old in stamped.Skip(MaxStamped))
            try { File.Delete(old); } catch { }
    }
}

/// <summary>예상 밖 오류 기록 (error.log). 어느 스레드에서든 부를 수 있고 예외를 던지지 않는다</summary>
public static class ErrorLog
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppPaths.DataDir, "error.log");

    /// <returns>기록했으면 true</returns>
    public static bool Write(string text)
    {
        lock (Gate)
        {
            try
            {
                LogFiles.Rotate(FilePath);
                File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}\r\n\r\n");
                return true;
            }
            catch { return false; }
        }
    }
}

/// <summary>
/// Claude 가 요청한 실행 기록 (claude_audit.log). 다른 프로그램이 파일을 잠갔거나 디스크가 가득 차 쓰지 못하면 잠깐 다시 시도하고,
/// 그래도 안 되면 error.log 에 남긴 뒤 메모리에 두었다가 다음 기록 때(또는 종료할 때) 순서대로 먼저 쓴다. 사용자에게도 알린다 (<see cref="WriteFailed"/>).
/// </summary>
public static class AuditLog
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppPaths.DataDir, "claude_audit.log");

    /// <summary>넘긴 감사 로그(.1 ~ .5)를 몇 개까지 둘지</summary>
    internal const int KeepRotated = 5;

    private const int Attempts = 3;
    private const int RetryDelayMs = 40;   // UI 스레드에서도 불린다 — 길게 기다리지 않는다
    private const int MaxPendingEntries = 500;
    private const int MaxPendingChars = 4 * 1024 * 1024;

    // 아직 파일에 쓰지 못한 기록 (쓸 파일 → 항목). 밀려나는 오래된 항목도 error.log 에는 있다
    private static readonly List<(string Path, string Entry)> Pending = new();

    /// <summary>기록하지 못하기 시작했을 때 한 번 (다시 쓰게 된 뒤 또 실패하면 다시). 인자 = error.log 에는 남겼는지. 어느 스레드에서든 불린다</summary>
    public static event Action<bool>? WriteFailed;

    /// <summary>아직 claude_audit.log 에 쓰지 못한 기록이 있는지</summary>
    public static bool HasPending { get { lock (Gate) return Pending.Count > 0; } }

    public static void Write(string tool, IEnumerable<string> targets, string command, string outcome)
    {
        bool? failed = null;
        lock (Gate)
        {
            string entry;
            try { entry = Format(DateTime.Now, tool, targets, command, outcome); }
            catch { return; }
            // 이미 막혀 있으면 기록마다 기다리지 않게 한 번만 해 본다
            var wasFailing = Pending.Count > 0;
            Pending.Add((FilePath, entry));
            if (!TryFlush(wasFailing ? 1 : Attempts, out var error))
            {
                var logged = ErrorLog.Write($"claude_audit.log 에 쓰지 못한 감사 기록 ({error})\r\n{entry.TrimEnd()}");
                while (Pending.Count > 1 && (Pending.Count > MaxPendingEntries || Pending.Sum(p => (long)p.Entry.Length) > MaxPendingChars)) Pending.RemoveAt(0);
                if (!wasFailing) failed = logged;
            }
        }
        if (failed is { } inErrorLog)
            try { WriteFailed?.Invoke(inErrorLog); } catch { }
    }

    /// <summary>쓰지 못하고 남은 기록을 다시 써 본다 (앱 종료 때)</summary>
    public static void Flush()
    {
        lock (Gate) TryFlush(Attempts, out _);
    }

    /// <summary>Pending 을 순서대로 쓴다. Gate 안에서 부른다</summary>
    private static bool TryFlush(int attempts, out string error)
    {
        error = "";
        while (Pending.Count > 0)
        {
            // 로그인 전후로 데이터 폴더가 바뀌어도 원래 쓰려던 파일에 쓴다
            var path = Pending[0].Path;
            var count = Pending.TakeWhile(p => p.Path == path).Count();
            var text = string.Concat(Pending.Take(count).Select(p => p.Entry));
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    LogFiles.Rotate(path, KeepRotated);
                    File.AppendAllText(path, text);
                    break;
                }
                catch (Exception ex)
                {
                    error = ex.Message.Split('\n')[0].Trim();
                    if (attempt >= attempts) return false;
                    System.Threading.Thread.Sleep(RetryDelayMs);
                }
            }
            Pending.RemoveRange(0, count);
        }
        return true;
    }

    /// <summary>
    /// 로그 한 항목의 글자열. 줄 위조를 막기 위해 명령의 줄바꿈은 들여써 이어 붙이고, 단독 \r·ESC 등 제어 문자와 보이지 않는 문자는
    /// \xNN · \u{XXXX} 로 드러낸다 (\r 이 들어 있으면 로그 뷰어에서 줄이 덮어써지거나 새 항목처럼 보일 수 있다).
    /// 한 줄 항목(도구 · 결과 · 대상)은 줄바꿈도 \n 으로 드러낸다.
    /// </summary>
    internal static string Format(DateTime now, string tool, IEnumerable<string> targets, string command, string outcome)
    {
        static string OneLine(string s) => McpHelpers.VisibleControlChars(s ?? "").Replace("\n", "\\n");
        return $"[{now:yyyy-MM-dd HH:mm:ss}] {OneLine(tool)} | {OneLine(outcome)}\r\n" +
               $"  대상: {string.Join(", ", targets.Select(OneLine))}\r\n" +
               $"  명령: {McpHelpers.VisibleControlChars(command ?? "").Replace("\n", "\r\n        ")}\r\n\r\n";
    }
}
