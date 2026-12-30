using System.Runtime.Intrinsics;

namespace ImageFormatter.Imaging.Png;

internal static class PngSamples
{
    private static Vector128<byte> ReadBlock(ReadOnlySpan<byte> row, bool wide)
    {
        var first = Vector128.Create(row);
        if (!wide)
        {
            return first;
        }
        var second = Vector128.Create(row[16..]);
        return Vector128.Narrow(Scale(first), Scale(second));
    }

    private static Vector128<ushort> Scale(Vector128<byte> bytes)
    {
        var samples = bytes.AsUInt16();
        var high = samples & Vector128.Create((ushort)255);
        var low = samples >> 8;
        // round((256h + l) / 257) differs from h only when |l - h| > 128.
        var difference = low.AsInt16() - high.AsInt16();
        var threshold = Vector128.Create((short)128);
        return high + Vector128.GreaterThan(-difference, threshold).AsUInt16()
            - Vector128.GreaterThan(difference, threshold).AsUInt16();
    }

    private static Vector128<byte> Gather(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c, Vector128<byte> indices)
    {
        // Shuffle selects zero outside a block, including wrapped negative indices.
        return Vector128.Shuffle(a, indices) |
            Vector128.Shuffle(b, indices - Vector128.Create((byte)16)) |
            Vector128.Shuffle(c, indices - Vector128.Create((byte)32));
    }

    private static Vector128<byte> Even(Vector128<byte> a, Vector128<byte> b) =>
        Vector128.Narrow(a.AsUInt16(), b.AsUInt16());

    private static Vector128<byte> Odd(Vector128<byte> a, Vector128<byte> b) =>
        Vector128.Narrow(a.AsUInt16() >> 8, b.AsUInt16() >> 8);

    internal static void Split(ReadOnlySpan<byte> row, int channels, bool wide, Span<byte> red,
        Span<byte> green, Span<byte> blue, Span<byte> alpha, bool vector = true)
    {
        int i = 0;
        int offset = 0;
        if (vector && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            int block = wide ? 32 : 16;
            for (; i <= red.Length - 16; i += 16, offset += channels * block)
            {
                var a = ReadBlock(row[offset..], wide);
                if (channels == 1)
                {
                    a.CopyTo(red[i..]);
                    continue;
                }
                var b = ReadBlock(row[(offset + block)..], wide);
                if (channels == 2)
                {
                    Even(a, b).CopyTo(red[i..]);
                    Odd(a, b).CopyTo(alpha[i..]);
                    continue;
                }
                var c = ReadBlock(row[(offset + 2 * block)..], wide);
                if (channels == 3)
                {
                    var indices = Vector128.Create((byte)0, 3, 6, 9, 12, 15, 18, 21, 24, 27, 30, 33, 36, 39, 42, 45);
                    Gather(a, b, c, indices).CopyTo(red[i..]);
                    Gather(a, b, c, indices + Vector128.Create((byte)1)).CopyTo(green[i..]);
                    Gather(a, b, c, indices + Vector128.Create((byte)2)).CopyTo(blue[i..]);
                    continue;
                }
                var d = ReadBlock(row[(offset + 3 * block)..], wide);
                var rb0 = Even(a, b);
                var rb1 = Even(c, d);
                var ga0 = Odd(a, b);
                var ga1 = Odd(c, d);
                Even(rb0, rb1).CopyTo(red[i..]);
                Odd(rb0, rb1).CopyTo(blue[i..]);
                Even(ga0, ga1).CopyTo(green[i..]);
                Odd(ga0, ga1).CopyTo(alpha[i..]);
            }
        }
        for (; i < red.Length; i++)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                var plane = channel == 0 ? red : channels == 2 || channel == 3 ? alpha : channel == 1 ? green : blue;
                plane[i] = wide ? (byte)((System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(row[offset..]) + 128) / 257) : row[offset];
                offset += wide ? 2 : 1;
            }
        }
    }
}
