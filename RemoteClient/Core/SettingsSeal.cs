using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nubis;

/// <summary>
/// 프로그램을 실행하게 하거나 승인·경고를 건너뛰게 하는 설정을 이 Windows 사용자가 저장했다는 표시 (그 값들의 DPAPI 암호문 — settings.json 의 TrustSeal).
/// 다른 사용자는 만들 수 없어, 다른 사용자가 고칠 수 있는 폴더(FAT USB 포함)에서도 바뀐 값을 알아보고 마지막으로 저장한 값으로 되돌린다.
/// 같은 표시를 데이터 폴더 밖에도 남겨 두므로(<see cref="Remember"/>) 표시 줄을 지우거나 예전 settings.json 을 통째로 되돌려 놓은 것도 알아본다.
/// 폴더를 옮기면 그 기록이 없어, 옮기기 전에 예전 파일로 되돌려 놓은 것은 구별하지 못한다 (guide 13.1).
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

    private static byte[] Json(AppSettings s) => JsonSerializer.SerializeToUtf8Bytes(Fields.ToDictionary(f => f.Name, f => f.Get(s)));

    internal static string? Create(AppSettings s)
    {
        try { return Convert.ToBase64String(ProtectedData.Protect(Json(s), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    private static byte[]? Unprotect(string? seal)
    {
        if (string.IsNullOrEmpty(seal)) return null;
        try { return ProtectedData.Unprotect(Convert.FromBase64String(seal), Entropy, DataProtectionScope.CurrentUser); }
        catch { return null; }
    }

    /// <summary>이 사용자가 마지막으로 저장한 값. 표시가 없거나 풀리지 않으면 null</summary>
    private static AppSettings? Open(string? seal)
    {
        if (Unprotect(seal) is not { } json) return null;
        try { return JsonSerializer.Deserialize<AppSettings>(json)?.Normalize(); }
        catch { return null; }
    }

    /// <summary>
    /// 방금 저장한 표시를 데이터 폴더 밖의 기록(DataDirTrust)에도 남긴다 — 다른 사용자가 settings.json 의 표시 줄을 지우거나 예전 파일로 되돌려도 알아본다.
    /// 창 크기 같은 저장마다 쓰지 않게 표시가 덮는 값이 바뀌었을 때만 쓴다
    /// </summary>
    internal static void Remember(string path, AppSettings s)
    {
        if (s.TrustSeal is not { } seal || Unprotect(DataDirTrust.SealOf(path)) is { } last && last.AsSpan().SequenceEqual(Json(s))) return;
        DataDirTrust.SaveSeal(path, seal);
    }

    private static bool Same(Field f, AppSettings a, AppSettings b) => JsonSerializer.Serialize(f.Get(a)) == JsonSerializer.Serialize(f.Get(b));

    /// <summary>되돌린 값 하나</summary>
    /// <param name="Name">파일의 키 이름</param>
    /// <param name="Value">파일에 있던 값 (한 줄로 — 다른 사용자가 쓴 글일 수 있다)</param>
    /// <param name="Saved">이 사용자가 마지막으로 저장한 값. 모르면 null</param>
    internal sealed record Change(string Name, string Value, string? Saved = null, bool Secret = false, bool TooLong = false)
    {
        /// <summary>사용자에게 보일 한 줄 (화면 언어를 정한 뒤에 부른다). 값은 자르지 않는다 — 잘린 뒤쪽에서 다른 곳을 가리킬 수 있다</summary>
        public string Text =>
            Secret ? L.F("{0}  (바뀜 — 비밀 값이라 보이지 않습니다)", Name)
            : TooLong ? L.F("{0}  (너무 길어 확인할 수 없으므로 되돌립니다)", $"{Name} = {Value}")
            : Saved != null ? L.F("{0}  (마지막으로 저장한 값: {1})", $"{Name} = {Value}", Saved)
            : $"{Name} = {Value}";
    }

    // 창에서 다 읽고 판단할 수 있는 크기. 넘으면 묻지 않고 되돌린다
    private const int MaxChars = 4000, MaxLines = 40;

    /// <summary>
    /// 표시와 다른 설정을 이 사용자가 마지막으로 저장한 값(모르면 기본값)으로 되돌리고, 되돌린 값을 돌려준다.
    /// keep 을 부르면 파일에 있던 값으로 다시 바꾼다 (사용자가 직접 정한 값이라고 확인했을 때). 다시 바꿀 수 있는 것이 없으면 null
    /// </summary>
    /// <param name="path">settings.json 경로 — 데이터 폴더 밖의 기록을 파일 안의 표시보다 먼저 믿는다</param>
    internal static List<Change> ResetUntrusted(AppSettings s, out Action? keep, string? path = null)
    {
        var saved = (path == null ? null : Open(DataDirTrust.SealOf(path))) ?? Open(s.TrustSeal);
        var trusted = saved ?? new AppSettings { SshHostKeyPrompt = s.SshHostKeyPrompt };   // 호스트키 확인 창은 켜는 쪽이 더 안전하다
        // 표시가 없으면 예전 버전이 저장한 파일이다. 기본 Vault 계정·로그인 설정은 기본값으로 되돌리면 접속 계정이 사라지거나 로그인이 꺼지므로 그대로 둔다.
        // 표시를 지웠을 수 있는 파일이면 이것도 사용자에게 묻는다
        if (saved == null && (path == null || !DataDirTrust.MissingSealIsSuspicious(path)))
        {
            trusted.DefaultSshVaultId = s.DefaultSshVaultId;
            trusted.DefaultRdpVaultId = s.DefaultRdpVaultId;
            trusted.Login = s.Login;
        }
        var changes = new List<Change>();
        var back = new List<Field>();
        var found = new AppSettings();
        foreach (var f in Fields.Where(f => !Same(f, s, trusted)).ToList())
        {
            var lines = Describe(f, s, trusted, saved != null, path).ToList();
            if (lines.Count > MaxLines || lines.Sum(l => l.Name.Length + l.Value.Length) > MaxChars)
            {
                var first = lines.MaxBy(l => l.Value.Length)!;
                lines = new() { new(f.Name, first.Value.Length > 200 ? first.Value[..200] + "…" : first.Value, TooLong: true) };
            }
            else
            {
                f.Copy(found, s);
                back.Add(f);
            }
            changes.AddRange(lines);
            f.Copy(s, trusted);
        }
        keep = back.Count == 0 ? null : () => { foreach (var f in back) f.Copy(s, found); };
        return changes;
    }

    private static IEnumerable<Change> Describe(Field f, AppSettings s, AppSettings trusted, bool known, string? path)
    {
        string? Before(string? value) => !known ? null : string.IsNullOrEmpty(value) ? "\"\"" : TextSanitizer.OneLine(value);
        return f.Name switch
        {
            "CloudPaths" => s.CloudPaths.Keys.Union(trusted.CloudPaths.Keys)
                .Where(k => s.CloudPaths.GetValueOrDefault(k) != trusted.CloudPaths.GetValueOrDefault(k))
                .Select(k => new Change("CloudPaths." + TextSanitizer.OneLine(k), Resolved(s.CloudPaths.GetValueOrDefault(k)), Before(trusted.CloudPaths.GetValueOrDefault(k)))),
            "Login" => DescribeLogin(s.Login, trusted.Login, Before),
            "DefaultSshVaultId" or "DefaultRdpVaultId" => new[]
            {
                new Change(f.Name, VaultText(f.Get(s) as Guid?, path), Before(VaultText(f.Get(trusted) as Guid?, path))),
            },
            _ => new[]
            {
                f.Get(s) is bool b ? new Change(f.Name, b ? "true" : "false") : new Change(f.Name, Resolved(f.Get(s)?.ToString()), Before(f.Get(trusted)?.ToString())),
            },
        };
    }

    /// <summary>
    /// Vault 계정을 알아볼 수 있게 "이름 (ID)" 로. 설정을 읽는 이때는 쓸 프로필이 아직 정해지지 않아 VaultStore 를 부르면 안 된다 —
    /// 같은 폴더의 vault.json 을 보기만 하고, 이 사용자가 암호화한 파일이 아니거나 읽지 못하면 ID 만
    /// </summary>
    private static string VaultText(Guid? id, string? settingsPath)
    {
        if (id == null) return "";
        try
        {
            if (Path.GetDirectoryName(settingsPath) is { } dir && File.ReadAllBytes(Path.Combine(dir, VaultStore.FileName)) is var bytes && SafeFile.IsProtected(bytes))
            {
                using var doc = JsonDocument.Parse(SafeFile.UnprotectBytes(bytes));
                foreach (var e in doc.RootElement.EnumerateArray())
                    if (e.GetProperty("Id").GetGuid() == id && e.GetProperty("Name").GetString() is { Length: > 0 } name) return $"{TextSanitizer.OneLine(name)} ({id})";
            }
        }
        catch { /* 없거나 읽을 수 없음 — ID 만 */ }
        return id.Value.ToString();
    }

    /// <summary>로그인 설정에서 바뀐 항목 모두 — 나중에 생긴 속성도 빠지지 않게 직렬화한 결과로 비교한다. 암호문은 바뀌었다는 것만</summary>
    private static IEnumerable<Change> DescribeLogin(LoginConfig now, LoginConfig trusted, Func<string?, string?> before)
    {
        var old = JsonSerializer.SerializeToElement(trusted);
        foreach (var p in JsonSerializer.SerializeToElement(now).EnumerateObject())
        {
            var was = old.GetProperty(p.Name);
            if (was.GetRawText() == p.Value.GetRawText()) continue;
            yield return p.Name.StartsWith("Protected", StringComparison.Ordinal)
                ? new Change("Login." + p.Name, "", Secret: true)
                : new Change("Login." + p.Name, TextSanitizer.OneLine(Plain(p.Value)), before(Plain(was)));
        }

        static string Plain(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(x => $"\"{x.GetString()}\"")),
            JsonValueKind.String => v.GetString()!,
            _ => v.GetRawText(),
        };
    }

    /// <summary>값 전체. .. 등이 들어 있어 보이는 것과 다른 곳을 가리키는 경로면 실제 경로도 함께</summary>
    private static string Resolved(string? value)
    {
        var text = TextSanitizer.OneLine(value ?? "");
        try
        {
            if (value != null && Path.IsPathFullyQualified(value) && Path.GetFullPath(value) is var full && full != value) return $"{text}  →  {TextSanitizer.OneLine(full)}";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { }
        return text;
    }
}
