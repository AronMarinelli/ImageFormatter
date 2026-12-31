using System.Buffers.Binary;
using System.Numerics;

namespace ImageFormatter.Imaging.WebP.Lossless;

/// <summary>Writes one byte per pixel as a lossless picture with only a green channel, RFC 9649 section 2.7.1.2.</summary>
internal static class AlphaEncoder
{
    // RFC 9649 section 3.6.2.2 ends the distance codes at 2^20, of which 120 name a nearby pixel.
    private const int Window = 1 << 20;
    private const int MaximumDistance = Window - 120;
    private const int MaximumLength = 4096;
    private const int MinimumLength = 4;
    private const int FarLength = 8;
    private const int LongEnough = 64;

    /// <summary>
    /// Six bytes per pixel: the filtered samples take 1, matches at most 2, the best result 1, and the next one 2 while its pages are
    /// joined. The search takes four bytes per position in its window.
    /// </summary>
    internal static long WorkingBytes(int width, int height)
    {
        long pixels = (long)width * height;
        return (6 * pixels) + Math.Min(6L << 20, (1L << 20) + (8 * pixels));
    }

    internal static byte[] Encode(Plane alpha, bool thorough, CancellationToken token)
    {
        int width = alpha.Width, height = alpha.Height;
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            foreach (byte value in alpha.Row(y)) { histogram[value]++; }
        }
        int colors = 256 - histogram.Count(0);

        byte[]? best = null;
        using var samples = new Plane(width * height, 1);
        var data = samples.Row(0);
        var tables = new Tables(data.Length);
        if (colors <= 16)
        {
            var header = new Bits();
            int packed = Pack(alpha, histogram, colors, header, data, token);
            best = Smallest(header, data[..(packed * height)], packed, 0, tables, thorough, null, width * height, token);
        }
        if (colors > 16 || thorough)
        {
            Span<int> filters = [0, 1, 2, 3];
            Rank(alpha, filters, data, tables, token);
            foreach (int filter in filters[..(thorough ? 2 : 1)])
            {
                Filter(alpha, filter, data, token);
                var header = new Bits();
                header.Put(0, 1);
                best = Smallest(header, data, width, filter, tables, thorough, best, width * height, token);
            }
        }
        if (best == null)
        {
            best = GC.AllocateUninitializedArray<byte>(width * height + 1);
            best[0] = 0;
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                alpha.Row(y).CopyTo(best.AsSpan(1 + y * width));
            }
        }
        return best;
    }

    /// <summary>A deeper search finds longer matches but not always a smaller file, so Thorough also keeps the result of Fast.</summary>
    private static byte[]? Smallest(Bits header, ReadOnlySpan<byte> data, int width, int filter, Tables tables, bool thorough,
        byte[]? best, int raw, CancellationToken token)
    {
        best = Compress(header.Copy(token), data, width, filter, tables, false, best?.Length - 1 ?? raw, out _, token) ?? best;
        return thorough ? Compress(header, data, width, filter, tables, true, best?.Length - 1 ?? raw, out _, token) ?? best : best;
    }

    private static int Pack(Plane alpha, ReadOnlySpan<int> histogram, int colors, Bits header, Span<byte> data, CancellationToken token)
    {
        header.Put(7, 3);
        header.Put(colors - 1, 8);
        using var palette = new Plane(4 * colors, 1);
        var deltas = palette.Row(0);
        Span<byte> indices = stackalloc byte[256];
        int next = 0, prior = 0;
        for (int value = 0; value < 256; value++)
        {
            if (histogram[value] == 0) { continue; }
            indices[value] = (byte)next;
            deltas.Set(next++, (value - prior) << 8);
            prior = value;
        }
        Entropy.Auxiliary(header, deltas, colors, token);
        header.Put(0, 1);

        int depth = colors <= 2 ? 1 : colors <= 4 ? 2 : 4;
        int perByte = 8 / depth;
        int packed = (alpha.Width + perByte - 1) / perByte;
        for (int y = 0; y < alpha.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            var output = data.Slice(y * packed, packed);
            output.Clear();
            var row = alpha.Row(y);
            for (int x = 0; x < row.Length; x++)
            {
                output[x / perByte] |= (byte)(indices[row[x]] << (x % perByte * depth));
            }
        }
        return packed;
    }

    // RFC 9649 section 2.7.1.2.
    private static void Residuals(ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, int filter, Span<byte> output)
    {
        if (filter == 0)
        {
            row.CopyTo(output);
            return;
        }
        if (above.IsEmpty)
        {
            filter = 1;
        }
        output[0] = (byte)(row[0] - (above.IsEmpty ? 0 : above[0]));
        for (int x = 1; x < row.Length; x++)
        {
            int estimate = filter switch
            {
                1 => row[x - 1],
                2 => above[x],
                _ => Math.Clamp(row[x - 1] + above[x] - above[x - 1], 0, 255)
            };
            output[x] = (byte)(row[x] - estimate);
        }
    }

    private static void Filter(Plane alpha, int filter, Span<byte> data, CancellationToken token)
    {
        for (int y = 0; y < alpha.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            Residuals(alpha.Row(y), y == 0 ? default : alpha.Row(y - 1), filter, data.Slice(y * alpha.Width, alpha.Width));
        }
    }

    /// <summary>Puts the filter first that makes the smallest file of a sample: eight bands of sixteen rows, or everything if there is
    /// no more than that.</summary>
    private static void Rank(Plane alpha, Span<int> filters, Span<byte> data, Tables tables, CancellationToken token)
    {
        const int bands = 8, rows = 16;
        bool whole = alpha.Height <= bands * rows;
        int height = whole ? alpha.Height : bands * rows;
        Span<long> sizes = stackalloc long[filters.Length];
        foreach (int filter in filters)
        {
            for (int i = 0; i < height; i++)
            {
                token.ThrowIfCancellationRequested();
                int y = whole ? i : (i / rows * (alpha.Height - rows) / (bands - 1)) + (i % rows);
                Residuals(alpha.Row(y), y == 0 ? default : alpha.Row(y - 1), filter, data.Slice(i * alpha.Width, alpha.Width));
            }
            Compress(new Bits(), data[..(height * alpha.Width)], alpha.Width, filter, tables, false, 0, out sizes[filter], token);
        }
        sizes.Sort(filters);
    }

    /// <returns>Null unless the result is shorter than the limit in bytes, which excludes the byte for the method.</returns>
    private static byte[]? Compress(Bits bits, ReadOnlySpan<byte> data, int width, int filter, Tables tables, bool thorough, int limit,
        out long size, CancellationToken token)
    {
        var matches = Parse(data, width, tables, thorough, token);
        bits.Put(0, 1);
        bits.Put(0, 1);
        Prefix[] codes = [new(280), new(256), new(256), new(256), new(40)];
        long extra = 0;
        int start = 0;
        foreach (long[] page in matches.Pages)
        {
            token.ThrowIfCancellationRequested();
            foreach (long packed in page)
            {
                if (packed == 0) { break; }
                var match = Match.Unpack(packed);
                Count(data[start..match.Start], codes[0], token);
                int length = Entropy.Symbol(match.Length), distance = Entropy.Symbol(match.Distance);
                codes[0].Counts[256 + length]++;
                codes[4].Counts[distance]++;
                extra += Math.Max(0, length / 2 - 1) + Math.Max(0, distance / 2 - 1);
                start = match.Start + match.Length;
            }
        }
        Count(data[start..], codes[0], token);
        foreach (var code in codes) { code.Write(bits, true); }
        size = (bits.Length + extra + codes[0].DataBits + codes[4].DataBits + 7) / 8;
        if (size >= limit)
        {
            return null;
        }

        start = 0;
        foreach (long[] page in matches.Pages)
        {
            token.ThrowIfCancellationRequested();
            foreach (long packed in page)
            {
                if (packed == 0) { break; }
                var match = Match.Unpack(packed);
                Emit(data[start..match.Start], codes[0], bits, token);
                int length = Entropy.Symbol(match.Length), distance = Entropy.Symbol(match.Distance);
                codes[0].Emit(bits, 256 + length);
                bits.Put(match.Length - 1, Math.Max(0, length / 2 - 1));
                codes[4].Emit(bits, distance);
                bits.Put(match.Distance - 1, Math.Max(0, distance / 2 - 1));
                start = match.Start + match.Length;
            }
        }
        Emit(data[start..], codes[0], bits, token);
        return bits.Finish(token, (byte)(1 + 4 * filter));
    }

    private static void Count(ReadOnlySpan<byte> literals, Prefix code, CancellationToken token)
    {
        while (!literals.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var part = literals[..Math.Min(MaximumLength, literals.Length)];
            foreach (byte value in part) { code.Counts[value]++; }
            literals = literals[part.Length..];
        }
    }

    private static void Emit(ReadOnlySpan<byte> literals, Prefix code, Bits bits, CancellationToken token)
    {
        while (!literals.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var part = literals[..Math.Min(MaximumLength, literals.Length)];
            foreach (byte value in part) { code.Emit(bits, value); }
            literals = literals[part.Length..];
        }
    }

    /// <summary>Eight bytes with the length first, so that no match gives zero.</summary>
    private readonly record struct Match(int Start, int Length, int Distance)
    {
        internal long Pack() => (long)Length << 49 | (long)(Distance - 1) << 29 | (uint)Start;

        internal static Match Unpack(long value) => new((int)(value & ((1 << 29) - 1)), (int)(value >> 49), (int)(value >> 29 & (Window - 1)) + 1);
    }

    private sealed class Matches
    {
        internal List<long[]> Pages { get; } = [];
        private int _used = PageSize;
        private const int PageSize = 8192;

        internal void Add(Match match)
        {
            if (_used == PageSize)
            {
                Pages.Add(new long[PageSize]);
                _used = 0;
            }
            Pages[^1][_used++] = match.Pack();
        }
    }

    private static uint Four(ReadOnlySpan<byte> data, int i) => BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);

    private static Matches Parse(ReadOnlySpan<byte> data, int width, Tables tables, bool thorough, CancellationToken token)
    {
        var matches = new Matches();
        var search = new Search(data, width, tables, thorough ? 128 : 32, thorough ? 4 : 1);
        int end = data.Length - MinimumLength;
        int check = 0;
        Match? ahead = null;
        int misses = 0;
        for (int i = 0; i <= end;)
        {
            if (i >= check)
            {
                token.ThrowIfCancellationRequested();
                check = i + 8192;
            }
            var match = ahead ?? search.Longest(i);
            ahead = null;
            if (match.Length is >= MinimumLength and < LongEnough && i < end)
            {
                var later = search.Longest(i + 1);
                if (later.Length > match.Length)
                {
                    match = default;
                    ahead = later;
                }
            }
            if (match.Length == 0)
            {
                // Noise has nothing to find, so the longer that lasts, the fewer places are searched.
                i += ahead == null ? 1 + Math.Min(misses++ / 128, 7) : 1;
                continue;
            }
            misses = 0;
            matches.Add(match);
            i += match.Length;
        }
        return matches;
    }

    private sealed class Tables
    {
        internal int[] Heads { get; }
        internal int[] Previous { get; }

        internal Tables(int length)
        {
            int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(length, 16, Window));
            Heads = new int[Math.Min(65536, size)];
            Previous = GC.AllocateUninitializedArray<int>(size);
        }
    }

    private ref struct Search
    {
        private readonly ReadOnlySpan<byte> _data;
        private readonly int[] _heads;
        private readonly int[] _previous;
        private readonly int[] _near;
        private readonly Dictionary<int, int> _codes;
        private readonly int _depth;
        private readonly int _effortPerPixel;
        private int _inserted;
        private int _runEnd;
        private long _effort;

        internal Search(ReadOnlySpan<byte> data, int width, Tables tables, int depth, int effortPerPixel)
        {
            _data = data;
            _depth = depth;
            _effortPerPixel = effortPerPixel;
            _heads = tables.Heads;
            _heads.AsSpan().Clear();
            _previous = tables.Previous;
            _near = new int[12];
            _codes = Entropy.Neighbors(width, _near);
        }

        /// <summary>Positions in a run of equal samples also match on what is left of it, which finds the runs that end alike.</summary>
        private int Slot(int i)
        {
            uint four = Four(_data, i);
            uint hash = four * 0x9e3779b9u;
            if (four == BitOperations.RotateLeft(four, 8))
            {
                if (_runEnd < i + MinimumLength)
                {
                    int same = _data[(i + MinimumLength)..].IndexOfAnyExcept(_data[i]);
                    _runEnd = same < 0 ? _data.Length : i + MinimumLength + same;
                }
                hash ^= (uint)Math.Min(MaximumLength, _runEnd - i) * 0x7f4a7c15u;
            }
            return (int)(hash * 2654435761u >> 16) & (_heads.Length - 1);
        }

        internal Match Longest(int i)
        {
            for (; _inserted <= i; _inserted++)
            {
                int slot = Slot(_inserted);
                _previous[_inserted & (_previous.Length - 1)] = _heads[slot] - 1;
                _heads[slot] = _inserted + 1;
            }
            var rest = _data.Slice(i, Math.Min(MaximumLength, _data.Length - i));
            uint start = Four(_data, i);
            int best = MinimumLength - 1, distance = 0;
            foreach (int d in _near)
            {
                if (d > 0 && d <= i && Four(_data, i - d) == start)
                {
                    int length = rest.CommonPrefixLength(_data.Slice(i - d, rest.Length));
                    if (length > best) { best = length; distance = d; }
                }
            }
            int longest = Math.Max(best, FarLength - 1);
            int j = _previous[i & (_previous.Length - 1)];
            // Noise in a few levels fills every chain, so the search goes no deeper than the pixels so far have earned.
            int reach = _effort < _effortPerPixel * (i + 65536L) ? _depth : 1;
            for (int attempt = 0; attempt < reach && longest < rest.Length && j >= 0 && i - j <= Math.Min(MaximumDistance, _previous.Length); attempt++)
            {
                _effort++;
                if (_data[j + longest] == rest[longest] && Four(_data, j) == start)
                {
                    int length = rest.CommonPrefixLength(_data.Slice(j, rest.Length));
                    _effort += length / 32;
                    if (length > longest) { longest = best = length; distance = i - j; }
                }
                int next = _previous[j & (_previous.Length - 1)];
                if (next >= j) { break; }
                j = next;
            }
            return distance == 0 ? default : new(i, best, _codes.GetValueOrDefault(distance, distance + 120));
        }
    }
}
