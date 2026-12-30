using System.Runtime.Intrinsics;

namespace ImageFormatter.Imaging.WebP;

internal sealed class Prediction(int columns, int size, bool simd) : IDisposable
{
    private readonly Plane _strip = new(columns * size + 5, size + 1);
    private readonly Plane _input = new(size, size);
    private int _x;
    private int _y;

    internal void SeedTop(Plane source, int row)
    {
        // The statistics pass may skip the preceding row of macroblocks.
        var previous = source.Row(row * size - 1);
        var top = _strip.Row(size)[1..];
        previous.CopyTo(top);
        top[previous.Length..].Fill(previous[^1]);
    }

    // RFC 6386 12.2, 12.3, 20.4 and 20.14.
    internal void BeginRow(int y)
    {
        _y = y;
        if (y == 0)
        {
            _strip.Row(0).Fill(127);
        }
        else
        {
            _strip.Row(size).CopyTo(_strip.Row(0));
            _strip.Row(0)[^4..].Fill(_strip.Row(0)[^5]);
        }

        for (int i = 1; i <= size; i++)
        {
            _strip.Row(i)[0] = 129;
        }
    }

    internal void Load(Plane source, int column)
    {
        _x = column * size + 1;
        int n = Math.Min(size, source.Width - _x + 1);
        for (int i = 0; i < size; i++)
        {
            var row = source.Row(Math.Min(source.Height - 1, _y * size + i)).Slice(_x - 1, n);
            var target = _input.Row(i);
            row.CopyTo(target);
            target[n..].Fill(row[^1]);
        }
    }

    internal Span<byte> Row(int i) => _strip.Row(i + 1).Slice(_x, size);

    private static int Smooth(int a, int b, int c) => (a + 2 * b + c + 2) >> 2;

    private static int Pair(int a, int b) => (a + b + 1) >> 1;

    private static void Four(Span<int> dst, int i, int a, int b, int c, int d)
    {
        dst[i] = a;
        dst[i + 1] = b;
        dst[i + 2] = c;
        dst[i + 3] = d;
    }

    // RFC 6386 12.3. All four right-edge blocks take their extension from row -1.
    internal void Candidates(int x, int y, Span<int> all, Span<int> input)
    {
        var top = _strip.Row(y)[(_x + x - 1)..];
        var extra = x == 12 ? _strip.Row(0)[(_x + 16)..] : top[5..];
        int p = top[0], a = top[1], b = top[2], c = top[3], d = top[4];
        int e = extra[0], f = extra[1], g = extra[2], h = extra[3];
        int i = _strip.Row(y + 1)[_x + x - 1], j = _strip.Row(y + 2)[_x + x - 1], k = _strip.Row(y + 3)[_x + x - 1], l = _strip.Row(y + 4)[_x + x - 1];
        int sa = Smooth(p, a, b), sb = Smooth(a, b, c), sc = Smooth(b, c, d), sd = Smooth(c, d, e);
        int se = Smooth(d, e, f), sf = Smooth(e, f, g), sg = Smooth(f, g, h), sh = Smooth(g, h, h);
        int si = Smooth(p, i, j), sj = Smooth(i, j, k), sk = Smooth(j, k, l), sl = Smooth(k, l, l), sp = Smooth(i, p, a);
        all[..16].Fill((a + b + c + d + i + j + k + l + 4) >> 3);
        for (int r = 0; r < 4; r++)
        {
            var row = _input.Row(y + r)[x..];
            Four(input, r * 4, row[0], row[1], row[2], row[3]);
            int delta = _strip.Row(y + r + 1)[_x + x - 1] - p;
            Four(all, 16 + r * 4, Math.Clamp(a + delta, 0, 255), Math.Clamp(b + delta, 0, 255), Math.Clamp(c + delta, 0, 255), Math.Clamp(d + delta, 0, 255));
            Four(all, 32 + r * 4, sa, sb, sc, sd);
        }
        Four(all, 48, si, si, si, si);
        Four(all, 52, sj, sj, sj, sj);
        Four(all, 56, sk, sk, sk, sk);
        Four(all, 60, sl, sl, sl, sl);
        Four(all, 64, sb, sc, sd, se);
        Four(all, 68, sc, sd, se, sf);
        Four(all, 72, sd, se, sf, sg);
        Four(all, 76, se, sf, sg, sh);
        Four(all, 80, sp, sa, sb, sc);
        Four(all, 84, si, sp, sa, sb);
        Four(all, 88, sj, si, sp, sa);
        Four(all, 92, sk, sj, si, sp);
        Four(all, 96, Pair(p, a), Pair(a, b), Pair(b, c), Pair(c, d));
        Four(all, 100, sp, sa, sb, sc);
        Four(all, 104, si, Pair(p, a), Pair(a, b), Pair(b, c));
        Four(all, 108, sj, sp, sa, sb);
        Four(all, 112, Pair(a, b), Pair(b, c), Pair(c, d), Pair(d, e));
        Four(all, 116, sb, sc, sd, se);
        Four(all, 120, Pair(b, c), Pair(c, d), Pair(d, e), sf);
        Four(all, 124, sc, sd, se, sg);
        Four(all, 128, Pair(p, i), sp, sa, sb);
        Four(all, 132, Pair(i, j), si, Pair(p, i), sp);
        Four(all, 136, Pair(j, k), sj, Pair(i, j), si);
        Four(all, 140, Pair(k, l), sk, Pair(j, k), sj);
        Four(all, 144, Pair(i, j), sj, Pair(j, k), sk);
        Four(all, 148, Pair(j, k), sk, Pair(k, l), sl);
        Four(all, 152, Pair(k, l), sl, l, l);
        Four(all, 156, l, l, l, l);
    }

    internal int Distance(ReadOnlySpan<int> input, ReadOnlySpan<int> candidate)
    {
        int error = 0;
        if (simd)
        {
            var a = Vector128.Create(input[..4]) - Vector128.Create(candidate[..4]);
            var b = Vector128.Create(input[4..8]) - Vector128.Create(candidate[4..8]);
            var c = Vector128.Create(input[8..12]) - Vector128.Create(candidate[8..12]);
            var d = Vector128.Create(input[12..16]) - Vector128.Create(candidate[12..16]);
            return Vector128.Sum((a * a + b * b) + (c * c + d * d));
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                int d = input[i] - candidate[i];
                error += d * d;
            }
        }
        return error;
    }

    internal int Trial(ReadOnlySpan<int> input, ReadOnlySpan<int> candidate, Span<int> levels, Span<int> pixels, int q)
    {
        if (simd)
        {
            for (int i = 0; i < 16; i += 4)
            {
                (Vector128.Create(input[i..]) - Vector128.Create(candidate[i..])).CopyTo(pixels[i..]);
            }
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                pixels[i] = input[i] - candidate[i];
            }
        }
        Transform.Forward(pixels, simd);
        if (Transform.Quantize(pixels, levels, Tables.Dc[Math.Max(0, q - WebPEncoder.LumaDcReduction)], Tables.Ac[q], simd))
        {
            Transform.Inverse(pixels, simd);
        }
        else
        {
            pixels.Fill(pixels[0]);
        }
        if (simd)
        {
            var total = Vector128<int>.Zero;
            for (int i = 0; i < 16; i += 4)
            {
                var value = Vector128.Create(candidate[i..]) + ((Vector128.Create(pixels[i..]) + Vector128.Create(4)) >> 3);
                var result = Vector128.Clamp(value, Vector128<int>.Zero, Vector128.Create(255));
                result.CopyTo(pixels[i..]);
                var difference = result - Vector128.Create(input[i..]);
                total += difference * difference;
            }
            return Vector128.Sum(total);
        }
        int error = 0;
        for (int i = 0; i < 16; i++)
        {
            pixels[i] = Math.Clamp(candidate[i] + ((pixels[i] + 4) >> 3), 0, 255);
            int d = pixels[i] - input[i];
            error += d * d;
        }
        return error;
    }

    private static Vector128<int> Samples(ReadOnlySpan<byte> row)
    {
        var bytes = Vector128.CreateScalar(BitConverter.ToUInt32(row)).AsByte();
        return Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32();
    }

    private int Predict(int mode, Span<int> prediction)
    {
        int n = size;
        var top = _strip.Row(0)[(_x - 1)..];
        int corner = top[0];

        bool above = _y > 0, left = _x > 1;
        int dc = 128;
        if (mode == 0 && (above || left))
        {
            int sum = 0;
            for (int i = 0; i < n; i++)
            {
                sum += (above ? top[i + 1] : 0) + (left ? _strip.Row(i + 1)[_x - 1] : 0);
            }

            int count = above && left ? 2 * n : n;
            dc = (sum + count / 2) / count;
        }

        int error = 0;
        var total = Vector128<int>.Zero;
        for (int i = 0; i < n; i++)
        {
            int l = _strip.Row(i + 1)[_x - 1];
            var src = _input.Row(i);
            var dst = prediction.Slice(i * n, n);
            for (int j = 0; j < n; j += 4)
            {
                if (simd)
                {
                    var p = mode switch
                    {
                        0 => Vector128.Create(dc),
                        1 => Samples(top.Slice(j + 1, 4)),
                        2 => Vector128.Create(l),
                        _ => Vector128.Clamp(Samples(top.Slice(j + 1, 4)) + Vector128.Create(l - corner), Vector128<int>.Zero, Vector128.Create(255))
                    };
                    p.CopyTo(dst[j..]);
                    var diff = p - Samples(src.Slice(j, 4));
                    total += diff * diff;
                }
                else
                {
                    for (int k = j; k < j + 4; k++)
                    {
                        int p = mode switch
                        {
                            0 => dc,
                            1 => top[k + 1],
                            2 => l,
                            _ => Math.Clamp(top[k + 1] + l - corner, 0, 255)
                        };
                        dst[k] = p;
                        error += (p - src[k]) * (p - src[k]);
                    }
                }
            }
        }

        return simd ? Vector128.Sum(total) : error;
    }

    internal int Choose(Span<int> predictions, int lambda, bool limited, out int runnerUp, Prediction? other = null)
    {
        int best = int.MaxValue, mode = 0, second = int.MaxValue;
        runnerUp = 0;
        for (int m = 0; m < (limited ? 1 : 4); m++)
        {
            var trial = predictions[(m * (other == null ? 256 : 128))..];
            int cost = Predict(m, trial) + (other?.Predict(m, trial[64..]) ?? 0);
            cost += lambda * WebPEncoder.LargeCost(m, other != null) / 16;
            if (cost < best)
            {
                second = best;
                runnerUp = mode;
                best = cost;
                mode = m;
            }
            else if (cost < second)
            {
                runnerUp = m;
                second = cost;
            }
        }
        return mode;
    }

    internal int Encode(Span<int> levels, ReadOnlySpan<int> prediction, int q, Plane? alternative = null, int offset = 0, int dcReduction = 0)
    {
        int n = size;
        Span<int> data = stackalloc int[256];
        Span<int> second = stackalloc int[16];
        int dc = Tables.Dc[q - dcReduction], ac = Tables.Ac[q];
        int blocks = n * n / 16, hasAc = 0;
        for (int b = 0; b < blocks; b++)
        {
            int bx = b * 4 % n, by = b * 4 / n * 4;
            var block = data.Slice(b * 16, 16);
            for (int i = 0; i < 4; i++)
            {
                var row = _input.Row(by + i);
                for (int j = 0; j < 4; j++)
                {
                    block[i * 4 + j] = row[bx + j] - prediction[(by + i) * n + bx + j];
                }
            }

            Transform.Forward(block, simd);
            if (n == 16)
            {
                second[b] = block[0];
                block[0] = 0;
            }

            if (Transform.Quantize(block, levels[(16 * b)..], n == 8 ? Math.Min(dc, 132) : dc, ac, simd))
            {
                hasAc |= 1 << b;
            }
        }

        if (n == 16)
        {
            Transform.Walsh(second, false);
            Transform.Quantize(second, levels[256..], 2 * dc, Math.Max(8, ac * 155 / 100), simd);
            Transform.Walsh(second, true);
        }

        int distortion = 0;
        for (int b = 0; b < blocks; b++)
        {
            int bx = b * 4 % n, by = b * 4 / n * 4;
            var block = data.Slice(b * 16, 16);
            if (n == 16)
            {
                block[0] = second[b];
            }

            if ((hasAc & (1 << b)) != 0)
            {
                Transform.Inverse(block, simd);
            }
            else
            {
                block.Fill(block[0]);
            }
            for (int i = 0; i < 4; i++)
            {
                var row = alternative == null ? Row(by + i) : alternative.Row(by + i)[offset..];
                var input = _input.Row(by + i);
                for (int j = 0; j < 4; j++)
                {
                    int p = Math.Clamp(prediction[(by + i) * n + bx + j] + ((block[i * 4 + j] + 4) >> 3), 0, 255);
                    row[bx + j] = (byte)p;
                    int d = p - input[bx + j];
                    distortion += d * d;
                }
            }
        }

        return distortion;
    }

    public void Dispose()
    {
        _strip.Dispose();
        _input.Dispose();
    }
}
