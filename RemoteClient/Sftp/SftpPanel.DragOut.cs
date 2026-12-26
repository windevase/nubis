using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace Nubis;

public partial class SftpPanel
{
    // ===================== 탐색기로 끌어내기 (drag-out) =====================
    // 끄는 동안에는 받지 않고, 마우스를 놓아 대상이 파일을 요청하는 순간(GetData) 임시 폴더로 받아 그 경로를 넘긴다.
    // 탐색기는 같은 드라이브면 임시 폴더에서 옮기고, 다른 드라이브면 복사한다.

    private readonly string _panelId = Guid.NewGuid().ToString("N");
    private Point? _dragStart;
    private SftpItem? _pressedItem;
    private bool _deferSelect;

    private void OnListMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        _deferSelect = false;
        _pressedItem = (e.OriginalSource as FrameworkElement)?.DataContext as SftpItem;
        if (_pressedItem == null || e.ClickCount != 1) return;
        _dragStart = e.GetPosition(FileList);
        // 여러 개 선택한 상태에서 선택된 항목을 눌러 끌기 시작하면 선택이 풀리지 않게, 선택 변경은 버튼을 뗄 때로 미룬다
        if (FileList.SelectedItems.Contains(_pressedItem) && FileList.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            _deferSelect = true;
            e.Handled = true;
        }
    }

    private void OnListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_deferSelect && _pressedItem != null)
        {
            FileList.SelectedItems.Clear();
            FileList.SelectedItem = _pressedItem;
        }
        _deferSelect = false;
        _dragStart = null;
    }

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(FileList) - start;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragStart = null;
        _deferSelect = false;
        var items = Selected();
        if (items.Count == 0 || _cwd.Length == 0) return;
        if (_busy) { ShowBusyHint(); return; }

        _ = Task.Run(CleanupDragTemp);   // 남은 폴더가 크면 지우는 데 오래 걸린다 — 끌기 시작이 멈추지 않게 (새 폴더는 방금 만든 이름이라 겹치지 않는다)
        var dir = Path.Combine(DragTempRoot, Guid.NewGuid().ToString("N")[..12]);
        var data = new SftpDragData(this, items, UniqueTargets(items.Select(i => (i.Name, i.IsDir)), dir), dir);
        try { DragDrop.DoDragDrop(FileList, data, DragDropEffects.Copy | DragDropEffects.Move); }
        catch (System.Runtime.InteropServices.COMException) { }
        // 탐색기 등 놓은 쪽이 COM IDataObject 를 끌기가 끝난 뒤에도 붙잡고 있을 수 있다 — 패널·항목 목록을 끊어 패널(탭)이 그 때문에 남지 않게
        finally { data.Detach(); }
        if (Directory.Exists(dir))
        {
            if (_closed) DeleteTempDirs([dir]);
            else TrackTempDir(dir);   // 다른 드라이브로 복사돼 남은 임시 파일은 패널이 닫힐 때 지운다
        }
    }

    /// <summary>끌어낼 항목들의 임시 폴더 안 로컬 경로 (Windows 이름으로 바꾼 뒤 겹치면 "이름 (1).확장자")</summary>
    public static List<string> DragTargets(IEnumerable<string> remoteNames, string dir) =>
        UniqueTargets(remoteNames.Select(n => (n, false)), dir);

    /// <summary>
    /// 놓는 순간 호출: 임시 폴더로 받는 동안 메시지를 돌려 진행률 표시·취소 버튼이 동작하게 한다.
    /// 성공하면 true (모든 대상 경로가 만들어짐).
    /// </summary>
    internal bool DownloadForDrag(List<SftpItem> items, List<string> targets, string dir)
    {
        if (_busy || _closed) return false;
        try { EnsureProtectedTempRoot(dir); }
        catch (Exception ex) { ShowStatus(L.F("다운로드 실패: {0}", ex.Message), kind: ToastKind.Error); return false; }
        TrackTempDir(dir);
        var task = DownloadCoreAsync(items.Zip(targets, (i, t) => (i, t)).ToList(), dir, L.T("끌어다 놓은 위치"));
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => Dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        if (!task.IsCompleted)
        {
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            return false;
        }
        return task.Result != null;
    }

    /// <summary>
    /// 지연 렌더링 데이터 개체. 끄는 동안(마우스 버튼이 눌린 동안)은 받을 예정 경로만 돌려주고
    /// (탐색기가 같은 드라이브인지 판단할 때 경로만 본다), 버튼을 놓은 뒤 요청이 오면 그때 실제로 받는다.
    /// </summary>
    private sealed class SftpDragData : IDataObject
    {
        /// <summary>끌어낸 패널 식별 (같은 패널에 다시 놓기 방지)</summary>
        public const string SourceFormat = "Nubis.SftpDragSource";

        private SftpPanel? _panel;
        private List<SftpItem> _items;
        private readonly List<string> _targets;
        private readonly string _dir;
        private readonly string _panelId;
        private readonly Dictionary<string, object> _extra = new(StringComparer.OrdinalIgnoreCase);
        private string[]? _result;
        private bool _done, _downloading;

        public SftpDragData(SftpPanel panel, List<SftpItem> items, List<string> targets, string dir)
        {
            _panel = panel; _items = items; _targets = targets; _dir = dir; _panelId = panel._panelId;
        }

        /// <summary>끌기가 끝남 — 이후 요청에는 받은 결과(없으면 null)만 돌려주고, 패널·항목 참조와 놓은 쪽이 써 넣은 값은 놓는다</summary>
        public void Detach()
        {
            if (_downloading) return;   // 받는 중(중첩 메시지 루프 안) — Files() 가 끝나면 _done
            _done = true;
            _panel = null;
            _items = [];
            _extra.Clear();
        }

        private static bool Is(string format, string name) => string.Equals(format, name, StringComparison.OrdinalIgnoreCase);

        private string[]? Files()
        {
            if (_done || _panel is not { } panel) return _result;
            if (_downloading) return null;
            if ((System.Windows.Forms.Control.MouseButtons & System.Windows.Forms.MouseButtons.Left) != 0) return _targets.ToArray();
            _downloading = true;
            try
            {
                // 받지 않고 건너뛴 항목(특수 파일 등)은 경로가 없다 — 실제로 만들어진 것만 넘긴다
                _result = panel.DownloadForDrag(_items, _targets, _dir)
                    ? _targets.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray() : null;
                if (_result is { Length: 0 }) _result = null;
            }
            finally { _downloading = false; _done = true; }
            return _result;
        }

        public object? GetData(string format, bool autoConvert)
        {
            if (Is(format, DataFormats.FileDrop)) return Files();
            if (Is(format, SourceFormat)) return _panelId;
            return _extra.TryGetValue(format, out var v) ? v : null;
        }
        public object? GetData(string format) => GetData(format, true);
        public object? GetData(Type format) => GetData(format.FullName ?? "", true);

        public bool GetDataPresent(string format, bool autoConvert) =>
            (Is(format, DataFormats.FileDrop) && !(_done && _result == null)) || Is(format, SourceFormat) || _extra.ContainsKey(format);
        public bool GetDataPresent(string format) => GetDataPresent(format, true);
        public bool GetDataPresent(Type format) => GetDataPresent(format.FullName ?? "", true);

        public string[] GetFormats(bool autoConvert) => new[] { DataFormats.FileDrop, SourceFormat }.Concat(_extra.Keys).ToArray();
        public string[] GetFormats() => GetFormats(true);

        // 탐색기가 "Preferred DropEffect" 등을 써 넣는다
        public void SetData(string format, object data, bool autoConvert) => _extra[format] = data;
        public void SetData(string format, object data) => _extra[format] = data;
        public void SetData(Type format, object data) => _extra[format.FullName ?? format.Name] = data;
        public void SetData(object data) => _extra[data.GetType().FullName ?? "object"] = data;
    }

    /// <summary>
    /// 받을 파일·폴더 목록 만들기. 폴더 안에서는:
    /// - 폴더를 가리키는 링크는 따라가지 않고 건너뛴다 (순환 링크로 끝없이 받지 않게), 끊긴 링크·소켓·FIFO·장치 파일도 건너뜀 → skipped
    /// - 파일을 가리키는 링크는 가리키는 파일의 내용을 받는다
    /// - Windows 이름으로 바꾼 뒤 겹치는 이름(대소문자만 다름·a:b 와 a_b)은 "이름 (1)" 로 — 서로 덮어쓰지 않게
    /// </summary>
    internal const int MaxPlanDepth = 256;

    internal sealed record PlanEntry(
        string Name,
        string FullName,
        bool IsSymbolicLink,
        bool IsDirectory,
        bool IsSocket,
        bool IsNamedPipe,
        bool IsCharacterDevice,
        bool IsBlockDevice,
        SftpFileAttributes? Attributes);

    private static void Plan(SftpClient c, string remote, bool isDir, string local,
        List<(string, string, long)> files, List<string> dirs, List<string> skipped, List<(string Path, string Reason)> unreadable, CancellationToken ct, SftpFileAttributes? known = null) =>
        PlanCore(
            dir => ListForPlan(c, dir, ct).Select(f => new PlanEntry(f.Name, f.FullName, f.IsSymbolicLink, f.IsDirectory, f.IsSocket, f.IsNamedPipe, f.IsCharacterDevice, f.IsBlockDevice, f.Attributes)),
            c.GetAttributes,
            remote, isDir, local, files, dirs, skipped, ct, known, unreadable: unreadable);

    /// <summary>
    /// 이 항목 하나만의 오류인가 (권한 없음 · 없음 · 서버의 일반 실패) — 여러 개를 받을 때 그것만 건너뛰고 계속한다.
    /// 연결 끊김 · 시간 초과 · 이 PC 의 디스크 오류는 아니다 (전체를 멈춘다)
    /// </summary>
    internal static bool IsRemoteItemError(Exception ex) => ex is
        Renci.SshNet.Common.SftpPermissionDeniedException or Renci.SshNet.Common.SftpPathNotFoundException or
        Renci.SshNet.Common.SftpException { StatusCode: Renci.SshNet.Sftp.StatusCode.Failure };

    /// <summary>받지 못한 항목 안내 — 개수와 앞 몇 개의 경로 (없으면 null)</summary>
    internal static string? UnreadableNote(IReadOnlyCollection<(string Path, string Reason)> unreadable) =>
        unreadable.Count == 0 ? null
        : L.F("(읽을 수 없는 {0}개는 받지 못함: {1})", unreadable.Count, string.Join(", ", unreadable.Take(3).Select(u => u.Path)) + (unreadable.Count > 3 ? " ..." : ""));

    internal static void PlanCore(
        Func<string, IEnumerable<PlanEntry>> listDirectory,
        Func<string, SftpFileAttributes> getAttributes,
        string remote, bool isDir, string local,
        List<(string, string, long)> files, List<string> dirs, List<string> skipped,
        CancellationToken ct, SftpFileAttributes? known = null, int depth = 0, List<(string Path, string Reason)>? unreadable = null)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxPlanDepth)
            throw new IOException(L.F("폴더 깊이가 최대 한도({0})를 넘어 중단했습니다: {1}", MaxPlanDepth, remote));
        if (!isDir)
        {
            // 직접 고른 항목도 장치·FIFO·소켓이면 받지 않는다 — /dev/zero·/dev/urandom 은 끝없이, FIFO 는 멈춘다
            // (known: 부르는 쪽이 병렬로 미리 읽거나 목록에서 이미 받은 속성)
            var a = known ?? getAttributes(remote);
            // 목록을 읽은 뒤 폴더로 바뀐 경우도 받지 않는다 (파일로 받으려다 전체 다운로드가 실패하지 않게)
            if (a.IsDirectory || IsSpecialFile(a.IsSocket, a.IsNamedPipe, a.IsCharacterDevice, a.IsBlockDevice)) { skipped.Add(remote); return; }
            files.Add((remote, local, a.Size));
            return;
        }
        List<PlanEntry> entries;
        try { entries = listDirectory(remote).Where(f => f.Name is not "." and not "..").ToList(); }
        catch (Exception ex) when (unreadable != null && IsRemoteItemError(ex))
        {
            unreadable.Add((remote, ex.Message));   // 열 수 없는 폴더 하나 때문에 전체가 실패하지 않게 — 빈 폴더도 만들지 않는다
            return;
        }
        dirs.Add(local);
        var linkAttrs = new ConcurrentDictionary<string, SftpFileAttributes>(StringComparer.Ordinal);
        var linkErrors = new ConcurrentDictionary<string, Exception>(StringComparer.Ordinal);
        var symlinks = entries.Where(f => f.IsSymbolicLink).Select(f => f.FullName).Distinct(StringComparer.Ordinal).ToList();
        if (symlinks.Count > 1)
        {
            Parallel.ForEach(symlinks, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, path =>
            {
                try { linkAttrs[path] = getAttributes(path); } catch (Exception ex) { linkErrors[path] = ex; }
            });
        }
        var children = new List<(string Name, string Remote, bool IsDir, SftpFileAttributes? Attr)>(entries.Count);
        foreach (var f in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsSymbolicLink)
            {
                SftpFileAttributes? target = null;
                if (symlinks.Count > 1)
                    linkAttrs.TryGetValue(f.FullName, out target);
                else
                    try { target = getAttributes(f.FullName); } catch (Exception ex) { linkErrors[f.FullName] = ex; }
                if (target == null && linkErrors.TryGetValue(f.FullName, out var error))
                {
                    // 권한이 없어 못 본 링크는 끊긴 링크와 달리 "받지 못함"으로 알린다. 그 밖(없음·순환)은 끊긴 링크로 건너뛴다
                    if (unreadable != null && error is Renci.SshNet.Common.SftpPermissionDeniedException) { unreadable.Add((f.FullName, error.Message)); continue; }
                    // 연결이 끊겨 못 본 것을 끊긴 링크로 세면 빠진 파일이 있는데도 완료로 끝난다
                    if (error is Renci.SshNet.Common.SshConnectionException or Renci.SshNet.Common.SshOperationTimeoutException)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                }
                if (target is { IsSymbolicLink: false, IsDirectory: false } &&
                    !IsSpecialFile(target.IsSocket, target.IsNamedPipe, target.IsCharacterDevice, target.IsBlockDevice))
                    children.Add((f.Name, f.FullName, false, target));
                else skipped.Add(f.FullName);
            }
            else if (f.IsDirectory) children.Add((f.Name, f.FullName, true, null));
            // 소켓·FIFO·장치 파일로 "명시된" 것만 건너뛴다 — 권한 비트(파일 종류)를 안 보내는 서버에서는
            // IsRegularFile·IsDirectory 가 모두 거짓이라, 일반 파일까지 건너뛰지 않게 나머지는 파일로 받는다
            else if (IsSpecialFile(f.IsSocket, f.IsNamedPipe, f.IsCharacterDevice, f.IsBlockDevice)) skipped.Add(f.FullName);
            else children.Add((f.Name, f.FullName, false, f.Attributes));
        }
        var targets = UniqueTargets(children.Select(ch => (ch.Name, ch.IsDir)), local);
        for (var i = 0; i < children.Count; i++)
            PlanCore(listDirectory, getAttributes, children[i].Remote, children[i].IsDir, targets[i], files, dirs, skipped, ct, known: children[i].Attr, depth: depth + 1, unreadable: unreadable);
    }

    /// <summary>받지 않을 특수 파일인가 — 서버가 소켓·FIFO·문자/블록 장치로 명시한 것만 (종류를 모르면 일반 파일로 본다)</summary>
    public static bool IsSpecialFile(bool isSocket, bool isNamedPipe, bool isCharacterDevice, bool isBlockDevice) =>
        isSocket || isNamedPipe || isCharacterDevice || isBlockDevice;

    /// <summary>
    /// 한 폴더에 받을 항목들의 로컬 경로. Windows 이름으로 바꾼 뒤 서로 겹치거나(대소문자만 다른 이름·a:b 와 a_b)
    /// exists 가 참인(이미 있는) 경로와 겹치면 "이름 (1).확장자" (폴더는 "이름 (1)")
    /// </summary>
    public static List<string> UniqueTargets(IEnumerable<(string Name, bool IsDir)> items, string dir, Func<string, bool>? exists = null)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 이름(대소문자 무시)별로 다음에 볼 번호 — 겹칠 때마다 1부터 다시 찾으면 대소문자만 다른 이름이 많은 폴더에서 제곱 시간이 걸린다
        var next = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var (name, isDir) in items)
        {
            var safe = SafeLocalName(name);
            var stem = isDir ? safe : Path.GetFileNameWithoutExtension(safe);
            var ext = isDir ? "" : Path.GetExtension(safe);
            var candidate = safe;
            if (used.Contains(candidate) || (exists != null && exists(Path.Combine(dir, candidate))))
            {
                var key = stem + "/" + ext;   // "/" 는 Windows 이름에 없다
                var i = next.GetValueOrDefault(key, 1);
                do candidate = $"{stem} ({i++}){ext}";
                while (used.Contains(candidate) || (exists != null && exists(Path.Combine(dir, candidate))));
                next[key] = i;
            }
            used.Add(candidate);
            result.Add(Path.Combine(dir, candidate));
        }
        return result;
    }

    /// <summary>
    /// 원격 이름을 Windows 파일 이름으로: 경로 구분자·예약 문자(\ / : * ? " &lt; &gt; |)·제어 문자를 _ 로,
    /// 보이지 않거나 표시 순서를 뒤집는 문자(U+202E 등 — "a&lt;RLO&gt;fdp.exe" 가 탐색기에서 "aexe.pdf" 로 보임)도 _ 로,
    /// "." / ".." 와 끝의 점·공백 제거, 예약 장치 이름(CON, NUL 등) 회피. 콜론은 NTFS 대체 스트림이 되는 것을 막기 위해 치환.
    /// </summary>
    public static string SafeLocalName(string name)
    {
        const int maxLen = 230;
        var chars = name.Select((ch, i) => ch < 32 || "\\/:*?\"<>|".Contains(ch) || McpHelpers.IsInvisibleFormatChar(name, i) ? '_' : ch).ToArray();
        var s = new string(chars).TrimEnd('.', ' ');
        if (s.Length > maxLen)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length > 0 && ext.Length < maxLen - 1)
                s = s[..(maxLen - ext.Length)].TrimEnd('.', ' ') + ext;
            else
                s = s[..maxLen].TrimEnd('.', ' ');
        }
        if (s.Length == 0 || s is "." or "..") s = "_";
        var stem = s.Split('.')[0].ToUpperInvariant();
        var isComOrLpt = stem.Length == 4 &&
                         (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                         (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00B9' or '\u00B2' or '\u00B3');
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || isComOrLpt)
            s = "_" + s;
        return s;
    }

    /// <summary>같은 이름이 이미 있으면 "이름 (1).확장자" 형태로 (기존 로컬 파일 덮어쓰기 방지)</summary>
    public static string UniquePath(string path, bool isDir)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = isDir ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var ext = isDir ? "" : Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
