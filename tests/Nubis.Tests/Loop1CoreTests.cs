using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>루프 1 core: 데이터 폴더 권한 · 설정 표시 · 감사 로그 · 로그 회전 · 로그인 폴링 · 단일 인스턴스 · 지운 비밀값의 .bak</summary>
[Collection("settings")]
public sealed class Loop1CoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Nubis.Tests", "loop1-" + Guid.NewGuid().ToString("N")[..8]);

    public Loop1CoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Sub(string name) => Path.Combine(_dir, name);

    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>C:\ 아래 새 폴더처럼 다른 사용자도 고칠 수 있는 폴더</summary>
    private string OpenDir(string name)
    {
        var info = Directory.CreateDirectory(Sub(name));
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
        return info.FullName;
    }

    // ----- core-01 데이터 폴더 권한 -----

    [Fact]
    public void 열린_폴더_아래_새_데이터_폴더는_전용_권한으로_만든다()
    {
        var dir = Path.Combine(OpenDir("open"), "data");
        DataDirGuard.Prepare(dir);
        Assert.True(Directory.Exists(dir));
        Assert.False(DataDirGuard.CanOthersWrite(dir));
        var file = Path.Combine(dir, "settings.json");
        File.WriteAllText(file, "{}");
        Assert.False(DataDirGuard.CanOthersWrite(file));   // 안에 만드는 파일도 물려받는다
        Assert.False(DataDirGuard.MayBeTampered(file));
    }

    [Fact]
    public void 이미_있는_열린_폴더는_Nubis_파일만_있을_때_좁히고_설정은_의심한다()
    {
        var dir = OpenDir("mine");
        var file = Path.Combine(dir, "settings.json");
        File.WriteAllText(file, "{}");
        File.WriteAllText(Path.Combine(dir, "settings.json.bak"), "{}");
        Assert.True(DataDirGuard.CanOthersWrite(file));
        DataDirGuard.Prepare(dir);
        Assert.False(DataDirGuard.CanOthersWrite(dir));
        Assert.False(DataDirGuard.CanOthersWrite(file));
        Assert.False(DataDirGuard.IsOpenToOthers(dir));
        Assert.True(DataDirGuard.MayBeTampered(file));   // 좁히기 전에 바뀌었을 수 있다
    }

    [Fact]
    public void 다른_파일이_섞인_폴더의_권한은_바꾸지_않고_열려_있다고_알린다()
    {
        var dir = OpenDir("shared");
        File.WriteAllText(Path.Combine(dir, "report.docx"), "x");
        DataDirGuard.Prepare(dir);
        Assert.True(DataDirGuard.CanOthersWrite(dir));
        Assert.True(DataDirGuard.IsOpenToOthers(dir));
        Assert.False(DataDirGuard.OnlyNubisFiles(Path.GetPathRoot(_dir)!));
    }

    [Fact]
    public void 다른_사용자가_바꾼_실행_경로는_버리고_이_사용자가_저장한_값은_쓴다()
    {
        var mine = new AppSettings { SftpEditor = @"C:\Tools\ed.exe", AutoApproveReadOnly = true };
        mine.CloudPaths["Aws"] = @"C:\me\config";
        mine.TrustSeal = SettingsSeal.Create(mine);
        var file = Sub("settings.json");
        AppSettings Read() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(mine))!.Normalize();

        var ok = Read();
        Assert.Empty(SettingsStore.DropUntrusted(file, ok, mayBeTampered: true));
        Assert.Equal(@"C:\Tools\ed.exe", ok.SftpEditor);

        var bad = Read();
        bad.SftpEditor = @"C:\Users\Public\evil.exe";
        bad.FontSize = 20;
        var reset = SettingsStore.DropUntrusted(file, bad, mayBeTampered: true);
        Assert.Equal(@"C:\Tools\ed.exe", bad.SftpEditor);   // 이 사용자가 마지막으로 저장한 값으로
        Assert.True(bad.AutoApproveReadOnly);
        Assert.Equal(@"C:\me\config", bad.CloudPaths["Aws"]);
        Assert.Equal(20, bad.FontSize);   // 나머지 설정은 그대로
        Assert.Contains(reset, r => r.Value.Contains("evil.exe"));

        var noSeal = Read();
        noSeal.TrustSeal = null;
        Assert.Empty(SettingsStore.DropUntrusted(file, noSeal, mayBeTampered: false));   // 보호된 폴더는 표시가 없어도 믿는다
        Assert.Equal(@"C:\Tools\ed.exe", noSeal.SftpEditor);
        Assert.NotEmpty(SettingsStore.DropUntrusted(file, noSeal, mayBeTampered: true));
        Assert.Equal("", noSeal.SftpEditor);   // 저장한 값을 모르면 기본값으로
        Assert.False(noSeal.AutoApproveReadOnly);
        Assert.Empty(noSeal.CloudPaths);

        SettingsStore.ReportStartupIssues();
        lock (SafeFile.LoadWarnings) Assert.Contains(SafeFile.LoadWarnings, w => w.Contains("evil.exe"));
        Assert.DoesNotContain("evil.exe", File.ReadAllText(SafeFile.BackupPath(file)));
        Assert.DoesNotContain("evil.exe", File.ReadAllText(file));   // 다음 실행이 그대로 믿지 않게 파일에서도 지운다
    }

    // ----- core-02 · sec-claude-10 감사 로그 -----

    [Fact]
    public void 감사_로그가_잠겨_있으면_error_log_에_남기고_풀린_뒤_순서대로_쓴다()
    {
        string a = "A-" + Guid.NewGuid(), b = "B-" + Guid.NewGuid(), c = "C-" + Guid.NewGuid();
        var notified = new List<bool>();
        void OnFailed(bool inErrorLog) { lock (notified) notified.Add(inErrorLog); }
        AuditLog.Write("t", new[] { "h" }, "start", "ok");
        AuditLog.WriteFailed += OnFailed;
        try
        {
            using (new FileStream(AuditLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                AuditLog.Write("t", new[] { "h" }, a, "ok");
                AuditLog.Write("t", new[] { "h" }, b, "ok");
                Assert.True(AuditLog.HasPending);
            }
            Assert.Equal(new[] { true }, notified);   // 한 번만 알린다
            var err = File.ReadAllText(ErrorLog.FilePath);
            Assert.Contains(a, err);
            Assert.Contains(b, err);
            AuditLog.Write("t", new[] { "h" }, c, "ok");
        }
        finally { AuditLog.WriteFailed -= OnFailed; }
        Assert.False(AuditLog.HasPending);
        var log = File.ReadAllText(AuditLog.FilePath);
        Assert.True(log.IndexOf(a) >= 0 && log.IndexOf(a) < log.IndexOf(b) && log.IndexOf(b) < log.IndexOf(c));
    }

    [Fact]
    public void 잠깐_잠긴_감사_로그는_다시_시도해_바로_쓴다()
    {
        var id = "R-" + Guid.NewGuid();
        AuditLog.Write("t", new[] { "h" }, "start", "ok");
        var hold = new FileStream(AuditLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() => { Thread.Sleep(10); hold.Dispose(); });
        release.Start();
        AuditLog.Write("t", new[] { "h" }, id, "ok");
        release.Join();
        // 여기서 Flush() 를 부르면 재시도가 없어도 밀린 기록이 써져 이 테스트가 재시도를 지키지 못한다 — Write 자체가 다 쓴 상태여야 한다
        // (잠금은 첫 시도 뒤 10ms 에 풀리고 재시도는 40ms 간격이라 부하가 있어도 여유가 있다)
        Assert.False(AuditLog.HasPending);
        Assert.Contains(id, File.ReadAllText(AuditLog.FilePath));
    }

    // ----- core-04 로그 회전 -----

    private string BigLog(string name)
    {
        var path = Sub(name);
        using var fs = new FileStream(path, FileMode.Create);
        fs.SetLength(LogFiles.MaxBytes + 1);
        return path;
    }

    [Fact]
    public void 점1_파일이_열려_있어도_로그를_넘기고_남긴_파일_수를_제한한다()
    {
        var path = BigLog("a.log");
        File.WriteAllText(path + ".1", "old");
        for (var i = 0; i < 7; i++) File.WriteAllText($"{path}.2020010100000{i}.bak", "x");
        File.WriteAllText(path + ".mine.bak", "keep");
        using (new FileStream(path + ".1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            LogFiles.Rotate(path);
        Assert.False(File.Exists(path));
        Assert.Equal(LogFiles.MaxStamped, Directory.GetFiles(_dir, "a.log.20*.bak").Length);
        Assert.Contains(Directory.GetFiles(_dir, "a.log.20*.bak"), f => new FileInfo(f).Length > LogFiles.MaxBytes);
        Assert.True(File.Exists(path + ".mine.bak"));
    }

    [Fact]
    public void 여러_세대를_두고_로그_자체가_잠겨_있으면_예전_파일을_밀지_않는다()
    {
        var path = BigLog("b.log");
        File.WriteAllText(path + ".1", "one");
        File.WriteAllText(path + ".2", "two");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            LogFiles.Rotate(path, keep: 3);
        Assert.Equal("one", File.ReadAllText(path + ".1"));
        LogFiles.Rotate(path, keep: 3);
        Assert.False(File.Exists(path));
        Assert.True(new FileInfo(path + ".1").Length > LogFiles.MaxBytes);
        Assert.Equal("one", File.ReadAllText(path + ".2"));
        Assert.Equal("two", File.ReadAllText(path + ".3"));
    }

    // ----- core-05 settings.json -----

    [Fact]
    public void 끝_쉼표와_주석이_있는_settings_json_도_읽는다()
    {
        var path = Sub("settings.json");
        File.WriteAllText(path, "{\n  // 글꼴\n  \"FontSize\": 19,\n}");
        var s = SettingsStore.Load(path, out var failed);
        Assert.False(failed);
        Assert.Equal(19, s.FontSize);
    }

    [Fact]
    public void 프로필_설정은_bak_으로_복구하고_공통_설정은_정상본만_따로_남긴다()
    {
        var path = Sub("settings.json");
        SafeFile.WriteAtomic(path, "{\"FontSize\": 21}");
        SafeFile.WriteAtomic(path, "{\"FontSize\": 22}");
        File.WriteAllText(path, "{broken");
        Assert.Equal(14, SettingsStore.Load(path, out var failed).FontSize);
        Assert.True(failed);
        var copy = SettingsStore.KeepLastGood(path);
        Assert.Contains("21", File.ReadAllText(copy!));
        Assert.Equal(21, SettingsStore.Load(path, out failed, restoreBackup: true).FontSize);
        Assert.False(failed);

        File.WriteAllText(SafeFile.BackupPath(path), "{broken");
        Assert.Null(SettingsStore.KeepLastGood(path));
        Assert.Contains("21", File.ReadAllText(copy!));   // 깨진 .bak 으로 덮지 않는다
    }

    // ----- core-07 · 08 오류 창 -----

    [Fact]
    public void 오류_창이_떠_있는_동안에는_겹쳐_띄우지_않는다()
    {
        var shown = 0;
        Assert.True(App.ShowErrorOnce(() => { shown++; Assert.False(App.ShowErrorOnce(() => shown++)); }));
        Assert.True(App.ShowErrorOnce(() => shown++));
        Assert.Equal(2, shown);
    }

    [Fact]
    public void 데이터_폴더를_만들지_못하면_경로를_알려_준다()
    {
        var ex = new TypeInitializationException("Nubis.AppPaths", new DataDirUnavailableException(@"Q:\nope\nubis", new DirectoryNotFoundException("no drive")));
        var text = App.UserMessage(new TypeInitializationException("Nubis.SettingsStore", ex));
        Assert.Contains(@"Q:\nope\nubis", text);
        Assert.Contains("no drive", text);
        Assert.Equal("boom", App.UserMessage(new InvalidOperationException("boom")));
    }

    // ----- core-03 · 13 로그인 -----

    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private static async Task<(JsonElement Result, List<double> Waits)> Poll(int expires, params Func<JsonElement>[] answers)
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var waits = new List<double>();
        var i = 0;
        var r = await DeviceFlow.PollAsync(new DeviceCodeInfo("U", "https://x", "D", 5, expires),
            _ => Task.FromResult(answers[Math.Min(i++, answers.Length - 1)]()),
            (d, _) => { waits.Add(d.TotalSeconds); now += d; return Task.CompletedTask; }, () => now, CancellationToken.None);
        return (r, waits);
    }

    [Fact]
    public async Task 승인을_기다리는_동안의_네트워크_오류는_로그인을_끝내지_않는다()
    {
        var (r, waits) = await Poll(900,
            () => throw new HttpRequestException("503"),
            () => throw new TaskCanceledException(),
            () => J("""{"error":"authorization_pending"}"""),
            () => J("""{"error":"slow_down"}"""),
            () => J("""{"access_token":"t"}"""));
        Assert.Equal("t", r.GetProperty("access_token").GetString());
        Assert.Equal(new double[] { 5, 10, 15, 5, 10 }, waits);
    }

    [Fact]
    public async Task 만료까지_연결되지_않으면_네트워크_오류로_거부는_바로_끝낸다()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Poll(60, () => throw new HttpRequestException("off")));
        await Assert.ThrowsAsync<LoginException>(() => Poll(60, () => J("""{"error":"authorization_pending"}""")));
        await Assert.ThrowsAsync<LoginException>(() => Poll(60, () => J("""{"error":"access_denied"}""")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DeviceFlow.PollAsync(new DeviceCodeInfo("U", "https://x", "D", 5, 60),
            _ => throw new TaskCanceledException(), (_, _) => Task.CompletedTask, () => DateTime.UtcNow, cts.Token));
    }

    [Fact]
    public void 조직_멤버_조회_실패를_멤버_아님으로_보지_않는다()
    {
        Assert.True(DeviceFlow.ParseOrgMembership(200, """{"state":"active"}"""));
        Assert.False(DeviceFlow.ParseOrgMembership(200, """{"state":"pending"}"""));
        Assert.False(DeviceFlow.ParseOrgMembership(404, ""));
        foreach (var status in new[] { 500, 503, 429 })
            Assert.Throws<HttpRequestException>(() => DeviceFlow.ParseOrgMembership(status, ""));
        foreach (var status in new[] { 401, 403, 302 })
            Assert.Throws<LoginException>(() => DeviceFlow.ParseOrgMembership(status, ""));
        Assert.Throws<HttpRequestException>(() => DeviceFlow.ParseOrgMembership(200, "<html>"));
    }

    // ----- core-09 · 12 단일 인스턴스 -----

    [Fact]
    public void 닫히는_중이면_넘겨받지_않고_기다리는_명령줄은_한_번만_둔다()
    {
        Assert.Equal(ForwardReply.Closing, App.ReplyFor(accept: true, closing: true));
        Assert.Equal(ForwardReply.Accepted, App.ReplyFor(accept: true, closing: false));
        Assert.Equal(ForwardReply.NotHandled, App.ReplyFor(accept: false, closing: true));

        var waiting = new List<string[]>();
        App.KeepForLater(waiting, new[] { "Nubis.exe" });
        App.KeepForLater(waiting, new[] { "Nubis.exe", "--connect", "web" });
        App.KeepForLater(waiting, new[] { @"C:\Nubis.exe", "--connect", "web" });
        App.KeepForLater(waiting, new[] { "Nubis.exe", "--connect", "db" });
        Assert.Equal(new[] { "web", "db" }, waiting.Select(w => w[2]));
    }

    [Theory]
    [InlineData(1, nameof(ForwardResult.Delivered))]
    [InlineData(2, nameof(ForwardResult.Closing))]
    [InlineData(0, nameof(ForwardResult.NoResponse))]
    public void 응답_바이트가_넘기기_결과로_온다(byte reply, string expected)
    {
        var root = Sub("fwd" + reply);
        string[]? got = null;
        SingleInstance.StartServer(root, a => { got = a; return (ForwardReply)reply; });
        Assert.Equal(expected, SingleInstance.Forward(root, new[] { "Nubis.exe", "--connect", "웹" }).ToString());
        Assert.Equal(new[] { "Nubis.exe", "--connect", "웹" }, got);
    }

    [Fact]
    public void 남이_차지한_뮤텍스는_무시하고_잠금_파일로_한_인스턴스를_지킨다()
    {
        var root = Sub("inst");
        Directory.CreateDirectory(root);
        using (var own = new Mutex(false, @"Global\" + SingleInstance.Id(root))) Assert.True(SingleInstance.IsOurs(own));
        Assert.False(DataDirGuard.IsTrusted(Users));
        using var ready = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var squatter = new Thread(() =>
        {
            using var m = new Mutex(true, @"Global\" + SingleInstance.Id(root));
            ready.Set();
            done.Wait();
            m.ReleaseMutex();
        });
        squatter.Start();
        ready.Wait();
        try
        {
            Assert.False(SingleInstance.TryAcquire(root, 0, _ => true, out _));    // 우리 인스턴스가 쥔 것이면 예전처럼 실패
            Assert.True(SingleInstance.TryAcquire(root, 0, _ => false, out var first));
            Assert.False(SingleInstance.TryAcquire(root, 0, _ => false, out _));   // 두 번째는 잠금 파일에 막힌다
            done.Set();
            squatter.Join();
            Assert.False(SingleInstance.TryAcquire(root, 0, _ => true, out _));    // 뮤텍스가 풀려도 먼저 뜬 쪽을 안다
            first!.Dispose();
            Assert.False(File.Exists(Path.Combine(root, SingleInstance.LockFileName)));
            Assert.True(SingleInstance.TryAcquire(root, 0, _ => true, out var next));
            ((Mutex)next!).ReleaseMutex();
            next.Dispose();
        }
        finally { done.Set(); }
    }

    // ----- core-10 -----

    [Fact]
    public void 이미_토스트로_알린_버전은_다시_토스트하지_않는다()
    {
        var r = new ReleaseInfo("v1.2.3", "https://github.com/windevase/nubis/releases");
        Assert.True(UpdateCheck.ShouldToast(r, null));
        Assert.False(UpdateCheck.ShouldToast(r, "1.2.3"));
        Assert.True(UpdateCheck.ShouldToast(r, "v1.2.2"));
    }

    // ----- sec-secrets-05 지운 비밀값과 .bak -----

    [Fact]
    public void 지운_비밀번호는_bak_에서도_지우고_항목은_남긴다()
    {
        var path = Sub("list.json");
        // '+' 는 JSON 에서 이스케이프된다
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        string Json(params (Guid Id, string? P)[] items) => JsonSerializer.Serialize(items.Select(i => new { i.Id, i.P }));
        var saved = new SavedSecrets();
        var before = new (Guid, string?)[] { (a, "AA+1="), (b, "BB+2="), (c, "BB+2=") };
        SafeFile.WriteProtected(path, Json(before));
        saved.Remember(path, before);

        var after = new (Guid, string?)[] { (a, null), (c, "BB+2=") };   // a 는 비밀번호 지우기, b 는 삭제(같은 암호문을 c 가 씀)
        SafeFile.WriteProtected(path, Json(after));
        saved.AfterSave(path, after);
        var bak = JsonDocument.Parse(SafeFile.UnprotectBytes(File.ReadAllBytes(SafeFile.BackupPath(path)))).RootElement;
        Assert.Equal(3, bak.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, bak[0].GetProperty("P").ValueKind);
        Assert.Equal("BB+2=", bak[2].GetProperty("P").GetString());

        var changed = new (Guid, string?)[] { (c, "CC+3=") };   // 바꾼 것은 지운 것이 아니다
        SafeFile.WriteProtected(path, Json(changed));
        saved.AfterSave(path, changed);
        Assert.Contains("BB\\u002B2=", SafeFile.UnprotectBytes(File.ReadAllBytes(SafeFile.BackupPath(path))));
    }

    private static string Backup(string path) => SafeFile.UnprotectBytes(File.ReadAllBytes(SafeFile.BackupPath(path)));

    [Fact]
    public void 지운_Vault_계정과_비밀번호는_직전_저장본에도_남지_않는다()
    {
        var e = new VaultEntry { Name = "loop1-" + Guid.NewGuid().ToString("N")[..6], Username = "u", Password = "Del3ted!", Key = "KEY" };
        VaultStore.Upsert(e);
        var secret = JsonSerializer.Serialize(e.ProtectedPassword);

        var renamed = e.Clone();
        renamed.Note = "memo";
        VaultStore.Upsert(renamed);
        Assert.Contains(secret, Backup(VaultStore.FilePath));   // 일반 저장의 .bak 은 예전처럼 직전 내용

        var cleared = renamed.Clone();
        cleared.ProtectedPassword = null;
        VaultStore.Upsert(cleared);
        Assert.DoesNotContain(secret, Backup(VaultStore.FilePath));
        Assert.Contains(e.Id.ToString(), Backup(VaultStore.FilePath));   // 복구용 사본은 새 내용으로 남는다

        VaultStore.Remove(e.Id);
        Assert.DoesNotContain(e.Id.ToString(), Backup(VaultStore.FilePath));
    }

    [Fact]
    public void 호스트와_클라우드_프로필에서_지운_비밀번호는_bak_에서도_지운다()
    {
        try
        {
            var h = new HostEntry { Label = "loop1-host", Address = "10.0.0.1", ProtectedPassword = Secret.Protect("pw1") };
            var keep = new HostEntry { Label = "loop1-keep", Address = "10.0.0.2", ProtectedPassword = Secret.Protect("pw2") };
            HostStore.Save(new[] { h, keep });
            HostStore.Save(new[] { keep });
            var bak = Backup(AppPaths.HostsFile);
            Assert.Contains("loop1-host", bak);   // 실수로 지운 호스트는 .bak 에서 되찾을 수 있다
            Assert.DoesNotContain(JsonSerializer.Serialize(h.ProtectedPassword), bak);
            Assert.Contains(JsonSerializer.Serialize(keep.ProtectedPassword), bak);

            var p = new CloudProfile { Name = "loop1-cloud", ProtectedDefaultPassword = Secret.Protect("pw3") };
            var cipher = JsonSerializer.Serialize(p.ProtectedDefaultPassword);
            CloudStore.Save(new[] { p });
            p.ProtectedDefaultPassword = null;
            CloudStore.Save(new[] { p });
            Assert.DoesNotContain(cipher, Backup(CloudStore.FilePath));
            Assert.Contains("loop1-cloud", Backup(CloudStore.FilePath));
        }
        finally
        {
            foreach (var f in new[] { AppPaths.HostsFile, CloudStore.FilePath })
                foreach (var x in new[] { f, SafeFile.BackupPath(f) }) File.Delete(x);
        }
    }
}
