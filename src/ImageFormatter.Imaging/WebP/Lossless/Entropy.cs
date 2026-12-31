using System.Buffers.Binary;
using System.Numerics;

namespace ImageFormatter.Imaging.WebP.Lossless;

internal static class Entropy
{
    internal static int Pixel(this ReadOnlySpan<byte> data, int i) =>
        BinaryPrimitives.ReadInt32LittleEndian(data[(4 * i)..]);

    internal static void Set(this Span<byte> data, int i, int pixel) =>
        BinaryPrimitives.WriteInt32LittleEndian(data[(4 * i)..], pixel);

    internal const int EffortPerPixel = 16;

    internal readonly record struct Match(int Length, int Distance);

    internal static Match[] Parse(ReadOnlySpan<byte> data, int width, int depth, CancellationToken token, out long effort)
    {
        var n = data.Length / 4;
        var heads = new int[Math.Min(65536, (int)BitOperations.RoundUpToPowerOf2((uint)n))];
        var previous = GC.AllocateUninitializedArray<int>(n);
        var matches = GC.AllocateUninitializedArray<Match>(n);
        // Only token starts are read. The final two pixels cannot start a three-pixel match.
        matches.AsSpan(Math.Max(0, n - 2)).Clear();
        var runEnd = 0;
        for (var i = 0; i + 2 < n; i++)
        {
            if ((i & 8191) == 0) { token.ThrowIfCancellationRequested(); }
            var hash = (uint)data.Pixel(i) * 0x9e3779b9u ^ (uint)data.Pixel(i + 1) * 0x7f4a7c15u ^ (uint)data.Pixel(i + 2);
            if (depth >= 8 && data.Pixel(i) == data.Pixel(i + 1) && data.Pixel(i) == data.Pixel(i + 2))
            {
                if (runEnd <= i)
                {
                    runEnd = i + 3;
                    while (runEnd < n && data.Pixel(runEnd) == data.Pixel(i))
                    {
                        if ((runEnd & 8191) == 0) { token.ThrowIfCancellationRequested(); }
                        runEnd++;
                    }
                }
                hash ^= (uint)Math.Min(4096, runEnd - i);
            }
            var slot = (int)((hash * 2654435761u) >> 16) & (heads.Length - 1);
            previous[i] = heads[slot] - 1;
            heads[slot] = i + 1;
        }
        Span<int> neighbors = stackalloc int[depth <= 4 && n >= 16384 ? 2 : 12];
        var distances = Neighbors(width, neighbors);
        effort = 0;
        for (var i = 0; i + 2 < n;)
        {
            token.ThrowIfCancellationRequested();
            // Noise in a few colours fills every chain, so the search depth follows what the pixels so far have earned.
            var reach = effort < EffortPerPixel * (i + 16384L) ? depth : Math.Min(depth, 8);
            var match = Longest(data, i, neighbors, previous, reach, distances, ref effort);
            if (match.Length is >= 3 and < 4096 && i + match.Length < n &&
                Longest(data, i + 1, neighbors, previous, reach, distances, ref effort).Length > match.Length)
            {
                match = default;
            }
            matches[i] = match;
            i += Math.Max(1, match.Length);
        }
        return matches;
    }

    /// <summary>The distances with a short code, and separately the nearest ones in the order of their codes.</summary>
    internal static Dictionary<int, int> Neighbors(int width, Span<int> nearest)
    {
        var distances = new Dictionary<int, int>();
        // RFC 9649 figure 20, packed as 16*y + x + 7.
        ReadOnlySpan<byte> offsets = [
            23, 8, 24, 22, 39, 9, 40, 38, 25, 21, 41, 37,
            55, 10, 56, 54, 26, 20, 57, 53, 42, 36, 71, 11,
            72, 70, 27, 19, 58, 52, 73, 69, 43, 35, 87, 74,
            68, 59, 51, 12, 88, 86, 28, 18, 89, 85, 44, 34,
            75, 67, 90, 84, 60, 50, 103, 13, 104, 102, 29, 17,
            105, 101, 45, 33, 91, 83, 76, 66, 106, 100, 61, 49,
            119, 14, 120, 118, 92, 82, 30, 16, 107, 99, 77, 65,
            121, 117, 46, 32, 122, 116, 62, 48, 108, 98, 93, 81,
            15, 123, 115, 78, 64, 31, 47, 109, 97, 63, 124, 114,
            94, 80, 79, 125, 113, 110, 96, 95, 126, 112, 111, 127
        ];
        for (var k = 0; k < offsets.Length; k++)
        {
            var d = (offsets[k] >> 4) * width + (offsets[k] & 15) - 7;
            distances.TryAdd(d, k + 1);
            if (k < nearest.Length) { nearest[k] = d; }
        }
        return distances;
    }

    private static Match Longest(ReadOnlySpan<byte> data, int i, ReadOnlySpan<int> neighbors, int[] previous,
        int depth, Dictionary<int, int> distances, ref long effort)
    {
        var max = Math.Min(4096, previous.Length - i);
        var best = 2;
        var distance = 0;
        var chain = previous[i];
        for (var attempt = 0; attempt < depth + neighbors.Length && best < max; attempt++)
        {
            effort++;
            var j = chain;
            if (attempt < neighbors.Length)
            {
                j = i - neighbors[attempt];
            }
            else
            {
                if (j < 0 || i - j > 1048576 - 120) { break; }
                chain = previous[j];
            }
            if (j < 0 || j >= i || data.Pixel(i + best) != data.Pixel(j + best)) { continue; }
            if (data.Pixel(i) != data.Pixel(j)) { continue; }
            var length = data.Slice(4 * i, 4 * max).CommonPrefixLength(data.Slice(4 * j, 4 * max)) / 4;
            effort += length / 32;
            if (length <= best) { continue; }
            best = length;
            distance = i - j;
        }
        return distance == 0 ? default : new(best, distances.GetValueOrDefault(distance, distance + 120));
    }

    internal static int Symbol(int value)
    {
        if (value <= 4) { return value - 1; }
        var high = BitOperations.Log2((uint)(value - 1));
        return 2 * high + (((value - 1) >> (high - 1)) & 1);
    }

    internal static void Auxiliary(Bits bits, ReadOnlySpan<byte> data, int width, CancellationToken token)
    {
        var matches = Parse(data, width, 8, token, out _);
        Write(bits, data, width, matches, 0, default, 0, false, token);
    }

    internal static byte[] Encode(Bits header, ReadOnlySpan<byte> data, int width, bool thorough, CancellationToken token, bool textured = false, bool cacheAllowed = true, bool limited = false)
    {
        var depth = textured ? (thorough ? 4 : 1) : data.Length < 65536 ? 1 : limited ? 8 : 512;
        var matches = Parse(data, width, depth, token, out _);
        if (textured)
        {
            return Spatial(header, data, width, matches, token);
        }
        var best = header.Copy(token);
        Write(best, data, width, matches, 0, default, 0, true, token);
        var result = best.Finish(token);
        var cache = 0;
        if (cacheAllowed && data.Length >= 128)
        {
            ReadOnlySpan<int> sizes = thorough ? [3, 4, 5, 6, 7, 8, 9, 10, 11] : [4, 6, 8, 10];
            foreach (var size in sizes)
            {
                if (!HasReuse(data, matches, size, token)) { continue; }
                var trial = header.Copy(token);
                Write(trial, data, width, matches, size, default, 0, true, token);
                var bytes = trial.Finish(token);
                if (bytes.Length < result.Length) { result = bytes; cache = size; }
            }
        }
        if (data.Length >= 16384)
        {
            var stride = (width + 15) / 16;
            var height = data.Length / 4 / width;
            using var map = new Plane(4 * stride * ((height + 15) / 16), 1);
            var groups = map.Row(0);
            var highest = 0;
            for (var y = 0; y < height; y += 16)
            {
                token.ThrowIfCancellationRequested();
                for (var x = 0; x < width; x += 16)
                {
                    if ((x & 1023) == 0) { token.ThrowIfCancellationRequested(); }
                    var score = 0;
                    var count = 0;
                    for (var row = y; row < Math.Min(height, y + 16); row++)
                    {
                        for (var col = x; col < Math.Min(width, x + 16); col++)
                        {
                            score += BitOperations.Log2(1u + (uint)Math.Abs((int)(sbyte)data[4 * (row * width + col) + 1]));
                            count++;
                        }
                    }
                    var group = score < count ? 0 : score < 2 * count ? 1 : score < 3 * count ? 2 : score < 4 * count ? 3 : 4;
                    groups.Set(y / 16 * stride + x / 16, group << 8);
                    highest = Math.Max(highest, group);
                }
            }
            if (highest > 0)
            {
                var trial = header.Copy(token);
                Write(trial, data, width, matches, cache, groups, highest, true, token);
                var bytes = trial.Finish(token);
                if (bytes.Length < result.Length) { result = bytes; }
            }
        }
        return result;
    }

    private static byte[] Spatial(Bits bits, ReadOnlySpan<byte> data, int width, Match[] matches, CancellationToken token)
    {
        var height = matches.Length / width;
        var stride = (width + 15) / 16;
        using var map = new Plane(4 * stride * ((height + 15) / 16), 1);
        var groups = map.Row(0);
        Span<int> used = stackalloc int[12];
        used.Fill(-1);
        var count = 0;
        for (var y = 0; y < height; y += 16)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x += 16)
            {
                var green = 0;
                var chroma = 0;
                var samples = 0;
                for (var r = y; r < Math.Min(height, y + 16); r += 2)
                {
                    for (var c = x; c < Math.Min(width, x + 16); c++)
                    {
                        var i = 4 * (r * width + c);
                        green += BitOperations.Log2(1u + (uint)Math.Abs((int)(sbyte)data[i + 1]));
                        chroma += BitOperations.Log2(1u + (uint)Math.Abs((int)(sbyte)data[i]));
                        samples++;
                    }
                }
                var bin = Math.Min(5, green / samples) + (chroma * 2 > 3 * samples ? 6 : 0);
                if (used[bin] < 0) { used[bin] = count++; }
                groups.Set(y / 16 * stride + x / 16, used[bin] << 8);
            }
        }
        Write(bits, data, width, matches, 0, groups, count - 1, true, token);
        return bits.Finish(token);
    }

    private static bool HasReuse(ReadOnlySpan<byte> data, Match[] matches, int size, CancellationToken token)
    {
        var cache = new int[1 << size];
        var hits = 0;
        var literals = 0;
        var end = 0;
        for (var i = 0; i < matches.Length; i++)
        {
            if ((i & 16383) == 0) { token.ThrowIfCancellationRequested(); }
            var pixel = data.Pixel(i);
            var slot = (uint)pixel * 0x1e35a7bdu >> (32 - size);
            if (i >= end)
            {
                end = i + matches[i].Length;
                if (end == i)
                {
                    literals++;
                    if (cache[slot] == pixel) { hits++; }
                }
            }
            cache[slot] = pixel;
        }
        return 50L * hits > literals;
    }

    private static void Write(Bits bits, ReadOnlySpan<byte> data, int width, Match[] matches,
        int cacheBits, ReadOnlySpan<byte> groups, int highest, bool main, CancellationToken token)
    {
        var cache = new int[1 << cacheBits];
        bits.Put(cacheBits == 0 ? 0 : 1, 1);
        if (cacheBits != 0) { bits.Put(cacheBits, 4); }
        var stride = (width + 15) / 16;
        if (main) { bits.Put(highest > 0 ? 1 : 0, 1); }
        if (highest > 0)
        {
            bits.Put(2, 3);
            Auxiliary(bits, groups, stride, token);
        }
        var tables = new Prefix[highest + 1][];
        for (var g = 0; g <= highest; g++)
        {
            tables[g] = [new(280 + (cacheBits == 0 ? 0 : cache.Length)), new(256), new(256), new(256), new(40)];
        }
        for (var pass = 0; pass <= 1; pass++)
        {
            Array.Clear(cache);
            var rowEnd = 0;
            var groupRow = 0;
            for (var i = 0; i < matches.Length;)
            {
                if (i >= rowEnd)
                {
                    token.ThrowIfCancellationRequested();
                    var row = i / width;
                    rowEnd = (row + 1) * width;
                    groupRow = row / 16 * stride;
                }
                var table = tables[highest == 0 ? 0 : groups.Pixel(groupRow + ((i + width - rowEnd) >> 4)) >> 8];
                var match = matches[i];
                var pixel = data.Pixel(i);
                var slot = (int)((uint)pixel * 0x1e35a7bdu >> (32 - cacheBits));
                if (match.Length > 0)
                {
                    var length = Symbol(match.Length);
                    var distance = Symbol(match.Distance);
                    if (pass == 0)
                    {
                        table[0].Counts[256 + length]++;
                        table[4].Counts[distance]++;
                    }
                    else
                    {
                        table[0].Emit(bits, 256 + length);
                        bits.Put(match.Length - 1, Math.Max(0, length / 2 - 1));
                        table[4].Emit(bits, distance);
                        bits.Put(match.Distance - 1, Math.Max(0, distance / 2 - 1));
                    }
                }
                else if (cacheBits != 0 && cache[slot] == pixel)
                {
                    if (pass == 0) { table[0].Counts[280 + slot]++; }
                    else { table[0].Emit(bits, 280 + slot); }
                }
                else
                {
                    var green = (pixel >> 8) & 255;
                    var red = (pixel >> 16) & 255;
                    var blue = pixel & 255;
                    var alpha = pixel >>> 24;
                    if (pass == 0)
                    {
                        table[0].Counts[green]++;
                        table[1].Counts[red]++;
                        table[2].Counts[blue]++;
                        table[3].Counts[alpha]++;
                    }
                    else
                    {
                        table[0].Emit(bits, green);
                        table[1].Emit(bits, red);
                        table[2].Emit(bits, blue);
                        table[3].Emit(bits, alpha);
                    }
                }
                var end = i + Math.Max(1, match.Length);
                if (cacheBits != 0)
                {
                    for (; i < end; i++)
                    {
                        var value = data.Pixel(i);
                        cache[(uint)value * 0x1e35a7bdu >> (32 - cacheBits)] = value;
                    }
                }
                i = end;
            }
            if (pass == 0)
            {
                foreach (var table in tables)
                {
                    foreach (var prefix in table)
                    {
                        token.ThrowIfCancellationRequested();
                        prefix.Write(bits, data.Length < 65536 || highest == 0 && cacheBits == 0);
                    }
                }
            }
        }
    }
}
