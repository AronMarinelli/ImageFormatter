using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static System.Buffers.Binary.BinaryPrimitives;

namespace ImageFormatter.Imaging.WebP;

internal static partial class WebPDecoder
{
    private static void RestoreColor(Span<byte> row, uint factors, bool vectorize)
    {
        int i = 0;
        if (vectorize && Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            var rg = Vector128.Create((int)(sbyte)factors);
            var bg = Vector128.Create((int)(sbyte)(factors >> 8));
            var br = Vector128.Create((int)(sbyte)(factors >> 16));
            var mask = Vector128.Create(255);
            for (; i <= row.Length - 16; i += 16)
            {
                var pixel = Vector128.Create<byte>(row.Slice(i, 16)).AsInt32();
                var green = pixel << 16 >> 24;
                var red = (pixel >> 16) + (green * rg >> 5);
                var blue = pixel + (green * bg >> 5) + ((red << 24 >> 24) * br >> 5);
                ((pixel & Vector128.Create(unchecked((int)0xff00ff00))) | ((red & mask) << 16) | (blue & mask)).AsByte().CopyTo(row[i..]);
            }
        }
        for (; i < row.Length; i += 4)
        {
            WriteUInt32LittleEndian(row[i..], Lossless.Color(ReadUInt32LittleEndian(row[i..]), factors));
        }
    }

    private static void RestorePrediction(Span<byte> row, ReadOnlySpan<byte> prev, int i, int end, int mode, bool vectorize)
    {
        uint left = i == 0 ? 0xff000000 : ReadUInt32LittleEndian(row[(i - 4)..]);
        if (i == 0)
        {
            left = Lossless.Add(ReadUInt32LittleEndian(row), prev.IsEmpty ? left : ReadUInt32LittleEndian(prev));
            WriteUInt32LittleEndian(row, left);
            i = 4;
        }
        if (prev.IsEmpty) { mode = 1; }
        if (vectorize && Vector128.IsHardwareAccelerated && mode is 2 or 3 or 4)
        {
            int shift = mode == 2 ? 0 : mode == 3 ? 4 : -4;
            for (; i <= end - 16 && i + shift <= prev.Length - 16; i += 16)
            {
                var prediction = Vector128.Create<byte>(prev.Slice(i + shift, 16));
                (prediction + Vector128.Create<byte>(row.Slice(i, 16))).CopyTo(row[i..]);
            }
        }
        for (; i < end; i += 4)
        {
            uint prediction = left;
            if (mode != 1)
            {
                uint top = ReadUInt32LittleEndian(prev[i..]);
                uint corner = ReadUInt32LittleEndian(prev[(i - 4)..]);
                if (vectorize && Sse2.IsSupported && mode == 12)
                {
                    var a = Sse2.UnpackLow(Vector128.CreateScalar(left).AsByte(), Vector128<byte>.Zero).AsInt16();
                    var b = Sse2.UnpackLow(Vector128.CreateScalar(top).AsByte(), Vector128<byte>.Zero).AsInt16();
                    var c = Sse2.UnpackLow(Vector128.CreateScalar(corner).AsByte(), Vector128<byte>.Zero).AsInt16();
                    prediction = Sse2.PackUnsignedSaturate(a + b - c, Vector128<short>.Zero).AsUInt32().ToScalar();
                }
                else if (vectorize && Sse2.IsSupported && mode == 11)
                {
                    var c = Vector128.CreateScalar(corner).AsByte();
                    int dl = Sse2.SumAbsoluteDifferences(c, Vector128.CreateScalar(top).AsByte()).ToScalar();
                    int dt = Sse2.SumAbsoluteDifferences(c, Vector128.CreateScalar(left).AsByte()).ToScalar();
                    prediction = dl < dt ? left : top;
                }
                else
                {
                    uint right = i + 4 < row.Length ? ReadUInt32LittleEndian(prev[(i + 4)..]) : ReadUInt32LittleEndian(row);
                    prediction = Lossless.Predict(mode, left, top, corner, right);
                }
            }
            left = Lossless.Add(ReadUInt32LittleEndian(row[i..]), prediction);
            WriteUInt32LittleEndian(row[i..], left);
        }
    }
}
