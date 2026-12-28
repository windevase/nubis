using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;

namespace Nubis;

/// <summary>
/// MCP SFTP 쓰기 도구(sftp_mkdir · sftp_rename · sftp_delete · sftp_write · sftp_upload 덮어쓰기)의 UI 와 무관한 판단 (테스트 대상).
/// 돌려주는 사유 문구는 Claude 가 읽는 MCP 결과라 번역하지 않는다 (이름 검사만 패널과 같은 ValidateRemoteName 문구)
/// </summary>
public static class McpSftpRules
{
    /// <summary>
    /// 쓰기 도구에 쓸 원격 경로 검사·정리. 절대 경로만 받는다 (상대 경로는 서버 작업 폴더 기준이라 의도와 다른 곳을 가리킬 수 있음).
    /// 빈 조각("//")과 끝의 "/" 는 정리하고, "." · ".." 조각과 제어 문자는 거부한다 (".." 로 다른 폴더를 가리키지 않게 — 정리하지 않고 거부).
    /// 안 되면 사유, 되면 null (normalized 에 정리한 경로)
    /// </summary>
    public static string? ValidateRemotePath(string? path, out string normalized)
    {
        normalized = "";
        var p = RawPath.Trim(path ?? "");   // CollectPaths(받기 · 삭제 목록)와 같은 이름을 가리키게
        if (p.Length == 0) return "경로가 필요합니다.";
        if (HasBadChars(p)) return "경로에 제어 문자(줄바꿈 등)나 보이지 않는 문자(양방향 제어 등)가 있습니다.";
        if (!p.StartsWith('/')) return $"절대 경로('/' 로 시작)를 쓰세요: {p}";
        var parts = new List<string>();
        foreach (var seg in p.Split('/'))
        {
            if (seg.Length == 0) continue;
            if (seg is "." or "..") return $"경로에 '.' · '..' 은 쓸 수 없습니다: {p}";
            parts.Add(seg);
        }
        normalized = "/" + string.Join("/", parts);
        return null;
    }

    /// <summary>
    /// 새로 만들 · 바꿀 이름 하나 검사 — SFTP 패널의 새 폴더 · 이름 변경과 같은 규칙 (SftpPanel.ValidateRemoteName) 에 더해,
    /// 승인 창에서 다르게 보일 수 있는 C1 제어 문자 · 줄 구분자 · 양방향 제어 같은 보이지 않는 문자도 거부한다
    /// </summary>
    public static string? ValidateName(string name) =>
        SftpPanel.ValidateRemoteName(name) ?? (HasBadChars(name) ? "이름에 제어 문자나 보이지 않는 문자(양방향 제어 등)는 쓸 수 없습니다." : null);

    /// <summary>제어 문자(C0 · DEL · C1) 또는 보이지 않는 서식 문자(줄 · 문단 구분자, 양방향 제어 등)가 있는가</summary>
    public static bool HasBadChars(string s) =>
        s.Any(ch => ch < 32 || ch is >= '\x7f' and <= '\x9f') || McpHelpers.HasInvisibleChars(s);

    /// <summary>"/" 와 최상위 시스템 폴더 — 지우거나 이름을 바꾸지 않는다 (Claude 의 실수 하나로 서버가 망가지지 않게)</summary>
    private static readonly HashSet<string> ProtectedTop = new(StringComparer.Ordinal)
    {
        "bin", "boot", "dev", "etc", "home", "lib", "lib32", "lib64", "libx32", "media", "mnt", "opt", "proc", "root",
        "run", "sbin", "snap", "srv", "sys", "tmp", "usr", "var",
    };

    /// <summary>삭제 · 이름 변경 대상으로 막는 경로인가 (정리된 절대 경로 기준) — 막으면 사유</summary>
    public static string? ProtectedPathReason(string normalized)
    {
        if (normalized == "/") return "루트(/)는 지우거나 이름을 바꿀 수 없습니다.";
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && ProtectedTop.Contains(parts[0])) return $"시스템 최상위 폴더는 지우거나 이름을 바꿀 수 없습니다: {normalized}";
        return null;
    }

    /// <summary>
    /// path 를 지우거나 이름을 바꾸면 홈 폴더(home)가 함께 사라지는가 — 홈 자체이거나 홈을 품은 상위 폴더 (예: 홈 /data/u 에 /data).
    /// 둘 다 정리된 절대 경로 기준, 끝의 '/' 는 무시. home 을 모르면(빈 값) false
    /// </summary>
    public static bool ContainsHome(string path, string? home)
    {
        var h = (home ?? "").TrimEnd('/');
        if (h.Length == 0 || !home!.StartsWith('/')) return false;
        var p = path.TrimEnd('/');
        return p.Length == 0 || h == p || h.StartsWith(p + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// 덮어쓸 대상의 링크 판단 (sftp_write · sftp_upload overwrite). 링크에 쓰면 링크가 가리키는 다른 파일(폴더 밖 /etc 등)이 바뀐다 → 거부.
    /// isLink: LSTAT 으로 본 값 (null = 확인할 수 없음 — 있으면 안전하게 거부). 없는 경로(exists=false)는 새로 만들므로 괜찮다
    /// </summary>
    public static string? LinkOverwriteRefusal(string path, bool exists, bool? isLink)
    {
        if (!exists) return null;
        if (isLink == true) return $"대상이 심볼릭 링크라 쓰지 않았습니다 (링크가 가리키는 다른 파일이 바뀌는 것을 막기 위함): {path} — 실제 파일 경로를 지정하세요.";
        if (isLink == null) return $"대상이 심볼릭 링크인지 확인할 수 없어 덮어쓰지 않았습니다: {path}";
        return null;
    }

    /// <summary>
    /// 덮어쓰는 도중(승인 뒤 · 쓰기 직전 재확인) 대상이 링크로 바뀐 것을 알게 됐다 — MCP 결과 · 감사 로그용 한국어 원문 (원격 경로 기준, 번역 · 로컬 경로 없음).
    /// SftpPanel.UploadOneAsync(rawReplace) 가 던진다
    /// </summary>
    public static string LinkChangedMessage(string remotePath) =>
        $"원격 대상이 링크로 바뀌어 덮어쓰지 않았습니다 (링크가 가리키는 다른 파일이 바뀌는 것을 막기 위함): {McpHelpers.VisibleControlChars(remotePath)}";

    /// <summary>링크를 그대로 다루는 SftpRaw(LSTAT · posix-rename)를 쓸 수 없어 덮어쓰지 않았다 — RenameFile 로 대신하지 않는다 (MCP 결과용 한국어 원문)</summary>
    public static string RawReplaceUnavailableMessage(string remotePath) =>
        $"이 SSH.NET 버전에서는 링크를 건드리지 않고 파일을 교체할 수 없어(LSTAT · posix-rename 없음) 덮어쓰지 않았습니다: {McpHelpers.VisibleControlChars(remotePath)}";

    /// <summary>
    /// sftp_write 충돌 확인 (SFTP 패널 편집의 저장 충돌 확인과 같은 기준: 수정 시각 · 크기).
    /// 있는 파일을 덮어쓰려면 expected 수정 시각 · 크기를 둘 다 줘야 한다 (sftp_read 결과의 mtime_utc · size) — 읽은 뒤 바뀌었으면 거부.
    /// createOnly 면 없는 파일만 만든다. 수정 시각은 초 단위로 비교 (SFTP v3 는 초 단위).
    /// showActual=false 면 지금 수정 시각 · 크기를 사유에 넣지 않는다 (승인 전 sudo 권한으로 본 값이 Claude 에게 새지 않게)
    /// </summary>
    public static string? WriteConflict(bool exists, DateTime? actualMtimeUtc, long? actualSize,
        DateTime? expectedMtimeUtc, long? expectedSize, bool createOnly, bool showActual = true)
    {
        if (!exists)
        {
            if (expectedMtimeUtc != null || expectedSize != null)
                return "읽은 뒤 파일이 없어졌습니다 (삭제 · 이름 변경됨). 새로 만들려면 expected_* 없이 create=true 로 다시 요청하세요.";
            return createOnly ? null : "파일이 없습니다. 새로 만들려면 create=true 를 주세요.";
        }
        if (createOnly) return "이미 있는 파일입니다 (create=true 는 새 파일만). 덮어쓰려면 sftp_read 로 읽고 expected_mtime_utc · expected_size 를 주세요.";
        if (expectedMtimeUtc == null || expectedSize == null)
            return "있는 파일을 덮어쓰려면 expected_mtime_utc 와 expected_size 가 필요합니다 (sftp_read 결과의 값 — 읽은 뒤 바뀌었는지 확인).";
        if (actualSize != expectedSize || actualMtimeUtc is not { } a || Seconds(a) != Seconds(expectedMtimeUtc.Value))
            return "읽은 뒤 서버 파일이 바뀌었습니다" + (showActual ? $" (지금: mtime_utc={FormatMtime(actualMtimeUtc)}, size={actualSize})" : "") + ". " +
                   "다시 sftp_read 로 읽고 바뀐 내용을 반영해 요청하세요.";
        return null;
    }

    private static long Seconds(DateTime t) => (t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t).Ticks / TimeSpan.TicksPerSecond;

    /// <summary>sftp_read · sftp_write 결과에 넣는 수정 시각 형식 (UTC, 초 단위) — 그대로 expected_mtime_utc 로 받는다</summary>
    public static string FormatMtime(DateTime? utc) =>
        utc is { } t ? DateTime.SpecifyKind(t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ") : "-";

    /// <summary>expected_mtime_utc 인자 해석 (ISO 8601, 시간대가 없으면 UTC). 잘못된 값은 null</summary>
    public static DateTime? ParseMtime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return DateTime.TryParse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;
    }

    /// <summary>삭제 승인 창의 항목 수 문구 — 세다가 한도에 걸렸으면 "N개 이상"</summary>
    public static string CountText(int files, int dirs, int links, bool capped) =>
        $"파일 {files}개 · 폴더 {dirs}개 · 링크 {links}개{(capped ? " 이상 (너무 많아 세다 멈춤)" : "")}";

    // ---------------- 여러 항목 (sftp_download paths · sftp_delete paths · sftp_upload local_paths) ----------------

    /// <summary>한 번에 다룰 수 있는 최대 항목 수 (paths · local_paths) — 승인 창에 목록을 다 보일 수 있게</summary>
    public const int MaxMultiPaths = 100;

    /// <summary>
    /// 단일 인자(single)와 목록 인자(many) 중 하나만 받아 목록으로. 둘 다 · 둘 다 없음 · 빈 항목 · 너무 많음은 사유를 돌려준다.
    /// 앞뒤 공백(RawPath.Trim)은 지우고, 글자가 같은 항목(대소문자 구분은 ignoreCase)은 하나로 합친다 (순서 유지)
    /// </summary>
    public static string? CollectPaths(string singleName, string? single, string manyName, IReadOnlyList<string>? many, bool ignoreCase, out List<string> paths)
    {
        paths = new List<string>();
        var hasSingle = !string.IsNullOrWhiteSpace(single);
        if (hasSingle && many != null) return $"{singleName} 와 {manyName} 중 하나만 주세요.";
        if (!hasSingle && (many == null || many.Count == 0)) return $"{singleName} 또는 {manyName} 가 필요합니다.";
        var src = hasSingle ? new[] { single! } : many!;
        if (src.Count > MaxMultiPaths) return $"{manyName} 는 한 번에 {MaxMultiPaths}개까지입니다 ({src.Count}개).";
        var seen = new HashSet<string>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var raw in src)
        {
            var p = RawPath.Trim(raw ?? "");
            if (p.Length == 0) return $"{manyName} 에 빈 항목이 있습니다.";
            if (HasBadChars(p)) return $"경로에 제어 문자(줄바꿈 등)나 보이지 않는 문자(양방향 제어 등)가 있습니다: {McpHelpers.VisibleControlChars(p)}";
            if (seen.Add(p)) paths.Add(p);
        }
        return null;
    }

    /// <summary>
    /// 정리된 원격 절대 경로 목록에서 하나가 다른 것을 품는가 (/a 와 /a/b) — 삭제 목록에서 거부한다
    /// (앞 항목을 지우며 뒤 항목이 함께 지워져 승인 창의 수와 결과가 어긋나지 않게). 겹치면 사유
    /// </summary>
    public static string? NestedRemotePaths(IReadOnlyList<string> normalized)
    {
        for (var i = 0; i < normalized.Count; i++)
            for (var j = 0; j < normalized.Count; j++)
            {
                if (i == j) continue;
                var parent = normalized[i].TrimEnd('/');
                if (normalized[j] == normalized[i] || normalized[j].StartsWith(parent + "/", StringComparison.Ordinal))
                    return $"목록의 경로가 서로 겹칩니다: {normalized[i]} 안에 {normalized[j]} — 바깥 경로만 주세요.";
            }
        return null;
    }

    /// <summary>
    /// 올릴 로컬 경로를 열면 접속하게 될 네트워크 경로: UNC 로 적은 것, 또는 네트워크로 가는 로컬 링크 · 정션 아래. 이 PC 의 파일이면 null. 접속하지 않는다.
    /// 링크가 어디로 가는지 알 수 없으면 장치 경로(\\?\…)를 돌려준다 — 부른 쪽은 거부한다
    /// </summary>
    internal static string? UploadNetworkTarget(string local)
    {
        var unc = McpImport.IsUncLike(local);
        try
        {
            if (!unc && !Path.IsPathFullyQualified(local)) return null;
            var full = RawPath.Full(local);
            return unc ? full : NetworkLinkGuard.TargetOrUnknown(full);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return unc ? local : null; }   // 열 수도 없는 글자
    }

    /// <summary>local 이 사용자가 승인하지 않은 네트워크로 이어지면 거부 사유, 아니면 null. approved 는 승인된 <see cref="UploadNetworkTarget"/> 의 값 — 확인한 뒤 링크로 바뀐 것도 열기 전에 막는다</summary>
    internal static string? UnapprovedNetworkReason(string local, IReadOnlyCollection<string> approved) =>
        UploadNetworkTarget(local) is { } network && !approved.Any(a => ImportPathGuard.IsSameOrUnder(network, a))
            ? $"승인받지 않은 네트워크 경로로 이어져 중단했습니다: {McpHelpers.OneLine(local)} → {McpHelpers.OneLine(network)}" : null;

    /// <summary>승인된 업로드의 로컬 파일을 연다 — 처음이든 다시 열 때든 sftp_upload 는 이것으로만 연다. 승인하지 않은 네트워크로 바뀌었으면 접속하기 전에 거부</summary>
    internal static System.IO.FileStream OpenApprovedUpload(string localFile, IReadOnlyCollection<string> approvedNetworks)
    {
        if (UnapprovedNetworkReason(localFile, approvedNetworks) is { } moved) throw new McpToolException(moved);
        try { return McpHelpers.OpenUploadFile(localFile, AppPaths.DataDir, AppPaths.RootDir); }
        catch (InvalidOperationException ex) { throw new McpToolException($"{ex.Message} — {localFile}"); }
    }

    /// <summary>
    /// 올릴 로컬 항목이 원격 폴더 안에서 가질 이름 — 정리하지 않은 "C:\a\.." 는 ".." 가 되어 원격 지정 폴더 밖에 쓰이므로
    /// 전체 경로로 정리한 뒤 마지막 이름을 쓰고, 드라이브 루트·빈 이름·"."·".."·구분자가 남으면 null (올리지 않음)
    /// </summary>
    public static string? UploadTopName(string local)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(RawPath.Long(local)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var name = Path.GetFileName(full);
        return string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(new[] { '/', '\\' }) >= 0 ? null : name;
    }

    /// <summary>
    /// 올릴 로컬 경로 목록 검사 (전체 경로, Windows 라 대소문자 무시): 한 항목이 다른 항목 안에 있거나,
    /// 원격 폴더에서 같은 이름(마지막 이름)이 되는 항목이 둘 이상이면 사유 (같은 원격 경로에 두 번 쓰지 않게)
    /// </summary>
    public static string? LocalPathListProblem(IReadOnlyList<string> fullPaths)
    {
        static string Norm(string p) => p.TrimEnd('\\', '/');
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < fullPaths.Count; i++)
        {
            var a = Norm(fullPaths[i]);
            var name = System.IO.Path.GetFileName(a);
            if (name.Length == 0) return $"드라이브 루트는 올릴 수 없습니다: {fullPaths[i]}";
            if (names.TryGetValue(name, out var other)) return $"원격 폴더에서 이름이 겹칩니다: {other} 와 {fullPaths[i]} (이름 {name})";
            names[name] = fullPaths[i];
            for (var j = 0; j < fullPaths.Count; j++)
            {
                if (i == j) continue;
                var b = Norm(fullPaths[j]);
                if (b.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase))
                    return $"목록의 경로가 서로 겹칩니다: {fullPaths[i]} 안에 {fullPaths[j]} — 바깥 경로만 주세요.";
            }
        }
        return null;
    }

    /// <summary>sftp_upload 의 같은 이름 처리: overwrite = 덮어씀, skip = 건너뜀, fail = 하나라도 있으면 아무것도 올리지 않음. 폴더는 어느 경우든 병합</summary>
    public static readonly string[] UploadConflictModes = { "overwrite", "skip", "fail" };

    /// <summary>
    /// on_conflict 와 예전 인자 overwrite 를 하나로. 둘 다 없으면 fail, overwrite=true 만 있으면 overwrite.
    /// 둘이 어긋나면(overwrite=true 인데 on_conflict=skip 등) 사유를 돌려준다
    /// </summary>
    public static string? ResolveConflictMode(string? onConflict, bool? overwrite, out string mode)
    {
        mode = "fail";
        var oc = (onConflict ?? "").Trim().ToLowerInvariant();
        if (oc.Length == 0) { mode = overwrite == true ? "overwrite" : "fail"; return null; }
        if (!UploadConflictModes.Contains(oc)) return $"on_conflict 는 {string.Join(" / ", UploadConflictModes)} 중 하나여야 합니다.";
        if (overwrite == true && oc != "overwrite") return $"overwrite=true 와 on_conflict={oc} 가 어긋납니다. on_conflict 하나만 주세요.";
        if (overwrite == false && oc == "overwrite") return "overwrite=false 와 on_conflict=overwrite 가 어긋납니다. on_conflict 하나만 주세요.";
        mode = oc;
        return null;
    }

    public enum UploadAction { Create, Merge, Overwrite, Skip, Conflict, Refuse }

    /// <summary>
    /// 올릴 항목 하나를 원격의 지금 상태(LSTAT)와 비교해 할 일을 정한다 — SFTP 패널 업로드의 같은 이름 덮어쓰기 / 건너뛰기, 폴더 병합과 같은 기준.
    /// 단 심볼릭 링크에는 쓰지 않는다 (폴더 링크 안에 넣거나 파일 링크를 덮어쓰면 링크가 가리키는 다른 곳이 바뀜):
    /// skip 이면 건너뛰고, 아니면 거부(Refuse — 아무것도 올리기 전에 멈춤). fail 에서 같은 이름 파일은 Conflict
    /// </summary>
    public static (UploadAction Action, string? Reason) UploadDecision(string mode, bool wantDir, bool exists, bool isLink, bool isDir, bool isRegular)
    {
        var skip = mode == "skip";
        if (!exists) return (UploadAction.Create, null);
        if (wantDir)
        {
            if (isLink) return skip ? (UploadAction.Skip, "폴더 자리에 심볼릭 링크") : (UploadAction.Refuse, "폴더를 올릴 자리에 심볼릭 링크가 있어 올리지 않았습니다 (링크를 따라 다른 곳에 쓰지 않게)");
            if (isDir) return (UploadAction.Merge, null);
            return skip ? (UploadAction.Skip, "폴더 자리에 파일") : (UploadAction.Refuse, "폴더를 올릴 자리에 같은 이름의 파일이 있습니다");
        }
        if (isLink)
            return skip ? (UploadAction.Skip, "심볼릭 링크") : mode == "fail" ? (UploadAction.Conflict, "심볼릭 링크")
                : (UploadAction.Refuse, "대상이 심볼릭 링크라 덮어쓰지 않았습니다 (링크가 가리키는 다른 파일이 바뀌는 것을 막기 위함)");
        if (isDir) return skip ? (UploadAction.Skip, "같은 이름의 폴더") : (UploadAction.Refuse, "파일을 올릴 자리에 같은 이름의 폴더가 있습니다");
        if (!isRegular) return skip ? (UploadAction.Skip, "일반 파일이 아님") : (UploadAction.Refuse, "같은 이름의 특수 파일(장치·FIFO·소켓 등)이 있습니다");
        return mode switch
        {
            "overwrite" => (UploadAction.Overwrite, null),
            "skip" => (UploadAction.Skip, "같은 이름의 파일"),
            _ => (UploadAction.Conflict, "같은 이름의 파일"),
        };
    }

    /// <summary>
    /// sftp_panel_navigate 가 승인을 받아야 하는가 — sftp_list 와 같은 기준 (패널 목록은 화면 캡처로 읽을 수 있음):
    /// 읽기 전용 자동 승인이 꺼져 있거나, 패널이 sudo 로 다른 사용자 권한이거나, 비밀이 든 경로면 승인
    /// </summary>
    public static bool PanelNavigateNeedsApproval(bool autoApproveReadOnly, bool elevated, bool sensitive) =>
        !autoApproveReadOnly || elevated || sensitive;

    /// <summary>목록 문구: 앞 max 개만 한 줄씩 (들여쓰기), 넘으면 "… 외 N개"</summary>
    public static string ListText(IReadOnlyCollection<string> items, int max = 20, string indent = "  ")
    {
        var sb = new StringBuilder();
        foreach (var x in items.Take(max)) sb.Append('\n').Append(indent).Append(x);
        if (items.Count > max) sb.Append('\n').Append(indent).Append($"… 외 {items.Count - max}개");
        return sb.ToString();
    }

    /// <summary>sudo 탭의 승인 전 확인 실패 문구 — 어떤 이유로 실패해도 같다 (있는지·종류·수정 시각으로 root 전용 경로 정보가 새지 않게)</summary>
    public const string ElevatedInspectFailure = "경로를 확인할 수 없습니다 (이 탭은 sudo 권한이라 승인 전에는 자세한 이유를 알려 주지 않습니다). 경로와 인자를 확인하세요.";

    /// <summary>승인 전 확인 실패 사유 — sudo(elevated) 탭이면 하나의 문구로 뭉치고, 아니면 정확한 사유 그대로</summary>
    public static string PreApprovalFailure(bool elevated, string exact) => elevated ? ElevatedInspectFailure : exact;

    /// <summary>
    /// 스트림을 limit 바이트까지만 읽는다. limit 를 넘으면(= limit + 1 바이트째가 있으면) null — 더 읽지 않는다.
    /// 목록의 크기를 믿고 CopyTo 하면 읽는 동안 자라는 파일이나 끝없는 파일을 통째로 메모리에 올린다
    /// </summary>
    public static byte[]? ReadAtMost(Stream s, int limit)
    {
        var ms = new MemoryStream();
        var buf = new byte[Math.Min(81920, limit + 1)];
        while (true)
        {
            var room = (int)Math.Min(buf.Length, (long)limit + 1 - ms.Length);
            if (room <= 0) return null;
            var n = s.Read(buf, 0, room);
            if (n <= 0) return ms.ToArray();
            ms.Write(buf, 0, n);
            if (ms.Length > limit) return null;
        }
    }

    /// <summary>
    /// 서버가 푼 실제 경로(realpath)가 요청 경로와 다르고 비밀 경로면, 그 실제 경로를 보여 주는 승인을 한 번 더 받아야 하는가 (sftp_list, 이미 승인받은 sftp_read).
    /// 요청 경로를 이미 승인받았어도(요청 경로가 비밀이라 물음) 링크 너머의 실제 경로는 사용자가 못 본 것이다. 끝의 '/' 차이는 무시
    /// </summary>
    public static bool NeedsRealPathApproval(string requested, string? real)
    {
        if (string.IsNullOrEmpty(real)) return false;
        var a = requested.TrimEnd('/');
        var b = real.TrimEnd('/');
        return a != b && (McpHelpers.IsSensitiveRemotePath(real) || LooksLikeNetworkPath(real));
    }

    /// <summary>
    /// 네트워크 공유(//서버/공유 · \\서버\공유)나 장치 경로(\??\… · /??/UNC/…)로 풀릴 수 있는 원격 경로인가. 대상이 Windows OpenSSH 서버면 경로를 묻기만 해도
    /// 그 서버가 로그인 계정으로 공유에 접속할 수 있다(NTLM). 리눅스에서는 '/' 하나로 쓰면 되고, 역슬래시로 시작하는 이름은 사실상 없다
    /// </summary>
    public static bool LooksLikeNetworkPath(string path)
    {
        var p = path.TrimStart();
        if (p.StartsWith('\\') || p.Length >= 2 && p[0] == '/' && p[1] is '/' or '\\') return true;
        // Windows 는 / 를 \ 로 바꿔 여니 /??/UNC/서버/공유 도 \??\UNC\… 다. . · .. 를 정리한 뒤에 맨 앞에 올 수 있어 어느 조각이든 본다 (이름이 ?? 인 폴더는 없다시피 하다)
        return p.Split('/', '\\') is var parts && Array.IndexOf(parts, "??") is >= 0 and var at && at < parts.Length - 1;
    }

    /// <summary>
    /// sftp_read 를 승인 없이(읽기 전용 자동 승인) 읽어도 되는 파일인가 — run_command 의 cat 과 같은 허용 위치 규칙
    /// (ReadOnlyCommands.ReadAllowedLinux: /var/log · 로그 모양 이름 · 지정된 /proc · /sys · /etc 파일)에 더해 비밀 경로 거부 목록도 통과해야 한다.
    /// 거부 목록만 쓰지 않는다 (/opt/app/config.yml · /etc/mysql/debian.cnf 처럼 비밀번호가 든 앱 설정을 다 적을 수 없음)
    /// </summary>
    public static bool ReadAutoApprovable(string path) =>
        path is not ("-" or "/dev/null") && !LooksLikeNetworkPath(path) && ReadOnlyCommands.ReadAllowedLinux(path, null) && !McpHelpers.IsSensitiveRemotePath(path);

    /// <summary>허용 위치의 시스템 파일이 배포판에서 흔히 가리키는 실제 파일 (/etc/os-release → /usr/lib/os-release, RHEL 9 의 /etc/nsswitch.conf → /etc/authselect/nsswitch.conf, /proc/net → /proc/PID/net 등) — 실제 경로 판단에만 쓴다</summary>
    private static readonly System.Text.RegularExpressions.Regex SystemLinkTargetRx = new(
        @"^(?:/usr/lib/(?:[a-z][a-z0-9-]*-release|issue|issue\.net)|/etc/authselect/nsswitch\.conf|/run/systemd/resolve/(?:stub-)?resolv\.conf|/run/(?:resolvconf|NetworkManager)/resolv\.conf|/proc/[0-9]+/(?:mounts|net/(?:dev|tcp6?|udp6?|route|arp|sockstat|bonding/[^/]+)))\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// sftp_read: 요청 경로를 확인한 뒤 서버가 푼 실제 경로를 보고 승인을 (더) 받아야 하는가.
    /// 자동 승인으로 온 요청(asked=false)은 실제 경로도 허용 위치여야 한다 (/var/log/x.log → /opt/app/config.yml, 실제 경로를 모르면 물음).
    /// 이미 사용자가 승인한 요청(asked=true)은 실제 경로가 비밀 경로일 때만 다시 묻는다
    /// </summary>
    public static bool ReadNeedsRealPathApproval(string requested, string? real, bool asked)
    {
        if (asked) return NeedsRealPathApproval(requested, real);
        return string.IsNullOrEmpty(real) || !ReadAutoApprovable(real) && !SystemLinkTargetRx.IsMatch(real);
    }

    /// <summary>한 번에 읽는 원격 목록의 최대 항목 수 (sftp_list · 폴더 받기) — 끝없이 이어지는 목록에서 메모리가 고갈되지 않게</summary>
    public const int MaxListItems = 20000;

    /// <summary>sftp_list 머리줄의 개수 문구: 앞 500개만 보일 때 · 한도에서 읽기를 멈췄을 때</summary>
    public static string ListCountText(int count, bool more, int shown = 500) =>
        more ? $"{count}개 이상 (너무 많아 {count}개까지만 읽고 멈춤, 그중 {shown}개만 표시 — 정렬은 읽은 것만 기준)"
             : $"{count}개{(count > shown ? $" (앞 {shown}개)" : "")}";

    /// <summary>
    /// 파일 하나 받기 (sftp_download): 새로 만들어 fill 로 채우고, 끝나면 "인터넷에서 받음" 표시를 남긴다 — SFTP 패널로 받은 파일과 같이
    /// Office 보호된 보기 · SmartScreen 이 적용되게. 도중에 실패해 일부만 남은 파일에도 표시한다. 받은 바이트 수를 돌려준다
    /// </summary>
    internal static long ReceiveFile(string local, Action<Stream> fill)
    {
        var fs = File.Create(local);
        try
        {
            using (fs)
            {
                fill(fs);
                return fs.Length;
            }
        }
        finally { SftpPanel.MarkFromInternet(local); }
    }

    /// <summary>sftp_upload: 로컬 폴더를 훑으며 건너뛴 항목(정션·심볼릭 링크 폴더·열 수 없는 항목) 안내 — 없으면 빈 문자열</summary>
    public static string LocalSkipText(int skipped) =>
        skipped <= 0 ? "" : $"정션·심볼릭 링크 폴더·파일이나 열 수 없는 항목 {skipped}개는 건너뜀 (링크는 따라가지 않음)";

    /// <summary>서버가 '/' 가 든 이름을 돌려줘 중단 — MCP 결과·감사 로그용 한국어 원문 (이름은 한 줄로 — 서버가 다른 줄을 꾸미지 못하게). SftpRaw 의 예외 문구는 패널용(번역됨)이라 쓰지 않는다</summary>
    public static string UnsafeNameMessage(string name) => $"서버가 '/' 가 든 이름을 돌려줘 중단했습니다: {McpHelpers.OneLine(name)}";

    /// <summary>폴더 삭제 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜 · 목록이 다른 곳의 것) 중단 — MCP 결과·감사 로그용 한국어 원문</summary>
    public static string TreeChangedMessage(string path) =>
        $"지우는 도중 폴더가 바뀌어(없어짐 · 링크로 바뀜 · 목록이 다른 폴더의 것) 중단했습니다: {McpHelpers.OneLine(path)} — 이미 지운 항목은 되돌릴 수 없으니 상태를 다시 확인하세요.";
}
