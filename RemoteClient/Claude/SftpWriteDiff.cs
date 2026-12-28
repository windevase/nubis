using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Nubis;

/// <summary>
/// sftp_write 가 실제로 바꿀 내용의 비교 결과 (UI 와 무관, 테스트 대상).
/// Display = 승인 창의 명령 칸: 바뀌는 줄을 **하나도 빼지 않고** 모두 보인다 (줄을 자르지도 않음 — 칸은 스크롤된다). 다 보일 수 없을 만큼 크면 TooLarge 에 사유가 있고 쓰지 않는다.
/// Audit = 감사 로그: 파일 내용은 넣지 않는다 (비밀번호가 든 설정 파일일 수 있다) — 크기 · 줄 번호 · 개수 · SHA-256 만
/// </summary>
public sealed record SftpWriteDiff(string Display, string Audit, int ChangedLines, bool FormatChanged, string? TooLarge)
{
    /// <summary>승인 창에 다 보일 수 있는 바뀐 줄 수(지운 줄 + 새 줄)와 글자 수 — 넘으면 쓰지 않는다</summary>
    public const int MaxLines = 2000, MaxChars = 200_000;

    /// <summary>같은 줄 찾기의 비교 횟수 한도 (빈 줄 수십만 개 같은 입력에서 오래 걸리지 않게) — 넘으면 바뀐 구간 전체를 한 덩어리로 본다</summary>
    private const long MaxSteps = 50_000_000;

    private readonly record struct Line(string Text, string Eol);
    private readonly record struct Hunk(int OldStart, int OldCount, int NewStart, int NewCount);

    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// oldBytes 는 지금 서버 파일 (새 파일이면 null), newBytes 는 실제로 쓸 바이트. 둘 다 올바른 UTF-8 이어야 한다 (원본은 SftpText.WriteRefusal 로 먼저 확인).
    /// 글자가 같아도 줄 끝(CRLF · LF) · 파일 끝 줄바꿈 · BOM 이 바뀌면 따로 밝힌다
    /// </summary>
    public static SftpWriteDiff Build(string path, byte[]? oldBytes, byte[] newBytes)
    {
        var (oldText, oldBom) = Decode(oldBytes ?? []);
        var (newText, newBom) = Decode(newBytes);
        var a = Split(oldText);
        var b = Split(newText);

        var head = new StringBuilder($"파일 쓰기: {path}\n");
        if (oldBytes == null) head.Append($"새 파일: {SftpPanel.HumanSize(newBytes.Length)} · {b.Count}줄");
        else
        {
            var delta = newBytes.Length - oldBytes.Length;
            head.Append($"크기: {SftpPanel.HumanSize(oldBytes.Length)} → {SftpPanel.HumanSize(newBytes.Length)} ({(delta >= 0 ? "+" : "-")}{Math.Abs(delta)} B) · 줄 수: {a.Count} → {b.Count}");
        }

        var hunks = Compare(a, b);
        int removed = hunks.Sum(h => h.OldCount), added = hunks.Sum(h => h.NewCount);
        var format = oldBytes == null ? [] : FormatChanges(a, b, hunks, oldBom, newBom);
        if (oldBytes == null)
        {
            // 새 파일은 비교할 이전 내용이 없으니 보이지 않는 형식을 그대로 밝힌다 (BOM 이 붙은 #! 스크립트는 실행되지 않고, 끝 줄바꿈이 없는 cron 파일은 마지막 줄이 무시될 수 있다)
            if (EolKinds(b) is { } k && k != "LF") head.Append($"\n줄 끝: {k}");
            if (newBom) head.Append("\nUTF-8 BOM 있음");
            if (b.Count > 0 && b[^1].Eol.Length == 0) head.Append("\n파일 끝 줄바꿈 없음");
        }
        foreach (var f in format) head.Append('\n').Append(f);

        var audit = new StringBuilder(head.ToString());
        audit.Append($"\n바뀐 줄: -{removed} / +{added}");
        if (removed > 0) audit.Append($" · 지운 줄 번호 {Ranges(hunks.Where(h => h.OldCount > 0).Select(h => (h.OldStart, h.OldCount)))}");
        if (added > 0) audit.Append($" · 새 줄 번호 {Ranges(hunks.Where(h => h.NewCount > 0).Select(h => (h.NewStart, h.NewCount)))}");
        if (oldBytes != null) audit.Append($"\n이전 SHA-256: {Hash(oldBytes)}");
        audit.Append($"\n새 SHA-256: {Hash(newBytes)}");

        var changed = removed + added;
        if (changed > MaxLines) return new("", audit.ToString(), changed, format.Count > 0, TooLargeText($"바뀌는 줄 {changed}개 (한도 {MaxLines}개)"));

        var sb = new StringBuilder(head.ToString());
        if (oldBytes != null && oldBytes.AsSpan().SequenceEqual(newBytes)) sb.Append("\n(내용이 같음)");
        else if (changed == 0) sb.Append(oldBytes == null ? "\n(빈 파일)" : "\n(글자는 같고 위의 형식만 바뀜)");
        else
        {
            sb.Append(oldBytes == null ? $"\n새 내용 {added}줄 (전체):" : $"\n바뀐 줄 (전체): 지움 {removed}줄 / 새로 씀 {added}줄, {hunks.Count}곳");
            // 줄 끝이 줄마다 다를 수 있으면(형식이 바뀌거나 섞인 파일) CRLF 줄에 \r 을 붙여 어느 줄이 어떤지 보인다
            var showCr = format.Count > 0 || EolKinds(a)?.Contains(',') == true || EolKinds(b)?.Contains(',') == true;
            foreach (var h in hunks)
            {
                if (oldBytes != null) sb.Append($"\n@@ 이전 {h.OldStart + 1}번째 줄 → 새 {h.NewStart + 1}번째 줄");
                for (var i = 0; i < h.OldCount; i++) Append("\n- ", a[h.OldStart + i]);
                for (var i = 0; i < h.NewCount; i++) Append("\n+ ", b[h.NewStart + i]);
                if (sb.Length > MaxChars) break;
            }
            void Append(string sign, Line l)
            {
                if (sb.Length <= MaxChars) sb.Append(sign).Append(Visible(l.Text)).Append(showCr && l.Eol == "\r\n" ? "\\r" : "");
            }
        }
        return sb.Length > MaxChars
            ? new("", audit.ToString(), changed, format.Count > 0, TooLargeText($"바뀌는 내용이 {MaxChars}자를 넘음"))
            : new(sb.ToString(), audit.ToString(), changed, format.Count > 0, null);
    }

    private static string TooLargeText(string why) =>
        $"바뀌는 내용이 커서 승인 창에 다 보일 수 없어 쓰지 않았습니다 — {why}. 여러 번에 나눠 고치거나, 이 PC 의 파일이면 sftp_upload 를 쓰세요.";

    // 보이지 않는 문자를 드러낸다. 줄 구분자(U+2028 등)도 여기서 \u{2028} 이 되어 한 줄이 여러 줄처럼 보이지 않는다
    private static string Visible(string line) => McpHelpers.VisibleControlChars(line);

    private static (string Text, bool Bom) Decode(byte[] bytes)
    {
        var bom = bytes.AsSpan().StartsWith(Bom);
        return (Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), bom);
    }

    // 줄 끝 글자를 따로 떼어 둔다. 단독 \r 은 줄의 글자로 남아 \r 로 보인다. 끝 줄바꿈이 없는 마지막 줄은 Eol = ""
    private static List<Line> Split(string s)
    {
        var list = new List<Line>();
        for (var i = 0; i < s.Length;)
        {
            var n = s.IndexOf('\n', i);
            if (n < 0) { list.Add(new Line(s[i..], "")); break; }
            var cr = n > i && s[n - 1] == '\r';
            list.Add(new Line(s[i..(cr ? n - 1 : n)], cr ? "\r\n" : "\n"));
            i = n + 1;
        }
        return list;
    }

    private static string EolName(string eol) => eol switch { "\r\n" => "CRLF", "\n" => "LF", _ => "없음" };

    /// <summary>파일의 줄 끝 종류: "LF" · "CRLF" · 섞이면 "CRLF 3줄, LF 2줄" (줄바꿈이 없으면 null)</summary>
    private static string? EolKinds(List<Line> lines)
    {
        int crlf = lines.Count(l => l.Eol == "\r\n"), lf = lines.Count(l => l.Eol == "\n");
        return crlf > 0 && lf > 0 ? $"CRLF {crlf}줄, LF {lf}줄" : crlf > 0 ? "CRLF" : lf > 0 ? "LF" : null;
    }

    /// <summary>글자로는 보이지 않는 바이트 변화: 줄 끝 형식 · 파일 끝 줄바꿈 · BOM</summary>
    private static List<string> FormatChanges(List<Line> a, List<Line> b, List<Hunk> hunks, bool oldBom, bool newBom)
    {
        var res = new List<string>();
        // 글자가 같은 줄(덩어리 밖)끼리 줄 끝이 달라진 수
        var moved = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int i = 0, j = 0;
        void Same(int until)
        {
            for (; i < until; i++, j++)
                if (a[i].Eol != b[j].Eol && a[i].Eol.Length > 0 && b[j].Eol.Length > 0)
                {
                    var key = $"{EolName(a[i].Eol)} → {EolName(b[j].Eol)}";
                    moved[key] = moved.GetValueOrDefault(key) + 1;
                }
        }
        foreach (var h in hunks) { Same(h.OldStart); i = h.OldStart + h.OldCount; j = h.NewStart + h.NewCount; }
        Same(a.Count);
        string? ka = EolKinds(a), kb = EolKinds(b);
        if (moved.Count > 0) res.Add($"⚠ 줄 끝이 바뀜: {string.Join(", ", moved.Select(m => $"{m.Key} (글자가 같은 줄 {m.Value}개)"))} — 전체: {ka} → {kb}");
        else if (ka != null && kb != null && ka != kb && (Kind(ka) != Kind(kb))) res.Add($"⚠ 줄 끝이 바뀜: {ka} → {kb}");
        bool na = a.Count == 0 || a[^1].Eol.Length > 0, nb = b.Count == 0 || b[^1].Eol.Length > 0;
        if (a.Count > 0 && b.Count > 0 && na != nb) res.Add($"⚠ 파일 끝 줄바꿈: {(na ? "있음 → 없음" : "없음 → 있음")}");
        if (oldBom != newBom) res.Add($"⚠ UTF-8 BOM: {(oldBom ? "있음 → 없음" : "없음 → 있음")}");
        return res;

        // 섞인 파일은 줄 수가 달라져도 같은 종류("섞임")로 본다
        static string Kind(string s) => s.Contains(',') ? "mixed" : s;
    }

    /// <summary>글자 기준으로 바뀐 덩어리 목록 (Myers O(ND)). 바뀐 줄이 MaxLines 를 넘을 만큼 다르면 나머지를 한 덩어리로 돌려준다</summary>
    private static List<Hunk> Compare(List<Line> a, List<Line> b)
    {
        var first = 0;
        while (first < a.Count && first < b.Count && a[first].Text == b[first].Text) first++;
        int oe = a.Count, ne = b.Count;
        while (oe > first && ne > first && a[oe - 1].Text == b[ne - 1].Text) { oe--; ne--; }
        int n = oe - first, m = ne - first;
        if (n == 0 && m == 0) return [];
        List<Hunk> whole = [new Hunk(first, n, first, m)];
        if (n == 0 || m == 0 || Math.Abs(n - m) > MaxLines) return whole;

        // 줄을 번호로 바꿔 비교를 빠르게
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int Id(string s) { if (!ids.TryGetValue(s, out var v)) ids[s] = v = ids.Count; return v; }
        var x = new int[n];
        var y = new int[m];
        for (var i = 0; i < n; i++) x[i] = Id(a[first + i].Text);
        for (var i = 0; i < m; i++) y[i] = Id(b[first + i].Text);

        var max = Math.Min(n + m, MaxLines);
        var v = new int[2 * max + 3];
        var off = max + 1;
        var trace = new List<int[]>();   // d 단계 시작 때의 v[-d..d]
        long steps = 0;
        for (var d = 0; d <= max; d++)
        {
            var snap = new int[2 * d + 3];
            Array.Copy(v, off - d - 1, snap, 0, snap.Length);
            trace.Add(snap);
            for (var k = -d; k <= d; k += 2)
            {
                var px = k == -d || (k != d && v[off + k - 1] < v[off + k + 1]) ? v[off + k + 1] : v[off + k - 1] + 1;
                var py = px - k;
                while (px < n && py < m && x[px] == y[py]) { px++; py++; steps++; }
                v[off + k] = px;
                if (px >= n && py >= m) return Backtrack(trace, n, m, first);
            }
            if (steps > MaxSteps) return whole;
        }
        return whole;
    }

    private static List<Hunk> Backtrack(List<int[]> trace, int n, int m, int first)
    {
        var delOld = new bool[n];
        var addNew = new bool[m];
        int px = n, py = m;
        for (var d = trace.Count - 1; d > 0; d--)
        {
            var snap = trace[d];   // 인덱스 0 = k -d-1
            var k = px - py;
            int At(int kk) => snap[kk + d + 1];
            var pk = k == -d || (k != d && At(k - 1) < At(k + 1)) ? k + 1 : k - 1;
            int qx = At(pk), qy = qx - pk;
            if (pk == k + 1) addNew[qy] = true; else delOld[qx] = true;
            px = qx; py = qy;
        }
        var hunks = new List<Hunk>();
        int i = 0, j = 0;
        while (i < n || j < m)
        {
            int si = i, sj = j;
            while (i < n && delOld[i] || j < m && addNew[j])
            {
                while (i < n && delOld[i]) i++;
                while (j < m && addNew[j]) j++;
            }
            if (i > si || j > sj) hunks.Add(new Hunk(first + si, i - si, first + sj, j - sj));
            else { i++; j++; }
        }
        return hunks;
    }

    /// <summary>줄 번호 범위 목록 "1, 31-40" (1부터, 앞 40곳)</summary>
    private static string Ranges(IEnumerable<(int Start, int Count)> src)
    {
        var all = src.Select(r => r.Count == 1 ? $"{r.Start + 1}" : $"{r.Start + 1}-{r.Start + r.Count}").ToList();
        return string.Join(", ", all.Take(40)) + (all.Count > 40 ? $" … 외 {all.Count - 40}곳" : "");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
