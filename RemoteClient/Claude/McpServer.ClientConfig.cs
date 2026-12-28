using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Nubis;

public sealed partial class McpServer
{
    /// <summary>
    /// claude 가 요청 하나를 기다리는 최대 시간(ms). 적지 않으면 HTTP 서버는 응답이 시작될 때까지 60초, 그 뒤 유휴 5분이 기본이라
    /// 승인을 기다리거나 오래 걸리는 명령(run_command 최대 30분)이 "timed out" 으로 끝난다. 사용자가 자리를 비운 동안의 승인 대기까지 하루로 잡는다
    /// </summary>
    internal const int ClientTimeoutMs = 24 * 60 * 60 * 1000;

    /// <summary>
    /// claude --mcp-config 에 넘길 설정 JSON 파일을 쓰고 경로를 반환. 토큰이 들어 있으므로 처음부터 본인·SYSTEM 만 읽는 권한으로 새 파일을 만든 뒤
    /// 바꿔 끼운다 (쓰고 나서 권한을 좁히면 그 틈에 읽힌다). 실패하면 예외 — 부르는 쪽은 패널을 시작하지 않는다
    /// </summary>
    public string WriteClientConfig(string path)
    {
        var cfg = new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                [ServerName] = new
                {
                    type = "http", url = Url, timeout = ClientTimeoutMs,
                    headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Token}" },
                },
            },
        };
        WritePrivateFile(path, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    /// <summary>본인·SYSTEM 만 읽고 쓰는 파일로 새로 써서 바꿔 끼운다</summary>
    internal static void WritePrivateFile(string path, string content)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using (var id = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new FileSystemAccessRule(id.User ?? throw new UnauthorizedAccessException("current user SID"),
                FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));

        // 임시 이름도 ClaudeGuard 의 mcp-config.json* 규칙에 걸리게 같은 이름으로 시작한다
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileInfo(tmp).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security))
                fs.Write(new UTF8Encoding(false).GetBytes(content));
            File.Move(tmp, path, overwrite: true);   // 같은 폴더 안 이름 바꾸기라 권한이 그대로 따라간다
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>앱 종료 때 토큰이 든 클라이언트 설정 파일을 지운다 (서버가 닫힌 뒤에는 쓸모없는 비밀 값)</summary>
    public static void DeleteClientConfig(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
