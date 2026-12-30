using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.Processing;

internal static class SampleRows
{
    internal static void FullRange(Span<byte> row, int range, bool vectorize)
    {
        int x = 0;
        if (vectorize && Avx2.IsSupported)
        {
            // For x in [0,range], x + round(x*f/32768) equals round(255*x/range).
            var factor = Vector256.Create((short)(range == 219 ? 5386 : 4535));
            for (; x <= row.Length - 32; x += 32)
            {
                var values = Avx2.SubtractSaturate(Vector256.Create((ReadOnlySpan<byte>)row[x..]), Vector256.Create((byte)16));
                var lo = Avx2.UnpackLow(values, Vector256<byte>.Zero).AsInt16();
                var hi = Avx2.UnpackHigh(values, Vector256<byte>.Zero).AsInt16();
                lo += Avx2.MultiplyHighRoundScale(lo, factor);
                hi += Avx2.MultiplyHighRoundScale(hi, factor);
                Avx2.PackUnsignedSaturate(lo, hi).CopyTo(row[x..]);
            }
        }
        for (; x < row.Length; x++)
        {
            row[x] = (byte)Math.Clamp(((row[x] - 16) * 255 + range / 2) / range, 0, 255);
        }
    }

    internal static void Flatten(ReadOnlySpan<byte> samples, ReadOnlySpan<byte> alpha, Span<byte> output, byte matte, bool vectorize)
    {
        int x = 0;
        if (vectorize && Vector.IsHardwareAccelerated)
        {
            var background = new Vector<ushort>(matte);
            for (; x <= output.Length - Vector<byte>.Count; x += Vector<byte>.Count)
            {
                var a = new Vector<byte>(alpha[x..]);
                var v = new Vector<byte>(samples[x..]);
                var low = Blend(Vector.WidenLower(v), Vector.WidenLower(a), background);
                var high = Blend(Vector.WidenUpper(v), Vector.WidenUpper(a), background);
                Vector.Narrow(low, high).CopyTo(output[x..]);
            }
        }
        for (; x < output.Length; x++)
        {
            output[x] = (byte)((samples[x] * alpha[x] + (255 - alpha[x]) * matte + 127) / 255);
        }
    }

    private static Vector<ushort> Blend(Vector<ushort> v, Vector<ushort> a, Vector<ushort> background)
    {
        var value = v * a + (new Vector<ushort>(255) - a) * background + new Vector<ushort>(128);
        return (value + (value >> 8)) >> 8;
    }

    internal static void Half(ReadOnlySpan<byte> top, ReadOnlySpan<byte> bottom, ReadOnlySpan<byte> a,
        ReadOnlySpan<byte> b, Span<byte> output, bool vectorize)
    {
        int x = 0;
        if (vectorize && Vector.IsHardwareAccelerated)
        {
            int n = Vector<byte>.Count;
            for (; x <= top.Length - 2 * n; x += 2 * n)
            {
                var lo = Pairs(top, bottom, a, b, x);
                var hi = Pairs(top, bottom, a, b, x + n);
                Vector.Narrow(lo, hi).CopyTo(output[(x / 2)..]);
            }
        }
        for (; x < top.Length; x += 2)
        {
            int next = Math.Min(x + 1, top.Length - 1);
            if (a.IsEmpty)
            {
                output[x / 2] = (byte)((top[x] + top[next] + bottom[x] + bottom[next] + 2) / 4);
                continue;
            }
            int weight = a[x] + a[next] + b[x] + b[next];
            int sum = top[x] * a[x] + top[next] * a[next] + bottom[x] * b[x] + bottom[next] * b[next];
            output[x / 2] = weight == 0 ? (byte)128 : (byte)((sum + weight / 2) / weight);
        }
    }

    private static Vector<ushort> Pairs(ReadOnlySpan<byte> top, ReadOnlySpan<byte> bottom, ReadOnlySpan<byte> a,
        ReadOnlySpan<byte> b, int x)
    {
        var first = Vector.AsVectorUInt16(new Vector<byte>(top[x..]));
        var second = Vector.AsVectorUInt16(new Vector<byte>(bottom[x..]));
        var mask = new Vector<ushort>(255);
        if (a.IsEmpty)
        {
            return ((first & mask) + (first >> 8) + (second & mask) + (second >> 8) + new Vector<ushort>(2)) >> 2;
        }
        var alpha = Vector.AsVectorUInt16(new Vector<byte>(a[x..]));
        var beta = Vector.AsVectorUInt16(new Vector<byte>(b[x..]));
        var weight = (alpha & mask) + (alpha >> 8) + (beta & mask) + (beta >> 8);
        var t0 = (first & mask) * (alpha & mask);
        var t1 = (first >> 8) * (alpha >> 8);
        var b0 = (second & mask) * (beta & mask);
        var b1 = (second >> 8) * (beta >> 8);
        var low = Vector.WidenLower(t0) + Vector.WidenLower(t1) + Vector.WidenLower(b0) + Vector.WidenLower(b1);
        var high = Vector.WidenUpper(t0) + Vector.WidenUpper(t1) + Vector.WidenUpper(b0) + Vector.WidenUpper(b1);
        return Vector.Narrow(Average(low, Vector.WidenLower(weight)), Average(high, Vector.WidenUpper(weight)));
    }

    private static Vector<uint> Average(Vector<uint> sum, Vector<uint> weight)
    {
        // Numerators are exact in binary32. A nonintegral quotient is at least 1/1020 from an integer.
        var numerator = Vector.ConvertToSingle(Vector.AsVectorInt32(sum + (weight >> 1)));
        var denominator = Vector.ConvertToSingle(Vector.AsVectorInt32(Vector.Max(weight, Vector<uint>.One)));
        return Vector.ConditionalSelect(Vector.Equals(weight, Vector<uint>.Zero), new Vector<uint>(128),
            Vector.AsVectorUInt32(Vector.ConvertToInt32(numerator / denominator)));
    }
}
