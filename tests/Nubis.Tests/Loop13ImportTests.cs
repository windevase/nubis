using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프13 가져오기 회귀 테스트: 목록에서만 찾은 점프 서버 · 이름으로 적은 다른 고객사의 점프 서버는 체크를 끔, 점프 서버를 함께 고르지 않은 줄의 승인 창 안내</summary>
public class Loop13ImportTests
{
    private const string Head = "서버명|공인 IP|사설 IP|점프 서버";
    private const string Unsure = "다른 지점의 것일 수 있습니다";
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };

    private static List<ImportedHost> Read(params string[] lines) =>
        TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts;

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) => ImportMerge.Plan(Read(lines), hosts, D);

    private static ImportPlan Import(List<HostEntry> hosts, params string[] lines)
    {
        var plan = Plan(hosts, lines);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, updateExisting: false);
        return plan;
    }

    private static bool[] Checked(ImportPlan plan) => plan.Rows.Select(r => r.IsSelected).ToArray();

    // ───────── e-02 ─────────

    [Theory]
    [InlineData("2.2.2.1", "2.2.2.2")]   // A1
    [InlineData("2.2.2.1", "2.2.2.1")]   // A2 NAT 하나
    [InlineData("", "")]                 // A3 공인 IP 없음
    public void 목록에서_사설_IP_로만_찾은_점프_서버는_체크를_끄고_알린다(string web1, string web2)
    {
        // 앞 지점은 NAT 가 둘이라 배스천만 등록되고 웹 줄은 꺼진 채 남는다 — 사설 IP 가 겹친다는 근거가 목록에 없다
        var hosts = new List<HostEntry>();
        Import(hosts, Head, "a-bastion|1.1.1.9|10.0.0.10|", "a-web1|1.1.1.1|10.0.0.1|10.0.0.10", "a-web2|1.1.1.1|10.0.0.2|10.0.0.10", "a-web3|1.1.1.2|10.0.0.3|10.0.0.10", "a-web4|1.1.1.2|10.0.0.4|10.0.0.10");
        Assert.Equal("a-bastion", Assert.Single(hosts).Label);
        var plan = Import(hosts, Head, $"b-web1|{web1}|10.0.0.1|10.0.0.10", $"b-web2|{web2}|10.0.0.2|10.0.0.10", "b-db1||10.0.0.5|10.0.0.10");
        Assert.DoesNotContain(plan.Rows, r => r.IsSelected);
        Assert.All(plan.Rows, r => Assert.Contains(Unsure, r.Message));
        Assert.Single(hosts);
    }

    [Fact]
    public void 표에_배스천_줄이_있거나_이름으로_적거나_공인_IP_가_같으면_목록의_배스천에_그대로_연결한다()
    {
        List<HostEntry> Listed() => new() { new HostEntry { Label = "bastion", Address = "10.0.0.10", PublicIp = "1.1.1.9", Protocol = Protocol.Ssh, Port = 22 } };
        Assert.All(Plan(Listed(), Head, "bastion|1.1.1.9|10.0.0.10|", "db02||10.0.0.6|10.0.0.10").Rows, r => Assert.True(r.IsSelected));
        Assert.All(Plan(Listed(), Head, "db02||10.0.0.6|bastion").Rows, r => Assert.True(r.IsSelected && !r.JumpUnsure));
        Assert.All(Plan(Listed(), Head, "db02|1.1.1.9|10.0.0.6|10.0.0.10").Rows, r => Assert.True(r.IsSelected && !r.JumpUnsure));
    }

    // ───────── e-03 · e-04 ─────────

    [Theory]
    [InlineData("bastion")]
    [InlineData("2.2.2.9")]
    public void 이름이나_공인_주소로_적어도_고객사가_다른_배스천이면_체크를_끈다(string spec)
    {
        var plan = Plan(new List<HostEntry>(), "고객사|" + Head, $"가나|db01||10.0.0.21|{spec}", $"가나|db02||10.0.0.22|{spec}",
            "다라|bastion|2.2.2.9|10.0.0.10|", $"다라|db03||10.0.0.23|{spec}", $"다라|web01|2.2.2.11|10.0.0.11|{spec}");
        Assert.Equal(new[] { false, false, true, true, true }, Checked(plan));
        Assert.All(plan.Rows.Take(2), r => Assert.Contains(Unsure, r.Message));
    }

    [Theory]
    [InlineData("10.0.0.10", "10.0.0.9")]
    [InlineData("bastion", "a-bas")]
    public void 전용_배스천이_있는_고객이_있어도_공통_배스천을_거치는_다른_고객의_줄은_그대로_연결한다(string common, string own)
    {
        var plan = Plan(new List<HostEntry>(), "고객사|" + Head, "공통|bastion|1.1.1.9|10.0.0.10|", "가나|a-bas|1.1.1.8|10.0.0.9|", $"가나|a-web|1.1.1.11|10.0.0.11|{own}",
            $"다라|b-web|1.1.1.21|10.0.0.12|{common}", $"마바|c-web|1.1.1.22|10.0.0.13|{common}");
        Assert.All(plan.Rows, r => Assert.True(r.IsSelected && !r.JumpUnsure));
    }

    // ───────── e-05 ─────────

    [Fact]
    public void 고객사가_바뀌면_병합된_공인_IP_로_채우지_않는다()
    {
        var hosts = Read("고객사|구분|서버명|공인 IP|외부 포트|사설 IP|내부 포트", "가나|WEB|web01|1.1.1.1|10122|10.0.1.1|22", "|DB|db01||10222|10.0.2.1|22",
            "다라|WEB|web11||20122|10.0.3.1|22", "|DB|db11||20222|10.0.4.1|22");
        var to = ImportMerge.Plan(hosts, new List<HostEntry>(), D).Rows.Select(r => $"{r.AddressText}:{r.PortText}");
        Assert.Equal(new[] { "1.1.1.1:10122", "1.1.1.1:10222", "10.0.3.1:22", "10.0.4.1:22" }, to);
    }

    // ───────── c-01 ─────────

    [Fact]
    public void 체크가_꺼진_줄만_거치는_같은_서버일_수_있는_배스천은_고르지_않는다()
    {
        var plan = Plan(new List<HostEntry>(), "이름|IP|공인 IP|점프 서버|고객사", "bastion|10.0.0.5|1.1.1.5||A", "bastion|10.0.0.5|1.1.1.6||A",
            "a-web|10.0.0.10|1.1.1.10|1.1.1.6|A", "b-web|10.0.0.10|1.1.1.20|1.1.1.6|B");
        Assert.All(plan.Rows.Skip(2), r => Assert.True(r.JumpUnsure));
        Assert.Equal(new[] { true, false, false, false }, Checked(plan));
    }

    // ───────── c-02 · j-02 ─────────

    private static readonly string[] TwoNats = { Head, "bas|1.1.1.5|10.0.0.10|", "x-web|1.1.1.77|10.0.0.1|10.0.0.10", "x-db|1.1.1.77|10.0.0.2|10.0.0.10", "y-web|1.1.1.88|10.0.0.3|10.0.0.10", "y-db|1.1.1.88|10.0.0.4|10.0.0.10" };

    [Fact]
    public void 점프_서버_줄을_빼고_고르면_승인_창과_감사_로그에_점프_서버_없이_등록된다고_적는다()
    {
        var hosts = new List<HostEntry>();
        var plan = Plan(hosts, TwoNats);
        var (one, _) = McpImport.SelectRows(plan.Rows, new[] { "x-web" }, false);
        const string left = "점프 서버 없이 등록";
        Assert.Contains(left, Assert.Single(McpImport.ApprovalTargets(one)));
        Assert.Contains(left, Assert.Single(McpImport.AuditTargets(one)));
        Assert.Contains("1개", McpImport.JumpWarnings(one));
        Assert.False(McpImport.AnyJumpHost(one));
        ImportMerge.Apply(plan, one, hosts, false);
        Assert.Null(Assert.Single(hosts).JumpHostId);   // 승인 창에 적은 대로

        // 점프 서버 줄을 함께 고르거나, 이미 목록에 있으면 연결된다
        var (both, _) = McpImport.SelectRows(plan.Rows, new[] { "bas", "x-web" }, false);
        Assert.DoesNotContain(McpImport.ApprovalTargets(both), t => t.Contains(left));
        Assert.Contains("다른 지점의 것일 수 있는 호스트 1개", McpImport.JumpWarnings(both));
        hosts.Clear();
        Import(hosts, TwoNats);
        var again = Plan(hosts, TwoNats);
        var (later, _) = McpImport.SelectRows(again.Rows, new[] { "x-web" }, false);
        Assert.DoesNotContain(left, Assert.Single(McpImport.ApprovalTargets(later)));
        ImportMerge.Apply(again, later, hosts, false);
        Assert.Equal(hosts[0].Id, hosts[1].JumpHostId);
    }

    // ───────── e-01 ─────────

    [Fact]
    public void 의심_줄은_상태가_확인_필요이고_등록_전에_이름과_점프_서버를_보인다()
    {
        var plan = Plan(new List<HostEntry>(), TwoNats);
        Assert.Equal(new[] { "새 호스트", "확인 필요", "확인 필요", "확인 필요", "확인 필요" }, plan.Rows.Select(r => r.StatusText));
        Assert.Contains("4개", ImportHostsDialog.AttentionFor(plan.Rows));
        Assert.Empty(ImportHostsDialog.JumpRiskLines(plan.Rows.Where(r => r.IsSelected)));
        foreach (var r in plan.Rows) r.IsSelected = true;
        Assert.Contains("점프 서버가 다른 지점의 것일 수 있는 줄 4개", ImportHostsDialog.AttentionFor(plan.Rows));
        var lines = ImportHostsDialog.JumpRiskLines(plan.Rows);
        Assert.StartsWith("bas (", Assert.Single(lines));
        Assert.EndsWith("← 4개: x-web, x-db, y-web, y-db", lines[0]);
        plan.Rows[0].IsSelected = false;   // 배스천을 빼면 점프 서버가 비워지므로 묻지 않는다
        Assert.Empty(ImportHostsDialog.JumpRiskLines(plan.Rows.Where(r => r.IsSelected)));
        Assert.Equal("", ImportHostsDialog.AttentionFor(Plan(new List<HostEntry>(), Head, "a|1.1.1.1|10.0.0.1|").Rows));
    }
}

/// <summary>기본 너비의 실제 창에서 확인 필요 줄이 보이는지</summary>
[Collection("ui-app")]
public class Loop13ImportDialogTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [Fact]
    public void 기본_너비에서_확인_필요_상태와_합계가_잘리지_않고_보인다() => UiTestHost.Run(_ =>
    {
        var dlg = (ImportHostsDialog)Activator.CreateInstance(typeof(ImportHostsDialog), Any, null, new object[] { new List<HostEntry>() }, null)!;
        try
        {
            dlg.Show();
            var table = "서버명\t공인 IP\t사설 IP\t점프 서버\r\nbas\t1.1.1.5\t10.0.0.10\t\r\nx-web\t1.1.1.77\t10.0.0.1\t10.0.0.10\r\nx-db\t1.1.1.77\t10.0.0.2\t10.0.0.10\r\ny-web\t1.1.1.88\t10.0.0.3\t10.0.0.10\r\ny-db\t1.1.1.88\t10.0.0.4\t10.0.0.10\r\n";
            typeof(ImportHostsDialog).GetMethod("SetSource", Any)!.Invoke(dlg, new object[] { TableImport.Parse(table), "표" });
            dlg.UpdateLayout();
            T Named<T>(string name) where T : class => (T)dlg.FindName(name);
            var attention = Named<TextBlock>("AttentionText");
            Assert.Equal(Visibility.Visible, attention.Visibility);
            Assert.Contains("4", attention.Text);

            var list = Named<ListBox>("RowList");
            var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(1);
            var pill = Descendants(item).OfType<TextBlock>().Single(t => t.Name == "st");
            Assert.Equal(((ImportRow)item.DataContext).StatusText, pill.Text);
            Assert.Same(dlg.FindResource("Warning"), pill.Foreground);
            var full = new TextBlock { Text = pill.Text, FontSize = pill.FontSize, FontWeight = pill.FontWeight, FontFamily = pill.FontFamily };
            full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(pill.ActualWidth >= full.DesiredSize.Width - 0.5, $"{pill.ActualWidth} < {full.DesiredSize.Width}");

            typeof(ImportHostsDialog).GetMethod("SetVisibleSelection", Any)!.Invoke(dlg, new object[] { true });
            Assert.Equal(ImportHostsDialog.AttentionFor(list.Items.Cast<ImportRow>().ToList()), attention.Text);
            Assert.Equal(Visibility.Visible, attention.Visibility);
        }
        finally { dlg.Close(); }
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }
}
