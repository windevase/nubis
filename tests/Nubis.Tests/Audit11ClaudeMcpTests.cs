using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nubis.Tests;

public class Audit11ClaudeMcpTests
{
    private static bool Sh(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Sh);
    private static bool Ps(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.PowerShell);
    private static bool Cmd(string cmd) => ReadOnlyCommands.IsReadOnly(cmd, CommandShell.Cmd);

    // ---------------------------------------------------------------- ReadOnlyCommands: GNU grep --context

    [Theory]
    [InlineData("grep --context foo /etc/shadow")]
    [InlineData("grep --context error /home/u/.ssh/id_rsa")]
    [InlineData("grep -r --context foo /etc")]
    [InlineData("grep --context 2 error /var/log/syslog")]
    [InlineData("grep -C 2 error /var/log/syslog")]
    public void Grep_Context_DoesNotSwallowTarget(string cmd) => Assert.False(Sh(cmd));

    [Theory]
    [InlineData("grep --context=2 error /var/log/syslog")]
    [InlineData("grep -C2 error /var/log/syslog")]
    public void Grep_Context_AllowedOnLogFile(string cmd) => Assert.True(Sh(cmd));

    // ---------------------------------------------------------------- ReadOnlyCommands: checksum -c / --check

    [Theory]
    [InlineData("md5sum -c /tmp/sums.txt")]
    [InlineData("md5sum --check /var/log/sums.txt")]
    [InlineData("sha1sum -c /tmp/sums.txt")]
    [InlineData("sha256sum -c /tmp/sums.txt")]
    [InlineData("sha256sum --ch /tmp/sums.txt")]
    [InlineData("sha512sum -c /tmp/sums.txt")]
    [InlineData("cksum --check /tmp/sums.txt")]
    public void Checksum_CheckFlag_Rejected(string cmd) => Assert.False(Sh(cmd));

    [Fact]
    public void Checksum_WithoutCheckFlag_Allowed() => Assert.True(Sh("sha256sum /var/log/syslog"));

    // ---------------------------------------------------------------- ReadOnlyCommands: jq --run-tests / --argfile

    [Theory]
    [InlineData("jq --run-tests")]
    [InlineData("jq --run /var/log/a.log")]
    [InlineData("jq --argfile x /etc/passwd . /var/log/a.log")]
    [InlineData("jq --argf x /etc/passwd .")]
    public void Jq_RunTestsAndArgfile_Rejected(string cmd) => Assert.False(Sh(cmd));

    // ---------------------------------------------------------------- ReadOnlyCommands: PowerShell

    [Theory]
    [InlineData("Get-WinEvent")]
    [InlineData("Get-WinEvent -MaxEvents 5")]
    [InlineData("Get-WinEvent -FilterXPath '*[System[EventID=4624]]'")]
    [InlineData("Get-EventLog")]
    [InlineData("Get-EventLog -Newest 5")]
    public void EventLog_RequiresExplicitSelection(string cmd) => Assert.False(Ps(cmd));

    [Theory]
    [InlineData("Get-WinEvent -LogName System -MaxEvents 5")]
    [InlineData("Get-WinEvent -ListLog Application")]
    [InlineData("Get-WinEvent -ProviderName 'Service Control Manager' -MaxEvents 5")]
    [InlineData("Get-EventLog -LogName System -Newest 5")]
    [InlineData("Get-EventLog -List")]
    public void EventLog_WithExplicitSelection_Allowed(string cmd) => Assert.True(Ps(cmd));

    [Fact]
    public void GetModule_FormatListStar_Rejected() => Assert.False(Ps("Get-Module | Format-List *"));

    [Fact]
    public void GetPfxCertificate_RemovedFromSources() => Assert.False(Ps("Get-PfxCertificate C:\\Windows\\Logs\\a.log"));

    // ---------------------------------------------------------------- ReadOnlyCommands: Windows sort & stdin

    [Theory]
    [InlineData("sort /m 1024")]
    [InlineData("sort -m 1024")]
    [InlineData("sort /memory 1024")]
    [InlineData("sort /rec 1024")]
    [InlineData("sort /record_maximum 1024")]
    [InlineData("sort /l C")]
    [InlineData("sort /t C:\\temp")]
    public void WinSort_SwitchValueNotCountedAsFileOperand(string cmd)
    {
        Assert.False(Cmd(cmd));
        Assert.False(Ps(cmd));
    }

    [Theory]
    [InlineData("find /var/log -files0-from -")]
    [InlineData("du --files0-from=-")]
    [InlineData("wc --files0-from=-")]
    [InlineData("sort --files0-from=-")]
    public void ShExtraPathOptions_StdinDash_Rejected(string cmd) => Assert.False(Sh(cmd));

    // ---------------------------------------------------------------- McpHelpers

    [Theory]
    [InlineData(@"C:\Users\alice\.ssh\id_rsa::$DATA")]
    [InlineData(@"C:\Users\alice\.ssh\id_rsa.")]
    [InlineData(@"C:\Users\alice\.ssh\id_rsa ")]
    [InlineData(@"C:\Users\ALICE~1\.ssh\config")]
    [InlineData(@"C:\Users\alice\PROGRA~1\secret.txt")]
    [InlineData(@"/tmp/foo:bar")]
    public void IsSensitiveRemotePath_WindowsBypassVectors_Detected(string path) =>
        Assert.True(McpHelpers.IsSensitiveRemotePath(path));

    [Theory]
    [InlineData(@"/\localhost\c$\Windows\win.ini")]
    [InlineData(@"\/127.0.0.1\c$\Windows\win.ini")]
    [InlineData(@"//localhost/c$/Windows/win.ini")]
    [InlineData(@"//fileserver/admin$/x")]
    public void IsLocalOrAdminUnc_MixedSlashes_Detected(string path) =>
        Assert.True(McpHelpers.IsLocalOrAdminUnc(path));

    [Fact]
    public void IsLocalOrAdminUnc_DevicePrefix_Excluded()
    {
        Assert.False(McpHelpers.IsLocalOrAdminUnc(@"\\?\C:\Windows\win.ini"));
        Assert.False(McpHelpers.IsLocalOrAdminUnc(@"\\.\pipe\test"));
    }

    // ---------------------------------------------------------------- ClaudeGuard

    [Fact]
    public void ClaudeGuard_HasNewRules_WithoutDuplicates()
    {
        var rules = ClaudeGuard.DenyRules(@"C:\Users\a\AppData\Roaming\Nubis");
        Assert.Equal(rules.Count, rules.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("Read(//c/Users/a/AppData/Roaming/Nubis/settings.json*)", rules);
        Assert.Contains("Edit(//c/Users/a/AppData/Roaming/Nubis/claude/CLAUDE.local.md)", rules);
        Assert.Contains("Bash(*ProtectedClientSecret*)", rules);
        Assert.Contains("PowerShell(*ProtectedClientSecret*)", rules);
    }

    // ---------------------------------------------------------------- McpImportArgs

    [Theory]
    [InlineData("{\"source\":\"table\",\"text\":\"a\",\"group\":\"prod\\u202e\"}")]
    [InlineData("{\"source\":\"table\",\"text\":\"a\",\"group_prefix\":\"pre\\u200b\"}")]
    public void ParseArgs_InvisibleCharsInGroup_Rejected(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Throws<McpToolException>(() => McpImport.ParseArgs(doc.RootElement));
    }

    // ---------------------------------------------------------------- McpServer

    [Theory]
    [InlineData("127.0.0.1", 80, true)]
    [InlineData("localhost", 80, true)]
    [InlineData("[::1]", 80, true)]
    [InlineData("127.0.0.1:80", 80, true)]
    [InlineData("127.0.0.1", 12345, false)]
    [InlineData("evil.example", 80, false)]
    public void IsAllowedHost_Port80(string host, int port, bool expected) =>
        Assert.Equal(expected, McpServer.IsAllowedHost(host, port));

    [Fact]
    public async Task McpServer_CancelWorksWhen32ToolsBlocked_AndDuplicateIdRejected()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tool = new McpTool("slow", "slow tool", new { type = "object", properties = new { } }, async _ =>
        {
            var ct = McpRequest.Token;
            if (Interlocked.Increment(ref entered) == 32) allEntered.TrySetResult();
            using var reg = ct.Register(() => { });
            await Task.Delay(Timeout.Infinite, ct);
            await gate.Task;
            return "done";
        });

        using var server = new McpServer(new[] { tool }, "test");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);

        async Task<HttpResponseMessage> PostAsync(object payload)
        {
            var json = JsonSerializer.Serialize(payload);
            return await http.PostAsync(server.Url, new StringContent(json, Encoding.UTF8, "application/json"));
        }

        // Launch 32 blocked tools/call requests
        var tasks = new List<Task<HttpResponseMessage>>();
        for (var i = 1; i <= 32; i++)
        {
            var id = i;
            tasks.Add(Task.Run(() => PostAsync(new
            {
                jsonrpc = "2.0",
                id,
                method = "tools/call",
                @params = new { name = "slow", arguments = new { } },
            })));
        }

        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Duplicate in-flight request id must be rejected with -32600
        using (var dupResp = await PostAsync(new { jsonrpc = "2.0", id = 1, method = "ping" }))
        {
            var dupBody = await dupResp.Content.ReadAsStringAsync();
            using var dupDoc = JsonDocument.Parse(dupBody);
            Assert.Equal(-32600, dupDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Ping must still succeed while 32 tool calls are blocked
        using (var pingResp = await PostAsync(new { jsonrpc = "2.0", id = 999, method = "ping" }))
        {
            Assert.True(pingResp.IsSuccessStatusCode);
        }

        // Cancel request 1 via notifications/cancelled while 32 tool calls are blocked
        using (var cancelResp = await PostAsync(new
        {
            jsonrpc = "2.0",
            method = "notifications/cancelled",
            @params = new { requestId = 1 },
        }))
        {
            Assert.Equal(System.Net.HttpStatusCode.Accepted, cancelResp.StatusCode);
        }

        var firstBody = await (await tasks[0]).Content.ReadAsStringAsync();
        using var firstDoc = JsonDocument.Parse(firstBody);
        var firstText = firstDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
        Assert.Contains("취소", firstText);

        // Cancel remaining calls and wait cleanly
        server.CancelAll();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        gate.TrySetResult();
    }
}
