namespace ImageFormatter.Imaging.Gif;

internal sealed partial class GifPalette
{
    private struct Mean
    {
        public long Weight;
        private long _red;
        private long _green;
        private long _blue;

        public void Add(int color, long weight)
        {
            Weight += weight;
            _red += (color >> 16) * weight;
            _green += ((color >> 8) & 255) * weight;
            _blue += (color & 255) * weight;
        }

        public readonly int Color => (int)((_red + Weight / 2) / Weight) << 16 |
            (int)((_green + Weight / 2) / Weight) << 8 | (int)((_blue + Weight / 2) / Weight);
    }

    private readonly record struct Sample(int Color, long Weight);
    private readonly record struct Box(int Start, int Length, int Axis, double Variance);
    private readonly int[] _lookup = new int[1 << 18];
    private Mean[] _bins = new Mean[256];
    private int _count;
    private bool _reduced;
    private readonly int[] _colors = new int[256];
    private int _size;
    private int _first;
    private readonly int[] _weights = new int[65536];
    private int _fixed;
    private int _total;

    public int Count => _size;
    public int this[int index] => _colors[index];

    public void Reset(bool transparency)
    {
        Array.Clear(_lookup);
        Array.Clear(_bins, 0, _count);
        _count = 0;
        _reduced = false;
        _first = transparency ? 1 : 0;
        _fixed = _first;
        _size = _first;
        _colors[0] = 0;
    }

    private static int Hash(int color) => (int)((uint)color * 2654435769u >> 14);

    public void Protect(int color)
    {
        if (!_colors.AsSpan(_first, _fixed - _first).Contains(color))
        {
            _colors[_fixed++] = color;
            _size = _fixed;
        }
    }

    public void Add(int color, int weight)
    {
        if (_reduced)
        {
            Insert(Bin(color), color, weight);
            return;
        }
        AddExact(color, weight);
    }

    private void AddExact(int color, int weight)
    {
        int slot = Hash(color);
        while (_lookup[slot] != 0)
        {
            ref var existing = ref _bins[_lookup[slot] - 1];
            if (existing.Color == color)
            {
                existing.Add(color, weight);
                return;
            }
            slot = (slot + 1) & 262143;
        }
        if (_count == 2048)
        {
            Collapse();
            Add(color, weight);
            return;
        }
        Insert(slot, color, weight);
    }

    private static int Bin(int color) => (color >> 6 & 0x3f000) | (color >> 4 & 0xfc0) | (color >> 2 & 63);

    private void Insert(int slot, int color, long weight)
    {
        if (_lookup[slot] == 0)
        {
            if (_count == _bins.Length)
            {
                Array.Resize(ref _bins, _count * 2);
            }
            _lookup[slot] = ++_count;
        }
        _bins[_lookup[slot] - 1].Add(color, weight);
    }

    private void Collapse()
    {
        _reduced = true;
        var exact = _bins.AsSpan(0, _count).ToArray();
        Array.Clear(_lookup);
        Array.Clear(_bins, 0, _count);
        _count = 0;
        foreach (var bin in exact)
        {
            Insert(Bin(bin.Color), bin.Color, bin.Weight);
        }
    }

    public void Build(CancellationToken token, ReadOnlySpan<int> changes = default)
    {
        _total = 0;
        if (!changes.IsEmpty && _reduced && _count > 256 && _fixed == _first)
        {
            // A lossy first frame can share its palette with later transparent deltas.
            _first = _fixed = _size = 1;
            changes.CopyTo(_weights);
            _total = _weights.Sum();
        }
        Fit(token);
        ResetLookup();
    }

    private void Fit(CancellationToken token)
    {
        if (_count + _fixed <= 256)
        {
            for (int i = 0; i < _count; i++)
            {
                _colors[_size++] = _bins[i].Color;
            }
            SortTree();
            return;
        }
        var samples = new Sample[_count];
        for (int i = 0; i < _count; i++)
        {
            samples[i] = new(_bins[i].Color, _bins[i].Weight);
        }
        var boxes = new Box[256];
        boxes[_size++] = Measure(samples, 0, _count);
        while (_size < 256)
        {
            token.ThrowIfCancellationRequested();
            int largest = _fixed;
            for (int i = _fixed + 1; i < _size; i++)
            {
                if (boxes[i].Variance > boxes[largest].Variance)
                {
                    largest = i;
                }
            }
            var box = boxes[largest];
            int middle = Split(samples, box);
            boxes[largest] = Measure(samples, box.Start, middle - box.Start);
            boxes[_size++] = Measure(samples, middle, box.Start + box.Length - middle);
        }
        bool clustered = samples.Length >= 4096;
        var owners = clustered ? new byte[_count] : [];
        var neighbors = clustered ? new int[256 * 256] : [];
        for (int i = _fixed; i < _size; i++)
        {
            Mean sum = default;
            if (clustered)
            {
                owners.AsSpan(boxes[i].Start, boxes[i].Length).Fill((byte)i);
            }
            foreach (var point in samples.AsSpan(boxes[i].Start, boxes[i].Length))
            {
                sum.Add(point.Color, point.Weight);
            }
            _colors[i] = sum.Color;
        }
        Span<Mean> means = stackalloc Mean[256];
        for (int round = 0; round < 6; round++)
        {
            token.ThrowIfCancellationRequested();
            means.Clear();
            if (clustered)
            {
                Assign(samples, owners, neighbors, means);
            }
            else
            {
                SortTree();
                foreach (var point in samples)
                {
                    means[Find(point.Color)].Add(point.Color, point.Weight);
                }
            }
            bool changed = false;
            for (int i = _fixed; i < _size; i++)
            {
                if (means[i].Weight != 0)
                {
                    int color = means[i].Color;
                    changed |= _colors[i] != color;
                    _colors[i] = color;
                }
            }
            if (!changed)
            {
                break;
            }
        }
        SortTree();
    }

    private void Assign(Sample[] samples, byte[] owners, int[] neighbors, Span<Mean> means)
    {
        for (int i = _first; i < _size; i++)
        {
            var row = neighbors.AsSpan(i * 256, _size - _first);
            for (int j = _first; j < _size; j++)
            {
                row[j - _first] = Distance(_colors[i], _colors[j]) << 8 | j;
            }
            row.Sort();
        }
        for (int i = 0; i < samples.Length; i++)
        {
            var point = samples[i];
            byte winner = owners[i];
            int best = Distance(point.Color, _colors[winner]);
            // A closer representative must lie within twice the distance to the previous one.
            int limit = best * 4;
            foreach (int candidate in neighbors.AsSpan(winner * 256, _size - _first))
            {
                if (candidate >> 8 > limit)
                {
                    break;
                }
                byte index = (byte)candidate;
                int distance = Distance(point.Color, _colors[index]);
                if (distance < best || (distance == best && index < winner))
                {
                    best = distance;
                    winner = index;
                }
            }
            owners[i] = winner;
            means[winner].Add(point.Color, point.Weight);
        }
    }

    private static Box Measure(Sample[] samples, int start, int length)
    {
        Box best = new(start, length, 0, -1);
        for (int shift = 0; shift <= 16; shift += 8)
        {
            long sum = 0, squares = 0, weight = 0;
            foreach (var point in samples.AsSpan(start, length))
            {
                int value = point.Color >> shift & 255;
                weight += point.Weight;
                sum += value * point.Weight;
                squares += value * value * point.Weight;
            }
            double variance = squares - (double)sum * sum / weight;
            if (variance > best.Variance)
            {
                best = new(start, length, shift, variance);
            }
        }
        return best;
    }

    private static int Split(Sample[] samples, Box box)
    {
        Span<long> histogram = stackalloc long[256];
        histogram.Clear();
        long sum = 0, weight = 0;
        foreach (var point in samples.AsSpan(box.Start, box.Length))
        {
            int value = point.Color >> box.Axis & 255;
            histogram[value] += point.Weight;
            sum += value * point.Weight;
            weight += point.Weight;
        }
        long left = 0, mass = 0;
        double best = -1;
        int cut = 0;
        for (int i = 0; i < 255; i++)
        {
            left += histogram[i];
            mass += histogram[i] * i;
            if (left != 0 && left != weight)
            {
                double score = (double)mass * mass / left + (double)(sum - mass) * (sum - mass) / (weight - left);
                if (score > best)
                {
                    cut = i;
                    best = score;
                }
            }
        }
        int middle = box.Start;
        for (int i = middle; i < box.Start + box.Length; i++)
        {
            if ((samples[i].Color >> box.Axis & 255) <= cut)
            {
                (samples[middle], samples[i]) = (samples[i], samples[middle]);
                middle++;
            }
        }
        return middle;
    }

    public bool TryReuse(ReadOnlySpan<int> changes)
    {
        if (_total == 0 || changes.IsEmpty)
        {
            return false;
        }
        long overlap = 0, total = 0;
        int occupied = 0;
        for (int i = 0; i < changes.Length; i++)
        {
            int weight = changes[i];
            if (weight == 0)
            {
                continue;
            }
            occupied++;
            total += weight;
            overlap += Math.Min(weight, _weights[i]);
            if (_weights[i] == 0)
            {
                int color = GifFrequentColors.Center(i);
                if (Distance(color, _colors[Nearest(color)]) > 24 * 24)
                {
                    return false;
                }
            }
        }
        return occupied > 256 && overlap * 10 >= 9 * Math.Max(_total, total);
    }
}
