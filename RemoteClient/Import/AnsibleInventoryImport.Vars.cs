using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Nubis;

/// <summary>Ansible 인벤토리 옆의 group_vars/ · host_vars/ 변수 파일 읽기 (AnsibleInventoryImport 의 일부)</summary>
public static partial class AnsibleInventoryImport
{
    // ───────────────────────── group_vars · host_vars ─────────────────────────

    /// <summary>
    /// &lt;varsDir&gt;/group_vars/&lt;그룹&gt;(.yml|.yaml|.json|확장자 없음) 또는 &lt;그룹&gt;/ 폴더 안 파일들, host_vars 도 같은 규칙.
    /// 인벤토리에 나온 그룹 · 호스트 이름만 찾는다 (폴더 전체를 훑지 않음). vault 로 암호화된 파일은 건너뛴다
    /// </summary>
    private static void LoadVarsDirs(Inventory inv, string varsDir, Func<string, string?>? blockPath, Func<string, string>? readFile)
    {
        var groupDir = Path.Combine(varsDir, "group_vars");
        var hostDir = Path.Combine(varsDir, "host_vars");
        bool hasGroupDir, hasHostDir;
        try
        {
            // 막혀서 못 읽는 폴더는 말없이 빼지 않는다 (사용자 · 포트 · winrm 설정이 빠져 결과가 틀릴 수 있음)
            bool Allowed(string dir)
            {
                if (blockPath?.Invoke(dir) is not { } why) return true;
                inv.Warn(L.F("변수 폴더를 읽지 않았습니다: {0} ({1})", dir, why));
                return false;
            }
            if (!Allowed(RawPath.AsFolder(varsDir))) return;
            hasGroupDir = Allowed(groupDir) && Directory.Exists(groupDir);
            hasHostDir = Allowed(hostDir) && Directory.Exists(hostDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return; }
        if (!hasGroupDir && !hasHostDir) return;

        int read = 0;
        int inspected = 0;
        inv.GetGroup(AllGroup);   // group_vars/all.yml 은 인벤토리에 all 이 안 나와도 적용된다
        // 폴더 목록을 한 번만 읽어 두고 그 안에 있는 이름만 연다 — 호스트 수천 대 × 확장자 4개를 하나씩 File.Exists 하면
        // 네트워크 드라이브에서는 수만 번 왕복이 된다
        var groupNames = hasGroupDir ? ListNames(groupDir) : null;
        var hostNames = hasHostDir ? ListNames(hostDir) : null;
        if (hasGroupDir)
            foreach (var g in inv.GroupNames())
            {
                if (inspected >= MaxVarsFiles || inv.ReadBudgetExceeded) break;
                if (!MayHaveVars(groupNames, g)) continue;
                foreach (var file in VarsFiles(groupDir, g, MaxVarsFiles - inspected, blockPath))
                {
                    if (inspected >= MaxVarsFiles) break;
                    inspected++;
                    // 파일의 값은 표시를 해 둔다 — group_vars/all 도 인벤토리 안 [그룹:vars] 보다 우선 (Ansible 변수 우선순위)
                    var fileVars = new Dictionary<string, VarValue>(StringComparer.Ordinal);
                    if (!LoadVarsFile(inv, file, fileVars, blockPath, readFile)) continue;
                    read++;
                    var target = inv.GetGroup(g).Vars;
                    foreach (var kv in fileVars) target[kv.Key] = kv.Value with { FromFile = true };
                }
            }
        if (hasHostDir)
            foreach (var (name, vars) in inv.HostVarTargets())
            {
                if (inspected >= MaxVarsFiles || inv.ReadBudgetExceeded) break;
                if (!MayHaveVars(hostNames, name)) continue;
                foreach (var file in VarsFiles(hostDir, name, MaxVarsFiles - inspected, blockPath))
                {
                    if (inspected >= MaxVarsFiles) break;
                    inspected++;
                    if (LoadVarsFile(inv, file, vars, blockPath, readFile)) read++;
                }
            }
        if (read > 0) inv.Warn(L.F("group_vars · host_vars 에서 변수 파일 {0}개를 함께 읽었습니다.", read));
    }

    /// <summary>폴더 안 파일 · 하위 폴더 이름 (대소문자 무시). 목록을 못 읽으면 null — 그때는 이름마다 직접 확인한다</summary>
    private static HashSet<string>? ListNames(string dir)
    {
        try
        {
            return new HashSet<string>(Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).OfType<string>(),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>폴더 목록에 이름(확장자 없음 · .yml · .yaml · .json 파일 또는 같은 이름의 폴더)이 있을 수 있는지</summary>
    private static bool MayHaveVars(HashSet<string>? names, string name) =>
        names == null || names.Contains(name) || names.Contains(name + ".yml") || names.Contains(name + ".yaml") || names.Contains(name + ".json");

    /// <summary>이름에 해당하는 변수 파일 (Ansible 의 기본 확장자 규칙). 경로로 쓸 수 없는 이름은 건너뛴다</summary>
    private static List<string> VarsFiles(string dir, string name, int remaining, Func<string, string?>? blockPath)
    {
        var files = new List<string>();
        if (remaining <= 0) return files;
        // Windows 는 끝의 점·공백을 떼고 열어서 "..." · "web." 같은 이름이 group_vars 폴더 자체나 다른 그룹 파일을 가리킨다
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return files;
        try
        {
            foreach (var ext in new[] { "", ".yml", ".yaml", ".json" })
            {
                var f = Path.Combine(dir, name + ext);
                if (File.Exists(f)) files.Add(f);
            }
            var sub = Path.Combine(dir, name);
            if (blockPath?.Invoke(sub) == null && Directory.Exists(sub))
            {
                var cap = Math.Max(0, remaining);
                files.AddRange(Directory.EnumerateFiles(sub)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is "" or ".yml" or ".yaml" or ".json")
                    .Where(f => !Path.GetFileName(f).StartsWith('.') && !RawPath.IsOddName(Path.GetFileName(f)))   // "a." 를 열면 "a" 를 읽는다
                    .Take(cap)
                    .OrderBy(f => f, StringComparer.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return files;
    }

    /// <summary>변수 파일 한 개를 읽어 target 에 덮어쓴다. 읽었으면 true</summary>
    private static bool LoadVarsFile(Inventory inv, string file, Dictionary<string, VarValue> target, Func<string, string?>? blockPath, Func<string, string>? readFile)
    {
        var name = Path.GetFileName(file);
        if (blockPath?.Invoke(file) is { } why) { inv.Warn(L.F("변수 파일을 건너뛰었습니다: {0} ({1})", name, why)); return false; }
        string text;
        try
        {
            if (readFile != null)
            {
                text = readFile(file);
                if (text.Length > MaxVarsFileBytes) { inv.Warn(L.F("변수 파일이 너무 커서 건너뛰었습니다: {0}", name)); return false; }
            }
            else
            {
                if (new FileInfo(file).Length > MaxVarsFileBytes) { inv.Warn(L.F("변수 파일이 너무 커서 건너뛰었습니다: {0}", name)); return false; }
                text = ImportText.ReadFile(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            inv.Warn(L.F("변수 파일을 읽을 수 없습니다: {0} ({1})", name, ex.Message));
            return false;
        }
        if (text.TrimStart().StartsWith("$ANSIBLE_VAULT", StringComparison.Ordinal))
        {
            inv.Warn(L.F("Ansible Vault 로 암호화된 변수 파일은 건너뛰었습니다: {0}", name));
            return false;
        }
        var stream = new YamlStream();
        try { YamlGuard.Check(text); stream.Load(new StringReader(text)); }
        catch (Exception ex) when (ex is YamlException or ArgumentException or InvalidOperationException or FormatException)
        {
            inv.Warn(L.F("변수 파일을 읽지 못했습니다: {0} ({1})", name, ex.Message));
            return false;
        }
        try
        {
            if (stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode map) ReadYamlVars(inv, map, target);
        }
        catch (FormatException ex)   // 읽기 예산 초과
        {
            inv.Warn(L.F("변수 파일을 읽지 못했습니다: {0} ({1})", name, ex.Message));
            return false;
        }
        return true;
    }
}
