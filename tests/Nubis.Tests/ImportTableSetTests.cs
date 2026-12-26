using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 표 가져오기: 사람들이 붙여 넣는 표 113종(Data\import-tables.txt)의 읽은 결과를 고정한다 — 열 고르기 규칙을 바꾸면 어떤 표가 달라지는지 바로 보이게.
/// 결과가 의도대로 달라졌으면 파일의 "=>" 아래 줄을 고친다
/// </summary>
public class ImportTableSetTests
{
    private static readonly Dictionary<string, (string Text, string[] Expected)> Cases = Load();

    private static Dictionary<string, (string, string[])> Load()
    {
        using var stream = typeof(ImportTableSetTests).Assembly.GetManifestResourceStream("import-tables.txt")!;
        var all = new StreamReader(stream).ReadToEnd().Replace("\r\n", "\n");
        var d = new Dictionary<string, (string, string[])>();
        foreach (var part in all.Split("\n@@ ").Skip(1))
        {
            var name = part[..part.IndexOf('\n')].Trim();
            var body = part[(part.IndexOf('\n') + 1)..];
            var at = body.IndexOf("\n=>", StringComparison.Ordinal);
            var text = body[..at].Replace(" | ", "\t").Replace("<BOM>", "\uFEFF").Replace("<TAB>", "\t").Replace("\n", "\r\n").Replace("<LF>", "\n");
            d.Add(name, (text, body[(at + 3)..].Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        }
        return d;
    }

    public static IEnumerable<object[]> Names => Cases.Keys.Select(k => new object[] { k });

    [Fact]
    public void 묶음은_113종() => Assert.Equal(113, Cases.Count);

    [Theory]
    [MemberData(nameof(Names))]
    public void 표를_읽은_결과(string name)
    {
        var (text, expected) = Cases[name];
        Assert.Equal(expected, TableImport.Parse(text).Hosts.Select(h =>
            $"{h.Name}|{h.Address}|{h.Port}|{h.Protocol}|g={h.Group}|u={h.Username}|os={h.Os}|n={h.Note}|j={h.JumpHost}" +
            (h.PrivateIp != null ? $"|PrivateIp={h.PrivateIp}" : "") + (h.PublicIp != null ? $"|PublicIp={h.PublicIp}" : "")));
    }
}
