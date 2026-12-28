using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Nubis;

/// <summary>
/// 가져오기 파일을 텍스트로 읽는다. BOM(UTF-8 · UTF-16) → 엄격한 UTF-8 → 시스템 ANSI 코드 페이지(한국어 Windows 는 CP949) 순.
/// 한국어 Windows 엑셀의 "CSV (쉼표로 분리)" 는 CP949 로 저장되므로 UTF-8 로만 읽으면 한글 머리글이 깨진다.
/// </summary>
public static class ImportText
{
    public static string ReadFile(string path) => Decode(File.ReadAllBytes(path));

    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // UTF-8 이 아니면 시스템 ANSI 코드 페이지 (없으면 Latin-1 — 바이트를 잃지 않음)
            return AnsiEncoding(SystemAnsiCodePage()).GetString(bytes);
        }
    }

    /// <summary>
    /// UTF-8 이 아닌 파일을 읽을 레거시 코드 페이지. 시스템 ACP 가 UTF-8(65001, "세계 언어 지원을 위해 Unicode UTF-8 사용" 베타 옵션)이면
    /// 이미 UTF-8 이 아닌 걸 알고 있으므로 설치된 Windows 언어의 ANSI 코드 페이지(한국어면 949)로 읽는다. 못 쓰면 Latin-1 (바이트를 잃지 않음)
    /// </summary>
    internal static Encoding AnsiEncoding(int acp)
    {
        foreach (var cp in new[] { acp, CultureInfo.InstalledUICulture.TextInfo.ANSICodePage })
        {
            if (cp is 65001 or 0 or 1200 or 1201) continue;
            try
            {
                if (CodePagesEncodingProvider.Instance.GetEncoding(cp) is { } e) return e;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
        }
        return Encoding.Latin1;
    }

    /// <summary>시스템 로캘(유니코드를 지원하지 않는 프로그램용 언어)의 ANSI 코드 페이지. 앱 표시 언어와 무관</summary>
    private static int SystemAnsiCodePage()
    {
        try { return (int)GetACP(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return CultureInfo.InstalledUICulture.TextInfo.ANSICodePage;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetACP();
}

/// <summary>
/// 가져오기(엑셀/CSV · ~/.ssh/config · mRemoteNG · Ansible 인벤토리 · Active Directory · .rdp 파일)가 읽어 낸 서버 한 대.
/// 파서는 UI·저장소와 무관하게 이 형태만 만든다. 미리보기 화면이 이것을 HostEntry 로 바꿔 등록한다 (ImportMerge).
/// 비밀번호 등 비밀값은 어떤 출처에서도 가져오지 않는다 — 계정은 등록할 때 Vault 로 지정한다.
/// </summary>
public sealed record ImportedHost
{
    /// <summary>표시 이름 (없으면 주소)</summary>
    public string Name { get; init; } = "";
    /// <summary>IP 또는 호스트명 (DNS 이름 포함)</summary>
    public string Address { get; init; } = "";
    /// <summary>Address 가 공인 IP 이고 사설 IP 도 적혀 있을 때 그 사설 IP (표). PublicIp 와 둘 중 하나만</summary>
    public string? PrivateIp { get; init; }
    /// <summary>Address 가 사설 IP 이고 공인 IP 도 적혀 있을 때 그 공인 IP (표)</summary>
    public string? PublicIp { get; init; }
    /// <summary>여러 서버가 함께 써서 접속에는 쓰지 않는 공인 IP (ImportMerge 가 채움) — 사설 IP 가 겹치는 다른 곳의 서버와 구별할 때만 쓴다</summary>
    public string? SharedPublicIp { get; init; }
    /// <summary>공인 IP · 외부 포트로만 등록하는 줄(NAT)의 사설 IP (ImportMerge 가 채움) — 접속에는 쓰지 않고, 사설 IP 로 적은 점프 서버를 찾을 때만 쓴다</summary>
    public string? PrivateAddress { get; init; }
    /// <summary>포트 (없으면 프로토콜 기본 포트)</summary>
    public int? Port { get; init; }
    /// <summary>Port 가 어느 쪽 포트인지 (표의 열 이름으로 안 것): true = 공인 IP 에 연 외부 포트, false = 서버 자신의 포트(내부 포트), null = 모름</summary>
    public bool? PublicPort { get; init; }
    /// <summary>PublicPort 가 true 일 때 사설 IP 로 접속하면 쓸 포트 (내부 포트 열의 값, 없으면 기본 포트)</summary>
    public int? PrivatePort { get; init; }
    /// <summary>사설 IP · 내부 포트로 등록하는 줄에 함께 적힌 외부 포트 — 접속에는 쓰지 않고, 공인 IP 와 이 포트로 등록된 서버나 그렇게 적은 점프 서버를 찾을 때만 쓴다</summary>
    public int? OuterPort { get; init; }
    /// <summary>SSH / RDP. null = 출처에 정보가 없음 (미리보기에서 포트·OS 로 추정, 기본 SSH)</summary>
    public Protocol? Protocol { get; init; }
    /// <summary>그룹 (폴더 · 인벤토리 그룹 · OU 등). 여러 단계면 " / " 로 잇는다</summary>
    public string? Group { get; init; }
    /// <summary>Group 이 출처에 적힌 값이 아니라 파서가 붙인 기본 그룹("SSH config" · "ungrouped") — 이미 있는 호스트의 그룹은 이것으로 바꾸지 않는다</summary>
    public bool GroupIsDefault { get; init; }
    /// <summary>로그인 사용자명 (있을 때만)</summary>
    public string? Username { get; init; }
    /// <summary>점프 서버 (ProxyJump) — 같은 가져오기 결과 안의 다른 항목 Name 또는 "user@host:port" 형태 (비밀번호는 ImportMerge.CleanJumpSpec 으로 뗀 값)</summary>
    public string? JumpHost { get; init; }
    /// <summary>JumpHost 의 이름은 같은 파일의 별칭이 언제나 먼저다 (ssh_config) — 다른 항목의 HostName 과 같아도 모호하지 않다</summary>
    public bool JumpAliasFirst { get; init; }
    /// <summary>OS 설명 (AD operatingSystem 등). Windows 가 들어 있으면 RDP 로 추정한다</summary>
    public string? Os { get; init; }
    /// <summary>설명 · 출처 메모 (미리보기에 표시)</summary>
    public string? Note { get; init; }
    /// <summary>표의 고객사 · 지점 열에 적힌 값 — 저장하지 않고, 점프 서버가 같은 지점의 것인지 판정할 때만 쓴다</summary>
    public string? Place { get; init; }
    /// <summary>RDP 전용: RD 게이트웨이 주소 (.rdp 의 gatewayhostname). SSH 호스트에는 넣지 않는다</summary>
    public string? RdpGateway { get; init; }
    /// <summary>RDP 전용: NLA(CredSSP) 끄기 (.rdp 의 enablecredsspsupport:i:0 — Entra ID 가입 PC)</summary>
    public bool RdpDisableNla { get; init; }
}

/// <summary>파서 결과: 가져온 서버 목록 + 사용자에게 보여 줄 경고 (건너뛴 줄, 무시한 비밀번호 등 — L.T/L.F 로 번역된 문구)</summary>
public sealed record ImportResult(List<ImportedHost> Hosts, List<string> Warnings)
{
    public static ImportResult Empty() => new(new List<ImportedHost>(), new List<string>());
}
