using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>
/// 사용자가 터미널에서 사용자 전환 명령(sudo su -, su, exit …)을 실제로 쳤는지 본다. SFTP 패널은 화면의 프롬프트("root@web:~#")를 보고
/// 그 사용자 권한(sudo)으로 바뀌는데, 화면 글자는 서버가 마음대로 그릴 수 있다 — tail -f 로 보는 로그에 섞인 가짜 프롬프트만으로
/// 패널이 root 권한이 되지 않게, 직전에 전환 명령을 친 경우에만 따라간다. UI 스레드에서만 쓴다
/// </summary>
internal sealed class UserSwitchWatch
{
    /// <summary>전환 명령 뒤로 이만큼의 Enter 까지 전환을 기다린다 (sudo 비밀번호를 세 번까지 묻는다)</summary>
    private const int GraceLines = 3;
    private const int MaxTyped = 4096;

    private readonly StringBuilder _typed = new();
    /// <summary>방향키·자동 완성·붙여넣기 등으로 친 글자와 실제 명령 줄이 다를 수 있음 — 화면의 커서 줄을 본다</summary>
    private bool _edited;
    private int _left;

    /// <summary>전환 명령을 방금 쳤다 (아직 바뀐 프롬프트를 기다리는 중)</summary>
    public bool Armed => _left > 0;
    /// <summary>이 로그인에서 전환 명령을 친 적이 있다 (SFTP 패널을 나중에 연 경우)</summary>
    public bool Ever { get; private set; }

    /// <summary>
    /// 이 로그인에서 다른 서버·컨테이너로 갔을 수 있는 명령을 쳤다 — 이 서버에 머무는 것이 분명한 명령(cd·ls·sudo -i …)이 아닌 모든 것.
    /// 로그인한 서버의 이름을 아직 모를 때, 처음 보이는 프롬프트를 그 서버의 것으로 믿어도 되는지에만 쓴다 (SshSessionView.Follow.cs)
    /// </summary>
    public bool MayHaveLeft { get; private set; }

    /// <summary>
    /// 셸을 끝내는 명령(exit · logout · 빈 줄의 Ctrl+D)을 쳤고 그 뒤로 호스트가 보이는 프롬프트를 아직 못 봤다 —
    /// 다른 서버에 들어가 있었다면 이제 나왔을 수 있다 (SshSessionView.Follow.cs)
    /// </summary>
    public bool ExitTyped { get; private set; }

    /// <summary>호스트가 보이는 프롬프트를 봤다 — 어디에 있는지 다시 안다</summary>
    public void AtKnownPrompt() => ExitTyped = false;

    /// <summary>이 로그인에서 셸에 명령을 친 적이 있다 (로그인 스크립트의 질문에 답한 것은 아님)</summary>
    private bool _shellUsed;

    /// <summary>전환을 따라갔다 — 다음 전환은 다시 명령을 쳐야 한다</summary>
    public void Done() => _left = 0;

    public void Reset()
    {
        _typed.Clear();
        _edited = false;
        _left = 0;
        Ever = false;
        MayHaveLeft = false;
        ExitTyped = false;
        _shellUsed = false;
    }

    /// <param name="input">터미널에 들어간 글자</param>
    /// <param name="enterLine">Enter 를 친 순간 커서 줄의 글자 (모르면 null) — 친 글자만으로 명령을 알 수 없을 때만 쓴다</param>
    public void Input(string input, string? enterLine = null)
    {
        if (input is "\x1b[I" or "\x1b[O") return;   // 포커스 알림 (키 입력이 아님)
        var first = true;   // enterLine 은 첫 Enter 때의 커서 줄이다
        foreach (var c in input)
        {
            switch (c)
            {
                case '\r' or '\n':
                    var line = _edited ? AfterPrompt(enterLine ?? "") : _typed.ToString();
                    if (IsExit(line)) ExitTyped = true;
                    // 첫 프롬프트 전에 로그인 스크립트가 물은 것(접속 메뉴 · 키 암호)에 답했다 — 명령이 아니다
                    var answer = first && !_shellUsed && !_edited && IsAnswer(enterLine, line) && !Leaves(line);
                    first = false;
                    if (!answer && line.Trim().Length > 0) _shellUsed = true;
                    if (!answer && (_edited && string.IsNullOrWhiteSpace(enterLine) || !StaysHere(line))) MayHaveLeft = true;   // 무엇을 실행했는지 모르면 갔을 수 있다
                    ClearLine();
                    if (IsSwitchCommand(line)) Arm();
                    else if (_left > 0) _left--;
                    break;
                case '\x04' when _typed.Length == 0 && !_edited:   // 빈 줄의 Ctrl+D = 셸 끝내기
                    ExitTyped = true;
                    Arm();
                    break;
                case '\x03' or '\x15':   // Ctrl+C · Ctrl+U: 줄을 비움
                    ClearLine();
                    break;
                case '\x7f' or '\b':
                    if (_typed.Length > 0) _typed.Length--;
                    break;
                default:
                    if (c < ' ' || _typed.Length >= MaxTyped) _edited = true;
                    else _typed.Append(c);
                    break;
            }
        }
    }

    private void Arm()
    {
        // 전환 명령을 친 Enter 자신은 세지 않는다
        _left = GraceLines;
        Ever = true;
    }

    private void ClearLine()
    {
        _typed.Clear();
        _edited = false;
    }

    private static readonly Regex PromptEnd = new(@"^[^$#%>❯]*[$#%>❯]\s+", RegexOptions.Compiled);

    private static string AfterPrompt(string line) => PromptEnd.Replace(line, "", 1);

    /// <summary>Enter 를 친 줄이 셸 프롬프트가 아니라 질문("Select account: 1" · "Enter passphrase for key …:")인가. 확실하지 않으면 false</summary>
    internal static bool IsAnswer(string? enterLine, string typed)
    {
        var q = (enterLine ?? "").TrimEnd();
        typed = typed.TrimEnd();
        if (typed.Length > 0 && q.EndsWith(typed, StringComparison.Ordinal)) q = q[..^typed.Length].TrimEnd();   // 암호는 화면에 보이지 않는다
        return q.Length > 0 && q[^1] is ':' or '?' && q.IndexOfAny(['$', '#', '%', '>', '❯', '➜', 'λ', '»']) < 0;
    }

    private static readonly string[] LeaveCommands =
        ["ssh", "slogin", "autossh", "sshpass", "mosh", "telnet", "rlogin", "docker", "podman", "nerdctl", "kubectl", "oc", "crictl", "lxc", "incus",
         "machinectl", "nsenter", "chroot", "vagrant", "virsh", "gcloud", "aws", "az"];

    /// <summary>다른 서버·컨테이너로 가는 것으로 알려진 명령이 들어 있는가</summary>
    private static bool Leaves(string line) =>
        line.Split([' ', '\t', ';', '|', '&'], StringSplitOptions.RemoveEmptyEntries).Any(w => LeaveCommands.Contains(Name(w)));

    /// <summary>셸을 끝내는 명령 줄인가 (exit · logout)</summary>
    private static bool IsExit(string line) =>
        line.Split([';', '|', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Any(s => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is ["exit" or "logout", ..]);

    private static readonly string[] Shells = ["sh", "bash", "zsh", "fish", "dash", "ksh", "ash", "csh", "tcsh"];

    /// <summary>실행하면 셸의 사용자가 바뀔 수 있는 명령 줄인가 (sudo -i · sudo su - · sudo bash · su · doas -s · exit · logout …)</summary>
    internal static bool IsSwitchCommand(string line) =>
        line.Split([';', '|', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Any(s => IsSwitch(s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

    private static readonly string[] LocalCommands =
        ["cd", "pushd", "popd", "ls", "ll", "la", "l", "pwd", "clear", "echo", "export", "whoami", "id", "hostname", "uname", "uptime", "date",
         "w", "df", "du", "free", "ps", "history", "cat", "head", "tail", "grep", "mkdir", "touch"];

    /// <summary>
    /// 실행해도 터미널이 이 서버에 머무는 것이 분명한 명령 줄인가 (빈 줄 포함). ssh·docker exec·kubectl exec 뿐 아니라
    /// 별칭·스크립트처럼 무엇을 하는지 모르는 것도 false
    /// </summary>
    internal static bool StaysHere(string line) =>
        line.Split([';', '|', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .All(w => w.Length == 0 || LocalCommands.Contains(w[0]) || IsSwitch(w)
                      || Shells.Contains(Name(w[0])) && w.Skip(1).All(a => a is "-l" or "-i" or "--login")
                      || w.Length == 2 && w[0] == "exec" && Shells.Contains(Name(w[1])));

    private static bool IsSwitch(ReadOnlySpan<string> w)
    {
        while (w.Length > 0 && (w[0] is "exec" or "command" or "builtin" || Regex.IsMatch(w[0], @"^[A-Za-z_]\w*="))) w = w[1..];
        if (w.Length == 0) return false;
        var args = w[1..];
        switch (Name(w[0]))
        {
            case "exit" or "logout":
                return true;
            case "su" or "runuser":
                foreach (var a in args)
                    if (a.StartsWith("--command", StringComparison.Ordinal) || Regex.IsMatch(a, "^-[A-Za-z]*c")) return false;   // 명령 하나만 실행하고 끝난다
                return true;
            case "sudo" or "doas" or "pkexec":
                return IsSudoShell(args, bare: Name(w[0]) == "pkexec");
            default:
                return false;
        }
    }

    /// <summary>sudo 옵션을 건너뛰고 남은 명령이 셸·su 인가, 또는 명령 없이 -i · -s 인가</summary>
    private static bool IsSudoShell(ReadOnlySpan<string> a, bool bare)
    {
        var shell = bare;
        var i = 0;
        for (; i < a.Length; i++)
        {
            var t = a[i];
            if (t == "--") { i++; break; }
            if (t.StartsWith("--", StringComparison.Ordinal))
            {
                if (t is "--login" or "--shell") shell = true;
                else if (t is "--user" or "--group" or "--host" or "--prompt" or "--chdir" or "--role" or "--type" or "--close-from" or "--command-timeout" or "--other-user") i++;
                continue;
            }
            if (t.Length < 2 || t[0] != '-')
            {
                if (Regex.IsMatch(t, @"^[A-Za-z_]\w*=")) continue;   // sudo VAR=값 명령
                break;
            }
            for (var k = 1; k < t.Length; k++)
            {
                if (t[k] is 'i' or 's') shell = true;
                else if ("ughpCDRrtTU".Contains(t[k]))   // 값이 따라오는 옵션
                {
                    if (k == t.Length - 1) i++;
                    break;
                }
            }
        }
        if (i >= a.Length) return shell;
        var rest = a[i..];
        if (!Shells.Contains(Name(rest[0]))) return IsSwitch(rest);
        foreach (var x in rest[1..])
            if (x[0] != '-' || Regex.IsMatch(x, "^-[A-Za-z]*c")) return false;   // sudo bash 스크립트 · bash -c '…'
        return true;
    }

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
