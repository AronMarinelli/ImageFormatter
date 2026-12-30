using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ImageFormatter.Imaging.WebP;

internal static partial class WebPDecoder
{
    private static byte Clip(int n) => (byte)Math.Clamp(n, 0, 255);

    private readonly ref struct Band(Plane plane, int index, int size)
    {
        private readonly Span<byte> _current = plane.Row(index % plane.Height);
        private readonly Span<byte> _previous = index == 0 ? default : plane.Row((index - 1) % plane.Height);
        private readonly int _start = index * size;
        public int Width { get; } = plane.Width / size;

        public Span<byte> Block(int x, int y, int width, int height)
        {
            int local = y - _start;
            var storage = local < 0 ? _previous : _current;
            if (local < 0) { local += size; }
            return storage.Slice(local * Width + x, (height - 1) * Width + width);
        }

        public Span<byte> Row(int y)
        {
            int local = y - _start;
            return local < 0 ? _previous.Slice((local + size) * Width, Width) : _current.Slice(local * Width, Width);
        }
    }

    private static void Inverse(Span<int> values, bool walsh, bool vectorize)
    {
        if (vectorize && Sse41.IsSupported)
        {
            var x = Vector128.Create<int>(values);
            var y = Vector128.Create<int>(values[4..]);
            var z = Vector128.Create<int>(values[8..]);
            var w = Vector128.Create<int>(values[12..]);
            for (int pass = 0; pass < 2; pass++)
            {
                if (walsh)
                {
                    var a = x + w;
                    var b = y + z;
                    var c = y - z;
                    var d = x - w;
                    x = a + b;
                    y = d + c;
                    z = a - b;
                    w = d - c;
                }
                else
                {
                    var a = x + z;
                    var b = x - z;
                    var c = (y * 35468 >> 16) - w - (w * 20091 >> 16);
                    var d = y + (y * 20091 >> 16) + (w * 35468 >> 16);
                    x = a + d;
                    y = b + c;
                    z = b - c;
                    w = a - d;
                }
                var xy = Sse2.UnpackLow(x, y).AsInt64();
                var zw = Sse2.UnpackLow(z, w).AsInt64();
                var highXY = Sse2.UnpackHigh(x, y).AsInt64();
                var highZW = Sse2.UnpackHigh(z, w).AsInt64();
                x = Sse2.UnpackLow(xy, zw).AsInt32();
                y = Sse2.UnpackHigh(xy, zw).AsInt32();
                z = Sse2.UnpackLow(highXY, highZW).AsInt32();
                w = Sse2.UnpackHigh(highXY, highZW).AsInt32();
            }
            var bias = Vector128.Create(walsh ? 3 : 4);
            ((x + bias) >> 3).CopyTo(values);
            ((y + bias) >> 3).CopyTo(values[4..]);
            ((z + bias) >> 3).CopyTo(values[8..]);
            ((w + bias) >> 3).CopyTo(values[12..]);
            return;
        }
        for (int pass = 0; pass < 2; pass++)
        {
            int step = pass == 0 ? 4 : 1;
            for (int i = 0; i < 4; i++)
            {
                var v = values[(pass == 0 ? i : 4 * i)..];
                int x = v[0], y = v[step], z = v[2 * step], w = v[3 * step];
                int a, b, c, d;
                if (walsh)
                {
                    a = x + w;
                    b = y + z;
                    c = y - z;
                    d = x - w;
                    v[0] = a + b;
                    v[step] = d + c;
                    v[2 * step] = a - b;
                    v[3 * step] = d - c;
                }
                else
                {
                    a = x + z;
                    b = x - z;
                    c = (y * 35468 >> 16) - w - (w * 20091 >> 16);
                    d = y + (y * 20091 >> 16) + (w * 35468 >> 16);
                    v[0] = a + d;
                    v[step] = b + c;
                    v[2 * step] = b - c;
                    v[3 * step] = a - d;
                }
            }
        }
        for (int i = 0; i < 16; i++) { values[i] = (values[i] + (walsh ? 3 : 4)) >> 3; }
    }

    private static void Reconstruct(Band plane, int x, int y, Span<int> block, bool vectorize)
    {
        int stride = plane.Width;
        var target = plane.Block(x, y, 4, 4);
        bool dc = !block[1..].ContainsAnyExcept(0);
        int delta = (block[0] + 4) >> 3;
        if (dc && delta == 0) { return; }
        if (!dc) { Inverse(block, false, vectorize); }
        if (vectorize && Sse2.IsSupported)
        {
            var bytes = Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(target),
                BinaryPrimitives.ReadUInt32LittleEndian(target[stride..]),
                BinaryPrimitives.ReadUInt32LittleEndian(target[(2 * stride)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(target[(3 * stride)..])).AsByte();
            if (dc)
            {
                var magnitude = Vector128.Create(Clip(Math.Abs(delta)));
                bytes = delta < 0 ? Sse2.SubtractSaturate(bytes, magnitude) : Sse2.AddSaturate(bytes, magnitude);
            }
            else
            {
                var low = Sse2.PackSignedSaturate(Vector128.Create<int>(block), Vector128.Create<int>(block[4..]));
                var high = Sse2.PackSignedSaturate(Vector128.Create<int>(block[8..]), Vector128.Create<int>(block[12..]));
                bytes = Sse2.PackUnsignedSaturate(
                    Sse2.AddSaturate(low, Vector128.WidenLower(bytes).AsInt16()),
                    Sse2.AddSaturate(high, Vector128.WidenUpper(bytes).AsInt16()));
            }
            var packed = bytes.AsUInt32();
            BinaryPrimitives.WriteUInt32LittleEndian(target, packed.GetElement(0));
            BinaryPrimitives.WriteUInt32LittleEndian(target[stride..], packed.GetElement(1));
            BinaryPrimitives.WriteUInt32LittleEndian(target[(2 * stride)..], packed.GetElement(2));
            BinaryPrimitives.WriteUInt32LittleEndian(target[(3 * stride)..], packed.GetElement(3));
            return;
        }
        for (int j = 0; j < 4; j++)
        {
            var samples = target[(j * stride)..];
            for (int i = 0; i < 4; i++) { samples[i] = Clip(samples[i] + (dc ? delta : block[j * 4 + i])); }
        }
    }

    private static int Smooth(ReadOnlySpan<int> edge, int index) => (edge[index - 1] + 2 * edge[index] + edge[index + 1] + 2) >> 2;

    private static int Bend(ReadOnlySpan<int> edge, int pos, int direction)
    {
        if (pos < -1) { return Smooth(edge, 16 + direction * (pos + 1)); }
        int index = 16 + direction * ((pos + 1) >> 1);
        return (pos & 1) == 0 ? (edge[index] + edge[index + direction] + 1) >> 1 : Smooth(edge, index);
    }

    private static void PredictBlock(Band plane, int x, int y, int size, int mode, bool vectorize)
    {
        Span<int> edge = stackalloc int[33];
        var top = y == 0 ? default : plane.Row(y - 1);
        int corner = edge[16] = y == 0 ? 127 : x == 0 ? 129 : top[x - 1];
        if (size >= 8 && mode != 0)
        {
            Span<byte> boundary = stackalloc byte[16];
            if (y == 0) { boundary.Fill(127); }
            else { top.Slice(x, size).CopyTo(boundary); }
            for (int j = 0; j < size; j++)
            {
                var line = plane.Row(y + j);
                int left = x == 0 ? 129 : line[x - 1];
                var target = line.Slice(x, size);
                if (mode == 3) { target.Fill((byte)left); }
                else if (mode == 2) { boundary[..size].CopyTo(target); }
                else if (vectorize && Sse2.IsSupported)
                {
                    var samples = Vector128.Create<byte>(boundary);
                    if (left >= corner) { samples = Sse2.AddSaturate(samples, Vector128.Create((byte)(left - corner))); }
                    else { samples = Sse2.SubtractSaturate(samples, Vector128.Create((byte)(corner - left))); }
                    if (size == 8) { samples.GetLower().CopyTo(target); }
                    else { samples.CopyTo(target); }
                }
                else { for (int i = 0; i < size; i++) { target[i] = Clip(boundary[i] + left - corner); } }
            }
            return;
        }
        int stride = plane.Width;
        var block = plane.Block(x == 0 ? 0 : x - 1, y, x == 0 ? size : size + 1, size);
        int sum = 0, count = 0;
        for (int i = 0; i < size; i++)
        {
            int l = edge[15 - i] = x == 0 ? 129 : block[i * stride];
            int t = edge[17 + i] = y == 0 ? 127 : top[x + i];
            if (x != 0 || size == 4) { sum += l; count++; }
            if (y != 0 || size == 4) { sum += t; count++; }
        }
        if (size == 4)
        {
            int above = (x & 15) == 12 ? y & ~15 : y;
            if (mode is 2 or 4 or 7)
            {
                var extension = above == 0 ? default : plane.Row(above - 1);
                for (int i = 4; i < 8; i++) { edge[17 + i] = above == 0 ? 127 : extension[Math.Min(stride - 1, x + i)]; }
                edge[25] = edge[24];
            }
            edge[11] = edge[10] = edge[9] = edge[12];
        }
        int dc = count == 0 ? 128 : (sum + count / 2) / count;
        for (int j = 0; j < size; j++)
        {
            var row = block.Slice(j * stride + (x == 0 ? 0 : 1), size);
            if (mode == 0) { row.Fill((byte)dc); continue; }
            if (mode == 3) { row.Fill((byte)Smooth(edge, 15 - j)); continue; }
            if (mode == 2 && j != 0) { block.Slice(x == 0 ? 0 : 1, size).CopyTo(row); continue; }
            for (int i = 0; i < size; i++)
            {
                int t = 17 + i, l = 15 - j;
                row[i] = (byte)(mode switch
                {
                    1 => Clip(edge[t] + edge[l] - edge[16]),
                    2 => size == 4 ? Smooth(edge, t) : edge[t],
                    3 => size == 4 ? Smooth(edge, l) : edge[l],
                    4 => Smooth(edge, t + j + 1),
                    5 => Smooth(edge, 16 + i - j),
                    6 => Bend(edge, 2 * i - j, 1),
                    7 when i == 3 && j >= 2 => Smooth(edge, 20 + j),
                    7 => (j & 1) == 0 ? (edge[t + j / 2] + edge[t + j / 2 + 1] + 1) >> 1 : Smooth(edge, t + 1 + j / 2),
                    8 => Bend(edge, 2 * j - i, -1),
                    _ => (i & 1) == 0 ? (edge[l - i / 2] + edge[l - i / 2 - 1] + 1) >> 1 : Smooth(edge, l - 1 - i / 2)
                });
            }
        }
    }

    private static int Signed(int n) => Math.Clamp(n, -128, 127);

    private static void Filter(Band plane, ReadOnlySpan<byte> filters, int y, int size, int sharp, bool simple, bool vectorize)
    {
        Span<int> line = stackalloc int[8];
        int index = 0;
        for (int x = 0; x < plane.Width; x += size)
        {
            int flags = filters[index++], level = flags & 63;
            if (level == 0) { continue; }
            int interior = sharp == 0 ? level : Math.Max(1, Math.Min(9 - sharp, level >> (sharp > 4 ? 2 : 1)));
            int threshold = level >= 40 ? 2 : level >= 15 ? 1 : 0;
            for (int axis = 0; axis < 2; axis++)
            {
                for (int offset = 0; offset < size; offset += 4)
                {
                    if (offset == 0 ? (axis == 0 ? x : y) == 0 : flags < 64) { continue; }
                    if (vectorize && Sse2.IsSupported)
                    {
                        for (int k = 0; k < size; k += 8)
                        {
                            FilterEight(plane, x + (axis == 0 ? offset - 4 : k), y + (axis == 0 ? k : offset - 4),
                                axis == 0, interior, threshold, level, offset == 0, simple);
                        }
                        continue;
                    }
                    for (int k = 0; k < size; k++)
                    {
                        int bx = x + (axis == 0 ? offset : k), by = y + (axis == 0 ? k : offset);
                        for (int i = -4; i < 4; i++) { line[4 + i] = axis == 0 ? plane.Row(by)[bx + i] : plane.Row(by + i)[bx]; }
                        if (!Adjust(line, interior, threshold, level, offset == 0, simple)) { continue; }
                        for (int i = -3; i < 3; i++)
                        {
                            if (axis == 0) { plane.Row(by)[bx + i] = Clip(line[4 + i]); }
                            else { plane.Row(by + i)[bx] = Clip(line[4 + i]); }
                        }
                    }
                }
            }
        }
    }

    private static bool Adjust(Span<int> line, int interior, int threshold, int level, bool outer, bool simple)
    {
        int delta = line[4] - line[3], far = line[2] - line[5];
        if (2 * Math.Abs(delta) + Math.Abs(far) / 2 > 2 * level + interior + (outer ? 4 : 0)) { return false; }
        if (!simple)
        {
            for (int i = 1; i < 8; i++)
            {
                if (i != 4 && Math.Abs(line[i] - line[i - 1]) > interior) { return false; }
            }
        }
        bool high = simple || Math.Abs(line[3] - line[2]) > threshold || Math.Abs(line[4] - line[5]) > threshold;
        int change = Signed(3 * delta + (high || outer ? Signed(far) : 0));
        if (outer && !high)
        {
            for (int i = 0; i < 3; i++)
            {
                int adjustment = ((27 - i * 9) * change + 63) >> 7;
                line[3 - i] += adjustment;
                line[4 + i] -= adjustment;
            }
        }
        else
        {
            int adjustment = Signed(change + 4) >> 3;
            line[3] += Signed(change + 3) >> 3;
            line[4] -= adjustment;
            if (!high)
            {
                line[2] += (adjustment + 1) >> 1;
                line[5] -= (adjustment + 1) >> 1;
            }
        }
        return true;
    }
}
