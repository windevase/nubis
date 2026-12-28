using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Nubis.Tests;

/// <summary>문서 · 릴리스 스크립트 · 워크플로가 실제와 어긋나지 않게 지키는 테스트 (docs-tests 영역)</summary>
public class DocsToolingTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.ps1"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot(), .. parts]), Encoding.UTF8).Replace("\r\n", "\n");

    // ---------------------------------------------------------------- 릴리스 첨부 정리 (docs-tests-01 · sec-system-01)

    /// <summary>가짜 gh 로 tools\release-prune.ps1 을 실행한다 (실제 GitHub 호출 없음). 반환: (gh 호출 기록, 표준 출력)</summary>
    private static (List<string> Calls, string Output) RunPrune(string currentTag, string[] releaseTags, bool isLatest = false)
    {
        var work = Path.Combine(Path.GetTempPath(), "nubis-prune-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            var log = Path.Combine(work, "calls.log");
            var fake = Path.Combine(work, "fake.ps1");
            var tags = string.Join(",", releaseTags.Select(t => $"'{t}'"));
            File.WriteAllText(fake, $$"""
                $ErrorActionPreference = 'Stop'
                [Console]::OutputEncoding = [Text.Encoding]::UTF8
                $global:log = '{{log}}'
                function gh {
                    $a = @($args)
                    Add-Content -Path $global:log -Value ($a -join ' ')
                    $global:LASTEXITCODE = 0
                    if ($a[0] -eq 'release' -and $a[1] -eq 'list') { return @({{tags}}) }
                    if ($a[0] -eq 'release' -and $a[1] -eq 'view' -and ($a -contains 'assets')) { return @('Nubis.zip', 'SHA256SUMS.txt') }
                    if ($a[0] -eq 'release' -and $a[1] -eq 'view' -and ($a -contains 'body')) { return 'notes' }
                }
                & '{{Path.Combine(RepoRoot(), "tools", "release-prune.ps1")}}' -CurrentTag '{{currentTag}}' -Repository 'o/r' {{(isLatest ? "-IsLatest" : "")}}
                """, new UTF8Encoding(true));
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{fake}\"")
            {
                WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(60_000), "release-prune.ps1 이 끝나지 않음");
            Assert.True(p.ExitCode == 0, $"종료 코드 {p.ExitCode}\n{stdout.Result}\n{stderr.Result}");
            return (File.Exists(log) ? File.ReadAllLines(log).ToList() : new List<string>(), stdout.Result);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public void 릴리스_정리는_더_높은_버전이_있으면_아무것도_지우지_않는다()
    {
        // v0.8.10 이 나온 뒤 v0.8.9 의 release 잡을 다시 돌려도 v0.8.10 의 파일은 그대로
        var (calls, output) = RunPrune("v0.8.9", ["v0.8.10", "v0.8.9", "v0.8.8"]);
        Assert.DoesNotContain(calls, c => c.Contains("delete-asset"));
        Assert.DoesNotContain(calls, c => c.Contains("release edit"));
        Assert.Contains("정리 건너뜀", output);
    }

    [Fact]
    public void 릴리스_정리는_낮은_버전만_지우고_버전은_숫자로_비교한다()
    {
        // 문자열 순서로는 v0.8.10 < v0.8.9 — 숫자로 비교해야 v0.8.9 · v0.8.8 이 "이전" 이다. 현재 태그 · 형식이 다른 태그는 그대로
        var (calls, _) = RunPrune("v0.8.10", ["v0.8.10", "v0.8.9", "v0.8.8", "nightly", "v0.9.0-beta"]);
        var deleted = calls.Where(c => c.Contains("delete-asset")).ToList();
        Assert.Equal(4, deleted.Count);
        Assert.All(deleted, c => Assert.True(c.Contains("v0.8.9 ") || c.Contains("v0.8.8 "), c));
        Assert.DoesNotContain(calls, c => c.Contains("delete-asset v0.8.10") || c.Contains("nightly") || c.Contains("beta"));
    }

    [Theory]
    [InlineData("v0.8.10", "true")]
    [InlineData("v0.8.9", "false")]
    public void 최신_릴리스_여부는_가장_높은_버전일_때만_true(string tag, string expected)
    {
        var (_, output) = RunPrune(tag, ["v0.8.10", "v0.8.9", "nightly"], isLatest: true);
        Assert.Equal(expected, output.Trim());
    }

    [Fact]
    public void 워크플로는_정리_스크립트를_쓰고_SSHNET_대조는_PR_빌드에서_돌지_않는다()
    {
        var yml = Read(".github", "workflows", "build.yml");
        Assert.Contains("./tools/release-prune.ps1 -CurrentTag $env:GITHUB_REF_NAME", yml);
        Assert.Contains("make_latest: ${{ steps.latest.outputs.is_latest }}", yml);
        Assert.DoesNotContain("$_ -ne $env:GITHUB_REF_NAME", yml);   // 이름만 다른 모든 릴리스를 지우던 옛 필터
        var job = Regex.Match(yml, @"(?ms)^  sshnet-verify:\n(.*?)(?=^  \w[\w-]*:\n|\z)").Groups[1].Value;
        Assert.NotEmpty(job);
        Assert.Contains("if: startsWith(github.ref, 'refs/tags/v') || github.event_name == 'workflow_dispatch'", job);
        Assert.Contains("./tools/build-sshnet.ps1 -Verify", job);
        Assert.Contains("workflow_dispatch:", yml);
    }

    [Fact]
    public void SSHNET_포크는_경로와_무관하게_다시_만들어지고_버전이_모든_곳에서_같다()
    {
        var script = Read("tools", "build-sshnet.ps1");
        // 둘 다 있어야 한다: PathMap 만으로는 PDB ID 가 달라 해시가 TEMP 경로마다 달라진다
        Assert.Contains("PathMap=$work=/_/", script);
        Assert.Contains("-p:DebugType=none", script);
        var version = Regex.Match(script, @"\$Version = '([^']+)'").Groups[1].Value;
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+-nubis$", version);   // 업스트림보다 높은 4자리
        Assert.Contains($"Include=\"SSH.NET\" Version=\"{version}\"", Read("RemoteClient", "Nubis.csproj"));
        Assert.Contains(version, Read("THIRD-PARTY-NOTICES.md"));
        Assert.Contains(version, Read("CLAUDE.md"));
        // 저장소에는 그 버전 하나만 있다 (옛 nupkg 가 남으면 어느 것이 쓰이는지 헷갈린다)
        var pkgs = Directory.GetFiles(Path.Combine(RepoRoot(), "third_party", "SSH.NET", "packages"), "*.nupkg").Select(Path.GetFileName).ToList();
        Assert.Equal([$"SSH.NET.{version}.nupkg"], pkgs);
    }

    [Fact]
    public void PowerShell_스크립트는_BOM_이_있는_UTF8_이다()
    {
        var files = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "tools"), "*.ps1").Append(Path.Combine(RepoRoot(), "build.ps1")).ToList();
        Assert.NotEmpty(files);
        foreach (var f in files)
        {
            var head = File.ReadAllBytes(f).Take(3).ToArray();
            Assert.True(head.SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }), $"BOM 없음: {Path.GetRelativePath(RepoRoot(), f)}");
        }
    }

    // ---------------------------------------------------------------- 문서 링크 · 앵커 (docs-tests-05)

    private static IEnumerable<string> MarkdownFiles()
    {
        var root = RepoRoot();
        foreach (var f in Directory.EnumerateFiles(root, "*.md", SearchOption.TopDirectoryOnly)) yield return f;
        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories)) yield return f;
    }

    private static string StripCode(string text)
    {
        var sb = new StringBuilder();
        var fenced = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```")) { fenced = !fenced; sb.Append('\n'); continue; }
            sb.Append(fenced ? "" : Regex.Replace(line, "`[^`]*`", "")).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>GitHub 가 제목에서 만드는 앵커 (소문자 · 글자/숫자/공백/하이픈/밑줄만 · 공백은 하이픈 · 같은 제목은 -1, -2 …)</summary>
    internal static HashSet<string> Anchors(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var fenced = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```")) { fenced = !fenced; continue; }
            if (fenced) continue;
            var m = Regex.Match(line, @"^#{1,6}\s+(.+?)\s*#*\s*$");
            if (!m.Success) continue;
            var h = Regex.Replace(m.Groups[1].Value, @"\[([^\]]*)\]\([^)]*\)", "$1");
            h = h.Replace("`", "").Replace("*", "");
            h = new string(h.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark).ToArray()).Replace(' ', '-');
            var n = counts.TryGetValue(h, out var c0) ? c0 : 0;
            counts[h] = n + 1;
            set.Add(n == 0 ? h : $"{h}-{n}");
        }
        return set;
    }

    [Fact]
    public void 앵커는_GitHub_규칙으로_만든다()
    {
        var a = Anchors("# A\n### 13.3 Security model\n### 13.3 보안 모델\n## Dup\n## Dup\n```\n# 코드안\n```\n");
        Assert.Contains("133-security-model", a);
        Assert.Contains("133-보안-모델", a);
        Assert.Contains("dup", a);
        Assert.Contains("dup-1", a);
        Assert.DoesNotContain("코드안", a);
    }

    [Fact]
    public void 문서의_상대_링크와_앵커가_실제로_있다()
    {
        var cache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> AnchorsOf(string path) => cache.TryGetValue(path, out var s) ? s : cache[path] = Anchors(File.ReadAllText(path, Encoding.UTF8));
        var bad = new List<string>();
        foreach (var file in MarkdownFiles())
        {
            var text = StripCode(File.ReadAllText(file, Encoding.UTF8));
            foreach (Match m in Regex.Matches(text, @"(?<!\\)\]\(([^)\s]+)(?:\s+""[^""]*"")?\)"))
            {
                var target = m.Groups[1].Value.Trim('<', '>');
                if (Regex.IsMatch(target, @"^[a-zA-Z][a-zA-Z0-9+.-]*:")) continue;   // http(s): · mailto: 등
                var hash = target.IndexOf('#');
                var rel = Uri.UnescapeDataString(hash >= 0 ? target[..hash] : target);
                var frag = hash >= 0 ? Uri.UnescapeDataString(target[(hash + 1)..]) : "";
                var path = rel.Length == 0 ? file : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, rel));
                var name = Path.GetRelativePath(RepoRoot(), file);
                if (!File.Exists(path) && !Directory.Exists(path)) { bad.Add($"{name}: 파일 없음 → {target}"); continue; }
                if (frag.Length > 0 && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !AnchorsOf(path).Contains(frag.ToLowerInvariant()))
                    bad.Add($"{name}: 앵커 없음 → {target}");
            }
        }
        Assert.True(bad.Count == 0, "깨진 문서 링크:\n" + string.Join("\n", bad));
    }

    // ---------------------------------------------------------------- 고지문 ↔ csproj (docs-tests-14)

    [Fact]
    public void THIRD_PARTY_NOTICES_에_직접_패키지가_모두_있고_버전_숫자를_적지_않는다()
    {
        var csproj = Read("RemoteClient", "Nubis.csproj");
        var notices = Read("THIRD-PARTY-NOTICES.md");
        var names = Regex.Matches(csproj, @"<PackageReference Include=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(names);
        // AWSSDK.* 는 표에 묶어서 적는다 — 이름이 어디든 나오면 된다
        var missing = names.Where(n => !notices.Contains(n, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(missing.Count == 0, "THIRD-PARTY-NOTICES.md 에 없는 패키지: " + string.Join(", ", missing));
        // Dependabot 이 올릴 때마다 어긋나는 NuGet 패키지 버전 숫자는 적지 않는다 (xterm.js 같은 번들 JS 는 해당 없음)
        foreach (var n in names.Where(n => n != "SSH.NET"))   // SSH.NET 은 포크의 기준 업스트림 버전(2026.0.1)을 제목에 적는다
            Assert.DoesNotMatch(new Regex(Regex.Escape(n) + @"( SDK)?\s+\d+\.\d+\.\d+", RegexOptions.IgnoreCase), notices);
    }

    // ---------------------------------------------------------------- 가이드의 자동 승인 예시 (docs-tests-13)

    [Theory]
    [InlineData("Get-Service")]
    [InlineData("Get-Process")]
    [InlineData("Get-EventLog -LogName System -Newest 5")]
    [InlineData("Test-Path C:\\Windows")]
    public void 가이드가_자동_승인된다고_적은_PowerShell_예시는_실제로_자동_승인된다(string cmd) =>
        Assert.True(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell), cmd);

    [Theory]
    [InlineData("Test-NetConnection example.com -Port 22")]
    [InlineData("Test-Connection 10.0.0.1")]
    [InlineData("Get-Content C:\\x.txt")]
    [InlineData("Get-ItemProperty HKLM:\\SOFTWARE\\Microsoft")]
    [InlineData("Get-ChildItem Env:")]
    [InlineData("Get-Credential")]
    public void 가이드가_승인이_필요하다고_적은_PowerShell_예시는_자동_승인되지_않는다(string cmd) =>
        Assert.False(ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell), cmd);

    // ---------------------------------------------------------------- 테스트 임시 폴더 정리 (docs-tests-11)

    [Fact]
    public void 오래된_테스트_임시_폴더만_지운다()
    {
        var parent = Path.Combine(Path.GetTempPath(), "nubis-prune-dirs-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var old = Directory.CreateDirectory(Path.Combine(parent, "old"));
            File.WriteAllText(Path.Combine(old.FullName, "f.txt"), "x");
            var ro = Path.Combine(old.FullName, "sub", "shadow");   // 읽기 전용 파일이 있어도 지워져야 한다 (SFTP 임시 사본 테스트가 남긴다)
            Directory.CreateDirectory(Path.GetDirectoryName(ro)!);
            File.WriteAllText(ro, "x");
            File.SetAttributes(ro, FileAttributes.ReadOnly);
            old.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-3);
            var fresh = Directory.CreateDirectory(Path.Combine(parent, "fresh"));

            TestDataDir.PruneOldDirs(parent);

            Assert.False(Directory.Exists(old.FullName));
            Assert.True(Directory.Exists(fresh.FullName));   // 동시에 돌고 있는 다른 실행의 폴더는 그대로
            TestDataDir.PruneOldDirs(Path.Combine(parent, "없는-폴더"));   // 없는 폴더도 오류 없이
        }
        finally { try { TestDataDir.ClearReadOnly(new DirectoryInfo(parent)); Directory.Delete(parent, true); } catch { } }
    }

    // ---------------------------------------------------------------- 환경 없는 테스트의 건너뛰기 (docs-tests-12)

    [Fact]
    public void 환경이_없어_건너뛰는_테스트는_필수_모드에서_실패한다()
    {
        // 프로세스 전체 환경 변수를 바꾸면 병렬로 도는 다른 테스트의 CannotRun 에 영향을 주므로 값을 인자로 넘긴다
        TestEnvironment.CannotRun("테스트", required: false);   // 평소에는 통과(경고만)
        Assert.ThrowsAny<Exception>(() => TestEnvironment.CannotRun("테스트", required: true));
    }

    [Fact]
    public void 호스트에_적은_게이트웨이만_RDP_연결에_쓴다()
    {
        Assert.Equal("gw.example.com:443", RdpSessionView.HostGateway("  gw.example.com:443 "));
        Assert.Null(RdpSessionView.HostGateway(""));
        Assert.Null(RdpSessionView.HostGateway(null));
    }
}
