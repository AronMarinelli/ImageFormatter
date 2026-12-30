using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ImageFormatter.Imaging.WebP;

internal static partial class WebPDecoder
{
    private struct Partition(int start, int end)
    {
        private int _index = start;
        private int _valid;
        private int _range = 255;
        private ulong _window;

        private void Refill(ReadOnlySpan<byte> source)
        {
            if (end - _index >= 4)
            {
                _window |= (ulong)BinaryPrimitives.ReadUInt32BigEndian(source[_index..]) << (32 - _valid);
                _index += 4;
                _valid += 32;
                return;
            }
            while (_index < end)
            {
                _window |= (ulong)source[_index++] << (56 - _valid);
                _valid += 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Bit(ReadOnlySpan<byte> source, int probability = 128)
        {
            int shift = BitOperations.LeadingZeroCount((uint)_range) - 24;
            if (_valid < 8 + shift) { Refill(source); Require(_valid >= 8 + shift); }
            _valid -= shift;
            ulong value = _window << shift;
            int range = _range << shift;
            int split = 1 + ((range - 1) * probability >> 8);
            ulong boundary = (ulong)split << 56;
            bool high = value >= boundary;
            _window = high ? value - boundary : value;
            _range = high ? range - split : split;
            return high;
        }
    }

    private ref struct Lossy(ReadOnlySpan<byte> source, bool vectorize, CancellationToken token)
    {
        private readonly ReadOnlySpan<byte> _source = source;
        private Partition _header = new(10, 10 + (Triple(source) >> 5));
        private Partition _tokens;
        private readonly byte[] _probabilities = Tables.Defaults.ToArray();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Flag(int p = 128) => _header.Bit(_source, p);
        private int Literal(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) { value = value * 2 + (Flag() ? 1 : 0); }
            return value;
        }

        private int Delta(int count)
        {
            if (!Flag()) { return 0; }
            int magnitude = Literal(count);
            return Flag() ? -magnitude : magnitude;
        }

        private int Mode(int above, int left)
        {
            var p = Tables.Modes[(9 * (10 * above + left))..];
            if (!Flag(p[0])) { return 0; }
            if (!Flag(p[1])) { return 1; }
            if (!Flag(p[2])) { return 2; }
            if (!Flag(p[3])) { return !Flag(p[4]) ? 3 : Flag(p[5]) ? 6 : 5; }
            return !Flag(p[6]) ? 4 : !Flag(p[7]) ? 7 : Flag(p[8]) ? 9 : 8;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool Token(int probability = 128) => _tokens.Bit(_source, probability);

        private int Magnitude(ReadOnlySpan<byte> p)
        {
            if (!Token(p[2])) { return 1; }
            if (!Token(p[3])) { return !Token(p[4]) ? 2 : Token(p[5]) ? 4 : 3; }
            if (!Token(p[6]))
            {
                if (!Token(p[7])) { return Token(159) ? 6 : 5; }
                return 7 + (Token(165) ? 2 : 0) + (Token(145) ? 1 : 0);
            }
            int category = Token(p[8]) ? (Token(p[10]) ? 6 : 5) : (Token(p[9]) ? 4 : 3);
            ReadOnlySpan<byte> extra = category switch
            {
                3 => [173, 148, 140],
                4 => [176, 155, 140, 135],
                5 => [180, 157, 141, 134, 130],
                _ => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129]
            };
            int value = 0;
            foreach (byte probability in extra) { value = value * 2 + (Token(probability) ? 1 : 0); }
            return 3 + (1 << category) + value;
        }

        private int Residual(scoped Span<int> block, int type, int context, int dc, int ac, bool skip)
        {
            block.Clear();
            if (skip) { return 0; }
            ReadOnlySpan<byte> bands = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];
            ReadOnlySpan<byte> scan = [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
            bool allowEnd = true;
            int present = 0;
            for (int i = type == 0 ? 1 : 0; i < 16; i++)
            {
                var p = _probabilities.AsSpan(((type * 8 + bands[i]) * 3 + context) * 11, 11);
                if (allowEnd && !Token(p[0])) { break; }
                present = 1;
                allowEnd = Token(p[1]);
                if (!allowEnd) { context = 0; continue; }
                int value = Magnitude(p);
                context = Math.Min(value, 2);
                block[scan[i]] = (short)((Token() ? -value : value) * (i == 0 ? dc : ac));
            }
            return present;
        }

        private static int Quant(int index) => Math.Clamp(index, 0, 127);

        internal void Decode(PlanarImage image, WebPHeader frame)
        {
            Require(!Flag());
            Flag();
            Span<int> segments = stackalloc int[8];
            segments.Clear();
            Span<int> tree = stackalloc int[3];
            bool map = false, absolute = false;
            if (Flag())
            {
                map = Flag();
                if (Flag())
                {
                    absolute = Flag();
                    for (int i = 0; i < 8; i++) { segments[i] = Delta(i < 4 ? 7 : 6); }
                }
                if (map) { for (int i = 0; i < 3; i++) { tree[i] = Flag() ? Literal(8) : 255; } }
            }
            bool simple = Flag();
            int level = Literal(6), sharp = Literal(3), reference = 0, modeDelta = 0;
            if (Flag() && Flag())
            {
                for (int i = 0; i < 8; i++)
                {
                    int delta = Delta(6);
                    if (i == 0) { reference = delta; }
                    if (i == 4) { modeDelta = delta; }
                }
            }
            int count = 1 << Literal(2);
            Span<Partition> partitions = stackalloc Partition[count];
            int sizes = 10 + (Triple(_source) >> 5);
            int start = sizes + 3 * (count - 1);
            Require(start <= _source.Length);
            for (int i = 0; i < count; i++)
            {
                int length = i == count - 1 ? _source.Length - start : Triple(_source[(sizes + i * 3)..]);
                Require(length <= _source.Length - start);
                partitions[i] = new(start, start + length);
                start += length;
            }
            int basis = Literal(7), ydc = Delta(4), wdc = Delta(4), wac = Delta(4), uvdc = Delta(4), uvac = Delta(4);
            Flag();
            for (int i = 0; i < _probabilities.Length; i++) { if (Flag(Tables.Updates[i])) { _probabilities[i] = (byte)Literal(8); } }
            int skipProbability = Flag() ? Literal(8) : -1;
            int cols = (frame.FrameWidth + 15) / 16, rows = (frame.FrameHeight + 15) / 16;
            int bands = Math.Min(3, rows);
            using var luma = new Plane(cols * 256, bands);
            using var cb = new Plane(cols * 64, bands);
            using var cr = new Plane(cols * 64, bands);
            Plane[] planes = [luma, cb, cr];
            int[] above = new int[cols * 13];
            Span<int> left = stackalloc int[13];
            Span<int> modes = stackalloc int[16];
            Span<int> walsh = stackalloc int[16];
            Span<int> block = stackalloc int[16];
            byte[] filters = new byte[cols * 2];
            for (int row = 0; row < rows; row++)
            {
                token.ThrowIfCancellationRequested();
                left.Clear();
                var yBand = new Band(luma, row, 16);
                var uBand = new Band(cb, row, 8);
                var vBand = new Band(cr, row, 8);
                _tokens = partitions[row % count];
                for (int col = 0; col < cols; col++)
                {
                    var top = above.AsSpan(13 * col, 13);
                    int segment = map ? (Flag(tree[0]) ? (Flag(tree[2]) ? 3 : 2) : (Flag(tree[1]) ? 1 : 0)) : 0;
                    bool skip = skipProbability >= 0 && Flag(skipProbability);
                    bool small = !Flag(145);
                    int mode = small ? 0 : Flag(156) ? (Flag() ? 1 : 3) : (Flag(163) ? 2 : 0);
                    for (int i = 0; i < 16; i++)
                    {
                        int a = 9 + i % 4, b = 9 + i / 4;
                        modes[i] = top[a] = left[b] = small ? Mode(top[a], left[b]) : mode;
                    }
                    int uv = !Flag(142) ? 0 : !Flag(114) ? 2 : Flag(183) ? 1 : 3;
                    int q = Quant((absolute ? 0 : basis) + segments[segment]);
                    int nonzero = 0;
                    if (!small)
                    {
                        nonzero = left[8] = top[8] = Residual(walsh, 1, left[8] + top[8], 2 * Tables.Dc[Quant(q + wdc)],
                            Math.Max(8, Tables.Ac[Quant(q + wac)] * 155 / 100), skip);
                        Inverse(walsh, true, vectorize);
                    }
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int logSide = channel == 0 ? 2 : 1;
                        int side = 1 << logSide;
                        int x = col * side * 4, y = row * side * 4;
                        var plane = channel == 0 ? yBand : channel == 1 ? uBand : vBand;
                        bool split = channel == 0 && small;
                        if (!split) { PredictBlock(plane, x, y, side * 4, channel == 0 ? mode : uv, vectorize); }
                        int dc = channel == 0 ? Tables.Dc[Quant(q + ydc)] : Math.Min(132, Tables.Dc[Quant(q + uvdc)]);
                        int ac = Tables.Ac[Quant(channel == 0 ? q : q + uvac)];
                        int offset = channel == 0 ? 0 : 2 + channel * 2;
                        for (int i = 0; i < side * side; i++)
                        {
                            int dx = i & (side - 1), dy = i >> logSide;
                            int bx = x + dx * 4, by = y + dy * 4;
                            int a = offset + dx, b = offset + dy;
                            if (split) { PredictBlock(plane, bx, by, 4, modes[i], vectorize); }
                            nonzero |= top[a] = left[b] = Residual(block, channel != 0 ? 2 : small ? 3 : 0, top[a] + left[b], dc, ac, skip);
                            if (channel == 0 && !small) { block[0] = walsh[i]; }
                            if (top[a] != 0 || block[0] != 0) { Reconstruct(plane, bx, by, block, vectorize); }
                        }
                    }
                    int strength = Math.Clamp((absolute ? 0 : level) + segments[4 + segment], 0, 63);
                    strength = Math.Clamp(strength + reference + (small ? modeDelta : 0), 0, 63);
                    filters[(row & 1) * cols + col] = (byte)(strength | (small || nonzero != 0 ? 64 : 0));
                }
                partitions[row % count] = _tokens;

                // Prediction needs the unfiltered band above. Filtering can still
                // change the previous band's last three rows.
                if (row > 0) { FinishBand(planes, image, frame, filters, row - 1, level, simple, sharp); }
            }
            FinishBand(planes, image, frame, filters, rows - 1, level, simple, sharp);
        }

        private readonly void FinishBand(Plane[] planes, PlanarImage image, WebPHeader frame, byte[] filters, int row, int level, bool simple, int sharp)
        {
            for (int i = 0; i < 3; i++)
            {
                int shift = i == 0 ? 0 : 1;
                int size = 16 >> shift;
                var band = new Band(planes[i], row, size);
                if (level != 0 && (!simple || i == 0))
                {
                    Filter(band, filters.AsSpan((row & 1) * (filters.Length / 2)), row * size, size, sharp, simple, vectorize);
                }
                int height = (frame.FrameHeight + shift) >> shift;
                int width = (frame.FrameWidth + shift) >> shift;
                int first = Math.Max(0, (row - 1) * size);
                int end = row * size + size >= height ? height : row * size;
                for (int y = first; y < end; y++)
                {
                    band.Row(y)[..width].CopyTo(image.ColorPlanes[i].Row((frame.Y >> shift) + y)[(frame.X >> shift)..]);
                }
            }
        }
    }
}
