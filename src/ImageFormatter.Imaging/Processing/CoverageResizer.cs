using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Processing;

internal static class CoverageResizer
{
    internal static void Resize(PlanarImage source, Plane[] planes, Plane alpha, Axis horizontal, Axis vertical,
        bool transpose, bool vectorize, CancellationToken token)
    {
        using var rows = new PlaneResizer.ExpandedRows(source, vectorize);
        if (transpose)
        {
            VerticalFirst(source, rows, planes, alpha, horizontal, vertical, vectorize, token);
            return;
        }
        int width = alpha.Width;
        int tile = Tile(width, source.Height, planes.Length + 1, vertical.Support);
        var packed = tile == width ? PackedAxis.Create(horizontal, source.Width, vectorize) : null;
        for (int left = 0; left < width; left += tile)
        {
            HorizontalFirst(source, rows, planes, alpha, horizontal, vertical, packed, left,
                Math.Min(tile, width - left), vectorize, token);
        }
    }

    /// <summary>Bytes held besides the source and the result. Pooled arrays can be twice the requested length.</summary>
    internal static long WorkingBytes(int sourceWidth, int sourceHeight, int width, int channels, int support, bool transpose)
    {
        const int expandedRow = 1 + sizeof(int);
        long accumulators = 2L * sizeof(double) * channels;
        if (transpose)
        {
            return sourceWidth * (accumulators + expandedRow);
        }
        long tile = Tile(width, sourceHeight, channels, support);
        return (((tile * 4 * channels) + 63) & ~63L) * support + (tile * accumulators) + ((long)sourceWidth * expandedRow);
    }

    private static int Tile(int width, int sourceHeight, int channels, int support)
    {
        long bytes = ((width * 8L + 63) & ~63L) * sourceHeight;
        // Two additional float rows cover the double accumulators. A single column always fits the padded row.
        long rowBudget = bytes / (support + 2L) & ~63L;
        return (int)Math.Clamp(rowBudget / (4 * channels), 1, width);
    }

    private static void HorizontalFirst(PlanarImage source, PlaneResizer.ExpandedRows rows, Plane[] planes, Plane alpha,
        Axis horizontal, Axis vertical, PackedAxis? packed, int left, int width, bool vectorize, CancellationToken token)
    {
        int height = alpha.Height, channels = planes.Length + 1;
        using var cache = new Plane(width * 4 * channels, vertical.Support);
        double[] buffer = ArrayPool<double>.Shared.Rent(width * channels);
        try
        {
            Span<double> sums = buffer.AsSpan(0, width * channels);
            int next = 0;
            for (int y = 0; y < height; y++)
            {
                var window = vertical.Windows[y];
                bool fuse = vectorize && Avx.IsSupported && window.Count <= 6 && channels == 4 && width == alpha.Width && width % 4 == 0;
                if (!fuse) { sums.Clear(); }
                for (int j = 0; j < window.Count; j++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = window.First + j;
                    var row = cache.Row(index % cache.Height);
                    if (index >= next)
                    {
                        next = index + 1;
                        var opacity = source.Alpha!.Row(index);
                        for (int i = 0; i < channels; i++)
                        {
                            var output = row.Slice(i * width * 4, width * 4);
                            var samples = i == 0 ? opacity : rows.Read(i - 1, index);
                            ReadOnlySpan<byte> mask = i == 0 ? default : opacity;
                            if (packed != null)
                            {
                                packed.Weighted(samples, mask, output);
                            }
                            else
                            {
                                Horizontal(samples, mask, output, horizontal, left, vectorize, token);
                            }
                        }
                    }
                    if (!fuse) { Accumulate(row, vertical.Weights[window.Offset + j], sums, vectorize); }
                }
                if (fuse)
                {
                    ShortWindow(cache, planes, alpha, y, vertical);
                    continue;
                }
                var coverage = sums[..width];
                Finish(coverage, default, alpha.Row(y).Slice(left, width), vectorize);
                for (int i = 0; i < planes.Length; i++)
                {
                    Finish(coverage, sums.Slice((i + 1) * width, width), planes[i].Row(y).Slice(left, width), vectorize);
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    private static void Horizontal(ReadOnlySpan<byte> samples, ReadOnlySpan<byte> alpha, Span<byte> output, Axis horizontal,
        int left, bool vectorize, CancellationToken token)
    {
        for (int x = 0; x < output.Length / 4; x++)
        {
            var window = horizontal.Windows[left + x];
            long sum = 0;
            int j = 0;
            if (vectorize && Vector128.IsHardwareAccelerated)
            {
                var high = Vector128<int>.Zero;
                var low = Vector128<int>.Zero;
                for (; j <= window.Count - 4; j += 4)
                {
                    if ((j & 4095) == 4092) { token.ThrowIfCancellationRequested(); }
                    var values = Four(samples[(window.First + j)..]);
                    if (!alpha.IsEmpty) { values *= Four(alpha[(window.First + j)..]); }
                    var coefficients = Vector128.LoadUnsafe(ref horizontal.Weights[window.Offset + j]);
                    high += (values >> 8) * coefficients;
                    low += (values & Vector128.Create(255)) * coefficients;
                }
                sum = (long)Vector128.Sum(high) * 256 + Vector128.Sum(low);
            }
            for (; j < window.Count; j++)
            {
                if ((j & 4095) == 4095) { token.ThrowIfCancellationRequested(); }
                int k = window.First + j;
                int value = samples[k] * (alpha.IsEmpty ? 1 : alpha[k]);
                sum += (long)value * horizontal.Weights[window.Offset + j];
            }
            WriteSingleLittleEndian(output[(4 * x)..], (float)sum / Axis.Unit);
        }
    }

    private static Vector128<int> Four(ReadOnlySpan<byte> values)
    {
        uint data = BitConverter.IsLittleEndian ? ReadUInt32LittleEndian(values) : ReadUInt32BigEndian(values);
        return Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(data).AsByte())).AsInt32();
    }

    private static void Accumulate(ReadOnlySpan<byte> row, int weight, Span<double> sums, bool vectorize)
    {
        int x = 0;
        if (vectorize && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            var samples = MemoryMarshal.Cast<byte, float>(row);
            ref float data = ref MemoryMarshal.GetReference(samples);
            ref double dest = ref MemoryMarshal.GetReference(sums);
            if (Vector256.IsHardwareAccelerated)
            {
                var factor = Vector256.Create((double)weight);
                for (; x <= sums.Length - 8; x += 8)
                {
                    var values = Vector256.LoadUnsafe(ref data, (nuint)x);
                    var a = Vector256.LoadUnsafe(ref dest, (nuint)x) + Vector256.WidenLower(values) * factor;
                    var b = Vector256.LoadUnsafe(ref dest, (nuint)(x + 4)) + Vector256.WidenUpper(values) * factor;
                    a.StoreUnsafe(ref dest, (nuint)x);
                    b.StoreUnsafe(ref dest, (nuint)(x + 4));
                }
            }
            for (; x <= sums.Length - 4; x += 4)
            {
                var values = Vector128.LoadUnsafe(ref data, (nuint)x);
                var a = Vector128.LoadUnsafe(ref dest, (nuint)x) + Vector128.WidenLower(values) * (double)weight;
                var b = Vector128.LoadUnsafe(ref dest, (nuint)(x + 2)) + Vector128.WidenUpper(values) * (double)weight;
                a.StoreUnsafe(ref dest, (nuint)x);
                b.StoreUnsafe(ref dest, (nuint)(x + 2));
            }
        }
        for (; x < sums.Length; x++)
        {
            sums[x] += ReadSingleLittleEndian(row[(4 * x)..]) * (double)weight;
        }
    }

    private static void Finish(ReadOnlySpan<double> weight, ReadOnlySpan<double> sum, Span<byte> result, bool vectorize)
    {
        int x = 0;
        if (vectorize && Avx.IsSupported)
        {
            ref double weights = ref MemoryMarshal.GetReference(weight);
            ref double values = ref MemoryMarshal.GetReference(sum);
            for (; x <= result.Length - 4; x += 4)
            {
                var a = Vector256.LoadUnsafe(ref weights, (nuint)x);
                var v = a * (1.0 / Axis.Unit);
                if (!sum.IsEmpty)
                {
                    var positive = Vector256.GreaterThan(a, Vector256<double>.Zero);
                    var denominator = Vector256.ConditionalSelect(positive, a, Vector256<double>.One);
                    v = (Vector256.LoadUnsafe(ref values, (nuint)x) / denominator) & positive;
                }
                Store(result[x..], v);
            }
        }
        for (; x < result.Length; x++)
        {
            double value = sum.IsEmpty ? weight[x] / Axis.Unit : weight[x] <= 0 ? 0 : sum[x] / weight[x];
            result[x] = (byte)Math.Clamp(value + .5, 0, 255);
        }
    }

    // Register accumulation avoids writing four separate partial sums for each tap.
    private static void ShortWindow(Plane cache, Plane[] planes, Plane alpha, int y, Axis vertical)
    {
        var window = vertical.Windows[y];
        var first = cache.Row(window.First % cache.Height);
        var second = cache.Row((window.First + 1) % cache.Height);
        var third = cache.Row((window.First + 2) % cache.Height);
        var fourth = cache.Row((window.First + 3) % cache.Height);
        var weights = vertical.Weights.AsSpan(window.Offset, window.Count);
        var w0 = Vector256.Create((double)weights[0]);
        var w1 = Vector256.Create(weights.Length > 1 ? (double)weights[1] : 0);
        var w2 = Vector256.Create(weights.Length > 2 ? (double)weights[2] : 0);
        var w3 = Vector256.Create(weights.Length > 3 ? (double)weights[3] : 0);
        var w4 = Vector256.Create(weights.Length > 4 ? (double)weights[4] : 0);
        var w5 = Vector256.Create(weights.Length > 5 ? (double)weights[5] : 0);
        var coverage = alpha.Row(y);
        var red = planes[0].Row(y);
        var green = planes[1].Row(y);
        var blue = planes[2].Row(y);
        int width = alpha.Width;
        ref byte r0 = ref MemoryMarshal.GetReference(first);
        ref byte r1 = ref MemoryMarshal.GetReference(second);
        ref byte r2 = ref MemoryMarshal.GetReference(third);
        ref byte r3 = ref MemoryMarshal.GetReference(fourth);

        ref byte r4 = ref MemoryMarshal.GetReference(cache.Row((window.First + 4) % cache.Height));
        ref byte r5 = ref MemoryMarshal.GetReference(cache.Row((window.First + 5) % cache.Height));
        for (int x = 0; x < width; x += 4)
        {
            var a = Sum(ref r0, ref r1, ref r2, ref r3, x, w0, w1, w2, w3);
            if (weights.Length > 4) { a = Add(a, ref r4, ref r5, x, w4, w5); }
            Store(coverage[x..], a * (1.0 / Axis.Unit));
            var positive = Vector256.GreaterThan(a, Vector256<double>.Zero);
            a = Vector256.ConditionalSelect(positive, a, Vector256<double>.One);
            var r = Sum(ref r0, ref r1, ref r2, ref r3, x + width, w0, w1, w2, w3);
            if (weights.Length > 4) { r = Add(r, ref r4, ref r5, x + width, w4, w5); }
            var g = Sum(ref r0, ref r1, ref r2, ref r3, x + width * 2, w0, w1, w2, w3);
            if (weights.Length > 4) { g = Add(g, ref r4, ref r5, x + width * 2, w4, w5); }
            var b = Sum(ref r0, ref r1, ref r2, ref r3, x + width * 3, w0, w1, w2, w3);
            if (weights.Length > 4) { b = Add(b, ref r4, ref r5, x + width * 3, w4, w5); }
            Store(red[x..], (r / a) & positive);
            Store(green[x..], (g / a) & positive);
            Store(blue[x..], (b / a) & positive);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Add(Vector256<double> sum, ref byte a, ref byte b, int x,
        Vector256<double> w0, Vector256<double> w1)
    {
        nuint offset = (nuint)(4 * x);
        return sum + Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref a, offset).AsSingle()) * w0 +
            Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref b, offset).AsSingle()) * w1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Sum(ref byte a, ref byte b, ref byte c, ref byte d, int x,
        Vector256<double> w0, Vector256<double> w1, Vector256<double> w2, Vector256<double> w3)
    {
        nuint offset = (nuint)(4 * x);
        return Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref a, offset).AsSingle()) * w0 +
            Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref b, offset).AsSingle()) * w1 +
            Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref c, offset).AsSingle()) * w2 +
            Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref d, offset).AsSingle()) * w3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> result, Vector256<double> v)
    {
        v = Vector256.Clamp(v + Vector256.Create(.5), Vector256<double>.Zero, Vector256.Create(255.0));
        var totals = Avx.ConvertToVector128Int32WithTruncation(v);
        var words = Sse2.PackSignedSaturate(totals, totals);
        WriteUInt32LittleEndian(result, Sse2.PackUnsignedSaturate(words, words).AsUInt32().ToScalar());
    }

    // Vertical-first order preserves the original rounding point on tall reductions.
    private static void VerticalFirst(PlanarImage source, PlaneResizer.ExpandedRows rows, Plane[] planes, Plane alpha,
        Axis horizontal, Axis vertical, bool vectorize, CancellationToken token)
    {
        int width = source.Width;
        int length = width * (planes.Length + 1);
        var buffer = ArrayPool<double>.Shared.Rent(length);
        Span<double> coverage = stackalloc double[128];
        Span<double> colors = stackalloc double[128];
        try
        {
            var sums = buffer.AsSpan(0, length);
            for (int y = 0; y < alpha.Height; y++)
            {
                var window = vertical.Windows[y];
                sums.Clear();
                for (int j = 0; j < window.Count; j++)
                {
                    token.ThrowIfCancellationRequested();
                    int v = window.First + j;
                    var mask = source.Alpha!.Row(v);
                    double factor = vertical.Weights[window.Offset + j];
                    AddRow(mask, default, factor, sums[..width], vectorize);
                    for (int i = 0; i < planes.Length; i++)
                    {
                        AddRow(mask, rows.Read(i, v), factor, sums.Slice((i + 1) * width, width), vectorize);
                    }
                }
                for (int left = 0; left < alpha.Width; left += coverage.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(coverage.Length, alpha.Width - left);
                    for (int i = 0; i <= planes.Length; i++)
                    {
                        var input = sums.Slice(i * width, width);
                        var output = i == 0 ? coverage : colors;
                        for (int x = 0; x < count; x++)
                        {
                            output[x] = SecondPass(input, horizontal, horizontal.Windows[left + x], vectorize, token);
                        }
                        var result = (i == 0 ? alpha : planes[i - 1]).Row(y).Slice(left, count);
                        Finish(coverage[..count], i == 0 ? default : colors[..count], result, vectorize);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<double>.Shared.Return(buffer);
        }
    }

    private static double SecondPass(Span<double> sums, Axis axis, Axis.Window taps, bool vectorize, CancellationToken token)
    {
        double sum = 0;
        int j = 0;
        if (vectorize && Vector128.IsHardwareAccelerated)
        {
            for (; j <= taps.Count - 4; j += 4)
            {
                if ((j & 4095) == 4092) { token.ThrowIfCancellationRequested(); }
                int k = taps.First + j;
                var a = Vector128.LoadUnsafe(ref sums[k]) * (1.0 / Axis.Unit);
                var b = Vector128.LoadUnsafe(ref sums[k + 2]) * (1.0 / Axis.Unit);
                var samples = Vector128.Narrow(a, b);
                var factors = Vector128.ConvertToSingle(Vector128.LoadUnsafe(ref axis.Weights[taps.Offset + j]));
                var lo = Vector128.WidenLower(samples) * Vector128.WidenLower(factors);
                var hi = Vector128.WidenUpper(samples) * Vector128.WidenUpper(factors);
                // Retain tap order at ties even when a negative lobe nearly cancels coverage.
                sum = sum + lo[0] + lo[1] + hi[0] + hi[1];
            }
        }
        for (; j < taps.Count; j++)
        {
            if ((j & 4095) == 4095) { token.ThrowIfCancellationRequested(); }
            double sample = (float)(sums[taps.First + j] / Axis.Unit);
            sum += sample * axis.Weights[taps.Offset + j];
        }
        return sum;
    }

    private static void AddRow(ReadOnlySpan<byte> mask, ReadOnlySpan<byte> samples, double factor, Span<double> sums,
        bool vectorize)
    {
        int x = 0;
        if (vectorize && Vector128.IsHardwareAccelerated)
        {
            for (; x <= mask.Length - 8; x += 8)
            {
                var a = Vector128.WidenLower(Vector64.Create(mask[x..]).ToVector128());
                if (!samples.IsEmpty) { a *= Vector128.WidenLower(Vector64.Create(samples[x..]).ToVector128()); }
                var lo = Vector128.ConvertToSingle(Vector128.WidenLower(a).AsInt32());
                var hi = Vector128.ConvertToSingle(Vector128.WidenUpper(a).AsInt32());
                if (Vector256.IsHardwareAccelerated)
                {
                    var v = Vector256.Create(lo, hi);
                    var left = Vector256.Create((ReadOnlySpan<double>)sums[x..]) + Vector256.WidenLower(v) * factor;
                    var right = Vector256.Create((ReadOnlySpan<double>)sums[(x + 4)..]) + Vector256.WidenUpper(v) * factor;
                    left.CopyTo(sums[x..]);
                    right.CopyTo(sums[(x + 4)..]);
                }
                else
                {
                    AddPair(sums[x..], Vector128.WidenLower(lo), factor);
                    AddPair(sums[(x + 2)..], Vector128.WidenUpper(lo), factor);
                    AddPair(sums[(x + 4)..], Vector128.WidenLower(hi), factor);
                    AddPair(sums[(x + 6)..], Vector128.WidenUpper(hi), factor);
                }
            }
        }
        for (; x < mask.Length; x++)
        {
            sums[x] += mask[x] * (samples.IsEmpty ? 1 : samples[x]) * factor;
        }
    }

    private static void AddPair(Span<double> sums, Vector128<double> values, double factor) =>
        (Vector128.Create((ReadOnlySpan<double>)sums) + values * factor).CopyTo(sums);
}
