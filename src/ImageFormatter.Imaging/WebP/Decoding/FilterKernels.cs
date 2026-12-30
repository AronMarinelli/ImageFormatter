using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.WebP;

internal static partial class WebPDecoder
{
    private static void Transpose(Span<Vector64<byte>> rows)
    {
        var pair0 = Sse2.UnpackLow(rows[0].ToVector128(), rows[1].ToVector128()).AsUInt16();
        var pair1 = Sse2.UnpackLow(rows[2].ToVector128(), rows[3].ToVector128()).AsUInt16();
        var pair2 = Sse2.UnpackLow(rows[4].ToVector128(), rows[5].ToVector128()).AsUInt16();
        var pair3 = Sse2.UnpackLow(rows[6].ToVector128(), rows[7].ToVector128()).AsUInt16();
        var quad0 = Sse2.UnpackLow(pair0, pair1).AsUInt32();
        var quad1 = Sse2.UnpackHigh(pair0, pair1).AsUInt32();
        var quad2 = Sse2.UnpackLow(pair2, pair3).AsUInt32();
        var quad3 = Sse2.UnpackHigh(pair2, pair3).AsUInt32();
        var columns0 = Sse2.UnpackLow(quad0, quad2).AsByte();
        rows[0] = columns0.GetLower();
        rows[1] = columns0.GetUpper();
        var columns1 = Sse2.UnpackHigh(quad0, quad2).AsByte();
        rows[2] = columns1.GetLower();
        rows[3] = columns1.GetUpper();
        var columns2 = Sse2.UnpackLow(quad1, quad3).AsByte();
        rows[4] = columns2.GetLower();
        rows[5] = columns2.GetUpper();
        var columns3 = Sse2.UnpackHigh(quad1, quad3).AsByte();
        rows[6] = columns3.GetLower();
        rows[7] = columns3.GetUpper();
    }

    private static Vector128<short> Wide(Vector64<byte> v) => Vector128.WidenLower(v.ToVector128()).AsInt16();

    private static Vector64<byte> Narrow(Vector128<short> v) => Sse2.PackUnsignedSaturate(v, Vector128<short>.Zero).GetLower();

    private static Vector128<short> Signed(Vector128<short> v) => Vector128.Clamp(v, Vector128.Create((short)-128), Vector128.Create((short)127));

    private static void FilterEight(Band plane, int x, int y, bool vertical, int interior, int threshold, int level, bool outer, bool simple)
    {
        Span<Vector64<byte>> rows = stackalloc Vector64<byte>[8];
        var upper = plane.Block(x, y, 8, 4);
        var lower = plane.Block(x, y + 4, 8, 4);
        int stride = plane.Width;
        for (int i = 0; i < 4; i++)
        {
            rows[i] = Vector64.Create<byte>(upper.Slice(i * stride, 8));
            rows[i + 4] = Vector64.Create<byte>(lower.Slice(i * stride, 8));
        }
        if (vertical) { Transpose(rows); }
        var p0 = Wide(rows[3]);
        var q0 = Wide(rows[4]);
        var p1 = Wide(rows[2]);
        var q1 = Wide(rows[5]);
        var delta = q0 - p0;
        var far = p1 - q1;
        var limit = Vector128.Create((short)(2 * level + interior + (outer ? 4 : 0)));
        var enabled = Vector128.LessThanOrEqual((Vector128.Abs(delta) << 1) + (Vector128.Abs(far) >> 1), limit);
        var high = Vector128<short>.AllBitsSet;
        if (!simple)
        {
            var adjacent = Vector128.Max(Vector128.Abs(p0 - p1), Vector128.Abs(q0 - q1));
            high = Vector128.GreaterThan(adjacent, Vector128.Create((short)threshold));
            var p2 = Wide(rows[1]);
            var q2 = Wide(rows[6]);
            var inner = Vector128.Max(Vector128.Abs(p1 - p2), Vector128.Abs(q1 - q2));
            var edge = Vector128.Max(Vector128.Abs(p2 - Wide(rows[0])), Vector128.Abs(q2 - Wide(rows[7])));
            enabled &= Vector128.LessThanOrEqual(Vector128.Max(adjacent, Vector128.Max(inner, edge)), Vector128.Create((short)interior));
        }
        if (enabled == Vector128<short>.Zero) { return; }
        var change = Signed(delta * (short)3 + (outer ? Signed(far) : Signed(far) & high)) & enabled;
        var normal = outer ? change & high : change;
        var left = Signed(normal + Vector128.Create((short)3)) >> 3;
        var right = Signed(normal + Vector128.Create((short)4)) >> 3;
        var second = ((right + Vector128<short>.One) >> 1) & ~high;
        if (outer && !simple)
        {
            var smooth = change & ~high;
            var bias = Vector128.Create((short)63);
            var first = (smooth * (short)27 + bias) >> 7;
            left += first;
            right += first;
            second = (smooth * (short)18 + bias) >> 7;
            var third = (smooth * (short)9 + bias) >> 7;
            rows[1] = Narrow(Wide(rows[1]) + third);
            rows[6] = Narrow(Wide(rows[6]) - third);
        }
        rows[2] = Narrow(p1 + second);
        rows[3] = Narrow(p0 + left);
        rows[4] = Narrow(q0 - right);
        rows[5] = Narrow(q1 - second);
        if (vertical) { Transpose(rows); }
        for (int i = 0; i < 4; i++)
        {
            rows[i].CopyTo(upper[(i * stride)..]);
            rows[i + 4].CopyTo(lower[(i * stride)..]);
        }
    }
}
