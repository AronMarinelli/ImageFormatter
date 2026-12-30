using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.WebP;

internal static class Transform
{
    private static void Transpose(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        var ab = Sse2.UnpackLow(a, b).AsInt64();
        var cd = Sse2.UnpackLow(c, d).AsInt64();
        var ef = Sse2.UnpackHigh(a, b).AsInt64();
        var gh = Sse2.UnpackHigh(c, d).AsInt64();
        a = Sse2.UnpackLow(ab, cd).AsInt32();
        b = Sse2.UnpackHigh(ab, cd).AsInt32();
        c = Sse2.UnpackLow(ef, gh).AsInt32();
        d = Sse2.UnpackHigh(ef, gh).AsInt32();
    }

    private static void Store(Span<int> data, Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d)
    {
        a.CopyTo(data);
        b.CopyTo(data[4..]);
        c.CopyTo(data[8..]);
        d.CopyTo(data[12..]);
    }

    internal static void Forward(Span<int> data, bool simd)
    {
        if (simd)
        {
            var a = Vector128.Create(data[..4]);
            var b = Vector128.Create(data[4..8]);
            var c = Vector128.Create(data[8..12]);
            var d = Vector128.Create(data[12..16]);
            var p = (a + d + b + c) * 64;
            var q = ((a - d) * 5352 + (b - c) * 2217 + Vector128.Create(32)) >> 6;
            var r = (a + d - b - c) * 64;
            var s = ((a - d) * 2217 - (b - c) * 5352 + Vector128.Create(32)) >> 6;
            if (Sse2.IsSupported)
            {
                Transpose(ref p, ref q, ref r, ref s);
                a = (p + s + q + r + Vector128.Create(64)) >> 7;
                b = ((p - s) * 5352 + (q - r) * 2217 + Vector128.Create(262144)) >> 19;
                c = (p + s - q - r + Vector128.Create(64)) >> 7;
                d = ((p - s) * 2217 - (q - r) * 5352 + Vector128.Create(262144)) >> 19;
                Transpose(ref a, ref b, ref c, ref d);
                Store(data, a, b, c, d);
                return;
            }
            Store(data, p, q, r, s);
        }
        else
        {
            for (int i = 0; i < 4; i++)
            {
                int a = data[i], b = data[i + 4], c = data[i + 8], d = data[i + 12];
                data[i] = (a + d + b + c) * 64;
                data[i + 4] = ((a - d) * 5352 + (b - c) * 2217 + 32) >> 6;
                data[i + 8] = (a + d - b - c) * 64;
                data[i + 12] = ((a - d) * 2217 - (b - c) * 5352 + 32) >> 6;
            }
        }

        for (int i = 0; i < 16; i += 4)
        {
            int a = data[i], b = data[i + 1], c = data[i + 2], d = data[i + 3];
            data[i] = (a + d + b + c + 64) >> 7;
            data[i + 1] = (int)(((long)(a - d) * 5352 + (b - c) * 2217 + 262144) >> 19);
            data[i + 2] = (a + d - b - c + 64) >> 7;
            data[i + 3] = ((a - d) * 2217 - (b - c) * 5352 + 262144) >> 19;
        }
    }

    internal static void Walsh(Span<int> data, bool inverse)
    {
        for (int step = 4; step >= 1; step /= 4)
        {
            for (int i = 0; i < 4; i++)
            {
                int j = step == 4 ? i : i * 4;
                int a = data[j], b = data[j + step], c = data[j + 2 * step], d = data[j + 3 * step];
                data[j] = a + b + c + d;
                data[j + step] = a + b - c - d;
                data[j + 2 * step] = a - b - c + d;
                data[j + 3 * step] = a - b + c - d;
            }
        }

        for (int i = 0; i < 16; i++)
        {
            data[i] = inverse ? (data[i] + 3) >> 3 : (data[i] + 1) >> 1;
        }
    }

    // RFC 6386 14.3–14.5 and 20.8.
    internal static void Inverse(Span<int> data, bool simd)
    {
        if (simd)
        {
            var a = Vector128.Create(data[..4]);
            var b = Vector128.Create(data[4..8]);
            var c = Vector128.Create(data[8..12]);
            var d = Vector128.Create(data[12..16]);
            var x = ((b * 35468) >> 16) - ((d * 85627) >> 16);
            var y = ((b * 85627) >> 16) + ((d * 35468) >> 16);
            var p = a + c + y;
            var q = a - c + x;
            var r = a - c - x;
            var s = a + c - y;
            if (Sse2.IsSupported)
            {
                Transpose(ref p, ref q, ref r, ref s);
                x = ((q * 35468) >> 16) - ((s * 85627) >> 16);
                y = ((q * 85627) >> 16) + ((s * 35468) >> 16);
                a = p + r + y;
                b = p - r + x;
                c = p - r - x;
                d = p + r - y;
                Transpose(ref a, ref b, ref c, ref d);
                Store(data, a, b, c, d);
                return;
            }
            Store(data, p, q, r, s);
        }
        for (int step = simd ? 1 : 4; step >= 1; step /= 4)
        {
            for (int i = 0; i < 4; i++)
            {
                int j = step == 4 ? i : i * 4;
                int a = data[j], b = data[j + step], c = data[j + 2 * step], d = data[j + 3 * step];
                int x = (b * 35468 >> 16) - (d * 85627 >> 16);
                int y = (b * 85627 >> 16) + (d * 35468 >> 16);
                data[j] = a + c + y;
                data[j + step] = a - c + x;
                data[j + 2 * step] = a - c - x;
                data[j + 3 * step] = a + c - y;
            }
        }
    }

    private static bool BelowThreshold(ReadOnlySpan<int> block, int threshold)
    {
        var a = Vector128.Abs(Vector128.Create(block[..4]).WithElement(0, 0));
        var b = Vector128.Abs(Vector128.Create(block[4..8]));
        var c = Vector128.Abs(Vector128.Create(block[8..12]));
        var d = Vector128.Abs(Vector128.Create(block[12..16]));
        var largest = Vector128.Max(Vector128.Max(a, b), Vector128.Max(c, d));
        return Vector128.LessThanAll(largest, Vector128.Create(threshold));
    }

    internal static bool Quantize(Span<int> data, Span<int> levels, int dc, int ac, bool simd)
    {
        ReadOnlySpan<byte> order = [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
        int first = data[0];
        int magnitude = (Math.Abs(first) + dc / 2) / dc;
        levels[0] = first < 0 ? -magnitude : magnitude;
        data[0] = levels[0] * dc;
        int threshold = Math.Min((3 * ac + 3) / 4, (ac + 1) / 2 + 11);
        if (simd && BelowThreshold(data[..16], threshold))
        {
            levels[1..16].Clear();
            data[1..16].Clear();
            return false;
        }

        int any = 0;
        for (int i = 1; i < 16; i++)
        {
            int j = order[i], value = data[j];
            int level = Math.Abs(value) < threshold ? 0 : (Math.Abs(value) + ac / 2) / ac;
            any |= level;
            levels[i] = value < 0 ? -level : level;
            data[j] = levels[i] * ac;
        }
        return any != 0;
    }
}
