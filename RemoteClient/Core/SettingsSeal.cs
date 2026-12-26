using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nubis;

/// <summary>
/// 프로그램을 실행하게 하거나 승인·경고를 건너뛰게 하는 설정을 이 Windows 사용자가 저장했다는 표시 (그 값들의 DPAPI 암호문 — settings.json 의 TrustSeal).
/// 다른 사용자는 만들 수 없어, 다른 사용자가 고칠 수 있는 폴더(FAT USB 포함)에서도 바뀐 값을 알아보고 마지막으로 저장한 값으로 되돌린다.
/// 이 사용자가 예전에 저장한 settings.json 을 통째로 되돌려 놓은 것은 구별하지 못한다 (guide 13.1).
/// </summary>
internal static class SettingsSeal
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Nubis.SettingsSeal.v1");

    /// <summary>표시가 덮는 설정. 이름은 AppSettings 속성 이름과 같아야 한다 (표시를 풀 때 AppSettings 로 읽는다)</summary>
    private sealed record Field(string Name, Func<AppSettings, object?> Get, Action<AppSettings, AppSettings> Copy);

    // 프로그램을 실행하거나 승인·보안 경고를 줄이는 설정을 새로 만들면 여기에 넣는다
    private static readonly Field[] Fields =
    {
        new("SftpEditor", s => s.SftpEditor, (to, from) => to.SftpEditor = from.SftpEditor),
        new("KubectlPath", s => s.KubectlPath, (to, from) => to.KubectlPath = from.KubectlPath),
        new("AutoApproveReadOnly", s => s.AutoApproveReadOnly, (to, from) => to.AutoApproveReadOnly = from.AutoApproveReadOnly),
        new("CloudPaths", s => new SortedDictionary<string, string>(s.CloudPaths, StringComparer.Ordinal),
            (to, from) => to.CloudPaths = new Dictionary<string, string>(from.CloudPaths)),
        new("RdpCertWarning", s => s.RdpCertWarning, (to, from) => to.RdpCertWarning = from.RdpCertWarning),
        new("SshHostKeyPrompt", s => s.SshHostKeyPrompt, (to, from) => to.SshHostKeyPrompt = from.SshHostKeyPrompt),
        new("ConfirmMultilinePaste", s => s.ConfirmMultilinePaste, (to, from) => to.ConfirmMultilinePaste = from.ConfirmMultilinePaste),
        new("DefaultSshVaultId", s => s.DefaultSshVaultId, (to, from) => to.DefaultSshVaultId = from.DefaultSshVaultId),
        new("DefaultRdpVaultId", s => s.DefaultRdpVaultId, (to, from) => to.DefaultRdpVaultId = from.DefaultRdpVaultId),
        new("Login", s => s.Login, (to, from) => to.Login = from.Login.Clone()),
    };

    internal static string? Create(AppSettings s)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(Fields.ToDictionary(f => f.Name, f => f.Get(s)));
            return Convert.ToBase64String(ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    /// <summary>이 사용자가 마지막으로 저장한 값. 표시가 없거나 풀리지 않으면 null</summary>
    private static AppSettings? Open(string? seal)
    {
        if (string.IsNullOrEmpty(seal)) return null;
        try { return JsonSerializer.Deserialize<AppSettings>(ProtectedData.Unprotect(Convert.FromBase64String(seal), Entropy, DataProtectionScope.CurrentUser))?.Normalize(); }
        catch { return null; }
    }

    private static bool Same(Field f, AppSettings a, AppSettings b) => JsonSerializer.Serialize(f.Get(a)) == JsonSerializer.Serialize(f.Get(b));

    /// <summary>
    /// 표시와 다른 설정을 이 사용자가 마지막으로 저장한 값(표시가 없으면 기본값)으로 되돌리고, 되돌린 값(파일의 키 이름 = 값)을 돌려준다.
    /// keep 을 부르면 파일에 있던 값으로 다시 바꾼다 (사용자가 직접 정한 값이라고 확인했을 때)
    /// </summary>
    internal static List<string> ResetUntrusted(AppSettings s, out Action keep)
    {
        var trusted = Open(s.TrustSeal);
        // 표시가 없으면(예전 버전이 저장함) 기본값과 비교한다. 호스트키 확인 창은 켜는 쪽이 더 안전하고, 기본 Vault 계정·로그인 설정은
        // 기본값으로 되돌리면 접속 계정이 사라지거나 로그인이 꺼지므로 그대로 둔다
        trusted ??= new AppSettings { SshHostKeyPrompt = s.SshHostKeyPrompt, DefaultSshVaultId = s.DefaultSshVaultId, DefaultRdpVaultId = s.DefaultRdpVaultId, Login = s.Login };
        var changed = Fields.Where(f => !Same(f, s, trusted)).ToList();
        var found = new AppSettings();
        foreach (var f in changed) f.Copy(found, s);
        var texts = changed.SelectMany(f => Describe(f, s, trusted)).ToList();
        foreach (var f in changed) f.Copy(s, trusted);
        keep = () => { foreach (var f in changed) f.Copy(s, found); };
        return texts;
    }

    private static IEnumerable<string> Describe(Field f, AppSettings s, AppSettings trusted) => f.Name switch
    {
        "CloudPaths" => s.CloudPaths.Keys.Union(trusted.CloudPaths.Keys)
            .Where(k => s.CloudPaths.GetValueOrDefault(k) != trusted.CloudPaths.GetValueOrDefault(k))
            .Select(k => $"CloudPaths.{Show(k)} = {Show(s.CloudPaths.GetValueOrDefault(k))}"),
        "Login" => new[] { $"Login (Provider = {s.Login.Provider}, OwnerKey = {Show(s.Login.OwnerKey)})" },
        _ => new[] { $"{f.Name} = {Show(f.Get(s) is bool b ? (b ? "true" : "false") : f.Get(s)?.ToString())}" },
    };

    // 다른 사용자가 쓴 글일 수 있다 — 줄바꿈으로 가짜 줄을 만들지 못하게
    private static string Show(string? value) => TextSanitizer.OneLine(value) is { Length: > 300 } v ? v[..300] + "…" : TextSanitizer.OneLine(value);
}
