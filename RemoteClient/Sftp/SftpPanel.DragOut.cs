using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

    private static string DragTempRoot => Path.Combine(Path.GetTempPath(), "Nubis", "sftp-drag");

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
        if (IsTransferBusy) { ShowBusyHint(); return; }

        CleanupDragTemp();
        var dir = Path.Combine(DragTempRoot, Guid.NewGuid().ToString("N")[..12]);
        var capturedGen = Volatile.Read(ref _sessionGen);
        var capturedAuthUser = _getAuth()?.User;
        var capturedRunAs = _runAs;
        var data = new SftpDragData(this, items, UniqueTargets(items.Select(i => (i.Name, i.IsDir)), dir), dir, capturedGen, capturedAuthUser, capturedRunAs);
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
    public static List<string> DragTargets(IEnumerable<string> remoteNames, string dir)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var name in remoteNames)
        {
            var safe = SafeLocalName(name);
            var candidate = safe;
            for (var i = 1; !used.Add(candidate); i++)
                candidate = $"{Path.GetFileNameWithoutExtension(safe)} ({i}){Path.GetExtension(safe)}";
            result.Add(Path.Combine(dir, candidate));
        }
        return result;
    }

    /// <summary>
    /// 놓는 순간 호출: 임시 폴더로 받는 동안 메시지를 돌려 진행률 표시·취소 버튼이 동작하게 한다.
    /// 성공하면 true (모든 대상 경로가 만들어짐).
    /// </summary>
    internal bool DownloadForDrag(List<SftpItem> items, List<string> targets, string dir,
        int capturedGen, string? capturedAuthUser, string? capturedRunAs)
    {
        if (IsTransferBusy || _closed) return false;
        if (!CanExecuteConfirmedAction(_closed, capturedGen, Volatile.Read(ref _sessionGen), capturedAuthUser, _getAuth()?.User, capturedRunAs, _runAs))
        {
            ShowStatus(L.T("세션이나 권한이 바뀌어 다운로드를 중단했습니다."), kind: ToastKind.Warning);
            return false;
        }
        try { EnsureProtectedTempRoot(dir); }
        catch (Exception ex) { ShowStatus(L.F("다운로드 실패: {0}", ex.Message), kind: ToastKind.Error); return false; }
        TrackTempDir(dir);
        var task = DownloadCoreAsync(items.Zip(targets, (i, t) => (i, t)).ToList(), dir, L.T("끌어다 놓은 위치"),
            capturedGen, capturedAuthUser, capturedRunAs);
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

    /// <summary>하루 지난 끌어내기 임시 폴더 정리 (다른 드라이브로 복사된 경우 남는다)</summary>
    private static void CleanupDragTemp()
    {
        try
        {
            if (!IsSafeTempTree(DragTempRoot)) return;
            foreach (var d in Directory.GetDirectories(DragTempRoot))
                if (IsSafeTempDir(d) && Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1))
                    ForceDeleteDir(d);
        }
        catch { }
    }

    internal static bool IsPrimaryMouseButtonPressed(System.Windows.Forms.MouseButtons buttons, bool swapped) =>
        (buttons & (swapped ? System.Windows.Forms.MouseButtons.Right : System.Windows.Forms.MouseButtons.Left)) != 0;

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
        private readonly int _capturedGen;
        private readonly string? _capturedAuthUser;
        private readonly string? _capturedRunAs;
        private readonly Dictionary<string, object> _extra = new(StringComparer.OrdinalIgnoreCase);
        private string[]? _result;
        private bool _done, _downloading;

        public SftpDragData(SftpPanel panel, List<SftpItem> items, List<string> targets, string dir,
            int capturedGen, string? capturedAuthUser, string? capturedRunAs)
        {
            _panel = panel; _items = items; _targets = targets; _dir = dir; _panelId = panel._panelId;
            _capturedGen = capturedGen; _capturedAuthUser = capturedAuthUser; _capturedRunAs = capturedRunAs;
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
            if (IsPrimaryMouseButtonPressed(System.Windows.Forms.Control.MouseButtons, System.Windows.SystemParameters.SwapButtons)) return _targets.ToArray();
            _downloading = true;
            try
            {
                // 받지 않고 건너뛴 항목(특수 파일 등)은 경로가 없다 — 실제로 만들어진 것만 넘긴다
                _result = panel.DownloadForDrag(_items, _targets, _dir, _capturedGen, _capturedAuthUser, _capturedRunAs)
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
        List<(string, string, long)> files, List<string> dirs, List<string> skipped, CancellationToken ct, SftpFileAttributes? known = null, int depth = 0, bool allowRootSymlink = true) =>
        PlanCore(
            dir => c.ListDirectory(dir).Select(f => new PlanEntry(f.Name, f.FullName, f.IsSymbolicLink, f.IsDirectory, f.IsSocket, f.IsNamedPipe, f.IsCharacterDevice, f.IsBlockDevice, f.Attributes)),
            c.GetAttributes,
            remote, isDir, local, files, dirs, skipped, ct, known, depth,
            lstatAttributes: SftpRaw.LStatSupported ? path => path.StartsWith('/') ? TryLStatAttributes(c, path) : null : null,
            allowRootSymlink: allowRootSymlink);

    internal static void PlanCore(
        Func<string, IEnumerable<PlanEntry>> listDirectory,
        Func<string, SftpFileAttributes> getAttributes,
        string remote, bool isDir, string local,
        List<(string, string, long)> files, List<string> dirs, List<string> skipped,
        CancellationToken ct, SftpFileAttributes? known = null, int depth = 0,
        Func<string, SftpFileAttributes?>? lstatAttributes = null,
        string? canon = null,
        bool allowRootSymlink = true)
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
        var checkDirIdentity = (depth > 0 || !allowRootSymlink) && lstatAttributes != null && remote.StartsWith('/');
        if (checkDirIdentity)
        {
            var cur = lstatAttributes!(remote);
            if (cur is not { IsSymbolicLink: false, IsDirectory: true })
            {
                skipped.Add(remote);
                return;
            }
        }
        dirs.Add(local);
        var entries = listDirectory(remote).Where(f => f.Name is not "." and not "..").ToList();
        if (checkDirIdentity)
        {
            var afterList = lstatAttributes!(remote);
            if (afterList is not { IsSymbolicLink: false, IsDirectory: true })
                throw new SftpRaw.TreeChangedException(L.F("폴더 목록을 읽는 사이 폴더가 바뀌어(없어짐 · 링크로 바뀜) 중단했습니다: {0}", remote.Replace('\n', ' ').Replace('\r', ' ')), remote);
        }
        var validated = new List<(PlanEntry Entry, string ChildRemote)>(entries.Count);
        var expectedParent = canon;
        foreach (var f in entries)
        {
            var childRemote = SftpRaw.ChildPath(remote, f.Name);
            if (!string.IsNullOrEmpty(f.FullName))
            {
                if (expectedParent != null)
                {
                    if (!SftpRaw.ListingEntryMatches(expectedParent, f.FullName, f.Name))
                        throw new SftpRaw.TreeChangedException(L.F("폴더 목록이 요청한 폴더가 아닌 곳의 것이라 중단했습니다: {0}", remote.Replace('\n', ' ').Replace('\r', ' ')), remote);
                }
                else
                {
                    var normalizedRemote = SftpRaw.NormalizeCanon(remote);
                    if (SftpRaw.ListingEntryMatches(normalizedRemote, f.FullName, f.Name))
                    {
                        expectedParent = normalizedRemote;
                    }
                    else
                    {
                        var cut = f.FullName.LastIndexOf('/');
                        var entryParent = cut <= 0 ? "/" : f.FullName[..cut];
                        if (!SftpRaw.ListingEntryMatches(entryParent, f.FullName, f.Name))
                            throw new SftpRaw.TreeChangedException(L.F("폴더 목록이 요청한 폴더가 아닌 곳의 것이라 중단했습니다: {0}", remote.Replace('\n', ' ').Replace('\r', ' ')), remote);
                        expectedParent = entryParent;
                    }
                }
            }
            validated.Add((f, childRemote));
        }
        var linkAttrs = new ConcurrentDictionary<string, SftpFileAttributes>(StringComparer.Ordinal);
        var symlinks = validated.Where(v => v.Entry.IsSymbolicLink).Select(v => v.ChildRemote).Distinct(StringComparer.Ordinal).ToList();
        if (symlinks.Count > 1)
        {
            Parallel.ForEach(symlinks, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, path =>
            {
                try { linkAttrs[path] = getAttributes(path); } catch { /* 끊긴 링크 */ }
            });
        }
        var children = new List<(string Name, string Remote, bool IsDir, SftpFileAttributes? Attr)>(validated.Count);
        foreach (var (f, childRemote) in validated)
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsSymbolicLink)
            {
                SftpFileAttributes? target = null;
                if (symlinks.Count > 1)
                    linkAttrs.TryGetValue(childRemote, out target);
                else
                    try { target = getAttributes(childRemote); } catch { /* 끊긴 링크 */ }
                if (target is { IsSymbolicLink: false, IsDirectory: false } &&
                    !IsSpecialFile(target.IsSocket, target.IsNamedPipe, target.IsCharacterDevice, target.IsBlockDevice))
                    children.Add((f.Name, childRemote, false, target));
                else skipped.Add(childRemote);
            }
            else if (f.IsDirectory) children.Add((f.Name, childRemote, true, null));
            // 소켓·FIFO·장치 파일로 "명시된" 것만 건너뛴다 — 권한 비트(파일 종류)를 안 보내는 서버에서는
            // IsRegularFile·IsDirectory 가 모두 거짓이라, 일반 파일까지 건너뛰지 않게 나머지는 파일로 받는다
            else if (IsSpecialFile(f.IsSocket, f.IsNamedPipe, f.IsCharacterDevice, f.IsBlockDevice)) skipped.Add(childRemote);
            else children.Add((f.Name, childRemote, false, f.Attributes));
        }
        var targets = UniqueTargets(children.Select(ch => (ch.Name, ch.IsDir)), local);
        for (var i = 0; i < children.Count; i++)
            PlanCore(listDirectory, getAttributes, children[i].Remote, children[i].IsDir, targets[i], files, dirs, skipped, ct,
                known: children[i].Attr, depth: depth + 1, lstatAttributes: lstatAttributes,
                canon: expectedParent == null ? null : Combine(expectedParent, children[i].Name));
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
        const int maxAttempts = 10_000;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var (name, isDir) in items)
        {
            var safe = SafeLocalName(name);
            var stem = isDir ? safe : Path.GetFileNameWithoutExtension(safe);
            var ext = isDir ? "" : Path.GetExtension(safe);
            var candidate = safe;
            var i = 0;
            while (used.Contains(candidate) || (exists != null && exists(Path.Combine(dir, candidate))))
            {
                if (++i > maxAttempts)
                    throw new IOException(L.T("겹치지 않는 다운로드 파일 이름을 만들지 못했습니다."));
                candidate = $"{stem} ({i}){ext}";
            }
            used.Add(candidate);
            result.Add(Path.Combine(dir, candidate));
        }
        return result;
    }

    /// <summary>
    /// 원격 이름을 Windows 파일 이름으로: 경로 구분자·예약 문자(\ / : * ? " &lt; &gt; |)·제어 문자를 _ 로,
    /// "." / ".." 와 끝의 점·공백 제거, 예약 장치 이름(CON, NUL 등) 회피. 콜론은 NTFS 대체 스트림이 되는 것을 막기 위해 치환.
    /// 보이지 않는 서식·양방향 제어 문자(RLO 등)도 _ 로 바꾼다 (이모지 시퀀스 안의 ZWJ 는 유지).
    /// </summary>
    public static string SafeLocalName(string name)
    {
        const int maxLen = 230;
        var chars = new char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            chars[i] = ch < 32 || ch is >= '\x7f' and <= '\x9f' || "\\/:*?\"<>|".Contains(ch) || McpHelpers.IsInvisibleFormatChar(name, i)
                ? '_'
                : ch;
        }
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

    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorInvalidName = 123;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    /// <summary>로컬 경로에 파일·폴더 또는 끊긴 심볼릭 링크/정션이 이미 있는지 (없음이 확실할 때만 false)</summary>
    internal static bool LocalEntryExists(string path)
    {
        try
        {
            var win32 = McpHelpers.ToExtendedPathForWin32(Path.GetFullPath(path));
            if (GetFileAttributesW(win32) != InvalidFileAttributes)
                return true;
            var err = Marshal.GetLastWin32Error();
            return err is not (ErrorFileNotFound or ErrorPathNotFound or ErrorInvalidName);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>같은 이름이 이미 있으면 "이름 (1).확장자" 형태로 (기존 로컬 파일 덮어쓰기 방지)</summary>
    public static string UniquePath(string path, bool isDir)
    {
        const int maxAttempts = 10_000;
        if (!LocalEntryExists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = isDir ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var ext = isDir ? "" : Path.GetExtension(path);
        for (var i = 1; i <= maxAttempts; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!LocalEntryExists(candidate)) return candidate;
        }
        throw new IOException(L.T("겹치지 않는 다운로드 파일 이름을 만들지 못했습니다."));
    }
}
