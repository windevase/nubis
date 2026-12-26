using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프1 SFTP — 이름·경로·위험 형식 판정 (sftp-09·11·16, sec-input-01·06)</summary>
public class Loop1SftpBehaviorTests
{
    [Theory]
    [InlineData("report.pyzw")]
    [InlineData("x.rbw")]
    [InlineData("x.a3x")]
    [InlineData("x.deskthemepack")]
    [InlineData("x.webpnp")]
    [InlineData("x.msu")]
    [InlineData("x.ppkg")]
    [InlineData("x.diagcfg")]
    [InlineData("x.pssc")]
    [InlineData("X.PYZW. ")]
    [InlineData("x.its")]   // 목록에는 없고 Windows(AssocIsDangerous)가 위험으로 분류하는 형식
    public void 열면_실행될_수_있는_형식을_위험으로_본다(string name) => Assert.True(SftpPanel.IsRiskyToOpen(name));

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a.pdf")]
    [InlineData("a.png")]
    [InlineData("a.docx")]
    [InlineData("a.yml")]
    [InlineData("a.csv")]
    [InlineData("a.zip")]
    [InlineData("noext")]
    public void 문서와_이미지는_그대로_연다(string name) => Assert.False(SftpPanel.IsRiskyToOpen(name));

    [Theory]
    [InlineData("a\u202Efdp.exe", "a_fdp.exe")]
    [InlineData("a\u200Bb.txt", "a_b.txt")]
    [InlineData("\u2066x\u2069.log", "_x_.log")]
    [InlineData("한글 이름.txt", "한글 이름.txt")]
    public void 표시_순서를_바꾸는_문자는_로컬_이름에서_바꾼다(string remote, string expected) =>
        Assert.Equal(expected, SftpPanel.SafeLocalName(remote));

    [Theory]
    [InlineData("/d/tail ", "/d/tail ")]
    [InlineData("/d/tail /in", "/d/tail /in")]
    [InlineData("  rel ", "/cwd/rel")]
    [InlineData("   ", "/home/u")]
    public void 목록에서_온_절대_경로의_끝_공백은_이름이다(string path, string expected) =>
        Assert.Equal(expected, SftpPanel.NormalizeNavigateTarget(path, "/cwd", "/home/u"));

    [Fact]
    public void 대소문자만_다른_이름이_많아도_번호를_빨리_붙인다()
    {
        // 14자의 대소문자 조합 — 모두 같은 이름으로 겹친다
        const string word = "abcdefghijklmn";
        var names = Enumerable.Range(0, 1 << word.Length).Select(m => (new string(word.Select((c, i) => (m >> i & 1) == 1 ? char.ToUpperInvariant(c) : c).ToArray()) + ".log", false)).ToList();
        var sw = Stopwatch.StartNew();
        var r = SftpPanel.UniqueTargets(names, @"C:\t");
        sw.Stop();
        Assert.Equal(names.Count, r.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(@"C:\t\abcdefghijklmn.log", r[0]);
        Assert.Equal(@"C:\t\Abcdefghijklmn (1).log", r[1]);
        Assert.EndsWith($" ({names.Count - 1}).log", r[^1]);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"너무 느림: {sw.Elapsed}");
    }

    [Fact]
    public void 이미_번호가_붙은_이름과_겹쳐도_비어_있는_번호를_쓴다()
    {
        var r = SftpPanel.UniqueTargets([("a.txt", false), ("a (1).txt", false), ("A.txt", false), ("a.TXT", false), ("a", true), ("A", true)], @"C:\t",
            p => p == @"C:\t\a (3).TXT");
        Assert.Equal(["a.txt", "a (1).txt", "A (2).txt", "a (4).TXT", "a", "A (1)"], r.Select(Path.GetFileName));
    }
}
