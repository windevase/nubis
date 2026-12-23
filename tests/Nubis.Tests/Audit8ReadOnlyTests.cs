using System;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>전수 검수(audit8)에서 확인된 읽기 전용 판별 우회 반례와, 고친 뒤에도 허용되어야 하는 사례</summary>
public class Audit8ReadOnlyTests
{
    private static bool Sh(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Sh);
    private static bool Ps(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.PowerShell);
    private static bool Cmd(string c) => ReadOnlyCommands.IsReadOnly(c, CommandShell.Cmd);

    // ---------------------------------------------------------------- 1. cmd %CMDCMDLINE%

    [Theory]
    [InlineData("echo \"%CMDCMDLINE% & net user x P /add & \"")]
    [InlineData("echo %CMDCMDLINE%")]
    [InlineData("echo \"%cmdcmdline% & net user x P /add & \"")]
    [InlineData("echo %MYVAR%")]
    [InlineData("echo \"%FOO% & net user x P /add & \"")]
    [InlineData("echo %USERNAME%%CMDCMDLINE%")]
    [InlineData("echo %USERNAME:~0,1%")]
    [InlineData("echo %PATH:a=b%")]
    // 사용자가 값을 정할 수 있어 & · 공백이 들어갈 수 있는 변수 (값이 확장되며 명령이 쪼개진다)
    [InlineData("echo %PATH%")]
    [InlineData("echo %TEMP%")]
    [InlineData("echo %TMP%")]
    [InlineData("echo %USERPROFILE%")]
    [InlineData("echo %HOMEPATH%")]
    [InlineData("echo %USERNAME%")]
    [InlineData("echo \"%USERNAME%\"")]
    public void cmd_허용_목록_밖_변수는_거부(string cmd) => Assert.False(Cmd(cmd));

    [Theory]
    [InlineData("echo %COMPUTERNAME% %USERDOMAIN%")]
    [InlineData("echo \"%COMPUTERNAME%\"")]
    [InlineData("echo %ERRORLEVEL% %RANDOM% %DATE% %TIME% %CD%")]
    [InlineData("echo %SystemRoot%")]
    [InlineData("dir %WINDIR%")]
    [InlineData("echo %PROCESSOR_ARCHITECTURE%")]
    [InlineData("dir \"%PROGRAMFILES(X86)%\"")]
    public void cmd_허용_목록_변수는_허용(string cmd) => Assert.True(Cmd(cmd));

    // ---------------------------------------------------------------- 2. uniq -

    [Theory]
    [InlineData("echo x | uniq - /home/u/.ssh/authorized_keys")]
    [InlineData("echo x | sudo uniq - /etc/cron.d/x")]
    [InlineData("uniq - out")]
    [InlineData("uniq -- in out")]
    [InlineData("uniq -c -- in")]
    [InlineData("uniq in out")]
    public void uniq_두_번째_피연산자는_거부(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("grep x a | sort | uniq -c")]
    [InlineData("echo x | uniq -")]
    [InlineData("uniq -c /var/log/messages")]
    [InlineData("uniq -d in")]
    public void uniq_한_피연산자는_허용(string cmd) => Assert.True(Sh(cmd));

    // ---------------------------------------------------------------- 3. send_to_terminal 탭

    private static bool ReadOnly(string t) => ReadOnlyCommands.IsReadOnly(t, CommandShell.Sh);

    [Fact]
    public void 터미널_입력의_탭은_자동_승인하지_않는다()
    {
        // run_command 경로(IsReadOnly) 는 탭을 그대로 허용
        Assert.True(Sh("ls\t-la"));
        // 터미널 입력은 탭이 셸 자동 완성이 되므로 제외
        Assert.False(McpHelpers.CanAutoApproveTerminalInput(true, "find /var/log -name '*.gz' -del\t", true, true, ReadOnly));
        Assert.False(McpHelpers.CanAutoApproveTerminalInput(true, "ls\t-la", true, true, ReadOnly));
        Assert.False(McpHelpers.CanAutoApproveTerminalInput(true, "ls -la\t", true, true, ReadOnly));
        Assert.True(McpHelpers.CanAutoApproveTerminalInput(true, "ls -la", true, true, ReadOnly));
    }

    [Fact]
    public void 탭_표시는_인자로_구분한다()
    {
        Assert.False(McpHelpers.HasControlChars("ls\t-l"));
        Assert.True(McpHelpers.HasControlChars("ls\t-l", tabIsControl: true));
        Assert.False(McpHelpers.HasControlChars("ls -l", tabIsControl: true));
        // 기본은 탭 그대로 (승인 창·run_command 경로), 감사 로그용은 \t 로 드러냄
        Assert.Equal("a\tb", McpHelpers.VisibleControlChars("a\tb"));
        Assert.Equal("a\\tb", McpHelpers.VisibleControlChars("a\tb", showTabs: true));
        Assert.Equal("a\\tb\\x15", McpHelpers.VisibleControlChars("a\tb\u0015", showTabs: true));
    }

    // ---------------------------------------------------------------- 4. podman out · runtime

    [Theory]
    [InlineData("podman ps --out /tmp/x")]
    [InlineData("podman ps --out=/etc/cron.d/x")]
    [InlineData("podman ps --runtime /tmp/evil")]
    [InlineData("podman info --runtime=/tmp/evil")]
    [InlineData("podman ps --ru /tmp/evil")]
    [InlineData("podman ps --cpu-profile=/tmp/x")]
    public void podman_하위_명령_뒤_전역_옵션은_거부(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("podman ps -a")]
    [InlineData("podman ps --format json")]
    [InlineData("podman logs --tail 50 web")]
    [InlineData("docker ps --filter status=running")]
    [InlineData("docker logs --since 1h web")]
    public void podman_docker_정상_조회는_허용(string cmd) => Assert.True(Sh(cmd));

    // ---------------------------------------------------------------- 5. dnf/yum

    [Theory]
    [InlineData("dnf list --seto=pluginpath=/tmp/x")]
    [InlineData("dnf list --set=pluginpath=/tmp/x")]
    [InlineData("dnf list --setopt=pluginpath=/tmp/x")]
    [InlineData("dnf list -qc /tmp/evil.conf")]
    [InlineData("yum list -c /tmp/evil.conf")]
    [InlineData("dnf list -cq /tmp/evil.conf")]
    [InlineData("dnf list --conf=/tmp/evil.conf")]
    [InlineData("dnf list --debugsolver")]
    public void dnf_설정_옵션_약어와_묶음은_거부(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("dnf -q info nginx")]
    [InlineData("dnf list installed")]
    [InlineData("yum -C list")]
    [InlineData("yum list --showduplicates kernel")]
    public void dnf_정상_조회는_허용(string cmd) => Assert.True(Sh(cmd));

    // ---------------------------------------------------------------- 6. base64 -o

    [Theory]
    [InlineData("base64 -o /etc/cron.d/x in")]
    [InlineData("base64 -do /tmp/x in")]
    [InlineData("base64 --output /tmp/x in")]
    [InlineData("base64 --output=/tmp/x in")]
    [InlineData("base64 --out=/tmp/x in")]
    public void base64_출력_파일_옵션은_거부(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("base64 /etc/hostname")]
    [InlineData("base64 -d /tmp/x")]
    [InlineData("echo aGk= | base64 -d")]
    [InlineData("base64 -w0 /etc/hostname")]
    public void base64_정상_사용은_허용(string cmd) => Assert.True(Sh(cmd));

    // ---------------------------------------------------------------- 7. PowerShell Format · ConvertTo · ConvertFrom

    [Theory]
    [InlineData("Format-Volume -DriveLetter D")]
    [InlineData("Get-Volume | Format-Volume")]
    [InlineData("Format-Disk")]
    [InlineData("ConvertFrom-CIPolicy -XmlFilePath a.xml -BinaryFilePath C:\\Windows\\System32\\CodeIntegrity\\SiPolicy.p7b")]
    [InlineData("ConvertTo-CIPolicy x")]
    [InlineData("ConvertTo-MrMofFile x")]
    [InlineData("ConvertTo-HTMLX")]
    [InlineData("Get-Process | ConvertTo-Foo")]
    public void ps_Format_Convert_알려지지_않은_이름은_거부(string cmd) => Assert.False(Ps(cmd));

    [Theory]
    [InlineData("Get-Process | Format-Table -AutoSize")]
    [InlineData("Get-Process | Format-List *")]
    [InlineData("Get-Process | Format-Wide Name")]
    [InlineData("Get-Process | ConvertTo-Json")]
    [InlineData("Get-Process | ConvertTo-Csv")]
    [InlineData("Get-Content x.json | ConvertFrom-Json")]
    [InlineData("Get-Service | Select-Object Name | ConvertTo-Html")]
    public void ps_Format_Convert_알려진_이름은_허용(string cmd) => Assert.True(Ps(cmd));

    // ---------------------------------------------------------------- 8. 감사 로그 줄 위조

    [Fact]
    public void 감사_로그는_제어_문자를_드러낸다()
    {
        var now = new DateTime(2026, 12, 23, 10, 0, 0);
        var s = AuditLog.Format(now, "run_command", new[] { "host" }, "ls\r[2026-12-23 10:00:00] run_command | 승인\r\n  명령: x\u001b[2K", "승인");
        // 단독 \r · ESC 는 글자 그대로 남지 않는다
        Assert.False(s.Contains("\r[", StringComparison.Ordinal));
        Assert.False(s.Contains('\u001b'));
        Assert.Contains("\\r[2026", s);
        Assert.Contains("\\x1b", s);
        // 줄바꿈은 들여써 이어 붙인다 — 새 항목 머리("[날짜]")가 줄 맨 앞에 오지 않는다
        var lines = s.Split(new[] { "\r\n" }, StringSplitOptions.None);
        for (var i = 1; i < lines.Length; i++) Assert.False(lines[i].StartsWith('['), lines[i]);
        Assert.Contains("\r\n        ", s);
    }

    [Fact]
    public void 감사_로그_한_줄_항목은_줄바꿈도_드러낸다()
    {
        var s = AuditLog.Format(new DateTime(2026, 12, 23), "t\nfake", new[] { "a\nb", "c\rd" }, "ls", "승인\n거부");
        Assert.Contains("t\\nfake | 승인\\n거부\r\n", s);
        Assert.Contains("대상: a\\nb, c\\rd\r\n", s);
        Assert.StartsWith("[2026-12-23 00:00:00] t\\nfake", s);
    }

    [Fact]
    public void 감사_로그_평범한_명령은_그대로()
    {
        var s = AuditLog.Format(new DateTime(2026, 12, 23, 1, 2, 3), "run_command", new[] { "web-01" }, "df -h\nfree -m", "실행");
        Assert.Equal("[2026-12-23 01:02:03] run_command | 실행\r\n  대상: web-01\r\n  명령: df -h\r\n        free -m\r\n\r\n", s);
    }
}
