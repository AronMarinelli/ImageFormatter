using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ImageFormatter.Imaging.WebP;

internal enum WebPEffort { Fast, Thorough }

internal static class WebPEncoder
{
    internal const int LumaDcReduction = 4;

    private static int ChromaDcReduction(int index) => Math.Max(0, index - 22) / 10;

    internal static void EncodeLossy(PlanarImage source, int quality, WebPEffort effort, IBufferWriter<byte> destination, CancellationToken cancellationToken)
        => Encode(source, quality, effort, destination, Vector128.IsHardwareAccelerated, null, cancellationToken);

    internal static void Encode(PlanarImage source, int quality, WebPEffort effort, IBufferWriter<byte> destination, bool simd, PlanarImage? unfiltered, CancellationToken cancellationToken)
        => Encode(source, quality, effort, destination, simd, unfiltered, RetryAt, cancellationToken);

    internal static void Encode(PlanarImage source, int quality, WebPEffort effort, IBufferWriter<byte> destination, bool simd, PlanarImage? unfiltered, int retryAt, CancellationToken cancellationToken, bool frameOnly = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retryAt);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retryAt, RetryAt);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(quality);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quality, 100);
        if (!Enum.IsDefined(effort))
        {
            throw new ArgumentOutOfRangeException(nameof(effort));
        }
        int width = source.Width, height = source.Height;
        if (width > 16383 || height > 16383 || source.ColorModel != ColorModel.YCbCrVideoRange || source.Alpha != null)
        {
            throw new ArgumentException("Expected opaque video-range 4:2:0 up to 16383 pixels per side.", nameof(source));
        }

        for (int i = 0; i < 3; i++)
        {
            var plane = source.ColorPlanes[i];
            if (plane is null || plane.Width != (i == 0 ? width : (width + 1) / 2) || plane.Height != (i == 0 ? height : (height + 1) / 2))
            {
                throw new ArgumentException("Invalid plane dimensions.", nameof(source));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        int q = 100 - quality;
        int columns = (width + 15) / 16, rows = (height + 15) / 16, count = columns * rows;
        using var y = new Prediction(columns, 16, simd);
        using var u = new Prediction(columns, 8, simd);
        using var v = new Prediction(columns, 8, simd);
        using var backup = new Plane(16, 16);
        using var header = new Partition();
        using var payload = new Partition();
        using var tokens = new Tokens();
        Span<Decision> small = count < 64 ? stackalloc Decision[count] : default;
        using var decisions = new Decisions(count, small);
        var segments = PlanSegments(source.ColorPlanes[0], columns, rows, decisions, q, cancellationToken);
        int stride = effort == WebPEffort.Fast && count > 512 ? 3 : 1;
        int sampled = columns * ((rows + stride - 1) / stride);
        Pass(source, y, u, v, backup, q, WebPEffort.Fast, columns, sampled, tokens, null, decisions, null, cancellationToken, segments, stride);
        tokens.Start(payload, (double)count / sampled);

        int skipped = Pass(source, y, u, v, backup, q, effort, columns, count, tokens, null, decisions, unfiltered, cancellationToken, segments);
        int probability = NonemptyProbability(skipped, count);
        WriteHeader(header, tokens, q, unfiltered == null, probability, segments);
        WriteDecisions(header, decisions, columns, rows, probability, segments, retryAt, cancellationToken);
        if (header.Length >= retryAt)
        {
            header.Reset();
            payload.Reset();
            WriteHeader(header, tokens, q, unfiltered == null, 0);
            Pass(source, y, u, v, backup, q, effort, columns, count, tokens, header, default, unfiltered, cancellationToken);
        }
        var first = header.Finish();
        var second = payload.Finish();
        int length = 10 + first.Length + second.Length;
        Span<byte> prefix = stackalloc byte[30];
        "RIFF"u8.CopyTo(prefix);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[4..], 12 + length + (length & 1));
        "WEBPVP8 "u8.CopyTo(prefix[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[16..], length);
        BinaryPrimitives.WriteInt32LittleEndian(prefix[20..], 16 + (first.Length << 5));
        prefix[23] = 157;
        prefix[24] = 1;
        prefix[25] = 42;
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[26..], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[28..], (ushort)height);
        destination.Write(frameOnly ? prefix[20..] : prefix);
        destination.Write(first);
        destination.Write(second);
        if (!frameOnly && (length & 1) != 0)
        {
            destination.Write<byte>([0]);
        }
    }

    [InlineArray(9)]
    private struct Decision
    {
        private byte _first;
    }

    private readonly ref struct Decisions : IDisposable
    {
        private readonly Decision[]? _prefix;
        private readonly Decision[]? _suffix;
        private readonly Span<Decision> _first;

        internal Decisions(int count, Span<Decision> small)
        {
            if (!small.IsEmpty)
            {
                _first = small;
                return;
            }

            // Splitting at a power of two bounds pool bucket slack to one third.
            int length = 1 << BitOperations.Log2((uint)count);
            _prefix = ArrayPool<Decision>.Shared.Rent(length);
            _first = _prefix.AsSpan(0, length);
            if (count > length)
            {
                _suffix = ArrayPool<Decision>.Shared.Rent(count - length);
            }
        }

        internal ref Decision this[int index] => ref (index < _first.Length ? ref _first[index] : ref _suffix![index - _first.Length]);

        public void Dispose()
        {
            if (_prefix != null)
            {
                ArrayPool<Decision>.Shared.Return(_prefix);
            }
            if (_suffix != null)
            {
                ArrayPool<Decision>.Shared.Return(_suffix);
            }
        }
    }

    private readonly record struct Segments(int Step, int Root, int Low, int High)
    {
        internal void WriteHeader(Partition header, int index, bool filter)
        {
            header.Bit(Step != 0);
            if (Step == 0)
            {
                return;
            }

            // RFC 6386 sections 9.3 and 19.2. The wire value for delta mode is zero.
            header.Bit(true);
            header.Bit(true);
            header.Bit(false);
            header.Bit(false);
            for (int i = 1; i < 4; i++)
            {
                header.Bit(true);
                header.Literal(i * Step, 7);
                header.Bit(false);
            }
            int extra = filter ? Math.Min(index, 50) : 0;
            WriteFilterDelta(header, (3 * extra + 25) / 50);
            WriteFilterDelta(header, (2 * extra + 25) / 50);
            header.Literal(0, 2);
            header.Bit(true);
            header.Literal(Root, 8);
            header.Bit(true);
            header.Literal(Low, 8);
            header.Bit(true);
            header.Literal(High, 8);
        }

        private static void WriteFilterDelta(Partition header, int delta)
        {
            header.Bit(delta != 0);
            if (delta != 0)
            {
                header.Literal(delta, 6);
                header.Bit(false);
            }
        }

        internal void WriteId(Partition header, int id)
        {
            if (Step != 0)
            {
                header.Bit(id >= 2, Root);
                header.Bit((id & 1) != 0, id < 2 ? Low : High);
            }
        }
    }

    private static Segments PlanSegments(Plane luma, int columns, int rows, Decisions decisions, int q, CancellationToken cancellationToken)
    {
        Span<int> totals = stackalloc int[4];
        totals.Clear();
        int step = Math.Min(4, q);
        for (int row = 0; row < rows; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int col = 0; col < columns; col++)
            {
                int id = step == 0 ? 0 : Activity(luma, col * 16, row * 16);
                decisions[row * columns + col][0] = (byte)(id << 6);
                totals[id]++;
            }
        }

        int count = columns * rows;
        if (totals.Contains(count))
        {
            return default;
        }
        return new Segments(step, NonemptyProbability(totals[2] + totals[3], count),
            NonemptyProbability(totals[1], Math.Max(1, totals[0] + totals[1])),
            NonemptyProbability(totals[3], Math.Max(1, totals[2] + totals[3])));
    }

    internal static int Activity(Plane luma, int x, int y)
    {
        int width = Math.Min(16, luma.Width - x), height = Math.Min(16, luma.Height - y);
        int difference = 0;
        for (int i = 1; i < height; i++)
        {
            var current = luma.Row(y + i).Slice(x, width);
            var previous = luma.Row(y + i - 1).Slice(x, width);
            for (int j = 1; j < width; j++)
            {
                difference += Math.Min(16, Math.Abs(current[j] - current[j - 1]))
                    + Math.Min(16, Math.Abs(current[j] - previous[j]));
            }
        }
        int pairs = 2 * (width - 1) * (height - 1);
        return difference <= 2 * pairs ? 0 : difference <= 6 * pairs ? 1 : difference <= 12 * pairs ? 2 : 3;
    }

    // RFC 6386 sections 9 and 11.
    private static void WriteHeader(Partition header, Tokens tokens, int q, bool filter, int probability, Segments segments = default)
    {
        header.Literal(0, 2);
        segments.WriteHeader(header, q, filter);
        header.Bit(false);
        header.Literal(filter ? Math.Clamp((q - 18) / 2, (q + 2) / 8, 16) : 0, 6);
        header.Literal(0, 6);
        header.Literal(q, 7);
        header.Bit(true);
        header.Literal(LumaDcReduction, 4);
        header.Bit(true);
        header.Literal(0, 2);
        int chromaReduction = ChromaDcReduction(q);
        header.Bit(chromaReduction != 0);
        if (chromaReduction != 0)
        {
            header.Literal(chromaReduction, 4);
            header.Bit(true);
        }
        header.Literal(0, 2);
        tokens.WriteUpdates(header);
        header.Bit(probability != 0);
        if (probability != 0)
        {
            header.Literal(probability, 8);
        }
    }

    private static void WriteDecisions(Partition header, Decisions decisions, int columns, int rows, int probability, Segments segments, int stop, CancellationToken cancellationToken)
    {
        Span<byte> top = stackalloc byte[columns * 13];
        top.Clear();
        Span<byte> left = stackalloc byte[13];
        Span<byte> modes = stackalloc byte[16];
        for (int row = 0; row < rows; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            left.Clear();
            for (int col = 0; col < columns; col++)
            {
                if (header.Length >= stop)
                {
                    return;
                }
                ref var decision = ref decisions[row * columns + col];
                int flags = decision[0], ym = flags & 7;
                segments.WriteId(header, flags >> 6);
                if (ym == 4)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        modes[2 * i] = (byte)(decision[i + 1] & 15);
                        modes[2 * i + 1] = (byte)(decision[i + 1] >> 4);
                    }
                }
                WriteModes(header, ym, (flags >> 3) & 3, modes, top.Slice(col * 13, 13), left, probability, (flags & 32) != 0);
            }
        }
    }

    internal const int RetryAt = (1 << 19) - 128;

    internal static bool LimitModes(int bytes, int remaining)
        => bytes * 8L + remaining * 3.75 > RetryAt * 8 - 2048;

    private static int NonemptyProbability(int skips, int count)
        => Math.Clamp(256 - (256 * skips + count / 2) / count, 1, 255);

    private static int Pass(PlanarImage source, Prediction y, Prediction u, Prediction v, Plane backup, int frameQ, WebPEffort effort, int columns,
        int remaining, Tokens tokens, Partition? header, Decisions decisions, PlanarImage? unfiltered, CancellationToken cancellationToken, Segments segments = default, int stride = 1)
    {
        Span<byte> top = stackalloc byte[columns * 13];
        top.Clear();
        Span<byte> left = stackalloc byte[13];
        Span<int> alternative = stackalloc int[272];
        Span<int> levels = stackalloc int[400];
        Span<int> prediction = stackalloc int[1024];
        Span<byte> modes = stackalloc byte[16];
        int skipped = 0;
        int chromaReduction = ChromaDcReduction(frameQ);
        for (int row = 0; remaining > 0; row += stride)
        {
            if (stride > 1 && row > 0)
            {
                y.SeedTop(source.ColorPlanes[0], row);
                u.SeedTop(source.ColorPlanes[1], row);
                v.SeedTop(source.ColorPlanes[2], row);
            }
            y.BeginRow(row);
            u.BeginRow(row);
            v.BeginRow(row);
            left.Clear();
            for (int col = 0; col < columns && remaining > 0; col++, remaining--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = row * columns + col;
                int id = segments.Step == 0 ? 0 : decisions[index][0] >> 6;
                int q = frameQ + id * segments.Step;
                int lambda = Math.Max(1, Tables.Ac[q] * Tables.Ac[q] / 35);

                y.Load(source.ColorPlanes[0], col);
                u.Load(source.ColorPlanes[1], col);
                v.Load(source.ColorPlanes[2], col);
                var above = top.Slice(col * 13, 13);
                // Reserve enough of the 19-bit first partition for DC modes on all remaining blocks.
                bool limited = header != null && LimitModes(header.Length, remaining);
                int ym = y.Choose(prediction, lambda, limited, out int runnerUp);
                int error = y.Encode(levels, prediction[(ym * 256)..], q);
                if (!limited && (error > 0 || levels[..272].ContainsAnyExcept(0)))
                {
                    int rate = LumaRate(tokens, levels, ym, above, left);
                    if (effort == WebPEffort.Thorough)
                    {
                        int alt = y.Encode(alternative, prediction[(runnerUp * 256)..], q, backup);
                        int altRate = LumaRate(tokens, alternative, runnerUp, above, left);
                        if (alt + lambda * altRate / 16 < error + lambda * rate / 16)
                        {
                            error = alt;
                            rate = altRate;
                            ym = runnerUp;
                            alternative.CopyTo(levels);
                            for (int i = 0; i < 16; i++)
                            {
                                backup.Row(i).CopyTo(y.Row(i));
                            }
                        }
                    }
                    ym = TrySmall(y, backup, ym, error + lambda * rate / 16, lambda, q, levels, modes, above, left, tokens);
                }

                int uv = u.Choose(prediction, lambda, limited, out runnerUp, v);
                int chroma = u.Encode(levels[272..], prediction[(uv * 128)..], q, dcReduction: chromaReduction);
                chroma += v.Encode(levels[336..], prediction[(uv * 128 + 64)..], q, dcReduction: chromaReduction);
                if (!limited && effort == WebPEffort.Thorough && (chroma != 0 || levels[272..].ContainsAnyExcept(0)))
                {
                    int alt = u.Encode(alternative, prediction[(runnerUp * 128)..], q, backup, dcReduction: chromaReduction);
                    alt += v.Encode(alternative[64..], prediction[(runnerUp * 128 + 64)..], q, backup, 8, chromaReduction);
                    if (alt + lambda * ChromaRate(tokens, alternative, runnerUp, above, left) / 16 < chroma + lambda * ChromaRate(tokens, levels[272..], uv, above, left) / 16)
                    {
                        uv = runnerUp;
                        alternative[..128].CopyTo(levels[272..]);
                        for (int i = 0; i < 8; i++)
                        {
                            backup.Row(i)[..8].CopyTo(u.Row(i));
                            backup.Row(i)[8..].CopyTo(v.Row(i));
                        }
                    }
                }
                bool empty = !levels.ContainsAnyExcept(0);
                if (empty)
                {
                    skipped++;
                }

                if (header != null)
                {
                    WriteModes(header, ym, uv, modes, above, left, 0, empty);
                }
                else
                {
                    if (tokens.IsWriting)
                    {
                        ref var decision = ref decisions[index];
                        decision[0] = (byte)(ym | (id << 6) | (uv << 3) | (empty ? 32 : 0));
                        if (ym == 4)
                        {
                            for (int i = 0; i < 8; i++)
                            {
                                decision[i + 1] = (byte)(modes[2 * i] | (modes[2 * i + 1] << 4));
                            }
                        }
                    }
                    for (int i = 0; i < 4; i++)
                    {
                        above[9 + i] = ym == 4 ? modes[12 + i] : SmallMode(ym);
                        left[9 + i] = ym == 4 ? modes[4 * i + 3] : SmallMode(ym);
                    }
                }

                if (unfiltered != null)
                {
                    Copy(y, unfiltered.ColorPlanes[0], col, row, 16);
                    Copy(u, unfiltered.ColorPlanes[1], col, row, 8);
                    Copy(v, unfiltered.ColorPlanes[2], col, row, 8);
                }

                if (empty && header == null)
                {
                    above[..(ym == 4 ? 8 : 9)].Clear();
                    left[..(ym == 4 ? 8 : 9)].Clear();
                    continue;
                }

                if (ym != 4)
                {
                    above[8] = left[8] = tokens.Block(levels[256..272], 1, above[8] + left[8]);
                }

                for (int b = 0; b < 24; b++)
                {
                    int x = b < 16 ? b % 4 : 4 + (b - 16) / 4 * 2 + b % 2;
                    int z = b < 16 ? b / 4 : 4 + (b - 16) / 4 * 2 + b % 4 / 2;
                    int type = b >= 16 ? 2 : ym == 4 ? 3 : 0;
                    above[x] = left[z] = tokens.Block(levels.Slice((b < 16 ? b : b + 1) * 16, 16), type, above[x] + left[z]);
                }
            }
        }

        return skipped;
    }

    private static void Copy(Prediction prediction, Plane plane, int col, int row, int n)
    {
        for (int i = 0; i < n && row * n + i < plane.Height; i++)
        {
            prediction.Row(i)[..Math.Min(n, plane.Width - col * n)].CopyTo(plane.Row(row * n + i)[(col * n)..]);
        }
    }

    private static readonly int[] ModePrices = Enumerable.Range(0, 1000).Select(i => SmallCode(null, i / 10 * 9, i % 10)).ToArray();

    internal static int LargeCost(int m, bool chroma)
    {
        if (chroma)
        {
            return Tokens.BitCost(142, m != 0) + (m == 0 ? 0 : Tokens.BitCost(114, m >= 2) + (m < 2 ? 0 : Tokens.BitCost(183, m == 3)));
        }
        return Tokens.BitCost(145, true) + Tokens.BitCost(156, m >= 2) + Tokens.BitCost(m >= 2 ? 128 : 163, (m & 1) != 0);
    }

    // RFC 6386 11.2. The same tree gives the search prices and the coded bits.
    private static int SmallCode(Partition? output, int offset, int mode)
    {
        int cost = 0;
        void Branch(int node, bool one)
        {
            int p = Tables.Modes[offset + node];
            if (output == null)
            {
                cost += Tokens.BitCost(p, one);
            }
            else
            {
                output.Bit(one, p);
            }
        }
        for (int i = 0; i < 3; i++)
        {
            Branch(i, mode != i);
            if (mode == i)
            {
                return cost;
            }
        }
        bool right = mode == 4 || mode >= 7;
        Branch(3, right);
        if (!right)
        {
            Branch(4, mode != 3);
            if (mode != 3)
            {
                Branch(5, mode == 6);
            }
        }
        else
        {
            Branch(6, mode != 4);
            if (mode != 4)
            {
                Branch(7, mode != 7);
                if (mode != 7)
                {
                    Branch(8, mode == 9);
                }
            }
        }
        return cost;
    }

    private static int LumaRate(Tokens tokens, ReadOnlySpan<int> levels, int mode, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        Span<byte> top = stackalloc byte[4], side = stackalloc byte[4];
        above[..4].CopyTo(top);
        left[..4].CopyTo(side);
        int rate = LargeCost(mode, false) - Tokens.BitCost(145, false) + tokens.Cost(levels[256..272], 1, above[8] + left[8], out _);
        for (int b = 0; b < 16; b++)
        {
            rate += tokens.Cost(levels.Slice(b * 16, 16), 0, top[b % 4] + side[b / 4], out byte nz);
            top[b % 4] = side[b / 4] = nz;
        }
        return rate;
    }

    private static int ChromaRate(Tokens tokens, ReadOnlySpan<int> levels, int mode, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left)
    {
        Span<byte> top = stackalloc byte[4], side = stackalloc byte[4];
        above[4..8].CopyTo(top);
        left[4..8].CopyTo(side);
        int rate = LargeCost(mode, true);
        for (int b = 0; b < 8; b++)
        {
            int x = b / 4 * 2 + b % 2, y = b / 2;
            rate += tokens.Cost(levels.Slice(b * 16, 16), 2, top[x] + side[y], out byte nz);
            top[x] = side[y] = nz;
        }
        return rate;
    }

    private static int TrySmall(Prediction y, Plane backup, int mode, int budget, int lambda, int q,
        Span<int> levels, Span<byte> modes, Span<byte> above, Span<byte> left, Tokens tokens)
    {
        Span<int> trial = stackalloc int[256];
        Span<int> predictions = stackalloc int[160];
        Span<int> input = stackalloc int[16];
        Span<int> pixels = stackalloc int[16];
        Span<int> candidate = stackalloc int[16];

        Span<byte> top = stackalloc byte[4], side = stackalloc byte[4];
        above[..4].CopyTo(top);
        left[..4].CopyTo(side);
        for (int i = 0; i < 16; i++)
        {
            y.Row(i).CopyTo(backup.Row(i));
        }

        for (int b = 0; b < 16; b++)
        {
            int x = b % 4 * 4, z = b / 4 * 4;
            int a = z == 0 ? above[9 + b % 4] : modes[b - 4];
            int l = x == 0 ? left[9 + b / 4] : modes[b - 1];
            int offset = (a * 10 + l) * 10;
            y.Candidates(x, z, predictions, input);
            int best = int.MaxValue, next = int.MaxValue, first = 0, second = 0;
            for (int m = 0; m < 10; m++)
            {
                int distance = y.Distance(input, predictions.Slice(m * 16, 16)) + lambda * ModePrices[offset + m] / 16;
                if (distance < best)
                {
                    next = best;
                    second = first;
                    best = distance;
                    first = m;
                }
                else if (distance < next)
                {
                    next = distance;
                    second = m;
                }
            }
            int minimum = int.MaxValue, context = top[b % 4] + side[b / 4];
            for (int t = 0; t < (tokens.IsWriting ? 2 : 1); t++)
            {
                int m = t == 0 ? first : second;
                int distortion = y.Trial(input, predictions.Slice(m * 16, 16), candidate, pixels, q);
                int price = tokens.Cost(candidate, 3, context, out byte nz) + ModePrices[offset + m];
                int cost = distortion + lambda * price / 16;
                if (cost < minimum)
                {
                    minimum = cost;
                    modes[b] = (byte)m;
                    top[b % 4] = side[b / 4] = nz;
                    candidate.CopyTo(trial[(b * 16)..]);
                    for (int i = 0; i < 4; i++)
                    {
                        var row = y.Row(z + i)[x..];
                        for (int j = 0; j < 4; j++)
                        {
                            row[j] = (byte)pixels[4 * i + j];
                        }
                    }
                }
            }
            budget -= minimum;
            if (budget <= 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    backup.Row(i).CopyTo(y.Row(i));
                }
                return mode;
            }
        }
        trial.CopyTo(levels);
        levels[256..272].Clear();
        return 4;
    }

    private static byte SmallMode(int mode) => (byte)(mode == 0 ? 0 : mode == 3 ? 1 : mode + 1);

    // RFC 6386 11.2 and 11.4.
    internal static void WriteModes(Partition header, int ym, int uv, ReadOnlySpan<byte> modes, Span<byte> above, Span<byte> left, int skipProbability, bool empty)
    {
        if (skipProbability != 0)
        {
            header.Bit(empty, skipProbability);
        }
        header.Bit(ym != 4, 145);
        if (ym == 4)
        {
            for (int i = 0; i < 16; i++)
            {
                int x = 9 + i % 4, z = 9 + i / 4;
                int offset = (above[x] * 10 + left[z]) * 9;
                int m = modes[i];
                SmallCode(header, offset, m);
                above[x] = left[z] = (byte)m;
            }
        }
        else
        {
            header.Bit(ym >= 2, 156);
            header.Bit((ym & 1) != 0, ym >= 2 ? 128 : 163);
            above[9..].Fill(SmallMode(ym));
            left[9..].Fill(SmallMode(ym));
        }

        header.Bit(uv != 0, 142);
        if (uv != 0)
        {
            header.Bit(uv >= 2, 114);
            if (uv >= 2)
            {
                header.Bit(uv == 3, 183);
            }
        }
    }
}
