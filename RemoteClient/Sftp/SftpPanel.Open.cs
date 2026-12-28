using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Nubis;

// 받은 파일 열기 — 편집기 · 기본 프로그램 · 실행될 수 있는 형식 판정
public partial class SftpPanel
{
    // 전체 경로로 — 이름만 주면 앱을 시작한 현재 폴더(내려받아 푼 폴더 등)에 놓인 같은 이름의 exe 가 먼저 실행된다
    internal static string NotepadPath => Path.Combine(Environment.SystemDirectory, "notepad.exe");
    internal static string ExplorerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>
    /// 설정의 편집기로 연다 (비우면 Windows 기본 프로그램, 연결된 프로그램이 없으면 메모장).
    /// 실행될 수 있는 형식(.bat·.exe·.hta·.js 등)은 기본 프로그램으로 열지 않고 메모장으로 — 원격 파일이 이 PC 에서 실행되지 않게
    /// </summary>
    private void OpenInEditor(string local)
    {
        var editor = SettingsStore.Current.SftpEditor.Trim().Trim('"');
        try
        {
            if (editor.Length > 0) Process.Start(new ProcessStartInfo(editor, $"\"{local}\"") { UseShellExecute = true });
            else if (IsRiskyToOpen(local))
            {
                Process.Start(new ProcessStartInfo(NotepadPath, $"\"{local}\"") { UseShellExecute = true });
                ShowStatus(L.F("실행될 수 있는 형식이라 메모장으로 엽니다: {0}", Path.GetFileName(local)));
            }
            else Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            try { Process.Start(new ProcessStartInfo(NotepadPath, $"\"{local}\"") { UseShellExecute = true }); }
            catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
        }
    }

    /// <summary>임시 폴더로 받은 파일을 기본 프로그램으로 열기. 실행될 수 있는 형식은 실행하지 않고 탐색기에서 선택만 한다</summary>
    private void OpenDownloaded(string local)
    {
        MarkFromInternet(local);
        try
        {
            if (IsRiskyToOpen(local))
            {
                Process.Start(new ProcessStartInfo(ExplorerPath, $"/select,\"{local}\"") { UseShellExecute = true });
                ShowStatus(L.F("실행될 수 있는 형식이라 열지 않고 폴더만 엽니다: {0}", Path.GetFileName(local)));
            }
            else Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 연결된 프로그램이 없음 → 메모장
            try { Process.Start(new ProcessStartInfo(NotepadPath, $"\"{local}\"") { UseShellExecute = true }); }
            catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
        }
        catch (Exception ex) { ShowStatus(L.F("편집기를 열지 못했습니다: {0}", ex.Message), kind: ToastKind.Error); }
    }

    /// <summary>
    /// 더블클릭(기본 프로그램)으로 열면 실행되는 형식인가 — 실행 파일·스크립트·바로 가기·설치 파일·도움말 등.
    /// 끝의 점·공백은 Windows 가 무시하므로 떼고 본다.
    /// 아래 목록만으로는 계속 빠지므로 이 PC 의 설정도 본다: PATHEXT, Windows 가 위험하다고 분류한 형식(AssocIsDangerous),
    /// 그리고 연결된 프로그램이 스크립트 호스트·인터프리터·설치 프로그램인 형식(<see cref="IsScriptHostCommand"/>)
    /// </summary>
    public static bool IsRiskyToOpen(string path)
    {
        var ext = Path.GetExtension(path.TrimEnd('.', ' ')).ToLowerInvariant();
        if (ext.Length == 0) return false;
        return RiskyExtensions.Contains(ext)
            || IsInPathExt(ext, Environment.GetEnvironmentVariable("PATHEXT"))
            || IsDangerousAssoc(ext)
            || IsScriptHostCommand(AssocCommand(ext));
    }

    /// <summary>PATHEXT(이름만 쳐도 실행되는 확장자 목록)에 있는가</summary>
    internal static bool IsInPathExt(string ext, string? pathExt) =>
        (pathExt ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(ext, StringComparer.OrdinalIgnoreCase);

    /// <summary>열면 파일 내용을 실행하는 프로그램 (확장자·버전 숫자를 뗀 이름)</summary>
    private static readonly HashSet<string> ScriptHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "bash", "sh", "zsh", "git-bash", "wsl", "mintty",
        "py", "pyw", "python", "pythonw", "pypy", "pypyw", "ruby", "rubyw", "perl", "wperl", "tclsh", "wish", "php", "php-win", "php-cgi",
        "java", "javaw", "javaws", "jshell", "node", "deno", "bun", "lua", "luajit", "rscript", "julia", "dotnet", "groovy", "autoit",
        "msiexec", "wusa", "mmc", "regedit", "regsvr", "reg", "control", "hh", "winhlp", "wpnpinst", "dfsvc", "provtool", "msdt", "windowssandbox", "mstsc",
    };

    /// <summary>
    /// 연결된 열기 명령이 파일을 실행하는가 — 명령 안의 실행 파일 이름 중 하나라도 스크립트 호스트이거나(cmd /c 로 감싼 것 포함),
    /// 명령이 파일 자신("%1")으로 시작한다
    /// </summary>
    internal static bool IsScriptHostCommand(string? command)
    {
        var c = (command ?? "").Trim();
        if (c.Length == 0) return false;
        if (c.TrimStart('"').StartsWith("%1", StringComparison.Ordinal) || c.TrimStart('"').StartsWith("%L", StringComparison.OrdinalIgnoreCase)) return true;
        // 따옴표·공백·경로 구분자로 나눈 조각마다 — 따옴표 없는 "C:\Program Files\nodejs\node.exe %1" 도 마지막 조각이 node.exe 다
        var parts = c.Split(['"', ' ', '\t', '\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        // 확장자 없는 이름(cmd /c …)은 명령의 첫 이름일 때만 본다 — 인자나 폴더 이름(C:\Tools\node\viewer.exe)을 호스트로 잘못 보지 않게
        var first = c.StartsWith('"') ? c[1..].Split('"')[0] : c.Split(' ', '\t')[0];
        if (IsHostName(Path.GetFileName(first))) return true;
        return parts.Any(p => (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".com", StringComparison.OrdinalIgnoreCase) ||
                               p.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)) && IsHostName(p));

        static bool IsHostName(string file)
        {
            var name = Path.GetExtension(file).ToLowerInvariant() is ".exe" or ".com" or ".cmd" or ".bat" ? Path.GetFileNameWithoutExtension(file) : file;
            // python3.12 · regsvr32 · autoit3 · AutoHotkey64 처럼 버전·비트 수가 붙은 이름
            return ScriptHosts.Contains(name) || ScriptHosts.Contains(name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.', '-', '_')) ||
                   name.StartsWith("autohotkey", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool IsDangerousAssoc(string ext)
    {
        try { return AssocIsDangerous(ext); }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    /// <summary>이 확장자의 기본 열기 명령줄 (연결 없음·앱 패키지처럼 명령이 없으면 null)</summary>
    private static string? AssocCommand(string ext)
    {
        const uint ignoreUnknown = 0x400;   // ASSOCF_INIT_IGNOREUNKNOWN — 연결이 없을 때 "연결 프로그램" 창 명령을 돌려주지 않게
        const int commandStr = 1;           // ASSOCSTR_COMMAND
        try
        {
            uint len = 0;
            _ = AssocQueryStringW(ignoreUnknown, commandStr, ext, null, null, ref len);
            if (len is 0 or > 32 * 1024) return null;
            var sb = new System.Text.StringBuilder((int)len);
            return AssocQueryStringW(ignoreUnknown, commandStr, ext, null, sb, ref len) == 0 ? sb.ToString() : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AssocIsDangerous(string assoc);

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, int str, string assoc, string? extra, System.Text.StringBuilder? result, ref uint length);

    private static readonly HashSet<string> RiskyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".cpl", ".dll", ".ocx", ".sys", ".drv",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".ps1xml", ".psc1", ".vb", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".wsc", ".hta",
        ".msi", ".msp", ".mst", ".msc", ".msix", ".msixbundle", ".appx", ".appxbundle", ".application", ".appref-ms", ".xbap", ".vsto",
        ".lnk", ".url", ".website", ".scf", ".shb", ".shs", ".settingcontent-ms", ".library-ms", ".search-ms", ".searchconnector-ms",
        ".reg", ".inf", ".chm", ".hlp", ".jar", ".gadget", ".diagcab", ".xll", ".iso", ".img", ".vhd", ".vhdx",
        ".py", ".pyw", ".pyz", ".sh", ".bash", ".pl", ".rb", ".theme", ".themepack",
        // 빠져 있던 것: 원격 데스크톱 연결 파일(임의 서버로 드라이브 공유 연결)·Windows Sandbox 설정·MSH/PS2 스크립트·
        // 스크립틀릿·앱 설치 파일·Access DB(매크로)·바이트코드 등
        ".rdp", ".wsb", ".ws", ".sct", ".msh", ".msh1", ".msh2", ".mshxml", ".msh1xml", ".msh2xml", ".ps2", ".ps2xml", ".psc2",
        ".appinstaller", ".jnlp", ".ade", ".adp", ".mda", ".mdb", ".mde", ".accde", ".ins", ".isp", ".job", ".pyc", ".pyo", ".mof",
        ".mht", ".mhtml",
        // 이 PC 에 연결이 없거나 연결 프로그램만으로는 알 수 없는 것: 창 없는 Python·Ruby, 컴파일된 AutoIt, 테마·프린터·업데이트·프로비저닝 패키지 등
        ".pyzw", ".rbw", ".a3x", ".deskthemepack", ".webpnp", ".msu", ".ppkg", ".diagcfg", ".pssc", ".psrc",
        ".udl", ".printerexport", ".iqy", ".dqy", ".oqy", ".rqy", ".xla", ".xlam", ".ppa", ".ppam", ".slk", ".cdxml", ".mjs", ".cjs", ".ahk", ".au3",
    };

    /// <summary>받은 파일에 "인터넷에서 받음" 표시(Zone.Identifier, ZoneId=3) — Office 보호된 보기·SmartScreen 이 적용되게. 실패해도 무시</summary>
    internal static void MarkFromInternet(string local)
    {
        try { File.WriteAllText(local + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch { /* FAT 등 대체 스트림이 없는 드라이브 */ }
    }

    /// <summary>VS Code 실행 파일 (설치돼 있지 않으면 null)</summary>
    public static string? FindVsCode()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "Code.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
