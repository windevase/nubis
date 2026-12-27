using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프11 low11: 저장된 것과 조금 다르게 적힌 토큰 주소 (c-01) · psql 프롬프트의 상태 줄 (f-01) · 폴더를 옮겼다 돌아온 뒤의 wait_for_output (f-02)</summary>
public class Loop11LowTests
{
    private static KubeOutputMask Mask(string server) => KubeOutputMask.For(
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: \"" + server + "\"}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: {}\n");

    // ---------- c-01 ----------

    [Theory]
    [InlineData("https://tok3nValue@h.example/", "https://tok3nValue@h.example:443/x", "https://***@h.example:443/x")]
    [InlineData("https://tok3nValue@h.example:443/", "https://tok3nValue@h.example/x", "https://***@h.example/x")]
    [InlineData("http://tok3nValue@h.example/", "http://tok3nValue@h.example:80/x", "http://***@h.example:80/x")]
    [InlineData("HTTP://tok3nValue@h.example:80/", "http://tok3nValue@h.example, x", "http://***@h.example, x")]
    [InlineData("https://tok3nValue@[2001:db8::1]/", "https://tok3nValue@[2001:db8::1]:443/x", "https://***@[2001:db8::1]:443/x")]
    [InlineData("https://tok3nValue@[2001:db8::1]:443/", "https://tok3nValue@[2001:db8::1]/x", "https://***@[2001:db8::1]/x")]
    [InlineData("https://tok3nValue@h.example/", "[https://tok3nValue@h.example]see", "[https://***@h.example]see")]
    [InlineData("https://tok3nValue@h.example:6443/", "[https://tok3nValue@h.example:6443]see", "[https://***@h.example:6443]see")]
    [InlineData("https://tok3nValue@[2001:db8::1]/", "[https://tok3nValue@[2001:db8::1]]see", "[https://***@[2001:db8::1]]see")]
    [InlineData("https://tok3n&Value@h.example/", "\"https://tok3n\\u0026Value@h.example\"", "\"https://***@h.example\"")]
    [InlineData("https://tok3n<Value@h.example/", "\"https://tok3n\\u003cValue@h.example\"", "\"https://***@h.example\"")]
    public void 조금_다르게_적힌_토큰_주소도_가린다(string saved, string printed, string expected) =>
        Assert.Equal(expected, Mask(saved).Output(printed));

    [Theory]
    [InlineData("https://git@h.example/", "https://git@h.example:6443/x")]
    [InlineData("https://git@h.example/", "https://git@h.example:80/x")]
    [InlineData("https://git@h.example:6443/", "https://git@h.example/x")]
    [InlineData("https://git@h.example/", "https://git@h.example:4430/x")]
    [InlineData("https://git@h.example:443/", "https://git@h.example.see/x")]
    [InlineData("https://git@h.example:443/", "https://git@h.example-and/x")]
    [InlineData("https://git@[2001:db8::1]/", "https://git@[2001:db8::1:443]/x")]
    [InlineData("https://a&b@h.example/", "https://a\\u0026c@h.example")]
    public void 다른_포트와_호스트와_계정은_그대로_둔다(string saved, string text) => Assert.Equal(text, Mask(saved).Output(text));

    // ---------- f-01 ----------

    [Theory]
    [InlineData("[postgres@db:5432 mydb]# ", false)]
    [InlineData("(venv) [postgres@db:15432 mydb]#", false)]
    [InlineData("[root@web:123 app]# ", true)]      // PS1 의 \l (터미널 번호)
    [InlineData("[root@db:ORCL ~]# ", true)]
    [InlineData("[root@db:5432 ~]# ", true)]
    [InlineData("[u@web:8080 app]$ ", true)]        // psql 은 $ 로 끝나지 않는다
    [InlineData("[root@web app]# ", true)]
    public void psql_프롬프트는_셸_프롬프트라고_답하지_않는다(string screen, bool expected)
    {
        Assert.Equal(expected, TerminalCwd.IsShellWaiting(screen));
        Assert.True(TerminalCwd.IsCommandDone(screen));   // 끝남 판정은 그대로다 — psql 안의 명령도 끝난 것을 알아야 한다
    }

    // ---------- f-02 ----------

    [Theory]
    [InlineData("PS C:\\work> cd sub\nPS C:\\work\\sub> npm ci\nERROR x\nPS C:\\work\\sub> cd ..\nPS C:\\work>")]
    [InlineData("(venv) PS C:\\w> cd s\n(venv) PS C:\\w\\s> npm ci\nERROR x\n(venv) PS C:\\w\\s> cd ..\n(venv) PS C:\\w>")]
    [InlineData("PS C:\\w> cd HKLM:\nPS HKLM:\\> dir\nERROR x\nPS HKLM:\\> cd C:\nPS C:\\w>")]
    [InlineData("root@web(prod):~# cd /x\nroot@web(prod):/x# make\nERROR x\nroot@web(prod):/x# cd\nroot@web(prod):~#")]
    [InlineData("root@(none):/# cd /x\nroot@(none):/x# make\nERROR x\nroot@(none):/x# cd /\nroot@(none):/#")]
    [InlineData("[root@(none) /]# cd /x\n[root@(none) x]# make\nERROR x\n[root@(none) x]# cd /\n[root@(none) /]#")]
    public void 폴더를_옮겼다_돌아오면_앞_명령의_출력은_세지_않는다(string screen) =>
        Assert.False(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));

    [Theory]
    [InlineData("PS C:\\work> cd sub\nPS C:\\work\\sub> npm ci\nERROR x\nPS C:\\work\\sub>")]
    [InlineData("PS C:\\work\\sub> npm ci; cd ..\nERROR x\nPS C:\\work>")]
    [InlineData("PS C:\\work> npm ci\nERROR x\nPS C:\\work>\nPS C:\\work>")]                       // Enter 만 친 줄
    [InlineData("PS C:\\work> type log\nERROR x\nroot@web(prod):/x# ls\nPS C:\\work>")]             // 출력에 섞인 다른 셸의 프롬프트
    [InlineData("root@web(prod):~# cat log\nERROR x\nroot@db(prod):/x# ls\nPS C:\\x> dir\nroot@web(prod):~#")]
    public void 마지막_명령의_출력은_그대로_찾는다(string screen) =>
        Assert.True(McpHelpers.AlreadyPresentAtPrompt(screen, "ERROR", false, atPrompt: true));
}
