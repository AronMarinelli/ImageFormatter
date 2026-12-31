using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ImageFormatter.Imaging.Jpeg;

internal static partial class JpegDecoder
{
    // Transposed T.81 Figure A.6 saves a second transpose after the vertical inverse transform.
    private static ReadOnlySpan<byte> Zigzag =>
    [
        0, 8, 1, 2, 9, 16, 24, 17, 10, 3, 4, 11, 18, 25, 32, 40,
        33, 26, 19, 12, 5, 6, 13, 20, 27, 34, 41, 48, 56, 49, 42, 35,
        28, 21, 14, 7, 15, 22, 29, 36, 43, 50, 57, 58, 51, 44, 37, 30,
        23, 31, 38, 45, 52, 59, 60, 53, 46, 39, 47, 54, 61, 62, 55, 63
    ];

    private sealed class Huffman
    {
        public readonly ushort[] Lookup = new ushort[256];
        public readonly int[] Combined = new int[1024];
        public readonly int[] Limit = new int[17];
        public readonly int[] Offset = new int[17];
        public readonly byte[] Symbols;

        public Huffman(ReadOnlySpan<byte> data)
        {
            int code = 0, count = 0;
            for (int length = 1; length <= 16; length++)
            {
                code <<= 1;
                Offset[length] = count - code;
                count += data[length - 1];
                Limit[length] = code + data[length - 1];
                Require(Limit[length] < 1 << length && count <= 256 && data.Length >= 16 + count);
                for (; code < Limit[length]; code++)
                {
                    int symbol = data[16 + code + Offset[length]];
                    if (length <= 8)
                    {
                        int copies = 1 << (8 - length);
                        Lookup.AsSpan(code * copies, copies).Fill((ushort)((length << 8) | symbol));
                    }

                    int n = symbol & 15;
                    if (length + n <= 10 && (n != 0 || symbol is 0 or 240))
                    {
                        int copies = 1 << (10 - length - n);
                        for (int extra = 0; extra < 1 << n; extra++)
                        {
                            int value = extra < (1 << n) / 2 ? extra + 1 - (1 << n) : extra;
                            int entry = (value << 16) | ((length + n) << 8) | symbol;
                            Combined.AsSpan(((code << n) + extra) * copies, copies).Fill(entry);
                        }
                    }
                }
            }

            Require(count > 0);
            Symbols = data.Slice(16, count).ToArray();
        }
    }

    private ref partial struct Reader
    {
        private void Fill()
        {
            if (_data.Length >= 4)
            {
                uint word = BinaryPrimitives.ReadUInt32BigEndian(_data);
                // A zero byte after inversion signals an FF byte that may introduce stuffing or a marker.
                uint inverted = ~word;
                if (((inverted - 0x01010101u) & word & 0x80808080u) == 0)
                {
                    _bits = (_bits << 32) | word;
                    _available += 32;
                    _data = _data[4..];
                    return;
                }
            }

            while (_available <= 48 && !_data.IsEmpty)
            {
                byte next = _data[0];
                if (next == 255)
                {
                    if (_data.Length == 1 || _data[1] != 0)
                    {
                        break;
                    }

                    _data = _data[1..];
                }

                _bits = (_bits << 8) | next;
                _available += 8;
                _data = _data[1..];
            }
        }

        private void MissingBits()
        {
            if (_data.TrimStart((byte)255).IsEmpty)
            {
                _ended = true;
                throw new InvalidImageException("Incomplete JPEG scan.");
            }

            throw new InvalidImageException("Unexpected marker in JPEG entropy data.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Take(int n)
        {
            if (_available < n)
            {
                Fill();
                if (_available < n)
                {
                    MissingBits();
                }
            }

            _available -= n;
            return (int)(_bits >> _available) & ((1 << n) - 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Symbol(Huffman table)
        {
            if (_available < 8)
            {
                Fill();
            }

            if (_available >= 8)
            {
                int entry = table.Lookup[(_bits >> (_available - 8)) & 255];
                if (entry != 0)
                {
                    _available -= entry >> 8;
                    return entry & 255;
                }
            }

            return LongSymbol(table);
        }

        private int LongSymbol(Huffman table)
        {
            int code = 0;
            for (int length = 1; length <= 16; length++)
            {
                code = code * 2 + Take(1);
                if (code < table.Limit[length])
                {
                    return table.Symbols[code + table.Offset[length]];
                }
            }

            throw new InvalidImageException("Invalid JPEG Huffman code.");
        }

        private int Signed(int n)
        {
            int value = Take(n);
            return value < (1 << n) / 2 ? value + 1 - (1 << n) : value;
        }

        private void Scan(ReadOnlySpan<byte> scan)
        {
            Require(scan.Length >= 6);
            int count = scan[0];
            Require(count >= 1 && count <= _components.Length && scan.Length == 4 + 2 * count);
            _start = scan[^3];
            _end = scan[^2];
            _high = scan[^1] >> 4;
            _low = scan[^1] & 15;
            Require(_progressive
                ? _start <= _end && _end < 64 && (_start == 0 ? _end == 0 : count == 1)
                    && _low <= 13 && (_high == 0 || _high == _low + 1 && _high <= 13)
                : _start == 0 && _end == 63 && scan[^1] == 0);

            var order = new Component[count];
            int units = 0;
            for (int i = 0; i < count; i++)
            {
                int id = scan[1 + i * 2], selectors = scan[2 + i * 2];
                var c = Array.Find(_components, item => item.Id == id)
                    ?? throw new InvalidImageException("Unknown JPEG scan component.");
                Require((selectors >> 4) < 4 && (selectors & 15) < 4);
                c.Dc = _codes[0][selectors >> 4];
                c.Ac = _codes[1][selectors & 15];
                Require((_start > 0 || _high > 0 || c.Dc != null) && (_end == 0 || c.Ac != null));
                c.Quantization ??= new Quantizer(_tables[c.Table] ?? throw new InvalidImageException("Missing JPEG quantization table."), _size);
                Require(_start == 0 || c.Progress[0] != 0);
                for (int k = _start; k <= _end; k++)
                {
                    Require(c.Progress[k] == (_high == 0 ? 0 : _high + 1));
                    c.Progress[k] = (byte)(_low + 1);
                }

                c.Predictor = 0;
                order[i] = c;
                units += c.H * c.V;
            }

            Require(count == 1 || units <= 10);
            int columns = count == 1 ? order[0].Columns : Ceil(_width, 8 * _maxH);
            int rows = count == 1 ? order[0].Rows : Ceil(_height, 8 * _maxV);
            int restart = 0, remaining = _interval;
            _available = _eob = 0;
            _order = order;
            _unitColumns = columns;
            _unit = 0;
            if (_start != 0)
            {
                AcScan(order[0]);
                return;
            }

            Span<short> scratch = stackalloc short[64];
            for (int y = 0; y < rows; y++)
            {
                _token.ThrowIfCancellationRequested();
                for (int x = 0; x < columns; x++)
                {
                    if (_interval != 0 && remaining-- == 0)
                    {
                        Restart(restart++);
                        remaining = _interval - 1;
                        foreach (var c in order)
                        {
                            c.Predictor = 0;
                        }
                    }

                    foreach (var c in order)
                    {
                        int h = count == 1 ? 1 : c.H, v = count == 1 ? 1 : c.V;
                        for (int j = 0; j < v; j++)
                        {
                            for (int i = 0; i < h; i++)
                            {
                                int bx = x * h + i, by = y * v + j;
                                bool visible = bx < c.Columns && by < c.Rows;
                                if (_progressive && visible)
                                {
                                    var dc = c.Blocks![by * c.Columns + bx][sizeof(ulong)..];
                                    scratch[0] = BinaryPrimitives.ReadInt16LittleEndian(dc);
                                    Block(c, scratch);
                                    BinaryPrimitives.WriteInt16LittleEndian(dc, scratch[0]);
                                }
                                else
                                {
                                    scratch.Clear();
                                    Block(c, scratch);
                                    if (visible)
                                    {
                                        Render(c, bx, by, scratch);
                                    }
                                }
                            }
                        }
                    }
                    _unit++;
                }
            }

            FinishScan();
        }

        /// <summary>T.81 B.1.1.2 allows only FF as filling before a marker, but some writers add zero bytes to the last scan data.</summary>
        private void FinishScan()
        {
            ulong unread = _bits & ((1UL << (_available & ~7)) - 1);
            Require(unread == 0 && _eob == 0);
            _data = _data.TrimStart((byte)0);
            _available = 0;
        }

        private void Restart(int index)
        {
            Require(_available < 8 && _eob == 0);
            _available = 0;
            Require(Marker() == 0xd0 + (index & 7));
        }

        private void AcScan(Component c)
        {
            int blocks = c.Rows * c.Columns;
            int index = 0, restart = 0;
            ulong band = (ulong.MaxValue << _start) & (ulong.MaxValue >> (63 - _end));
            var storage = c.Blocks!;
            while (index < blocks)
            {
                if (index != 0)
                {
                    Restart(restart++);
                }

                int stop = _interval == 0 ? blocks : Math.Min(index + _interval, blocks);
                while (index < stop)
                {
                    if ((index & 1023) == 0 || _eob != 0)
                    {
                        _token.ThrowIfCancellationRequested();
                    }

                    if (_eob != 0)
                    {
                        Require(_eob <= stop - index);
                        int end = index + _eob;
                        if (_high != 0)
                        {
                            for (; index < end; index++)
                            {
                                var block = storage[index];
                                ulong pending = BinaryPrimitives.ReadUInt64LittleEndian(block) & band;
                                if (pending != 0)
                                {
                                    RefineBand(block, pending, c, index);
                                }
                            }
                        }

                        index = end;
                        _eob = 0;
                        continue;
                    }

                    AcBlock(c, index++, band);
                }
            }

            FinishScan();
        }

        private void RefineBand(scoped Span<byte> block, ulong bits, Component c, int index)
        {
            while (bits != 0)
            {
                int k = BitOperations.TrailingZeroCount(bits);
                Refine(block, k, c, index);
                bits &= bits - 1;
            }
        }

        private void AcBlock(Component c, int index, ulong band)
        {
            var block = c.Blocks![index];
            ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(block);
            ulong pending = mask & band;
            int k = _start;
            while (k <= _end)
            {
                // T.81 G.1.2 uses the same signed amplitude coding for new coefficients, including one-bit signs.
                int entry = Combined(c.Ac!);
                int symbol = entry == 0 ? Symbol(c.Ac!) : (byte)entry;
                int run = symbol >> 4, n = symbol & 15;
                if (n == 0 && run != 15)
                {
                    _eob = (1 << run) + Take(run) - 1;
                    if (pending != 0)
                    {
                        RefineBand(block, pending, c, index);
                    }
                    return;
                }

                Require(n <= (_high == 0 ? 10 : 1));
                int amplitude = entry == 0 ? Signed(n) : entry >> 16;
                short value = Coefficient(amplitude << _low);
                k += run;
                // T.81 G.1.2.3 excludes previously nonzero coefficients from the run.
                while (pending != 0 && BitOperations.TrailingZeroCount(pending) <= k)
                {
                    Refine(block, BitOperations.TrailingZeroCount(pending), c, index);
                    pending &= pending - 1;
                    k++;
                }

                Require(k <= _end);
                if (n != 0)
                {
                    mask |= 1UL << k;
                    BinaryPrimitives.WriteUInt64LittleEndian(block, mask);
                    int offset = _layout.ByteOffsets[k];
                    if (offset >= 0)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(block[offset..], value);
                    }
                    else if (value == short.MinValue)
                    {
                        RememberNegativeLimit(c, index, k);
                    }
                }

                k++;
            }
        }

        private void Block(Component c, scoped Span<short> block)
        {
            if (_high != 0)
            {
                block[0] |= (short)(Take(1) << _low);
                return;
            }

            int entry = Combined(c.Dc!);
            int n = entry == 0 ? Symbol(c.Dc!) : (byte)entry;
            Require(n <= 11);
            c.Predictor += entry == 0 ? Signed(n) : entry >> 16;
            Require(c.Predictor is >= -32768 and <= 32767);
            block[0] = Coefficient(c.Predictor << _low);
            if (!_progressive)
            {
                SequentialAc(c.Ac!, block);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int Combined(Huffman table)
        {
            if (_available < 10)
            {
                Fill();
                if (_available < 10)
                {
                    return 0;
                }
            }

            int entry = table.Combined[(_bits >> (_available - 10)) & 1023];
            _available -= (entry >> 8) & 255;
            return entry;
        }

        private void SequentialAc(Huffman table, scoped Span<short> block)
        {
            int k = 1;
            while (k < 64)
            {
                int entry = Combined(table);
                if (entry != 0)
                {
                    if ((byte)entry == 0)
                    {
                        return;
                    }

                    k += (entry >> 4) & 15;
                    Require(k < 64);
                    block[Zigzag[k++]] = (short)(entry >> 16);
                    continue;
                }

                int symbol = Symbol(table);
                if (symbol == 0)
                {
                    return;
                }

                int n = symbol & 15;
                k += symbol >> 4;
                Require(k < 64 && (n is >= 1 and <= 10 || symbol == 240));
                block[Zigzag[k++]] = (short)Signed(n);
            }
        }

        private static short Coefficient(int value)
        {
            Require(value is >= short.MinValue and <= short.MaxValue);
            return (short)value;
        }

        // Only -32768 can overflow on refinement. All smaller magnitudes have room for the remaining low bits.
        private void RememberNegativeLimit(Component c, int index, int k)
        {
            if (c.NegativeLimits is null)
            {
                int blocks = c.Columns * c.Rows;
                Charge((long)blocks * sizeof(ulong));
                c.NegativeLimits = new ImageChunks(blocks, sizeof(ulong), allowPadding: false);
            }

            var flags = c.NegativeLimits[index];
            BinaryPrimitives.WriteUInt64LittleEndian(flags, BinaryPrimitives.ReadUInt64LittleEndian(flags) | (1UL << k));
        }

        private void Refine(scoped Span<byte> block, int k, Component c, int index)
        {
            int bit = Take(1) << _low;
            if (bit == 0)
            {
                return;
            }

            int offset = _layout.ByteOffsets[k];
            if (offset < 0)
            {
                Require(c.NegativeLimits is null ||
                    (BinaryPrimitives.ReadUInt64LittleEndian(c.NegativeLimits[index]) & (1UL << k)) == 0);
                return;
            }

            var data = block[offset..];
            short value = BinaryPrimitives.ReadInt16LittleEndian(data);
            BinaryPrimitives.WriteInt16LittleEndian(data, Coefficient(value + (value < 0 ? -bit : bit)));
        }
    }
}
