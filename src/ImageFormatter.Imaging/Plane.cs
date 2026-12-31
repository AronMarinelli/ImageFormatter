namespace ImageFormatter.Imaging;

internal sealed class ImageChunkPool
{
    // 63 KiB fits a whole number of rows for many 64-byte aligned strides.
    public const int Size = 63 * 1024;
    private readonly Lock _gate = new();
    private Stack<byte[]> _recent = new();
    private Stack<byte[]> _older = new();

    public byte[] Rent()
    {
        byte[]? chunk;
        lock (_gate)
        {
            if (!_recent.TryPop(out chunk))
            {
                _older.TryPop(out chunk);
            }
        }

        if (chunk is null)
        {
            return new byte[Size];
        }

        Array.Clear(chunk);
        return chunk;
    }

    public void Return(byte[][] chunks)
    {
        lock (_gate)
        {
            foreach (var chunk in chunks)
            {
                if (chunk.Length == Size)
                {
                    _recent.Push(chunk);
                }
            }
        }
    }

    public void Trim()
    {
        lock (_gate)
        {
            _older.Clear();
            (_older, _recent) = (_recent, _older);
        }
    }
}

internal sealed class ImageChunks : IDisposable
{
    private const int Size = ImageChunkPool.Size;
    private static readonly ImageChunkPool Pool = new();
    private static readonly Timer Trimmer = StartTrimmer();

    private static Timer StartTrimmer()
    {
        // A process-wide timer must not capture the first request's execution context.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        var period = TimeSpan.FromSeconds(30);
        return new Timer(_ => Pool.Trim(), null, period, period);
    }

    private byte[][]? _chunks;
    private readonly int _itemsPerChunk;
    private readonly int _itemBytes;

    public ImageChunks(int count, int itemBytes, bool allowPadding)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(itemBytes);
        _itemBytes = itemBytes;
        _itemsPerChunk = Math.Max(1, Size / itemBytes);
        int full = count / _itemsPerChunk;
        int tail = count % _itemsPerChunk;
        _chunks = new byte[full + (tail == 0 ? 0 : 1)][];
        int bytes = allowPadding || Pools(itemBytes) ? Math.Max(Size, itemBytes) : _itemsPerChunk * itemBytes;
        for (int i = 0; i < full; i++)
        {
            _chunks[i] = bytes == Size ? Pool.Rent() : new byte[bytes];
        }
        if (tail != 0)
        {
            _chunks[full] = new byte[tail * itemBytes];
        }
    }

    // Buffers of different widths can then use the same chunks one after the other. Otherwise the pool holds those of the last
    // stage while the next one allocates.
    private static bool Pools(int itemBytes) => itemBytes <= Size && Size % itemBytes <= Size / 8;

    /// <summary>The bytes of a buffer without allowed padding, including the little that is lost for the sake of the pool.</summary>
    public static long Capacity(int count, int itemBytes) =>
        Pools(itemBytes) ? PaddedCapacity(count, itemBytes) : (long)count * itemBytes;

    public static long PaddedCapacity(int count, int itemBytes)
    {
        int items = Math.Max(1, Size / itemBytes);
        long padding = itemBytes <= Size ? Size % itemBytes : 0;
        return (long)count * itemBytes + count / items * padding;
    }

    public Span<byte> this[int index]
    {
        get
        {
            var chunks = _chunks;
            ObjectDisposedException.ThrowIf(chunks is null, this);
            int chunk = Math.DivRem(index, _itemsPerChunk, out int item);
            return chunks[chunk].AsSpan(item * _itemBytes, _itemBytes);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _chunks, null) is { } chunks && chunks[0].Length == Size)
        {
            Pool.Return(chunks);
        }
    }
}

internal sealed class Plane : IDisposable
{
    public const int StrideAlignment = 64;

    private readonly ImageChunks _rows;

    public Plane(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        Width = width;
        Height = height;
        Stride = checked(width + StrideAlignment - 1) / StrideAlignment * StrideAlignment;

        _ = checked(Stride * height);
        _rows = new ImageChunks(height, Stride, allowPadding: false);
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    public Span<byte> Row(int y) => PaddedRow(y)[..Width];

    public Span<byte> PaddedRow(int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);

        return _rows[y];
    }

    public void Dispose() => _rows.Dispose();
}
