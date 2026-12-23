using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>검수 8: MCP 호스트 도구 입력 검증 (주소 ASCII 규칙 · 길이 상한 · 설명 정화)</summary>
public class Audit8McpHostsTests
{
    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("web-01.example.com")]
    [InlineData("fe80::1")]
    [InlineData("host_name")]
    public void 정상_주소는_통과(string v) => Assert.Null(McpHostRules.AddressError("address", v));

    [Theory]
    [InlineData("exаmple.com")]        // 키릴 а
    [InlineData("ｅxample.com")]       // 전각 e
    [InlineData("user@host")]
    [InlineData("a b")]
    [InlineData("[::1]")]
    [InlineData("host/path")]
    [InlineData("")]
    public void 비ASCII_동형_문자_골뱅이_공백_빈값은_거부(string v) => Assert.NotNull(McpHostRules.AddressError("address", v));

    [Fact]
    public void 빈_public_ip_는_지우기로_허용()
    {
        Assert.Null(McpHostRules.AddressError("public_ip", "", allowEmpty: true));
        Assert.NotNull(McpHostRules.AddressError("public_ip", "1.2.3.4@x", allowEmpty: true));
    }

    [Fact]
    public void 주소는_255자_이름은_200자_상한()
    {
        Assert.Null(McpHostRules.AddressError("address", new string('a', 255)));
        Assert.NotNull(McpHostRules.AddressError("address", new string('a', 256)));
        Assert.Null(McpHostRules.LengthError("label", new string('가', 200)));
        Assert.NotNull(McpHostRules.LengthError("label", new string('가', 201)));
    }

    [Fact]
    public void 설명_정화는_줄바꿈을_살리고_bidi_제어를_드러낸다()
    {
        var s = McpHelpers.VisibleControlChars("a\nb\u202Ec\x1b");
        Assert.Contains("\n", s);
        Assert.Equal(-1, s.IndexOf((char)0x202E));
        Assert.Contains("\\u{202E}", s);
        Assert.Contains("\\x1b", s);
    }

    [Fact]
    public void 한번에_접속_상한은_30() => Assert.Equal(30, McpHostRules.MaxConnectPerCall);
}
