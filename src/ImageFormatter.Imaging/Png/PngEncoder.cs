using System.Buffers;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Png;

internal static class PngEncoder
{
    public static void Encode(PlanarImage image, CompressionLevel compression, IBufferWriter<byte> output, CancellationToken cancellationToken = default)
    {
        if (image.ColorModel is not (ColorModel.Gray or ColorModel.Rgb))
        {
            throw new ArgumentException("PNG requires gray or RGB.", nameof(image));
        }

        bool gray = true;
        bool opaque = true;
        var colors = new Dictionary<uint, byte>();
        for (int y = 0; y < image.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = new SourceRow(image, y);
            gray = gray && source.IsGray;
            opaque = opaque && source.IsOpaque;
            if (colors.Count <= 256)
            {
                uint previous = 0;
                for (int x = 0; x < image.Width; x++)
                {
                    uint pixel = source.Pixel(x);
                    if (x == 0 || pixel != previous)
                    {
                        colors.TryAdd(pixel, (byte)colors.Count);
                        if (colors.Count > 256)
                        {
                            break;
                        }
                        previous = pixel;
                    }
                }
            }
        }

        byte type = gray ? (byte)(opaque ? 0 : 4) : colors.Count <= 256 ? (byte)3 : (byte)(opaque ? 2 : 6);
        int step = type switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        output.Write(PngChunk.Signature);
        Span<byte> header = stackalloc byte[13];
        WriteInt32BigEndian(header, image.Width);
        WriteInt32BigEndian(header[4..], image.Height);
        header[8] = 8;
        header[9] = type;
        header[10..].Clear();
        Chunk(output, "IHDR"u8, header);
        if (type == 3)
        {
            Span<byte> palette = stackalloc byte[768];
            Span<byte> alpha = stackalloc byte[256];
            int length = 0;
            foreach (var (pixel, index) in colors)
            {
                palette[index * 3] = (byte)(pixel >> 24);
                palette[index * 3 + 1] = (byte)(pixel >> 16);
                palette[index * 3 + 2] = (byte)(pixel >> 8);
                alpha[index] = (byte)pixel;
                if (alpha[index] != 255)
                {
                    length = Math.Max(length, index + 1);
                }
            }
            Chunk(output, "PLTE"u8, palette[..(3 * colors.Count)]);
            if (length > 0)
            {
                Chunk(output, "tRNS"u8, alpha[..length]);
            }
        }

        using var chunks = new DataStream(output, cancellationToken);
        using (var z = new ZLibStream(chunks, compression, true))
        using (var rows = new Plane(checked(image.Width * step), 4))
        {
            for (int y = 0; y < image.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                new SourceRow(image, y).Pack(rows.Row(y % 2), type, colors);
                WriteRow(z, rows, y, step);
            }
        }
        chunks.Flush();
        Chunk(output, "IEND"u8, []);
    }

    private readonly ref struct SourceRow
    {
        private readonly ReadOnlySpan<byte> _red;
        private readonly ReadOnlySpan<byte> _green;
        private readonly ReadOnlySpan<byte> _blue;
        private readonly ReadOnlySpan<byte> _alpha;

        internal SourceRow(PlanarImage image, int y)
        {
            var planes = image.ColorPlanes;
            _red = planes[0].Row(y)[..image.Width];
            _green = planes.Length == 1 ? _red : planes[1].Row(y)[..image.Width];
            _blue = planes.Length == 1 ? _red : planes[2].Row(y)[..image.Width];
            _alpha = image.Alpha is null ? [] : image.Alpha.Row(y);
        }

        internal bool IsGray => _red.SequenceEqual(_green) && _red.SequenceEqual(_blue);
        internal bool IsOpaque => !_alpha.ContainsAnyExcept((byte)255);

        internal uint Pixel(int x) => (uint)_red[x] << 24 | (uint)_green[x] << 16 | (uint)_blue[x] << 8 |
            (_alpha.IsEmpty ? 255u : _alpha[x]);

        internal void Pack(Span<byte> row, int type, Dictionary<uint, byte> colors)
        {
            if (type == 0)
            {
                _red.CopyTo(row);
                return;
            }
            if (type == 3)
            {
                uint previous = 0;
                byte index = 0;
                for (int x = 0; x < row.Length; x++)
                {
                    uint pixel = Pixel(x);
                    if (x == 0 || pixel != previous)
                    {
                        index = colors[pixel];
                        previous = pixel;
                    }
                    row[x] = index;
                }
                return;
            }
            int i = 0;
            for (int x = 0; x < _red.Length; x++)
            {
                row[i++] = _red[x];
                if (type != 4)
                {
                    row[i++] = _green[x];
                    row[i++] = _blue[x];
                }
                if (type is 4 or 6)
                {
                    row[i++] = _alpha[x];
                }
            }
        }
    }

    private static void WriteRow(Stream output, Plane rows, int y, int step)
    {
        long best = long.MaxValue;
        byte chosen = 0;
        var candidate = rows.Row(2);
        var chosenRow = rows.Row(3);
        var current = rows.Row(y % 2);
        var previous = rows.Row(1 - y % 2);
        for (byte filter = 0; filter <= 4; filter++)
        {
            current.CopyTo(candidate);
            PngFilter.Apply(filter, candidate, previous, step, false);
            long score = Score(candidate);
            if (score < best)
            {
                best = score;
                chosen = filter;
                var swap = chosenRow;
                chosenRow = candidate;
                candidate = swap;
            }
        }
        output.WriteByte(chosen);
        output.Write(chosenRow);
    }

    internal static long Score(ReadOnlySpan<byte> row, bool vector = true)
    {
        long score = 0;
        if (vector && Vector128.IsHardwareAccelerated)
        {
            while (row.Length >= 16)
            {
                // At most 31 blocks of 16 residuals of magnitude 128 fit in a ushort.
                int count = Math.Min(31, row.Length / 16);
                var sum = Vector128<ushort>.Zero;
                for (int i = 0; i < count; i++)
                {
                    var magnitude = Vector128.Abs(Vector128.Create(row).AsSByte()).AsByte();
                    sum += Vector128.WidenLower(magnitude) + Vector128.WidenUpper(magnitude);
                    row = row[16..];
                }
                score += Vector128.Sum(sum);
            }
        }
        foreach (int value in row)
        {
            score += Math.Min(value, 256 - value);
        }
        return score;
    }

    private static void Chunk(IBufferWriter<byte> output, ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        var buffer = output.GetSpan(data.Length + 12);
        data.CopyTo(buffer[8..]);
        Commit(output, buffer, name, data.Length, default);
    }

    private static void Commit(IBufferWriter<byte> output, Span<byte> buffer, ReadOnlySpan<byte> name,
        int length, CancellationToken token)
    {
        WriteInt32BigEndian(buffer, length);
        name.CopyTo(buffer[4..]);
        WriteUInt32BigEndian(buffer[(8 + length)..], PngChunk.Crc(buffer.Slice(4, length + 4), token));
        output.Advance(length + 12);
    }

    private sealed class DataStream(IBufferWriter<byte> output, CancellationToken token) : Stream
    {
        private const int Capacity = 65536;
        private Memory<byte> _buffer;
        private int _length;

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                if (_length == 0)
                {
                    _buffer = output.GetMemory(Capacity + 12);
                }
                int count = Math.Min(buffer.Length, Capacity - _length);
                buffer[..count].CopyTo(_buffer.Span[(8 + _length)..]);
                _length += count;
                buffer = buffer[count..];
                if (_length == Capacity)
                {
                    Flush();
                }
            }
        }

        public override void Flush()
        {
            if (_length > 0)
            {
                Commit(output, _buffer.Span, "IDAT"u8, _length, token);
                _length = 0;
                _buffer = default;
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
