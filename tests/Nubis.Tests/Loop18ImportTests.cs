using System;
using System.Collections.Generic;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// 루프18 가져오기 회귀 테스트: ImportMerge.JumpPlan.cs 에 적은 규칙(신원 · 근거의 단조성 · 종류 무관 · 다른 지점일 수 있는 배스천 · 키 · 한 판정)을
/// 정해진 표와 무작위 표로 확인한다
/// </summary>
public class Loop18ImportTests
{
    private static readonly ImportDefaults D = new() { SshPort = 22, RdpPort = 3389 };
    private const string Keep = "갱신하지 않습니다", Head = "서버명|사설 IP|종류|점프 서버|사용자";

    private static ImportPlan Plan(List<HostEntry> hosts, params string[] lines) =>
        ImportMerge.Plan(TableImport.Parse(string.Join("\r\n", lines.Select(l => l.Replace("|", "\t"))) + "\r\n").Hosts, hosts, D);

    private static HostEntry Host(string label, string address, string? pub = null, HostEntry? jump = null, string user = "", Protocol protocol = Protocol.Ssh, string? shared = null) =>
        new() { Label = label, Address = address, PublicIp = pub, SharedPublicIp = shared, Port = protocol == Protocol.Rdp ? 3389 : 22, Protocol = protocol, JumpHostId = jump?.Id, Username = user };

    private static ImportRow Row(ImportPlan plan, string name) => plan.Rows.Single(r => r.Source.Name == name);

    private static string[] Show(IEnumerable<HostEntry> hosts) => hosts.Select(h => $"{h.Label}|{h.Group}|{h.Username}|{h.JumpHostId}").ToArray();

    /// <summary>갱신을 켜고 모든 줄을 등록해도 이미 있던 호스트가 바뀌지 않고, MCP 승인 줄에도 갱신이 없다</summary>
    private static void AssertListedKept(List<HostEntry> hosts, params string[] lines)
    {
        var before = Show(hosts);
        var plan = Plan(hosts, lines);
        Assert.DoesNotContain(McpImport.SelectRows(plan.Rows, Array.Empty<string>(), true).Selected, r => r.Status == ImportStatus.Existing);
        var list = hosts.Select(h => h.Clone()).ToList();
        plan = Plan(list, lines);
        Assert.Equal(0, ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelectable).ToList(), list, true).Updated);
        Assert.Equal(before, Show(list.Take(before.Length)));
    }

    private static int Updated(List<HostEntry> hosts, params string[] lines)
    {
        var plan = Plan(hosts, lines);
        return ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelectable).ToList(), hosts, true).Updated;
    }

    // ───────── c-01 · e-01: 적은 점프 서버를 찾지 못함 ─────────

    [Theory]
    [InlineData("pus-bastion", null)]
    [InlineData("10.9.9.9", null)]
    [InlineData("2.2.2.9", null)]
    [InlineData("ops@pus-bastion:22", null)]
    [InlineData("pus-bastion", "pus-bastion|10.0.0.999|SSH||pusan")]   // 배스천 줄의 주소가 틀려 등록되지 않음
    public void 적은_점프_서버를_찾지_못한_줄은_이름이_다른_호스트를_갱신하지_않는다(string spec, string? bastionRow)
    {
        var sel = Host("sel-bastion", "10.0.0.10", "1.1.1.9", null, "seoul");
        var hosts = new List<HostEntry> { sel, Host("sel-web1", "10.0.0.11", null, sel, "seoul"), Host("sel-db1", "10.0.0.12", null, null, "seoul"), Host("sel-win1", "10.0.0.20", null, null, "seoul", Protocol.Rdp) };
        var table = new List<string> { Head, $"pus-web1|10.0.0.11|SSH|{spec}|pusan", $"pus-db1|10.0.0.12|SSH|{spec}|pusan", $"pus-win1|10.0.0.20|RDP|{spec}|pusan" };
        if (bastionRow != null) table.Add(bastionRow);
        var plan = Plan(hosts, table.ToArray());
        Assert.All(new[] { "pus-web1", "pus-db1", "pus-win1" }, n => Assert.Contains($"표의 '{n}' 는 이름이 다르고", Row(plan, n).Message));
        AssertListedKept(hosts, table.ToArray());
    }

    [Fact]
    public void 이름이_같거나_점프_서버를_적지_않은_줄은_전처럼_갱신한다()
    {
        var bastion = Host("bastion", "10.0.0.10");
        List<HostEntry> Hosts() => new() { bastion, Host("web1", "10.0.0.11", null, bastion, "old"), Host("win1", "10.0.0.20", null, null, "old", Protocol.Rdp) };
        Assert.Equal(2, Updated(Hosts(), Head, "web1|10.0.0.11|SSH|bastoin|new", "win1|10.0.0.20|RDP|bastoin|new"));   // 점프 서버 이름의 오타
        Assert.Equal(2, Updated(Hosts(), Head, "web-new|10.0.0.11|SSH||new", "win-new|10.0.0.20|RDP||new"));
        Assert.Equal(2, Updated(Hosts(), Head, "web-new|10.0.0.11|SSH|bastion|new", "win-new|10.0.0.20|RDP|bastion|new"));   // 확실한 점프 서버
    }

    // ───────── e-01 B1: RDP 줄 ─────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // SSH 줄이 없어 RDP 줄만 그 배스천을 적음
    public void RDP_줄이_적은_점프_서버도_다른_지점의_배스천인지_본다(bool withSsh)
    {
        var sel = Host("sel-bastion", "10.0.0.10", "1.1.1.9", null, "seoul");
        var hosts = new List<HostEntry> { sel, Host("sel-web1", "10.0.0.11", null, sel, "seoul"), Host("sel-win1", "10.0.0.20", null, null, "seoul", Protocol.Rdp), Host("win2", "10.0.0.21", null, null, "seoul", Protocol.Rdp) };
        var table = new List<string> { Head, "pus-bastion|10.0.0.10|SSH||pusan", "pus-win1|10.0.0.20|RDP|pus-bastion|pusan", "win2|10.0.0.21|RDP|pus-bastion|pusan" };
        if (withSsh) table.Add("pus-web1|10.0.0.11|SSH|pus-bastion|pusan");
        AssertListedKept(hosts, table.ToArray());
        Assert.Contains("점프 서버가 다른 지점의 것일 수 있으므로", Row(Plan(hosts, table.ToArray()), "win2").Message);
    }

    [Fact]
    public void RDP_줄의_점프_서버_표기는_연결과_SSH_줄의_판정을_바꾸지_않는다()
    {
        string[] ssh = { "bastion|10.0.0.10|SSH||a", "web1|10.0.0.11|SSH|10.0.0.10|a" };
        var hosts = new List<HostEntry>();
        var without = Plan(hosts, ssh.Prepend(Head).ToArray());
        var with = Plan(hosts, ssh.Prepend(Head).Append("win1|10.0.0.20|RDP|10.0.0.10|a").Append("win2|10.0.0.11|RDP|bastion|a").ToArray());
        Assert.Equal(without.Rows.Select(r => $"{r.Status}|{r.IsSelected}|{r.DetailText}"), with.Rows.Take(2).Select(r => $"{r.Status}|{r.IsSelected}|{r.DetailText}"));
        Assert.All(with.Rows.Skip(2), r => Assert.True(r is { Status: ImportStatus.New, IsSelected: true, JumpUnsure: false, JumpLabel: "", JumpTarget: null } && r.Message.Contains("RDP 는 점프 서버를 쓰지 않아"), r.DetailText));
        ImportMerge.Apply(with, with.Rows, hosts, true);
        Assert.All(hosts.Where(h => h.Protocol == Protocol.Rdp), h => Assert.Null(h.JumpHostId));
        // 점프 서버만 다르게 적은 같은 주소의 RDP 줄은 여전히 중복이다 (RDP 는 점프 서버로 구별하지 않는다)
        var twice = Plan(new List<HostEntry>(), Head, "gw1|10.0.0.5|SSH||a", "gw2|10.0.0.6|SSH||a", "win1|10.0.0.20|RDP|gw1|a", "win2|10.0.0.20|RDP|gw2|a");
        Assert.Equal(ImportStatus.Duplicate, Row(twice, "win2").Status);
    }

    // ───────── j-01: 이름이 다른 배스천 줄이 다른 줄의 키를 빌림 ─────────

    [Theory]
    [InlineData("10.0.0.10", true, true, false)]
    [InlineData("10.0.0.10", true, false, false)]
    [InlineData("10.0.0.10", false, false, false)]
    [InlineData("ops@10.0.0.10:22", true, true, false)]
    [InlineData("ops@10.0.0.10", true, true, false)]
    [InlineData("10.0.0.10", true, true, true)]    // 배스천 줄의 순서를 바꿈
    public void 목록의_배스천만_공인_IP_를_알면_주소로_적은_점프_서버를_이름이_다른_두_배스천_가운데_하나로_정하지_않는다(string spec, bool web, bool viaBastion, bool swap)
    {
        var c = Host("C-bastion", "10.0.0.10", "1.1.1.3", null, "c");
        var hosts = new List<HostEntry> { c };
        if (web) hosts.Add(Host("C-web2", "10.0.0.22", null, viaBastion ? c : null, "c2"));
        string[] bastions = { "C-bastion|10.0.0.10|SSH||c", "B-bastion|10.0.0.10|SSH||b" };
        var table = new[] { Head }.Concat(swap ? bastions.Reverse() : bastions).Append($"B-web2|10.0.0.22|SSH|{spec}|b2").Append($"B-web3|10.0.0.23|SSH|{spec}|b3").ToArray();
        var plan = Plan(hosts, table);
        var row = Row(plan, "B-web3");
        Assert.True(row.Status == ImportStatus.New && (row.JumpLabel is not { Length: > 0 } || !row.IsSelected), row.DetailText);
        if (web) Assert.False(Row(plan, "B-web2").Update is { HasChange: true }, Row(plan, "B-web2").DetailText);
        ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, true);
        Assert.DoesNotContain(hosts, h => h.JumpHostId == c.Id && h.Label.StartsWith("B-", StringComparison.Ordinal));
        if (web) Assert.Equal(("C-web2", "c2"), (hosts[1].Label, hosts[1].Username));
    }

    // ───────── a-02 · j-02: 이름이 같은 배스천 줄 ─────────

    [Fact]
    public void 이름이_같은_배스천_줄은_다른_이름의_배스천_줄이_함께_있어도_갱신한다()
    {
        var sel = Host("sel-bastion", "10.0.0.10", "1.1.1.9", null, "old");
        var hosts = new List<HostEntry> { sel, Host("sel-db1", "10.0.0.21", null, sel, "old"), Host("pus-db1", "10.0.0.31", null, null, "pusan") };
        string[] table = { Head, "sel-bastion|10.0.0.10|SSH||new", "sel-db1|10.0.0.21|SSH|sel-bastion|new", "pus-bastion|10.0.0.10|SSH||p", "pus-db1|10.0.0.31|SSH|pus-bastion|p" };
        Assert.DoesNotContain("이름이 다르고", Row(Plan(hosts, table), "sel-bastion").Message);
        Updated(hosts, table);
        Assert.Equal(new[] { "new", "new", "pusan" }, hosts.Take(3).Select(h => h.Username));
    }

    [Fact]
    public void 중복으로_빠진_줄이_적은_점프_서버도_다른_지점의_배스천이라는_근거다()
    {
        var hosts = new List<HostEntry> { Host("sel-bastion", "10.0.0.10", "1.1.1.9", null, "seoul"), Host("db1", "10.0.0.21", null, null, "pusan") };
        AssertListedKept(hosts, Head, "pus-bastion|10.0.0.10|SSH||pusan", "db1|10.0.0.21|SSH||pusan", "pus-db1|10.0.0.21|SSH|pus-bastion|pusan");
    }

    // ───────── a-01: 창 아래의 합계 ─────────

    [Fact]
    public void 창의_합계는_실제로_바뀌는_줄만_갱신으로_세고_갱신하지_않는_줄은_표의_이름을_알린다()
    {
        var sel = Host("sel-bastion", "10.0.0.10", "1.1.1.9", null, "seoul");
        var hosts = new List<HostEntry> { sel, Host("sel-web1", "10.0.0.11", null, null, "seoul"), Host("app1", "10.0.0.12", null, null, "old"), Host("app2", "10.0.0.13", null, null, "same") };
        string[] kept = { Head, "pus-bastion|10.0.0.10|SSH||pusan", "pus-web1|10.0.0.11|SSH|pus-bastion|pusan" };
        var plan = Plan(hosts, kept);
        Assert.Equal(("새 호스트 0개 추가 · 이미 있는 호스트 2개 바뀌는 값 없음", false), ImportHostsDialog.SummaryFor(plan.Rows, true));
        Assert.Equal(("새 호스트 0개 추가 · 이미 있는 호스트 2개 건너뜀", false), ImportHostsDialog.SummaryFor(plan.Rows, false));
        Assert.Contains("pus-web1", plan.Rows[1].SearchText);
        plan = Plan(hosts, kept.Append("app1|10.0.0.12|SSH||new").Append("app2|10.0.0.13|SSH||same").Append("new1|10.0.0.14|SSH||x").Append("new1|10.0.0.14|SSH||x").ToArray());
        Assert.Equal(("새 호스트 1개 추가 · 이미 있는 호스트 1개 갱신 · 이미 있는 호스트 3개 바뀌는 값 없음 · 중복·오류 1개 제외", true), ImportHostsDialog.SummaryFor(plan.Rows, true));
        var result = ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), hosts, true);
        Assert.Equal((1, 1), (result.Added, result.Updated));
    }

    // ───────── i-01: 변이 시험에서 지키는 테스트가 없던 곳 ─────────

    [Fact]
    public void 이미_있는_줄은_새_줄의_점프_한_단계_판정에_끼지_않는다()   // P2
    {
        var gw = Host("gw", "10.0.0.5");
        var hosts = new List<HostEntry> { gw, Host("web1", "10.0.0.11") };
        var plan = Plan(hosts, Head, "gw|10.0.0.5|SSH||a", "web1|10.0.0.11|SSH|mid|a", "mid|10.0.0.6|SSH|gw|a");
        Assert.Equal(ImportStatus.Existing, Row(plan, "web1").Status);
        Assert.True(Row(plan, "mid") is { Status: ImportStatus.New, JumpDropped: false, JumpLabel: "gw (10.0.0.5)" }, Row(plan, "mid").DetailText);
    }

    [Fact]
    public void 목록의_서로_다른_배스천과_맞은_줄들의_키를_셋째_줄에_빌려_주지_않는다()   // Y2b
    {
        var a = Host("A-bastion", "10.0.0.10");
        var b = Host("B-bastion", "10.0.0.10");
        var hosts = new List<HostEntry> { a, b, Host("B-web1", "10.0.0.21", null, b, "b", shared: "3.3.3.1") };
        var plan = Plan(hosts, "서버명|사설 IP|공인 IP|점프 서버|사용자", "A-bastion|10.0.0.10|||a", "B-bastion|10.0.0.10|||b", "C-bastion|10.0.0.10|||c",
            "C-web1|10.0.0.21|2.2.2.1|C-bastion|c", "C-web2|10.0.0.22|2.2.2.1|C-bastion|c");
        Assert.All(new[] { "C-web1", "C-web2" }, n => Assert.True(Row(plan, n) is { Status: ImportStatus.New, JumpAmbiguous: false, JumpUnsure: true }, Row(plan, n).DetailText));
    }

    [Fact]
    public void 점프_서버가_될_수_없는_RDP_줄은_배스천의_키를_정하지_않는다()   // Y3
    {
        var sel = Host("sel-bastion", "10.0.0.10");
        var hosts = new List<HostEntry> { sel, Host("sel-web1", "10.0.0.21", null, sel, "s", shared: "3.3.3.1") };
        string[] rows = { "pus-bastion|10.0.0.10||||p", "pus-web1|10.0.0.21|2.2.2.1||pus-bastion|p", "pus-web2|10.0.0.22|2.2.2.1||pus-bastion|p" };
        const string head = "서버명|사설 IP|공인 IP|종류|점프 서버|사용자";
        string Show(ImportPlan p) => string.Join("\n", p.Rows.Where(r => r.Source.Name.StartsWith("pus-", StringComparison.Ordinal)).Select(r => $"{r.Status}|{r.IsSelected}|{r.DetailText}"));
        // 같은 이름 · 주소의 RDP 줄(포트를 적지 않아 22 로도 읽힌다)이 있다고 SSH 줄의 판정이 달라지지 않는다
        Assert.Equal(Show(Plan(hosts, rows.Prepend(head).ToArray())), Show(Plan(hosts, rows.Prepend("sel-bastion|10.0.0.10||RDP||s").Prepend(head).ToArray())));
    }

    // ───────── 무작위 표: 규칙이 깨지는 입력이 있는지 ─────────

    private sealed record Line(string Name, string Address, string Public, bool Rdp, string Spec, string User)
    {
        public string Text => string.Join("|", Name, Address, Public, Rdp ? "RDP" : "SSH", Spec, User);
    }

    private sealed record World(List<HostEntry> Hosts, List<Line> Lines)
    {
        public string[] Table => Lines.Select(l => l.Text).Prepend("서버명|사설 IP|공인 IP|종류|점프 서버|사용자").ToArray();
        public World With(IEnumerable<Line> lines) => this with { Lines = lines.ToList() };
        public override string ToString() => string.Join("\n", Hosts.Select(h => $"+ {h.Label} {h.Address} pub={h.PublicIp} {h.Protocol} u={h.Username} via={Hosts.Find(x => x.Id == h.JumpHostId)?.Label}")) + "\n" + string.Join("\n", Table);
    }

    /// <summary>지점마다 사설 IP 가 같고, 목록과 표가 배스천의 공인 IP · 이름을 따로따로 알거나 모르며, 점프 서버를 이름 · 주소 · 찾을 수 없는 값으로 적은 세계</summary>
    private static World Make(Random r)
    {
        var (hosts, lines) = (new List<HostEntry>(), new List<Line>());
        foreach (var site in "ABC".Take(2 + r.Next(2)))
        {
            var pub = r.Next(2) == 0 ? $"1.1.1.{site - 'A' + 1}" : null;
            HostEntry? bastion = null;
            if (r.Next(4) != 0) hosts.Add(bastion = Host(r.Next(6) == 0 ? site + "-gw" : site + "-bastion", "10.0.0.10", r.Next(3) == 0 ? null : pub, null, site + "0"));
            var inTable = r.Next(3) != 0;
            if (inTable && r.Next(4) != 0)
                lines.Add(r.Next(8) == 0 ? new Line(site + "-bastion", "10.0.0.999", "", false, "", site + "0")   // 주소가 틀려 등록되지 않는 줄
                    : new Line(site + "-bastion", "10.0.0.10", r.Next(2) == 0 ? pub ?? "" : "", false, "", site + "0"));
            for (var k = 1; k <= 4; k++)
            {
                var (rdp, address) = (k == 4, "10.0.0.2" + k);
                var name = r.Next(4) == 0 ? "web" + k : $"{site}-web{k}";
                if (r.Next(2) == 0) hosts.Add(Host(r.Next(6) == 0 ? $"{site}-old{k}" : name, address, null, rdp || r.Next(4) == 0 ? null : bastion, site + "old", rdp ? Protocol.Rdp : Protocol.Ssh));
                if (!inTable || r.Next(3) == 0) continue;
                var spec = r.Next(8) switch { 0 or 1 => "10.0.0.10", 2 => "ops@10.0.0.10:22", 3 => "", 4 => "10.9.9.9", 5 => site + "-nowhere", _ => site + "-bastion" };
                lines.Add(new Line(name, address, "", rdp, spec, site + "new"));
            }
        }
        if (r.Next(3) == 0) hosts = hosts.OrderBy(_ => r.Next()).ToList();
        if (r.Next(3) == 0) lines = lines.OrderBy(_ => r.Next()).ToList();
        return new World(hosts, lines);
    }

    private static IEnumerable<World> Worlds(int seed, int count)
    {
        var r = new Random(seed);
        return Enumerable.Range(0, count).Select(_ => Make(r)).Where(w => w.Lines.Count > 0);
    }

    private static bool SameName(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>제품 코드와 따로, 표와 목록에 적힌 것만으로 본 "이 줄의 점프 서버가 어느 지점의 것인지 모른다"</summary>
    private static bool IsDoubtful(World w, Line line)
    {
        if (line.Spec.Length == 0) return false;
        var target = line.Spec[(line.Spec.IndexOf('@') + 1)..].Replace(":22", "");
        var bastions = w.Lines.Where(l => !l.Rdp && l.Address == "10.0.0.10").ToList();
        var listed = w.Hosts.Where(h => h.Address == "10.0.0.10").ToList();
        // 이름이 다르고 공인 IP 를 한쪽만 앎
        bool MaybeOther(Line b) => listed.Exists(h => !SameName(h.Label, b.Name) && (h.HasPublicIp != b.Public.Length > 0));
        if (target == "10.0.0.10") return bastions.Count == 0 || (listed.Count == 1 && bastions.Exists(MaybeOther));
        if (bastions.Find(b => SameName(b.Name, target)) is { } named)
            return listed.Count == 1 && bastions.Count == 1 && MaybeOther(named);   // 같은 주소의 배스천 줄이 더 있으면 이 줄은 목록과 상관없는 새 배스천일 수 있다
        return !listed.Exists(h => SameName(h.Label, target));
    }

    /// <summary>이름이 다른 목록의 호스트를 바꾸는 갱신 (줄 → 호스트)</summary>
    private static Dictionary<Line, HostEntry> Renames(World w)
    {
        var plan = Plan(w.Hosts, w.Table);
        Assert.Equal(w.Lines.Count, plan.Rows.Count);
        return plan.Rows.Select((r, i) => (Row: r, Line: w.Lines[i])).Where(x => x.Row.Update is { HasChange: true } && !SameName(x.Row.Existing!.Label, x.Line.Name))
            .ToDictionary(x => x.Line, x => x.Row.Existing!, ReferenceEqualityComparer.Instance as IEqualityComparer<Line>);
    }

    [Fact]
    public void 무작위_표_점프_서버를_모르는_줄은_이름이_다른_호스트를_바꾸지_않고_기본으로_연결되지_않는다()
    {
        int doubtful = 0, renamed = 0;
        foreach (var w in Worlds(18, 4000))
        {
            var plan = Plan(w.Hosts, w.Table);
            for (var i = 0; i < w.Lines.Count; i++)
            {
                var (row, line) = (plan.Rows[i], w.Lines[i]);
                var changes = row.Update is { HasChange: true } && !SameName(row.Existing!.Label, line.Name);
                if (changes) renamed++;
                if (!IsDoubtful(w, line)) continue;
                doubtful++;
                Assert.False(changes, $"{line.Text}\n{row.DetailText}\n{w}");
                Assert.False(row is { Status: ImportStatus.New, IsSelected: true, JumpLabel.Length: > 0 }, $"{line.Text}\n{row.DetailText}\n{w}");
            }
        }
        Assert.True(doubtful > 1000 && renamed > 300, $"{doubtful} {renamed}");   // 규칙이 걸리는 표와 정상 갱신이 모두 충분히 나왔는지
    }

    [Fact]
    public void 무작위_표_배스천_줄을_빼도_막힌_갱신이_풀리지_않는다()
    {
        foreach (var w in Worlds(1802, 3000))
        {
            var full = Renames(w);
            var less = w.With(w.Lines.Where(l => l.Address != "10.0.0.10"));
            if (less.Lines.Count == 0) continue;
            // 목록에 같은 이름의 배스천이 있으면 그 배스천을 적은 것이 맞으므로 뺀다
            foreach (var line in Renames(less).Keys.Where(l => l.Spec.Length > 0 && !w.Hosts.Exists(h => SameName(h.Label, l.Spec))))
                Assert.True(full.ContainsKey(line), $"{line.Text}\n{w}");
        }
    }

    [Fact]
    public void 무작위_표_RDP_줄도_SSH_줄이_막히는_곳에서_막힌다()
    {
        var blocked = 0;
        foreach (var w in Worlds(1803, 3000))
        {
            World As(bool rdp) => new(w.Hosts.Select(h => { var c = h.Clone(); if (h.Address != "10.0.0.10") (c.Protocol, c.Port, c.JumpHostId) = (rdp ? Protocol.Rdp : Protocol.Ssh, rdp ? 3389 : 22, null); return c; }).ToList(),
                w.Lines.Select(l => l.Address.StartsWith("10.0.0.2", StringComparison.Ordinal) ? l with { Rdp = rdp } : l).ToList());
            var (ssh, win) = (Plan(As(false).Hosts, As(false).Table), Plan(As(true).Hosts, As(true).Table));
            for (var i = 0; i < w.Lines.Count; i++)
            {
                if (ssh.Rows[i].Status != ImportStatus.Existing || !ssh.Rows[i].Message.Contains(Keep)) continue;
                blocked++;
                Assert.False(win.Rows[i].Update is { HasChange: true }, $"{w.Lines[i].Text}\n{win.Rows[i].DetailText}\n{w}");
            }
        }
        Assert.True(blocked > 500, blocked.ToString());
    }

    [Fact]
    public void 무작위_표_보인_갱신과_실제가_같고_같은_표를_다시_가져와도_꺼진_줄이_켜지지_않는다()
    {
        foreach (var w in Worlds(1804, 3000))
        {
            // 합계 · 미리보기 · 등록
            var list = w.Hosts.Select(h => h.Clone()).ToList();
            var before = list.Select(h => (h.Label, h.Username, h.JumpHostId)).ToList();
            var plan = Plan(list, w.Table);
            var (text, _) = ImportHostsDialog.SummaryFor(plan.Rows, true);
            var expected = plan.Rows.Where(r => r.IsSelected && r.Update is { HasChange: true }).ToDictionary(r => r.Existing!.Id, r => r.Update!);
            var result = ImportMerge.Apply(plan, plan.Rows.Where(r => r.IsSelected).ToList(), list, true);
            Assert.Equal(expected.Count, result.Updated);
            Assert.Equal(result.Updated > 0, text.Contains($"이미 있는 호스트 {result.Updated}개 갱신"));
            for (var i = 0; i < before.Count; i++)
                Assert.Equal(expected.TryGetValue(list[i].Id, out var u) ? (u.NewLabel, u.NewUsername, before[i].JumpHostId) : before[i], (list[i].Label, list[i].Username, list[i].JumpHostId));

            // 다시 가져오기 (갱신 끔)
            var hosts = w.Hosts.Select(h => h.Clone()).ToList();
            var first = Plan(hosts, w.Table);
            var off = first.Rows.Select(r => r is { Status: ImportStatus.New, IsSelected: false }).ToList();
            ImportMerge.Apply(first, first.Rows.Where(r => r.IsSelected).ToList(), hosts, false);
            var again = Plan(hosts, w.Table);
            for (var i = 0; i < off.Count; i++)
                Assert.False(off[i] && again.Rows[i] is { Status: ImportStatus.New, IsSelected: true }, $"{w.Lines[i].Text}\n{first.Rows[i].DetailText}\n{again.Rows[i].DetailText}\n{w}");
        }
    }
}
