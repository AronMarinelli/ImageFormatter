using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ImageFormatter;

internal sealed record CacheKey
{
    internal string Application { get; }
    internal string Original { get; }
    internal string Result { get; }

    private CacheKey(string application, string original, string result)
    {
        Application = application;
        Original = original;
        Result = result;
    }

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static CacheKey Create(string application, string path, string requestKey)
    {
        string original = Hash(application + path);
        return new(application, original, Hash(original + requestKey));
    }
}

internal readonly record struct CacheTime(DateTimeOffset Now, TimeSpan SinceRollback)
{
    internal TimeSpan Age(DateTimeOffset created) => created > Now ? SinceRollback : Now - created;
}

/// <summary>A verified result, in memory up to LargeSize and otherwise as an open file at the first byte of the picture.
/// The file stays readable after its removal from the cache.</summary>
internal sealed class CacheEntry(ImageFileFormat format, string hash, long length, byte[]? bytes, FileStream? file) : IDisposable
{
    /// <summary>A visitor can take minutes to receive a picture. A larger one waits on disk and not in memory.</summary>
    internal const int LargeSize = 1 << 18;
    private const int ContentHash = 32 + 8 + 1 + 4;
    private const int HeaderHash = ContentHash + 32;
    internal const int HeaderSize = HeaderHash + 32;

    internal ImageFileFormat Format { get; } = format;
    internal string Hash { get; } = hash;
    internal long Length { get; } = length;
    internal byte[]? Bytes { get; } = bytes;
    internal FileStream? File { get; } = file;

    public void Dispose() => File?.Dispose();

    internal static byte[] Header(CacheKey key, DateTimeOffset now, ImageFileFormat format, ReadOnlySpan<byte> content)
    {
        byte[] header = new byte[HeaderSize];
        Convert.FromHexString(key.Result).CopyTo(header, 0);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), now.UtcTicks);
        header[40] = (byte)format;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(41), content.Length);
        SHA256.HashData(content, header.AsSpan(ContentHash));
        SHA256.HashData(header.AsSpan(0, HeaderHash), header.AsSpan(HeaderHash));
        return header;
    }

    internal static DateTimeOffset Created(Stream file)
    {
        Span<byte> ticks = stackalloc byte[8];
        file.Position = 32;
        file.ReadExactly(ticks);
        return new DateTimeOffset(BinaryPrimitives.ReadInt64LittleEndian(ticks), TimeSpan.Zero);
    }

    /// <summary>The caller keeps the file, unless the result holds it.</summary>
    internal static CacheEntry? Read(FileStream file, CacheKey key, CacheTime time,
        ImageCacheOptions options, CancellationToken token)
    {
        long size = file.Length - HeaderSize;
        if (size <= 0 || size > Array.MaxLength)
        {
            throw new InvalidDataException();
        }

        if (file.Length > options.MaxSizeBytes / 10)
        {
            return null;
        }

        byte[] header = new byte[HeaderSize];
        file.ReadExactly(header);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(header.AsSpan(0, HeaderHash), hash);
        var format = (ImageFileFormat)header[40];
        if (!hash.SequenceEqual(header.AsSpan(HeaderHash)) || !Enum.IsDefined(format)
            || !header.AsSpan(0, 32).SequenceEqual(Convert.FromHexString(key.Result))
            || BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(41)) != size)
        {
            throw new InvalidDataException();
        }

        DateTimeOffset created = new(BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32)), TimeSpan.Zero);
        if (options.MaxAge is { } limit && time.Age(created) > limit)
        {
            return null;
        }

        byte[]? bytes = size <= LargeSize ? new byte[size] : null;
        if (bytes != null)
        {
            file.ReadExactly(bytes);
            SHA256.HashData(bytes, hash);
        }
        else
        {
            byte[] buffer = new byte[65536];
            using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long left = size; left != 0;)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, left);
                file.ReadExactly(buffer, 0, count);
                content.AppendData(buffer, 0, count);
                left -= count;
            }
            content.GetHashAndReset(hash);
            file.Position = HeaderSize;
        }
        if (!hash.SequenceEqual(header.AsSpan(ContentHash, 32)))
        {
            throw new InvalidDataException();
        }

        try
        {
            System.IO.File.SetLastWriteTimeUtc(file.SafeFileHandle, (time.Now < created ? created : time.Now).UtcDateTime);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Another account may own the file. Its order of removal is then that of creation.
        }

        return new(format, Convert.ToHexString(hash), size, bytes, bytes == null ? file : null);
    }
}
