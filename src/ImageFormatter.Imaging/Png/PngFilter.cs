using System.Numerics;
using System.Runtime.Intrinsics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.Png;

internal static class PngFilter
{
    internal static void Apply(int filter, Span<byte> row, ReadOnlySpan<byte> above, int step, bool decode, bool vector = true)
    {
        if (filter == 0)
        {
            return;
        }

        int start = 0;
        if (vector && Vector.IsHardwareAccelerated && (filter == 2 || (filter == 1 && !decode)))
        {
            start = filter == 1 ? step : 0;
            int end = row.Length;
            while (end - start >= Vector<byte>.Count)
            {
                end -= Vector<byte>.Count;
                var value = new Vector<byte>(row[end..]);
                var prediction = new Vector<byte>(filter == 1 ? row[(end - step)..] : above[end..]);
                (decode ? value + prediction : value - prediction).CopyTo(row[end..]);
            }
            row = row[..end];
        }
        if (vector && Vector128.IsHardwareAccelerated && filter is 1 or 3 or 4)
        {
            if (decode && step is 3 or 4 or 6 or 8)
            {
                start = filter == 1 ? Sub(row, step) : Reconstruct(filter, row, above, step);
            }
            else if (!decode && filter != 1)
            {
                int end = row.Length;
                while (end - step >= 16)
                {
                    end -= 16;
                    var prediction = Predict(filter, Vector128.Create<byte>(row[(end - step)..]),
                        Vector128.Create(above[end..]), Vector128.Create(above[(end - step)..]));
                    (Vector128.Create<byte>(row[end..]) - prediction).CopyTo(row[end..]);
                }
                row = row[..end];
            }
        }

        for (int n = start; n < row.Length; n++)
        {
            int i = decode ? n : row.Length - 1 - n + start;
            int left = i < step ? 0 : row[i - step];
            int up = above[i];
            int predictor = filter switch
            {
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, i < step ? 0 : above[i - step]),
                _ => throw new InvalidImageException("Unknown PNG filter.")
            };
            row[i] = (byte)(row[i] + (decode ? predictor : -predictor));
        }
    }

    private static int Sub(Span<byte> row, int step)
    {
        Span<byte> indices = stackalloc byte[16];
        for (int j = 0; j < indices.Length; j++)
        {
            indices[j] = (byte)(16 - step + j % step);
        }
        var carry = Vector128.Create<byte>(indices);
        var lanes = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        var one = lanes - Vector128.Create((byte)step);
        var two = lanes - Vector128.Create((byte)(step * 2));
        var four = lanes - Vector128.Create((byte)(step * 4));
        var previous = Vector128<byte>.Zero;
        int i = 0;
        for (; i <= row.Length - 16; i += 16)
        {
            // Addition modulo 256 is associative, so each channel admits a parallel prefix sum.
            var sum = Vector128.Create<byte>(row[i..]);
            sum += Vector128.Shuffle(sum, one);
            if (step < 8)
            {
                sum += Vector128.Shuffle(sum, two);
            }
            if (step == 3)
            {
                sum += Vector128.Shuffle(sum, four);
            }
            previous = sum + Vector128.Shuffle(previous, carry);
            previous.CopyTo(row[i..]);
        }
        return i;
    }

    private static int Reconstruct(int filter, Span<byte> row, ReadOnlySpan<byte> above, int step)
    {
        var left = Vector128<short>.Zero;
        var corner = left;
        int i = 0;
        for (; i <= row.Length - 8; i += step)
        {
            var value = Vector128.WidenLower(Vector64.Create(ReadUInt64LittleEndian(row[i..])).ToVector128().AsByte()).AsInt16();
            var up = Vector128.WidenLower(Vector64.Create(ReadUInt64LittleEndian(above[i..])).ToVector128().AsByte()).AsInt16();
            var prediction = filter == 3 ? (left + up) >> 1 : Paeth(left, up, corner);
            left = (prediction + value) & Vector128.Create((short)255);
            corner = up;
            ulong pixel = Vector128.Narrow(left.AsUInt16(), Vector128<ushort>.Zero).AsUInt64().ToScalar();
            if (step == 8)
            {
                WriteUInt64LittleEndian(row[i..], pixel);
            }
            else if (step == 3)
            {
                WriteUInt16LittleEndian(row[i..], (ushort)pixel);
                row[i + 2] = (byte)(pixel >> 16);
            }
            else
            {
                WriteUInt32LittleEndian(row[i..], (uint)pixel);
                if (step == 6)
                {
                    WriteUInt16LittleEndian(row[(i + 4)..], (ushort)(pixel >> 32));
                }
            }
        }
        return i;
    }

    private static Vector128<short> Paeth(Vector128<short> left, Vector128<short> up, Vector128<short> corner)
    {
        var a = up - corner;
        var b = left - corner;
        var c = Vector128.Abs(a + b);
        a = Vector128.Abs(a);
        b = Vector128.Abs(b);
        var best = Vector128.Min(a, Vector128.Min(b, c));
        return Vector128.ConditionalSelect(Vector128.Equals(a, best), left,
            Vector128.ConditionalSelect(Vector128.Equals(b, best), up, corner));
    }

    private static Vector128<byte> Predict(int filter, Vector128<byte> left, Vector128<byte> up, Vector128<byte> corner)
    {
        if (filter == 3)
        {
            return (left & up) + ((left ^ up) >> 1);
        }
        var low = Paeth(Vector128.WidenLower(left).AsInt16(), Vector128.WidenLower(up).AsInt16(),
            Vector128.WidenLower(corner).AsInt16());
        var high = Paeth(Vector128.WidenUpper(left).AsInt16(), Vector128.WidenUpper(up).AsInt16(),
            Vector128.WidenUpper(corner).AsInt16());
        return Vector128.Narrow(low.AsUInt16(), high.AsUInt16());
    }

    private static int Paeth(int left, int up, int corner)
    {
        int a = Math.Abs(up - corner);
        int b = Math.Abs(left - corner);
        int c = Math.Abs(left + up - 2 * corner);
        return a <= b && a <= c ? left : b <= c ? up : corner;
    }
}

internal static class PngChunk
{
    internal static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(Entry).ToArray();

    private static uint Entry(int index)
    {
        uint value = (uint)index;
        for (int i = 0; i < 8; i++)
        {
            value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0xedb88320u);
        }
        return value;
    }

    internal static uint Crc(ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        uint crc = uint.MaxValue;
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(16384, bytes.Length);
            foreach (byte value in bytes[..length])
            {
                crc = (crc >> 8) ^ Table[(byte)(crc ^ value)];
            }
            bytes = bytes[length..];
        }
        return ~crc;
    }
}
