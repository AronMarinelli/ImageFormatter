using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using ImageFormatter.Imaging.Processing;

namespace ImageFormatter.Imaging;

internal static partial class Composition
{
    internal readonly record struct FullRangeColor(byte Y, byte Cb, byte Cr);

    // BT.601-7 §2.5 and T.871 full-range coding. Round once after adding the chroma bias.
    internal static void ConvertRow(Span<byte> red, Span<byte> green, Span<byte> blue, bool vectorize)
    {
        int x = 0;
        if (vectorize)
        {
            for (; x <= red.Length - Vector<byte>.Count; x += Vector<byte>.Count)
            {
                var r = new Vector<byte>(red[x..]);
                var g = new Vector<byte>(green[x..]);
                var b = new Vector<byte>(blue[x..]);
                Transform(r, g, b, 299000, 587000, 114000, 0).CopyTo(red[x..]);
                Transform(r, g, b, -168736, -331264, 500000, 128).CopyTo(green[x..]);
                Transform(r, g, b, 500000, -418688, -81312, 128).CopyTo(blue[x..]);
            }
        }
        for (; x < red.Length; x++)
        {
            int r = red[x], g = green[x], b = blue[x];
            red[x] = (byte)((299000 * r + 587000 * g + 114000 * b + 500000) / 1000000);
            green[x] = (byte)Math.Min(255, (-168736 * r - 331264 * g + 500000 * b + 128500000) / 1000000);
            blue[x] = (byte)Math.Min(255, (500000 * r - 418688 * g - 81312 * b + 128500000) / 1000000);
        }
    }

    private static Vector<byte> Transform(Vector<byte> r, Vector<byte> g, Vector<byte> b,
        int cr, int cg, int cb, int bias)
    {
        Vector<uint> Apply(Vector<uint> a, Vector<uint> d, Vector<uint> e)
        {
            var sum = Vector.AsVectorInt32(a) * cr + Vector.AsVectorInt32(d) * cg + Vector.AsVectorInt32(e) * cb;
            var numerator = Vector.AsVectorUInt32(sum + new Vector<int>(bias * 1000000 + 500000));
            return Vector.Min(DivideMillion(numerator), new Vector<uint>(255));
        }

        Vector<ushort> Half(Vector<ushort> a, Vector<ushort> d, Vector<ushort> e) =>
            Vector.Narrow(Apply(Vector.WidenLower(a), Vector.WidenLower(d), Vector.WidenLower(e)),
                Apply(Vector.WidenUpper(a), Vector.WidenUpper(d), Vector.WidenUpper(e)));

        return Vector.Narrow(Half(Vector.WidenLower(r), Vector.WidenLower(g), Vector.WidenLower(b)),
            Half(Vector.WidenUpper(r), Vector.WidenUpper(g), Vector.WidenUpper(b)));
    }

    // The reciprocal rounded up at bit 48 adds less than a millionth for every numerator up to 256,000,000.
    private static Vector<uint> DivideMillion(Vector<uint> numerator)
    {
        if (Avx2.IsSupported && Vector<uint>.Count == 8)
        {
            var values = numerator.AsVector256();
            var reciprocal = Vector256.Create(281474977u);
            var even = Avx2.Multiply(values, reciprocal) >> 48;
            var odd = Avx2.Multiply((values.AsUInt64() >> 32).AsUInt32(), reciprocal) >> 48;
            return (even | (odd << 32)).AsUInt32().AsVector();
        }
        return numerator / 1000000u;
    }

    internal static PlanarImage Resize(PlanarImage source, Layout layout,
        FullRangeColor background, CancellationToken cancellationToken)
    {
        var (width, height, x, y, w, h) = layout;
        var planes = new Plane[3];
        ReadOnlySpan<byte> fill = [background.Y, background.Cb, background.Cr];
        var extents = new PlaneExtent[3];
        try
        {
            for (int i = 0; i < planes.Length; i++)
            {
                int step = i == 0 ? 1 : 2;
                extents[i] = new((double)width / step, (double)height / step);
                var plane = planes[i] = new Plane((width + step - 1) / step, (height + step - 1) / step);
                int pw = (w + step - 1) / step;
                int ph = (h + step - 1) / step;
                for (int row = 0; row < plane.Height; row++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    plane.Row(row).Fill(fill[i]);
                    if (i >= source.ColorPlanes.Length && row >= y / step && row < y / step + ph)
                    {
                        plane.Row(row).Slice(x / step, pw).Fill(128);
                    }
                }

                if (i < source.ColorPlanes.Length)
                {
                    PlaneResizer.Resize(source.ColorPlanes[i], source.ColorExtents[i], plane,
                        new((double)w / step, (double)h / step), x / step, y / step, pw, ph, cancellationToken);
                }

                // An even origin leaves only trailing edges sharing a sample with padding.
                if (i > 0 && (w & 1) != 0 && x + w < width)
                {
                    for (int row = 0; row < ph; row++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ref byte edge = ref plane.Row(row)[x / 2 + pw - 1];
                        edge = row == ph - 1 && (h & 1) != 0 && y + h < height
                            ? (byte)((edge + 3 * fill[i] + 2) / 4)
                            : (byte)((edge + fill[i] + 1) / 2);
                    }
                }
                if (i > 0 && (h & 1) != 0 && y + h < height)
                {
                    int count = pw - (((w & 1) != 0 && x + w < width) ? 1 : 0);
                    foreach (ref byte edge in plane.Row(y / 2 + ph - 1).Slice(x / 2, count))
                    {
                        edge = (byte)((edge + fill[i] + 1) / 2);
                    }
                }
            }

            return new PlanarImage(width, height, ColorModel.YCbCrFullRange, planes, colorExtents: extents);
        }
        catch
        {
            foreach (var plane in planes)
            {
                plane?.Dispose();
            }
            throw;
        }
    }
}
