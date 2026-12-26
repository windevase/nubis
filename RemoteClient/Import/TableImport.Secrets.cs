using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nubis;

/// <summary>표 가져오기: 이름 · 사용자 · 메모 칸에 섞여 있는 비밀번호 가려내기 (TableImport 의 일부)</summary>
public static partial class TableImport
{
    private const string PwWord = "(?:비밀번호|비번|패스워드|암호|password|passwd|pass|pwd|pw)";
    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>흔한 계정 이름 — "root/qwer1234" · "root qwer1234" 처럼 바로 뒤에 붙은 값은 비밀번호로 본다</summary>
    private const string AccountWord = "(?:root|admin|administrator|sysadmin|ubuntu|ec2-user|cloud-user|centos|rocky|debian|fedora|opc|oracle|postgres|mysql|tomcat|azureuser|bitnami|vagrant|deploy|ops|user|guest|test|sa|pi)";
    private static readonly Regex AccountRx = new("^" + AccountWord + "$", Rx);
    /// <summary>이름 칸에서 쓰는 더 좁은 목록 — test/web01 · ops/api 는 이름일 수 있다</summary>
    private static readonly Regex LoginRx = new("^(?:root|admin|administrator|ubuntu|ec2-user|centos|azureuser|opc)$", Rx);

    private static readonly Regex NumberedNameRx = new(@"^[A-Za-z_-]+ ?#\d+$", RegexOptions.CultureInvariant);
    /// <summary>"계정/값" · "계정:값" · "계정 값" 한 칸</summary>
    private static readonly Regex PairRx = new(@"^(?<user>[^\s/:,;=]+)(?:\s*(?<sep>[/:,;=])\s*|\s+)(?<value>\S+)$", RegexOptions.CultureInvariant);
    /// <summary>흔한 자판 비밀번호. 그 밖의 "영문+숫자"는 이름(web01)과 구별할 수 없다</summary>
    private static readonly Regex KeyboardRx = new(@"^(?:(?:qwer|qwerty|asdf|zxcv|abcd)\d{3,}|1q2w\w*|passw(?:0rd|ord\d)\w*)$", Rx);

    private static bool HasNonAsciiLetter(string c) => c.Any(ch => ch > 0x7f && char.IsLetter(ch));
    private static bool HasLetterAndDigit(string c) => c.Any(char.IsAsciiLetter) && c.Any(char.IsAsciiDigit);

    /// <summary>
    /// 주소 앞 칸(이름 자리)이 비밀번호로 보이는가: 이름에 쓰지 않는 기호(P@ss1234), "root/qwer1234" 같은 짝, 자판 비밀번호.
    /// "web #1" · "웹서버(운영)" · "Web01" · "R&amp;D01" · "web=1" 은 이름
    /// </summary>
    private static bool LooksLikeSecretName(string c)
    {
        if (c.Length > 256 || NumberedNameRx.IsMatch(c)) return false;
        if (PairRx.Match(c) is { Success: true } m)
        {
            var value = m.Groups["value"].Value;
            bool port = m.Groups["sep"].Value == ":" && ParsePort(value) != null;
            bool password = value.Length >= 6 && HasLetterAndDigit(value);
            if (!port && LoginRx.IsMatch(m.Groups["user"].Value) && (m.Groups["sep"].Success || password)) return true;
            if (!port && m.Groups["sep"].Value == ":" && password) return true;
        }
        if (HasNonAsciiLetter(c)) return false;
        if (KeyboardRx.IsMatch(c) || c.IndexOfAny("!@#$%^?<>{}|;~`\"".ToCharArray()) >= 0) return true;
        // & = ' + * 는 이름에도 쓴다. 글자 사이에 하나만 있으면 이름, 끝에 붙거나 여럿이거나 대 · 소문자와 숫자가 섞인 긴 값이면 비밀번호로 본다
        int soft = c.IndexOfAny(SoftMarks);
        if (soft < 0) return false;
        return soft == 0 || soft == c.Length - 1 || c.IndexOfAny(SoftMarks, soft + 1) >= 0
            || (c[soft] != '&' && c.Length >= 8 && c.Any(char.IsUpper) && c.Any(char.IsLower) && c.Any(char.IsDigit));
    }

    private static readonly char[] SoftMarks = { '&', '=', '\'', '+', '*' };

    /// <summary>
    /// 칸이 비밀번호로 보이는가: 글자 · 숫자 · 공백 · '-' '_' '.' 밖의 기호가 있거나,
    /// 공백 없이 대문자 · 소문자 · 숫자가 모두 섞였으면 (web01 · WEB-01 은 아님, P@ss · Passw0rd 는 비밀번호)
    /// </summary>
    internal static bool LooksLikeSecret(string c)
    {
        if (c.Any(ch => !char.IsLetterOrDigit(ch) && !char.IsWhiteSpace(ch) && ch is not ('-' or '_' or '.'))) return true;
        return !c.Any(char.IsWhiteSpace) && c.Any(char.IsUpper) && c.Any(char.IsLower) && c.Any(char.IsDigit);
    }

    private static readonly char[] UserCut = { ':', '/', ',', ';', '|', '=', 'ㅣ', '\r', '\n' };
    /// <summary>칸 앞의 라벨: "ID : root" · "계정: root" · "ID/PW 별도" (both = 비밀번호까지 함께 적는 칸)</summary>
    private static readonly Regex UserLabelRx = new(
        @"^(?<word>id|계정명?|아이디|사용자명?|user ?name|user|login|account|cn|uid)\s*(?:(?<both>/\s*" + PwWord + @"(?![a-z0-9]))\s*[:=]?|[:=])\s*", Rx);
    /// <summary>사용자명 뒤에 이어 적은 "PW: …"</summary>
    private static readonly Regex UserPwRx = new(@"(?:^|[\s/,;|(])" + PwWord + @"\s*[:=]", Rx);

    private static readonly Regex AccountShapeRx = new(@"^(?:[\w.-]+\\[\w.-]+\$?|[\w.+-]+@[\w-]+(?:\.[\w-]+)+)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// 라벨("id:" · "user:")을 뗀 값이 사용자명이 아니라 비밀번호로 보이는가 — 계정 이름이 라벨과 같은 "user:qwer1234" 에서 비밀번호가 사용자명이 되지 않게.
    /// user 는 흔한 계정 이름이라 띄어 쓰지 않은 "user:영문+숫자" 도 비밀번호로 본다. DOMAIN\user · UPN · 한글 이름은 사용자명
    /// </summary>
    private static bool IsLabeledSecret(string value, bool accountWord, bool spaced)
    {
        if (HasNonAsciiLetter(value) || AccountShapeRx.IsMatch(value)) return false;
        if (KeyboardRx.IsMatch(value) || value.TrimEnd('$').IndexOfAny("!@#$%^&*+?<>{}~`'\"".ToCharArray()) >= 0) return true;
        return accountWord && !spaced && ((value.Length >= 6 && HasLetterAndDigit(value)) || (value.Length >= 4 && value.All(char.IsAsciiDigit)));
    }

    /// <summary>사용자 칸에 비밀번호를 함께 적은 표("root/P@ss" · "root:pw" · "root P@ss" · "ID: root PW: …"): 사용자명만 남긴다. DOMAIN\user · UPN 은 그대로</summary>
    private static string? CleanUser(string? raw, RowNotes notes)
    {
        if (raw == null) return null;
        var user = raw.Trim();
        var label = UserLabelRx.Match(user);
        bool pwLabel = false;
        if (label.Success)
        {
            user = user[label.Length..];
            // "ID/PW 별도" 는 사용자명이 아니라 안내 문구다
            if (label.Groups["both"].Success && (user.Length == 0 || !char.IsAscii(user[0]))) return null;
        }
        if (UserPwRx.Match(user) is { Success: true } pw)
        {
            notes.UserSecret = pwLabel = true;
            user = user[..pw.Index].Trim();
        }
        int cut = user.IndexOfAny(UserCut);
        if (cut >= 0)
        {
            var rest = user[(cut + 1)..].Trim();
            if (rest.Length > 0) notes.UserSecret = true;
            bool slash = user[cut] == '/';
            user = user[..cut].Trim();
            // "corp/admin": 앞이 도메인인지 사용자인지 알 수 없다 — 틀린 계정으로 등록하지 않고 비운다
            if (slash && !AccountRx.IsMatch(user) && AccountRx.IsMatch(rest)) return null;
        }
        // "root(qwer1234)" · "root (P@ss)". "홍길동(관리자)" 는 그대로
        int open = user.IndexOf('(');
        if (open > 0 && user.EndsWith(')'))
        {
            var before = user[..open].Trim();
            var inside = user[(open + 1)..^1].Trim();
            if (AccountRx.IsMatch(before) || LooksLikeSecret(inside) || (inside.Length >= 6 && !HasNonAsciiLetter(inside) && HasLetterAndDigit(inside)))
            {
                notes.UserSecret = true;
                user = before;
            }
        }
        var parts = user.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && !parts[1].Contains('\\')
            && (LooksLikeSecret(parts[1].Trim()) || (AccountRx.IsMatch(parts[0]) && parts[1].Any(char.IsAsciiDigit))))
        {
            notes.UserSecret = true;
            user = parts[0];
        }
        if (label.Success && !pwLabel && user.Length > 0)
        {
            var word = label.Groups["word"].Value;
            bool account = AccountRx.IsMatch(word);
            if (IsLabeledSecret(user, account, char.IsWhiteSpace(label.Value[^1])))
            {
                notes.UserSecret = true;
                return account ? word : null;   // "id" · "계정" 은 계정 이름이 아니다 — 틀린 계정으로 등록하지 않고 비운다
            }
        }
        return user.Length == 0 ? null : user;
    }

    // ───────── 메모 ─────────

    private static readonly Regex NoteValueRx = new(@"(?:비밀번호|비번|패스워드|암호|password|passwd|\bpass|\bpw|\bpwd)(?:는|은)?\s*[:=]\s*(?<value>\S+)", Rx);
    private static readonly Regex NoteWordRx = new(@"(?:비밀번호|비번|패스워드|암호|password|passwd|\bpass|\bpw|\bpwd)(?:는|은|가|이)?\s+(?<value>[!-~]{4,})", Rx);
    private static readonly Regex NoteAccountRx = new(@"(?<![\w.-])" + AccountWord + @"\s*[/:]\s*(?<value>[!-~]{6,})", Rx);
    /// <summary>비밀번호 자리에 적었지만 비밀번호가 아닌 값 (보관 장소 · 암호화 방식)</summary>
    private static readonly Regex NoteBenignRx = new(@"^(?:vault|keepass|lastpass|bitwarden|1password|see|tbd|none|n/a|(?:aes|sha|rsa|tls|ssl|des|md)[-_]?\d+)[.,)]*$", Rx);

    /// <summary>메모에 비밀번호가 적혀 있는가. "비밀번호 : 별도 문의" · "password: vault 참고" · "암호=AES256" 은 비밀번호가 아니다</summary>
    private static bool NoteHasSecret(string note)
    {
        foreach (Match m in NoteValueRx.Matches(note))
        {
            var v = m.Groups["value"].Value;
            bool benign = NoteBenignRx.IsMatch(v) || (HasNonAsciiLetter(v) && !v.Any(char.IsAsciiLetterOrDigit)) || (v.Length < 4 && v.All(char.IsAsciiDigit));
            if (!benign || note[(m.Index + m.Length)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(w => w.Length >= 6 && HasLetterAndDigit(w) && !NoteBenignRx.IsMatch(w))) return true;
        }
        foreach (Match m in NoteWordRx.Matches(note))
        {
            var v = m.Groups["value"].Value;
            if (!NoteBenignRx.IsMatch(v) && (v.All(char.IsAsciiDigit) || HasLetterAndDigit(v) || (v.Any(char.IsAsciiLetterOrDigit) && LooksLikeSecret(v.TrimEnd('.', ',', ')', ':'))))) return true;
        }
        return NoteAccountRx.Matches(note).Any(m => HasLetterAndDigit(m.Groups["value"].Value));
    }
}
