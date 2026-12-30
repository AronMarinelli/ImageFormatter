using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ImageFormatter;

internal static class CacheVolume
{
    internal static long AllocationUnit(string path)
    {
        try
        {
            return Probe(path);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or OverflowException)
        {
            return 4096;
        }
    }

    internal static long FreeBytes(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }

        // DriveInfo accepts drive letters only, and a network folder has none.
        return GetDiskFreeSpaceEx(Extended(Path.TrimEndingDirectorySeparator(path)) + "\\", out ulong free, IntPtr.Zero, IntPtr.Zero)
            ? (long)Math.Min(free, long.MaxValue)
            : throw new IOException("Cannot read the free space of Cache.Folder.", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal static uint UserId() => geteuid();

    /// <summary>Null when the folder does not exist or the system does not tell.</summary>
    internal static uint? Owner(string path)
    {
        const int CurrentDirectory = -100;
        const int NoFollow = 0x100;
        const uint Owner = 8;
        return Stat(CurrentDirectory, System.Text.Encoding.UTF8.GetBytes(path + "\0"), NoFollow, Owner, out var status) == 0
            && (status.Mask & Owner) != 0 ? status.Owner : null;
    }

    /// <summary>Functions of Windows refuse a path of 260 characters or more without this prefix, unless the computer is set up for it.</summary>
    internal static string Extended(string path) => path.Length < 240 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC" + path[1..] : @"\\?\" + path;

    private static long Probe(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (GetDiskFreeSpace(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!) + "\\",
                out uint sectors, out uint bytes, out _, out _) && sectors != 0 && bytes != 0)
            {
                return checked((long)sectors * bytes);
            }
        }
        else if (OperatingSystem.IsLinux() && StatVfs(System.Text.Encoding.UTF8.GetBytes(path + "\0"), out VolumeInfo info) == 0 && info.FragmentSize > 0)
        {
            return checked((long)info.FragmentSize);
        }

        return 4096;
    }

    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct VolumeInfo
    {
        internal nuint BlockSize;
        internal nuint FragmentSize;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetDiskFreeSpace(string folder, out uint sectors, out uint bytes,
        out uint free, out uint total);

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetDiskFreeSpaceEx(string folder, out ulong available, IntPtr total, IntPtr free);

    [DllImport("libc", EntryPoint = "statvfs", ExactSpelling = true, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int StatVfs(byte[] folder, out VolumeInfo info);

    [DllImport("libc", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern uint geteuid();

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(20)] internal uint Owner;
    }

    [DllImport("libc", EntryPoint = "statx", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Stat(int folder, byte[] path, int flags, uint mask, out FileStatus status);
}
