using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nubis;

/// <summary>
/// claude 가 읽는 폴더 훑기. 조용히 건너뛰는 것은 그 사이 지워진 항목과 끊긴 링크뿐이다 — 열거한 이름은 그대로 여는 경로(<see cref="RawPath"/>)로 보고,
/// 열 수 없는 폴더는 Unreadable, 한도를 넘으면 TooMany 로 남긴다
/// </summary>
internal static partial class ClaudeWorkFolder
{
    /// <param name="TooMany">한도를 넘어 다 보지 못했는지</param>
    /// <param name="Unreadable">읽을 수 없는 폴더</param>
    private sealed record Walked(List<string> Found, bool TooMany, List<string> Unreadable);

    /// <param name="Cost">작을수록 먼저 본다</param>
    /// <param name="Depth">roots = 0</param>
    /// <param name="Bulky">도구가 만든 큰 폴더 안의 몇 단계째인지 (0 = 밖)</param>
    private readonly record struct Item(string Path, int Cost, int Depth, int Bulky);

    private const int MaxFiles = 2000;

    /// <summary>도구가 만든 큰 폴더들 안에서 볼 항목 수 (<see cref="MaxFiles"/> 와 따로 센다 — 스킬 자신의 파일을 볼 몫을 쓰지 않게)</summary>
    private const int MaxBulky = 1000;

    /// <summary>한 폴더에서 · 모두 합쳐 읽는 이름 수</summary>
    private const int MaxNames = 20_000, MaxAllNames = 100_000;

    /// <summary>지침도 실행 파일도 아닌 파일은 나머지를 모두 본 뒤에</summary>
    private const int Later = 1_000_000;

    /// <summary>도구가 만드는 큰 폴더 — 권한만 볼 때는 안쪽 두 단계의 링크 · 폴더 · 지침 · 실행 파일만 본다 (나머지는 이 폴더의 권한을 물려받는다)</summary>
    private static readonly HashSet<string> BulkyDirs = new(StringComparer.OrdinalIgnoreCase) { "node_modules", ".git", ".venv", "venv", "__pycache__" };

    /// <summary>claude 가 지침으로 읽거나 실행하기 쉬운 파일</summary>
    private static readonly HashSet<string> RiskyExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".json", ".ps1", ".psm1", ".bat", ".cmd", ".exe", ".dll", ".sh", ".py", ".js", ".mjs", ".cjs", ".ts" };

    /// <summary>
    /// 폴더들과 그 아래 모든 파일·폴더. 한도를 넘으면 폴더마다 고르게 앞의 것부터 본다: 항목의 순서는 폴더의 순서 + 그 폴더에서 몇 번째인지(링크 · 폴더 · 지침과 실행 파일을 따로 셈)라서,
    /// 파일이 아주 많은 스킬 하나가 다른 스킬의 몫을 쓰지 못한다. roots 바로 아래(스킬 하나하나)는 모두 맨 앞이다.
    /// claude 는 링크·정션 안의 것도 읽으므로 따라간다 (같은 곳은 한 번만). 다른 사용자가 바꿀 수 있는 링크는 그것만으로 알릴 것이라 안을 열지 않는다
    /// </summary>
    /// <param name="skimBulky"><see cref="BulkyDirs"/> 의 안은 얕게만 본다. roots 바로 아래는 이름이 같아도 스킬 · 명령 폴더라 다 본다.
    /// 내용을 확인할 목록에는 쓰지 않는다 — 거기 심어 둔 지침이 빠진다</param>
    private static Walked Walk(IReadOnlyCollection<string> roots, bool skimBulky = false)
    {
        var tooMany = false;
        var found = new List<string>();
        var unreadable = new List<string>();
        var queue = new PriorityQueue<Item, (int Cost, int Order)>();
        int order = 0, seen = 0, seenBulky = 0, names = 0;
        void Add(Item item) => queue.Enqueue(item, (item.Cost, order++));

        DataDirGuard.StartProbes(roots);
        foreach (var r in roots) Add(new Item(r, 0, 0, 0));
        // 대소문자를 구별하는 폴더(WSL)에는 이름이 대소문자만 다른 폴더가 함께 있을 수 있다
        var visited = roots.Where(r => Directory.Exists(r) && !IsLink(r)).Select(RealPath).ToHashSet(StringComparer.Ordinal);
        while (queue.TryDequeue(out var item, out _))
        {
            var path = item.Path;
            if (item.Bulky > 0 ? seenBulky >= MaxBulky : seen >= MaxFiles) { tooMany = true; continue; }
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }   // 그 사이 지워짐 · 없는 root
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { found.Add(path); continue; }   // 권한도 읽을 수 없어 알리게 된다
            if (item.Bulky > 0) seenBulky++; else seen++;
            found.Add(path);
            if ((attributes & FileAttributes.Directory) == 0 || item.Bulky > 1) continue;
            var link = (attributes & FileAttributes.ReparsePoint) != 0;
            // 큰 폴더 안의 링크는 링크와 가리키는 곳의 권한까지만 본다
            if (link && (item.Bulky > 0 || OthersCanChange(path) || !visited.Add(RealPath(path)))) continue;
            if (names >= MaxAllNames) { tooMany = true; continue; }

            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(path).EnumerateFileSystemInfos().Take(MaxNames + 1).ToList(); }
            catch (DirectoryNotFoundException) when (link || !Directory.Exists(path)) { continue; }   // 끊긴 링크 · 그 사이 지워짐 — 읽을 것이 없다
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable.Add(path); continue; }   // 읽을 수 없으면 믿지 않는다
            if (entries.Count > MaxNames) tooMany = true;
            names += entries.Count;

            var bulky = item.Bulky > 0 ? item.Bulky + 1 : skimBulky && item.Depth > 1 && BulkyDirs.Contains(Path.GetFileName(path)) ? 1 : 0;
            var links = new List<string>();
            int nLinks = 0, nDirs = 0, nRisky = 0, nOther = 0;
            foreach (var e in entries.OrderBy(e => InstructionFirst(e.Name)))
            {
                var child = RawPath.Child(path, e.Name);
                int place;
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0) { place = nLinks++; links.Add(child); }
                else if ((e.Attributes & FileAttributes.Directory) != 0) place = nDirs++;
                else if (RiskyExtensions.Contains(e.Extension)) place = nRisky++;
                else if (bulky > 0) continue;
                else place = Later + nOther++;
                Add(new Item(child, item.Depth == 0 ? place / Later * Later : item.Cost + 1 + place, item.Depth + 1, bulky));
            }
            DataDirGuard.StartProbes(links);
        }
        return new Walked(found, tooMany, unreadable);
    }

    private static int InstructionFirst(string name) =>
        name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase) || name.Equals("CLAUDE.md", StringComparison.OrdinalIgnoreCase) ? 0
        : name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? 1 : 2;

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }
}
