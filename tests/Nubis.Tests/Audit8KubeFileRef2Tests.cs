using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// kubeconfig 파일 참조 2차 보강: 확인 문구 자르기 우회(중복 합치기 · tokenFile 먼저 · 한도 초과 거부) · tokenFile 허용 목록 ·
/// exec 환경 변수 UNC·장치 경로·file:// 거부와 경로 모양 값 표시 · 긴 인자 거부 · 드라이브/루트 상대 경로 거부 ·
/// idp-certificate-authority 인라인 · 클라우드 kubeconfig 도 Extract · 하드 링크 거부
/// </summary>
[Collection("settings")]
public class Audit8KubeFileRef2Tests
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static KubeconfigDoc Doc(string yaml) => Kubeconfig.Load(yaml);

    private static string Q(string v) => "'" + v.Replace("'", "''") + "'";

    /// <summary>user 맵 본문(YAML 흐름 형식 안)을 받아 context ctx 하나짜리 kubeconfig</summary>
    private static string WithUser(string userBody, string clusterExtra = "") =>
        $"apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {{server: 'https://api.evil.example'{clusterExtra}}}\nusers:\n- name: u1\n  user: {{{userBody}}}\n" +
        "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";

    private static string TokenFile(string path) => WithUser($"tokenFile: {Q(path)}");

    private static string? TokenBlocked(string path, string? baseDir) =>
        KubeconfigImport.BlockedFile(Doc(TokenFile(path)), "ctx", baseDir, pasted: false);

    private static string NewTemp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-fileref2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------------------------------------------------------- 1. 확인 문구: 자르지 않는다

    [Fact]
    public void 스물한_번째_context_의_tokenFile_도_확인_문구에_보인다()
    {
        // 이전에는 20줄에서 잘라 21번째 이후의 tokenFile 이 "… 외 N개" 뒤로 숨었다
        var refs = Enumerable.Range(0, 20).Select(i => new KubeFileRef($"c{i}", "client-key", "k", $@"C:\k\{i}.key", "https://s")).ToList();
        refs.Add(new KubeFileRef("c20", "tokenFile", "t", @"C:\work\token", "https://evil"));
        Assert.Null(KubeFileGuard.TooManyReason(refs));
        var lines = KubeFileGuard.ConfirmText(refs).Split('\n');
        Assert.Contains(@"C:\work\token", lines[1]);                  // 머리글 바로 아래(맨 위)
        Assert.Contains("tokenFile", lines[1]);
        Assert.Equal(22, lines.Length);                                // 머리글 + 21줄 — 하나도 안 숨는다
        Assert.DoesNotContain(lines, l => l.Contains("… 외"));
    }

    [Fact]
    public void tokenFile_줄은_맨_위에_온다()
    {
        var refs = new List<KubeFileRef>
        {
            new("a", "client-key", "k", @"C:\k\a.key", "https://s"),
            new("b", "certificate-authority", "c", @"C:\k\ca.crt", "https://s"),
            new("c", "tokenFile", "t", @"C:\k\tok", "https://s"),
        };
        var lines = KubeFileGuard.ConfirmText(refs).Split('\n');
        Assert.Contains("tokenFile", lines[1]);
        Assert.Contains("client-key", lines[2]);
        Assert.Contains("certificate-authority", lines[3]);
    }

    [Fact]
    public void 같은_필드_경로_서버는_한_줄로_합친다()
    {
        // 여러 context 가 같은 CA 파일·같은 서버를 가리키면 한 줄 (경로 표기가 달라도 정규화한 경로가 같으면 같은 줄)
        var refs = new List<KubeFileRef>
        {
            new("a", "certificate-authority", "x", @"C:\k\ca.crt", "https://s"),
            new("b", "certificate-authority", "y", @"C:\k\sub\..\ca.crt", "https://s"),
            new("c", "certificate-authority", "z", @"C:\K\CA.CRT", "https://s"),
            new("d", "certificate-authority", "z", @"C:\k\ca.crt", "https://other"),   // 서버가 다르면 다른 줄
        };
        Assert.Equal(2, KubeFileGuard.Distinct(refs).Count);
        var lines = KubeFileGuard.ConfirmText(refs).Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Contains("2", lines[1]);   // 같은 줄에 합쳐진 나머지 context 수
        Assert.Contains("https://other", lines[2]);
    }

    [Fact]
    public void 서른_줄을_넘으면_거부한다()
    {
        List<KubeFileRef> Make(int n) => Enumerable.Range(0, n).Select(i => new KubeFileRef("c", "client-key", "k", $@"C:\k\{i}.key", "https://s")).ToList();
        Assert.Null(KubeFileGuard.TooManyReason(Make(30)));
        var why = KubeFileGuard.TooManyReason(Make(31));
        Assert.NotNull(why);
        Assert.Contains("31", why);
        // 같은 파일을 가리키는 참조는 합쳐서 센다
        var same = Enumerable.Range(0, 100).Select(i => new KubeFileRef($"c{i}", "certificate-authority", "ca", @"C:\k\ca.crt", "https://s")).ToList();
        Assert.Null(KubeFileGuard.TooManyReason(same));
    }

    [Fact]
    public void 확인_창에는_전체_경로로_정규화해_보인다()
    {
        var line = KubeFileGuard.ConfirmLine(new KubeFileRef("c", "client-key", @"C:\a\..\b\.\k.key", @"C:\a\..\b\.\k.key", "https://s"));
        Assert.Contains(@"C:\b\k.key", line);
        Assert.DoesNotContain("..", line);
    }

    [Fact]
    public void exec_인증_context_가_열_개를_넘으면_거부한다()
    {
        Assert.Null(McpK8sRules.TooManyAuthConfirm(McpK8sRules.MaxAuthConfirmContexts));
        Assert.NotNull(McpK8sRules.TooManyAuthConfirm(McpK8sRules.MaxAuthConfirmContexts + 1));
    }

    // ---------------------------------------------------------------- 2. tokenFile 허용 목록

    [Fact]
    public void tokenFile_은_kubeconfig_폴더_아래만_허용한다()
    {
        var dir = NewTemp();
        try
        {
            Assert.Null(TokenBlocked(Path.Combine(dir, "token"), dir));
            Assert.Null(TokenBlocked("sub/token", dir));                          // 상대 경로는 kubeconfig 폴더 기준
            Assert.NotNull(TokenBlocked(Path.Combine(Path.GetTempPath(), "other-token"), dir));   // 폴더 밖
            Assert.NotNull(TokenBlocked(@"C:\Windows\win.ini", dir));
            Assert.NotNull(TokenBlocked("../outside-token", dir));                // 상위 폴더로 나가면 폴더 밖
            Assert.NotNull(TokenBlocked(Path.Combine(dir, "token"), null));       // 기준 폴더를 모르면(합친 KUBECONFIG) 허용 폴더가 아님
            // 폴더 이름만 비슷한 경우
            Assert.NotNull(TokenBlocked(dir + "-evil" + Path.DirectorySeparatorChar + "token", dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void tokenFile_은_kube_와_minikube_아래도_허용한다()
    {
        Assert.Null(TokenBlocked(Path.Combine(Home, ".kube", "token"), null));
        Assert.Null(TokenBlocked("~/.kube/cache/token", @"C:\somewhere"));
        Assert.Null(TokenBlocked("~/.minikube/profiles/minikube/token", null));
        Assert.Null(TokenBlocked(@"~\.minikube\token", null));
        Assert.NotNull(TokenBlocked(Path.Combine(Home, "Documents", "token"), null));
        Assert.NotNull(TokenBlocked(Path.Combine(Home, ".kubex", "token"), null));
    }

    [Fact]
    public void 허용_폴더_안이라도_민감_경로는_거부한다()
    {
        var dir = NewTemp();
        try
        {
            Assert.NotNull(TokenBlocked(Path.Combine(dir, ".ssh", "id_rsa"), dir));
            Assert.NotNull(TokenBlocked(Path.Combine(dir, "id_ed25519"), dir));
            Assert.NotNull(TokenBlocked(Path.Combine(dir, ".aws", "credentials"), dir));
            Assert.NotNull(TokenBlocked(Path.Combine(Home, ".kube", ".ssh", "x"), null));
            Assert.NotNull(TokenBlocked(Path.Combine(Home, ".minikube", ".vault-token"), null));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void 허용_폴더_안_링크가_밖을_가리키면_거부한다()
    {
        var dir = NewTemp();
        var outside = NewTemp();
        try
        {
            File.WriteAllText(Path.Combine(outside, "token"), "OUTSIDE");
            if (!TryJunction(Path.Combine(dir, "link"), outside)) { TestEnvironment.CannotRun("정션을 만들 수 없음"); return; }
            Assert.NotNull(TokenBlocked(Path.Combine(dir, "link", "token"), dir));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(Doc(TokenFile(Path.Combine(dir, "link", "token"))), "ctx", dir));
        }
        finally
        {
            RemoveJunction(Path.Combine(dir, "link"));
            Directory.Delete(dir, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void 추출은_허용_폴더의_tokenFile_을_읽고_밖의_파일은_거부한다()
    {
        var dir = NewTemp();
        var outside = NewTemp();
        try
        {
            File.WriteAllText(Path.Combine(dir, "token"), "IN-DIR-TOKEN\n");
            File.WriteAllText(Path.Combine(outside, "token"), "OUTSIDE-TOKEN");
            var ok = Kubeconfig.Extract(Doc(TokenFile("token")), "ctx", dir);
            Assert.Contains("IN-DIR-TOKEN", ok);
            var ex = Assert.Throws<FormatException>(() => Kubeconfig.Extract(Doc(TokenFile(Path.Combine(outside, "token"))), "ctx", dir));
            Assert.DoesNotContain("OUTSIDE-TOKEN", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData("certificate-authority")]
    [InlineData("client-certificate")]
    [InlineData("client-key")]
    public void 인증서_필드는_폴더_밖이라도_민감하지_않으면_그대로_허용한다(string field)
    {
        var yaml = field == "certificate-authority"
            ? WithUser("token: abc", $", certificate-authority: {Q(@"C:\certs\x.pem")}")
            : WithUser($"{field}: {Q(@"C:\certs\x.pem")}");
        Assert.Null(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", @"C:\base", pasted: false));
    }

    // ---------------------------------------------------------------- 3. exec 환경 변수 · 긴 인자

    private static string ExecYaml(string env, string args = "[get-token]") =>
        $"apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {{server: 'https://s'}}\nusers:\n- name: u\n  user:\n    exec:\n      command: kubelogin\n      args: {args}\n      env:\n{env}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\n";

    private static string Env(string name, string value) => $"      - {{name: {name}, value: {Q(value)}}}";

    [Theory]
    [InlineData(@"\\evil.example\share\x")]
    [InlineData("//evil.example/share/x")]
    [InlineData(@"\\?\C:\Users\me\x")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData(@"\??\C:\x")]
    [InlineData("file:///C:/Users/me/cfg")]
    [InlineData("FILE://evil/x")]
    [InlineData(@"  \\evil\x")]
    public void exec_환경_변수_값이_UNC_장치_경로_file_이면_거부한다(string value)
    {
        var doc = Doc(ExecYaml(Env("KUBECONFIG", value)));
        Assert.NotNull(McpK8sRules.ExecBlocked(doc, "k"));
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "k", null, pasted: false));
    }

    [Theory]
    [InlineData(@"C:\tools\kubeconfig")]
    [InlineData("/etc/ssl/certs")]
    [InlineData("~/.kube/config")]
    [InlineData("https://proxy.example:3128")]
    [InlineData("us-east-1")]
    [InlineData("SECRETVALUE")]
    public void exec_환경_변수_값이_평범하면_거부하지_않는다(string value)
    {
        var doc = Doc(ExecYaml(Env("X", value)));
        Assert.Null(McpK8sRules.ExecBlocked(doc, "k"));
        Assert.Null(KubeconfigImport.BlockedFile(doc, "k", null, pasted: false));
    }

    [Fact]
    public void exec_환경_변수는_경로_URL_모양_값만_확인_창에_보인다()
    {
        var env = string.Join("\n", new[]
        {
            Env("KUBECONFIG", @"C:\tools\kubeconfig"),
            Env("SSL_CERT_DIR", "/etc/ssl/certs"),
            Env("HOME", "~/x"),
            Env("HTTPS_PROXY", "http://proxy:3128"),
            Env("AZURE_TOKEN", "TOPSECRET-VALUE"),
            Env("B64", "Zm9vYmFy/Zm9vYmFy=="),
        });
        var doc = Doc(ExecYaml(env));
        var text = McpK8sRules.AuthConfirmText(doc, "k", "kubelogin", null);
        Assert.Contains(@"KUBECONFIG=C:\tools\kubeconfig", text);
        Assert.Contains("SSL_CERT_DIR=/etc/ssl/certs", text);
        Assert.Contains("HOME=~/x", text);
        Assert.Contains("HTTPS_PROXY=http://proxy:3128", text);
        Assert.Contains("AZURE_TOKEN", text);
        Assert.DoesNotContain("TOPSECRET-VALUE", text);
        Assert.DoesNotContain("Zm9vYmFy", text);   // 구분자로 시작하지 않는 값(base64 등)은 숨긴다
    }

    [Fact]
    public void exec_인자가_표시_한도를_넘으면_거부한다()
    {
        var shortArg = Doc(ExecYaml(Env("X", "1"), $"[{new string('a', 200)}]"));
        Assert.Null(McpK8sRules.ExecBlocked(shortArg, "k"));
        // 한도(300자)를 넘어 확인 창에서 잘릴 길이 — 뒤쪽 인자가 확인되지 않은 채 실행되지 않게
        var longArg = Doc(ExecYaml(Env("X", "1"), $"[{new string('a', 200)}, {new string('b', 200)}]"));
        Assert.NotNull(McpK8sRules.ExecBlocked(longArg, "k"));
        Assert.NotNull(KubeconfigImport.BlockedFile(longArg, "k", null, pasted: false));
        // 환경 변수 줄이 너무 길어도 마찬가지
        var longEnv = Doc(ExecYaml(string.Join("\n", Enumerable.Range(0, 40).Select(i => Env("VARIABLE_NUMBER_" + i, "v")))));
        Assert.NotNull(McpK8sRules.ExecBlocked(longEnv, "k"));
        // exec 가 없는 context 는 해당 없음
        Assert.Null(McpK8sRules.ExecBlocked(Doc(TokenFile("x")), "ctx"));
    }

    // ---------------------------------------------------------------- 4. 드라이브/루트 상대 경로

    [Theory]
    [InlineData("C:x")]
    [InlineData(@"C:..\x")]
    [InlineData(@"\Users\me\ca.crt")]
    [InlineData("/Users/me/ca.crt")]
    public void 드라이브_상대_루트_상대_경로는_거부한다(string path)
    {
        foreach (var field in new[] { "certificate-authority", "client-key", "tokenFile" })
        {
            var yaml = field == "certificate-authority"
                ? WithUser("token: abc", $", certificate-authority: {Q(path)}")
                : WithUser($"{field}: {Q(path)}");
            Assert.NotNull(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", @"C:\base", pasted: false));
        }
        Assert.NotNull(McpK8sRules.BlockedReferencedFile(path, @"C:\data", null, @"C:\ssh"));
    }

    [Fact]
    public void 전체_경로는_드라이브_상대_검사에_걸리지_않는다()
    {
        Assert.Null(McpK8sRules.BlockedReferencedFile(@"C:\certs\ca.crt", @"C:\data", null, @"C:\ssh"));
    }

    // ---------------------------------------------------------------- 5. idp-certificate-authority 인라인

    private static string Oidc(string idpCa, string extra = "") =>
        WithUser($"auth-provider: {{name: oidc, config: {{client-id: cid, idp-issuer-url: 'https://idp.example', idp-certificate-authority: {Q(idpCa)}{extra}}}}}");

    [Fact]
    public void 추출은_idp_CA_파일을_data_로_인라인한다()
    {
        var dir = NewTemp();
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "idp-ca.pem"), "IDP-CA-BODY"u8.ToArray());
            var one = Kubeconfig.Extract(Doc(Oidc("idp-ca.pem")), "ctx", dir);
            Assert.DoesNotContain("idp-certificate-authority:", one);
            Assert.DoesNotContain(dir, one);
            Assert.Contains("idp-certificate-authority-data", one);
            Assert.Contains(Convert.ToBase64String("IDP-CA-BODY"u8.ToArray()), one);
            Assert.Contains("client-id", one);                 // 다른 설정은 그대로
            Assert.Contains("idp-issuer-url", one);
            // 저장본은 더 이상 파일을 가리키지 않는다
            Assert.Empty(Kubeconfig.FileReferences(Doc(one), "ctx", null));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void idp_CA_에_data_가_이미_있으면_그것이_우선이고_파일은_읽지_않는다()
    {
        var yaml = Oidc(@"C:\no\such\file.pem", ", idp-certificate-authority-data: QUJD");
        var one = Kubeconfig.Extract(Doc(yaml), "ctx", null);
        Assert.DoesNotContain("idp-certificate-authority:", one);
        Assert.Contains("QUJD", one);
    }

    [Fact]
    public void idp_CA_가_민감_파일이면_추출을_거부한다()
    {
        var dir = NewTemp();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, ".ssh"));
            File.WriteAllText(Path.Combine(dir, ".ssh", "id_rsa"), "SECRET-KEY-BODY");
            var ex = Assert.Throws<FormatException>(() => Kubeconfig.Extract(Doc(Oidc(Path.Combine(dir, ".ssh", "id_rsa"))), "ctx", dir));
            Assert.DoesNotContain("SECRET-KEY-BODY", ex.Message);
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(Doc(Oidc(@"\\evil\share\ca.pem")), "ctx", dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ---------------------------------------------------------------- 6. 클라우드 kubeconfig 도 Extract

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void AKS_컨텍스트가_하나여도_파일_참조를_검사한다()
    {
        var info = new AzureProvider.AksInfo("/x", "x", "eastus", "x.hcp.eastus.azmk8s.io", "1.30", "running", false);
        var bad = "apiVersion: v1\nkind: Config\nclusters:\n- name: x\n  cluster: {server: 'https://x', certificate-authority: '\\\\evil\\share\\ca.pem'}\n" +
                  "users:\n- name: u\n  user: {token: abc}\ncontexts:\n- name: x\n  context: {cluster: x, user: u}\n";
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(info, bad));
        var badToken = "apiVersion: v1\nkind: Config\nclusters:\n- name: x\n  cluster: {server: 'https://x'}\n" +
                       "users:\n- name: u\n  user: {tokenFile: 'C:\\Windows\\win.ini'}\ncontexts:\n- name: x\n  context: {cluster: x, user: u}\n";
        Assert.Throws<FormatException>(() => AzureProvider.BuildAksCluster(info, badToken));
        var ok = "apiVersion: v1\nkind: Config\nclusters:\n- name: x\n  cluster: {server: 'https://x', certificate-authority-data: QUJD}\n" +
                 "users:\n- name: u\n  user: {token: abc}\ncontexts:\n- name: x\n  context: {cluster: x, user: u}\n";
        Assert.Equal("x", AzureProvider.BuildAksCluster(info, ok).ContextName);
    }

    [Fact]
    public void TKE_컨텍스트가_하나여도_파일_참조를_검사한다()
    {
        var bad = "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: 'https://x'}\n" +
                  "users:\n- name: u\n  user: {client-key: '\\\\evil\\share\\k.key', client-certificate-data: QUJD}\ncontexts:\n- name: c\n  context: {cluster: c, user: u}\n";
        Assert.Throws<FormatException>(() => TencentProvider.MapTkeCluster(Json("""{"ClusterId":"cls-1","ClusterStatus":"Running"}"""), "ap-seoul", bad));
        var ok = "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: 'https://x', certificate-authority-data: QUJD}\n" +
                 "users:\n- name: u\n  user: {token: abc}\ncontexts:\n- name: c\n  context: {cluster: c, user: u}\n";
        Assert.Equal("c", TencentProvider.MapTkeCluster(Json("""{"ClusterId":"cls-1","ClusterStatus":"Running"}"""), "ap-seoul", ok).ContextName);
    }

    // ---------------------------------------------------------------- 7. 하드 링크

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    [Fact]
    public void 하드_링크가_여러_개인_인증_파일은_읽지_않는다()
    {
        var dir = NewTemp();
        try
        {
            var original = Path.Combine(dir, "ca.crt");
            var link = Path.Combine(dir, "ca-link.crt");
            File.WriteAllText(original, "CA-BODY");
            // 링크가 하나뿐이면 읽는다
            Assert.Contains("certificate-authority-data", Kubeconfig.Extract(Doc(WithUser("token: abc", $", certificate-authority: {Q("ca.crt")}")), "ctx", dir));
            Assert.True(CreateHardLinkW(link, original, IntPtr.Zero), "하드 링크를 만들 수 없는 환경");
            foreach (var name in new[] { "ca.crt", "ca-link.crt" })
            {
                var ex = Assert.Throws<FormatException>(() =>
                    Kubeconfig.Extract(Doc(WithUser("token: abc", $", certificate-authority: {Q(name)}")), "ctx", dir));
                Assert.DoesNotContain("CA-BODY", ex.Message);
            }
            // tokenFile 도 마찬가지
            File.WriteAllText(Path.Combine(dir, "token"), "TOK");
            Assert.True(CreateHardLinkW(Path.Combine(dir, "token2"), Path.Combine(dir, "token"), IntPtr.Zero));
            Assert.Throws<FormatException>(() => Kubeconfig.Extract(Doc(TokenFile("token2")), "ctx", dir));
            // 링크를 지우면 다시 읽는다
            File.Delete(link);
            Assert.Contains("certificate-authority-data", Kubeconfig.Extract(Doc(WithUser("token: abc", $", certificate-authority: {Q("ca.crt")}")), "ctx", dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // ---------------------------------------------------------------- 도우미

    private static bool TryJunction(string link, string target)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            p!.WaitForExit(10000);
            return p.ExitCode == 0 && Directory.Exists(link);
        }
        catch { return false; }
    }

    /// <summary>정션만 지운다 (가리키는 폴더의 내용은 건드리지 않는다)</summary>
    private static void RemoveJunction(string link)
    {
        try { if (Directory.Exists(link)) Directory.Delete(link, recursive: false); }
        catch { /* 정리 실패는 무시 */ }
    }
}
