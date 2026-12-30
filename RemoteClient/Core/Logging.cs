using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;

namespace Nubis;

/// <summary>로그 파일이 너무 커지지 않도록 일정 크기를 넘으면 .1 로 넘긴다 (최근 2개 유지)</summary>
public static class LogFiles
{
    public const long MaxBytes = 5 * 1024 * 1024;
    private static readonly object _lock = new();

    public static void Rotate(string path)
    {
        lock (_lock) RotateCore(path);
    }

    internal static void Append(string path, string text)
    {
        lock (_lock)
        {
            try
            {
                if (SecureTempFile.HasReparsePoint(path)) return;
                RotateCore(path);
                File.AppendAllText(path, text);
            }
            catch { }
        }
    }

    private static void RotateCore(string path)
    {
        try
        {
            if (SecureTempFile.HasReparsePoint(path)) return;
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < MaxBytes) return;
            var rotated = path + ".1";
            if (!SecureTempFile.HasReparsePoint(rotated))
            {
                try
                {
                    File.Move(path, rotated, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // .1 이 뷰어 등에 잠겨 있거나 권한이 없으면 타임스탬프 회전으로 로그 무한 증가 방지
                }
            }
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            var bak = UniqueBackupPath(path, stamp);
            File.Move(path, bak, overwrite: false);
        }
        catch { }
    }

    internal static string UniqueBackupPath(string path, string stamp)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(parent) || SecureTempFile.HasReparsePoint(parent))
            throw new IOException("Refusing to write through a reparse point.");
        var baseBak = $"{path}.{stamp}";
        var bak = $"{baseBak}.bak";
        for (var n = 2; File.Exists(bak) || Directory.Exists(bak) || SecureTempFile.HasReparsePoint(bak); n++)
        {
            if (n > 10_000 || SecureTempFile.HasReparsePoint(parent))
                throw new IOException("Unable to allocate a non-reparse log backup path.");
            bak = $"{baseBak}-{n}.bak";
        }
        return bak;
    }
}

/// <summary>Claude 가 요청한 실행 기록 (claude_audit.log)</summary>
public static class AuditLog
{
    private static readonly object Gate = new();
    public static string FilePath => Path.Combine(AppPaths.DataDir, "claude_audit.log");

    public static void Write(string tool, IEnumerable<string> targets, string command, string outcome)
    {
        lock (Gate)
        {
            LogFiles.Append(FilePath, Format(DateTime.Now, tool, targets, command, outcome));
        }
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
               $"  대상: {string.Join(", ", (targets ?? Array.Empty<string>()).Select(OneLine))}\r\n" +
               $"  명령: {McpHelpers.VisibleControlChars(command ?? "").Replace("\n", "\r\n        ")}\r\n\r\n";
    }
}
