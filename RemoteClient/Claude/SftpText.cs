using System;
using System.Linq;
using System.Text;
using System.Text.Unicode;

namespace Nubis;

/// <summary>
/// sftp_read · sftp_write 의 글자 인코딩 · 줄 끝 판단 (UI 와 무관, 테스트 대상).
/// UTF-8 이 아닌 파일(오래된 한국어 서버의 EUC-KR 등)을 UTF-8 로 읽고 다시 쓰면 글자가 '�' 로 영구히 깨진다 —
/// 읽을 때는 무슨 인코딩으로 보이는지 밝히고, 쓰기는 원본이 UTF-8 일 때만 한다
/// </summary>
public static class SftpText
{
    /// <summary>
    /// 읽은 조각의 글자 · 인코딩 이름 · UTF-8 인지. 잘린 경계(cutStart · cutEnd)의 반쪽 글자는 버리고 판단한다.
    /// UTF-8 이 아니면 EUC-KR(CP949)로 풀어 보고 한글이 많으면 그 글자를 돌려준다(추정). 아니면 깨진 글자가 섞인 UTF-8 해석
    /// </summary>
    public static (string Text, string Encoding, bool IsUtf8) Decode(ReadOnlySpan<byte> data, bool cutStart, bool cutEnd)
    {
        var text = McpHelpers.DecodeUtf8Slice(data, cutStart, cutEnd);
        if (Utf8.IsValid(McpHelpers.TrimUtf8Slice(data, cutStart, cutEnd))) return (text, "UTF-8", true);
        return TryKorean(data, cutStart, cutEnd) is { } ko ? (ko, "EUC-KR/CP949(추정)", false) : (text, "알 수 없음(UTF-8 아님)", false);
    }

    private static string? TryKorean(ReadOnlySpan<byte> data, bool cutStart, bool cutEnd)
    {
        // CP949 는 뒤 바이트만 보고 글자 경계를 알 수 없다 — 앞이 잘렸으면 첫 줄바꿈 뒤부터 (줄바꿈은 두 바이트 글자의 일부가 될 수 없다)
        if (cutStart)
        {
            var nl = data.IndexOf((byte)'\n');
            if (nl >= 0) data = data[(nl + 1)..];
        }
        // 전역 등록(RegisterProvider) 없이 이 자리에서만 쓴다
        var enc = CodePagesEncodingProvider.Instance.GetEncoding(949, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        if (enc == null) return null;
        var s = Strict(enc, data) ?? (cutEnd && data.Length > 0 ? Strict(enc, data[..^1]) : null);
        if (s == null) return null;
        int hangul = s.Count(c => c is >= '\uAC00' and <= '\uD7A3' or >= '\u3131' and <= '\u318E'), other = s.Count(c => c > 0x7f) - hangul;
        return hangul > 0 && hangul >= other ? s : null;

        static string? Strict(Encoding e, ReadOnlySpan<byte> d)
        {
            try { return e.GetString(d); }
            catch (DecoderFallbackException) { return null; }
        }
    }

    /// <summary>줄 끝 종류: LF · CRLF · mixed · none (읽은 부분만)</summary>
    public static string Eol(string text)
    {
        int crlf = 0, lf = 0;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n') { if (i > 0 && text[i - 1] == '\r') crlf++; else lf++; }
        return crlf > 0 && lf > 0 ? "mixed" : crlf > 0 ? "CRLF" : lf > 0 ? "LF" : "none";
    }

    /// <summary>
    /// sftp_write 로 덮어쓸 수 없는 원본이면 사유 (content = null 은 한도를 넘어 읽지 않음). 원본을 다 비교할 수 있어야 승인 창에 바뀌는 내용을 보일 수 있고,
    /// UTF-8 이 아니면 저장하면서 글자가 깨진다
    /// </summary>
    public static string? WriteRefusal(byte[]? content, string path, long limit)
    {
        var p = McpHelpers.VisibleControlChars(path);
        const string how = "sftp_download 로 받아 고친 뒤 sftp_upload 로 올리거나, 서버에서 sed 같은 명령(run_command)으로 고치세요";
        if (content == null) return $"원래 파일이 {SftpPanel.HumanSize(limit)} 를 넘어 바뀌는 내용을 승인 창에 보일 수 없어 덮어쓰지 않았습니다: {p} — {how}.";
        if (McpHelpers.LooksBinary(content)) return $"원래 파일이 텍스트가 아니라(바이너리 · UTF-16 등) 덮어쓰지 않았습니다: {p} — {how}.";
        var (_, name, ok) = Decode(content, false, false);
        return ok ? null : $"원래 파일이 UTF-8 이 아니어서 덮어쓰지 않았습니다 (인코딩: {name}, UTF-8 로 저장하면 바꾸지 않은 글자까지 깨짐): {p} — {how}.";
    }
}
