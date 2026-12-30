using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.Jpeg;

internal static partial class JpegDecoder
{
    private ref partial struct Reader
    {
        private readonly void Render(Component c, int x, int y, scoped ReadOnlySpan<short> block)
        {
            var quantization = c.Quantization ?? throw new InvalidImageException("Missing JPEG quantization table.");
            Transform(block, quantization, c.Output, x * _size, y * _size, _size, Avx2.IsSupported);
        }
    }

    private const float RootTwo = 1.41421356237f;
    private const float TwiceCosTwo = 1.84775906502f;
    private const float TwiceCosSix = 0.76536686473f;

    internal sealed class Quantizer
    {
        public readonly int Dc;
        public readonly float[] Weights = new float[64];

        public Quantizer(ReadOnlySpan<ushort> q, int size)
        {
            Dc = q[0];
            Span<double> factors = stackalloc double[8];
            for (int k = 0; k < 8; k++)
            {
                double angle = k * Math.PI / 16;
                factors[k] = k == 0 ? Math.Sqrt(0.125) : size == 2
                    ? ((k & 1) == 0 ? 0 : Math.Cos(angle) * (Math.Cos(2 * angle) + Math.Cos(6 * angle)) / 4)
                    : Math.Cos(angle) / 2;
            }

            for (int i = 0; i < 64; i++)
            {
                Weights[i] = (float)(q[i] * factors[i / 8] * factors[i % 8]);
            }
        }
    }

    private static void FillBlock(Plane output, int left, int top, int size, byte value)
    {
        int width = Math.Min(size, output.Width - left);
        int bottom = Math.Min(output.Height, top + size);
        for (int y = top; y < bottom; y++)
        {
            output.Row(y).Slice(left, width).Fill(value);
        }
    }

    internal static void Transform(ReadOnlySpan<short> block, Quantizer q,
        Plane output, int left, int top, int size, bool vector)
    {
        if (size == 1 || !block[1..].ContainsAnyExcept((short)0))
        {
            byte gray = (byte)Math.Clamp(128 + ((block[0] * q.Dc + 4) >> 3), 0, 255);
            FillBlock(output, left, top, size, gray);
        }
        else if (size == 2)
        {
            Quarter(block, q.Weights, output, left, top);
        }
        else if (vector && Avx2.IsSupported)
        {
            VectorTransform(block, q.Weights, output, left, top, size);
        }
        else
        {
            ScalarTransform(block, q.Weights, output, left, top, size);
        }
    }

    private static byte Sample(float value) => (byte)Math.Clamp((int)(value + 128.5f), 0, 255);

    private static float OddSum(ReadOnlySpan<short> b, ReadOnlySpan<float> w, int i) =>
        b[i + 1] * w[i + 1] + b[i + 3] * w[i + 3] + b[i + 5] * w[i + 5] + b[i + 7] * w[i + 7];

    private static void Quarter(ReadOnlySpan<short> b, ReadOnlySpan<float> w, Plane output, int x, int y)
    {
        float dc = b[0] * w[0];
        float vertical = OddSum(b, w, 0);
        float horizontal = b[8] * w[8] + b[24] * w[24] + b[40] * w[40] + b[56] * w[56];
        float diagonal = OddSum(b, w, 8) + OddSum(b, w, 24) + OddSum(b, w, 40) + OddSum(b, w, 56);
        var row = output.Row(y);
        row[x] = Sample(dc + vertical + (horizontal + diagonal));
        if (x + 1 < row.Length)
        {
            row[x + 1] = Sample(dc + vertical - (horizontal + diagonal));
        }

        if (y + 1 < output.Height)
        {
            row = output.Row(y + 1);
            row[x] = Sample(dc - vertical + (horizontal - diagonal));
            if (x + 1 < row.Length)
            {
                row[x + 1] = Sample(dc - vertical - (horizontal - diagonal));
            }
        }
    }

    private static void ScalarTransform(ReadOnlySpan<short> b, ReadOnlySpan<float> w, Plane output, int x, int y, int size)
    {
        Span<float> tmp = stackalloc float[64];
        Span<float> line = stackalloc float[8];
        for (int u = 0; u < 8; u++)
        {
            for (int v = 0; v < 8; v++)
            {
                line[v] = b[v * 8 + u] * w[v * 8 + u];
            }

            Butterfly(line, size);
            for (int i = 0; i < size; i++)
            {
                tmp[i * 8 + u] = line[i];
            }
        }

        for (int i = 0; i < size && x + i < output.Width; i++)
        {
            var values = tmp.Slice(i * 8, 8);
            Butterfly(values, size);
            for (int j = 0; j < size && y + j < output.Height; j++)
            {
                output.Row(y + j)[x + i] = Sample(values[j]);
            }
        }
    }

    private static void VectorTransform(ReadOnlySpan<short> b, ReadOnlySpan<float> w, Plane output, int x, int y, int size)
    {
        Span<Vector256<float>> rows = stackalloc Vector256<float>[8];
        for (int i = 0; i < 8; i++)
        {
            var values = Avx2.ConvertToVector256Int32(Vector128.Create(b.Slice(8 * i, 8)));
            rows[i] = Avx.ConvertToVector256Single(values) * Vector256.Create(w.Slice(8 * i, 8));
        }

        Butterfly(rows, size);
        Transpose(rows);
        Butterfly(rows, size);
        int width = Math.Min(size, output.Width - x);
        int height = Math.Min(size, output.Height - y);
        for (int i = 0; i < height; i++)
        {
            // A value beyond the range of an integer would turn into the smallest one.
            var values = Avx.ConvertToVector256Int32WithTruncation(Avx.Min(rows[i] + Vector256.Create(128.5f), Vector256.Create(255f)));
            var shorts = Sse2.PackSignedSaturate(values.GetLower(), values.GetUpper());
            var bytes = Sse2.PackUnsignedSaturate(shorts, shorts);
            var row = output.Row(y + i).Slice(x, width);
            if (width == 8)
            {
                bytes.GetLower().CopyTo(row);
            }
            else
            {
                for (int j = 0; j < width; j++)
                {
                    row[j] = bytes[j];
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(Span<Vector256<float>> a)
    {
        var ab = Avx.UnpackLow(a[0], a[1]);
        var cd = Avx.UnpackLow(a[2], a[3]);
        var ef = Avx.UnpackLow(a[4], a[5]);
        var gh = Avx.UnpackLow(a[6], a[7]);
        var abHigh = Avx.UnpackHigh(a[0], a[1]);
        var cdHigh = Avx.UnpackHigh(a[2], a[3]);
        var efHigh = Avx.UnpackHigh(a[4], a[5]);
        var ghHigh = Avx.UnpackHigh(a[6], a[7]);
        Columns(a, 0, Avx.Shuffle(ab, cd, 0x44), Avx.Shuffle(ef, gh, 0x44));
        Columns(a, 1, Avx.Shuffle(ab, cd, 0xee), Avx.Shuffle(ef, gh, 0xee));
        Columns(a, 2, Avx.Shuffle(abHigh, cdHigh, 0x44), Avx.Shuffle(efHigh, ghHigh, 0x44));
        Columns(a, 3, Avx.Shuffle(abHigh, cdHigh, 0xee), Avx.Shuffle(efHigh, ghHigh, 0xee));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Columns(Span<Vector256<float>> a, int i, Vector256<float> first, Vector256<float> last)
    {
        a[i] = Avx.Permute2x128(first, last, 0x20);
        a[i + 4] = Avx.Permute2x128(first, last, 0x31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(Span<float> a, int size)
    {
        var even = a[2] + a[6];
        var contrast = (a[2] - a[6]) * RootTwo;
        var outer = a[1] - a[7];
        var inner = a[3] - a[5];
        var pair = outer * TwiceCosTwo + inner * TwiceCosSix;
        var half = outer * TwiceCosSix - inner * TwiceCosTwo;
        if (size == 4)
        {
            var low = a[0] + contrast * 0.5f;
            var high = a[0] - contrast * 0.5f;
            a[0] = low + pair * 0.5f;
            a[1] = high + half * 0.5f;
            a[2] = high - half * 0.5f;
            a[3] = low - pair * 0.5f;
            return;
        }

        var sum = a[0] + a[4];
        var difference = a[0] - a[4];
        var odd0 = (a[1] + a[7]) + (a[3] + a[5]);
        var odd1 = pair - odd0;
        var odd2 = ((a[1] + a[7]) - (a[3] + a[5])) * RootTwo - odd1;
        var odd3 = half - odd2;
        a[0] = sum + even + odd0;
        a[7] = sum + even - odd0;
        a[1] = difference + (contrast - even) + odd1;
        a[6] = difference + (contrast - even) - odd1;
        a[2] = difference - (contrast - even) + odd2;
        a[5] = difference - (contrast - even) - odd2;
        a[3] = sum - even + odd3;
        a[4] = sum - even - odd3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(Span<Vector256<float>> a, int size)
    {
        var even = a[2] + a[6];
        var contrast = (a[2] - a[6]) * RootTwo;
        var outer = a[1] - a[7];
        var inner = a[3] - a[5];
        var pair = outer * TwiceCosTwo + inner * TwiceCosSix;
        var half = outer * TwiceCosSix - inner * TwiceCosTwo;
        if (size == 4)
        {
            var low = a[0] + contrast * 0.5f;
            var high = a[0] - contrast * 0.5f;
            a[0] = low + pair * 0.5f;
            a[1] = high + half * 0.5f;
            a[2] = high - half * 0.5f;
            a[3] = low - pair * 0.5f;
            return;
        }

        var sum = a[0] + a[4];
        var difference = a[0] - a[4];
        var odd0 = (a[1] + a[7]) + (a[3] + a[5]);
        var odd1 = pair - odd0;
        var odd2 = ((a[1] + a[7]) - (a[3] + a[5])) * RootTwo - odd1;
        var odd3 = half - odd2;
        a[0] = sum + even + odd0;
        a[7] = sum + even - odd0;
        a[1] = difference + (contrast - even) + odd1;
        a[6] = difference + (contrast - even) - odd1;
        a[2] = difference - (contrast - even) + odd2;
        a[5] = difference - (contrast - even) - odd2;
        a[3] = sum - even + odd3;
        a[4] = sum - even - odd3;
    }
}
