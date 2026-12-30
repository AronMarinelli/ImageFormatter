using System.Runtime.CompilerServices;

namespace ImageFormatter.Imaging.Gif;

internal sealed partial class GifPalette
{
    private readonly int[] _cache = new int[65536];
    private readonly byte[] _order = new byte[256];
    private int[] _cells = [];
    private byte[] _candidates = [];
    private readonly int[] _lengths = new int[4096];
    private byte[] _crowded = [];
    private int _crowdedCount;

    private void ResetLookup()
    {
        if (_reduced)
        {
            if (_cells.Length == 0)
            {
                _cells = new int[1 << 18];
                _candidates = new byte[4096 * 256];
            }
            _crowdedCount = 0;
            Array.Clear(_cells);
            Array.Clear(_lengths);
        }
        else
        {
            Array.Clear(_cache);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Nearest(int color)
    {
        if (!_reduced)
        {
            return Cached(color);
        }

        ref int cell = ref _cells[Bin(color)];
        if (cell == 0)
        {
            cell = Candidates(color);
        }
        if (cell < 0)
        {
            int offset = ~cell + (color >> 12 & 48) + (color >> 6 & 12) + (color & 3);
            byte index = _crowded[offset];
            if (index == 0)
            {
                index = Resolve(color);
                _crowded[offset] = index;
            }
            return index;
        }
        byte first = (byte)cell;
        if (cell < 2 << 24)
        {
            return first;
        }
        if (cell >= 4 << 24)
        {
            return Resolve(color);
        }
        byte second = (byte)(cell >> 8);
        int a = Distance(color, _colors[first]);
        int b = Distance(color, _colors[second]);
        if (cell >= 3 << 24)
        {
            byte third = (byte)(cell >> 16);
            if (Distance(color, _colors[third]) < Math.Min(a, b))
            {
                return third;
            }
        }
        return a <= b ? first : second;
    }

    private byte Cached(int color)
    {
        int key = Hash(color) >> 2;
        int entry = _cache[key];
        if (entry != 0 && entry >>> 8 == color)
        {
            return (byte)entry;
        }
        byte index = Find(color);
        _cache[key] = color << 8 | index;
        return index;
    }

    private byte Resolve(int color)
    {
        int group = Group(color);
        int best = int.MaxValue;
        byte winner = 0;
        foreach (byte index in _candidates.AsSpan(group * 256, _lengths[group]))
        {
            int distance = Distance(color, _colors[index]);
            if (distance < best)
            {
                best = distance;
                winner = index;
            }
        }
        return winner;
    }

    private static int Group(int color) => (color >> 12 & 0xf00) | (color >> 8 & 0xf0) | (color >> 4 & 15);

    private int Candidates(int color)
    {
        int group = Group(color);
        var indices = _candidates.AsSpan(group * 256, 256);
        ref int length = ref _lengths[group];
        if (length == 0)
        {
            int center = (color & 0xf0f0f0) | 0x080808;
            int winner = _colors[Find(center)];
            for (int i = _first; i < _size; i++)
            {
                if (CanWin(center, winner, _colors[i], 8))
                {
                    indices[length++] = (byte)i;
                }
            }
        }
        int middle = (color & 0xfcfcfc) | 0x020202;
        int closest = int.MaxValue, chosen = 0;
        foreach (byte index in indices[..length])
        {
            int distance = Distance(middle, _colors[index]);
            if (distance < closest)
            {
                closest = distance;
                chosen = _colors[index];
            }
        }
        int count = 0, packed = 0;
        foreach (byte index in indices[..length])
        {
            if (CanWin(middle, chosen, _colors[index], 2))
            {
                if (count == 3)
                {
                    if (_total > 0 && _crowdedCount < 1 << 20)
                    {
                        if (_crowded.Length == 0)
                        {
                            _crowded = new byte[1 << 20];
                        }
                        int offset = _crowdedCount;
                        _crowdedCount += 64;
                        _crowded.AsSpan(offset, 64).Clear();
                        return ~offset;
                    }
                    return 4 << 24;
                }
                packed |= index << (8 * count++);
            }
        }
        return count << 24 | packed;
    }

    // Squared-distance differences are affine, so their minimum in a box is at a corner.
    private static bool CanWin(int middle, int winner, int other, int half)
    {
        int r = (winner >> 16) - (other >> 16);
        int g = (winner >> 8 & 255) - (other >> 8 & 255);
        int b = (winner & 255) - (other & 255);
        int corner = middle + ((r >= 0 ? -half : half - 1) << 16)
            + ((g >= 0 ? -half : half - 1) << 8) + (b >= 0 ? -half : half - 1);
        return Distance(corner, other) <= Distance(corner, winner);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Distance(int left, int right)
    {
        int r = (left >> 16) - (right >> 16);
        int g = (left >> 8 & 255) - (right >> 8 & 255);
        int b = (left & 255) - (right & 255);
        return r * r + g * g + b * b;
    }

    private void SortTree()
    {
        for (int i = _first; i < _size; i++)
        {
            _order[i] = (byte)i;
        }
        Sort(_first, _size, 16);
    }

    private void Sort(int start, int end, int shift)
    {
        if (end - start < 2)
        {
            return;
        }
        _order.AsSpan(start, end - start).Sort((a, b) => ((_colors[a] >> shift) & 255) - ((_colors[b] >> shift) & 255));
        int mid = (start + end) / 2;
        int next = shift == 0 ? 16 : shift - 8;
        Sort(start, mid, next);
        Sort(mid + 1, end, next);
    }

    private byte Find(int color)
    {
        int distance = int.MaxValue;
        byte index = 0;
        Search(color, _first, _size, 16, ref distance, ref index);
        return index;
    }

    private void Search(int color, int start, int end, int shift, ref int distance, ref byte index)
    {
        if (start >= end)
        {
            return;
        }
        int mid = (start + end) / 2;
        int other = _colors[_order[mid]];
        int r = (color >> 16) - (other >> 16);
        int g = (color >> 8 & 255) - (other >> 8 & 255);
        int b = (color & 255) - (other & 255);
        int error = r * r + g * g + b * b;
        if (error < distance)
        {
            distance = error;
            index = _order[mid];
        }
        int delta = shift == 16 ? r : shift == 8 ? g : b;
        int next = shift == 0 ? 16 : shift - 8;
        Search(color, delta < 0 ? start : mid + 1, delta < 0 ? mid : end, next, ref distance, ref index);
        if (delta * delta < distance)
        {
            Search(color, delta < 0 ? mid + 1 : start, delta < 0 ? end : mid, next, ref distance, ref index);
        }
    }
}
