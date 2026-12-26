using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Nubis;

// 서버·다른 사람이 쓴 글을 Claude 에게 넘기거나 승인 창·감사 로그에 남길 때의 처리
public static partial class McpHelpers
{
    /// <summary>원격 내용 표식의 앞부분 (MCP instructions 에서 같은 모양을 설명한다)</summary>
    internal const string RemoteMarkOpen = "<<<원격 출력 ";

    /// <summary>원격 내용 표식 — 서버가 닫는 줄을 미리 찍어 두지 못하게 호출마다 새로 뽑는다</summary>
    internal static string NewRemoteMark() => RandomNumberGenerator.GetHexString(12, lowercase: true);

    /// <summary>
    /// 터미널 화면·명령 출력을 시작·끝 표식으로 감싼다. 표식이 없으면 서버가 찍은 "## db01 — exit 0" · "[Nubis 현재 화면] …" 같은 줄을
    /// Claude 가 앱이 쓴 줄과 구분할 수 없다. 여러 구역을 한 결과로 돌려줄 때는 mark 를 같이 쓴다
    /// </summary>
    internal static string RemoteBlock(string text, string? mark = null)
    {
        mark ??= NewRemoteMark();
        return $"{RemoteMarkOpen}{mark} 시작>>>\n{text}\n{RemoteMarkOpen}{mark} 끝>>>";
    }

    /// <summary>한 줄 칸(이름·제목·태그)에 넣을 외부 값: 보이지 않는 문자를 드러내고 줄바꿈·탭도 \n · \t 로 바꿔 다른 줄·칸을 꾸미지 못하게 한다</summary>
    internal static string OneLine(string? text) =>
        text == null ? "" : VisibleControlChars(text, showTabs: true).Replace("\n", "\\n");

    /// <summary>
    /// 승인 창에 다 보이기에 너무 긴 명령이면 거부 안내, 아니면 null. 승인 창은 잘라 보이지 않고 전체를 펼치므로 수만 줄이면 앱이 10초 넘게 멈춘다.
    /// 한도는 sftp_write 의 변경 내용 표시와 같다
    /// </summary>
    internal static string? TooLongToApprove(string command)
    {
        var lines = command.AsSpan().Count('\n') + 1;
        return lines <= SftpWriteDiff.MaxLines && command.Length <= SftpWriteDiff.MaxChars ? null
            : $"명령이 너무 길어 사용자가 승인 창에서 확인할 수 없습니다 ({lines:N0}줄 · {command.Length:N0}자, 한도 {SftpWriteDiff.MaxLines:N0}줄 · {SftpWriteDiff.MaxChars:N0}자). 나눠서 실행하거나 스크립트 파일로 올린 뒤 실행하세요.";
    }

    /// <summary>
    /// 터미널에 보낼 줄바꿈을 Enter(\r)로 맞춘다. ConPTY 는 \n 을 Ctrl+Enter 로 넘기고 PowerShell(PSReadLine)은 그것을 "윗줄에 삽입" 으로 처리해
    /// 여러 줄이 거꾸로 실행된다. bash·zsh 는 둘 다 Enter 로 받는다
    /// </summary>
    internal static string ToTerminalNewlines(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');

    /// <summary>
    /// text 만으로 Enter 가 눌리는가 — 줄바꿈은 터미널에 Enter 로 들어간다 (ToTerminalNewlines). press_enter=false 여도 줄바꿈 앞은 바로 실행된다
    /// </summary>
    internal static bool TextPressesEnter(string text) => text.AsSpan().IndexOfAny('\r', '\n') >= 0;

    /// <summary>
    /// send_to_terminal 승인 창 설명의 첫 부분 (번역됨): Enter 가 실제로 눌리는지. "누르지 않음" 은 text 에 줄바꿈이 없을 때만 말한다.
    /// 제어 문자(Ctrl-C · Ctrl-O 등)는 Enter 없이도 중단 · 실행이 되므로 따로 알린다 (탭은 부르는 쪽에서)
    /// </summary>
    internal static string TerminalInputNotice(string text, bool enter)
    {
        if (enter) return L.T("아래 세션의 터미널에 텍스트를 입력하고 Enter 를 누릅니다.");
        if (TextPressesEnter(text))
            return L.T("아래 세션의 터미널에 텍스트를 입력합니다.") + "\n" + L.T("⚠ 텍스트에 줄바꿈이 있습니다 — 줄바꿈마다 Enter 가 눌려 그 앞의 내용이 바로 실행됩니다.");
        return L.T("아래 세션의 터미널에 텍스트를 입력합니다 (Enter 는 누르지 않음).") +
               (text.Any(ch => ch != '\t' && char.IsControl(ch)) ? "\n" + L.T("⚠ 입력에 제어 문자가 있습니다 — Enter 를 누르지 않아도 중단·실행 같은 동작이 바로 일어날 수 있습니다.") : "");
    }

    /// <summary>감사 로그의 Enter 표시 (rdp_type 과 같은 ⏎). press_enter=false 여도 text 의 줄바꿈으로 실행되면 그 사실을 남긴다</summary>
    internal static string TerminalEnterMark(string text, bool enter) =>
        enter ? " ⏎" : TextPressesEnter(text) ? " (줄바꿈마다 ⏎)" : "";

    /// <summary>
    /// 커서 줄이 비밀번호·암호·OTP 를 묻는 질문인가 ("[sudo] password for ops:", "Enter passphrase for key …:", "Verification code:").
    /// 콜론으로 끝나는 질문만 — 애매하면 false. 서버가 꾸밀 수 있는 글자이므로 이 답만으로 기록을 가리거나 승인을 생략하지 않는다 (TerminalSecretProblem)
    /// </summary>
    internal static bool IsSecretPromptLine(string screen)
    {
        var line = ScreenLines(screen)[^1].TrimEnd();
        return line.Length is > 0 and <= 300 && line[^1] is ':' or '\uFF1A' && !PromptCommandLine.IsMatch(line) &&
               (KbdAuth.AsksSecret(line) || line.Contains("passphrase", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>secret=true 로 보낼 수 있는 최대 글자 수 (send_to_terminal · rdp_type 공통)</summary>
    internal const int MaxSecretLength = 256;

    /// <summary>
    /// send_to_terminal 의 입력을 보내지 않고 돌려보낼 이유 (없으면 null).
    /// 화면의 "Password:" 는 서버가 찍은 글자라 그것만 보고 기록을 가리면 서버가 명령을 로그에서 숨겨 줄 수 있고, 무시하면 진짜 비밀번호가 로그에 남는다 —
    /// 그래서 화면은 "secret 을 밝히라" 고 되묻는 데에만 쓰고, 가리는 것은 Claude 가 secret=true 로 밝혔을 때뿐이다 (승인 창에도 보인다)
    /// </summary>
    internal static string? TerminalSecretProblem(string text, bool? secret, bool atSecretPrompt) =>
        secret == true ? SecretInputProblem(text)
        : secret == null && atSecretPrompt
            ? "화면이 비밀번호·인증 코드를 묻고 있어 입력하지 않았습니다. 그 질문의 답이면 secret=true 로(감사 로그에 원문이 남지 않음), 비밀이 아닌 입력·명령이면 secret=false 로(원문이 남음) 다시 요청하세요."
        : null;

    /// <summary>비밀 값으로 표시한 입력의 모양 검사 (send_to_terminal · rdp_type 공통): 한 줄 · MaxSecretLength 자 이하. 문제없으면 null</summary>
    internal static string? SecretInputProblem(string text) =>
        text.Length is 0 or > MaxSecretLength || text.IndexOfAny(['\r', '\n']) >= 0
            ? $"secret=true 는 비밀번호·OTP 한 줄({MaxSecretLength}자 이하)에만 쓸 수 있습니다. 여러 번 물으면 한 줄씩 나눠 보내세요."
            : null;

    /// <summary>send_to_terminal 의 감사 로그 문구. secret 이면 어느 줄도 원문을 남기지 않는다</summary>
    internal static string TerminalInputForAudit(string text, bool secret, bool atSecretPrompt) =>
        !secret ? (atSecretPrompt ? "(화면에 비밀번호 질문이 보였으나 비밀이 아니라고 표시한 입력)\n" : "") + VisibleControlChars(text, showTabs: true)
        : SecretForAudit(text, atSecretPrompt ? "비밀 값으로 표시한 입력, 화면에 비밀번호 질문 있음" : "비밀 값으로 표시한 입력, 화면에서 비밀번호 질문을 찾지 못함");

    /// <summary>
    /// 가린 입력의 감사 로그 문구: 가렸다는 사실과 이유 · 글자 수. 해시는 짧아도 남기지 않는다 —
    /// 로그만으로 PIN 이나 흔한 모양의 비밀번호 후보를 거의 하나로 좁힐 수 있다 (앞 4자리만으로 후보가 약 1/65536)
    /// </summary>
    internal static string SecretForAudit(string text, string why) =>
        $"({why} — 원문 가림, {text.Length}자)";

    /// <summary>다른 서버 이름, 아니면 돌아왔는지 확인되지 않는 상태 표시, 둘 다 아니면 null (TerminalMovedReason 에 넘기는 값)</summary>
    internal static string? TerminalPlaceMark(string? otherHost, bool unsure) => otherHost ?? (unsure ? "(돌아왔는지 확인되지 않음)" : null);

    /// <summary>
    /// 승인을 물을 때와 보내기 직전의 "터미널이 들어가 있는 다른 서버·컨테이너" (SshSessionView.OtherHostStateAsync 를 TerminalPlaceMark 로 옮긴 값, 없으면 null)가 다르면 그 사유, 같으면 null.
    /// 감사 로그 · 도구 결과용이라 번역하지 않는다
    /// </summary>
    internal static string? TerminalMovedReason(string? approved, string? now) =>
        string.Equals(approved, now, StringComparison.Ordinal) ? null
        : $"대기 중 터미널이 {approved ?? "이 탭의 서버"} 에서 {now ?? "이 탭의 서버"} (으)로 옮겨 감";

    /// <summary>
    /// 비밀 값으로 승인받은 답을 기다리던 비밀번호 질문이 보내기 직전에 사라졌으면(시간 초과 · 취소로 셸 프롬프트에 돌아옴) 그 사유, 아니면 null.
    /// 그대로 보내면 비밀번호가 명령으로 실행돼 화면과 서버의 셸 기록에 남는다. 처음부터 질문이 없던 입력은 승인 창이 그렇다고 밝혔으므로 해당 없음
    /// </summary>
    internal static string? SecretPromptGoneReason(bool secret, bool atSecretPrompt, bool atSecretPromptNow) =>
        secret && atSecretPrompt && !atSecretPromptNow ? "대기 중 비밀번호 질문이 사라짐" : null;

    /// <summary>승인 창 설명에 붙일 안내 (번역됨) — 기록에서 가리거나, 비밀번호 질문에 원문이 남는 입력이면 그 사실을 밝힌다. 보통 입력이면 ""</summary>
    internal static string TerminalSecretNotice(bool secret, bool atSecretPrompt) =>
        secret ? "\n" + SecretNotice() + "\n" + (atSecretPrompt
                ? L.T("화면에 비밀번호 질문이 보입니다. 이 질문도 서버가 꾸며서 보일 수 있습니다.")
                : L.T("화면에서는 비밀번호 질문을 찾지 못했습니다."))
        : atSecretPrompt ? "\n" + L.T("⚠ 화면에 비밀번호 질문이 보이지만 Claude 가 비밀 값이 아니라고 표시했습니다. 입력한 글자가 감사 로그에 그대로 남으니 비밀번호면 거부하세요.")
        : "";

    /// <summary>비밀 값으로 표시한 입력의 승인 창 안내 (send_to_terminal · rdp_type 공통, 번역됨)</summary>
    internal static string SecretNotice() =>
        L.T("⚠ Claude 가 비밀 값이라고 표시한 입력이라 감사 로그에 내용을 남기지 않습니다 (글자 수만). 비밀번호가 아니라 명령이면 거부하세요.");

    /// <summary>
    /// 보통 공백과 똑같이 보이는 다른 공백 (유니코드 Zs: U+00A0 · U+1680 · U+2000~200A · U+202F · U+205F · U+3000). 표시할 때만 드러낸다 —
    /// 한국어·일본어 이름에 실제로 쓰이므로 이름 검증(HasInvisibleChars)과 저장할 때의 정리(CloudText.Clean)에서는 막거나 지우지 않는다
    /// </summary>
    internal static bool IsLookalikeSpace(char ch) =>
        ch is '\u00A0' or '\u1680' or >= '\u2000' and <= '\u200A' or '\u202F' or '\u205F' or '\u3000';

    /// <summary>ASCII 가 아닌 공백 (U+00A0 · U+2000~200A · U+3000 등) — 이름에서 보통 공백과 구분되지 않는다</summary>
    internal static bool HasUnusualSpace(string text) => text.Any(ch => ch != ' ' && char.IsWhiteSpace(ch));

    /// <summary>
    /// 빈칸처럼 보이거나 아예 보이지 않는데 글자로 분류되는 문자: 한글 채움(U+115F · U+1160 · U+3164 · U+FFA0), 점자 빈칸(U+2800),
    /// 결합 접합자(U+034F), 크메르 고유 모음(U+17B4 · U+17B5), 몽골 자형 선택자(U+180B~180D · U+180F), 특수 영역의 보이지 않는 문자(U+FFF0~FFFB),
    /// 거란 채움(U+16FE4) · 속기 서식(U+1BCA0~1BCA3) · 악보 서식(U+1D173~1D17A), 유니코드 태그(U+E0000~E007F — 화면에는 없지만 모델은 읽는다),
    /// 앞 글자 모양을 고르는 용도가 아닌 변형 선택자(U+FE00~FE0F · U+E0100~E01EF)
    /// </summary>
    private static bool IsBlankLookingChar(string text, int i)
    {
        var ch = text[i];
        if (ch is '\u115F' or '\u1160' or '\u3164' or '\uFFA0' or '\u2800' or '\u034F' or '\u17B4' or '\u17B5'
            or '\u180B' or '\u180C' or '\u180D' or '\u180F' or >= '\uFFF0' and <= '\uFFFB') return true;
        if (ch is >= '\uFE00' and <= '\uFE0F') return !SelectorFits(text, i, i + 1);
        // 서로게이트 쌍은 앞·뒤 어느 쪽을 물어도 같은 답 (글자 하나씩 지우는 쪽이 반쪽만 남기지 않게)
        if (char.IsLowSurrogate(ch) && i > 0 && char.IsHighSurrogate(text[i - 1])) i--;
        else if (!char.IsHighSurrogate(ch) || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return false;
        var cp = char.ConvertToUtf32(text[i], text[i + 1]);
        return cp is >= 0xE0000 and <= 0xE00FF or 0x16FE4 or >= 0x1BCA0 and <= 0x1BCA3 or >= 0x1D173 and <= 0x1D17A or >= 0xE01F0 and <= 0xE0FFF || cp is >= 0xE0100 and <= 0xE01EF && !(i > 0 && IsIdeograph(text[i - 1]));
    }

    private static bool IsIdeograph(char c) => c is >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' || char.IsLowSurrogate(c);

    /// <summary>text[i] 의 변형 선택자가 이모지·기호·한자 뒤의 정상적인 것인가 (❤️ · 1️⃣ · ℹ️). 글자·공백·다른 선택자 뒤면 숨긴 글자로 본다</summary>
    private static bool SelectorFits(string text, int i, int next)
    {
        if (i == 0) return false;
        var prev = text[i - 1];
        if (prev is >= '0' and <= '9' or '#' or '*') return next < text.Length && text[next] == '\u20E3';
        if (prev < 0x80 || char.IsWhiteSpace(prev) || prev is >= '\uFE00' and <= '\uFE0F') return false;
        return IsIdeograph(prev) || prev == '\u2139' || !char.IsLetter(prev);
    }
}
