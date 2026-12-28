// 30라운드 — gsub 의 바꿀 글자가 셀 수 없이 늘어나는 꼴, diff 줄 형식의 너비, 형식 자리가 아닌 % 와 안전한 정규식을 다시 자동으로
using Nubis;
using Xunit;

namespace Nubis.Tests;

public class ReadOnlyLoop30Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);

    [Theory]
    [InlineData("jq '.msg|gsub(\".\";now|todate)' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\".\";1e999|tojson)' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?<a>.)\";tojson)' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?<a>.)\";\"\\(.)\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?<a>.)\";.a|@json)' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?<a>.)\";@json \"\\(.a)\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\".\";\"\\(now)\")' /var/log/app.log")]
    [InlineData("jq '.msg|sub(\".\";now|todate;\"g\")' /var/log/app.log")]
    [InlineData("jq '[scan(\"((((((((((.))))))))))\")]|tojson|[scan(\"((((((((((.))))))))))\")]|tojson' /var/log/app.log")]
    [InlineData("jq '[match(\"(((((((((((((((((((((.)))))))))))))))))))))\";\"g\")]' /var/log/app.log")]
    public void 일치마다_늘어나는_길이를_셀_수_없으면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]   // jq 1.6 까지 끝나지 않는다
    [InlineData("jq '.msg|gsub(\"xa{|b*|}\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"xa{b\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"a{0,}\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"a{,3}\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"a{2,0}\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"a{2}*\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"a{2}?\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(a*){2}\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?i)\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?i)a*\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"a(?i)|b*\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"[[:space:]]*\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"[[:nope:]]+\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"[a[b]]+\";\"\")' /var/log/app.log")]
    [InlineData("jq '.msg|sub(\" \";\"\";\"gx\")' /var/log/app.log")]
    public void 빈_자리에_맞을_수_있는_정규식은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("diff --line-format='%999999999dn' /var/log/a.log /var/log/b.log")]
    [InlineData("diff --line-format '%999999999dn' /var/log/a.log /var/log/b.log")]
    [InlineData("diff --line='%999999999dn' /var/log/a.log /var/log/b.log")]
    [InlineData("diff --old-line-format='%-3000000dn' /var/log/a.log /var/log/b.log")]
    [InlineData("diff --new-line-format=\"%'09999dn\" /var/log/a.log /var/log/b.log")]
    [InlineData("diff --unchanged-line-format='%.9999dn' /var/log/a.log /var/log/b.log")]
    [InlineData("diff --changed-group-format='%9999df' /var/log/a.log /var/log/b.log")]
    [InlineData("stat -Lc '%9999n' /var/log")]
    [InlineData("stat -c%9999n /var/log")]
    [InlineData("stat --form '%9999n' /var/log")]
    [InlineData("stat --printf='%.9999n' /var/log")]
    [InlineData("du --time --time-style=+%9999Y /var/log")]
    [InlineData("du --time --time-s +%9999Y /var/log")]
    [InlineData("docker ps --format '{{printf \"%9999d\" 1}}'")]
    [InlineData("docker ps --format='{{printf \"%9999d\" 1}}'")]
    [InlineData("jq '.ts|strftime(\"%9999Y\")' /var/log/app.log")]
    [InlineData("nl -baw9999 -w 9999 /var/log/app.log")]
    [InlineData("nl -pw9999 /var/log/app.log")]
    public void 형식_자리의_큰_너비는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]   // 변이 시험에서 살아남았던 자리
    [InlineData("jq '[.msg|gsub(\"e\";.a[])]' /var/log/app.log")]
    [InlineData("jq '[.msg|sub(\"e\";.a[])]' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"e\";\"- - - - - - - - - - - - - - - - - - - - - - \")|gsub(\"-\";\"- - - - - - - - - - - - - - - - - - - - - - \")' /var/log/app.log")]
    [InlineData("jq '[inputs+.]' /var/log/app.log")]
    [InlineData("jq '[select(inputs)]' /var/log/app.log")]
    public void 바꿀_글자의_여러_값과_길이_inputs_는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]   // 옆 칸(.ifname)의 크기를 알 수 없어 크기의 제곱이 될 수 있다 — 승인 유지
    [InlineData("ip -j addr | jq '.[]|{ifname,ip:.addr_info[].local}'")]
    [InlineData("jq '.[]|select(.tags[]==\"web\")' /var/log/app.log")]
    public void 펼친_값마다_입력을_되풀이하면_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("jq '.msg|gsub(\"(?i)error\";\"E\")' /var/log/app.log")]
    [InlineData("jq -r '.msg|gsub(\"[[:space:]]+\";\" \")' /var/log/app.log")]
    [InlineData("jq -r '.msg|gsub(\"[^[:alnum:]_]\";\"\")' /var/log/app.log")]
    [InlineData("jq -r '.msg|gsub(\"\\\\s{2,}\";\" \")' /var/log/app.log")]
    [InlineData("jq -r '.msg|gsub(\"[0-9]{4}\";\"N\")' /var/log/app.log")]
    [InlineData("jq -r '.msg|gsub(\"[0-9]{1,3}ms\";\"N\")' /var/log/app.log")]
    [InlineData("jq '.msg|test(\"err\";\"ix\")' /var/log/app.log")]
    [InlineData("jq '.n % 1000' /var/log/app.log")]
    [InlineData("jq 'select(.ts % 3600 < 60)' /var/log/app.log")]
    [InlineData("jq 'select(.msg|test(\"100% 2024\"))' /var/log/app.log")]
    [InlineData("ls -l /var/log/app%202024.log")]
    [InlineData("du -sh /var/log/app%202024.log")]
    [InlineData("stat /var/log/app%202024.log")]
    [InlineData("find /var/log -name 'app%2024*'")]
    [InlineData("docker ps --filter 'name=web%2024'")]
    [InlineData("nl -bpwarn /var/log/app.log")]
    [InlineData("nl -ba -s' w ' /var/log/app.log")]
    public void 너비와_빈_자리로_오인하던_명령은_다시_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    [Theory]
    [InlineData("jq '.msg|gsub(\"(?<a>[a-z])(?<b>[0-9])\";\"\\(.b)-\\(.a)\")' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?<a>[a-z]+)\";.a|ascii_upcase)' /var/log/app.log")]
    [InlineData("jq '.msg|gsub(\"(?<a>x)|y\";(.a//\"\")+\"z\")' /var/log/app.log")]
    [InlineData("jq '.msg|sub(\"^x\";now|todate)' /var/log/app.log")]
    [InlineData("jq '[.msg|scan(\"([a-z]+)=([0-9]+)\")]' /var/log/app.log")]
    [InlineData("jq '.msg|capture(\"(?<k>[a-z]+)=(?<v>.*)\")|\"\\(.k) \\(.v)\"' /var/log/app.log")]
    [InlineData("jq '[.msg|match(\"([a-z]+)=([0-9]+)\";\"g\").captures[].string]' /var/log/app.log")]
    [InlineData("diff --line-format='%dn %L' /var/log/a.log /var/log/b.log")]
    [InlineData("jq '.ts|strftime(\"%Y-%m-%d %H:%M\")' /var/log/app.log")]
    [InlineData("docker ps --format '{{.Names}}'")]
    [InlineData("jq -n '.input'")]
    public void 좁힌_뒤에도_일상_명령은_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
