using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>7라운드 mcp4: 줄바꿈이 Enter 로 눌리는 입력의 안내 · kubeconfig 주소의 비밀번호 · 배치에서 풀리는 환경 변수 값 · 사라진 비밀번호 질문 (c-01~04, j-01)</summary>
public class Loop4McpTests
{
    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { Root(), "RemoteClient" }.Concat(parts).ToArray()), Encoding.UTF8).Replace("\r\n", "\n");

    private static string Root([CallerFilePath] string path = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    private static string Q(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static KubeconfigDoc Doc(string user, string cluster = "", string server = "https://k.example:6443") => Kubeconfig.Load(
        "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster: {server: " + Q(server) + cluster + "}\n" +
        "contexts:\n- name: k\n  context: {cluster: c, user: u}\nusers:\n- name: u\n  user: " + user + "\n");

    private static KubeconfigDoc ExecDoc(string name, string value) =>
        Doc($"{{exec: {{command: gke-gcloud-auth-plugin, env: [{{name: {Q(name)}, value: {Q(value)}}}]}}}}");

    // ---------- c-01 ----------

    [Theory]
    [InlineData("sudo reboot\n")]
    [InlineData("sudo reboot\r")]
    [InlineData("a\r\nb")]
    public void 줄바꿈이_든_입력은_press_enter_가_false_여도_Enter_를_누르지_않는다고_하지_않는다(string text)
    {
        var notice = McpHelpers.TerminalInputNotice(text, enter: false);
        Assert.DoesNotContain(L.T("아래 세션의 터미널에 텍스트를 입력합니다 (Enter 는 누르지 않음)."), notice);
        Assert.Contains("⚠", notice);
        Assert.Contains("⏎", McpHelpers.TerminalEnterMark(text, enter: false));
        Assert.Contains('\r', McpHelpers.ToTerminalNewlines(text));   // 안내의 근거: 실제로 Enter 가 간다
    }

    [Fact]
    public void 줄바꿈이_없으면_안내와_로그_표시는_그대로다()
    {
        Assert.Equal(L.T("아래 세션의 터미널에 텍스트를 입력합니다 (Enter 는 누르지 않음)."), McpHelpers.TerminalInputNotice("ls\t", enter: false));
        Assert.Equal("", McpHelpers.TerminalEnterMark("ls", enter: false));
        Assert.Equal(L.T("아래 세션의 터미널에 텍스트를 입력하고 Enter 를 누릅니다."), McpHelpers.TerminalInputNotice("ls", enter: true));
        Assert.Equal(" ⏎", McpHelpers.TerminalEnterMark("ls\n", enter: true));
        // Ctrl-O · Ctrl-C 처럼 Enter 없이 동작하는 문자는 따로 알린다
        Assert.Contains("⚠", McpHelpers.TerminalInputNotice("reboot\x0f", enter: false));
    }

    [Fact]
    public void 터미널_입력_도구는_문구와_로그_표시를_공용_판단으로_고른다()
    {
        var src = Source("Claude", "MainWindow.McpTerminal.cs");
        Assert.Contains("McpHelpers.TerminalInputNotice(text, enter)", src);
        Assert.Contains("McpHelpers.TerminalEnterMark(text, enter)", src);
        Assert.DoesNotContain("Enter 는 누르지 않음", src);
    }

    // ---------- j-01 ----------

    [Fact]
    public void 비밀_값으로_승인받은_질문이_사라졌을_때만_보내지_않는다()
    {
        Assert.NotNull(McpHelpers.SecretPromptGoneReason(secret: true, atSecretPrompt: true, atSecretPromptNow: false));
        Assert.Null(McpHelpers.SecretPromptGoneReason(true, true, true));
        Assert.Null(McpHelpers.SecretPromptGoneReason(true, false, false));    // 승인 창이 "질문을 찾지 못했습니다" 라고 밝힌 입력
        Assert.Null(McpHelpers.SecretPromptGoneReason(false, true, false));    // 비밀이 아니라고 밝힌 입력

        var src = Source("Claude", "MainWindow.McpTerminal.cs");
        var check = src.IndexOf("SecretPromptGoneReason(secret, atSecretPrompt, atSecretPromptNow)", StringComparison.Ordinal);
        var send = src.IndexOf("tab.Session.SendText(", StringComparison.Ordinal);
        Assert.True(check > 0 && check < send);
        Assert.DoesNotContain("await ", src[check..send]);
    }

    // ---------- c-02 ----------

    [Theory]
    [InlineData("http://proxy.example:3128", "http://proxy.example:3128")]
    [InlineData("http://svc:Pr0xyPw@proxy.example:3128", "http://***@proxy.example:3128")]
    [InlineData("http://svc:Pr0x@yPw@proxy.example:3128/", "http://***@proxy.example:3128/")]
    [InlineData("socks5://svc:Pr0xyPw@[::1]:1080", "socks5://***@[::1]:1080")]
    [InlineData("svc:Pr0xyPw@proxy.example:3128", "***@proxy.example:3128")]            // scheme 없음
    [InlineData("http://svc:Pr0xyPw/x@proxy.example:3128", "http://***")]                // 인코딩하지 않은 / — 주소로 풀리지 않는다
    [InlineData("http:/svc:Pr0xyPw@proxy.example", "http:/***")]
    [InlineData("http://evil.example/@good.example", "http://evil.example/***")]          // 실제 호스트는 evil.example
    [InlineData("http://evil.example:80?@good.example", "http://evil.example:80/***")]
    [InlineData("evil.example/@good.example", "evil.example/***")]
    [InlineData("evil.example/x://a@good.example", "evil.example/***")]
    [InlineData("", "")]
    public void 주소의_계정과_비밀번호는_가리고_실제_호스트는_보인다(string url, string shown)
    {
        Assert.Equal(shown, KubeUrl.MaskUserInfo(url));
        Assert.Equal(shown, KubeUrl.MaskUserInfo(shown));   // 이미 가린 값은 그대로 (저장된 Endpoint 를 다시 읽을 때)
    }

    [Fact]
    public void 프록시와_서버_주소의_비밀번호는_미리보기_확인_창_클러스터_정보에_나오지_않는다()
    {
        var doc = Doc("{client-certificate: x.crt, client-key-data: a2V5}", ", proxy-url: 'http://svc:Pr0xyPw@proxy.example:3128'", "https://admin:S3rverPw@k.example:6443");
        var risks = Kubeconfig.ClusterTransportRisks(doc, "k");
        Assert.Equal("proxy-url=http://***@proxy.example:3128", Assert.Single(risks));

        var infos = KubeconfigImport.Describe(doc, null, new List<K8sCluster>());
        var preview = McpK8sRules.FormatPreview("src", infos, infos, new Dictionary<string, int>(), transportRisks: new Dictionary<string, List<string>> { ["k"] = risks });
        var files = KubeFileGuard.ConfirmText(Kubeconfig.FileReferences(doc, "k", @"C:\work"));
        Assert.Contains("k.example:6443", preview);
        Assert.Contains("k.example:6443", files);
        foreach (var text in new[] { preview, files })
        {
            Assert.DoesNotContain("Pr0xyPw", text);
            Assert.DoesNotContain("S3rverPw", text);
        }
    }

    [Fact]
    public void 저장하는_kubeconfig_는_그대로이고_보이는_주소만_가린다()
    {
        var doc = Doc("{token: t}", ", proxy-url: 'http://svc:Pr0xyPw@proxy.example:3128'", "https://admin:S3rverPw@k.example:6443");
        var ctx = Assert.Single(Kubeconfig.ReadContexts(doc));
        var cluster = KubeconfigImport.ToCluster(doc, ctx, null, "");
        Assert.Contains("http://svc:Pr0xyPw@proxy.example:3128", cluster.Kubeconfig);
        Assert.Contains("https://admin:S3rverPw@k.example:6443", cluster.Kubeconfig);
        Assert.Equal("https://***@k.example:6443", cluster.Endpoint);
        // 예전 버전이 원문으로 저장한 클러스터도 읽을 때 가려지고, 이미 가져온 것으로 알아본다
        var old = new K8sCluster { ContextName = "k", Endpoint = "https://admin:S3rverPw@k.example:6443" };
        Assert.DoesNotContain("S3rverPw", old.Endpoint);
        Assert.True(K8sSync.AlreadyImported(new[] { old }, ctx));
    }

    [Fact]
    public void 가려지는_부분의_보이지_않는_문자도_계속_거부한다()
    {
        Assert.NotNull(McpK8sRules.ExecBlocked(Doc("{token: t}", ", proxy-url: \"http://svc:a\\tb@proxy.example\""), "k"));
        Assert.NotNull(KubeconfigImport.InvisibleNameReason(Doc("{token: t}", server: "https://a\u202Eb@k.example"), "k"));
    }

    // ---------- c-03 · c-04 ----------

    [Theory]
    [InlineData("CLOUDSDK_ENCODING", "x\" == \"\" echo INJECTED-MARK & rem ")]
    [InlineData("cloudsdk_encoding", "utf-8&echo INJECTED-MARK")]
    [InlineData("CLOUDSDK_CORE_PROJECT", "%COMSPEC%")]
    [InlineData("CLOUDSDK_CORE_PROJECT", "a|b")]
    [InlineData("SOME_TOOL_SETTING", "x\" & echo INJECTED-MARK & rem \"")]
    public void 배치_파일에서_명령으로_풀리는_값은_거부한다(string name, string value)
    {
        Assert.NotNull(McpK8sRules.ExecBlocked(ExecDoc(name, value), "k"));
        Assert.NotNull(KubeconfigImport.BlockedFile(ExecDoc(name, value), "k", null, pasted: false));
    }

    [Theory]
    [InlineData("CLOUDSDK_ENCODING", "utf-8")]
    [InlineData("CLOUDSDK_CORE_ACCOUNT", "me@example.com")]
    [InlineData("AWS_PROFILE", "R&D")]
    [InlineData("AZURE_CLIENT_SECRET", "a%b&c!d")]
    [InlineData("HTTPS_PROXY", "http://svc:a%40b@proxy.example:3128/?x=1&y=2")]
    [InlineData("KUBERNETES_EXEC_INFO", "{\"apiVersion\": \"client.authentication.k8s.io/v1beta1\", \"note\": \"a&b\"}")]
    public void 정상_값은_특수_문자가_있어도_받는다(string name, string value) =>
        Assert.Null(McpK8sRules.ExecBlocked(ExecDoc(name, value), "k"));

    [Theory]
    [InlineData("AWS_CONFIG_FILE", @"C:\Users\me\.aws\config", true)]
    [InlineData("AWS_SHARED_CREDENTIALS_FILE", "creds", true)]
    [InlineData("AZURE_CONFIG_DIR", @"C:\Users\me\.azure-work", true)]
    [InlineData("CLOUDSDK_CONFIG", "gcloud-work", true)]
    [InlineData("KUBECONFIG", "other.yaml", true)]
    [InlineData("AWS_SDK_LOAD_CONFIG", "1", false)]
    [InlineData("CLOUDSDK_ACTIVE_CONFIG_NAME", "work", false)]
    [InlineData("AWS_PROFILE", "work", false)]
    public void 도구의_설정_파일을_가리키는_변수는_받되_확인_창에_알린다(string name, string value, bool warned)
    {
        var doc = ExecDoc(name, value);
        Assert.Null(McpK8sRules.ExecBlocked(doc, "k"));
        var text = McpK8sRules.AuthConfirmText(doc, "k", "aws", null);
        Assert.Contains($"{name}={value}", text);
        Assert.Equal(warned, text.Contains($"⚠ {name}:", StringComparison.Ordinal));
    }
}
