using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nubis;

/// <summary>Claude 패널이 띄울 명령줄 (화면과 무관 — 테스트 대상)</summary>
internal static class ClaudeLaunch
{
    /// <summary>
    /// 자식 환경: 이름만으로 찾는 실행 파일을 현재 폴더에서 찾지 않게 한다 — 작업 폴더(데이터 폴더의 claude 폴더)는 Claude 가 파일을 쓸 수 있는 곳이라
    /// 거기 놓인 node.cmd · powershell.exe 가 먼저 실행될 수 있다
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ChildEnvironment =
        new Dictionary<string, string> { ["NoDefaultCurrentDirectoryInExePath"] = "1" };

    /// <summary>cmd.exe 전체 경로 — 이름만 쓰면 앱을 시작한 폴더의 같은 이름 파일이 먼저 실행된다</summary>
    private static string Cmd => $"\"{Path.Combine(Environment.SystemDirectory, "cmd.exe")}\"";

    /// <summary>
    /// claude 인자. 첫 질문은 "--" 뒤에 둔다: --mcp-config 와 --allowedTools 는 값을 여러 개 받는 옵션이라 바로 뒤의 질문을 자기 값으로 읽는다
    /// </summary>
    /// <param name="userSettingsOnly">작업 폴더의 설정·훅·.mcp.json·CLAUDE.md 를 읽지 않고 띄운다 (ClaudeWorkFolder 가 믿을 수 없다고 본 폴더). --settings 의 거부 규칙과 훅은 그대로 적용된다</param>
    public static string Args(string configPath, string guardPath, string? firstPrompt, bool userSettingsOnly = false)
    {
        var args = (userSettingsOnly ? "--setting-sources user --strict-mcp-config " : "") + $"--mcp-config \"{configPath}\" --settings \"{guardPath}\" --allowedTools mcp__{McpServer.ServerName}";
        var prompt = MainWindow.SafePromptArg(firstPrompt ?? "");
        return prompt.Length > 0 ? $"{args} -- \"{prompt}\"" : args;
    }

    /// <summary>실행 명령줄. npm 설치본은 claude.cmd 라 cmd 를 거친다</summary>
    public static string CommandLine(string exe, string args) =>
        exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? $"\"{exe}\" {args}"
            : $"{Cmd} /d /s /c \"\"{exe}\" {args}\"";

    /// <summary>안내 문구만 찍고 끝나는 명령 (claude 를 찾지 못했을 때)</summary>
    public static string EchoCommand(params string[] lines) =>
        $"{Cmd} /d /c \"{string.Join(" & ", lines.Select(l => l.Length == 0 ? "echo." : "echo " + l))}\"";

    /// <summary>PATH 와 일반 설치 위치에서 claude 찾기. PATH 의 상대 항목(. 등)은 현재 폴더에 따라 달라지므로 건너뛴다</summary>
    public static string? Find(string? pathVariable, params string[] extraDirs)
    {
        foreach (var raw in (pathVariable ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Concat(extraDirs))
        {
            var dir = RawPath.Trim(raw).Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                try
                {
                    var p = Path.Combine(dir, name);
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
}
