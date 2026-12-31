namespace ImageFormatter.Imaging.WebP.Lossless;

internal sealed class Bits
{
    private const int PageSize = 65536;
    private List<byte[]>? _pages;
    private byte[] _tail = new byte[64];
    private int _used;
    private int _pending;
    private int _count;

    internal long Length => 8L * ((_pages?.Count ?? 0) * (long)PageSize + _used) + _count;

    internal Bits Copy(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Full pages never change, so header trials can share them.
        return new Bits
        {
            _pending = _pending,
            _count = _count,
            _used = _used,
            _pages = _pages is null ? null : [.. _pages],
            _tail = (byte[])_tail.Clone()
        };
    }

    internal void Put(int value, int width)
    {
        _pending |= (value & ((1 << width) - 1)) << _count;
        _count += width;
        while (_count >= 8)
        {
            if (_used == _tail.Length) { Grow(); }
            _tail[_used++] = (byte)_pending;
            _pending >>= 8;
            _count -= 8;
        }
    }

    private void Grow()
    {
        if (_used < PageSize)
        {
            Array.Resize(ref _tail, 2 * _used);
            return;
        }
        (_pages ??= []).Add(_tail);
        _tail = GC.AllocateUninitializedArray<byte>(PageSize);
        _used = 0;
    }

    /// <param name="token">Stops the copy.</param>
    /// <param name="first">One byte to write in front of the bits.</param>
    internal byte[] Finish(CancellationToken token, byte? first = null)
    {
        Put(0, (8 - _count) & 7);
        token.ThrowIfCancellationRequested();
        var offset = first is null ? 0 : 1;
        var result = GC.AllocateUninitializedArray<byte>(offset + (int)(Length / 8));
        if (first is { } value) { result[0] = value; }
        if (_pages is not null)
        {
            foreach (var page in _pages)
            {
                token.ThrowIfCancellationRequested();
                page.CopyTo(result, offset);
                offset += PageSize;
            }
        }
        token.ThrowIfCancellationRequested();
        _tail.AsSpan(0, _used).CopyTo(result.AsSpan(offset));
        return result;
    }
}

internal sealed class Prefix(int size)
{
    internal int[] Counts { get; } = new int[size];
    private readonly int[] _codes = new int[size];
    private readonly int[] _lengths = new int[size];

    /// <summary>Bits for all counted symbols together, once their codes are written.</summary>
    internal long DataBits
    {
        get
        {
            var bits = 0L;
            for (var i = 0; i < Counts.Length; i++) { bits += (long)Counts[i] * _lengths[i]; }
            return bits;
        }
    }

    internal void Emit(Bits bits, int symbol) => bits.Put(_codes[symbol], _lengths[symbol]);

    private int Build(int limit)
    {
        var queue = new PriorityQueue<int, long>();
        var parents = new int[2 * Counts.Length];
        for (var floor = 1; ; floor *= 2)
        {
            for (var i = 0; i < Counts.Length; i++)
            {
                if (Counts[i] > 0)
                {
                    queue.Enqueue(i, ((long)Math.Max(floor, Counts[i]) << 16) + i);
                }
            }
            if (queue.Count == 0)
            {
                Counts[0] = 1;
                queue.Enqueue(0, 1);
            }
            var leaves = queue.Count;
            var root = Counts.Length - 1;
            while (queue.Count > 1)
            {
                queue.TryDequeue(out var a, out var x);
                queue.TryDequeue(out var b, out var y);
                parents[a] = parents[b] = ++root;
                queue.Enqueue(root, (x & ~65535L) + (y & ~65535L) + root);
            }
            parents[queue.Dequeue()] = 0;
            var deepest = 0;
            for (var i = 0; i < Counts.Length; i++)
            {
                if (Counts[i] == 0) { continue; }
                var depth = 0;
                for (var p = parents[i]; p != 0; p = parents[p]) { depth++; }
                _lengths[i] = Math.Max(1, depth);
                deepest = Math.Max(deepest, depth);
            }
            if (deepest > limit) { continue; }
            var code = 0;
            for (var length = 1; length <= deepest; length++)
            {
                code <<= 1;
                for (var i = 0; i < Counts.Length; i++)
                {
                    if (_lengths[i] != length) { continue; }
                    var reversed = 0;
                    for (var j = 0; j < length; j++) { reversed = reversed * 2 + ((code >> j) & 1); }
                    _codes[i] = reversed;
                    code++;
                }
            }
            return leaves;
        }
    }

    internal void Write(Bits bits, bool compact)
    {
        var leaves = Build(15);
        var first = Array.FindIndex(Counts, x => x > 0);
        var last = Array.FindLastIndex(Counts, x => x > 0);
        if (leaves <= 2 && last < 256)
        {
            bits.Put(1, 1);
            bits.Put(leaves - 1, 1);
            bits.Put(first > 1 ? 1 : 0, 1);
            bits.Put(first, first > 1 ? 8 : 1);
            if (leaves == 2) { bits.Put(last, 8); }
        }
        else
        {
            if (compact && leaves >= 3)
            {
                OptimizeHeader(first, last);
            }
            if (compact)
            {
                var runs = new Bits();
                var direct = new Bits();
                WriteLengths(runs);
                WriteLengths(direct, false);
                WriteLengths(bits, runs.Length <= direct.Length);
            }
            else { WriteLengths(bits); }
        }
        if (leaves == 1) { _lengths[first] = 0; }
    }

    private long Cost(int[] frequencies)
    {
        var header = new Bits();
        WriteLengths(header);
        var cost = header.Length;
        for (var i = 0; i < frequencies.Length; i++) { cost += (long)frequencies[i] * _lengths[i]; }
        return cost;
    }

    private void OptimizeHeader(int first, int last)
    {
        var best = Cost(Counts);
        var alternative = new Prefix(Counts.Length);
        for (var floor = 2; floor <= 64; floor *= 2)
        {
            for (var i = first; i <= last; i++)
            {
                var smooth = floor > 16;
                var threshold = smooth ? floor / 16 : floor;
                var gap = Counts[i] == 0 && i > first && i < last && Counts[i - 1] > 0 && Counts[i + 1] > 0;
                alternative.Counts[i] = Counts[i] == 0 && !(smooth && gap) ? 0 : Math.Max(threshold, Counts[i]);
            }
            alternative.Build(15);
            var cost = alternative.Cost(Counts);
            if (cost < best)
            {
                best = cost;
                alternative._lengths.CopyTo(_lengths, 0);
                alternative._codes.CopyTo(_codes, 0);
            }
        }
    }

    private void WriteLengths(Bits bits, bool repeat = true)
    {
        var runs = new List<(int Symbol, int Value, int Width)>();
        for (var i = 0; i < Counts.Length;)
        {
            var length = _lengths[i];
            var end = i + 1;
            while (end < Counts.Length && _lengths[end] == length) { end++; }
            if (length != 0) { runs.Add((length, 0, 0)); i++; }
            while (end - i >= 3 && (length == 0 || repeat))
            {
                var count = Math.Min(end - i, length == 0 ? 138 : 6);
                runs.Add(length != 0 ? (16, count - 3, 2) :
                    count >= 11 ? (18, count - 11, 7) : (17, count - 3, 3));
                i += count;
            }
            while (i < end) { runs.Add((length, 0, 0)); i++; }
        }
        var shortCount = runs.FindLastIndex(r => r.Symbol is > 0 and < 17) + 1;
        var width = 2;
        while ((1 << width) < shortCount - 1) { width += 2; }
        var saved = 0;
        for (var i = shortCount; i < runs.Count; i++) { saved += runs[i].Width + 1; }
        var trim = shortCount >= 2 && saved > width + 3;
        if (trim) { runs.RemoveRange(shortCount, runs.Count - shortCount); }
        var meta = new Prefix(19);
        foreach (var run in runs) { meta.Counts[run.Symbol]++; }
        var single = meta.Build(7) == 1;
        ReadOnlySpan<int> order = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        var n = order.Length;
        while (n > 4 && meta._lengths[order[n - 1]] == 0) { n--; }
        bits.Put(0, 1);
        bits.Put(n - 4, 4);
        foreach (var symbol in order[..n]) { bits.Put(meta._lengths[symbol], 3); }
        bits.Put(trim ? 1 : 0, 1);
        if (trim)
        {
            bits.Put(width / 2 - 1, 3);
            bits.Put(shortCount - 2, width);
        }
        foreach (var run in runs)
        {
            if (!single) { meta.Emit(bits, run.Symbol); }
            bits.Put(run.Value, run.Width);
        }
    }
}
