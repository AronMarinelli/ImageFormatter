using System.Numerics;
using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.WebP;

internal static partial class WebPDecoder
{
    internal static void RestoreGreen(Span<byte> row, bool vectorize)
    {
        int i = 0;
        if (vectorize && Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            for (; i <= row.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                var packed = new Vector<byte>(row[i..]);
                var green = Vector.AsVectorUInt32(packed) & new Vector<uint>(0xff00);
                (packed + Vector.AsVectorByte((green >> 8) | (green << 8))).CopyTo(row[i..]);
            }
        }
        for (; i < row.Length; i += 4)
        {
            row[i] += row[i + 1];
            row[i + 2] += row[i + 1];
        }
    }

    private ref struct Lossless(ReadOnlySpan<byte> data, long available, bool vectorize, CancellationToken token)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private ulong _word;
        private int _next;
        private int _valid;
        private long Remaining => 8L * (_data.Length - _next) + _valid;
        private readonly List<Plane> _planes = new();

        private void Refill()
        {
            if (_data.Length - _next >= 8)
            {
                _word |= ReadUInt64LittleEndian(_data[_next..]) << _valid;
                int bytes = (64 - _valid) >> 3;
                _next += bytes;
                _valid += bytes * 8;
            }
            else
            {
                while (_next < _data.Length && _valid <= 56)
                {
                    _word |= (ulong)_data[_next++] << _valid;
                    _valid += 8;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Bits(int count)
        {
            if (_valid < count) { Refill(); Require(_valid >= count); }
            int value = (int)_word & ((1 << count) - 1);
            _word >>= count;
            _valid -= count;
            return value;
        }

        private void Reserve(long amount)
        {
            available -= amount;
            InvalidImageException.RequireMemory(available >= 0);
        }

        private sealed class Pixels(Plane plane, int width, int rowsPerBand)
        {
            internal Span<byte> Row(int y)
            {
                if (rowsPerBand == 1) { return plane.Row(y)[..(Width * 4)]; }
                int band = Math.DivRem(y, rowsPerBand, out int row);
                return plane.Row(band).Slice(row * Width * 4, Width * 4);
            }

            public int Width { get; } = width;
            public uint this[int x, int y]
            {
                get => ReadUInt32LittleEndian(Row(y)[(x * 4)..]);
                set => WriteUInt32LittleEndian(Row(y)[(x * 4)..], value);
            }
            public uint this[int index]
            {
                get => this[index % Width, index / Width];
                set => this[index % Width, index / Width] = value;
            }
        }

        private Pixels Allocate(int width, int height, bool final = false)
        {
            int rowBytes = width * 4;
            int rowsPerBand = 1;
            const int Chunk = ImageChunkPool.Size;
            int capacity = Chunk / rowBytes;
            // Only the last allocation can spend spare budget on pool alignment.
            if (final && capacity > 0 && height >= capacity && Chunk % Bytes(rowBytes, 1) != 0)
            {
                int bands = (height + capacity - 1) / capacity;
                if ((long)bands * Chunk <= available)
                {
                    rowsPerBand = capacity;
                    rowBytes = Chunk;
                    height = bands;
                }
            }
            Reserve(Bytes(rowBytes, height));
            var plane = new Plane(rowBytes, height);
            _planes.Add(plane);
            return new Pixels(plane, width, rowsPerBand);
        }

        private sealed class Code
        {
            internal readonly int[] Counts = new int[16];
            internal readonly int[] Symbols;

            internal readonly ushort[] Lookup;
            internal readonly int Mask;

            internal Code(ReadOnlySpan<byte> lengths, int width = 0)
            {
                foreach (byte length in lengths) { Counts[length]++; }
                Symbols = new int[lengths.Length - Counts[0]];
                Require(Symbols.Length > 0);
                Span<int> offsets = stackalloc int[16];
                int free = 1, total = 0;
                for (int i = 1; i <= 15; i++)
                {
                    offsets[i] = total;
                    total += Counts[i];
                    free = free * 2 - Counts[i];
                }
                Require(free == 0 || total == 1 && Counts[1] == 1);
                Lookup = width == 0 ? [] : new ushort[1 << width];
                Mask = Lookup.Length - 1;
                for (int i = 0; i < lengths.Length; i++)
                {
                    if (lengths[i] != 0) { Symbols[offsets[lengths[i]]++] = i; }
                }
                int canonical = 0, index = 0;
                for (int depth = 1; depth <= width; depth++)
                {
                    canonical <<= 1;
                    for (int n = 0; n < Counts[depth]; n++, canonical++)
                    {
                        int key = 0;
                        for (int j = 0; j < depth; j++) { key = (key << 1) | (canonical >> j & 1); }
                        ushort entry = (ushort)((Symbols[index++] << 4) | depth);
                        for (int j = key; j < Lookup.Length; j += 1 << depth) { Lookup[j] = entry; }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Symbol(Code code)
        {
            if (code.Symbols.Length == 1) { return code.Symbols[0]; }
            if (_valid < 9) { Refill(); }
            if (code.Mask >= 0)
            {
                int entry = code.Lookup[(int)_word & code.Mask];
                int length = entry & 15;
                if (length != 0 && length <= _valid)
                {
                    _word >>= length;
                    _valid -= length;
                    return entry >> 4;
                }
            }
            return LongSymbol(code);
        }

        private int LongSymbol(Code code)
        {
            int value = 0, start = 0;
            for (int depth = 1; depth <= 15; depth++)
            {
                value = value * 2 + Bits(1);
                if (value < code.Counts[depth]) { return code.Symbols[start + value]; }
                start += code.Counts[depth];
                value -= code.Counts[depth];
            }
            throw new InvalidImageException("Invalid WebP prefix.");
        }

        private Code ReadCode(int size)
        {
            Span<byte> lengths = stackalloc byte[size];
            lengths.Clear();
            if (Bits(1) != 0)
            {
                int count = 1 + Bits(1);
                int first = Bits(Bits(1) == 0 ? 1 : 8);
                Require(first < size);
                lengths[first] = 1;
                if (count == 2)
                {
                    int second = Bits(8);
                    Require(second < size && second != first);
                    lengths[second] = 1;
                }
            }
            else
            {
                ReadOnlySpan<byte> order = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
                Span<byte> alphabet = stackalloc byte[19];
                alphabet.Clear();
                int count = 4 + Bits(4);
                for (int i = 0; i < count; i++) { alphabet[order[i]] = (byte)Bits(3); }
                var runs = new Code(alphabet);
                int limit = Bits(1) == 0 ? size : 2 + Bits(2 + 2 * Bits(3));
                Require(limit <= size);
                byte previous = 8;
                for (int i = 0; i < size && limit-- > 0;)
                {
                    int s = Symbol(runs);
                    if (s < 16)
                    {
                        lengths[i++] = (byte)s;
                        if (s != 0) { previous = (byte)s; }
                    }
                    else
                    {
                        int n = s == 16 ? 3 + Bits(2) : s == 17 ? 3 + Bits(3) : 11 + Bits(7);
                        Require(n <= size - i);
                        if (s == 16) { lengths.Slice(i, n).Fill(previous); }
                        i += n;
                    }
                }
            }
            int used = 0, longest = 0;
            foreach (byte length in lengths)
            {
                if (length != 0) { used++; }
                longest = Math.Max(longest, length);
            }
            Reserve(176 + 4 * used);
            int width = used <= 1 ? 0 : Math.Min(9, longest);
            if (width > 0) { Reserve(24 + (2 << width)); }
            return new Code(lengths, width);
        }

        private int Prefix(int value)
        {
            if (value < 4) { return value + 1; }
            int extra = (value >> 1) - 1;
            return ((2 + (value & 1)) << extra) + Bits(extra) + 1;
        }

        private static int Distance(int value, int width)
        {
            // RFC 9649 §3.6.2.2.1, packed as 16*y + x + 7.
            ReadOnlySpan<byte> offsets = [
                23, 8, 24, 22, 39, 9, 40, 38, 25, 21, 41, 37, 55, 10, 56,
                54, 26, 20, 57, 53, 42, 36, 71, 11, 72, 70, 27, 19, 58, 52,
                73, 69, 43, 35, 87, 74, 68, 59, 51, 12, 88, 86, 28, 18, 89,
                85, 44, 34, 75, 67, 90, 84, 60, 50, 103, 13, 104, 102, 29, 17,
                105, 101, 45, 33, 91, 83, 76, 66, 106, 100, 61, 49, 119, 14, 120,
                118, 92, 82, 30, 16, 107, 99, 77, 65, 121, 117, 46, 32, 122, 116,
                62, 48, 108, 98, 93, 81, 15, 123, 115, 78, 64, 31, 47, 109, 97,
                63, 124, 114, 94, 80, 79, 125, 113, 110, 96, 95, 126, 112, 111, 127,
            ];
            if (value > 120) { return value - 120; }
            int offset = offsets[value - 1];
            return Math.Max(1, (offset >> 4) * width + (offset & 15) - 7);
        }

        private static int Tiles(int length, int bits) => ((length - 1) >> bits) + 1;

        private Pixels ReadPixels(int width, int height, int finalWidth = 0)
        {
            bool cached = Bits(1) != 0;
            int cacheBits = cached ? Bits(4) : 0;
            Require(!cached || cacheBits > 0);
            Require(cacheBits <= 11);
            int cacheSize = cacheBits == 0 ? 0 : 1 << cacheBits;

            var cache = cached ? Allocate(cacheSize, 1) : null;
            Pixels? meta = null;
            int bits = 0, groups = 1;
            if (finalWidth != 0 && Bits(1) != 0)
            {
                bits = 2 + Bits(3);
                int mw = Tiles(width, bits), mh = Tiles(height, bits);
                meta = ReadPixels(mw, mh);
                for (int i = 0; i < mw * mh; i++) { groups = Math.Max(groups, 1 + (int)(meta[i] >> 8 & 65535)); }
            }
            // Five simple, single-symbol codes use at least four bits each.
            Require(Remaining >= groups * 20L);
            Reserve(groups * 48L);
            Code[] codes = new Code[5 * groups];
            for (int i = 0; i < codes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                int size = (i % 5) switch { 0 => 280 + cacheSize, 4 => 40, _ => 256 };
                codes[i] = ReadCode(size);
            }
            var output = Allocate(width, height, width == finalWidth);
            int total = width * height;
            Span<byte> cacheRow = cache == null ? default : cache.Row(0);
            int iPixel = 0;
            while (iPixel < total)
            {
                token.ThrowIfCancellationRequested();
                int y = Math.DivRem(iPixel, width, out int x);
                var row = output.Row(y);
                int group = meta == null ? 0 : 5 * (int)(meta[x >> bits, y >> bits] >> 8 & 65535);
                int end = iPixel - x + (meta == null ? width : Math.Min(width, ((x >> bits) + 1) << bits));
                var green = codes[group];
                var red = codes[group + 1];
                var blue = codes[group + 2];
                var alpha = codes[group + 3];
                while (iPixel < end)
                {
                    int s = Symbol(green);
                    uint color;
                    if (s < 256)
                    {
                        color = (uint)(s << 8 | Symbol(red) << 16 | Symbol(blue) | Symbol(alpha) << 24);
                    }
                    else if (s < 280)
                    {
                        int n = Prefix(s - 256);
                        int distance = Distance(Prefix(Symbol(codes[group + 4])), width);
                        Require(distance <= iPixel && n <= total - iPixel);
                        CopyRun(output, iPixel, distance, n, cacheRow, cacheBits);
                        iPixel += n;
                        x += n;
                        continue;
                    }
                    else
                    {
                        Require(s - 280 < cacheSize);
                        color = ReadUInt32LittleEndian(cacheRow[((s - 280) * 4)..]);
                    }
                    WriteUInt32LittleEndian(row[(4 * x++)..], color);
                    if (cached) { Cache(cacheRow, cacheBits, color); }
                    iPixel++;
                }
            }
            return output;
        }

        private static void Cache(Span<byte> cache, int bits, uint color)
        {
            int index = (int)(unchecked(color * 0x1e35a7bdu) >> (32 - bits));
            WriteUInt32LittleEndian(cache[(index * 4)..], color);
        }

        private static void CopyRun(Pixels output, int index, int distance, int length, Span<byte> cache, int bits)
        {
            while (length > 0)
            {
                int sy = Math.DivRem(index - distance, output.Width, out int sx);
                int dy = Math.DivRem(index, output.Width, out int dx);
                int count = Math.Min(length, output.Width - dx);
                var target = output.Row(dy).Slice(dx * 4, count * 4);
                int initial = Math.Min(count, Math.Min(distance, output.Width - sx));
                output.Row(sy).Slice(sx * 4, initial * 4).CopyTo(target);
                if (initial == distance)
                {
                    for (int filled = initial; filled < count; filled *= 2)
                    {
                        target[..(4 * Math.Min(filled, count - filled))].CopyTo(target[(4 * filled)..]);
                    }
                }
                else { count = initial; }
                if (bits != 0)
                {
                    // Colliding colours must leave the last writer in the cache even on a partial repetition.
                    for (int i = count - initial; i < count; i++) { Cache(cache, bits, ReadUInt32LittleEndian(target[(4 * i)..])); }
                }
                index += count;
                length -= count;
            }
        }

        internal static uint Add(uint a, uint b)
        {
            const uint Mask = 0x00ff00ff;
            return ((a & Mask) + (b & Mask) & Mask) | ((a & ~Mask) + (b & ~Mask) & ~Mask);
        }

        private static uint Average(uint a, uint b) => (a & b) + (((a ^ b) & 0xfefefefe) >> 1);

        internal static uint Predict(int mode, uint left, uint top, uint corner, uint right)
        {
            if (mode <= 10)
            {
                return mode switch
                {
                    0 => 0xff000000,
                    1 => left,
                    2 => top,
                    3 => right,
                    4 => corner,
                    5 => Average(Average(left, right), top),
                    6 => Average(left, corner),
                    7 => Average(left, top),
                    8 => Average(corner, top),
                    9 => Average(top, right),
                    _ => Average(Average(left, corner), Average(top, right))
                };
            }
            int score = 0;
            uint result = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                int a = (byte)(left >> shift), b = (byte)(top >> shift), c = (byte)(corner >> shift);
                score += Math.Abs(b - c) - Math.Abs(a - c);
                int mid = (a + b) >> 1;
                result |= (uint)Math.Clamp(mode == 12 ? a + b - c : mid + (mid - c) / 2, 0, 255) << shift;
            }
            return mode == 11 ? (score < 0 ? left : top) : result;
        }

        internal static uint Color(uint pixel, uint factors)
        {
            int green = (sbyte)(pixel >> 8);
            int red = (byte)((pixel >> 16) + (green * (sbyte)factors >> 5));
            int blue = (byte)(pixel + (green * (sbyte)(factors >> 8) >> 5) + ((sbyte)red * (sbyte)(factors >> 16) >> 5));
            return (pixel & 0xff00ff00) | (uint)(red << 16 | blue);
        }

        private readonly record struct Transform(int Kind, int Width, int Bits, Pixels? Map);

        internal void Decode(PlanarImage image, WebPHeader header)
        {
            try
            {
                int width = header.FrameWidth, height = header.FrameHeight, seen = 0;
                var transforms = new Stack<Transform>();
                while (Bits(1) != 0)
                {
                    int kind = Bits(2);
                    Require((seen & 1 << kind) == 0);
                    seen |= 1 << kind;
                    int bits = 0, original = width;
                    Pixels? map = null;
                    if (kind <= 1)
                    {
                        bits = 2 + Bits(3);
                        map = ReadPixels(Tiles(width, bits), Tiles(height, bits));
                        if (kind == 0)
                        {
                            for (int i = 0; i < map.Width * Tiles(height, bits); i++) { Require((byte)(map[i] >> 8) <= 13); }
                        }
                    }
                    else if (kind == 3)
                    {
                        int count = 1 + Bits(8);
                        map = ReadPixels(count, 1);
                        for (int i = 1; i < count; i++) { map[i] = Add(map[i], map[i - 1]); }
                        bits = count <= 2 ? 3 : count <= 4 ? 2 : count <= 16 ? 1 : 0;
                        width = Tiles(width, bits);
                    }
                    transforms.Push(new(kind, original, bits, map));
                }
                var pixels = ReadPixels(width, height, header.FrameWidth);
                foreach (var t in transforms)
                {
                    var input = pixels;
                    if (t.Width != width) { pixels = Allocate(t.Width, height, true); width = t.Width; }
                    for (int y = 0; y < height; y++)
                    {
                        token.ThrowIfCancellationRequested();
                        var row = pixels.Row(y);
                        if (t.Kind == 2) { RestoreGreen(row, vectorize); continue; }
                        if (t.Kind == 3)
                        {
                            var indices = input.Row(y);
                            var palette = t.Map!.Row(0);
                            int size = 8 >> t.Bits;
                            for (int x = 0; x < width; x++)
                            {
                                int index = indices[4 * (x >> t.Bits) + 1] >> (x * size % 8) & ((1 << size) - 1);
                                WriteUInt32LittleEndian(row[(x * 4)..], index < t.Map.Width ? ReadUInt32LittleEndian(palette[(index * 4)..]) : 0);
                            }
                            continue;
                        }
                        var tiles = t.Map!.Row(y >> t.Bits);
                        var prev = y == 0 ? default : pixels.Row(y - 1);
                        for (int x = 0; x < width; x += 1 << t.Bits)
                        {
                            uint tile = ReadUInt32LittleEndian(tiles[((x >> t.Bits) * 4)..]);
                            int end = Math.Min(width, x + (1 << t.Bits));
                            if (t.Kind == 1) { RestoreColor(row[(x * 4)..(end * 4)], tile, vectorize); }
                            else { RestorePrediction(row, prev, x * 4, end * 4, (byte)(tile >> 8), vectorize); }
                        }
                    }
                }
                for (int y = 0; y < height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    int row = y + header.Y;
                    var packed = pixels.Row(y);
                    var alpha = image.Alpha!.Row(row)[header.X..];
                    if (!header.IsLossless)
                    {
                        for (int x = 0; x < width; x++) { alpha[x] = packed[4 * x + 1]; }
                        continue;
                    }
                    var red = image.ColorPlanes[0].Row(row)[header.X..];
                    var green = image.ColorPlanes[1].Row(row)[header.X..];
                    var blue = image.ColorPlanes[2].Row(row)[header.X..];
                    for (int x = 0; x < width; x++)
                    {
                        red[x] = packed[4 * x + 2];
                        green[x] = packed[4 * x + 1];
                        blue[x] = packed[4 * x];
                        alpha[x] = packed[4 * x + 3];
                    }
                }
            }
            finally { foreach (var plane in _planes) { plane.Dispose(); } }
        }
    }
}
