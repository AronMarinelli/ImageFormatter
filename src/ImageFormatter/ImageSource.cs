using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ImageFormatter;

/// <summary>Implementations must support concurrent opens. All visitors share the result for a path, in memory and in the cache,
/// so the original must not depend on who asks, such as on the host name or the user. Use a prefix for each group instead.</summary>
public interface IImageSource
{
    /// <summary>
    /// Returns null for a missing or refused original. The caller owns the result.
    /// The caller supplies a relative path decoded once and separated by /.
    /// It has no empty, dot or dot-dot segments, control characters, invalid Unicode,
    /// trailing dots or spaces, any of \ : * ? &lt; &gt; | or a double quote, or Windows device
    /// names (including with extensions). Requests for such names never reach a source.
    /// Never decode the path again. Enforce any additional storage limits and prevent
    /// resolution outside the source.
    /// </summary>
    public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken);

    /// <summary>Names the place that the originals come from, such as the address of a container, without secrets.
    /// Stored results are used again only while it stays the same, and applications with the same name and
    /// identity share them. Null (the default) limits them to this prefix in this installation of the application.</summary>
    public string? Identity => null;
}

/// <summary>Owns the readable stream, initially at byte zero. An unchanged original gets an ETag from LastModified and Length,
/// and none without LastModified. Without it, an image that cannot be processed is also tried again for every request.</summary>
public sealed class ImageOriginal(Stream content, long? length = null, DateTimeOffset? lastModified = null)
    : IDisposable, IAsyncDisposable
{
    public Stream Content { get; } = content ?? throw new ArgumentNullException(nameof(content));
    public long? Length { get; } = length;
    public DateTimeOffset? LastModified { get; } = lastModified;
    public void Dispose() => Content.Dispose();
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

internal sealed class FolderImageSource : IImageSource
{
    private readonly string _root;
    private readonly string _boundary;
    private static readonly System.Buffers.SearchValues<char> Forbidden = System.Buffers.SearchValues.Create("\\:<>\"|?*/");

    public string Identity => _boundary;

    /// <summary>One spelling for the names of a file that differ in case. Two names that may belong to different files stay different,
    /// because the picture of the one would be served for the other.</summary>
    internal static string Canonical(string path)
    {
        bool windows = OperatingSystem.IsWindows();
        // .NET joins characters that Windows keeps apart, such as the micro sign and the Greek letter. The rules of macOS are not
        // available, so only the letters that certainly follow them are joined there.
        return !windows && !OperatingSystem.IsMacOS() ? path : string.Create(path.Length, (path, windows), static (target, source) =>
        {
            for (int i = 0; i < target.Length; i++)
            {
                char c = source.path[i];
                target[i] = char.IsAscii(c) ? char.ToUpperInvariant(c) : source.windows ? (char)RtlUpcaseUnicodeChar(c) : c;
            }
        });
    }

    internal FolderImageSource(string folder)
    {
        if (!Directory.Exists(folder))
        {
            throw new ArgumentException($"The folder '{folder}' does not exist.", nameof(folder));
        }

        _root = Path.GetFullPath(folder);
        string resolved = _root;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            using SafeFileHandle root = OperatingSystem.IsWindows()
                ? OpenDirectory(_root, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0x02000000, IntPtr.Zero)
                : Inspect(_root);
            resolved = FinalPath(root) ?? throw new ArgumentException($"Cannot resolve the folder '{folder}'.", nameof(folder));
        }

        _boundary = Path.TrimEndingDirectorySeparator(resolved);
        if (!Path.EndsInDirectorySeparator(_boundary))
        {
            _boundary += Path.DirectorySeparatorChar;
        }
    }

    public ValueTask<ImageOriginal?> OpenAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Open(path, cancellationToken));
    }

    private ImageOriginal? Open(string path, CancellationToken cancellationToken)
    {
        string file = _root;
        try
        {
            foreach (string part in path.Split('/'))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ValidSegment(part))
                {
                    return null;
                }

                file = Path.Combine(file, part);
                if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()
                    && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }
            }

            FileStream? stream = OpenRegular(file);
            if (stream == null)
            {
                return null;
            }

            try
            {
                if (OperatingSystem.IsWindows() && (GetFileType(stream.SafeFileHandle) != 1 ||
                    FinalPath(stream.SafeFileHandle) is not { } final || !final.StartsWith(_boundary, StringComparison.Ordinal) ||
                    (path.Contains('~') && !IsRealName(file, path, final))))
                {
                    stream.Dispose();
                    return null;
                }

                return new ImageOriginal(stream, stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle));
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException
            or PathTooLongException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Windows also finds a file by a generated name such as PHOTOG~1.JPG. Its results would be missed on removal.</summary>
    private static bool IsRealName(string file, string path, string final)
    {
        char[] buffer = new char[32768];
        uint length = GetLongPathName(CacheVolume.Extended(file), buffer, (uint)buffer.Length);
        // This fails when the account may not list a folder above the file. The final path is known even then, but has followed links.
        ReadOnlySpan<char> name = length > 0 && length < buffer.Length ? buffer.AsSpan(0, (int)length) : final.AsSpan();
        return name.EndsWith("\\" + path.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
    }

    private FileStream? OpenRegular(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            // O_PATH pins the target without opening devices or waiting for a FIFO writer.
            using SafeFileHandle handle = Inspect(path);
            if (handle.IsInvalid || Stat(handle, [0], 0x1000, 1, out FileStatus status) != 0 ||
                (status.Mode & 0xF000) != 0x8000 || FinalPath(handle)?.StartsWith(_boundary, StringComparison.Ordinal) != true)
            {
                return null;
            }

            FileStream result = OpenStream(DescriptorPath(handle));
            GC.KeepAlive(handle);
            return result;
        }

        if (!File.Exists(path))
        {
            return null;
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            const int NonBlocking = 4;
            SafeFileHandle handle = new(OpenFile(NativePath(path), NonBlocking), true);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            try
            {
                var stream = new FileStream(handle, FileAccess.Read);
                if (stream.CanSeek)
                {
                    return stream;
                }

                stream.Dispose();
                return null;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        return OpenStream(path);
    }

    private static FileStream OpenStream(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string DescriptorPath(SafeFileHandle handle) => $"/proc/self/fd/{handle.DangerousGetHandle()}";

    private static byte[] NativePath(string path) => System.Text.Encoding.UTF8.GetBytes(path + "\0");

    private static SafeFileHandle Inspect(string path)
    {
        const int PathOnly = 0x200000;
        const int CloseOnExec = 0x80000;
        return new SafeFileHandle(OpenFile(NativePath(path), PathOnly | CloseOnExec), true);
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        if (handle.IsInvalid)
        {
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            string? path = new FileInfo(DescriptorPath(handle)).LinkTarget;
            GC.KeepAlive(handle);
            return path;
        }

        char[] buffer = new char[512];
        uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length && length <= 32768)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        }

        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : null;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(28)] internal ushort Mode;
    }

    [DllImport("libc", EntryPoint = "open", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int OpenFile(byte[] path, int flags);

    [DllImport("libc", EntryPoint = "statx", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Stat(SafeFileHandle handle, byte[] path, int flags, uint mask, out FileStatus status);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, [Out] char[] buffer, uint size, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetLongPathName(string path, [Out] char[] buffer, uint size);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort RtlUpcaseUnicodeChar(ushort character);

    private static bool ValidUnicode(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            if (System.Text.Rune.DecodeFromUtf16(text, out _, out int count) != System.Buffers.OperationStatus.Done)
            {
                return false;
            }

            text = text[count..];
        }

        return true;
    }

    internal static bool ValidSegment(string part)
    {
        if (part.Length == 0 || part[^1] is '.' or ' ' || part.AsSpan().ContainsAny(Forbidden)
            || part.Any(char.IsControl) || !ValidUnicode(part))
        {
            return false;
        }

        string stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is not ("CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" or "CLOCK$")
            && !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]));
    }
}
