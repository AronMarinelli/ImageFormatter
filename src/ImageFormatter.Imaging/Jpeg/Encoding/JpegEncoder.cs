using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ImageFormatter.Imaging.Jpeg.Encoding;

internal enum JpegEffort { Fast, Thorough }
internal enum JpegSampling { Yuv420, Yuv444 }

internal static class JpegEncoder
{
    internal static void Encode(PlanarImage source, int quality, JpegEffort effort, IBufferWriter<byte> destination,
        CancellationToken cancellationToken, JpegSampling sampling = JpegSampling.Yuv420)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(quality);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quality, 100);
        if (!Enum.IsDefined(effort))
        {
            throw new ArgumentOutOfRangeException(nameof(effort));
        }

        if (!Enum.IsDefined(sampling))
        {
            throw new ArgumentOutOfRangeException(nameof(sampling));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (source.Width > ushort.MaxValue || source.Height > ushort.MaxValue ||
            source.ColorModel is not (ColorModel.Gray or ColorModel.YCbCrFullRange) || source.Alpha != null)
        {
            throw new ArgumentException("Expected opaque Gray or full-range YCbCr within JPEG dimensions.", nameof(source));
        }

        int factor = source.ColorPlanes.Length == 3 && sampling == JpegSampling.Yuv420 ? 2 : 1;
        var components = new Component[source.ColorPlanes.Length];
        for (int i = 0; i < components.Length; i++)
        {
            var plane = source.ColorPlanes[i];
            int divisor = i == 0 ? 1 : factor;
            if (plane.Width != (source.Width + divisor - 1) / divisor || plane.Height != (source.Height + divisor - 1) / divisor)
            {
                throw new ArgumentException("Plane dimensions disagree with sampling.", nameof(source));
            }

            components[i] = new Component(plane, i == 0 ? factor : 1, new ForwardTransform(quality, i != 0));
        }

        try
        {
            foreach (var component in components)
            {
                component.Allocate(cancellationToken);
            }

            var frame = new Frame(components, cancellationToken);
            frame.Encode(effort, destination);
        }
        finally
        {
            foreach (var component in components)
            {
                component.Release();
            }
        }
    }

    [InlineArray(64)]
    private struct Levels
    {
        private short _first;
    }

    private struct Block
    {
        internal Levels Values;
        internal ulong AcMask;
    }

    private sealed class Component(Plane plane, int factor, ForwardTransform transform)
    {
        private const int PageSize = 256;
        private Block[][] _pages = [];
        private int _allocated;

        internal Plane Plane => plane;
        internal ForwardTransform Transform => transform;
        internal int Factor => factor;
        internal int Columns { get; } = (plane.Width + 7) / 8;
        internal int Rows { get; } = (plane.Height + 7) / 8;
        internal float[]? Samples { get; set; }

        internal void Allocate(CancellationToken token)
        {
            _pages = new Block[(Rows * Columns + PageSize - 1) / PageSize][];
            for (; _allocated < _pages.Length; _allocated++)
            {
                token.ThrowIfCancellationRequested();
                int remaining = Rows * Columns - _allocated * PageSize;
                _pages[_allocated] = ArrayPool<Block>.Shared.Rent(Math.Min(remaining, PageSize));
            }
        }

        internal void Release()
        {
            if (Samples != null)
            {
                ArrayPool<float>.Shared.Return(Samples);
            }

            for (int i = 0; i < _allocated; i++)
            {
                ArrayPool<Block>.Shared.Return(_pages[i]);
            }
        }

        internal ref Block At(int index) => ref _pages[index / PageSize][index % PageSize];

        internal void TransformBlocks(int[]? prices, bool saveSamples, CancellationToken token)
        {
            if (saveSamples && Columns * Rows <= 16384)
            {
                Samples = ArrayPool<float>.Shared.Rent(Columns * Rows * 64);
            }

            int index = 0;
            for (int y = 0; y < Rows; y++)
            {
                for (int x = 0; x < Columns; x++)
                {
                    if ((index & 255) == 0)
                    {
                        token.ThrowIfCancellationRequested();
                    }

                    ref var block = ref At(index);
                    var samples = Samples == null ? default : Samples.AsSpan(index * 64, 64);
                    if (prices != null && !samples.IsEmpty)
                    {
                        block.AcMask = transform.Refine(samples, block.Values, prices, block.AcMask);
                    }
                    else
                    {
                        block.AcMask = transform.Compute(plane, x * 8, y * 8, block.Values, prices, Vector256.IsHardwareAccelerated, samples);
                    }

                    index++;
                }
            }
        }
    }

    private sealed class Scan(int component, int start, int end)
    {
        internal int Component => component;
        internal int Start => start;
        internal int End => end;
        internal ulong Band { get; } = (ulong.MaxValue >> (63 - end)) & (ulong.MaxValue << Math.Max(start, 1));
        internal Huffman[] Dc { get; } = [new(), new()];
        internal Huffman[] Ac { get; } = [new(), new()];

        internal IEnumerable<(Huffman Table, int Id)> Tables()
        {
            for (int i = 0; i < 2; i++)
            {
                if (Dc[i].Symbols.Count > 0)
                {
                    yield return (Dc[i], i);
                }

                if (Ac[i].Symbols.Count > 0)
                {
                    yield return (Ac[i], 16 + i);
                }
            }
        }
    }

    private sealed class Frame(Component[] components, CancellationToken token)
    {
        internal void Encode(JpegEffort effort, IBufferWriter<byte> destination)
        {
            var sequential = new Scan(-1, 0, 63);
            var dc = new Scan(-1, 0, 0);
            List<Scan> progressive = [dc, new(0, 1, 5)];
            for (int i = 1; i < components.Length; i++)
            {
                progressive.Add(new(i, 1, 63));
            }

            progressive.Add(new(0, 6, 63));
            bool thorough = effort == JpegEffort.Thorough;
            Huffman[] pilot = thorough ? [new(), new()] : [];
            // Only interleaved scans include whole dummy blocks at MCU edges.
            var luma = components[0];
            if (luma.Factor == 2)
            {
                int padded = ((luma.Columns + 1) & ~1) * ((luma.Rows + 1) & ~1);
                int dummy = padded - luma.Columns * luma.Rows;
                sequential.Ac[0].Frequency[0] = dummy;
                if (thorough)
                {
                    pilot[0].Frequency[0] = dummy;
                }
            }

            for (int i = 0; i < components.Length; i++)
            {
                var plane = components[i];
                plane.TransformBlocks(null, thorough, token);
                if (thorough)
                {
                    CountPilot(plane, pilot[Math.Min(i, 1)].Frequency);
                }
            }

            foreach (var table in pilot)
            {
                if (table.Frequency.Any(n => n > 0))
                {
                    table.Build();
                }
            }

            for (int i = 0; i < components.Length; i++)
            {
                int index = Math.Min(i, 1);
                var plane = components[i];
                if (thorough)
                {
                    plane.TransformBlocks(pilot[index].Length, false, token);
                }

                CountBands(plane, sequential.Ac[index].Frequency, progressive[i + 1].Ac[index].Frequency,
                    i == 0 ? progressive[^1].Ac[0].Frequency : null);
            }

            Interleaved(dc, null);
            for (int i = 0; i < Math.Min(components.Length, 2); i++)
            {
                dc.Dc[i].Build();
                sequential.Dc[i] = dc.Dc[i];
                sequential.Ac[i].Build();
            }

            for (int i = 1; i < progressive.Count; i++)
            {
                var scan = progressive[i];
                scan.Ac[Math.Min(1, scan.Component)].Build();
            }

            WriteSmallest([sequential], progressive, destination);
        }

        private void CountPilot(Component plane, long[] counts)
        {
            for (int index = 0; index < plane.Rows * plane.Columns; index++)
            {
                if ((index & 255) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                ref var block = ref plane.At(index);
                int position = 1;
                for (ulong mask = block.AcMask; mask != 0; mask &= mask - 1)
                {
                    int k = BitOperations.TrailingZeroCount(mask);
                    Count(counts, k - position, Category(block.Values[k]));
                    position = k + 1;
                }

                if (position <= 63)
                {
                    counts[0]++;
                }
            }
        }

        private void CountBands(Component plane, long[] sequential, long[] first, long[]? tail)
        {
            int lowRun = 0;
            int highRun = 0;
            int end = tail == null ? 63 : 5;
            ulong band = ulong.MaxValue >> (63 - end);
            for (int index = 0; index < plane.Rows * plane.Columns; index++)
            {
                if ((index & 255) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                ref var block = ref plane.At(index);
                int position = CountBand(in block, block.AcMask & band, 1, end, 1, first, sequential, ref lowRun);
                if (tail != null)
                {
                    position = CountBand(in block, block.AcMask & ~band, 6, 63, position, tail, sequential, ref highRun);
                }

                if (position <= 63)
                {
                    sequential[0]++;
                }
            }

            FlushRun(first, ref lowRun);
            if (tail != null)
            {
                FlushRun(tail, ref highRun);
            }
        }

        private static int CountBand(in Block block, ulong mask, int start, int end, int position,
            long[] bandCounts, long[] sequential, ref int eob)
        {
            if (mask != 0)
            {
                FlushRun(bandCounts, ref eob);
                do
                {
                    int k = BitOperations.TrailingZeroCount(mask);
                    int size = Category(block.Values[k]);
                    Count(bandCounts, k - start, size);
                    Count(sequential, k - position, size);
                    start = position = k + 1;
                    mask &= mask - 1;
                } while (mask != 0);
            }

            if (start <= end)
            {
                eob++;
                if (eob == 32767)
                {
                    FlushRun(bandCounts, ref eob);
                }
            }

            return position;
        }

        private static void FlushRun(long[] counts, ref int run)
        {
            if (run != 0)
            {
                counts[int.Log2(run) << 4]++;
                run = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Count(long[] counts, int zeros, int size)
        {
            if (zeros >= 16)
            {
                counts[240] += zeros >> 4;
            }

            counts[((zeros & 15) << 4) + size]++;
        }

        private static int Category(int value)
        {
            int sign = value >> 31;
            return 32 - int.LeadingZeroCount((value ^ sign) - sign);
        }

        private void WriteSmallest(List<Scan> baseline, List<Scan> progressive, IBufferWriter<byte> destination)
        {
            long sequential = Write(baseline, null, estimate: true);
            long spectral = Write(progressive, null, estimate: true);
            bool preferProgressive = spectral < sequential;
            var first = preferProgressive ? progressive : baseline;
            var second = preferProgressive ? baseline : progressive;
            long bound = Math.Min(sequential, spectral);
            // Each entropy byte needs at most one stuffed byte (T.81 F.1.2.3).
            byte[]? buffer = bound <= 524288 ? ArrayPool<byte>.Shared.Rent((int)bound * 2) : null;
            try
            {
                long actual = Write(first, null, buffer: buffer);
                long other = Math.Max(sequential, spectral);
                if (actual > other || (actual == other && preferProgressive))
                {
                    other = Write(second, null);
                }

                if (actual > other || (actual == other && preferProgressive))
                {
                    Write(second, destination);
                }
                else if (buffer == null)
                {
                    Write(first, destination);
                }
                else
                {
                    for (int offset = 0; offset < actual; offset += 4096)
                    {
                        token.ThrowIfCancellationRequested();
                        destination.Write(buffer.AsSpan(offset, Math.Min(4096, (int)actual - offset)));
                    }
                }
            }
            finally
            {
                if (buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        private long Write(List<Scan> scans, IBufferWriter<byte>? destination, bool estimate = false, byte[]? buffer = null)
        {
            var output = new JpegOutput(destination, buffer);
            long entropyBytes = 0;
            output.Word(0xffd8);
            output.Word(0xffe0);
            output.Word(16);
            foreach (byte value in "JFIF\0"u8)
            {
                output.Put(value);
            }

            output.Word(0x102);
            output.Put(0);
            output.Word(1);
            output.Word(1);
            output.Word(0);

            int count = components.Length;
            int tables = Math.Min(2, count);
            output.Word(0xffdb);
            output.Word(2 + tables * 65);
            for (int i = 0; i < tables; i++)
            {
                output.Put(i);
                foreach (byte step in components[i].Transform.Steps)
                {
                    output.Put(step);
                }
            }

            output.Word(scans.Count == 1 ? 0xffc0 : 0xffc2);
            output.Word(8 + 3 * count);
            output.Put(8);
            output.Word(components[0].Plane.Height);
            output.Word(components[0].Plane.Width);
            output.Put(count);
            for (int i = 0; i < count; i++)
            {
                output.Put(i + 1);
                output.Put(17 * components[i].Factor);
                output.Put(Math.Min(i, 1));
            }

            foreach (var scan in scans)
            {
                output.Word(0xffc4);
                output.Word(2 + scan.Tables().Sum(t => 17 + t.Table.Symbols.Count));
                foreach (var (table, id) in scan.Tables())
                {
                    output.Put(id);
                    for (int i = 1; i <= 16; i++)
                    {
                        output.Put(table.Counts[i]);
                    }

                    foreach (int symbol in table.Symbols)
                    {
                        output.Put(symbol);
                    }
                }

                int channels = scan.Component < 0 ? count : 1;
                output.Word(0xffda);
                output.Word(6 + channels * 2);
                output.Put(channels);
                for (int i = 0; i < channels; i++)
                {
                    int channel = scan.Component < 0 ? i : scan.Component;
                    output.Put(channel + 1);
                    output.Put(channel == 0 ? 0 : scan.Start > 0 ? 1 : scan.End == 0 ? 16 : 17);
                }

                output.Put(scan.Start);
                output.Put(scan.End);
                output.Put(0);
                if (estimate)
                {
                    long bits = 0;
                    foreach (var (table, id) in scan.Tables())
                    {
                        foreach (int symbol in table.Symbols)
                        {
                            int extra = id < 16 || (symbol & 15) != 0 ? symbol & 15 : symbol == 240 ? 0 : symbol >> 4;
                            bits += table.Frequency[symbol] * (table.Length[symbol] + extra);
                        }
                    }

                    entropyBytes += (bits + 7) / 8;
                }
                else
                {
                    if (scan.Start == 0)
                    {
                        Interleaved(scan, output);
                    }
                    else
                    {
                        Spectral(scan, output);
                    }

                    output.Align();
                }
            }

            output.Word(0xffd9);
            output.Flush();
            return output.Size + entropyBytes;
        }

        private void Spectral(Scan scan, JpegOutput output)
        {
            int eob = 0;
            var plane = components[scan.Component];
            var ac = scan.Ac[Math.Min(1, scan.Component)];
            for (int index = 0; index < plane.Rows * plane.Columns; index++)
            {
                if ((index & 255) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                WriteAc(output, ac, in plane.At(index), scan, ref eob);
            }

            if (eob > 0)
            {
                EndRun(output, ac, eob);
            }
        }

        private void Interleaved(Scan scan, JpegOutput? output)
        {
            int eob = 0;
            Span<int> predictor = stackalloc int[3];
            predictor.Clear();
            var grid = components[0];
            int step = grid.Factor;
            Block dummy = default;
            for (int y = 0; y * step < grid.Rows; y++)
            {
                for (int x = 0; x * step < grid.Columns; x++)
                {
                    if ((x & 127) == 0)
                    {
                        token.ThrowIfCancellationRequested();
                    }

                    for (int i = 0; i < components.Length; i++)
                    {
                        int index = Math.Min(i, 1);
                        var component = components[i];
                        int n = component.Factor;
                        for (int j = 0; j < n * n; j++)
                        {
                            int bx = x * n + (j & 1);
                            int by = y * n + (j >> 1);
                            ref var block = ref dummy;
                            if (bx >= component.Columns || by >= component.Rows)
                            {
                                dummy.Values[0] = (short)predictor[i];
                            }
                            else
                            {
                                block = ref component.At(by * component.Columns + bx);
                            }

                            int delta = block.Values[0] - predictor[i];
                            predictor[i] = block.Values[0];
                            if (output == null)
                            {
                                scan.Dc[index].Frequency[Category(delta)]++;
                            }
                            else
                            {
                                Amplitude(output, scan.Dc[index], 0, delta);
                                if (scan.End != 0)
                                {
                                    WriteAc(output, scan.Ac[index], in block, scan, ref eob);
                                }
                            }
                        }
                    }
                }
            }
        }

        private static void WriteAc(JpegOutput output, Huffman table, in Block block, Scan scan, ref int eob)
        {
            ulong mask = block.AcMask & scan.Band;
            int position = Math.Max(1, scan.Start);
            if (mask != 0 && eob > 0)
            {
                EndRun(output, table, eob);
                eob = 0;
            }

            while (mask != 0)
            {
                int k = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                int zeros = k - position;
                while (zeros >= 16)
                {
                    output.Bits(table.Code[240], table.Length[240]);
                    zeros -= 16;
                }

                Amplitude(output, table, zeros, block.Values[k]);
                position = k + 1;
            }

            if (position <= scan.End)
            {
                eob++;
                if (eob == 32767 || scan.Start == 0)
                {
                    EndRun(output, table, eob);
                    eob = 0;
                }
            }
        }

        private static void EndRun(JpegOutput output, Huffman table, int count)
        {
            int bits = int.Log2(count);
            int symbol = bits << 4;
            output.Bits((table.Code[symbol] << bits) | (count - (1 << bits)), table.Length[symbol] + bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Amplitude(JpegOutput output, Huffman table, int zeros, int value)
        {
            int size = Category(value);
            int symbol = zeros * 16 + size;
            int amplitude = (value + (value >> 31)) & ((1 << size) - 1);
            output.Bits((table.Code[symbol] << size) | amplitude, table.Length[symbol] + size);
        }
    }
}
