using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Nubis;

/// <summary>
/// sftp_list · sftp_read · sftp_download 가 Claude 에게 돌려주는 글 (UI 와 무관, 테스트 대상).
/// 파일 이름 · 링크 대상 · 내용 · 오류 문구는 서버가 정한 값이다 — run_command 출력과 같은 표식(McpHelpers.RemoteBlock)으로 감싸고,
/// 이름은 한 줄로 정리해(McpHelpers.OneLine) 가짜 줄이나 앱이 쓴 것처럼 보이는 줄을 만들지 못하게 한다
/// </summary>
internal static class McpSftpOutput
{
    /// <summary>목록 한 줄의 값 (Name 은 서버가 준 원래 이름)</summary>
    internal readonly record struct Row(string Kind, string Perms, string Size, DateTime Modified, string Name);

    /// <summary>
    /// 이름·경로 표시. 정리로 글자가 달라졌으면 그 사실을 적는다 — 보이는 글자를 그대로 다시 넘기면 그 파일을 찾지 못한다
    /// </summary>
    internal static string Name(string name)
    {
        var shown = McpHelpers.OneLine(name);
        return shown == name ? name : shown + " (이름에 숨은 문자·줄바꿈이 있어 드러낸 표기 — 실제 이름과 다름)";
    }

    internal static string List(string host, string dir, string countText, IEnumerable<Row> rows)
    {
        var sb = new StringBuilder("종류 | 권한 | 크기 | 수정 시각 | 이름");
        foreach (var r in rows) sb.Append($"\n{r.Kind} | {r.Perms} | {r.Size} | {r.Modified:yyyy-MM-dd HH:mm} | {Name(r.Name)}");
        return $"[{McpHelpers.OneLine(host)}] {Name(dir)} — {countText}\n{McpHelpers.RemoteBlock(sb.ToString())}";
    }

    /// <summary>파일 내용은 고칠 때 그대로 써야 하므로 글자를 바꾸지 않고 표식으로만 감싼다. mtime_utc 줄과 경고는 앱이 쓴 것이라 표식 밖에 둔다</summary>
    internal static string Read(string host, string path, string sizeText, string metaLine, string warning, string text) =>
        $"[{McpHelpers.OneLine(host)}] {Name(path)} — {sizeText}\n{metaLine}\n{(warning.Length > 0 ? warning + "\n" : "")}{McpHelpers.RemoteBlock(text)}";

    /// <summary>제목(앱) + 원격 이름이 든 줄 목록(표식 안). 목록이 비었으면 ""</summary>
    internal static string Section(string title, IReadOnlyCollection<string> lines, int max) =>
        lines.Count == 0 ? "" : $"\n{title}:\n{McpHelpers.RemoteBlock(McpSftpRules.ListText(lines, max).TrimStart('\n'))}";

    /// <summary>
    /// 예외 문구. SSH 오류에는 서버가 보낸 문장이 들어 있을 수 있어 "서버 메시지" 라고 밝히고, 어느 쪽이든 한 줄 · 500자로 정리한다
    /// (오류 결과와 감사 로그에 함께 쓰는 한 줄이라 여러 줄 표식 대신 이 머리말을 쓴다 — MCP instructions 에 설명)
    /// </summary>
    internal static string Error(Exception ex)
    {
        var msg = McpHelpers.OneLine(ex.Message);
        if (msg.Length > 500) msg = msg[..500] + "…";
        return ex is Renci.SshNet.Common.SshException or SudoSftp.SudoException or SharedSftpClient.ServerCommandException ? "서버 메시지: " + msg : msg;
    }
}
