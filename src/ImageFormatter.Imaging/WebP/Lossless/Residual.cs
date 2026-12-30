using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.WebP.Lossless;

internal static class Residual
{
    internal static void Color(Span<byte> pixels, int red, int blue, bool vector)
    {
        var i = 0;
        if (vector && Vector128.IsHardwareAccelerated)
        {
            var factors = Vector128.Create((short)blue, (short)red, (short)blue, (short)red,
                (short)blue, (short)red, (short)blue, (short)red);
            for (; i <= pixels.Length - 16; i += 16)
            {
                var block = Vector128.Create((ReadOnlySpan<byte>)pixels[i..]);
                var g = Vector128.Shuffle(block, Vector128.Create((byte)255, 1, 255, 1, 255, 5, 255, 5, 255, 9, 255, 9, 255, 13, 255, 13)).AsInt16() >> 8;
                var delta = ((g * factors) >> 5) & Vector128.Create((short)255);
                (block - delta.AsByte()).CopyTo(pixels[i..]);
            }
        }
        for (; i < pixels.Length; i += 4)
        {
            var g = (sbyte)pixels[i + 1];
            pixels[i] -= (byte)((blue * g) >> 5);
            pixels[i + 2] -= (byte)((red * g) >> 5);
        }
    }

    private static Vector128<byte> Estimate(Vector128<byte> left, Vector128<byte> top, Vector128<byte> corner, int mode)
    {
        if (mode == 1) { return left; }
        if (mode == 2) { return top; }
        if (mode == 7) { return (left & top) + (((left ^ top).AsUInt16() >> 1).AsByte() & Vector128.Create((byte)127)); }
        var positive = Sse2.SubtractSaturate(top, corner);
        var negative = Sse2.SubtractSaturate(corner, top);
        return Sse2.SubtractSaturate(Sse2.AddSaturate(left, positive), negative);
    }

    private static int Cost(Vector128<byte> a, Vector128<byte> b)
    {
        var mask = Vector128.Create(0xff00).AsByte();
        var sums = Sse2.SumAbsoluteDifferences(a & mask, b & mask);
        return sums[0] + sums[4];
    }

    internal static void Score(ReadOnlySpan<byte> data, int start, int end, int stride, Span<int> costs, bool vector)
    {
        var i = start;
        if (vector && Sse2.IsSupported)
        {
            for (; i <= end - 16; i += 16)
            {
                var block = Vector128.Create(data[i..]);
                var left = Vector128.Create(data[(i - 4)..]);
                var top = Vector128.Create(data[(i - stride)..]);
                var corner = Vector128.Create(data[(i - stride - 4)..]);
                costs[0] += Cost(block, Estimate(left, top, corner, 12));
                costs[1] += Cost(block, Estimate(left, top, corner, 7));
                costs[2] += Cost(block, left);
                costs[3] += Cost(block, top);
            }
        }
        for (; i < end; i += 4)
        {
            var p = data[i + 1];
            var left = data[i - 3];
            var top = data[i - stride + 1];
            var corner = data[i - stride - 3];
            costs[0] += Math.Abs(p - Math.Clamp(left + top - corner, 0, 255));
            costs[1] += Math.Abs(p - (left + top) / 2);
            costs[2] += Math.Abs(p - left);
            costs[3] += Math.Abs(p - top);
        }
    }

    internal static void Predict(ReadOnlySpan<byte> data, Span<byte> output, int start, int end, int stride, int mode, bool vector)
    {
        var i = start;
        if (vector && Sse2.IsSupported)
        {
            for (; i <= end - 16; i += 16)
            {
                var block = Vector128.Create(data[i..]);
                var left = Vector128.Create(data[(i - 4)..]);
                var top = Vector128.Create(data[(i - stride)..]);
                var corner = Vector128.Create(data[(i - stride - 4)..]);
                (block - Estimate(left, top, corner, mode)).CopyTo(output[i..]);
            }
        }
        for (; i < end; i++)
        {
            var left = data[i - 4];
            var top = data[i - stride];
            var estimate = mode switch
            {
                1 => left,
                2 => top,
                7 => (left + top) / 2,
                _ => Math.Clamp(left + top - data[i - stride - 4], 0, 255)
            };
            output[i] = (byte)(data[i] - estimate);
        }
    }
}
