using System.IO.Compression;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Png;

internal readonly record struct PngHeader(int Width, int Height, int BitDepth, int ColorType, bool Interlaced)
{
    internal int Channels => ColorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
}

/// <summary>Exif borrows source memory. Gamma and chromaticities retain PNG units of 1/100000.</summary>
internal sealed class PngMetadata
{
    public byte[]? IccProfile { get; internal set; }
    public bool IsSrgb { get; internal set; }
    public uint? Gamma { get; internal set; }
    public uint[]? Chromaticities { get; internal set; }
    public ReadOnlyMemory<byte> Exif { get; internal set; }
}

internal static class PngDecoder
{
    public static PngHeader ReadHeader(ReadOnlySpan<byte> source)
    {
        if (source.Length < 33 || !source.StartsWith(PngChunk.Signature) ||
            ReadInt32BigEndian(source[8..]) != 13 || !source[12..].StartsWith("IHDR"u8) ||
            PngChunk.Crc(source[12..29]) != ReadUInt32BigEndian(source[29..]))
        {
            throw new InvalidImageException("Invalid PNG header.");
        }
        int width = ReadInt32BigEndian(source[16..]);
        int height = ReadInt32BigEndian(source[20..]);
        int depth = source[24];
        int type = source[25];
        bool legal = type switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            2 or 4 or 6 => depth is 8 or 16,
            _ => false
        };
        if (!legal || width <= 0 || height <= 0 || source[26] != 0 || source[27] != 0 || source[28] > 1)
        {
            throw new InvalidImageException("Invalid PNG image parameters.");
        }
        return new(width, height, depth, type, source[28] == 1);
    }

    internal static PngMetadata ReadMetadata(ReadOnlyMemory<byte> source, PngHeader header,
        int maximumProfileBytes, CancellationToken cancellationToken)
    {
        var metadata = new PngMetadata();
        var chunks = new Chunks();
        chunks.Parse(source, header, metadata, cancellationToken);
        if (maximumProfileBytes > 0 && !chunks.Profile.IsEmpty)
        {
            metadata.IccProfile = Profile(chunks.Profile, maximumProfileBytes, cancellationToken);
        }
        return metadata;
    }

    public static PlanarImage Decode(ReadOnlyMemory<byte> source, DecodeLimits limits, CancellationToken cancellationToken = default)
        => Decode(source, limits, 0, out _, cancellationToken);

    public static PlanarImage Decode(ReadOnlyMemory<byte> source, DecodeLimits limits, int maximumProfileBytes,
        out PngMetadata metadata, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var header = ReadHeader(source.Span);
        if ((long)header.Width * header.Height > limits.MaximumPixels || limits.MaximumScans < 1)
        {
            throw new InvalidImageException("PNG exceeds decode limits.");
        }

        metadata = new();
        var chunks = new Chunks();
        chunks.Parse(source, header, metadata, cancellationToken);
        bool gray = header.ColorType is 0 or 4;
        bool alpha = header.ColorType is 4 or 6 || !chunks.Transparency.IsEmpty || chunks.Width != header.Width || chunks.Height != header.Height;
        int count = gray ? 1 : 3;
        long rowBytes = ((long)header.Width * header.Channels * header.BitDepth + 7) / 8;
        long plane = Stride(header.Width) * header.Height;
        long scratch = Stride(rowBytes) * 2;
        long required = plane * (count + (alpha ? 1 : 0)) + scratch;
        if (plane > Array.MaxLength || scratch > Array.MaxLength || required > limits.MaximumWorkingBytes)
        {
            throw new InvalidImageException("PNG exceeds working buffer limit.");
        }

        if (maximumProfileBytes > 0 && !chunks.Profile.IsEmpty)
        {
            metadata.IccProfile = Profile(chunks.Profile, (int)Math.Min(maximumProfileBytes,
                limits.MaximumWorkingBytes - required), cancellationToken);
        }

        var planes = new Plane[count];
        Plane? opacity = null;
        try
        {
            for (int i = 0; i < count; i++)
            {
                planes[i] = new Plane(header.Width, header.Height);
            }
            opacity = alpha ? new Plane(header.Width, header.Height) : null;
            var image = new PlanarImage(header.Width, header.Height, gray ? ColorModel.Gray : ColorModel.Rgb, planes, opacity);
            using var rows = new Plane((int)rowBytes, 2);
            if (chunks.Frame)
            {
                using var frameInput = new CompressedInput(chunks.Data, 4, cancellationToken);
                try
                {
                    Inflate(header, chunks, frameInput, rows, image, cancellationToken);
                    return image;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidImageException)
                {
                    chunks.UseDefault(header);
                }
            }
            using var input = new CompressedInput(chunks.Data, 0, cancellationToken);
            Inflate(header, chunks, input, rows, image, cancellationToken);
            return image;
        }
        catch (Exception ex)
        {
            foreach (var channel in planes)
            {
                channel?.Dispose();
            }
            opacity?.Dispose();
            if (ex is InvalidDataException or IOException)
            {
                throw new InvalidImageException("Damaged PNG stream.", ex);
            }
            throw;
        }
    }

    private static void Inflate(PngHeader header, Chunks chunks, Stream input, Plane rows, PlanarImage image, CancellationToken token)
    {
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        DecodeRows(header, chunks, z, rows, image, token);
        if (z.ReadByte() != -1)
        {
            throw new InvalidImageException("Excess PNG scanline data.");
        }
    }

    private static long Stride(long width) => (width + Plane.StrideAlignment - 1) / Plane.StrideAlignment * Plane.StrideAlignment;

    private static byte[]? Profile(ReadOnlyMemory<byte> data, int limit, CancellationToken token)
    {
        try
        {
            using var input = new CompressedInput(data, -1, token);
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            Span<byte> block = stackalloc byte[4096];
            int size = 0;
            while (size < limit)
            {
                token.ThrowIfCancellationRequested();
                int read = z.Read(block[..Math.Min(block.Length, limit - size)]);
                if (read == 0)
                {
                    break;
                }
                size += read;
            }
            if (size == 0 || size > Array.MaxLength || z.ReadByte() != -1)
            {
                return null;
            }
            using var second = new CompressedInput(data, -1, token);
            using var reader = new ZLibStream(second, CompressionMode.Decompress);
            var profile = new byte[size];
            reader.ReadExactly(profile);
            return profile;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return null;
        }
    }

    private sealed class CompressedInput(ReadOnlyMemory<byte> data, int skip, CancellationToken token) : Stream
    {
        private int _remaining = skip < 0 ? data.Length : 0;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            while (_remaining == 0)
            {
                // ZLibStream can otherwise treat a missing checksum as normal EOF.
                if (data.IsEmpty || skip < 0)
                {
                    throw new EndOfStreamException();
                }
                int size = ReadInt32BigEndian(data.Span);
                if (skip == 4 && (size < 4 || !data.Span[4..8].SequenceEqual("fdAT"u8)))
                {
                    data = data[(size + 12)..];
                    continue;
                }
                _remaining = size - skip;
                data = data[(8 + skip)..];
                if (_remaining == 0)
                {
                    data = data[4..];
                }
            }
            int length = Math.Min(_remaining, buffer.Length);
            data.Span[..length].CopyTo(buffer);
            _remaining -= length;
            data = data[(length + (_remaining == 0 && skip >= 0 ? 4 : 0))..];
            return length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Chunks
    {
        internal ReadOnlyMemory<byte> Palette, Transparency, Profile, Data;
        internal int Width, Height, X, Y;
        internal bool Frame;
        private ReadOnlyMemory<byte> _fallback;

        internal void UseDefault(PngHeader header)
        {
            Frame = false;
            Data = _fallback;
            Width = header.Width;
            Height = header.Height;
            X = Y = 0;
        }

        internal void Parse(ReadOnlyMemory<byte> source, PngHeader header, PngMetadata metadata, CancellationToken token)
        {
            Width = header.Width;
            Height = header.Height;
            int start = -1;
            int end = -1;
            bool animated = false;
            bool defaultFrame = false;
            bool collecting = false;
            int sequence = 1;
            int frameStart = -1;
            int frameEnd = -1;
            for (int pos = 33; pos <= source.Length - 12;)
            {
                token.ThrowIfCancellationRequested();
                var bytes = source.Span[pos..];
                int length = ReadInt32BigEndian(bytes);
                if (length < 0 || length > bytes.Length - 12)
                {
                    throw new InvalidImageException("Invalid PNG chunk length.");
                }
                int offset = pos;
                pos += length + 12;
                var name = bytes[4..8];
                var payload = source.Slice(offset + 8, length);
                var value = payload.Span;
                bool critical = (name[0] & 32) == 0;
                if (PngChunk.Crc(bytes.Slice(4, length + 4), token) != ReadUInt32BigEndian(bytes[(8 + length)..]))
                {
                    if (name.SequenceEqual("fdAT"u8) || name.SequenceEqual("fcTL"u8))
                    {
                        animated = collecting = false;
                        frameStart = -1;
                    }
                    if (critical)
                    {
                        throw new InvalidImageException("Invalid PNG checksum.");
                    }
                    continue;
                }

                if (name.SequenceEqual("IDAT"u8))
                {
                    if ((start >= 0 && end != offset) || (header.ColorType == 3 && Palette.IsEmpty))
                    {
                        throw new InvalidImageException("Misplaced PNG data.");
                    }
                    if (start < 0)
                    {
                        start = offset;
                    }
                    end = pos;
                }
                else if (name.SequenceEqual("PLTE"u8))
                {
                    if (start >= 0 || !Palette.IsEmpty || header.ColorType is 0 or 4 || length is 0 or > 768 ||
                        length % 3 != 0 || (header.ColorType == 3 && length > 3 << header.BitDepth))
                    {
                        throw new InvalidImageException("Invalid PNG palette.");
                    }
                    Palette = payload;
                }
                else if (name.SequenceEqual("IEND"u8))
                {
                    if (length != 0 || start < 0)
                    {
                        throw new InvalidImageException("Invalid PNG end.");
                    }
                    Frame = frameStart >= 0;
                    _fallback = source[start..end];
                    Data = Frame ? source[frameStart..frameEnd] : _fallback;
                    if (!Frame)
                    {
                        Width = header.Width;
                        Height = header.Height;
                        X = Y = 0;
                    }
                    return;
                }
                else if (critical)
                {
                    throw new InvalidImageException("Unknown critical PNG chunk.");
                }
                else if (name.SequenceEqual("eXIf"u8) && metadata.Exif.IsEmpty)
                {
                    metadata.Exif = payload;
                }
                else if (name.SequenceEqual("acTL"u8) && start < 0 && length == 8)
                {
                    animated = ReadUInt32BigEndian(value) != 0;
                }
                else if (animated && name.SequenceEqual("fcTL"u8))
                {
                    collecting = false;
                    if (start < 0)
                    {
                        defaultFrame = true;
                    }
                    else if (!defaultFrame && frameStart < 0 && length == 26 && ReadInt32BigEndian(value) == 0)
                    {
                        Width = ReadInt32BigEndian(value[4..]);
                        Height = ReadInt32BigEndian(value[8..]);
                        X = ReadInt32BigEndian(value[12..]);
                        Y = ReadInt32BigEndian(value[16..]);
                        collecting = Width > 0 && Height > 0 && X >= 0 && Y >= 0 &&
                            X <= header.Width - Width && Y <= header.Height - Height && value[24] <= 2 && value[25] <= 1;
                    }
                }
                else if (collecting && name.SequenceEqual("fdAT"u8))
                {
                    if (length < 4 || ReadInt32BigEndian(value) != sequence++)
                    {
                        animated = collecting = false;
                        frameStart = -1;
                        continue;
                    }
                    if (frameStart < 0)
                    {
                        frameStart = offset;
                    }
                    frameEnd = pos;
                }
                else if (start < 0 && name.SequenceEqual("tRNS"u8) && Transparency.IsEmpty &&
                    (header.ColorType switch { 0 => length == 2, 2 => length == 6, 3 => length <= Palette.Length / 3, _ => false }))
                {
                    Transparency = payload;
                }
                else if (start < 0 && Palette.IsEmpty)
                {
                    if (name.SequenceEqual("sRGB"u8) && length == 1 && value[0] < 4)
                    {
                        metadata.IsSrgb = true;
                    }
                    else if (name.SequenceEqual("gAMA"u8) && length == 4 && ReadInt32BigEndian(value) > 0)
                    {
                        metadata.Gamma ??= ReadUInt32BigEndian(value);
                    }
                    else if (name.SequenceEqual("cHRM"u8) && length == 32 && metadata.Chromaticities is null)
                    {
                        var points = new uint[8];
                        for (int i = 0; i < points.Length; i++)
                        {
                            points[i] = ReadUInt32BigEndian(value[(4 * i)..]);
                        }
                        metadata.Chromaticities = points;
                    }
                    else if (name.SequenceEqual("iCCP"u8) && Profile.IsEmpty)
                    {
                        int separator = value.IndexOf((byte)0);
                        if (separator is >= 1 and <= 79 && separator + 2 < length && value[separator + 1] == 0)
                        {
                            Profile = payload[(separator + 2)..];
                        }
                    }
                }
            }
            throw new InvalidImageException("Missing PNG end.");
        }
    }

    private static void DecodeRows(PngHeader header, Chunks chunks, ZLibStream z, Plane rows, PlanarImage image, CancellationToken token)
    {
        ReadOnlySpan<byte> passes = header.Interlaced ?
            [0, 0, 8, 8, 4, 0, 8, 8, 0, 4, 4, 8, 2, 0, 4, 4, 0, 2, 2, 4, 1, 0, 2, 2, 0, 1, 1, 2] : [0, 0, 1, 1];
        Span<ulong> table = header.ColorType == 3 ? stackalloc ulong[256 * 4] : [];
        if (!table.IsEmpty)
        {
            BuildPalette(table, chunks, header.BitDepth);
        }
        Span<byte> prefix = stackalloc byte[Plane.StrideAlignment];
        int bits = header.Channels * header.BitDepth;
        for (int pass = 0; pass < passes.Length; pass += 4)
        {
            int x = passes[pass];
            int dx = passes[pass + 2];
            if (x >= chunks.Width)
            {
                continue;
            }
            int width = 1 + (chunks.Width - x - 1) / dx;
            int length = (int)(((long)width * bits + 7) / 8);
            int current = 0;
            int offset = length < rows.Stride ? 1 : 0;
            rows.PaddedRow(1).Slice(offset, length).Clear();
            for (int y = passes[pass + 1]; y < chunks.Height; y += passes[pass + 3])
            {
                token.ThrowIfCancellationRequested();
                var buffer = rows.PaddedRow(current);
                int filter;
                if (offset != 0)
                {
                    z.ReadExactly(buffer[..(length + 1)]);
                    filter = buffer[0];
                }
                else
                {
                    // Aligned rows have no spare byte under the working limit.
                    z.ReadExactly(prefix);
                    filter = prefix[0];
                    prefix[1..].CopyTo(buffer);
                    z.ReadExactly(buffer[(prefix.Length - 1)..]);
                }
                var row = buffer.Slice(offset, length);
                var previous = rows.PaddedRow(1 - current);
                PngFilter.Apply(filter, row, previous.Slice(offset, length), (bits + 7) / 8, true);
                Expand(row, header, chunks, image, chunks.Y + y, chunks.X + x, dx, width, table);
                current = 1 - current;
            }
        }
    }

    private static void BuildPalette(Span<ulong> table, Chunks chunks, int depth)
    {
        var colors = chunks.Palette.Span;
        var alpha = chunks.Transparency.Span;
        int mask = (1 << depth) - 1;
        for (int value = 0; value < 256; value++)
        {
            ulong r = 0, g = 0, b = 0, a = 0;
            for (int bit = 0; bit < 8; bit += depth)
            {
                int index = (value >> bit) & mask;
                int offset = index * 3;
                // PNG 13.1 requires opaque black for missing palette entries.
                r = (r << 8) | (offset < colors.Length ? colors[offset] : 0u);
                g = (g << 8) | (offset < colors.Length ? colors[offset + 1] : 0u);
                b = (b << 8) | (offset < colors.Length ? colors[offset + 2] : 0u);
                a = (a << 8) | (index < alpha.Length ? alpha[index] : 255u);
            }
            table[value * 4] = r;
            table[value * 4 + 1] = g;
            table[value * 4 + 2] = b;
            table[value * 4 + 3] = a;
        }
    }

    private static void Store(Span<byte> plane, int x, int dx, int count, ulong samples)
    {
        if (count == 1)
        {
            plane[x] = (byte)samples;
        }
        else if (dx == 1 && count == 8)
        {
            WriteUInt64LittleEndian(plane[x..], samples);
        }
        else if (dx == 1 && count == 4)
        {
            WriteUInt32LittleEndian(plane[x..], (uint)samples);
        }
        else if (dx == 1 && count == 2)
        {
            WriteUInt16LittleEndian(plane[x..], (ushort)samples);
        }
        else
        {
            for (int i = 0; i < count; i++, x += dx, samples >>= 8)
            {
                plane[x] = (byte)samples;
            }
        }
    }

    private static void Expand(ReadOnlySpan<byte> row, PngHeader header, Chunks chunks, PlanarImage image, int y, int x, int dx, int width, ReadOnlySpan<ulong> table)
    {
        var planes = image.ColorPlanes;
        var key = chunks.Transparency.Span;

        int depth = header.BitDepth;
        var red = planes[0].Row(y);
        Span<byte> green = planes.Length == 3 ? planes[1].Row(y) : [];
        Span<byte> blue = planes.Length == 3 ? planes[2].Row(y) : [];
        Span<byte> opacity = image.Alpha is null ? [] : image.Alpha.Row(y);
        int channels = header.Channels;
        if (!table.IsEmpty)
        {
            int perByte = 8 / depth;
            foreach (byte value in row)
            {
                int count = Math.Min(width, perByte);
                int p = value * 4;
                Store(red, x, dx, count, table[p]);
                Store(green, x, dx, count, table[p + 1]);
                Store(blue, x, dx, count, table[p + 2]);
                if (!opacity.IsEmpty)
                {
                    Store(opacity, x, dx, count, table[p + 3]);
                }
                width -= count;
                x += count * dx;
            }
            return;
        }
        if (dx == 1 && depth >= 8)
        {
            if (channels == 1 && depth == 8)
            {
                row.CopyTo(red[x..]);
            }
            else
            {
                PngSamples.Split(row, channels, depth == 16, red.Slice(x, width),
                    green.IsEmpty ? [] : green[x..], blue.IsEmpty ? [] : blue[x..], opacity.IsEmpty ? [] : opacity[x..]);
            }
            if (!opacity.IsEmpty && channels is 1 or 3)
            {
                var alpha = opacity.Slice(x, width);
                alpha.Fill(255);
                if (!key.IsEmpty)
                {
                    for (int i = 0; i < width; i++)
                    {
                        bool match = true;
                        for (int c = 0; c < channels; c++)
                        {
                            int index = i * channels + c;
                            int sample = depth == 8 ? row[index] : ReadUInt16BigEndian(row[(2 * index)..]);
                            match &= sample == ReadUInt16BigEndian(key[(2 * c)..]);
                        }
                        if (match)
                        {
                            alpha[i] = 0;
                        }
                    }
                }
            }
            return;
        }

        int max = (1 << depth) - 1;
        for (int i = 0; i < width; i++, x += dx)
        {
            byte alpha = 255;
            bool match = !key.IsEmpty;
            for (int c = 0; c < channels; c++)
            {
                int index = i * channels + c;
                int sample = depth switch
                {
                    16 => ReadUInt16BigEndian(row[(2 * index)..]),
                    8 => row[index],
                    _ => (row[index / (8 / depth)] >> (8 - depth - index % (8 / depth) * depth)) & max
                };
                byte scaled = depth == 8 ? (byte)sample : (byte)((sample * 255 + max / 2) / max);
                if (c == planes.Length)
                {
                    alpha = scaled;
                }
                else
                {
                    var channel = c == 0 ? red : c == 1 ? green : blue;
                    channel[x] = scaled;
                    match = match && sample == ReadUInt16BigEndian(key[(2 * c)..]);
                }
            }
            if (!opacity.IsEmpty)
            {
                opacity[x] = match ? (byte)0 : alpha;
            }
        }
    }
}
