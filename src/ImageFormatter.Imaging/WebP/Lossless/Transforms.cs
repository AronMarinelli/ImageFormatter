namespace ImageFormatter.Imaging.WebP.Lossless;

internal static class Transforms
{
    private static int Difference(int p, int q) =>
        (((p & 0x00ff00ff) + 0x01000100 - (q & 0x00ff00ff)) & 0x00ff00ff) |
        ((((p >>> 8) & 0x00ff00ff) + 0x01000100 - ((q >>> 8) & 0x00ff00ff)) & 0x00ff00ff) << 8;

    internal static byte[] Compress(ReadOnlySpan<byte> source, int width, int height, bool thorough,
        CancellationToken token)
    {
        using var scratch = new Plane(source.Length, 1);
        var work = scratch.Row(0);
        var colors = new Dictionary<int, int>();
        for (var i = 0; i < source.Length / 4 && colors.Count <= 256; i++)
        {
            if ((i & 8191) == 0) { token.ThrowIfCancellationRequested(); }
            colors.TryAdd(source.Pixel(i), colors.Count);
        }
        if (colors.Count > 128 && IsTextured(source))
        {
            var photo = new Bits();
            Predict(photo, source, work, width, height, token);
            if (thorough)
            {
                using var second = new Plane(source.Length, 1);
                var cross = second.Row(0);
                Cross(photo, work, cross, width, height, token);
                photo.Put(0, 1);
                var result = Entropy.Encode(photo, cross, width, true, token, true);
                WebPLossless.Copy(source, work, token);
                SubtractGreen(work, token);
                var greenFirst = new Bits();
                greenFirst.Put(5, 3);
                Predict(greenFirst, work, cross, width, height, token);
                greenFirst.Put(0, 1);
                Keep(ref result, Entropy.Encode(greenFirst, cross, width, true, token, true));
                return result;
            }
            photo.Put(5, 4);
            SubtractGreen(work, token);
            return Entropy.Encode(photo, work, width, false, token, true);
        }
        var header = new Bits();
        header.Put(0, 1);
        var best = Entropy.Encode(header, source, width, thorough, token, limited: colors.Count <= 128);
        if (colors.Count <= 256)
        {
            var ordered = colors.Keys.Order().ToArray();
            Keep(ref best, Indexed(source, work, width, height, colors, ordered, thorough, thorough, token));
            if (colors.Count == 1) { return best; }
            if (thorough || source.Length < 65536)
            {
                var nearest = OrderPalette(source, width, colors, ordered, token);
                if (source.Length < 65536)
                {
                    var unsigned = ordered.OrderBy(value => (uint)value).ToArray();
                    if (!ordered.AsSpan().SequenceEqual(unsigned))
                    {
                        Keep(ref best, Indexed(source, work, width, height, colors, unsigned, false, thorough, token));
                    }
                    if (colors.Count is 3 or 4)
                    {
                        Keep(ref best, Indexed(source, work, width, height, colors, ordered, false, thorough, token, 5));
                        Keep(ref best, Indexed(source, work, width, height, colors, ordered, false, thorough, token, 17));
                    }
                    var reverse = ordered.Reverse().ToArray();
                    Keep(ref best, Indexed(source, work, width, height, colors, reverse, false, thorough, token));
                }
                if (!nearest.AsSpan().SequenceEqual(ordered))
                {
                    Keep(ref best, Indexed(source, work, width, height, colors, nearest, false, thorough, token));
                }
            }
        }
        if (source.Length < 65536 && colors.Count is > 16 and <= 256)
        {
            return best;
        }
        var prediction = new Bits();
        Predict(prediction, source, work, width, height, token);
        if (thorough || colors.Count <= 256)
        {
            var plain = prediction.Copy(token);
            plain.Put(0, 1);
            Keep(ref best, Entropy.Encode(plain, work, width, thorough, token, limited: colors.Count <= 128));
        }
        if (thorough)
        {
            using var cross = new Plane(source.Length, 1);
            var transformed = cross.Row(0);
            var color = prediction.Copy(token);
            Cross(color, work, transformed, width, height, token);
            color.Put(0, 1);
            Keep(ref best, Entropy.Encode(color, transformed, width, true, token));
        }
        prediction.Put(5, 3);
        prediction.Put(0, 1);
        SubtractGreen(work, token);
        Keep(ref best, Entropy.Encode(prediction, work, width, thorough, token, limited: colors.Count <= 128));
        if (thorough || colors.Count > 256)
        {
            WebPLossless.Copy(source, work, token);
            SubtractGreen(work, token);
            var green = new Bits();
            green.Put(5, 4);
            Keep(ref best, Entropy.Encode(green, work, width, thorough, token));
            if (thorough)
            {
                using var second = new Plane(source.Length, 1);
                var decorrelated = second.Row(0);
                var combined = new Bits();
                combined.Put(5, 3);
                Predict(combined, work, decorrelated, width, height, token);
                combined.Put(0, 1);
                Keep(ref best, Entropy.Encode(combined, decorrelated, width, true, token));
            }
        }
        return best;
    }

    private static int[] OrderPalette(ReadOnlySpan<byte> source, int width, Dictionary<int, int> colors, int[] ordered, CancellationToken token)
    {
        var count = ordered.Length;
        var pairs = new int[count * count];
        var frequency = new int[count];
        for (var i = 0; i < source.Length / 4; i++)
        {
            if ((i & 8191) == 0) { token.ThrowIfCancellationRequested(); }
            var a = colors[source.Pixel(i)];
            frequency[a]++;
            if (i % width != 0)
            {
                var b = colors[source.Pixel(i - 1)];
                pairs[a * count + b]++;
                pairs[b * count + a]++;
            }
            if (i >= width)
            {
                var b = colors[source.Pixel(i - width)];
                pairs[a * count + b]++;
                pairs[b * count + a]++;
            }
        }
        var result = new int[count];
        var current = Array.IndexOf(frequency, frequency.Max());
        for (var k = 0; k < count; k++)
        {
            var color = ordered[current];
            result[k] = color;
            frequency[current] = 0;
            var best = int.MaxValue;
            var next = 0;
            for (var j = 0; j < count; j++)
            {
                if (frequency[j] == 0) { continue; }
                var delta = Difference(color, ordered[j]);
                var cost = 0;
                for (var shift = 0; shift < 32; shift += 8) { cost += Math.Abs((int)(sbyte)(delta >> shift)); }
                cost -= 8 * System.Numerics.BitOperations.Log2(1u + (uint)pairs[current * count + j]);
                if (cost < best) { best = cost; next = j; }
            }
            current = next;
        }
        return result;
    }

    private static byte[] Indexed(ReadOnlySpan<byte> source, Span<byte> work, int width, int height,
        Dictionary<int, int> colors, int[] ordered, bool predict, bool thorough, CancellationToken token, int minimum = 0)
    {
        var palette = new Bits();
        palette.Put(7, 3);
        var count = Math.Max(colors.Count, minimum);
        palette.Put(count - 1, 8);
        using var deltas = new Plane(4 * count, 1);
        var row = deltas.Row(0);
        var prior = 0;

        var index = 0;
        foreach (var color in ordered)
        {
            colors[color] = index++;
            row.Set(colors[color], Difference(color, prior));
            prior = color;
        }
        Entropy.Auxiliary(palette, row, count, token);
        var depth = count <= 2 ? 1 : count <= 4 ? 2 : count <= 16 ? 4 : 8;
        var packed = (width * depth + 7) / 8;
        for (var y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            work.Slice(4 * y * packed, 4 * packed).Clear();
            for (var x = 0; x < width; x++)
            {
                work[4 * (y * packed + x * depth / 8) + 1] |= (byte)(colors[source.Pixel(y * width + x)] << (x * depth % 8));
            }
        }
        var indices = work[..(4 * packed * height)];
        var direct = palette.Copy(token);
        direct.Put(0, 1);
        var best = Entropy.Encode(direct, indices, packed, thorough, token, cacheAllowed: false, limited: colors.Count <= 128);
        if (!predict) { return best; }
        using var residuals = new Plane(indices.Length, 1);
        var differences = residuals.Row(0);
        Predict(palette, indices, differences, packed, height, token);
        palette.Put(0, 1);
        Keep(ref best, Entropy.Encode(palette, differences, packed, thorough, token, cacheAllowed: false, limited: colors.Count <= 128));
        return best;
    }

    private static void Keep(ref byte[] best, byte[] trial)
    {
        if (trial.Length < best.Length) { best = trial; }
    }

    internal static bool IsTextured(ReadOnlySpan<byte> data)
    {
        if (data.Length < 65536) { return false; }
        Span<int> windows = stackalloc int[2048];
        Span<int> frequency = stackalloc int[1024];
        windows.Fill(-1);
        frequency.Clear();
        var repeated = 0;
        for (var strip = 0; strip < 64; strip++)
        {
            var start = (int)((long)strip * (data.Length / 4 - 128) / 63);
            for (var i = start; i < start + 128; i += 8)
            {
                var pixel = (uint)data.Pixel(i);
                frequency[(int)((pixel * 2654435761u) >> 22)]++;
                var hash = pixel * 0x9e3779b9u ^ (uint)data.Pixel(i + 3) * 0x7f4a7c15u ^ (uint)data.Pixel(i + 7);
                var slot = (int)((hash * 2654435761u) >> 21);
                var previous = windows[slot];
                if (previous >= 0 && data.Slice(4 * i, 32).SequenceEqual(data.Slice(4 * previous, 32)))
                {
                    repeated++;
                }
                windows[slot] = i;
            }
        }
        if (repeated >= 512) { return false; }
        if (repeated < 256) { return true; }
        var largest = 0;
        var second = 0;
        var third = 0;
        foreach (var n in frequency)
        {
            if (n > largest) { third = second; second = largest; largest = n; }
            else if (n > second) { third = second; second = n; }
            else if (n > third) { third = n; }
        }
        return largest + second + third < 512;
    }

    private static void SubtractGreen(Span<byte> data, CancellationToken token)
    {
        for (var i = 0; i < data.Length; i += 65536)
        {
            token.ThrowIfCancellationRequested();
            Residual.Color(data.Slice(i, Math.Min(65536, data.Length - i)), 32, 32, true);
        }
    }

    private static void Predict(Bits bits, ReadOnlySpan<byte> input, Span<byte> output, int width,
        int height, CancellationToken token)
    {
        bits.Put(1, 3);
        bits.Put(2, 3);
        var stride = (width + 15) / 16;
        using var map = new Plane(4 * stride * ((height + 15) / 16), 1);
        var modes = map.Row(0);
        ReadOnlySpan<int> options = [12, 7, 1, 2];
        Span<int> costs = stackalloc int[4];
        for (var y = 0; y < height; y += 16)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x += 16)
            {
                if ((x & 1023) == 0) { token.ThrowIfCancellationRequested(); }
                costs.Clear();
                var bottom = Math.Min(y + 16, height);
                var right = Math.Min(x + 16, width);
                for (var r = Math.Max(1, y); r < bottom; r++)
                {
                    Residual.Score(input, 4 * (r * width + Math.Max(1, x)), 4 * (r * width + right), 4 * width, costs, true);
                }
                var choice = 0;
                for (var k = 1; k < costs.Length; k++)
                {
                    if (costs[k] < costs[choice]) { choice = k; }
                }
                var mode = options[choice];
                modes.Set(y / 16 * stride + x / 16, mode << 8);
                for (var r = y; r < bottom; r++)
                {
                    var start = r * width + x;
                    var end = r * width + right;
                    if (r == 0 || x == 0)
                    {
                        var boundary = r == 0 ? end : start + 1;
                        for (; start < boundary; start++)
                        {
                            var neighbor = start == 0 ? unchecked((int)0xff000000) : input.Pixel(start - (r == 0 ? 1 : width));
                            output.Set(start, Difference(input.Pixel(start), neighbor));
                        }
                    }
                    Residual.Predict(input, output, 4 * start, 4 * end, 4 * width, mode, true);
                }
            }
        }
        Entropy.Auxiliary(bits, modes, stride, token);
    }

    private static void Cross(Bits bits, ReadOnlySpan<byte> input, Span<byte> output, int width,
        int height, CancellationToken token)
    {
        bits.Put(3, 3);
        bits.Put(3, 3);
        var stride = (width + 31) / 32;
        using var map = new Plane(4 * stride * ((height + 31) / 32), 1);
        var factors = map.Row(0);
        WebPLossless.Copy(input, output, token);
        for (var y = 0; y < height; y += 32)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x += 32)
            {
                if ((x & 511) == 0) { token.ThrowIfCancellationRequested(); }
                var bottom = Math.Min(y + 32, height);
                var right = Math.Min(x + 32, width);
                var energy = 0;
                var red = 0;
                var blue = 0;
                for (var r = y; r < bottom; r++)
                {
                    for (var c = x; c < right; c++)
                    {
                        var i = 4 * (r * width + c);
                        var g = (sbyte)input[i + 1];
                        energy += g * g;
                        red += g * (sbyte)input[i + 2];
                        blue += g * (sbyte)input[i];
                    }
                }
                var gr = Factor(red, energy);
                var gb = Factor(blue, energy);
                factors.Set(y / 32 * stride + x / 32, (byte)gr | ((byte)gb << 8));
                for (var r = y; r < bottom; r++)
                {
                    Residual.Color(output.Slice(4 * (r * width + x), 4 * (right - x)), gr, gb, true);
                }
            }
        }
        Entropy.Auxiliary(bits, factors, stride, token);
    }

    private static int Factor(int product, int energy) =>
        energy == 0 ? 0 : Math.Clamp((int)Math.Round(8.0 * product / energy), -32, 31) * 4;
}
