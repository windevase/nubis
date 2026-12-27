using Xunit;

namespace Nubis.Tests;

/// <summary>루프22 ro22: -p 없는 ntpq 는 표준 입력을 명령으로 읽는다(d-01), lsof -D 는 장치 캐시 파일을 만든다(d-02)</summary>
public class ReadOnlyLoop42Tests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh, new[] { "10.0.0.5" });

    // ---------------------------------------------------------------- d-01

    [Theory]
    [InlineData("ntpq")]
    [InlineData("ntpq -n")]
    [InlineData("ntpq -n -n")]
    [InlineData("sudo ntpq")]
    [InlineData("/usr/sbin/ntpq -n")]
    [InlineData("echo \"version > /tmp/x\" | ntpq")]                 // ntpq 의 > 는 파일을 새로 쓴다
    [InlineData("echo \"version > /tmp/x\" | sudo ntpq")]
    [InlineData("echo 'host localhost >/tmp/x' | ntpq -n")]
    [InlineData("awk '{print \"host \" $1}' /var/log/auth.log | ntpq")]   // host 이름 은 DNS 로 나간다
    public void p_없는_ntpq_는_표준_입력을_명령으로_읽어_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("ntpq -p")]
    [InlineData("ntpq -pn")]
    [InlineData("ntpq -np")]
    [InlineData("ntpq -n -p")]
    [InlineData("ntpq -p -n")]
    [InlineData("sudo ntpq -pn")]
    [InlineData("ntpq -pn | head -n 5")]
    public void p_가_있는_ntpq_는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);

    /// <summary>같은 꼴(표준 입력을 명령 · 질의 · 설정으로 읽는 것)이 허용 목록에 다시 생기지 않게 지킨다</summary>
    [Theory]
    [InlineData("echo tracking | chronyc")]
    [InlineData("echo tracking | chronyc -n -c")]
    [InlineData("echo web9.evil.example | nslookup")]
    [InlineData("echo web9.evil.example | nslookup -type=a")]
    [InlineData("echo web9.evil.example | nslookup -")]
    [InlineData("echo web9.evil.example | dig -f -")]
    [InlineData("echo web9.evil.example | host")]
    [InlineData("echo \"dst web9.evil.example\" | ss -F -")]
    [InlineData("echo \"dst web9.evil.example\" | ss -tF-")]
    [InlineData("echo \"dst web9.evil.example\" | ss --filter=-")]
    [InlineData("echo \"link set eth0 down\" | sudo ip -batch -")]
    [InlineData("echo \"link set eth0 down\" | sudo ip -b -")]
    [InlineData("echo vm.swappiness=1 | sudo sysctl -p -")]
    [InlineData("echo 2020-01-01 | date -f -")]
    [InlineData("echo x | ntpdc")]
    [InlineData("echo x | bc")]
    [InlineData("echo x | ed")]
    [InlineData("echo x | mysql")]
    [InlineData("echo x | redis-cli")]
    [InlineData("echo x | sqlite3")]
    public void 표준_입력을_명령으로_읽는_도구는_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    // ---------------------------------------------------------------- d-02

    [Theory]
    [InlineData("lsof -D b/tmp/x")]
    [InlineData("lsof -Db/tmp/x")]
    [InlineData("lsof -Db")]
    [InlineData("lsof -D")]
    [InlineData("sudo lsof -D u/tmp/x")]
    [InlineData("lsof -nDb/tmp/x")]
    [InlineData("lsof -nPDb/tmp/x")]
    [InlineData("lsof -oDb/tmp/x")]                                   // -o · -s 는 뒤가 숫자(-s 는 TCP: · UDP:)가 아니면 값이 없다
    [InlineData("lsof -sDb/tmp/x")]
    [InlineData("lsof -i -Db/tmp/x")]
    [InlineData("lsof -i-Db/tmp/x")]
    public void lsof_의_장치_캐시_옵션은_승인_창(string cmd) => Assert.False(Sh(cmd), cmd);

    [Theory]
    [InlineData("lsof -nP -iUDP")]                                    // 값 안의 D
    [InlineData("lsof -nPiUDP")]
    [InlineData("lsof -i4UDP:53")]
    [InlineData("lsof -iUDP@10.0.0.5:53")]
    [InlineData("lsof -nP -iUDP -sUDP:Idle")]
    [InlineData("lsof -nP -iTCP -sTCP:LISTEN")]
    [InlineData("lsof -c Docker")]
    [InlineData("lsof -uDOMAIN")]
    [InlineData("lsof -dDEL")]
    [InlineData("lsof -FpcDi")]
    [InlineData("lsof +D /var/log")]                                  // +D 는 폴더 아래 열린 파일 찾기
    [InlineData("lsof +L1")]
    [InlineData("lsof -p 123")]
    [InlineData("lsof")]
    public void 흔한_lsof_는_그대로_자동(string cmd) => Assert.True(Sh(cmd), cmd);
}
