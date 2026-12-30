using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.Jpeg.Encoding;

internal sealed class ForwardTransform
{
    private static readonly float[] Basis = CreateBasis();
    private readonly float[] _naturalSteps = new float[64];

    internal static ReadOnlySpan<byte> Order =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
    ];

    internal byte[] Steps { get; } = new byte[64];

    internal ForwardTransform(int quality, bool chroma)
    {
        double scale = (100 - quality) / 25.0;
        if (quality < 50)
        {
            scale = 102.0 / (quality + 1);
        }

        for (int i = 0; i < 64; i++)
        {
            int u = Order[i] % 8;
            int v = Order[i] / 8;
            int radiusSquared = u * u + v * v;
            double step = chroma ? 7 + 1.65 * radiusSquared : 5 + 0.62 * radiusSquared;
            Steps[i] = (byte)Math.Clamp(Math.Round(scale * step), 1, 255);
            _naturalSteps[Order[i]] = Steps[i];
        }
    }

    private static float[] CreateBasis()
    {
        var basis = new float[64];
        for (int k = 0; k < 8; k++)
        {
            for (int j = 0; j < 8; j++)
            {
                basis[k * 8 + j] = (float)(k == 0 ? Math.Sqrt(0.125) : 0.5 * Math.Cos(Math.PI * (2 * j + 1) * k / 16));
            }
        }

        return basis;
    }

    internal ulong Compute(Plane plane, int x, int y, Span<short> levels, ReadOnlySpan<int> prices, bool vector, Span<float> saved = default)
    {
        Span<float> samples = stackalloc float[64];
        Span<float> temp = stackalloc float[64];
        ulong mask = 0;
        if (vector && Avx2.IsSupported)
        {
            for (int j = 0; j < 8; j++)
            {
                var row = plane.Row(Math.Min(y + j, plane.Height - 1))[x..];
                if (row.Length >= 8)
                {
                    var bytes = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(row)).AsByte();
                    Vector256.ConvertToSingle(Avx2.ConvertToVector256Int32(bytes) - Vector256.Create(128)).CopyTo(samples[(j * 8)..]);
                }
                else
                {
                    for (int i = 0; i < 8; i++)
                    {
                        samples[j * 8 + i] = row[Math.Min(i, row.Length - 1)] - 128;
                    }
                }
            }

            VectorPass(samples, temp);
            VectorPass(temp, samples);
            Span<short> natural = stackalloc short[64];
            for (int i = 0; i < 64; i += 16)
            {
                var a = Vector256.Create(samples.Slice(i, 8)) / Vector256.Create(_naturalSteps.AsSpan(i, 8));
                var b = Vector256.Create(samples.Slice(i + 8, 8)) / Vector256.Create(_naturalSteps.AsSpan(i + 8, 8));
                var rounded = Vector256.Narrow(Vector256.ConvertToInt32(Vector256.Round(a)), Vector256.ConvertToInt32(Vector256.Round(b)));
                rounded.CopyTo(natural[i..]);
            }

            for (int i = 0; i < 64; i++)
            {
                levels[i] = natural[Order[i]];
            }

            for (int i = 0; i < 64; i += 16)
            {
                var zero = Vector256.Equals(Vector256.Create(levels.Slice(i, 16)), Vector256<short>.Zero);
                mask |= (ulong)Vector256.ExtractMostSignificantBits(~zero) << i;
            }
        }
        else
        {
            for (int j = 0; j < 8; j++)
            {
                var row = plane.Row(Math.Min(y + j, plane.Height - 1));
                for (int i = 0; i < 8; i++)
                {
                    samples[j * 8 + i] = row[Math.Min(x + i, row.Length - 1)] - 128;
                }
            }

            ScalarPass(samples, temp);
            ScalarPass(temp, samples);
            for (int i = 0; i < 64; i++)
            {
                levels[i] = (short)MathF.Round(samples[Order[i]] / Steps[i]);
                if (levels[i] != 0)
                {
                    mask |= 1UL << i;
                }
            }
        }

        if (!saved.IsEmpty)
        {
            samples.CopyTo(saved);
        }

        mask &= ~1UL;
        return prices.IsEmpty ? mask : Refine(samples, levels, prices, mask);
    }

    private static void ScalarPass(ReadOnlySpan<float> input, Span<float> output)
    {
        for (int k = 0; k < 8; k++)
        {
            for (int i = 0; i < 8; i++)
            {
                float sum = 0;
                for (int j = 0; j < 8; j++)
                {
                    sum += input[j * 8 + i] * Basis[k * 8 + j];
                }

                output[i * 8 + k] = sum;
            }
        }
    }

    private static void VectorPass(ReadOnlySpan<float> input, Span<float> output)
    {
        var x0 = Vector256.Create(input.Slice(0, 8));
        var x1 = Vector256.Create(input.Slice(8, 8));
        var x2 = Vector256.Create(input.Slice(16, 8));
        var x3 = Vector256.Create(input.Slice(24, 8));
        var x4 = Vector256.Create(input.Slice(32, 8));
        var x5 = Vector256.Create(input.Slice(40, 8));
        var x6 = Vector256.Create(input.Slice(48, 8));
        var x7 = Vector256.Create(input.Slice(56, 8));
        Span<Vector256<float>> rows = stackalloc Vector256<float>[8];
        for (int k = 0; k < 8; k++)
        {
            int offset = 8 * k;
            rows[k] = x0 * Basis[offset] + x1 * Basis[offset + 1]
                + x2 * Basis[offset + 2] + x3 * Basis[offset + 3]
                + x4 * Basis[offset + 4] + x5 * Basis[offset + 5]
                + x6 * Basis[offset + 6] + x7 * Basis[offset + 7];
        }

        for (int i = 0; i < 8; i += 4)
        {
            var a = Avx.UnpackLow(rows[i], rows[i + 1]);
            var b = Avx.UnpackHigh(rows[i], rows[i + 1]);
            var c = Avx.UnpackLow(rows[i + 2], rows[i + 3]);
            var d = Avx.UnpackHigh(rows[i + 2], rows[i + 3]);
            rows[i] = Avx.Shuffle(a, c, 0x44);
            rows[i + 1] = Avx.Shuffle(a, c, 0xee);
            rows[i + 2] = Avx.Shuffle(b, d, 0x44);
            rows[i + 3] = Avx.Shuffle(b, d, 0xee);
        }

        for (int i = 0; i < 4; i++)
        {
            Avx.Permute2x128(rows[i], rows[i + 4], 0x20).CopyTo(output[(8 * i)..]);
            Avx.Permute2x128(rows[i], rows[i + 4], 0x31).CopyTo(output[(32 + 8 * i)..]);
        }
    }

    private static int Cost(ReadOnlySpan<int> prices, int run, int size)
    {
        int length = prices[(run % 16) * 16 + size];
        return run / 16 * (prices[240] == 0 ? 16 : prices[240]) + (length == 0 ? 16 : length) + size;
    }

    internal ulong Refine(ReadOnlySpan<float> samples, Span<short> levels, ReadOnlySpan<int> prices, ulong mask)
    {
        int next = 64;
        ulong remaining = mask;
        while (remaining != 0)
        {
            int i = BitOperations.Log2(remaining);
            remaining ^= 1UL << i;
            int magnitude = Math.Abs((int)levels[i]);
            if (int.IsPow2(magnitude))
            {
                int previous = BitOperations.Log2(remaining);
                int run = i - previous - 1;
                int size = int.Log2(magnitude) + 1;
                int saved = Cost(prices, run, size);
                if (size > 1)
                {
                    saved -= Cost(prices, run, size - 1);
                }
                else if (next < 64)
                {
                    int following = int.Log2(Math.Abs((int)levels[next])) + 1;
                    saved += Cost(prices, next - i - 1, following) - Cost(prices, next - previous - 1, following);
                }
                else if (i == 63)
                {
                    saved -= prices[0] == 0 ? 16 : prices[0];
                }

                float penalty = 2 * (Math.Abs(samples[Order[i]]) / Steps[i] - magnitude) + 1;
                if (penalty < 0.064f * saved)
                {
                    levels[i] -= (short)Math.Sign(levels[i]);
                }
            }

            if (levels[i] == 0)
            {
                mask ^= 1UL << i;
            }
            else
            {
                next = i;
            }
        }

        return mask;
    }
}
