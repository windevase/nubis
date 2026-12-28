using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Nubis;

/// <summary>
/// 심볼릭 링크 · 정션이 <b>실제로</b> 가리키는 곳을 링크를 따라가지 않고 읽는다. .NET 의 LinkTarget 을 쓰지 않는 이유:
/// 심볼릭 링크에서는 보여 주기용 이름(PrintName)을 돌려주는데, Windows 가 따라가는 것은 다른 칸(SubstituteName)이라 둘을 다르게 만들 수 있고,
/// 앞의 \??\ 를 떼어 장치 경로(GLOBALROOT\Device\Mup\서버\…)가 상대 경로처럼 보인다
/// </summary>
internal static class ReparsePoint
{
    private const uint SymbolicLink = 0xA000000C, MountPoint = 0xA0000003;

    /// <summary>링크면 대상: 절대 대상은 \??\ 로 시작하고, 상대 대상은 적힌 그대로. 링크가 아니면(OneDrive 파일 등) null. 링크이거나 링크일 수 있는데 읽을 수 없으면 <see cref="Unknown"/></summary>
    /// <param name="path">그대로 열리는 경로 (<see cref="RawPath.Exact"/>) — 끝의 점 · 공백을 떼면 옆의 다른 항목을 본다</param>
    internal static string? TargetOf(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return null;
            var native = RawPath.Native(path);
            using var h = CreateFileW(native, 0x80 /* FILE_READ_ATTRIBUTES */, 7 /* 읽기·쓰기·삭제 공유 */, IntPtr.Zero, 3 /* OPEN_EXISTING */,
                0x02000000 | 0x00200000 /* 폴더도 열기 · 링크 자체 열기 */, IntPtr.Zero);
            var data = new byte[16 * 1024];   // 재분석 데이터의 최대 크기
            if (!h.IsInvalid && DeviceIoControl(h, 0x000900A8 /* FSCTL_GET_REPARSE_POINT */, IntPtr.Zero, 0, data, data.Length, out var read, IntPtr.Zero))
                return Parse(data.AsSpan(0, read));
            // 권한으로 읽기를 막아 둔 링크도 Windows 는 따라간다 — 링크가 아닌 것만 null
            return TagOf(native) is not (null or SymbolicLink or MountPoint) ? null : Unknown(path);
        }
        // 깨진 데이터 · 링크인지조차 볼 수 없게 막아 둔 것 (그래도 Windows 는 따라간다)
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or UnauthorizedAccessException) { return Unknown(path); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>어디로 가는지 알 수 없는 링크 — 로컬이 아닌 경로로 다뤄 열지 않게 한다</summary>
    internal static string Unknown(string path) => @"\??\GLOBALROOT\??\" + (path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path);

    /// <summary>REPARSE_DATA_BUFFER → 대상. 링크가 아니면 null, 깨졌으면 ArgumentOutOfRangeException</summary>
    internal static string? Parse(ReadOnlySpan<byte> data)
    {
        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (tag is not (SymbolicLink or MountPoint)) return null;
        var names = data[(tag == SymbolicLink ? 20 : 16)..];
        // 글자를 그대로 옮긴다: Encoding.Unicode 는 짝 없는 대리 글자(NTFS 는 이름에 허용한다)를 U+FFFD 로 바꿔, 그 이름의 링크가 없는 것으로 보인다
        var target = MemoryMarshal.Cast<byte, char>(names.Slice(BinaryPrimitives.ReadUInt16LittleEndian(data[8..]), BinaryPrimitives.ReadUInt16LittleEndian(data[10..]))).ToString();
        if (tag == SymbolicLink && (BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) & 1) != 0) return target;
        // 절대 대상은 NT 경로다: \??\C:\… . \Device\… 처럼 \??\ 를 거치지 않는 것은 GLOBALROOT 로 적은 것과 같다
        return target.StartsWith(@"\??\", StringComparison.Ordinal) ? target : @"\??\GLOBALROOT\" + target.TrimStart('\\');
    }

    internal static bool IsSymlink(string path) => TagOf(RawPath.Native(path)) == SymbolicLink;

    /// <summary>볼륨 이름(\\?\Volume{…}\)이 연결된 곳: 드라이브 문자가 있으면 그것, 없으면 마운트 지점 폴더. 없으면 null. 이 PC 의 마운트 관리자에만 묻는다</summary>
    internal static string? VolumeRoot(string volume)
    {
        var names = new char[1024];
        if (!GetVolumePathNamesForVolumeNameW(volume, names, names.Length, out var size))
        {
            if (size <= names.Length) return null;
            names = new char[size];
            if (!GetVolumePathNamesForVolumeNameW(volume, names, names.Length, out _)) return null;
        }
        string? best = null;
        foreach (var name in new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (best == null || name.Length < best.Length) best = name;
        return best;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] names, int length, out int needed);

    private static uint? TagOf(string path)
    {
        using var h = FindFirstFileW(path, out var found);
        return h.IsInvalid ? null : found.Reserved0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern FindHandle FindFirstFileW(string name, out FindData data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);

    private sealed class FindHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes, Created1, Created2, Accessed1, Accessed2, Written1, Written2, SizeHigh, SizeLow, Reserved0, Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }
}
