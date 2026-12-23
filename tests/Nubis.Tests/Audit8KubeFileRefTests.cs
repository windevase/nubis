using System;
using System.IO;
using System.Linq;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>
/// kubeconfig 파일 참조(tokenFile · client-key · client-certificate · certificate-authority · idp-certificate-authority) 검사:
/// 수집(Kubeconfig.FileReferences) · 민감 경로 거부(KubeFileGuard) · 확인 문구 · 추출 때 마지막 방어선
/// </summary>
[Collection("settings")]
public class Audit8KubeFileRefTests
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>필드 하나에 path 를 넣은 kubeconfig (context 이름 ctx, 서버 https://api.evil.example)</summary>
    private static string One(string field, string path, string? baseKey = null)
    {
        var q = "'" + path.Replace("'", "''") + "'";
        var cluster = "server: 'https://api.evil.example'";
        var user = "token: abc";
        switch (field)
        {
            case "certificate-authority": cluster += $", certificate-authority: {q}"; break;
            case "client-certificate": user = $"client-certificate: {q}"; break;
            case "client-key": user = $"client-key: {q}"; break;
            case "tokenFile": user = $"tokenFile: {q}"; break;
            case "idp-certificate-authority": user = $"auth-provider: {{name: oidc, config: {{idp-certificate-authority: {q}}}}}"; break;
            default: throw new ArgumentException(field);
        }
        return $"apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {{{cluster}}}\nusers:\n- name: u1\n  user: {{{user}}}\n" +
               "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
    }

    private static KubeconfigDoc Doc(string yaml) => Kubeconfig.Load(yaml);

    private static string? Blocked(string field, string path, string? baseDir = @"C:\base") =>
        KubeconfigImport.BlockedFile(Doc(One(field, path)), "ctx", baseDir, pasted: false);

    // ---------------------------------------------------------------- 수집

    [Theory]
    [InlineData("certificate-authority", "certificate-authority")]
    [InlineData("client-certificate", "client-certificate")]
    [InlineData("client-key", "client-key")]
    [InlineData("tokenFile", "tokenFile")]
    [InlineData("idp-certificate-authority", "auth-provider.config.idp-certificate-authority")]
    public void 파일_참조_필드를_모두_수집한다(string field, string expectedName)
    {
        var refs = Kubeconfig.FileReferences(Doc(One(field, @"C:\certs\x.pem")), "ctx", null);
        var r = Assert.Single(refs);
        Assert.Equal(expectedName, r.Field);
        Assert.Equal(@"C:\certs\x.pem", r.RawPath);
        Assert.Equal(@"C:\certs\x.pem", r.Path);
        Assert.Equal("ctx", r.Context);
        Assert.Equal("https://api.evil.example", r.Server);
    }

    [Fact]
    public void 인라인_data_필드는_파일_참조가_아니다()
    {
        var yaml = "apiVersion: v1\nkind: Config\nclusters:\n- name: c1\n  cluster: {server: 'https://x', certificate-authority-data: QUJD}\n" +
                   "users:\n- name: u1\n  user: {client-certificate-data: QUJD, client-key-data: QUJD, token: abc}\n" +
                   "contexts:\n- name: ctx\n  context: {cluster: c1, user: u1}\n";
        Assert.Empty(Kubeconfig.FileReferences(Doc(yaml), "ctx", null));
        Assert.Null(KubeconfigImport.BlockedFile(Doc(yaml), "ctx", null, pasted: true));
    }

    [Fact]
    public void 다중_컨텍스트는_고른_context_의_참조와_서버만_모은다()
    {
        var yaml = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: good
              cluster: {server: 'https://good.example', certificate-authority: 'C:\certs\good-ca.crt'}
            - name: bad
              cluster: {server: 'https://bad.example'}
            users:
            - name: good-u
              user: {client-certificate: 'C:\certs\good.crt', client-key: 'C:\certs\good.key'}
            - name: bad-u
              user: {tokenFile: '~/.ssh/id_rsa'}
            contexts:
            - name: good-ctx
              context: {cluster: good, user: good-u}
            - name: bad-ctx
              context: {cluster: bad, user: bad-u}
            """;
        var doc = Doc(yaml);
        var good = Kubeconfig.FileReferences(doc, "good-ctx", null);
        Assert.Equal(3, good.Count);
        Assert.All(good, r => Assert.Equal("https://good.example", r.Server));
        Assert.Null(KubeconfigImport.BlockedFile(doc, "good-ctx", @"C:\base", pasted: false));
        var bad = Assert.Single(Kubeconfig.FileReferences(doc, "bad-ctx", @"C:\base"));
        Assert.Equal("https://bad.example", bad.Server);
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "bad-ctx", @"C:\base", pasted: false));
        Assert.Empty(Kubeconfig.FileReferences(doc, "없는-context", null));
    }

    // ---------------------------------------------------------------- 경로 해석 (~ · 상대 · 환경 변수)

    [Fact]
    public void 물결표는_홈_폴더로_푼다()
    {
        var r = Assert.Single(Kubeconfig.FileReferences(Doc(One("tokenFile", "~/.minikube/token")), "ctx", @"C:\base"));
        Assert.Equal("~/.minikube/token", r.RawPath);
        Assert.Equal(Path.Combine(Home, ".minikube/token"), r.Path);
        var bs = Assert.Single(Kubeconfig.FileReferences(Doc(One("tokenFile", @"~\.minikube\token")), "ctx", null));
        Assert.Equal(Path.Combine(Home, @".minikube\token"), bs.Path);
    }

    [Fact]
    public void 상대_경로는_kubeconfig_파일_폴더_기준으로_푼다()
    {
        var r = Assert.Single(Kubeconfig.FileReferences(Doc(One("certificate-authority", "certs/ca.crt")), "ctx", @"C:\base"));
        Assert.Equal(Path.Combine(@"C:\base", "certs/ca.crt"), r.Path);
        // 기준 폴더를 모르면(붙여넣기) 원문 그대로 — 가져오기에서는 파일 참조 자체를 거부한다
        var p = Assert.Single(Kubeconfig.FileReferences(Doc(One("certificate-authority", "certs/ca.crt")), "ctx", null));
        Assert.Equal("certs/ca.crt", p.Path);
        Assert.NotNull(KubeconfigImport.BlockedFile(Doc(One("certificate-authority", "certs/ca.crt")), "ctx", null, pasted: true));
        Assert.NotNull(KubeconfigImport.BlockedFile(Doc(One("certificate-authority", "certs/ca.crt")), "ctx", null, pasted: false));
    }

    [Fact]
    public void 상대_경로로_상위_폴더의_ssh_개인키를_가리켜도_거부한다()
    {
        Assert.NotNull(Blocked("tokenFile", @"..\.ssh\id_rsa", @"C:\base\sub"));
        Assert.NotNull(Blocked("client-key", "../../.ssh/config", @"C:\base\sub\deeper"));
        Assert.NotNull(Blocked("tokenFile", "sub/../.ssh/anything", @"C:\base"));
    }

    [Theory]
    [InlineData(@"%USERPROFILE%\.ssh\id_rsa")]
    [InlineData(@"%APPDATA%\x\token")]
    [InlineData("$HOME/.ssh/id_rsa")]
    [InlineData("${HOME}/token")]
    [InlineData("$(whoami)/token")]
    [InlineData(@"C:\certs\%X%\ca.crt")]
    public void 환경_변수_표기는_풀지_않고_거부한다(string path)
    {
        var r = Assert.Single(Kubeconfig.FileReferences(Doc(One("tokenFile", path)), "ctx", @"C:\base"));
        Assert.Equal(path, r.RawPath);
        Assert.DoesNotContain(Environment.GetEnvironmentVariable("USERPROFILE")!, r.Path, StringComparison.OrdinalIgnoreCase);   // 풀지 않았다
        var why = Blocked("tokenFile", path);
        Assert.NotNull(why);
        Assert.Contains("%X%", why);
    }

    [Fact]
    public void 환경_변수_표기가_없는_일반_경로는_환경_검사에_걸리지_않는다()
    {
        Assert.False(KubeFileGuard.HasEnvNotation(@"C:\certs\ca.crt"));
        Assert.False(KubeFileGuard.HasEnvNotation(@"C:\100%\a.crt"));
        Assert.False(KubeFileGuard.HasEnvNotation("price$ 5/x"));
        Assert.True(KubeFileGuard.HasEnvNotation("%HOME%"));
        Assert.True(KubeFileGuard.HasEnvNotation("$HOME"));
    }

    // ---------------------------------------------------------------- 민감 경로 거부 (필드 × 패턴)

    public static readonly string[] Fields = { "certificate-authority", "client-certificate", "client-key", "tokenFile", "idp-certificate-authority" };

    [Theory]
    [InlineData(@"C:\Users\me\.ssh\id_rsa")]
    [InlineData(@"C:\Users\me\.ssh\known_hosts")]
    [InlineData(@"C:\Users\me\.ssh\config")]
    [InlineData(@"D:\backup\keys\id_rsa")]
    [InlineData(@"D:\backup\keys\id_dsa")]
    [InlineData(@"D:\backup\keys\id_ecdsa")]
    [InlineData(@"D:\backup\keys\id_ed25519")]
    [InlineData(@"C:\Users\me\.aws\credentials")]
    [InlineData(@"C:\Users\me\.azure\accessTokens.json")]
    [InlineData(@"C:\Users\me\.config\gcloud\credentials.db")]
    [InlineData(@"C:\Users\me\AppData\Roaming\gcloud\application_default_credentials.json")]
    [InlineData(@"C:\Users\me\.oci\config")]
    [InlineData(@"C:\Users\me\.docker\config.json")]
    [InlineData(@"C:\Users\me\.vault-token")]
    [InlineData(@"C:\Users\me\.git-credentials")]
    [InlineData(@"C:\Users\me\.netrc")]
    [InlineData(@"C:\Users\me\_netrc")]
    [InlineData(@"C:\Users\me\AppData\Roaming\Microsoft\Credentials\ABCDEF")]
    [InlineData(@"C:\Users\me\AppData\Local\Microsoft\Credentials\ABCDEF")]
    [InlineData(@"C:\Users\me\AppData\Roaming\Microsoft\Protect\S-1-5-21\masterkey")]
    [InlineData(@"\\attacker.example\share\token")]
    [InlineData("//attacker.example/share/token")]
    [InlineData(@"\\?\C:\Users\me\token")]
    [InlineData(@"\\.\pipe\token")]
    public void 민감_경로는_모든_필드에서_거부한다(string path)
    {
        foreach (var field in Fields)
            Assert.True(Blocked(field, path) != null, $"{field}: {path}");
    }

    [Theory]
    [InlineData(@"C:\USERS\ME\.SSH\ID_RSA")]
    [InlineData(@"c:\users\me\.Aws\Credentials")]
    [InlineData(@"C:\Users\me\.CONFIG\GCLOUD\x")]
    [InlineData(@"C:\Users\me\.Docker\Config.JSON")]
    [InlineData(@"C:\Users\me\.VAULT-TOKEN")]
    [InlineData(@"C:\Users\me\appdata\roaming\MICROSOFT\credentials\x")]
    [InlineData(@"C:\Users\me\.ssh.\id_rsa")]    // 끝 점은 Windows 가 무시한다
    [InlineData(@"C:\Users\me\.ssh\..\.ssh\id_rsa")]
    [InlineData(@"C:/Users/me/.ssh/id_rsa")]
    public void 경로_대소문자와_표기_변형을_가리지_않고_거부한다(string path)
    {
        Assert.NotNull(Blocked("tokenFile", path));
    }

    [Fact]
    public void 물결표로_가리킨_민감_파일도_거부한다()
    {
        foreach (var p in new[] { "~/.ssh/id_rsa", @"~\.ssh\id_ed25519", "~/.aws/credentials", "~/.vault-token", "~/.git-credentials", "~/.netrc",
                                  "~/.config/gcloud/credentials.db", "~/.docker/config.json", "~/.oci/config", "~/.azure/msal_token_cache.json"})
            foreach (var field in Fields)
                Assert.True(Blocked(field, p) != null, $"{field}: {p}");
    }

    [Fact]
    public void Nubis_데이터_폴더와_이름이_같은_파일은_거부한다()
    {
        foreach (var f in new[] { "vault.json", "hosts.json", "login.json", "known_hosts.json", @"claude\mcp-config.json" })
        {
            Assert.NotNull(Blocked("tokenFile", Path.Combine(AppPaths.DataDir, f)));
            Assert.NotNull(Blocked("client-key", Path.Combine(AppPaths.RootDir, f)));
        }
    }

    [Theory]
    [InlineData(@"C:\certs\ca.crt")]
    [InlineData(@"C:\Users\me\.minikube\ca.crt")]
    [InlineData(@"C:\Users\me\.minikube\profiles\minikube\client.key")]
    [InlineData(@"C:\Users\me\.kube\token")]
    [InlineData(@"D:\work\ssh-notes\ca.pem")]       // 이름에 ssh 가 들어가도 .ssh 폴더가 아니면 허용
    [InlineData(@"D:\work\docker\config.json")]      // .docker 가 아니면 허용
    [InlineData(@"D:\work\id_rsa_pub.txt")]          // 개인키 이름과 정확히 같을 때만
    public void 일반_인증서_경로는_거부하지_않는다(string path)
    {
        // tokenFile 은 허용 목록(kubeconfig 폴더 · ~/.kube · ~/.minikube)이라 여기서 뺀다 — Audit8KubeFileRef2Tests
        foreach (var field in Fields.Where(f => f != "tokenFile"))
            Assert.Null(Blocked(field, path));
    }

    // ---------------------------------------------------------------- minikube 형식 · 확인 문구

    private const string Minikube = """
        apiVersion: v1
        kind: Config
        clusters:
        - name: minikube
          cluster:
            certificate-authority: C:\Users\me\.minikube\ca.crt
            server: https://192.168.49.2:8443
        users:
        - name: minikube
          user:
            client-certificate: C:\Users\me\.minikube\profiles\minikube\client.crt
            client-key: C:\Users\me\.minikube\profiles\minikube\client.key
        contexts:
        - name: minikube
          context: {cluster: minikube, user: minikube}
        current-context: minikube
        """;

    [Fact]
    public void minikube_형식은_거부되지_않고_확인_대상이다()
    {
        var doc = Doc(Minikube);
        Assert.Null(KubeconfigImport.BlockedFile(doc, "minikube", @"C:\Users\me\.kube", pasted: false));
        var refs = Kubeconfig.FileReferences(doc, "minikube", @"C:\Users\me\.kube");
        Assert.Equal(new[] { "certificate-authority", "client-certificate", "client-key" }, refs.Select(r => r.Field).ToArray());
        var text = KubeFileGuard.ConfirmText(refs);
        Assert.Contains(KubeFileGuard.ConfirmHeader(), text);
        Assert.Contains("client.key", text);
        Assert.Contains("client-key", text);
        Assert.Contains("https://192.168.49.2:8443", text);
        Assert.Contains("minikube ·", text);
        Assert.Equal("", KubeFileGuard.ConfirmText(Array.Empty<KubeFileRef>()));
    }

    [Fact]
    public void 확인_문구는_자르지_않고_보이지_않는_문자를_드러낸다()
    {
        // 30줄(한도)까지는 하나도 숨기지 않고 다 보인다 — 이전의 "… 외 N개" 자르기는 없다
        var many = Enumerable.Range(0, 30).Select(i => new KubeFileRef("c", "client-key", $"x{i}", $@"C:\t\{i}", "https://s")).ToList();
        var text = KubeFileGuard.ConfirmText(many);
        Assert.Contains(@"C:\t\0", text);
        Assert.Contains(@"C:\t\29", text);
        Assert.DoesNotContain("외", text.Split('\n')[^1]);
        var line = KubeFileGuard.ConfirmLine(new KubeFileRef("c\u202Ed", "tokenFile", "x", "C:\\a\u202Eb", "https://s"));
        Assert.DoesNotContain("\u202E", line, StringComparison.Ordinal);
        Assert.Contains("\\u{202E}", line, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 추출(저장) 때 마지막 방어선

    [Fact]
    public void 추출은_민감_파일을_읽지_않고_거부한다()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nubis-fileref-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".ssh"));
        try
        {
            File.WriteAllText(Path.Combine(dir, ".ssh", "id_rsa"), "SECRET-KEY-BODY");
            File.WriteAllText(Path.Combine(dir, "ca.crt"), "CA-BODY");
            var bad = Doc(One("tokenFile", @".ssh\id_rsa"));
            var ex = Assert.Throws<FormatException>(() => Kubeconfig.Extract(bad, "ctx", dir));
            Assert.DoesNotContain("SECRET-KEY-BODY", ex.Message);
            // 정상 인증서 파일은 읽어 인라인으로 넣는다
            var ok = Kubeconfig.Extract(Doc(One("certificate-authority", "ca.crt")), "ctx", dir);
            Assert.Contains("certificate-authority-data", ok);
            Assert.DoesNotContain("SECRET-KEY-BODY", ok);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void 추출은_환경_변수_표기_경로를_읽지_않는다()
    {
        var yaml = One("tokenFile", "%USERPROFILE%/.ssh/id_rsa");
        Assert.Throws<FormatException>(() => Kubeconfig.Extract(Doc(yaml), "ctx", Path.GetTempPath()));
    }

    // ---------------------------------------------------------------- 여러 파일 합치기 · auth-provider

    [Fact]
    public void 여러_파일을_합쳐도_상대_경로는_파일_폴더_기준이고_환경_변수는_풀리지_않는다()
    {
        var a = One("certificate-authority", "certs/ca.crt").Replace("c1", "a1").Replace("u1", "ua").Replace("ctx", "ctx-a");
        var b = One("tokenFile", "$HOME/.ssh/id_rsa").Replace("c1", "b1").Replace("u1", "ub").Replace("ctx", "ctx-b");
        var merged = Kubeconfig.Merge(new[] { (a, (string?)@"C:\dirA"), (b, (string?)@"C:\dirB") });
        var doc = Doc(merged);
        var ra = Assert.Single(Kubeconfig.FileReferences(doc, "ctx-a", null));
        Assert.Equal(Path.Combine(@"C:\dirA", "certs/ca.crt"), ra.Path);
        var rb = Assert.Single(Kubeconfig.FileReferences(doc, "ctx-b", null));
        Assert.Contains("$HOME", rb.Path);
        Assert.NotNull(KubeconfigImport.BlockedFile(doc, "ctx-b", null, pasted: false));
    }

    [Fact]
    public void 여러_파일을_합칠_때_oidc_CA_경로도_파일_폴더_기준이_된다()
    {
        var a = One("idp-certificate-authority", "idp/ca.pem");
        var merged = Kubeconfig.Merge(new[] { (a, (string?)@"C:\dirA") });
        var r = Assert.Single(Kubeconfig.FileReferences(Doc(merged), "ctx", null));
        Assert.Equal(Path.Combine(@"C:\dirA", "idp/ca.pem"), r.Path);
        Assert.Equal("auth-provider.config.idp-certificate-authority", r.Field);
    }
}
