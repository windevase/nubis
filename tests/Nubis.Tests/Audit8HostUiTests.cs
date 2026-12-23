using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수 8: 호스트 화면 · 팔레트 수정</summary>
public class Audit8HostUiTests
{
    private static readonly DateTime Now = new(2026, 11, 15, 12, 0, 0);

    [Fact]
    public void 팔레트_주소_정확_일치_점수는_앞부분_일치_더하기_최대_가산점보다_크다()
    {
        var maxBonus = PaletteIndex.Bonus(new PaletteItem { Kind = PaletteKind.Tab, Title = "x", Favorite = true, LastUsed = Now }, Now);
        Assert.True(PaletteIndex.AddrExact > PaletteIndex.AddrPrefix + maxBonus);
        Assert.Equal(PaletteIndex.AddrExact, PaletteIndex.ScoreToken("10.1.2.3", "zzz", "10.1.2.3", "", ""));
        Assert.Equal(PaletteIndex.AddrPrefix, PaletteIndex.ScoreToken("10.1.2.3", "zzz", "10.1.2.30", "", ""));
    }

    [Fact]
    public void 팔레트_주소_정확_일치는_최근_접속한_앞부분_일치_호스트보다_먼저()
    {
        PaletteItem H(string name, string addr, DateTime? last) => new()
        {
            Kind = PaletteKind.Host, Title = name, Addresses = new[] { addr, null }, Group = "", LastUsed = last,
        };
        var idx = new PaletteIndex(new[] { H("web-prod-30", "10.1.2.30", Now.AddMinutes(-5)), H("web-prod-3", "10.1.2.3", Now.AddDays(-90)) });
        var output = new List<PaletteItem>();
        idx.Search("10.1.2.3", output, now: Now);
        Assert.Equal("web-prod-3", output[0].Title);
    }
}
