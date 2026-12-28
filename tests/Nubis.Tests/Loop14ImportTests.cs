using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프14 가져오기 회귀 테스트: 미리보기 · 승인 창에 보인 점프 서버와 등록 결과가 언제나 같음, 이름이 다른 목록의 배스천과 사설 IP 만 같은 표의 배스천은 체크를 끔</summary>
public class Loop14ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Unsure = "다른 지점의 것일 수 있습니다", OneHop = "한 단계만";

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null) => new() { Label = label, Address = address, PublicIp = pub, Port = 22, Protocol = Protocol.Ssh };

    /// <summary>MCP 와 같은 순서로 골라 등록하고, 승인 줄에 점프 서버가 보인 줄 ⇔ 점프 서버가 연결된 줄인지 확인한다. 돌려주는 값 = 추가된 호스트 → 점프 서버 이름</summary>
    private static Dictionary<string, string?> ApplyAsShown(ImportPlan plan, List<HostEntry> hosts, params string[] select)
    {
        var rows = McpImport.SelectRows(plan.Rows, select, false).Selected;
        var shown = McpImport.ApprovalTargets(rows).Zip(rows).Where(x => x.Second.Status == ImportStatus.New).Select(x => x.First).ToList();
        var before = hosts.Count;
        ImportMerge.Apply(plan, rows, hosts, false);
        var added = hosts.Skip(before).ToList();
        Assert.Equal(shown.Count, added.Count);
        var result = new Dictionary<string, string?>();
        foreach (var (line, host) in shown.Zip(added))
        {
            var jump = hosts.FirstOrDefault(h => h.Id == host.JumpHostId);
            Assert.True((jump != null) == (line.Contains("점프 서버 ") && !line.Contains("점프 서버 없이")), $"{line} → {jump?.Label ?? "없음"}\n{string.Join("\n", plan.Rows.Select(r => $"{r.NameText}|{r.AddressText}|{r.Source.JumpHost}|{r.StatusText}"))}");
            if (jump != null) Assert.Contains($"점프 서버 {jump.Label} (", line);
            result[host.Label] = jump?.Label;
        }
        return result;
    }

    // ───────── c-01 ─────────

    private const string Head = "서버명|IP|점프 서버|고객사";

    [Fact]
    public void 한_단계_규칙으로_비운다고_보인_줄은_앞_줄을_고르지_않아도_비운다()
    {
        // 두 줄 모두 의심 줄이라 줄 순서대로 app-1 이 남고 web 은 비운다
        List<HostEntry> Listed() => new() { Host("gw-old", "10.0.0.10") };
        string[] table = { Head, "app-1|10.0.0.30|web|A", "web|10.0.0.20|10.0.0.10|B", "db|10.0.0.40||B" };
        var hosts = Listed();
        var plan = Plan(hosts, table);
        Assert.Contains(OneHop, plan.Rows[1].Message);
        Assert.Null(ApplyAsShown(plan, hosts)["web"]);

        hosts = Listed();
        Assert.Null(ApplyAsShown(Plan(hosts, table), hosts, "web")["web"]);

        // 가져오기 창에서 앞 줄의 체크만 끈 경우
        hosts = Listed();
        plan = Plan(hosts, Head, "app-1|10.0.0.30|web|", "web|10.0.0.20|10.0.0.10|");
        var result = ImportMerge.Apply(plan, plan.Rows.Skip(1).ToList(), hosts, false);
        Assert.Null(hosts[1].JumpHostId);
        Assert.Contains(OneHop, Assert.Single(result.Warnings));
    }

    [Fact]
    public void 의심스러워_체크하지_않는_줄_때문에_확실한_줄의_점프_서버를_비우지_않는다()
    {
        var hosts = new List<HostEntry>();
        var plan = Plan(hosts, Head, "app-1|10.0.0.30|web|A", "web|10.0.0.20|bastion|B", "bastion|10.0.0.10||B", "db|10.0.0.40||B");
        Assert.Contains(OneHop, plan.Rows[0].Message);
        Assert.Equal("bastion", ApplyAsShown(plan, hosts)["web"]);
    }

    [Fact]
    public void 자기_자신을_점프_서버로_적은_배스천은_거치지_않는다고_보이고_다른_줄은_그_배스천을_거친다()
    {
        var hosts = new List<HostEntry>();
        var plan = Plan(hosts, Head, "bastion|10.0.0.10|bastion|", "web|10.0.0.20|bastion|");
        var jumps = ApplyAsShown(plan, hosts);
        Assert.Null(jumps["bastion"]);
        Assert.Equal("bastion", jumps["web"]);
    }

    [Fact]
    public void 어떤_줄을_고르든_승인_창에_보인_점프_서버와_등록_결과가_같다()
    {
        var rnd = new Random(14);
        string[] names = { "bast", "web", "app", "db", "x" }, ips = { "10.0.0.10", "10.0.0.20", "10.0.0.30", "10.0.0.40", "10.0.0.50" };
        for (var i = 0; i < 4000; i++)
        {
            var hosts = rnd.Next(2) == 0 ? new List<HostEntry>() : new List<HostEntry> { Host("gw-old", "10.0.0.10") };
            var lines = new List<string> { "서버명|IP|공인 IP|점프 서버|고객사" };
            foreach (var k in Enumerable.Range(0, 5).OrderBy(_ => rnd.Next()).Take(rnd.Next(2, 6)).ToList())
            {
                var j = rnd.Next(5);
                // 같은 주소를 다른 이름으로 한 번 더 적은 줄(중복)도 섞는다
                var ip = rnd.Next(4) == 0 ? ips[rnd.Next(5)] : ips[k];
                lines.Add($"{names[k]}|{ip}|{(rnd.Next(3) == 0 ? "1.1.1." + rnd.Next(1, 4) : "")}|{(rnd.Next(2) == 0 ? "" : rnd.Next(2) == 0 ? names[j] : ips[j])}|{(rnd.Next(2) == 0 ? "" : rnd.Next(2) == 0 ? "A" : "B")}");
            }
            ApplyAsShown(Plan(hosts, lines.ToArray()), hosts, rnd.Next(2) == 0 ? Array.Empty<string>() : names.Where(_ => rnd.Next(2) == 0).ToArray());
        }
    }

    // ───────── c-02 ─────────

    [Fact]
    public void 점프_서버로_적은_줄이_중복이면_그_대신_등록되는_줄을_점프_서버로_보인다()
    {
        string[] table = { "서버명|IP|공인 IP|점프 서버", "bastion|10.0.0.5|1.1.1.5|", "bastion2|10.0.0.5||", "web|10.0.0.10||bastion2" };
        var hosts = new List<HostEntry>();
        var plan = Plan(hosts, table);
        Assert.Equal(ImportStatus.Duplicate, plan.Rows[1].Status);
        var (one, _) = McpImport.SelectRows(plan.Rows, new[] { "web" }, false);
        Assert.Contains("점프 서버 없이 등록", Assert.Single(McpImport.ApprovalTargets(one)));
        Assert.False(McpImport.AnyJumpHost(one));
        Assert.Null(ApplyAsShown(plan, hosts, "web")["web"]);

        // 이름이 다르고 한쪽의 공인 IP 만 알면 다른 지점의 배스천일 수 있어 체크를 끈다 (루프15 e-02) — 골라 등록하면 보인 줄을 거친다
        Assert.True(plan.Rows[2].JumpUnsure && !plan.Rows[2].IsSelected);
        hosts = new List<HostEntry>();
        Assert.Equal("bastion", ApplyAsShown(Plan(hosts, table), hosts, "bastion", "web")["web"]);

        // 둘 다 공인 IP 가 없으면 한 서버를 별칭으로 한 번 더 적은 것으로 본다
        table[1] = "bastion|10.0.0.5||";
        hosts = new List<HostEntry>();
        Assert.Equal("bastion", ApplyAsShown(Plan(hosts, table), hosts)["web"]);
    }

    // ───────── e-01 · e-02 ─────────

    [Theory]
    [InlineData("10.0.0.10")]
    [InlineData("sel-bastion")]
    public void 표의_배스천이_이름이_다른_목록의_배스천과_사설_IP_만_같으면_체크를_끄고_이유를_보인다(string spec)
    {
        var hosts = new List<HostEntry> { Host("pus-bastion", "10.0.0.10") };
        var plan = Plan(hosts, "서버명|사설 IP|공인 IP|점프 서버", "sel-bastion|10.0.0.10|1.1.1.9|", $"sel-web01|10.0.0.11|1.1.1.21|{spec}", $"sel-db01|10.0.0.12||{spec}");
        Assert.Equal(ImportStatus.Existing, plan.Rows[0].Status);
        Assert.All(plan.Rows.Skip(1), r =>
        {
            Assert.True(r.JumpUnsure && !r.IsSelected);
            Assert.Contains(Unsure, r.Message);
            Assert.Contains("'pus-bastion' 와 이름이 다르고", r.Message);
        });
        Assert.Empty(ApplyAsShown(plan, hosts));
    }

    [Fact]
    public void 이름이_같거나_목록의_공인_IP_가_같거나_표에도_공인_IP_가_없거나_클라우드_호스트면_그대로_연결한다()
    {
        string[] Table(string pub) => new[] { "서버명|사설 IP|공인 IP|점프 서버", $"bastion|10.0.0.10|{pub}|", "web01|10.0.0.11||bastion" };
        var cloud = Host("i-bastion", "10.0.0.10");
        cloud.CloudProfileId = Guid.NewGuid();
        foreach (var (listed, pub) in new[] { (Host("Bastion", "10.0.0.10"), "1.1.1.9"), (Host("gw", "10.0.0.10", "1.1.1.9"), "1.1.1.9"), (Host("gw", "10.0.0.10"), ""), (cloud, "1.1.1.9") })
        {
            var row = Plan(new List<HostEntry> { listed }, Table(pub)).Rows[1];
            Assert.True(row.IsSelected && !row.JumpUnsure && row.JumpLabel!.StartsWith(listed.Label), $"{listed.Label} {pub}: {row.Message}");
        }
    }

    [Fact]
    public void 표에_배스천_줄이_없어_꺼진_줄은_그_이유를_보인다()
    {
        var row = Assert.Single(Plan(new List<HostEntry> { Host("bastion", "10.0.0.10") }, "서버명|사설 IP|점프 서버", "web03|10.0.0.13|10.0.0.10").Rows);
        Assert.True(row.JumpUnsure);
        Assert.Contains("이 표에 점프 서버 줄이 없어 목록의 'bastion' 로 연결합니다", row.DetailTip);
    }

    // ───────── e-04 ─────────

    [Fact]
    public void 확인_창은_점프_서버마다_묶어_모든_점프_서버와_줄_수를_보인다()
    {
        var hosts = new List<HostEntry> { Host("bas-a", "10.0.0.10"), Host("bas-b", "10.0.1.10") };
        var lines = new List<string> { "서버명|사설 IP|점프 서버" };
        for (var i = 0; i < 30; i++) lines.Add($"a{i}|10.0.0.{i + 20}|10.0.0.10");
        lines.Add("b0|10.0.1.20|10.0.1.10");
        var plan = Plan(hosts, lines.ToArray());
        var shown = ImportHostsDialog.JumpRiskLines(plan.Rows);
        Assert.Equal(2, shown.Count);
        Assert.StartsWith("bas-a (10.0.0.10) ← 30개: a0, a1,", shown[0]);
        Assert.EndsWith("… 외 20개", shown[0]);
        Assert.Equal("bas-b (10.0.1.10) ← 1개: b0", shown[1]);
    }
}

/// <summary>최소 크기의 실제 창에서 "확인 필요" 줄이 보이는지 (e-03)</summary>
[Collection("ui-app")]
public class Loop14ImportDialogTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [Fact]
    public void 창을_최소_크기로_줄여도_경고와_함께_미리보기_줄이_두_줄_넘게_보인다() => UiTestHost.Run(_ =>
    {
        var dlg = (ImportHostsDialog)Activator.CreateInstance(typeof(ImportHostsDialog), Any, null, new object[] { new List<HostEntry>() }, null)!;
        try
        {
            dlg.Show();
            var table = new StringBuilder("고객사\t서버명\t공인 IP\t사설 IP\t점프 서버\r\nA\tbas\t1.1.1.5\t10.0.0.10\t\r\n");
            for (var i = 1; i <= 6; i++) table.Append($"A\tweb{i}\t1.1.1.{(i % 2 == 0 ? 77 : 88)}\t10.0.0.{i}\t10.0.0.10\r\nB\tdb{i}\t\t10.0.0.{i + 20}\t10.0.0.10\r\n");
            typeof(ImportHostsDialog).GetMethod("SetSource", Any)!.Invoke(dlg, new object[] { TableImport.Parse(table.ToString()), "표" });
            T Named<T>(string name) where T : class => (T)dlg.FindName(name);
            var (list, paste, warnings) = (Named<ListBox>("RowList"), Named<TextBox>("PasteBox"), Named<ScrollViewer>("WarningsScroll"));
            dlg.UpdateLayout();
            Assert.Equal((112.0, Visibility.Visible), (paste.Height, warnings.Visibility));

            (dlg.Width, dlg.Height) = (dlg.MinWidth, dlg.MinHeight);
            dlg.UpdateLayout();
            Assert.Equal(Visibility.Visible, Named<TextBlock>("AttentionText").Visibility);
            Assert.Equal(Visibility.Visible, Named<Border>("WarningsBox").Visibility);
            var row = ((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0)).ActualHeight;
            Assert.True(list.ActualHeight >= row * 2, $"목록 {list.ActualHeight}, 줄 {row}");

            // 경고는 머리글을 누르면 볼 수 있고, 다시 키우면 원래대로
            typeof(ImportHostsDialog).GetMethod("OnToggleWarnings", Any)!.Invoke(dlg, new object?[] { null, null });
            Assert.Equal(Visibility.Visible, warnings.Visibility);
            typeof(ImportHostsDialog).GetMethod("OnToggleWarnings", Any)!.Invoke(dlg, new object?[] { null, null });
            Assert.Equal(Visibility.Collapsed, warnings.Visibility);
            dlg.Height = 700;
            dlg.UpdateLayout();
            Assert.Equal((112.0, Visibility.Visible), (paste.Height, warnings.Visibility));
        }
        finally { dlg.Close(); }
    });
}
